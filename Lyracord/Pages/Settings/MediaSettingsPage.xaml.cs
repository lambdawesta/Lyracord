using System;
using System.Linq;
using System.Threading.Tasks;
using Unicord.Universal.Models;
using Unicord.Universal.Services;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace Unicord.Universal.Pages.Settings
{
    public sealed partial class MediaSettingsPage : Page
    {
        private bool _initializing;

        public MediaSettingsPage()
        {
            InitializeComponent();
            DataContext = new MediaSettingsModel();

            _initializing = true;
            LiteModeTitle.Text = Loc.T("Media_LiteModeTitle");
            LiteModeDesc.Text = Loc.T("Media_LiteModeDesc");
            LiteModeSwitch.IsOn = LiteModeService.UserEnabled;
            CacheSectionTitle.Text = Loc.T("Media_CacheSectionTitle");
            CacheSummaryText.Text = Loc.T("Settings_CacheLoading");
            ManageCacheButton.Content = Loc.T("Media_ManageCacheButton");
            _initializing = false;

            Loaded += async (s, e) => await RefreshCacheSummaryAsync();
        }

        private async Task RefreshCacheSummaryAsync()
        {
            try
            {
                var s = await CacheManagerService.GetSummaryAsync();
                CacheSummaryText.Text = Loc.F("Cache_TotalSummary", CacheManagerService.FormatSize(s.TotalBytes), s.TotalFiles);
            }
            catch (Exception)
            {
            }
        }

        private void LiteModeSwitch_Toggled(object sender, RoutedEventArgs e)
        {
            if (_initializing)
                return;
            LiteModeService.UserEnabled = LiteModeSwitch.IsOn;
        }

        private async void ManageCacheButton_Click(object sender, RoutedEventArgs e)
        {
            if (await Dialogs.CacheManagerDialog.ShowAsync())
                await RefreshCacheSummaryAsync();
            else
                await RefreshCacheSummaryAsync();
        }

        private void ComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (DataContext is MediaSettingsModel model && e.AddedItems.FirstOrDefault() is string str)
            {
                model.Resolution = str;
            }
        }
    }
}
