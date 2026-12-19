using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.UI.Xaml.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Gelatinarm.Shared.Base;
using Gelatinarm.Shared.Ui;
using Gelatinarm.SignIn;
using Jellyfin.Sdk.Generated.Models;
using Microsoft.Extensions.Logging;

namespace Gelatinarm.SyncPlay
{
    public partial class SyncPlayViewModel : BaseViewModel
    {
        private readonly ISyncPlayService _syncPlayService;

        // User name to picture, for the users that have one; null until asked for
        private IReadOnlyDictionary<string, string> _userImageUrls;

        [ObservableProperty] private bool _isInGroup;
        [ObservableProperty] private string _groupName;
        [ObservableProperty] private string _groupDetails;
        [ObservableProperty] private bool _canRejoin;
        [ObservableProperty] private bool _hasNoGroups;
        [ObservableProperty] private string _statusMessage;
        [ObservableProperty] private string _newGroupName;
        [ObservableProperty] private bool _isBusy;
        [ObservableProperty] private bool _canCreateGroup;

        public SyncPlayViewModel(ISyncPlayService syncPlayService, IAuthenticationService authService,
            ILogger<SyncPlayViewModel> logger) : base(logger)
        {
            _syncPlayService = syncPlayService;
            _syncPlayService.GroupChanged += OnGroupChanged;

            // Joining is open to both levels of access; creating only to the higher one
            CanCreateGroup = authService.SyncPlayAccess == UserPolicy_SyncPlayAccess.CreateAndJoinGroups;

            var username = authService.GetSavedProfiles().FirstOrDefault(p => p.UserId == authService.UserId)?.Username;
            NewGroupName = string.IsNullOrEmpty(username) ? "Watch party" : $"{username}'s group";

            UpdateGroupState();
        }

        public ObservableCollection<SyncPlayGroupListItem> Groups { get; } = new();

        public ObservableCollection<SyncPlayMember> Members { get; } = new();

        protected override async Task LoadDataCoreAsync(CancellationToken cancellationToken)
        {
            await RunOnUIThreadAsync(UpdateGroupState);
            if (_syncPlayService.IsInGroup)
            {
                return;
            }

            var groups = await _syncPlayService.GetGroupsAsync(cancellationToken).ConfigureAwait(false);
            await RunOnUIThreadAsync(() =>
            {
                Groups.ReplaceAll(groups.Where(g => g?.GroupId != null).Select(g => new SyncPlayGroupListItem(g)));
                HasNoGroups = Groups.Count == 0;
            });
        }

        [RelayCommand]
        private Task ReloadAsync()
        {
            return LoadDataAsync(true);
        }

        [RelayCommand]
        private Task CreateGroupAsync()
        {
            var name = string.IsNullOrWhiteSpace(NewGroupName) ? "Watch party" : NewGroupName.Trim();
            return RunBusyAsync(() => _syncPlayService.CreateGroupAsync(name));
        }

        public Task JoinGroupAsync(SyncPlayGroupListItem group)
        {
            return group == null ? Task.CompletedTask : RunBusyAsync(() => _syncPlayService.JoinGroupAsync(group.GroupId));
        }

        [RelayCommand]
        private Task LeaveGroupAsync()
        {
            return RunBusyAsync(async () =>
            {
                await _syncPlayService.LeaveGroupAsync();
                return null;
            });
        }

        [RelayCommand]
        private Task RejoinAsync()
        {
            return RunBusyAsync(async () =>
            {
                await _syncPlayService.ResumeGroupPlaybackAsync();
                return null;
            });
        }

        /// <summary>
        ///     Runs an action taken on this page. Its failure shows here, under the action; what the
        ///     group does afterwards arrives as a toast.
        /// </summary>
        private async Task RunBusyAsync(Func<Task<string>> action)
        {
            if (IsBusy)
            {
                return;
            }

            IsBusy = true;
            StatusMessage = null;
            try
            {
                StatusMessage = await action();
            }
            catch (Exception ex)
            {
                await ErrorHandler.HandleErrorAsync(ex, CreateErrorContext("SyncPlayAction"), false);
            }
            finally
            {
                IsBusy = false;
            }

            // Out of a group again (left, or refused): the list is worth showing fresh
            if (!_syncPlayService.IsInGroup)
            {
                await LoadDataAsync(true);
            }
        }

        private void UpdateGroupState()
        {
            IsInGroup = _syncPlayService.IsInGroup;
            if (!IsInGroup)
            {
                GroupName = null;
                GroupDetails = null;
                Members.Clear();
                _userImageUrls = null;
                CanRejoin = false;
                return;
            }

            GroupName = _syncPlayService.GroupName;
            GroupDetails = _syncPlayService.GroupState switch
            {
                SyncPlayGroupState.Playing => "Playing",
                SyncPlayGroupState.Paused => "Paused",
                SyncPlayGroupState.Waiting => "Waiting for everyone to be ready",
                _ => "Nothing playing. Play something and the whole group watches it."
            };

            UpdateMembers(_syncPlayService.Participants);

            CanRejoin = !_syncPlayService.IsFollowingGroupPlayback && _syncPlayService.PlayQueue?.PlayingItem != null;
        }

        private void UpdateMembers(IReadOnlyList<string> names)
        {
            if (names.SequenceEqual(Members.Select(m => m.Name)))
            {
                return;
            }

            Members.ReplaceAll(names.Select(name => new SyncPlayMember(name)));

            // The pictures already known show at once; someone new may have one not asked for yet
            ApplyAvatars();
            FireAndForget(LoadAvatarsAsync);
        }

        private async Task LoadAvatarsAsync()
        {
            var urls = await _syncPlayService.GetUserImageUrlsAsync().ConfigureAwait(false);
            await RunOnUIThreadAsync(() =>
            {
                if (!IsInGroup)
                {
                    return;
                }

                _userImageUrls = urls;
                ApplyAvatars();
            });
        }

        private void ApplyAvatars()
        {
            if (_userImageUrls == null)
            {
                return;
            }

            foreach (var member in Members)
            {
                if (member.Avatar != null || !_userImageUrls.TryGetValue(member.Name, out var url))
                {
                    continue;
                }

                // No server-side resizing on /UserImage - decode at display size instead
                var image = new BitmapImage(new Uri(url)) { DecodePixelWidth = 96 };
                image.ImageFailed += (_, args) =>
                {
                    Logger.LogDebug("Avatar for {Username} did not load: {Message}", member.Name, args.ErrorMessage);
                    member.Avatar = null;
                };
                member.Avatar = image;
            }
        }

        private void OnGroupChanged(object sender, EventArgs e)
        {
            FireAndForget(() => RunOnUIThreadAsync(UpdateGroupState));
        }

        protected override void DisposeManaged()
        {
            _syncPlayService.GroupChanged -= OnGroupChanged;
            base.DisposeManaged();
        }
    }
}
