using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DSharpPlus;
using DSharpPlus.Entities;
using Unicord.Universal.Services;
using Unicord.Universal.Utilities;
using Windows.UI;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;

namespace Unicord.Universal.Dialogs
{
    /// <summary>
    /// Metro browser for active and archived threads inside a text or announcement channel.
    /// </summary>
    internal sealed class ThreadsDialog : ContentDialog
    {
        private static bool _isOpen;

        private readonly DiscordChannel _channel;
        private readonly Button _activeTabButton;
        private readonly Button _archivedTabButton;
        private readonly TextBox _searchBox;
        private readonly TextBlock _statusText;
        private readonly TextBlock _errorText;
        private readonly ListView _list;
        private readonly TextBlock _emptyText;
        private readonly List<DiscordThreadChannel> _activeThreads = new List<DiscordThreadChannel>();
        private readonly List<DiscordThreadChannel> _archivedThreads = new List<DiscordThreadChannel>();

        private bool _showArchived;
        private bool _archivedLoaded;
        private bool _isLoadingArchived;
        private DiscordThreadChannel _selectedThread;
        private bool _openCreateAfterClose;

        private ThreadsDialog(DiscordChannel channel)
        {
            _channel = channel;

            UIUtilities.ApplyMetroDialogStyle(this, Loc.F("Threads_Title", channel.Name));

            var panel = new StackPanel();

            var tabs = new Grid { Margin = new Thickness(0, 0, 0, 10) };
            tabs.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            tabs.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            _activeTabButton = new Button
            {
                Content = Loc.T("Threads_TabActive"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Margin = new Thickness(0, 0, 4, 0),
                MinHeight = 36,
            };
            _activeTabButton.Click += (s, e) => SwitchTab(archived: false);
            Grid.SetColumn(_activeTabButton, 0);
            tabs.Children.Add(_activeTabButton);

            _archivedTabButton = new Button
            {
                Content = Loc.T("Threads_TabArchived"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Margin = new Thickness(4, 0, 0, 0),
                MinHeight = 36,
            };
            _archivedTabButton.Click += (s, e) => SwitchTab(archived: true);
            Grid.SetColumn(_archivedTabButton, 1);
            tabs.Children.Add(_archivedTabButton);
            panel.Children.Add(tabs);

            _searchBox = new TextBox
            {
                PlaceholderText = Loc.T("Threads_SearchPlaceholder"),
                BorderThickness = new Thickness(2),
                Margin = new Thickness(0, 0, 0, 8),
            };
            _searchBox.TextChanged += (s, e) => RenderList();
            panel.Children.Add(_searchBox);

            _statusText = new TextBlock
            {
                Text = Loc.T("Threads_Loading"),
                FontSize = 13,
                Opacity = 0.7,
                Margin = new Thickness(0, 0, 0, 6),
                Visibility = Visibility.Collapsed,
            };
            panel.Children.Add(_statusText);

            _errorText = new TextBlock
            {
                Foreground = new SolidColorBrush(Color.FromArgb(255, 0xE8, 0x11, 0x23)),
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 6),
                Visibility = Visibility.Collapsed,
            };
            panel.Children.Add(_errorText);

            _list = new ListView
            {
                MaxHeight = 300,
                SelectionMode = ListViewSelectionMode.None,
                IsItemClickEnabled = true,
                ItemContainerStyle = UIUtilities.CreateStretchListItemStyle(),
            };
            _list.ItemClick += OnThreadClick;
            panel.Children.Add(_list);

            _emptyText = new TextBlock
            {
                FontSize = 14,
                Opacity = 0.7,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 8, 0, 8),
                Visibility = Visibility.Collapsed,
            };
            panel.Children.Add(_emptyText);

            var canCreate = CreateThreadDialog.HasCreatePermission(channel, out _, out _);
            var buttons = new Grid { Margin = new Thickness(0, 12, 0, 4) };
            if (canCreate)
            {
                var newBtn = UIUtilities.CreateMetroDialogButton(Loc.T("Threads_New"), accent: true);
                newBtn.Margin = new Thickness(0, 0, 6, 0);
                newBtn.Click += (s, e) =>
                {
                    _openCreateAfterClose = true;
                    Hide();
                };
                AddButton(buttons, newBtn);
            }

            var closeBtn = UIUtilities.CreateMetroDialogButton(Loc.T("Common_Close"), accent: false);
            closeBtn.Margin = canCreate ? new Thickness(6, 0, 0, 0) : new Thickness(0);
            closeBtn.Click += (s, e) => Hide();
            AddButton(buttons, closeBtn);
            panel.Children.Add(buttons);

            Content = new ScrollViewer
            {
                Content = panel,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            };

            PaintTabs();
            SeedCachedActiveThreads();
            RenderList();
            _ = LoadActiveThreadsAsync();
        }

        private static void AddButton(Grid grid, Button button)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(button, grid.ColumnDefinitions.Count - 1);
            grid.Children.Add(button);
        }

        private void PaintTabs()
        {
            var accent = (Brush)Application.Current.Resources["SystemControlBackgroundAccentBrush"];
            var transparent = new SolidColorBrush(Colors.Transparent);
            var white = new SolidColorBrush(Colors.White);
            var normalFg = (Brush)Application.Current.Resources["SystemControlForegroundBaseHighBrush"];

            _activeTabButton.Background = _showArchived ? transparent : accent;
            _activeTabButton.Foreground = _showArchived ? normalFg : white;
            _archivedTabButton.Background = _showArchived ? accent : transparent;
            _archivedTabButton.Foreground = _showArchived ? white : normalFg;
        }

        private void SwitchTab(bool archived)
        {
            if (_showArchived == archived)
                return;

            _showArchived = archived;
            _errorText.Visibility = Visibility.Collapsed;
            PaintTabs();
            RenderList();

            if (archived && !_archivedLoaded && !_isLoadingArchived)
                _ = LoadArchivedThreadsAsync();
        }

        private void SeedCachedActiveThreads()
        {
            try
            {
                var cached = _channel.Threads?
                    .Where(t => t != null && t.ThreadMetadata?.IsArchived != true)
                    .OrderByDescending(t => t.LastMessageId ?? t.Id)
                    .ToList();
                if (cached != null)
                    MergeThreads(_activeThreads, cached);
            }
            catch (Exception)
            {
            }
        }

        private static void MergeThreads(List<DiscordThreadChannel> target, IEnumerable<DiscordThreadChannel> incoming)
        {
            var map = new Dictionary<ulong, DiscordThreadChannel>();
            foreach (var existing in target)
            {
                if (existing != null)
                    map[existing.Id] = existing;
            }
            if (incoming != null)
            {
                foreach (var thread in incoming)
                {
                    if (thread != null)
                        map[thread.Id] = thread;
                }
            }

            target.Clear();
            target.AddRange(map.Values);
        }

        private async Task LoadActiveThreadsAsync()
        {
            if (!_showArchived)
                _statusText.Visibility = Visibility.Visible;

            try
            {
                var res = await _channel.Guild.ListActiveThreadsAsync();
                var filtered = (res?.Threads ?? Array.Empty<DiscordThreadChannel>())
                    .Where(t => t != null && t.ParentId == _channel.Id)
                    .ToList();

                _activeThreads.Clear();
                MergeThreads(_activeThreads, filtered);
                _activeThreads.Sort((a, b) => (b.LastMessageId ?? b.Id).CompareTo(a.LastMessageId ?? a.Id));
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Ветки: активные", ex);
                if (!_showArchived && _activeThreads.Count == 0)
                {
                    _errorText.Text = Loc.T("Threads_LoadFailed");
                    _errorText.Visibility = Visibility.Visible;
                }
            }
            finally
            {
                if (!_showArchived)
                    _statusText.Visibility = Visibility.Collapsed;
                RenderList();
            }
        }

        private async Task LoadArchivedThreadsAsync()
        {
            _isLoadingArchived = true;
            if (_showArchived)
                _statusText.Visibility = Visibility.Visible;

            try
            {
                var collected = new List<DiscordThreadChannel>();

                var pub = await _channel.ListPublicArchivedThreadsAsync(limit: 25);
                if (pub?.Threads != null)
                    collected.AddRange(pub.Threads);

                try
                {
                    var joinedPriv = await _channel.ListJoinedPrivateArchivedThreadsAsync(limit: 25);
                    if (joinedPriv?.Threads != null)
                        collected.AddRange(joinedPriv.Threads);
                }
                catch (Exception)
                {
                }

                try
                {
                    var member = _channel.Guild?.CurrentMember;
                    if (member != null && (member.IsOwner || _channel.PermissionsFor(member).HasPermission(Permissions.ManageThreads)))
                    {
                        var priv = await _channel.ListPrivateArchivedThreadsAsync(limit: 25);
                        if (priv?.Threads != null)
                            collected.AddRange(priv.Threads);
                    }
                }
                catch (Exception)
                {
                }

                MergeThreads(_archivedThreads, collected);
                _archivedThreads.Sort((a, b) =>
                {
                    var ta = a.ThreadMetadata?.ArchiveTimestamp?.ToUnixTimeSeconds() ?? 0;
                    var tb = b.ThreadMetadata?.ArchiveTimestamp?.ToUnixTimeSeconds() ?? 0;
                    var cmp = tb.CompareTo(ta);
                    return cmp != 0 ? cmp : (b.LastMessageId ?? b.Id).CompareTo(a.LastMessageId ?? a.Id);
                });
                _archivedLoaded = true;
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Ветки: архивные", ex);
                if (_showArchived && _archivedThreads.Count == 0)
                {
                    _errorText.Text = Loc.T("Threads_LoadFailed");
                    _errorText.Visibility = Visibility.Visible;
                }
            }
            finally
            {
                _isLoadingArchived = false;
                if (_showArchived)
                    _statusText.Visibility = Visibility.Collapsed;
                RenderList();
            }
        }

        private void RenderList()
        {
            _list.Items.Clear();

            var source = _showArchived ? _archivedThreads : _activeThreads;
            var query = (_searchBox.Text ?? "").Trim();

            var items = source.Where(t =>
                string.IsNullOrEmpty(query) ||
                (!string.IsNullOrEmpty(t.Name) && t.Name.IndexOf(query, StringComparison.CurrentCultureIgnoreCase) >= 0))
                .ToList();

            foreach (var thread in items)
                _list.Items.Add(CreateThreadItem(thread));

            var loadingNow = _showArchived ? _isLoadingArchived : (_statusText.Visibility == Visibility.Visible);
            if (items.Count == 0 && !loadingNow)
            {
                _emptyText.Text = Loc.T(_showArchived ? "Threads_EmptyArchived" : "Threads_EmptyActive");
                _emptyText.Visibility = Visibility.Visible;
            }
            else
            {
                _emptyText.Visibility = Visibility.Collapsed;
            }
        }

        private ListViewItem CreateThreadItem(DiscordThreadChannel thread)
        {
            var stack = new StackPanel { Padding = new Thickness(0, 6, 0, 6) };

            var isLocked = thread.ThreadMetadata?.IsLocked == true;
            var isPrivate = thread.Type == ChannelType.PrivateThread;
            var prefix = isPrivate || isLocked ? "🔒 " : "# ";

            stack.Children.Add(new TextBlock
            {
                Text = prefix + (thread.Name ?? ""),
                FontSize = 16,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });

            var parts = new List<string>();
            if (thread.MessageCount.HasValue)
                parts.Add(Loc.F("Threads_MessagesCount", thread.MessageCount.Value));
            if (thread.CurrentMember != null)
                parts.Add(Loc.T("Threads_StatusJoined"));
            if (isLocked)
                parts.Add(Loc.T("Threads_StatusLocked"));
            if (thread.ThreadMetadata?.IsArchived == true)
                parts.Add(Loc.T("Threads_StatusArchived"));

            if (parts.Count > 0)
            {
                stack.Children.Add(new TextBlock
                {
                    Text = string.Join(" · ", parts),
                    FontSize = 12,
                    Opacity = 0.65,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });
            }

            return new ListViewItem
            {
                Content = stack,
                Tag = thread,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
            };
        }

        private void OnThreadClick(object sender, ItemClickEventArgs e)
        {
            if (e.ClickedItem is DiscordThreadChannel direct)
            {
                _selectedThread = direct;
                Hide();
                return;
            }

            if (e.ClickedItem is ListViewItem clickedItem && clickedItem.Tag is DiscordThreadChannel tagged)
            {
                _selectedThread = tagged;
                Hide();
                return;
            }

            foreach (var obj in _list.Items)
            {
                if (obj is ListViewItem item && ReferenceEquals(item.Content, e.ClickedItem) && item.Tag is DiscordThreadChannel t)
                {
                    _selectedThread = t;
                    Hide();
                    return;
                }
            }
        }

        public static async Task ShowAsync(DiscordChannel channel)
        {
            if (_isOpen || channel == null || channel.Guild == null)
                return;
            if (channel.Type != ChannelType.Text && channel.Type != ChannelType.Announcement)
                return;

            DiscordThreadChannel selected = null;
            bool openCreate = false;

            _isOpen = true;
            try
            {
                var dlg = new ThreadsDialog(channel);
                await ((ContentDialog)dlg).ShowAsync();
                selected = dlg._selectedThread;
                openCreate = dlg._openCreateAfterClose;
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Ветки: диалог", ex);
            }
            finally
            {
                _isOpen = false;
            }

            if (selected != null)
            {
                try
                {
                    await DiscordNavigationService.GetForCurrentView().NavigateAsync(selected);
                }
                catch (Exception ex)
                {
                    VoiceDiagnostics.Log("Ветки: переход", ex);
                }
            }
            else if (openCreate)
            {
                await CreateThreadDialog.ShowForChannelAsync(channel);
            }
        }
    }
}
