using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Messaging;
using Lyracord.Voice;
using Windows.Media.Capture;
using Windows.Media.Core;
using Windows.Media.MediaProperties;
using Windows.Media.Playback;
using Windows.Storage.Streams;

namespace Unicord.Universal.Services
{
    internal sealed class VoiceProgressMessage
    {
        public object Owner;
        public double Value;
    }

    /// <summary>
    /// Discord voice messages (OGG Opus, 48 kHz mono). Windows 10 Mobile cannot play Opus, so a message is downloaded,
    /// its packets decoded by Lyracord.Voice and played as a WAV from memory. Recording captures 48 kHz mono PCM,
    /// encodes 20 ms Opus frames and wraps them in OGG with the duration and the waveform Discord shows.
    /// </summary>
    internal static class VoiceMessages
    {
        private static readonly HttpClient _http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        private static readonly Dictionary<string, byte[]> _wavCache = new Dictionary<string, byte[]>();
        private static readonly LinkedList<string> _wavOrder = new LinkedList<string>();

        private static MediaPlayer _player;
        private static MediaSource _playSource;
        private static InMemoryRandomAccessStream _playStream;
        private static object _owner;

        private static void NotifyProgress(object owner, double value)
            => WeakReferenceMessenger.Default.Send(new VoiceProgressMessage { Owner = owner, Value = value });

        public static bool IsPlaying(object owner)
            => _owner == owner && _player?.PlaybackSession.PlaybackState == MediaPlaybackState.Playing;

        /// <summary>Plays a voice message (or pauses it if it is the one playing).</summary>
        public static async Task ToggleAsync(object owner, string url)
        {
            if (_player != null && _owner == owner)
            {
                if (_player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing)
                    _player.Pause();
                else
                    _player.Play();
                return;
            }

            Stop();
            _owner = owner;
            var wav = await GetWavAsync(url);
            if (_owner != owner)
                return; // another message was started meanwhile

            var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(wav.AsBuffer());
            stream.Seek(0);

            if (_owner != owner)
            {
                stream.Dispose();
                return;
            }

            if (_player == null)
            {
                _player = new MediaPlayer { AutoPlay = false };
                _player.PlaybackSession.PositionChanged += (s, e) =>
                {
                    var duration = s.NaturalDuration.TotalSeconds;
                    if (duration > 0)
                        NotifyProgress(_owner, Math.Min(1, s.Position.TotalSeconds / duration));
                };
                _player.MediaEnded += (s, e) =>
                {
                    var ended = _owner;
                    _owner = null;
                    NotifyProgress(ended, -1);
                };
                _player.PlaybackSession.PlaybackStateChanged += (s, e) => NotifyProgress(_owner, double.NaN);
            }

            DisposePlayMedia();
            _playStream = stream;
            _playSource = MediaSource.CreateFromStream(stream, "audio/wav");
            _player.Source = _playSource;
            _player.Play();
        }

        private static void DisposePlayMedia()
        {
            if (_player != null)
            {
                try { _player.Source = null; } catch (Exception) { }
            }
            if (_playSource != null)
            {
                try { _playSource.Dispose(); } catch (Exception) { }
                _playSource = null;
            }
            if (_playStream != null)
            {
                try { _playStream.Dispose(); } catch (Exception) { }
                _playStream = null;
            }
        }

        public static void Stop()
        {
            var stopped = _owner;
            _owner = null;
            if (_player != null)
            {
                try { _player.Pause(); } catch (Exception) { }
            }
            DisposePlayMedia();
            if (stopped != null)
                NotifyProgress(stopped, -1);
        }

        private static async Task<byte[]> GetWavAsync(string url)
        {
            lock (_wavCache)
            {
                if (_wavCache.TryGetValue(url, out var cached))
                    return cached;
            }

            var ogg = await _http.GetByteArrayAsync(url);
            var wav = await Task.Run(() =>
            {
                var packets = OggOpus.ReadPackets(ogg);
                var pcm = new List<short>(packets.Count * 960);
                using (var codec = new VoiceMessageCodec(32000))
                {
                    foreach (var packet in packets)
                        pcm.AddRange(codec.Decode(packet));
                }
                return Wav(pcm.ToArray(), 48000);
            });

            lock (_wavCache)
            {
                _wavCache[url] = wav;
                _wavOrder.AddLast(url);
                while (_wavOrder.Count > 6)
                {
                    _wavCache.Remove(_wavOrder.First.Value);
                    _wavOrder.RemoveFirst();
                }
            }
            return wav;
        }

        private static byte[] Wav(short[] samples, int rate)
        {
            var data = samples.Length * 2;
            var output = new MemoryStream(44 + data);
            var w = new BinaryWriter(output);
            w.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
            w.Write(36 + data);
            w.Write(System.Text.Encoding.ASCII.GetBytes("WAVEfmt "));
            w.Write(16);
            w.Write((short)1);      // PCM
            w.Write((short)1);      // mono
            w.Write(rate);
            w.Write(rate * 2);
            w.Write((short)2);
            w.Write((short)16);
            w.Write(System.Text.Encoding.ASCII.GetBytes("data"));
            w.Write(data);
            foreach (var s in samples)
                w.Write(s);
            w.Flush();
            return output.ToArray();
        }

        // ------------------------------------------------------------------ recording

        private static MediaCapture _capture;
        private static InMemoryRandomAccessStream _recording;
        private static DateTimeOffset _recordStart;

        public static bool IsRecording => _capture != null;

        public static TimeSpan RecordedTime => IsRecording ? DateTimeOffset.UtcNow - _recordStart : TimeSpan.Zero;

        public static async Task StartRecordingAsync()
        {
            if (_capture != null)
                return;
            Stop(); // no playback into the microphone
            var capture = new MediaCapture();
            InMemoryRandomAccessStream recording = null;
            try
            {
                await capture.InitializeAsync(new MediaCaptureInitializationSettings
                {
                    StreamingCaptureMode = StreamingCaptureMode.Audio,
                    MediaCategory = MediaCategory.Speech,
                });
                var profile = MediaEncodingProfile.CreateWav(AudioEncodingQuality.Auto);
                profile.Audio = AudioEncodingProperties.CreatePcm(48000, 1, 16);
                recording = new InMemoryRandomAccessStream();
                await capture.StartRecordToStreamAsync(profile, recording);
                _recording = recording;
                _capture = capture;
                _recordStart = DateTimeOffset.UtcNow;
            }
            catch
            {
                try { capture.Dispose(); } catch (Exception) { }
                try { recording?.Dispose(); } catch (Exception) { }
                _recording = null;
                _capture = null;
                throw;
            }
        }

        public static async Task CancelRecordingAsync()
        {
            var capture = _capture;
            _capture = null;
            if (capture == null)
                return;
            try { await capture.StopRecordAsync(); } catch (Exception) { }
            capture.Dispose();
            _recording?.Dispose();
            _recording = null;
        }

        /// <summary>Stops recording: the OGG Opus file, its length and the waveform (base64), or null if too short.</summary>
        public static async Task<(byte[] Ogg, double Seconds, string Waveform)?> FinishRecordingAsync()
        {
            var capture = _capture;
            _capture = null;
            if (capture == null)
                return null;
            await capture.StopRecordAsync();
            capture.Dispose();

            var stream = _recording;
            _recording = null;
            var bytes = new byte[stream.Size];
            stream.Seek(0);
            await stream.ReadAsync(bytes.AsBuffer(), (uint)bytes.Length, InputStreamOptions.None);
            stream.Dispose();

            return await Task.Run(() => Encode(bytes));
        }

        private static (byte[] Ogg, double Seconds, string Waveform)? Encode(byte[] wav)
        {
            var samples = ReadWav(wav);
            if (samples.Length < 48000 / 2)
                return null; // under half a second: a slip of the finger

            var packets = new List<byte[]>();
            int preSkip;
            using (var codec = new VoiceMessageCodec(32000))
            {
                var frame = new short[960];
                for (var i = 0; i < samples.Length; i += 960)
                {
                    var count = Math.Min(960, samples.Length - i);
                    Array.Clear(frame, 0, 960);
                    Array.Copy(samples, i, frame, 0, count);
                    packets.Add(codec.Encode(frame));
                }
                preSkip = codec.Lookahead;
            }

            var seconds = samples.Length / 48000.0;
            return (OggOpus.Write(packets, preSkip), seconds, Waveform(samples, seconds));
        }

        /// <summary>48 kHz mono 16-bit samples of a WAV, converted if the device gave another format.</summary>
        private static short[] ReadWav(byte[] wav)
        {
            int rate = 48000, channels = 1, bits = 16;
            var pos = 12;
            while (pos + 8 <= wav.Length)
            {
                var id = System.Text.Encoding.ASCII.GetString(wav, pos, 4);
                var size = BitConverter.ToInt32(wav, pos + 4);
                if (id == "fmt ")
                {
                    channels = BitConverter.ToInt16(wav, pos + 10);
                    rate = BitConverter.ToInt32(wav, pos + 12);
                    bits = BitConverter.ToInt16(wav, pos + 22);
                }
                else if (id == "data")
                {
                    var length = Math.Min(size < 0 ? wav.Length : size, wav.Length - pos - 8);
                    return ToMono48k(wav, pos + 8, length, rate, channels, bits);
                }
                pos += 8 + Math.Max(0, size) + (size & 1);
            }
            return new short[0];
        }

        private static short[] ToMono48k(byte[] data, int offset, int length, int rate, int channels, int bits)
        {
            if (rate <= 0 || channels <= 0 || bits < 8 || length <= 0 || offset < 0 || offset + length > data.Length)
                return Array.Empty<short>();

            if (rate == 48000 && channels == 1 && bits == 16)
            {
                var fastFrames = length / 2;
                var fast = new short[fastFrames];
                System.Buffer.BlockCopy(data, offset, fast, 0, fastFrames * 2);
                return fast;
            }

            var bytesPerSample = bits / 8;
            var frames = length / (bytesPerSample * channels);
            if (frames <= 0)
                return Array.Empty<short>();

            var mono = new float[frames];
            for (var f = 0; f < frames; f++)
            {
                float sum = 0;
                for (var c = 0; c < channels; c++)
                {
                    var p = offset + (f * channels + c) * bytesPerSample;
                    sum += bits == 32 ? BitConverter.ToSingle(data, p) : BitConverter.ToInt16(data, p) / 32768f;
                }
                mono[f] = sum / channels;
            }
            if (rate == 48000)
            {
                var sameRate = new short[frames];
                for (var i = 0; i < frames; i++)
                    sameRate[i] = (short)Math.Max(-32768, Math.Min(32767, mono[i] * 32767f));
                return sameRate;
            }

            var outLength = (int)((long)frames * 48000 / rate);
            var result = new short[outLength];
            for (var i = 0; i < outLength; i++)
            {
                var src = (double)i * rate / 48000;
                var i0 = (int)src;
                var i1 = Math.Min(i0 + 1, frames - 1);
                var t = src - i0;
                var v = mono[Math.Min(i0, frames - 1)] * (1 - t) + mono[i1] * t;
                result[i] = (short)Math.Max(-32768, Math.Min(32767, v * 32767));
            }
            return result;
        }

        /// <summary>Up to 256 loudness bytes (about ten per second), scaled to the loudest part.</summary>
        private static string Waveform(short[] samples, double seconds)
        {
            var bins = Math.Max(1, Math.Min(256, (int)Math.Round(seconds * 10)));
            var values = new double[bins];
            var per = Math.Max(1, samples.Length / bins);
            for (var b = 0; b < bins; b++)
            {
                double sum = 0;
                var start = b * per;
                var end = Math.Min(samples.Length, start + per);
                for (var i = start; i < end; i++)
                    sum += (double)samples[i] * samples[i];
                values[b] = Math.Sqrt(sum / Math.Max(1, end - start));
            }
            var max = values.Max();
            var bytes = values.Select(v => (byte)(max > 0 ? Math.Round(255 * v / max) : 0)).ToArray();
            return Convert.ToBase64String(bytes);
        }
    }
}
