// MultiHeadphone - Pure C# ISO/IEC 18004 QR Code encoder & bitmap renderer (Versions 1-4, C# 5 compatible).
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Text;

namespace MultiHeadphone
{
    internal static class QrCode
    {
        static readonly byte[] GfExp = new byte[512];
        static readonly byte[] GfLog = new byte[256];

        static QrCode()
        {
            int x = 1;
            for (int i = 0; i < 255; i++)
            {
                GfExp[i] = (byte)x;
                GfLog[x] = (byte)i;
                x <<= 1;
                if ((x & 0x100) != 0) x ^= 0x11D;
            }
            for (int i = 255; i < 512; i++)
                GfExp[i] = GfExp[i - 255];
        }

        static byte GfMul(byte a, byte b)
        {
            if (a == 0 || b == 0) return 0;
            return GfExp[GfLog[a] + GfLog[b]];
        }

        static byte[] BuildGeneratorPoly(int eccBytes)
        {
            byte[] poly = new byte[] { 1 };
            for (int i = 0; i < eccBytes; i++)
            {
                byte[] next = new byte[poly.Length + 1];
                byte root = GfExp[i];
                for (int j = 0; j < poly.Length; j++)
                {
                    next[j] ^= poly[j];
                    next[j + 1] ^= GfMul(poly[j], root);
                }
                poly = next;
            }
            return poly;
        }

        static byte[] ComputeReedSolomon(byte[] data, int eccBytes)
        {
            byte[] gen = BuildGeneratorPoly(eccBytes);
            byte[] rem = new byte[eccBytes];
            for (int i = 0; i < data.Length; i++)
            {
                byte factor = (byte)(data[i] ^ rem[0]);
                Array.Copy(rem, 1, rem, 0, eccBytes - 1);
                rem[eccBytes - 1] = 0;
                if (factor != 0)
                {
                    for (int j = 0; j < eccBytes; j++)
                        rem[j] ^= GfMul(gen[j + 1], factor);
                }
            }
            return rem;
        }

        public static bool VerifyReedSolomon(byte[] dataAndEcc, int eccBytes)
        {
            if (dataAndEcc == null || eccBytes <= 0 || dataAndEcc.Length <= eccBytes) return false;
            for (int i = 0; i < eccBytes; i++)
            {
                byte root = GfExp[i];
                byte eval = 0;
                for (int j = 0; j < dataAndEcc.Length; j++)
                    eval = (byte)(GfMul(eval, root) ^ dataAndEcc[j]);
                if (eval != 0) return false;
            }
            return true;
        }

        public static void BuildCodewords(string text, out int version, out int ecBits, out int dataBytes, out int eccBytes, out byte[] allCodewords)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(text ?? "");
            int len = utf8.Length;

            // Single-block versions 1-4: V1-M(14), V2-M(26), V3-M(42), V4-L(78)
            if (len <= 14) { version = 1; ecBits = 0; dataBytes = 16; eccBytes = 10; }
            else if (len <= 26) { version = 2; ecBits = 0; dataBytes = 28; eccBytes = 16; }
            else if (len <= 42) { version = 3; ecBits = 0; dataBytes = 44; eccBytes = 26; }
            else if (len <= 78) { version = 4; ecBits = 1; dataBytes = 80; eccBytes = 20; }
            else throw new ArgumentException("Text too long for QR V1-V4 (" + len + " bytes).");

            List<int> bits = new List<int>(dataBytes * 8);
            // Byte mode indicator (0100)
            AppendBits(bits, 4, 4);
            // 8-bit character/byte count
            AppendBits(bits, len, 8);
            for (int i = 0; i < len; i++)
                AppendBits(bits, utf8[i], 8);

            int maxDataBits = dataBytes * 8;
            int term = Math.Min(4, maxDataBits - bits.Count);
            for (int i = 0; i < term; i++) bits.Add(0);
            while ((bits.Count & 7) != 0) bits.Add(0);

            byte[] data = new byte[dataBytes];
            int idx = 0;
            for (int i = 0; i < bits.Count; i += 8)
            {
                int b = 0;
                for (int k = 0; k < 8; k++) b = (b << 1) | bits[i + k];
                data[idx++] = (byte)b;
            }
            bool padToggle = true;
            while (idx < dataBytes)
            {
                data[idx++] = padToggle ? (byte)0xEC : (byte)0x11;
                padToggle = !padToggle;
            }

            byte[] ecc = ComputeReedSolomon(data, eccBytes);
            allCodewords = new byte[dataBytes + eccBytes];
            Array.Copy(data, 0, allCodewords, 0, dataBytes);
            Array.Copy(ecc, 0, allCodewords, dataBytes, eccBytes);
        }

        static void AppendBits(List<int> bits, int val, int count)
        {
            for (int i = count - 1; i >= 0; i--)
                bits.Add((val >> i) & 1);
        }

        public static bool[,] Encode(string text)
        {
            int version, ecBits, dataBytes, eccBytes;
            byte[] codewords;
            BuildCodewords(text, out version, out ecBits, out dataBytes, out eccBytes, out codewords);

            int size = 17 + version * 4;
            bool[,] modules = new bool[size, size];
            bool[,] isFunc = new bool[size, size];

            PlaceFinder(modules, isFunc, size, 0, 0);
            PlaceFinder(modules, isFunc, size, 0, size - 7);
            PlaceFinder(modules, isFunc, size, size - 7, 0);

            if (version >= 2)
            {
                int alignCenter = size - 7;
                PlaceAlignment(modules, isFunc, alignCenter, alignCenter);
            }

            // Timing patterns
            for (int i = 8; i < size - 8; i++)
            {
                bool dark = (i & 1) == 0;
                if (!isFunc[6, i]) { modules[6, i] = dark; isFunc[6, i] = true; }
                if (!isFunc[i, 6]) { modules[i, 6] = dark; isFunc[i, 6] = true; }
            }

            // Dark module & reserve format info strips
            modules[4 * version + 9, 8] = true;
            isFunc[4 * version + 9, 8] = true;
            ReserveFormatAreas(isFunc, size);

            // Place data + ECC bits in zigzag
            int bitTotal = codewords.Length * 8;
            int bitIdx = 0;
            bool upward = true;
            for (int col = size - 1; col >= 1; col -= 2)
            {
                if (col == 6) col--;
                for (int step = 0; step < size; step++)
                {
                    int row = upward ? (size - 1 - step) : step;
                    for (int dx = 0; dx < 2; dx++)
                    {
                        int c = col - dx;
                        if (!isFunc[row, c])
                        {
                            bool bit = false;
                            if (bitIdx < bitTotal)
                            {
                                bit = ((codewords[bitIdx >> 3] >> (7 - (bitIdx & 7))) & 1) != 0;
                                bitIdx++;
                            }
                            modules[row, c] = bit;
                        }
                    }
                }
                upward = !upward;
            }

            // Pick lowest-penalty mask among 0..7
            int bestMask = 0;
            int bestScore = int.MaxValue;
            for (int m = 0; m < 8; m++)
            {
                bool[,] cand = CloneWithMask(modules, isFunc, size, m);
                WriteFormatBits(cand, size, ecBits, m);
                int score = ComputePenalty(cand, size);
                if (score < bestScore)
                {
                    bestScore = score;
                    bestMask = m;
                }
            }

            bool[,] result = CloneWithMask(modules, isFunc, size, bestMask);
            WriteFormatBits(result, size, ecBits, bestMask);
            return result;
        }

        static void PlaceFinder(bool[,] modules, bool[,] isFunc, int size, int top, int left)
        {
            for (int r = -1; r <= 7; r++)
            {
                for (int c = -1; c <= 7; c++)
                {
                    int rr = top + r;
                    int cc = left + c;
                    if (rr < 0 || rr >= size || cc < 0 || cc >= size) continue;
                    bool dark = (r >= 0 && r <= 6 && c >= 0 && c <= 6) &&
                                (r == 0 || r == 6 || c == 0 || c == 6 || (r >= 2 && r <= 4 && c >= 2 && c <= 4));
                    modules[rr, cc] = dark;
                    isFunc[rr, cc] = true;
                }
            }
        }

        static void PlaceAlignment(bool[,] modules, bool[,] isFunc, int cr, int cc)
        {
            for (int r = -2; r <= 2; r++)
            {
                for (int c = -2; c <= 2; c++)
                {
                    bool dark = (Math.Abs(r) == 2 || Math.Abs(c) == 2 || (r == 0 && c == 0));
                    modules[cr + r, cc + c] = dark;
                    isFunc[cr + r, cc + c] = true;
                }
            }
        }

        static void ReserveFormatAreas(bool[,] isFunc, int size)
        {
            for (int i = 0; i <= 8; i++)
            {
                isFunc[8, i] = true;
                isFunc[i, 8] = true;
            }
            for (int i = size - 8; i < size; i++)
            {
                isFunc[8, i] = true;
                if (i >= size - 7) isFunc[i, 8] = true;
            }
        }

        static bool MaskMatches(int mask, int r, int c)
        {
            switch (mask)
            {
                case 0: return ((r + c) & 1) == 0;
                case 1: return (r & 1) == 0;
                case 2: return (c % 3) == 0;
                case 3: return ((r + c) % 3) == 0;
                case 4: return (((r / 2) + (c / 3)) & 1) == 0;
                case 5: return ((r * c) % 2 + (r * c) % 3) == 0;
                case 6: return (((r * c) % 2 + (r * c) % 3) & 1) == 0;
                default: return (((r + c) % 2 + (r * c) % 3) & 1) == 0;
            }
        }

        static bool[,] CloneWithMask(bool[,] modules, bool[,] isFunc, int size, int mask)
        {
            bool[,] dst = new bool[size, size];
            for (int r = 0; r < size; r++)
            {
                for (int c = 0; c < size; c++)
                {
                    bool v = modules[r, c];
                    if (!isFunc[r, c] && MaskMatches(mask, r, c)) v = !v;
                    dst[r, c] = v;
                }
            }
            return dst;
        }

        static void WriteFormatBits(bool[,] modules, int size, int ecBits, int mask)
        {
            int data = (ecBits << 3) | mask;
            int rem = data << 10;
            for (int i = 4; i >= 0; i--)
            {
                if ((rem & (1 << (i + 10))) != 0) rem ^= (0x537 << i);
            }
            int format = ((data << 10) | rem) ^ 0x5412;

            // Bit 14 (MSB) to Bit 0 (LSB)
            for (int i = 0; i < 15; i++)
            {
                bool bit = ((format >> (14 - i)) & 1) != 0;

                // Top-left strip
                if (i < 6) modules[8, i] = bit;
                else if (i == 6) modules[8, 7] = bit;
                else if (i == 7) modules[8, 8] = bit;
                else if (i == 8) modules[7, 8] = bit;
                else modules[14 - i, 8] = bit;

                // Bottom-left + top-right strip
                if (i < 7) modules[size - 1 - i, 8] = bit;
                else modules[8, size - 15 + i] = bit;
            }
        }

        static int ComputePenalty(bool[,] m, int size)
        {
            int penalty = 0;

            // Rule 1: 5+ consecutive same-color modules in rows/cols
            for (int r = 0; r < size; r++)
            {
                int runRow = 1, runCol = 1;
                for (int c = 1; c < size; c++)
                {
                    if (m[r, c] == m[r, c - 1]) runRow++;
                    else { if (runRow >= 5) penalty += 3 + (runRow - 5); runRow = 1; }

                    if (m[c, r] == m[c - 1, r]) runCol++;
                    else { if (runCol >= 5) penalty += 3 + (runCol - 5); runCol = 1; }
                }
                if (runRow >= 5) penalty += 3 + (runRow - 5);
                if (runCol >= 5) penalty += 3 + (runCol - 5);
            }

            // Rule 2: 2x2 blocks
            for (int r = 0; r < size - 1; r++)
            {
                for (int c = 0; c < size - 1; c++)
                {
                    bool v = m[r, c];
                    if (m[r, c + 1] == v && m[r + 1, c] == v && m[r + 1, c + 1] == v)
                        penalty += 3;
                }
            }

            // Rule 3: finder-like pattern 1011101 with 4 white on either side
            for (int r = 0; r < size; r++)
            {
                for (int c = 0; c <= size - 11; c++)
                {
                    if (IsFinderLikeRow(m, r, c)) penalty += 40;
                    if (IsFinderLikeCol(m, c, r)) penalty += 40;
                }
            }

            // Rule 4: balance of dark modules
            int dark = 0;
            for (int r = 0; r < size; r++)
                for (int c = 0; c < size; c++)
                    if (m[r, c]) dark++;
            int total = size * size;
            int k = Math.Abs((dark * 20 / total) - 10);
            penalty += k * 10;

            return penalty;
        }

        static bool IsFinderLikeRow(bool[,] m, int r, int c)
        {
            bool a = m[r, c] && !m[r, c + 1] && m[r, c + 2] && m[r, c + 3] && m[r, c + 4] && !m[r, c + 5] && m[r, c + 6] &&
                     !m[r, c + 7] && !m[r, c + 8] && !m[r, c + 9] && !m[r, c + 10];
            bool b = !m[r, c] && !m[r, c + 1] && !m[r, c + 2] && !m[r, c + 3] &&
                     m[r, c + 4] && !m[r, c + 5] && m[r, c + 6] && m[r, c + 7] && m[r, c + 8] && !m[r, c + 9] && m[r, c + 10];
            return a || b;
        }

        static bool IsFinderLikeCol(bool[,] m, int r, int c)
        {
            bool a = m[r, c] && !m[r + 1, c] && m[r + 2, c] && m[r + 3, c] && m[r + 4, c] && !m[r + 5, c] && m[r + 6, c] &&
                     !m[r + 7, c] && !m[r + 8, c] && !m[r + 9, c] && !m[r + 10, c];
            bool b = !m[r, c] && !m[r + 1, c] && !m[r + 2, c] && !m[r + 3, c] &&
                     m[r + 4, c] && !m[r + 5, c] && m[r + 6, c] && m[r + 7, c] && m[r + 8, c] && !m[r + 9, c] && m[r + 10, c];
            return a || b;
        }

        public static Bitmap RenderBitmap(string text, int pixelsPerModule, int quietZoneModules)
        {
            if (pixelsPerModule < 1) pixelsPerModule = 6;
            if (quietZoneModules < 1) quietZoneModules = 4;
            bool[,] matrix = Encode(text);
            int n = matrix.GetLength(0);
            int totalModules = n + quietZoneModules * 2;
            int px = totalModules * pixelsPerModule;

            Bitmap bmp = new Bitmap(px, px);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.InterpolationMode = InterpolationMode.NearestNeighbor;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                g.Clear(Color.White);
                for (int r = 0; r < n; r++)
                {
                    for (int c = 0; c < n; c++)
                    {
                        if (matrix[r, c])
                        {
                            g.FillRectangle(Brushes.Black,
                                (c + quietZoneModules) * pixelsPerModule,
                                (r + quietZoneModules) * pixelsPerModule,
                                pixelsPerModule, pixelsPerModule);
                        }
                    }
                }
            }
            return bmp;
        }
    }
}
