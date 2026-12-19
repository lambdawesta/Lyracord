using System;
using System.Collections.Generic;
using Newtonsoft.Json;

namespace DSharpPlus.Entities
{
    /// <summary>A poll in a message ("poll").</summary>
    public sealed class DiscordPoll
    {
        [JsonProperty("question", NullValueHandling = NullValueHandling.Ignore)]
        public DiscordPollMedia Question { get; internal set; }

        [JsonProperty("answers", NullValueHandling = NullValueHandling.Ignore)]
        public List<DiscordPollAnswer> Answers { get; internal set; } = new List<DiscordPollAnswer>();

        [JsonProperty("expiry", NullValueHandling = NullValueHandling.Ignore)]
        public DateTimeOffset? Expiry { get; internal set; }

        [JsonProperty("allow_multiselect", NullValueHandling = NullValueHandling.Ignore)]
        public bool AllowMultiselect { get; internal set; }

        /// <summary>Vote counts; may be missing on old cached messages, then everything counts as 0.</summary>
        [JsonProperty("results", NullValueHandling = NullValueHandling.Ignore)]
        public DiscordPollResults Results { get; internal set; }
    }

    public sealed class DiscordPollMedia
    {
        [JsonProperty("text", NullValueHandling = NullValueHandling.Ignore)]
        public string Text { get; internal set; }

        [JsonProperty("emoji", NullValueHandling = NullValueHandling.Ignore)]
        public DiscordComponentEmoji Emoji { get; internal set; }
    }

    public sealed class DiscordPollAnswer
    {
        [JsonProperty("answer_id", NullValueHandling = NullValueHandling.Ignore)]
        public int AnswerId { get; internal set; }

        [JsonProperty("poll_media", NullValueHandling = NullValueHandling.Ignore)]
        public DiscordPollMedia Media { get; internal set; }
    }

    public sealed class DiscordPollResults
    {
        [JsonProperty("is_finalized", NullValueHandling = NullValueHandling.Ignore)]
        public bool IsFinalized { get; internal set; }

        [JsonProperty("answer_counts", NullValueHandling = NullValueHandling.Ignore)]
        public List<DiscordPollAnswerCount> AnswerCounts { get; internal set; } = new List<DiscordPollAnswerCount>();
    }

    public sealed class DiscordPollAnswerCount
    {
        [JsonProperty("id", NullValueHandling = NullValueHandling.Ignore)]
        public int Id { get; internal set; }

        [JsonProperty("count", NullValueHandling = NullValueHandling.Ignore)]
        public int Count { get; internal set; }

        [JsonProperty("me_voted", NullValueHandling = NullValueHandling.Ignore)]
        public bool MeVoted { get; internal set; }
    }
}
