using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using DSharpPlus;
using DSharpPlus.Entities;
using DSharpPlus.Enums;
using Unicord.Universal.Extensions;
using Unicord.Universal.Models.User;
using Unicord.Universal.Pages.Overlay;
using Unicord.Universal.Services;
using Unicord.Universal.Utilities;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Navigation;

namespace Unicord.Universal.Pages
{
    /// <summary>
    /// "servers · direct · friends" (the hub's "start" tile): servers as square tiles in the user's own order,
    /// direct messages newest first, friends who are online. Tapping a server opens its Metro channel list.
    /// </summary>
    public sealed partial class ServersHubPage : Page
    {
        private const int Columns = 3;
        private const double Gap = 8;
        private const int MaxDirect = 60;

        public ServersHubPage()
        {
            InitializeComponent();
            BookmarksList.ItemContainerStyle = UIUtilities.CreateStretchListItemStyle();
            Windows.UI.Xaml.Automation.AutomationProperties.SetName(BookmarkAddFolder, Loc.T("Bookmarks_NewFolder"));
            Windows.UI.Xaml.Automation.AutomationProperties.SetName(BookmarkManageFolder, Loc.T("Bookmarks_More"));
            ToolTipService.SetToolTip(BookmarkAddFolder, Loc.T("Bookmarks_NewFolder"));
            ToolTipService.SetToolTip(BookmarkManageFolder, Loc.T("Bookmarks_More"));
            SearchBox.PlaceholderText = Loc.T("Servers_SearchPlaceholder");
            ToolTipService.SetToolTip(SearchToggleButton, Loc.T("Common_Search"));
            ToolTipService.SetToolTip(AddFriendButton, Loc.T("Social_AddFriendTitle"));
            ToolTipService.SetToolTip(JoinServerButton, Loc.T("Social_JoinServerTitle"));
            ToolTipService.SetToolTip(NewGroupButton, Loc.T("Group_NewTitle"));
            MentionsEveryoneCheck.Content = Loc.T("Mentions_Everyone");
            MentionsRolesCheck.Content = Loc.T("Mentions_Roles");
            ToolTipService.SetToolTip(MentionsRefreshButton, Loc.T("Mentions_Refresh"));
            MentionsEveryoneCheck.Checked += MentionsFilter_Changed;
            MentionsEveryoneCheck.Unchecked += MentionsFilter_Changed;
            MentionsRolesCheck.Checked += MentionsFilter_Changed;
            MentionsRolesCheck.Unchecked += MentionsFilter_Changed;

            // Only the visible tab is built (on the page showing up, also when coming back); the others wait until the
            // user swipes to them. Building all three at once made opening the page slow on the phone.
            Loaded += (s, e) => { _onScreen = true; _built.Clear(); BuildVisible(); };
            Unloaded += (s, e) => { _onScreen = false; _searchRevision++; };
            ChatActivity.Watch(this, RefreshActivity);
            MainPivot.SelectionChanged += (s, e) =>
            {
                // the direct messages tab has "new group" where the others have "join a server"
                var direct = MainPivot.SelectedIndex == 1;
                NewGroupButton.Visibility = direct ? Visibility.Visible : Visibility.Collapsed;
                JoinServerButton.Visibility = direct ? Visibility.Collapsed : Visibility.Visible;
                if (_onScreen) BuildVisible();
            };
        }

        private async void NewGroup_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                await GroupDmActions.NewGroupAsync();
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Личные: новая группа", ex);
            }
        }

        private void ShowDirectMenu(FrameworkElement anchor, DiscordDmChannel dm)
        {
            var flyout = new MenuFlyout();
            ChatActions.Add(flyout.Items, dm.Id);
            GroupDmActions.AddMenuItems(flyout.Items, dm, RebuildDirect, RebuildDirect);
            flyout.ShowAt(anchor);
        }

        // names and members arrive with CHANNEL_UPDATE / CHANNEL_RECIPIENT_* a moment after the request
        private async void RebuildDirect()
        {
            await System.Threading.Tasks.Task.Delay(700);
            Safe("личные", BuildDirect);
        }

        private readonly HashSet<int> _built = new HashSet<int>();
        private bool _onScreen;
        private string _searchQuery = "";
        private int _searchRevision;
        private IReadOnlyList<DiscordMessage> _cachedMentions;
        private int _mentionsRequestId;

        private void SearchToggle_Click(object sender, RoutedEventArgs e)
        {
            if (SearchBar.Visibility == Visibility.Visible)
            {
                CloseSearch_Click(sender, e);
            }
            else
            {
                SearchBar.Visibility = Visibility.Visible;
                SearchBox.Focus(FocusState.Programmatic);
            }
        }

        private void CloseSearch_Click(object sender, RoutedEventArgs e)
        {
            _searchRevision++;
            _searchQuery = "";
            SearchBox.Text = "";
            SearchBar.Visibility = Visibility.Collapsed;
            _built.Clear();
            BuildVisible(animate: false);
        }

        private async void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            var query = (SearchBox.Text ?? "").Trim();
            if (_searchQuery == query)
                return;
            _searchQuery = query;
            var revision = ++_searchRevision;
            if (query.Length > 0)
                await Task.Delay(200);
            if (!_onScreen || revision != _searchRevision)
                return;
            _built.Clear();
            BuildVisible(animate: false);
        }

        private async void AddFriend_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                await MetroUi.ShowAddFriendDialogAsync();
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Серверы: добавить друга", ex);
            }
        }

        private async void JoinServer_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var invite = await MetroUi.ShowJoinServerDialogAsync();
                if (invite != null)
                {
                    await System.Threading.Tasks.Task.Delay(600);
                    _built.Clear();
                    BuildVisible(animate: false);
                }
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Серверы: войти по приглашению", ex);
            }
        }

        private void RefreshActivity(DiscordClient client, HashSet<ulong> channels)
        {
            var guilds = new HashSet<ulong>();
            foreach (var id in channels)
            {
                if (client.PrivateChannels.ContainsKey(id))
                    _built.Remove(1);
                else if (client.TryGetCachedChannel(id, out var channel) && channel.GuildId.HasValue)
                    guilds.Add(channel.GuildId.Value);
            }

            if (guilds.Count > 0 && _built.Contains(0))
            {
                if (MainPivot.SelectedIndex != 0)
                    _built.Remove(0);
                else
                    for (int i = 0; i < ServersGrid.Children.Count; i++)
                        if (ServersGrid.Children[i] is Grid tile && tile.Tag is DiscordGuild guild && guilds.Contains(guild.Id))
                            ServersGrid.Children[i] = CreateServerTile(guild);
            }
            BuildVisible(animate: false);
        }

        private void BuildVisible(bool animate = true)
        {
            var index = MainPivot.SelectedIndex < 0 ? 0 : MainPivot.SelectedIndex;
            if (!_built.Add(index))
                return;
            var tabName = index == 0 ? "серверы" : index == 1 ? "личные" : index == 2 ? "друзья"
                : index == 3 ? "упоминания" : "закладки";
            using (PerfTimings.Measure($"вкладка «{tabName}»"))
            {
                switch (index)
                {
                    case 0: Safe("серверы", BuildServers); break;
                    case 1: Safe("личные", BuildDirect); break;
                    case 2: Safe("друзья", BuildFriends); break;
                    case 3: Safe("упоминания", () => _ = LoadMentionsAsync(forceRefresh: _cachedMentions == null)); break;
                    case 4: Safe("закладки", BuildBookmarks); break;
                }
            }
            // the freshly built tab's tiles or rows swing in one by one
            if (animate && index < 4)
                MetroTransitions.FeatherAfterLayout(index == 0 ? (Panel)ServersGrid : index == 1 ? DirectList : index == 2 ? FriendsList : MentionsList, 30, 28, index == 0 ? 15 : 10);
        }

        private static void Safe(string part, Action action)
        {
            try { action(); }
            catch (Exception ex) { VoiceDiagnostics.Log($"Серверы: {part}", ex); }
        }

        // ------------------------------------------------------------------ servers

        /// <summary>Servers in the order of the user's sidebar (folders flattened), ungrouped ones first.</summary>
        private static List<DiscordGuild> OrderedGuilds(DiscordClient discord)
        {
            var result = new List<DiscordGuild>();
            var seen = new HashSet<ulong>();
            var folders = discord.UserSettings?.GuildFolders;
            var ordered = new List<DiscordGuild>();
            if (folders != null)
            {
                foreach (var folder in folders)
                {
                    foreach (var id in folder.GuildIds)
                    {
                        if (discord.Guilds.TryGetValue(id, out var guild) && seen.Add(id))
                            ordered.Add(guild);
                    }
                }
            }
            result.AddRange(discord.Guilds.Values.Where(g => !seen.Contains(g.Id)));
            result.AddRange(ordered);
            return result;
        }

        private void BuildServers()
        {
            ServersGrid.Children.Clear();
            ServersEmptyText.Visibility = Visibility.Collapsed;
            var discord = DiscordManager.Discord;
            if (discord == null)
                return;

            var q = _searchQuery;
            IEnumerable<DiscordGuild> guilds = OrderedGuilds(discord);
            if (!string.IsNullOrEmpty(q))
                guilds = guilds.Where(g => !string.IsNullOrEmpty(g.Name) && g.Name.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) >= 0);

            foreach (var guild in guilds)
            {
                try
                {
                    ServersGrid.Children.Add(CreateServerTile(guild));
                }
                catch (Exception ex)
                {
                    VoiceDiagnostics.Log("Серверы: плитка", ex);
                }
            }

            if (ServersGrid.Children.Count == 0 && !string.IsNullOrEmpty(q))
            {
                ServersEmptyText.Text = Loc.T("Common_NothingFound");
                ServersEmptyText.Visibility = Visibility.Visible;
            }
            UpdateTileSize(ServersScroll.ActualWidth);
        }

        private FrameworkElement CreateServerTile(DiscordGuild guild)
        {
            var muted = SafeBool(() => guild.IsMuted());
            var channels = guild.Channels.Values;
            var unread = !muted && channels.Any(c => SafeBool(() => !c.IsMuted() && c.IsUnread()));
            var mentions = channels.Sum(c => c.ReadState?.MentionCount ?? 0);

            var icon = string.IsNullOrEmpty(guild.IconHash) ? null : $"https://cdn.discordapp.com/icons/{guild.Id}/{guild.IconHash}.png?size=128";
            var tile = new Grid { Tag = guild, Margin = new Thickness(0, 0, Gap, Gap) };
            var photo = MetroUi.Photo(icon, guild.Name, guild.Id, 100, 128);
            photo.Width = double.NaN;
            photo.Height = double.NaN;
            tile.Children.Add(photo);

            // name strip at the bottom, readable over any icon
            tile.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(0xB0, 0, 0, 0)),
                VerticalAlignment = VerticalAlignment.Bottom,
                Padding = new Thickness(6, 3, 6, 4),
                Child = new TextBlock
                {
                    Text = guild.Name,
                    FontSize = 12,
                    Foreground = new SolidColorBrush(Colors.White),
                    TextTrimming = TextTrimming.CharacterEllipsis
                }
            });

            // unread: a white bar on the left edge; mentions: a red counter in the corner
            if (unread)
                tile.Children.Add(new Border { Width = 4, HorizontalAlignment = HorizontalAlignment.Left, Background = new SolidColorBrush(Colors.White) });
            if (mentions > 0)
                tile.Children.Add(MetroUi.Counter(mentions));
            if (muted)
                tile.Opacity = 0.55;

            MetroUi.Tilt(tile);
            tile.Tapped += (s, e) => Frame.Navigate(typeof(GuildHubPage), guild);
            tile.RightTapped += (s, e) =>
            {
                e.Handled = true;
                ShowGuildNotificationsMenu(tile, guild);
            };
            tile.Holding += (s, e) =>
            {
                if (e.HoldingState == Windows.UI.Input.HoldingState.Started)
                {
                    e.Handled = true;
                    ShowGuildNotificationsMenu(tile, guild);
                }
            };
            return tile;
        }

        private void ShowGuildNotificationsMenu(FrameworkElement anchor, DiscordGuild guild)
        {
            var muted = SafeBool(() => guild.IsMuted());
            var flyout = new MenuFlyout();
            var item = new MenuFlyoutItem
            {
                Text = Loc.T("Notif_MenuItem"),
                Icon = new FontIcon
                {
                    FontFamily = new FontFamily("Segoe MDL2 Assets"),
                    Glyph = muted ? "\uE74F" : "\uE91C",
                }
            };
            item.Click += async (s, e) =>
            {
                if (await Dialogs.NotificationSettingsDialog.ShowForGuildAsync(guild))
                    BuildServers();
            };
            flyout.Items.Add(item);

            if (Dialogs.CreateInviteDialog.CanCreateInviteInGuild(guild))
            {
                var inviteItem = new MenuFlyoutItem
                {
                    Text = Loc.T("Header_Invite"),
                    Icon = new FontIcon
                    {
                        FontFamily = new FontFamily("Segoe MDL2 Assets"),
                        Glyph = "\uE8FA",
                    }
                };
                inviteItem.Click += async (s, e) => await Dialogs.CreateInviteDialog.ShowForGuildAsync(guild);
                flyout.Items.Add(inviteItem);
            }

            if (Dialogs.EditGuildDialog.CanEdit(guild))
            {
                var editItem = new MenuFlyoutItem
                {
                    Text = Loc.T("GuildMenu_Edit"),
                    Icon = new FontIcon
                    {
                        FontFamily = new FontFamily("Segoe MDL2 Assets"),
                        Glyph = "",
                    }
                };
                editItem.Click += async (s, e) =>
                {
                    if (await Dialogs.EditGuildDialog.ShowAsync(guild))
                        BuildServers();
                };
                flyout.Items.Add(editItem);
            }

            if (GuildManage.Has(guild, GuildManage.ManageRoles))
            {
                var rolesItem = new MenuFlyoutItem
                {
                    Text = Loc.T("GuildMenu_Roles"),
                    Icon = new FontIcon { FontFamily = new FontFamily("Segoe MDL2 Assets"), Glyph = "\uE8D7" }
                };
                rolesItem.Click += async (s, e) => await Dialogs.RolesDialog.ShowAsync(guild);
                flyout.Items.Add(rolesItem);
            }

            if (Dialogs.AuditLogDialog.CanView(guild))
            {
                var auditItem = new MenuFlyoutItem
                {
                    Text = Loc.T("GuildMenu_AuditLog"),
                    Icon = new FontIcon { FontFamily = new FontFamily("Segoe MDL2 Assets"), Glyph = "\uE81C" }
                };
                auditItem.Click += async (s, e) => await Dialogs.AuditLogDialog.ShowAsync(guild);
                flyout.Items.Add(auditItem);
            }

            if (Commands.Guild.LeaveGuildCommand.CanLeave(guild))
            {
                var leaveItem = new MenuFlyoutItem
                {
                    Text = Loc.T("LeaveGuild_MenuItem"),
                    Icon = new FontIcon
                    {
                        FontFamily = new FontFamily("Segoe MDL2 Assets"),
                        Glyph = "",
                    }
                };
                leaveItem.Click += async (s, e) =>
                {
                    if (await Commands.Guild.LeaveGuildCommand.ConfirmAndLeaveAsync(guild))
                        await RemoveLeftGuildAsync(guild.Id);
                };
                flyout.Items.Add(leaveItem);
            }

            flyout.ShowAt(anchor);
        }

        // Discord confirms the leave right away, the gateway's GUILD_DELETE that drops the server from the cache
        // comes a moment later: rebuild once it has gone (or after a few seconds anyway)
        private async System.Threading.Tasks.Task RemoveLeftGuildAsync(ulong guildId)
        {
            for (var i = 0; i < 15; i++)
            {
                var discord = DiscordManager.Discord;
                if (discord == null || !discord.Guilds.ContainsKey(guildId))
                    break;
                await System.Threading.Tasks.Task.Delay(200);
            }
            Safe("серверы", BuildServers);
        }

        private void ServersScroll_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateTileSize(e.NewSize.Width);

        // three square tiles per row on a phone, more on wide windows (at least 100 px each)
        private void UpdateTileSize(double width)
        {
            if (width <= 0)
                return;
            var columns = Math.Max(Columns, (int)(width / 140));
            var size = Math.Floor(width / columns);
            ServersGrid.ItemWidth = size;
            ServersGrid.ItemHeight = size;
        }

        // ------------------------------------------------------------------ direct messages

        private void BuildDirect()
        {
            DirectList.Children.Clear();
            var discord = DiscordManager.Discord;
            if (discord == null)
                return;

            var q = _searchQuery;
            IEnumerable<DiscordDmChannel> channels = discord.PrivateChannels.Values
                .OrderByDescending(c => c.LastMessageId ?? 0);

            if (!string.IsNullOrEmpty(q))
            {
                channels = channels.Where(c => MatchesDm(c, q));
            }
            else
            {
                channels = channels.Take(MaxDirect);
            }

            foreach (var dm in channels)
            {
                try
                {
                    DirectList.Children.Add(CreateDirectRow(discord, dm));
                }
                catch (Exception ex)
                {
                    VoiceDiagnostics.Log("Личные: строка", ex);
                }
            }

            if (DirectList.Children.Count == 0 && !string.IsNullOrEmpty(q))
                DirectList.Children.Add(new TextBlock { Text = Loc.T("Common_NothingFound"), FontSize = 18, Foreground = MetroUi.Secondary(this) });
        }

        private static bool MatchesDm(DiscordDmChannel dm, string q)
        {
            if (!string.IsNullOrEmpty(dm.Name) && dm.Name.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) >= 0)
                return true;
            if (dm.Recipients != null)
            {
                foreach (var r in dm.Recipients)
                {
                    if (r == null) continue;
                    if ((!string.IsNullOrEmpty(r.DisplayName) && r.DisplayName.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) >= 0) ||
                        (!string.IsNullOrEmpty(r.Username) && r.Username.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) >= 0) ||
                        (!string.IsNullOrEmpty(r.GlobalName) && r.GlobalName.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) >= 0))
                        return true;
                }
            }
            return false;
        }

        private FrameworkElement CreateDirectRow(DiscordClient discord, DiscordDmChannel dm)
        {
            var recipients = dm.Recipients ?? new List<DiscordUser>();
            var isGroup = dm.Type == ChannelType.Group || recipients.Count > 1;
            var other = recipients.FirstOrDefault();

            string name, image, subtitle;
            Brush status = null;
            if (isGroup)
            {
                name = !string.IsNullOrEmpty(dm.Name) ? dm.Name : string.Join(", ", recipients.Select(r => r.DisplayName));
                image = dm.IconUrl;
                subtitle = Loc.F("Servers_Group", Loc.Plural("Members", recipients.Count + 1));
            }
            else
            {
                name = other?.DisplayName ?? "?";
                image = other?.GetAvatarUrl(ImageFormat.Png, 64);
                subtitle = PresenceText(discord, other?.Id ?? 0, out status);
            }

            var mentions = dm.ReadState?.MentionCount ?? 0;
            if (mentions > 0)
                subtitle = Loc.Plural("NewMessages", mentions);

            var inCallCount = discord.PrivateVoiceStates?.Values.Count(v => v.Channel?.Id == dm.Id) ?? 0;
            if (inCallCount > 0)
            {
                subtitle = "📞 " + Loc.Plural("People", inCallCount);
                status = MetroUi.Solid(0x23A55A);
            }

            var photo = MetroUi.Photo(image, name, dm.Id, 56);
            var row = MetroUi.Row(this, photo, name, subtitle, mentions > 0, status, isGroup ? null : other?.PrimaryGuild);
            if (mentions > 0)
            {
                var counter = MetroUi.Counter(mentions);
                Grid.SetColumn(counter, 2);
                counter.VerticalAlignment = VerticalAlignment.Center;
                row.Children.Add(counter);
            }
            row.Tapped += async (s, e) =>
            {
                try { await DiscordNavigationService.GetForCurrentView().NavigateAsync(dm); }
                catch (Exception ex) { VoiceDiagnostics.Log("Личные: открыть", ex); }
            };
            row.RightTapped += (s, e) =>
            {
                e.Handled = true;
                ShowDirectMenu(row, dm);
            };
            row.Holding += (s, e) =>
            {
                if (e.HoldingState == Windows.UI.Input.HoldingState.Started)
                {
                    e.Handled = true;
                    ShowDirectMenu(row, dm);
                }
            };
            return row;
        }

        // ------------------------------------------------------------------ friends online

        private void BuildFriends()
        {
            FriendsList.Children.Clear();
            var discord = DiscordManager.Discord;
            if (discord == null)
                return;

            var q = _searchQuery;
            var searching = !string.IsNullOrEmpty(q);

            var friends = discord.Relationships.Values
                .Where(r => r.RelationshipType == DiscordRelationshipType.Friend && r.User != null)
                .Select(r => r.User)
                .Where(u => !searching ||
                    (!string.IsNullOrEmpty(u.DisplayName) && u.DisplayName.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) >= 0) ||
                    (!string.IsNullOrEmpty(u.Username) && u.Username.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) >= 0) ||
                    (!string.IsNullOrEmpty(u.GlobalName) && u.GlobalName.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) >= 0))
                .Select(u => new { User = u, Text = PresenceText(discord, u.Id, out var bar), Bar = bar })
                .Where(f => searching || f.Bar != null)
                .OrderByDescending(f => f.Bar != null)
                .ThenBy(f => f.User.DisplayName, StringComparer.CurrentCultureIgnoreCase);

            foreach (var friend in friends)
            {
                var user = friend.User;
                var row = MetroUi.Row(this, MetroUi.Photo(user.GetAvatarUrl(ImageFormat.Png, 64), user.DisplayName, user.Id, 56),
                                      user.DisplayName, friend.Text, false, friend.Bar, user.PrimaryGuild);
                row.Tapped += async (s, e) =>
                {
                    try { await OverlayService.GetForCurrentView().ShowOverlayAsync<UserInfoOverlayPage>(new UserViewModel(user.Id, null)); }
                    catch (Exception ex) { VoiceDiagnostics.Log("Друзья: профиль", ex); }
                };
                FriendsList.Children.Add(row);
            }

            if (FriendsList.Children.Count == 0)
                FriendsList.Children.Add(new TextBlock
                {
                    Text = searching ? Loc.T("Common_NothingFound") : Loc.T("Servers_NobodyOnline"),
                    FontSize = 18,
                    Foreground = MetroUi.Secondary(this)
                });
        }

        // ------------------------------------------------------------------ mentions

        private void MentionsFilter_Changed(object sender, RoutedEventArgs e)
        {
            if (_onScreen && MainPivot.SelectedIndex == 3)
                _ = LoadMentionsAsync(forceRefresh: true);
            else
                _cachedMentions = null;
        }

        private void MentionsRefresh_Click(object sender, RoutedEventArgs e)
            => _ = LoadMentionsAsync(forceRefresh: true);

        private async Task LoadMentionsAsync(bool forceRefresh)
        {
            var discord = DiscordManager.Discord;
            if (discord == null)
                return;

            if (!forceRefresh && _cachedMentions != null)
            {
                RenderMentions(_cachedMentions);
                return;
            }

            var reqId = ++_mentionsRequestId;
            MentionsEmptyText.Visibility = Visibility.Collapsed;
            MentionsLoading.IsActive = true;
            MentionsLoading.Visibility = Visibility.Visible;
            MentionsRefreshButton.IsEnabled = false;

            try
            {
                var roles = MentionsRolesCheck.IsChecked == true;
                var everyone = MentionsEveryoneCheck.IsChecked == true;
                var list = await discord.GetMentionsAsync(limit: 25, roles: roles, everyone: everyone);
                if (reqId != _mentionsRequestId)
                    return;

                _cachedMentions = list ?? Array.Empty<DiscordMessage>();
                RenderMentions(_cachedMentions);
            }
            catch (Exception ex)
            {
                if (reqId != _mentionsRequestId)
                    return;
                VoiceDiagnostics.Log("Упоминания: загрузка", ex);
                MentionsList.Children.Clear();
                MentionsEmptyText.Text = Loc.T("Mentions_Error");
                MentionsEmptyText.Visibility = Visibility.Visible;
            }
            finally
            {
                if (reqId == _mentionsRequestId)
                {
                    MentionsLoading.IsActive = false;
                    MentionsLoading.Visibility = Visibility.Collapsed;
                    MentionsRefreshButton.IsEnabled = true;
                }
            }
        }

        private void RenderMentions(IReadOnlyList<DiscordMessage> mentions)
        {
            MentionsList.Children.Clear();
            var discord = DiscordManager.Discord;
            if (discord == null || mentions == null)
                return;

            var q = _searchQuery;
            var searching = !string.IsNullOrEmpty(q);
            var shown = 0;

            foreach (var msg in mentions)
            {
                try
                {
                    var context = FormatMentionContext(discord, msg);
                    var preview = FormatMentionPreview(discord, msg);
                    var author = msg.Author?.DisplayName ?? msg.Author?.Username ?? "?";

                    if (searching &&
                        author.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) < 0 &&
                        context.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) < 0 &&
                        preview.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) < 0)
                        continue;

                    MentionsList.Children.Add(CreateMentionCard(discord, msg, context, author, preview));
                    shown++;
                }
                catch (Exception ex)
                {
                    VoiceDiagnostics.Log("Упоминания: строка", ex);
                }
            }

            if (shown == 0)
            {
                MentionsEmptyText.Text = searching ? Loc.T("Common_NothingFound") : Loc.T("Mentions_Empty");
                MentionsEmptyText.Visibility = Visibility.Visible;
            }
            else
            {
                MentionsEmptyText.Visibility = Visibility.Collapsed;
            }
        }

        private static string FormatMentionContext(DiscordClient discord, DiscordMessage msg)
        {
            DiscordChannel ch = msg.Channel;
            if (ch == null)
                discord.TryGetCachedChannel(msg.ChannelId, out ch);

            if (ch is DiscordDmChannel dm)
            {
                var recipients = dm.Recipients ?? new List<DiscordUser>();
                return !string.IsNullOrWhiteSpace(dm.Name)
                    ? dm.Name
                    : "@" + string.Join(", ", recipients.Select(r => r?.DisplayName ?? "?"));
            }

            if (ch != null)
            {
                var guildName = ch.Guild?.Name;
                return string.IsNullOrWhiteSpace(guildName) ? "#" + ch.Name : $"#{ch.Name} · {guildName}";
            }

            return "#...";
        }

        private static string FormatMentionPreview(DiscordClient discord, DiscordMessage msg)
        {
            var raw = msg.Content;
            if (string.IsNullOrWhiteSpace(raw))
                raw = msg.ForwardedMessage?.Content;
            if (string.IsNullOrWhiteSpace(raw) && msg.Embeds?.Count > 0)
                raw = msg.Embeds[0]?.Title ?? msg.Embeds[0]?.Description;
            if (string.IsNullOrWhiteSpace(raw))
                return Loc.T("Mentions_Attachment");

            DiscordChannel ch = msg.Channel;
            if (ch == null)
                discord.TryGetCachedChannel(msg.ChannelId, out ch);

            return Regex.Replace(raw.Trim(), @"<@!?(\d+)>", match =>
            {
                if (!ulong.TryParse(match.Groups[1].Value, out var uid))
                    return match.Value;
                if (ch?.Guild?.Members != null && ch.Guild.Members.TryGetValue(uid, out var mbr))
                    return "@" + (mbr.DisplayName ?? mbr.Username);
                if (discord.TryGetCachedUser(uid, out var u))
                    return "@" + (u.DisplayName ?? u.Username);
                return match.Value;
            });
        }

        private FrameworkElement CreateMentionCard(DiscordClient discord, DiscordMessage msg, string context, string authorName, string preview)
        {
            var card = new Grid
            {
                Margin = new Thickness(0, 0, 0, 12),
                Padding = new Thickness(0, 8, 10, 8),
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0x16, 0x80, 0x80, 0x80)),
            };
            card.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(4) });
            card.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            card.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            card.Children.Add(new Border { Background = MetroUi.Solid(0xE51400) });

            var authorId = msg.Author?.Id ?? 0;
            var avatarUrl = msg.Author?.GetAvatarUrl(ImageFormat.Png, 64);
            var photo = MetroUi.Photo(avatarUrl, authorName, authorId, 44);
            photo.Margin = new Thickness(10, 2, 0, 0);
            photo.VerticalAlignment = VerticalAlignment.Top;
            Grid.SetColumn(photo, 1);
            card.Children.Add(photo);

            var stack = new StackPanel { Margin = new Thickness(12, 0, 0, 0) };
            var header = new Grid();
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.Children.Add(new TextBlock
            {
                Text = context,
                FontSize = 12,
                Foreground = MetroUi.Secondary(this),
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            });
            var localTime = msg.Timestamp.ToLocalTime();
            var timeText = localTime.Date == DateTimeOffset.Now.Date ? localTime.ToString("HH:mm") : localTime.ToString("dd.MM");
            var timeBlock = new TextBlock
            {
                Text = timeText,
                FontSize = 12,
                Foreground = MetroUi.Secondary(this),
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(timeBlock, 1);
            header.Children.Add(timeBlock);
            stack.Children.Add(header);

            stack.Children.Add(new TextBlock
            {
                Text = authorName,
                FontFamily = new FontFamily("Segoe UI"),
                FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                FontSize = 15,
                Foreground = MetroUi.Foreground(this),
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 2, 0, 2),
            });

            stack.Children.Add(new TextBlock
            {
                Text = preview,
                FontSize = 14,
                Foreground = MetroUi.Foreground(this),
                Opacity = 0.85,
                TextWrapping = TextWrapping.Wrap,
                MaxLines = 3,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });

            Grid.SetColumn(stack, 2);
            card.Children.Add(stack);
            MetroUi.Tilt(card, 0.98);

            card.Tapped += async (s, e) =>
            {
                try
                {
                    DiscordChannel target = msg.Channel;
                    if (target == null && !discord.TryGetCachedChannel(msg.ChannelId, out target))
                        target = await discord.GetChannelAsync(msg.ChannelId);
                    if (target == null)
                        return;

                    if (_onScreen && ReferenceEquals(discord, DiscordManager.Discord))
                        await DiscordNavigationService.GetForCurrentView().NavigateAsync(target, messageID: msg.Id);
                }
                catch (Exception ex)
                {
                    VoiceDiagnostics.Log("Упоминания: открыть канал", ex);
                }
            };
            return card;
        }

        // ------------------------------------------------------------------ local message bookmarks

        private MessageBookmarks.Library _bookmarks;
        private string _bookmarkFolder; // null = all, empty = unfiled
        private bool _changingFolder;
        private bool _bookmarkBusy;

        private void BuildBookmarks()
        {
            try
            {
                var data = MessageBookmarks.Snapshot();
                if (!ReferenceEquals(data, _bookmarks))
                {
                    if (_bookmarks?.AccountId != data.AccountId ||
                        (!string.IsNullOrEmpty(_bookmarkFolder) && !data.Folders.Contains(_bookmarkFolder)))
                        _bookmarkFolder = null;
                    _bookmarks = data;
                    var names = new List<string> { Loc.T("Bookmarks_All"), Loc.T("Bookmarks_Unfiled") };
                    names.AddRange(data.Folders);
                    _changingFolder = true;
                    try
                    {
                        BookmarkFolders.ItemsSource = names;
                        BookmarkFolders.SelectedIndex = _bookmarkFolder == null ? 0 : _bookmarkFolder == "" ? 1
                            : data.Folders.IndexOf(_bookmarkFolder) + 2;
                    }
                    finally { _changingFolder = false; }
                }

                BookmarkManageFolder.Visibility = string.IsNullOrEmpty(_bookmarkFolder) ? Visibility.Collapsed : Visibility.Visible;
                var items = data.Items.Where(b => (_bookmarkFolder == null || b.Folder == _bookmarkFolder)
                    && b.Matches(_searchQuery)).ToList();
                BookmarksList.ItemsSource = items;
                BookmarksEmpty.Text = Loc.T(!string.IsNullOrEmpty(_searchQuery) ? "Common_NothingFound"
                    : _bookmarkFolder == null ? "Bookmarks_Empty" : "Bookmarks_FolderEmpty");
                BookmarksEmpty.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                BookmarkAddFolder.IsEnabled = true;
            }
            catch (Exception)
            {
                _bookmarks = null;
                BookmarkFolders.ItemsSource = null;
                BookmarkManageFolder.Visibility = Visibility.Collapsed;
                BookmarkAddFolder.IsEnabled = false;
                BookmarksList.ItemsSource = null;
                BookmarksEmpty.Text = Loc.T("Bookmarks_Error");
                BookmarksEmpty.Visibility = Visibility.Visible;
            }
        }

        private void BookmarkFolders_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_changingFolder || _bookmarks == null || BookmarkFolders.SelectedIndex < 0)
                return;
            int index = BookmarkFolders.SelectedIndex;
            _bookmarkFolder = index == 0 ? null : index == 1 ? "" : BookmarkFolders.SelectedItem as string;
            BuildBookmarks();
        }

        private async Task RunBookmarkAsync(ulong account, Func<Task> action, bool opening = false)
        {
            if (_bookmarkBusy || !_onScreen || account != DiscordManager.Discord?.CurrentUser?.Id)
                return;
            _bookmarkBusy = true;
            try
            {
                await action();
                if (!opening && _onScreen && account == DiscordManager.Discord?.CurrentUser?.Id)
                    BuildBookmarks();
            }
            catch (Exception)
            {
                if (_onScreen && account == DiscordManager.Discord?.CurrentUser?.Id)
                    await UIUtilities.ShowErrorDialogAsync(Loc.T("Bookmarks_All"),
                        Loc.T(opening ? "Bookmarks_Unavailable" : "Bookmarks_Error"));
            }
            finally { _bookmarkBusy = false; }
        }

        private void BookmarkAddFolder_Click(object sender, RoutedEventArgs e)
        {
            var data = _bookmarks;
            if (data != null)
                _ = RunBookmarkAsync(data.AccountId, () => ChooseFolderAsync(data));
        }

        private void AddBookmarkAction(MenuFlyout menu, string key, ulong account, Func<Task> action, bool opening = false)
        {
            var option = new MenuFlyoutItem { Text = Loc.T(key) };
            option.Click += async (s, e) => await RunBookmarkAsync(account, action, opening);
            menu.Items.Add(option);
        }

        private void BookmarkManageFolder_Click(object sender, RoutedEventArgs e)
        {
            var data = _bookmarks;
            var folder = _bookmarkFolder;
            if (data == null || string.IsNullOrEmpty(folder))
                return;
            var menu = new MenuFlyout();
            AddBookmarkAction(menu, "Bookmarks_RenameFolder", data.AccountId, () => ChooseFolderAsync(data, rename: folder));
            AddBookmarkAction(menu, "Bookmarks_DeleteFolder", data.AccountId, async () =>
            {
                var dialog = new ContentDialog
                {
                    Content = Loc.F("Bookmarks_DeleteFolderConfirm", folder),
                    PrimaryButtonText = Loc.T("Bookmarks_DeleteFolder"),
                    CloseButtonText = Loc.T("Common_Cancel")
                };
                UIUtilities.ApplyMetroDialogStyle(dialog, Loc.T("Bookmarks_DeleteFolder"));
                if (await dialog.ShowAsync() != ContentDialogResult.Primary)
                    return;
                await MessageBookmarks.EditFolderAsync(data.AccountId, folder, null);
                _bookmarkFolder = null;
            });
            menu.ShowAt(BookmarkManageFolder);
        }

        private async Task ChooseFolderAsync(MessageBookmarks.Library data, MessageBookmark move = null, string rename = null)
        {
            var folders = move == null ? new List<string>() : data.Folders.Where(f => f != move.Folder).ToList();
            int create = folders.Count;
            folders.Add(Loc.T("Bookmarks_NewFolder"));
            var picker = new ComboBox
            {
                ItemsSource = folders, SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch,
                Visibility = create > 0 ? Visibility.Visible : Visibility.Collapsed
            };
            var input = new TextBox
            {
                PlaceholderText = Loc.T("Bookmarks_FolderName"), Text = rename ?? "",
                MaxLength = 48, Margin = new Thickness(0, 8, 0, 0)
            };
            var duplicate = new TextBlock
            {
                Text = Loc.T("Bookmarks_Duplicate"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0)
            };
            var body = new StackPanel();
            body.Children.Add(picker);
            body.Children.Add(input);
            body.Children.Add(duplicate);
            var dialog = new ContentDialog
            {
                Content = body, PrimaryButtonText = Loc.T("Common_Save"), CloseButtonText = Loc.T("Common_Cancel")
            };
            UIUtilities.ApplyMetroDialogStyle(dialog, Loc.T(move != null ? "Bookmarks_Move" :
                rename != null ? "Bookmarks_RenameFolder" : "Bookmarks_NewFolder"));

            void Validate()
            {
                var editing = picker.SelectedIndex == create;
                var name = input.Text.Trim();
                var exists = editing && !string.Equals(name, rename, StringComparison.OrdinalIgnoreCase)
                    && (data.HasFolder(name) || string.Equals(name, Loc.T("Bookmarks_All"), StringComparison.CurrentCultureIgnoreCase)
                        || string.Equals(name, Loc.T("Bookmarks_Unfiled"), StringComparison.CurrentCultureIgnoreCase)
                        || string.Equals(name, Loc.T("Bookmarks_NewFolder"), StringComparison.CurrentCultureIgnoreCase));
                input.Visibility = editing ? Visibility.Visible : Visibility.Collapsed;
                duplicate.Visibility = exists ? Visibility.Visible : Visibility.Collapsed;
                dialog.IsPrimaryButtonEnabled = picker.SelectedIndex >= 0 && (!editing || (name.Length > 0 && !exists));
            }
            picker.SelectionChanged += (s, e) => Validate();
            input.TextChanged += (s, e) => Validate();
            Validate();

            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
                return;
            if (picker.SelectedIndex == create)
            {
                var name = input.Text.Trim();
                await MessageBookmarks.EditFolderAsync(data.AccountId, rename, name, move?.MessageId ?? 0);
                if (move == null)
                    _bookmarkFolder = name;
            }
            else if (move != null)
                await MessageBookmarks.MoveAsync(data.AccountId, move.MessageId, folders[picker.SelectedIndex]);
        }

        private void BookmarkActions_Click(object sender, RoutedEventArgs e)
        {
            var data = _bookmarks;
            if (data == null || !(sender is Button button) || !(button.DataContext is MessageBookmark item))
                return;
            var menu = new MenuFlyout();
            AddBookmarkAction(menu, "Bookmarks_Open", data.AccountId, () => OpenBookmarkAsync(item), opening: true);
            AddBookmarkAction(menu, "Bookmarks_Move", data.AccountId, () => ChooseFolderAsync(data, move: item));
            if (!string.IsNullOrEmpty(item.Folder))
                AddBookmarkAction(menu, "Bookmarks_Unfile", data.AccountId,
                    () => MessageBookmarks.MoveAsync(data.AccountId, item.MessageId, ""));
            AddBookmarkAction(menu, "MsgMenu_Unbookmark", data.AccountId,
                () => MessageBookmarks.RemoveAsync(data.AccountId, item.MessageId));
            menu.ShowAt(button);
        }

        private void BookmarkOpen_Click(object sender, RoutedEventArgs e)
        {
            if (_bookmarks != null && (sender as Button)?.DataContext is MessageBookmark item)
                _ = RunBookmarkAsync(_bookmarks.AccountId, () => OpenBookmarkAsync(item), opening: true);
        }

        private async Task OpenBookmarkAsync(MessageBookmark item)
        {
            var client = DiscordManager.Discord;
            var channel = await client.GetChannelAsync(item.ChannelId);
            if (!_onScreen || MainPivot.SelectedIndex != 4 || !ReferenceEquals(client, DiscordManager.Discord))
                return;
            if (channel == null || (!channel.IsText() && !channel.IsVoice()))
                throw new InvalidOperationException();

            await DiscordNavigationService.GetForCurrentView().NavigateAsync(channel, messageID: item.MessageId);
        }

        // ------------------------------------------------------------------ helpers

        /// <summary>"в сети" / game or status text, and the status bar colour (null when offline).</summary>
        internal static string PresenceText(DiscordClient discord, ulong userId, out Brush bar)
        {
            bar = null;
            if (userId == 0 || discord.Presences == null || !discord.Presences.TryGetValue(userId, out var p) || p == null)
                return Loc.T("Presence_Offline");

            switch (p.Status)
            {
                case UserStatus.Online: bar = MetroUi.Solid(0x23A55A); break;
                case UserStatus.Idle: bar = MetroUi.Solid(0xF0B232); break;
                case UserStatus.DoNotDisturb: bar = MetroUi.Solid(0xF23F43); break;
                default: return Loc.T("Presence_Offline");
            }

            var activity = p.Activities?.FirstOrDefault(a => a.ActivityType != ActivityType.Custom) ?? p.Activity;
            if (activity != null && !string.IsNullOrEmpty(activity.Name) && activity.ActivityType != ActivityType.Custom)
            {
                switch (activity.ActivityType)
                {
                    case ActivityType.Playing: return Loc.F("Presence_Playing", activity.Name);
                    case ActivityType.ListeningTo: return Loc.F("Presence_Listening", activity.Name);
                    case ActivityType.Watching: return Loc.F("Presence_Watching", activity.Name);
                    case ActivityType.Streaming: return Loc.F("Presence_Streaming", activity.Name);
                    default: return activity.Name;
                }
            }
            return p.Status == UserStatus.Idle ? Loc.T("Presence_Idle") : p.Status == UserStatus.DoNotDisturb ? Loc.T("Presence_DoNotDisturb") : Loc.T("Presence_Online");
        }

        internal static string Plural(int n, string one, string few, string many)
        {
            var d = n % 10;
            var dd = n % 100;
            if (d == 1 && dd != 11) return one;
            if (d >= 2 && d <= 4 && (dd < 12 || dd > 14)) return few;
            return many;
        }

        private static bool SafeBool(Func<bool> f)
        {
            try { return f(); } catch (Exception) { return false; }
        }

        protected override void OnNavigatedTo(Windows.UI.Xaml.Navigation.NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            SearchBox.PlaceholderText = Loc.T("Servers_SearchPlaceholder");
            MentionsEveryoneCheck.Content = Loc.T("Mentions_Everyone");
            MentionsRolesCheck.Content = Loc.T("Mentions_Roles");
            ToolTipService.SetToolTip(MentionsRefreshButton, Loc.T("Mentions_Refresh"));
            MetroTransitions.PageIn(this, e.NavigationMode);
        }
    }
}
