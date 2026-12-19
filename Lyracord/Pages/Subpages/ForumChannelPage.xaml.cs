using System;
using DSharpPlus;
using DSharpPlus.Entities;
using Microsoft.Toolkit.Uwp.UI.Animations;
using Unicord.Universal.Behaviours;
using Unicord.Universal.Models.Channels;
using Unicord.Universal.Services;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Navigation;

// The Blank Page item template is documented at https://go.microsoft.com/fwlink/?LinkId=234238

namespace Unicord.Universal.Pages.Subpages
{
    /// <summary>
    /// An empty page that can be used on its own or navigated to within a Frame.
    /// </summary>
    public sealed partial class ForumChannelPage : Page
    {
        public ForumChannelViewModel ViewModel
        {
            get { return (ForumChannelViewModel)GetValue(ViewModelProperty); }
            set { SetValue(ViewModelProperty, value); }
        }

        public static readonly DependencyProperty ViewModelProperty =
            DependencyProperty.Register("ViewModel", typeof(ForumChannelViewModel), typeof(ForumChannelPage), new PropertyMetadata(null));

        public ForumChannelPage()
        {
            this.InitializeComponent();


        }

        protected override async void OnNavigatedTo(NavigationEventArgs e)
        {
            if (e.Parameter is not DiscordForumChannel forum)
                return;

            ViewModel = new ForumChannelViewModel(forum.Id);
            NewPostButton.Visibility = forum.CurrentPermissions.HasPermission(DSharpPlus.Permissions.SendMessages)
                ? Visibility.Visible
                : Visibility.Collapsed;
            BuildFilters(forum);
            await ViewModel.LoadPostData();
        }

        /// <summary>
        /// Metro filter row, like a Pivot header: the two sort orders as words (the active one white, the other grey),
        /// then one word per tag (selected tags in the accent colour; posts with any of them are listed).
        /// </summary>
        private void BuildFilters(DiscordForumChannel forum)
        {
            FilterPanel.Children.Clear();

            Windows.UI.Xaml.Media.Brush Res(string key, Windows.UI.Color fallback)
                => Application.Current.Resources.TryGetValue(key, out var value) && value is Windows.UI.Xaml.Media.Brush brush
                    ? brush
                    : new Windows.UI.Xaml.Media.SolidColorBrush(fallback);
            var white = Res("SystemControlForegroundBaseHighBrush", Windows.UI.Colors.White);
            var grey = Res("ApplicationSecondaryForegroundThemeBrush", Windows.UI.Colors.Gray);
            var accent = Res("SystemControlForegroundAccentBrush", (Windows.UI.Color)Application.Current.Resources["SystemAccentColor"]);

            Button Word(string text)
                => new Button
                {
                    Content = text,
                    FontFamily = new Windows.UI.Xaml.Media.FontFamily("Segoe UI"),
                    FontSize = 20,
                    FontWeight = Windows.UI.Text.FontWeights.SemiLight,
                    Background = new Windows.UI.Xaml.Media.SolidColorBrush(Windows.UI.Colors.Transparent),
                    BorderThickness = new Thickness(0),
                    Padding = new Thickness(0),
                    Margin = new Thickness(0, 0, 18, 0),
                    MinHeight = 0,
                    MinWidth = 0,
                };

            var activity = Word(Loc.T("Forum_PivotActivity"));
            var newest = Word(Loc.T("Forum_PivotNewest"));
            void PaintSort()
            {
                activity.Foreground = ViewModel.SortByCreation ? grey : white;
                newest.Foreground = ViewModel.SortByCreation ? white : grey;
            }
            void SetSort(bool byCreation)
            {
                if (ViewModel.SortByCreation == byCreation)
                    return;
                ViewModel.SortByCreation = byCreation;
                PaintSort();
                ViewModel.ReloadPosts();
            }
            activity.Click += (s, e) => SetSort(false);
            newest.Click += (s, e) => SetSort(true);
            PaintSort();
            FilterPanel.Children.Add(activity);
            FilterPanel.Children.Add(newest);

            foreach (var tag in forum.AvailableTags ?? Array.Empty<DiscordForumTag>())
            {
                if (tag == null)
                    continue;
                var word = Word((tag.EmojiId == null && !string.IsNullOrEmpty(tag.EmojiName) ? tag.EmojiName + " " : "") + tag.Name.ToLowerInvariant());
                word.Foreground = grey;
                var id = tag.Id;
                word.Click += (s, e) =>
                {
                    if (ViewModel.TagFilter.Remove(id))
                    {
                        word.Foreground = grey;
                    }
                    else
                    {
                        // white like the active sort word: the accent can be grey (it is on the test phone)
                        ViewModel.TagFilter.Add(id);
                        word.Foreground = white;
                    }
                    ViewModel.ReloadPosts();
                };
                FilterPanel.Children.Add(word);
            }
        }

        private async void NewPost_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var dialog = new Dialogs.CreateForumPostDialog(ViewModel.ForumChannel);
                await dialog.ShowAsync();
                var post = dialog.Result;
                if (post?.Channel == null)
                    return;

                ViewModel.ForumThreads.Insert(0, new ForumThreadViewModel(post.Channel, post.Message, ViewModel));
                await DiscordNavigationService.GetForCurrentView().NavigateAsync(post.Channel);
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Форум: новый пост", ex);
            }
        }

        private ForumThreadViewModel _reactionTarget;

        /// <summary>Any emoji as a reaction on a post (its first message), like the official client.</summary>
        private void AddReaction_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement button || button.DataContext is not ForumThreadViewModel post || post.FirstMessage == null)
                return;
            _reactionTarget = post;
            ReactionPicker.Load();
            ReactionFlyout.ShowAt(button);
        }

        private void ReactionPicker_EmojiPicked(object sender, Models.Emoji.EmojiViewModel e)
        {
            try
            {
                _reactionTarget?.FirstMessage?.ReactCommand.Execute(e);
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Форум: реакция", ex);
            }
            _reactionTarget = null;
            ReactionFlyout.Hide();
        }

        private async void ChannelsGrid_ItemClick(object sender, ItemClickEventArgs e)
        {
            if (e.ClickedItem is ForumThreadViewModel vm)
            {
                await DiscordNavigationService.GetForCurrentView()
                    .NavigateAsync(vm.Channel);
            }
        }
    }
}
