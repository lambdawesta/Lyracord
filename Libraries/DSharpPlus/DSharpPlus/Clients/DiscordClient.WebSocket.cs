// This file is part of the DSharpPlus project.
//
// Copyright (c) 2015 Mike Santiago
// Copyright (c) 2016-2023 DSharpPlus Contributors
//
// Permission is hereby granted, free of charge, to any person obtaining a copy
// of this software and associated documentation files (the "Software"), to deal
// in the Software without restriction, including without limitation the rights
// to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
// copies of the Software, and to permit persons to whom the Software is
// furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in all
// copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
// OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
// SOFTWARE.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DSharpPlus.Entities;
using DSharpPlus.Enums;
using DSharpPlus.EventArgs;
using DSharpPlus.Net;
using DSharpPlus.Net.Abstractions;
using DSharpPlus.Net.Serialization;
using DSharpPlus.Net.WebSocket;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace DSharpPlus
{
    public sealed partial class DiscordClient
    {
        #region Private Fields

        private int _heartbeatInterval;
        private DateTimeOffset _lastHeartbeat;
        private Task _heartbeatTask;

        internal static readonly DateTimeOffset _discordEpoch = new(2015, 1, 1, 0, 0, 0, TimeSpan.Zero);

        private int _skippedHeartbeats = 0;
        private long _lastSequence;

        internal IWebSocketClient _webSocketClient;
        private PayloadDecompressor _payloadDecompressor;

        private CancellationTokenSource _cancelTokenSource;
        private CancellationToken _cancelToken;
        // Protected by _connectionGate. Only an echo of our own close is a retryable 4001/4002.
        private int? _requestedReconnectCode;
        private bool _gatewayCloseHandled;

        #endregion

        #region Connection Semaphore

        private static ConcurrentDictionary<ulong, SocketLock> _socketLocks { get; } = new ConcurrentDictionary<ulong, SocketLock>();
        private ManualResetEventSlim _sessionLock { get; } = new ManualResetEventSlim(true);

        #endregion

        #region Internal Connection Methods

        private Task InternalReconnectAsync(bool startNewSession = false, int code = 1000, string message = "", IWebSocketClient expectedSocket = null)
        {
            IWebSocketClient socket;
            int generation;
            CancellationTokenSource heartbeat;
            lock (this._connectionGate)
            {
                socket = this._webSocketClient;
                if (socket == null || this._disposed || this._cancelToken.IsCancellationRequested ||
                    (expectedSocket != null && !ReferenceEquals(socket, expectedSocket)))
                    return Task.CompletedTask;

                if (startNewSession)
                    this._sessionId = null;

                generation = this._connectionGeneration;
                this._requestedReconnectCode = code;
                heartbeat = this._cancelTokenSource;
                heartbeat.Cancel();
            }

            // OP7 can arrive on the receive loop itself. Let it return to read the close frame.
            _ = this.CloseForReconnectAsync(socket, generation, heartbeat, code, message);
            return Task.CompletedTask;
        }

        private async Task CloseForReconnectAsync(IWebSocketClient socket, int generation, CancellationTokenSource heartbeat, int code, string message)
        {
            try
            {
                var deadline = Task.Delay(2000);
                await this.CloseGatewayAsync(socket, code, message, deadline).ConfigureAwait(false);
                // A transport may return before its callback, or never deliver a close frame.
                // Give an actual server code priority over the synthetic close.
                lock (this._connectionGate)
                {
                    if (this._gatewayCloseHandled || !ReferenceEquals(heartbeat, this._cancelTokenSource))
                        return;
                }
                await deadline.ConfigureAwait(false);
                await this.HandleGatewayCloseAsync(socket, generation, heartbeat, new SocketCloseEventArgs
                {
                    CloseCode = code,
                    CloseMessage = message
                }).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                this.Logger.LogError(LoggerEvents.ConnectionFailure, ex, "Gateway reconnect failed");
            }
        }

        private async Task CloseGatewayAsync(IWebSocketClient socket, int code, string message, Task deadline)
        {
            try
            {
                var close = socket.DisconnectAsync(code, message);
                if (close.IsCompleted || await Task.WhenAny(close, deadline).ConfigureAwait(false) == close)
                {
                    await close.ConfigureAwait(false);
                    return;
                }
                ObserveLateFailure(close);
                this.AddDiagnostic("нет ответа на закрытие соединения за 2 с");
            }
            catch (Exception ex)
            {
                this.AddDiagnostic("ошибка закрытия соединения: " + ex.GetType().Name);
            }

            // Break a pending receive/send even if the sender lock is still held.
            if (socket is WebSocketClient transport)
                transport.Abort();
        }

        private static void ObserveLateFailure(Task task)
            => _ = task.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        /* GATEWAY VERSION IS IN THIS METHOD!! If you need to update the Gateway Version, look for gwuri ~Velvet */
        private async Task InternalConnectAsync(int generation)
        {
            SocketLock socketLock = null;
            try
            {
                var prepareStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                if (this.GatewayInfo == null)
                    await this.InternalUpdateGatewayAsync().ConfigureAwait(false);
                await this.InitializeAsync().ConfigureAwait(false);
                this.AddDiagnostic($"подготовка к подключению (REST): {Ms(prepareStarted):0} мс");

                socketLock = this.GetSocketLock();
                await socketLock.LockAsync().ConfigureAwait(false);
            }
            catch
            {
                socketLock?.UnlockAfter(TimeSpan.Zero);
                throw;
            }

            if (!this.Presences.ContainsKey(this.CurrentUser.Id))
            {
                this._presences[this.CurrentUser.Id] = new DiscordPresence
                {
                    Discord = this,
                    RawActivity = new TransportActivity(),
                    Activity = new DiscordActivity(),
                    Status = UserStatus.Online,
                    InternalUser = new TransportUser
                    {
                        Id = this.CurrentUser.Id,
                        Username = this.CurrentUser.Username,
                        Discriminator = this.CurrentUser.Discriminator,
                        AvatarHash = this.CurrentUser.AvatarHash
                    }
                };
            }
            else
            {
                var pr = this._presences[this.CurrentUser.Id];
                pr.RawActivity = new TransportActivity();
                pr.Activity = new DiscordActivity();
                pr.Status = UserStatus.Online;
            }

            var gwuri = new QueryUriBuilder(this.GatewayUri)
                .AddParameter("v", Endpoints.API_VERSION)
                .AddParameter("encoding", "json");

            if (this.Configuration.GatewayCompressionLevel == GatewayCompressionLevel.Stream)
                gwuri.AddParameter("compress", "zlib-stream");

            // A suspend can happen while preparing the gateway or waiting for the socket lock.
            // Publish and start the socket together so DisconnectAsync cannot miss it.
            Task connecting;
            CancellationTokenSource heartbeat;
            lock (this._connectionGate)
            {
                if (!this.IsCurrentConnection(generation))
                {
                    socketLock.UnlockAfter(TimeSpan.Zero);
                    return;
                }

                this._requestedReconnectCode = null;
                this._gatewayCloseHandled = false;
                Volatile.Write(ref this._skippedHeartbeats, 0);
                this._sessionLock.Set();
                this._payloadDecompressor = this.Configuration.GatewayCompressionLevel != GatewayCompressionLevel.None
                    ? new PayloadDecompressor(this.Configuration.GatewayCompressionLevel)
                    : null;
                this._cancelTokenSource?.Cancel();
                heartbeat = this._cancelTokenSource = new CancellationTokenSource();
                this._cancelToken = heartbeat.Token;

                var socket = this._webSocketClient = this.Configuration.WebSocketClientFactory(this.Configuration.Proxy);
                socket.Connected += SocketOnConnect;
                socket.Disconnected += SocketOnDisconnect;
                socket.MessageReceived += SocketOnMessage;
                socket.ExceptionThrown += SocketOnException;
                socket.AddDefaultHeader("Origin", "https://discord.com");
                socket.AddDefaultHeader("User-Agent", Utilities.GetUserAgent());
                connecting = socket.ConnectAsync(gwuri.Build());
            }
            await connecting.ConfigureAwait(false);

            Task SocketOnConnect(IWebSocketClient sender, SocketEventArgs e)
                => IsActiveSocket(sender) ? this._socketOpened.InvokeAsync(this, e) : Task.CompletedTask;

            bool IsActiveSocket(IWebSocketClient sender)
                => this.IsCurrentConnection(generation) && !heartbeat.IsCancellationRequested && ReferenceEquals(sender, this._webSocketClient);

            async Task SocketOnMessage(IWebSocketClient sender, SocketMessageEventArgs e)
            {
                if (!IsActiveSocket(sender))
                    return;
                Stream msg = null;
                var started = System.Diagnostics.Stopwatch.GetTimestamp();
                this._rxCompressedBytes = 0;
                this._rxDecompressMs = 0;
                this._rxParseMs = 0;
                this._rxEvent = null;
                if (e is SocketTextMessageEventArgs etext)
                {
                    // so this is less efficient than before but also way less common
                    var bytes = Utilities.UTF8.GetBytes(etext.Message);
                    msg = new MemoryStream(bytes, 0, bytes.Length, writable: false, publiclyVisible: true);
                }
                else if (e is SocketBinaryMessageEventArgs ebin) // :DDDD
                {
                    msg = new MemoryStream();
                    this._rxCompressedBytes = ebin.Message.Length;
                    if (!this._payloadDecompressor.TryDecompress(new ArraySegment<byte>(ebin.Message), (MemoryStream)msg))
                    {
                        this.Logger.LogError(LoggerEvents.WebSocketReceiveFailure, "Payload decompression failed");
                        return;
                    }
                    this._rxDecompressMs = Ms(started);
                }

                this._rxBytes = msg.Length;
                msg.Seek(0, SeekOrigin.Begin);

                try
                {
                    //this.Logger.LogTrace(LoggerEvents.GatewayWsRx, msg);
                    await this.HandleSocketMessageAsync(msg, sender).ConfigureAwait(false);
                    this.ReportMessage(Ms(started));
                    if (this._rxEvent == "READY" && msg is MemoryStream readyBytes)
                    {
                        this._rxReadyBytes = this._rxBytes;
                        if (!this._readyGuildCacheRejected && IsActiveSocket(sender))
                            this.UpdateGuildCacheLater(readyBytes);
                    }
                }
                catch (Exception ex)
                {
                    this.Logger.LogError(LoggerEvents.WebSocketReceiveFailure, ex, "Socket handler suppressed an exception");
                }
                finally
                {
                    msg?.Dispose();
                }
            }

            Task SocketOnException(IWebSocketClient sender, SocketErrorEventArgs e)
                => IsActiveSocket(sender) ? this._socketErrored.InvokeAsync(this, e) : Task.CompletedTask;

            Task SocketOnDisconnect(IWebSocketClient sender, SocketCloseEventArgs e)
                => this.HandleGatewayCloseAsync(sender, generation, heartbeat, e);
        }

        private async Task HandleGatewayCloseAsync(IWebSocketClient sender, int generation, CancellationTokenSource heartbeat, SocketCloseEventArgs e)
        {
            bool localReconnect;
            lock (this._connectionGate)
            {
                if (!ReferenceEquals(heartbeat, this._cancelTokenSource) || !ReferenceEquals(sender, this._webSocketClient) || this._gatewayCloseHandled)
                    return;

                this._gatewayCloseHandled = true;
                localReconnect = this._requestedReconnectCode == e.CloseCode;
                if (!this._disposed)
                    heartbeat.Cancel();
                this.ConnectionLock.Set();
                this._sessionLock.Set();
            }

            this.Logger.LogDebug(LoggerEvents.ConnectionClose, "Connection closed ({CloseCode}, '{CloseMessage}')", e.CloseCode, e.CloseMessage);
            await this._socketClosed.InvokeAsync(this, e).ConfigureAwait(false);

            if (!ReferenceEquals(heartbeat, this._cancelTokenSource))
                return;
            if (!this.IsCurrentConnection(generation))
            {
                this.AddDiagnostic($"соединение закрыто приложением ({e.CloseCode}): ушло в фон или выход");
                return;
            }

            if (this.Configuration.AutoReconnect && (localReconnect || e.CloseCode < 4001 || e.CloseCode >= 5000))
            {
                this.Logger.LogCritical(LoggerEvents.ConnectionClose, "Connection terminated ({CloseCode}, '{CloseMessage}'), reconnecting", e.CloseCode, e.CloseMessage);

                var status = this._status;
                DateTimeOffset? idleSince = status?.IdleSince is long since
                    ? Utilities.GetDateTimeOffsetFromMilliseconds(since)
                    : (DateTimeOffset?)null;
                await this.ConnectCoreAsync(generation, status?._activity, status?.Status, idleSince).ConfigureAwait(false);
            }
            else
            {
                this.Logger.LogInformation(LoggerEvents.ConnectionClose, "Connection terminated ({CloseCode}, '{CloseMessage}')", e.CloseCode, e.CloseMessage);
                this.ReportGatewayClose(e.CloseCode, e.CloseMessage);
            }
        }

        #endregion

        #region WebSocket (Events)

        internal async Task HandleSocketMessageAsync(Stream data, IWebSocketClient sender)
        {
            using var streamReader = new StreamReader(data, Utilities.UTF8, true, 1024, leaveOpen: true);
#if DEBUG
            var strPayload = streamReader.ReadToEnd();
            this.Logger.LogTrace(LoggerEvents.GatewayWsRx, strPayload);
            var payload = JsonConvert.DeserializeObject<GatewayPayload>(strPayload);
#else
            var parseStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            using var jsonReader = new JsonTextReader(streamReader);
            var serializer = new JsonSerializer();
            var payload = serializer.Deserialize<GatewayPayload>(jsonReader);
            this._rxParseMs = Ms(parseStarted);
#endif
            this._rxEvent = payload.OpCode == GatewayOpCode.Dispatch ? payload.EventName : payload.OpCode.ToString();

            this._lastSequence = payload.Sequence ?? this._lastSequence;
            switch (payload.OpCode)
            {
                case GatewayOpCode.Dispatch:
                    await this.HandleDispatchAsync(payload).ConfigureAwait(false);
                    break;

                case GatewayOpCode.Heartbeat:
                    await this.OnHeartbeatAsync((long)payload.Data).ConfigureAwait(false);
                    break;

                case GatewayOpCode.Reconnect:
                    await this.OnReconnectAsync().ConfigureAwait(false);
                    break;

                case GatewayOpCode.InvalidSession:
                    await this.OnInvalidateSessionAsync((payload.Data as JToken).ToObject<bool>(), sender).ConfigureAwait(false);
                    break;

                case GatewayOpCode.Hello:
                    await this.OnHelloAsync((payload.Data as JObject).ToDiscordObject<GatewayHello>()).ConfigureAwait(false);
                    break;

                case GatewayOpCode.HeartbeatAck:
                    await this.OnHeartbeatAckAsync().ConfigureAwait(false);
                    break;

                default:
                    this.Logger.LogWarning(LoggerEvents.WebSocketReceive, "Unknown Discord opcode: {Op}\nPayload: {Payload}", payload.OpCode, payload.Data);
                    break;
            }
        }

        internal async Task OnHeartbeatAsync(long seq)
        {
            this.Logger.LogTrace(LoggerEvents.WebSocketReceive, "Received HEARTBEAT (OP1)");
            await this.SendHeartbeatAsync(seq).ConfigureAwait(false);
        }

        internal async Task OnReconnectAsync()
        {
            this.Logger.LogTrace(LoggerEvents.WebSocketReceive, "Received RECONNECT (OP7)");
            await this.InternalReconnectAsync(code: 4000, message: "OP7 acknowledged").ConfigureAwait(false);
        }

        private async Task OnInvalidateSessionAsync(bool data, IWebSocketClient socket)
        {
            // The old receive loop can outlive a close timeout. Never let a delayed OP9
            // reset the next session or send its response on the replacement socket.
            CancellationToken token;
            SocketLock socketLock;
            lock (this._connectionGate)
            {
                if (this._disposed || this._cancelToken.IsCancellationRequested || !ReferenceEquals(socket, this._webSocketClient))
                    return;

                token = this._cancelToken;
                this._sessionLock.Reset();
                socketLock = this.GetSocketLock();
            }

            await socketLock.LockAsync().ConfigureAwait(false);
            socketLock.UnlockAfter(TimeSpan.FromSeconds(5));

            lock (this._connectionGate)
            {
                if (token.IsCancellationRequested || !ReferenceEquals(socket, this._webSocketClient))
                    return;
                if (!data)
                    this._sessionId = null;
            }

            if (data)
            {
                this.Logger.LogTrace(LoggerEvents.WebSocketReceive, "Received INVALID_SESSION (OP9, true)");
                try
                {
                    await Task.Delay(6000, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    return;
                }
                if (token.IsCancellationRequested || !ReferenceEquals(socket, this._webSocketClient))
                    return;
                await this.SendResumeAsync(socket).ConfigureAwait(false);
            }
            else
            {
                this.Logger.LogTrace(LoggerEvents.WebSocketReceive, "Received INVALID_SESSION (OP9, false)");
                await this.SendIdentifyAsync(this._status, socket).ConfigureAwait(false);
            }
        }

        internal async Task OnHelloAsync(GatewayHello hello)
        {
            this.Logger.LogTrace(LoggerEvents.WebSocketReceive, "Received HELLO (OP10)");

            if (this._sessionLock.Wait(0))
            {
                this._sessionLock.Reset();
                this.GetSocketLock().UnlockAfter(TimeSpan.FromSeconds(5));
            }
            else
            {
                this.Logger.LogWarning(LoggerEvents.SessionUpdate, "Attempt to start a session while another session is active");
                return;
            }

            Interlocked.Exchange(ref this._skippedHeartbeats, 0);
            this._heartbeatInterval = hello.HeartbeatInterval;
            var socket = this._webSocketClient;
            var token = this._cancelToken;
            this._heartbeatTask = Task.Run(() => this.HeartbeatLoopAsync(socket, token), token);

            if (string.IsNullOrEmpty(this._sessionId))
                await this.SendIdentifyAsync(this._status, socket).ConfigureAwait(false);
            else
                await this.SendResumeAsync(socket).ConfigureAwait(false);
        }

        internal async Task OnHeartbeatAckAsync()
        {
            // Count consecutive misses. A delayed ACK must not leave the connection permanently in debt.
            Interlocked.Exchange(ref this._skippedHeartbeats, 0);

            var ping = (int)(DateTime.Now - this._lastHeartbeat).TotalMilliseconds;

            this.Logger.LogTrace(LoggerEvents.WebSocketReceive, "Received HEARTBEAT_ACK (OP11, {Heartbeat}ms)", ping);

            Volatile.Write(ref this._ping, ping);

            var args = new HeartbeatEventArgs
            {
                Ping = this.Ping,
                Timestamp = DateTimeOffset.Now
            };

            await this._heartbeated.InvokeAsync(this, args).ConfigureAwait(false);
        }

        private async Task HeartbeatLoopAsync(IWebSocketClient socket, CancellationToken token)
        {
            this.Logger.LogDebug(LoggerEvents.Heartbeat, "Heartbeat task started");
            try
            {
                while (!token.IsCancellationRequested)
                {
                    await this.SendSocketHeartbeatAsync(socket, this._lastSequence).ConfigureAwait(false);
                    await Task.Delay(this._heartbeatInterval, token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
        }

        #endregion

        #region Internal Gateway Methods

        internal async Task InternalUpdateStatusAsync(DiscordActivity activity, UserStatus? userStatus, DateTimeOffset? idleSince)
        {
            if (activity != null && activity.Name != null && activity.Name.Length > 128)
                throw new Exception("Game name can't be longer than 128 characters!");

            var since_unix = idleSince != null ? (long?)Utilities.GetUnixTime(idleSince.Value) : null;
            var act = activity ?? new DiscordActivity();

            var status = new StatusUpdate
            {
                Activity = new TransportActivity(act),
                IdleSince = since_unix,
                IsAFK = idleSince != null,
                Status = userStatus ?? UserStatus.Online
            };

            // Solution to have status persist between sessions
            this._status = status;
            var status_update = new GatewayPayload
            {
                OpCode = GatewayOpCode.StatusUpdate,
                Data = status
            };

            var statusstr = JsonConvert.SerializeObject(status_update);

            await this.SendRawPayloadAsync(statusstr).ConfigureAwait(false);

            if (!this._presences.ContainsKey(this.CurrentUser.Id))
            {
                this._presences[this.CurrentUser.Id] = new DiscordPresence
                {
                    Discord = this,
                    Activity = act,
                    Status = userStatus ?? UserStatus.Online,
                    InternalUser = new TransportUser { Id = this.CurrentUser.Id }
                };
            }
            else
            {
                var pr = this._presences[this.CurrentUser.Id];
                pr.Activity = act;
                pr.Status = userStatus ?? pr.Status;
            }
        }

        internal async Task InternalUpdateRichPresenceAsync(
            string name,
            string details,
            string state,
            ActivityType type,
            DateTimeOffset? startTimestamp,
            ulong? applicationId,
            string largeImage,
            string largeText,
            UserStatus? userStatus)
        {
            var resolvedStatus = userStatus ?? ParseUserStatus(this.UserSettings?.Status);
            TransportActivity transport = null;
            DiscordActivity localActivity = null;

            if (!string.IsNullOrWhiteSpace(name))
            {
                transport = new TransportActivity
                {
                    Name = name,
                    ActivityType = type,
                    Details = string.IsNullOrWhiteSpace(details) ? null : details,
                    State = string.IsNullOrWhiteSpace(state) ? null : state,
                    ApplicationId = applicationId,
                    Timestamps = startTimestamp.HasValue
                        ? new TransportActivity.GameTimestamps { _start = startTimestamp.Value.ToUnixTimeMilliseconds() }
                        : null,
                    Assets = !string.IsNullOrWhiteSpace(largeImage)
                        ? new TransportActivity.PresenceAssets { LargeImage = largeImage, LargeImageText = largeText }
                        : null
                };
                localActivity = new DiscordActivity(transport);
            }

            var status = new StatusUpdate
            {
                Activity = transport,
                IdleSince = null,
                IsAFK = false,
                Status = resolvedStatus,
                _activity = localActivity
            };

            this._status = status;
            var status_update = new GatewayPayload
            {
                OpCode = GatewayOpCode.StatusUpdate,
                Data = status
            };

            var statusstr = JsonConvert.SerializeObject(status_update);
            await this.SendRawPayloadAsync(statusstr).ConfigureAwait(false);

            if (this.CurrentUser != null)
            {
                var nextActivities = new List<DiscordActivity>();
                if (this._presences.TryGetValue(this.CurrentUser.Id, out var existingPr) && existingPr._internalActivities != null)
                {
                    foreach (var existing in existingPr._internalActivities)
                    {
                        if (existing != null && existing.ActivityType == ActivityType.Custom)
                            nextActivities.Add(existing);
                    }
                }
                if (localActivity != null)
                    nextActivities.Add(localActivity);

                var activitiesArray = nextActivities.ToArray();

                if (existingPr == null)
                {
                    this._presences[this.CurrentUser.Id] = new DiscordPresence
                    {
                        Discord = this,
                        Activity = localActivity ?? activitiesArray.FirstOrDefault(),
                        _internalActivities = activitiesArray,
                        Status = resolvedStatus,
                        InternalUser = new TransportUser { Id = this.CurrentUser.Id }
                    };
                }
                else
                {
                    existingPr.Activity = localActivity ?? activitiesArray.FirstOrDefault();
                    existingPr._internalActivities = activitiesArray;
                    existingPr.Status = resolvedStatus;
                }
            }
        }

        private static UserStatus ParseUserStatus(string s)
            => (s ?? "").ToLowerInvariant() switch
            {
                "idle" => UserStatus.Idle,
                "dnd" => UserStatus.DoNotDisturb,
                "invisible" => UserStatus.Invisible,
                _ => UserStatus.Online
            };

        internal Task SendHeartbeatAsync(long seq)
            => this.SendSocketHeartbeatAsync(this._webSocketClient, seq);

        private async Task SendSocketHeartbeatAsync(IWebSocketClient socket, long seq)
        {
            var token = this._cancelToken;
            if (socket == null || token.IsCancellationRequested || !ReferenceEquals(socket, this._webSocketClient))
                return;

            var missed = Volatile.Read(ref this._skippedHeartbeats);
            if (missed > 5)
            {
                // Initial guild download can stall too. It must not disable failure detection.
                this.Logger.LogCritical(LoggerEvents.HeartbeatFailure, "Server failed to acknowledge more than 5 heartbeats");
                await this._zombied.InvokeAsync(this, new ZombiedEventArgs
                {
                    Failures = missed,
                    GuildDownloadCompleted = Volatile.Read(ref this._guildDownloadCompleted)
                }).ConfigureAwait(false);

                await this.InternalReconnectAsync(code: 4001, message: "Too many heartbeats missed", expectedSocket: socket).ConfigureAwait(false);
                return;
            }

            var payload = JsonConvert.SerializeObject(new GatewayPayload
            {
                OpCode = GatewayOpCode.Heartbeat,
                Data = seq
            });

            lock (this._connectionGate)
            {
                if (token.IsCancellationRequested || !ReferenceEquals(socket, this._webSocketClient))
                    return;

                Volatile.Write(ref this._lastSequence, seq);
                this._lastHeartbeat = DateTimeOffset.Now;
                Interlocked.Increment(ref this._skippedHeartbeats);
            }

            try
            {
                this.Logger.LogTrace(LoggerEvents.Heartbeat, "Sending heartbeat");
                var send = socket.SendMessageAsync(payload);
                if (!send.IsCompleted)
                {
                    var timeout = this._heartbeatInterval > 0 ? this._heartbeatInterval : 15000;
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    if (await Task.WhenAny(send, Task.Delay(timeout, deadline.Token)).ConfigureAwait(false) != send)
                    {
                        ObserveLateFailure(send);
                        if (!token.IsCancellationRequested)
                            await this.InternalReconnectAsync(code: 4001, message: "Heartbeat write timeout", expectedSocket: socket).ConfigureAwait(false);
                        return;
                    }
                    deadline.Cancel();
                }
                await send.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (token.IsCancellationRequested)
                    return;
                this.AddDiagnostic("ошибка отправки heartbeat: " + ex.GetType().Name);
                await this.InternalReconnectAsync(code: 4001, message: "Heartbeat write failed", expectedSocket: socket).ConfigureAwait(false);
            }
        }

        private async Task SendIdentifyAsync(StatusUpdate status, IWebSocketClient socket)
        {
            // guild cache: CLIENT_STATE_V2 with the cached guild versions (null when the cache is off)
            var clientState = this.BuildGuildCacheClientState();
            var identify = new GatewayIdentify
            {
                Token = Utilities.GetFormattedToken(this),
                Compress = false,
                Presence = status,
                Capabilities = clientState != null
                    ? IdentifyCapabilities | ClientCapability.ClientStateV2 | ClientCapability.VersionedReadStates | ClientCapability.VersionedUserGuildSettings
                    : IdentifyCapabilities,
                ClientState = clientState,
            };
            var payload = new GatewayPayload
            {
                OpCode = GatewayOpCode.Identify,
                Data = identify
            };
            var payloadstr = JsonConvert.SerializeObject(payload);
            await this.SendRawPayloadAsync(payloadstr, socket).ConfigureAwait(false);

            this.Logger.LogDebug(LoggerEvents.Intents, "Registered gateway intents ({Intents})", this.Configuration.Intents);
        }

        private async Task SendResumeAsync(IWebSocketClient socket)
        {
            var resume = new GatewayResume
            {
                Token = Utilities.GetFormattedToken(this),
                SessionId = this._sessionId,
                SequenceNumber = Volatile.Read(ref this._lastSequence)
            };
            var resume_payload = new GatewayPayload
            {
                OpCode = GatewayOpCode.Resume,
                Data = resume
            };
            var resumestr = JsonConvert.SerializeObject(resume_payload);

            await this.SendRawPayloadAsync(resumestr, socket).ConfigureAwait(false);
        }

        internal async Task InternalUpdateGatewayAsync()
        {
            if (this.Configuration.TokenType == TokenType.User)
            {
                // the official client connects to this fixed address too; asking GET /gateway first cost a round
                // trip to the API on every start
                this.GatewayInfo = new GatewayInfo { Url = "wss://gateway.discord.gg", ShardCount = 1 };
                this.GatewayUri = new Uri(this.GatewayInfo.Url);
                return;
            }

            var info = await this.GetGatewayInfoAsync().ConfigureAwait(false);
            this.GatewayInfo = info;
            this.GatewayUri = new Uri(info.Url);
        }

        internal async Task SendRawPayloadAsync(string jsonPayload, IWebSocketClient socket = null)
        {
            // IDENTIFY and RESUME carry the token: never write them to the log, even with tracing turned on
            if (this.Logger.IsEnabled(LogLevel.Trace))
                this.Logger.LogTrace(LoggerEvents.GatewayWsTx, jsonPayload.Contains("\"token\"") ? "<payload with the token, not logged>" : jsonPayload);
            this.RememberSentPayload(jsonPayload);
            await (socket ?? this._webSocketClient).SendMessageAsync(jsonPayload).ConfigureAwait(false);
        }

#nullable enable
        /// <summary>
        /// Sends a raw payload to the gateway. This method is not recommended for use unless you know what you're doing.
        /// </summary>
        /// <param name="opCode">The opcode to send to the Discord gateway.</param>
        /// <param name="data">The data to deserialize.</param>
        /// <typeparam name="T">The type of data that the object belongs to.</typeparam>
        /// <returns>A task representing the payload being sent.</returns>
        [Obsolete("This method should not be used unless you know what you're doing. Instead, look towards the other explicitly implemented methods which come with client-side validation.")]
        public Task SendPayloadAsync<T>(GatewayOpCode opCode, T data) => this.SendPayloadAsync(opCode, (object?)data);

        /// <inheritdoc cref="SendPayloadAsync{T}(GatewayOpCode, T)"/>
        /// <param name="data">The data to deserialize.</param>
        /// <param name="opCode">The opcode to send to the Discord gateway.</param>
        [Obsolete("This method should not be used unless you know what you're doing. Instead, look towards the other explicitly implemented methods which come with client-side validation.")]
        public Task SendPayloadAsync(GatewayOpCode opCode, object? data = null)
        {
            var payload = new GatewayPayload
            {
                OpCode = opCode,
                Data = data
            };

            var payloadString = DiscordJson.SerializeObject(payload);
            return this.SendRawPayloadAsync(payloadString);
        }
#nullable disable
        #endregion

        #region Semaphore Methods

        private SocketLock GetSocketLock()
            => _socketLocks.GetOrAdd(this.CurrentApplication?.Id ?? this.CurrentUser.Id, appId => new SocketLock(appId, this.GatewayInfo.SessionBucket?.MaxConcurrency ?? 4));

        #endregion
    }
}
