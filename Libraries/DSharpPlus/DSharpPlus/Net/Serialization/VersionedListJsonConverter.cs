using System;
using System.Collections.Generic;
using Newtonsoft.Json;

namespace DSharpPlus.Net.Serialization
{
    /// <summary>
    /// A list that came as a "versioned structure" (VERSIONED_READ_STATES / VERSIONED_USER_GUILD_SETTINGS):
    /// { "version": N, "partial": bool, "entries": [...] }. Partial: only the entries changed since the version the
    /// client sent; the rest comes from the client's cache.
    /// </summary>
    internal sealed class VersionedList<T> : List<T>
    {
        public long? Version { get; set; }
        public bool Partial { get; set; }
    }

    /// <summary>Reads READY's read_state / user_guild_settings both as a plain array and as a versioned structure.</summary>
    internal sealed class VersionedListJsonConverter<T> : JsonConverter
    {
        public override bool CanWrite => false;

        public override bool CanConvert(Type objectType) => true;

        public override void WriteJson(JsonWriter writer, object value, JsonSerializer serializer)
            => throw new NotSupportedException();

        public override object ReadJson(JsonReader reader, Type objectType, object existingValue, JsonSerializer serializer)
        {
            var list = new VersionedList<T>();
            if (reader.TokenType == JsonToken.Null)
                return null;

            if (reader.TokenType == JsonToken.StartArray)
            {
                ReadEntries(reader, serializer, list);
                return list;
            }

            if (reader.TokenType != JsonToken.StartObject)
            {
                reader.Skip();
                return list;
            }

            while (reader.Read() && reader.TokenType == JsonToken.PropertyName)
            {
                var name = (string)reader.Value;
                reader.Read();
                switch (name)
                {
                    case "version" when reader.TokenType == JsonToken.Integer:
                        list.Version = Convert.ToInt64(reader.Value, System.Globalization.CultureInfo.InvariantCulture);
                        break;
                    case "partial" when reader.TokenType == JsonToken.Boolean:
                        list.Partial = (bool)reader.Value;
                        break;
                    case "entries" when reader.TokenType == JsonToken.StartArray:
                        ReadEntries(reader, serializer, list);
                        break;
                    default:
                        reader.Skip();
                        break;
                }
            }
            return list;
        }

        private static void ReadEntries(JsonReader reader, JsonSerializer serializer, List<T> list)
        {
            while (reader.Read() && reader.TokenType != JsonToken.EndArray)
            {
                var item = serializer.Deserialize<T>(reader);
                if (item != null)
                    list.Add(item);
            }
        }
    }
}
