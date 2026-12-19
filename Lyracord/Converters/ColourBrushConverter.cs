using DSharpPlus.Entities;
using Microsoft.Toolkit.Uwp;
using System;
using System.Collections.Generic;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Data;
using Windows.UI.Xaml.Media;
using static Unicord.Constants;
using ColorHelper = Microsoft.Toolkit.Uwp.Helpers.ColorHelper;

namespace Unicord.Universal.Converters
{
    public class ColourBrushConverter : DependencyObject, IValueConverter
    {
        private Dictionary<long, SolidColorBrush> _brushCache
         = new Dictionary<long, SolidColorBrush>();

        public Color DefaultBackgroundColour
        {
            get { return (Color)GetValue(DefaultBackgroundColourProperty); }
            set { SetValue(DefaultBackgroundColourProperty, value); }
        }

        public static readonly DependencyProperty DefaultBackgroundColourProperty =
            DependencyProperty.Register("DefaultBackgroundColour", typeof(Color), typeof(ColourBrushConverter), new PropertyMetadata(Colors.Black));

        public object Convert(object value, Type targetType, object parameter, string language)
        {
            if (value is Brush b)
                return b;

            var background = parameter is Color ? (Color)parameter : DefaultBackgroundColour;
            var col = new DiscordColor();
            if (value is DiscordColor)
                col = (DiscordColor)value;

            if (value is Optional<DiscordColor> opt && opt.HasValue)
                col = opt.Value;

            if (col.Value == 0)
                return null;

            var winCol = Color.FromArgb(255, col.R, col.G, col.B);

            if (!App.RoamingSettings.Read(ADJUST_ROLE_COLOURS, true))
                return GetOrCreateBrush(background, winCol);

            // WCAG contrast from relative luminance. HSL lightness said pure blue (L = 0.5) was light enough on the
            // dark background, so dark blue role names stayed unreadable (contrast about 2.4 for the 3.5 asked).
            var contrast = App.RoamingSettings.Read(MINIMUM_CONTRAST, MINIMUM_CONTRAST_DEFAULT);
            var bgLum = RelativeLuminance(background);
            if (Contrast(RelativeLuminance(winCol), bgLum) >= contrast)
                return GetOrCreateBrush(background, winCol);

            // keep hue and saturation, move the lightness towards white (dark background) or black (light one)
            // just far enough: binary search for the smallest change that reaches the contrast
            var hslCol = ColorHelper.ToHsl(winCol);
            var dark = bgLum < 0.18;
            double lo = dark ? hslCol.L : 0.0, hi = dark ? 1.0 : hslCol.L;
            var best = ColorHelper.FromHsl(hslCol.H, hslCol.S, dark ? 1.0 : 0.0, hslCol.A);
            for (var i = 0; i < 16; i++)
            {
                var mid = (lo + hi) / 2;
                var candidate = ColorHelper.FromHsl(hslCol.H, hslCol.S, mid, hslCol.A);
                var enough = Contrast(RelativeLuminance(candidate), bgLum) >= contrast;
                if (enough)
                    best = candidate;
                if (dark == enough)
                    hi = mid;
                else
                    lo = mid;
            }

            return GetOrCreateBrush(background, winCol, best);
        }

        private static double Channel(byte c)
        {
            var v = c / 255.0;
            return v <= 0.03928 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
        }

        private static double RelativeLuminance(Color c)
            => 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);

        private static double Contrast(double a, double b)
            => (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);

        private Color TargetLuma(HslColor col, double target)
        {
            var s = col.S;
            var min = 0.0;
            var max = 1.0;

            s *= Math.Pow(col.L > 0.5 ? -col.L : col.L - 1, 7) + 1;

            var d = (max - min) / 2;
            var mid = min + d;

            for (; d > 1.0 / 65536.0; d /= 2, mid = min + d)
            {
                if (mid > target)
                    max = mid;
                else
                    min = mid;
            }

            return ColorHelper.FromHsl(col.H, s, mid, col.A);
        }

        private SolidColorBrush GetOrCreateBrush(Color background, Color colourKey, Color? value = null)
        {
            var bg = ColorHelper.ToInt(background);
            var fg = ColorHelper.ToInt(colourKey);
            var argb = (((long)bg) << 32) | (long)fg;
            if (_brushCache.TryGetValue(argb, out var brush))
                return brush;

            return _brushCache[argb] = new SolidColorBrush(value ?? colourKey);
        }

        public object ConvertBack(object value, Type targetType, object parameter, string language)
        {
            throw new NotImplementedException();
        }
    }
}
