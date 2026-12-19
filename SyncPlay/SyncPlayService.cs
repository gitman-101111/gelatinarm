using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Gelatinarm.Player;
using Gelatinarm.Shared.Base;
using Gelatinarm.Shared.Errors;
using Gelatinarm.Shared.Images;
using Gelatinarm.Shared.Navigation;
using Gelatinarm.Shared.Ui;
using Gelatinarm.SignIn;
using Jellyfin.Sdk;
using Jellyfin.Sdk.Generated.Models;
using Microsoft.Extensions.Logging;

namespace Gelatinarm.SyncPlay
{
    /// <summary>
    ///     Membership of a SyncPlay group: the requests to the server, the messages it pushes
    ///     back, and the group's queue, which opens the player on what the group plays.
    /// </summary>
    public interface ISyncPlayService
    {
        bool IsInGroup { get; }
        string GroupName { get; }
        SyncPlayGroupState GroupState { get; }
        IReadOnlyList<string> Participants { get; }

        /// <summary>
        ///     False after this member left the player while the group carried on: the group no
        ///     longer waits for it, and its queue changes no longer open the player until a new
        ///     playlist or <see cref="ResumeGroupPlaybackAsync" />
        /// </summary>
        bool IsFollowingGroupPlayback { get; }

        SyncPlayPlayQueue PlayQueue { get; }

        DateTime ServerNow { get; }

        /// <summary>
        ///     Raised on any thread when membership, state, members or queue change
        /// </summary>
        event EventHandler GroupChanged;

        DateTime ToLocalTime(DateTime serverUtc);

        Task<IReadOnlyList<GroupInfoDto>> GetGroupsAsync(CancellationToken cancellationToken);

        /// <summary>
        ///     The picture of every user of the server that has one, by user name: the group
        ///     names its members and nothing more. Empty when the server cannot be asked.
        /// </summary>
        Task<IReadOnlyDictionary<string, string>> GetUserImageUrlsAsync();

        Task<string> CreateGroupAsync(string groupName);
        Task<string> JoinGroupAsync(Guid groupId);
        Task LeaveGroupAsync();
        Task ResumeGroupPlaybackAsync();

        void AttachController(SyncPlayPlaybackController controller);
        void DetachController(SyncPlayPlaybackController controller);

        Task RequestPauseAsync();
        Task RequestUnpauseAsync();
        Task RequestSeekAsync(long positionTicks);
        Task RequestNextItemAsync(Guid playlistItemId);
        Task RequestNewQueueAsync(IReadOnlyList<Guid> itemIds, int playingIndex, long startPositionTicks);

        Task SendReadyAsync(long positionTicks, bool isPlaying, Guid playlistItemId);
        Task SendBufferingAsync(long positionTicks, bool isPlaying, Guid playlistItemId);
    }

    public class SyncPlayService : BaseService, ISyncPlayService
    {
        private readonly JellyfinApiClient _apiClient;
        private readonly IServerSocketService _socketService;
        private readonly IAuthenticationService _authService;
        private readonly IUserProfileService _userProfileService;
        private readonly INavigationService _navigationService;
        private readonly IToastService _toastService;
        private readonly SyncPlayTimeSync _timeSync;
        private readonly object _stateLock = new object();

        private Guid? _groupId;
        private string _groupName;
        private SyncPlayGroupState _groupState = SyncPlayGroupState.Idle;
        // Replaced, never changed in place: readers get the list itself
        private IReadOnlyList<string> _participants = Array.Empty<string>();
        private SyncPlayPlayQueue _playQueue;
        private SyncPlayCommand _lastCommand;
        private bool _isFollowing = true;
        private bool _leaveRequested;

        private SyncPlayPlaybackController _controller;
        private Guid? _openingPlaylistItemId;
        private TaskCompletionSource<string> _pendingJoin;

        public SyncPlayService(
            ILogger<SyncPlayService> logger,
            JellyfinApiClient apiClient,
            IServerSocketService socketService,
            IAuthenticationService authService,
            IUserProfileService userProfileService,
            INavigationService navigationService,
            IToastService toastService) : base(logger)
        {
            _apiClient = apiClient;
            _socketService = socketService;
            _authService = authService;
            _userProfileService = userProfileService;
            _navigationService = navigationService;
            _toastService = toastService;
            _timeSync = new SyncPlayTimeSync(apiClient, logger, ping =>
                _apiClient.SyncPlay.Ping.PostAsync(new PingRequestDto { Ping = ping }));

            _socketService.MessageReceived += OnSocketMessage;
            _socketService.Reconnected += OnSocketReconnected;
            _authService.UserChanged += OnUserChanged;
        }

        public bool IsInGroup
        {
            get
            {
                lock (_stateLock)
                {
                    return _groupId.HasValue;
                }
            }
        }

        public string GroupName
        {
            get
            {
                lock (_stateLock)
                {
                    return _groupName;
                }
            }
        }

        public SyncPlayGroupState GroupState
        {
            get
            {
                lock (_stateLock)
                {
                    return _groupState;
                }
            }
        }

        public IReadOnlyList<string> Participants
        {
            get
            {
                lock (_stateLock)
                {
                    return _participants;
                }
            }
        }

        public bool IsFollowingGroupPlayback
        {
            get
            {
                lock (_stateLock)
                {
                    return _isFollowing;
                }
            }
        }

        public SyncPlayPlayQueue PlayQueue
        {
            get
            {
                lock (_stateLock)
                {
                    return _playQueue;
                }
            }
        }

        public DateTime ServerNow => _timeSync.ServerNow;

        public event EventHandler GroupChanged;

        public DateTime ToLocalTime(DateTime serverUtc)
        {
            return _timeSync.ToLocal(serverUtc);
        }

        // ---- Groups

        public async Task<IReadOnlyList<GroupInfoDto>> GetGroupsAsync(CancellationToken cancellationToken)
        {
            var groups = await _apiClient.SyncPlay.List.GetAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            return (IReadOnlyList<GroupInfoDto>)groups ?? Array.Empty<GroupInfoDto>();
        }

        public async Task<IReadOnlyDictionary<string, string>> GetUserImageUrlsAsync()
        {
            var urls = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var users = await _apiClient.Users.GetAsync().ConfigureAwait(false);
                foreach (var user in users ?? new List<UserDto>())
                {
                    if (user?.Id == null || string.IsNullOrEmpty(user.Name) || string.IsNullOrEmpty(user.PrimaryImageTag))
                    {
                        continue;
                    }

                    var url = ImageHelper.BuildUserImageUrl(_authService.ServerUrl, user.Id.Value, user.PrimaryImageTag);
                    if (url != null)
                    {
                        urls[user.Name] = url;
                    }
                }
            }
            catch (Exception ex)
            {
                // Initials stand in for the pictures
                await ErrorHandler.HandleErrorAsync(ex,
                    CreateErrorContext("GetUserImages", ErrorCategory.Network, ErrorSeverity.Warning), false).ConfigureAwait(false);
            }

            return urls;
        }

        public Task<string> CreateGroupAsync(string groupName)
        {
            return JoinOrCreateAsync("CreateGroup",
                () => _apiClient.SyncPlay.New.PostAsync(new NewGroupRequestDto { GroupName = groupName }));
        }

        public Task<string> JoinGroupAsync(Guid groupId)
        {
            return JoinOrCreateAsync("JoinGroup",
                () => _apiClient.SyncPlay.Join.PostAsync(new JoinGroupRequestDto { GroupId = groupId }));
        }

        /// <summary>
        ///     The server answers a join or create on the socket (GroupJoined, or a refusal), so the
        ///     socket opens first and the answer is awaited there
        /// </summary>
        private async Task<string> JoinOrCreateAsync(string operation, Func<Task> request)
        {
            try
            {
                if (!await _socketService.ConnectAsync().ConfigureAwait(false))
                {
                    return "Could not open a live connection to the server";
                }

                var pending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                _pendingJoin = pending;

                await request().ConfigureAwait(false);

                var completed = await Task.WhenAny(pending.Task, Task.Delay(TimeSpan.FromSeconds(10))).ConfigureAwait(false);
                if (completed != pending.Task)
                {
                    return "The server did not answer";
                }

                // Null when joined; the refusal otherwise
                return await pending.Task.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // The page shows the message under the action instead of a dialog
                var context = CreateErrorContext(operation, ErrorCategory.Network);
                await ErrorHandler.HandleErrorAsync(ex, context, false).ConfigureAwait(false);
                return ErrorHandler.GetUserMessage(ex, context);
            }
            finally
            {
                _pendingJoin = null;
                if (!IsInGroup)
                {
                    _socketService.Disconnect();
                }
            }
        }

        public async Task LeaveGroupAsync()
        {
            // The server confirms on the socket (GroupLeft), often before the request returns:
            // a leave the user asked for is not announced as the server dropping this device
            lock (_stateLock)
            {
                _leaveRequested = true;
            }

            try
            {
                await _apiClient.SyncPlay.Leave.PostAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await ErrorHandler.HandleErrorAsync(ex, CreateErrorContext("LeaveGroup", ErrorCategory.Network), false).ConfigureAwait(false);
            }

            // Left locally whatever the server said: a group that is gone there is gone here
            ClearGroup("left");
        }

        public async Task ResumeGroupPlaybackAsync()
        {
            SyncPlayPlayQueue queue;
            lock (_stateLock)
            {
                _isFollowing = true;
                queue = _playQueue;
            }

            await SendSafeAsync("SetIgnoreWait",
                () => _apiClient.SyncPlay.SetIgnoreWait.PostAsync(new IgnoreWaitRequestDto { IgnoreWait = false })).ConfigureAwait(false);
            RaiseGroupChanged();

            if (queue?.PlayingItem != null)
            {
                // The queue's position was the group's when it was sent; a playing group has
                // moved on since. The Ready that follows lets the server correct the rest.
                var position = queue.StartPositionTicks;
                if (GroupState == SyncPlayGroupState.Playing)
                {
                    position += (ServerNow - queue.LastUpdate).Ticks;
                }

                await OpenPlayerAsync(queue.PlayingItem, Math.Max(0, position), false).ConfigureAwait(false);
            }
        }

        // ---- The player

        public void AttachController(SyncPlayPlaybackController controller)
        {
            SyncPlayCommand pending;
            lock (_stateLock)
            {
                _controller = controller;
                _openingPlaylistItemId = null;
                pending = _lastCommand;
            }

            // A command for this entry may have arrived while the page was opening
            if (pending != null && controller.PlaylistItemId == pending.PlaylistItemId)
            {
                controller.ApplyCommand(pending);
            }
        }

        /// <summary>
        ///     The player has closed. Unless the group itself moved it to another item, the member
        ///     has walked away: the group stops waiting for it (jellyfin-web's "halt").
        /// </summary>
        public void DetachController(SyncPlayPlaybackController controller)
        {
            bool halt;
            lock (_stateLock)
            {
                if (!ReferenceEquals(_controller, controller))
                {
                    return;
                }

                _controller = null;
                halt = _groupId.HasValue && _openingPlaylistItemId == null;
                if (halt)
                {
                    _isFollowing = false;
                }
            }

            if (halt)
            {
                Logger.LogInformation("[SYNCPLAY] Left the player; the group no longer waits for this device");
                FireAndForget(() => SendSafeAsync("SetIgnoreWait",
                    () => _apiClient.SyncPlay.SetIgnoreWait.PostAsync(new IgnoreWaitRequestDto { IgnoreWait = true })));
                RaiseGroupChanged();
            }
        }

        /// <summary>
        ///     Opens the player on an entry of the group's queue. With <paramref name="announce" />
        ///     (the group moved on by itself, not Rejoin Playback, which the user chose) a toast
        ///     names what it is playing.
        /// </summary>
        private async Task OpenPlayerAsync(SyncPlayQueueItem entry, long startPositionTicks, bool announce)
        {
            try
            {
                var userId = _userProfileService.GetCurrentUserGuid();
                if (!userId.HasValue)
                {
                    return;
                }

                var item = await _apiClient.Items[entry.ItemId]
                    .GetAsync(config => config.QueryParameters.UserId = userId.Value).ConfigureAwait(false);
                if (item == null)
                {
                    Notify("The group is playing something this account cannot open");
                    return;
                }

                lock (_stateLock)
                {
                    _openingPlaylistItemId = entry.PlaylistItemId;
                }

                if (announce)
                {
                    Notify($"Now playing: {item.Name}");
                }

                Logger.LogInformation("[SYNCPLAY] Opening {ItemName} for the group at {Position}",
                    item.Name, TimeSpan.FromTicks(startPositionTicks));

                // No source page: Back returns through the Frame to wherever the group found
                // this device
                var playbackParams = new MediaPlaybackParams
                {
                    Item = item,
                    StartPositionTicks = startPositionTicks,
                    SyncPlayPlaylistItemId = entry.PlaylistItemId
                };

                var navigated = false;
                await UiHelper.RunOnUIThreadAsync(
                    () => navigated = _navigationService.Navigate(typeof(MediaPlayerPage), playbackParams),
                    Logger).ConfigureAwait(false);

                if (!navigated)
                {
                    lock (_stateLock)
                    {
                        _openingPlaylistItemId = null;
                    }
                }
            }
            catch (Exception ex)
            {
                lock (_stateLock)
                {
                    _openingPlaylistItemId = null;
                }

                await ErrorHandler.HandleErrorAsync(ex, CreateErrorContext("OpenGroupItem", ErrorCategory.Media), false).ConfigureAwait(false);
            }
        }

        // ---- Requests

        public Task RequestPauseAsync()
        {
            return SendSafeAsync("Pause", () => _apiClient.SyncPlay.Pause.PostAsync());
        }

        public Task RequestUnpauseAsync()
        {
            return SendSafeAsync("Unpause", () => _apiClient.SyncPlay.Unpause.PostAsync());
        }

        public Task RequestSeekAsync(long positionTicks)
        {
            return SendSafeAsync("Seek",
                () => _apiClient.SyncPlay.Seek.PostAsync(new SeekRequestDto { PositionTicks = positionTicks }));
        }

        public Task RequestNextItemAsync(Guid playlistItemId)
        {
            // The entry playing now: when every member asks at the end of an item, the server
            // moves on once
            return SendSafeAsync("NextItem",
                () => _apiClient.SyncPlay.NextItem.PostAsync(new NextItemRequestDto { PlaylistItemId = playlistItemId }));
        }

        public Task RequestNewQueueAsync(IReadOnlyList<Guid> itemIds, int playingIndex, long startPositionTicks)
        {
            return SendSafeAsync("SetNewQueue", () => _apiClient.SyncPlay.SetNewQueue.PostAsync(new PlayRequestDto
            {
                PlayingQueue = itemIds.Select(id => (Guid?)id).ToList(),
                PlayingItemPosition = playingIndex,
                StartPositionTicks = startPositionTicks
            }));
        }

        public Task SendReadyAsync(long positionTicks, bool isPlaying, Guid playlistItemId)
        {
            return SendSafeAsync("Ready", () => _apiClient.SyncPlay.Ready.PostAsync(new ReadyRequestDto
            {
                When = new DateTimeOffset(ServerNow, TimeSpan.Zero),
                PositionTicks = positionTicks,
                IsPlaying = isPlaying,
                PlaylistItemId = playlistItemId
            }));
        }

        public Task SendBufferingAsync(long positionTicks, bool isPlaying, Guid playlistItemId)
        {
            return SendSafeAsync("Buffering", () => _apiClient.SyncPlay.Buffering.PostAsync(new BufferRequestDto
            {
                When = new DateTimeOffset(ServerNow, TimeSpan.Zero),
                PositionTicks = positionTicks,
                IsPlaying = isPlaying,
                PlaylistItemId = playlistItemId
            }));
        }

        private async Task SendSafeAsync(string request, Func<Task> send)
        {
            if (!IsInGroup)
            {
                return;
            }

            try
            {
                await send().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await ErrorHandler.HandleErrorAsync(ex,
                    CreateErrorContext("SyncPlay" + request, ErrorCategory.Network, ErrorSeverity.Warning), false).ConfigureAwait(false);
            }
        }

        // ---- Messages from the server

        private void OnSocketMessage(object sender, ServerSocketMessage message)
        {
            try
            {
                switch (message.MessageType)
                {
                    case "SyncPlayCommand":
                        HandleCommand(SyncPlayMessageParser.ParseCommand(message.Data));
                        break;
                    case "SyncPlayGroupUpdate":
                        HandleGroupUpdate(SyncPlayMessageParser.ParseGroupUpdate(message.Data));
                        break;
                }
            }
            catch (Exception ex)
            {
                ErrorHandler.HandleError(ex, CreateErrorContext("HandleSyncPlayMessage", ErrorCategory.Network));
            }
        }

        private void HandleCommand(SyncPlayCommand command)
        {
            if (command == null)
            {
                return;
            }

            SyncPlayPlaybackController controller;
            lock (_stateLock)
            {
                if (!_groupId.HasValue || command.GroupId != _groupId.Value)
                {
                    return;
                }

                _lastCommand = command;
                controller = _controller;
            }

            if (controller != null)
            {
                FireAndForget(() => UiHelper.RunOnUIThreadAsync(() => controller.ApplyCommand(command), Logger));
            }
        }

        private void HandleGroupUpdate(SyncPlayGroupUpdate update)
        {
            if (update == null)
            {
                return;
            }

            Logger.LogDebug("[SYNCPLAY] Group update {Type}", update.Type);
            switch (update.Type)
            {
                case "GroupJoined":
                    SyncPlayMessageParser.ParseGroupInfo(update.Data, out var name, out var state, out var members);
                    lock (_stateLock)
                    {
                        _groupId = update.GroupId;
                        _groupName = name;
                        _groupState = state;
                        _participants = members.ToList();
                        _isFollowing = true;
                        _playQueue = null;
                        _lastCommand = null;
                    }

                    _timeSync.Start();
                    _pendingJoin?.TrySetResult(null);
                    RaiseGroupChanged();
                    break;

                case "UserJoined":
                    var joined = SyncPlayMessageParser.AsString(update.Data);
                    lock (_stateLock)
                    {
                        if (joined != null)
                        {
                            _participants = new List<string>(_participants) { joined };
                        }
                    }

                    Notify($"{joined} joined");
                    RaiseGroupChanged();
                    break;

                case "UserLeft":
                    var left = SyncPlayMessageParser.AsString(update.Data);
                    lock (_stateLock)
                    {
                        // One entry: the same user may be in the group on two devices
                        var remaining = new List<string>(_participants);
                        remaining.Remove(left);
                        _participants = remaining;
                    }

                    Notify($"{left} left");
                    RaiseGroupChanged();
                    break;

                case "GroupLeft":
                case "NotInGroup":
                    bool asked;
                    lock (_stateLock)
                    {
                        asked = _leaveRequested;
                    }

                    ClearGroup("server says not in a group", announce: !asked);
                    break;

                case "StateUpdate":
                    if (SyncPlayMessageParser.TryParseStateUpdate(update.Data, out var newState, out _))
                    {
                        lock (_stateLock)
                        {
                            _groupState = newState;
                        }

                        RaiseGroupChanged();
                    }

                    break;

                case "PlayQueue":
                    HandlePlayQueue(SyncPlayMessageParser.ParsePlayQueue(update.Data));
                    break;

                case "GroupDoesNotExist":
                    RefuseJoin("That group no longer exists");
                    break;
                case "CreateGroupDenied":
                    RefuseJoin("This account is not allowed to create SyncPlay groups");
                    break;
                case "JoinGroupDenied":
                    RefuseJoin("This account is not allowed to join SyncPlay groups");
                    break;
                case "LibraryAccessDenied":
                    RefuseJoin("This account cannot open everything the group is playing");
                    break;
            }
        }

        private void RefuseJoin(string message)
        {
            if (_pendingJoin != null)
            {
                _pendingJoin.TrySetResult(message);
                return;
            }

            Notify(message);
        }

        /// <summary>
        ///     Opens the player when the group's current entry is not the one this device plays.
        ///     A playback started here, waiting for its entry, takes it instead of reopening.
        /// </summary>
        private void HandlePlayQueue(SyncPlayPlayQueue queue)
        {
            if (queue == null)
            {
                return;
            }

            SyncPlayPlaybackController controller;
            bool following;
            lock (_stateLock)
            {
                if (!_groupId.HasValue)
                {
                    return;
                }

                _playQueue = queue;

                // Somebody started something new: everyone takes part again
                if (queue.Reason == "NewPlaylist")
                {
                    _isFollowing = true;
                }

                following = _isFollowing;
                controller = _controller;
            }

            RaiseGroupChanged();

            var playing = queue.PlayingItem;
            if (!following || playing == null)
            {
                return;
            }

            if (controller != null)
            {
                if (controller.PlaylistItemId == playing.PlaylistItemId)
                {
                    return;
                }

                if (controller.PlaylistItemId == null && controller.ItemId == playing.ItemId)
                {
                    FireAndForget(() => UiHelper.RunOnUIThreadAsync(
                        () => controller.Adopt(playing.PlaylistItemId, queue.StartPositionTicks), Logger));
                    return;
                }
            }

            lock (_stateLock)
            {
                if (_openingPlaylistItemId == playing.PlaylistItemId)
                {
                    return;
                }
            }

            FireAndForget(() => OpenPlayerAsync(playing, queue.StartPositionTicks, true));
        }

        /// <summary>
        ///     Forgets the group on this device and closes the socket
        /// </summary>
        /// <param name="reason">Logged</param>
        /// <param name="announce">
        ///     The server dropped this device, which the user did not ask for: a toast says so
        /// </param>
        private void ClearGroup(string reason, bool announce = false)
        {
            bool wasInGroup;
            string name;
            lock (_stateLock)
            {
                wasInGroup = _groupId.HasValue;
                name = _groupName;
                _groupId = null;
                _groupName = null;
                _groupState = SyncPlayGroupState.Idle;
                _participants = Array.Empty<string>();
                _playQueue = null;
                _lastCommand = null;
                _isFollowing = true;
                _openingPlaylistItemId = null;
                _leaveRequested = false;
            }

            _timeSync.Stop();

            if (wasInGroup)
            {
                Logger.LogInformation("[SYNCPLAY] Out of group {GroupName}: {Reason}", name, reason);
                if (announce)
                {
                    Notify($"No longer in {name}");
                }

                RaiseGroupChanged();
            }

            // Last, and on another thread: the server's GroupLeft arrives on the socket's own
            // callback, which is no place to close that socket from. The player and the
            // SyncPlay page are told the group is gone first, whatever the close then does.
            FireAndForget(() => Task.Run(() => _socketService.Disconnect()));
        }

        private void RaiseGroupChanged()
        {
            try
            {
                GroupChanged?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                ErrorHandler.HandleError(ex, CreateErrorContext("RaiseGroupChanged"));
            }
        }

        // Only for what the group does; what the user did on the SyncPlay page shows there
        private void Notify(string message)
        {
            _toastService.Show("SyncPlay", message);
        }

        private void OnUserChanged(object sender, EventArgs e)
        {
            // The membership was the previous user's session; the socket goes with it
            ClearGroup("user changed");
        }

        /// <summary>
        ///     The server may have dropped this session from the group while the socket was down.
        ///     A ping is a group request: one from a session outside any group is answered with
        ///     NotInGroup (SyncPlayManager), which clears the group here.
        /// </summary>
        private void OnSocketReconnected(object sender, EventArgs e)
        {
            if (!IsInGroup)
            {
                return;
            }

            Logger.LogInformation("[SYNCPLAY] Socket reconnected; checking the group still holds this device");
            FireAndForget(() => SendSafeAsync("Ping", () => _apiClient.SyncPlay.Ping.PostAsync(
                new PingRequestDto { Ping = (long)_timeSync.RoundTrip.TotalMilliseconds })));
        }

        protected override void UnsubscribeEvents()
        {
            _socketService.MessageReceived -= OnSocketMessage;
            _socketService.Reconnected -= OnSocketReconnected;
            _authService.UserChanged -= OnUserChanged;
            _timeSync.Dispose();
        }
    }
}
