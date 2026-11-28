using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text;
using DSharpPlus.Entities;
using DSharpPlus.Net.Serialization;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace DSharpPlus
{
    /// <summary>
    /// Binary form of a guild cache entry, for reading at start-up without JSON: filling 43 guilds from the JSON entries
    /// took ~700 ms on a Lumia 950 (3.3 MB of channels, roles, emojis), most of READY handling.
    /// Plain guild channels and roles are stored field by field (exactly the fields FastEntityReader sets, so the result
    /// equals the JSON path); forums, threads and other channel types, the guild's own properties and role tags that
    /// cannot be stored as fields keep their JSON; emojis and stickers stay raw JSON (they are parsed on first use).
    /// The JSON entry stays the source of truth for merging partial_updates; this file is derived from it.
    /// </summary>
    internal static class GuildCacheBinary
    {
        private const int Magic = 0x3143474C; // "LGC1"
        private const int FormatVersion = 1;

        // ------------------------------------------------------------------ write (background)

        public static void WriteFromJsonEntry(string entryJson, string path)
        {
            var serializer = new JsonSerializer();
            string emojis = null, stickers = null;
            var properties = new JObject();
            var channels = new List<(DiscordChannel Plain, string Json)>();
            var roles = new List<DiscordRole>();

            using (var reader = new JsonTextReader(new StringReader(entryJson)))
            {
                if (!reader.Read() || reader.TokenType != JsonToken.StartObject)
                    throw new InvalidDataException("запись кэша не объект");

                while (reader.Read() && reader.TokenType == JsonToken.PropertyName)
                {
                    var name = (string)reader.Value;
                    reader.Read();
                    switch (name)
                    {
                        case "channels" when reader.TokenType == JsonToken.StartArray:
                            while (reader.Read() && reader.TokenType != JsonToken.EndArray)
                            {
                                if (reader.TokenType != JsonToken.StartObject) { reader.Skip(); continue; }
                                var plain = FastEntityReader.ReadChannel(reader, out var full);
                                channels.Add(full == null ? (plain, null) : (null, full.ToString(Formatting.None)));
                            }
                            break;
                        case "roles" when reader.TokenType == JsonToken.StartArray:
                            while (reader.Read() && reader.TokenType != JsonToken.EndArray)
                            {
                                if (reader.TokenType != JsonToken.StartObject) { reader.Skip(); continue; }
                                roles.Add(FastEntityReader.ReadRole(reader, serializer));
                            }
                            break;
                        case "emojis":
                            emojis = reader.TokenType == JsonToken.Null ? null : JToken.Load(reader).ToString(Formatting.None);
                            break;
                        case "stickers":
                            stickers = reader.TokenType == JsonToken.Null ? null : JToken.Load(reader).ToString(Formatting.None);
                            break;
                        default:
                            properties[name] = JToken.Load(reader);
                            break;
                    }
                }
            }

            var tmp = path + ".tmp";
            using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write))
            using (var w = new BinaryWriter(stream, Encoding.UTF8))
            {
                w.Write(Magic);
                w.Write(FormatVersion);
                WriteString(w, properties.Count > 0 ? properties.ToString(Formatting.None) : null);
                WriteString(w, emojis);
                WriteString(w, stickers);

                w.Write(channels.Count);
                foreach (var (plain, json) in channels)
                {
                    if (json != null)
                    {
                        w.Write((byte)1);
                        WriteString(w, json);
                    }
                    else
                    {
                        w.Write((byte)0);
                        WriteChannel(w, plain);
                    }
                }

                w.Write(roles.Count);
                foreach (var role in roles)
                    WriteRole(w, role);
            }
            if (File.Exists(path))
                File.Delete(path);
            File.Move(tmp, path);
        }

        private static void WriteChannel(BinaryWriter w, DiscordChannel c)
        {
            w.Write(c.Id);
            WriteU64(w, c.GuildId);
            WriteU64(w, c.ParentId);
            WriteString(w, c.Name);
            w.Write((int)c.Type);
            w.Write(c.Position);
            var overwrites = c._permissionOverwrites;
            w.Write(overwrites?.Count ?? -1);
            if (overwrites != null)
            {
                foreach (var o in overwrites)
                {
                    w.Write(o.Id);
                    w.Write((int)o.Type);
                    w.Write((ulong)o.Allowed);
                    w.Write((ulong)o.Denied);
                }
            }
            WriteString(w, c.Topic);
            WriteU64(w, c.LastMessageId);
            WriteI32(w, c.Bitrate);
            WriteI32(w, c.UserLimit);
            WriteI32(w, c.PerUserRateLimit);
            WriteI32(w, c.QualityMode.HasValue ? (int?)c.QualityMode.Value : null);
            w.Write(c.LastPinTimestamp.HasValue);
            if (c.LastPinTimestamp.HasValue)
            {
                w.Write(c.LastPinTimestamp.Value.Ticks);
                w.Write((short)c.LastPinTimestamp.Value.Offset.TotalMinutes);
            }
            w.Write(c.IsNSFW);
            WriteString(w, c.RtcRegionId);
            WriteU64(w, c.UserPermissions.HasValue ? (ulong?)(ulong)c.UserPermissions.Value : null);
        }

        private static void WriteRole(BinaryWriter w, DiscordRole r)
        {
            w.Write(r.Id);
            WriteString(w, r.Name);
            w.Write(r._color);
            w.Write(r.IsHoisted);
            WriteString(w, r.IconHash);
            WriteString(w, r._emoji);
            w.Write(r.Position);
            w.Write((ulong)r.Permissions);
            w.Write(r.IsManaged);
            w.Write(r.IsMentionable);
            var tags = r.Tags;
            w.Write(tags != null);
            if (tags != null)
            {
                WriteU64(w, tags.BotId);
                WriteU64(w, tags.IntegrationId);
                var premium = tags._premiumSubscriber;
                w.Write(premium.HasValue);
                if (premium.HasValue)
                {
                    w.Write(premium.Value.HasValue);
                    w.Write(premium.Value ?? false);
                }
            }
        }

        // ------------------------------------------------------------------ read (READY)

        public static void ReadInto(string path, DiscordGuild guild, JsonSerializer serializer)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024);
            using var r = new BinaryReader(stream, Encoding.UTF8);
            if (r.ReadInt32() != Magic || r.ReadInt32() != FormatVersion)
                throw new InvalidDataException("другой формат бинарного кэша");

            var properties = ReadString(r);
            if (properties != null)
            {
                using var reader = new JsonTextReader(new StringReader(properties));
                serializer.Populate(reader, guild);
            }
            guild._rawEmojis = ReadString(r);
            guild._rawStickers = ReadString(r);

            var channelCount = r.ReadInt32();
            var channels = new ConcurrentDictionary<ulong, DiscordChannel>();
            for (var i = 0; i < channelCount; i++)
            {
                DiscordChannel channel;
                if (r.ReadByte() == 1)
                {
                    using var reader = new JsonTextReader(new StringReader(ReadString(r)));
                    channel = serializer.Deserialize<DiscordChannel>(reader);
                }
                else
                {
                    channel = ReadChannel(r);
                }
                if (channel != null)
                    channels[channel.Id] = channel;
            }
            guild._channels = channels;

            var roleCount = r.ReadInt32();
            var roles = new ConcurrentDictionary<ulong, DiscordRole>();
            for (var i = 0; i < roleCount; i++)
            {
                var role = ReadRole(r);
                roles[role.Id] = role;
            }
            guild._roles = roles;
        }

        private static DiscordChannel ReadChannel(BinaryReader r)
        {
            var c = new DiscordChannel
            {
                Id = r.ReadUInt64(),
                GuildId = ReadU64(r),
                ParentId = ReadU64(r),
                Name = ReadString(r),
                Type = (ChannelType)r.ReadInt32(),
                Position = r.ReadInt32(),
            };
            var overwriteCount = r.ReadInt32();
            if (overwriteCount >= 0)
            {
                var list = new List<DiscordOverwrite>(overwriteCount);
                for (var i = 0; i < overwriteCount; i++)
                {
                    list.Add(new DiscordOverwrite
                    {
                        Id = r.ReadUInt64(),
                        Type = (OverwriteType)r.ReadInt32(),
                        Allowed = (Permissions)r.ReadUInt64(),
                        Denied = (Permissions)r.ReadUInt64(),
                    });
                }
                c._permissionOverwrites = list;
            }
            c.Topic = ReadString(r);
            c.LastMessageId = ReadU64(r);
            c.Bitrate = ReadI32(r);
            c.UserLimit = ReadI32(r);
            c.PerUserRateLimit = ReadI32(r);
            var quality = ReadI32(r);
            c.QualityMode = quality.HasValue ? (VideoQualityMode?)quality.Value : null;
            if (r.ReadBoolean())
            {
                var ticks = r.ReadInt64();
                var offset = r.ReadInt16();
                c.LastPinTimestamp = new DateTimeOffset(ticks, TimeSpan.FromMinutes(offset));
            }
            c.IsNSFW = r.ReadBoolean();
            c.RtcRegionId = ReadString(r);
            var permissions = ReadU64(r);
            c.UserPermissions = permissions.HasValue ? (Permissions?)(Permissions)permissions.Value : null;
            return c;
        }

        private static DiscordRole ReadRole(BinaryReader r)
        {
            var role = new DiscordRole
            {
                Id = r.ReadUInt64(),
                Name = ReadString(r),
            };
            role._color = r.ReadInt32();
            role.IsHoisted = r.ReadBoolean();
            role.IconHash = ReadString(r);
            role._emoji = ReadString(r);
            role.Position = r.ReadInt32();
            role.Permissions = (Permissions)r.ReadUInt64();
            role.IsManaged = r.ReadBoolean();
            role.IsMentionable = r.ReadBoolean();
            if (r.ReadBoolean())
            {
                var tags = new DiscordRoleTags
                {
                    BotId = ReadU64(r),
                    IntegrationId = ReadU64(r),
                };
                if (r.ReadBoolean())
                {
                    var hasValue = r.ReadBoolean();
                    var value = r.ReadBoolean();
                    tags._premiumSubscriber = new Optional<bool?>(hasValue ? value : (bool?)null);
                }
                else
                {
                    tags._premiumSubscriber = default;
                }
                role.Tags = tags;
            }
            return role;
        }

        // ------------------------------------------------------------------ values

        private static void WriteString(BinaryWriter w, string value)
        {
            w.Write(value != null);
            if (value != null)
                w.Write(value);
        }

        private static string ReadString(BinaryReader r)
            => r.ReadBoolean() ? r.ReadString() : null;

        private static void WriteU64(BinaryWriter w, ulong? value)
        {
            w.Write(value.HasValue);
            if (value.HasValue)
                w.Write(value.Value);
        }

        private static ulong? ReadU64(BinaryReader r)
            => r.ReadBoolean() ? r.ReadUInt64() : (ulong?)null;

        private static void WriteI32(BinaryWriter w, int? value)
        {
            w.Write(value.HasValue);
            if (value.HasValue)
                w.Write(value.Value);
        }

        private static int? ReadI32(BinaryReader r)
            => r.ReadBoolean() ? r.ReadInt32() : (int?)null;
    }
}
