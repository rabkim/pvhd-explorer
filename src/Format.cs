using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace PvhdExplorer
{
    internal static class Bin
    {
        public static void Check(bool ok, string error)
        {
            if (!ok) throw new InvalidDataException(error);
        }

        public static int H(byte[] a, int i) => a[i] | a[i + 1] << 8;
        public static uint U(byte[] a, int i) =>
            unchecked((uint)(H(a, i) | H(a, i + 2) << 16));
        public static int I(byte[] a, int i) => checked((int)U(a, i));
        public static long Q(byte[] a, int i) =>
            unchecked(((long)U(a, i + 4) << 32) | U(a, i));

        public static bool Is(byte[] a, int off, string s)
        {
            if (off < 0 || off > a.Length - s.Length) return false;
            for (int j = 0; j < s.Length; j++) if (a[off+j] != s[j]) return false;
            return true;
        }

        public static string Text(byte[] a, int off, int max)
        {
            int n = 0;
            while (n < max && a[off+n] != 0) n++;
            return Encoding.UTF8.GetString(a, off, n);
        }

        public static string Bytes(long n)
        {
            double x = n;
            string[] units = { "B", "KiB", "MiB", "GiB", "TiB", "PiB", "EiB" };
            int k = 0;
            while (x >= 1024 && k < units.Length-1) { x /= 1024; k++; }
            return x.ToString(k == 0 ? "0" : "0.##", CultureInfo.InvariantCulture) + " " + units[k];
        }

        public static void Fill(Stream f, byte[] data, int length)
        {
            int pos = 0;
            while (pos < length)
            {
                int got = f.Read(data, pos, length-pos);
                if (got <= 0) throw new EndOfStreamException("Unexpected end of image.");
                pos += got;
            }
        }

        // Standard reflected CRC-32, eight bytes per iteration.
        private static readonly uint[] T = Tables();
        private static uint[] Tables()
        {
            uint[] a = new uint[2048];
            for (uint i = 0; i < 256; i++)
            {
                uint c = i;
                for (int r = 0; r < 8; r++)
                {
                    for (int j = 0; j < 8; j++) c = (c >> 1) ^ ((c & 1) == 1 ? 0xedb88320u : 0u);
                    a[256*r+i] = c;
                }
            }
            return a;
        }

        public static uint Crc(byte[] b, int start, int count)
        {
            unchecked
            {
                uint crc = ~0u;
                int p = start, end = p + count;
                uint[] t = T;
                while (p <= end-8)
                {
                    uint x = crc ^ (uint)(b[p] | (b[p+1] << 8) | (b[p+2] << 16) | (b[p+3] << 24));
                    crc = t[1792 + (x & 255)] ^ t[1536 + ((x >> 8) & 255)]
                        ^ t[1280 + ((x >> 16) & 255)] ^ t[1024 + (x >> 24)]
                        ^ t[768 + b[p+4]] ^ t[512 + b[p+5]] ^ t[256 + b[p+6]] ^ t[b[p+7]];
                    p += 8;
                }
                while (p < end) crc = t[(crc ^ b[p++]) & 255] ^ (crc >> 8);
                return ~crc;
            }
        }

        // Some catalog records have no payload CRC. Data blocks always require both.
        public static void Record(byte[] b, int off, int size, string name, bool optional = false)
        {
            Check(size >= 32 && off <= b.Length - size, "Record outside image: " + name);
            long n = Q(b, off+16);
            Check(n >= 0 && n <= size-32, "Invalid record length: " + name);
            if ((!optional || U(b, off+24) != 0) && U(b, off+24) != Crc(b, off, 24))
                throw new InvalidDataException("Header CRC mismatch: " + name);
            if ((!optional || U(b, off+28) != 0) && U(b, off+28) != Crc(b, off+32, (int)n))
                throw new InvalidDataException("Data CRC mismatch: " + name);
        }
    }

    // Independent LZ4 blocks. The last match can reference the bytes being written.
    internal static class BlockCodec
    {
        private static int Length(byte[] a, ref int p, int end, int n)
        {
            if (n < 15) return n;
            int extra;
            do
            {
                if (p >= end) throw new InvalidDataException("Short LZ4 length.");
                extra = a[p++];
                n = checked(n + extra);
            } while (extra == 255);
            return n;
        }

        public static int Decode(byte[] src, int p, int len, byte[] dst)
        {
            int end = checked(p + len), op = 0;
            while (p < end)
            {
                int token = src[p++];
                int n = Length(src, ref p, end, token >> 4);
                if (n > end-p || n > dst.Length-op) throw new InvalidDataException("Bad LZ4 literals.");
                if (n >= 12) { Buffer.BlockCopy(src, p, dst, op, n); p += n; op += n; }
                else for (int j = 0; j < n; j++) dst[op++] = src[p++];
                if (p == end) break;
                if (p > end-2) throw new InvalidDataException("Missing LZ4 offset.");
                int d = src[p] | (src[p+1] << 8);
                p += 2;
                n = checked(Length(src, ref p, end, token & 15) + 4);
                if (d == 0 || d > op || n > dst.Length-op) throw new InvalidDataException("Bad LZ4 match.");
                if (n <= 16)
                {
                    int stop = op+n;
                    while (op < stop) { dst[op] = dst[op-d]; op++; }
                }
                else if (d == 1 && dst[op-1] == 0)
                {
                    Array.Clear(dst, op, n);
                    op += n;
                }
                else
                {
                    int start = op-d;
                    while (n > 0)
                    {
                        int take = Math.Min(n, op-start);
                        Buffer.BlockCopy(dst, start, dst, op, take);
                        op += take;
                        n -= take;
                    }
                }
            }
            return op;
        }

        public static void Expand(byte[] b, int used, int block, int sector)
        {
            if (used == block) return;
            int sectors = block / sector, map = (sectors+7)/8;
            Bin.Check(used >= map && (used-map)%sector == 0, "Invalid sector map.");
            // Keep the map intact while moving data. A partial bitmap always
            // saves at least one sector. Copy into a temporary buffer only here.
            byte[] sparse = new byte[used];
            Buffer.BlockCopy(b, 0, sparse, 0, used);
            Array.Clear(b, 0, block);
            int p = map;
            for (int i = 0; i < sectors; i++)
            {
                if ((sparse[i/8] & (1 << (i%8))) == 0) continue;
                Bin.Check(p <= used-sector, "Truncated sector map.");
                Buffer.BlockCopy(sparse, p, b, i*sector, sector);
                p += sector;
            }
            Bin.Check(p == used, "Inconsistent sector map.");
        }
    }
}
