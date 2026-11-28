using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Unicord.Universal.Services;
using Lyracord.Voice;
using Windows.Foundation.Metadata;
using Windows.Media.Core;
using Windows.Media.MediaProperties;
using Windows.Media.Playback;
using Windows.UI.Core;
using Windows.UI.Xaml.Controls;

namespace Unicord.Universal.Models.Voice
{
    internal sealed class RemoteVideoPacket
    {
        public RemoteVideoPacket(VideoCallFrame frame, long arrivalTicks)
        {
            Frame = frame;
            ArrivalTicks = arrivalTicks;
        }

        public VideoCallFrame Frame { get; }
        public long ArrivalTicks { get; }
    }

    /// <summary>
    /// Bounded jitter/keyframe queue for one remote caller's incoming H.264 Annex B video frames.
    /// Lives on <see cref="VoiceConnectionModel"/> so incoming frames continue buffering smoothly even
    /// when the user navigates between pages.
    /// </summary>
    internal sealed class RemoteVideoFeed : IDisposable
    {
        private const int MaxQueuedFrames = 30;

        private readonly ConcurrentQueue<RemoteVideoPacket> _frames = new ConcurrentQueue<RemoteVideoPacket>();
        private readonly SemaphoreSlim _signal = new SemaphoreSlim(0);
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private volatile bool _waitForKeyFrame = true;
        private int _disposed;

        public RemoteVideoFeed(ulong userId)
        {
            UserId = userId;
        }

        public ulong UserId { get; }
        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        public void Enqueue(VideoCallFrame frame, Action<ulong> requestKeyFrame)
        {
            if (IsDisposed || frame == null)
                return;

            if (_waitForKeyFrame)
            {
                if (!frame.IsKeyFrame)
                    return;
                _waitForKeyFrame = false;
            }

            if (_frames.Count >= MaxQueuedFrames)
            {
                while (_frames.TryDequeue(out _)) { }
                _waitForKeyFrame = true;
                try { requestKeyFrame?.Invoke(UserId); } catch { }
                if (!frame.IsKeyFrame)
                    return;
                _waitForKeyFrame = false;
            }

            _frames.Enqueue(new RemoteVideoPacket(frame, _clock.Elapsed.Ticks));
            try { _signal.Release(); } catch (ObjectDisposedException) { }
        }

        public void ResetForPlayback(Action<ulong> requestKeyFrame)
        {
            if (IsDisposed)
                return;

            while (_frames.TryDequeue(out _)) { }
            _waitForKeyFrame = true;
            try { requestKeyFrame?.Invoke(UserId); } catch { }
        }

        public async Task<RemoteVideoPacket> NextFrameAsync(CancellationToken token)
        {
            while (!IsDisposed)
            {
                try
                {
                    await _signal.WaitAsync(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return null;
                }
                catch (ObjectDisposedException)
                {
                    return null;
                }

                if (_frames.TryDequeue(out var pkt))
                    return pkt;
            }
            return null;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            while (_frames.TryDequeue(out _)) { }
            try { _signal.Release(); } catch { }
            try { _signal.Dispose(); } catch { }
        }
    }

    /// <summary>
    /// Decodes a <see cref="RemoteVideoFeed"/> into a <see cref="MediaPlayerElement"/> using
    /// hardware-accelerated H.264 <see cref="MediaStreamSource"/> with real-time clock rebasing.
    /// Strictly video-only (<see cref="MediaPlayer.IsMuted"/> = true); audio runs via <see cref="VoiceClient"/>.
    /// </summary>
    internal sealed class RemoteVideoPlayer : IDisposable
    {
        private const int PliRetryDelayMs = 450;

        private readonly CoreDispatcher _dispatcher;
        private readonly MediaPlayerElement _element;
        private readonly object _clockLock = new object();

        private RemoteVideoFeed _activeFeed;
        private Action<ulong> _requestKeyFrame;
        private CancellationTokenSource _cts;
        private MediaStreamSource _mss;
        private MediaPlayer _player;
        private TrackClock _videoClock;
        private bool _firstSampleDelivered;
        private int _disposed;

        public RemoteVideoPlayer(CoreDispatcher dispatcher, MediaPlayerElement element)
        {
            _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
            _element = element ?? throw new ArgumentNullException(nameof(element));
        }

        public ulong ActiveUserId => _activeFeed?.UserId ?? 0;

        public event EventHandler<ulong> FirstFrameRendered;

        public void Attach(RemoteVideoFeed feed, Action<ulong> requestKeyFrame)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            Detach();
            if (feed == null || feed.IsDisposed)
                return;

            _activeFeed = feed;
            _requestKeyFrame = requestKeyFrame;
            _firstSampleDelivered = false;
            _cts = new CancellationTokenSource();
            var token = _cts.Token;

            lock (_clockLock)
                _videoClock = new TrackClock(90_000, MaxLeadTicks: TimeSpan.FromMilliseconds(250).Ticks);

            feed.ResetForPlayback(requestKeyFrame);

            // Follow up with one backup PLI in case initial RTCP PLI packet was lost before UI attached
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(PliRetryDelayMs, token).ConfigureAwait(false);
                    if (!token.IsCancellationRequested && !_firstSampleDelivered)
                        requestKeyFrame?.Invoke(feed.UserId);
                }
                catch { }
            }, token);

            var props = VideoEncodingProperties.CreateH264();
            props.Width = 640;
            props.Height = 480;
            props.Bitrate = 1_500_000;

            var descriptor = new VideoStreamDescriptor(props);
            var mss = new MediaStreamSource(descriptor)
            {
                CanSeek = false,
                BufferTime = TimeSpan.FromMilliseconds(40)
            };

            // MediaStreamSource.IsLive requires UniversalApiContract 5.0 (16299); Lumia 950 is 15254 (Contract 4.0).
            if (ApiInformation.IsPropertyPresent("Windows.Media.Core.MediaStreamSource", "IsLive"))
                mss.IsLive = true;

            mss.Starting += OnStarting;
            mss.SampleRequested += OnSampleRequested;
            mss.Closed += OnClosed;

            var player = new MediaPlayer
            {
                AutoPlay = true,
                IsMuted = true,
                AudioCategory = MediaPlayerAudioCategory.Communications
            };

            if (ApiInformation.IsPropertyPresent("Windows.Media.Playback.MediaPlayer", "RealTimePlayback"))
                player.RealTimePlayback = true;

            player.MediaFailed += OnMediaFailed;
            player.Source = MediaSource.CreateFromMediaStreamSource(mss);

            _mss = mss;
            _player = player;
            _element.SetMediaPlayer(player);
        }

        public void Detach()
        {
            var cts = Interlocked.Exchange(ref _cts, null);
            try { cts?.Cancel(); } catch { }
            try { cts?.Dispose(); } catch { }

            _activeFeed = null;
            _firstSampleDelivered = false;

            try { _element.SetMediaPlayer(null); } catch { }

            var mss = Interlocked.Exchange(ref _mss, null);
            if (mss != null)
            {
                mss.Starting -= OnStarting;
                mss.SampleRequested -= OnSampleRequested;
                mss.Closed -= OnClosed;
            }

            var player = Interlocked.Exchange(ref _player, null);
            if (player != null)
            {
                player.MediaFailed -= OnMediaFailed;
                try
                {
                    var src = player.Source as MediaSource;
                    player.Source = null;
                    src?.Dispose();
                }
                catch { }
                try { player.Dispose(); } catch { }
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            Detach();
        }

        private void OnStarting(MediaStreamSource sender, MediaStreamSourceStartingEventArgs args)
        {
            args.Request.SetActualStartPosition(TimeSpan.Zero);
        }

        private async void OnSampleRequested(MediaStreamSource sender, MediaStreamSourceSampleRequestedEventArgs args)
        {
            var feed = _activeFeed;
            var cts = _cts;
            if (feed == null || cts == null || cts.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
            {
                args.Request.Sample = null;
                return;
            }

            var deferral = args.Request.GetDeferral();
            try
            {
                var pkt = await feed.NextFrameAsync(cts.Token).ConfigureAwait(false);
                if (pkt == null || cts.IsCancellationRequested || !ReferenceEquals(sender, _mss))
                {
                    args.Request.Sample = null;
                    return;
                }

                long ptsTicks;
                lock (_clockLock)
                    ptsTicks = _videoClock.Step(pkt.Frame.RtpTimestamp, pkt.ArrivalTicks);

                var ts = TimeSpan.FromTicks(ptsTicks);
                var sample = MediaStreamSample.CreateFromBuffer(pkt.Frame.Data, ts);
                sample.KeyFrame = pkt.Frame.IsKeyFrame;
                sample.DecodeTimestamp = ts;
                args.Request.Sample = sample;

                if (!_firstSampleDelivered)
                {
                    _firstSampleDelivered = true;
                    var uid = feed.UserId;
                    _ = _dispatcher.RunAsync(CoreDispatcherPriority.Normal, () => FirstFrameRendered?.Invoke(this, uid));
                }
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log($"Видео RX декодер ошибка: {ex.Message}");
                args.Request.Sample = null;
            }
            finally
            {
                deferral.Complete();
            }
        }

        private void OnClosed(MediaStreamSource sender, MediaStreamSourceClosedEventArgs args)
        {
            VoiceDiagnostics.Log($"Видео RX MediaStreamSource закрыт: {args.Request?.Reason}");
        }

        private void OnMediaFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args)
        {
            VoiceDiagnostics.Log($"Видео RX MediaPlayer Failed: {args.Error} - {args.ErrorMessage}");
        }

        /// <summary>
        /// Monotonic RTP timestamp tracker with 32-bit wrap handling and forward rebase on sender stalls.
        /// Mirrors the proven logic in <see cref="Pages.StreamPage"/>.
        /// </summary>
        private sealed class TrackClock
        {
            private readonly int _hz;
            private readonly long _maxLeadTicks;
            private bool _started;
            private uint _lastRtp;
            private long _rtpOriginTicks;
            private long _lastPts;
            private long _rebaseOffset;
            private long _arrivalBase;
            private bool _hasArrival;

            public TrackClock(int hz, long MaxLeadTicks)
            {
                _hz = hz;
                _maxLeadTicks = MaxLeadTicks;
            }

            public long Step(uint rtp, long arrivalTicks)
            {
                if (!_hasArrival)
                {
                    _hasArrival = true;
                    _arrivalBase = arrivalTicks;
                }

                var now = arrivalTicks - _arrivalBase;
                if (!_started)
                {
                    _started = true;
                    _lastRtp = rtp;
                    _rtpOriginTicks = 0;
                    _lastPts = 0;
                    _rebaseOffset = 0;
                    return 0;
                }

                var diff = unchecked((int)(rtp - _lastRtp));
                _lastRtp = rtp;

                var deltaTicks = (diff * 10_000_000L) / _hz;
                if (deltaTicks < 0 || deltaTicks > TimeSpan.FromSeconds(2).Ticks)
                    deltaTicks = TimeSpan.FromMilliseconds(66).Ticks; // ~15 fps fallback

                var pts = _lastPts + deltaTicks;
                // Only rebase forward if media clock lagged >250 ms behind wall clock (e.g., transient drop)
                if (now - (pts + _rebaseOffset) > _maxLeadTicks)
                    _rebaseOffset = now - pts;

                _lastPts = pts;
                var finalPts = pts + _rebaseOffset;
                if (finalPts < _rtpOriginTicks)
                    finalPts = _rtpOriginTicks + 1;
                _rtpOriginTicks = finalPts;
                return finalPts;
            }
        }
    }
}
