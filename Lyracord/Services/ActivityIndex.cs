using System;
using System.Collections.Generic;
using System.Linq;
using DSharpPlus;
using DSharpPlus.Entities;
using Unicord.Universal.Extensions;
using Unicord.Universal.Models;
using Windows.UI.Xaml;

namespace Unicord.Universal.Services
{
    // Immutable to the page after publication. No reference to a client, message history or profile.
    public sealed class ActivityChat
    {
        internal ulong Account;
        internal ulong ChannelId;
        internal ulong LastId;
        internal int Mentions;
        internal bool Unread;
        internal bool Muted;
        internal bool Pinned;
        internal ChannelDrafts.Entry Draft;

        public string Name { get; internal set; }
        public string Context { get; internal set; }
        public string Preview => Draft?.Text ?? "";
        public string Count => Mentions > 0 ? Mentions.ToString() : "";
        public Visibility PreviewVisibility => Draft != null ? Visibility.Visible : Visibility.Collapsed;
        public Visibility BadgeVisibility => Mentions > 0 ? Visibility.Visible : Visibility.Collapsed;
        public Visibility MarkerVisibility => Unread && (!Muted || Mentions > 0) ? Visibility.Visible : Visibility.Collapsed;
        public Visibility TileVisibility => Pinned ? Visibility.Visible : Visibility.Collapsed;
        public string MenuLabel => Loc.T("Activity_Actions");

        internal ActivityChat WithDraft(ChannelDrafts.Entry entry)
        {
            var copy = (ActivityChat)MemberwiseClone();
            copy.Draft = entry;
            return copy;
        }
    }

    internal sealed class ActivityIndex
    {
        internal int UnreadCount { get; private set; }
        internal List<ActivityChat> Unread { get; } = new List<ActivityChat>();
        internal List<ActivityChat> Favorites { get; } = new List<ActivityChat>();
        internal List<ActivityChat> Drafts { get; } = new List<ActivityChat>();
        internal List<ActivityChat> Tiles { get; } = new List<ActivityChat>();

        private static IEnumerable<DiscordChannel> Channels(DiscordClient client)
        {
            foreach (var dm in client.PrivateChannels.Values)
                yield return dm;
            foreach (var guild in client.Guilds.Values)
            {
                foreach (var channel in guild.Channels.Values)
                    yield return channel;
                foreach (var thread in guild.Threads.Values)
                    yield return thread;
            }
        }

        internal static bool CanOpen(DiscordChannel channel)
        {
            if (channel == null || (!channel.IsText() && !channel.IsVoice() &&
                (int)channel.Type != 15 && (int)channel.Type != 16))
                return false;
            try { return channel.IsAccessible(); }
            catch (Exception) { return false; }
        }

        private static bool Muted(DiscordChannel channel)
            => channel.IsMuted() || channel.Guild?.IsMuted() == true || channel.IsCategoryMuted() ||
               (channel is DiscordThreadChannel && channel.Parent?.IsCategoryMuted() == true);

        private static bool ExplicitMention(DiscordMessage message, ulong account)
            => message.Author?.Id != account &&
                (message.MentionEveryone || message.MentionedUsers?.Any(u => u?.Id == account) == true);

        internal enum DirectEvent { Received, Deleted, Read }

        // Record confirmed pings at gateway delivery, including while another chat
        // is on screen. An ordinary DM, a replay or an old account cannot add one.
        internal static void ObserveDirect(DiscordClient client, DiscordMessage message, DirectEvent change)
        {
            try
            {
                if (message == null || message.Id == 0 || !ReferenceEquals(client, DiscordManager.Discord) ||
                    !client.PrivateChannels.TryGetValue(message.ChannelId, out var dm))
                    return;
                var account = client.CurrentUser?.Id ?? 0;
                if (change == DirectEvent.Received && (!ExplicitMention(message, account) || !Muted(dm)))
                    return;
                client.ReadStates.TryGetValue(dm.Id, out var state);
                var readThrough = state?.LastMessageId ?? 0;
                if (change == DirectEvent.Read)
                    readThrough = Math.Max(readThrough, message.Id);
                ChatLibrary.DirectMention(account, dm.Id, readThrough,
                    change == DirectEvent.Received ? message.Id : 0,
                    change == DirectEvent.Deleted ? message.Id : 0);
            }
            catch (Exception ex) { VoiceDiagnostics.Log("Активность: личное упоминание", ex); }
        }

        private static ActivityChat Describe(DiscordChannel channel, ulong account)
        {
            var result = new ActivityChat { Account = account, ChannelId = channel.Id, LastId = channel.LastMessageId ?? channel.Id };
            if (channel is DiscordDmChannel dm)
            {
                result.Name = !string.IsNullOrWhiteSpace(dm.Name) ? dm.Name :
                    string.Join(", ", dm.Recipients?.Where(r => r != null).Select(r => r.DisplayName ?? r.Username)
                        ?? Enumerable.Empty<string>());
                result.Context = Loc.T("Forward_Direct");
            }
            else
            {
                result.Name = (channel is DiscordThreadChannel ? "↳ " : "# ") + channel.Name;
                result.Context = channel.Guild?.Name ?? "";
            }
            if (string.IsNullOrWhiteSpace(result.Name))
                result.Name = Loc.T("Activity_Unknown");
            return result;
        }

        // Scan only cached channel metadata off the UI thread. The home tile needs neither a
        // full unread list nor any draft contents. Only check permissions for relevant channels.
        internal static ActivityIndex Build(DiscordClient client, ulong account, bool home)
        {
            var shelf = ChatLibrary.Snapshot(account);
            var drafts = home ? Array.Empty<ChannelDrafts.Entry>() : ChannelDrafts.Snapshot(account);
            var needed = new HashSet<ulong>(home ? shelf.Tiles : shelf.Favorites);
            foreach (var draft in drafts)
                needed.Add(draft.ChannelId);
            var known = new Dictionary<ulong, ActivityChat>();
            var seen = new HashSet<ulong>();
            var index = new ActivityIndex();
            foreach (var channel in Channels(client))
            {
                if (channel == null || channel.Id == 0)
                    continue;
                try
                {
                    bool requested = needed.Contains(channel.Id);
                    client.ReadStates.TryGetValue(channel.Id, out var state);
                    int mentions = state?.MentionCount ?? 0;
                    bool unread = mentions > 0 || (state != null && state.Id != 0 &&
                        (channel.LastMessageId ?? 0) > state.LastMessageId);
                    if (!requested && !unread)
                        continue;
                    bool muted = Muted(channel);
                    // Only confirmed, unread pings override a muted DM. A gateway
                    // marker survives restarts and the bounded message cache.
                    if (muted && mentions > 0 && channel is DiscordDmChannel)
                    {
                        mentions = client.GetCachedChannelMessages(channel.Id, int.MaxValue)
                            .Count(m => m.Id > state.LastMessageId && ExplicitMention(m, account));
                        if (mentions == 0)
                        {
                            var ping = ChatLibrary.DirectMention(account, channel.Id, state.LastMessageId);
                            if (ping != 0 && ping <= channel.LastMessageId)
                                mentions = 1;
                        }
                    }
                    bool include = unread && (!muted || mentions > 0);
                    if ((!requested && !include) || !CanOpen(channel) || !seen.Add(channel.Id))
                        continue;
                    if (include)
                        index.UnreadCount++;
                    if (home && !requested)
                        continue;
                    var item = Describe(channel, account);
                    item.Unread = unread;
                    item.Muted = muted;
                    item.Mentions = mentions;
                    item.Pinned = shelf.Tiles.Contains(channel.Id);
                    if (requested)
                        known.Add(channel.Id, item);
                    if (!home && include)
                        index.Unread.Add(item);
                }
                catch (Exception)
                {
                    // A channel can disappear while a gateway update replaces the guild cache.
                }
            }

            ActivityChat Find(ulong id)
            {
                if (known.TryGetValue(id, out var chat))
                    return chat;
                // Keep a way to unpin/remove entries when the channel is gone or not yet cached.
                return new ActivityChat { Account = account, ChannelId = id, Pinned = shelf.Tiles.Contains(id),
                    Name = Loc.T("Activity_Unknown"), Context = "#" + id };
            }

            if (home)
                index.Tiles.AddRange(shelf.Tiles.Select(Find));
            else
            {
                index.Unread.Sort((x, y) =>
                {
                    int cmp = (y.Mentions > 0).CompareTo(x.Mentions > 0);
                    return cmp != 0 ? cmp : y.LastId.CompareTo(x.LastId);
                });
                index.Favorites.AddRange(shelf.Favorites.Select(Find).OrderByDescending(c => c.Unread)
                    .ThenByDescending(c => c.LastId));
                foreach (var d in drafts)
                    index.Drafts.Add(Find(d.ChannelId).WithDraft(d));
            }
            return index;
        }
    }
}
