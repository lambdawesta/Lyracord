using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Unicord.Universal.Services
{
    /// <summary>
    /// The OGG container of Discord voice messages (Opus, 48 kHz mono): reading the Opus packets out of a file for
    /// playback, and writing recorded packets into a file (OpusHead, OpusTags, audio pages with granule positions and
    /// the OGG CRC). The Opus coding itself is Lyracord.Voice.VoiceMessageCodec.
    /// </summary>
    internal static class OggOpus
    {
        private static readonly uint[] CrcTable = BuildCrcTable();

        private static uint[] BuildCrcTable()
        {
            var table = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                var r = i << 24;
                for (var j = 0; j < 8; j++)
                    r = (r & 0x80000000) != 0 ? (r << 1) ^ 0x04C11DB7 : r << 1;
                table[i] = r;
            }
            return table;
        }

        private static uint Crc(byte[] data, int offset, int count)
        {
            uint crc = 0;
            for (var i = 0; i < count; i++)
                crc = (crc << 8) ^ CrcTable[((crc >> 24) & 0xFF) ^ data[offset + i]];
            return crc;
        }

        /// <summary>The Opus audio packets of an OGG Opus file (the two header packets are skipped).</summary>
        public static List<byte[]> ReadPackets(byte[] ogg)
        {
            var packets = new List<byte[]>();
            var current = new MemoryStream();
            var index = 0;
            var pos = 0;
            while (pos + 27 <= ogg.Length)
            {
                if (ogg[pos] != 'O' || ogg[pos + 1] != 'g' || ogg[pos + 2] != 'g' || ogg[pos + 3] != 'S')
                    break;
                int segments = ogg[pos + 26];
                var dataStart = pos + 27 + segments;
                if (dataStart > ogg.Length)
                    break;
                var dataPos = dataStart;
                for (var s = 0; s < segments; s++)
                {
                    int lace = ogg[pos + 27 + s];
                    if (dataPos + lace > ogg.Length)
                        return packets;
                    current.Write(ogg, dataPos, lace);
                    dataPos += lace;
                    if (lace < 255)
                    {
                        // packet complete: 0 = OpusHead, 1 = OpusTags, then audio
                        if (index >= 2 && current.Length > 0)
                            packets.Add(current.ToArray());
                        index++;
                        current.SetLength(0);
                    }
                }
                pos = dataPos;
            }
            return packets;
        }

        /// <summary>
        /// An OGG Opus file of 20 ms packets (960 samples each at 48 kHz) with the encoder's pre-skip.
        /// Audio pages hold up to 50 packets (one second).
        /// </summary>
        public static byte[] Write(IList<byte[]> packets, int preSkip)
        {
            var serial = (uint)new Random().Next();
            var output = new MemoryStream();
            uint sequence = 0;

            var head = new MemoryStream();
            head.Write(Encoding.ASCII.GetBytes("OpusHead"), 0, 8);
            head.WriteByte(1);          // version
            head.WriteByte(1);          // channels
            WriteLe16(head, (ushort)preSkip);
            WriteLe32(head, 48000);     // original sample rate
            WriteLe16(head, 0);         // output gain
            head.WriteByte(0);          // mapping family
            WritePage(output, new List<byte[]> { head.ToArray() }, 0, serial, sequence++, 0x02);

            var tags = new MemoryStream();
            tags.Write(Encoding.ASCII.GetBytes("OpusTags"), 0, 8);
            var vendor = Encoding.UTF8.GetBytes("Lyracord");
            WriteLe32(tags, (uint)vendor.Length);
            tags.Write(vendor, 0, vendor.Length);
            WriteLe32(tags, 0);         // no comments
            WritePage(output, new List<byte[]> { tags.ToArray() }, 0, serial, sequence++, 0);

            long granule = preSkip;
            var page = new List<byte[]>();
            var laces = 0;
            for (var i = 0; i < packets.Count; i++)
            {
                var packetLaces = packets[i].Length / 255 + 1;
                if (page.Count > 0 && (page.Count >= 50 || laces + packetLaces > 255))
                {
                    WritePage(output, page, granule, serial, sequence++, 0);
                    page = new List<byte[]>();
                    laces = 0;
                }
                page.Add(packets[i]);
                laces += packetLaces;
                granule += 960;
            }
            WritePage(output, page, granule, serial, sequence, 0x04); // end of stream (may be empty)
            return output.ToArray();
        }

        private static void WritePage(Stream output, List<byte[]> packets, long granule, uint serial, uint sequence, byte flags)
        {
            var lacing = new List<byte>();
            var body = new MemoryStream();
            foreach (var packet in packets)
            {
                var left = packet.Length;
                while (left >= 255)
                {
                    lacing.Add(255);
                    left -= 255;
                }
                lacing.Add((byte)left);
                body.Write(packet, 0, packet.Length);
            }

            var page = new byte[27 + lacing.Count + body.Length];
            Encoding.ASCII.GetBytes("OggS").CopyTo(page, 0);
            page[4] = 0;
            page[5] = flags;
            BitConverter.GetBytes(granule).CopyTo(page, 6);
            BitConverter.GetBytes(serial).CopyTo(page, 14);
            BitConverter.GetBytes(sequence).CopyTo(page, 18);
            // CRC at 22..25 stays zero while it is computed
            page[26] = (byte)lacing.Count;
            lacing.CopyTo(page, 27);
            body.ToArray().CopyTo(page, 27 + lacing.Count);
            BitConverter.GetBytes(Crc(page, 0, page.Length)).CopyTo(page, 22);
            output.Write(page, 0, page.Length);
        }

        private static void WriteLe16(Stream s, ushort v)
        {
            s.WriteByte((byte)v);
            s.WriteByte((byte)(v >> 8));
        }

        private static void WriteLe32(Stream s, uint v)
        {
            s.WriteByte((byte)v);
            s.WriteByte((byte)(v >> 8));
            s.WriteByte((byte)(v >> 16));
            s.WriteByte((byte)(v >> 24));
        }
    }
}
