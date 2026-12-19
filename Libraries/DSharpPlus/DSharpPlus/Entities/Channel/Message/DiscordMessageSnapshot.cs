using System;
using System.Collections.Generic;
using Newtonsoft.Json;

namespace DSharpPlus.Entities
{
    /// <summary>A forwarded message keeps a copy of the original ("message_snapshots").</summary>
    public sealed class DiscordMessageSnapshot
    {
        [JsonProperty("message", NullValueHandling = NullValueHandling.Ignore)]
        public DiscordMessageSnapshotContent Message { get; internal set; }
    }

    /// <summary>What a forward copies from the original message: text, embeds, attachments, time.</summary>
    public sealed class DiscordMessageSnapshotContent
    {
        [JsonProperty("content", NullValueHandling = NullValueHandling.Ignore)]
        public string Content { get; internal set; }

        [JsonProperty("embeds", NullValueHandling = NullValueHandling.Ignore)]
        public List<DiscordEmbed> Embeds { get; internal set; } = new List<DiscordEmbed>();

        [JsonProperty("attachments", NullValueHandling = NullValueHandling.Ignore)]
        public List<DiscordAttachment> Attachments { get; internal set; } = new List<DiscordAttachment>();

        [JsonProperty("timestamp", NullValueHandling = NullValueHandling.Ignore)]
        public DateTimeOffset? Timestamp { get; internal set; }

        [JsonProperty("flags", NullValueHandling = NullValueHandling.Ignore)]
        public int? Flags { get; internal set; }
    }
}
