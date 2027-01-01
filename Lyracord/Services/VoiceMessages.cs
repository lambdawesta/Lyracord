using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Lyracord.Voice;
using Windows.Media.Capture;
using Windows.Media.Core;
using Windows.Media.MediaProperties;
using Windows.Media.Playback;
using Windows.Storage.Streams;

namespace Unicord.Universal.Services
{
    /// <summary>
    /// Discord voice messages (OGG Opus, 48 kHz mono). Windows 10 Mobile cannot play Opus, so a message is downloaded,
    /// its packets decoded by Lyracord.Voice and played as a WAV from memory. Recording captures 48 kHz mono PCM,
    /// encodes 20 ms Opus frames and wraps them in OGG with the duration and the waveform Discord shows.
    /// </summary>
    internal static class VoiceMessages
    {
        // Keep only compressed OGG files. A ten-minute recording already needs ~55 MiB as PCM.
        private static readonly HttpClient _http = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(60),
            MaxResponseContentBufferSize = 12 * 1024 * 1024
        };
        private static readonly SemaphoreSlim _decoder = new SemaphoreSlim(1, 1);
        private static readonly object _gate = new object();
        private static readonly OggCache _cache = new OggCache(4 * 1024 * 1024);
        private static int _cacheGeneration;
        private static Playback _active;
        private const string SpeedSetting = "VoiceMessageSpeedPercent";

        private static int PreferredSpeed()
        {
            try
            {
                var speed = App.LocalSettings.Read(SpeedSetting, 100);
                return speed == 150 || speed == 200 ? speed : 100;
            }
            catch (Exception) { return 100; }
        }

        // Accessed under _gate. Keep the most recently played entries at the front.
        private sealed class OggCache
        {
            private readonly LinkedList<KeyValuePair<string, byte[]>> _entries = new LinkedList<KeyValuePair<string, byte[]>>();
            private readonly int _limit;
            private int _bytes;

            internal OggCache(int limit) => _limit = limit;

            internal byte[] Get(string key)
            {
                for (var node = _entries.First; node != null; node = node.Next)
                {
                    if (node.Value.Key != key)
                        continue;
                    _entries.Remove(node);
                    _entries.AddFirst(node);
                    return node.Value.Value;
                }
                return null;
            }

            internal void Add(string key, byte[] ogg)
            {
                if (ogg.Length == 0 || ogg.Length > _limit || Get(key) != null)
                    return;
                while (_entries.Count >= 16 || _bytes > _limit - ogg.Length)
                {
                    _bytes -= _entries.Last.Value.Value.Length;
                    _entries.RemoveLast();
                }
                _entries.AddFirst(new KeyValuePair<string, byte[]>(key, ogg));
                _bytes += ogg.Length;
            }

            internal void Clear()
            {
                _entries.Clear();
                _bytes = 0;
            }
        }

        internal static void ClearCache(bool stopPlayback = false)
        {
            Playback stopped = null;
            lock (_gate)
            {
                _cacheGeneration++;
                _cache.Clear();
                if (stopPlayback)
                {
                    stopped = _active;
                    _active = null;
                }
            }
            stopped?.Dispose();
        }

        private sealed class Playback : IDisposable
        {
            internal readonly object Owner;
            private readonly Action<double> _progress;
            internal readonly CancellationTokenSource Cancellation = new CancellationTokenSource();
            internal MediaPlayer Player;
            private InMemoryRandomAccessStream _stream;
            private MediaSource _source;

            internal readonly bool IsPreview;
            private readonly int _preferredSpeed;
            internal int SpeedPercent { get; private set; }

            internal Playback(object owner, Action<double> progress, bool isPreview)
            {
                Owner = owner;
                _progress = progress;
                IsPreview = isPreview;
                _preferredSpeed = isPreview ? 100 : PreferredSpeed();
            }

            internal void Progress(double value)
            {
                try { _progress(value); } catch (Exception) { } // the owning window may be gone
            }

            // Takes ownership of stream even if Media Foundation fails during setup.
            internal void Play(InMemoryRandomAccessStream stream)
            {
                _stream = stream;
                _source = MediaSource.CreateFromStream(stream, "audio/wav");
                Player = new MediaPlayer();
                Player.AutoPlay = false;
                if (!IsPreview)
                    Player.MediaOpened += OnOpened;
                Player.MediaEnded += OnEnded;
                Player.MediaFailed += OnFailed;
                Player.PlaybackSession.PositionChanged += OnPositionChanged;
                Player.PlaybackSession.PlaybackStateChanged += OnStateChanged;
                Player.Source = _source;
                Player.Play();
            }

            private void OnOpened(MediaPlayer sender, object args)
            {
                lock (_gate)
                {
                    if (!ReferenceEquals(this, _active))
                        return;
                    TrySetSpeed(_preferredSpeed);
                }
                NotifyProgress(this, double.NaN);
            }

            // Some mobile pipelines reject rate changes. Keep normal playback available in that case.
            internal bool TrySetSpeed(int percent)
            {
                try
                {
                    var session = Player.PlaybackSession;
                    var rate = percent / 100.0;
                    if (session.PlaybackRate != rate)
                        session.PlaybackRate = rate;
                    if (session.PlaybackRate == rate)
                    {
                        SpeedPercent = percent;
                        return true;
                    }
                }
                catch (Exception) { }
                try { Player.PlaybackSession.PlaybackRate = 1.0; } catch (Exception) { }
                SpeedPercent = 0;
                return false;
            }

            private void OnEnded(MediaPlayer sender, object args) => Stop(this);

            private void OnFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args)
            {
                Stop(this);
                VoiceDiagnostics.Log("Голосовое: ошибка плеера " + args.Error);
            }

            private void OnStateChanged(MediaPlaybackSession session, object args)
                => NotifyProgress(this, double.NaN);

            private void OnPositionChanged(MediaPlaybackSession session, object args)
            {
                try
                {
                    var duration = session.NaturalDuration.TotalSeconds;
                    if (duration > 0)
                        NotifyProgress(this, Math.Min(1, session.Position.TotalSeconds / duration));
                }
                catch (Exception) { } // late callback after disposal
            }

            public void Dispose()
            {
                try { Cancellation.Cancel(); } catch (Exception) { }
                Cancellation.Dispose();
                if (Player != null)
                {
                    try
                    {
                        Player.PlaybackSession.PositionChanged -= OnPositionChanged;
                        Player.PlaybackSession.PlaybackStateChanged -= OnStateChanged;
                        if (!IsPreview)
                            Player.MediaOpened -= OnOpened;
                        Player.MediaEnded -= OnEnded;
                        Player.MediaFailed -= OnFailed;
                    }
                    catch (Exception) { }
                    try { Player.Source = null; } catch (Exception) { }
                    try { Player.Dispose(); } catch (Exception) { }
                }
                try { _source?.Dispose(); } catch (Exception) { }
                try { _stream?.Dispose(); } catch (Exception) { }
                Progress(-1);
            }
        }

        private static void NotifyProgress(Playback playback, double value)
        {
            if (ReferenceEquals(Volatile.Read(ref _active), playback))
                playback.Progress(value);
        }

        public static bool IsPlaying(object owner)
        {
            lock (_gate)
            {
                try
                {
                    return _active?.Owner == owner && _active?.Player?.PlaybackSession.PlaybackState == MediaPlaybackState.Playing;
                }
                catch (Exception) { return false; }
            }
        }

        internal static int SpeedPercent(object owner)
        {
            lock (_gate)
                return _active != null && ReferenceEquals(_active.Owner, owner) ? _active.SpeedPercent : 0;
        }

        internal static void CycleSpeed(object owner)
        {
            Playback current;
            lock (_gate)
            {
                current = _active;
                if (current == null || !ReferenceEquals(current.Owner, owner) || current.SpeedPercent == 0)
                    return;
                var next = current.SpeedPercent == 100 ? 150 : current.SpeedPercent == 150 ? 200 : 100;
                if (current.TrySetSpeed(next))
                {
                    try { App.LocalSettings.Save(SpeedSetting, next); } catch (Exception) { }
                }
            }
            NotifyProgress(current, double.NaN);
        }

        internal static bool TrySeek(object owner, double fraction)
        {
            if (double.IsNaN(fraction) || double.IsInfinity(fraction))
                return false;

            Playback current;
            lock (_gate)
            {
                current = _active;
                if (current?.Player == null || !ReferenceEquals(current.Owner, owner))
                    return false;
                try
                {
                    var session = current.Player.PlaybackSession;
                    var duration = session.NaturalDuration.Ticks;
                    if (!session.CanSeek || duration <= 0 ||
                        (session.PlaybackState != MediaPlaybackState.Playing && session.PlaybackState != MediaPlaybackState.Paused))
                        return false;
                    fraction = Math.Max(0, Math.Min(1, fraction));
                    session.Position = TimeSpan.FromTicks(Math.Min(duration - 1, (long)(duration * fraction)));
                }
                catch (Exception) { return false; }
            }
            // PositionChanged can be deferred until Play on a paused player.
            NotifyProgress(current, fraction);
            return true;
        }

        internal static void StopPreview(object owner)
        {
            var current = Volatile.Read(ref _active);
            if (current != null && current.IsPreview && ReferenceEquals(current.Owner, owner))
                Stop(current);
        }

        public static void Stop() => Stop(null);

        private static void Stop(Playback expected)
        {
            Playback stopped;
            lock (_gate)
            {
                if (expected != null && !ReferenceEquals(_active, expected))
                    return;
                stopped = _active;
                _active = null;
            }
            stopped?.Dispose();
        }

        /// <summary>Plays a voice message (or pauses it if it is the one playing).</summary>
        public static Task ToggleAsync(object owner, string url, Action<double> progress)
            => ToggleCoreAsync(owner, url, null, progress);

        internal static Task TogglePreviewAsync(object owner, byte[] ogg, Action<double> progress)
        {
            if (owner == null)
                throw new ArgumentNullException(nameof(owner));
            if (ogg == null || ogg.Length == 0)
                throw new InvalidDataException();
            return ToggleCoreAsync(owner, null, ogg, progress);
        }

        private static async Task ToggleCoreAsync(object owner, string url, byte[] localOgg, Action<double> progress)
        {
            Playback previous;
            Playback current = null;
            CancellationToken cancellation;
            int generation;
            try
            {
                lock (_gate)
                {
                    previous = _active;
                    var preview = localOgg != null;
                    if (previous != null && ReferenceEquals(previous.Owner, owner) && previous.IsPreview == preview)
                    {
                        current = previous;
                        if (current.Player == null)
                            return;
                        if (current.Player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing)
                            current.Player.Pause();
                        else
                            current.Player.Play();
                        return;
                    }

                    current = _active = new Playback(owner, progress, preview);
                    cancellation = current.Cancellation.Token;
                    generation = _cacheGeneration;
                }
                previous?.Dispose();

                await _decoder.WaitAsync(cancellation);
                try
                {
                    // A recording stays local until explicitly sent. Never put it in the attachment cache.
                    var ogg = localOgg;
                    if (ogg == null)
                    {
                        lock (_gate)
                            ogg = _cache.Get(url);
                    }
                    if (ogg == null)
                    {
                        using (var response = await _http.GetAsync(url, cancellation))
                        {
                            response.EnsureSuccessStatusCode();
                            ogg = await response.Content.ReadAsByteArrayAsync();
                        }
                    }

                    var stream = await Task.Run(() => DecodeAsync(ogg, cancellation), cancellation);
                    lock (_gate)
                    {
                        if (!ReferenceEquals(current, _active))
                        {
                            stream.Dispose();
                            return;
                        }
                        current.Play(stream);
                        if (!current.IsPreview && generation == _cacheGeneration && ReferenceEquals(current, _active))
                            _cache.Add(url, ogg);
                    }
                }
                finally
                {
                    _decoder.Release();
                }
            }
            catch (Exception)
            {
                if (current == null)
                    throw;
                if (current.Cancellation.IsCancellationRequested)
                    return; // replaced, stopped or signed out
                Stop(current);
                throw;
            }
        }

        private static async Task<InMemoryRandomAccessStream> DecodeAsync(byte[] ogg, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            var packets = OggOpus.ReadPackets(ogg);
            var stream = new InMemoryRandomAccessStream();
            try
            {
                using (var codec = new VoiceMessageCodec(32000))
                {
                    await WriteWavAsync(packets, codec.Decode, async (bytes, count) =>
                    {
                        var written = await stream.WriteAsync(bytes.AsBuffer(0, count));
                        if (written != count)
                            throw new EndOfStreamException();
                    }, () => stream.Seek(0), cancellation).ConfigureAwait(false);
                }
                return stream;
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }

        // Decode to the playback stream in blocks. Opus packets can have different durations,
        // so reserve the header and fill in the exact PCM length only after the last packet.
        private static async Task WriteWavAsync(IEnumerable<byte[]> packets, Func<byte[], short[]> decode,
            Func<byte[], int, Task> write, Action rewind, CancellationToken cancellation)
        {
            const int MaxData = 48000 * 2 * 601; // ten minutes plus final packet padding
            var buffer = new byte[64 * 1024];
            var used = 44;
            var data = 0;
            foreach (var packet in packets)
            {
                cancellation.ThrowIfCancellationRequested();
                var samples = decode(packet);
                if (samples.Length == 0)
                    continue; // An isolated corrupt packet must not discard all valid audio.
                if (samples.Length > 5760)
                    throw new InvalidDataException();
                var count = samples.Length * 2;
                if (count > MaxData - data)
                    throw new InvalidDataException();
                if (used + count > buffer.Length)
                {
                    await write(buffer, used).ConfigureAwait(false);
                    used = 0;
                }
                System.Buffer.BlockCopy(samples, 0, buffer, used, count);
                used += count;
                data += count;
            }

            cancellation.ThrowIfCancellationRequested();
            if (data == 0)
                throw new InvalidDataException();
            if (used > 0)
                await write(buffer, used).ConfigureAwait(false);

            using (var w = new BinaryWriter(new MemoryStream(buffer, 0, 44, true)))
            {
                w.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
                w.Write(36 + data);
                w.Write(System.Text.Encoding.ASCII.GetBytes("WAVEfmt "));
                w.Write(16);
                w.Write((short)1); // PCM
                w.Write((short)1); // mono
                w.Write(48000);
                w.Write(96000);
                w.Write((short)2);
                w.Write((short)16);
                w.Write(System.Text.Encoding.ASCII.GetBytes("data"));
                w.Write(data);
            }
            rewind();
            await write(buffer, 44).ConfigureAwait(false);
            rewind();
        }

        // ------------------------------------------------------------------ recording

        // A single owner across windows. Capture and stream stay local to this operation, including
        // while StopRecordAsync is pending. A later recording cannot replace either of them.
        private static readonly SemaphoreSlim _recorder = new SemaphoreSlim(1, 1);

        internal static async Task<(byte[] Ogg, double Seconds, string Waveform)?> RecordAsync(
            Action started, Task stop, CancellationToken cancellation)
        {
            if (!_recorder.Wait(0))
                return null;

            try
            {
                Stop(); // no playback into the microphone
                byte[] bytes;
                using (var stream = new InMemoryRandomAccessStream())
                {
                    using (var capture = new MediaCapture())
                    {
                        await capture.InitializeAsync(new MediaCaptureInitializationSettings
                        {
                            StreamingCaptureMode = StreamingCaptureMode.Audio,
                            MediaCategory = MediaCategory.Speech,
                        });
                        cancellation.ThrowIfCancellationRequested();

                        var profile = MediaEncodingProfile.CreateWav(AudioEncodingQuality.Auto);
                        profile.Audio = AudioEncodingProperties.CreatePcm(48000, 1, 16);
                        await capture.StartRecordToStreamAsync(profile, stream);
                        try
                        {
                            cancellation.ThrowIfCancellationRequested();
                            started();
                            await stop;
                        }
                        finally
                        {
                            await capture.StopRecordAsync();
                        }
                    }

                    cancellation.ThrowIfCancellationRequested();
                    bytes = new byte[stream.Size];
                    stream.Seek(0);
                    var read = await stream.ReadAsync(bytes.AsBuffer(), (uint)bytes.Length, InputStreamOptions.None);
                    if (read.Length != bytes.Length)
                        throw new EndOfStreamException();
                }

                return await Task.Run(() => Encode(bytes, cancellation), cancellation);
            }
            finally
            {
                _recorder.Release();
            }
        }

        private static (byte[] Ogg, double Seconds, string Waveform)? Encode(byte[] wav, CancellationToken cancellation)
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
                    cancellation.ThrowIfCancellationRequested();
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
                // The UI recording timer may run late under load. Enforce the same ten-minute
                // limit before allocating the sample array, including for the fallback converter.
                var fastFrames = Math.Min(length / 2, 48000 * 600);
                var fast = new short[fastFrames];
                System.Buffer.BlockCopy(data, offset, fast, 0, fastFrames * 2);
                return fast;
            }

            var bytesPerSample = bits / 8;
            var frames = (int)Math.Min(length / (bytesPerSample * channels), (long)rate * 600);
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
