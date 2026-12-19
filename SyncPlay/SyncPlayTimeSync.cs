using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Gelatinarm.Shared.Async;
using Jellyfin.Sdk;
using Jellyfin.Sdk.Generated.Models;
using Microsoft.Extensions.Logging;

namespace Gelatinarm.SyncPlay
{
    /// <summary>
    ///     The difference between this console's clock and the server's, measured NTP-style
    ///     against /GetUtcTime. Every SyncPlay command is timed in server time.
    /// </summary>
    public sealed class SyncPlayTimeSync : IDisposable
    {
        private readonly JellyfinApiClient _apiClient;
        private readonly ILogger _logger;
        private readonly Func<long, Task> _reportPing;
        private readonly object _lock = new object();
        private readonly List<Measurement> _measurements = new List<Measurement>();
        private CancellationTokenSource _pollCts;
        private Measurement _best;

        public SyncPlayTimeSync(JellyfinApiClient apiClient, ILogger logger, Func<long, Task> reportPing)
        {
            _apiClient = apiClient;
            _logger = logger;
            _reportPing = reportPing;
        }

        // Server clock minus local clock
        public TimeSpan Offset
        {
            get
            {
                lock (_lock)
                {
                    return _best?.Offset ?? TimeSpan.Zero;
                }
            }
        }

        public TimeSpan RoundTrip
        {
            get
            {
                lock (_lock)
                {
                    return _best?.RoundTrip ?? TimeSpan.Zero;
                }
            }
        }

        public DateTime ServerNow => DateTime.UtcNow + Offset;

        public DateTime ToLocal(DateTime serverUtc)
        {
            return serverUtc - Offset;
        }

        public void Start()
        {
            var cts = AsyncHelper.Supersede(ref _pollCts);
            AsyncHelper.FireAndForget(() => PollAsync(cts.Token), _logger, GetType());
        }

        public void Stop()
        {
            AsyncHelper.Cancel(ref _pollCts);
            lock (_lock)
            {
                _measurements.Clear();
                _best = null;
            }
        }

        private async Task PollAsync(CancellationToken cancellationToken)
        {
            var pings = 0;
            while (!cancellationToken.IsCancellationRequested)
            {
                await MeasureAsync(cancellationToken).ConfigureAwait(false);
                pings++;

                var delay = pings < SyncPlayConstants.TimeSyncGreedyPings
                    ? SyncPlayConstants.TimeSyncGreedyIntervalMs
                    : SyncPlayConstants.TimeSyncIntervalMs;
                try
                {
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }

        private async Task MeasureAsync(CancellationToken cancellationToken)
        {
            UtcTimeResponse response;
            var requestSent = DateTime.UtcNow;
            try
            {
                response = await _apiClient.GetUtcTime.GetAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[SYNCPLAY] Time sync request failed");
                return;
            }

            var responseReceived = DateTime.UtcNow;
            if (response?.RequestReceptionTime == null || response.ResponseTransmissionTime == null)
            {
                return;
            }

            var remoteReceived = response.RequestReceptionTime.Value.UtcDateTime;
            var remoteSent = response.ResponseTransmissionTime.Value.UtcDateTime;
            var measurement = new Measurement
            {
                Offset = TimeSpan.FromTicks(((remoteReceived - requestSent) + (remoteSent - responseReceived)).Ticks / 2),
                RoundTrip = responseReceived - requestSent - (remoteSent - remoteReceived)
            };

            lock (_lock)
            {
                _measurements.Add(measurement);
                if (_measurements.Count > SyncPlayConstants.TimeSyncMeasurementsKept)
                {
                    _measurements.RemoveAt(0);
                }

                // The fastest exchange is the least skewed by one-way delays
                _best = _measurements.OrderBy(m => m.RoundTrip).First();
            }

            _logger.LogDebug("[SYNCPLAY] Time sync: offset {OffsetMs:F0} ms, round trip {RoundTripMs:F0} ms",
                measurement.Offset.TotalMilliseconds, measurement.RoundTrip.TotalMilliseconds);

            try
            {
                // The server waits for the slowest member's ping before it starts the group
                await _reportPing((long)Math.Max(0, RoundTrip.TotalMilliseconds)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[SYNCPLAY] Ping report failed");
            }
        }

        public void Dispose()
        {
            Stop();
        }

        private sealed class Measurement
        {
            public TimeSpan Offset { get; set; }
            public TimeSpan RoundTrip { get; set; }
        }
    }
}
