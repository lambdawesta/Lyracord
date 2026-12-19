using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using DSharpPlus.Entities;
using Unicord.Universal.Services;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Media;

namespace Unicord.Universal.Models.Messages
{
    /// <summary>One bar of a voice message's waveform; played bars take the accent colour (or white inside outgoing Metro bubbles).</summary>
    public sealed class VoiceBar : INotifyPropertyChanged
    {
        private Brush _fill;

        public double Height { get; internal set; }

        public Brush Fill
        {
            get => _fill;
            internal set
            {
                if (_fill == value)
                    return;
                _fill = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Fill)));
            }
        }

        public event PropertyChangedEventHandler PropertyChanged;
    }

    /// <summary>
    /// A Discord voice message: play/pause, the waveform as bars filling up while it plays, and its length (the time
    /// left while playing). Playback is VoiceMessages (Opus decoded by Lyracord.Voice).
    /// </summary>
    public sealed class VoiceMessageViewModel : ViewModelBase
    {
        private const int MaxBars = 36;
        private static Brush _played, _unplayed, _outgoingPlayed, _outgoingUnplayed, _accentBtn, _outgoingBtn;

        private readonly DiscordAttachment _attachment;
        private readonly double _seconds;
        private readonly bool _isOutgoing;
        private bool _loading;
        private double _progress;

        internal VoiceMessageViewModel(DiscordAttachment attachment, ViewModelBase parent, bool isOutgoing = false)
            : base(parent)
        {
            _attachment = attachment;
            _seconds = attachment.DurationSeconds ?? 0;
            _isOutgoing = isOutgoing;
            _played ??= (Brush)Application.Current.Resources["SystemControlForegroundAccentBrush"];
            _unplayed ??= new SolidColorBrush(Color.FromArgb(0x66, 0x9A, 0x9A, 0x9A));
            _outgoingPlayed ??= new SolidColorBrush(Colors.White);
            _outgoingUnplayed ??= new SolidColorBrush(Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF));
            _accentBtn ??= (Brush)Application.Current.Resources["SystemControlBackgroundAccentBrush"];
            _outgoingBtn ??= new SolidColorBrush(Color.FromArgb(0x4D, 0x00, 0x00, 0x00));
            Bars = BuildBars(attachment.Waveform, _isOutgoing ? _outgoingUnplayed : _unplayed);
            PlayCommand = new RelayCommand(Toggle);
            WeakReferenceMessenger.Default.Register<VoiceMessageViewModel, VoiceProgressMessage>(this, static (r, m) => r.OnProgress(m));
        }

        public List<VoiceBar> Bars { get; }
        public ICommand PlayCommand { get; }
        public Brush PlayButtonBackground => _isOutgoing ? _outgoingBtn : _accentBtn;

        public string Glyph => _loading ? "" : VoiceMessages.IsPlaying(this) ? "" : "";

        public string TimeText
        {
            get
            {
                var shown = _progress > 0 ? _seconds * (1 - _progress) : _seconds;
                var t = TimeSpan.FromSeconds(Math.Max(0, Math.Round(shown)));
                return $"{(int)t.TotalMinutes}:{t.Seconds:00}";
            }
        }

        private static List<VoiceBar> BuildBars(string waveform, Brush initialFill)
        {
            byte[] values;
            try { values = string.IsNullOrEmpty(waveform) ? new byte[0] : Convert.FromBase64String(waveform); }
            catch (FormatException) { values = new byte[0]; }
            if (values.Length == 0)
                values = Enumerable.Repeat((byte)64, MaxBars).ToArray();

            var count = Math.Min(MaxBars, values.Length);
            var bars = new List<VoiceBar>(count);
            for (var i = 0; i < count; i++)
            {
                // the loudest byte of each group, so short peaks are not lost
                var start = i * values.Length / count;
                var end = Math.Max(start + 1, (i + 1) * values.Length / count);
                var v = 0;
                for (var j = start; j < end && j < values.Length; j++)
                    v = Math.Max(v, values[j]);
                bars.Add(new VoiceBar { Height = 4 + 22 * v / 255.0, Fill = initialFill });
            }
            return bars;
        }

        private async void Toggle()
        {
            if (_loading)
                return;
            try
            {
                if (!VoiceMessages.IsPlaying(this))
                {
                    _loading = true;
                    InvokePropertyChanged(nameof(Glyph));
                }
                await VoiceMessages.ToggleAsync(this, _attachment.Url);
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Голосовое: проигрывание", ex);
            }
            finally
            {
                _loading = false;
                InvokePropertyChanged(nameof(Glyph));
            }
        }

        private void OnProgress(VoiceProgressMessage msg)
        {
            if (msg.Owner != this)
                return;
            var value = msg.Value;
            syncContext.Post(o =>
            {
                if (value < 0)
                    _progress = 0;
                else if (!double.IsNaN(value))
                    _progress = value;
                var playedBrush = _isOutgoing ? _outgoingPlayed : _played;
                var unplayedBrush = _isOutgoing ? _outgoingUnplayed : _unplayed;
                var played = (int)Math.Round(_progress * Bars.Count);
                for (var i = 0; i < Bars.Count; i++)
                    Bars[i].Fill = i < played ? playedBrush : unplayedBrush;
                InvokePropertyChanged(nameof(TimeText));
                InvokePropertyChanged(nameof(Glyph));
            }, null);
        }
    }
}
