using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Unicord.Universal.Models;
using Unicord.Universal.Services;
using Unicord.Universal.Utilities;
using Windows.UI.Input;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Navigation;

namespace Unicord.Universal.Pages
{
    public sealed partial class ActivityPage : Page
    {
        private int _revision;
        private ulong _owner;
        private bool _visible;
        private bool _opening;
        private MenuFlyout _menu;
        private readonly List<(ActivityChat Chat, Stopwatch Age)> _deleted =
            new List<(ActivityChat, Stopwatch)>();
        private readonly DispatcherTimer _undoTimer = new DispatcherTimer();

        public ActivityPage()
        {
            InitializeComponent();
            foreach (var list in new[] { UnreadList, FavoritesList, DraftsList })
                list.ItemContainerStyle = UIUtilities.CreateStretchListItemStyle();
            var label = Loc.T("Mentions_Refresh");
            ToolTipService.SetToolTip(RefreshButton, label);
            Windows.UI.Xaml.Automation.AutomationProperties.SetName(RefreshButton, label);
            _undoTimer.Tick += (s, e) => DisplayUndo();
            ChatActivity.Watch(this, (client, ids) => Refresh(), refreshOnReady: true);
            Loaded += (s, e) => StartUpdates();
            Unloaded += (s, e) => StopUpdates();
        }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            MetroTransitions.PageIn(this, e.NavigationMode);
        }

        private void StartUpdates()
        {
            if (_visible)
                return;
            _visible = true;
            if (_owner != ChatLibrary.Account)
            {
                _owner = ChatLibrary.Account;
                _deleted.Clear();
                Sections.SelectedIndex = 0;
            }
            Window.Current.VisibilityChanged += VisibilityChanged;
            DisplayUndo();
            Refresh();
        }

        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            StopUpdates();
            base.OnNavigatedFrom(e);
        }

        private void StopUpdates()
        {
            if (!_visible)
                return;
            _visible = false;
            _revision++;
            _menu?.Hide();
            _menu = null;
            Window.Current.VisibilityChanged -= VisibilityChanged;
            Clear();
        }

        private void VisibilityChanged(object sender, Windows.UI.Core.VisibilityChangedEventArgs args)
        {
            if (!args.Visible)
            {
                _revision++;
                return;
            }
            DisplayUndo();
            Refresh();
        }

        private void Clear()
        {
            UnreadList.ItemsSource = FavoritesList.ItemsSource = DraftsList.ItemsSource = null;
            UnreadEmpty.Visibility = FavoritesEmpty.Visibility = DraftsEmpty.Visibility = Visibility.Collapsed;
            ActivitySpinner.IsActive = false;
            ActivitySpinner.Visibility = Visibility.Collapsed;
        }

        private void Refresh_Click(object sender, RoutedEventArgs e) => Refresh();

        private async void Refresh()
        {
            var client = DiscordManager.Discord;
            if (!_visible || client == null || !Window.Current.Visible)
                return;
            if (_owner != ChatLibrary.Account)
            {
                Clear();
                _owner = ChatLibrary.Account;
                _deleted.Clear();
                Sections.SelectedIndex = 0;
                DisplayUndo();
            }
            var owner = _owner;
            if (owner == 0)
                return;
            var revision = ++_revision;
            if (UnreadList.ItemsSource == null && !ActivitySpinner.IsActive)
            {
                ActivitySpinner.Visibility = Visibility.Visible;
                ActivitySpinner.IsActive = true;
            }

            try
            {
                var snapshot = await Task.Run(() => ActivityIndex.Build(client, owner, false));
                if (!_visible || _revision != revision || !ChatLibrary.IsCurrent(owner) ||
                    !ReferenceEquals(client, DiscordManager.Discord))
                    return;
                Show(UnreadList, UnreadEmpty, snapshot.Unread);
                Show(FavoritesList, FavoritesEmpty, snapshot.Favorites);
                Show(DraftsList, DraftsEmpty, snapshot.Drafts);
            }
            catch (Exception ex)
            {
                if (!_visible || _revision != revision || !ChatLibrary.IsCurrent(owner) ||
                    !ReferenceEquals(client, DiscordManager.Discord))
                    return;
                VoiceDiagnostics.Log("Активность: загрузка", ex);
                await ChatActions.ErrorAsync("Activity_Failed");
            }
            finally
            {
                if (_revision == revision)
                {
                    ActivitySpinner.IsActive = false;
                    ActivitySpinner.Visibility = Visibility.Collapsed;
                }
            }
        }

        private static void Show(ListView list, TextBlock empty, List<ActivityChat> items)
        {
            // Avoid jumping back to the top of an unchanged tab on every read-state update.
            if (list.ItemsSource is List<ActivityChat> old && old.Count == items.Count &&
                old.Zip(items, (a, b) => a.ChannelId == b.ChannelId && a.Mentions == b.Mentions &&
                    a.Name == b.Name && a.Context == b.Context && a.Pinned == b.Pinned &&
                    a.Unread == b.Unread && a.Muted == b.Muted && a.Draft == b.Draft).All(equal => equal))
                return;
            list.ItemsSource = items;
            empty.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private async void Open_Click(object sender, RoutedEventArgs e)
        {
            if (_opening || _menu != null || !((sender as FrameworkElement)?.DataContext is ActivityChat chat))
                return;
            _opening = true;
            try { await ChatActions.OpenAsync(this, chat); }
            finally { _opening = false; }
        }

        private void Row_Holding(object sender, HoldingRoutedEventArgs e)
        {
            if (e.HoldingState != HoldingState.Started)
                return;
            e.Handled = true;
            ShowMenu(sender as FrameworkElement);
        }

        private void Row_RightTapped(object sender, RightTappedRoutedEventArgs e)
        {
            e.Handled = true;
            ShowMenu(sender as FrameworkElement);
        }

        private void Actions_Click(object sender, RoutedEventArgs e) => ShowMenu(sender as FrameworkElement);

        private void ShowMenu(FrameworkElement anchor)
        {
            if (_menu != null || !(anchor?.DataContext is ActivityChat chat) || !ChatLibrary.IsCurrent(chat.Account))
                return;
            var menu = new MenuFlyout();
            if (chat.Draft != null)
                menu.Items.Add(ChatActions.Item("Activity_Delete", "\uE74D", () => RemoveDraft(chat)));
            ChatActions.Add(menu.Items, chat.ChannelId, Refresh);
            if (menu.Items.Count == 0)
                return;
            menu.Closed += (s, e) => { if (_menu == menu) _menu = null; };
            _menu = menu;
            menu.ShowAt(anchor);
        }

        private async void RemoveDraft(ActivityChat chat)
        {
            if (!_visible || !ChatLibrary.IsCurrent(chat.Account))
                return;
            if (!ChannelDrafts.Remove(chat.Account, chat.Draft))
            {
                await ChatActions.ErrorAsync("Activity_DraftChanged");
                Refresh();
                return;
            }
            _deleted.Add((chat, Stopwatch.StartNew()));
            DisplayUndo();
            Refresh();
        }

        private static readonly TimeSpan UndoWindow = TimeSpan.FromSeconds(5);

        private void DisplayUndo()
        {
            _undoTimer.Stop();
            _deleted.RemoveAll(item => !ChatLibrary.IsCurrent(item.Chat.Account) || item.Age.Elapsed >= UndoWindow);
            if (_deleted.Count == 0)
            {
                UndoPanel.Visibility = Visibility.Collapsed;
                UndoLabel.Text = "";
                return;
            }
            var pending = _deleted[_deleted.Count - 1];
            UndoLabel.Text = Loc.F("Activity_Removed", pending.Chat.Name);
            UndoPanel.Visibility = Visibility.Visible;
            _undoTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(1, (UndoWindow - _deleted[0].Age.Elapsed).TotalMilliseconds));
            _undoTimer.Start();
        }

        private async void Undo_Click(object sender, RoutedEventArgs e)
        {
            if (_deleted.Count == 0)
                return;
            var pending = _deleted[_deleted.Count - 1];
            _deleted.RemoveAt(_deleted.Count - 1);
            DisplayUndo();
            if (pending.Age.Elapsed >= UndoWindow || !ChatLibrary.IsCurrent(pending.Chat.Account))
                return;
            if (!ChannelDrafts.Restore(pending.Chat.Account, pending.Chat.Draft))
                await ChatActions.ErrorAsync("Activity_DraftChanged");
            Refresh();
        }
    }
}
