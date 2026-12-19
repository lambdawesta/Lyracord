using System;
using System.Threading.Tasks;
using DSharpPlus.Entities;
using Unicord.Universal.Dialogs;
using Unicord.Universal.Extensions;
using Unicord.Universal.Integration;
using Unicord.Universal.Models;
using Unicord.Universal.Models.User;
using Unicord.Universal.Services;
using Unicord.Universal.Utilities;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;
using static Unicord.Constants;

namespace Unicord.Universal.Pages.Settings
{
    public sealed partial class AccountsSettingsPage : Page
    {
        private bool _emailRevealed;
        private bool _loaded;
        private UserStatus _activeStatus = UserStatus.Online;

        public AccountsSettingsPage()
        {
            InitializeComponent();
            ApplyLocalizedTexts();
            BindAccountStaticData();

            syncContactsSwitch.IsOn = App.RoamingSettings.Read(SYNC_CONTACTS, true);
            syncContactsSwitch.Toggled += SyncContactsSwitch_Toggled;
        }

        private void ApplyLocalizedTexts()
        {
            EditProfileButton.Content = Loc.T("Account_EditProfile");
            CopyIdButton.Content = Loc.T("Account_CopyId");

            StatusSectionLabel.Text = Loc.T("Account_SectionStatus");
            StatusOnlineLabel.Text = Loc.T("Account_StatusOnline");
            StatusIdleLabel.Text = Loc.T("Account_StatusIdle");
            StatusDndLabel.Text = Loc.T("Account_StatusDnd");
            StatusInvisibleLabel.Text = Loc.T("Account_StatusInvisible");

            DetailsSectionLabel.Text = Loc.T("Account_SectionDetails");
            DisplayNameLabel.Text = Loc.T("Account_DisplayName");
            UsernameLabel.Text = Loc.T("Account_Username");
            UserIdLabel.Text = Loc.T("Account_UserId");
            EmailLabel.Text = Loc.T("Account_Email");
            SecurityLabel.Text = Loc.T("Account_Security");
            OpenSecurityButton.Content = Loc.T("Account_OpenSecurity");
            SubscriptionLabel.Text = Loc.T("Account_Subscription");

            IntegrationSectionLabel.Text = Loc.T("Account_SectionIntegration");
            BackgroundNotifTitle.Text = Loc.T("Account_BackgroundNotifTitle");
            BackgroundNotifDesc.Text = Loc.T("Account_BackgroundNotifDesc");
            SyncContactsTitle.Text = Loc.T("Account_SyncContactsTitle");
            SyncContactsDesc.Text = Loc.T("Account_SyncContactsDesc");

            StatsSectionLabel.Text = Loc.T("Account_SectionStats");
            CopyStatsButton.Content = Loc.T("Account_CopyStats");
            StatFriendsLabel.Text = Loc.T("Account_StatFriends");
            StatServersLabel.Text = Loc.T("Account_StatServers");
            StatChannelsLabel.Text = Loc.T("Account_StatChannels");
            StatDmsLabel.Text = Loc.T("Account_StatDms");
            StatMembersLabel.Text = Loc.T("Account_StatMembers");
            StatEmotesLabel.Text = Loc.T("Account_StatEmotes");
            StatUsersLabel.Text = Loc.T("Account_StatUsers");
            StatPresencesLabel.Text = Loc.T("Account_StatPresences");

            SessionSectionLabel.Text = Loc.T("Account_SectionSession");
            SwitchAccountButton.Content = Loc.T("Accounts_SwitchButton");
            LogoutDescText.Text = Loc.T("Account_LogoutDesc");
            LogoutButton.Content = Loc.T("Account_LogoutButton");
        }

        private void BindAccountStaticData()
        {
            var user = DiscordManager.Discord?.CurrentUser;
            if (user == null)
                return;

            var display = !string.IsNullOrWhiteSpace(user.GlobalName) ? user.GlobalName : user.Username;
            HeroNameText.Text = display;
            HandleLineText.Text = $"@{user.Username}";
            GuildTagHost.Content = MetroUi.GuildTag(this, user.PrimaryGuild, compact: true);

            if (!string.IsNullOrWhiteSpace(user.AvatarUrl))
                AvatarImage.Source = ImageDiskCache.Create(user.AvatarUrl, 128);

            if (user.BannerColor.HasValue)
            {
                var c = user.BannerColor.Value;
                BannerHost.Background = new SolidColorBrush(Color.FromArgb(255, c.R, c.G, c.B));
            }
            else
            {
                BannerHost.Background = new SolidColorBrush(MetroUi.ColorFor(user.Id));
            }

            if (!string.IsNullOrWhiteSpace(user.BannerUrl) && Uri.TryCreate(user.BannerUrl, UriKind.Absolute, out var bannerUri))
                BannerImage.Source = new BitmapImage(bannerUri);

            DisplayNameValue.Text = !string.IsNullOrWhiteSpace(user.GlobalName) ? user.GlobalName : user.Username;
            UsernameValue.Text = user.Username;
            UserIdValue.Text = user.Id.ToString();

            UpdateEmailUi(user.Email);

            var mfaText = (user.MfaEnabled == true) ? Loc.T("Account_MfaOn") : Loc.T("Account_MfaOff");
            var verText = (user.Verified == true) ? Loc.T("Account_Verified") : Loc.T("Account_Unverified");
            SecurityValue.Text = $"{mfaText} · {verText}";

            UpdateSubscriptionText((int?)user.PremiumType ?? 0);

            _activeStatus = user.Presence?.Status ?? UserStatus.Online;
            if (_activeStatus == UserStatus.Offline)
                _activeStatus = UserStatus.Invisible;
            UpdateStatusUi();
            UpdateCustomStatusUi();
        }

        private async void Page_Loaded(object sender, RoutedEventArgs e)
        {
            if (_loaded)
                return;
            _loaded = true;

            var user = DiscordManager.Discord?.CurrentUser;
            if (user == null)
                return;

            try
            {
                var profile = await UserProfileInfo.LoadAsync(user.Id, null);
                if (profile == null)
                    return;

                if (profile.Banner != null)
                {
                    BannerImage.Source = new BitmapImage(profile.Banner);
                }
                else if (profile.AccentColor.HasValue && user.BannerUrl == null)
                {
                    BannerHost.Background = new SolidColorBrush(profile.AccentColor.Value);
                }

                if (!string.IsNullOrWhiteSpace(profile.Pronouns))
                    HandleLineText.Text = $"@{user.Username} · {profile.Pronouns}";

                if (!string.IsNullOrWhiteSpace(profile.Bio))
                {
                    BioText.Text = profile.Bio.Trim();
                    BioText.Visibility = Visibility.Visible;
                }

                if (profile.PremiumType > 0)
                    UpdateSubscriptionText(profile.PremiumType);

                BadgesPanel.Children.Clear();
                foreach (var badge in profile.Badges)
                {
                    if (badge.Icon == null)
                        continue;
                    var img = new Image
                    {
                        Width = 18,
                        Height = 18,
                        Stretch = Stretch.Uniform,
                        Margin = new Thickness(0, 0, 6, 4),
                        Source = ImageDiskCache.Create(badge.Icon.ToString(), 32)
                    };
                    if (!string.IsNullOrWhiteSpace(badge.Description))
                        ToolTipService.SetToolTip(img, badge.Description);
                    BadgesPanel.Children.Add(img);
                }
                BadgesPanel.Visibility = BadgesPanel.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Профиль настроек: загрузка", ex);
            }
        }

        private void UpdateSubscriptionText(int premiumType)
        {
            switch (premiumType)
            {
                case 1:
                    SubscriptionValue.Text = "Discord Nitro Classic";
                    break;
                case 2:
                    SubscriptionValue.Text = "Discord Nitro";
                    break;
                case 3:
                    SubscriptionValue.Text = "Discord Nitro Basic";
                    break;
                default:
                    SubscriptionValue.Text = Loc.T("Account_SubNone");
                    break;
            }
        }

        private void UpdateEmailUi(string rawEmail)
        {
            if (string.IsNullOrWhiteSpace(rawEmail))
            {
                EmailValue.Text = Loc.T("Account_EmailNone");
                EmailToggleButton.Visibility = Visibility.Collapsed;
                return;
            }

            EmailToggleButton.Visibility = Visibility.Visible;
            EmailValue.Text = _emailRevealed ? rawEmail : GetHiddenEmail(rawEmail);
            EmailToggleButton.Content = _emailRevealed ? Loc.T("Account_Hide") : Loc.T("Account_Show");
        }

        private static string GetHiddenEmail(string rawEmail)
        {
            var at = rawEmail.IndexOf('@');
            if (at <= 0)
                return new string('●', Math.Min(rawEmail.Length, 8));
            return $"{new string('●', Math.Min(at, 12))}{rawEmail.Substring(at)}";
        }

        private void UpdateStatusUi()
        {
            var badgeColor = _activeStatus switch
            {
                UserStatus.Online => Color.FromArgb(255, 0x43, 0xB5, 0x81),
                UserStatus.Idle => Color.FromArgb(255, 0xFA, 0xA6, 0x1A),
                UserStatus.DoNotDisturb => Color.FromArgb(255, 0xF0, 0x47, 0x47),
                _ => Color.FromArgb(255, 0x74, 0x7F, 0x8D)
            };
            StatusBadge.Background = new SolidColorBrush(badgeColor);

            var accent = Application.Current.Resources["SystemControlHighlightAccentBrush"] as Brush;
            var transparent = new SolidColorBrush(Colors.Transparent);
            var activeTag = _activeStatus.ToString();

            var buttons = new[] { StatusOnlineButton, StatusIdleButton, StatusDndButton, StatusInvisibleButton };
            foreach (var btn in buttons)
            {
                var selected = string.Equals(btn.Tag as string, activeTag, StringComparison.Ordinal);
                btn.BorderThickness = new Thickness(selected ? 2 : 1);
                if (selected && accent != null)
                    btn.BorderBrush = accent;
                else
                    btn.ClearValue(Control.BorderBrushProperty);

                btn.Background = selected ? btn.Background : transparent;
                if (selected)
                    btn.ClearValue(Control.BackgroundProperty);
            }
        }

        private async void StatusButton_Click(object sender, RoutedEventArgs e)
        {
            if (!(sender is Button btn) || !(btn.Tag is string tag))
                return;
            if (!Enum.TryParse<UserStatus>(tag, out var newStatus))
                return;

            _activeStatus = newStatus;
            UpdateStatusUi();

            try
            {
                if (DiscordManager.Discord != null)
                    await DiscordManager.Discord.UpdateStatusAsync(userStatus: newStatus);
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Смена статуса", ex);
            }
        }

        private void UpdateCustomStatusUi()
        {
            var text = CustomStatusDialog.FormatCurrentStatus(DiscordManager.Discord);
            var hasStatus = !string.IsNullOrWhiteSpace(text);
            CustomStatusButtonText.Text = hasStatus ? text : Loc.T("CustomStatus_SetPrompt");
            CustomStatusButtonText.Opacity = hasStatus ? 1.0 : 0.7;
            ClearCustomStatusButton.Visibility = hasStatus ? Visibility.Visible : Visibility.Collapsed;
        }

        private async void CustomStatusButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (await CustomStatusDialog.ShowAsync())
                    UpdateCustomStatusUi();
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Свой статус: диалог", ex);
            }
        }

        private async void ClearCustomStatusButton_Click(object sender, RoutedEventArgs e)
        {
            ClearCustomStatusButton.IsEnabled = false;
            try
            {
                if (DiscordManager.Discord != null)
                    await DiscordManager.Discord.UpdateCustomStatusAsync(null);
                UpdateCustomStatusUi();
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Свой статус: очистка", ex);
                await UIUtilities.ShowErrorDialogAsync(Loc.T("CustomStatus_FailedTitle"), Loc.T("CustomStatus_Failed"));
            }
            finally
            {
                ClearCustomStatusButton.IsEnabled = true;
            }
        }

        private void EmailToggleButton_Click(object sender, RoutedEventArgs e)
        {
            _emailRevealed = !_emailRevealed;
            UpdateEmailUi(DiscordManager.Discord?.CurrentUser?.Email);
        }

        private void EditProfileButton_Click(object sender, RoutedEventArgs e)
        {
            Window.Current.Content.FindChild<DiscordPage>()?.MainFrame.Navigate(typeof(ProfileEditPage));
        }

        private async void CopyIdButton_Click(object sender, RoutedEventArgs e)
        {
            var id = DiscordManager.Discord?.CurrentUser?.Id;
            if (id == null)
                return;

            var pkg = new DataPackage();
            pkg.SetText(id.Value.ToString());
            Clipboard.SetContent(pkg);

            CopyIdButton.Content = Loc.T("Account_Copied");
            await Task.Delay(1500);
            CopyIdButton.Content = Loc.T("Account_CopyId");
        }

        private async void CopyStatsButton_Click(object sender, RoutedEventArgs e)
        {
            if (DataContext is AccountsSettingsModel vm && vm.CopyStatisticsCommand.CanExecute(null))
                vm.CopyStatisticsCommand.Execute(null);

            CopyStatsButton.Content = Loc.T("Account_Copied");
            await Task.Delay(1500);
            CopyStatsButton.Content = Loc.T("Account_CopyStats");
        }

        private async void OpenSecurityButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                await SettingsService.GetForCurrentView().OpenAsync(SettingsPageType.Security);
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Открытие безопасности", ex);
            }
        }

        private async void SyncContactsSwitch_Toggled(object sender, RoutedEventArgs e)
        {
            syncContactsSwitch.IsEnabled = false;
            try
            {
                var isEnabled = App.RoamingSettings.Read(SYNC_CONTACTS, true);
                if (isEnabled)
                    await ContactListManager.ClearContactsAsync();
                else
                    await ContactListManager.UpdateContactsListAsync();

                App.RoamingSettings.Save(SYNC_CONTACTS, !isEnabled);
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Синхронизация контактов", ex);
            }
            finally
            {
                syncContactsSwitch.IsEnabled = true;
            }
        }

        private async void SwitchAccountButton_Click(object sender, RoutedEventArgs e)
        {
            await AccountSwitcherDialog.ShowAsync();
        }

        private async void LogoutButton_Click(object sender, RoutedEventArgs e)
        {
            if (await UIUtilities.ShowYesNoDialogAsync(
                Loc.T("Account_LogoutConfirmTitle"),
                Loc.T("Account_LogoutConfirmMessage"),
                "\xF3B1"))
            {
                await App.LogoutAsync();
            }
        }
    }
}
