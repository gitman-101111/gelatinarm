using Windows.UI.Xaml.Media;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Gelatinarm.SyncPlay
{
    /// <summary>
    ///     A member of the group, as the SyncPlay page shows it. The server names its members
    ///     and nothing more; the picture is looked up by that name.
    /// </summary>
    public partial class SyncPlayMember : ObservableObject
    {
        // PersonPicture shows the initials while this is null; a picture that failed to load
        // leaves the circle empty, so a failed load clears it
        [ObservableProperty] private ImageSource _avatar;

        public SyncPlayMember(string name)
        {
            Name = name;
        }

        public string Name { get; }
    }
}
