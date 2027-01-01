using System;
using Windows.Media.Core;
using Windows.Media.Playback;

namespace Unicord.Universal.Models.Voice
{
    internal static class VoiceSounds
    {
        public enum Kind { SelfJoined, SelfLeft, UserJoined, UserLeft }

        internal static readonly string[] Themes = { "Warm", "Drops", "Wave" };
        internal static readonly string[] Events = { "SelfJoined", "SelfLeft", "UserJoined", "UserLeft" };
        private static readonly object Gate = new object();
        private static MediaPlayer _player;
        private static MediaPlayerAudioCategory _category;

        internal static string Theme
        {
            get
            {
                var value = App.LocalSettings.Read("VoiceSoundTheme", Themes[0]);
                return Array.IndexOf(Themes, value) >= 0 ? value : Themes[0];
            }
            set
            {
                if (Array.IndexOf(Themes, value) >= 0)
                    App.LocalSettings.Save("VoiceSoundTheme", value);
            }
        }

        internal static int Volume
        {
            get => Math.Max(0, Math.Min(100, App.LocalSettings.Read("VoiceSoundVolume", 100)));
            set => App.LocalSettings.Save("VoiceSoundVolume", Math.Max(0, Math.Min(100, value)));
        }

        // Honour the old switch until the user explicitly changes an individual sound.
        internal static bool Enabled(Kind kind)
            => App.LocalSettings.Read("VoiceSound_" + Events[(int)kind], App.LocalSettings.Read("VoiceSounds", true));

        internal static void SetEnabled(Kind kind, bool enabled)
            => App.LocalSettings.Save("VoiceSound_" + Events[(int)kind], enabled);

        internal static Uri Asset(Kind kind)
        {
            string theme = Theme;
            var folder = theme == "Warm" ? "" : theme + "/";
            return new Uri("ms-appx:///Assets/Sounds/" + folder + Events[(int)kind] + ".wav");
        }

        public static void Play(Kind kind)
        {
            try
            {
                if ((uint)kind >= (uint)Events.Length || !Enabled(kind))
                    return;
                int level = Volume;
                if (level == 0)
                    return;
                var category = VoiceConnectionModel.IsCallModeActive
                    ? MediaPlayerAudioCategory.Communications
                    : MediaPlayerAudioCategory.GameEffects;

                lock (Gate)
                {
                    var previous = _player?.Source as MediaSource;
                    if (_player != null && _category != category)
                    {
                        try { _player.Pause(); } catch { }
                        try { _player.Source = null; } catch { }
                        try { _player.Dispose(); } catch { }
                        _player = null;
                    }

                    if (_player == null)
                    {
                        _player = new MediaPlayer { AudioCategory = category, AutoPlay = true };
                        _category = category;
                    }

                    // Other participants' sounds are already mastered more quietly in every set.
                    _player.Volume = level / 100.0;
                    _player.Source = MediaSource.CreateFromUri(Asset(kind));
                    previous?.Dispose();
                }
            }
            catch (Exception ex) { Logger.LogError(ex); }
        }
    }
}
