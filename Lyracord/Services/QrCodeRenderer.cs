using System;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using Windows.UI.Xaml.Media.Imaging;

namespace Unicord.Universal.Services
{
    /// <summary>
    /// Pure C# ISO/IEC 18004 QR Code encoder (Byte mode, Error Correction Level M, Versions 1-10)
    /// rendering directly to UWP WriteableBitmap with zero external NuGet dependencies.
    /// </summary>
    internal static class QrCodeRenderer
    {
        private readonly struct VersionSpec
        {
            public readonly int Version;
            public readonly int Size;
            public readonly int EcPerBlock;
            public readonly int Group1Blocks;
            public readonly int Group1Data;
            public readonly int Group2Blocks;
            public readonly int Group2Data;

            public int TotalDataBytes => (Group1Blocks * Group1Data) + (Group2Blocks * Group2Data);

            public VersionSpec(int version, int ecPerBlock, int g1Blocks, int g1Data, int g2Blocks, int g2Data)
            {
                Version = version;
                Size = 17 + 4 * version;
                EcPerBlock = ecPerBlock;
                Group1Blocks = g1Blocks;
                Group1Data = g1Data;
                Group2Blocks = g2Blocks;
                Group2Data = g2Data;
            }
        }

        // ISO/IEC 18004 Table 9 — Error Correction Level M, Versions 1..10
        private static readonly VersionSpec[] Specs =
        {
            new VersionSpec(1,  10, 1, 16, 0, 0),
            new VersionSpec(2,  16, 1, 28, 0, 0),
            new VersionSpec(3,  26, 1, 44, 0, 0),
            new VersionSpec(4,  18, 2, 32, 0, 0),
            new VersionSpec(5,  24, 2, 43, 0, 0),
            new VersionSpec(6,  16, 4, 27, 0, 0),
            new VersionSpec(7,  18, 4, 31, 0, 0),
            new VersionSpec(8,  22, 2, 38, 2, 39),
            new VersionSpec(9,  22, 3, 36, 2, 37),
            new VersionSpec(10, 26, 4, 43, 1, 44),
        };

        private static readonly int[][] AlignCenters =
        {
            Array.Empty<int>(),
            new[] { 6, 18 },
            new[] { 6, 22 },
            new[] { 6, 26 },
            new[] { 6, 30 },
            new[] { 6, 34 },
            new[] { 6, 22, 38 },
            new[] { 6, 24, 42 },
            new[] { 6, 26, 46 },
            new[] { 6, 28, 50 },
        };

        private static readonly byte[] GfExp = new byte[512];
        private static readonly byte[] GfLog = new byte[256];

        static QrCodeRenderer()
        {
            int x = 1;
            for (int i = 0; i < 255; i++)
            {
                GfExp[i] = (byte)x;
                GfExp[i + 255] = (byte)x;
                GfLog[x] = (byte)i;
                x <<= 1;
                if ((x & 0x100) != 0)
                    x ^= 0x11D;
            }
            GfExp[510] = GfExp[0];
            GfExp[511] = GfExp[1];
        }

        public static bool[,] EncodeMatrix(string text)
        {
            if (string.IsNullOrEmpty(text))
                throw new ArgumentException("QR payload cannot be empty.", nameof(text));

            var payload = Encoding.UTF8.GetBytes(text);
            VersionSpec spec = default;
            var found = false;
            foreach (var candidate in Specs)
            {
                int headerBits = 4 + (candidate.Version >= 10 ? 16 : 8);
                if (headerBits + payload.Length * 8 <= candidate.TotalDataBytes * 8)
                {
                    spec = candidate;
                    found = true;
                    break;
                }
            }

            if (!found)
                throw new ArgumentException($"QR payload too long ({payload.Length} bytes) for Versions 1-10 Level M.", nameof(text));

            var dataCodewords = BuildDataCodewords(payload, spec);
            var finalCodewords = BuildFinalCodewords(dataCodewords, spec);

            int size = spec.Size;
            var baseModules = new bool[size, size];
            var isFunction = new bool[size, size];

            DrawFunctionPatterns(baseModules, isFunction, spec.Version, size);
            DrawCodewords(baseModules, isFunction, finalCodewords, size);

            int bestMask = 0;
            int bestPenalty = int.MaxValue;
            bool[,] bestMatrix = null;

            for (int mask = 0; mask < 8; mask++)
            {
                var candidate = (bool[,])baseModules.Clone();
                ApplyMask(candidate, isFunction, mask, size);
                DrawFormatInfo(candidate, mask, size);
                int penalty = ComputePenalty(candidate, size);
                if (penalty < bestPenalty)
                {
                    bestPenalty = penalty;
                    bestMask = mask;
                    bestMatrix = candidate;
                }
            }

            return bestMatrix;
        }

        public static WriteableBitmap RenderBitmap(string text, int modulePixels = 6, int quietZoneModules = 4)
        {
            var matrix = EncodeMatrix(text);
            int size = matrix.GetLength(0);
            int totalModules = size + quietZoneModules * 2;
            int pxSize = totalModules * modulePixels;

            var bitmap = new WriteableBitmap(pxSize, pxSize);
            var pixels = new byte[pxSize * pxSize * 4];

            for (int y = 0; y < pxSize; y++)
            {
                int modY = (y / modulePixels) - quietZoneModules;
                bool inY = modY >= 0 && modY < size;
                int rowOff = y * pxSize * 4;

                for (int x = 0; x < pxSize; x++)
                {
                    int modX = (x / modulePixels) - quietZoneModules;
                    bool dark = inY && modX >= 0 && modX < size && matrix[modY, modX];
                    byte c = dark ? (byte)0 : (byte)255;
                    int p = rowOff + x * 4;
                    pixels[p] = c;
                    pixels[p + 1] = c;
                    pixels[p + 2] = c;
                    pixels[p + 3] = 255;
                }
            }

            using (var stream = bitmap.PixelBuffer.AsStream())
            {
                stream.Write(pixels, 0, pixels.Length);
            }

            bitmap.Invalidate();
            return bitmap;
        }

        private static byte[] BuildDataCodewords(byte[] payload, VersionSpec spec)
        {
            int totalDataBytes = spec.TotalDataBytes;
            int totalBitsCapacity = totalDataBytes * 8;
            var codewords = new byte[totalDataBytes];
            int bitPos = 0;

            void AppendBits(int value, int bitCount)
            {
                for (int i = bitCount - 1; i >= 0; i--)
                {
                    if (((value >> i) & 1) != 0)
                        codewords[bitPos >> 3] |= (byte)(1 << (7 - (bitPos & 7)));
                    bitPos++;
                }
            }

            AppendBits(0b0100, 4); // Byte mode
            AppendBits(payload.Length, spec.Version >= 10 ? 16 : 8);
            foreach (byte b in payload)
                AppendBits(b, 8);

            int terminatorBits = Math.Min(4, totalBitsCapacity - bitPos);
            AppendBits(0, terminatorBits);

            if ((bitPos & 7) != 0)
                AppendBits(0, 8 - (bitPos & 7));

            int bytePos = bitPos >> 3;
            bool useEcPad = true;
            while (bytePos < totalDataBytes)
            {
                codewords[bytePos++] = useEcPad ? (byte)0xEC : (byte)0x11;
                useEcPad = !useEcPad;
            }

            return codewords;
        }

        private static byte[] BuildFinalCodewords(byte[] dataCodewords, VersionSpec spec)
        {
            int totalBlocks = spec.Group1Blocks + spec.Group2Blocks;
            var dataBlocks = new byte[totalBlocks][];
            var ecBlocks = new byte[totalBlocks][];
            var gen = ComputeRsGenerator(spec.EcPerBlock);

            int offset = 0;
            for (int b = 0; b < totalBlocks; b++)
            {
                int blockLen = b < spec.Group1Blocks ? spec.Group1Data : spec.Group2Data;
                var block = new byte[blockLen];
                Buffer.BlockCopy(dataCodewords, offset, block, 0, blockLen);
                offset += blockLen;
                dataBlocks[b] = block;
                ecBlocks[b] = ComputeRsRemainder(block, gen);
            }

            var result = new byte[spec.TotalDataBytes + totalBlocks * spec.EcPerBlock];
            int outPos = 0;
            int maxDataLen = Math.Max(spec.Group1Data, spec.Group2Data);

            for (int i = 0; i < maxDataLen; i++)
            {
                for (int b = 0; b < totalBlocks; b++)
                {
                    if (i < dataBlocks[b].Length)
                        result[outPos++] = dataBlocks[b][i];
                }
            }

            for (int i = 0; i < spec.EcPerBlock; i++)
            {
                for (int b = 0; b < totalBlocks; b++)
                    result[outPos++] = ecBlocks[b][i];
            }

            return result;
        }

        private static byte GfMul(byte a, byte b)
            => (a == 0 || b == 0) ? (byte)0 : GfExp[GfLog[a] + GfLog[b]];

        private static byte[] ComputeRsGenerator(int ecCount)
        {
            var poly = new byte[] { 1 };
            byte root = 1;
            for (int i = 0; i < ecCount; i++)
            {
                var next = new byte[poly.Length + 1];
                for (int j = 0; j < poly.Length; j++)
                {
                    next[j] ^= poly[j];
                    next[j + 1] ^= GfMul(poly[j], root);
                }
                poly = next;
                root = GfMul(root, 0x02);
            }
            return poly;
        }

        private static byte[] ComputeRsRemainder(byte[] data, byte[] gen)
        {
            int ecCount = gen.Length - 1;
            var rem = new byte[data.Length + ecCount];
            Buffer.BlockCopy(data, 0, rem, 0, data.Length);
            for (int i = 0; i < data.Length; i++)
            {
                byte factor = rem[i];
                if (factor != 0)
                {
                    for (int j = 0; j <= ecCount; j++)
                        rem[i + j] ^= GfMul(gen[j], factor);
                }
            }
            var ec = new byte[ecCount];
            Buffer.BlockCopy(rem, data.Length, ec, 0, ecCount);
            return ec;
        }

        private static void DrawFunctionPatterns(bool[,] modules, bool[,] isFunction, int version, int size)
        {
            void SetFunc(int r, int c, bool dark)
            {
                modules[r, c] = dark;
                isFunction[r, c] = true;
            }

            void DrawFinderWithSeparator(int top, int left)
            {
                for (int dr = -1; dr <= 7; dr++)
                {
                    for (int dc = -1; dc <= 7; dc++)
                    {
                        int r = top + dr;
                        int c = left + dc;
                        if (r < 0 || r >= size || c < 0 || c >= size)
                            continue;
                        bool inside = dr >= 0 && dr <= 6 && dc >= 0 && dc <= 6;
                        int dist = Math.Max(Math.Abs(dr - 3), Math.Abs(dc - 3));
                        bool dark = inside && dist != 2;
                        SetFunc(r, c, dark);
                    }
                }
            }

            DrawFinderWithSeparator(0, 0);
            DrawFinderWithSeparator(0, size - 7);
            DrawFinderWithSeparator(size - 7, 0);

            for (int i = 8; i < size - 8; i++)
            {
                bool dark = (i & 1) == 0;
                if (!isFunction[6, i]) SetFunc(6, i, dark);
                if (!isFunction[i, 6]) SetFunc(i, 6, dark);
            }

            var centers = AlignCenters[version - 1];
            foreach (int cr in centers)
            {
                foreach (int cc in centers)
                {
                    if ((cr <= 8 && cc <= 8) || (cr <= 8 && cc >= size - 8) || (cr >= size - 8 && cc <= 8))
                        continue;

                    for (int dr = -2; dr <= 2; dr++)
                    {
                        for (int dc = -2; dc <= 2; dc++)
                        {
                            bool dark = Math.Max(Math.Abs(dr), Math.Abs(dc)) != 1;
                            SetFunc(cr + dr, cc + dc, dark);
                        }
                    }
                }
            }

            // Dark module
            SetFunc(4 * version + 9, 8, true);

            // Reserve format info cells (values filled per mask)
            for (int i = 0; i <= 8; i++)
            {
                if (i != 6)
                {
                    isFunction[8, i] = true;
                    isFunction[i, 8] = true;
                }
            }
            for (int i = 0; i < 8; i++)
                isFunction[8, size - 1 - i] = true;
            for (int i = 0; i < 7; i++)
                isFunction[size - 1 - i, 8] = true;

            // Version info blocks (Versions 7-10)
            if (version >= 7)
            {
                int rem = version;
                for (int i = 0; i < 12; i++)
                    rem = (rem << 1) ^ (((rem >> 11) & 1) * 0x1F25);
                int verBits = (version << 12) | rem;

                for (int k = 0; k < 18; k++)
                {
                    bool dark = ((verBits >> k) & 1) != 0;
                    int a = size - 11 + (k % 3);
                    int b = k / 3;
                    SetFunc(a, b, dark);
                    SetFunc(b, a, dark);
                }
            }
        }

        private static void DrawCodewords(bool[,] modules, bool[,] isFunction, byte[] codewords, int size)
        {
            int totalBits = codewords.Length * 8;
            int bitIdx = 0;
            bool upward = true;

            for (int right = size - 1; right >= 1; right -= 2)
            {
                if (right == 6)
                    right = 5;

                for (int vert = 0; vert < size; vert++)
                {
                    int r = upward ? (size - 1 - vert) : vert;
                    for (int j = 0; j < 2; j++)
                    {
                        int c = right - j;
                        if (!isFunction[r, c])
                        {
                            bool bit = bitIdx < totalBits && (((codewords[bitIdx >> 3] >> (7 - (bitIdx & 7))) & 1) != 0);
                            modules[r, c] = bit;
                            bitIdx++;
                        }
                    }
                }
                upward = !upward;
            }
        }

        private static void ApplyMask(bool[,] modules, bool[,] isFunction, int mask, int size)
        {
            for (int r = 0; r < size; r++)
            {
                for (int c = 0; c < size; c++)
                {
                    if (isFunction[r, c])
                        continue;

                    bool invert = mask switch
                    {
                        0 => ((r + c) & 1) == 0,
                        1 => (r & 1) == 0,
                        2 => (c % 3) == 0,
                        3 => ((r + c) % 3) == 0,
                        4 => (((r / 2) + (c / 3)) & 1) == 0,
                        5 => ((r * c) % 2) + ((r * c) % 3) == 0,
                        6 => ((((r * c) % 2) + ((r * c) % 3)) & 1) == 0,
                        7 => ((((r + c) % 2) + ((r * c) % 3)) & 1) == 0,
                        _ => false
                    };

                    if (invert)
                        modules[r, c] = !modules[r, c];
                }
            }
        }

        private static void DrawFormatInfo(bool[,] modules, int mask, int size)
        {
            // EC Level M = 00 -> 5-bit data = (0 << 3) | mask
            int data = mask & 7;
            int rem = data;
            for (int i = 0; i < 10; i++)
                rem = (rem << 1) ^ (((rem >> 9) & 1) * 0x537);
            int bits = ((data << 10) | rem) ^ 0x5412;

            // Bit 14 (MSB) .. Bit 0 (LSB)
            for (int k = 0; k < 15; k++)
            {
                bool dark = ((bits >> k) & 1) != 0;

                // Copy 1 (around top-left finder)
                if (k <= 5)
                    modules[k, 8] = dark;
                else if (k == 6)
                    modules[7, 8] = dark;
                else if (k == 7)
                    modules[8, 8] = dark;
                else if (k == 8)
                    modules[8, 7] = dark;
                else
                    modules[8, 14 - k] = dark;

                // Copy 2 (top-right and bottom-left)
                if (k <= 7)
                    modules[8, size - 1 - k] = dark;
                else
                    modules[size - 15 + k, 8] = dark;
            }
        }

        private static int ComputePenalty(bool[,] modules, int size)
        {
            int penalty = 0;

            // Rule 1: 5+ consecutive same-color modules in row or column
            for (int i = 0; i < size; i++)
            {
                int runRow = 1;
                int runCol = 1;
                for (int j = 1; j < size; j++)
                {
                    if (modules[i, j] == modules[i, j - 1])
                        runRow++;
                    else
                    {
                        if (runRow >= 5) penalty += 3 + (runRow - 5);
                        runRow = 1;
                    }

                    if (modules[j, i] == modules[j - 1, i])
                        runCol++;
                    else
                    {
                        if (runCol >= 5) penalty += 3 + (runCol - 5);
                        runCol = 1;
                    }
                }
                if (runRow >= 5) penalty += 3 + (runRow - 5);
                if (runCol >= 5) penalty += 3 + (runCol - 5);
            }

            // Rule 2: 2x2 blocks of same color
            for (int r = 0; r < size - 1; r++)
            {
                for (int c = 0; c < size - 1; c++)
                {
                    bool color = modules[r, c];
                    if (color == modules[r, c + 1] && color == modules[r + 1, c] && color == modules[r + 1, c + 1])
                        penalty += 3;
                }
            }

            // Rule 3: Finder-like 1:1:3:1:1 patterns flanked by 4 light modules
            for (int r = 0; r < size; r++)
            {
                for (int c = 0; c <= size - 11; c++)
                {
                    if (IsRule3Row(modules, r, c))
                        penalty += 40;
                    if (IsRule3Col(modules, c, r))
                        penalty += 40;
                }
            }

            // Rule 4: Dark proportion deviation from 50%
            int darkCount = 0;
            for (int r = 0; r < size; r++)
                for (int c = 0; c < size; c++)
                    if (modules[r, c]) darkCount++;

            int total = size * size;
            int k = 0;
            while (darkCount * 20 < (9 - k) * total || darkCount * 20 > (11 + k) * total)
                k++;
            penalty += k * 10;

            return penalty;
        }

        private static bool IsRule3Row(bool[,] m, int r, int c)
        {
            bool p1 = m[r, c] && !m[r, c + 1] && m[r, c + 2] && m[r, c + 3] && m[r, c + 4] && !m[r, c + 5] && m[r, c + 6]
                && !m[r, c + 7] && !m[r, c + 8] && !m[r, c + 9] && !m[r, c + 10];
            bool p2 = !m[r, c] && !m[r, c + 1] && !m[r, c + 2] && !m[r, c + 3]
                && m[r, c + 4] && !m[r, c + 5] && m[r, c + 6] && m[r, c + 7] && m[r, c + 8] && !m[r, c + 9] && m[r, c + 10];
            return p1 || p2;
        }

        private static bool IsRule3Col(bool[,] m, int r, int c)
        {
            bool p1 = m[r, c] && !m[r + 1, c] && m[r + 2, c] && m[r + 3, c] && m[r + 4, c] && !m[r + 5, c] && m[r + 6, c]
                && !m[r + 7, c] && !m[r + 8, c] && !m[r + 9, c] && !m[r + 10, c];
            bool p2 = !m[r, c] && !m[r + 1, c] && !m[r + 2, c] && !m[r + 3, c]
                && m[r + 4, c] && !m[r + 5, c] && m[r + 6, c] && m[r + 7, c] && m[r + 8, c] && !m[r + 9, c] && m[r + 10, c];
            return p1 || p2;
        }
    }
}
