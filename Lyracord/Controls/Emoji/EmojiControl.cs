using System;
using Unicord.Universal.Models.Emoji;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace Unicord.Universal.Controls.Emoji
{
    public sealed class EmojiControl : Control
    {
        private Image _image;
        private TextBlock _text;

        public EmojiViewModel Emoji
        {
            get => (EmojiViewModel)GetValue(EmojiProperty);
            set => SetValue(EmojiProperty, value);
        }

        public static readonly DependencyProperty EmojiProperty =
            DependencyProperty.Register("Emoji", typeof(EmojiViewModel), typeof(EmojiControl), new PropertyMetadata(default(EmojiViewModel), OnVisualPropertyChanged));

        public double Size
        {
            get => (double)GetValue(SizeProperty);
            set => SetValue(SizeProperty, value);
        }

        public static readonly DependencyProperty SizeProperty =
            DependencyProperty.Register("Size", typeof(double), typeof(EmojiControl), new PropertyMetadata(32.0, OnVisualPropertyChanged));

        public bool Animate
        {
            get { return (bool)GetValue(AnimateProperty); }
            set { SetValue(AnimateProperty, value); }
        }

        public static readonly DependencyProperty AnimateProperty =
            DependencyProperty.Register("Animate", typeof(bool), typeof(EmojiControl), new PropertyMetadata(false, OnVisualPropertyChanged));

        public EmojiControl()
        {
            this.DefaultStyleKey = typeof(EmojiControl);
        }

        protected override void OnApplyTemplate()
        {
            base.OnApplyTemplate();
            _image = GetTemplateChild("EmoteImage") as Image;
            _text = GetTemplateChild("EmojiText") as TextBlock;
            UpdateVisual();
        }

        private static void OnVisualPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is EmojiControl control)
                control.UpdateVisual();
        }

        private void UpdateVisual()
        {
            if (_image == null || _text == null)
                return;

            var emoji = Emoji;
            var animate = Animate && !Services.LiteModeService.IsEnabled;
            var displayUrl = emoji.GetDisplayUrl(animate);
            if (!string.IsNullOrEmpty(displayUrl))
            {
                var size = Size;
                var decode = size <= 24 ? 24 : (size <= 32 ? 32 : 48);
                _image.Source = Services.ImageDiskCache.GetOrCreateBitmap(displayUrl, decode, autoPlay: animate, byHeight: true);
                _image.Visibility = Visibility.Visible;
                _text.Visibility = Visibility.Collapsed;
            }
            else if (!string.IsNullOrEmpty(emoji.Unicode))
            {
                _image.Source = null;
                _image.Visibility = Visibility.Collapsed;
                _text.Text = emoji.Unicode;
                _text.FontSize = Math.Max(12, Math.Round(Size * 0.75));
                _text.Visibility = Visibility.Visible;
            }
            else
            {
                _image.Source = null;
                _image.Visibility = Visibility.Collapsed;
                _text.Visibility = Visibility.Collapsed;
            }

            if (Services.SystemPlatform.Desktop && !string.IsNullOrEmpty(emoji.Name))
                ToolTipService.SetToolTip(this, emoji.Name);
        }
    }
}
