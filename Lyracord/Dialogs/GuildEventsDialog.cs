using System;
using System.Collections.Generic;
using System.Globalization;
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
    /// Metro dialog listing a server's scheduled and active events, letting the user toggle "interested"
    /// and jump to an event's voice or stage channel.
    /// </summary>
    internal sealed class GuildEventsDialog : ContentDialog
    {
        private static bool _isOpen;

        private readonly DiscordGuild _guild;
        private readonly TextBlock _statusText;
        private readonly StackPanel _eventsPanel;
        private HashSet<ulong> _interestedIds = new HashSet<ulong>();
        private DiscordChannel _selectedChannel;
        private bool _closed;

        private GuildEventsDialog(DiscordGuild guild)
        {
            _guild = guild;

            UIUtilities.ApplyMetroDialogStyle(this, Loc.T("Events_Title"));

            var panel = new StackPanel();

            _statusText = new TextBlock
            {
                Text = Loc.T("Events_Loading"),
                FontSize = 14,
                Opacity = 0.7,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 8),
            };
            panel.Children.Add(_statusText);

            _eventsPanel = new StackPanel();
            panel.Children.Add(_eventsPanel);

            var closeBtn = UIUtilities.CreateMetroDialogButton(Loc.T("Common_Close"), accent: false);
            closeBtn.Margin = new Thickness(0, 14, 0, 4);
            closeBtn.Click += (s, e) => Hide();
            panel.Children.Add(closeBtn);

            Content = new ScrollViewer
            {
                Content = panel,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            };

            Closed += (s, e) => _closed = true;
            _ = LoadEventsAsync();
        }

        internal static async Task ShowAsync(DiscordGuild guild)
        {
            if (_isOpen || guild == null)
                return;

            DiscordChannel selectedChannel = null;

            _isOpen = true;
            try
            {
                var dlg = new GuildEventsDialog(guild);
                await ((ContentDialog)dlg).ShowAsync();
                selectedChannel = dlg._selectedChannel;
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("События сервера", ex);
            }
            finally
            {
                _isOpen = false;
            }

            if (selectedChannel != null)
            {
                try
                {
                    await DiscordNavigationService.GetForCurrentView().NavigateAsync(selectedChannel);
                }
                catch (Exception ex)
                {
                    VoiceDiagnostics.Log("События сервера", ex);
                }
            }
        }

        private async Task LoadEventsAsync()
        {
            try
            {
                var client = DiscordManager.Discord;
                if (client == null)
                {
                    if (!_closed)
                    {
                        _statusText.Text = Loc.T("Events_LoadFailed");
                        _statusText.Visibility = Visibility.Visible;
                    }
                    return;
                }

                var eventsTask = client.GetGuildEventsAsync(_guild.Id);
                var interestsTask = LoadInterestsSafeAsync(client, _guild.Id);
                await Task.WhenAll(eventsTask, interestsTask);

                if (_closed)
                    return;

                var rawEvents = eventsTask.Result ?? Array.Empty<DiscordScheduledGuildEvent>();
                _interestedIds = interestsTask.Result ?? new HashSet<ulong>();

                var visible = rawEvents
                    .Where(e => e != null
                        && (e.Status == ScheduledGuildEventStatus.Active || e.Status == ScheduledGuildEventStatus.Scheduled))
                    .OrderBy(e => e.Status == ScheduledGuildEventStatus.Active ? 0 : 1)
                    .ThenBy(e => e.StartTime)
                    .ToList();

                _eventsPanel.Children.Clear();
                if (visible.Count == 0)
                {
                    _statusText.Text = Loc.T("Events_Empty");
                    _statusText.Visibility = Visibility.Visible;
                    return;
                }

                _statusText.Visibility = Visibility.Collapsed;
                for (int i = 0; i < visible.Count; i++)
                    _eventsPanel.Children.Add(BuildEventBlock(visible[i], isFirst: i == 0));
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("События сервера", ex);
                if (!_closed)
                {
                    _eventsPanel.Children.Clear();
                    _statusText.Text = Loc.T("Events_LoadFailed");
                    _statusText.Visibility = Visibility.Visible;
                }
            }
        }

        private static async Task<HashSet<ulong>> LoadInterestsSafeAsync(DiscordClient client, ulong guildId)
        {
            try
            {
                return await client.GetMyGuildEventInterestsAsync(guildId) ?? new HashSet<ulong>();
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("События сервера", ex);
                return new HashSet<ulong>();
            }
        }

        private StackPanel BuildEventBlock(DiscordScheduledGuildEvent evt, bool isFirst)
        {
            var block = new StackPanel
            {
                Margin = isFirst ? new Thickness(0) : new Thickness(0, 18, 0, 0),
            };

            var coverUrl = evt.GetCoverUrl(480);
            if (coverUrl != null)
            {
                block.Children.Add(new Image
                {
                    Height = 120,
                    Stretch = Stretch.UniformToFill,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    Margin = new Thickness(0, 0, 0, 8),
                    Source = ImageDiskCache.GetOrCreateBitmap(coverUrl, 480),
                });
            }

            var timeText = new TextBlock
            {
                Text = FormatEventTime(evt),
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
            };
            var accentFg = TryGetBrush("SystemControlForegroundAccentBrush");
            if (accentFg != null)
                timeText.Foreground = accentFg;
            block.Children.Add(timeText);

            block.Children.Add(new TextBlock
            {
                Text = evt.Name ?? "",
                FontSize = 20,
                FontWeight = FontWeights.SemiLight,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 2, 0, 0),
            });

            var channel = ResolveChannel(evt);
            var whereText = FormatEventLocation(evt, channel);
            if (!string.IsNullOrWhiteSpace(whereText))
            {
                block.Children.Add(new TextBlock
                {
                    Text = whereText,
                    FontSize = 13,
                    Opacity = 0.75,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 4, 0, 0),
                });
            }

            if (!string.IsNullOrWhiteSpace(evt.Description))
            {
                block.Children.Add(new TextBlock
                {
                    Text = evt.Description.Trim(),
                    FontSize = 14,
                    Opacity = 0.8,
                    TextWrapping = TextWrapping.Wrap,
                    MaxLines = 4,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Margin = new Thickness(0, 6, 0, 0),
                });
            }

            int? userCount = evt.UserCount;
            TextBlock countText = null;
            if (userCount.HasValue)
            {
                countText = new TextBlock
                {
                    Text = Loc.Plural("Events_Interested", userCount.Value),
                    FontSize = 13,
                    Opacity = 0.7,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 6, 0, 0),
                };
                block.Children.Add(countText);
            }

            var buttons = new Grid { Margin = new Thickness(0, 10, 0, 0) };

            var interested = _interestedIds.Contains(evt.Id);
            var hasChannelButton = evt.ChannelId.HasValue && channel != null;

            var interestBtn = UIUtilities.CreateMetroDialogButton(
                Loc.T(interested ? "Events_InterestedOn" : "Events_InterestedOff"),
                accent: interested);
            interestBtn.FontSize = 14;
            interestBtn.MinHeight = 36;
            interestBtn.Padding = new Thickness(10, 6, 10, 6);
            if (hasChannelButton)
                interestBtn.Margin = new Thickness(0, 0, 6, 0);
            StyleInterestButton(interestBtn, interested);
            AddButton(buttons, interestBtn);

            if (hasChannelButton)
            {
                var openChannelBtn = UIUtilities.CreateMetroDialogButton(Loc.T("Events_OpenChannel"), accent: false);
                openChannelBtn.FontSize = 14;
                openChannelBtn.MinHeight = 36;
                openChannelBtn.Padding = new Thickness(10, 6, 10, 6);
                openChannelBtn.Margin = new Thickness(6, 0, 0, 0);
                openChannelBtn.Click += (s, e) =>
                {
                    _selectedChannel = channel;
                    Hide();
                };
                AddButton(buttons, openChannelBtn);
            }

            block.Children.Add(buttons);

            var errorText = new TextBlock
            {
                Foreground = new SolidColorBrush(Color.FromArgb(255, 0xE8, 0x11, 0x23)),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 6, 0, 0),
                Visibility = Visibility.Collapsed,
            };
            block.Children.Add(errorText);

            var busy = false;
            interestBtn.Click += async (s, e) =>
            {
                if (busy)
                    return;

                busy = true;
                interestBtn.IsEnabled = false;
                errorText.Visibility = Visibility.Collapsed;

                var targetState = !interested;
                try
                {
                    var client = DiscordManager.Discord;
                    if (client == null)
                        throw new InvalidOperationException("Discord client is not available.");

                    await client.SetGuildEventInterestAsync(_guild.Id, evt.Id, targetState);

                    interested = targetState;
                    if (interested)
                        _interestedIds.Add(evt.Id);
                    else
                        _interestedIds.Remove(evt.Id);

                    if (userCount.HasValue && countText != null)
                    {
                        userCount = interested ? userCount.Value + 1 : Math.Max(0, userCount.Value - 1);
                        countText.Text = Loc.Plural("Events_Interested", userCount.Value);
                    }

                    StyleInterestButton(interestBtn, interested);
                }
                catch (Exception ex)
                {
                    VoiceDiagnostics.Log("События сервера", ex);
                    errorText.Text = Loc.T("Events_InterestFailed");
                    errorText.Visibility = Visibility.Visible;
                }
                finally
                {
                    busy = false;
                    interestBtn.IsEnabled = true;
                }
            };

            return block;
        }

        private static string FormatEventTime(DiscordScheduledGuildEvent evt)
        {
            if (evt.Status == ScheduledGuildEventStatus.Active)
                return Loc.T("Events_Live");

            var formatted = evt.StartTime.ToLocalTime().ToString("ddd d MMM, HH:mm", CultureInfo.CurrentCulture);
            var remaining = evt.StartTime - DateTimeOffset.UtcNow;
            if (remaining > TimeSpan.Zero && remaining < TimeSpan.FromHours(24))
            {
                var relative = remaining.TotalHours >= 1.0
                    ? Loc.F("Events_InHours", (int)remaining.TotalHours)
                    : Loc.F("Events_InMinutes", Math.Max(1, (int)remaining.TotalMinutes));
                return $"{formatted} · {relative}";
            }

            return formatted;
        }

        private static string FormatEventLocation(DiscordScheduledGuildEvent evt, DiscordChannel channel)
        {
            if (evt.Type == ScheduledGuildEventType.VoiceChannel || evt.Type == ScheduledGuildEventType.StageInstance)
            {
                var channelName = channel?.Name;
                return "🔊 " + (!string.IsNullOrWhiteSpace(channelName) ? channelName : Loc.T("Events_UnknownChannel"));
            }

            if (evt.Type == ScheduledGuildEventType.External)
                return evt.Metadata?.Location;

            return null;
        }

        private DiscordChannel ResolveChannel(DiscordScheduledGuildEvent evt)
        {
            if (evt == null || !evt.ChannelId.HasValue)
                return null;

            try
            {
                var ch = _guild?.GetChannel(evt.ChannelId.Value);
                if (ch != null)
                    return ch;
            }
            catch (Exception)
            {
            }

            try
            {
                return evt.Channel;
            }
            catch (Exception)
            {
            }

            return null;
        }

        private static void StyleInterestButton(Button button, bool interested)
        {
            button.Content = Loc.T(interested ? "Events_InterestedOn" : "Events_InterestedOff");

            if (interested)
            {
                var accentBrush = TryGetBrush("SystemControlBackgroundAccentBrush");
                if (accentBrush != null)
                    button.Background = accentBrush;
                button.Foreground = new SolidColorBrush(Colors.White);
                button.BorderThickness = new Thickness(0);
            }
            else
            {
                button.Background = new SolidColorBrush(Colors.Transparent);
                var normalFg = TryGetBrush("SystemControlForegroundBaseHighBrush");
                if (normalFg != null)
                    button.Foreground = normalFg;
                button.BorderThickness = new Thickness(2);
                var border = TryGetBrush("SystemControlForegroundBaseMediumBrush") ?? TryGetBrush("MetroInputBorderBrush");
                if (border != null)
                    button.BorderBrush = border;
            }
        }

        private static void AddButton(Grid grid, Button button)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(button, grid.ColumnDefinitions.Count - 1);
            grid.Children.Add(button);
        }

        private static Brush TryGetBrush(string key)
        {
            try
            {
                if (Application.Current?.Resources != null && Application.Current.Resources.TryGetValue(key, out var val))
                    return val as Brush;
            }
            catch (Exception)
            {
            }
            return null;
        }
    }
}
