using System;
using System.Collections.Generic;
using System.IO;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Unicord.Universal.Services
{
    // One account's local shortcuts and reading positions. Store IDs only, never Discord objects.
    internal static class ChatLibrary
    {
        internal const int TileLimit = 4;
        internal sealed class Shelf
        {
            public List<ulong> Favorites { get; set; } = new List<ulong>();
            public List<ulong> Tiles { get; set; } = new List<ulong>();
        }

        internal sealed class Mark
        {
            public ulong MessageId { get; set; }
            public int Offset { get; set; }
        }

        private static readonly object Gate = new object();
        private static Shelf _shelf;
        private static ulong _shelfOwner;
        private static Dictionary<ulong, Mark> _positions;
        private static ulong _positionOwner;

        private static string ShelfFile(ulong id) => $"favorites_{id}.json";
        private static string ReadingFile(ulong id) => $"positions_{id}.json";
        internal static ulong Account => DiscordManager.Discord?.CurrentUser?.Id ?? 0;
        internal static bool IsCurrent(ulong id) => id != 0 && id == Account;

        // Use explicit JSON values so Release ARM does not need reflection metadata
        // for nested records or Dictionary<ulong, Mark> in the .NET Native image.
        private static Shelf ReadShelf(string raw)
        {
            if (raw == null)
                return new Shelf();
            var data = JObject.Parse(raw);
            if (!(data[nameof(Shelf.Favorites)] is JArray favorites) ||
                !(data[nameof(Shelf.Tiles)] is JArray tiles))
                throw new InvalidDataException();
            return new Shelf
            {
                Favorites = favorites.Select(item => (ulong)item).ToList(),
                Tiles = tiles.Select(item => (ulong)item).ToList()
            };
        }

        private static string Encode(Shelf shelf) => new JObject
        {
            [nameof(Shelf.Favorites)] = new JArray(shelf.Favorites),
            [nameof(Shelf.Tiles)] = new JArray(shelf.Tiles)
        }.ToString(Formatting.None);

        internal static Shelf Snapshot(ulong account)
        {
            lock (Gate)
            {
                if (!IsCurrent(account))
                    throw new InvalidOperationException();
                if (_shelfOwner == account && _shelf != null)
                    return _shelf;

                var shelf = ReadShelf(JsonFileStore.Read(ShelfFile(account)));

                shelf.Favorites = shelf.Favorites.Where(id => id != 0).Distinct().ToList();
                var allowed = new HashSet<ulong>(shelf.Favorites);
                shelf.Tiles = shelf.Tiles.Where(allowed.Contains).Distinct().Take(TileLimit).ToList();
                _shelfOwner = account;
                return _shelf = shelf;
            }
        }

        internal enum Change { Add, Remove, Pin, Unpin }

        // Copy on write: UI and background scans can finish with the snapshot they started with.
        internal static bool Update(ulong account, ulong id, Change change)
        {
            lock (Gate)
            {
                if (id == 0 || !IsCurrent(account))
                    return false;
                var old = Snapshot(account);
                var next = new Shelf
                {
                    Favorites = new List<ulong>(old.Favorites),
                    Tiles = new List<ulong>(old.Tiles)
                };
                switch (change)
                {
                    case Change.Add:
                        if (!next.Favorites.Contains(id))
                            next.Favorites.Add(id);
                        break;
                    case Change.Remove:
                        next.Favorites.Remove(id);
                        next.Tiles.Remove(id);
                        break;
                    case Change.Pin:
                        if (next.Tiles.Contains(id))
                            return true;
                        if (next.Tiles.Count >= TileLimit)
                            return false;
                        if (!next.Favorites.Contains(id))
                            next.Favorites.Add(id);
                        next.Tiles.Add(id);
                        break;
                    case Change.Unpin:
                        next.Tiles.Remove(id);
                        break;
                    default: return false;
                }

                if (!IsCurrent(account) || !JsonFileStore.Write(ShelfFile(account), Encode(next)))
                    throw new IOException();
                _shelf = next;
                return true;
            }
        }

        private static Dictionary<ulong, Mark> Positions(ulong account)
        {
            if (_positions != null && _positionOwner == account)
                return _positions;
            var raw = JsonFileStore.Read(ReadingFile(account));
            var map = new Dictionary<ulong, Mark>();
            if (raw != null)
            {
                foreach (var prop in JObject.Parse(raw).Properties())
                {
                    if (ulong.TryParse(prop.Name, NumberStyles.None, CultureInfo.InvariantCulture, out var channel) &&
                        channel != 0 && prop.Value is JObject value &&
                        ulong.TryParse((string)value[nameof(Mark.MessageId)], NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id != 0)
                    {
                        int.TryParse((string)value[nameof(Mark.Offset)], NumberStyles.Integer, CultureInfo.InvariantCulture, out var offset);
                        map[channel] = new Mark { MessageId = id, Offset = offset };
                    }
                }
            }
            _positionOwner = account;
            return _positions = map;
        }

        private static string Encode(Dictionary<ulong, Mark> positions)
        {
            var data = new JObject();
            foreach (var pair in positions)
                data[pair.Key.ToString(CultureInfo.InvariantCulture)] = new JObject
                {
                    [nameof(Mark.MessageId)] = pair.Value.MessageId,
                    [nameof(Mark.Offset)] = pair.Value.Offset
                };
            return data.ToString(Formatting.None);
        }

        internal static Mark Position(ulong account, ulong channel)
        {
            try
            {
                lock (Gate)
                    return IsCurrent(account) && Positions(account).TryGetValue(channel, out var mark) ? mark : null;
            }
            catch (Exception ex) { VoiceDiagnostics.Log("Позиция чтения: загрузка", ex); return null; }
        }

        // Called when leaving a chat or suspending, never on every scroll tick. Zero means live edge.
        internal static void Remember(ulong account, ulong channel, ulong message, int offset = 0)
        {
            try
            {
                lock (Gate)
                {
                    if (channel == 0 || !IsCurrent(account))
                        return;
                    var map = Positions(account);
                    map.TryGetValue(channel, out var old);
                    if ((old?.MessageId ?? 0) == message && (old?.Offset ?? 0) == offset)
                        return;
                    if (message == 0)
                        map.Remove(channel);
                    else
                        map[channel] = new Mark { MessageId = message, Offset = offset };
                    if (!JsonFileStore.Write(ReadingFile(account), Encode(map)))
                        _positions = null;
                }
            }
            catch (Exception ex) { VoiceDiagnostics.Log("Позиция чтения: запись", ex); }
        }

        // Discord's DM counter includes every incoming message. Keep only the
        // latest confirmed ping per muted DM, never any message text or author.
        private static ulong _pingOwner;
        private static Dictionary<ulong, ulong> _pings;
        private static string PingFile(ulong id) => $"dm_pings_{id}.json";

        internal static ulong DirectMention(ulong account, ulong channel, ulong readThrough,
            ulong incoming = 0, ulong removed = 0)
        {
            if (channel == 0 || !IsCurrent(account))
                return 0;
            try
            {
                lock (Gate)
                {
                    if (!IsCurrent(account))
                        return 0;
                    if (_pings == null || _pingOwner != account)
                    {
                        var raw = JsonFileStore.Read(PingFile(account));
                        var map = new Dictionary<ulong, ulong>();
                        if (raw != null)
                        {
                            foreach (var prop in JObject.Parse(raw).Properties())
                                if (ulong.TryParse(prop.Name, NumberStyles.None, CultureInfo.InvariantCulture, out var key) &&
                                    ulong.TryParse((string)prop.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
                                    map[key] = id;
                        }
                        _pingOwner = account;
                        _pings = map;
                    }

                    _pings.TryGetValue(channel, out var old);
                    var last = Math.Max(old, incoming);
                    if (last == removed || last <= readThrough)
                        last = 0;
                    if (old == last)
                        return last;
                    if (last != 0)
                        _pings[channel] = last;
                    else
                        _pings.Remove(channel);
                    if (_pings.Count == 0)
                        JsonFileStore.Delete(PingFile(account));
                    else
                    {
                        var data = new JObject();
                        foreach (var pair in _pings)
                            data[pair.Key.ToString(CultureInfo.InvariantCulture)] = pair.Value;
                        if (!JsonFileStore.Write(PingFile(account), data.ToString(Formatting.None)))
                            VoiceDiagnostics.Log("Активность: запись упоминания", new IOException());
                    }
                    return last;
                }
            }
            catch (Exception ex) { VoiceDiagnostics.Log("Активность: упоминание", ex); return 0; }
        }

        internal static void DeleteForAccount(ulong account)
        {
            if (account == 0)
                return;
            lock (Gate)
            {
                if (_shelfOwner == account)
                    _shelf = null;
                if (_positionOwner == account)
                    _positions = null;
                if (_pingOwner == account)
                    _pings = null;
                JsonFileStore.Delete(PingFile(account));
                JsonFileStore.Delete(ShelfFile(account));
                JsonFileStore.Delete(ReadingFile(account));
            }
        }
    }
}
