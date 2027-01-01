using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DSharpPlus.Entities;
using Newtonsoft.Json;

namespace Unicord.Universal.Services
{
    // Intentionally keep only a short text snapshot and the IDs needed for navigation.
    // In particular, do not serialize Discord objects, embeds, attachments or their URLs.
    public sealed class MessageBookmark
    {
        public ulong MessageId { get; set; }
        public ulong ChannelId { get; set; }
        public string Channel { get; set; }
        public string Author { get; set; }
        public string Excerpt { get; set; }
        public string Folder { get; set; } = "";

        [JsonIgnore] public string Location => string.IsNullOrEmpty(Folder) ? Channel : Folder + "  ·  " + Channel;
        [JsonIgnore] public string Preview => string.IsNullOrEmpty(Excerpt) ? Loc.T("Mentions_Attachment") : Excerpt;
        [JsonIgnore] public string MoreLabel => Loc.T("Bookmarks_More");

        internal MessageBookmark InFolder(string name)
        {
            var copy = (MessageBookmark)MemberwiseClone();
            copy.Folder = name ?? "";
            return copy;
        }

        internal bool Matches(string query)
            => string.IsNullOrEmpty(query) || Author.IndexOf(query, StringComparison.CurrentCultureIgnoreCase) >= 0
                || Location.IndexOf(query, StringComparison.CurrentCultureIgnoreCase) >= 0
                || Preview.IndexOf(query, StringComparison.CurrentCultureIgnoreCase) >= 0;
    }

    internal static class MessageBookmarks
    {
        internal sealed class Library
        {
            [JsonIgnore] public ulong AccountId { get; set; }
            public List<string> Folders { get; set; } = new List<string>();
            public List<MessageBookmark> Items { get; set; } = new List<MessageBookmark>();

            public bool HasFolder(string name)
                => Folders.Contains(name, StringComparer.OrdinalIgnoreCase);
        }

        private static readonly object Sync = new object();
        private static Library _current;
        private static int _generation;

        private static string FileOf(ulong id) => $"bookmarks_{id}.json";

        private static Library Load(ulong account)
        {
            if (account == 0)
                throw new InvalidOperationException();
            if (_current?.AccountId == account)
                return _current;

            var raw = JsonFileStore.Read(FileOf(account));
            var library = raw == null ? new Library() : JsonConvert.DeserializeObject<Library>(raw);
            if (library?.Items == null || library.Folders == null ||
                library.Items.Any(b => b == null || b.MessageId == 0 || b.ChannelId == 0 ||
                    b.Author == null || b.Channel == null || b.Folder == null))
                throw new InvalidDataException();

            library.AccountId = account;
            return _current = library;
        }

        internal static Library Snapshot()
        {
            lock (Sync)
                return Load(DiscordManager.Discord?.CurrentUser?.Id ?? 0);
        }

        public static bool Contains(ulong messageId)
        {
            try { return Snapshot().Items.Any(b => b.MessageId == messageId); }
            catch (Exception) { return false; } // do not prevent the message menu from opening
        }

        // Copy on write: current UI snapshots stay stable, including on an unsuccessful save.
        // Capture the session before scheduling work and never redirect a write to a new account.
        private static Task ChangeAsync(ulong account, Action<Library> change)
        {
            var client = DiscordManager.Discord;
            var generation = System.Threading.Volatile.Read(ref _generation);
            return Task.Run(() =>
            {
                lock (Sync)
                {
                    if (account == 0 || account != client?.CurrentUser?.Id || generation != _generation ||
                        !ReferenceEquals(client, DiscordManager.Discord))
                        throw new InvalidOperationException();
                    var old = Load(account);
                    var next = new Library
                    {
                        AccountId = account,
                        Folders = new List<string>(old.Folders),
                        Items = new List<MessageBookmark>(old.Items)
                    };
                    change(next);
                    var json = JsonConvert.SerializeObject(next);
                    if (!ReferenceEquals(client, DiscordManager.Discord) || client.CurrentUser?.Id != account ||
                        !JsonFileStore.Write(FileOf(account), json))
                        throw new IOException();
                    _current = next;
                }
            });
        }

        private static string ShortText(string value, int limit)
        {
            var text = (value ?? "").Trim().Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
            if (text.Length <= limit)
                return text;
            int end = char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit;
            return text.Substring(0, end) + "…";
        }

        private static string ChannelLabel(DiscordChannel channel)
        {
            if (channel is DiscordDmChannel dm)
            {
                if (!string.IsNullOrWhiteSpace(dm.Name))
                    return dm.Name;
                return "@" + string.Join(", ", (dm.Recipients ?? Array.Empty<DiscordUser>()).Select(u => u?.DisplayName ?? "?"));
            }
            var server = channel?.Guild?.Name;
            return "#" + (channel?.Name ?? "…") + (string.IsNullOrEmpty(server) ? "" : " · " + server);
        }

        public static Task ToggleAsync(DiscordMessage message)
        {
            var client = DiscordManager.Discord;
            var account = client?.CurrentUser?.Id ?? 0;
            if (account == 0 || message == null || message.Id == 0 || message.ChannelId == 0 ||
                !ReferenceEquals(message.Discord, client))
                throw new InvalidOperationException();

            var item = new MessageBookmark
            {
                MessageId = message.Id,
                ChannelId = message.ChannelId,
                Channel = ShortText(ChannelLabel(message.Channel), 120),
                Author = ShortText(message.Author?.DisplayName ?? message.Author?.Username ?? "?", 80),
                Excerpt = ShortText(string.IsNullOrWhiteSpace(message.Content)
                    ? message.ForwardedMessage?.Content : message.Content, 180)
            };
            return ChangeAsync(account, data =>
            {
                if (data.Items.RemoveAll(b => b.MessageId == item.MessageId) == 0)
                    data.Items.Insert(0, item);
            });
        }

        public static Task RemoveAsync(ulong account, ulong id)
            => ChangeAsync(account, data => data.Items.RemoveAll(b => b.MessageId == id));

        private static void Move(Library data, ulong id, string folder)
        {
            var index = data.Items.FindIndex(b => b.MessageId == id);
            if (index < 0 || (folder != "" && !data.Folders.Contains(folder)))
                throw new InvalidOperationException();
            data.Items[index] = data.Items[index].InFolder(folder);
        }

        public static Task MoveAsync(ulong account, ulong id, string folder)
            => ChangeAsync(account, data => Move(data, id, folder));

        // A null old name creates a folder. A null new name removes the folder, keeping its bookmarks.
        public static Task EditFolderAsync(ulong account, string oldName, string newName, ulong moveId = 0)
            => ChangeAsync(account, data =>
            {
                if (oldName != null && !data.Folders.Remove(oldName))
                    throw new InvalidOperationException();
                if (newName != null)
                {
                    if (string.IsNullOrWhiteSpace(newName) || data.HasFolder(newName))
                        throw new ArgumentException();
                    data.Folders.Add(newName);
                    data.Folders.Sort(StringComparer.CurrentCultureIgnoreCase);
                }
                if (oldName != null)
                {
                    for (int i = 0; i < data.Items.Count; i++)
                        if (data.Items[i].Folder == oldName)
                            data.Items[i] = data.Items[i].InFolder(newName);
                }
                if (moveId != 0)
                    Move(data, moveId, newName);
            });

        public static void DeleteForAccount(ulong accountId)
        {
            if (accountId == 0)
                return;
            lock (Sync)
            {
                _generation++;
                if (_current?.AccountId == accountId)
                    _current = null;
                JsonFileStore.Delete(FileOf(accountId));
            }
        }
    }
}
