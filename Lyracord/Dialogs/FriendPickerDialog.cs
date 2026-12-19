using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using DSharpPlus.Entities;
using DSharpPlus.Enums;
using Unicord.Universal.Services;
using Unicord.Universal.Utilities;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace Unicord.Universal.Dialogs
{
    /// <summary>
    /// Metro dialog for choosing one or more friends (for creating a group DM or adding members to one).
    /// </summary>
    internal sealed class FriendPickerDialog : ContentDialog
    {
        private const int MaxVisibleRows = 60;
        private static bool _isOpen;

        private sealed class FriendEntry
        {
            public DiscordUser User;
            public string DisplayName;
            public string Username;
            public string GlobalName;
        }

        private readonly int _maxCount;
        private readonly List<FriendEntry> _allFriends;
        private readonly List<DiscordUser> _selectedOrder = new List<DiscordUser>();
        private readonly HashSet<ulong> _selectedIds = new HashSet<ulong>();
        private readonly List<(CheckBox Box, FriendEntry Entry)> _visibleRows = new List<(CheckBox, FriendEntry)>();

        private readonly TextBox _searchBox;
        private readonly ScrollViewer _listScroll;
        private readonly StackPanel _rowsPanel;
        private readonly TextBlock _emptyText;
        private readonly TextBlock _counterText;
        private readonly Button _confirmButton;
        private readonly Button _cancelButton;
        private readonly DispatcherTimer _searchTimer;

        private bool _suppressEvents;
        private bool _confirmed;

        private FriendPickerDialog(
            string title,
            string confirmText,
            int maxCount,
            IEnumerable<ulong> excludeIds,
            IEnumerable<ulong> preselectedIds)
        {
            _maxCount = Math.Max(0, maxCount);
            _allFriends = LoadFriends(excludeIds);

            if (preselectedIds != null && _maxCount > 0 && _allFriends.Count > 0)
            {
                var byId = new Dictionary<ulong, DiscordUser>(_allFriends.Count);
                foreach (var entry in _allFriends)
                    byId[entry.User.Id] = entry.User;

                foreach (var id in preselectedIds)
                {
                    if (_selectedOrder.Count >= _maxCount)
                        break;
                    if (byId.TryGetValue(id, out var user) && _selectedIds.Add(id))
                        _selectedOrder.Add(user);
                }
            }

            var dialogTitle = !string.IsNullOrWhiteSpace(title) ? title : Loc.T("FriendPicker_Title");
            var actionText = !string.IsNullOrWhiteSpace(confirmText) ? confirmText : Loc.T("FriendPicker_Confirm");
            UIUtilities.ApplyMetroDialogStyle(this, dialogTitle);

            var panel = new StackPanel();

            _searchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
            _searchTimer.Tick += (s, e) =>
            {
                _searchTimer.Stop();
                RenderRows();
            };

            _searchBox = new TextBox
            {
                PlaceholderText = Loc.T("FriendPicker_SearchPlaceholder"),
                Margin = new Thickness(0, 0, 0, 8),
            };
            _searchBox.TextChanged += (s, e) =>
            {
                _searchTimer.Stop();
                _searchTimer.Start();
            };
            panel.Children.Add(_searchBox);

            _rowsPanel = new StackPanel();
            _listScroll = new ScrollViewer
            {
                Content = _rowsPanel,
                MaxHeight = 280,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            };

            _emptyText = new TextBlock
            {
                FontSize = 14,
                Opacity = 0.7,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 8, 0, 8),
                Visibility = Visibility.Collapsed,
            };

            var listHost = new Grid();
            listHost.Children.Add(_listScroll);
            listHost.Children.Add(_emptyText);
            panel.Children.Add(listHost);

            _counterText = new TextBlock
            {
                FontSize = 13,
                Opacity = 0.75,
                Margin = new Thickness(0, 8, 0, 0),
            };
            panel.Children.Add(_counterText);

            var buttons = new Grid { Margin = new Thickness(0, 14, 0, 4) };
            _confirmButton = UIUtilities.CreateMetroDialogButton(actionText, accent: true);
            _confirmButton.Margin = new Thickness(0, 0, 6, 0);
            _confirmButton.Click += (s, e) =>
            {
                if (_selectedOrder.Count == 0)
                    return;
                _confirmed = true;
                Hide();
            };
            AddButton(buttons, _confirmButton);

            _cancelButton = UIUtilities.CreateMetroDialogButton(Loc.T("FriendPicker_Cancel"), accent: false);
            _cancelButton.Margin = new Thickness(6, 0, 0, 0);
            _cancelButton.Click += (s, e) => Hide();
            AddButton(buttons, _cancelButton);
            panel.Children.Add(buttons);

            Content = new ScrollViewer
            {
                Content = panel,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            };

            Closed += (s, e) => _searchTimer.Stop();

            RenderRows();
        }

        private static void AddButton(Grid grid, Button button)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(button, grid.ColumnDefinitions.Count - 1);
            grid.Children.Add(button);
        }

        private static List<FriendEntry> LoadFriends(IEnumerable<ulong> excludeIds)
        {
            var exclude = excludeIds != null ? new HashSet<ulong>(excludeIds) : null;
            var friends = new List<FriendEntry>();
            var seen = new HashSet<ulong>();

            try
            {
                var rels = DiscordManager.Discord?.Relationships?.Values.ToArray();
                if (rels != null)
                {
                    foreach (var rel in rels)
                    {
                        if (rel == null || rel.RelationshipType != DiscordRelationshipType.Friend)
                            continue;

                        var user = rel.User;
                        if (user == null || user.Id == 0)
                            continue;
                        if (exclude != null && exclude.Contains(user.Id))
                            continue;
                        if (!seen.Add(user.Id))
                            continue;

                        string displayName = null;
                        string username = null;
                        string globalName = null;
                        try { displayName = user.DisplayName; } catch (Exception) { }
                        try { username = user.Username; } catch (Exception) { }
                        try { globalName = user.GlobalName; } catch (Exception) { }

                        if (string.IsNullOrWhiteSpace(displayName))
                        {
                            displayName = !string.IsNullOrWhiteSpace(username)
                                ? username
                                : user.Id.ToString(CultureInfo.InvariantCulture);
                        }

                        friends.Add(new FriendEntry
                        {
                            User = user,
                            DisplayName = displayName,
                            Username = username ?? "",
                            GlobalName = globalName ?? "",
                        });
                    }
                }
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Выбор друзей", ex);
            }

            friends.Sort((a, b) =>
            {
                var cmp = string.Compare(a.DisplayName, b.DisplayName, StringComparison.CurrentCultureIgnoreCase);
                if (cmp != 0)
                    return cmp;
                cmp = string.Compare(a.Username, b.Username, StringComparison.CurrentCultureIgnoreCase);
                return cmp != 0 ? cmp : a.User.Id.CompareTo(b.User.Id);
            });

            return friends;
        }

        private static bool MatchesQuery(FriendEntry entry, string query)
        {
            if (string.IsNullOrEmpty(query))
                return true;

            if (ContainsIgnoreCase(entry.DisplayName, query)
                || ContainsIgnoreCase(entry.Username, query)
                || ContainsIgnoreCase(entry.GlobalName, query))
                return true;

            if (query.StartsWith("@", StringComparison.Ordinal) && query.Length > 1)
                return ContainsIgnoreCase(entry.Username, query.Substring(1));

            return false;
        }

        private static bool ContainsIgnoreCase(string text, string value)
            => !string.IsNullOrEmpty(text) && text.IndexOf(value, StringComparison.CurrentCultureIgnoreCase) >= 0;

        private void RenderRows()
        {
            _rowsPanel.Children.Clear();
            _visibleRows.Clear();

            var query = (_searchBox.Text ?? "").Trim();
            var shown = new List<FriendEntry>();
            foreach (var entry in _allFriends)
            {
                if (!MatchesQuery(entry, query))
                    continue;
                shown.Add(entry);
                if (shown.Count >= MaxVisibleRows)
                    break;
            }

            if (shown.Count == 0)
            {
                _listScroll.Visibility = Visibility.Collapsed;
                _emptyText.Text = _allFriends.Count == 0
                    ? Loc.T("FriendPicker_Empty")
                    : Loc.T("FriendPicker_NoMatch");
                _emptyText.Visibility = Visibility.Visible;
            }
            else
            {
                _emptyText.Visibility = Visibility.Collapsed;
                _listScroll.Visibility = Visibility.Visible;

                _suppressEvents = true;
                try
                {
                    foreach (var entry in shown)
                    {
                        var checkBox = BuildRow(entry);
                        _rowsPanel.Children.Add(checkBox);
                        _visibleRows.Add((checkBox, entry));
                    }
                }
                finally
                {
                    _suppressEvents = false;
                }
            }

            UpdateSelectionUi();
        }

        private CheckBox BuildRow(FriendEntry entry)
        {
            var textStack = new StackPanel { Margin = new Thickness(4, 0, 0, 0) };
            textStack.Children.Add(new TextBlock
            {
                Text = entry.DisplayName,
                FontSize = 16,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            if (!string.IsNullOrEmpty(entry.Username))
            {
                textStack.Children.Add(new TextBlock
                {
                    Text = "@" + entry.Username,
                    FontSize = 13,
                    Opacity = 0.7,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });
            }

            var checkBox = new CheckBox
            {
                Content = textStack,
                IsChecked = _selectedIds.Contains(entry.User.Id),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Center,
                Padding = new Thickness(8, 6, 4, 6),
                Margin = new Thickness(0, 0, 0, 2),
            };

            var capturedEntry = entry;
            checkBox.Checked += (s, e) => OnRowChecked(checkBox, capturedEntry);
            checkBox.Unchecked += (s, e) => OnRowUnchecked(capturedEntry);
            return checkBox;
        }

        private void OnRowChecked(CheckBox checkBox, FriendEntry entry)
        {
            if (_suppressEvents)
                return;

            if (_selectedIds.Contains(entry.User.Id))
                return;

            if (_selectedOrder.Count >= _maxCount)
            {
                _suppressEvents = true;
                checkBox.IsChecked = false;
                _suppressEvents = false;
                UpdateSelectionUi();
                return;
            }

            _selectedIds.Add(entry.User.Id);
            _selectedOrder.Add(entry.User);
            UpdateSelectionUi();
        }

        private void OnRowUnchecked(FriendEntry entry)
        {
            if (_suppressEvents)
                return;

            if (_selectedIds.Remove(entry.User.Id))
                _selectedOrder.RemoveAll(u => u.Id == entry.User.Id);
            UpdateSelectionUi();
        }

        private void UpdateSelectionUi()
        {
            var count = _selectedOrder.Count;
            var atLimit = count >= _maxCount;

            _counterText.Text = Loc.F("FriendPicker_SelectedCount", count, _maxCount);
            _confirmButton.IsEnabled = _allFriends.Count > 0 && count > 0;

            foreach (var (box, entry) in _visibleRows)
            {
                var isChecked = _selectedIds.Contains(entry.User.Id);
                box.IsEnabled = isChecked || !atLimit;
            }
        }

        internal static async Task<IReadOnlyList<DiscordUser>> PickAsync(
            string title,
            string confirmText,
            int maxCount,
            IEnumerable<ulong> excludeIds = null,
            IEnumerable<ulong> preselectedIds = null)
        {
            if (_isOpen)
                return null;

            _isOpen = true;
            try
            {
                var dlg = new FriendPickerDialog(title, confirmText, maxCount, excludeIds, preselectedIds);
                await ((ContentDialog)dlg).ShowAsync();
                return dlg._confirmed ? dlg._selectedOrder.ToList() : null;
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Выбор друзей", ex);
                return null;
            }
            finally
            {
                _isOpen = false;
            }
        }
    }
}
