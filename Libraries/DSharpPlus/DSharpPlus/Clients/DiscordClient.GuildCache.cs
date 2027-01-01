using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using DSharpPlus.Entities;
using DSharpPlus.Net.Abstractions;
using DSharpPlus.Net.Serialization;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace DSharpPlus
{
    /// <summary>
    /// Guild cache (gateway CLIENT_STATE_V2). The guilds' own data (properties, channels, roles, emojis, stickers) is
    /// kept on disk as the exact JSON Discord sent; IDENTIFY sends each guild's snapshot version and the api_code_version
    /// of the READY it came from, and Discord then sends unchanged guilds as "partial": only live state (voice states,
    /// threads, channel_updates with last_message_id) plus partial_updates for whatever changed. On a Lumia 950 that
    /// took READY from 549 KB compressed / 4.0 MB to 134 KB / 758 KB.
    /// Files: {GuildCacheDirectory}/{user id}/index.json (api_code_version, guild id -> version) and {guild id}.json.
    /// A missing or unreadable entry for a partial guild clears the cache and restarts the session for a full READY.
    /// </summary>
    public sealed partial class DiscordClient
    {
        /// <summary>Folder for the guild cache; null turns the cache (and CLIENT_STATE_V2) off. Set before connecting.</summary>
        public static string GuildCacheDirectory { get; set; }

        private static readonly object GuildCacheIoLock = new();
        private static int s_guildCacheGeneration;
        internal volatile bool _readyGuildCacheRejected;

        /// <summary>Removes every cached guild of every account (sign-out, turning the cache off).</summary>
        public static void ClearGuildCache()
        {
            System.Threading.Interlocked.Increment(ref s_guildCacheGeneration);
            var dir = GuildCacheDirectory;
            if (dir == null)
                return;
            try
            {
                lock (GuildCacheIoLock)
                {
                    if (Directory.Exists(dir))
                        Directory.Delete(dir, true);
                }
            }
            catch (Exception) { }
        }

        private sealed class GuildCacheIndex
        {
            public long ApiCodeVersion;
            public Dictionary<string, long> Versions = new();
            public long? ReadStateVersion;
            public long? GuildSettingsVersion;
        }

        private const string ReadStateFile = "read_state.bin";
        private const string GuildSettingsFile = "guild_settings.json";

        /// <summary>The user id is the first part of a user token (base64): the cache is kept per account.</summary>
        private string GuildCacheUserDirectory()
        {
            var root = GuildCacheDirectory;
            var token = this.Configuration?.Token;
            if (root == null || string.IsNullOrEmpty(token))
                return null;
            try
            {
                var first = token.Split('.')[0].Replace('-', '+').Replace('_', '/');
                first = first.PadRight(first.Length + (4 - first.Length % 4) % 4, '=');
                var id = Encoding.UTF8.GetString(Convert.FromBase64String(first));
                if (id.Length == 0 || !id.All(char.IsDigit))
                    return null;
                return Path.Combine(root, id);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static GuildCacheIndex LoadGuildCacheIndex(string dir)
        {
            try
            {
                var path = Path.Combine(dir, "index.json");
                if (!File.Exists(path))
                    return null;
                var json = JObject.Parse(File.ReadAllText(path));
                var index = new GuildCacheIndex { ApiCodeVersion = (long?)json["api_code_version"] ?? 0 };
                if (File.Exists(Path.Combine(dir, ReadStateFile)))
                    index.ReadStateVersion = (long?)json["read_state_version"];
                if (File.Exists(Path.Combine(dir, GuildSettingsFile)))
                    index.GuildSettingsVersion = (long?)json["user_guild_settings_version"];
                if (json["guilds"] is JObject guilds)
                {
                    foreach (var p in guilds.Properties())
                    {
                        if (p.Value.Type == JTokenType.Integer && File.Exists(Path.Combine(dir, p.Name + ".json")))
                            index.Versions[p.Name] = (long)p.Value;
                    }
                }
                return index;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static void WriteFileAtomically(string path, string text)
        {
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, text, new UTF8Encoding(false));
            if (File.Exists(path))
                File.Delete(path);
            File.Move(tmp, path);
        }

        /// <summary>client_state for IDENTIFY, or null when the cache is off.</summary>
        internal JObject BuildGuildCacheClientState()
        {
            var dir = this.GuildCacheUserDirectory();
            if (dir == null)
                return null;

            var index = LoadGuildCacheIndex(dir);
            var versions = new JObject();
            if (index != null)
            {
                foreach (var pair in index.Versions)
                    versions[pair.Key] = pair.Value;
            }
            this.AddDiagnostic($"кэш серверов: при входе отправлено версий {versions.Count}, api_code_version {index?.ApiCodeVersion ?? 0}, read_state {index?.ReadStateVersion ?? 0}, user_guild_settings {index?.GuildSettingsVersion ?? -1}");

            return new JObject
            {
                ["guild_versions"] = versions,
                ["highest_last_message_id"] = "0",
                ["read_state_version"] = index?.ReadStateVersion ?? 0,
                ["user_guild_settings_version"] = index?.GuildSettingsVersion ?? -1,
                ["private_channels_version"] = "0",
                ["api_code_version"] = index?.ApiCodeVersion ?? 0,
            };
        }

        // ------------------------------------------------------------------ READY: fill partial guilds from the cache

        /// <summary>
        /// Moves "properties" onto every guild and fills "partial" guilds from the cache, then applies partial_updates and
        /// channel_updates. False when the cache could not serve a partial guild: the cache is cleared and the session
        /// restarted (a full READY follows), so this READY must not be used.
        /// </summary>
        private bool PrepareReadyGuilds(ReadyPayload ready)
        {
            this._readyGuildCacheRejected = false;
            var guilds = ready.Guilds ?? Array.Empty<DiscordGuild>();
            var versions = new Dictionary<string, string>(guilds.Count);

            var started = Stopwatch.GetTimestamp();
            var dir = this.GuildCacheUserDirectory();
            int fromCache = 0, fromBinary = 0, full = 0, changes = 0, readStates = -1, guildSettings = -1;
            try
            {
                var serializer = new JsonSerializer();
                (readStates, guildSettings) = PrepareVersionedStates(ready, dir, serializer);
                foreach (var guild in guilds)
                {
                    // Capture the top-level version before cached data or properties can overwrite it.
                    if (guild.Id != 0 && guild._gatewayVersion.HasValue)
                        versions[guild.Id.ToString(CultureInfo.InvariantCulture)] =
                            guild._gatewayVersion.Value.ToString(CultureInfo.InvariantCulture);
                    guild.Discord = this;
                    if (guild._gatewayDataMode == "partial")
                    {
                        var path = dir == null ? null : Path.Combine(dir, guild.Id.ToString(CultureInfo.InvariantCulture) + ".json");
                        if (path == null || !File.Exists(path))
                            throw new InvalidDataException("нет записи кэша для сервера в режиме partial");

                        // binary form first (no JSON at start-up); the JSON entry if it is missing or unreadable
                        var binPath = Path.ChangeExtension(path, ".bin");
                        var fromBin = false;
                        if (File.Exists(binPath))
                        {
                            try
                            {
                                GuildCacheBinary.ReadInto(binPath, guild, serializer);
                                fromBin = true;
                                fromBinary++;
                            }
                            catch (Exception)
                            {
                                try { File.Delete(binPath); } catch (Exception) { }
                            }
                        }
                        if (!fromBin)
                        {
                            using (var text = new StreamReader(path, Encoding.UTF8))
                            using (var reader = new JsonTextReader(text))
                                serializer.Populate(reader, guild);
                        }

                        fromCache++;
                        changes += ApplyPartialUpdates(guild, serializer);
                        ApplyChannelUpdates(guild);
                    }
                    else if (guild._gatewayDataMode == "full")
                    {
                        full++;
                    }

                    guild.ApplyGatewayProperties();
                    guild._gatewayPartialUpdates = null;
                    guild._gatewayChannelUpdates = null;
                }
            }
            catch (Exception ex)
            {
                this._readyGuildCacheRejected = true;
                System.Threading.Interlocked.Increment(ref s_guildCacheGeneration);
                this.AddDiagnostic($"кэш серверов: не удалось собрать READY из кэша ({ex.GetType().Name}: {ex.Message}), кэш очищен, переподключаюсь за полным READY");
                try
                {
                    lock (GuildCacheIoLock)
                    {
                        if (dir != null && Directory.Exists(dir))
                            Directory.Delete(dir, true);
                    }
                }
                catch (Exception) { }
                try { _ = this.InternalReconnectAsync(startNewSession: true); } catch (Exception) { }
                return false;
            }

            this._readyGuildVersions = versions;
            if (fromCache > 0 || full > 0 || readStates >= 0 || guildSettings >= 0)
                this.AddDiagnostic($"кэш серверов: из кэша {fromCache} (бинарных {fromBinary}), полностью {full}, изменений {changes}"
                    + (readStates >= 0 ? $", прочитанное из кэша {readStates}" : "")
                    + (guildSettings >= 0 ? $", настройки серверов из кэша {guildSettings}" : "")
                    + $", заполнение {Ms(started):0} мс");
            return true;
        }

        /// <summary>
        /// read_state / user_guild_settings that came "partial" (only entries changed since the cached version): the
        /// cached entries with the new ones laid over them. Returns how many entries came from the cache (-1: full).
        /// </summary>
        private static (int ReadStates, int GuildSettings) PrepareVersionedStates(ReadyPayload ready, string dir, JsonSerializer serializer)
        {
            int readStates = -1, guildSettings = -1;
            if (ready.ReadStates is VersionedList<DiscordReadState> states && states.Partial)
            {
                var path = dir == null ? null : Path.Combine(dir, ReadStateFile);
                if (path == null || !File.Exists(path))
                    throw new InvalidDataException("нет кэша read_state для partial");
                var byId = new Dictionary<ulong, DiscordReadState>();
                foreach (var cached in ReadStateCache.Read(path))
                    byId[cached.Id] = cached;
                readStates = byId.Count;
                foreach (var changed in states)
                    byId[changed.Id] = changed;
                var merged = new VersionedList<DiscordReadState> { Version = states.Version };
                merged.AddRange(byId.Values);
                ready.ReadStates = merged;
            }

            if (ready.UserGuildSettings is VersionedList<DiscordUserGuildSettings> settings && settings.Partial)
            {
                var path = dir == null ? null : Path.Combine(dir, GuildSettingsFile);
                if (path == null || !File.Exists(path))
                    throw new InvalidDataException("нет кэша user_guild_settings для partial");
                List<DiscordUserGuildSettings> cachedSettings;
                using (var text = new StreamReader(path, Encoding.UTF8))
                using (var reader = new JsonTextReader(text))
                    cachedSettings = serializer.Deserialize<List<DiscordUserGuildSettings>>(reader) ?? new List<DiscordUserGuildSettings>();
                var byGuild = new Dictionary<ulong, DiscordUserGuildSettings>();
                foreach (var cached in cachedSettings)
                    byGuild[cached.GuildId ?? 0] = cached;
                guildSettings = byGuild.Count;
                foreach (var changed in settings)
                    byGuild[changed.GuildId ?? 0] = changed;
                var merged = new VersionedList<DiscordUserGuildSettings> { Version = settings.Version };
                merged.AddRange(byGuild.Values);
                ready.UserGuildSettings = merged;
            }

            return (readStates, guildSettings);
        }

        private static int ApplyPartialUpdates(DiscordGuild guild, JsonSerializer serializer)
        {
            var updates = guild._gatewayPartialUpdates;
            if (updates == null)
                return 0;

            var count = 0;
            if (updates["channels"] is JArray channels)
            {
                guild._channels ??= new System.Collections.Concurrent.ConcurrentDictionary<ulong, DiscordChannel>();
                foreach (var item in channels.OfType<JObject>())
                {
                    var channel = serializer.Deserialize<DiscordChannel>(item.CreateReader());
                    if (channel == null) continue;
                    guild._channels[channel.Id] = channel;
                    count++;
                }
            }
            foreach (var id in Ids(updates["deleted_channel_ids"]))
            {
                guild._channels?.TryRemove(id, out _);
                count++;
            }

            if (updates["roles"] is JArray roles)
            {
                guild._roles ??= new System.Collections.Concurrent.ConcurrentDictionary<ulong, DiscordRole>();
                foreach (var item in roles.OfType<JObject>())
                {
                    var role = serializer.Deserialize<DiscordRole>(item.CreateReader());
                    if (role == null) continue;
                    guild._roles[role.Id] = role;
                    count++;
                }
            }
            foreach (var id in Ids(updates["deleted_role_ids"]))
            {
                guild._roles?.TryRemove(id, out _);
                count++;
            }

            // emojis and stickers: only now turned into objects (they otherwise stay raw until first use)
            var emojiUpdates = updates["emojis"] as JArray;
            var emojiDeletes = Ids(updates["deleted_emoji_ids"]).ToList();
            if ((emojiUpdates?.Count ?? 0) > 0 || emojiDeletes.Count > 0)
            {
                guild.EnsureLazyCollections();
                var emojis = guild._emojis;
                foreach (var item in emojiUpdates?.OfType<JObject>() ?? Enumerable.Empty<JObject>())
                {
                    var emoji = serializer.Deserialize<DiscordEmoji>(item.CreateReader());
                    if (emoji == null) continue;
                    emoji.Discord = guild.Discord;
                    emojis[emoji.Id] = emoji;
                    count++;
                }
                foreach (var id in emojiDeletes)
                {
                    emojis.TryRemove(id, out _);
                    count++;
                }
            }

            var stickerUpdates = updates["stickers"] as JArray;
            var stickerDeletes = Ids(updates["deleted_sticker_ids"]).ToList();
            if ((stickerUpdates?.Count ?? 0) > 0 || stickerDeletes.Count > 0)
            {
                guild.EnsureLazyCollections();
                var stickers = guild._stickers;
                foreach (var item in stickerUpdates?.OfType<JObject>() ?? Enumerable.Empty<JObject>())
                {
                    var sticker = serializer.Deserialize<DiscordMessageSticker>(item.CreateReader());
                    if (sticker == null) continue;
                    sticker.Discord = guild.Discord;
                    stickers[sticker.Id] = sticker;
                    count++;
                }
                foreach (var id in stickerDeletes)
                {
                    stickers.TryRemove(id, out _);
                    count++;
                }
            }

            return count;
        }

        private static void ApplyChannelUpdates(DiscordGuild guild)
        {
            var updates = guild._gatewayChannelUpdates;
            if (updates == null || guild._channels == null)
                return;

            foreach (var item in updates.OfType<JObject>())
            {
                if (!ulong.TryParse((string)item["id"], NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                    || !guild._channels.TryGetValue(id, out var channel))
                    continue;

                if (item.TryGetValue("last_message_id", out var lastMessage))
                {
                    channel.LastMessageId = lastMessage.Type == JTokenType.Null
                        ? null
                        : ulong.TryParse(lastMessage.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var m) ? m : channel.LastMessageId;
                }
                if (item.TryGetValue("last_pin_timestamp", out var lastPin))
                {
                    if (lastPin.Type == JTokenType.Null)
                        channel.LastPinTimestamp = null;
                    else if (lastPin.Type == JTokenType.Date)
                        channel.LastPinTimestamp = lastPin.Value<DateTime>();
                    else if (DateTimeOffset.TryParse(lastPin.ToString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var pin))
                        channel.LastPinTimestamp = pin;
                }
            }
        }

        private static IEnumerable<ulong> Ids(JToken token)
        {
            if (token is not JArray array)
                yield break;
            foreach (var item in array)
            {
                if (ulong.TryParse(item.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var id))
                    yield return id;
            }
        }

        // ------------------------------------------------------------------ writing the cache (background, after READY)

        private static readonly string[] CachedParts = { "channels", "roles", "emojis", "stickers" };

        /// <summary>
        /// Saves the guilds of a CLIENT_STATE_V2 READY from its raw bytes: full guilds as the exact JSON Discord sent
        /// (properties flattened onto the object, plus channels, roles, emojis, stickers), partial guilds by applying
        /// their partial_updates to the cached entry; then the index with every guild's new version.
        /// </summary>
        private void UpdateGuildCache(ArraySegment<byte> data)
        {
            var dir = this.GuildCacheUserDirectory();
            if (dir == null)
                return;

            var started = Stopwatch.GetTimestamp();
            Directory.CreateDirectory(dir);
            var old = LoadGuildCacheIndex(dir) ?? new GuildCacheIndex();
            var index = new GuildCacheIndex();
            int written = 0, merged = 0, kept = 0, skipped = 0, converted = 0;
            var stateNotes = new List<string>();
            long bytes = 0;
            var sawGuilds = false;

            var text = Encoding.UTF8.GetString(data.Array, data.Offset, data.Count);
            using (var reader = new JsonTextReader(new StringReader(text)) { DateParseHandling = DateParseHandling.None })
            {
                var info = (IJsonLineInfo)reader;
                while (reader.Read())
                {
                    if (reader.TokenType == JsonToken.PropertyName && reader.Depth == 1 && (string)reader.Value == "d")
                        break;
                }
                if (!reader.Read() || reader.TokenType != JsonToken.StartObject)
                    return;

                // Raw JSON of the value the reader is on (an object or array): the payload is one line, so the line
                // position is the character index.
                string Slice()
                {
                    var start = info.LinePosition - 1;
                    reader.Skip();
                    return text.Substring(start, info.LinePosition - start);
                }

                while (reader.Read() && reader.TokenType == JsonToken.PropertyName)
                {
                    var key = (string)reader.Value;
                    reader.Read();
                    if (key == "api_code_version" && reader.TokenType == JsonToken.Integer)
                    {
                        index.ApiCodeVersion = Convert.ToInt64(reader.Value, CultureInfo.InvariantCulture);
                        continue;
                    }
                    if ((key == "read_state" || key == "user_guild_settings") && reader.TokenType == JsonToken.StartObject)
                    {
                        stateNotes.Add(this.UpdateVersionedStateCache(dir, key, JObject.Load(reader), index));
                        continue;
                    }
                    if (key != "guilds" || reader.TokenType != JsonToken.StartArray)
                    {
                        reader.Skip();
                        continue;
                    }

                    sawGuilds = true;
                    while (reader.Read() && reader.TokenType == JsonToken.StartObject)
                    {
                        string id = null, mode = null, properties = null, partialUpdates = null;
                        long? version = null;
                        var parts = new Dictionary<string, string>();
                        while (reader.Read() && reader.TokenType == JsonToken.PropertyName)
                        {
                            var name = (string)reader.Value;
                            reader.Read();
                            var container = reader.TokenType is JsonToken.StartObject or JsonToken.StartArray;
                            switch (name)
                            {
                                case "id": id = Convert.ToString(reader.Value, CultureInfo.InvariantCulture); break;
                                case "data_mode": mode = reader.Value as string; break;
                                case "version":
                                    if (reader.TokenType == JsonToken.Integer)
                                        version = Convert.ToInt64(reader.Value, CultureInfo.InvariantCulture);
                                    else if (long.TryParse(reader.Value as string, out var v))
                                        version = v;
                                    break;
                                case "properties": if (container) properties = Slice(); else reader.Skip(); break;
                                case "partial_updates": if (container) partialUpdates = Slice(); else reader.Skip(); break;
                                case "channels":
                                case "roles":
                                case "emojis":
                                case "stickers":
                                    if (container) parts[name] = Slice(); else reader.Skip();
                                    break;
                                default: reader.Skip(); break;
                            }
                        }

                        if (id == null || version == null || mode == null)
                        {
                            skipped++;
                            continue;
                        }

                        var path = Path.Combine(dir, id + ".json");
                        var binPath = Path.ChangeExtension(path, ".bin");
                        if (mode == "full")
                        {
                            var entry = ComposeEntry(properties, parts);
                            WriteFileAtomically(path, entry);
                            WriteBinary(entry, binPath);
                            bytes += entry.Length;
                            index.Versions[id] = version.Value;
                            written++;
                        }
                        else if (mode == "partial" && old.Versions.TryGetValue(id, out var oldVersion) && File.Exists(path))
                        {
                            var hasUpdates = HasChanges(partialUpdates);
                            var versionChanged = oldVersion != version.Value && !string.IsNullOrEmpty(properties);
                            if (hasUpdates || versionChanged)
                            {
                                var entry = MergeEntry(File.ReadAllText(path), hasUpdates ? JObject.Parse(partialUpdates) : null, properties);
                                WriteFileAtomically(path, entry);
                                WriteBinary(entry, binPath);
                                merged++;
                            }
                            else
                            {
                                // entries written before the binary form existed get it now
                                if (!File.Exists(binPath))
                                {
                                    WriteBinary(File.ReadAllText(path), binPath);
                                    converted++;
                                }
                                kept++;
                            }
                            index.Versions[id] = version.Value;
                        }
                        else
                        {
                            skipped++;
                        }
                    }
                }
            }

            if (!sawGuilds)
                return;

            var versions = new JObject();
            foreach (var pair in index.Versions)
                versions[pair.Key] = pair.Value;
            var indexJson = new JObject
            {
                ["api_code_version"] = index.ApiCodeVersion,
                ["guilds"] = versions,
            };
            if (index.ReadStateVersion.HasValue)
                indexJson["read_state_version"] = index.ReadStateVersion.Value;
            if (index.GuildSettingsVersion.HasValue)
                indexJson["user_guild_settings_version"] = index.GuildSettingsVersion.Value;
            WriteFileAtomically(Path.Combine(dir, "index.json"), indexJson.ToString(Formatting.None));

            // guilds the user left
            foreach (var file in Directory.GetFiles(dir))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                if (name != "index" && name != "read_state" && name != "guild_settings" && !index.Versions.ContainsKey(name))
                {
                    try { File.Delete(file); } catch (Exception) { }
                }
            }

            this.AddDiagnostic($"кэш серверов: записано {written} ({Size(bytes)}), обновлено {merged}, без изменений {kept}, переведено в бинарный вид {converted}, пропущено {skipped}, api_code_version {index.ApiCodeVersion}"
                + (stateNotes.Count > 0 ? "; " + string.Join("; ", stateNotes) : "")
                + $", {Ms(started):0} мс");
        }

        /// <summary>Saves read_state (binary) or user_guild_settings (JSON) from a versioned structure of READY.</summary>
        private string UpdateVersionedStateCache(string dir, string key, JObject state, GuildCacheIndex index)
        {
            var version = (long?)state["version"];
            var partial = (bool?)state["partial"] ?? false;
            var entries = state["entries"] as JArray ?? new JArray();
            if (version == null)
                return key + ": без версии";

            var serializer = new JsonSerializer();
            if (key == "read_state")
            {
                var path = Path.Combine(dir, ReadStateFile);
                if (!partial)
                {
                    ReadStateCache.Write(path, entries.ToObject<List<DiscordReadState>>(serializer));
                }
                else if (File.Exists(path))
                {
                    if (entries.Count > 0)
                    {
                        var byId = new Dictionary<ulong, DiscordReadState>();
                        foreach (var cached in ReadStateCache.Read(path))
                            byId[cached.Id] = cached;
                        foreach (var changed in entries.ToObject<List<DiscordReadState>>(serializer))
                            byId[changed.Id] = changed;
                        ReadStateCache.Write(path, byId.Values);
                    }
                }
                else
                {
                    return "read_state: partial без кэша";
                }
                index.ReadStateVersion = version;
                return $"read_state {(partial ? "изменений" : "записей")} {entries.Count}, версия {version}";
            }

            var settingsPath = Path.Combine(dir, GuildSettingsFile);
            if (!partial)
            {
                WriteFileAtomically(settingsPath, entries.ToString(Formatting.None));
            }
            else if (File.Exists(settingsPath))
            {
                if (entries.Count > 0)
                {
                    var list = JArray.Parse(File.ReadAllText(settingsPath));
                    foreach (var changed in entries)
                    {
                        var guildId = (string)changed["guild_id"];
                        var existing = list.FirstOrDefault(x => (string)x["guild_id"] == guildId);
                        if (existing != null)
                            existing.Replace(changed.DeepClone());
                        else
                            list.Add(changed.DeepClone());
                    }
                    WriteFileAtomically(settingsPath, list.ToString(Formatting.None));
                }
            }
            else
            {
                return "user_guild_settings: partial без кэша";
            }
            index.GuildSettingsVersion = version;
            return $"user_guild_settings {(partial ? "изменений" : "записей")} {entries.Count}, версия {version}";
        }

        /// <summary>The binary form is an optimisation: when it cannot be written, the JSON entry is still used.</summary>
        private static void WriteBinary(string entryJson, string binPath)
        {
            try
            {
                GuildCacheBinary.WriteFromJsonEntry(entryJson, binPath);
            }
            catch (Exception)
            {
                try { File.Delete(binPath); } catch (Exception) { }
            }
        }

        private static bool HasChanges(string partialUpdates)
        {
            if (string.IsNullOrEmpty(partialUpdates))
                return false;
            var updates = JObject.Parse(partialUpdates);
            return updates.Properties().Any(p => p.Value is JArray a && a.Count > 0);
        }

        /// <summary>{ ...properties' fields, "channels": [...], "roles": [...], "emojis": [...], "stickers": [...] }</summary>
        private static string ComposeEntry(string properties, Dictionary<string, string> parts)
        {
            var sb = new StringBuilder();
            sb.Append('{');
            var inner = properties?.Trim();
            if (inner != null && inner.Length > 2 && inner[0] == '{')
                sb.Append(inner, 1, inner.Length - 2);
            foreach (var key in CachedParts)
            {
                if (!parts.TryGetValue(key, out var value))
                    continue;
                if (sb.Length > 1)
                    sb.Append(',');
                sb.Append('"').Append(key).Append("\":").Append(value);
            }
            sb.Append('}');
            return sb.ToString();
        }

        private static string MergeEntry(string entryJson, JObject updates, string propertiesJson = null)
        {
            var entry = JObject.Parse(entryJson);
            if (!string.IsNullOrEmpty(propertiesJson))
            {
                var props = JObject.Parse(propertiesJson);
                foreach (var prop in props.Properties())
                {
                    if (Array.IndexOf(CachedParts, prop.Name) < 0)
                        entry[prop.Name] = prop.Value.DeepClone();
                }
            }
            if (updates != null)
            {
                foreach (var (part, deleted) in new[] { ("channels", "deleted_channel_ids"), ("roles", "deleted_role_ids"), ("emojis", "deleted_emoji_ids"), ("stickers", "deleted_sticker_ids") })
                {
                    var list = entry[part] as JArray ?? new JArray();
                    var byId = new Dictionary<string, JToken>();
                    foreach (var item in list)
                    {
                        var id = (string)item["id"];
                        if (id != null) byId[id] = item;
                    }
                    if (updates[part] is JArray changed)
                    {
                        foreach (var item in changed)
                        {
                            var id = (string)item["id"];
                            if (id == null) continue;
                            var clone = item.DeepClone();
                            if (byId.TryGetValue(id, out var existing))
                                existing.Replace(clone);
                            else
                                list.Add(clone);
                            byId[id] = clone;
                        }
                    }
                    if (updates[deleted] is JArray gone)
                    {
                        var ids = new HashSet<string>(gone.Select(x => x.ToString()));
                        foreach (var item in list.Where(x => ids.Contains((string)x["id"])).ToList())
                            item.Remove();
                    }
                    entry[part] = list;
                }
            }
            return entry.ToString(Formatting.None);
        }

        private void UpdateGuildCacheLater(MemoryStream stream)
        {
            if (this.GuildCacheUserDirectory() == null)
                return;
            // Each event owns its stream. Keep just its backing buffer until the disk task finishes.
            if (!stream.TryGetBuffer(out var data))
                data = new ArraySegment<byte>(stream.ToArray());
            var gen = System.Threading.Volatile.Read(ref s_guildCacheGeneration);
            Task.Run(async () =>
            {
                await Task.Delay(2500).ConfigureAwait(false); // after the start-up rush
                if (System.Threading.Volatile.Read(ref s_guildCacheGeneration) != gen || this.GuildCacheUserDirectory() == null)
                    return;
                try
                {
                    lock (GuildCacheIoLock)
                    {
                        if (System.Threading.Volatile.Read(ref s_guildCacheGeneration) != gen)
                            return;
                        this.UpdateGuildCache(data);
                    }
                }
                catch (Exception ex)
                {
                    this.AddDiagnostic("кэш серверов: запись не удалась " + ex.GetType().Name + ": " + ex.Message);
                }
            });
        }
    }
}
