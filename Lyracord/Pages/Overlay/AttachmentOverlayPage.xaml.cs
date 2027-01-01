using System;
using System.Threading;
using Unicord.Universal.Controls;
using Unicord.Universal.Models.Messages;
using Unicord.Universal.Services;
using Windows.Foundation;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media.Imaging;
using Windows.UI.Xaml.Navigation;

namespace Unicord.Universal.Pages.Overlay
{
    public sealed partial class AttachmentOverlayPage : Page, IOverlay
    {
        public AttachmentOverlayPage()
        {
            this.InitializeComponent();
        }

        public Size PreferredSize { get; }

        private AttachmentViewModel _attachment;
        private Uri _source;
        private CancellationTokenSource _recovery;
        private bool _active;

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            _active = true;
            _attachment = e.Parameter as AttachmentViewModel;
            var thumbnail = e.Parameter as EmbedImageViewModel;
            if (_attachment != null)
                Uri.TryCreate(_attachment.ProxyUrl, UriKind.Absolute, out _source);
            else
                _source = thumbnail?.Source;

            double width = _attachment?.NaturalWidth ?? (double)(thumbnail?.NaturalWidth ?? 0);
            double height = _attachment?.NaturalHeight ?? (double)(thumbnail?.NaturalHeight ?? 0);
            scaledControl.TargetWidth = width;
            scaledControl.TargetHeight = height;
            attachmentImage.MaxWidth = width > 0 ? width : double.PositiveInfinity;
            attachmentImage.MaxHeight = height > 0 ? height : double.PositiveInfinity;
            contentContainerOverlay.Visibility = Visibility.Visible;
            overlayProgressRing.Visibility = Visibility.Visible;
            overlayProgressRing.IsIndeterminate = false;
            FailurePanel.Visibility = Visibility.Collapsed;

            if (_source == null || !_source.IsAbsoluteUri)
            {
                ShowFailure();
                return;
            }

            // Keep the full-size view on the Discord proxy as well, including WebP conversion.
            var target = ImageElement.ProxyUri(_source, 0, 0);
            if (ImageDiskCache.PreferAlternate(target))
                target = ImageElement.AlternateUri(_source, target, _attachment) ?? target;
            // Bound the longer edge, including tall screenshots, without upscaling small attachments.
            AttachmentSource.DecodePixelWidth = width >= height && width > 2048 ? 2048 : 0;
            AttachmentSource.DecodePixelHeight = height > width && height > 2048 ? 2048 : 0;
            if (!(width > 0) || !(height > 0))
                AttachmentSource.DecodePixelWidth = 1440;
            attachmentImage.Source = AttachmentSource;
            AttachmentSource.UriSource = target;
        }

        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            _active = false;
            _recovery?.Cancel();
            _recovery = null;
            base.OnNavigatedFrom(e);
        }

        private void AttachmentSource_DownloadProgress(object sender, DownloadProgressEventArgs e)
        {
            overlayProgressRing.Value = e.Progress;
        }

        private void AttachmentSource_ImageOpened(object sender, RoutedEventArgs e)
        {
            contentContainerOverlay.Visibility = Visibility.Collapsed;
        }

        private void contentContainer_Tapped(object sender, TappedRoutedEventArgs e)
        {
            OverlayService.GetForCurrentView().CloseOverlay();
        }

        private void backButton_Click(object sender, RoutedEventArgs e)
        {
            OverlayService.GetForCurrentView().CloseOverlay();
        }

        private async void AttachmentSource_ImageFailed(object sender, ExceptionRoutedEventArgs e)
        {
            if (!_active || _recovery != null)
                return;
            var target = AttachmentSource.UriSource ?? _source;
            if (!ImageElement.CanRetry(target))
            {
                ShowFailure();
                return;
            }

            using (var request = new CancellationTokenSource())
            {
                _recovery = request;
                try
                {
                    overlayProgressRing.IsIndeterminate = true;
                    var recovered = new BitmapImage
                    {
                        DecodePixelWidth = AttachmentSource.DecodePixelWidth,
                        DecodePixelHeight = AttachmentSource.DecodePixelHeight
                    };
                    var alternate = ImageElement.AlternateUri(_source, target, _attachment);
                    var ok = await ImageDiskCache.TryLoadPreviewAsync(recovered, target, alternate, request.Token);
                    if (!_active || request.IsCancellationRequested)
                        return;
                    if (ok)
                    {
                        attachmentImage.Source = recovered;
                        contentContainerOverlay.Visibility = Visibility.Collapsed;
                    }
                    else
                        ShowFailure();
                }
                catch (Exception ex)
                {
                    if (request.IsCancellationRequested)
                        return;
                    VoiceDiagnostics.MediaFailure("просмотр", target, $"0x{ex.HResult:X8}");
                    ShowFailure();
                }
                finally
                {
                    if (_recovery == request)
                        _recovery = null;
                }
            }
        }

        private void ShowFailure()
        {
            overlayProgressRing.Visibility = Visibility.Collapsed;
            FailurePanel.Visibility = Visibility.Visible;
        }

        private void attachmentImage_Tapped(object sender, TappedRoutedEventArgs e)
        {
            e.Handled = true;
        }
    }
}