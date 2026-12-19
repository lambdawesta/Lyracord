using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Unicord.Universal.Pages;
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
    /// Metro dialog listing saved Discord accounts stored in PasswordVault, allowing quick switching,
    /// adding another account via LoginPage, or removing a saved account from this device.
    /// </summary>
    internal sealed class AccountSwitcherDialog : ContentDialog
    {
        private static bool _isOpen;

        private readonly StackPanel _accountsPanel;
        private readonly TextBlock _emptyText;
        private ulong _switchToUserId;
        private bool _addAccount;

        private AccountSwitcherDialog(bool allowAddAccount)
        {
            UIUtilities.ApplyMetroDialogStyle(this, Loc.T("Accounts_DialogTitle"));

            var panel = new StackPanel();

            _accountsPanel = new StackPanel();
            panel.Children.Add(_accountsPanel);

            _emptyText = new TextBlock
            {
                Text = Loc.T("Accounts_NoneSaved"),
                FontSize = 14,
                Opacity = 0.7,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 6, 0, 8),
                Visibility = Visibility.Collapsed,
            };
            panel.Children.Add(_emptyText);

            var buttons = new Grid { Margin = new Thickness(0, 14, 0, 4) };
            if (allowAddAccount)
            {
                var addButton = MakeButton(Loc.T("Accounts_AddButton"), accent: true);
                addButton.Margin = new Thickness(0, 0, 6, 0);
                addButton.Click += (s, e) =>
                {
                    _addAccount = true;
                    Hide();
                };
                AddButton(buttons, addButton);
            }

            var closeButton = MakeButton(Loc.T("Common_Close"), accent: false);
            closeButton.Margin = allowAddAccount ? new Thickness(6, 0, 0, 0) : new Thickness(0);
            closeButton.Click += (s, e) => Hide();
            AddButton(buttons, closeButton);
            panel.Children.Add(buttons);

            Content = new ScrollViewer
            {
                Content = panel,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            };

            BuildAccounts();
        }

        private void BuildAccounts()
        {
            _accountsPanel.Children.Clear();

            var accounts = AccountManager.GetSavedAccounts();
            if (accounts.Count == 0)
            {
                _emptyText.Visibility = Visibility.Visible;
                return;
            }

            _emptyText.Visibility = Visibility.Collapsed;
            var currentId = DiscordManager.Discord?.CurrentUser?.Id ?? AccountManager.ActiveAccountId;
            var accent = (Brush)Application.Current.Resources["SystemControlBackgroundAccentBrush"];
            var divider = (Brush)Application.Current.Resources["SystemControlForegroundBaseLowBrush"];

            foreach (var acc in accounts)
            {
                var isActive = acc.UserId != 0 && acc.UserId == currentId;

                var border = new Border
                {
                    BorderBrush = divider,
                    BorderThickness = new Thickness(0, 0, 0, 1),
                    Padding = new Thickness(0, 8, 0, 8),
                    Background = new SolidColorBrush(Colors.Transparent),
                };

                var row = new Grid();
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var avatarHost = new Border
                {
                    Width = 36,
                    Height = 36,
                    Margin = new Thickness(0, 0, 12, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Background = new SolidColorBrush(MetroUi.ColorFor(acc.UserId)),
                };
                if (!string.IsNullOrEmpty(acc.AvatarUrl))
                {
                    var bmp = ImageDiskCache.GetOrCreateBitmap(acc.AvatarUrl, 48);
                    avatarHost.Child = new Image { Source = bmp, Stretch = Stretch.UniformToFill };
                }
                else
                {
                    var initial = string.IsNullOrWhiteSpace(acc.DisplayName)
                        ? "?"
                        : acc.DisplayName.Substring(0, 1).ToUpperInvariant();
                    avatarHost.Child = new TextBlock
                    {
                        Text = initial,
                        Foreground = new SolidColorBrush(Colors.White),
                        FontSize = 16,
                        FontWeight = FontWeights.SemiBold,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                    };
                }
                Grid.SetColumn(avatarHost, 0);
                row.Children.Add(avatarHost);

                var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
                info.Children.Add(new TextBlock
                {
                    Text = string.IsNullOrWhiteSpace(acc.DisplayName) ? acc.Username : acc.DisplayName,
                    FontSize = 16,
                    FontWeight = FontWeights.SemiBold,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });

                var subRow = new StackPanel { Orientation = Orientation.Horizontal };
                if (!string.IsNullOrWhiteSpace(acc.Username))
                {
                    subRow.Children.Add(new TextBlock
                    {
                        Text = "@" + acc.Username,
                        FontSize = 12,
                        Opacity = 0.65,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        Margin = new Thickness(0, 0, 8, 0),
                    });
                }
                if (isActive)
                {
                    subRow.Children.Add(new TextBlock
                    {
                        Text = Loc.T("Accounts_ActiveBadge"),
                        FontSize = 12,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = accent,
                    });
                }
                info.Children.Add(subRow);
                Grid.SetColumn(info, 1);
                row.Children.Add(info);

                if (!isActive)
                {
                    var removeBtn = new Button
                    {
                        Content = new FontIcon
                        {
                            FontFamily = new FontFamily("Segoe MDL2 Assets"),
                            Glyph = "\uE74D",
                            FontSize = 15,
                        },
                        BorderThickness = new Thickness(0),
                        Background = new SolidColorBrush(Colors.Transparent),
                        Padding = new Thickness(8),
                        VerticalAlignment = VerticalAlignment.Center,
                    };
                    ToolTipService.SetToolTip(removeBtn, Loc.T("Accounts_RemoveTooltip"));
                    var removeId = acc.UserId;
                    removeBtn.Click += (s, e) =>
                    {
                        AccountManager.RemoveSavedAccount(removeId);
                        BuildAccounts();
                    };
                    Grid.SetColumn(removeBtn, 2);
                    row.Children.Add(removeBtn);

                    var targetId = acc.UserId;
                    void OnSelect()
                    {
                        _switchToUserId = targetId;
                        Hide();
                    }
                    avatarHost.Tapped += (s, e) => OnSelect();
                    info.Tapped += (s, e) => OnSelect();
                }

                border.Child = row;
                _accountsPanel.Children.Add(border);
            }
        }

        private static Button MakeButton(string text, bool accent)
            => UIUtilities.CreateMetroDialogButton(text, accent);

        private static void AddButton(Grid grid, Button button)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(button, grid.ColumnDefinitions.Count - 1);
            grid.Children.Add(button);
        }

        public static async Task ShowAsync(bool allowAddAccount = true)
        {
            if (_isOpen)
                return;

            ulong switchId = 0;
            bool addAccount = false;

            _isOpen = true;
            try
            {
                var dlg = new AccountSwitcherDialog(allowAddAccount);
                await ((ContentDialog)dlg).ShowAsync();
                switchId = dlg._switchToUserId;
                addAccount = dlg._addAccount;
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Аккаунты: диалог", ex);
            }
            finally
            {
                _isOpen = false;
            }

            if (switchId != 0)
            {
                await AccountManager.SwitchToAccountAsync(switchId);
            }
            else if (addAccount)
            {
                await AccountManager.BeginAddAccountAsync();
            }
        }
    }
}
