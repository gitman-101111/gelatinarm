using System;
using System.Threading;
using System.Threading.Tasks;
using Gelatinarm.Shared.Async;
using Gelatinarm.Shared.Ui;
using Microsoft.Extensions.Logging;

namespace Gelatinarm.SyncPlay
{
    /// <summary>
    ///     Keeps one player in step with its group: carries out the server's timed commands,
    ///     tells the server when the player is ready or buffering, and corrects drift while
    ///     playing. One per video playback; every method runs on the UI thread.
    /// </summary>
    /// <remarks>
    ///     The server never drives the player. It decides what the group does and when, in
    ///     server time, and each member schedules that against its own clock (jellyfin-web's
    ///     PlaybackCore does the same).
    /// </remarks>
    public sealed class SyncPlayPlaybackController : IDisposable
    {
        private readonly ISyncPlayService _service;
        private readonly ISyncPlayPlayer _player;
        private readonly ILogger _logger;

        private SyncPlayCommand _appliedCommand;
        private CancellationTokenSource _scheduledCts;
        private DateTime _scheduledPlayAtLocal = DateTime.MinValue;

        private PrepareState _prepare;

        private DateTime? _bufferingSinceLocal;
        private bool _bufferingReported;

        private DateTime _settleUntilLocal = DateTime.MinValue;
        private DateTime _nextDriftCheckLocal = DateTime.MinValue;
        private bool _disposed;

        public SyncPlayPlaybackController(ISyncPlayService service, ISyncPlayPlayer player, ILogger logger,
            Guid itemId, Guid? playlistItemId, long startPositionTicks)
        {
            _service = service;
            _player = player;
            _logger = logger;
            ItemId = itemId;
            PlaylistItemId = playlistItemId;

            // Every playback in a group opens with the group waiting for it: load, hold at the
            // start position, then report Ready
            BeginPrepare(startPositionTicks, "playback opened");
        }

        public Guid ItemId { get; }

        /// <summary>
        ///     This playback's entry in the group's queue; null until the server's queue for a
        ///     playback started here has arrived
        /// </summary>
        public Guid? PlaylistItemId { get; private set; }

        /// <summary>
        ///     The server's queue now holds the playback started here: it has its entry, and the
        ///     position the group starts from
        /// </summary>
        public void Adopt(Guid playlistItemId, long startPositionTicks)
        {
            if (_disposed)
            {
                return;
            }

            _logger.LogInformation("[SYNCPLAY] Playback joined the group queue as {PlaylistItemId}", playlistItemId);
            PlaylistItemId = playlistItemId;
            BeginPrepare(startPositionTicks, "queue adopted");
        }

        public void ApplyCommand(SyncPlayCommand command)
        {
            if (_disposed || command == null)
            {
                return;
            }

            // A Stop is for whatever plays, as in jellyfin-web: the queue entry it names may
            // already be gone
            if (command.Command != SyncPlayCommandType.Stop &&
                (PlaylistItemId == null || command.PlaylistItemId != PlaylistItemId.Value))
            {
                _logger.LogDebug("[SYNCPLAY] Ignoring {Command} for another queue entry", command.Command);
                return;
            }

            if (command.IsSameAs(_appliedCommand))
            {
                return;
            }

            _appliedCommand = command;
            _logger.LogInformation("[SYNCPLAY] {Command} at {Position} (server time {When:HH:mm:ss.fff})",
                command.Command, TimeSpan.FromTicks(command.PositionTicks), command.When);

            switch (command.Command)
            {
                case SyncPlayCommandType.Unpause:
                    if (_prepare != null)
                    {
                        // Carried out once the player is ready (FinishPrepare)
                        _prepare.PendingUnpause = command;
                    }
                    else
                    {
                        SchedulePlay(command);
                    }

                    break;
                case SyncPlayCommandType.Pause:
                    SchedulePause(command);
                    break;
                case SyncPlayCommandType.Seek:
                    CancelScheduled();
                    BeginPrepare(command.PositionTicks, "seek command");
                    break;
                case SyncPlayCommandType.Stop:
                    CancelScheduled();
                    _prepare = null;
                    _player.LeaveForGroupStop();
                    break;
            }
        }

        /// <summary>
        ///     The player's position timer: preparation, buffering reports, state and drift
        /// </summary>
        public void OnTick()
        {
            if (_disposed || !_service.IsInGroup)
            {
                return;
            }

            if (_prepare != null)
            {
                AdvancePrepare();
                return;
            }

            TrackBuffering();
            EnforceGroupState();
            CorrectDrift();
        }

        public void OnSeekCompleted()
        {
            if (_prepare != null)
            {
                _prepare.SeekPending = false;
            }
        }

        // ---- User actions: requests to the group, carried out when the server's command arrives

        public Task RequestPlayPauseAsync()
        {
            // The local player says what the user sees; asking for the opposite of it
            return _player.IsPlaying || (_appliedCommand?.Command == SyncPlayCommandType.Unpause && _prepare == null)
                ? _service.RequestPauseAsync()
                : _service.RequestUnpauseAsync();
        }

        public Task RequestSeekAsync(TimeSpan position)
        {
            if (position < TimeSpan.Zero)
            {
                position = TimeSpan.Zero;
            }

            return _service.RequestSeekAsync(position.Ticks);
        }

        // ---- Preparation: hold at a position until loaded, then tell the server

        private void BeginPrepare(long positionTicks, string reason)
        {
            _bufferingSinceLocal = null;
            _bufferingReported = false;
            _prepare = new PrepareState
            {
                Target = TimeSpan.FromTicks(Math.Max(0, positionTicks)),
                StartedLocal = DateTime.UtcNow
            };

            _logger.LogDebug("[SYNCPLAY] Preparing at {Target} ({Reason})", _prepare.Target, reason);

            if (_player.HasStarted)
            {
                _player.Pause();
            }
        }

        private void AdvancePrepare()
        {
            var prepare = _prepare;
            var timedOut = (DateTime.UtcNow - prepare.StartedLocal).TotalMilliseconds > SyncPlayConstants.PrepareTimeoutMs;

            if (!timedOut)
            {
                // A seek to where the player already is may never report completion
                if (prepare.SeekPending &&
                    (DateTime.UtcNow - prepare.SeekIssuedLocal).TotalMilliseconds > SyncPlayConstants.SeekCompletionTimeoutMs)
                {
                    prepare.SeekPending = false;
                }

                if (!_player.HasStarted || prepare.SeekPending)
                {
                    return;
                }

                if (_player.IsPlaying)
                {
                    // The stream starts itself (AutoPlay, the resume handling); the group has
                    // not started yet
                    _player.Pause();
                }

                if (_player.IsBuffering)
                {
                    return;
                }

                var offBy = (_player.Position - prepare.Target).Duration();
                if (offBy.TotalMilliseconds > SyncPlayConstants.PositionToleranceMs && prepare.SeekAttempts < 3)
                {
                    prepare.SeekAttempts++;
                    prepare.SeekIssuedLocal = DateTime.UtcNow;
                    prepare.SeekPending = !_player.SeekTo(prepare.Target);
                    return;
                }
            }
            else if (PlaylistItemId != null)
            {
                _logger.LogWarning("[SYNCPLAY] Player not ready at {Target} after {Timeout} ms; reporting ready anyway",
                    prepare.Target, SyncPlayConstants.PrepareTimeoutMs);
            }

            if (PlaylistItemId == null)
            {
                // A playback started here: Ready needs the queue entry the server has not sent yet
                return;
            }

            FinishPrepare(prepare);
        }

        private void FinishPrepare(PrepareState prepare)
        {
            _prepare = null;
            if (_player.IsPlaying)
            {
                _player.Pause();
            }

            var position = _player.Position;
            _logger.LogInformation("[SYNCPLAY] Ready at {Position}", position);
            FireAndForget(() => _service.SendReadyAsync(position.Ticks, false, PlaylistItemId.Value));

            // An Unpause that arrived while preparing, and was not overtaken by another command, is
            // carried out now, skipping ahead by the time it has been running
            if (prepare.PendingUnpause != null && ReferenceEquals(prepare.PendingUnpause, _appliedCommand))
            {
                SchedulePlay(_appliedCommand);
            }
        }

        // ---- Scheduled commands

        private void SchedulePlay(SyncPlayCommand command)
        {
            CancelScheduled();
            var playAtLocal = _service.ToLocalTime(command.When);
            var now = DateTime.UtcNow;

            if (playAtLocal > now)
            {
                _player.Pause();
                if ((_player.Position - TimeSpan.FromTicks(command.PositionTicks)).Duration().TotalMilliseconds >
                    SyncPlayConstants.PositionToleranceMs)
                {
                    _player.SeekTo(TimeSpan.FromTicks(command.PositionTicks));
                }

                _scheduledPlayAtLocal = playAtLocal;
                _settleUntilLocal = playAtLocal.AddMilliseconds(SyncPlayConstants.SyncSettleDelayMs);
                RunAt(playAtLocal, () => _player.Play());
                return;
            }

            // Already due: play from where the group is now
            var target = TimeSpan.FromTicks(command.PositionTicks) + (now - playAtLocal);
            _scheduledPlayAtLocal = now;
            _player.Play();
            if ((_player.Position - target).Duration().TotalMilliseconds > SyncPlayConstants.MinSkipToSyncDriftMs)
            {
                _player.SeekTo(target);
            }

            _settleUntilLocal = now.AddMilliseconds(SyncPlayConstants.SyncSettleDelayMs);
        }

        private void SchedulePause(SyncPlayCommand command)
        {
            CancelScheduled();
            var pauseAtLocal = _service.ToLocalTime(command.When);

            void PauseNow()
            {
                _player.Pause();
                if (_prepare == null &&
                    (_player.Position - TimeSpan.FromTicks(command.PositionTicks)).Duration().TotalMilliseconds >
                    SyncPlayConstants.PauseAlignToleranceMs)
                {
                    _player.SeekTo(TimeSpan.FromTicks(command.PositionTicks));
                }
            }

            if (pauseAtLocal > DateTime.UtcNow)
            {
                RunAt(pauseAtLocal, PauseNow);
            }
            else
            {
                PauseNow();
            }
        }

        private void RunAt(DateTime localTime, Action action)
        {
            var cts = AsyncHelper.Supersede(ref _scheduledCts);
            var token = cts.Token;
            FireAndForget(async () =>
            {
                var delay = localTime - DateTime.UtcNow;
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, token).ConfigureAwait(false);
                }

                await UiHelper.RunOnUIThreadAsync(() =>
                {
                    if (!token.IsCancellationRequested && !_disposed)
                    {
                        action();
                    }
                }, _logger).ConfigureAwait(false);
            });
        }

        private void CancelScheduled()
        {
            AsyncHelper.Cancel(ref _scheduledCts);
        }

        // ---- While the group plays

        private void TrackBuffering()
        {
            if (PlaylistItemId == null || !_player.HasStarted)
            {
                return;
            }

            var now = DateTime.UtcNow;
            if (_player.IsBuffering && _appliedCommand?.Command == SyncPlayCommandType.Unpause)
            {
                _bufferingSinceLocal ??= now;
                if (!_bufferingReported &&
                    (now - _bufferingSinceLocal.Value).TotalMilliseconds >= SyncPlayConstants.BufferingReportDelayMs)
                {
                    _bufferingReported = true;
                    var position = _player.Position;
                    _logger.LogInformation("[SYNCPLAY] Buffering at {Position}; the group waits", position);
                    FireAndForget(() => _service.SendBufferingAsync(position.Ticks, true, PlaylistItemId.Value));
                }

                return;
            }

            _bufferingSinceLocal = null;
            if (_bufferingReported && !_player.IsBuffering)
            {
                _bufferingReported = false;
                var position = _player.Position;
                _logger.LogInformation("[SYNCPLAY] Buffering over at {Position}", position);
                FireAndForget(() => _service.SendReadyAsync(position.Ticks, _player.IsPlaying, PlaylistItemId.Value));
            }
        }

        /// <summary>
        ///     The player does what the group does. Things outside SyncPlay move it (the resume
        ///     and HLS recovery handling call Play; a dialog or the Guide pauses it); the last
        ///     command wins.
        /// </summary>
        private void EnforceGroupState()
        {
            if (_appliedCommand == null || !_player.HasStarted || _bufferingReported)
            {
                return;
            }

            var now = DateTime.UtcNow;
            switch (_appliedCommand.Command)
            {
                case SyncPlayCommandType.Pause:
                    if (_player.IsPlaying && now >= _service.ToLocalTime(_appliedCommand.When))
                    {
                        _logger.LogDebug("[SYNCPLAY] Player playing while the group is paused; pausing");
                        _player.Pause();
                    }

                    break;
                case SyncPlayCommandType.Unpause:
                    var nearEnd = _player.Duration > TimeSpan.Zero && _player.Position >= _player.Duration - TimeSpan.FromSeconds(2);
                    if (!_player.IsPlaying && !_player.IsBuffering && !nearEnd && now >= _scheduledPlayAtLocal.AddMilliseconds(500))
                    {
                        _logger.LogDebug("[SYNCPLAY] Player paused while the group plays; rejoining");
                        SchedulePlay(_appliedCommand);
                    }

                    break;
            }
        }

        private void CorrectDrift()
        {
            var now = DateTime.UtcNow;
            if (_appliedCommand?.Command != SyncPlayCommandType.Unpause || now < _settleUntilLocal ||
                now < _nextDriftCheckLocal || !_player.IsPlaying || _player.IsBuffering)
            {
                return;
            }

            _nextDriftCheckLocal = now.AddMilliseconds(SyncPlayConstants.DriftCheckIntervalMs);

            var groupPosition = TimeSpan.FromTicks(_appliedCommand.PositionTicks) + (_service.ServerNow - _appliedCommand.When);
            var driftMs = (groupPosition - _player.Position).TotalMilliseconds; // positive: behind the group
            if (Math.Abs(driftMs) < SyncPlayConstants.MinSkipToSyncDriftMs)
            {
                return;
            }

            _logger.LogInformation("[SYNCPLAY] {Drift:F0} ms off; seeking to {Position}", driftMs, groupPosition);
            _player.SeekTo(groupPosition);
            _settleUntilLocal = now.AddMilliseconds(SyncPlayConstants.SyncSettleDelayMs);
        }

        private void FireAndForget(Func<Task> action)
        {
            AsyncHelper.FireAndForget(action, _logger, GetType());
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            CancelScheduled();
        }

        private sealed class PrepareState
        {
            public TimeSpan Target { get; set; }
            public DateTime StartedLocal { get; set; }
            public bool SeekPending { get; set; }
            public int SeekAttempts { get; set; }
            public DateTime SeekIssuedLocal { get; set; }
            public SyncPlayCommand PendingUnpause { get; set; }
        }
    }
}
