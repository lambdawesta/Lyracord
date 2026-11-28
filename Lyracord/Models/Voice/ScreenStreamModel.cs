using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using DSharpPlus;
using DSharpPlus.Entities;
using DSharpPlus.EventArgs;
using DSharpPlus.Net.Abstractions;
using Lyracord.Voice;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Unicord.Universal.Services;
using Windows.Devices.Sensors;

namespace Unicord.Universal.Models.Voice
{
    /// <summary>
    /// Broadcasts the device screen as a full Discord Go Live stream (OP 18 STREAM_CREATE -> DAVE E2EE H.264)
    /// using native DXGI Desktop Duplication and hardware D3D11 downscaling inside <see cref="ScreenStreamer"/>.
    /// </summary>
    internal sealed class ScreenStreamModel
    {
        private const int OpStreamCreate = 18;
        private const int OpStreamDelete = 19;
        private const int OpStreamSetPaused = 22;

        private readonly DiscordChannel _channel;
        private readonly ulong _currentUserId;
        private readonly string _streamKey;
        private TaskCompletionSource<ulong> _rtcServer;
        private TaskCompletionSource<(string endpoint, string token)> _server;
        private ulong _rtcChannelId;
        private ScreenStreamer _streamer;
        private SimpleOrientationSensor _orientationSensor;
        private Timer _sensorTimer;
        private readonly Stopwatch _sensorClock = Stopwatch.StartNew();
        private readonly object _rotLock = new object();
        private int _rotationMode = -1;
        private int _sensorRot = 0;
        private int _pendingSensorRot = -1;
        private long _pendingSensorTick = 0;
        private int _appliedRot = -99;
        private int _unpausedSent;
        private int _endedRaised;
        private int _disposed;

        private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        public ScreenStreamModel(DiscordChannel channel)
        {
            _channel = channel ?? throw new ArgumentNullException(nameof(channel));
            var discord = DiscordManager.Discord ?? throw new InvalidOperationException("Discord client is not connected.");
            _currentUserId = discord.CurrentUser?.Id ?? throw new InvalidOperationException("Current user is unavailable.");
            _streamKey = channel.GuildId.HasValue
                ? $"guild:{channel.GuildId.Value}:{channel.Id}:{_currentUserId}"
                : $"call:{channel.Id}:{_currentUserId}";
        }

        public string ResolutionText { get; private set; } = string.Empty;
        public bool AudioActive { get; private set; }

        public int RotationMode
        {
            get => Volatile.Read(ref _rotationMode);
            set
            {
                var norm = (value == 0 || value == 90 || value == 180 || value == 270) ? value : -1;
                if (Interlocked.Exchange(ref _rotationMode, norm) == norm)
                    return;
                ApplyRotation(force: true);
                StateChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        public bool AudioMuted
        {
            get => _streamer?.AudioMuted ?? false;
            set
            {
                var s = _streamer;
                if (s != null)
                    s.AudioMuted = value;
            }
        }

        public event EventHandler StateChanged;
        public event EventHandler<uint> Ended;

        public async Task StartAsync()
        {
            var discord = DiscordManager.Discord ?? throw new InvalidOperationException("Discord client is not connected.");
            if (string.IsNullOrEmpty(discord.GatewaySessionId))
                throw new InvalidOperationException("Gateway session is not ready.");

            _rtcServer = new TaskCompletionSource<ulong>(TaskCreationOptions.RunContinuationsAsynchronously);
            _server = new TaskCompletionSource<(string, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
            _rtcChannelId = 0;
            Interlocked.Exchange(ref _unpausedSent, 0);

            discord.UnknownEvent += OnUnknownEvent;
            try
            {
                VoiceDiagnostics.Log($"Экран LIVE: запуск ({_streamKey})");
                var createPayload = new StreamCreatePayload
                {
                    Type = _channel.GuildId.HasValue ? "guild" : "call",
                    GuildId = _channel.GuildId?.ToString(),
                    ChannelId = _channel.Id.ToString(),
                    PreferredRegion = null
                };

#pragma warning disable CS0618
                await discord.SendPayloadAsync((GatewayOpCode)OpStreamCreate, createPayload).ConfigureAwait(false);
#pragma warning restore CS0618

                var timeout = Task.Delay(TimeSpan.FromSeconds(15));
                if (await Task.WhenAny(Task.WhenAll(_rtcServer.Task, _server.Task), timeout).ConfigureAwait(false) == timeout)
                    throw new TimeoutException("Discord не выдал медиа-сервер для трансляции экрана.");

                if (IsDisposed)
                    return;

                var rtcServerId = await _rtcServer.Task.ConfigureAwait(false);
                var (endpoint, token) = await _server.Task.ConfigureAwait(false);
                var daveGroupId = _rtcChannelId != 0
                    ? _rtcChannelId
                    : (rtcServerId > 0 ? rtcServerId - 1 : _channel.Id);

                VoiceDiagnostics.Log($"Экран LIVE: сервер {endpoint?.Split(':')[0]}, daveGroup={daveGroupId}");

                var (renderId, renderName) = await VoiceConnectionModel.PickMediaRenderDeviceAsync().ConfigureAwait(false);
                VoiceDiagnostics.Log($"Экран LIVE: loopback-устройство = '{(string.IsNullOrEmpty(renderName) ? (string.IsNullOrEmpty(renderId) ? "нет" : renderId) : renderName)}'");

                var maxEdge = ScreenShareSettings.MaxLongEdge;
                var fps = ScreenShareSettings.Fps;
                var bitrateBps = ScreenShareSettings.EffectiveBitrateBps;
                VoiceDiagnostics.Log($"Экран LIVE: настройки {maxEdge}@{fps}fps, битрейт {bitrateBps / 1000} кбит/с");

                var options = new ScreenStreamerOptions
                {
                    Endpoint = endpoint,
                    Token = token,
                    SessionId = discord.GatewaySessionId,
                    ServerId = rtcServerId,
                    CurrentUserId = _currentUserId,
                    DaveGroupId = daveGroupId,
                    MaxLongEdge = maxEdge,
                    Fps = fps,
                    BitrateBps = bitrateBps,
                    EnableAudio = !string.IsNullOrEmpty(renderId),
                    AudioDeviceId = renderId
                };

                var streamer = new ScreenStreamer(options);
                streamer.StatusChanged += OnStreamerStatusChanged;
                streamer.Disconnected += OnStreamerDisconnected;
                _streamer = streamer;

                StartOrientationWatcher();
                ApplyRotation(force: true);

                if (IsDisposed)
                {
                    await DisposeAsync().ConfigureAwait(false);
                    return;
                }

                await streamer.ConnectAsync().AsTask().ConfigureAwait(false);
            }
            catch
            {
                await DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        private void StartOrientationWatcher()
        {
            if (!SystemPlatform.Mobile)
                return;

            try
            {
                var sensor = SimpleOrientationSensor.GetDefault();
                if (sensor == null)
                    return;

                int initRot = MapOrientation(sensor.GetCurrentOrientation(), 0);
                lock (_rotLock)
                {
                    _sensorRot = initRot;
                    _pendingSensorRot = -1;
                }

                sensor.OrientationChanged += OnOrientationChanged;
                _orientationSensor = sensor;
                _sensorTimer = new Timer(OnOrientationPoll, null, 500, 500);
            }
            catch (Exception ex)
            {
                Logger.LogError(ex);
            }
        }

        private void StopOrientationWatcher()
        {
            var sensor = Interlocked.Exchange(ref _orientationSensor, null);
            if (sensor != null)
            {
                try { sensor.OrientationChanged -= OnOrientationChanged; } catch { }
            }

            var timer = Interlocked.Exchange(ref _sensorTimer, null);
            if (timer != null)
            {
                try { timer.Dispose(); } catch { }
            }
        }

        private void OnOrientationChanged(SimpleOrientationSensor sender, SimpleOrientationSensorOrientationChangedEventArgs args)
        {
            HandleSensorReading(args.Orientation);
        }

        private void OnOrientationPoll(object state)
        {
            var sensor = _orientationSensor;
            if (sensor == null || IsDisposed)
                return;
            try
            {
                HandleSensorReading(sensor.GetCurrentOrientation());
            }
            catch { }
        }

        private void HandleSensorReading(SimpleOrientation orientation)
        {
            if (IsDisposed)
                return;

            bool shouldApply = false;
            lock (_rotLock)
            {
                int next = MapOrientation(orientation, _sensorRot);
                if (next == _sensorRot)
                {
                    _pendingSensorRot = -1;
                    return;
                }

                long now = _sensorClock.ElapsedMilliseconds;
                if (_pendingSensorRot != next)
                {
                    _pendingSensorRot = next;
                    _pendingSensorTick = now;
                    return;
                }

                if (now - _pendingSensorTick >= 350)
                {
                    _sensorRot = next;
                    _pendingSensorRot = -1;
                    shouldApply = true;
                }
            }

            if (shouldApply && RotationMode < 0)
                ApplyRotation(force: false);
        }

        private void ApplyRotation(bool force)
        {
            var streamer = _streamer;
            if (streamer == null || IsDisposed)
                return;

            int mode;
            int effective;
            lock (_rotLock)
            {
                mode = Volatile.Read(ref _rotationMode);
                effective = mode >= 0 ? mode : (SystemPlatform.Mobile ? _sensorRot : -1);
                if (!force && effective == _appliedRot)
                    return;
                _appliedRot = effective;
            }

            try
            {
                streamer.RotationOverride = effective;
                VoiceDiagnostics.Log($"Экран LIVE: ориентация -> {(mode >= 0 ? "вручную" : "авто")} {(effective >= 0 ? effective + "°" : "DXGI")}");
            }
            catch (Exception ex)
            {
                Logger.LogError(ex);
            }
        }

        private static int MapOrientation(SimpleOrientation orientation, int fallback)
        {
            switch (orientation)
            {
                case SimpleOrientation.NotRotated:
                    return 0;
                case SimpleOrientation.Rotated90DegreesCounterclockwise:
                    return 270;
                case SimpleOrientation.Rotated180DegreesCounterclockwise:
                    return 180;
                case SimpleOrientation.Rotated270DegreesCounterclockwise:
                    return 90;
                default:
                    return fallback;
            }
        }

        private void OnStreamerStatusChanged(object sender, string text)
        {
            if (IsDisposed || string.IsNullOrEmpty(text))
                return;

            VoiceDiagnostics.Log($"Экран LIVE: {text}");
            if (text.StartsWith("streaming:", StringComparison.Ordinal))
            {
                ResolutionText = text.Substring("streaming:".Length).Replace("x", "×");
                if (Interlocked.Exchange(ref _unpausedSent, 1) == 0)
                {
                    _ = SendPausedStateAsync(false);
                }
                StateChanged?.Invoke(this, EventArgs.Empty);
            }
            else if (text.StartsWith("audio:ok:", StringComparison.Ordinal))
            {
                AudioActive = true;
                StateChanged?.Invoke(this, EventArgs.Empty);
            }
            else if (text.StartsWith("audio_error:", StringComparison.Ordinal))
            {
                AudioActive = false;
                StateChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        private void OnStreamerDisconnected(object sender, uint code)
        {
            VoiceDiagnostics.Log($"Экран LIVE: соединение закрыто (код {code})");
            if (!IsDisposed && Interlocked.Exchange(ref _endedRaised, 1) == 0)
                Ended?.Invoke(this, code);
        }

        private async Task SendPausedStateAsync(bool paused)
        {
            var discord = DiscordManager.Discord;
            if (discord == null || IsDisposed)
                return;
            try
            {
#pragma warning disable CS0618
                await discord.SendPayloadAsync((GatewayOpCode)OpStreamSetPaused, new StreamPausedPayload
                {
                    StreamKey = _streamKey,
                    Paused = paused
                }).ConfigureAwait(false);
#pragma warning restore CS0618
            }
            catch (Exception ex)
            {
                Logger.LogError(ex);
            }
        }

        private Task OnUnknownEvent(DiscordClient client, UnknownEventArgs e)
        {
            if (!e.EventName.StartsWith("STREAM_", StringComparison.Ordinal))
                return Task.CompletedTask;

            if (e.EventName != "STREAM_CREATE" && e.EventName != "STREAM_SERVER_UPDATE" && e.EventName != "STREAM_DELETE")
                return Task.CompletedTask;

            try
            {
                var data = JObject.Parse(e.Json);
                if ((string)data["stream_key"] != _streamKey)
                    return Task.CompletedTask;

                switch (e.EventName)
                {
                    case "STREAM_CREATE":
                        if (ulong.TryParse((string)data["rtc_channel_id"], out var rtcChannelId))
                            _rtcChannelId = rtcChannelId;
                        if (ulong.TryParse((string)data["rtc_server_id"], out var rtcServerId))
                            _rtcServer?.TrySetResult(rtcServerId);
                        break;
                    case "STREAM_SERVER_UPDATE":
                        var ep = (string)data["endpoint"];
                        var tok = (string)data["token"];
                        if (!string.IsNullOrEmpty(ep) && !string.IsNullOrEmpty(tok))
                            _server?.TrySetResult((ep, tok));
                        break;
                    case "STREAM_DELETE":
                        VoiceDiagnostics.Log("Экран LIVE: шлюз прислал STREAM_DELETE");
                        if (!IsDisposed && Interlocked.Exchange(ref _endedRaised, 1) == 0)
                            Ended?.Invoke(this, 0);
                        break;
                }
            }
            catch (Exception ex)
            {
                Logger.LogError(ex);
            }

            return Task.CompletedTask;
        }

        public async Task DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            StopOrientationWatcher();
            _rtcServer?.TrySetCanceled();
            _server?.TrySetCanceled();

            var discord = DiscordManager.Discord;
            if (discord != null)
            {
                discord.UnknownEvent -= OnUnknownEvent;
                try
                {
#pragma warning disable CS0618
                    await discord.SendPayloadAsync((GatewayOpCode)OpStreamDelete, new StreamKeyPayload { StreamKey = _streamKey }).ConfigureAwait(false);
#pragma warning restore CS0618
                }
                catch { }
            }

            var streamer = Interlocked.Exchange(ref _streamer, null);
            if (streamer != null)
            {
                streamer.StatusChanged -= OnStreamerStatusChanged;
                streamer.Disconnected -= OnStreamerDisconnected;
                await Task.Run(() =>
                {
                    try { streamer.Dispose(); }
                    catch (Exception ex) { Logger.LogError(ex); }
                }).ConfigureAwait(false);
            }

            VoiceDiagnostics.Log("Экран LIVE: остановлен");
        }

        private sealed class StreamCreatePayload
        {
            [JsonProperty("type")]
            public string Type { get; set; }

            [JsonProperty("guild_id")]
            public string GuildId { get; set; }

            [JsonProperty("channel_id")]
            public string ChannelId { get; set; }

            [JsonProperty("preferred_region")]
            public string PreferredRegion { get; set; }
        }

        private sealed class StreamPausedPayload
        {
            [JsonProperty("stream_key")]
            public string StreamKey { get; set; }

            [JsonProperty("paused")]
            public bool Paused { get; set; }
        }

        private sealed class StreamKeyPayload
        {
            [JsonProperty("stream_key")]
            public string StreamKey { get; set; }
        }
    }
}
