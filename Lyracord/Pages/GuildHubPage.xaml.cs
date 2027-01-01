using System;
using System.Collections.Generic;
using System.Linq;
using DSharpPlus;
using DSharpPlus.Entities;
using Unicord.Universal.Extensions;
using Unicord.Universal.Models;
using Unicord.Universal.Models.User;
using Unicord.Universal.Pages.Overlay;
using Unicord.Universal.Services;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Navigation;

namespace Unicord.Universal.Pages
{
    /// <summary>
    /// One server: text channels grouped by category (bright when unread, grey when read, dim when muted, red
    /// counter for mentions) and voice channels with the people in them. Opened from the servers page.
    /// </summary>
    public sealed partial class GuildHubPage : Page
    {
        private DiscordGuild _guild;
        private bool _membersBuilt;

        public GuildHubPage()
        {
            InitializeComponent();
            Loaded += (s, e) => Build(); // build once the page is on screen
            ChatActivity.Watch(this, (client, changed) =>
            {
                for (int i = 0; i < ChannelsList.Children.Count; i++)
                {
                    if (ChannelsList.Children[i] is Grid row && row.Tag is DiscordChannel channel && changed.Contains(channel.Id))
                        ChannelsList.Children[i] = channel is DiscordThreadChannel thread ? ThreadRow(thread) : ChannelRow(channel);
                }
            });
            GuildPivot.SelectionChanged += (s, e) =>
            {
                if (GuildPivot.SelectedIndex == 2 && !_membersBuilt && _guild != null)
                {
                    SafeBuildMembers(animate: true);
                }
            };
        }

        protected override async void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            MetroTransitions.PageIn(this, e.NavigationMode);
            _featherPending = true;
            _membersBuilt = false;
            if (!(e.Parameter is DiscordGuild guild))
                return;
            _guild = guild;

            TitleText.Text = guild.Name;
            var icon = string.IsNullOrEmpty(guild.IconHash) ? null : $"https://cdn.discordapp.com/icons/{guild.Id}/{guild.IconHash}.png?size=64";
            IconHost.Child = MetroUi.Photo(icon, guild.Name, guild.Id, 48);
            UpdateNotificationsButton();
            UpdateManageButton();

            // user accounts receive a server's member and voice details lazily; refresh once they are in
            if (!guild.IsSynced)
            {
                try
                {
                    await guild.SyncAsync();
                    Build();
                }
                catch (Exception ex)
                {
                    VoiceDiagnostics.Log("Сервер: синхронизация", ex);
                }
            }
        }

        private bool _featherPending;

        private void Build()
        {
            if (_guild == null)
                return;
            UpdateNotificationsButton();
            UpdateManageButton();
            if (ChannelsList == null || VoiceList == null)
            {
                VoiceDiagnostics.Log("Сервер: списки страницы не созданы");
                return;
            }

            string channelsError = null, voiceError = null;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            try { BuildChannels(); } catch (Exception ex) { channelsError = Describe(ex); VoiceDiagnostics.Log("Сервер: каналы", ex); }
            var channelsMs = watch.Elapsed.TotalMilliseconds;
            try { BuildVoice(); } catch (Exception ex) { voiceError = Describe(ex); VoiceDiagnostics.Log("Сервер: голос", ex); }
            if (GuildPivot.SelectedIndex == 2)
                SafeBuildMembers(animate: _featherPending);
            else
                _membersBuilt = false;
            if (_featherPending)
            {
                _featherPending = false; // Build runs more than once per visit; animate the first time only
                var panel = GuildPivot.SelectedIndex == 1 ? VoiceList : GuildPivot.SelectedIndex == 2 ? MembersList : ChannelsList;
                MetroTransitions.FeatherAfterLayout(panel, 30, 28, 10);
            }
            PerfTimings.Add($"страница сервера ({_guild.Channels.Count} каналов): каналы {channelsMs:0} мс, голос {watch.Elapsed.TotalMilliseconds - channelsMs:0} мс, всего", watch.Elapsed.TotalMilliseconds);

            string diag;
            try
            {
                var member = _guild.CurrentMember;
                var channels = _guild.Channels;
                diag = $"каналов {channels?.Count.ToString() ?? "null"}, текстовых {channels?.Values.Count(IsText) ?? 0}, " +
                       $"голосовых {channels?.Values.Count(IsVoice) ?? 0}, строк {ChannelsList.Children.Count}, " +
                       $"участник {(member != null ? "есть" : "НЕТ")}, синхронизирован {_guild.IsSynced}";
            }
            catch (Exception ex)
            {
                diag = "диагностика: " + Describe(ex);
            }
            VoiceDiagnostics.Log("Сервер: " + diag);

            // a failure is shown right on the page (a phone screenshot found the ActualTheme cast this way)
            if (channelsError != null)
                ChannelsList.Children.Add(DiagText(Loc.F("Guild_Error", channelsError)));
            if (voiceError != null)
                VoiceList.Children.Add(DiagText(Loc.F("Guild_Error", voiceError)));
        }

        private TextBlock DiagText(string text)
            => new TextBlock { Text = text, FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0), Foreground = MetroUi.Solid(0xF0A30A) };

        private static string Describe(Exception ex)
        {
            var line = ex.StackTrace?.Split('\n').FirstOrDefault()?.Trim();
            return $"{ex.GetType().Name}: {ex.Message}" + (string.IsNullOrEmpty(line) ? "" : $" ({line})");
        }

        // like the sidebar: owners see everything; without our member object we cannot check, so show the channel
        private bool CanSee(DiscordChannel channel)
        {
            try
            {
                var member = _guild.CurrentMember;
                if (member == null || member.IsOwner)
                    return true;
                return channel.PermissionsFor(member).HasPermission(Permissions.AccessChannels);
            }
            catch (Exception)
            {
                return true;
            }
        }

        private static bool IsText(DiscordChannel c)
            => c.Type == ChannelType.Text || c.Type == ChannelType.Announcement || (int)c.Type == 15 /* forum */ || (int)c.Type == 16 /* media */;

        private static bool IsVoice(DiscordChannel c) => c.Type == ChannelType.Voice || c.Type == ChannelType.Stage;

        /// <summary>Channels of one kind grouped like the sidebar: uncategorised first, then categories by position.</summary>
        private List<(DiscordChannel Category, List<DiscordChannel> Channels)> Grouped(Func<DiscordChannel, bool> kind)
        {
            var result = new List<(DiscordChannel, List<DiscordChannel>)>();
            var all = _guild.Channels.Values.Where(c => kind(c) && CanSee(c)).ToList();
            var loose = all.Where(c => c.ParentId == null).OrderBy(c => c.Position).ToList();
            if (loose.Count > 0)
                result.Add((null, loose));

            foreach (var category in _guild.Channels.Values.Where(c => c.Type == ChannelType.Category).OrderBy(c => c.Position))
            {
                var inside = all.Where(c => c.ParentId == category.Id).OrderBy(c => c.Position).ToList();
                if (inside.Count > 0)
                    result.Add((category, inside));
            }
            return result;
        }

        // ------------------------------------------------------------------ text channels

        private void BuildChannels()
        {
            ChannelsList.Children.Clear();
            foreach (var (category, channels) in Grouped(IsText))
            {
                if (category != null)
                    ChannelsList.Children.Add(Section(category.Name));
                foreach (var channel in channels)
                {
                    try
                    {
                        ChannelsList.Children.Add(ChannelRow(channel));
                        if (channel.Type == ChannelType.Text || channel.Type == ChannelType.Announcement)
                        {
                            var activeThreads = channel.Threads?
                                .Where(t => t != null && t.ThreadMetadata?.IsArchived != true)
                                .OrderByDescending(t => t.LastMessageId ?? t.Id);
                            if (activeThreads != null)
                            {
                                foreach (var thread in activeThreads)
                                    ChannelsList.Children.Add(ThreadRow(thread));
                            }
                        }
                    }
                    catch (Exception ex) { VoiceDiagnostics.Log($"Сервер: канал {channel.Type}", ex); }
                }
            }
            if (ChannelsList.Children.Count == 0)
                ChannelsList.Children.Add(new TextBlock { Text = Loc.T("Guild_NoChannels"), FontSize = 18, Foreground = MetroUi.Secondary(this) });
        }

        private TextBlock Section(string name)
            => new TextBlock
            {
                Text = (name ?? "").ToUpperInvariant(),
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                CharacterSpacing = 100,
                Foreground = MetroUi.Secondary(this),
                Margin = new Thickness(0, 16, 0, 6),
                TextTrimming = TextTrimming.CharacterEllipsis
            };

        private FrameworkElement ChannelRow(DiscordChannel channel)
        {
            var muted = Try(() => channel.IsMuted());
            var unread = !muted && Try(() => channel.IsUnread());
            var mentions = channel.ReadState?.MentionCount ?? 0;

            var row = new Grid { Tag = channel, Margin = new Thickness(0, 0, 0, 8), Background = new SolidColorBrush(Windows.UI.Colors.Transparent) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var prefix = channel.Type == ChannelType.Announcement ? Loc.T("Guild_Announcements") : (int)channel.Type == 15 ? Loc.T("Guild_Forum") : "";
            row.Children.Add(new TextBlock
            {
                Text = channel.Name,
                FontFamily = new FontFamily("Segoe UI"),
                FontWeight = unread ? FontWeights.Normal : FontWeights.Light,
                FontSize = 24,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = muted ? MetroUi.Dim(this) : unread ? MetroUi.Foreground(this) : MetroUi.Secondary(this)
            });
            if (prefix.Length > 0 || !string.IsNullOrEmpty(channel.Topic))
            {
                // small line under the name: kind and topic
                var stack = new StackPanel();
                var name = (TextBlock)row.Children[0];
                row.Children.Clear();
                stack.Children.Add(name);
                stack.Children.Add(new TextBlock
                {
                    Text = prefix + (channel.Topic ?? "").Replace('\n', ' '),
                    FontSize = 13,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Foreground = MetroUi.Secondary(this),
                    Margin = new Thickness(0, -2, 0, 0)
                });
                row.Children.Add(stack);
            }
            if (mentions > 0)
            {
                var counter = MetroUi.Counter(mentions);
                counter.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(counter, 1);
                row.Children.Add(counter);
            }

            MetroUi.Tilt(row, 0.98);
            row.Tapped += async (s, e) =>
            {
                try { await DiscordNavigationService.GetForCurrentView().NavigateAsync(channel); }
                catch (Exception ex) { VoiceDiagnostics.Log("Сервер: открыть канал", ex); }
            };
            row.RightTapped += (s, e) =>
            {
                e.Handled = true;
                ShowChannelNotificationsMenu(row, channel);
            };
            row.Holding += (s, e) =>
            {
                if (e.HoldingState == Windows.UI.Input.HoldingState.Started)
                {
                    e.Handled = true;
                    ShowChannelNotificationsMenu(row, channel);
                }
            };
            return row;
        }

        private FrameworkElement ThreadRow(DiscordThreadChannel thread)
        {
            var muted = Try(() => thread.IsMuted());
            var unread = !muted && Try(() => thread.IsUnread());
            var mentions = thread.ReadState?.MentionCount ?? 0;

            var row = new Grid { Tag = thread, Margin = new Thickness(20, -4, 0, 6), Background = new SolidColorBrush(Windows.UI.Colors.Transparent) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            row.Children.Add(new TextBlock
            {
                Text = "↳ " + thread.Name,
                FontFamily = new FontFamily("Segoe UI"),
                FontWeight = unread ? FontWeights.Normal : FontWeights.Light,
                FontSize = 16,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = muted ? MetroUi.Dim(this) : unread ? MetroUi.Foreground(this) : MetroUi.Secondary(this)
            });

            if (mentions > 0)
            {
                var counter = MetroUi.Counter(mentions);
                counter.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(counter, 1);
                row.Children.Add(counter);
            }

            MetroUi.Tilt(row, 0.98);
            ChatActions.Attach(row, thread.Id);
            row.Tapped += async (s, e) =>
            {
                try { await DiscordNavigationService.GetForCurrentView().NavigateAsync(thread); }
                catch (Exception ex) { VoiceDiagnostics.Log("Сервер: открыть ветку", ex); }
            };
            return row;
        }

        private void UpdateNotificationsButton()
        {
            if (_guild == null)
                return;
            if (InviteButton != null)
            {
                InviteButton.Visibility = Dialogs.CreateInviteDialog.CanCreateInviteInGuild(_guild)
                    ? Visibility.Visible
                    : Visibility.Collapsed;
                ToolTipService.SetToolTip(InviteButton, Loc.T("Header_Invite"));
            }
            if (EventsButton != null)
            {
                ToolTipService.SetToolTip(EventsButton, Loc.T("Events_Title"));
                // an event going on right now: the calendar in the accent colour, like the official "live" mark
                var live = Try(() => _guild.ScheduledEvents.Values.Any(ev => ev.Status == ScheduledGuildEventStatus.Active));
                if (live)
                    EventsIcon.Foreground = (Brush)Application.Current.Resources["SystemControlForegroundAccentBrush"];
                else
                    EventsIcon.ClearValue(IconElement.ForegroundProperty);
            }
            if (NotificationsButton == null || NotificationsIcon == null)
                return;
            var muted = Try(() => _guild.IsMuted());
            NotificationsIcon.Glyph = muted ? "\uE74F" : "\uE91C";
            NotificationsButton.Opacity = muted ? 0.6 : 1.0;
            ToolTipService.SetToolTip(NotificationsButton, Loc.T("Notif_MenuItem"));
        }

        private async void Invite_Click(object sender, RoutedEventArgs e)
        {
            if (_guild == null)
                return;
            await Dialogs.CreateInviteDialog.ShowForGuildAsync(_guild);
        }

        /// <summary>The gear: server settings, roles and the audit log, those the user may open.</summary>
        private void UpdateManageButton()
        {
            if (ManageButton == null)
                return;
            var any = _guild != null && (Dialogs.EditGuildDialog.CanEdit(_guild)
                || GuildManage.Has(_guild, GuildManage.ManageRoles)
                || Dialogs.AuditLogDialog.CanView(_guild));
            ManageButton.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
            ToolTipService.SetToolTip(ManageButton, Loc.T("GuildMenu_Manage"));
        }

        private void Manage_Click(object sender, RoutedEventArgs e)
        {
            var guild = _guild;
            if (guild == null)
                return;
            var flyout = new MenuFlyout();
            MenuFlyoutItem Item(string key, string glyph, Func<System.Threading.Tasks.Task> action)
            {
                var item = new MenuFlyoutItem
                {
                    Text = Loc.T(key),
                    Icon = new FontIcon { FontFamily = new FontFamily("Segoe MDL2 Assets"), Glyph = glyph },
                };
                item.Click += async (s, a) =>
                {
                    try { await action(); }
                    catch (Exception ex) { VoiceDiagnostics.Log("Сервер: " + key, ex); }
                };
                return item;
            }
            if (Dialogs.EditGuildDialog.CanEdit(guild))
                flyout.Items.Add(Item("GuildMenu_Edit", "\uE70F", async () =>
                {
                    if (await Dialogs.EditGuildDialog.ShowAsync(guild))
                        TitleText.Text = guild.Name;
                }));
            if (GuildManage.Has(guild, GuildManage.ManageRoles))
                flyout.Items.Add(Item("GuildMenu_Roles", "\uE8D7", () => Dialogs.RolesDialog.ShowAsync(guild)));
            if (Dialogs.AuditLogDialog.CanView(guild))
                flyout.Items.Add(Item("GuildMenu_AuditLog", "\uE81C", () => Dialogs.AuditLogDialog.ShowAsync(guild)));
            if (flyout.Items.Count > 0)
                flyout.ShowAt((FrameworkElement)sender);
        }

        private async void Events_Click(object sender, RoutedEventArgs e)
        {
            if (_guild == null)
                return;
            await Dialogs.GuildEventsDialog.ShowAsync(_guild);
            UpdateNotificationsButton();
        }

        private async void Notifications_Click(object sender, RoutedEventArgs e)
        {
            if (_guild == null)
                return;
            if (await Dialogs.NotificationSettingsDialog.ShowForGuildAsync(_guild))
            {
                UpdateNotificationsButton();
                BuildChannels();
            }
        }

        private void ShowChannelNotificationsMenu(FrameworkElement anchor, DiscordChannel channel)
        {
            var muted = Try(() => channel.IsMuted());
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
                if (await Dialogs.NotificationSettingsDialog.ShowForChannelAsync(channel))
                    BuildChannels();
            };
            flyout.Items.Add(item);
            ChatActions.Add(flyout.Items, channel.Id);

            if (channel.Type == ChannelType.Text || channel.Type == ChannelType.Announcement)
            {
                var threadsItem = new MenuFlyoutItem
                {
                    Text = Loc.T("Header_Threads"),
                    Icon = new FontIcon
                    {
                        FontFamily = new FontFamily("Segoe MDL2 Assets"),
                        Glyph = "\uE8BD",
                    }
                };
                threadsItem.Click += async (s, e) => await Dialogs.ThreadsDialog.ShowAsync(channel);
                flyout.Items.Add(threadsItem);
            }

            if (Dialogs.CreateInviteDialog.CanCreateInvite(channel))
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
                inviteItem.Click += async (s, e) => await Dialogs.CreateInviteDialog.ShowForChannelAsync(channel);
                flyout.Items.Add(inviteItem);
            }

            flyout.ShowAt(anchor);
        }

        // ------------------------------------------------------------------ voice channels

        private void BuildVoice()
        {
            VoiceList.Children.Clear();
            var currentVoice = (Window.Current.Content.FindChild<DiscordPage>()?.DataContext as DiscordPageViewModel)?.VoiceModel?.Channel?.Id;

            foreach (var (category, channels) in Grouped(IsVoice))
            {
                if (category != null)
                    VoiceList.Children.Add(Section(category.Name));
                foreach (var channel in channels)
                {
                    try { VoiceList.Children.Add(VoiceRow(channel, channel.Id == currentVoice)); }
                    catch (Exception ex) { VoiceDiagnostics.Log("Сервер: голосовой", ex); }
                }
            }
            if (VoiceList.Children.Count == 0)
                VoiceList.Children.Add(new TextBlock { Text = Loc.T("Guild_NoVoice"), FontSize = 18, Foreground = MetroUi.Secondary(this) });
        }

        private FrameworkElement VoiceRow(DiscordChannel channel, bool current)
        {
            var people = new List<DiscordVoiceState>();
            foreach (var state in _guild.VoiceStates.Values)
            {
                try
                {
                    if (state?.Channel?.Id == channel.Id && state.User != null)
                        people.Add(state);
                }
                catch (Exception) { }
            }
            // people streaming first, like the official call view
            people = people.OrderByDescending(p => p.IsSelfStream).ThenBy(p => p.User.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToList();

            var row = new StackPanel { Margin = new Thickness(0, 0, 0, 12), Background = new SolidColorBrush(Windows.UI.Colors.Transparent) };
            var head = new Grid();
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            head.Children.Add(new TextBlock
            {
                Text = channel.Name,
                FontFamily = new FontFamily("Segoe UI"),
                FontWeight = people.Count > 0 ? FontWeights.Normal : FontWeights.Light,
                FontSize = 24,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = people.Count > 0 ? MetroUi.Foreground(this) : MetroUi.Secondary(this)
            });
            var chat = VoiceChatButton(channel);
            Grid.SetColumn(chat, 1);
            head.Children.Add(chat);
            row.Children.Add(head);

            var streams = people.Count(p => p.IsSelfStream);
            var line = current ? Loc.T("Guild_YouAreHere") : people.Count > 0 ? Loc.Plural("People", people.Count) : Loc.T("Guild_Empty");
            if (streams > 0)
                line += streams == 1 ? Loc.T("Guild_OneStream") : Loc.F("Guild_Streams", streams);
            if (channel.Type == ChannelType.Stage)
                line = Loc.T("Guild_Stage") + line;
            row.Children.Add(new TextBlock
            {
                Text = line,
                FontSize = 13,
                Foreground = current ? new SolidColorBrush(MetroColors.Accent()) : MetroUi.Secondary(this)
            });

            // each person on its own line: photo, name, muted/deafened, and a red LIVE badge that opens the stream
            const int shown = 12;
            foreach (var state in people.Take(shown))
            {
                try { row.Children.Add(PersonLine(channel, state)); }
                catch (Exception ex) { VoiceDiagnostics.Log("Сервер: участник", ex); }
            }
            if (people.Count > shown)
                row.Children.Add(new TextBlock { Text = Loc.F("Guild_AndMore", people.Count - shown), FontSize = 14, Margin = new Thickness(0, 4, 0, 0), Foreground = MetroUi.Secondary(this) });

            MetroUi.Tilt(row, 0.98);
            row.Tapped += async (s, e) =>
            {
                // joins the channel, or just shows the call view when already in it
                try { await DiscordNavigationService.GetForCurrentView().NavigateAsync(channel); }
                catch (Exception ex) { VoiceDiagnostics.Log("Сервер: голосовой канал", ex); }
            };
            row.Holding += (s, e) =>
            {
                if (e.HoldingState == Windows.UI.Input.HoldingState.Started)
                {
                    e.Handled = true;
                    ShowVoiceMenu(row, channel);
                }
            };
            row.RightTapped += (s, e) =>
            {
                e.Handled = true;
                ShowVoiceMenu(row, channel);
            };
            return row;
        }

        /// <summary>
        /// The voice channel's text chat, as in the official clients: readable and writable without joining the
        /// call. Accent-coloured when there is something unread, with the number of mentions.
        /// </summary>
        private FrameworkElement VoiceChatButton(DiscordChannel channel)
        {
            var muted = Try(() => channel.IsMuted());
            var unread = !muted && Try(() => channel.IsUnread());
            var mentions = channel.ReadState?.MentionCount ?? 0;

            var content = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            if (mentions > 0)
            {
                content.Children.Add(new Border
                {
                    Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xE8, 0x11, 0x23)),
                    Padding = new Thickness(5, 0, 5, 1),
                    Margin = new Thickness(0, 0, 6, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock { Text = mentions.ToString(), FontSize = 13, Foreground = new SolidColorBrush(Windows.UI.Colors.White) },
                });
            }
            content.Children.Add(new FontIcon
            {
                FontFamily = new FontFamily("Segoe MDL2 Assets"),
                Glyph = "\uE8BD",
                FontSize = 20,
                Foreground = unread ? new SolidColorBrush(MetroColors.Accent()) : MetroUi.Secondary(this),
            });
            var button = new Border
            {
                Child = content,
                MinWidth = 44,
                Height = 44,
                Padding = new Thickness(8, 0, 4, 0),
                Background = new SolidColorBrush(Windows.UI.Colors.Transparent),
                VerticalAlignment = VerticalAlignment.Center,
            };
            ToolTipService.SetToolTip(button, Loc.T("Guild_VoiceChat"));
            button.Tapped += (s, e) =>
            {
                // the row itself joins the call: the chat button must not
                e.Handled = true;
                OpenVoiceChat(channel);
            };
            return button;
        }

        private async void OpenVoiceChat(DiscordChannel channel)
        {
            try
            {
                VoiceDiagnostics.Log("Сервер: открываю чат голосового канала");
                await DiscordNavigationService.OpenChatAsync(Frame, channel);
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Сервер: чат голосового канала", ex);
            }
        }

        private void ShowVoiceMenu(FrameworkElement anchor, DiscordChannel channel)
        {
            var flyout = new MenuFlyout();
            MenuFlyoutItem Item(string key, string glyph, Action action)
            {
                var item = new MenuFlyoutItem
                {
                    Text = Loc.T(key),
                    Icon = new FontIcon { FontFamily = new FontFamily("Segoe MDL2 Assets"), Glyph = glyph },
                };
                item.Click += (s, e) => action();
                return item;
            }
            flyout.Items.Add(Item("Guild_VoiceJoin", "\uE717", async () =>
            {
                try { await DiscordNavigationService.GetForCurrentView().NavigateAsync(channel); }
                catch (Exception ex) { VoiceDiagnostics.Log("Сервер: голосовой канал", ex); }
            }));
            flyout.Items.Add(Item("Guild_VoiceChat", "\uE8BD", () => OpenVoiceChat(channel)));
            ChatActions.Add(flyout.Items, channel.Id);
            flyout.Items.Add(Item("Notif_MenuItem", Try(() => channel.IsMuted()) ? "\uE74F" : "\uE91C", async () =>
            {
                if (await Dialogs.NotificationSettingsDialog.ShowForChannelAsync(channel))
                    BuildVoice();
            }));
            flyout.ShowAt(anchor);
        }

        private FrameworkElement PersonLine(DiscordChannel channel, DiscordVoiceState state)
        {
            var user = state.User;
            // not state.Member: voice states from the initial guild load carry no member object and that getter
            // throws NullReferenceException, which hid every participant
            var name = user.DisplayName;
            try
            {
                if (_guild.Members.TryGetValue(user.Id, out var member) && member != null && !string.IsNullOrEmpty(member.DisplayName))
                    name = member.DisplayName;
            }
            catch (Exception) { }
            var line = new Grid { Margin = new Thickness(0, 8, 0, 0) };
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            line.Children.Add(MetroUi.Photo(user.GetAvatarUrl(ImageFormat.Png, 64), name, user.Id, 44));

            var text = new TextBlock
            {
                Text = name,
                FontSize = 18,
                FontFamily = new FontFamily("Segoe UI"),
                FontWeight = FontWeights.SemiLight,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = MetroUi.Foreground(this)
            };
            var tagChip = MetroUi.GuildTag(this, user.PrimaryGuild, compact: true);
            if (tagChip != null)
            {
                var nameRow = new Grid { Margin = new Thickness(12, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left };
                nameRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                nameRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                nameRow.Children.Add(text);
                Grid.SetColumn(tagChip, 1);
                nameRow.Children.Add(tagChip);
                Grid.SetColumn(nameRow, 1);
                line.Children.Add(nameRow);
            }
            else
            {
                text.Margin = new Thickness(12, 0, 8, 0);
                Grid.SetColumn(text, 1);
                line.Children.Add(text);
            }

            var marks = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            if (state.IsSelfMuted || state.IsServerMuted || state.IsSuppressed)
                marks.Children.Add(Mark(""));
            if (state.IsSelfDeafened || state.IsServerDeafened)
                marks.Children.Add(Mark(""));
            if (state.IsSelfStream)
            {
                var live = new Border
                {
                    Background = MetroUi.Solid(0xE51400),
                    Padding = new Thickness(8, 2, 8, 3),
                    Margin = new Thickness(8, 0, 0, 0),
                    Child = new TextBlock { Text = "LIVE", FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Windows.UI.Colors.White) }
                };
                MetroUi.Tilt(live);
                live.Tapped += async (s, e) =>
                {
                    e.Handled = true; // the stream, not joining the channel
                    try { await DiscordNavigationService.GetForCurrentView().NavigateToStreamAsync(channel, user.Id, name); }
                    catch (Exception ex) { VoiceDiagnostics.Log("Сервер: трансляция", ex); }
                };
                marks.Children.Add(live);
            }
            Grid.SetColumn(marks, 2);
            line.Children.Add(marks);
            return line;
        }

        private FontIcon Mark(string glyph)
            => new FontIcon
            {
                FontFamily = new FontFamily("Segoe MDL2 Assets"),
                Glyph = glyph,
                FontSize = 16,
                Margin = new Thickness(6, 0, 0, 0),
                Foreground = MetroUi.Secondary(this)
            };

        private static bool Try(Func<bool> f)
        {
            try { return f(); } catch (Exception) { return false; }
        }

        // ------------------------------------------------------------------ members

        private void SafeBuildMembers(bool animate)
        {
            try
            {
                BuildMembers();
                _membersBuilt = true;
                if (animate)
                    MetroTransitions.FeatherAfterLayout(MembersList, 30, 28, 10);
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Сервер: участники", ex);
                MembersList?.Children.Add(DiagText(Loc.F("Guild_Error", Describe(ex))));
            }
        }

        private void BuildMembers()
        {
            if (MembersList == null || _guild == null)
                return;

            MembersList.Children.Clear();
            var discord = DiscordManager.Discord;
            if (discord == null)
                return;

            const int maxShown = 120;
            var allMembers = _guild.Members?.Values?.Where(m => m != null).ToList() ?? new List<DiscordMember>();
            if (allMembers.Count == 0)
            {
                MembersList.Children.Add(new TextBlock
                {
                    Text = Loc.T("Guild_NoMembers"),
                    FontSize = 18,
                    Foreground = MetroUi.Secondary(this)
                });
                return;
            }

            // Online / idle / DND members first (grouped by hoisted role, or "ONLINE"), then offline.
            var entries = allMembers.Select(m =>
            {
                var statusText = ServersHubPage.PresenceText(discord, m.Id, out var bar);
                DiscordRole hoisted = null;
                try
                {
                    hoisted = m.Roles?.Where(r => r != null && r.IsHoisted).OrderByDescending(r => r.Position).FirstOrDefault();
                }
                catch (Exception) { }
                return new
                {
                    Member = m,
                    Name = string.IsNullOrWhiteSpace(m.DisplayName) ? (m.Username ?? "?") : m.DisplayName,
                    StatusText = statusText,
                    Bar = bar,
                    Online = bar != null,
                    Hoisted = hoisted
                };
            }).ToList();

            var onlineGroups = entries
                .Where(x => x.Online)
                .GroupBy(x => x.Hoisted)
                .OrderByDescending(g => g.Key?.Position ?? int.MinValue);

            var offline = entries
                .Where(x => !x.Online)
                .OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();

            var rendered = 0;
            var total = entries.Count;

            void AddHeader(string title, int count, bool first)
            {
                MembersList.Children.Add(new TextBlock
                {
                    Text = $"{title} — {count}".ToUpperInvariant(),
                    FontSize = 13,
                    FontWeight = FontWeights.SemiBold,
                    CharacterSpacing = 100,
                    Foreground = MetroUi.Secondary(this),
                    Margin = new Thickness(0, first ? 4 : 18, 0, 10)
                });
            }

            foreach (var group in onlineGroups)
            {
                if (rendered >= maxShown)
                    break;
                var items = group.OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
                var headerTitle = group.Key != null ? group.Key.Name : Loc.T("Guild_MembersOnline");
                AddHeader(headerTitle, items.Count, rendered == 0);

                foreach (var entry in items)
                {
                    if (rendered >= maxShown)
                        break;
                    AddMemberRow(entry.Member, entry.Name, entry.StatusText, entry.Bar);
                    rendered++;
                }
            }

            if (offline.Count > 0 && rendered < maxShown)
            {
                AddHeader(Loc.T("Guild_MembersOffline"), offline.Count, rendered == 0);
                foreach (var entry in offline)
                {
                    if (rendered >= maxShown)
                        break;
                    AddMemberRow(entry.Member, entry.Name, entry.StatusText, null);
                    rendered++;
                }
            }

            if (total > rendered)
            {
                MembersList.Children.Add(new TextBlock
                {
                    Text = Loc.F("Guild_AndMore", total - rendered),
                    FontSize = 14,
                    Margin = new Thickness(0, 8, 0, 0),
                    Foreground = MetroUi.Secondary(this)
                });
            }
        }

        private void AddMemberRow(DiscordMember member, string name, string subtitle, Brush statusBar)
        {
            var avatarUrl = member.GetAvatarUrl(ImageFormat.Png, 64);
            var photo = MetroUi.Photo(avatarUrl, name, member.Id, 52);
            var row = MetroUi.Row(this, photo, name, subtitle, false, statusBar, member.PrimaryGuild);
            var guildId = _guild.Id;
            var userId = member.Id;
            row.Tapped += async (s, e) =>
            {
                try
                {
                    await OverlayService.GetForCurrentView()
                        .ShowOverlayAsync<UserInfoOverlayPage>(new UserViewModel(userId, guildId));
                }
                catch (Exception ex)
                {
                    VoiceDiagnostics.Log("Сервер: профиль участника", ex);
                }
            };
            MembersList.Children.Add(row);
        }
    }
}
