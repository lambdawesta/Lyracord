using Microsoft.Toolkit.Uwp.UI.Controls;
using System;
using System.Globalization;
using System.Web;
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

        private bool _templated;
        private BitmapImage _img;
        private bool _addedEvent;

        public ImageElement()
        {
            DefaultStyleKey = typeof(ImageElement);
            Unloaded += ImageElement_Unloaded;
        }

        private static void OnImageChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is ImageElement element)
            {
                if (!element._templated)
                {
                    element._templated = element.ApplyTemplate();
                }

                LoadImage(element);
            }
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

        private static void LoadImage(ImageElement element, int attempt = 0)
        {
            var image = element.GetTemplateChild("image") as ImageEx;
            if (image == null || element.ImageUri == null) return;

            var lite = Services.LiteModeService.IsEnabled;
            var maxDim = lite ? 240 : 480;
            double width = element.ImageWidth;
            double height = element.ImageHeight;
            var hasSize = width > 0 && height > 0;
            if (hasSize)
                Drawing.ScaleProportions(ref width, ref height, maxDim, maxDim);

            var targetUri = ProxyUri(element.ImageUri, hasSize ? width : 0, hasSize ? height : 0);

            element._img = new BitmapImage(targetUri);
            WatchLoad(element, element._img, targetUri, attempt);
            if (hasSize && (int)width > 0 && (int)height > 0)
            {
                element._img.DecodePixelWidth = (int)width;
                element._img.DecodePixelHeight = (int)height;
            }
            else if (lite)
            {
                element._img.DecodePixelWidth = 240;
                element._img.DecodePixelType = DecodePixelType.Logical;
            }

            //image.Width = width;
            //image.Height = height;

            if (lite || !App.RoamingSettings.Read(Constants.GIF_AUTOPLAY, true) || NetworkHelper.IsNetworkLimited)
            {
                element._img.AutoPlay = false;
                image.PointerEntered += element.Image_PointerEntered;
                image.PointerExited += element.Image_PointerExited;
            }
            else if (!element._addedEvent)
            {
                element._addedEvent = true;
                Window.Current.VisibilityChanged += element.Current_VisibilityChanged;
            }

            image.Source = element._img;
        }

        /// <summary>
        /// The address to ask Discord's media proxy for: scaled to the size it is shown at, and in a format the
        /// phone can decode. Windows 10 Mobile has no WebP decoder, so a .webp original is asked for as PNG
        /// (without that, every WebP picture stayed an empty box).
        /// </summary>
        internal static Uri ProxyUri(Uri uri, double width, double height)
        {
            if (uri == null)
                return null;
            try
            {
                var thumbUrl = new UriBuilder(uri);
                var query = HttpUtility.ParseQueryString(thumbUrl.Query);
                if (WebPHelpers.ShouldUseWebP)
                    query["format"] = "webp";
                else if (uri.AbsolutePath.EndsWith(".webp", StringComparison.OrdinalIgnoreCase)
                         || "webp".Equals(query["format"], StringComparison.OrdinalIgnoreCase))
                    query["format"] = "png";
                if ((int)width > 0 && (int)height > 0)
                {
                    query["width"] = ((int)width).ToString(CultureInfo.InvariantCulture);
                    query["height"] = ((int)height).ToString(CultureInfo.InvariantCulture);
                }
                thumbUrl.Query = query.ToString();
                return thumbUrl.Uri;
            }
            catch (Exception)
            {
                return uri;
            }
        }

        private static void WatchLoad(ImageElement element, BitmapImage img, Uri uri, int attempt)
        {
            var source = element.ImageUri;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            RoutedEventHandler opened = null;
            ExceptionRoutedEventHandler failed = null;
            opened = (s, e) =>
            {
                img.ImageOpened -= opened;
                img.ImageFailed -= failed;
                Services.PerfTimings.Media("картинки в чате", watch.Elapsed.TotalMilliseconds, true, uri.Host);
            };
            failed = (s, e) =>
            {
                img.ImageOpened -= opened;
                img.ImageFailed -= failed;
                Services.PerfTimings.Media("картинки в чате", watch.Elapsed.TotalMilliseconds, false, uri.Host);
                var delay = IsNetworkFailure(e.ErrorMessage) ? RetryDelay(attempt) : -1;
                Services.VoiceDiagnostics.MediaFailure(attempt == 0 ? "картинка" : $"картинка, попытка {attempt + 1}", uri,
                    e.ErrorMessage + (delay > 0 ? $", повтор через {delay / 1000} с" : ""));
                if (delay > 0)
                    RetryLater(element, img, source, attempt + 1, delay);
            };
            img.ImageOpened += opened;
            img.ImageFailed += failed;
        }

        private static async void RetryLater(ImageElement element, BitmapImage failed, Uri source, int attempt, int delayMs)
        {
            try
            {
                await System.Threading.Tasks.Task.Delay(delayMs);
                // only if this element still shows the same picture (not scrolled away or reused for another)
                if (element._img == failed && element.ImageUri == source)
                    LoadImage(element, attempt);
            }
            catch (Exception ex)
            {
                Services.VoiceDiagnostics.Log("Картинка: повтор загрузки", ex);
            }
        }

        protected override void OnApplyTemplate()
        {
            _templated = true;

            if (ImageUri != null)
            {
                LoadImage(this);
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

        private void ImageElement_Unloaded(object sender, RoutedEventArgs e)
        {
            _img = null;
            if (_addedEvent)
            {
                Window.Current.VisibilityChanged -= Current_VisibilityChanged;
            }
        }
    }
}
