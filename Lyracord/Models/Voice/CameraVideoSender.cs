using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Unicord.Universal.Services;
using Lyracord.Voice;
using Windows.ApplicationModel.Core;
using Windows.Devices.Enumeration;
using Windows.Foundation.Metadata;
using Windows.Graphics.Display;
using Windows.Graphics.Imaging;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.MediaProperties;
using Windows.UI.Core;
using Windows.UI.Xaml.Controls;
using WinRtBuffer = Windows.Storage.Streams.Buffer;

namespace Unicord.Universal.Models.Voice
{
    /// <summary>
    /// Captures local camera frames via MediaCapture + MediaFrameReader (video-only, never touching microphone),
    /// encodes H.264 Annex B frames through <see cref="H264VideoEncoder"/>, and feeds them to <see cref="VoiceClient"/>.
    /// Also drives an optional local <see cref="CaptureElement"/> preview when the call UI is visible.
    /// </summary>
    internal sealed class CameraVideoSender
    {
        private const uint LandscapeWidth = 480;
        private const uint LandscapeHeight = 360;
        private const uint TargetFps = 15;
        private const uint TargetBitrateBps = 500_000;
        private const long MinFrameIntervalMs = 66; // ~15 fps cap

        private sealed class PendingRawFrame
        {
            public WinRtBuffer Buffer;
            public uint SrcWidth;
            public uint SrcHeight;
            public int Stride;
            public int PixelFormatCode;
            public int RotationDeg;
            public uint RtpTimestamp90k;
        }

        private readonly VoiceClient _client;
        private readonly SemaphoreSlim _lifecycleLock = new SemaphoreSlim(1, 1);
        private readonly object _encodeLock = new object();
        private readonly object _mailboxLock = new object();
        private readonly Stopwatch _clock = Stopwatch.StartNew();

        private List<DeviceInformation> _cameras = new List<DeviceInformation>();
        private int _cameraIndex;
        private DeviceInformation _currentCamera;

        private MediaCapture _mediaCapture;
        private MediaFrameReader _frameReader;
        private H264VideoEncoder _encoder;
        private WinRtBuffer _freeBuffer;
        private PendingRawFrame _pendingFrame;
        private SemaphoreSlim _workSignal;
        private CancellationTokenSource _workerCts;
        private Task _workerTask;
        private uint _encodedWidth = LandscapeWidth;
        private uint _encodedHeight = LandscapeHeight;

        private CaptureElement _previewElement;
        private bool _previewStarted;

        private CoreDispatcher _uiDispatcher;
        private DisplayInformation _displayInfo;
        private DisplayOrientations _nativeOrientation = DisplayOrientations.Landscape;
        private volatile int _cachedDisplayClockwiseDeg;
        private volatile int _cachedRotationDeg;
        private long _lastAcceptedMs = -MinFrameIntervalMs;
        private long _prevAcceptedMs = -1;
        private long _windowStartMs;
        private long _windowLastArrived;
        private long _windowMaxGapMs;
        private long _rawCallbacks;
        private long _framesArrived;
        private long _framesDroppedBusy;
        private long _framesEncoded;
        private long _framesSent;
        private long _totalEncodeMs;
        private long _maxEncodeMs;
        private long _totalSendMs;
        private long _maxSendMs;
        private long _keyFrameRequests;
        private long _nextTelemetryArrived = 75;
        private volatile bool _started;
        private volatile bool _disposed;

        public CameraVideoSender(VoiceClient client)
        {
            _client = client ?? throw new ArgumentNullException(nameof(client));
        }

        public bool IsRunning => _started && !_disposed;
        public bool CanSwitchCamera => _cameras.Count > 1;
        public bool IsFrontCamera => _currentCamera?.EnclosureLocation?.Panel == Windows.Devices.Enumeration.Panel.Front;
        public uint EncodedWidth => _encodedWidth;
        public uint EncodedHeight => _encodedHeight;

        public event EventHandler PreviewStateChanged;
        public event EventHandler<string> Failed;

        public async Task StartAsync()
        {
            await _lifecycleLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_disposed || _started)
                    return;

                var devices = await DeviceInformation.FindAllAsync(DeviceClass.VideoCapture);
                _cameras = devices?.ToList() ?? new List<DeviceInformation>();
                if (_cameras.Count == 0)
                    throw new InvalidOperationException("No video capture device found.");

                // Prefer front-facing camera for calls when available
                var frontIdx = _cameras.FindIndex(d => d.EnclosureLocation?.Panel == Windows.Devices.Enumeration.Panel.Front);
                _cameraIndex = frontIdx >= 0 ? frontIdx : 0;

                await InitDisplayWatcherAsync().ConfigureAwait(false);
                await StartCameraCoreAsync(_cameras[_cameraIndex]).ConfigureAwait(false);

                _client.LocalKeyFrameRequested += OnLocalKeyFrameRequested;
                _started = true;
            }
            catch
            {
                await StopCameraCoreAsync(notifyServer: true).ConfigureAwait(false);
                throw;
            }
            finally
            {
                _lifecycleLock.Release();
            }
        }

        public async Task SwitchCameraAsync()
        {
            await _lifecycleLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_disposed || !_started || _cameras.Count <= 1)
                    return;

                _cameraIndex = (_cameraIndex + 1) % _cameras.Count;
                var nextCamera = _cameras[_cameraIndex];
                var previewTarget = _previewElement;

                await StopPreviewCoreAsync().ConfigureAwait(false);
                await StopCameraCoreAsync(notifyServer: false).ConfigureAwait(false);
                await StartCameraCoreAsync(nextCamera).ConfigureAwait(false);

                if (previewTarget != null)
                    await StartPreviewCoreAsync(previewTarget).ConfigureAwait(false);

                PreviewStateChanged?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log($"Видео: ошибка переключения камеры: {ex.Message}");
                Failed?.Invoke(this, ex.Message);
            }
            finally
            {
                _lifecycleLock.Release();
            }
        }

        public async Task AttachPreviewAsync(CaptureElement element)
        {
            if (element == null)
                return;

            await _lifecycleLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_disposed)
                    return;

                _previewElement = element;
                if (_mediaCapture != null)
                    await StartPreviewCoreAsync(element).ConfigureAwait(false);
            }
            finally
            {
                _lifecycleLock.Release();
            }
        }

        public async Task DetachPreviewAsync(CaptureElement expectedElement = null)
        {
            await _lifecycleLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (expectedElement != null && !ReferenceEquals(_previewElement, expectedElement))
                    return;

                await StopPreviewCoreAsync().ConfigureAwait(false);
                _previewElement = null;
            }
            finally
            {
                _lifecycleLock.Release();
            }
        }

        public async Task DisposeAsync()
        {
            _disposed = true;
            _started = false;
            _client.LocalKeyFrameRequested -= OnLocalKeyFrameRequested;

            await _lifecycleLock.WaitAsync().ConfigureAwait(false);
            try
            {
                await StopPreviewCoreAsync().ConfigureAwait(false);
                _previewElement = null;
                await StopCameraCoreAsync(notifyServer: true).ConfigureAwait(false);
                await UnhookDisplayWatcherAsync().ConfigureAwait(false);
            }
            finally
            {
                _lifecycleLock.Release();
            }
        }

        private async Task StartCameraCoreAsync(DeviceInformation camera)
        {
            _currentCamera = camera;
            UpdateCachedRotation();

            MediaCapture capture = null;
            MediaFrameReader reader = null;
            try
            {
                capture = await InitializeCaptureAsync(camera.Id).ConfigureAwait(false);
                capture.Failed += OnMediaCaptureFailed;

                var source = PickFrameSource(capture);
                if (source == null)
                    throw new NotSupportedException("Camera exposes no compatible color video frame source.");

                var bestFormat = PickBestFormat(source);
                if (bestFormat != null)
                {
                    try
                    {
                        await source.SetFormatAsync(bestFormat);
                    }
                    catch (Exception ex)
                    {
                        VoiceDiagnostics.Log($"Видео: SetFormatAsync не применён ({ex.Message})");
                    }
                }

                var (encW, encH) = GetTargetDimensions(_cachedRotationDeg);
                lock (_encodeLock)
                {
                    _encoder?.Dispose();
                    _encoder = new H264VideoEncoder(encW, encH, TargetFps, TargetBitrateBps);
                    _encodedWidth = encW;
                    _encodedHeight = encH;
                }

                lock (_mailboxLock)
                {
                    _pendingFrame = null;
                    _freeBuffer = null;
                }

                Interlocked.Exchange(ref _lastAcceptedMs, -MinFrameIntervalMs);
                Interlocked.Exchange(ref _prevAcceptedMs, -1);
                Interlocked.Exchange(ref _windowStartMs, _clock.ElapsedMilliseconds);
                Interlocked.Exchange(ref _windowLastArrived, 0);
                Interlocked.Exchange(ref _windowMaxGapMs, 0);
                Interlocked.Exchange(ref _rawCallbacks, 0);
                Interlocked.Exchange(ref _framesArrived, 0);
                Interlocked.Exchange(ref _framesDroppedBusy, 0);
                Interlocked.Exchange(ref _framesEncoded, 0);
                Interlocked.Exchange(ref _framesSent, 0);
                Interlocked.Exchange(ref _totalEncodeMs, 0);
                Interlocked.Exchange(ref _maxEncodeMs, 0);
                Interlocked.Exchange(ref _totalSendMs, 0);
                Interlocked.Exchange(ref _maxSendMs, 0);
                Interlocked.Exchange(ref _keyFrameRequests, 0);
                _nextTelemetryArrived = 75;

                var cts = new CancellationTokenSource();
                var signal = new SemaphoreSlim(0, 1);
                _workerCts = cts;
                _workSignal = signal;
                _workerTask = Task.Run(() => RunEncodeLoopAsync(signal, cts.Token));

                reader = await capture.CreateFrameReaderAsync(source);
                if (ApiInformation.IsPropertyPresent("Windows.Media.Capture.Frames.MediaFrameReader", "AcquisitionMode"))
                    reader.AcquisitionMode = MediaFrameReaderAcquisitionMode.Realtime;

                reader.FrameArrived += OnFrameArrived;
                var startStatus = await reader.StartAsync();
                if (startStatus != MediaFrameReaderStartStatus.Success)
                    throw new InvalidOperationException($"MediaFrameReader failed to start: {startStatus}");

                _mediaCapture = capture;
                _frameReader = reader;

                _client.SetVideoSending(true, encW, encH, TargetFps);

                var fmt = source.CurrentFormat;
                var fmtRate = fmt?.FrameRate;
                var fmtFps = (fmtRate != null && fmtRate.Denominator > 0)
                    ? ((double)fmtRate.Numerator / fmtRate.Denominator).ToString("0.#")
                    : "?";
                var rawEnclosure = camera.EnclosureLocation?.RotationAngleInDegreesClockwise ?? 0;
                VoiceDiagnostics.Log(
                    $"Видео TX: камера='{camera.Name}', panel={camera.EnclosureLocation?.Panel}, " +
                    $"rawEnc={rawEnclosure}°, native={_nativeOrientation}, dispCW={_cachedDisplayClockwiseDeg}°, rot={_cachedRotationDeg}°, " +
                    $"src={fmt?.VideoFormat?.Width}x{fmt?.VideoFormat?.Height}@{fmtFps}fps {fmt?.Subtype}, " +
                    $"enc={encW}x{encH}, encoder={_encoder.EncoderName} (hw={_encoder.IsHardware})");
            }
            catch
            {
                if (reader != null)
                {
                    reader.FrameArrived -= OnFrameArrived;
                    try { await reader.StopAsync().AsTask().ConfigureAwait(false); } catch { }
                    try { reader.Dispose(); } catch { }
                }

                await StopWorkerAndClearBuffersAsync().ConfigureAwait(false);

                lock (_encodeLock)
                {
                    try { _encoder?.Dispose(); } catch { }
                    _encoder = null;
                }

                if (capture != null)
                {
                    capture.Failed -= OnMediaCaptureFailed;
                    try { capture.Dispose(); } catch { }
                }
                throw;
            }
        }

        private async Task StopCameraCoreAsync(bool notifyServer)
        {
            var reader = _frameReader;
            _frameReader = null;
            if (reader != null)
            {
                reader.FrameArrived -= OnFrameArrived;
                try { await reader.StopAsync(); } catch { }
                try { reader.Dispose(); } catch { }
            }

            await StopWorkerAndClearBuffersAsync().ConfigureAwait(false);

            var capture = _mediaCapture;
            _mediaCapture = null;
            if (capture != null)
            {
                capture.Failed -= OnMediaCaptureFailed;
                try { capture.Dispose(); } catch { }
            }

            lock (_encodeLock)
            {
                try { _encoder?.Dispose(); } catch { }
                _encoder = null;
            }

            if (notifyServer)
            {
                try { _client.SetVideoSending(false, 0, 0, 0); } catch { }
            }
        }

        private async Task StopWorkerAndClearBuffersAsync()
        {
            var cts = _workerCts;
            var signal = _workSignal;
            var worker = _workerTask;
            _workerCts = null;
            _workSignal = null;
            _workerTask = null;

            if (cts != null)
            {
                try { cts.Cancel(); } catch { }
            }
            if (signal != null)
            {
                try
                {
                    if (signal.CurrentCount == 0)
                        signal.Release();
                }
                catch { }
            }
            if (worker != null)
            {
                try { await Task.WhenAny(worker, Task.Delay(1500)).ConfigureAwait(false); } catch { }
            }
            try { cts?.Dispose(); } catch { }
            try { signal?.Dispose(); } catch { }

            lock (_mailboxLock)
            {
                _pendingFrame = null;
                _freeBuffer = null;
            }
        }

        private async Task StartPreviewCoreAsync(CaptureElement element)
        {
            if (_mediaCapture == null || element == null)
                return;

            await RunOnUiAsync(() =>
            {
                element.Source = _mediaCapture;
            }).ConfigureAwait(false);

            try
            {
                _mediaCapture.SetPreviewRotation(ToVideoRotation(_cachedRotationDeg));
            }
            catch { }

            if (!_previewStarted)
            {
                try
                {
                    await _mediaCapture.StartPreviewAsync();
                    _previewStarted = true;
                }
                catch (Exception ex)
                {
                    VoiceDiagnostics.Log($"Видео превью: StartPreviewAsync ошибка: {ex.Message}");
                }
            }
        }

        private async Task StopPreviewCoreAsync()
        {
            var capture = _mediaCapture;
            if (_previewStarted && capture != null)
            {
                _previewStarted = false;
                try { await capture.StopPreviewAsync(); } catch { }
            }

            var element = _previewElement;
            if (element != null)
            {
                await RunOnUiAsync(() =>
                {
                    if (element.Source != null)
                        element.Source = null;
                }).ConfigureAwait(false);
            }
        }

        private static async Task<MediaCapture> InitializeCaptureAsync(string deviceId)
        {
            try
            {
                var mc = new MediaCapture();
                await mc.InitializeAsync(new MediaCaptureInitializationSettings
                {
                    VideoDeviceId = deviceId,
                    StreamingCaptureMode = StreamingCaptureMode.Video,
                    MemoryPreference = MediaCaptureMemoryPreference.Cpu,
                    SharingMode = MediaCaptureSharingMode.ExclusiveControl
                });
                return mc;
            }
            catch
            {
                var mc = new MediaCapture();
                await mc.InitializeAsync(new MediaCaptureInitializationSettings
                {
                    VideoDeviceId = deviceId,
                    StreamingCaptureMode = StreamingCaptureMode.Video,
                    MemoryPreference = MediaCaptureMemoryPreference.Cpu,
                    SharingMode = MediaCaptureSharingMode.SharedReadOnly
                });
                return mc;
            }
        }

        private static MediaFrameSource PickFrameSource(MediaCapture capture)
        {
            var colorSources = capture.FrameSources.Values
                .Where(s => s.Info.SourceKind == MediaFrameSourceKind.Color)
                .ToList();

            return colorSources.FirstOrDefault(s => s.Info.MediaStreamType == MediaStreamType.VideoPreview)
                ?? colorSources.FirstOrDefault(s => s.Info.MediaStreamType == MediaStreamType.VideoRecord)
                ?? colorSources.FirstOrDefault();
        }

        private static MediaFrameFormat PickBestFormat(MediaFrameSource source)
        {
            if (source.SupportedFormats == null || source.SupportedFormats.Count == 0)
                return source.CurrentFormat;

            int FormatRank(MediaFrameFormat f)
            {
                var sub = (f.Subtype ?? string.Empty).ToUpperInvariant();
                if (sub == MediaEncodingSubtypes.Nv12.ToUpperInvariant()) return 0;
                if (sub == MediaEncodingSubtypes.Yuy2.ToUpperInvariant()) return 1;
                if (sub == MediaEncodingSubtypes.Bgra8.ToUpperInvariant()) return 2;
                return 5;
            }

            double GetFps(MediaFrameFormat f)
            {
                var r = f.FrameRate;
                return r.Denominator > 0 ? (double)r.Numerator / r.Denominator : 30.0;
            }

            return source.SupportedFormats
                .Where(f => f.VideoFormat != null && f.VideoFormat.Width >= 320 && f.VideoFormat.Height >= 240 && f.VideoFormat.Width <= 1280 && f.VideoFormat.Height <= 720)
                .OrderBy(FormatRank)
                .ThenBy(f => GetFps(f) >= 14.5 ? 0 : 1)
                .ThenBy(f => f.VideoFormat.Width >= 480 && f.VideoFormat.Height >= 360 ? 0 : 1)
                .ThenBy(f => (long)f.VideoFormat.Width * f.VideoFormat.Height)
                .ThenByDescending(GetFps)
                .FirstOrDefault() ?? source.CurrentFormat;
        }

        private void OnFrameArrived(MediaFrameReader sender, MediaFrameArrivedEventArgs args)
        {
            Interlocked.Increment(ref _rawCallbacks);
            SoftwareBitmap ownedConverted = null;
            SoftwareBitmap copiedFromSurface = null;
            WinRtBuffer staging = null;
            uint srcW = 0, srcH = 0;
            int stride = 0, pixFmtCode = 0;
            int rotDeg = 0;
            uint rtpTs90k = 0;
            bool captured = false;

            try
            {
                using (var frame = sender.TryAcquireLatestFrame())
                {
                    var videoFrame = frame?.VideoMediaFrame;
                    if (_disposed || !_started || videoFrame == null)
                        return;

                    var nowMs = _clock.ElapsedMilliseconds;
                    if (nowMs - Interlocked.Read(ref _lastAcceptedMs) < MinFrameIntervalMs)
                        return;

                    using (var frameBmp = videoFrame.SoftwareBitmap)
                    {
                        var srcBmp = frameBmp;
                        if (srcBmp == null)
                        {
                            using (var surface = videoFrame.Direct3DSurface)
                            {
                                if (surface != null)
                                {
                                    try
                                    {
                                        copiedFromSurface = SoftwareBitmap.CreateCopyFromSurfaceAsync(surface).AsTask().GetAwaiter().GetResult();
                                        srcBmp = copiedFromSurface;
                                    }
                                    catch
                                    {
                                        return;
                                    }
                                }
                            }
                        }

                        if (srcBmp == null || srcBmp.PixelWidth <= 0 || srcBmp.PixelHeight <= 0)
                            return;

                        int requiredBytes;
                        switch (srcBmp.BitmapPixelFormat)
                        {
                            case BitmapPixelFormat.Nv12:
                                pixFmtCode = 0;
                                stride = srcBmp.PixelWidth;
                                requiredBytes = srcBmp.PixelWidth * srcBmp.PixelHeight * 3 / 2;
                                break;
                            case BitmapPixelFormat.Bgra8:
                                pixFmtCode = 1;
                                stride = srcBmp.PixelWidth * 4;
                                requiredBytes = stride * srcBmp.PixelHeight;
                                break;
                            case BitmapPixelFormat.Yuy2:
                                pixFmtCode = 2;
                                stride = srcBmp.PixelWidth * 2;
                                requiredBytes = stride * srcBmp.PixelHeight;
                                break;
                            default:
                                ownedConverted = SoftwareBitmap.Convert(srcBmp, BitmapPixelFormat.Bgra8);
                                srcBmp = ownedConverted;
                                pixFmtCode = 1;
                                stride = srcBmp.PixelWidth * 4;
                                requiredBytes = stride * srcBmp.PixelHeight;
                                break;
                        }

                        srcW = (uint)srcBmp.PixelWidth;
                        srcH = (uint)srcBmp.PixelHeight;

                        lock (_mailboxLock)
                        {
                            staging = _freeBuffer;
                            _freeBuffer = null;
                        }

                        if (staging == null || staging.Capacity < (uint)requiredBytes)
                            staging = new WinRtBuffer((uint)requiredBytes);

                        try
                        {
                            srcBmp.CopyToBuffer(staging);
                        }
                        catch (ArgumentException)
                        {
                            // Drivers on W10M / YUY2 / stride-padded NV12 can reject tight CopyToBuffer; normalize via BGRA8 once.
                            var converted = SoftwareBitmap.Convert(srcBmp, BitmapPixelFormat.Bgra8);
                            ownedConverted?.Dispose();
                            ownedConverted = converted;
                            srcBmp = converted;
                            pixFmtCode = 1;
                            srcW = (uint)srcBmp.PixelWidth;
                            srcH = (uint)srcBmp.PixelHeight;
                            stride = srcBmp.PixelWidth * 4;
                            requiredBytes = stride * srcBmp.PixelHeight;
                            if (staging.Capacity < (uint)requiredBytes)
                                staging = new WinRtBuffer((uint)requiredBytes);
                            srcBmp.CopyToBuffer(staging);
                        }

                        Interlocked.Exchange(ref _lastAcceptedMs, nowMs);
                        var prevAccepted = Interlocked.Exchange(ref _prevAcceptedMs, nowMs);
                        if (prevAccepted >= 0)
                            UpdateMax(ref _windowMaxGapMs, nowMs - prevAccepted);
                        rotDeg = _cachedRotationDeg;
                        rtpTs90k = (uint)((_clock.ElapsedTicks * 90000L) / Stopwatch.Frequency);
                        captured = true;
                    }
                }

                if (!captured || _disposed || !_started)
                    return;

                var arrived = Interlocked.Increment(ref _framesArrived);
                if (arrived == 1)
                {
                    Interlocked.Exchange(ref _windowStartMs, _clock.ElapsedMilliseconds);
                    VoiceDiagnostics.Log($"Видео TX: первый кадр с камеры {srcW}x{srcH} fmt={pixFmtCode}");
                }

                var next = new PendingRawFrame
                {
                    Buffer = staging,
                    SrcWidth = srcW,
                    SrcHeight = srcH,
                    Stride = stride,
                    PixelFormatCode = pixFmtCode,
                    RotationDeg = rotDeg,
                    RtpTimestamp90k = rtpTs90k
                };
                staging = null;

                lock (_mailboxLock)
                {
                    if (_pendingFrame != null)
                    {
                        if (_freeBuffer == null || _pendingFrame.Buffer.Capacity >= _freeBuffer.Capacity)
                            _freeBuffer = _pendingFrame.Buffer;
                        Interlocked.Increment(ref _framesDroppedBusy);
                    }
                    _pendingFrame = next;
                }

                var signal = _workSignal;
                if (signal != null)
                {
                    try
                    {
                        if (signal.CurrentCount == 0)
                            signal.Release();
                    }
                    catch (SemaphoreFullException) { }
                    catch (ObjectDisposedException) { }
                }
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log($"Видео TX захват ошибка: {ex.Message}");
            }
            finally
            {
                if (staging != null && !_disposed && _workerCts != null)
                {
                    lock (_mailboxLock)
                    {
                        if (_freeBuffer == null || staging.Capacity >= _freeBuffer.Capacity)
                            _freeBuffer = staging;
                    }
                }
                ownedConverted?.Dispose();
                copiedFromSurface?.Dispose();
            }
        }

        private async Task RunEncodeLoopAsync(SemaphoreSlim signal, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && !_disposed)
            {
                try
                {
                    await signal.WaitAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }

                if (ct.IsCancellationRequested || _disposed)
                    break;

                PendingRawFrame work;
                lock (_mailboxLock)
                {
                    work = _pendingFrame;
                    _pendingFrame = null;
                }

                if (work == null)
                    continue;

                StreamFrame encoded = null;
                long encodeMs = 0;
                string encoderName = null;
                bool encoderHw = false;

                try
                {
                    var (targetW, targetH) = GetTargetDimensions(work.RotationDeg);
                    var encStartMs = _clock.ElapsedMilliseconds;

                    lock (_encodeLock)
                    {
                        if (_disposed || ct.IsCancellationRequested)
                            break;

                        if (_encoder == null || _encodedWidth != targetW || _encodedHeight != targetH)
                        {
                            _encoder?.Dispose();
                            _encoder = new H264VideoEncoder(targetW, targetH, TargetFps, TargetBitrateBps);
                            _encodedWidth = targetW;
                            _encodedHeight = targetH;
                            _client.SetVideoSending(true, targetW, targetH, TargetFps);
                        }

                        encoded = _encoder.EncodeFrame(
                            work.Buffer,
                            work.SrcWidth,
                            work.SrcHeight,
                            work.Stride,
                            work.PixelFormatCode,
                            work.RotationDeg,
                            work.RtpTimestamp90k);
                        encoderName = _encoder.EncoderName;
                        encoderHw = _encoder.IsHardware;
                    }

                    encodeMs = _clock.ElapsedMilliseconds - encStartMs;
                }
                catch (Exception ex)
                {
                    VoiceDiagnostics.Log($"Видео TX кодирование ошибка: {ex.Message}");
                }
                finally
                {
                    if (!_disposed && !ct.IsCancellationRequested)
                    {
                        lock (_mailboxLock)
                        {
                            if (_freeBuffer == null || work.Buffer.Capacity >= _freeBuffer.Capacity)
                                _freeBuffer = work.Buffer;
                        }
                    }
                }

                Interlocked.Add(ref _totalEncodeMs, encodeMs);
                UpdateMax(ref _maxEncodeMs, encodeMs);

                if (ct.IsCancellationRequested || _disposed)
                    break;

                var arrived = Interlocked.Read(ref _framesArrived);
                if (encoded != null && encoded.Data != null && encoded.Data.Length > 0)
                {
                    var encCount = Interlocked.Increment(ref _framesEncoded);
                    var sendStartMs = _clock.ElapsedMilliseconds;
                    try
                    {
                        _client.SendVideoFrame(encoded.Data, encoded.RtpTimestamp, encoded.IsKeyFrame);
                    }
                    catch (Exception ex)
                    {
                        VoiceDiagnostics.Log($"Видео TX отправка ошибка: {ex.Message}");
                        continue;
                    }

                    var sendMs = _clock.ElapsedMilliseconds - sendStartMs;
                    Interlocked.Add(ref _totalSendMs, sendMs);
                    UpdateMax(ref _maxSendMs, sendMs);

                    var sentCount = Interlocked.Increment(ref _framesSent);
                    if (sentCount == 1)
                    {
                        VoiceDiagnostics.Log(
                            $"Видео TX: первый кадр H.264 отправлен ({encoded.Data.Length} Б, key={encoded.IsKeyFrame}, " +
                            $"encoder={encoderName}, hw={encoderHw}, enc={encodeMs}мс, send={sendMs}мс)");
                    }
                    else if (arrived >= _nextTelemetryArrived)
                    {
                        _nextTelemetryArrived = arrived + 75;
                        LogPeriodicTelemetry(arrived, encCount, sentCount, encoderName, encoderHw);
                    }
                }
                else if (arrived == 10 || arrived >= _nextTelemetryArrived)
                {
                    if (arrived >= _nextTelemetryArrived)
                        _nextTelemetryArrived = arrived + 75;
                    LogPeriodicTelemetry(arrived, Interlocked.Read(ref _framesEncoded), Interlocked.Read(ref _framesSent), encoderName, encoderHw);
                }
            }
        }

        private void LogPeriodicTelemetry(long arrived, long encCount, long sentCount, string encoderName, bool encoderHw)
        {
            var nowMs = _clock.ElapsedMilliseconds;
            var winStart = Interlocked.Exchange(ref _windowStartMs, nowMs);
            var prevArrived = Interlocked.Exchange(ref _windowLastArrived, arrived);
            var winElapsedMs = Math.Max(1L, nowMs - winStart);
            var winFrames = Math.Max(0L, arrived - prevArrived);
            var fps = (winFrames * 1000.0) / winElapsedMs;
            var maxGap = Interlocked.Exchange(ref _windowMaxGapMs, 0);
            var rawCb = Interlocked.Read(ref _rawCallbacks);

            var dropped = Interlocked.Read(ref _framesDroppedBusy);
            var attempts = encCount > 0 ? encCount : Math.Max(1, arrived - dropped);
            var avgEnc = Interlocked.Read(ref _totalEncodeMs) / Math.Max(1, attempts);
            var maxEnc = Interlocked.Read(ref _maxEncodeMs);
            var avgSend = Interlocked.Read(ref _totalSendMs) / Math.Max(1, sentCount);
            var maxSend = Interlocked.Read(ref _maxSendMs);
            var kfReq = Interlocked.Read(ref _keyFrameRequests);

            VoiceDiagnostics.Log(
                $"Видео TX: arrived={arrived}, fps={fps:0.0}, maxGap={maxGap}мс, rawCb={rawCb}, drop={dropped}, enc={encCount}, sent={sentCount}, " +
                $"avgEnc={avgEnc}мс (max {maxEnc}), avgSend={avgSend}мс (max {maxSend}), kfReq={kfReq}, " +
                $"encoder={encoderName} (hw={encoderHw})");
        }

        private static void UpdateMax(ref long target, long value)
        {
            long initial;
            do
            {
                initial = Interlocked.Read(ref target);
                if (value <= initial)
                    return;
            }
            while (Interlocked.CompareExchange(ref target, value, initial) != initial);
        }

        private void OnLocalKeyFrameRequested(object sender, uint ssrc)
        {
            Interlocked.Increment(ref _keyFrameRequests);
            lock (_encodeLock)
            {
                try { _encoder?.RequestKeyFrame(); } catch { }
            }
        }

        private void OnMediaCaptureFailed(MediaCapture sender, MediaCaptureFailedEventArgs errorEventArgs)
        {
            VoiceDiagnostics.Log($"Видео: MediaCapture Failed (0x{errorEventArgs.Code:X8}): {errorEventArgs.Message}");
            Failed?.Invoke(this, errorEventArgs.Message);
        }

        private async Task InitDisplayWatcherAsync()
        {
            try
            {
                _uiDispatcher = CoreApplication.MainView?.Dispatcher;
            }
            catch { }

            if (_uiDispatcher == null)
                return;

            await RunOnUiAsync(() =>
            {
                try
                {
                    _displayInfo = DisplayInformation.GetForCurrentView();
                    _nativeOrientation = _displayInfo.NativeOrientation;
                    _cachedDisplayClockwiseDeg = ConvertDisplayOrientationToClockwiseDegrees(_nativeOrientation, _displayInfo.CurrentOrientation);
                    _displayInfo.OrientationChanged += OnDisplayOrientationChanged;
                }
                catch { }
            }).ConfigureAwait(false);
        }

        private async Task UnhookDisplayWatcherAsync()
        {
            var di = _displayInfo;
            _displayInfo = null;
            if (di == null)
                return;

            await RunOnUiAsync(() =>
            {
                try { di.OrientationChanged -= OnDisplayOrientationChanged; } catch { }
            }).ConfigureAwait(false);
        }

        private void OnDisplayOrientationChanged(DisplayInformation sender, object args)
        {
            _cachedDisplayClockwiseDeg = ConvertDisplayOrientationToClockwiseDegrees(_nativeOrientation, sender.CurrentOrientation);
            UpdateCachedRotation();

            var mc = _mediaCapture;
            if (mc != null && _previewStarted)
            {
                try { mc.SetPreviewRotation(ToVideoRotation(_cachedRotationDeg)); } catch { }
            }
        }

        private void UpdateCachedRotation()
        {
            var loc = _currentCamera?.EnclosureLocation;
            if (loc == null || loc.Panel == Windows.Devices.Enumeration.Panel.Unknown)
            {
                _cachedRotationDeg = 0;
                return;
            }

            var enclosure = (int)loc.RotationAngleInDegreesClockwise;
            // Some Windows 10 Mobile / Lumia camera drivers report 0° despite landscape sensor mounting.
            if (enclosure == 0 && _nativeOrientation == DisplayOrientations.Portrait)
                enclosure = (loc.Panel == Windows.Devices.Enumeration.Panel.Front) ? 270 : 90;
            var rot = (enclosure - _cachedDisplayClockwiseDeg + 720) % 360;
            _cachedRotationDeg = NormalizeRightAngle(rot);
        }

        private static int ConvertDisplayOrientationToClockwiseDegrees(DisplayOrientations native, DisplayOrientations current)
        {
            if (native == DisplayOrientations.Portrait)
            {
                switch (current)
                {
                    case DisplayOrientations.Landscape: return 90;
                    case DisplayOrientations.PortraitFlipped: return 180;
                    case DisplayOrientations.LandscapeFlipped: return 270;
                    default: return 0;
                }
            }

            switch (current)
            {
                case DisplayOrientations.Portrait: return 90;
                case DisplayOrientations.LandscapeFlipped: return 180;
                case DisplayOrientations.PortraitFlipped: return 270;
                default: return 0;
            }
        }

        private static int NormalizeRightAngle(int deg)
        {
            int r = ((deg % 360) + 360) % 360;
            if (r >= 45 && r < 135) return 90;
            if (r >= 135 && r < 225) return 180;
            if (r >= 225 && r < 315) return 270;
            return 0;
        }

        private static (uint width, uint height) GetTargetDimensions(int rotationDeg) =>
            (rotationDeg == 90 || rotationDeg == 270)
                ? (LandscapeHeight, LandscapeWidth)
                : (LandscapeWidth, LandscapeHeight);

        private static VideoRotation ToVideoRotation(int deg)
        {
            switch (NormalizeRightAngle(deg))
            {
                case 90: return VideoRotation.Clockwise90Degrees;
                case 180: return VideoRotation.Clockwise180Degrees;
                case 270: return VideoRotation.Clockwise270Degrees;
                default: return VideoRotation.None;
            }
        }

        private async Task RunOnUiAsync(Action action)
        {
            if (_uiDispatcher == null || _uiDispatcher.HasThreadAccess)
            {
                action();
                return;
            }
            await _uiDispatcher.RunAsync(CoreDispatcherPriority.Normal, () => action());
        }
    }
}
