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

using System.Collections.Generic;
using DSharpPlus.Entities;
using Newtonsoft.Json.Linq;

namespace DSharpPlus.EventArgs
{
    /// <summary>
    /// Represents arguments for <see cref="DiscordClient.MessageUpdated"/> event.
    /// </summary>
    public class MessageUpdateEventArgs : DiscordEventArgs
    {
        /// <summary>
        /// Gets the message that was updated.
        /// </summary>
        public DiscordMessage Message { get; internal set; }

        /// <summary>
        /// Gets the message before it got updated. This property will be null if the message was not cached.
        /// </summary>
        public DiscordMessage MessageBefore { get; internal set; }

        /// <summary>
        /// Gets the channel this message belongs to.
        /// </summary>
        public DiscordChannel Channel
            => this.Message.Channel;

        /// <summary>
        /// Gets the guild this message belongs to.
        /// </summary>
        public DiscordGuild Guild
            => this.Channel.Guild;

        /// <summary>
        /// Gets the author of the message.
        /// </summary>
        public DiscordUser Author
            => this.Message.Author;

        /// <summary>
        /// Gets the collection of mentioned users.
        /// </summary>
        public IReadOnlyList<DiscordUser> MentionedUsers { get; internal set; }

        /// <summary>
        /// Gets the collection of mentioned roles.
        /// </summary>
        /// <remarks>
        /// Only shows the mentioned roles from <see cref="DiscordClient.MessageCreated" />. EDITS ARE NOT INCLUDED.
        /// </remarks>
        public IReadOnlyList<DiscordRole> MentionedRoles { get; internal set; }

        /// <summary>
        /// Gets the collection of mentioned channels.
        /// </summary>
        public IReadOnlyList<DiscordChannel> MentionedChannels { get; internal set; }

        // MESSAGE_UPDATE is a patch. An omitted field and an explicit [] or false
        // deserialize to the same value, so capture presence before dropping the JSON.
        public bool HasAttachments { get; }
        public bool HasPinned { get; }
        public bool HasEmbeds { get; }
        public bool HasContent { get; }
        public bool HasEditedTimestamp { get; }
        public bool HasComponents { get; }
        public bool HasPoll { get; }
        private readonly bool _hasTts, _hasMentionEveryone, _hasMentions, _hasMentionRoles;

        internal MessageUpdateEventArgs(JObject data)
        {
            HasAttachments = data["attachments"] is JArray;
            HasPinned = data["pinned"]?.Type == JTokenType.Boolean;
            HasEmbeds = data["embeds"] is JArray;
            HasContent = data["content"]?.Type == JTokenType.String;
            HasEditedTimestamp = data["edited_timestamp"] != null;
            HasComponents = data["components"] is JArray;
            HasPoll = data["poll"] != null;
            _hasTts = data["tts"]?.Type == JTokenType.Boolean;
            _hasMentionEveryone = data["mention_everyone"]?.Type == JTokenType.Boolean;
            _hasMentions = data["mentions"] is JArray;
            _hasMentionRoles = data["mention_roles"] is JArray;
        }

        /// <summary>Apply the supplied fields to a matching message retained outside the gateway cache.</summary>
        public void ApplyTo(DiscordMessage target)
        {
            if (target == null || ReferenceEquals(target, Message) || target.Id != Message.Id || target.ChannelId != Message.ChannelId)
                return;

            if (HasEditedTimestamp) target.EditedTimestamp = Message.EditedTimestamp;
            if (HasContent)
            {
                target.Content = Message.Content;
                target._mentionedChannels?.Clear();
            }
            if (HasEmbeds) target._embeds = new List<DiscordEmbed>(Message.Embeds);
            if (HasAttachments) target._attachments = new List<DiscordAttachment>(Message.Attachments);
            if (HasPinned) target.Pinned = Message.Pinned;
            if (_hasTts) target.IsTTS = Message.IsTTS;
            if (HasComponents) target.Components = Message.Components;
            if (HasPoll) target.Poll = Message.Poll;
            if (_hasMentionEveryone) target.MentionEveryone = Message.MentionEveryone;
            if (_hasMentions) target._mentionedUsers = new List<DiscordUser>(Message.MentionedUsers);
            if (_hasMentionRoles)
            {
                target._mentionedRoleIds = new List<ulong>(Message.MentionedRoleIds);
                target._mentionedRoles?.Clear();
            }
            if (_hasMentions || _hasMentionRoles || HasContent || target._mentionedUsers == null)
                target.PopulateMentions();
        }
    }
}
