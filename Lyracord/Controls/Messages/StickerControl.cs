using System;
using DSharpPlus.Entities;
using Microsoft.UI.Xaml.Controls;
using Unicord.Universal.Models.Messages;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

// The Templated Control item template is documented at https://go.microsoft.com/fwlink/?LinkId=234235

namespace Unicord.Universal.Controls.Messages
{
    public sealed class StickerControl : Control
    {
        private bool _templateApplied = false;

        public StickerViewModel Sticker
        {
            get => (StickerViewModel)GetValue(StickerProperty);
            set => SetValue(StickerProperty, value);
        }

        public static readonly DependencyProperty StickerProperty =
            DependencyProperty.Register("Sticker", typeof(StickerViewModel), typeof(StickerControl), new PropertyMetadata(null, OnStickerChanged));

        public StickerControl()
        {
            this.DefaultStyleKey = typeof(StickerControl);
        }

        protected override void OnApplyTemplate()
        {
            base.OnApplyTemplate();
            _templateApplied = true;
            if (Sticker != null)
                UpdateSticker(Sticker);
        }

        private static void OnStickerChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (e.NewValue is StickerViewModel s && d is StickerControl c)
            {
                c.UpdateSticker(s);
            }
        }

        private void UpdateSticker(StickerViewModel s)
        {
            if (s == null)
                return;

            if (!_templateApplied)
                _templateApplied = this.ApplyTemplate();

            var root = this.GetTemplateChild("Root") as Border;
            if (root == null)
                return;

            try
            {
                if (string.IsNullOrWhiteSpace(s.StickerUrl) || !Uri.TryCreate(s.StickerUrl, UriKind.Absolute, out var uri))
                {
                    root.Child = new TextBlock { Text = s.Name ?? "Sticker", FontSize = 13, Opacity = 0.7 };
                    return;
                }

                var lite = Services.LiteModeService.IsEnabled;

                // Lottie stickers are shown as a card with the name. The Lottie-Windows parser runs on a background
                // thread and crashes on some of Discord's animations (LottieMergeOptimizer / LayersGraph, 18.12.2026):
                // the exception leaves through a WinRT stub and .NET Native closes the whole app with no log.
                // On 15254 the player never drew them anyway (an empty grey square).
                if (s.Format == StickerFormat.LOTTIE)
                {
                    root.Child = new Border
                    {
                        BorderThickness = new Thickness(1),
                        BorderBrush = (Windows.UI.Xaml.Media.Brush)Application.Current.Resources["SystemControlForegroundBaseLowBrush"],
                        Padding = new Thickness(10, 6, 10, 6),
                        Child = new TextBlock { Text = s.Name ?? "Sticker", FontSize = 13, Opacity = 0.8 }
                    };
                    return;
                }

                var stickerSize = lite ? 96 : 150;
                // PNG, APNG, GIF (format 4), or fallback: render directly via BitmapImage without proxy query params
                root.Child = new Image
                {
                    Width = stickerSize,
                    Height = stickerSize,
                    Stretch = Windows.UI.Xaml.Media.Stretch.Uniform,
                    Source = new Windows.UI.Xaml.Media.Imaging.BitmapImage(uri)
                    {
                        DecodePixelWidth = stickerSize,
                        DecodePixelHeight = stickerSize,
                        DecodePixelType = Windows.UI.Xaml.Media.Imaging.DecodePixelType.Logical,
                        AutoPlay = !lite
                    }
                };
            }
            catch (Exception)
            {
                root.Child = new TextBlock { Text = s.Name ?? "Sticker", FontSize = 13, Opacity = 0.7 };
            }
        }
    }
}
