using Unicord.Universal.Models.Channels;
using Unicord.Universal.Services;
using Windows.System;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Navigation;

namespace Unicord.Universal.Pages.Subpages
{
    public sealed partial class SearchPage : Page
    {
        private ChannelViewModel _channel;
        public SearchPageViewModel ViewModel { get; set; }

        public SearchPage()
        {
            this.InitializeComponent();
        }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            if (e.Parameter is ChannelViewModel channel)
            {
                _channel = channel;
                ViewModel = new SearchPageViewModel(channel);
                Root.DataContext = ViewModel;
            }
            else
            {
                _channel = null;
                ViewModel = null;
                Root.DataContext = null;
            }
        }

        private async void SearchButton_Click(object sender, RoutedEventArgs e)
        {
            ViewModel.CurrentPage = 1;
            await ViewModel.SearchAsync(SearchBox.Text);
        }

        private async void NextButton_Click(object sender, RoutedEventArgs e)
        {
            ViewModel.CurrentPage++;
            await ViewModel.SearchAsync(SearchBox.Text);
        }

        private async void PreviousButton_Click(object sender, RoutedEventArgs e)
        {
            ViewModel.CurrentPage--;
            await ViewModel.SearchAsync(SearchBox.Text);
        }

        private async void SearchBox_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.Enter)
            {
                e.Handled = true;
                ViewModel.CurrentPage = 1;
                await ViewModel.SearchAsync(SearchBox.Text);
            }
        }

        private bool _opening;
        private async void SearchResults_ItemClick(object sender, ItemClickEventArgs e)
        {
            if (_opening || !(e.ClickedItem is Models.Messages.MessageViewModel hit) || hit.Message == null)
                return;
            var client = DiscordManager.Discord;
            var search = ViewModel;
            _opening = true;
            try
            {
                if (!client.TryGetCachedChannel(hit.Message.ChannelId, out var target))
                    target = await client.GetChannelAsync(hit.Message.ChannelId);
                if (!ReferenceEquals(search, ViewModel) || !ReferenceEquals(client, DiscordManager.Discord) ||
                    Frame?.Content != this)
                    return;
                if (target == null)
                    await ChatActions.ErrorAsync("Reading_Unavailable");
                else
                    await DiscordNavigationService.GetForCurrentView().NavigateAsync(target, messageID: hit.Id);
            }
            catch (System.Exception ex)
            {
                VoiceDiagnostics.Log("Поиск: открыть сообщение", ex);
                if (ReferenceEquals(client, DiscordManager.Discord))
                    await ChatActions.ErrorAsync("Reading_Unavailable");
            }
            finally { _opening = false; }
        }

        private void CloseSearch_Click(object sender, RoutedEventArgs e)
        {
            SplitPaneService.GetForCurrentView().ToggleRightPane<SearchPage>(_channel);
        }

        private async void SearchBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
        {
            await ViewModel.SearchAsync(SearchBox.Text);
        }
    }
}
