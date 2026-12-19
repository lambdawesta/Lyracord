using System;
using Unicord.Universal.Extensions;
using Unicord.Universal.Services;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;

namespace Unicord.Universal.Pages
{
    /// <summary>
    /// Metro settings list opened from the hub's "settings" button: each item opens that section of the regular
    /// settings (or the Metro profile editor), instead of always landing on the account page.
    /// </summary>
    public sealed partial class SettingsHubPage : Page
    {
        public SettingsHubPage()
        {
            InitializeComponent();

            Add(Loc.T("Settings_Profile"), Loc.T("Settings_Profile_Desc"), () => OpenPage(typeof(ProfileEditPage)));
            Add(Loc.T("Settings_Account"), Loc.T("Settings_Account_Desc"), () => Open(SettingsPageType.Accounts));
            var accounts = Add(Loc.T("Settings_SwitchAccounts"), AccountsText(), null);
            _accountsDesc = (TextBlock)accounts.Children[1];
            accounts.Tapped += async (s, e) =>
            {
                await Dialogs.AccountSwitcherDialog.ShowAsync();
                _accountsDesc.Text = AccountsText();
            };
            Add(Loc.T("Settings_Messages"), Loc.T("Settings_Messages_Desc"), () => Open(SettingsPageType.Messaging));
            Add(Loc.T("Settings_Notifications"), Loc.T("Settings_Notifications_Desc"), () => Open(SettingsPageType.Notifications));
            Add(Loc.T("Settings_Appearance"), Loc.T("Settings_Appearance_Desc"), () => Open(SettingsPageType.Themes));
            Add(Loc.T("Settings_Media"), Loc.T("Settings_Media_Desc"), () => Open(SettingsPageType.Media));
            Add(Loc.T("Settings_Voice"), Loc.T("Settings_Voice_Desc"), () => Open(SettingsPageType.Voice));
            Add(Loc.T("Settings_Security"), Loc.T("Settings_Security_Desc"), () => Open(SettingsPageType.Security));
            Add(Loc.T("Settings_About"), Loc.T("Settings_About_Desc"), () => OpenPage(typeof(AboutHubPage)));
            var animations = Add(Loc.T("Settings_Animations"), AnimationsText(), null);
            var animationsDesc = (TextBlock)animations.Children[1];
            animations.Tapped += (s, e) =>
            {
                // Windows Phone turnstile and feather on page changes (MetroTransitions)
                var on = !App.LocalSettings.Read(MetroTransitions.SettingKey, true);
                App.LocalSettings.Save(MetroTransitions.SettingKey, on);
                animationsDesc.Text = AnimationsText();
            };
            var liteMode = Add(Loc.T("Settings_LiteMode"), LiteModeText(), null);
            liteMode.Tapped += (s, e) =>
            {
                LiteModeService.IsEnabled = !LiteModeService.IsEnabled;
                ((TextBlock)liteMode.Children[1]).Text = LiteModeText();
                animationsDesc.Text = AnimationsText();
            };
            var rpc = Add(Loc.T("Settings_RichPresence"), RichPresenceText(), null);
            rpc.Tapped += (s, e) =>
            {
                RichPresenceService.IsEnabled = !RichPresenceService.IsEnabled;
                ((TextBlock)rpc.Children[1]).Text = RichPresenceText();
                _ = RichPresenceService.ApplyAsync();
            };
            var language = Add(Loc.T("Settings_Language"), LanguageText(), null);
            language.Tapped += (s, e) => ShowLanguageFlyout(language);
            var cache = Add(Loc.T("Settings_Cache"), Loc.T("Settings_CacheLoading"), null);
            _cacheDesc = (TextBlock)cache.Children[1];
            cache.Tapped += async (s, e) =>
            {
                try
                {
                    await Dialogs.CacheManagerDialog.ShowAsync();
                    RefreshCacheStats();
                }
                catch (Exception ex)
                {
                    VoiceDiagnostics.Log("Очистка кэша", ex);
                }
            };
            var reportItem = Add(Loc.T("Settings_Report"), Loc.T("Settings_Report_Desc"), null);
            reportItem.Tapped += (s, e) => ShowReportFlyout(reportItem);
            var build = Add(Loc.T("Settings_Build"), BuildText(), null);
            build.Tapped += async (s, e) =>
            {
                await AskBuildNumberAsync();
                ((TextBlock)build.Children[1]).Text = BuildText();
            };
            var guildCache = Add(Loc.T("Settings_GuildCache"), GuildCacheText(), null);
            guildCache.Tapped += (s, e) =>
            {
                DiscordManager.GuildCacheEnabled = !DiscordManager.GuildCacheEnabled;
                ((TextBlock)guildCache.Children[1]).Text = GuildCacheText();
            };
            var repo = Add(Loc.T("Settings_GitHubRepo"), GitHubRepoText(), null);
            repo.Tapped += async (s, e) =>
            {
                await AskGitHubRepoAsync();
                ((TextBlock)repo.Children[1]).Text = GitHubRepoText();
            };
        }

        private readonly TextBlock _cacheDesc;
        private readonly TextBlock _accountsDesc;

        private async void RefreshCacheStats()
        {
            try
            {
                var summary = await CacheManagerService.GetSummaryAsync();
                var mb = summary.TotalBytes / (1024.0 * 1024.0);
                _cacheDesc.Text = Loc.F("Settings_CacheManageStats", summary.TotalFiles, mb.ToString("0.0"));
            }
            catch (Exception)
            {
            }
        }

        private static string AccountsText()
            => Loc.F("Settings_SwitchAccountsDesc", AccountManager.GetSavedAccounts().Count);

        private static string LiteModeText()
            => LiteModeService.IsEnabled ? Loc.T("Settings_LiteModeOn") : Loc.T("Settings_LiteModeOff");

        private static string GuildCacheText()
            => DiscordManager.GuildCacheEnabled ? Loc.T("Settings_GuildCacheOn") : Loc.T("Settings_GuildCacheOff");

        private static string BuildText()
        {
            var saved = App.LocalSettings.Read(DiscordManager.ClientBuildSetting, 0);
            return saved > 0
                ? Loc.F("Settings_BuildCustom", saved)
                : Loc.F("Settings_BuildBuiltIn", DSharpPlus.DiscordClient.DefaultClientBuildNumber);
        }

        /// <summary>
        /// The official client build number Lyracord presents itself as. When Discord hides something new again, the
        /// current number (web client: settings, bottom of the left menu, "Stable NNNNNN") can be entered here.
        /// </summary>
        private static async System.Threading.Tasks.Task AskBuildNumberAsync()
        {
            var box = new TextBox
            {
                PlaceholderText = DSharpPlus.DiscordClient.DefaultClientBuildNumber.ToString(),
                InputScope = new Windows.UI.Xaml.Input.InputScope { Names = { new Windows.UI.Xaml.Input.InputScopeName(Windows.UI.Xaml.Input.InputScopeNameValue.Number) } }
            };
            var saved = App.LocalSettings.Read(DiscordManager.ClientBuildSetting, 0);
            if (saved > 0)
                box.Text = saved.ToString();
            var panel = new StackPanel();
            panel.Children.Add(new TextBlock
            {
                Text = Loc.T("Settings_BuildHelp"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 12)
            });
            panel.Children.Add(box);
            var dialog = new ContentDialog
            {
                Title = Loc.T("Settings_Build"),
                Content = panel,
                PrimaryButtonText = Loc.T("Common_Save"),
                SecondaryButtonText = Loc.T("Common_Cancel")
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
                return;
            var text = box.Text?.Trim();
            if (string.IsNullOrEmpty(text))
                App.LocalSettings.Save(DiscordManager.ClientBuildSetting, 0);
            else if (int.TryParse(text, out var number) && number > 100000 && number < 10000000)
                App.LocalSettings.Save(DiscordManager.ClientBuildSetting, number);
        }

        private static string GitHubRepoText()
        {
            var repo = GitHubUpdateService.Repository;
            if (GitHubUpdateService.IsUpdateAvailable && GitHubUpdateService.LatestRelease != null)
                return $"github.com/{repo} · {Loc.F("Hub_UpdateAvailable", GitHubUpdateService.LatestRelease.DisplayVersion)}";
            return $"github.com/{repo} ({Loc.T("Settings_GitHubRepoDesc")})";
        }

        private static async System.Threading.Tasks.Task AskGitHubRepoAsync()
        {
            var box = new TextBox
            {
                PlaceholderText = GitHubUpdateService.DefaultRepository,
                Text = GitHubUpdateService.Repository
            };
            var panel = new StackPanel();
            panel.Children.Add(new TextBlock
            {
                Text = Loc.T("Settings_GitHubRepoHelp"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 12)
            });
            panel.Children.Add(box);
            var dialog = new ContentDialog
            {
                Title = Loc.T("Settings_GitHubRepo"),
                Content = panel,
                PrimaryButtonText = Loc.T("Common_Save"),
                SecondaryButtonText = Loc.T("Common_Cancel")
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
                return;
            GitHubUpdateService.Repository = box.Text;
            _ = GitHubUpdateService.CheckForUpdatesAsync(forceRefresh: true);
        }

        private static string LanguageText()
            => AppLanguageService.DisplayName(AppLanguageService.CurrentOverride);

        private static string RichPresenceText()
            => RichPresenceService.IsEnabled ? Loc.T("Settings_RichPresenceOn") : Loc.T("Settings_RichPresenceOff");

        private void ShowLanguageFlyout(FrameworkElement anchor)
        {
            var flyout = new MenuFlyout();
            var current = AppLanguageService.CurrentOverride;

            void AddOption(string code, string label)
            {
                var selected = string.Equals(current, code, StringComparison.OrdinalIgnoreCase);
                var item = new MenuFlyoutItem { Text = selected ? "● " + label : label };
                item.Click += async (s, e) =>
                {
                    if (selected)
                        return;
                    AppLanguageService.SetLanguage(code);
                    await System.Threading.Tasks.Task.Delay(50);
                    var frame = Window.Current.Content.FindChild<DiscordPage>()?.MainFrame;
                    if (frame != null)
                    {
                        // Flush cached pages (HubPage, ServersHubPage) so they rebuild in the new language on Back.
                        var cacheSize = frame.CacheSize;
                        frame.CacheSize = 0;
                        frame.CacheSize = cacheSize;
                        frame.Navigate(typeof(SettingsHubPage));
                        if (frame.BackStack.Count > 0)
                            frame.BackStack.RemoveAt(frame.BackStack.Count - 1);
                    }
                };
                flyout.Items.Add(item);
            }

            AddOption(string.Empty, Loc.T("Settings_LanguageSystem"));
            foreach (var (code, name) in AppLanguageService.Supported)
                AddOption(code, name);

            flyout.ShowAt(anchor);
        }

        private static string AnimationsText()
            => !LiteModeService.IsEnabled && App.LocalSettings.Read(MetroTransitions.SettingKey, true)
                ? Loc.T("Settings_AnimationsOn")
                : Loc.T("Settings_AnimationsOff");

        /// <summary>
        /// Research for the guild cache: a separate short gateway session that identifies with this session's guild
        /// versions (CLIENT_STATE_V2) and reports what Discord sends back. The main session is not touched.
        /// </summary>
        private async void RunGuildCacheProbe()
        {
            var discord = DiscordManager.Discord;
            if (discord == null)
                return;

            var status = new TextBlock { Text = Loc.T("Settings_CacheProbe_Running"), TextWrapping = TextWrapping.Wrap };
            var dialog = new ContentDialog
            {
                Title = Loc.T("Settings_CacheProbe"),
                Content = new ScrollViewer { Content = status, MaxHeight = 420 },
                CloseButtonText = Loc.T("Common_Close"),
            };
            _ = dialog.ShowAsync();

            string result;
            try
            {
                result = await discord.ProbeClientStateV2Async(TimeSpan.FromSeconds(40));
            }
            catch (Exception ex)
            {
                result = "ошибка: " + ex.GetType().Name + ": " + ex.Message;
            }

            VoiceDiagnostics.Log("Проба кэша серверов:\n" + result);
            status.Text = result;
            status.IsTextSelectionEnabled = true;
            dialog.PrimaryButtonText = Loc.T("Settings_CacheProbe_Copy");
            dialog.PrimaryButtonClick += (s, e) =>
            {
                var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
                package.SetText(result);
                Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
                e.Cancel = true;
            };
        }

        private StackPanel Add(string title, string description, Action open)
        {
            var item = new StackPanel { Margin = new Thickness(0, 0, 0, 18), Background = new SolidColorBrush(Windows.UI.Colors.Transparent) };
            item.Children.Add(new TextBlock
            {
                Text = title,
                FontFamily = new FontFamily("Segoe UI"),
                FontWeight = FontWeights.SemiLight,
                FontSize = 30,
                Foreground = Brush(0xFFFFFF, 0x000000)
            });
            item.Children.Add(new TextBlock
            {
                Text = description,
                FontSize = 14,
                TextWrapping = TextWrapping.Wrap,
                Foreground = Brush(0x9A9A9A, 0x6B6B6B)
            });

            item.RenderTransformOrigin = new Windows.Foundation.Point(0, 0.5);
            item.RenderTransform = new ScaleTransform();
            void Tilt(double scale) { var t = (ScaleTransform)item.RenderTransform; t.ScaleX = t.ScaleY = scale; }
            item.PointerPressed += (s, e) => Tilt(0.98);
            item.PointerReleased += (s, e) => Tilt(1);
            item.PointerExited += (s, e) => Tilt(1);
            item.PointerCanceled += (s, e) => Tilt(1);
            if (open != null)
                item.Tapped += (s, e) => open();

            Items.Children.Add(item);
            return item;
        }

        private Brush Brush(int dark, int light)
            => new SolidColorBrush(MetroColors.C(MetroUi.IsLight(this) ? light : dark));

        private static async void Open(SettingsPageType page)
        {
            try
            {
                await SettingsService.GetForCurrentView().OpenAsync(page);
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Настройки", ex);
            }
        }

        private void ShowReportFlyout(FrameworkElement anchor)
        {
            var flyout = new MenuFlyout();

            var saveTxt = new MenuFlyoutItem { Text = Loc.T("Settings_ReportSaveTxt") };
            saveTxt.Click += async (s, e) => await SaveReportTxtAsync();
            flyout.Items.Add(saveTxt);

            var copyClip = new MenuFlyoutItem { Text = Loc.T("Settings_ReportCopyClipboard") };
            copyClip.Click += async (s, e) => await CopyReportToClipboardAsync();
            flyout.Items.Add(copyClip);

            flyout.ShowAt(anchor);
        }

        private static async System.Threading.Tasks.Task SaveReportTxtAsync()
        {
            try
            {
                var (file, _) = await VoiceDiagnostics.SaveReportTxtAsync();
                if (file == null)
                    return;
                var message = Loc.F("Settings_ReportSaved", file.Name, string.IsNullOrEmpty(file.Path) ? file.Name : file.Path);
                await new Windows.UI.Popups.MessageDialog(message, Loc.T("Settings_ReportCopiedTitle")).ShowAsync();
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Отчёт (.txt)", ex);
            }
        }

        private static async System.Threading.Tasks.Task CopyReportToClipboardAsync()
        {
            try
            {
                var report = await VoiceDiagnostics.BuildReportAsync();
                var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
                package.SetText(report);
                Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
                await new Windows.UI.Popups.MessageDialog(Loc.T("Settings_ReportCopied"), Loc.T("Settings_ReportCopiedTitle")).ShowAsync();
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Отчёт (буфер)", ex);
            }
        }

        private static void OpenPage(Type page)
            => Window.Current.Content.FindChild<DiscordPage>()?.MainFrame.Navigate(page);

        protected override void OnNavigatedTo(Windows.UI.Xaml.Navigation.NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            MetroTransitions.PageIn(this, e.NavigationMode);
            MetroTransitions.FeatherAfterLayout(Items);
            RefreshCacheStats();
            if (_accountsDesc != null)
                _accountsDesc.Text = AccountsText();
        }
    }
}
