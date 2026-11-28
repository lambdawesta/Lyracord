using System;
using System.Globalization;
using DSharpPlus.Entities;
using Microsoft.Web.WebView2.Core;
using Newtonsoft.Json.Linq;
using Unicord.Universal.Services;
using Windows.ApplicationModel;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

// The Content Dialog item template is documented at https://go.microsoft.com/fwlink/?LinkId=234238

namespace Unicord.Universal.Dialogs
{
    public sealed partial class CaptchaRequestDialog : ContentDialog
    {
        private readonly DiscordCaptchaRequest captchaRequest;
        private WebView _legacyWebView;
        private TextBlock _legacyStatus;
        private ProgressRing _legacyRing;
        private System.Diagnostics.Stopwatch _legacyClock;

        public DiscordCaptchaResponse CaptchaResponse;

        public CaptchaRequestDialog(DiscordCaptchaRequest captchaRequest)
        {
            this.InitializeComponent();
            Utilities.UIUtilities.KeepClearOfSystemBars(this);
            if (!SystemPlatform.Desktop)
                FullSizeDesired = true;

            this.captchaRequest = captchaRequest;
            this.CaptchaResponse = new DiscordCaptchaResponse();
        }

        private string Theme
            => Application.Current.RequestedTheme == ApplicationTheme.Dark ? "dark" : "light";

        private async void ContentDialog_Loaded(object sender, RoutedEventArgs e)
        {
            // Windows 10 Mobile has no WebView2 at all: go straight to the built-in EdgeHTML WebView
            if (SystemPlatform.Desktop)
            {
                try
                {
                    var captchaWebView = new KWebView2.WebView2
                    {
                        Width = 500,
                        Height = 550,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    Content = captchaWebView;
                    await captchaWebView.EnsureCoreWebView2Async(); // ensure the CoreWebView2 is created
                    var coreWebView = captchaWebView.CoreWebView2;
                    if (coreWebView != null)
                    {
                        coreWebView.SetVirtualHostNameToFolderMapping(
                            "appx", Package.Current.InstalledLocation.Path,
                            CoreWebView2HostResourceAccessKind.Allow);

                        coreWebView.WebMessageReceived += OnMessageRecieved;

                        var url = $"https://appx/Assets/Captcha/hCaptcha.html?siteKey={Uri.EscapeDataString(captchaRequest.SiteKey ?? string.Empty)}&theme={Theme}";
                        if (!string.IsNullOrEmpty(captchaRequest.RequestData))
                            url += $"&rqdata={Uri.EscapeDataString(captchaRequest.RequestData)}";
                        captchaWebView.Source = new Uri(url);
                        return;
                    }
                }
                catch (Exception ex)
                {
                    // was an unhandled error in an async void handler, which closes the app
                    try { VoiceDiagnostics.Log("Капча: WebView2 недоступен, пробую встроенный WebView", ex); } catch (Exception) { }
                }
            }

            ShowLegacyWebView();
        }

        /// <summary>
        /// hCaptcha in the classic EdgeHTML WebView (the only browser engine on Windows 10 Mobile). The page is a
        /// local ms-appx-web page, so window.external.notify reaches ScriptNotify without manifest URI rules.
        /// </summary>
        private void ShowLegacyWebView()
        {
            try
            {
                _legacyClock = System.Diagnostics.Stopwatch.StartNew();

                // the hint sits above the browser: below it, it ended up under the navigation bar on a Lumia 950
                var bounds = Window.Current.Bounds;
                double availWidth = bounds.Width;
                double availHeight = bounds.Height;
                try
                {
                    var visible = Windows.UI.ViewManagement.ApplicationView.GetForCurrentView().VisibleBounds;
                    if (visible.Width > 0 && visible.Height > 0)
                    {
                        availWidth = visible.Width;
                        availHeight = visible.Height;
                    }
                }
                catch (Exception) { }
                var width = Math.Max(280, Math.Min(500, availWidth - 36));
                var height = Math.Max(300, Math.Min(560, availHeight - 210));

                _legacyWebView = new WebView
                {
                    Width = width,
                    Height = height,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    DefaultBackgroundColor = Theme == "dark" ? Windows.UI.Colors.Black : Windows.UI.Colors.White
                };
                _legacyWebView.ScriptNotify += LegacyWebView_ScriptNotify;
                _legacyWebView.NavigationCompleted += (s, args) =>
                {
                    if (args.IsSuccess)
                        LogLegacy("страница открыта");
                    else
                        FailLegacy("navigation: " + args.WebErrorStatus);
                };

                _legacyStatus = new TextBlock
                {
                    Text = Loc.T("Captcha_Hint"),
                    TextWrapping = TextWrapping.Wrap,
                    Opacity = 0.7,
                    Margin = new Thickness(0, 0, 0, 8)
                };

                // spinner over the browser until the widget is on screen (the page is black while api.js loads)
                _legacyRing = new ProgressRing
                {
                    IsActive = true,
                    Width = 40,
                    Height = 40,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    IsHitTestVisible = false
                };

                var browser = new Grid { HorizontalAlignment = HorizontalAlignment.Center };
                browser.Children.Add(_legacyWebView);
                browser.Children.Add(_legacyRing);

                var panel = new StackPanel();
                panel.Children.Add(_legacyStatus);
                panel.Children.Add(browser);

                Content = panel;
                Title = Loc.T("Captcha_Title");
                PrimaryButtonText = string.Empty;
                IsPrimaryButtonEnabled = false;
                CloseButtonText = Loc.T("Common_Cancel");
                if (!SystemPlatform.Desktop)
                    FullSizeDesired = true;

                var activeLang = AppLanguageService.ActiveLanguageCode;
                var hl = !string.IsNullOrEmpty(activeLang) && activeLang.Length >= 2
                    ? activeLang.Substring(0, 2)
                    : CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
                var url = "ms-appx-web:///Assets/Captcha/hCaptchaLegacy.html"
                    + "?siteKey=" + Uri.EscapeDataString(captchaRequest.SiteKey ?? string.Empty)
                    + "&theme=" + Theme
                    + "&hl=" + Uri.EscapeDataString(hl);
                if (!string.IsNullOrEmpty(captchaRequest.RequestData))
                    url += "&rqdata=" + Uri.EscapeDataString(captchaRequest.RequestData);

                LogLegacy($"встроенный WebView, сервис {captchaRequest.Service ?? "hcaptcha"}, rqdata {(string.IsNullOrEmpty(captchaRequest.RequestData) ? "нет" : "есть")}");
                _legacyWebView.Navigate(new Uri(url));
            }
            catch (Exception ex)
            {
                try { VoiceDiagnostics.Log("Капча: встроенный WebView не создался", ex); } catch (Exception) { }
                ShowUnsupported();
            }
        }

        private void LegacyWebView_ScriptNotify(object sender, NotifyEventArgs e)
        {
            JObject message;
            try { message = JObject.Parse(e.Value); }
            catch (Exception) { return; }

            var op = (string)message["op"];
            switch (op)
            {
                case "captcha_complete":
                    var token = (string)message["token"];
                    if (string.IsNullOrWhiteSpace(token))
                        return;
                    // the solution itself is never logged
                    LogLegacy($"решена (длина ответа {token.Length})");
                    CaptchaResponse = new DiscordCaptchaResponse(token);
                    Hide();
                    break;
                case "ready":
                    StopRing();
                    LogLegacy("виджет показан");
                    break;
                case "closed":
                    LogLegacy("окно задания закрыто");
                    if (_legacyStatus != null)
                        _legacyStatus.Text = Loc.T("Captcha_Reopen");
                    break;
                case "error":
                    FailLegacy((string)message["message"]);
                    break;
                case "log":
                    LogLegacy((string)message["message"]);
                    break;
            }
        }

        /// <summary>Log line with the time since the dialog opened, to see where the wait goes.</summary>
        private void LogLegacy(string text)
        {
            try
            {
                var ms = _legacyClock?.ElapsedMilliseconds ?? 0;
                VoiceDiagnostics.Log($"Капча (+{ms} мс): {text}");
            }
            catch (Exception) { }
        }

        private void StopRing()
        {
            if (_legacyRing == null)
                return;
            _legacyRing.IsActive = false;
            _legacyRing.Visibility = Visibility.Collapsed;
        }

        private void FailLegacy(string reason)
        {
            StopRing();
            LogLegacy("не загрузилась: " + reason);
            if (_legacyStatus != null)
                _legacyStatus.Text = Loc.F("Captcha_LoadFailed", reason);
        }

        /// <summary>Captcha cannot be shown here: explain it instead of an empty dialog.</summary>
        internal void ShowUnsupported()
        {
            Content = new TextBlock
            {
                Text = Loc.T("Captcha_Unsupported"),
                TextWrapping = TextWrapping.Wrap
            };
            IsPrimaryButtonEnabled = false;
            CloseButtonText = Loc.T("Common_Close");
        }

        private async void OnMessageRecieved(CoreWebView2 sender, CoreWebView2WebMessageReceivedEventArgs args)
        {
            var jObject = JObject.Parse(args.WebMessageAsJson);
            await Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            {
                var op = jObject["op"].ToObject<string>();
                switch (op)
                {
                    case "captcha_complete":
                        CaptchaResponse = new DiscordCaptchaResponse(jObject["token"].ToObject<string>());
                        IsPrimaryButtonEnabled = true;
                        break;
                };
            });
        }
    }
}
