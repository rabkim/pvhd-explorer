using System;
using System.Collections.Generic;
using System.Text;
using static PvhdExplorer.Bin;

namespace PvhdExplorer
{
    internal sealed class FatVolume : Volume
    {
        private readonly int cluster, sector;
        private readonly long max, table, data;

        public FatVolume(Image d, Partition part, byte[] boot) : base(d,part)
        {
            sector = H(boot,11);
            int per = boot[13], reserved = H(boot,14), fats = boot[16];
            long span=U(boot,36), total=U(boot,32);
            Check(sector >= 512 && sector <= 4096 && (sector & (sector-1)) == 0 &&
                  per > 0 && (per & (per-1)) == 0 && fats > 0 && reserved > 0 &&
                  total*sector <= part.Size && H(boot,17)==0, "Invalid FAT32 geometry.");
            cluster = sector*per;
            data = (reserved+fats*span)*sector;
            int active = (boot[40]&128) != 0 ? boot[40]&15 : 0;
            Check(active < fats, "Invalid FAT selector.");
            table = (reserved+active*span)*sector;
            max = (total*sector-data)/cluster+1;
            Check(max >= 2 && max < span*sector/4, "Invalid cluster count.");
            Root = new Entry { Name="/", Folder=true, Id=U(boot,44), Mode=493 };
        }

        private IEnumerable<long> Chain(long id)
        {
            var seen = new HashSet<long>();
            while (id < 0x0ffffff8)
            {
                Check(id >= 2 && id <= max && seen.Add(id), "Invalid FAT cluster chain.");
                yield return data+(id-2)*cluster;
                id = U(Read(table+id*4,4),0)&0x0fffffff;
            }
        }

        public override IEnumerable<Region> Regions(Entry file)
        {
            if (file.Size == 0) yield break;
            long filePos=0;
            Region previous = new Region();
            foreach (long start in Chain(file.Id))
            {
                long n = Math.Min(file.Size-filePos,cluster);
                long pos = Address(start,n);
                if (previous.Length > 0 && previous.DiskPos+previous.Length == pos) previous.Length += n;
                else
                {
                    if (previous.Length > 0) yield return previous;
                    previous = new Region(filePos,pos,n);
                }
                filePos += n;
                if (filePos == file.Size) break;
            }
            Check(filePos==file.Size,"Truncated FAT file.");
            if (previous.Length > 0) yield return previous;
        }

        private static int ShortChecksum(byte[] b,int p)
        {
            int sum=0;
            for (int i=0;i<11;i++) sum=(((sum>>1)|((sum&1)<<7))+b[p+i])&255;
            return sum;
        }

        private static long Stamp(byte[] a, int p)
        {
            int date=H(a,p+24), time=H(a,p+22);
            try
            {
                return new DateTimeOffset(1980+(date>>9),(date>>5)&15,date&31,
                    time>>11,(time>>5)&63,(time&31)*2,TimeSpan.Zero).ToUnixTimeSeconds();
            }
            catch (ArgumentOutOfRangeException) { return 0; }
        }

        public override List<Entry> List(Entry dir, Action cancel)
        {
            Check(dir.Folder && dir.Id>=2 && dir.Id<=max,"Invalid FAT directory.");
            var list=new List<Entry>();
            var names=new HashSet<string>();
            string longName="";
            int sequence=-1, sum=-1;
            foreach (long at in Chain(dir.Id))
            {
                cancel();
                byte[] b=Read(at,cluster);
                for (int p=0;p<cluster;p+=32)
                {
                    byte marker=b[p], attr=b[p+11];
                    if (marker==0) return list;
                    if (marker==0xe5) { sequence=-1; continue; }
                    if (attr==15)
                    {
                        int seq=marker&31;
                        if ((marker&64)!=0) { longName=""; sequence=seq; sum=b[p+13]; }
                        if (seq<=0 || seq>20 || seq!=sequence || sum!=b[p+13]) { sequence=-1; continue; }
                        var chars=new StringBuilder();
                        for (int i=1;i<=30;i+=2)
                        {
                            if (i==11) i=14;
                            if (i==26) i=28;
                            chars.Append((char)H(b,p+i));
                        }
                        longName=chars.ToString()+longName;
                        sequence--;
                        continue;
                    }
                    bool longOK = sequence==0 && sum==ShortChecksum(b,p);
                    sequence=-1;
                    if ((attr&8)!=0) continue;
                    string name=Text(b,p,8).TrimEnd(), ext=Text(b,p+8,3).TrimEnd();
                    if ((b[p+12]&8)!=0) name=name.ToLowerInvariant();
                    if ((b[p+12]&16)!=0) ext=ext.ToLowerInvariant();
                    if (ext.Length>0) name+="."+ext;
                    if (name=="." || name=="..") continue;
                    if (longOK) name=longName.TrimEnd('\0','\uffff');
                    Check(names.Add(name),"Duplicate FAT name.");
                    bool folder=(attr&16)!=0;
                    list.Add(new Entry {Id=((long)H(b,p+20)<<16)+H(b,p+26), Name=SafeName(name), Folder=folder,
                        Size=folder ? 0 : U(b,p+28), Mode=folder ? 493 : 420, Hidden=(attr&2)!=0, Modified=Stamp(b,p)});
                }
            }
            return list;
        }
    }
}
