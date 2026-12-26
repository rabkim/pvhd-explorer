using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using static PvhdExplorer.Bin;

namespace PvhdExplorer
{
    internal sealed class Partition
    {
        public int Number;
        public long Offset, Size;
        public string Type = "Unknown", Label = "", Error;
        public Volume FS;
        public override string ToString()
        {
            return "#" + Number + "   " + Type + "   " + (Label == "" ? "" : Label + "   ") + Bytes(Size);
        }

        public static List<Partition> Scan(Image disk)
        {
            var result = new List<Partition>();
            Action<int,long,long> add = (n, start, count) =>
            {
                long offset = checked(start * disk.Sector), size = checked(count * disk.Sector);
                Check(start >= 0 && count > 0 && offset <= disk.Length-size, "Partition outside disk.");
                result.Add(new Partition { Number=n, Offset=offset, Size=size });
            };
            byte[] boot = null;
            try { boot = disk.Read(0, disk.Sector*2); }
            catch (InvalidDataException e) when (e.Message.StartsWith("Unmapped") || e.Message.StartsWith("Missing map")) {}
            if (boot != null && Is(boot, disk.Sector, "EFI PART"))
            {
                var h = disk.Read(disk.Sector, disk.Sector);
                int sz = I(h, 12);
                uint crc = U(h, 16);
                Array.Clear(h, 16, 4);
                Check(sz >= 92 && sz <= h.Length && Crc(h,0,sz) == crc, "Invalid GPT header CRC.");
                int count = I(h, 80), stride = I(h,84);
                Check(stride >= 128 && stride <= 4096 && count > 0 && count <= 16384, "Invalid GPT table.");
                var data = disk.Read(checked(Q(h,72) * disk.Sector), checked(count*stride));
                Check(Crc(data,0,data.Length) == U(h,88), "Invalid GPT partition CRC.");
                for (int j = 0; j < count; j++)
                {
                    int p = j*stride;
                    if (Q(data,p) == 0 && Q(data,p+8) == 0) continue;
                    long start = Q(data,p+32), end = Q(data,p+40);
                    Check(start > 0 && end >= start, "Invalid GPT interval.");
                    add(j+1,start,checked(end-start+1));
                }
            }
            else if (boot != null && H(boot,510) == 0xaa55 && !Is(boot,82,"FAT32") && !Is(boot,3,"NTFS"))
            {
                int next = 5;
                for (int j = 0; j < 4; j++)
                {
                    int p = 446+16*j;
                    int type = boot[p+4];
                    long start = U(boot,p+8), count = U(boot,p+12);
                    if (type == 0 || count == 0) continue;
                    Check(type != 0xee, "Invalid GPT protective MBR.");
                    if (type != 5 && type != 0x0f && type != 0x85) { add(j+1,start,count); continue; }
                    var seen = new HashSet<long>();
                    long cur = start;
                    while (true)
                    {
                        Check(seen.Count < 4096 && seen.Add(cur) && cur >= start && cur < start+count, "Invalid EBR chain.");
                        var ebr = disk.Read(checked(cur*disk.Sector),512);
                        Check(H(ebr,510) == 0xaa55, "Bad EBR signature.");
                        if (ebr[450] != 0) add(next++,cur+U(ebr,454),U(ebr,458));
                        if (ebr[466] == 0) break;
                        cur = start+U(ebr,470);
                    }
                }
            }
            if (result.Count == 0) add(1,0,disk.Length/disk.Sector);
            foreach (var part in result)
            {
                try
                {
                    var data = disk.Read(part.Offset,(int)Math.Min(part.Size,2048));
                    if (data.Length >= 2048 && H(data,1080) == 0xef53)
                    {
                        part.Type = "ext4";
                        part.Label = Text(data,1144,16);
                        part.FS = new ExtVolume(disk,part,data);
                    }
                    else if (Is(data,82,"FAT32"))
                    {
                        part.Type = "FAT32";
                        part.Label = Text(data,71,11).Trim();
                        part.FS = new FatVolume(disk,part,data);
                    }
                    else if (Is(data,3,"NTFS    ")) part.Type = "NTFS";
                    else if (Is(data,3,"EXFAT   ")) part.Type = "exFAT";
                    else if (Is(data,0,"LUKS")) part.Type = "LUKS";
                    if (part.FS == null) part.Error = "File browsing is available for extent-based ext4 and FAT32.";
                }
                catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is OverflowException)
                {
                    part.Error = ex.Message;
                }
            }
            return result;
        }
    }

    internal sealed class Entry
    {
        public long Id, Size, Modified;
        public int Mode;
        public bool Folder, Special, Hidden;
        public string Name;
        public byte[] Meta;
    }

    internal struct Region
    {
        public long FilePos, DiskPos, Length;
        public Region(long f, long d, long n) { FilePos=f; DiskPos=d; Length=n; }
    }

    internal abstract class Volume
    {
        public readonly Image Disk;
        public readonly Partition Part;
        public Entry Root;
        protected Volume(Image d, Partition p) { Disk=d; Part=p; }
        public abstract List<Entry> List(Entry dir, Action check);
        public abstract IEnumerable<Region> Regions(Entry file);
        public virtual bool HardLinks => false;

        protected long Address(long offset, long len)
        {
            Check(offset >= 0 && len >= 0 && offset <= Part.Size-len, "Location outside partition.");
            return Part.Offset+offset;
        }
        protected byte[] Read(long offset, int len) => Disk.Read(Address(offset,len),len);
        protected static string SafeName(string name)
        {
            Check(name.Length > 0 && name != "." && name != ".." && name.IndexOf('/') < 0 && name.IndexOf('\0') < 0,
                  "Invalid directory name.");
            return name;
        }
    }

    internal sealed class ExtVolume : Volume
    {
        private readonly long blocks, inodes, tableStart;
        private readonly int bs, ipg, isz, desc;
        private readonly Dictionary<long,long> tables = new Dictionary<long,long>();
        public override bool HardLinks => true;

        public ExtVolume(Image d, Partition part, byte[] boot) : base(d,part)
        {
            int s = 1024, log = I(boot,s+24);
            uint flags = U(boot,s+96);
            Check((flags & 0x40) != 0 && (flags & (0x1u | 0x8u | 0x10u | 0x10000u | 0x1000u)) == 0,
                "Requires ext4 extents without meta_bg, compression, external journal or encryption.");
            Check(log <= 5, "Unsupported ext4 block size.");
            bs = 1024 << log;
            bool wide = (flags & 128) != 0;
            blocks = U(boot,s+4) + (wide ? (long)U(boot,s+336) << 32 : 0);
            inodes = U(boot,s);
            ipg = I(boot,s+40);
            isz = H(boot,s+88);
            desc = wide ? H(boot,s+254) : 32;
            tableStart = (long)(I(boot,s+20)+1)*bs;
            Check(blocks > 0 && blocks <= part.Size/bs && ipg > 0 && isz >= 128 && isz <= bs &&
                  (isz & (isz-1)) == 0 && desc >= (wide ? 64 : 32) && desc <= bs, "Invalid ext4 geometry.");
            Root = Node(2,"/");
            Check(Root.Folder, "Invalid ext4 root.");
        }

        private Entry Node(long ino, string name)
        {
            Check(ino > 0 && ino <= inodes, "Inode number outside filesystem.");
            long gr = (ino-1)/ipg, table;
            if (!tables.TryGetValue(gr,out table))
            {
                var gd = Read(tableStart+gr*desc,desc);
                long block = U(gd,8) + (desc >= 64 ? (long)U(gd,40)<<32 : 0);
                Check(block > 0 && block < blocks, "Invalid inode table.");
                table = block*bs;
                tables.Add(gr, table);
            }
            byte[] a = Read(table+((ino-1)%ipg)*isz,isz);
            int kind = H(a,0) >> 12;
            long len = U(a,4) + ((long)U(a,108) << 32);
            Check(len >= 0 && len <= (1L<<48), "Invalid file size.");
            var entry = new Entry { Id=ino, Name=name, Mode=H(a,0)&511, Size=len, Modified=U(a,16),
                Folder=kind==4, Special=kind!=4 && kind!=8, Hidden=name.StartsWith(".",StringComparison.Ordinal) };
            if (!entry.Special && len != 0)
            {
                entry.Meta = new byte[60];
                if ((U(a,32) & 0x80000) != 0 && (U(a,32) & 0x10000800) == 0)
                    Buffer.BlockCopy(a,40,entry.Meta,0,60);
            }
            return entry;
        }

        private IEnumerable<Region> Walk(byte[] a, int depth, long fileSize, HashSet<long> seen)
        {
            int count=H(a,2), cap=H(a,4), level=H(a,6);
            Check(H(a,0)==0xf30a && level <= 5 && (depth == -1 || level == depth)
                  && count<=cap && cap <= (a.Length-12)/12, "Invalid extent tree or unsupported inode layout.");
            for (int j=12; j<12+count*12; j+=12)
            {
                if (level != 0)
                {
                    long next = U(a,j+4) + ((long)H(a,j+8)<<32);
                    Check(next > 0 && next < blocks && seen.Add(next), "Invalid extent branch.");
                    foreach (var region in Walk(Read(next*bs,bs),level-1,fileSize,seen)) yield return region;
                    continue;
                }
                int len = H(a,j+4);
                long start = (long)U(a,j)*bs;
                Check(len > 0, "Empty extent.");
                if (len > 32768 || start >= fileSize) continue;
                long block = U(a,j+8) + ((long)H(a,j+6)<<32);
                Check(block > 0 && block <= blocks-len, "Extent outside filesystem.");
                long n = Math.Min(fileSize-start,(long)len*bs);
                yield return new Region(start,Address(block*bs,n),n);
            }
        }

        public override IEnumerable<Region> Regions(Entry file)
        {
            if (file.Size == 0) yield break;
            long pos=0;
            foreach (var r in Walk(file.Meta,-1,file.Size,new HashSet<long>()))
            {
                Check(pos <= r.FilePos, "Overlapping file extents.");
                pos = r.FilePos + r.Length;
                yield return r;
            }
        }

        public override List<Entry> List(Entry dir, Action cancel)
        {
            Check(dir.Folder && dir.Size > 0 && dir.Size % bs == 0,"Invalid ext4 directory.");
            var items = new List<KeyValuePair<long,string>>();
            var names = new HashSet<string>();
            foreach (var r in Regions(dir))
            {
                for (long offset=0; offset<r.Length; offset+=bs)
                {
                    cancel();
                    var b = Disk.Read(r.DiskPos+offset,bs);
                    int pos=0;
                    while (pos < bs)
                    {
                        Check(bs-pos>=8,"Truncated directory entry.");
                        int length=H(b,pos+4), n=b[pos+6];
                        long ino=U(b,pos);
                        Check(length>=8+n && length%4==0 && pos+length<=bs, "Invalid ext4 directory record.");
                        if (ino != 0)
                        {
                            string name = Text(b,pos+8,n);
                            if (name != "." && name != "..")
                            {
                                Check(names.Add(name), "Duplicate or undecodable filename.");
                                items.Add(new KeyValuePair<long,string>(ino,SafeName(name)));
                            }
                        }
                        pos += length;
                    }
                }
            }
            items.Sort((a,b) => a.Key.CompareTo(b.Key));
            var result = new List<Entry>(items.Count);
            foreach (var item in items)
            {
                cancel();
                result.Add(Node(item.Key,item.Value));
            }
            return result;
        }
    }
}
