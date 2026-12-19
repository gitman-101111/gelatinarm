using System;
using System.Threading.Tasks;
using Windows.UI.Xaml.Controls;
using Gelatinarm.Shared.Base;

namespace Gelatinarm.SyncPlay
{
    public sealed partial class SyncPlayPage : BasePage
    {
        public SyncPlayPage() : base(typeof(SyncPlayPage))
        {
            InitializeComponent();
        }

        protected override Type ViewModelType => typeof(SyncPlayViewModel);
        public new SyncPlayViewModel ViewModel => (SyncPlayViewModel)base.ViewModel;

        protected override Task RefreshDataAsync(bool forceRefresh)
        {
            return ViewModel.LoadDataAsync(true);
        }

        private void GroupsList_ItemClick(object sender, ItemClickEventArgs e)
        {
            if (e.ClickedItem is SyncPlayGroupListItem group)
            {
                FireAndForget(() => ViewModel.JoinGroupAsync(group));
            }
        }

        protected override void CleanupResources()
        {
            // The view model listens to the SyncPlay service, a singleton that would keep it
            ViewModel?.Dispose();
            base.CleanupResources();
        }
    }
}
