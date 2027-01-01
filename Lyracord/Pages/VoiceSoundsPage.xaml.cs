using System;
using System.Threading;
using System.Threading.Tasks;
using Unicord.Universal.Models.Voice;
using Unicord.Universal.Services;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Navigation;

namespace Unicord.Universal.Pages
{
    public sealed partial class VoiceSoundsPage : Page
    {
        private bool _ready;
        private CancellationTokenSource _preview;
        private MediaPlayer _previewPlayer;

        public VoiceSoundsPage()
        {
            InitializeComponent();
            foreach (var theme in VoiceSounds.Themes)
                ThemePicker.Items.Add(Loc.T("Sounds_" + theme));
            ThemePicker.SelectedIndex = Array.IndexOf(VoiceSounds.Themes, VoiceSounds.Theme);
            VolumeSlider.Value = VoiceSounds.Volume;
            VolumePercent.Text = VoiceSounds.Volume + "%";
            AutomationProperties.SetLabeledBy(VolumeSlider, VolumeCaption);
            for (var i = 0; i < VoiceSounds.Events.Length; i++)
                AddRow((VoiceSounds.Kind)i);
            PreviewAll.Content = Loc.T("Sounds_PlayAll");
            Loaded += (s, e) => Window.Current.VisibilityChanged += VisibilityChanged;
            Unloaded += (s, e) =>
            {
                Window.Current.VisibilityChanged -= VisibilityChanged;
                StopPreview();
            };
            _ready = true;
        }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            MetroTransitions.PageIn(this, e.NavigationMode);
        }

        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            StopPreview();
            base.OnNavigatedFrom(e);
        }

        private void VisibilityChanged(object sender, VisibilityChangedEventArgs e)
        {
            if (!e.Visible)
                StopPreview();
        }

        private void AddRow(VoiceSounds.Kind kind)
        {
            var name = Loc.T("Sounds_" + VoiceSounds.Events[(int)kind]);
            var row = new Grid { Margin = new Thickness(0, 3, 0, 3) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var label = new TextBlock
            {
                Text = name, TextWrapping = TextWrapping.Wrap, FontSize = 17,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 4, 6, 4)
            };
            var play = new Button
            {
                Content = new FontIcon { FontFamily = new FontFamily("Segoe MDL2 Assets"), Glyph = "\uE768", FontSize = 17 },
                Width = 44, Height = 44, MinWidth = 0, Padding = new Thickness(0),
                Margin = new Thickness(0, 0, 10, 0), BorderThickness = new Thickness(0)
            };
            ToolTipService.SetToolTip(play, Loc.F("Sounds_Preview", name));
            AutomationProperties.SetName(play, Loc.F("Sounds_Preview", name));
            play.Click += (s, e) => Preview(kind);
            var toggle = new ToggleSwitch
            {
                MinWidth = 0, MinHeight = 44, OffContent = "", OnContent = "",
                VerticalAlignment = VerticalAlignment.Center, IsOn = VoiceSounds.Enabled(kind)
            };
            AutomationProperties.SetName(toggle, name);
            toggle.Toggled += (s, e) => VoiceSounds.SetEnabled(kind, toggle.IsOn);
            Grid.SetColumn(play, 1);
            Grid.SetColumn(toggle, 2);
            row.Children.Add(label);
            row.Children.Add(play);
            row.Children.Add(toggle);
            SoundRows.Children.Add(row);
        }

        private void Theme_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (!_ready || ThemePicker.SelectedIndex < 0)
                return;
            StopPreview();
            VoiceSounds.Theme = VoiceSounds.Themes[ThemePicker.SelectedIndex];
        }

        private void Volume_Changed(object sender, RangeBaseValueChangedEventArgs e)
        {
            if (!_ready)
                return;
            var volume = (int)Math.Round(e.NewValue);
            VoiceSounds.Volume = volume;
            VolumePercent.Text = volume + "%";
            if (_previewPlayer != null)
                _previewPlayer.Volume = volume / 100.0;
        }

        private void All_Click(object sender, RoutedEventArgs e)
        {
            if (_preview != null)
                StopPreview();
            else
                Preview(null);
        }

        private void StopPreview()
        {
            var active = _preview;
            _preview = null;
            active?.Cancel();
            try { _previewPlayer?.Pause(); } catch (Exception) { }
            _previewPlayer = null;
            PreviewAll.Content = Loc.T("Sounds_PlayAll");
            PreviewStatus.Text = "";
        }

        // A preview never changes the device volume, call audio or event switches.
        private async void Preview(VoiceSounds.Kind? single)
        {
            StopPreview();
            if (VoiceSounds.Volume == 0)
            {
                PreviewStatus.Text = Loc.T("Sounds_Silent");
                return;
            }

            var session = _preview = new CancellationTokenSource();
            PreviewAll.Content = Loc.T("Sounds_Stop");
            bool failed = false;
            try
            {
                var count = single.HasValue ? 1 : VoiceSounds.Events.Length;
                for (int i = 0; i < count; i++)
                {
                    if (i != 0)
                        await Task.Delay(380, session.Token);
                    session.Token.ThrowIfCancellationRequested();
                    var kind = single ?? (VoiceSounds.Kind)i;
                    PreviewStatus.Text = Loc.T("Sounds_" + VoiceSounds.Events[(int)kind]);
                    var ended = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    using (var source = MediaSource.CreateFromUri(VoiceSounds.Asset(kind)))
                    using (var player = new MediaPlayer { AudioCategory = MediaPlayerAudioCategory.GameEffects })
                    {
                        _previewPlayer = player;
                        player.MediaEnded += (s, e) => ended.TrySetResult(true);
                        player.MediaFailed += (s, e) => ended.TrySetResult(false);
                        player.Volume = VoiceSounds.Volume / 100.0;
                        player.Source = source;
                        player.Play();
                        var done = await Task.WhenAny(ended.Task, Task.Delay(3500, session.Token));
                        session.Token.ThrowIfCancellationRequested();
                        if (ReferenceEquals(_previewPlayer, player))
                            _previewPlayer = null;
                        if (done != ended.Task || !await ended.Task)
                        {
                            failed = true;
                            break;
                        }
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                failed = true;
                VoiceDiagnostics.Log("Звуки: прослушивание", ex);
            }
            finally
            {
                if (_preview == session)
                {
                    _preview = null;
                    _previewPlayer = null;
                    PreviewAll.Content = Loc.T("Sounds_PlayAll");
                    PreviewStatus.Text = failed ? Loc.T("Sounds_Error") : "";
                }
                session.Dispose();
            }
        }
    }
}
