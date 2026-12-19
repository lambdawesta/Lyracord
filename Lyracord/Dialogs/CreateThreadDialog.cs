using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using DSharpPlus;
using DSharpPlus.Entities;
using Unicord.Universal.Services;
using Unicord.Universal.Utilities;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;

namespace Unicord.Universal.Dialogs
{
    /// <summary>
    /// Metro dialog to create a thread either standalone in a text/announcement channel or branched from a message.
    /// </summary>
    internal sealed class CreateThreadDialog : ContentDialog
    {
        private static bool _isOpen;

        private readonly DiscordChannel _channel;
        private readonly DiscordMessage _message;
        private readonly TextBox _nameBox;
        private readonly ComboBox _archiveBox;
        private readonly CheckBox _privateBox;
        private readonly TextBlock _errorText;
        private readonly Button _createButton;
        private readonly Button _cancelButton;
        private readonly List<AutoArchiveDuration> _durations = new List<AutoArchiveDuration>
        {
            AutoArchiveDuration.Hour,
            AutoArchiveDuration.Day,
            AutoArchiveDuration.ThreeDays,
            AutoArchiveDuration.Week
        };

        private DiscordThreadChannel _created;

        private CreateThreadDialog(DiscordChannel channel, DiscordMessage message, bool canCreatePublic, bool canCreatePrivate)
        {
            _channel = channel;
            _message = message;

            UIUtilities.ApplyMetroDialogStyle(this, message != null
                ? Loc.T("Threads_CreateFromMessageTitle")
                : Loc.F("Threads_CreateTitle", channel.Name));

            var panel = new StackPanel();

            if (message != null)
            {
                var authorName = message.Author?.Username ?? "";
                var snippet = string.IsNullOrWhiteSpace(message.Content)
                    ? (message.Attachments?.Count > 0 ? $"[{message.Attachments[0].FileName}]" : "")
                    : message.Content.Replace('\r', ' ').Replace('\n', ' ');
                if (snippet.Length > 120)
                    snippet = snippet.Substring(0, 120) + "…";

                var preview = string.IsNullOrEmpty(authorName) ? snippet : $"{authorName}: {snippet}";
                if (!string.IsNullOrWhiteSpace(preview))
                {
                    panel.Children.Add(new TextBlock
                    {
                        Text = preview,
                        FontSize = 13,
                        Opacity = 0.7,
                        MaxLines = 2,
                        TextWrapping = TextWrapping.Wrap,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        Margin = new Thickness(0, 0, 0, 10),
                    });
                }
            }

            _nameBox = new TextBox
            {
                Header = Loc.T("Threads_NameHeader"),
                PlaceholderText = Loc.T("Threads_NamePlaceholder"),
                MaxLength = 100,
                Margin = new Thickness(0, 0, 0, 10),
            };
            panel.Children.Add(_nameBox);

            _archiveBox = new ComboBox
            {
                Header = Loc.T("Threads_ArchiveHeader"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                ItemsSource = new[]
                {
                    Loc.T("Threads_Archive1h"),
                    Loc.T("Threads_Archive24h"),
                    Loc.T("Threads_Archive3d"),
                    Loc.T("Threads_Archive7d"),
                },
                SelectedIndex = 1,
                Margin = new Thickness(0, 0, 0, 10),
            };
            panel.Children.Add(_archiveBox);

            if (message == null && channel.Type == ChannelType.Text && canCreatePrivate)
            {
                _privateBox = new CheckBox
                {
                    Content = Loc.T("Threads_PrivateCheck"),
                    Margin = new Thickness(0, 0, 0, 6),
                };
                if (!canCreatePublic)
                {
                    _privateBox.IsChecked = true;
                    _privateBox.IsEnabled = false;
                }
                panel.Children.Add(_privateBox);
            }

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
            _createButton = MakeButton(Loc.T("Threads_CreateButton"), accent: true);
            _createButton.Margin = new Thickness(0, 0, 6, 0);
            _createButton.Click += async (s, e) => await CreateAsync();
            AddButton(buttons, _createButton);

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

            Opened += (s, e) => _nameBox.Focus(FocusState.Programmatic);
        }

        private static Button MakeButton(string text, bool accent)
            => UIUtilities.CreateMetroDialogButton(text, accent);

        private static void AddButton(Grid grid, Button button)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(button, grid.ColumnDefinitions.Count - 1);
            grid.Children.Add(button);
        }

        private void ShowError(string text)
        {
            _errorText.Text = text;
            _errorText.Visibility = Visibility.Visible;
        }

        private async Task CreateAsync()
        {
            _errorText.Visibility = Visibility.Collapsed;
            var name = (_nameBox.Text ?? "").Trim();
            if (string.IsNullOrEmpty(name))
            {
                ShowError(Loc.T("Threads_NameRequired"));
                return;
            }

            var idx = _archiveBox.SelectedIndex;
            if (idx < 0 || idx >= _durations.Count)
                idx = 1;
            var duration = _durations[idx];

            _createButton.IsEnabled = false;
            _cancelButton.IsEnabled = false;

            try
            {
                if (_message != null)
                {
                    _created = await _channel.CreateThreadAsync(_message, name, duration);
                }
                else
                {
                    var threadType = _channel.Type == ChannelType.Announcement
                        ? ChannelType.AnnouncementThread
                        : (_privateBox?.IsChecked == true ? ChannelType.PrivateThread : ChannelType.PublicThread);
                    _created = await _channel.CreateThreadAsync(name, duration, threadType);
                }

                Hide();
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Ветки: создание", ex);
                ShowError(Loc.T("Threads_CreateFailed"));
            }
            finally
            {
                _createButton.IsEnabled = true;
                _cancelButton.IsEnabled = true;
            }
        }

        internal static bool HasCreatePermission(DiscordChannel channel, out bool canPublic, out bool canPrivate)
        {
            canPublic = false;
            canPrivate = false;
            if (channel == null || channel.Guild == null || (channel.Type != ChannelType.Text && channel.Type != ChannelType.Announcement))
                return false;

            try
            {
                var member = channel.Guild.CurrentMember;
                if (member == null || member.IsOwner)
                {
                    canPublic = true;
                    canPrivate = channel.Type == ChannelType.Text;
                    return true;
                }

                var perms = channel.PermissionsFor(member);
                if (!perms.HasPermission(Permissions.AccessChannels))
                    return false;

                canPublic = perms.HasPermission(Permissions.CreatePublicThreads);
                canPrivate = channel.Type == ChannelType.Text && perms.HasPermission(Permissions.CreatePrivateThreads);
                return canPublic || canPrivate;
            }
            catch (Exception)
            {
                return false;
            }
        }

        public static Task<DiscordThreadChannel> ShowForChannelAsync(DiscordChannel channel)
            => ShowCoreAsync(channel, null);

        public static Task<DiscordThreadChannel> ShowForMessageAsync(DiscordMessage message)
            => ShowCoreAsync(message?.Channel, message);

        private static async Task<DiscordThreadChannel> ShowCoreAsync(DiscordChannel channel, DiscordMessage message)
        {
            if (_isOpen || channel == null || channel.Guild == null)
                return null;
            if (channel.Type != ChannelType.Text && channel.Type != ChannelType.Announcement)
                return null;

            HasCreatePermission(channel, out var canPublic, out var canPrivate);
            if (!canPublic && !canPrivate)
                return null;

            DiscordThreadChannel created = null;
            _isOpen = true;
            try
            {
                var dlg = new CreateThreadDialog(channel, message, canPublic, canPrivate);
                await ((ContentDialog)dlg).ShowAsync();
                created = dlg._created;
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Ветки: диалог создания", ex);
            }
            finally
            {
                _isOpen = false;
            }

            if (created != null)
            {
                try
                {
                    await DiscordNavigationService.GetForCurrentView().NavigateAsync(created);
                }
                catch (Exception ex)
                {
                    VoiceDiagnostics.Log("Ветки: переход", ex);
                }
            }

            return created;
        }
    }
}
