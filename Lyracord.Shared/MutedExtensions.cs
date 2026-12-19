using System;
using System.Linq;
using DSharpPlus;
using DSharpPlus.Entities;
using DSharpPlus.Enums;

namespace Unicord.Universal.Extensions
{
    internal static class MutedExtensions
    {
        private static bool IsOverrideMuted(DiscordUserChannelSettings channelOverride)
        {
            if (channelOverride == null)
                return false;

            if (channelOverride.MuteConfig != null)
            {
                var endTime = channelOverride.MuteConfig.EndTime;
                if (endTime.HasValue && channelOverride.Muted)
                    return endTime.Value > DateTimeOffset.Now;
            }

            return channelOverride.Muted;
        }

        public static bool IsMuted(this DiscordChannel channel)
        {
            if (!(channel.Discord is DiscordClient client))
                return false;

            if (!client.UserGuildSettings.TryGetValue(channel.GuildId ?? 0, out var settings) || settings == null)
                return false;

            var channelOverride = settings.ChannelOverrides?.FirstOrDefault(o => o?.ChannelId == channel.Id);
            return IsOverrideMuted(channelOverride);
        }

        public static bool IsCategoryMuted(this DiscordChannel channel)
        {
            if (!(channel.Discord is DiscordClient client) || !channel.ParentId.HasValue || !channel.GuildId.HasValue)
                return false;

            if (!client.UserGuildSettings.TryGetValue(channel.GuildId.Value, out var settings) || settings == null)
                return false;

            var categoryOverride = settings.ChannelOverrides?.FirstOrDefault(o => o?.ChannelId == channel.ParentId.Value);
            return IsOverrideMuted(categoryOverride);
        }

        public static DiscordMessageNotifications GetEffectiveNotificationLevel(this DiscordChannel channel)
        {
            if (!(channel?.Discord is DiscordClient client))
                return DiscordMessageNotifications.OnlyAtMentions;

            if (!client.UserGuildSettings.TryGetValue(channel.GuildId ?? 0, out var settings) || settings == null)
                return channel.Guild.GetDefaultNotificationLevel();

            var channelOverride = settings.ChannelOverrides?.FirstOrDefault(o => o?.ChannelId == channel.Id);
            if (channelOverride != null && channelOverride.MessageNotifications != DiscordMessageNotifications.UseGuildDefault)
                return channelOverride.MessageNotifications;

            if (channel.ParentId.HasValue)
            {
                var categoryOverride = settings.ChannelOverrides?.FirstOrDefault(o => o?.ChannelId == channel.ParentId.Value);
                if (categoryOverride != null && categoryOverride.MessageNotifications != DiscordMessageNotifications.UseGuildDefault)
                    return categoryOverride.MessageNotifications;
            }

            if (settings.MessageNotifications != DiscordMessageNotifications.UseGuildDefault)
                return settings.MessageNotifications;

            return channel.Guild.GetDefaultNotificationLevel();
        }

        /// <summary>
        /// What "use the server's default" means for a server: the level its admins picked
        /// (all messages or only mentions). Unknown server: only mentions.
        /// </summary>
        public static DiscordMessageNotifications GetDefaultNotificationLevel(this DiscordGuild guild)
        {
            if (guild == null)
                return DiscordMessageNotifications.OnlyAtMentions;
            return guild.DefaultMessageNotifications == DefaultMessageNotifications.AllMessages
                ? DiscordMessageNotifications.All
                : DiscordMessageNotifications.OnlyAtMentions;
        }

        public static bool IsMuted(this DiscordGuild guild)
        {
            if (!(guild.Discord is DiscordClient client))
                return false;

            if (!client.UserGuildSettings.TryGetValue(guild.Id, out var settings) || settings == null)
                return false;

            if (settings.MuteConfig != null)
            {
                var endTime = settings.MuteConfig.EndTime;
                if (endTime.HasValue && settings.Muted)
                    return endTime.Value > DateTimeOffset.Now;
            }

            return settings.Muted;
        }

        public static bool IsUnread(this DiscordChannel channel)
        {
            if (!(channel.Discord is DiscordClient discord))
                return false;

            var readState = channel.ReadState;

            // this shit should never happen but apparently it does sometimes, don't question it
            if (readState == null || readState.Id == 0)
                return false;

            if (discord == null)
                return false;

            if (channel.Type == ChannelType.Voice || channel.Type == ChannelType.Category)
                return false;

            if (channel.Type == ChannelType.Private || channel.Type == ChannelType.Group)
            {
                return readState.MentionCount > 0;
            }

            return (readState.MentionCount > 0 || (channel.LastMessageId != 0 && channel.LastMessageId > readState.LastMessageId));
        }
    }
}
