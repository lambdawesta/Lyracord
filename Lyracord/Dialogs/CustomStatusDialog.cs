using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DSharpPlus;
using DSharpPlus.Entities;
using Microsoft.Toolkit.Uwp.UI.Controls;
using Unicord.Universal.Services;
using Unicord.Universal.Utilities;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;

namespace Unicord.Universal.Dialogs
{
    /// <summary>
    /// Metro dialog for setting or clearing the current user's Discord custom status (emoji + text + clear-after timer)
    /// via PATCH /users/@me/settings.
    /// </summary>
    internal sealed class CustomStatusDialog : ContentDialog
    {
        private static readonly string[] QuickEmojis = { "😀", "😎", "🔥", "🎮", "🎵", "🎧", "💼", "📚", "😴", "🤒", "📱", "🚗", "✈️", "🏠", "❤️", "✨", "☕", "🍕" };

        private readonly DiscordClient _client;
        private readonly DiscordUserCustomStatus _existing;
        private readonly string _initialEmojiText;
        private readonly TextBox _textBox;
        private readonly ComboBox _expiryBox;
        private readonly TextBlock _errorText;
        private bool _savedOrCleared;

        private CustomStatusDialog(DiscordClient client, DiscordUserCustomStatus existing)
        {
            _client = client;
            _existing = existing;
            _initialEmojiText = existing?.EmojiName ?? "";

            Title = Loc.T("CustomStatus_Title");
            // The buttons are part of the content, right under the fields: on Windows 10 Mobile the dialog's own
            // button row ended up under the navigation bar, so a status could not be saved at all.
            UIUtilities.KeepClearOfSystemBars(this);

            _emoji = _initialEmojiText;
            _emojiPreview = new TextBlock
            {
                FontFamily = new FontFamily("Segoe UI Emoji"),
                FontSize = 26,
                IsColorFontEnabled = true,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var emojiBox = new Border
            {
                Width = 64,
                Height = 48,
                BorderThickness = new Thickness(2),
                BorderBrush = (Brush)Application.Current.Resources["SystemControlForegroundBaseMediumBrush"],
                Child = _emojiPreview,
                VerticalAlignment = VerticalAlignment.Center,
            };

            var clearEmojiBtn = new Button
            {
                Content = new FontIcon { Glyph = "", FontSize = 14 },
                Width = 48,
                Height = 48,
                Margin = new Thickness(8, 0, 0, 0),
                Padding = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            clearEmojiBtn.Click += (s, e) => SetEmoji("");

            var emojiRow = new Grid { Margin = new Thickness(0, 0, 0, 8) };
            emojiRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            emojiRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            emojiRow.Children.Add(emojiBox);
            Grid.SetColumn(clearEmojiBtn, 1);
            emojiRow.Children.Add(clearEmojiBtn);
            SetEmoji(_emoji);

            var quickPanel = new WrapPanel { Margin = new Thickness(0, 0, 0, 12) };
            foreach (var emoji in QuickEmojis)
            {
                var btn = new Button
                {
                    Content = new TextBlock
                    {
                        Text = emoji,
                        FontFamily = new FontFamily("Segoe UI Emoji"),
                        FontSize = 20,
                        IsColorFontEnabled = true,
                    },
                    Width = 44,
                    Height = 44,
                    Padding = new Thickness(0),
                    Margin = new Thickness(0, 0, 4, 4),
                    BorderThickness = new Thickness(0),
                };
                var captured = emoji;
                btn.Click += (s, e) => SetEmoji(captured);
                quickPanel.Children.Add(btn);
            }

            _textBox = new TextBox
            {
                Header = Loc.T("CustomStatus_TextHeader"),
                PlaceholderText = Loc.T("CustomStatus_Placeholder"),
                Text = existing?.Text ?? "",
                MaxLength = 128,
                Margin = new Thickness(0, 0, 0, 12),
            };

            _expiryBox = new ComboBox
            {
                Header = Loc.T("CustomStatus_ClearAfter"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                ItemsSource = new[]
                {
                    Loc.T("CustomStatus_Never"),
                    Loc.T("CustomStatus_Today"),
                    Loc.T("CustomStatus_4Hours"),
                    Loc.T("CustomStatus_1Hour"),
                    Loc.T("CustomStatus_30Min"),
                },
                SelectedIndex = 0,
            };

            _errorText = new TextBlock
            {
                Foreground = new SolidColorBrush(Color.FromArgb(255, 0xE8, 0x11, 0x23)),
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 10, 0, 0),
                Visibility = Visibility.Collapsed,
            };

            var panel = new StackPanel();
            panel.Children.Add(new TextBlock
            {
                Text = Loc.T("CustomStatus_EmojiHeader"),
                Margin = new Thickness(0, 0, 0, 4),
            });
            panel.Children.Add(emojiRow);
            panel.Children.Add(quickPanel);
            panel.Children.Add(_textBox);
            panel.Children.Add(_expiryBox);
            panel.Children.Add(_errorText);

            var buttons = new Grid { Margin = new Thickness(0, 16, 0, 4) };
            var hasStatus = HasActiveStatus(existing);
            _saveButton = MakeButton(Loc.T("CustomStatus_Save"), accent: true);
            _saveButton.Click += async (s, e) => await RunAsync(save: true);
            AddButton(buttons, _saveButton);
            if (hasStatus)
            {
                _clearButton = MakeButton(Loc.T("CustomStatus_Clear"), accent: false);
                _clearButton.Click += async (s, e) => await RunAsync(save: false);
                AddButton(buttons, _clearButton);
            }
            var cancel = MakeButton(Loc.T("Common_Cancel"), accent: false);
            cancel.Click += (s, e) => Hide();
            AddButton(buttons, cancel);
            panel.Children.Add(buttons);

            Content = new ScrollViewer
            {
                Content = panel,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            };
        }

        private readonly TextBlock _emojiPreview;
        private readonly Button _saveButton;
        private readonly Button _clearButton;
        private string _emoji;

        private void SetEmoji(string emoji)
        {
            _emoji = emoji ?? "";
            _emojiPreview.Text = string.IsNullOrEmpty(_emoji) ? "" : _emoji;
            _emojiPreview.Opacity = 1;
        }

        private static Button MakeButton(string text, bool accent)
        {
            var button = new Button
            {
                Content = text,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Margin = new Thickness(0, 0, 6, 0),
                MinHeight = 40,
            };
            if (accent)
            {
                button.Background = (Brush)Application.Current.Resources["SystemControlBackgroundAccentBrush"];
                button.Foreground = new SolidColorBrush(Colors.White);
            }
            return button;
        }

        private static void AddButton(Grid grid, Button button)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(button, grid.ColumnDefinitions.Count - 1);
            grid.Children.Add(button);
        }

        private async Task RunAsync(bool save)
        {
            _errorText.Visibility = Visibility.Collapsed;
            _saveButton.IsEnabled = false;
            if (_clearButton != null)
                _clearButton.IsEnabled = false;
            try
            {
                if (save)
                {
                    var emojiText = string.IsNullOrWhiteSpace(_emoji) ? null : _emoji.Trim();
                    var text = string.IsNullOrWhiteSpace(_textBox.Text) ? null : _textBox.Text.Trim();

                    ulong? emojiId = null;
                    if (_existing?.EmojiId != null && string.Equals(emojiText ?? "", _initialEmojiText, StringComparison.Ordinal))
                        emojiId = _existing.EmojiId;

                    await _client.UpdateCustomStatusAsync(text, emojiText, emojiId, ResolveExpiry());
                }
                else
                {
                    await _client.UpdateCustomStatusAsync(null);
                }
                _savedOrCleared = true;
                Hide();
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log(save ? "Свой статус: сохранение" : "Свой статус: очистка", ex);
                _errorText.Text = Loc.T("CustomStatus_Failed");
                _errorText.Visibility = Visibility.Visible;
            }
            finally
            {
                _saveButton.IsEnabled = true;
                if (_clearButton != null)
                    _clearButton.IsEnabled = true;
            }
        }

        public static async Task<bool> ShowAsync()
        {
            var client = DiscordManager.Discord;
            if (client == null)
                return false;

            var existing = GetCurrentStatus(client);
            var dialog = new CustomStatusDialog(client, existing);
            await ((ContentDialog)dialog).ShowAsync();
            return dialog._savedOrCleared;
        }

        internal static DiscordUserCustomStatus GetCurrentStatus(DiscordClient client)
        {
            if (client == null)
                return null;

            var saved = client.UserSettings?.CustomStatus;
            if (HasActiveStatus(saved))
                return saved;

            var activities = client.CurrentUser?.Presence?.Activities;
            var customActivity = activities?.FirstOrDefault(a => a != null && a.ActivityType == ActivityType.Custom);
            var fallback = customActivity?.CustomStatus;
            if (fallback == null)
                return null;

            var emoji = fallback.Emoji;
            var text = fallback.Name;
            if (string.IsNullOrWhiteSpace(text) && emoji == null)
                return null;

            return new DiscordUserCustomStatus(
                text,
                emoji?.Name,
                emoji != null && emoji.Id != 0 ? (ulong?)emoji.Id : null);
        }

        internal static string FormatCurrentStatus(DiscordClient client)
        {
            var status = GetCurrentStatus(client);
            if (!HasActiveStatus(status))
                return null;

            var emojiPart = status.EmojiId.HasValue
                ? (!string.IsNullOrWhiteSpace(status.EmojiName) ? $":{status.EmojiName}:" : null)
                : status.EmojiName;
            var hasEmoji = !string.IsNullOrWhiteSpace(emojiPart);
            var hasText = !string.IsNullOrWhiteSpace(status.Text);

            if (hasEmoji && hasText)
                return $"{emojiPart.Trim()} {status.Text.Trim()}";
            if (hasEmoji)
                return emojiPart.Trim();
            if (hasText)
                return status.Text.Trim();
            return null;
        }

        private static bool HasActiveStatus(DiscordUserCustomStatus status)
        {
            if (status == null)
                return false;
            if (status.ExpiresAt.HasValue && status.ExpiresAt.Value <= DateTimeOffset.UtcNow)
                return false;
            return !string.IsNullOrWhiteSpace(status.Text)
                || !string.IsNullOrWhiteSpace(status.EmojiName)
                || status.EmojiId.HasValue;
        }

        private DateTimeOffset? ResolveExpiry()
        {
            return _expiryBox.SelectedIndex switch
            {
                1 => new DateTimeOffset(DateTime.Today.AddDays(1)).ToUniversalTime(),
                2 => DateTimeOffset.UtcNow.AddHours(4),
                3 => DateTimeOffset.UtcNow.AddHours(1),
                4 => DateTimeOffset.UtcNow.AddMinutes(30),
                _ => null,
            };
        }
    }
}
