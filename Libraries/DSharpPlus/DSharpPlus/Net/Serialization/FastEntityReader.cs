using System;
using System.Collections.Generic;
using System.Globalization;
using DSharpPlus.Entities;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace DSharpPlus.Net.Serialization
{
    /// <summary>
    /// Fills the most numerous Discord objects (guild channels, their permission overwrites, roles) field by field,
    /// without the serializer's reflection. On the phone (.NET Native) creating objects through reflection was ~90% of
    /// the time spent parsing READY (thousands of channels and roles), while reading the JSON itself is cheap.
    /// Only the fields declared with [JsonProperty] on these types are read, the same ones the serializer sets.
    /// </summary>
    internal static class FastEntityReader
    {
        /// <summary>Switch to compare against the general serializer (tests).</summary>
        internal static bool Enabled = true;

        // ------------------------------------------------------------------ channels (streamed straight from the reader)

        /// <summary>Channel types read here: plain guild channels. Forums, threads and DMs keep the general path.</summary>
        internal static bool HandlesChannelType(ChannelType type)
            => type is ChannelType.Text or ChannelType.Voice or ChannelType.Category or ChannelType.Announcement
                or ChannelType.Store or ChannelType.Stage or ChannelType.Directory;

        /// <summary>
        /// Reads a channel object from the reader (positioned on its StartObject). Building a JObject for each channel
        /// was ~90% of the channel time, and channels are half of READY, so plain guild channels are read straight
        /// from the reader. Until the "type" property shows a plain guild channel, properties are also kept as
        /// tokens: when the channel turns out to be a forum, thread or DM, <paramref name="full"/> is the complete
        /// object for the general serializer, and the returned channel is to be discarded.
        /// </summary>
        internal static DiscordChannel ReadChannel(JsonReader reader, out JObject full)
        {
            full = null;
            var channel = new DiscordChannel();
            var collected = new JObject();
            var collecting = true;
            while (reader.Read() && reader.TokenType == JsonToken.PropertyName)
            {
                var name = (string)reader.Value;
                if (!reader.Read())
                    break;

                if (collecting)
                {
                    // a repeated key replaces the earlier one, as JObject.Load does
                    if (reader.TokenType is JsonToken.StartObject or JsonToken.StartArray)
                    {
                        var token = JToken.Load(reader);
                        collected[name] = token;
                        using (var tokenReader = token.CreateReader())
                        {
                            tokenReader.Read();
                            ApplyChannelProperty(channel, name, tokenReader);
                        }
                    }
                    else
                    {
                        // primitives: the value straight from the reader (JValue infers the same token type)
                        collected[name] = reader.TokenType is JsonToken.Null or JsonToken.Undefined
                            ? JValue.CreateNull()
                            : new JValue(reader.Value);
                        ApplyChannelProperty(channel, name, reader);
                    }
                    if (name == "type" && HandlesChannelType(channel.Type) && collected[name].Type != JTokenType.Null)
                        collecting = false;
                }
                else
                {
                    ApplyChannelProperty(channel, name, reader);
                }
            }

            if (!HandlesChannelType(channel.Type))
                full = collected;
            return channel;
        }

        private static void ApplyChannelProperty(DiscordChannel channel, string name, JsonReader reader)
        {
            // a null clears the field: with a repeated key the last value wins, as it did through the JObject
            var isNull = reader.TokenType is JsonToken.Null or JsonToken.Undefined;
            switch (name)
            {
                case "id": if (!isNull) channel.Id = ReaderSnowflake(reader); break;
                case "guild_id": channel.GuildId = isNull ? (ulong?)null : ReaderSnowflake(reader); break;
                case "parent_id": channel.ParentId = isNull ? (ulong?)null : ReaderSnowflake(reader); break; // NullValueHandling.Include
                case "name": channel.Name = isNull ? null : ReaderString(reader); break;
                case "type": if (!isNull) channel.Type = (ChannelType)ReaderInt(reader); break;
                case "position": if (!isNull) channel.Position = ReaderInt(reader); break;
                case "permission_overwrites":
                    if (reader.TokenType == JsonToken.StartArray)
                    {
                        var list = new List<DiscordOverwrite>();
                        while (reader.Read() && reader.TokenType != JsonToken.EndArray)
                        {
                            if (reader.TokenType == JsonToken.StartObject)
                                list.Add(ReadOverwrite(reader));
                            else
                                reader.Skip();
                        }
                        channel._permissionOverwrites = list;
                    }
                    else
                    {
                        reader.Skip();
                    }
                    break;
                case "topic": channel.Topic = isNull ? null : ReaderString(reader); break;
                case "last_message_id": channel.LastMessageId = isNull ? (ulong?)null : ReaderSnowflake(reader); break;
                case "bitrate": channel.Bitrate = isNull ? (int?)null : ReaderInt(reader); break;
                case "user_limit": channel.UserLimit = isNull ? (int?)null : ReaderInt(reader); break;
                case "rate_limit_per_user": channel.PerUserRateLimit = isNull ? (int?)null : ReaderInt(reader); break;
                case "video_quality_mode": channel.QualityMode = isNull ? (VideoQualityMode?)null : (VideoQualityMode)ReaderInt(reader); break;
                case "last_pin_timestamp": channel.LastPinTimestamp = isNull ? null : ReaderTimestamp(reader); break;
                case "nsfw": channel.IsNSFW = !isNull && Convert.ToBoolean(reader.Value, CultureInfo.InvariantCulture); break;
                case "rtc_region": channel.RtcRegionId = isNull ? null : ReaderString(reader); break;
                case "permissions": channel.UserPermissions = isNull ? Permissions.None : ReaderPermissions(reader); break;
                default:
                    reader.Skip();
                    break;
            }
        }

        private static DiscordOverwrite ReadOverwrite(JsonReader reader)
        {
            var overwrite = new DiscordOverwrite();
            while (reader.Read() && reader.TokenType == JsonToken.PropertyName)
            {
                var name = (string)reader.Value;
                if (!reader.Read())
                    break;
                var isNull = reader.TokenType is JsonToken.Null or JsonToken.Undefined;
                switch (name)
                {
                    case "id": if (!isNull) overwrite.Id = ReaderSnowflake(reader); break;
                    case "type":
                        if (isNull) break;
                        if (reader.TokenType == JsonToken.String)
                            overwrite.Type = string.Equals((string)reader.Value, "member", StringComparison.OrdinalIgnoreCase) ? OverwriteType.Member : OverwriteType.Role;
                        else
                            overwrite.Type = (OverwriteType)ReaderInt(reader);
                        break;
                    case "allow": if (!isNull) overwrite.Allowed = ReaderPermissions(reader); break;
                    case "deny": if (!isNull) overwrite.Denied = ReaderPermissions(reader); break;
                    default: reader.Skip(); break;
                }
            }
            return overwrite;
        }

        // ------------------------------------------------------------------ roles (streamed straight from the reader)

        internal static DiscordRole ReadRole(JsonReader reader, JsonSerializer serializer)
        {
            var role = new DiscordRole();
            while (reader.Read() && reader.TokenType == JsonToken.PropertyName)
            {
                var name = (string)reader.Value;
                if (!reader.Read())
                    break;
                var isNull = reader.TokenType is JsonToken.Null or JsonToken.Undefined;
                switch (name)
                {
                    case "id": if (!isNull) role.Id = ReaderSnowflake(reader); break;
                    case "name": if (!isNull) role.Name = Convert.ToString(reader.Value, CultureInfo.InvariantCulture); break;
                    case "color": if (!isNull) role._color = Convert.ToInt32(reader.Value, CultureInfo.InvariantCulture); break;
                    case "hoist": if (!isNull) role.IsHoisted = Convert.ToBoolean(reader.Value, CultureInfo.InvariantCulture); break;
                    case "icon": role.IconHash = isNull ? null : Convert.ToString(reader.Value, CultureInfo.InvariantCulture); break;
                    case "unicode_emoji": role._emoji = isNull ? null : Convert.ToString(reader.Value, CultureInfo.InvariantCulture); break;
                    case "position": if (!isNull) role.Position = Convert.ToInt32(reader.Value, CultureInfo.InvariantCulture); break;
                    case "permissions":
                        if (!isNull)
                            role.Permissions = reader.TokenType == JsonToken.String
                                ? DiscordPermissionsJsonConverter.Parse((string)reader.Value)
                                : (Permissions)unchecked((ulong)Convert.ToInt64(reader.Value, CultureInfo.InvariantCulture));
                        break;
                    case "managed": if (!isNull) role.IsManaged = Convert.ToBoolean(reader.Value, CultureInfo.InvariantCulture); break;
                    case "mentionable": if (!isNull) role.IsMentionable = Convert.ToBoolean(reader.Value, CultureInfo.InvariantCulture); break;
                    case "tags":
                        if (!isNull) role.Tags = serializer.Deserialize<DiscordRoleTags>(reader);
                        break;
                    default:
                        reader.Skip();
                        break;
                }
            }
            return role;
        }

        // ------------------------------------------------------------------ values

        private static ulong ReaderSnowflake(JsonReader reader)
        {
            if (reader.TokenType == JsonToken.Integer)
                return unchecked((ulong)Convert.ToInt64(reader.Value, CultureInfo.InvariantCulture));
            return ulong.TryParse(Convert.ToString(reader.Value, CultureInfo.InvariantCulture), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : 0;
        }

        private static string ReaderString(JsonReader reader)
            => Convert.ToString(reader.Value, CultureInfo.InvariantCulture);

        private static int ReaderInt(JsonReader reader)
            => reader.TokenType == JsonToken.String
                ? int.Parse((string)reader.Value, NumberStyles.Integer, CultureInfo.InvariantCulture)
                : Convert.ToInt32(reader.Value, CultureInfo.InvariantCulture);

        private static Permissions ReaderPermissions(JsonReader reader)
            => reader.TokenType == JsonToken.String
                ? DiscordPermissionsJsonConverter.Parse((string)reader.Value)
                : (Permissions)unchecked((ulong)Convert.ToInt64(reader.Value, CultureInfo.InvariantCulture));

        private static DateTimeOffset? ReaderTimestamp(JsonReader reader)
        {
            if (reader.Value is DateTimeOffset offset) return offset;
            if (reader.Value is DateTime date) return new DateTimeOffset(date);
            return DateTimeOffset.TryParse(Convert.ToString(reader.Value, CultureInfo.InvariantCulture), CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) ? parsed : (DateTimeOffset?)null;
        }
    }

    /// <summary>Reads roles with <see cref="FastEntityReader"/>; writing goes through the normal serializer.</summary>
    internal sealed class DiscordRoleJsonConverter : JsonConverter
    {
        public override bool CanWrite => false;

        public override bool CanConvert(Type objectType) => objectType == typeof(DiscordRole);

        public override object ReadJson(JsonReader reader, Type objectType, object existingValue, JsonSerializer serializer)
        {
            if (reader.TokenType == JsonToken.Null)
                return null;

            if (!FastEntityReader.Enabled || existingValue != null)
            {
                // populate an existing role / comparison runs: the general way
                var role = existingValue as DiscordRole ?? new DiscordRole();
                serializer.Populate(reader, role);
                return role;
            }

            return FastEntityReader.ReadRole(reader, serializer);
        }

        public override void WriteJson(JsonWriter writer, object value, JsonSerializer serializer)
            => throw new NotSupportedException();
    }
}
