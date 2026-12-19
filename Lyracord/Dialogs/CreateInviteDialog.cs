using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DSharpPlus;
using DSharpPlus.Entities;
using Unicord.Universal.Services;
using Unicord.Universal.Utilities;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;

namespace Unicord.Universal.Dialogs
{
    /// <summary>
    /// Metro dialog to create an instant invite link for a guild/channel and copy it to the clipboard.
    /// </summary>
    internal sealed class CreateInviteDialog : ContentDialog
    {
        private static bool _isOpen;

        private readonly List<DiscordChannel> _channels;
        private readonly ComboBox _channelBox;
        private readonly ComboBox _expiryBox;
        private readonly ComboBox _maxUsesBox;
        private readonly CheckBox _temporaryBox;
        private readonly StackPanel _resultPanel;
        private readonly TextBox _linkBox;
        private readonly TextBlock _copiedText;
        private readonly Button _copyButton;
        private readonly TextBlock _errorText;
        private readonly Button _createButton;
        private readonly Button _closeButton;
        private int _createdCount;

        private static readonly int[] ExpirySeconds = { 1800, 3600, 21600, 43200, 86400, 604800, 0 };
        private static readonly int[] MaxUsesValues = { 0, 1, 5, 10, 25, 50, 100 };

        private CreateInviteDialog(DiscordGuild guild, List<DiscordChannel> channels, DiscordChannel initialChannel)
        {
            _channels = channels;

            UIUtilities.ApplyMetroDialogStyle(this, Loc.F("Invite_Title", guild.Name));

            var panel = new StackPanel();

            if (channels.Count == 0)
            {
                _errorText = new TextBlock
                {
                    Text = Loc.T("Invite_NoPermission"),
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 0xE8, 0x11, 0x23)),
                    FontSize = 14,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 0, 0, 12),
                };
                panel.Children.Add(_errorText);

                _closeButton = MakeButton(Loc.T("Common_Close"), accent: false);
                _closeButton.Click += (s, e) => Hide();
                panel.Children.Add(_closeButton);

                Content = new ScrollViewer
                {
                    Content = panel,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                };
                return;
            }

            var channelLabels = channels.Select(c =>
                (c.Type == ChannelType.Voice || c.Type == ChannelType.Stage ? "🔊 " : "#") + c.Name).ToList();

            var selectedChannelIdx = 0;
            if (initialChannel != null)
            {
                var found = channels.FindIndex(c => c.Id == initialChannel.Id);
                if (found >= 0)
                    selectedChannelIdx = found;
            }
            else if (guild.SystemChannel != null)
            {
                var found = channels.FindIndex(c => c.Id == guild.SystemChannel.Id);
                if (found >= 0)
                    selectedChannelIdx = found;
            }

            _channelBox = new ComboBox
            {
                Header = Loc.T("Invite_ChannelHeader"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                ItemsSource = channelLabels,
                SelectedIndex = selectedChannelIdx,
                Margin = new Thickness(0, 0, 0, 10),
            };
            panel.Children.Add(_channelBox);

            _expiryBox = new ComboBox
            {
                Header = Loc.T("Invite_ExpiryHeader"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                ItemsSource = new[]
                {
                    Loc.T("Invite_Exp30m"),
                    Loc.T("Invite_Exp1h"),
                    Loc.T("Invite_Exp6h"),
                    Loc.T("Invite_Exp12h"),
                    Loc.T("Invite_Exp1d"),
                    Loc.T("Invite_Exp7d"),
                    Loc.T("Invite_ExpNever"),
                },
                SelectedIndex = 5,
                Margin = new Thickness(0, 0, 0, 10),
            };
            panel.Children.Add(_expiryBox);

            _maxUsesBox = new ComboBox
            {
                Header = Loc.T("Invite_MaxUsesHeader"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                ItemsSource = new[]
                {
                    Loc.T("Invite_UsesUnlimited"),
                    Loc.F("Invite_UsesCount", 1),
                    Loc.F("Invite_UsesCount", 5),
                    Loc.F("Invite_UsesCount", 10),
                    Loc.F("Invite_UsesCount", 25),
                    Loc.F("Invite_UsesCount", 50),
                    Loc.F("Invite_UsesCount", 100),
                },
                SelectedIndex = 0,
                Margin = new Thickness(0, 0, 0, 10),
            };
            panel.Children.Add(_maxUsesBox);

            _temporaryBox = new CheckBox
            {
                Content = Loc.T("Invite_Temporary"),
                Margin = new Thickness(0, 0, 0, 8),
            };
            panel.Children.Add(_temporaryBox);

            _resultPanel = new StackPanel { Visibility = Visibility.Collapsed };
            _linkBox = new TextBox
            {
                IsReadOnly = true,
                Margin = new Thickness(0, 4, 0, 6),
            };
            _resultPanel.Children.Add(_linkBox);

            _copiedText = new TextBlock
            {
                FontSize = 13,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 0x3B, 0xA5, 0x5D)),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 6),
            };
            _resultPanel.Children.Add(_copiedText);

            _copyButton = UIUtilities.CreateMetroDialogButton(Loc.T("Invite_CopyButton"), accent: false);
            _copyButton.Margin = new Thickness(0, 0, 0, 4);
            _copyButton.Click += (s, e) => CopyLink();
            _resultPanel.Children.Add(_copyButton);
            panel.Children.Add(_resultPanel);

            _errorText = new TextBlock
            {
                Foreground = new SolidColorBrush(Color.FromArgb(255, 0xE8, 0x11, 0x23)),
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 0),
                Visibility = Visibility.Collapsed,
            };
            panel.Children.Add(_errorText);

            var buttons = new Grid { Margin = new Thickness(0, 14, 0, 4) };
            _createButton = MakeButton(Loc.T("Invite_CreateButton"), accent: true);
            _createButton.Margin = new Thickness(0, 0, 6, 0);
            _createButton.Click += async (s, e) => await CreateAsync();
            AddButton(buttons, _createButton);

            _closeButton = MakeButton(Loc.T("Common_Close"), accent: false);
            _closeButton.Margin = new Thickness(6, 0, 0, 0);
            _closeButton.Click += (s, e) => Hide();
            AddButton(buttons, _closeButton);
            panel.Children.Add(buttons);

            Content = new ScrollViewer
            {
                Content = panel,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            };
        }

        private static Button MakeButton(string text, bool accent)
            => UIUtilities.CreateMetroDialogButton(text, accent);

        private static void AddButton(Grid grid, Button button)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(button, grid.ColumnDefinitions.Count - 1);
            grid.Children.Add(button);
        }

        private void CopyLink()
        {
            var url = _linkBox?.Text;
            if (string.IsNullOrEmpty(url))
                return;

            try
            {
                var dp = new DataPackage();
                dp.SetText(url);
                Clipboard.SetContent(dp);
                _copiedText.Text = Loc.T("Invite_Copied");
                _copiedText.Visibility = Visibility.Visible;
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Приглашение: копирование", ex);
            }
        }

        private async Task CreateAsync()
        {
            _errorText.Visibility = Visibility.Collapsed;
            var chIdx = _channelBox.SelectedIndex;
            if (chIdx < 0 || chIdx >= _channels.Count)
                return;

            var channel = _channels[chIdx];
            var maxAge = ExpirySeconds[Math.Max(0, Math.Min(ExpirySeconds.Length - 1, _expiryBox.SelectedIndex))];
            var maxUses = MaxUsesValues[Math.Max(0, Math.Min(MaxUsesValues.Length - 1, _maxUsesBox.SelectedIndex))];
            var temporary = _temporaryBox.IsChecked == true;

            _createButton.IsEnabled = false;
            _closeButton.IsEnabled = false;

            try
            {
                var invite = await channel.CreateInviteAsync(
                    max_age: maxAge,
                    max_uses: maxUses,
                    temporary: temporary,
                    unique: _createdCount > 0);

                _linkBox.Text = $"https://discord.gg/{invite.Code}";
                _resultPanel.Visibility = Visibility.Visible;
                _createdCount++;
                _createButton.Content = Loc.T("Invite_CreateAnother");
                CopyLink();
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Приглашение: создание", ex);
                _errorText.Text = Loc.T("Invite_Failed");
                _errorText.Visibility = Visibility.Visible;
            }
            finally
            {
                _createButton.IsEnabled = true;
                _closeButton.IsEnabled = true;
            }
        }

        internal static bool CanCreateInvite(DiscordChannel channel)
        {
            if (channel == null || channel.Guild == null || channel.IsCategory || channel.IsThread)
                return false;

            try
            {
                var member = channel.Guild.CurrentMember;
                if (member == null || member.IsOwner)
                    return true;

                var perms = channel.PermissionsFor(member);
                return perms.HasPermission(Permissions.AccessChannels)
                    && perms.HasPermission(Permissions.CreateInstantInvite);
            }
            catch (Exception)
            {
                return false;
            }
        }

        internal static bool CanCreateInviteInGuild(DiscordGuild guild)
        {
            if (guild?.Channels == null)
                return false;

            foreach (var c in guild.Channels.Values)
            {
                if (CanCreateInvite(c))
                    return true;
            }
            return false;
        }

        private static List<DiscordChannel> GetInvitableChannels(DiscordGuild guild)
        {
            var catPos = guild.Channels.Values
                .Where(c => c.Type == ChannelType.Category)
                .ToDictionary(c => c.Id, c => c.Position);

            return guild.Channels.Values
                .Where(CanCreateInvite)
                .OrderBy(c => c.Type == ChannelType.Voice || c.Type == ChannelType.Stage ? 1 : 0)
                .ThenBy(c => c.ParentId.HasValue && catPos.TryGetValue(c.ParentId.Value, out var p) ? p : -1)
                .ThenBy(c => c.Position)
                .ToList();
        }

        public static Task ShowForChannelAsync(DiscordChannel channel)
            => channel?.Guild == null ? Task.CompletedTask : ShowCoreAsync(channel.Guild, channel);

        public static Task ShowForGuildAsync(DiscordGuild guild)
            => guild == null ? Task.CompletedTask : ShowCoreAsync(guild, null);

        private static async Task ShowCoreAsync(DiscordGuild guild, DiscordChannel initialChannel)
        {
            if (_isOpen || guild == null)
                return;

            _isOpen = true;
            try
            {
                var channels = GetInvitableChannels(guild);
                var dlg = new CreateInviteDialog(guild, channels, initialChannel);
                await ((ContentDialog)dlg).ShowAsync();
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Приглашение: диалог", ex);
            }
            finally
            {
                _isOpen = false;
            }
        }
    }
}
