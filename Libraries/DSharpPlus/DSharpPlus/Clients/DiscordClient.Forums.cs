using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using DSharpPlus.Entities;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace DSharpPlus
{
    public sealed partial class DiscordClient
    {
        /// <summary>
        /// Forum and media channels (types 15 and 16) must be <see cref="DiscordForumChannel"/> objects for the forum
        /// page. They are made by the [JsonConverter] on <see cref="DiscordChannel"/>; when a cached one turns out to be a
        /// plain channel anyway (seen on the phone under .NET Native), this builds the forum object explicitly from the
        /// channel as Discord returns it, puts it in the guild cache in place of the plain one and returns it.
        /// Returns the channel itself when it already is a forum, null when it is not a forum or media channel.
        /// </summary>
        public async Task<DiscordForumChannel> EnsureForumChannelAsync(DiscordChannel channel)
        {
            if (channel is DiscordForumChannel ready)
                return ready;
            if (channel == null || (int)channel.Type is not (15 or 16))
                return null;

            DiscordForumChannel forum;
            try
            {
                var json = await this.ApiClient.GetChannelJsonAsync(channel.Id).ConfigureAwait(false);
                forum = new DiscordForumChannel();
                using (var reader = JObject.Parse(json).CreateReader())
                    new JsonSerializer().Populate(reader, forum);
            }
            catch (Exception ex)
            {
                // no network or no access: a forum without tags is still better than a broken page
                Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(this.Logger, ex, "forum channel {Id} rebuilt from cache", channel.Id);
                forum = new DiscordForumChannel
                {
                    Id = channel.Id,
                    GuildId = channel.GuildId,
                    ParentId = channel.ParentId,
                    Name = channel.Name,
                    Position = channel.Position,
                    IsNSFW = channel.IsNSFW,
                    PerUserRateLimit = channel.PerUserRateLimit,
                    LastMessageId = channel.LastMessageId,
                    _permissionOverwrites = new List<DiscordOverwrite>(channel._permissionOverwrites ?? new List<DiscordOverwrite>()),
                };
                forum.Topic = channel.Topic;
            }

            forum.Discord = this;
            forum.GuildId ??= channel.GuildId;
            forum._permissionOverwrites ??= new List<DiscordOverwrite>();
            foreach (var overwrite in forum._permissionOverwrites)
            {
                overwrite.Discord = this;
                overwrite._channel_id = forum.Id;
            }
            forum.UserPermissions ??= channel.UserPermissions;

            var guild = this.InternalGetCachedGuild(forum.GuildId);
            if (guild?._channels != null)
                guild._channels[forum.Id] = forum;
            return forum;
        }
    }
}
