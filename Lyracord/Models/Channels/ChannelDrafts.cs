using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Unicord.Universal.Services;

namespace Unicord.Universal.Models
{
    // Keep the 2.1.7 channel -> text file format. Write the oldest field first so a reload
    // preserves edit order without relying on Dictionary slot reuse when a key is removed.
    internal static class ChannelDrafts
    {
        internal sealed class Entry
        {
            public ulong ChannelId { get; }
            public string Text { get; }
            internal long Order { get; }
            internal bool Backup { get; }

            internal Entry(ulong id, string text, long order, bool backup = false)
            {
                ChannelId = id;
                Text = text;
                Order = order;
                Backup = backup;
            }
        }

        private const int MaxEntries = 40;
        private const int MaxDraftLength = 4000;
        private static readonly object Gate = new object();
        private static readonly Dictionary<ulong, Entry> Drafts = new Dictionary<ulong, Entry>();
        // IDs only. Eviction from the 40-entry disk cache is not an explicit
        // delete: a retained editor may still hold the complete text.
        private static readonly HashSet<ulong> Evicted = new HashSet<ulong>();
        private static ulong _loadedFor;
        private static long _order;
        private static bool _dirty;

        private static string FileOf(ulong id) => $"drafts_{id}.json";

        private static string Limit(string text)
        {
            if (text.Length <= MaxDraftLength)
                return text;
            var count = char.IsHighSurrogate(text[MaxDraftLength - 1]) ? MaxDraftLength - 1 : MaxDraftLength;
            return text.Substring(0, count);
        }

        private static void EnsureLoadedLocked()
        {
            var account = DiscordManager.Discord?.CurrentUser?.Id ?? AccountManager.ActiveAccountId;
            if (_loadedFor == account)
                return;
            FlushLocked();
            Drafts.Clear();
            Evicted.Clear();
            _loadedFor = account;
            _dirty = false;
            if (account == 0)
                return;

            try
            {
                var raw = JsonFileStore.ReadWithLegacySetting(FileOf(account), "ChannelDrafts_v1");
                if (string.IsNullOrWhiteSpace(raw))
                    return;
                using (var input = new System.IO.StringReader(raw))
                using (var reader = new JsonTextReader(input) { DateParseHandling = DateParseHandling.None })
                {
                    foreach (var prop in JObject.Load(reader).Properties())
                    {
                        if (prop.Value.Type != JTokenType.String ||
                            !ulong.TryParse(prop.Name, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id == 0)
                            continue;
                        var text = (string)prop.Value;
                        if (!string.IsNullOrWhiteSpace(text))
                            Drafts[id] = new Entry(id, Limit(text), ++_order);
                    }
                }
            }
            catch (Exception ex) { VoiceDiagnostics.Log("Черновики: чтение", ex); }
        }

        public static string Get(ulong channelId, string editorText = null)
        {
            lock (Gate)
            {
                EnsureLoadedLocked();
                if (!Drafts.TryGetValue(channelId, out var entry))
                    return Evicted.Contains(channelId) ? editorText ?? "" : "";
                if (editorText != null && editorText.Length > MaxDraftLength && Limit(editorText) == entry.Text)
                    return editorText;
                return entry.Text;
            }
        }

        public static void Set(ulong channelId, string text, bool backup = false)
        {
            lock (Gate)
            {
                EnsureLoadedLocked();
                if (_loadedFor == 0 || channelId == 0)
                    return;
                Evicted.Remove(channelId);
                if (string.IsNullOrWhiteSpace(text))
                {
                    _dirty |= Drafts.Remove(channelId);
                    return;
                }

                text = Limit(text);
                if (Drafts.TryGetValue(channelId, out var old) && old.Text == text)
                {
                    if (old.Backup != backup)
                        Drafts[channelId] = new Entry(channelId, text, old.Order, backup);
                    return;
                }

                if (old == null && Drafts.Count >= MaxEntries)
                {
                    var oldest = Drafts.Values.OrderBy(x => x.Order).First().ChannelId;
                    Drafts.Remove(oldest);
                    Evicted.Add(oldest);
                }
                Drafts[channelId] = new Entry(channelId, text, ++_order, backup);
                _dirty = true;
            }
        }

        internal static Entry[] Snapshot(ulong account)
        {
            lock (Gate)
            {
                EnsureLoadedLocked();
                if (account == 0 || account != _loadedFor)
                    return Array.Empty<Entry>();
                // A send still awaiting acknowledgement has a recovery copy, not a second editable draft.
                return Drafts.Values.Where(x => !x.Backup).OrderByDescending(x => x.Order).ToArray();
            }
        }

        internal static bool Remove(ulong account, Entry entry)
        {
            lock (Gate)
            {
                EnsureLoadedLocked();
                if (account == 0 || account != _loadedFor || entry == null || entry.Backup ||
                    !Drafts.TryGetValue(entry.ChannelId, out var current) || !ReferenceEquals(entry, current))
                    return false;
                Drafts.Remove(entry.ChannelId);
                _dirty = true;
                FlushLocked();
                if (!_dirty)
                    return true;
                Drafts[entry.ChannelId] = entry;
                return false;
            }
        }

        internal static bool Restore(ulong account, Entry entry)
        {
            lock (Gate)
            {
                EnsureLoadedLocked();
                if (account == 0 || account != _loadedFor || entry == null || Drafts.ContainsKey(entry.ChannelId) ||
                    Drafts.Count >= MaxEntries)
                    return false;
                Drafts.Add(entry.ChannelId, entry);
                _dirty = true;
                FlushLocked();
                if (!_dirty)
                    return true;
                Drafts.Remove(entry.ChannelId);
                return false;
            }
        }

        public static void Flush()
        {
            lock (Gate)
                FlushLocked();
        }

        private static void FlushLocked()
        {
            if (!_dirty || _loadedFor == 0)
                return;
            try
            {
                var data = new JObject();
                foreach (var entry in Drafts.Values.OrderBy(x => x.Order))
                    data[entry.ChannelId.ToString(CultureInfo.InvariantCulture)] = entry.Text;
                if (JsonFileStore.Write(FileOf(_loadedFor), data.ToString(Formatting.None)))
                    _dirty = false;
            }
            catch (Exception ex) { VoiceDiagnostics.Log("Черновики: запись", ex); }
        }

        public static void DeleteForAccount(ulong accountId)
        {
            if (accountId == 0)
                return;
            lock (Gate)
            {
                if (_loadedFor == accountId)
                {
                    Drafts.Clear();
                    Evicted.Clear();
                    _loadedFor = 0;
                    _dirty = false;
                }
                JsonFileStore.Delete(FileOf(accountId));
            }
        }
    }
}
