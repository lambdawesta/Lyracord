using System;
using System.Collections.Generic;
using System.Globalization;
using DSharpPlus;
using DSharpPlus.Entities;
using Unicord.Universal.Extensions;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace Unicord.Universal.Shared
{
    internal class BadgeManager
    {
        private BadgeUpdater _badgeUpdateManager;
        private DiscordClient _discord;

        public BadgeManager(DiscordClient client)
        {
            _discord = client;
            _badgeUpdateManager = BadgeUpdateManager.CreateBadgeUpdaterForApplication("App");
        }

        /// <summary>
        /// Recounts unread state and mentions for the app badge. Looking every read state's channel up through
        /// TryGetCachedChannel walked all guilds each time (871 read states x 43 guilds, with wrapper allocations) and
        /// mutes were found by a linear search per channel: ~0.4 s on a Lumia 950 for every MESSAGE_ACK. Now the
        /// channels and mutes are indexed once per pass, and states without mentions are skipped once something is
        /// already unread.
        /// </summary>
        public void Update()
        {
            try
            {
                var mentions = 0;
                var unread = false;

                Dictionary<ulong, DiscordChannel> channels = null;
                var guildMuted = new Dictionary<ulong, bool>();
                var channelMuted = new Dictionary<ulong, Dictionary<ulong, bool>>();
                var now = DateTimeOffset.Now;

                foreach (var (key, value) in _discord.ReadStates)
                {
                    // once the badge is "unread", only mentions can still change it
                    if (unread && value.MentionCount == 0)
                        continue;

                    channels ??= IndexChannels();
                    if (!channels.TryGetValue(key, out var channel))
                        continue;

                    var guildId = channel.GuildId ?? 0;
                    if (guildId != 0 && IsGuildMuted(guildId, guildMuted, now))
                        continue;
                    if (IsChannelMuted(guildId, channel.Id, channelMuted, now))
                        continue;

                    unread |= channel.IsUnread();
                    mentions += value.MentionCount;
                }

                if (!unread)
                {
                    _badgeUpdateManager.Clear();
                    return;
                }

                var badgeXml = BadgeUpdateManager.GetTemplateContent(
                    mentions == 0 ? BadgeTemplateType.BadgeGlyph : BadgeTemplateType.BadgeNumber);
                var badgeElement = badgeXml.SelectSingleNode("/badge") as XmlElement;

                if (mentions != 0)
                {
                    badgeElement.SetAttribute("value", mentions.ToString(CultureInfo.InvariantCulture));
                }
                else
                {
                    badgeElement.SetAttribute("value", "available");
                }

                _badgeUpdateManager.Update(new BadgeNotification(badgeXml));
            }
            catch (Exception)
            {
                // TODO: log
            }
        }

        private Dictionary<ulong, DiscordChannel> IndexChannels()
        {
            var index = new Dictionary<ulong, DiscordChannel>();
            foreach (var guild in _discord.Guilds.Values)
            {
                foreach (var channel in guild.Channels.Values)
                    index[channel.Id] = channel;
                foreach (var thread in guild.Threads.Values)
                    index[thread.Id] = thread;
            }
            foreach (var dm in _discord.PrivateChannels.Values)
                index[dm.Id] = dm;
            return index;
        }

        private static bool IsMutedNow(bool muted, DiscordMuteConfig config, DateTimeOffset now)
        {
            // same rule as MutedExtensions: a mute with an end time lasts until then
            if (muted && config != null && config.EndTime.HasValue)
                return config.EndTime.Value > now;
            return muted;
        }

        private bool IsGuildMuted(ulong guildId, Dictionary<ulong, bool> cache, DateTimeOffset now)
        {
            if (cache.TryGetValue(guildId, out var muted))
                return muted;
            muted = _discord.UserGuildSettings.TryGetValue(guildId, out var settings) && settings != null
                && IsMutedNow(settings.Muted, settings.MuteConfig, now);
            cache[guildId] = muted;
            return muted;
        }

        private bool IsChannelMuted(ulong guildId, ulong channelId, Dictionary<ulong, Dictionary<ulong, bool>> cache, DateTimeOffset now)
        {
            if (!cache.TryGetValue(guildId, out var overrides))
            {
                overrides = new Dictionary<ulong, bool>();
                if (_discord.UserGuildSettings.TryGetValue(guildId, out var settings) && settings?.ChannelOverrides != null)
                {
                    foreach (var o in settings.ChannelOverrides)
                    {
                        if (o == null)
                            continue;
                        overrides[o.ChannelId] = IsMutedNow(o.Muted, o.MuteConfig, now);
                    }
                }
                cache[guildId] = overrides;
            }
            return overrides.TryGetValue(channelId, out var muted) && muted;
        }
    }
}
