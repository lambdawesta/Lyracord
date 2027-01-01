using Microsoft.Toolkit.Uwp.UI.Controls;
using System;
using System.Globalization;
using System.Threading;
using Unicord.Universal.Models.Messages;
using Unicord.Universal.Utilities;
using WamWooWam.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media.Imaging;

namespace Unicord.Universal.Controls
{
    public sealed class ImageElement : Control
    {
        public int ImageWidth
        {
            get => (int)GetValue(ImageWidthProperty);
            set => SetValue(ImageWidthProperty, value);
        }

        public static readonly DependencyProperty ImageWidthProperty =
            DependencyProperty.Register("ImageWidth", typeof(int), typeof(ImageElement), new PropertyMetadata(0));

        public int ImageHeight
        {
            get => (int)GetValue(ImageHeightProperty);
            set => SetValue(ImageHeightProperty, value);
        }

        public static readonly DependencyProperty ImageHeightProperty =
            DependencyProperty.Register("ImageHeight", typeof(int), typeof(ImageElement), new PropertyMetadata(0));

        public Uri ImageUri
        {
            get => (Uri)GetValue(ImageUriProperty);
            set => SetValue(ImageUriProperty, value);
        }

        public static readonly DependencyProperty ImageUriProperty =
            DependencyProperty.Register("ImageUri", typeof(Uri), typeof(ImageElement), new PropertyMetadata(null, OnImageChanged));

        public bool IsSpoiler
        {
            get => (bool)GetValue(IsSpoilerProperty);
            set => SetValue(IsSpoilerProperty, value);
        }

        public static readonly DependencyProperty IsSpoilerProperty =
            DependencyProperty.Register("IsSpoiler", typeof(bool), typeof(ImageElement), new PropertyMetadata(false));

        private ImageEx _image;
        private Button _retry;
        private BitmapImage _img;
        private CancellationTokenSource _request;
        private bool _visible;
        private bool _listenToWindow;
        private System.Diagnostics.Stopwatch _watch;

        public ImageElement()
        {
            DefaultStyleKey = typeof(ImageElement);
            Loaded += (s, e) => { _visible = true; LoadImage(); };
            Unloaded += (s, e) => { _visible = false; ResetImage(); };
        }

        private static void OnImageChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is ImageElement element)
            {
                element.ResetImage();
                element.LoadImage();
            }
        }

        protected override void OnApplyTemplate()
        {
            ResetImage();
            if (_retry != null)
                _retry.Click -= Retry_Click;
            base.OnApplyTemplate();
            _image = GetTemplateChild("image") as ImageEx;
            _retry = GetTemplateChild("retry") as Button;
            if (_retry != null)
            {
                _retry.Content = Services.Loc.T("Media_RetryImage");
                _retry.Click += Retry_Click;
            }
            LoadImage();
        }

        private void Retry_Click(object sender, RoutedEventArgs e)
        {
            ResetImage();
            LoadImage();
        }

        private void ResetImage()
        {
            _request?.Cancel();
            _request = null;
            DetachBitmap();
            _img = null;
            if (_image != null)
            {
                _image.PointerEntered -= Image_PointerEntered;
                _image.PointerExited -= Image_PointerExited;
                _image.Source = null;
            }
            if (_listenToWindow)
            {
                Window.Current.VisibilityChanged -= Current_VisibilityChanged;
                _listenToWindow = false;
            }
            if (_retry != null)
                _retry.Visibility = Visibility.Collapsed;
        }

        private void DetachBitmap()
        {
            if (_img == null)
                return;
            _img.ImageOpened -= Image_Opened;
            _img.ImageFailed -= Image_Failed;
        }

        /// <summary>Pauses before each new try of a picture that failed on the network: 2 s, 6 s, 15 s.</summary>
        private static readonly int[] RetryDelaysMs = { 2000, 6000, 15000 };

        /// <summary>
        /// A failure worth another try: the connection broke or the name did not resolve (the phone's network drops
        /// for a while, 0x80072EE7 at many starts). A picture the phone cannot decode is not tried again.
        /// </summary>
        internal static bool IsNetworkFailure(string message)
            => !string.IsNullOrEmpty(message)
               && (message.IndexOf("NETWORK", StringComparison.OrdinalIgnoreCase) >= 0
                   || message.IndexOf("0x80072", StringComparison.OrdinalIgnoreCase) >= 0
                   || message.IndexOf("timeout", StringComparison.OrdinalIgnoreCase) >= 0
                   || message.IndexOf("connection", StringComparison.OrdinalIgnoreCase) >= 0);

        internal static int RetryDelay(int attempt)
            => attempt < RetryDelaysMs.Length ? RetryDelaysMs[attempt] : -1;

        private void LoadImage()
        {
            if (!_visible || _image == null || _img != null || ImageUri == null || !ImageUri.IsAbsoluteUri)
                return;

            try
            {
                var lite = Services.LiteModeService.IsEnabled;
                var maxDim = lite ? 240 : 480;
                double width = ImageWidth, height = ImageHeight;
                var hasSize = width > 0 && height > 0;
                if (hasSize)
                    Drawing.ScaleProportions(ref width, ref height, maxDim, maxDim);

                var target = ProxyUri(ImageUri, hasSize ? width : 0, hasSize ? height : 0);
                if (Services.ImageDiskCache.PreferAlternate(target))
                    target = AlternateUri(ImageUri, target, DataContext as AttachmentViewModel) ?? target;
                bool autoplay = !lite && App.RoamingSettings.Read(Constants.GIF_AUTOPLAY, true) && !NetworkHelper.IsNetworkLimited;
                _img = new BitmapImage
                {
                    DecodePixelWidth = hasSize ? Math.Max(1, (int)width) : maxDim,
                    DecodePixelHeight = hasSize ? Math.Max(1, (int)height) : 0,
                    AutoPlay = autoplay
                };

                if (!autoplay)
                {
                    _image.PointerEntered += Image_PointerEntered;
                    _image.PointerExited += Image_PointerExited;
                }
                else
                {
                    Window.Current.VisibilityChanged += Current_VisibilityChanged;
                    _listenToWindow = true;
                }

                _watch = System.Diagnostics.Stopwatch.StartNew();
                _img.ImageOpened += Image_Opened;
                _img.ImageFailed += Image_Failed;
                _image.Source = _img;
                _img.UriSource = target;
            }
            catch (Exception ex)
            {
                DetachBitmap();
                Services.VoiceDiagnostics.MediaFailure("картинка", ImageUri, $"XAML 0x{ex.HResult:X8}");
                ShowRetry();
            }
        }

        private void ShowRetry()
        {
            if (_retry != null)
                _retry.Visibility = Visibility.Visible;
        }

        private void Image_Opened(object sender, RoutedEventArgs e)
        {
            if (sender != _img)
                return;
            DetachBitmap();
            Services.PerfTimings.Media("картинки в чате", _watch.Elapsed.TotalMilliseconds, true, ImageUri.Host);
        }

        private async void Image_Failed(object sender, ExceptionRoutedEventArgs e)
        {
            if (sender != _img)
                return;
            DetachBitmap();
            var failed = _img;
            var target = failed.UriSource ?? ImageUri;
            Services.PerfTimings.Media("картинки в чате", _watch.Elapsed.TotalMilliseconds, false, target.Host);
            if (!CanRetry(target))
            {
                Services.VoiceDiagnostics.MediaFailure("картинка", target, "ошибка XAML");
                ShowRetry();
                return;
            }

            using (var request = new CancellationTokenSource())
            {
                _request = request;
                try
                {
                    var recovered = new BitmapImage
                    {
                        DecodePixelWidth = failed.DecodePixelWidth,
                        DecodePixelHeight = failed.DecodePixelHeight,
                        AutoPlay = failed.AutoPlay
                    };
                    var alternate = AlternateUri(ImageUri, target, DataContext as AttachmentViewModel);
                    var ok = await Services.ImageDiskCache.TryLoadPreviewAsync(recovered, target, alternate, request.Token);
                    if (_img != failed || request.IsCancellationRequested)
                        return;
                    if (ok)
                    {
                        _img = recovered;
                        _image.Source = recovered;
                        if (!Window.Current.Visible && _listenToWindow)
                            recovered.Stop();
                    }
                    else
                        ShowRetry();
                }
                catch (Exception ex)
                {
                    if (request.IsCancellationRequested)
                        return;
                    Services.VoiceDiagnostics.MediaFailure("картинка", target, $"повтор 0x{ex.HResult:X8}");
                    ShowRetry();
                }
                finally
                {
                    if (_request == request)
                        _request = null;
                }
            }
        }

        internal static bool CanRetry(Uri uri)
            => uri != null && uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort
                && uri.UserInfo.Length == 0 && IsDiscordImageHost(uri.Host);

        private static bool IsDiscordImageHost(string host)
            => host == "cdn.discordapp.com" || host == "media.discordapp.net"
                || host.EndsWith(".discordapp.net", StringComparison.OrdinalIgnoreCase);

        // Only use a matching Discord attachment as the original. Never contact an
        // external website from a link preview or forward a proxy's signature to it.
        internal static Uri AlternateUri(Uri source, Uri target, AttachmentViewModel attachment)
        {
            if (!CanRetry(source))
                return null;
            if (!WebPHelpers.HasWebPSupport() &&
                (source.AbsolutePath.EndsWith(".webp", StringComparison.OrdinalIgnoreCase) ||
                 source.AbsolutePath.EndsWith(".avif", StringComparison.OrdinalIgnoreCase)))
                return null;

            if (attachment != null && Uri.TryCreate(attachment.Url, UriKind.Absolute, out var original)
                && original.Scheme == Uri.UriSchemeHttps && original.Host == "cdn.discordapp.com"
                && original.IsDefaultPort && original.UserInfo.Length == 0
                && original.AbsolutePath == source.AbsolutePath
                && (original.AbsolutePath.StartsWith("/attachments/", StringComparison.Ordinal)
                    || original.AbsolutePath.StartsWith("/ephemeral-attachments/", StringComparison.Ordinal))
                && original != target)
                return original;

            // Some embeds have only the proxy URL. Drop the resize options we added.
            return source != target ? source : null;
        }

        /// <summary>
        /// The address to ask Discord's media proxy for: scaled to the size it is shown at, and in a format the
        /// phone can decode. Windows 10 Mobile has no WebP decoder, so a .webp original is asked for as PNG
        /// (without that, every WebP picture stayed an empty box).
        /// </summary>
        internal static Uri ProxyUri(Uri uri, double width, double height)
        {
            if (!CanRetry(uri))
                return uri;
            try
            {
                // Keep every signed field byte-for-byte, including duplicate parameters
                // and escaped characters. Only replace our own image transform options.
                var resize = (int)width > 0 && (int)height > 0;
                var webp = WebPHelpers.ShouldUseWebP;
                var png = uri.AbsolutePath.EndsWith(".webp", StringComparison.OrdinalIgnoreCase)
                       || uri.AbsolutePath.EndsWith(".avif", StringComparison.OrdinalIgnoreCase);
                var fields = new System.Collections.Generic.List<string>();
                foreach (var field in uri.Query.TrimStart('?').Split('&'))
                {
                    if (field.Length == 0)
                        continue;
                    var pair = field.Split(new[] { '=' }, 2);
                    var key = pair[0];
                    if (resize && (key.Equals("width", StringComparison.OrdinalIgnoreCase)
                                || key.Equals("height", StringComparison.OrdinalIgnoreCase)))
                        continue;
                    if (key.Equals("format", StringComparison.OrdinalIgnoreCase) && pair.Length > 1 &&
                        (pair[1].Equals("webp", StringComparison.OrdinalIgnoreCase) || pair[1].Equals("avif", StringComparison.OrdinalIgnoreCase)))
                        png = true;
                    fields.Add(field);
                }
                if (webp || png)
                {
                    fields.RemoveAll(f => f.StartsWith("format=", StringComparison.OrdinalIgnoreCase));
                    fields.Add(webp ? "format=webp" : "format=png");
                }
                if (resize)
                {
                    fields.Add("width=" + ((int)width).ToString(CultureInfo.InvariantCulture));
                    fields.Add("height=" + ((int)height).ToString(CultureInfo.InvariantCulture));
                }
                return new UriBuilder(uri) { Query = string.Join("&", fields) }.Uri;
            }
            catch (Exception)
            {
                return uri;
            }
        }

        private void Image_PointerExited(object sender, PointerRoutedEventArgs e)
        {
            if (sender is ImageEx i && i.Source is BitmapImage image)
            {
                image.Stop();
            }
        }

        private void Image_PointerEntered(object sender, PointerRoutedEventArgs e)
        {
            if (sender is ImageEx i && i.Source is BitmapImage image)
            {
                image.Play();
            }
        }

        private void Current_VisibilityChanged(object sender, Windows.UI.Core.VisibilityChangedEventArgs e)
        {
            if (_img != null)
            {
                if (e.Visible)
                {
                    _img.Play();
                }
                else
                {
                    _img.Stop();
                }
            }
        }
    }
}
