using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using DSharpPlus.Enums;
using DSharpPlus.EventArgs;
using DSharpPlus.Net;
using DSharpPlus.Net.Abstractions;
using DSharpPlus.Net.WebSocket;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace DSharpPlus
{
    /// <summary>
    /// Research probe for the guild cache (CLIENT_STATE_V2): separate, short gateway sessions that identify with guild
    /// versions and report what Discord sends back (how many guilds come "partial", which fields, sizes).
    /// Round 1 sends the versions from this session's READY. If nothing comes partial, round 2 sends the top-level
    /// versions round 1 returned, and round 3 the versions inside "properties", to find which value Discord expects.
    /// The main session is not touched; nothing is cached or merged yet. The report holds counts, field names, sizes
    /// and version numbers only: no ids, names, message content or tokens.
    /// </summary>
    public sealed partial class DiscordClient
    {
        /// <summary>Capabilities of the normal IDENTIFY.</summary>
        internal const ClientCapability IdentifyCapabilities =
            ClientCapability.LazyUserNotes | ClientCapability.AuthTokenRefresh | ClientCapability.DedupeUserObjects;

        /// <summary>guild id -> "version" of that guild in the last READY (filled by the READY analysis).</summary>
        private readonly ConcurrentDictionary<string, string> _readyGuildVersions = new();

        /// <summary>How many guild versions the last READY gave (0 until its analysis ran, a few seconds after READY).</summary>
        public int ReadyGuildVersionCount => this._readyGuildVersions.Count;

        private sealed class ProbeRound
        {
            public int Guilds, Partial, Full;
            public Dictionary<string, string> TopVersions = new();
            public Dictionary<string, string> PropertyVersions = new();
            public long ApiCodeVersion;
            public long ReadStateVersion;
            public long GuildSettingsVersion = -1;
        }

        // the official web client's capabilities (docs.discord.food example), for the last round
        private const ClientCapability OfficialCapabilities = (ClientCapability)1734653;

        public async Task<string> ProbeClientStateV2Async(TimeSpan timeout)
        {
            var sessionVersions = this._readyGuildVersions.ToDictionary(p => p.Key, p => p.Value);
            if (sessionVersions.Count == 0)
                return "нет версий серверов: READY ещё не разобран или в нём нет поля version";

            var report = new StringBuilder();
            try
            {
                // guild versions from this (CLIENT_STATE_V2) session, so guilds come partial as in normal use
                var caps = IdentifyCapabilities | ClientCapability.ClientStateV2
                    | ClientCapability.VersionedReadStates | ClientCapability.VersionedUserGuildSettings;
                report.AppendLine("== раунд 1: VERSIONED_READ_STATES + VERSIONED_USER_GUILD_SETTINGS, read_state_version 0, user_guild_settings_version -1");
                var r1 = await this.ProbeRoundAsync(sessionVersions, 1, caps, timeout, report, sample: false, 0, -1).ConfigureAwait(false);

                report.AppendLine($"== раунд 2: read_state_version {r1.ReadStateVersion}, user_guild_settings_version {r1.GuildSettingsVersion} из раунда 1");
                await this.ProbeRoundAsync(r1.TopVersions.Count > 0 ? r1.TopVersions : sessionVersions, 1, caps, timeout, report, sample: false, r1.ReadStateVersion, r1.GuildSettingsVersion).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                report.AppendLine("проба не удалась: " + ex.GetType().Name + ": " + ex.Message);
            }

            var result = report.ToString().TrimEnd();
            foreach (var line in result.Split('\n'))
                this.AddDiagnostic("кэш серверов (проба): " + line.TrimEnd('\r'));
            return result;
        }

        private static void CompareVersions(string what, Dictionary<string, string> a, Dictionary<string, string> b, StringBuilder report)
        {
            int same = 0, changed = 0, missing = 0;
            long maxDelta = 0;
            foreach (var pair in a)
            {
                if (!b.TryGetValue(pair.Key, out var other)) { missing++; continue; }
                if (other == pair.Value) { same++; continue; }
                changed++;
                if (long.TryParse(pair.Value, out var x) && long.TryParse(other, out var y))
                    maxDelta = Math.Max(maxDelta, Math.Abs(y - x));
            }
            report.AppendLine($"{what}: одинаковых {same}, изменилось {changed} (макс. разница {maxDelta}), нет {missing}");
        }

        private async Task<ProbeRound> ProbeRoundAsync(Dictionary<string, string> versions, long apiCodeVersion, ClientCapability capabilities, TimeSpan timeout, StringBuilder report, bool sample, long readStateVersion = 0, long guildSettingsVersion = -1)
        {
            var guildVersions = new JObject();
            foreach (var pair in versions)
                guildVersions[pair.Key] = long.TryParse(pair.Value, out var v) ? (JToken)v : pair.Value;

            var socket = this.Configuration.WebSocketClientFactory(this.Configuration.Proxy);
            using var decompressor = new PayloadDecompressor(GatewayCompressionLevel.Stream);
            var hello = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var ready = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            long compressedBytes = 0;
            var started = DateTimeOffset.UtcNow;

            socket.MessageReceived += (s, e) =>
            {
                try
                {
                    byte[] bytes;
                    if (e is SocketBinaryMessageEventArgs bin)
                    {
                        compressedBytes += bin.Message.Length;
                        using var ms = new MemoryStream();
                        if (!decompressor.TryDecompress(new ArraySegment<byte>(bin.Message), ms))
                            return Task.CompletedTask; // partial zlib frame
                        bytes = ms.ToArray();
                    }
                    else if (e is SocketTextMessageEventArgs text)
                    {
                        bytes = Encoding.UTF8.GetBytes(text.Message);
                    }
                    else
                    {
                        return Task.CompletedTask;
                    }

                    var (op, t) = PeekOpAndType(bytes);
                    if (op == 10)
                        hello.TrySetResult(true);
                    else if (op == 9)
                        ready.TrySetException(new InvalidOperationException("Discord отклонил сессию пробы (op 9)"));
                    else if (op == 0 && t == "READY")
                        ready.TrySetResult(bytes);
                }
                catch (Exception ex)
                {
                    ready.TrySetException(ex);
                }
                return Task.CompletedTask;
            };
            socket.Disconnected += (s, e) =>
            {
                var ex = new InvalidOperationException($"соединение пробы закрыто: {e.CloseCode} {e.CloseMessage}");
                hello.TrySetException(ex);
                ready.TrySetException(ex);
                return Task.CompletedTask;
            };

            var uri = new QueryUriBuilder(this.GatewayUri ?? new Uri("wss://gateway.discord.gg"))
                .AddParameter("v", Endpoints.API_VERSION)
                .AddParameter("encoding", "json")
                .AddParameter("compress", "zlib-stream")
                .Build();
            socket.AddDefaultHeader("Origin", "https://discord.com");
            socket.AddDefaultHeader("User-Agent", Utilities.GetUserAgent());

            try
            {
                await socket.ConnectAsync(uri).ConfigureAwait(false);
                await WithTimeout(hello.Task, timeout).ConfigureAwait(false);

                var identify = new GatewayIdentify
                {
                    Token = Utilities.GetFormattedToken(this),
                    Compress = false,
                    Capabilities = capabilities,
                    ClientState = new JObject
                    {
                        ["guild_versions"] = guildVersions,
                        ["highest_last_message_id"] = "0",
                        ["read_state_version"] = readStateVersion,
                        ["user_guild_settings_version"] = guildSettingsVersion,
                        ["private_channels_version"] = "0",
                        ["api_code_version"] = apiCodeVersion,
                    },
                };
                var payload = JsonConvert.SerializeObject(new GatewayPayload { OpCode = GatewayOpCode.Identify, Data = identify });
                await socket.SendMessageAsync(payload).ConfigureAwait(false);

                var data = await WithTimeout(ready.Task, timeout).ConfigureAwait(false);
                var elapsed = DateTimeOffset.UtcNow - started;
                report.AppendLine($"отправлено версий: {versions.Count}; READY {Size(compressedBytes)} сжато → {Size(data.Length)} (обычный READY сессии: {Size(this._rxReadyBytes)}), за {elapsed.TotalMilliseconds:0} мс");
                return DescribeProbeReady(data, versions, report, sample);
            }
            finally
            {
                try { await socket.DisconnectAsync(1000, "probe done").ConfigureAwait(false); } catch (Exception) { }
                try { socket.Dispose(); } catch (Exception) { }
            }
        }

        private static async Task<T> WithTimeout<T>(Task<T> task, TimeSpan timeout)
        {
            if (await Task.WhenAny(task, Task.Delay(timeout)).ConfigureAwait(false) != task)
                throw new TimeoutException($"нет ответа за {timeout.TotalSeconds:0} с");
            return await task.ConfigureAwait(false);
        }

        private static (int op, string t) PeekOpAndType(byte[] bytes)
        {
            int op = -1;
            string t = null;
            using var reader = new JsonTextReader(new StreamReader(new MemoryStream(bytes), Encoding.UTF8));
            while (reader.Read())
            {
                if (reader.TokenType != JsonToken.PropertyName || reader.Depth != 1)
                    continue;
                var name = (string)reader.Value;
                reader.Read();
                if (name == "op" && reader.TokenType == JsonToken.Integer)
                    op = Convert.ToInt32(reader.Value);
                else if (name == "t" && reader.TokenType == JsonToken.String)
                    t = (string)reader.Value;
                else
                    reader.Skip();
                if (op >= 0 && (t != null || op != 0))
                    break;
            }
            return (op, t);
        }

        private static string TokenText(JToken token)
            => token == null ? "нет" : $"{token.Type}:{token.ToString(Formatting.None)}";

        private static ProbeRound DescribeProbeReady(byte[] data, Dictionary<string, string> sentVersions, StringBuilder report, bool sample)
        {
            var round = new ProbeRound();
            JObject root;
            using (var reader = new JsonTextReader(new StreamReader(new MemoryStream(data), Encoding.UTF8)) { DateParseHandling = DateParseHandling.None })
                root = JObject.Load(reader);

            if (root["d"] is not JObject d)
            {
                report.AppendLine("в READY нет объекта d");
                return round;
            }

            foreach (var part in new[] { "read_state", "user_guild_settings" })
            {
                var token = d[part];
                if (token == null) { report.AppendLine($"{part}: нет"); continue; }
                var size = token.ToString(Formatting.None).Length;
                if (token is JObject versioned)
                {
                    var entries = versioned["entries"] as JArray;
                    var keys = new SortedSet<string>();
                    foreach (var e in entries?.OfType<JObject>() ?? Enumerable.Empty<JObject>())
                        foreach (var p in e.Properties()) keys.Add(p.Name);
                    report.AppendLine($"{part}: объект {Size(size)}, ключи [{string.Join(", ", versioned.Properties().Select(p => p.Name))}], version {TokenText(versioned["version"])}, partial {TokenText(versioned["partial"])}, записей {entries?.Count ?? -1}; поля записей: {string.Join(", ", keys)}");
                    if (versioned["version"] is JToken v && v.Type == JTokenType.Integer)
                    {
                        if (part == "read_state") round.ReadStateVersion = (long)v;
                        else round.GuildSettingsVersion = (long)v;
                    }
                }
                else if (token is JArray array)
                {
                    report.AppendLine($"{part}: массив {Size(size)}, записей {array.Count}");
                }
                else
                {
                    report.AppendLine($"{part}: {token.Type}");
                }
            }

            var api = d["api_code_version"];
            if (api != null && api.Type == JTokenType.Integer)
                round.ApiCodeVersion = (long)api;
            report.AppendLine($"api_code_version в READY: {TokenText(api)}");

            if (sample)
            {
                report.AppendLine("ключи READY: " + string.Join(", ", d.Properties().Select(p => p.Name)));
                var top = d.Properties()
                    .Select(p => (p.Name, Bytes: p.Value.ToString(Formatting.None).Length))
                    .OrderByDescending(x => x.Bytes)
                    .Take(12)
                    .Select(x => $"{x.Name} {Size(x.Bytes)}");
                report.AppendLine("верхний уровень: " + string.Join(", ", top));
            }

            if (d["guilds"] is not JArray guilds)
            {
                report.AppendLine("guilds отсутствует");
                return round;
            }

            var modes = new Dictionary<string, int>();
            var keysByMode = new Dictionary<string, Dictionary<string, (int Count, long Bytes)>>();
            var updates = new Dictionary<string, (int Guilds, int Items)>();
            int unableToSync = 0, versionChanged = 0, versionSame = 0, noVersion = 0, notSent = 0, samples = 0;
            int channelsWithVersion = 0, channelsTotal = 0, channelsNewerThanGuild = 0, channelUpdates = 0;
            var partialPropertyKeys = new SortedSet<string>();
            var channelUpdateKeys = new SortedSet<string>();
            foreach (var g in guilds.OfType<JObject>())
            {
                round.Guilds++;
                var mode = (string)g["data_mode"] ?? "(нет data_mode)";
                modes[mode] = modes.TryGetValue(mode, out var c) ? c + 1 : 1;
                if (mode == "partial") round.Partial++;
                if (mode == "full") round.Full++;

                if (!keysByMode.TryGetValue(mode, out var keys))
                    keysByMode[mode] = keys = new Dictionary<string, (int, long)>();
                foreach (var p in g.Properties())
                {
                    keys.TryGetValue(p.Name, out var k);
                    keys[p.Name] = (k.Count + 1, k.Bytes + p.Value.ToString(Formatting.None).Length);
                }

                if (g["partial_updates"] is JObject pu)
                {
                    foreach (var p in pu.Properties())
                    {
                        updates.TryGetValue(p.Name, out var u);
                        updates[p.Name] = (u.Guilds + 1, u.Items + (p.Value is JArray a ? a.Count : 1));
                    }
                }
                if ((bool?)g["unable_to_sync_deletes"] == true)
                    unableToSync++;
                if (mode == "partial" && g["properties"] is JObject props)
                    foreach (var p in props.Properties())
                        partialPropertyKeys.Add(p.Name);
                if (g["channel_updates"] is JArray cu)
                {
                    channelUpdates += cu.Count;
                    foreach (var item in cu.OfType<JObject>())
                        foreach (var p in item.Properties())
                            channelUpdateKeys.Add(p.Name);
                }

                var id = (string)g["id"] ?? (string)g["properties"]?["id"];
                var topVersion = g["version"];
                var propVersion = g["properties"]?["version"];
                if (id != null && topVersion != null && topVersion.Type != JTokenType.Null)
                    round.TopVersions[id] = topVersion.ToString(Formatting.None).Trim('"');
                if (id != null && propVersion != null && propVersion.Type != JTokenType.Null)
                    round.PropertyVersions[id] = propVersion.ToString(Formatting.None).Trim('"');

                var version = (string)topVersion ?? (string)propVersion;
                if (id == null || !sentVersions.TryGetValue(id, out var sent))
                    notSent++;
                else if (version == null)
                    noVersion++;
                else if (version == sent)
                    versionSame++;
                else
                    versionChanged++;

                // do channels carry their own versions, and are they newer than the guild's?
                long.TryParse((string)topVersion, out var guildVersionNumber);
                if (g["channels"] is JArray chans)
                {
                    foreach (var ch in chans.OfType<JObject>())
                    {
                        channelsTotal++;
                        if (ch["version"] is JToken cv && cv.Type != JTokenType.Null)
                        {
                            channelsWithVersion++;
                            if (long.TryParse(cv.ToString(Formatting.None).Trim('"'), out var cvn) && cvn > guildVersionNumber)
                                channelsNewerThanGuild++;
                        }
                    }
                }

                if (sample && samples < 3 && id != null)
                {
                    samples++;
                    sentVersions.TryGetValue(id, out var sentText);
                    report.AppendLine($"образец {samples}: отправлено {sentText ?? "нет"}; пришло version {TokenText(topVersion)}, properties.version {TokenText(propVersion)}, data_mode {mode}");
                }
            }

            report.AppendLine($"серверов {guilds.Count}: " + string.Join(", ", modes.Select(m => $"{m.Key} {m.Value}")));
            report.AppendLine($"версия: та же {versionSame}, новая {versionChanged}, без version {noVersion}, не было в отправленных {notSent}; unable_to_sync_deletes {unableToSync}");
            report.AppendLine($"каналы: {channelsTotal}, с version {channelsWithVersion}, новее версии сервера {channelsNewerThanGuild}; properties.version есть у {round.PropertyVersions.Count}");
            // field list per data_mode in every round: what a partial guild carries decides what comes from the cache
            {
                foreach (var mode in keysByMode)
                {
                    var list = mode.Value
                        .OrderByDescending(k => k.Value.Bytes)
                        .Select(k => $"{k.Key}×{k.Value.Count} {Size(k.Value.Bytes)}");
                    report.AppendLine($"поля [{mode.Key}]: " + string.Join(", ", list));
                }
            }
            if (partialPropertyKeys.Count > 0)
                report.AppendLine("ключи properties (partial): " + string.Join(", ", partialPropertyKeys));
            if (channelUpdates > 0)
                report.AppendLine($"channel_updates: элементов {channelUpdates}, поля: " + string.Join(", ", channelUpdateKeys));
            if (updates.Count > 0)
                report.AppendLine("partial_updates: " + string.Join(", ", updates.Select(u => $"{u.Key} (серверов {u.Value.Guilds}, элементов {u.Value.Items})")));
            else
                report.AppendLine("partial_updates: нет");
            return round;
        }
    }
}
