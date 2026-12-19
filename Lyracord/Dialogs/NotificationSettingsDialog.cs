using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using DSharpPlus;
using DSharpPlus.Entities;
using DSharpPlus.Enums;
using Unicord.Universal.Extensions;
using Newtonsoft.Json.Linq;
using Unicord.Universal.Services;
using Unicord.Universal.Utilities;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;

namespace Unicord.Universal.Dialogs
{
    /// <summary>
    /// Metro dialog for configuring notification overrides on a server, guild channel, or DM/group chat via
    /// PATCH /users/@me/guilds/{id}/settings (mute duration, message notification level, suppress @everyone/@roles).
    /// </summary>
    internal sealed class NotificationSettingsDialog : ContentDialog
    {
        private readonly DiscordClient _client;
        private readonly DiscordGuild _guild;
        private readonly DiscordChannel _channel;

        private readonly ComboBox _muteBox;
        private readonly List<int> _mutePresetSeconds = new List<int>();
        private readonly DateTimeOffset? _existingEndTime;
        private readonly int? _existingTimeWindow;
        private readonly int _keepCurrentOptionIndex = -1;

        private readonly ComboBox _levelBox;
        private readonly List<DiscordMessageNotifications> _levelValues = new List<DiscordMessageNotifications>();
        // the server level was "server default" when the dialog opened: keep it that way if the shown level is not changed
        private DiscordMessageNotifications? _guildDefaultShown;

        private readonly CheckBox _suppressEveryoneBox;
        private readonly CheckBox _suppressRolesBox;
        private readonly TextBlock _errorText;
        private readonly Button _saveButton;
        private readonly Button _cancelButton;
        private bool _saved;

        private NotificationSettingsDialog(DiscordClient client, DiscordGuild guild, DiscordChannel channel)
        {
            _client = client;
            _guild = guild;
            _channel = channel;

            UIUtilities.ApplyMetroDialogStyle(this, guild != null
                ? Loc.F("Notif_GuildTitle", guild.Name)
                : (channel is DiscordDmChannel ? Loc.T("Notif_DmTitle") : Loc.F("Notif_ChannelTitle", channel?.Name ?? "")));

            ulong guildKey = guild?.Id ?? channel?.GuildId ?? 0;
            client.UserGuildSettings.TryGetValue(guildKey, out var guildSettings);
            DiscordUserChannelSettings channelOverride = channel != null
                ? guildSettings?.ChannelOverrides?.FirstOrDefault(o => o?.ChannelId == channel.Id)
                : null;

            bool currentMuted;
            DiscordMuteConfig currentMuteConfig;
            if (channel != null)
            {
                currentMuted = channelOverride?.Muted ?? false;
                currentMuteConfig = channelOverride?.MuteConfig;
            }
            else
            {
                currentMuted = guildSettings?.Muted ?? false;
                currentMuteConfig = guildSettings?.MuteConfig;
            }

            if (currentMuted && currentMuteConfig?.EndTime.HasValue == true)
            {
                var end = currentMuteConfig.EndTime.Value;
                if (end <= DateTimeOffset.Now)
                    currentMuted = false;
                else
                    _existingEndTime = end;
            }
            _existingTimeWindow = currentMuteConfig?.SelectedTimeWindow;

            var muteItems = new List<string>();
            muteItems.Add(Loc.T("Notif_MuteOff"));
            _mutePresetSeconds.Add(0);

            if (currentMuted && _existingEndTime.HasValue)
            {
                _keepCurrentOptionIndex = muteItems.Count;
                muteItems.Add(Loc.F("Notif_MuteKeepUntil", _existingEndTime.Value.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)));
                _mutePresetSeconds.Add(int.MinValue);
            }

            muteItems.Add(Loc.T("Notif_Mute15m")); _mutePresetSeconds.Add(900);
            muteItems.Add(Loc.T("Notif_Mute1h")); _mutePresetSeconds.Add(3600);
            muteItems.Add(Loc.T("Notif_Mute8h")); _mutePresetSeconds.Add(28800);
            muteItems.Add(Loc.T("Notif_Mute24h")); _mutePresetSeconds.Add(86400);
            muteItems.Add(Loc.T("Notif_MuteForever")); _mutePresetSeconds.Add(-1);

            _muteBox = new ComboBox
            {
                Header = Loc.T("Notif_MuteHeader"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                ItemsSource = muteItems,
                Margin = new Thickness(0, 0, 0, 12),
            };
            if (!currentMuted)
                _muteBox.SelectedIndex = 0;
            else if (_keepCurrentOptionIndex >= 0)
                _muteBox.SelectedIndex = _keepCurrentOptionIndex;
            else
                _muteBox.SelectedIndex = muteItems.Count - 1;

            var panel = new StackPanel();
            if (currentMuted)
            {
                var statusSummary = _existingEndTime.HasValue
                    ? Loc.F("Notif_MuteKeepUntil", _existingEndTime.Value.ToLocalTime().ToString("g", CultureInfo.CurrentCulture))
                    : Loc.T("Notif_MuteForever");
                panel.Children.Add(new TextBlock
                {
                    Text = Loc.F("Notif_CurrentMute", statusSummary),
                    FontSize = 13,
                    Opacity = 0.75,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 0, 0, 10),
                });
            }

            panel.Children.Add(_muteBox);

            // Notification level applies to servers and server channels (DMs only have mute duration).
            bool showLevel = guild != null || channel?.GuildId != null;
            if (showLevel)
            {
                var levelItems = new List<string>();
                if (channel != null)
                {
                    levelItems.Add(Loc.T("Notif_LevelDefault"));
                    _levelValues.Add(DiscordMessageNotifications.UseGuildDefault);
                }
                levelItems.Add(Loc.T("Notif_LevelAll")); _levelValues.Add(DiscordMessageNotifications.All);
                levelItems.Add(Loc.T("Notif_LevelMentions")); _levelValues.Add(DiscordMessageNotifications.OnlyAtMentions);
                levelItems.Add(Loc.T("Notif_LevelNothing")); _levelValues.Add(DiscordMessageNotifications.Nothing);

                DiscordMessageNotifications currentLevel;
                if (channel != null)
                {
                    currentLevel = channelOverride?.MessageNotifications ?? DiscordMessageNotifications.UseGuildDefault;
                }
                else
                {
                    currentLevel = guildSettings?.MessageNotifications ?? DiscordMessageNotifications.UseGuildDefault;
                    if (currentLevel == DiscordMessageNotifications.UseGuildDefault)
                    {
                        currentLevel = guild.GetDefaultNotificationLevel();
                        _guildDefaultShown = currentLevel;
                    }
                }

                var selectedLevelIndex = _levelValues.IndexOf(currentLevel);
                if (selectedLevelIndex < 0)
                    selectedLevelIndex = 0;

                _levelBox = new ComboBox
                {
                    Header = Loc.T("Notif_LevelHeader"),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    ItemsSource = levelItems,
                    SelectedIndex = selectedLevelIndex,
                    Margin = new Thickness(0, 0, 0, 12),
                };
                panel.Children.Add(_levelBox);
            }

            if (guild != null)
            {
                _suppressEveryoneBox = new CheckBox
                {
                    Content = Loc.T("Notif_SuppressEveryone"),
                    IsChecked = guildSettings?.SuppressEveryone ?? false,
                    Margin = new Thickness(0, 0, 0, 6),
                };
                _suppressRolesBox = new CheckBox
                {
                    Content = Loc.T("Notif_SuppressRoles"),
                    IsChecked = guildSettings?.SuppressRoles ?? false,
                    Margin = new Thickness(0, 0, 0, 6),
                };
                panel.Children.Add(_suppressEveryoneBox);
                panel.Children.Add(_suppressRolesBox);
            }

            _errorText = new TextBlock
            {
                Foreground = new SolidColorBrush(Color.FromArgb(255, 0xE8, 0x11, 0x23)),
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 6, 0, 0),
                Visibility = Visibility.Collapsed,
            };
            panel.Children.Add(_errorText);

            var buttons = new Grid { Margin = new Thickness(0, 14, 0, 4) };
            _saveButton = MakeButton(Loc.T("Notif_Save"), accent: true);
            _saveButton.Margin = new Thickness(0, 0, 6, 0);
            _saveButton.Click += async (s, e) => await RunSaveAsync();
            AddButton(buttons, _saveButton);

            _cancelButton = MakeButton(Loc.T("Common_Cancel"), accent: false);
            _cancelButton.Margin = new Thickness(6, 0, 0, 0);
            _cancelButton.Click += (s, e) => Hide();
            AddButton(buttons, _cancelButton);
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

        private async Task RunSaveAsync()
        {
            _errorText.Visibility = Visibility.Collapsed;
            _saveButton.IsEnabled = false;
            _cancelButton.IsEnabled = false;

            try
            {
                var idx = Math.Max(0, _muteBox.SelectedIndex);
                var preset = _mutePresetSeconds[idx];
                bool muted;
                JObject muteConfig;

                if (preset == 0)
                {
                    muted = false;
                    muteConfig = new JObject
                    {
                        ["selected_time_window"] = -1,
                        ["end_time"] = JValue.CreateNull(),
                    };
                }
                else if (preset == int.MinValue && _existingEndTime.HasValue)
                {
                    muted = true;
                    muteConfig = new JObject
                    {
                        ["selected_time_window"] = _existingTimeWindow.HasValue ? (JToken)_existingTimeWindow.Value : -1,
                        ["end_time"] = _existingEndTime.Value.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture),
                    };
                }
                else if (preset < 0)
                {
                    muted = true;
                    muteConfig = new JObject
                    {
                        ["selected_time_window"] = -1,
                        ["end_time"] = JValue.CreateNull(),
                    };
                }
                else
                {
                    muted = true;
                    muteConfig = new JObject
                    {
                        ["selected_time_window"] = preset,
                        ["end_time"] = DateTimeOffset.UtcNow.AddSeconds(preset).ToString("o", CultureInfo.InvariantCulture),
                    };
                }

                if (_channel != null)
                {
                    var chPayload = new JObject
                    {
                        ["muted"] = muted,
                        ["mute_config"] = muteConfig,
                    };
                    if (_channel.GuildId.HasValue && _levelBox != null)
                        chPayload["message_notifications"] = (int)_levelValues[Math.Max(0, _levelBox.SelectedIndex)];

                    var payload = new JObject
                    {
                        ["channel_overrides"] = new JObject
                        {
                            [_channel.Id.ToString(CultureInfo.InvariantCulture)] = chPayload,
                        }
                    };
                    await _client.ModifyUserGuildSettingsAsync(_channel.GuildId, payload);
                }
                else if (_guild != null)
                {
                    var payload = new JObject
                    {
                        ["muted"] = muted,
                        ["mute_config"] = muteConfig,
                        ["suppress_everyone"] = _suppressEveryoneBox?.IsChecked == true,
                        ["suppress_roles"] = _suppressRolesBox?.IsChecked == true,
                    };
                    if (_levelBox != null)
                    {
                        var level = _levelValues[Math.Max(0, _levelBox.SelectedIndex)];
                        if (_guildDefaultShown == level)
                            level = DiscordMessageNotifications.UseGuildDefault;
                        payload["message_notifications"] = (int)level;
                    }

                    await _client.ModifyUserGuildSettingsAsync(_guild.Id, payload);
                }

                _saved = true;
                Hide();
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Уведомления: сохранение", ex);
                _errorText.Text = Loc.T("Notif_Failed");
                _errorText.Visibility = Visibility.Visible;
            }
            finally
            {
                _saveButton.IsEnabled = true;
                _cancelButton.IsEnabled = true;
            }
        }

        public static async Task<bool> ShowForChannelAsync(DiscordChannel channel)
        {
            if (channel == null)
                return false;

            var client = channel.Discord as DiscordClient ?? DiscordManager.Discord;
            if (client == null)
                return false;

            try
            {
                var dlg = new NotificationSettingsDialog(client, null, channel);
                await ((ContentDialog)dlg).ShowAsync();
                return dlg._saved;
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Уведомления канала: диалог", ex);
                return false;
            }
        }

        public static async Task<bool> ShowForGuildAsync(DiscordGuild guild)
        {
            if (guild == null)
                return false;

            var client = guild.Discord as DiscordClient ?? DiscordManager.Discord;
            if (client == null)
                return false;

            try
            {
                var dlg = new NotificationSettingsDialog(client, guild, null);
                await ((ContentDialog)dlg).ShowAsync();
                return dlg._saved;
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Уведомления сервера: диалог", ex);
                return false;
            }
        }
    }
}
