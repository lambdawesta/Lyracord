using System;
using System.Threading.Tasks;
using Unicord.Universal.Dialogs;
using Windows.ApplicationModel.Resources;
using Windows.UI;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;

namespace Unicord.Universal.Utilities
{
    internal static class UIUtilities
    {
        private static Lazy<ResourceLoader> _resources
            = new Lazy<ResourceLoader>(() => ResourceLoader.GetForViewIndependentUse("Dialogs"));

        /// <summary>
        /// On the phone the app draws under the system bars (UseCoreWindow) and keeps its pages clear of them with
        /// margins; a dialog lives in its own layer and is not affected, so a tall one put its buttons behind the
        /// navigation bar. While such a dialog is open, the window is limited to the visible area.
        /// </summary>
        public static void KeepClearOfSystemBars(ContentDialog dialog)
        {
            if (!Windows.Foundation.Metadata.ApiInformation.IsTypePresent("Windows.UI.ViewManagement.StatusBar"))
                return; // desktop: no system bars over the window

            // Switch to UseVisible BEFORE ShowAsync() measures the popup, AND apply an explicit bottom margin
            // because on Windows 10 Mobile 15254 switching bounds in Opened alone happens after layout and
            // leaves tall dialogs (like TokenDialog) with their buttons behind the on-screen navigation bar.
            double topInset = 0;
            double bottomInset = 0;
            try
            {
                var view = Windows.UI.ViewManagement.ApplicationView.GetForCurrentView();
                var bounds = Windows.ApplicationModel.Core.CoreApplication.GetCurrentView().CoreWindow.Bounds;
                var visible = view.VisibleBounds;
                topInset = Math.Max(0, visible.Top - bounds.Top);
                bottomInset = Math.Max(0, bounds.Bottom - visible.Bottom);
            }
            catch (Exception) { }

            dialog.Margin = new Windows.UI.Xaml.Thickness(0, topInset, 0, Math.Max(72, bottomInset + 24));
            SetBounds(Windows.UI.ViewManagement.ApplicationViewBoundsMode.UseVisible);
            dialog.Opened += (s, e) => SetBounds(Windows.UI.ViewManagement.ApplicationViewBoundsMode.UseVisible);
            dialog.Closed += (s, e) => SetBounds(Windows.UI.ViewManagement.ApplicationViewBoundsMode.UseCoreWindow);
        }

        private static void SetBounds(Windows.UI.ViewManagement.ApplicationViewBoundsMode mode)
        {
            try { Windows.UI.ViewManagement.ApplicationView.GetForCurrentView().SetDesiredBoundsMode(mode); }
            catch (Exception) { }
        }

        private static Brush TryGetBrush(string key)
        {
            try
            {
                if (Application.Current?.Resources != null && Application.Current.Resources.TryGetValue(key, out var val))
                    return val as Brush;
            }
            catch (Exception) { }
            return null;
        }

        /// <summary>
        /// Applies Lyracord's pure Metro look to a ContentDialog (light lowercase title, safe system-bar margins,
        /// and in OLED theme pure black/white background with a crisp 1px border instead of grey Win10 chrome).
        /// </summary>
        public static void ApplyMetroDialogStyle(ContentDialog dialog, string title)
        {
            if (dialog == null)
                return;

            KeepClearOfSystemBars(dialog);
            dialog.Title = new TextBlock
            {
                Text = title ?? "",
                FontFamily = new FontFamily("Segoe UI"),
                FontWeight = FontWeights.Light,
                FontSize = 26,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 4),
            };

            if (Themes.ThemeResources.LoadedTheme == Services.AppTheme.OLED)
            {
                var bg = TryGetBrush("BackgroundPrimaryBrush");
                var border = TryGetBrush("MetroInputBorderBrush");
                if (bg != null)
                    dialog.Background = bg;
                if (border != null)
                    dialog.BorderBrush = border;
                dialog.BorderThickness = new Thickness(1);
            }
        }

        /// <summary>
        /// Creates a flat Windows Phone Metro action button (solid accent for primary action, 2px outline otherwise).
        /// </summary>
        public static Button CreateMetroDialogButton(string text, bool accent)
        {
            var button = new Button
            {
                Content = text ?? "",
                HorizontalAlignment = HorizontalAlignment.Stretch,
                MinHeight = 38,
                Padding = new Thickness(14, 6, 14, 6),
                FontSize = 15,
            };

            if (accent)
            {
                var accentBrush = TryGetBrush("SystemControlBackgroundAccentBrush");
                if (accentBrush != null)
                    button.Background = accentBrush;
                button.Foreground = new SolidColorBrush(Colors.White);
                button.BorderThickness = new Thickness(0);
            }
            else
            {
                button.Background = new SolidColorBrush(Colors.Transparent);
                button.BorderThickness = new Thickness(2);
                var border = TryGetBrush("SystemControlForegroundBaseMediumBrush") ?? TryGetBrush("MetroInputBorderBrush");
                if (border != null)
                    button.BorderBrush = border;
            }

            return button;
        }

        /// <summary>
        /// Stretches ListViewItem content horizontally across the full width with zero extra padding so right-aligned
        /// badges stay flush-right.
        /// </summary>
        public static Style CreateStretchListItemStyle()
        {
            var style = new Style(typeof(ListViewItem));
            style.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
            style.Setters.Add(new Setter(Control.VerticalContentAlignmentProperty, VerticalAlignment.Stretch));
            style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(0)));
            style.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Thickness(0)));
            style.Setters.Add(new Setter(FrameworkElement.MinHeightProperty, 0.0));
            return style;
        }

        public static async Task ShowErrorDialogAsync(string title, string content, string icon = null, string resourceMap = null)
        {
            try
            {
                var resources = resourceMap != null ? ResourceLoader.GetForViewIndependentUse(resourceMap) : _resources.Value;   
                
                var actualTitle = resources.GetString(title);
                var actualContent = resources.GetString(content);

                var dialog = new ErrorDialog()
                {
                    Title = string.IsNullOrWhiteSpace(actualTitle) ? title : actualTitle,
                    Content = string.IsNullOrWhiteSpace(actualContent) ? content : actualContent
                };

                if (icon != null)
                {
                    dialog.Icon = icon;
                }

                await dialog.ShowAsync();
            }
            catch { }
        }

        public static async Task<bool> ShowYesNoDialogAsync(string title, string content, string icon = null)
        {
            try
            {
                var dialog = new ConfirmationDialog() { Title = title, Content = content };

                if (icon != null)
                {
                    dialog.Icon = icon;
                }

                return await dialog.ShowAsync() == ContentDialogResult.Primary ? true : false;
            }
            catch
            {
                return false;
            }
        }
    }
}
