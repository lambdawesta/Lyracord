using System;
using System.Collections.Generic;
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

    /// <summary>Keep the camera visible in the call roster, but only buffer video for an attached player.</summary>
    internal sealed class RemoteVideoFeed : IDisposable
    {
        private const int MaxQueuedFrames = 30;
        private readonly object _gate = new object();
        private volatile Subscription _active;
        private volatile bool _disposed;

        // A superseded player cannot consume frames from a later attachment to the same camera.
        internal sealed class Subscription
        {
            internal readonly Queue<RemoteVideoPacket> Frames = new Queue<RemoteVideoPacket>(MaxQueuedFrames);
            internal readonly Stopwatch Clock = Stopwatch.StartNew();
            internal TaskCompletionSource<bool> Available;
            internal bool WaitingForKeyFrame = true;

            internal void Wake()
            {
                Available?.TrySetResult(true);
                Available = null;
            }
        }

        public RemoteVideoFeed(ulong userId) => UserId = userId;

        public ulong UserId { get; }
        public bool IsDisposed => _disposed;
        public bool IsAttached => _active != null;

        internal Subscription Attach(Action<ulong> requestKeyFrame)
        {
            Subscription session;
            lock (_gate)
            {
                if (_disposed)
                    return null;
                Reset();
                session = _active = new Subscription();
            }
            RequestIfWaiting(session, requestKeyFrame);
            return session;
        }

        internal void Detach(Subscription session)
        {
            lock (_gate)
            {
                if (ReferenceEquals(_active, session))
                    Reset();
            }
        }

        private void Reset()
        {
            var old = _active;
            _active = null;
            old?.Frames.Clear();
            old?.Wake();
        }

        internal void RequestIfWaiting(Subscription session, Action<ulong> requestKeyFrame)
        {
            lock (_gate)
            {
                if (session == null || !ReferenceEquals(_active, session) || !session.WaitingForKeyFrame)
                    return;
            }
            // Never call the native voice client under the queue lock.
            try { requestKeyFrame?.Invoke(UserId); } catch { }
        }

        public void Enqueue(VideoCallFrame frame, Action<ulong> requestKeyFrame)
        {
            var session = _active;
            if (session == null || frame == null)
                return;
            lock (_gate)
            {
                if (!ReferenceEquals(_active, session))
                    return;

                if (session.Frames.Count >= MaxQueuedFrames)
                {
                    session.Frames.Clear();
                    session.WaitingForKeyFrame = true;
                }
                else if (session.WaitingForKeyFrame && !frame.IsKeyFrame)
                    return;

                if (!session.WaitingForKeyFrame || frame.IsKeyFrame)
                {
                    session.WaitingForKeyFrame = false;
                    session.Frames.Enqueue(new RemoteVideoPacket(frame, session.Clock.Elapsed.Ticks));
                    session.Wake();
                    return;
                }
            }

            // A full queue was discarded and this frame cannot restart the decoder.
            RequestIfWaiting(session, requestKeyFrame);
        }

        internal async Task<RemoteVideoPacket> NextFrameAsync(Subscription session, CancellationToken token)
        {
            while (session != null && !token.IsCancellationRequested)
            {
                TaskCompletionSource<bool> available;
                lock (_gate)
                {
                    if (!ReferenceEquals(_active, session))
                        return null;
                    if (session.Frames.Count > 0)
                        return session.Frames.Dequeue();

                    // Signal only an actual waiter. Clearing a full queue cannot leave stale permits.
                    available = session.Available ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                }
                using (token.Register(state => ((TaskCompletionSource<bool>)state).TrySetResult(false), available))
                {
                    if (!await available.Task.ConfigureAwait(false))
                    {
                        lock (_gate)
                        {
                            if (ReferenceEquals(session.Available, available))
                                session.Available = null;
                        }
                    }
                }
            }
            return null;
        }

        public void Dispose()
        {
            lock (_gate)
            {
                _disposed = true;
                Reset();
            }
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
        private RemoteVideoFeed.Subscription _subscription;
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

        public bool IsAttachedTo(RemoteVideoFeed feed)
            => ReferenceEquals(_activeFeed, feed) && feed?.IsAttached == true;

        public event EventHandler<ulong> FirstFrameRendered;

        public void Attach(RemoteVideoFeed feed, Action<ulong> requestKeyFrame)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            Detach();
            if (feed == null || feed.IsDisposed)
                return;

            var subscription = feed.Attach(requestKeyFrame);
            if (subscription == null)
                return;
            _activeFeed = feed;
            _subscription = subscription;
            _firstSampleDelivered = false;
            _cts = new CancellationTokenSource();
            var token = _cts.Token;

            lock (_clockLock)
                _videoClock = new TrackClock(90_000, MaxLeadTicks: TimeSpan.FromMilliseconds(250).Ticks);

            // Follow up once if the keyframe itself did not arrive.
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(PliRetryDelayMs, token).ConfigureAwait(false);
                    if (!token.IsCancellationRequested)
                        feed.RequestIfWaiting(subscription, requestKeyFrame);
                }
                catch { }
            }, token);

            try
            {
                OpenPlayer();
            }
            catch (Exception ex)
            {
                Detach();
                VoiceDiagnostics.Log("Видео RX: запуск декодера", ex);
            }
        }

        private void OpenPlayer()
        {
            var props = VideoEncodingProperties.CreateH264();
            props.Width = 640;
            props.Height = 480;
            props.Bitrate = 1_500_000;

            var descriptor = new VideoStreamDescriptor(props);
            var mss = _mss = new MediaStreamSource(descriptor)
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

            var player = _player = new MediaPlayer
            {
                AutoPlay = true,
                IsMuted = true,
                AudioCategory = MediaPlayerAudioCategory.Communications
            };

            if (ApiInformation.IsPropertyPresent("Windows.Media.Playback.MediaPlayer", "RealTimePlayback"))
                player.RealTimePlayback = true;

            player.MediaFailed += OnMediaFailed;
            player.Source = MediaSource.CreateFromMediaStreamSource(mss);
            _element.SetMediaPlayer(player);
        }

        public void Detach()
        {
            var feed = _activeFeed;
            _activeFeed = null;
            feed?.Detach(Interlocked.Exchange(ref _subscription, null));
            var cts = Interlocked.Exchange(ref _cts, null);
            try { cts?.Cancel(); } catch { }
            try { cts?.Dispose(); } catch { }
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
            MediaStreamSourceSampleRequestDeferral deferral = null;
            try
            {
                deferral = args.Request.GetDeferral();
                var feed = _activeFeed;
                var subscription = _subscription;
                var cts = _cts;
                if (feed == null || subscription == null || cts == null || cts.IsCancellationRequested ||
                    !ReferenceEquals(sender, _mss) || Volatile.Read(ref _disposed) != 0)
                    return;

                var pkt = await feed.NextFrameAsync(subscription, cts.Token).ConfigureAwait(false);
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
                    _ = _dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                    {
                        if (ReferenceEquals(subscription, _subscription))
                            FirstFrameRendered?.Invoke(this, uid);
                    });
                }
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log($"Видео RX декодер ошибка: {ex.Message}");
                try { args.Request.Sample = null; } catch (Exception) { }
            }
            finally
            {
                try { deferral?.Complete(); } catch (Exception) { }
            }
        }

        private void OnClosed(MediaStreamSource sender, MediaStreamSourceClosedEventArgs args)
        {
            VoiceDiagnostics.Log($"Видео RX MediaStreamSource закрыт: {args.Request?.Reason}");
        }

        private void OnMediaFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args)
        {
            VoiceDiagnostics.Log($"Видео RX MediaPlayer Failed: {args.Error} - {args.ErrorMessage}");
            _ = _dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            {
                if (ReferenceEquals(sender, _player))
                    Detach();
            });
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
