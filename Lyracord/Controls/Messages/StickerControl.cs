using System;
using System.Threading.Tasks;
using DSharpPlus.Entities;
using Unicord.Universal.Models.Messages;
using Unicord.Universal.Services;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;

namespace Unicord.Universal.Controls.Messages
{
    public sealed class StickerControl : Control
    {
        private Border _root;

        public StickerViewModel Sticker
        {
            get => (StickerViewModel)GetValue(StickerProperty);
            set => SetValue(StickerProperty, value);
        }

        public static readonly DependencyProperty StickerProperty =
            DependencyProperty.Register("Sticker", typeof(StickerViewModel), typeof(StickerControl), new PropertyMetadata(null, OnStickerChanged));

        public StickerControl()
        {
            DefaultStyleKey = typeof(StickerControl);
        }

        protected override void OnApplyTemplate()
        {
            base.OnApplyTemplate();
            _root = GetTemplateChild("Root") as Border;
            UpdateSticker();
        }

        private static void OnStickerChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
            => ((StickerControl)d).UpdateSticker();

        private void UpdateSticker()
        {
            if (_root == null)
                return;

            // Replace the entire preview, including its in-flight image, when a bubble is recycled.
            var sticker = Sticker;
            _root.Child = sticker == null ? null : Preview(sticker.Id, sticker.Name, sticker.Format, false);
        }

        internal static Border Preview(ulong id, string name, StickerFormat format, bool picker)
        {
            var label = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(name) ? Loc.T("Media_Sticker") : name,
                FontSize = picker ? 12 : 13,
                Opacity = 0.8,
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center,
                MaxLines = 2,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            if (picker)
                label.Foreground = new SolidColorBrush(Colors.White);

            var card = new Border { VerticalAlignment = VerticalAlignment.Center };

            // Never feed Lottie JSON to Lottie-Windows on Mobile. The background parser can crash
            // .NET Native before an exception reaches the UI thread.
            if (format == StickerFormat.LOTTIE || id == 0)
            {
                card.Child = label;
                card.Padding = new Thickness(6);
                return card;
            }

            var lite = LiteModeService.IsEnabled;
            int size = picker ? 76 : (lite ? 96 : 150);
            card.Width = card.Height = size;
            card.HorizontalAlignment = HorizontalAlignment.Center;

            var gif = format == StickerFormat.GIF;
            var original = gif ? $"https://media.discordapp.net/stickers/{id}.gif"
                               : $"https://cdn.discordapp.com/stickers/{id}.png";
            var preview = $"https://media.discordapp.net/stickers/{id}.{(gif ? "gif" : "png")}?size=160&format=png";
            bool still = picker || lite;
            var grid = new Grid();
            grid.Children.Add(label);
            card.Child = grid;
            var loader = new PreviewLoader(size, still ? preview : original, still ? original : preview,
                !still && (gif || format == StickerFormat.APNG), format, picker);
            card.Loaded += loader.Loaded;
            card.Unloaded += loader.Unloaded;
            return card;
        }

        // Keep the label and the image in the live XAML tree. SetSourceAsync may
        // finish before Windows has actually presented the first frame.
        private sealed class PreviewLoader
        {
            private static int _logged;
            private readonly int _size;
            private readonly string _primary, _alternate, _kind;
            private readonly bool _animate;
            private Grid _grid;
            private TextBlock _label;
            private Image _image;
            private bool _fallback, _opened, _trace;

            public PreviewLoader(int size, string primary, string alternate, bool animate, StickerFormat format, bool picker)
            {
                _size = size;
                _primary = primary;
                _alternate = alternate;
                _animate = animate;
                _kind = (picker ? "выбор" : "чат") + $", формат {(int)format}";
            }

            public void Loaded(object sender, RoutedEventArgs args)
            {
                if (_grid != null || sender is not Border card || card.Child is not Grid grid)
                    return;
                _grid = grid;
                _label = (TextBlock)grid.Children[0];
                _trace = System.Threading.Interlocked.Increment(ref _logged) <= 16;
                if (_trace)
                    VoiceDiagnostics.Log($"Стикер ({_kind}): загрузка");
                Load(false);
            }

            public void Unloaded(object sender, RoutedEventArgs args)
            {
                Detach();
                _grid = null;
                _label = null;
            }

            private void Detach()
            {
                if (_image == null)
                    return;
                var old = _image;
                _image = null;
                old.ImageFailed -= ImageFailed;
                old.ImageOpened -= ImageOpened;
                _grid.Children.Remove(old);
                _label.Visibility = Visibility.Visible;
            }

            private async void Load(bool fallback)
            {
                _fallback = fallback;
                _opened = false;
                var url = fallback ? _alternate : _primary;
                Image image = null;
                try
                {
                    var bitmap = new BitmapImage
                    {
                        DecodePixelWidth = _size,
                        DecodePixelType = DecodePixelType.Logical,
                        AutoPlay = _animate && !fallback
                    };
                    _image = image = new Image { Stretch = Stretch.Uniform };
                    image.ImageOpened += ImageOpened;
                    image.ImageFailed += ImageFailed;
                    _grid.Children.Add(image);
                    image.Source = bitmap;
                    if (_image != image)
                        return;
                    bool loaded = await ImageDiskCache.TryLoadAsync(bitmap, url);
                    // A late completion must not replace the next sticker or the fallback.
                    if (_image != image || _opened)
                        return;
                    if (!loaded)
                    {
                        Fail("нет данных");
                        return;
                    }
                    if (bitmap.PixelWidth > 0 && bitmap.PixelHeight > 0)
                    {
                        Show("декодирован");
                        return;
                    }
                    await Task.Delay(2500);
                    if (_image == image && !_opened)
                        Fail("нет первого кадра");
                }
                catch (Exception ex)
                {
                    if (_grid != null && _image == image)
                        Fail($"источник 0x{ex.HResult:X8}");
                }
            }

            private void ImageOpened(object sender, RoutedEventArgs args)
            {
                if (sender == _image)
                    Show("показан");
            }

            private void Show(string stage)
            {
                _label.Visibility = Visibility.Collapsed;
                if (!_opened && _trace)
                    VoiceDiagnostics.Log($"Стикер ({_kind}): {stage}, " + (_fallback ? "запасной" : "основной"));
                _opened = true;
            }

            private void ImageFailed(object sender, ExceptionRoutedEventArgs args)
            {
                if (sender == _image)
                    Fail("ошибка отрисовки");
            }

            private void Fail(string reason)
            {
                VoiceDiagnostics.MediaFailure("стикер, " + _kind, new Uri(_fallback ? _alternate : _primary), reason);
                Detach();
                if (!_fallback)
                    Load(true);
            }
        }
    }
}
