using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DSharpPlus;
using DSharpPlus.Entities;
using Unicord.Universal.Extensions;
using Unicord.Universal.Pages;
using Unicord.Universal.Pages.Subpages;
using Unicord.Universal.Services;
using Unicord.Universal.Themes;
using Unicord.Universal.Utilities;
using Windows.System;
using Windows.UI;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;

namespace Unicord.Universal.Dialogs
{
    /// <summary>
    /// Fast in-memory Metro dialog to jump straight to any accessible DM, server channel, voice channel, or server
    /// (button on Start hub and Ctrl+K anywhere in the app; zero network requests).
    /// </summary>
    internal sealed class QuickSwitcherDialog : ContentDialog
    {
        private enum TargetKind
        {
            Dm,
            TextChannel,
            ForumChannel,
            VoiceChannel,
            Guild
        }

        private sealed class Target
        {
            public TargetKind Kind;
            public DiscordChannel Channel;
            public DiscordGuild Guild;
            public string Title;
            public string Subtitle;
            public bool Unread;
            public int MentionCount;
            public bool Muted;
            public ulong SortOrder;
        }

        private static bool _isOpen;

        private readonly DiscordClient _client;
        private readonly List<Target> _all;
        private readonly TextBox _search;
        private readonly ListView _list;
        private readonly TextBlock _emptyText;
        private readonly DispatcherTimer _searchTimer;

        private QuickSwitcherDialog(DiscordClient client, List<Target> targets)
        {
            _client = client;
            _all = targets ?? new List<Target>();

            UIUtilities.ApplyMetroDialogStyle(this, Loc.T("QuickSwitch_Title"));

            _searchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
            _searchTimer.Tick += (s, e) =>
            {
                _searchTimer.Stop();
                Fill();
            };

            _search = new TextBox
            {
                PlaceholderText = Loc.T("QuickSwitch_SearchPlaceholder"),
                BorderThickness = new Thickness(2),
                Margin = new Thickness(0, 0, 0, 6),
            };
            _search.TextChanged += (s, e) =>
            {
                _searchTimer.Stop();
                _searchTimer.Start();
            };
            _search.KeyDown += OnSearchKeyDown;

            var hint = new TextBlock
            {
                Text = Loc.T("QuickSwitch_PrefixHint"),
                FontSize = 12,
                Opacity = 0.65,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 8),
            };

            var top = new StackPanel();
            top.Children.Add(_search);
            top.Children.Add(hint);

            _list = new ListView
            {
                Height = 300,
                SelectionMode = ListViewSelectionMode.Single,
                IsItemClickEnabled = true,
                ItemContainerStyle = UIUtilities.CreateStretchListItemStyle(),
            };
            _list.ItemClick += OnItemClick;

            _emptyText = new TextBlock
            {
                Text = Loc.T("Common_NothingFound"),
                FontSize = 14,
                Opacity = 0.7,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 8, 0, 8),
                Visibility = Visibility.Collapsed,
            };

            var listHost = new Grid();
            listHost.Children.Add(_list);
            listHost.Children.Add(_emptyText);

            var closeButton = UIUtilities.CreateMetroDialogButton(Loc.T("QuickSwitch_Close"), accent: false);
            closeButton.HorizontalAlignment = HorizontalAlignment.Right;
            closeButton.MinWidth = 108;
            closeButton.Margin = new Thickness(0, 10, 0, 0);
            closeButton.Click += (s, e) => Hide();

            var root = new Grid();
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            Grid.SetRow(top, 0);
            Grid.SetRow(listHost, 1);
            Grid.SetRow(closeButton, 2);
            root.Children.Add(top);
            root.Children.Add(listHost);
            root.Children.Add(closeButton);

            Content = root;

            Opened += (s, e) => _search.Focus(FocusState.Programmatic);
            Closed += (s, e) => _searchTimer.Stop();
            Fill();
        }

        public static async Task ShowAsync()
        {
            if (_isOpen)
                return;

            var client = DiscordManager.Discord;
            if (client == null)
                return;

            _isOpen = true;
            try
            {
                var dmLabel = Loc.T("Forward_Direct");
                var guildLabel = Loc.T("QuickSwitch_Guild");
                var targets = await Task.Run(() => BuildTargets(client, dmLabel, guildLabel));
                var dlg = new QuickSwitcherDialog(client, targets);
                await ((ContentDialog)dlg).ShowAsync();
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Быстрый переход", ex);
            }
            finally
            {
                _isOpen = false;
            }
        }

        private static bool IsOverrideMuted(DiscordUserChannelSettings channelOverride, DateTimeOffset now)
        {
            if (channelOverride == null || !channelOverride.Muted)
                return false;

            if (channelOverride.MuteConfig != null)
            {
                var endTime = channelOverride.MuteConfig.EndTime;
                if (endTime.HasValue)
                    return endTime.Value > now;
            }

            return true;
        }

        private static List<Target> BuildTargets(DiscordClient client, string dmLabel, string guildLabel)
        {
            var targets = new List<Target>();
            var now = DateTimeOffset.UtcNow;

            foreach (var dm in client.PrivateChannels.Values.ToArray().OrderByDescending(c => c.LastMessageId ?? 0))
            {
                var names = dm.Recipients?.Where(r => r != null).Select(r => r.DisplayName ?? r.Username).ToList()
                    ?? new List<string>();
                var title = !string.IsNullOrWhiteSpace(dm.Name) ? dm.Name : string.Join(", ", names);
                if (string.IsNullOrWhiteSpace(title))
                    continue;

                var muted = SafeBool(() => dm.IsMuted());
                var mentions = dm.ReadState?.MentionCount ?? 0;
                var unread = !muted && (mentions > 0 || SafeBool(() => dm.IsUnread()));
                targets.Add(new Target
                {
                    Kind = TargetKind.Dm,
                    Channel = dm,
                    Title = title,
                    Subtitle = dmLabel,
                    Unread = unread,
                    MentionCount = mentions,
                    Muted = muted,
                    SortOrder = dm.LastMessageId ?? dm.Id,
                });
            }

            foreach (var guild in client.Guilds.Values.ToArray())
            {
                client.UserGuildSettings.TryGetValue(guild.Id, out var guildSettings);
                var guildMuted = guildSettings != null && guildSettings.Muted
                    && (guildSettings.MuteConfig == null
                        || !guildSettings.MuteConfig.EndTime.HasValue
                        || guildSettings.MuteConfig.EndTime.Value > now);

                Dictionary<ulong, DiscordUserChannelSettings> overrideMap = null;
                if (guildSettings?.ChannelOverrides != null)
                {
                    overrideMap = new Dictionary<ulong, DiscordUserChannelSettings>();
                    foreach (var ov in guildSettings.ChannelOverrides)
                    {
                        if (ov != null)
                            overrideMap[ov.ChannelId] = ov;
                    }
                }

                var guildChannels = guild.Channels.Values.ToArray();
                int guildMentions = 0;
                bool guildUnread = false;
                foreach (var ch in guildChannels)
                {
                    guildMentions += ch.ReadState?.MentionCount ?? 0;
                    if (!guildMuted && !guildUnread && ch.Type != ChannelType.Category && ch.Type != ChannelType.Voice && ch.Type != ChannelType.Stage)
                    {
                        bool ovMuted = overrideMap != null && overrideMap.TryGetValue(ch.Id, out var ov) && IsOverrideMuted(ov, now);
                        if (!ovMuted && SafeBool(() => ch.IsUnread()))
                            guildUnread = true;
                    }
                }

                targets.Add(new Target
                {
                    Kind = TargetKind.Guild,
                    Guild = guild,
                    Title = guild.Name,
                    Subtitle = guildLabel,
                    Unread = guildUnread,
                    MentionCount = guildMentions,
                    Muted = guildMuted,
                    SortOrder = 0,
                });

                var orderedChannels = guildChannels;
                Array.Sort(orderedChannels, (a, b) => a.Position.CompareTo(b.Position));
                foreach (var ch in orderedChannels)
                {
                    if (ch.Type == ChannelType.Category)
                        continue;

                    if (!CanSee(guild, ch))
                        continue;

                    TargetKind kind;
                    if (ch.Type == ChannelType.Voice || ch.Type == ChannelType.Stage)
                        kind = TargetKind.VoiceChannel;
                    else if ((int)ch.Type == 15 || (int)ch.Type == 16)
                        kind = TargetKind.ForumChannel;
                    else if (ch.Type == ChannelType.Text || ch.Type == ChannelType.Announcement || ch.IsText())
                        kind = TargetKind.TextChannel;
                    else
                        continue;

                    bool chMuted = overrideMap != null && overrideMap.TryGetValue(ch.Id, out var ov) && IsOverrideMuted(ov, now);
                    bool catMuted = !chMuted && ch.ParentId.HasValue && overrideMap != null
                        && overrideMap.TryGetValue(ch.ParentId.Value, out var catOv) && IsOverrideMuted(catOv, now);
                    var muted = guildMuted || chMuted || catMuted;
                    var mentions = ch.ReadState?.MentionCount ?? 0;
                    var unread = !muted && kind != TargetKind.VoiceChannel && SafeBool(() => ch.IsUnread());
                    var cat = ch.Parent?.Name;
                    var subtitle = string.IsNullOrWhiteSpace(cat) ? guild.Name : $"{guild.Name} / {cat}";

                    targets.Add(new Target
                    {
                        Kind = kind,
                        Channel = ch,
                        Guild = guild,
                        Title = ch.Name ?? "",
                        Subtitle = subtitle,
                        Unread = unread,
                        MentionCount = mentions,
                        Muted = muted,
                        SortOrder = ch.LastMessageId ?? 0,
                    });
                }
            }

            return targets;
        }

        private static bool CanSee(DiscordGuild guild, DiscordChannel ch)
        {
            try
            {
                var member = guild.CurrentMember;
                if (member == null || member.IsOwner)
                    return true;
                return ch.PermissionsFor(member).HasPermission(Permissions.AccessChannels);
            }
            catch
            {
                return true;
            }
        }

        private static bool SafeBool(Func<bool> fn)
        {
            try { return fn(); }
            catch { return false; }
        }

        private void Fill()
        {
            var raw = _search.Text?.Trim() ?? "";
            TargetKind? filterKind = null;
            bool filterTextOrForum = false;

            if (raw.Length > 0)
            {
                if (raw[0] == '@') { filterKind = TargetKind.Dm; raw = raw.Substring(1).TrimStart(); }
                else if (raw[0] == '#') { filterTextOrForum = true; raw = raw.Substring(1).TrimStart(); }
                else if (raw[0] == '!') { filterKind = TargetKind.VoiceChannel; raw = raw.Substring(1).TrimStart(); }
                else if (raw[0] == '*') { filterKind = TargetKind.Guild; raw = raw.Substring(1).TrimStart(); }
            }

            IEnumerable<Target> pool = _all;
            if (filterTextOrForum)
                pool = pool.Where(t => t.Kind == TargetKind.TextChannel || t.Kind == TargetKind.ForumChannel);
            else if (filterKind.HasValue)
                pool = pool.Where(t => t.Kind == filterKind.Value);

            List<Target> shown;
            if (string.IsNullOrEmpty(raw))
            {
                shown = pool
                    .OrderByDescending(t => t.MentionCount > 0 ? 3 : t.Unread ? 2 : t.Kind == TargetKind.Dm ? 1 : 0)
                    .ThenByDescending(t => t.SortOrder)
                    .Take(40)
                    .ToList();
            }
            else
            {
                shown = pool
                    .Select(t => (Target: t, Score: Score(t, raw)))
                    .Where(x => x.Score > 0)
                    .OrderByDescending(x => x.Score)
                    .ThenByDescending(x => x.Target.SortOrder)
                    .Select(x => x.Target)
                    .Take(40)
                    .ToList();
            }

            var divider = Application.Current?.Resources != null
                && Application.Current.Resources.TryGetValue("SystemControlForegroundBaseLowBrush", out var divRes)
                ? divRes as Brush
                : null;

            _list.Items.Clear();
            foreach (var target in shown)
            {
                _list.Items.Add(BuildRow(target, divider));
            }

            _emptyText.Visibility = shown.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (_list.Items.Count > 0)
                _list.SelectedIndex = 0;
        }

        private static int Score(Target target, string query)
        {
            var title = target.Title ?? "";
            var subtitle = target.Subtitle ?? "";
            int s = 0;

            if (title.Equals(query, StringComparison.CurrentCultureIgnoreCase))
                s = 500;
            else if (title.StartsWith(query, StringComparison.CurrentCultureIgnoreCase))
                s = 400;
            else if (title.IndexOf(" " + query, StringComparison.CurrentCultureIgnoreCase) >= 0
                  || title.IndexOf("-" + query, StringComparison.CurrentCultureIgnoreCase) >= 0)
                s = 320;
            else if (title.IndexOf(query, StringComparison.CurrentCultureIgnoreCase) >= 0)
                s = 250;
            else if (IsSubsequence(title, query))
                s = 130;
            else if (subtitle.IndexOf(query, StringComparison.CurrentCultureIgnoreCase) >= 0)
                s = 80;

            if (s == 0)
                return 0;

            if (subtitle.IndexOf(query, StringComparison.CurrentCultureIgnoreCase) >= 0)
                s += 25;
            if (target.MentionCount > 0)
                s += 30;
            else if (target.Unread)
                s += 15;
            if (target.Kind == TargetKind.Dm)
                s += 10;

            return s;
        }

        private static bool IsSubsequence(string text, string query)
        {
            if (string.IsNullOrEmpty(text) || query.Length > text.Length)
                return false;

            int qi = 0;
            for (int ti = 0; ti < text.Length && qi < query.Length; ti++)
            {
                if (char.ToLowerInvariant(text[ti]) == char.ToLowerInvariant(query[qi]))
                    qi++;
            }
            return qi == query.Length;
        }

        private static FrameworkElement BuildRow(Target target, Brush divider)
        {
            var row = new Grid
            {
                Opacity = target.Muted && !target.Unread ? 0.6 : 1.0,
            };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            FrameworkElement icon;
            switch (target.Kind)
            {
                case TargetKind.Dm:
                    icon = new TextBlock { Text = "@", FontSize = 16, FontWeight = FontWeights.SemiBold, Opacity = 0.75, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                    break;
                case TargetKind.VoiceChannel:
                    icon = new FontIcon { FontFamily = new FontFamily("Segoe MDL2 Assets"), Glyph = "\uE767", FontSize = 14, Opacity = 0.75, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                    break;
                case TargetKind.ForumChannel:
                    icon = new FontIcon { FontFamily = new FontFamily("Segoe MDL2 Assets"), Glyph = "\uE8F2", FontSize = 14, Opacity = 0.75, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                    break;
                case TargetKind.Guild:
                    icon = new FontIcon { FontFamily = new FontFamily("Segoe MDL2 Assets"), Glyph = "\uE774", FontSize = 14, Opacity = 0.75, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                    break;
                default:
                    icon = new TextBlock { Text = "#", FontSize = 16, FontWeight = FontWeights.SemiBold, Opacity = 0.75, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                    break;
            }
            row.Children.Add(icon);

            var textStack = new StackPanel { Margin = new Thickness(8, 0, 8, 0) };
            textStack.Children.Add(new TextBlock
            {
                Text = target.Title,
                FontSize = 16,
                FontWeight = target.Unread ? FontWeights.SemiBold : FontWeights.Normal,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            textStack.Children.Add(new TextBlock
            {
                Text = target.Subtitle ?? "",
                FontSize = 12,
                Opacity = 0.68,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            Grid.SetColumn(textStack, 1);
            row.Children.Add(textStack);

            if (target.MentionCount > 0)
            {
                var badge = new Border
                {
                    Background = new SolidColorBrush(Color.FromArgb(255, 0xE5, 0x14, 0x00)),
                    Padding = new Thickness(6, 1, 6, 2),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = target.MentionCount > 99 ? "99+" : target.MentionCount.ToString(),
                        FontSize = 11,
                        FontWeight = FontWeights.Bold,
                        Foreground = new SolidColorBrush(Colors.White),
                    }
                };
                Grid.SetColumn(badge, 2);
                row.Children.Add(badge);
            }
            else if (target.Unread)
            {
                var dotBrush = Application.Current?.Resources != null
                    && Application.Current.Resources.TryGetValue("SystemControlBackgroundAccentBrush", out var accRes)
                    ? accRes as Brush
                    : null;
                var dot = new Border
                {
                    Width = 8,
                    Height = 8,
                    Background = dotBrush ?? new SolidColorBrush(Colors.White),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                Grid.SetColumn(dot, 2);
                row.Children.Add(dot);
            }

            return new Border
            {
                Tag = target,
                BorderBrush = divider,
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(4, 8, 4, 8),
                Child = row,
            };
        }

        private async void OnSearchKeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.Down && _list.Items.Count > 0)
            {
                e.Handled = true;
                var next = _list.SelectedIndex + 1;
                if (next < _list.Items.Count)
                {
                    _list.SelectedIndex = next;
                    _list.ScrollIntoView(_list.SelectedItem);
                }
            }
            else if (e.Key == VirtualKey.Up && _list.Items.Count > 0)
            {
                e.Handled = true;
                var prev = _list.SelectedIndex - 1;
                if (prev >= 0)
                {
                    _list.SelectedIndex = prev;
                    _list.ScrollIntoView(_list.SelectedItem);
                }
            }
            else if (e.Key == VirtualKey.Enter)
            {
                e.Handled = true;
                var item = (_list.SelectedItem ?? _list.Items.FirstOrDefault()) as FrameworkElement;
                if (item?.Tag is Target target)
                    await NavigateToTargetAsync(target);
            }
            else if (e.Key == VirtualKey.Escape)
            {
                e.Handled = true;
                Hide();
            }
        }

        private async void OnItemClick(object sender, ItemClickEventArgs e)
        {
            if ((e.ClickedItem as FrameworkElement)?.Tag is Target target)
                await NavigateToTargetAsync(target);
        }

        private async Task NavigateToTargetAsync(Target target)
        {
            Hide();
            if (target.Channel != null)
            {
                await DiscordNavigationService.GetForCurrentView().NavigateAsync(target.Channel);
                return;
            }

            if (target.Guild != null)
            {
                var discordPage = Window.Current?.Content?.FindChild<DiscordPage>();
                if (discordPage == null)
                    return;

                SplitPaneService.GetForCurrentView().CloseAllPanes();
                if (ThemeResources.LoadedTheme == AppTheme.OLED || Window.Current.Bounds.Width <= SplitPaneService.TWO_PANE_BREAKPOINT)
                {
                    discordPage.MainFrame.Navigate(typeof(GuildHubPage), target.Guild);
                }
                else
                {
                    discordPage.LeftSidebarFrame.Navigate(typeof(GuildChannelListPage), target.Guild);
                }
            }
        }
    }
}
