using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Windows.Media.Playback;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Gelatinarm.SyncPlay;
using Microsoft.Extensions.Logging;

namespace Gelatinarm.Player
{
    /// <summary>
    ///     The player in a SyncPlay group. Transport actions become requests to the group; the
    ///     controller carries out what the group decides.
    /// </summary>
    public partial class MediaPlayerViewModel : ISyncPlayPlayer
    {
        private readonly ISyncPlayService _syncPlayService = GetRequiredService<ISyncPlayService>();
        private SyncPlayPlaybackController _syncPlay;

        [ObservableProperty] private bool _isSyncPlayActive;

        [ObservableProperty] private string _syncPlayStatusText;

        // The SyncPlay flyout: the group, its members, and what can be done from the player
        [ObservableProperty] private string _syncPlayGroupName;

        [ObservableProperty] private string _syncPlayStateText;

        [ObservableProperty] private string _syncPlayParticipantsText;

        private bool IsInSyncPlay => _syncPlay != null && _syncPlayService.IsInGroup;

        private void StartSyncPlay(MediaPlaybackParams playbackParams)
        {
            if (!_syncPlayService.IsInGroup || playbackParams.Item?.Id == null)
            {
                return;
            }

            _syncPlay = new SyncPlayPlaybackController(_syncPlayService, this, Logger, playbackParams.Item.Id.Value,
                playbackParams.SyncPlayPlaylistItemId, playbackParams.StartPositionTicks ?? 0);
            _syncPlayService.GroupChanged += OnSyncPlayGroupChanged;
            _syncPlayService.AttachController(_syncPlay);
            UpdateSyncPlayStatus();

            if (playbackParams.SyncPlayPlaylistItemId != null)
            {
                return;
            }

            // Started on this console while in a group: the group plays it, this player
            // included, once everyone has loaded it
            var itemId = playbackParams.Item.Id.Value;
            var itemIds = playbackParams.QueueItems?.Where(item => item?.Id != null).Select(item => item.Id.Value).ToList()
                          ?? new List<Guid>();
            var index = playbackParams.StartIndex >= 0 && playbackParams.StartIndex < itemIds.Count &&
                        itemIds[playbackParams.StartIndex] == itemId
                ? playbackParams.StartIndex
                : itemIds.IndexOf(itemId);
            if (index < 0)
            {
                itemIds = new List<Guid> { itemId };
                index = 0;
            }

            Logger.LogInformation("[SYNCPLAY] Asking the group to play {ItemName}", playbackParams.Item.Name);
            var startTicks = playbackParams.StartPositionTicks ?? 0;
            FireAndForget(() => _syncPlayService.RequestNewQueueAsync(itemIds, index, startTicks));
        }

        private void StopSyncPlay()
        {
            var controller = _syncPlay;
            if (controller == null)
            {
                return;
            }

            _syncPlay = null;
            _syncPlayService.GroupChanged -= OnSyncPlayGroupChanged;
            _syncPlayService.DetachController(controller);
            controller.Dispose();
        }

        /// <summary>
        ///     Leaves the group from the player. Playback carries on here, alone.
        /// </summary>
        [RelayCommand]
        private Task LeaveSyncPlayGroupAsync()
        {
            return IsInSyncPlay ? _syncPlayService.LeaveGroupAsync() : Task.CompletedTask;
        }

        /// <summary>
        ///     Next, by hand or at the end of an item. In a group, every member reaches the end at
        ///     once: only the group's own next entry is asked for then, since the server takes that
        ///     request once; a new queue is asked for only by hand.
        /// </summary>
        private async Task AdvanceToNextAsync(bool userInitiated)
        {
            if (!IsInSyncPlay)
            {
                await _mediaNavigationService.NavigateToNextAsync();
                return;
            }

            var playlistItemId = _syncPlay.PlaylistItemId;
            if (_syncPlayService.PlayQueue?.HasNextItem == true && playlistItemId.HasValue)
            {
                await _syncPlayService.RequestNextItemAsync(playlistItemId.Value);
                return;
            }

            if (!userInitiated)
            {
                return;
            }

            var next = await _mediaNavigationService.GetNextEpisodeAsync();
            if (next?.Id != null)
            {
                await _syncPlayService.RequestNewQueueAsync(new[] { next.Id.Value }, 0, 0);
            }
        }

        private Task EndOfItemInGroupAsync()
        {
            if (_hasAutoPlayedNext)
            {
                return Task.CompletedTask;
            }

            var playlistItemId = _syncPlay.PlaylistItemId;
            if (_syncPlayService.PlayQueue?.HasNextItem == true && playlistItemId.HasValue)
            {
                _hasAutoPlayedNext = true;
                return _syncPlayService.RequestNextItemAsync(playlistItemId.Value);
            }

            return LeavePlayerAsync();
        }

        private bool TryRequestGroupSeek(TimeSpan target)
        {
            if (!IsInSyncPlay)
            {
                return false;
            }

            var duration = GetMetadataDuration();
            if (duration > TimeSpan.Zero && target > duration)
            {
                target = duration;
            }

            FireAndForget(() => _syncPlay.RequestSeekAsync(target));
            return true;
        }

        private void OnSyncPlayGroupChanged(object sender, EventArgs e)
        {
            FireAndForget(() => RunOnUIThreadAsync(UpdateSyncPlayStatus));
        }

        private void UpdateSyncPlayStatus()
        {
            if (_isDisposed)
            {
                return;
            }

            var active = IsInSyncPlay;
            IsSyncPlayActive = active;
            if (!active)
            {
                SyncPlayStatusText = null;
                return;
            }

            var groupName = _syncPlayService.GroupName;
            var waiting = _syncPlayService.GroupState == SyncPlayGroupState.Waiting;
            SyncPlayStatusText = waiting ? $"SyncPlay: {groupName} · waiting for everyone" : $"SyncPlay: {groupName}";

            SyncPlayGroupName = groupName;
            SyncPlayStateText = _syncPlayService.GroupState switch
            {
                SyncPlayGroupState.Playing => "Playing",
                SyncPlayGroupState.Paused => "Paused",
                SyncPlayGroupState.Waiting => "Waiting for everyone to be ready",
                _ => "Idle"
            };

            var members = _syncPlayService.Participants;
            SyncPlayParticipantsText = members.Count == 0 ? null : "With " + string.Join(", ", members);

            if (_syncPlayService.PlayQueue?.HasNextItem == true)
            {
                IsNextEpisodeAvailable = true;
            }
        }

        // ---- ISyncPlayPlayer, called by the controller on the UI thread

        bool ISyncPlayPlayer.HasStarted => _hasVideoStarted && !_resumeAttemptInProgress;

        bool ISyncPlayPlayer.IsBuffering
        {
            get
            {
                var state = ReadPlaybackState();
                return state == MediaPlaybackState.Buffering || state == MediaPlaybackState.Opening;
            }
        }

        bool ISyncPlayPlayer.IsPlaying => ReadPlaybackState() == MediaPlaybackState.Playing;

        TimeSpan ISyncPlayPlayer.Position => GetCurrentPlaybackPosition();

        TimeSpan ISyncPlayPlayer.Duration => Duration;

        void ISyncPlayPlayer.Play()
        {
            Player?.Play();
        }

        void ISyncPlayPlayer.Pause()
        {
            Player?.Pause();
        }

        bool ISyncPlayPlayer.SeekTo(TimeSpan position)
        {
            var session = Player?.PlaybackSession;
            if (session == null)
            {
                return false;
            }

            var duration = GetMetadataDuration();
            if (duration > TimeSpan.Zero && position > duration)
            {
                position = duration;
            }

            CancelResumeForUserSeek("SyncPlay seek");

            // An HLS stream holds one transcode: a jump before its start, or far from where it
            // is, reopens it at the target (as the skip buttons' long jumps do)
            var offset = _playbackControlService.HlsManifestOffset;
            if (_sessionState.IsHlsStream &&
                (position < offset ||
                 (position - GetCurrentPlaybackPosition()).Duration().TotalSeconds >= SyncPlayConstants.HlsRestartSeekThresholdSeconds))
            {
                Logger.LogInformation("[SYNCPLAY] Reopening the stream at {Position}", position);
                FireAndForget(() => RestartStreamAsync("SyncPlay seek", position));
                return true;
            }

            NoteSeekStarted("SyncPlay");
            var playerPosition = position - offset;
            session.Position = playerPosition < TimeSpan.Zero ? TimeSpan.Zero : playerPosition;
            return false;
        }

        void ISyncPlayPlayer.LeaveForGroupStop()
        {
            Logger.LogInformation("[SYNCPLAY] The group stopped playback");
            FireAndForget(LeavePlayerAsync);
        }

        private MediaPlaybackState? ReadPlaybackState()
        {
            try
            {
                return Player?.PlaybackSession?.PlaybackState;
            }
            catch (Exception ex)
            {
                // A closed player's session throws from every property
                Logger.LogDebug(ex, "[SYNCPLAY] Playback state unavailable");
                return null;
            }
        }
    }
}
