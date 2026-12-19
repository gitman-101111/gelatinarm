using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Windows.Networking.Sockets;
using Windows.Security.Cryptography.Certificates;
using Windows.Storage.Streams;
using Gelatinarm.Shared.Async;
using Gelatinarm.Shared.Base;
using Gelatinarm.Shared.Errors;
using Gelatinarm.Shared.Preferences;
using Gelatinarm.SignIn;
using Jellyfin.Sdk;
using Microsoft.Extensions.Logging;

namespace Gelatinarm.SyncPlay
{
    /// <summary>
    ///     The server's WebSocket (/socket): the channel the server pushes session messages on.
    ///     SyncPlay's commands and group updates arrive only here; a session without a socket is
    ///     never sent them.
    /// </summary>
    public interface IServerSocketService
    {
        /// <summary>
        ///     Raised on a background thread for every message except the keep-alive exchange
        /// </summary>
        event EventHandler<ServerSocketMessage> MessageReceived;

        /// <summary>
        ///     Raised on a background thread when a connection opens after having been lost
        /// </summary>
        event EventHandler Reconnected;

        /// <summary>
        ///     Opens the socket, if not open, and keeps it open (reconnecting) until
        ///     <see cref="Disconnect" />. Returns whether the first attempt connected.
        /// </summary>
        Task<bool> ConnectAsync();

        void Disconnect();
    }

    public class ServerSocketService : BaseService, IServerSocketService
    {
        private const string KeepAliveMessage = "{\"MessageType\":\"KeepAlive\"}";

        private readonly IAuthenticationService _authService;
        private readonly IPreferencesService _preferencesService;
        private readonly JellyfinSdkSettings _sdkSettings;
        private readonly SemaphoreSlim _connectLock = new SemaphoreSlim(1, 1);
        private readonly object _socketLock = new object();

        // A DataWriter takes one StoreAsync at a time; the keep-alive loop and a ForceKeepAlive
        // reply can overlap
        private readonly SemaphoreSlim _sendLock = new SemaphoreSlim(1, 1);

        private MessageWebSocket _socket;
        private DataWriter _writer;
        private CancellationTokenSource _lifetimeCts;
        private bool _wanted;
        private bool _hasConnectedBefore;
        private int _keepAliveSeconds = SyncPlayConstants.DefaultKeepAliveSeconds;

        public ServerSocketService(
            ILogger<ServerSocketService> logger,
            IAuthenticationService authService,
            IPreferencesService preferencesService,
            JellyfinSdkSettings sdkSettings) : base(logger)
        {
            _authService = authService;
            _preferencesService = preferencesService;
            _sdkSettings = sdkSettings;
            _authService.UserChanged += OnUserChanged;
        }

        private bool IsConnected
        {
            get
            {
                lock (_socketLock)
                {
                    return _socket != null;
                }
            }
        }

        public event EventHandler<ServerSocketMessage> MessageReceived;
        public event EventHandler Reconnected;

        public async Task<bool> ConnectAsync()
        {
            await _connectLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_wanted && IsConnected)
                {
                    return true;
                }

                _wanted = true;
                var lifetime = AsyncHelper.Supersede(ref _lifetimeCts);
                var connected = await TryOpenAsync(lifetime.Token).ConfigureAwait(false);
                if (!connected)
                {
                    StartReconnectLoop(lifetime.Token);
                }

                return connected;
            }
            finally
            {
                _connectLock.Release();
            }
        }

        public void Disconnect()
        {
            _wanted = false;
            _hasConnectedBefore = false;
            AsyncHelper.Cancel(ref _lifetimeCts);
            CloseSocket("disconnect requested");
        }

        private async Task<bool> TryOpenAsync(CancellationToken cancellationToken)
        {
            var uri = BuildSocketUri();
            if (uri == null || !_authService.IsAuthenticated)
            {
                Logger.LogWarning("Cannot open the server socket: no server or not signed in");
                return false;
            }

            var socket = new MessageWebSocket();
            try
            {
                socket.Control.MessageType = SocketMessageType.Utf8;
                // The same header as every REST call: it names this device, so the socket joins
                // the session the SyncPlay requests come from
                socket.SetRequestHeader("Authorization", _sdkSettings.GetAuthorizationHeader());
                ConfigureCertificateValidation(socket, uri.Host);

                socket.MessageReceived += OnMessageReceived;
                socket.Closed += OnClosed;

                await socket.ConnectAsync(uri).AsTask(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                socket.Dispose();
                await ErrorHandler.HandleErrorAsync(ex,
                    CreateErrorContext("OpenServerSocket", ErrorCategory.Network, ErrorSeverity.Warning), false).ConfigureAwait(false);
                return false;
            }

            var isReconnect = _hasConnectedBefore;
            lock (_socketLock)
            {
                CloseSocketUnsafe();
                _socket = socket;
                _writer = new DataWriter(socket.OutputStream);
            }

            _hasConnectedBefore = true;
            Logger.LogInformation("Server socket connected to {Host}", uri.Host);

            StartKeepAliveLoop(cancellationToken);

            if (isReconnect)
            {
                Reconnected?.Invoke(this, EventArgs.Empty);
            }

            return true;
        }

        private Uri BuildSocketUri()
        {
            var serverUrl = _authService.ServerUrl;
            if (string.IsNullOrEmpty(serverUrl) || !Uri.TryCreate(serverUrl, UriKind.Absolute, out var server))
            {
                return null;
            }

            var builder = new UriBuilder(server)
            {
                Scheme = server.Scheme == Uri.UriSchemeHttps ? "wss" : "ws",
                // A server behind a base path (https://host/jellyfin) keeps it
                Path = server.AbsolutePath.TrimEnd('/') + SyncPlayConstants.SocketPath,
                Query = string.Empty
            };

            return builder.Uri;
        }

        /// <summary>
        ///     The rule the HTTP client follows (App.ConfigureServices): an untrusted certificate is
        ///     accepted only with the setting on and only when it is the one pinned for the host.
        ///     The check runs before the handshake, so the token is never sent to another server.
        /// </summary>
        private void ConfigureCertificateValidation(MessageWebSocket socket, string host)
        {
            bool allowUntrusted;
            try
            {
                allowUntrusted = _preferencesService.GetValue(PreferenceConstants.IgnoreCertificateErrors, false);
            }
            catch (Exception ex)
            {
                // Unread, the setting counts as off: untrusted certificates stay refused
                ErrorHandler.HandleError(ex, CreateErrorContext("ReadCertificatePreference", ErrorCategory.Configuration, ErrorSeverity.Warning));
                return;
            }

            if (!allowUntrusted)
            {
                return;
            }

            socket.Control.IgnorableServerCertificateErrors.Add(ChainValidationResult.Untrusted);
            socket.Control.IgnorableServerCertificateErrors.Add(ChainValidationResult.InvalidName);
            socket.Control.IgnorableServerCertificateErrors.Add(ChainValidationResult.Expired);

            socket.ServerCustomValidationRequested += (sender, args) =>
            {
                if (args.ServerCertificateErrors.Count == 0)
                {
                    return;
                }

                if (!IsPinnedCertificate(host, args.ServerCertificate))
                {
                    Logger.LogWarning("Untrusted certificate for {Host} is not the pinned one; refusing the socket", host);
                    args.Reject();
                }
            };
        }

        private bool IsPinnedCertificate(string host, Certificate certificate)
        {
            try
            {
                var pinned = _preferencesService.GetValue<Dictionary<string, string>>(PreferenceConstants.PinnedCertificateThumbprints);
                if (pinned == null || certificate == null)
                {
                    return false;
                }

                var known = pinned.FirstOrDefault(entry => string.Equals(entry.Key, host, StringComparison.OrdinalIgnoreCase)).Value;
                if (string.IsNullOrEmpty(known))
                {
                    return false;
                }

                // A certificate's thumbprint is its SHA-1 hash, which GetHashValue returns by default
                var thumbprint = string.Concat(certificate.GetHashValue().Select(b => b.ToString("X2")));
                return string.Equals(known, thumbprint, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex)
            {
                // Not comparable with the pinned one: refused
                ErrorHandler.HandleError(ex, CreateErrorContext("ComparePinnedCertificate", ErrorCategory.Network, ErrorSeverity.Warning));
                return false;
            }
        }

        private void StartKeepAliveLoop(CancellationToken cancellationToken)
        {
            FireAndForget(async () =>
            {
                while (!cancellationToken.IsCancellationRequested && IsConnected)
                {
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(_keepAliveSeconds), cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }

                    await SendAsync(KeepAliveMessage).ConfigureAwait(false);
                }
            });
        }

        private void StartReconnectLoop(CancellationToken cancellationToken)
        {
            FireAndForget(async () =>
            {
                var delay = SyncPlayConstants.SocketReconnectInitialDelayMs;
                while (_wanted && !cancellationToken.IsCancellationRequested && !IsConnected)
                {
                    try
                    {
                        await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }

                    if (await TryOpenAsync(cancellationToken).ConfigureAwait(false))
                    {
                        return;
                    }

                    delay = Math.Min(delay * 2, SyncPlayConstants.SocketReconnectMaxDelayMs);
                }
            });
        }

        private async Task SendAsync(string message)
        {
            DataWriter writer;
            lock (_socketLock)
            {
                writer = _writer;
            }

            if (writer == null)
            {
                return;
            }

            await _sendLock.WaitAsync().ConfigureAwait(false);
            try
            {
                writer.WriteString(message);
                await writer.StoreAsync().AsTask().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await ErrorHandler.HandleErrorAsync(ex,
                    CreateErrorContext("SendSocketMessage", ErrorCategory.Network, ErrorSeverity.Warning), false).ConfigureAwait(false);
            }
            finally
            {
                _sendLock.Release();
            }
        }

        private void OnMessageReceived(MessageWebSocket sender, MessageWebSocketMessageReceivedEventArgs args)
        {
            // A socket that has been replaced. One still connecting is not the current socket
            // yet, and the server greets it at once (ForceKeepAlive): that one is heard.
            lock (_socketLock)
            {
                if (_socket != null && !ReferenceEquals(sender, _socket))
                {
                    return;
                }
            }

            string text;
            try
            {
                using var reader = args.GetDataReader();
                reader.UnicodeEncoding = UnicodeEncoding.Utf8;
                text = reader.ReadString(reader.UnconsumedBufferLength);
            }
            catch (Exception ex)
            {
                // GetDataReader throws when the connection was lost mid-message; Closed follows
                ErrorHandler.HandleError(ex, CreateErrorContext("ReadSocketMessage", ErrorCategory.Network, ErrorSeverity.Warning));
                HandleConnectionLost(sender);
                return;
            }

            ServerSocketMessage message;
            try
            {
                using var document = JsonDocument.Parse(text);
                var root = document.RootElement;
                var type = root.TryGetProperty("MessageType", out var typeElement) &&
                           typeElement.ValueKind == JsonValueKind.String
                    ? typeElement.GetString()
                    : null;
                var data = root.TryGetProperty("Data", out var dataElement) ? dataElement.Clone() : default;
                message = new ServerSocketMessage(type, data);
            }
            catch (JsonException ex)
            {
                Logger.LogWarning(ex, "Ignoring a server socket message that is not JSON");
                return;
            }

            switch (message.MessageType)
            {
                case "ForceKeepAlive":
                    // The server's timeout in seconds; a keep-alive at half of it keeps the session
                    if (message.Data.ValueKind == JsonValueKind.Number && message.Data.TryGetInt32(out var timeout) && timeout > 1)
                    {
                        _keepAliveSeconds = Math.Max(1, timeout / 2);
                    }

                    FireAndForget(() => SendAsync(KeepAliveMessage));
                    return;
                case "KeepAlive":
                case null:
                    return;
            }

            try
            {
                MessageReceived?.Invoke(this, message);
            }
            catch (Exception ex)
            {
                ErrorHandler.HandleError(ex, CreateErrorContext("DispatchSocketMessage", ErrorCategory.Network));
            }
        }

        private void OnClosed(IWebSocket sender, WebSocketClosedEventArgs args)
        {
            Logger.LogInformation("Server socket closed: {Code} {Reason}", args.Code, args.Reason);
            HandleConnectionLost(sender);
        }

        private void HandleConnectionLost(IWebSocket sender)
        {
            lock (_socketLock)
            {
                if (!ReferenceEquals(sender, _socket))
                {
                    return;
                }

                CloseSocketUnsafe();
            }

            var lifetime = _lifetimeCts;
            if (_wanted && lifetime != null)
            {
                StartReconnectLoop(lifetime.Token);
            }
        }

        private void CloseSocket(string reason)
        {
            lock (_socketLock)
            {
                if (_socket != null)
                {
                    Logger.LogInformation("Closing the server socket: {Reason}", reason);
                }

                CloseSocketUnsafe();
            }
        }

        // Callers hold _socketLock
        private void CloseSocketUnsafe()
        {
            var socket = _socket;
            var writer = _writer;
            _socket = null;
            _writer = null;

            if (socket == null)
            {
                return;
            }

            // The handlers stay on: a connected MessageWebSocket refuses to have them removed
            // (0x8000000E), and that refusal used to skip the close below. Both ignore a
            // socket that is no longer the current one.
            try
            {
                writer?.DetachStream();
                writer?.Dispose();
                socket.Close(1000, string.Empty);
            }
            catch (Exception ex)
            {
                // Closing a socket the network already dropped throws; it is gone either way
                Logger.LogDebug(ex, "Server socket close failed");
            }

            socket.Dispose();
        }

        private void OnUserChanged(object sender, EventArgs e)
        {
            // The socket speaks for the previous user's session
            Disconnect();
        }

        protected override void UnsubscribeEvents()
        {
            _authService.UserChanged -= OnUserChanged;
            Disconnect();
        }
    }
}
