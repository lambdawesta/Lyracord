using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using DSharpPlus.Entities;

namespace DSharpPlus
{
    /// <summary>
    /// Read states (what was read where: ~870 entries) for the versioned read_state of READY, in binary: id, mention
    /// count, last message id, last pin time. Only the entries changed since the cached version then come over the
    /// network.
    /// </summary>
    internal static class ReadStateCache
    {
        private const int Magic = 0x3153524C; // "LRS1"

        public static void Write(string path, IEnumerable<DiscordReadState> states)
        {
            var list = new List<DiscordReadState>(states);
            var tmp = path + ".tmp";
            using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write))
            using (var w = new BinaryWriter(stream, Encoding.UTF8))
            {
                w.Write(Magic);
                w.Write(list.Count);
                foreach (var s in list)
                {
                    w.Write(s.Id);
                    w.Write(s.MentionCount);
                    w.Write(s.LastMessageId);
                    w.Write(s.LastPinTimestamp.HasValue);
                    if (s.LastPinTimestamp.HasValue)
                    {
                        w.Write(s.LastPinTimestamp.Value.Ticks);
                        w.Write((short)s.LastPinTimestamp.Value.Offset.TotalMinutes);
                    }
                }
            }
            if (File.Exists(path))
                File.Delete(path);
            File.Move(tmp, path);
        }

        public static List<DiscordReadState> Read(string path)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 32 * 1024);
            using var r = new BinaryReader(stream, Encoding.UTF8);
            if (r.ReadInt32() != Magic)
                throw new InvalidDataException("другой формат кэша read_state");
            var count = r.ReadInt32();
            var list = new List<DiscordReadState>(count);
            for (var i = 0; i < count; i++)
            {
                var state = new DiscordReadState
                {
                    Id = r.ReadUInt64(),
                    MentionCount = r.ReadInt32(),
                    LastMessageId = r.ReadUInt64(),
                };
                if (r.ReadBoolean())
                {
                    var ticks = r.ReadInt64();
                    var offset = r.ReadInt16();
                    state.LastPinTimestamp = new DateTimeOffset(ticks, TimeSpan.FromMinutes(offset));
                }
                list.Add(state);
            }
            return list;
        }
    }
}
