using System;
using System.Threading.Tasks;
using DSharpPlus;
using DSharpPlus.EventArgs;
using Unicord.Universal.Dialogs;
using Unicord.Universal.Extensions;
using Unicord.Universal.Services;
using Unicord.Universal.Utilities;
using Windows.ApplicationModel.Core;
using Windows.Foundation.Metadata;
using Windows.Security.Credentials;
using Windows.System;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.ViewManagement;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;
using Windows.UI.Xaml.Navigation;

namespace Unicord.Universal.Pages
{
    public sealed partial class LoginPage : Page
    {
        private string _activeTab = "qr";
        private DiscordRemoteAuthClient _remoteAuth;
        private DispatcherTimer _qrTimer;
        private DateTimeOffset _qrExpiresAt;
        private int _qrSessionGen;
        private bool _qrScanned;
        private bool _isSigningIn;

        private string _mfaTicket;
        private string _mfaLoginInstanceId;
        private bool _mfaIsSms;
        private bool _mfaBackupAvailable;
        private bool _boundsSubscribed;

        public LoginPage()
        {
            InitializeComponent();
            UpdateLocalizedStrings();
            UpdateTabUi();
            ApplySystemBarInsets();
        }

        private void ApplySystemBarInsets()
        {
            if (!ApiInformation.IsTypePresent("Windows.UI.ViewManagement.StatusBar"))
                return;

            try
            {
                var view = ApplicationView.GetForCurrentView();
                var bounds = CoreApplication.GetCurrentView().CoreWindow.Bounds;
                var visible = view.VisibleBounds;
                var top = Math.Max(0, visible.Top - bounds.Top);
                var bottom = Math.Max(0, bounds.Bottom - visible.Bottom);
                var left = Math.Max(0, visible.Left - bounds.Left);
                var right = Math.Max(0, bounds.Right - visible.Right);
                RootGrid.Padding = new Thickness(left, top, right, bottom);
            }
            catch (Exception) { }
        }

        private void OnVisibleBoundsChanged(ApplicationView sender, object args)
            => ApplySystemBarInsets();

        private void UpdateLocalizedStrings()
        {
            LoginTitleText.Text = Loc.T("Login_Title");
            LanguageValueText.Text = AppLanguageService.DisplayName(AppLanguageService.ActiveLanguageCode);

            TabQrButton.Content = Loc.T("Login_TabQrPivot");
            TabPasswordButton.Content = Loc.T("Login_TabPasswordPivot");
            TabTokenButton.Content = Loc.T("Login_TabTokenPivot");

            QrHintText.Text = Loc.T("Login_QrHint");
            QrConfirmHintText.Text = Loc.T("Login_QrConfirmOnPhone");
            QrSwitchToPasswordButton.Content = Loc.T("Login_SwitchToPasswordButton");
            QrRefreshButton.Content = Loc.T("Login_QrRefresh");

            LoginInput.PlaceholderText = Loc.T("Login_EmailPlaceholder");
            PasswordInput.PlaceholderText = Loc.T("Login_PasswordPlaceholder");
            PasswordLoginButton.Content = Loc.T("Login_SignInButton");

            MfaPromptText.Text = Loc.T("Login_MfaPrompt");
            MfaCodeInput.PlaceholderText = Loc.T("Login_MfaCodePlaceholder");
            VerifyMfaButton.Content = Loc.T("Login_MfaVerifyButton");
            SendSmsButton.Content = Loc.T("Login_MfaSendSmsButton");
            MfaBackButton.Content = Loc.T("Login_BackButton");
            SwitchToQrButton.Content = Loc.T("Login_SwitchToQrButton");

            TokenWarningText.Text = Loc.T("Login_TokenWarning");
            TokenLoginButton.Content = Loc.T("Login_TokenButton");
            RefreshSavedAccountsButton();
        }

        private void RefreshSavedAccountsButton()
        {
            if (SavedAccountsButton == null)
                return;

            try
            {
                var saved = AccountManager.GetSavedAccounts();
                if (saved != null && saved.Count > 0)
                {
                    SavedAccountsButton.Content = Loc.F("Account_SavedCountButton", saved.Count);
                    SavedAccountsButton.Visibility = Visibility.Visible;
                }
                else
                {
                    SavedAccountsButton.Visibility = Visibility.Collapsed;
                }
            }
            catch (Exception)
            {
                SavedAccountsButton.Visibility = Visibility.Collapsed;
            }
        }

        private async void SavedAccountsButton_Click(object sender, RoutedEventArgs e)
        {
            if (_isSigningIn)
                return;

            StopQrSession();
            await Dialogs.AccountSwitcherDialog.ShowAsync(allowAddAccount: false);
            RefreshSavedAccountsButton();
            if (_activeTab == "qr" && _remoteAuth == null && !_isSigningIn && Frame?.Content == this)
                _ = StartQrSessionAsync();
        }

        private void UpdateTabUi()
        {
            var accent = Application.Current.Resources["SystemControlHighlightAccentBrush"] as Brush;
            var transparent = new SolidColorBrush(Colors.Transparent);
            foreach (var btn in new[] { TabQrButton, TabPasswordButton, TabTokenButton })
            {
                var selected = string.Equals(btn.Tag as string, _activeTab, StringComparison.OrdinalIgnoreCase);
                btn.Opacity = selected ? 1.0 : 0.38;
                btn.BorderThickness = new Thickness(0, 0, 0, 2);
                btn.BorderBrush = (selected && accent != null) ? accent : transparent;
            }

            QrPanel.Visibility = _activeTab == "qr" ? Visibility.Visible : Visibility.Collapsed;
            PasswordPanel.Visibility = _activeTab == "password" ? Visibility.Visible : Visibility.Collapsed;
            TokenPanel.Visibility = _activeTab == "token" ? Visibility.Visible : Visibility.Collapsed;
        }

        private void SwitchTab(string tab)
        {
            if (_activeTab == tab)
                return;

            if (_activeTab == "qr")
                StopQrSession();

            _activeTab = tab;
            UpdateTabUi();

            if (_activeTab == "qr")
                _ = StartQrSessionAsync();
        }

        private void TabButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is string tab)
                SwitchTab(tab);
        }

        private void SwitchToQrButton_Click(object sender, RoutedEventArgs e)
        {
            SwitchTab("qr");
        }

        private void QrSwitchToPasswordButton_Click(object sender, RoutedEventArgs e)
        {
            SwitchTab("password");
        }

        private async Task<DSharpPlus.Entities.DiscordCaptchaResponse> ShowCaptchaDialogAsync(DSharpPlus.Entities.DiscordCaptchaRequest req)
        {
            var tcs = new TaskCompletionSource<DSharpPlus.Entities.DiscordCaptchaResponse>();
            await Dispatcher.RunAsync(CoreDispatcherPriority.High, async () =>
            {
                try
                {
                    var dlg = new CaptchaRequestDialog(req);
                    await dlg.ShowAsync();
                    tcs.TrySetResult(dlg.CaptchaResponse);
                }
                catch
                {
                    tcs.TrySetResult(new DSharpPlus.Entities.DiscordCaptchaResponse());
                }
            });
            return await tcs.Task;
        }

        private void LanguageButton_Click(object sender, RoutedEventArgs e)
        {
            var flyout = new MenuFlyout();
            var active = AppLanguageService.ActiveLanguageCode;

            foreach (var (code, label) in AppLanguageService.Supported)
            {
                var selected = string.Equals(code, active, StringComparison.OrdinalIgnoreCase);
                var item = new MenuFlyoutItem { Text = selected ? "● " + label : label };
                item.Click += async (_, __) =>
                {
                    if (selected && !string.IsNullOrEmpty(AppLanguageService.CurrentOverride))
                        return;

                    StopQrSession();
                    AppLanguageService.SetLanguage(code);
                    await Task.Delay(50);
                    if (Frame != null)
                    {
                        Frame.Navigate(typeof(LoginPage));
                        if (Frame.BackStack.Count > 0)
                            Frame.BackStack.RemoveAt(Frame.BackStack.Count - 1);
                    }
                    else
                    {
                        UpdateLocalizedStrings();
                    }
                };
                flyout.Items.Add(item);
            }

            flyout.ShowAt(LanguageButton);
        }

        private void StopQrSession()
        {
            _qrSessionGen++;
            if (_qrTimer != null)
            {
                _qrTimer.Stop();
                _qrTimer = null;
            }
            if (_remoteAuth != null)
            {
                _remoteAuth.Dispose();
                _remoteAuth = null;
            }
        }

        private async Task StartQrSessionAsync()
        {
            StopQrSession();
            int gen = _qrSessionGen;
            _qrScanned = false;

            QrCodeBorder.Visibility = Visibility.Visible;
            QrImage.Source = null;
            QrLoadingRing.IsActive = true;
            QrLoadingRing.Visibility = Visibility.Visible;
            QrUserPanel.Visibility = Visibility.Collapsed;
            QrUserAvatarImage.Source = null;
            QrConfirmHintText.Text = Loc.T("Login_QrConfirmOnPhone");
            QrSwitchToPasswordButton.Visibility = Visibility.Collapsed;
            QrStatusText.Text = Loc.T("Login_QrConnecting");

            var client = new DiscordRemoteAuthClient();
            // WebView2 on the desktop, the EdgeHTML WebView on Windows 10 Mobile
            client.CaptchaHandler = ShowCaptchaDialogAsync;
            _remoteAuth = client;

            client.QrReady += (url, timeoutMs) =>
            {
                _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                {
                    if (gen != _qrSessionGen || _activeTab != "qr")
                        return;

                    try
                    {
                        QrImage.Source = QrCodeRenderer.RenderBitmap(url, modulePixels: 6, quietZoneModules: 4);
                        QrLoadingRing.IsActive = false;
                        QrLoadingRing.Visibility = Visibility.Collapsed;
                        _qrExpiresAt = DateTimeOffset.UtcNow.AddMilliseconds(timeoutMs);
                        StartQrCountdown(gen);
                    }
                    catch (Exception ex)
                    {
                        QrLoadingRing.IsActive = false;
                        QrLoadingRing.Visibility = Visibility.Collapsed;
                        QrStatusText.Text = Loc.F("Login_QrError", ex.Message);
                    }
                });
            };

            client.UserScanned += info =>
            {
                _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                {
                    if (gen != _qrSessionGen || _activeTab != "qr")
                        return;

                    _qrScanned = true;
                    _qrTimer?.Stop();
                    QrUserNameText.Text = info.Username;
                    if (!string.IsNullOrWhiteSpace(info.AvatarUrl))
                    {
                        try { QrUserAvatarImage.Source = new BitmapImage(new Uri(info.AvatarUrl)); }
                        catch { }
                    }
                    QrConfirmHintText.Text = Loc.T("Login_QrConfirmOnPhone");
                    QrCodeBorder.Visibility = Visibility.Collapsed;
                    QrUserPanel.Visibility = Visibility.Visible;
                    // the hint under the name already says it: the status line only repeated it
                    QrStatusText.Text = string.Empty;
                });
            };

            client.Confirming += () =>
            {
                _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                {
                    if (gen != _qrSessionGen || _activeTab != "qr")
                        return;

                    _qrTimer?.Stop();
                    QrConfirmHintText.Text = Loc.T("Login_QrSigningIn");
                    QrStatusText.Text = string.Empty;
                });
            };

            client.CaptchaBlocked += service =>
            {
                _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                {
                    if (gen != _qrSessionGen || _activeTab != "qr")
                        return;

                    _qrTimer?.Stop();
                    QrConfirmHintText.Text = string.Empty;
                    QrLoadingRing.IsActive = false;
                    QrLoadingRing.Visibility = Visibility.Collapsed;
                    QrStatusText.Text = Loc.T("Login_QrCaptchaMobileHint");
                    QrSwitchToPasswordButton.Visibility = Visibility.Visible;
                });
            };

            client.TokenReceived += token =>
            {
                _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, async () =>
                {
                    if (gen != _qrSessionGen || _isSigningIn)
                        return;

                    _qrTimer?.Stop();
                    if (_qrScanned)
                    {
                        QrConfirmHintText.Text = Loc.T("Login_QrSigningIn");
                        QrStatusText.Text = string.Empty;
                    }
                    else
                    {
                        QrStatusText.Text = Loc.T("Login_QrSigningIn");
                    }
                    await TryLoginAsync(token, "QR");
                });
            };

            client.Cancelled += () =>
            {
                _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                {
                    if (gen != _qrSessionGen || _activeTab != "qr")
                        return;

                    _qrTimer?.Stop();
                    QrUserPanel.Visibility = Visibility.Collapsed;
                    QrConfirmHintText.Text = string.Empty;
                    QrLoadingRing.IsActive = false;
                    QrLoadingRing.Visibility = Visibility.Collapsed;
                    QrStatusText.Text = Loc.T("Login_QrCancelled");
                });
            };

            client.Failed += err =>
            {
                _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                {
                    if (gen != _qrSessionGen || _activeTab != "qr")
                        return;

                    _qrTimer?.Stop();
                    QrLoadingRing.IsActive = false;
                    QrLoadingRing.Visibility = Visibility.Collapsed;
                    if (_qrScanned)
                        QrConfirmHintText.Text = string.Empty;

                    if (err == "EXPIRED")
                        QrStatusText.Text = Loc.T("Login_QrExpired");
                    else if (err == "CAPTCHA_CANCELLED")
                        QrStatusText.Text = Loc.T("Login_CaptchaCancelled");
                    else if (_qrScanned)
                        QrStatusText.Text = Loc.F("Login_QrSignInError", err);
                    else
                        QrStatusText.Text = Loc.F("Login_QrError", err);
                });
            };

            await client.StartAsync();
        }

        private void StartQrCountdown(int gen)
        {
            _qrTimer?.Stop();
            void Tick()
            {
                if (gen != _qrSessionGen || _qrScanned || _activeTab != "qr")
                    return;

                var remaining = _qrExpiresAt - DateTimeOffset.UtcNow;
                if (remaining <= TimeSpan.Zero)
                {
                    _qrTimer?.Stop();
                    QrStatusText.Text = Loc.T("Login_QrExpired");
                    return;
                }

                QrStatusText.Text = Loc.F("Login_QrWaiting", remaining.ToString(@"m\:ss"));
            }

            Tick();
            _qrTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _qrTimer.Tick += (_, __) => Tick();
            _qrTimer.Start();
        }

        private void QrRefreshButton_Click(object sender, RoutedEventArgs e)
        {
            _ = StartQrSessionAsync();
        }

        private void ShowPasswordError(string message, bool showQrShortcut = false)
        {
            PasswordErrorText.Text = message ?? string.Empty;
            SwitchToQrButton.Visibility = showQrShortcut ? Visibility.Visible : Visibility.Collapsed;
            PasswordErrorBorder.Visibility = string.IsNullOrWhiteSpace(message) ? Visibility.Collapsed : Visibility.Visible;
        }

        private void SetPasswordBusy(bool busy)
        {
            PasswordLoginButton.IsEnabled = !busy;
            PasswordLoginButton.Content = busy ? Loc.T("Login_SigningIn") : Loc.T("Login_SignInButton");
            VerifyMfaButton.IsEnabled = !busy;
            VerifyMfaButton.Content = busy ? Loc.T("Login_SigningIn") : Loc.T("Login_MfaVerifyButton");
            SendSmsButton.IsEnabled = !busy;
            MfaBackButton.IsEnabled = !busy;
        }

        private async void PasswordLoginButton_Click(object sender, RoutedEventArgs e)
        {
            await SubmitPasswordLoginAsync();
        }

        private async void PasswordInput_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.Enter)
            {
                e.Handled = true;
                await SubmitPasswordLoginAsync();
            }
        }

        private async Task SubmitPasswordLoginAsync()
        {
            if (_isSigningIn)
                return;

            var login = (LoginInput.Text ?? string.Empty).Trim();
            var password = PasswordInput.Password ?? string.Empty;
            if (string.IsNullOrWhiteSpace(login) || string.IsNullOrEmpty(password))
            {
                ShowPasswordError(Loc.T("Login_EmptyCredentials"));
                return;
            }

            ShowPasswordError(null);
            SetPasswordBusy(true);

            try
            {
                string captchaKey = null;
                string captchaRqToken = null;
                string captchaSessionId = null;

                while (true)
                {
                    var result = await DiscordAuthService.LoginWithPasswordAsync(
                        login, password, captchaKey, captchaRqToken, captchaSessionId);
                    if (result.Succeeded)
                    {
                        await TryLoginAsync(result.Token, "Password");
                        return;
                    }

                    if (result.MfaRequired)
                    {
                        // only a security key / passkey: WebAuthn does not exist on Windows 10 Mobile, a code
                        // field would just lead nowhere
                        if (!result.TotpAvailable && !result.SmsAvailable && !result.BackupAvailable)
                        {
                            try { VoiceDiagnostics.Log("Авторизация: 2FA только ключом безопасности (WebAuthn)"); } catch { }
                            ShowPasswordError(Loc.T("Login_MfaWebAuthnOnly"), showQrShortcut: true);
                            return;
                        }

                        _mfaTicket = result.MfaTicket;
                        _mfaLoginInstanceId = result.LoginInstanceId;
                        _mfaIsSms = false;
                        _mfaBackupAvailable = result.BackupAvailable;
                        CredentialsPanel.Visibility = Visibility.Collapsed;
                        MfaPanel.Visibility = Visibility.Visible;
                        SendSmsButton.Visibility = result.SmsAvailable ? Visibility.Visible : Visibility.Collapsed;
                        MfaPromptText.Text = result.TotpAvailable || result.BackupAvailable
                            ? Loc.T("Login_MfaPrompt")
                            : Loc.T("Login_MfaSmsOnlyPrompt");
                        MfaCodeInput.Text = string.Empty;
                        MfaCodeInput.Focus(FocusState.Programmatic);
                        return;
                    }

                    if (result.CaptchaRequired)
                    {
                        if (result.CaptchaRequest == null)
                        {
                            ShowPasswordError(Loc.T("Login_CaptchaMobileHint"), showQrShortcut: true);
                            return;
                        }

                        var resp = await ShowCaptchaDialogAsync(result.CaptchaRequest);
                        if (string.IsNullOrWhiteSpace(resp.Solution))
                        {
                            ShowPasswordError(Loc.T("Login_CaptchaCancelled"));
                            return;
                        }

                        captchaKey = resp.Solution;
                        captchaRqToken = result.CaptchaRequest.RequestToken;
                        captchaSessionId = result.CaptchaRequest.SessionId;
                        continue;
                    }

                    ShowPasswordError(result.ErrorMessage ?? "Login failed.");
                    return;
                }
            }
            catch (Exception ex)
            {
                ShowPasswordError(ex.Message);
            }
            finally
            {
                SetPasswordBusy(false);
            }
        }

        private async void VerifyMfaButton_Click(object sender, RoutedEventArgs e)
        {
            await SubmitMfaAsync();
        }

        private async void MfaCodeInput_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.Enter)
            {
                e.Handled = true;
                await SubmitMfaAsync();
            }
        }

        private async Task SubmitMfaAsync()
        {
            if (_isSigningIn || string.IsNullOrWhiteSpace(_mfaTicket))
                return;

            var code = (MfaCodeInput.Text ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(code))
                return;

            ShowPasswordError(null);
            SetPasswordBusy(true);
            try
            {
                string captchaKey = null, captchaRqToken = null, captchaSessionId = null;
                while (true)
                {
                    var result = await DiscordAuthService.VerifyMfaAsync(
                        _mfaTicket, code, _mfaIsSms, _mfaBackupAvailable, _mfaLoginInstanceId,
                        captchaKey, captchaRqToken, captchaSessionId);
                    if (result.Succeeded)
                    {
                        await TryLoginAsync(result.Token, _mfaIsSms ? "Password+SMS" : "Password+2FA");
                        return;
                    }

                    // Discord sometimes wants a captcha at the code step too: same dialog as for the password
                    if (result.CaptchaRequired && result.CaptchaRequest != null && captchaKey == null)
                    {
                        var resp = await ShowCaptchaDialogAsync(result.CaptchaRequest);
                        if (string.IsNullOrWhiteSpace(resp.Solution))
                        {
                            ShowPasswordError(Loc.T("Login_CaptchaCancelled"));
                            return;
                        }
                        captchaKey = resp.Solution;
                        captchaRqToken = result.CaptchaRequest.RequestToken;
                        captchaSessionId = result.CaptchaRequest.SessionId;
                        continue;
                    }

                    ShowPasswordError(result.ErrorMessage ?? Loc.T("Login_MfaFailed"));
                    return;
                }
            }
            catch (Exception ex)
            {
                ShowPasswordError(ex.Message);
            }
            finally
            {
                SetPasswordBusy(false);
            }
        }

        private async void SendSmsButton_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(_mfaTicket))
                return;

            ShowPasswordError(null);
            SetPasswordBusy(true);
            try
            {
                var (ok, phoneHint, error) = await DiscordAuthService.SendMfaSmsAsync(_mfaTicket);
                if (ok)
                {
                    _mfaIsSms = true;
                    var suffix = string.IsNullOrWhiteSpace(phoneHint) ? string.Empty : $" ({phoneHint})";
                    MfaPromptText.Text = Loc.F("Login_MfaSmsSent", suffix);
                }
                else
                {
                    ShowPasswordError(error ?? "Failed to send SMS.");
                }
            }
            catch (Exception ex)
            {
                ShowPasswordError(ex.Message);
            }
            finally
            {
                SetPasswordBusy(false);
            }
        }

        private void MfaBackButton_Click(object sender, RoutedEventArgs e)
        {
            _mfaTicket = null;
            _mfaIsSms = false;
            _mfaLoginInstanceId = null;
            MfaPanel.Visibility = Visibility.Collapsed;
            CredentialsPanel.Visibility = Visibility.Visible;
            ShowPasswordError(null);
        }

        private async void TokenLoginButton_Click(object sender, RoutedEventArgs e)
        {
            var mainPage = this.FindParent<MainPage>();
            mainPage?.ShowConnectingOverlay();

            var dialog = new TokenDialog();
            await dialog.ShowAsync();

            if (!string.IsNullOrWhiteSpace(dialog.Token))
            {
                await TryLoginAsync(dialog.Token, "Token");
            }
            else
            {
                mainPage?.HideConnectingOverlay();
            }
        }

        private async Task TryLoginAsync(string token, string methodLabel)
        {
            if (_isSigningIn)
                return;

            _isSigningIn = true;
            StopQrSession();

            Task OnReady(DiscordClient client, ReadyEventArgs e)
            {
                Tools.ResetPasswordVault();
                var vault = new PasswordVault();
                vault.Add(new PasswordCredential(Constants.TOKEN_IDENTIFIER, "Default", token));

                return Task.CompletedTask;
            }

            // Discord can reject a token (close code 4004) before LoginAsync even returns; the error handler then goes
            // back to this page, and navigating on afterwards left an empty main page without an account
            var failed = false;
            Task OnError(Exception ex)
            {
                failed = true;
                return App.LoginError(ex);
            }

            var mainPage = this.FindParent<MainPage>();

            try
            {
                token = token.Trim('"').Trim();

                if (string.IsNullOrWhiteSpace(token))
                    throw new ArgumentException("Your token cannot be empty! If you were logging in via the browser, try using your token.");

                try { VoiceDiagnostics.Log($"Вход: способ={methodLabel}"); } catch { }
                mainPage?.ShowConnectingOverlay();
                await DiscordManager.LoginAsync(token, OnReady, OnError, false);

                if (!failed && DiscordManager.Discord != null)
                    Frame.Navigate(typeof(DiscordPage));
                else
                    _isSigningIn = false;
            }
            catch (Exception ex)
            {
                await UIUtilities.ShowErrorDialogAsync("Failed to login!", ex.Message);
                mainPage?.HideConnectingOverlay();
                _isSigningIn = false;
            }
        }

        private void Page_Loaded(object sender, RoutedEventArgs e)
        {
            ApplySystemBarInsets();
            if (!_boundsSubscribed && ApiInformation.IsTypePresent("Windows.UI.ViewManagement.StatusBar"))
            {
                try
                {
                    ApplicationView.GetForCurrentView().VisibleBoundsChanged += OnVisibleBoundsChanged;
                    _boundsSubscribed = true;
                }
                catch (Exception) { }
            }

            var mainPage = this.FindParent<MainPage>();
            mainPage?.HideConnectingOverlay();
            RefreshSavedAccountsButton();

            if (_activeTab == "qr" && _remoteAuth == null && !_isSigningIn)
                _ = StartQrSessionAsync();
        }

        private void Page_Unloaded(object sender, RoutedEventArgs e)
        {
            if (_boundsSubscribed)
            {
                try { ApplicationView.GetForCurrentView().VisibleBoundsChanged -= OnVisibleBoundsChanged; }
                catch (Exception) { }
                _boundsSubscribed = false;
            }
            StopQrSession();
        }

        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            base.OnNavigatedFrom(e);
            StopQrSession();
        }
    }
}
