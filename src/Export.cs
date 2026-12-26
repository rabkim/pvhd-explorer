using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using static PvhdExplorer.Bin;

namespace PvhdExplorer
{
    internal sealed class ProgressInfo
    {
        public string Phase, Output;
        public long Done, Total, Files, Completed, Skipped, Renamed, HardLinks;
        public double Seconds;
        public double Speed => Seconds > 0 ? Done / Seconds / 1048576 : 0;
        public ProgressInfo Copy() => (ProgressInfo)MemberwiseClone();
    }

    internal sealed class Exporter
    {
        private class Item
        {
            public Entry Node;
            public string Path, Link;
            public Region[] Regions;
            public long Order;
        }
        private readonly Volume fs;
        private readonly CancellationToken token;
        private readonly Action<ProgressInfo> notify;
        private readonly ProgressInfo info = new ProgressInfo();
        private readonly Stopwatch watch = Stopwatch.StartNew();
        private readonly List<Item> folders = new List<Item>(), files = new List<Item>(), links = new List<Item>();
        private readonly Dictionary<long,int> needed = new Dictionary<long,int>();
        private readonly Dictionary<long,string> hardLinks = new Dictionary<long,string>();
        private readonly HashSet<long> dirs = new HashSet<long>();
        private static readonly bool Windows = Path.DirectorySeparatorChar == '\\';
        private static readonly Regex Invalid = new Regex(@"[<>:""/\\|?*\x00-\x1f]");
        private static readonly Regex Device = new Regex(@"^(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|COM[1-9¹²³]|LPT[1-9¹²³])([ .]|$)",RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private bool tar;
        private long last = -300;
        public string Output => info.Output;

        public Exporter(Volume v,CancellationToken cancel,Action<ProgressInfo> report)
        {
            fs=v;
            token=cancel;
            notify=report;
        }

        private void Update(bool force=false)
        {
            token.ThrowIfCancellationRequested();
            long time=watch.ElapsedMilliseconds;
            if (force || time-last >= 200)
            {
                last=time;
                info.Seconds=watch.Elapsed.TotalSeconds;
                notify?.Invoke(info.Copy());
            }
        }

        private string OutputName(string original,HashSet<string> names)
        {
            Check(original.Length>0 && original!="." && original!=".." && original.IndexOf('/')<0 &&
                original.IndexOf('\0')<0,"Invalid path component.");
            string name=original;
            if (tar)
            {
                // Refuse ambiguous paths on either platform.
                Check(!name.Contains("\\") && !name.Contains(":"),"Use folder mode for names containing a backslash or colon.");
            }
            else if (Windows)
            {
                name=Invalid.Replace(name,"_").TrimEnd(' ','.');
                if (name=="" || Device.IsMatch(name)) name="_"+name;
            }
            string stem=name;
            int k=1;
            while (!names.Add(name))
            {
                string suffix="__"+(++k);
                int length=Math.Min(stem.Length,255-suffix.Length);
                if (length>0 && char.IsHighSurrogate(stem[length-1])) length--;
                name=stem.Substring(0,length)+suffix;
            }
            if (name != original) info.Renamed++;
            return name;
        }

        private void Plan(Entry[] selected)
        {
            var queue=new Queue<Item>();
            Action<string,IEnumerable<Entry>> add=(parent,entries) =>
            {
                var names = new HashSet<string>(!tar && Windows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
                foreach (var node in entries)
                {
                    Update();
                    if (node.Special) { info.Skipped++; continue; }
                    string name=OutputName(node.Name,names);
                    string path=parent=="" ? name : parent+"/"+name;
                    Check(path.Length <= 30000,"Path too long.");
                    var item=new Item {Node=node,Path=path,Order=long.MaxValue};
                    if (node.Folder)
                    {
                        Check(dirs.Add(node.Id),"Directory loop.");
                        folders.Add(item);
                        queue.Enqueue(item);
                        continue;
                    }
                    info.Files++;
                    if (tar && fs.HardLinks)
                    {
                        string prev;
                        if (hardLinks.TryGetValue(node.Id,out prev))
                        {
                            info.HardLinks++;
                            item.Link=prev;
                            links.Add(item);
                            continue;
                        }
                        hardLinks.Add(node.Id,path);
                    }
                    info.Total=checked(info.Total+node.Size);
                    item.Regions=fs.Regions(node).ToArray();
                    foreach (var r in item.Regions)
                    {
                        long end=(r.DiskPos+r.Length-1)/fs.Disk.Block;
                        for (long block=r.DiskPos/fs.Disk.Block;block<=end;block++)
                        {
                            if ((block&1023)==0) Update();
                            long at=fs.Disk.Include(block,needed);
                            if (item.Order==long.MaxValue) item.Order=at;
                        }
                    }
                    files.Add(item);
                }
            };
            add("",selected);
            while (queue.Count>0)
            {
                var dir=queue.Dequeue();
                add(dir.Path,fs.List(dir.Node,token.ThrowIfCancellationRequested));
            }
            files.Sort((x,y) => x.Order==y.Order ? String.CompareOrdinal(x.Path,y.Path) : x.Order.CompareTo(y.Order));
        }

        private static string NewFolder(string parent)
        {
            string target=Path.Combine(parent,"PVHD-"+DateTime.Now.ToString("yyyyMMdd-HHmmss")+"-"+Guid.NewGuid().ToString("N").Substring(0,8));
            Check(!Directory.Exists(target) && !File.Exists(target),"Destination already exists.");
            Directory.CreateDirectory(target);
            return target;
        }

        private static readonly byte[] Zero=new byte[128*1024];

        private void Zeros(Stream dest,long count)
        {
            while (count>0)
            {
                Update();
                int n=(int)Math.Min(count,Zero.Length);
                dest.Write(Zero,0,n);
                count-=n;
                info.Done+=n;
            }
        }

        private void Copy(Item file, Stream dest)
        {
            long cursor=0;
            foreach (Region r in file.Regions)
            {
                Check(cursor<=r.FilePos && r.FilePos<=file.Node.Size-r.Length,"Invalid file range.");
                Zeros(dest,r.FilePos-cursor);
                long pos=r.DiskPos, end=pos+r.Length;
                while (pos<end)
                {
                    Update();
                    int start=(int)(pos%fs.Disk.Block);
                    int n=(int)Math.Min(end-pos,fs.Disk.Block-start);
                    byte[] data=fs.Disk.Borrow(pos/fs.Disk.Block);
                    dest.Write(data,start,n);
                    info.Done+=n;
                    pos+=n;
                }
                cursor=r.FilePos+r.Length;
            }
            Zeros(dest,file.Node.Size-cursor);
            info.Completed++;
        }

        private static string Local(string root,string relative)
        {
            string p=Path.GetFullPath(Path.Combine(root,relative.Replace('/',Path.DirectorySeparatorChar)));
            Check(p.StartsWith(root+Path.DirectorySeparatorChar,Windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal),
                "Destination path outside export.");
            return p;
        }

        private void FolderExport()
        {
            string root=Directory.CreateDirectory(Path.Combine(Output,"Files")).FullName;
            foreach (var dir in folders)
            {
                Update();
                Directory.CreateDirectory(Local(root,dir.Path));
            }
            foreach (var f in files)
            {
                Update();
                string path=Local(root,f.Path);
                using (var stream=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None,
                    f.Node.Size < 65536 ? 4096 : 131072,FileOptions.SequentialScan))
                    Copy(f,stream);
                if (f.Node.Modified > 0)
                    File.SetLastWriteTimeUtc(path,DateTimeOffset.FromUnixTimeSeconds(f.Node.Modified).UtcDateTime);
            }
        }

        private void TarExport()
        {
            using (var f=new FileStream(Path.Combine(Output,"Files.tar"),FileMode.CreateNew,FileAccess.Write,
                         FileShare.None,1024*1024,FileOptions.SequentialScan))
            {
                var w=new PaxWriter(f);
                foreach (var d in folders) { Update(); w.Head(d.Path+"/",d.Node,null); }
                foreach (var item in files)
                {
                    Update();
                    w.Head(item.Path,item.Node,null);
                    Copy(item,f);
                    w.Pad(item.Node.Size);
                }
                foreach (var link in links)
                {
                    Update();
                    w.Head(link.Path,link.Node,link.Link);
                    info.Completed++;
                }
                f.Write(Zero,0,1024);
            }
        }

        public ProgressInfo Run(IEnumerable<Entry> selected, string destination, bool makeTar)
        {
            tar=makeTar;
            string parent=Path.GetFullPath(destination);
            Check(Directory.Exists(parent),"Choose an existing destination folder.");
            Check(!string.Equals(parent.TrimEnd('\\','/'),fs.Disk.Folder.TrimEnd('\\','/'),
                     Windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal),
                  "Choose a destination outside the archive directory.");
            info.Phase="index";
            Update(true);
            Plan(selected.ToArray());
            token.ThrowIfCancellationRequested();
            Check(folders.Count+files.Count>0,"Nothing to export.");
            string drive=Path.GetPathRoot(parent);
            if (Windows && drive.Length==3)
            {
                var check=new DriveInfo(drive);
                if (check.IsReady)
                {
                    Check(check.AvailableFreeSpace>=info.Total,"Not enough space for "+Bytes(info.Total));
                    if (check.DriveFormat=="FAT32")
                        Check(tar ? info.Total+2048L*(info.Files+folders.Count) < uint.MaxValue :
                                  files.All(f=>f.Node.Size<uint.MaxValue),"Output too large for FAT32.");
                }
            }
            info.Output=NewFolder(parent);
            string marker=Path.Combine(Output,"INCOMPLETE.txt");
            using (var f=new StreamWriter(new FileStream(marker,FileMode.CreateNew,FileAccess.Write)))
                f.WriteLine("Incomplete export. Do not rely on partial files.");
            info.Phase="write";
            Update(true);
            fs.Disk.Plan(needed);
            try
            {
                if (tar) TarExport(); else FolderExport();
                Check(info.Done==info.Total && info.Files==info.Completed,"Incomplete transfer.");
                File.Delete(marker);
            }
            finally { fs.Disk.Plan(null); }
            info.Phase="done";
            info.Seconds=watch.Elapsed.TotalSeconds;
            return info.Copy();
        }
    }

    internal sealed class PaxWriter
    {
        private readonly Stream stream;
        private readonly byte[] buf=new byte[512];
        private static readonly byte[] zeros=new byte[512];
        private int sequence;

        public PaxWriter(Stream output) { stream=output; }
        public void Pad(long size) => stream.Write(zeros,0,(int)((512-size%512)%512));
        private void Field(int off,string s) { Encoding.ASCII.GetBytes(s,0,s.Length,buf,off); }
        private void Oct(int off,int width,long value)
        {
            string v=Convert.ToString(value,8);
            Check(v.Length<width,"TAR value out of range.");
            Field(off,v.PadLeft(width-1,'0'));
        }

        private void Write(string name,int mode,long size,long time,char kind,string link)
        {
            Array.Clear(buf,0,512);
            Field(0,name);
            Oct(100,8,mode);
            Oct(108,8,0);
            Oct(116,8,0);
            Oct(124,12,size);
            Oct(136,12,time);
            Field(148,"        ");
            buf[156]=(byte)kind;
            if (link!=null) Field(157,link);
            Field(257,"ustar");
            Field(263,"00");
            int sum=0;
            for (int j=0;j<512;j++) sum+=buf[j];
            Oct(148,7,sum);
            stream.Write(buf,0,512);
        }

        private static bool Long(string s) => s!=null && (s.Length>100 || s.Any(c=>c<32 || c>126));
        private static string Pax(string key,string val)
        {
            string line=" "+key+"="+val+"\n";
            int bytes=Encoding.UTF8.GetByteCount(line), n=bytes+1;
            while (n!=bytes+n.ToString().Length) n=bytes+n.ToString().Length;
            return n+line;
        }

        public void Head(string name,Entry node,string link)
        {
            sequence++;
            long size=node.Folder || link!=null ? 0 : node.Size;
            string ext="";
            if (Long(name)) { ext+=Pax("path",name); name="PVHD/"+sequence; }
            if (Long(link)) { ext+=Pax("linkpath",link); link="PVHD/link"; }
            if (size>8589934591L) { ext+=Pax("size",size.ToString()); size=0; }
            if (ext.Length>0)
            {
                byte[] data=Encoding.UTF8.GetBytes(ext);
                Write("PaxHeaders/"+sequence,384,data.Length,node.Modified,'x',null);
                stream.Write(data,0,data.Length);
                Pad(data.Length);
            }
            Write(name,(node.Mode&511)|(node.Folder?448:384),size,node.Modified,
                node.Folder?'5':link!=null?'1':'0',link);
        }
    }
}
