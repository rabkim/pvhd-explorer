using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Reflection;
#if DESKTOP
using System.Windows.Forms;
[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8")]
[assembly: AssemblyTitle("pVHD Explorer")]
[assembly: AssemblyProduct("pVHD Explorer")]
[assembly: AssemblyDescription("Read-only browser and file export for pVHD backups")]
[assembly: AssemblyVersion("0.2.0.0")]
[assembly: AssemblyFileVersion("0.2.0.0")]
#endif

namespace PvhdExplorer
{
    internal static class Program
    {
        public const string Version = "0.2.0";
        [STAThread]
        public static int Main(string[] args)
        {
            CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
#if DESKTOP
            if (args.Length==0 || !args[0].StartsWith("--",StringComparison.Ordinal))
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new Browser(args.Length>0?args[0]:null));
                return 0;
            }
#endif
            Console.SetOut(new StreamWriter(Console.OpenStandardOutput(),new UTF8Encoding(false)) { AutoFlush=true });
            Console.SetError(new StreamWriter(Console.OpenStandardError(),new UTF8Encoding(false)) { AutoFlush=true });
            try { return Cli(args); }
            catch (Exception e) { Console.Error.WriteLine(e.Message); return 1; }
        }

        private static int Cli(string[] args)
        {
            if (args.Length == 1 && args[0]=="--version") { Console.WriteLine(Version); return 0; }
            if (args.Length<2 || !new[]{"--list","--copy","--tar"}.Contains(args[0]))
            {
                Console.WriteLine("pVHD Explorer "+Version+"\n--list IMAGE [PARTITION [PATH]]\n--copy IMAGE PARTITION PATH DESTINATION\n--tar IMAGE PARTITION PATH DESTINATION");
                return args.Length==0 || args[0]=="--help" ? 0 : 2;
            }
            var paths=Image.Candidates(args[1]);
            if (paths.Length!=1)
            {
                foreach (string p in paths) Console.WriteLine(p);
                throw new InvalidDataException("Select a single .pvhd file.");
            }
            var token = new CancellationTokenSource();
            Console.CancelKeyPress+=(s,e)=> {e.Cancel=true; token.Cancel();};
            using (var disk = new Image(paths[0]))
            {
                var parts=Partition.Scan(disk);
                if (args.Length==2 && args[0]=="--list")
                {
                    foreach (var p in parts) Console.WriteLine(p+(p.FS==null?"  ["+p.Error+"]":""));
                    return 0;
                }
                Bin.Check(args.Length>=3 && (args[0]=="--list" ? args.Length<=4 : args.Length==5),
                    "Invalid parameters. See --help.");
                Volume v=parts.FirstOrDefault(x=>x.Number==int.Parse(args[2]))?.FS;
                Bin.Check(v!=null,"No readable volume with this number.");
                var node=v.Root;
                if (args.Length>3)
                    foreach (string part in args[3].Split(new[]{'/'},StringSplitOptions.RemoveEmptyEntries))
                    {
                        Bin.Check(node.Folder,"Expected directory.");
                        node=v.List(node,token.Token.ThrowIfCancellationRequested).FirstOrDefault(f=>f.Name==part);
                        Bin.Check(node!=null,"Entry not found: "+part);
                    }
                if (args[0]=="--list")
                {
                    IEnumerable<Entry> ls=node.Folder ? (IEnumerable<Entry>)v.List(node,token.Token.ThrowIfCancellationRequested) : new[]{node};
                    foreach (var entry in ls.OrderBy(x=>x.Name,StringComparer.Ordinal))
                        Console.WriteLine("{0}\t{1}\t{2}",entry.Special?"-":entry.Folder?"dir":"file",entry.Size,entry.Name);
                    return 0;
                }
                IEnumerable<Entry> selection=node==v.Root ? (IEnumerable<Entry>)v.List(node,token.Token.ThrowIfCancellationRequested) : new[]{node};
                var exporter=new Exporter(v,token.Token,null);
                try
                {
                    var r=exporter.Run(selection,args[4],args[0]=="--tar");
                    Console.WriteLine(r.Output);
                    Console.WriteLine("files={0} bytes={1} skipped={2} renamed={3} links={4} seconds={5:F3} MiB/s={6:F2} reads={7} blocks={8}",
                        r.Files,r.Done,r.Skipped,r.Renamed,r.HardLinks,r.Seconds,r.Speed,disk.Reads,disk.BlocksRead);
                    return 0;
                }
                catch
                {
                    if (exporter.Output!=null) Console.Error.WriteLine("Partial export: "+exporter.Output);
                    throw;
                }
            }
        }
    }
}
