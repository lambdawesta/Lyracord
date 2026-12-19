using System;
using System.Web;
using KWebView2;
using Unicord.Universal.Extensions;
using Unicord.Universal.Models.Messages;
using Windows.Foundation;
using Windows.Media.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;

namespace Unicord.Universal.Controls.Messages
{
    public sealed partial class VideoEmbedControl : UserControl
    {
        public EmbedVideoViewModel ViewModel
        {
            get { return (EmbedVideoViewModel)GetValue(ViewModelProperty); }
            set { SetValue(ViewModelProperty, value); }
        }

        public static readonly DependencyProperty ViewModelProperty =
            DependencyProperty.Register("ViewModel", typeof(EmbedVideoViewModel), typeof(VideoEmbedControl), new PropertyMetadata(null));

        public VideoEmbedControl()
        {
            this.InitializeComponent();
            this.Unloaded += OnUnloaded;
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            var mediaPlayerElement = this.FindChild<MediaPlayerElement>();
            if (mediaPlayerElement != null)
            {
                var mediaPlayer = mediaPlayerElement.MediaPlayer;
                var source = mediaPlayerElement.Source;

                if (mediaPlayer.PlaybackSession.CanPause)
                {
                    mediaPlayer.Pause();
                }

                mediaPlayerElement.Source = null;
                mediaPlayerElement.SetMediaPlayer(null);

                if (source is MediaSource mediaSource)
                {
                    mediaSource.Dispose();
                }
                mediaPlayer.Dispose();
            }

            var webView = this.FindChild<WebView2>();
            if (webView != null && webView.CoreWebView2 != null) 
            {
                webView.CoreWebView2.Stop();
                webView.CoreWebView2.IsMuted = true;
                _ = webView.CoreWebView2.TrySuspendAsync();
            }
        }

        private int _posterAttempt;

        private async void Poster_ImageExFailed(object sender, Microsoft.Toolkit.Uwp.UI.Controls.ImageExFailedEventArgs e)
        {
            var poster = ViewModel?.Thumbnail?.PosterSource;
            var message = e.ErrorException?.Message;
            var delay = ImageElement.IsNetworkFailure(message) ? ImageElement.RetryDelay(_posterAttempt) : -1;
            Services.VoiceDiagnostics.MediaFailure("обложка " + (ViewModel?.Type ?? "видео") + (_posterAttempt > 0 ? $", попытка {_posterAttempt + 1}" : ""),
                poster, message + (delay > 0 ? $", повтор через {delay / 1000} с" : ""));
            if (delay <= 0 || poster == null)
                return;
            _posterAttempt++;
            try
            {
                await System.Threading.Tasks.Task.Delay(delay);
                if (ViewModel?.Thumbnail?.PosterSource == poster || ViewModel?.Thumbnail?.PosterSource?.Equals(poster) == true)
                {
                    posterImage.Source = null;
                    posterImage.Source = poster;
                }
            }
            catch (Exception ex)
            {
                Services.VoiceDiagnostics.Log("Обложка: повтор загрузки", ex);
            }
        }

        // TODO: handle situations where we should be using MediaPlayerElement (including giphy)
        private void Canvas_Tapped(object sender, TappedRoutedEventArgs e)
        {
            var uri = ViewModel.Url;
            var provider = ViewModel.Provider;

            if (ViewModel.Type == "gifv" || ViewModel.Url.Host == "cdn.discordapp.com")
            {
                if (provider == "giphy")
                {
                    uri = new UriBuilder(uri) { Host = "i.giphy.com" }.Uri;
                }

                var mediaPlayerElement = new MediaPlayerElement()
                {
                    TransportControls = new CustomMediaTransportControls(),
                    AreTransportControlsEnabled = ViewModel.Type != "gifv",
                    Source = MediaSource.CreateFromUri(uri),
                    AutoPlay = true,
                };

                mediaPlayerElement.MediaPlayer.IsMuted = true;
                var played = uri;
                mediaPlayerElement.MediaPlayer.MediaFailed += (s, a) =>
                    Services.VoiceDiagnostics.MediaFailure(ViewModel?.Type ?? "видео", played,
                        $"{a.Error} 0x{a.ExtendedErrorCode?.HResult:X8} {a.ErrorMessage}");
                content.Children.Add(mediaPlayerElement);
            }
            else
            {
                if (provider == "youtube")
                {
                    var embedBuilder = new UriBuilder(uri);
                    var query = HttpUtility.ParseQueryString(embedBuilder.Query ?? "");
                    query.Add("autoplay", "1");
                    embedBuilder.Query = query.ToString();

                    uri = embedBuilder.Uri;
                }

                var browser = new UniversalWebView()
                {
                    Source = uri,
                    VerticalAlignment = VerticalAlignment.Stretch,
                    HorizontalAlignment = HorizontalAlignment.Stretch
                };

                content.Children.Add(browser);
            }

            posterContainer.Opacity = 0;
        }

        protected override Size MeasureOverride(Size constraint)
        {
            double width = ViewModel.NaturalWidth;
            double height = ViewModel.NaturalHeight;

            WamWooWam.Core.Drawing.ScaleProportions(ref width, ref height, 480, 480);
            WamWooWam.Core.Drawing.ScaleProportions(ref width, ref height, double.IsInfinity(constraint.Width) ? 480 : (int)constraint.Width, double.IsInfinity(constraint.Height) ? 480 : (int)constraint.Height);

            return new Size(width, height);
        }
    }
}
