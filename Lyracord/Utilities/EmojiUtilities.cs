using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using DSharpPlus;
using DSharpPlus.Entities;
using NeoSmart.Unicode;
using Unicord.Universal.Misc;
using Unicord.Universal.Models.Channels;
using Unicord.Universal.Services;

namespace Unicord.Universal.Utilities
{
    internal class EmojiUtilities
    {
        private static readonly object _unicodeLock = new object();
        private static volatile IReadOnlyList<EmojiGroup> _cachedUnicodeGroups;

        private static IReadOnlyList<EmojiGroup> GetDefaultUnicodeGroups()
        {
            var cached = _cachedUnicodeGroups;
            if (cached != null)
                return cached;

            lock (_unicodeLock)
            {
                if (_cachedUnicodeGroups == null)
                {
                    _cachedUnicodeGroups = Emoji.All
                        .GroupBy(e => e.Group)
                        .Where(g => g.Any())
                        .Select(g => new EmojiGroup(g.Key, g))
                        .ToList();
                }

                return _cachedUnicodeGroups;
            }
        }

        /// <summary>Pre-initializes static Unicode emoji tables off the UI thread so the first message/picker does not stutter.</summary>
        public static void Warmup()
        {
            _ = DiscordEmoji.UnicodeEmojis.Count;
            _ = Emoji.IsEmoji("😀");
            _ = GetDefaultUnicodeGroups();
        }

        public static IList<EmojiGroup> GetEmoji(ChannelViewModel channel, string searchTerm = null)
        {
            var hasSearchTerm = !string.IsNullOrWhiteSpace(searchTerm);
            var emoteList = GetAllowedEmotes(channel, searchTerm)
                .ToList();

            if (!hasSearchTerm)
            {
                emoteList.AddRange(GetDefaultUnicodeGroups());
                return emoteList;
            }

            var culture = CultureInfo.InvariantCulture.CompareInfo;
            bool FilterEmoji(SingleEmoji e)
                => culture.IndexOf(e.Name, searchTerm, CompareOptions.IgnoreCase) >= 0;

            emoteList.AddRange(Emoji.All.Where(FilterEmoji)
                .GroupBy(e => e.Group)
                .Where(g => g.Any())
                .Select(g => new EmojiGroup(g.Key, g)));

            return emoteList;
        }

        public static IEnumerable<EmojiGroup> GetAllowedEmotes(ChannelViewModel channel, string searchTerm = null)
        {
            if (channel?.Channel == null)
                return [];

            var hasNitro = DiscordManager.Discord.CurrentUser.HasNitro();
            var culture = CultureInfo.InvariantCulture.CompareInfo;
            var hasSearchTerm = !string.IsNullOrWhiteSpace(searchTerm);

            bool FilterEmoji(DiscordEmoji e)
                => (hasNitro || !e.IsAnimated) &&
                e.IsAvailable
                && (!hasSearchTerm || culture.IndexOf(e.Name, searchTerm, CompareOptions.IgnoreCase) >= 0);

            if (hasNitro && (channel.Channel.IsPrivate || channel.Channel.CurrentPermissions.HasPermission(Permissions.UseExternalEmojis)))
            {
                // all availiable emoji 
                var guildOrder = GetOrderedGuildsList();
                var guildRank = new Dictionary<ulong, int>(guildOrder.Count);
                for (int i = 0; i < guildOrder.Count; i++)
                    guildRank[guildOrder[i]] = i;

                return DiscordManager.Discord.Guilds.Values
                    .OrderBy(g => guildRank.TryGetValue(g.Id, out var rank) ? rank : int.MaxValue)
                    .Select(g => new EmojiGroup(g, g.Emojis.Values.Where(FilterEmoji)))
                    .Where(g => g.Any());
            }
            else
            {
                // just this server's emoji
                if (channel.Guild == null)
                    return [];
                var group = new EmojiGroup(channel.Guild.Guild, channel.Guild.Guild.Emojis.Values.Where(FilterEmoji));

                return group.Count > 0 ? [group] : [];
            }
        }

        public static List<ulong> GetOrderedGuildsList()
        {
            var guilds = DiscordManager.Discord.Guilds;
            var folders = DiscordManager.Discord.UserSettings?.GuildFolders;
            var ids = new List<ulong>();
            foreach (var folder in (folders ?? []))
            {
                if (folder.Id == null || folder.Id == 0)
                {
                    foreach (var id in folder.GuildIds)
                    {
                        if (guilds.TryGetValue(id, out var server))
                        {
                            ids.Add(id);
                        }
                    }

                    continue;
                }
            }

            foreach (var guild in DiscordManager.Discord.Guilds.Values)
            {
                if (!ids.Contains(guild.Id))
                    ids.Add(guild.Id);
            }

            return ids;
        }
    }
}
