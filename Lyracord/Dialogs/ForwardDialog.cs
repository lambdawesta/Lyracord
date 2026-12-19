using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DSharpPlus;
using DSharpPlus.Entities;
using Unicord.Universal.Services;
using Unicord.Universal.Utilities;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;

namespace Unicord.Universal.Dialogs
{
    /// <summary>
    /// "Forward" for a message, like the official client: pick a chat (recent direct messages first, then the
    /// channels of the current server; search finds any channel you can write in) and the message is forwarded there.
    /// </summary>
    internal sealed class ForwardDialog : ContentDialog
    {
        private sealed class Target
        {
            public DiscordChannel Channel;
            public string Title;
            public string Subtitle;
        }

        private readonly DiscordMessage _message;
        private readonly DiscordClient _client;
        private readonly List<Target> _all;
        private readonly TextBox _search;
        private readonly ListView _list;

        private ForwardDialog(DiscordMessage message, DiscordClient client)
        {
            _message = message;
            _client = client;
            _all = BuildTargets();

            Title = Loc.T("Forward_Title");
            CloseButtonText = Loc.T("Bot_ModalCancel");
            UIUtilities.KeepClearOfSystemBars(this);

            _search = new TextBox { PlaceholderText = Loc.T("Forward_Search"), Margin = new Thickness(0, 0, 0, 8) };
            _search.TextChanged += (s, e) => Fill();
            _list = new ListView
            {
                MaxHeight = 320,
                SelectionMode = ListViewSelectionMode.None,
                IsItemClickEnabled = true,
            };
            _list.ItemClick += OnItemClick;

            var panel = new StackPanel();
            panel.Children.Add(_search);
            panel.Children.Add(_list);
            Content = panel;
            Fill();
        }

        public static async Task ShowAsync(DiscordMessage message)
        {
            try
            {
                var client = message.Discord as DiscordClient ?? DiscordManager.Discord;
                await new ForwardDialog(message, client).ShowAsync();
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Пересылка: окно", ex);
            }
        }

        private List<Target> BuildTargets()
        {
            var targets = new List<Target>();
            var dmLabel = Loc.T("Forward_Direct");
            foreach (var dm in _client.PrivateChannels.Values.OrderByDescending(c => c.LastMessageId ?? 0))
            {
                var names = dm.Recipients?.Where(r => r != null).Select(r => r.DisplayName ?? r.Username).ToList() ?? new List<string>();
                var title = !string.IsNullOrWhiteSpace(dm.Name) ? dm.Name : string.Join(", ", names);
                if (string.IsNullOrWhiteSpace(title))
                    continue;
                targets.Add(new Target { Channel = dm, Title = title, Subtitle = dmLabel });
            }

            var currentGuild = _message.Channel?.GuildId;
            foreach (var guild in _client.Guilds.Values.OrderBy(g => g.Id == currentGuild ? 0 : 1))
            {
                foreach (var channel in guild.Channels.Values
                    .Where(c => c.Type == ChannelType.Text || c.Type == ChannelType.Announcement)
                    .OrderBy(c => c.Position))
                {
                    bool canWrite;
                    try { canWrite = channel.CurrentPermissions.HasPermission(Permissions.SendMessages); }
                    catch (Exception) { canWrite = false; }
                    if (!canWrite)
                        continue;
                    targets.Add(new Target { Channel = channel, Title = "#" + channel.Name, Subtitle = guild.Name });
                }
            }
            return targets;
        }

        private void Fill()
        {
            var query = _search.Text?.Trim();
            IEnumerable<Target> shown;
            if (string.IsNullOrEmpty(query))
            {
                // recent direct messages, then the current server's channels
                var currentGuild = _message.Channel?.GuildId;
                shown = _all.Where(t => t.Channel is DiscordDmChannel).Take(15)
                    .Concat(_all.Where(t => !(t.Channel is DiscordDmChannel) && t.Channel.GuildId == currentGuild).Take(30));
            }
            else
            {
                shown = _all.Where(t => t.Title.IndexOf(query, StringComparison.CurrentCultureIgnoreCase) >= 0
                                     || (t.Subtitle?.IndexOf(query, StringComparison.CurrentCultureIgnoreCase) ?? -1) >= 0).Take(60);
            }

            _list.Items.Clear();
            foreach (var target in shown)
            {
                var row = new StackPanel { Tag = target, Padding = new Thickness(0, 4, 0, 4) };
                row.Children.Add(new TextBlock { Text = target.Title, FontSize = 17, TextTrimming = TextTrimming.CharacterEllipsis });
                row.Children.Add(new TextBlock
                {
                    Text = target.Subtitle ?? "",
                    FontSize = 13,
                    Opacity = 0.7,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });
                _list.Items.Add(row);
            }
        }

        private async void OnItemClick(object sender, ItemClickEventArgs e)
        {
            if (!((e.ClickedItem as FrameworkElement)?.Tag is Target target))
                return;
            Hide();
            try
            {
                await _client.ForwardMessageAsync(target.Channel.Id, _message);
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Пересылка", ex);
                await UIUtilities.ShowErrorDialogAsync(Loc.T("Forward_FailedTitle"), Loc.T("Forward_Failed"));
            }
        }
    }
}
