using Windows.UI.Xaml;
using static Unicord.Constants;

namespace Unicord.Universal.Models
{
    // not super useful considering most things here can't nicely be MMVMed
    public class ThemesSettingsModel : ViewModelBase
    {
        private int _initialColour;

        public ThemesSettingsModel()
        {
            _initialColour = App.LocalSettings.Read(REQUESTED_COLOUR_SCHEME, (int)ElementTheme.Default);
        }

        public bool IsLoading { get; internal set; }
        public ElementTheme PreviewRequestedTheme { get; private set; }

        public int ColourScheme
        {
            get => (int)App.LocalSettings.Read(REQUESTED_COLOUR_SCHEME, (int)ElementTheme.Default);
            set
            {
                App.LocalSettings.Save(REQUESTED_COLOUR_SCHEME, value);
                InvokePropertyChanged(nameof(ColourScheme));
                InvokePropertyChanged(nameof(IsDirty));
            }
        }

        public bool IsDirty
            => ColourScheme != _initialColour;
    }
}
