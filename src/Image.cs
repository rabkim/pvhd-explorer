using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using static PvhdExplorer.Bin;

namespace PvhdExplorer
{
    // One Pdi container with one Pei extent and one or more Ped parts.
    // Each Pea page maps a run of logical block numbers to Pbd records.
    internal sealed class Image : IDisposable
    {
        private readonly List<FileStream> files = new List<FileStream>();
        private readonly List<long> starts = new List<long>();
        private readonly Dictionary<long, int> pages = new Dictionary<long, int>();
        private readonly Dictionary<long, LinkedListNode<Slot>> cache = new Dictionary<long, LinkedListNode<Slot>>();
        private readonly LinkedList<Slot> recent = new LinkedList<Slot>();
        private byte[] index, input;
        private int pageSize, capacity, inputFile = -1, available;
        private long inputStart;
        private Dictionary<long, int> wanted;
        private readonly List<long> lengths = new List<long>();

        private class Slot { public long Number; public byte[] Bytes; }
        private struct Address { public int Part, Length; public long Pos; }
        public string FileName { get; private set; }
        public string Folder => Path.GetDirectoryName(FileName);
        public int Parts => files.Count;
        public int Sector { get; private set; }
        public int Block { get; private set; }
        public long Length { get; private set; }
        public long BlocksRead { get; private set; }
        public long Reads { get; private set; }
        public long Physical { get; private set; }

        public static string[] Candidates(string path)
        {
            string p = Path.GetFullPath(path);
            if (File.Exists(p) && Path.GetExtension(p).Equals(".pvhd", StringComparison.OrdinalIgnoreCase))
                return new[] {p};
            bool folder = Directory.Exists(p);
            if (!folder && !File.Exists(p)) throw new FileNotFoundException("File not found", p);
            string basePath = folder ? p : Path.GetDirectoryName(p);
            var all = Directory.EnumerateFiles(basePath)
                .Where(f => Path.GetExtension(f).Equals(".pvhd", StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToArray();
            if (all.Length == 0) throw new InvalidDataException("No .pvhd in this directory. Keep all backup parts together.");
            if (!folder && Path.GetExtension(p).Equals(".pfi", StringComparison.OrdinalIgnoreCase))
            {
                // Some PFI files include archive paths. Never follow external paths.
                var fi = new FileInfo(p);
                if (fi.Length <= 16*1024*1024)
                {
                    string[] names = System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(p)).Split('\0', '/', '\\');
                    var known = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
                    var relevant = all.Where(f => known.Contains(Path.GetFileName(f))).ToArray();
                    if (relevant.Length > 0) return relevant;
                }
            }
            return all;
        }

        public Image(string path, int cacheMiB = 128)
        {
            try { Open(path, cacheMiB); }
            catch { Dispose(); throw; }
        }

        private void Open(string path, int cacheMiB)
        {
            FileName = Path.GetFullPath(path);
            using (var fp = new FileStream(FileName, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Check(fp.Length >= 4096 && fp.Length <= 512L*1024*1024, "Unsupported index size.");
                index = new byte[fp.Length];
                Fill(fp, index, index.Length);
            }
            var b = index;
            Check(Is(b, 0, "Pdi:") && I(b, 8) == 1, "Expected a pVHD Pdi v1 image.");
            Sector = I(b, 128);
            Block = I(b, 132);
            Check((Sector == 512 || Sector == 4096) && Block >= 4096 && Block <= 8*1024*1024 &&
                  (Block & (Block-1)) == 0 && Block % Sector == 0, "Unsupported disk geometry.");
            Length = checked(Q(b, 80) * Sector);
            Check(Length > 0, "Invalid disk size.");
            int extent = -1;
            for (int k = 0; k < b.Length;)
            {
                Check(b.Length-k >= 32, "Truncated index.");
                int len = I(b, k+4);
                Check(len >= 32 && len <= b.Length-k, "Invalid index record at " + k);
                if (Is(b, k, "Pea:"))
                {
                    Record(b, k, len, "Pea " + k);
                    Check(len >= 52, "Truncated map.");
                    int count = I(b, k+44);
                    long first = Q(b, k+36);
                    Check(count > 0 && count <= (len-52)/24 && first >= 0, "Invalid map page.");
                    if (pageSize == 0) pageSize = count;
                    Check(first % pageSize == 0 && count <= pageSize && !pages.ContainsKey(first),
                          "Unsupported overlapping or incremental block map.");
                    pages.Add(first, k);
                }
                else if (Is(b, k, "Pei:"))
                {
                    Check(extent < 0 && len >= 160, "Only single-extent full backups are supported.");
                    Record(b, k, len, "Pei", true);
                    extent = k;
                }
                else if (k == 0) Record(b, 0, len, "Pdi");
                else if (Is(b, k, "Ppi:")) Record(b, k, len, "Ppi", true);
                else Check(Is(b, k, "Pdc:") || Is(b, k, "Pae:"), "Unknown record at " + k);
                k += len;
            }
            Check(extent >= 0 && pages.Count > 0, "No extent map.");
            int countParts = I(b, extent+96);
            Check(countParts >= 1 && countParts <= 4096, "Invalid part count.");
            Check(I(b, extent+104) == Sector && I(b, extent+108) == Block, "Inconsistent geometry.");
            string name = Text(b, extent+144, Math.Min(I(b, extent+4)-144, 1024));
            name = Path.GetFileName(name.Replace('\\','/'));
            Check(name.EndsWith(".pbe", StringComparison.OrdinalIgnoreCase), "Unsupported data file name.");
            string prefix = Path.GetFileNameWithoutExtension(name);
            var dir = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string f in Directory.EnumerateFiles(Folder))
            {
                string key = Path.GetFileName(f);
                if (!key.StartsWith(prefix + ".", StringComparison.OrdinalIgnoreCase)) continue;
                Check(!dir.ContainsKey(key), "Ambiguous part name.");
                dir.Add(key, f);
            }
            long start = 0;
            byte[] hdr = new byte[4096];
            for (int i = 0; i < countParts; i++)
            {
                string fn = i == 0 ? name : prefix + ".p" + i.ToString("D2");
                string full;
                if (!dir.TryGetValue(fn, out full)) throw new FileNotFoundException("Missing part: " + fn);
                var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.None);
                files.Add(stream);
                starts.Add(start);
                Fill(stream, hdr, hdr.Length);
                Record(hdr, 0, hdr.Length, fn);
                Check(Is(hdr, 0, "Ped:") && I(hdr, 8) == 1 && Q(hdr, 32) == Q(b, extent+32)
                      && Q(hdr, 40) == Q(b, extent+40), "Wrong backup part: " + fn);
                lengths.Add(stream.Length);
                start = checked(start + stream.Length);
            }
            Check(start == Q(b, extent+64), "Part set length does not match the catalog.");
            capacity = Math.Max(4, Math.Min(8192, Math.Max(8, Math.Min(512, cacheMiB))*1024*1024 / Block));
            input = new byte[Math.Max(4*1024*1024, checked(Block*2+4096))];
        }

        private Address Locate(long n)
        {
            int k;
            long rel = n % pageSize;
            if (n < 0 || !pages.TryGetValue(n-rel, out k) || rel >= I(index, k+44))
                throw new InvalidDataException("Missing map for disk block " + n);
            int i = k+52+(int)rel*24;
            long pos = Q(index, i);
            if (pos < 0) throw new InvalidDataException("Unmapped disk block " + n);
            int ln = I(index, i+16);
            int f = starts.BinarySearch(pos);
            if (f < 0) f = ~f-1;
            Check(f >= 0 && pos-starts[f] >= 4096 && ln >= 96 && ln <= Block*2+4096
                && pos-starts[f] <= lengths[f]-ln, "Invalid data block address.");
            return new Address { Part = f, Pos = pos, Length = ln };
        }

        public long Order(long pos) => Locate(pos / Block).Pos;
        public void Plan(Dictionary<long, int> offsets) { wanted = offsets; }
        public long Include(long block, Dictionary<long, int> offsets)
        {
            Address a = Locate(block);
            offsets[a.Pos] = a.Length;
            return a.Pos;
        }

        private void Unpack(long n, byte[] output)
        {
            var a = Locate(n);
            if (inputFile != a.Part || a.Pos < inputStart || a.Pos - inputStart > available-a.Length)
            {
                int bytes = a.Length;
                // Read adjacent requested records together. Do not fetch an entire disk
                // for a small selection or a file in a distant allocation group.
                if (wanted != null)
                {
                    int nextSize;
                    while (wanted.TryGetValue(a.Pos + bytes, out nextSize)
                           && nextSize <= input.Length - bytes
                           && a.Pos - starts[a.Part] <= lengths[a.Part] - bytes - nextSize)
                        bytes += nextSize;
                }
                FileStream f = files[a.Part];
                f.Position = a.Pos-starts[a.Part];
                inputFile = -1;
                Fill(f, input, bytes);
                inputStart = a.Pos;
                inputFile = a.Part;
                available = bytes;
                Physical += bytes;
                Reads++;
            }
            int p = (int)(a.Pos-inputStart);
            Record(input, p, a.Length, "Pbd " + n);
            int len = I(input, p+92);
            int flags = I(input, p+48);
            Check(Is(input, p, "Pbd:") && I(input, p+4) == a.Length && Q(input, p+32) == n
                  && len == Q(input,p+16)-64 && (flags & ~0x70) == 0, "Unknown encoding or wrong part order at block " + n);
            if ((flags & 64) != 0) len = BlockCodec.Decode(input, p+96, len, output);
            else
            {
                Check(len <= output.Length, "Invalid raw block.");
                Buffer.BlockCopy(input, p+96, output, 0, len);
            }
            BlockCodec.Expand(output, len, Block, Sector);
            BlocksRead++;
        }

        // Returned buffer is borrowed until the next call. Use Read for long-lived data.
        public byte[] Borrow(long number)
        {
            LinkedListNode<Slot> node;
            if (cache.TryGetValue(number, out node)) recent.Remove(node);
            else
            {
                if (recent.Count == capacity)
                {
                    node = recent.Last;
                    recent.RemoveLast();
                    cache.Remove(node.Value.Number);
                }
                else node = new LinkedListNode<Slot>(new Slot { Bytes = new byte[Block+(Block/Sector+7)/8] });
                Unpack(number, node.Value.Bytes);
                node.Value.Number = number;
                cache.Add(number, node);
            }
            recent.AddFirst(node);
            return node.Value.Bytes;
        }

        public byte[] Read(long pos, int size)
        {
            Check(pos >= 0 && size >= 0 && size <= 32*1024*1024 && pos <= Length-size, "Read outside disk.");
            var data = new byte[size];
            int i = 0;
            while (i < size)
            {
                int start = (int)(pos%Block);
                int n = Math.Min(size-i, Block-start);
                Buffer.BlockCopy(Borrow(pos/Block), start, data, i, n);
                pos += n;
                i += n;
            }
            return data;
        }

        public void Dispose()
        {
            foreach (var f in files) f.Dispose();
            cache.Clear();
            recent.Clear();
            input = index = null;
        }
    }
}
