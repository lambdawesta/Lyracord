using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DSharpPlus;
using DSharpPlus.Entities;
using DSharpPlus.Exceptions;
using Unicord.Universal.Services;
using Unicord.Universal.Utilities;
using Windows.Storage.Pickers;
using Windows.UI;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;

namespace Unicord.Universal.Dialogs
{
    /// <summary>
    /// Metro dialog for editing a server's name, icon, and default notification level via PATCH /guilds/{id}.
    /// </summary>
    internal sealed class EditGuildDialog : ContentDialog
    {
        private const long MaxIconBytes = 8 * 1024 * 1024;
        private static bool _isOpen;

        private readonly DiscordGuild _guild;
        private readonly string _origName;
        private readonly DefaultMessageNotifications _origNotifications;
        private readonly bool _hadIcon;

        private readonly Image _iconImage;
        private readonly TextBlock _iconInitials;
        private readonly Button _changeIconButton;
        private readonly Button _removeIconButton;
        private readonly TextBox _nameBox;
        private readonly ComboBox _notificationsBox;
        private readonly TextBlock _errorText;
        private readonly Button _saveButton;
        private readonly Button _cancelButton;

        private byte[] _newIconBytes;
        private bool _removeIcon;
        private bool _busy;
        private bool _saved;

        private EditGuildDialog(DiscordGuild guild)
        {
            _guild = guild;
            _origName = (guild.Name ?? "").Trim();
            _origNotifications = guild.DefaultMessageNotifications;
            _hadIcon = !string.IsNullOrWhiteSpace(guild.IconHash);

            UIUtilities.ApplyMetroDialogStyle(this, Loc.T("EditGuild_Title"));

            var panel = new StackPanel();

            panel.Children.Add(new TextBlock
            {
                Text = Loc.T("EditGuild_IconHeader"),
                Margin = new Thickness(0, 0, 0, 6),
            });

            var iconBg = MetroColors.Palette[(int)(guild.Id % (ulong)MetroColors.Palette.Count)].Color;
            var iconHost = new Grid
            {
                Width = 96,
                Height = 96,
                Background = new SolidColorBrush(iconBg),
            };

            _iconInitials = new TextBlock
            {
                Text = GetInitials(_origName),
                FontSize = 32,
                FontWeight = FontWeights.SemiLight,
                Foreground = new SolidColorBrush(Colors.White),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            iconHost.Children.Add(_iconInitials);

            _iconImage = new Image
            {
                Width = 96,
                Height = 96,
                Stretch = Stretch.UniformToFill,
            };
            _iconImage.ImageFailed += (s, e) =>
            {
                if (_newIconBytes == null)
                    _iconInitials.Visibility = Visibility.Visible;
            };
            iconHost.Children.Add(_iconImage);

            if (_hadIcon)
            {
                var iconUrl = guild.GetIconUrl(ImageFormat.Auto, 256);
                if (!string.IsNullOrWhiteSpace(iconUrl) && Uri.TryCreate(iconUrl, UriKind.Absolute, out var iconUri))
                {
                    _iconImage.Source = new BitmapImage(iconUri)
                    {
                        DecodePixelHeight = 96,
                        DecodePixelType = DecodePixelType.Logical,
                    };
                    _iconInitials.Visibility = Visibility.Collapsed;
                }
            }

            var iconFrame = new Border
            {
                Width = 96,
                Height = 96,
                Child = iconHost,
                VerticalAlignment = VerticalAlignment.Center,
            };

            _changeIconButton = MakeButton(Loc.T("EditGuild_ChangeIcon"), accent: false);
            _changeIconButton.Margin = new Thickness(0, 0, 0, 8);
            _changeIconButton.Click += async (s, e) => await PickIconAsync();

            _removeIconButton = MakeButton(Loc.T("EditGuild_RemoveIcon"), accent: false);
            _removeIconButton.IsEnabled = _hadIcon;
            _removeIconButton.Click += (s, e) => RemoveIcon();

            var iconButtons = new StackPanel
            {
                Margin = new Thickness(12, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            iconButtons.Children.Add(_changeIconButton);
            iconButtons.Children.Add(_removeIconButton);

            var iconRow = new Grid { Margin = new Thickness(0, 0, 0, 14) };
            iconRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            iconRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            iconRow.Children.Add(iconFrame);
            Grid.SetColumn(iconButtons, 1);
            iconRow.Children.Add(iconButtons);
            panel.Children.Add(iconRow);

            _nameBox = new TextBox
            {
                Header = Loc.T("EditGuild_NameHeader"),
                PlaceholderText = Loc.T("EditGuild_NamePlaceholder"),
                Text = guild.Name ?? "",
                MaxLength = 100,
                Margin = new Thickness(0, 0, 0, 12),
            };
            _nameBox.TextChanged += (s, e) => _iconInitials.Text = GetInitials(_nameBox.Text);
            panel.Children.Add(_nameBox);

            _notificationsBox = new ComboBox
            {
                Header = Loc.T("EditGuild_NotificationsHeader"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                ItemsSource = new[]
                {
                    Loc.T("EditGuild_NotifAll"),
                    Loc.T("EditGuild_NotifMentions"),
                },
                SelectedIndex = _origNotifications == DefaultMessageNotifications.MentionsOnly ? 1 : 0,
                Margin = new Thickness(0, 0, 0, 12),
            };
            panel.Children.Add(_notificationsBox);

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
            _saveButton = MakeButton(Loc.T("EditGuild_Save"), accent: true);
            _saveButton.Margin = new Thickness(0, 0, 6, 0);
            _saveButton.Click += async (s, e) => await RunSaveAsync();
            AddButton(buttons, _saveButton);

            _cancelButton = MakeButton(Loc.T("EditGuild_Cancel"), accent: false);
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

        private static string GetInitials(string name)
        {
            var words = (name ?? "?").Split(new[] { ' ', '-', '_', '.' }, StringSplitOptions.RemoveEmptyEntries);
            var letters = words.Take(2).Where(w => w.Length > 0).Select(w => char.ToUpperInvariant(w[0]));
            var text = string.Concat(letters);
            return text.Length > 0 ? text : "?";
        }

        private bool HasDisplayedIcon()
            => _newIconBytes != null || (_hadIcon && !_removeIcon);

        private void ShowError(string message)
        {
            _errorText.Text = message ?? "";
            _errorText.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
        }

        private void SetControlsEnabled(bool enabled)
        {
            _changeIconButton.IsEnabled = enabled;
            _removeIconButton.IsEnabled = enabled && HasDisplayedIcon();
            _nameBox.IsEnabled = enabled;
            _notificationsBox.IsEnabled = enabled;
            _saveButton.IsEnabled = enabled;
            _cancelButton.IsEnabled = enabled;
        }

        private async Task PickIconAsync()
        {
            if (_busy)
                return;

            _busy = true;
            _errorText.Visibility = Visibility.Collapsed;
            SetControlsEnabled(false);

            try
            {
                var picker = new FileOpenPicker
                {
                    ViewMode = PickerViewMode.Thumbnail,
                    SuggestedStartLocation = PickerLocationId.PicturesLibrary,
                };
                picker.FileTypeFilter.Add(".png");
                picker.FileTypeFilter.Add(".jpg");
                picker.FileTypeFilter.Add(".jpeg");
                picker.FileTypeFilter.Add(".gif");

                var file = await picker.PickSingleFileAsync();
                if (file == null)
                    return;

                var props = await file.GetBasicPropertiesAsync();
                if (props.Size > (ulong)MaxIconBytes)
                {
                    ShowError(Loc.T("EditGuild_IconTooLarge"));
                    return;
                }

                byte[] bytes;
                using (var input = await file.OpenStreamForReadAsync())
                using (var ms = new MemoryStream())
                {
                    await input.CopyToAsync(ms);
                    if (ms.Length > MaxIconBytes)
                    {
                        ShowError(Loc.T("EditGuild_IconTooLarge"));
                        return;
                    }
                    if (ms.Length < 8)
                    {
                        ShowError(Loc.T("EditGuild_IconLoadFailed"));
                        return;
                    }
                    bytes = ms.ToArray();
                }

                var preview = new BitmapImage
                {
                    DecodePixelHeight = 96,
                    DecodePixelType = DecodePixelType.Logical,
                };
                using (var ras = await file.OpenReadAsync())
                    await preview.SetSourceAsync(ras);

                _newIconBytes = bytes;
                _removeIcon = false;
                _iconImage.Source = preview;
                _iconInitials.Visibility = Visibility.Collapsed;
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Изменение сервера", ex);
                ShowError(Loc.T("EditGuild_IconLoadFailed"));
            }
            finally
            {
                _busy = false;
                SetControlsEnabled(true);
            }
        }

        private void RemoveIcon()
        {
            if (_busy)
                return;

            _errorText.Visibility = Visibility.Collapsed;
            _newIconBytes = null;
            _removeIcon = _hadIcon;
            _iconImage.Source = null;
            _iconInitials.Visibility = Visibility.Visible;
            _removeIconButton.IsEnabled = false;
        }

        private async Task RunSaveAsync()
        {
            if (_busy)
                return;

            _errorText.Visibility = Visibility.Collapsed;

            var newName = (_nameBox.Text ?? "").Trim();
            if (newName.Length < 2 || newName.Length > 100)
            {
                ShowError(Loc.T("EditGuild_NameInvalid"));
                return;
            }

            var newNotifications = _notificationsBox.SelectedIndex == 1
                ? DefaultMessageNotifications.MentionsOnly
                : DefaultMessageNotifications.AllMessages;

            var nameChanged = !string.Equals(newName, _origName, StringComparison.Ordinal);
            var notificationsChanged = newNotifications != _origNotifications;
            var iconChanged = _newIconBytes != null || _removeIcon;

            if (!nameChanged && !notificationsChanged && !iconChanged)
            {
                Hide();
                return;
            }

            _busy = true;
            SetControlsEnabled(false);

            MemoryStream iconStream = null;
            try
            {
                if (_newIconBytes != null)
                    iconStream = new MemoryStream(_newIconBytes, writable: false);

                await _guild.ModifyAsync(m =>
                {
                    if (nameChanged)
                        m.Name = newName;
                    if (notificationsChanged)
                        m.DefaultMessageNotifications = newNotifications;
                    if (iconStream != null)
                        m.Icon = Optional.FromValue<Stream>(iconStream);
                    else if (_removeIcon)
                        m.Icon = Optional.FromValue<Stream>(null);
                });

                _saved = true;
                Hide();
            }
            catch (InvalidDataException ex)
            {
                VoiceDiagnostics.Log("Изменение сервера", ex);
                ShowError(Loc.T("EditGuild_IconLoadFailed"));
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Изменение сервера", ex);
                var message = Loc.T("EditGuild_SaveFailed");
                if (ex is DiscordException dex && !string.IsNullOrWhiteSpace(dex.JsonMessage))
                    message = $"{message} ({dex.JsonMessage})";
                ShowError(message);
            }
            finally
            {
                iconStream?.Dispose();
                _busy = false;
                SetControlsEnabled(true);
            }
        }

        internal static bool CanEdit(DiscordGuild guild)
        {
            if (guild == null)
                return false;

            try
            {
                var currentUserId = guild.Discord?.CurrentUser?.Id
                    ?? DiscordManager.Discord?.CurrentUser?.Id
                    ?? 0UL;

                if (guild.OwnerId != 0 && currentUserId != 0 && guild.OwnerId == currentUserId)
                    return true;

                if (guild.Discord?.CurrentUser != null && guild.IsOwner)
                    return true;

                var member = guild.CurrentMember;
                if (member != null)
                {
                    if (member.IsOwner)
                        return true;

                    if (guild.EveryoneRole != null)
                        return member.Permissions.HasPermission(Permissions.ManageGuild);

                    var perms = Permissions.None;
                    foreach (var role in member.Roles)
                    {
                        if (role != null)
                            perms |= role.Permissions;
                    }
                    if (perms.HasPermission(Permissions.ManageGuild))
                        return true;
                }

                if (guild.Permissions.HasValue)
                    return guild.Permissions.Value.HasPermission(Permissions.ManageGuild);

                return false;
            }
            catch (Exception)
            {
                return false;
            }
        }

        internal static async Task<bool> ShowAsync(DiscordGuild guild)
        {
            if (_isOpen || guild == null)
                return false;

            _isOpen = true;
            try
            {
                var dlg = new EditGuildDialog(guild);
                await ((ContentDialog)dlg).ShowAsync();
                return dlg._saved;
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Изменение сервера", ex);
                return false;
            }
            finally
            {
                _isOpen = false;
            }
        }
    }
}
