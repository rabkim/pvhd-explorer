#if DESKTOP
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace PvhdExplorer
{
    internal sealed class Browser : Form
    {
        private static readonly Color Ink=Color.FromArgb(22,39,55), Teal=Color.FromArgb(0,115,111);
        private static readonly Color Pale=Color.FromArgb(228,245,242), Muted=Color.FromArgb(78,98,114);
        private static readonly Color Line=Color.FromArgb(222,230,235), Light=Color.FromArgb(244,247,249);
        private readonly Font strong=new Font("Segoe UI",10f,FontStyle.Bold);
        private readonly Font normal=new Font("Segoe UI",10f);
        private readonly Font small=new Font("Segoe UI",9f);
        private readonly Label location=new Label(), summary=new Label(), diskName=new Label(),
            diskDetails=new Label(), status=new Label(), count=new Label(), empty=new Label();
        private readonly Button open=new Button(), up=new Button(), home=new Button(), cancel=new Button(),
            folder=new Button(), tar=new Button(), select=new Button();
        private readonly TextBox search=new TextBox();
        private readonly CheckBox hidden=new CheckBox();
        private readonly ListBox parts=new ListBox();
        private readonly FastList list=new FastList();
        private readonly Panel bar=new Panel { BackColor=Line };
        private readonly Panel fill=new Panel { BackColor=Teal, Dock=DockStyle.Left, Width=0 };
        private readonly Panel content=new Panel();
        private readonly ImageList icons=new ImageList();
        private readonly ToolTip help=new ToolTip();
        private Image disk;
        private Volume volume;
        private readonly List<Entry> trail=new List<Entry>();
        private List<Entry> entries=new List<Entry>(), shown=new List<Entry>();
        private int sortColumn=0;
        private bool descending, changing, busy, afterClose, pendingSelection;
        private CancellationTokenSource stop;
        private Partition Selected => parts.SelectedItem as Partition;
        private bool HasSelection => list.SelectedIndices.Count>0;
        private class FastList : ListView { public FastList() { DoubleBuffered=true; } }

        public Browser(string initial)
        {
            Text="pVHD Explorer";
            Font=normal;
            ForeColor=Ink;
            BackColor=Color.White;
            AutoScaleMode=AutoScaleMode.Dpi;
            AutoScaleDimensions=new SizeF(96,96);
            StartPosition=FormStartPosition.CenterScreen;
            MinimumSize=new Size(880,560);
            ClientSize=new Size(1060,670);
            Icon=Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            AllowDrop=true;
            var top=new Panel { Dock=DockStyle.Top, Height=72, BackColor=Ink };
            var bottom=new Panel { Dock=DockStyle.Bottom, Height=86, BackColor=Light };
            var left=new Panel { Dock=DockStyle.Left, Width=247, BackColor=Light };
            content.Dock=DockStyle.Fill;
            Controls.Add(content);
            Controls.Add(left);
            Controls.Add(bottom);
            Controls.Add(top);
            top.Controls.Add(new PictureBox { Image=Icon.ToBitmap(),SizeMode=PictureBoxSizeMode.Zoom,Bounds=new Rectangle(22,17,38,38) });
            LabelAt(top,new Label(),"pVHD Explorer",70,12,260,32,new Font("Segoe UI",15,FontStyle.Bold),Color.White);
            LabelAt(top,new Label(),"ТОЛЬКО ЧТЕНИЕ    /    "+Program.Version,72,43,260,17,new Font("Segoe UI",8,FontStyle.Bold),Color.FromArgb(131,215,203));
            ButtonAt(top,open,"Открыть архив…",0,16,176,40,Color.White,Ink);
            top.Resize+=(s,e)=>open.Left=top.Width-open.Width-22;
            open.Click+=(s,e)=>Choose();
            LabelAt(left,new Label(),"ИСТОЧНИК",19,17,215,24,small,Muted);
            LabelAt(left,diskName,"Архив не выбран",19,43,210,25,strong,Ink);
            LabelAt(left,diskDetails,"Файлы .pfi и .pvhd",19,70,211,25,small,Muted);
            LabelAt(left,new Label(),"РАЗДЕЛЫ",19,116,211,22,small,Muted);
            parts.BorderStyle=BorderStyle.None;
            parts.BackColor=Light;
            parts.IntegralHeight=false;
            parts.DrawMode=DrawMode.OwnerDrawFixed;
            parts.ItemHeight=66;
            parts.SetBounds(10,146,227,320);
            left.Resize+=(s,e)=>parts.Height=Math.Max(90,left.Height-parts.Top-16);
            parts.DrawItem+=PaintPart;
            parts.SelectedIndexChanged+=(s,e)=> { if (!changing && !busy) OpenPartition(); };
            left.Controls.Add(parts);

            ButtonAt(content,up,"↑  Вверх",18,16,96,34,Light,Ink);
            ButtonAt(content,home,"/home",122,16,88,34,Light,Ink);
            up.Click+=(s,e)=>ParentFolder();
            home.Click+=(s,e)=>GoHome();
            LabelAt(content,location,"/",223,16,350,34,strong,Ink);
            location.AutoEllipsis=true;
            LabelAt(content,new Label(),"Фильтр",19,63,72,30,normal,Muted);
            search.SetBounds(91,65,215,29);
            search.AccessibleName="Фильтр по имени в текущей папке";
            search.TextChanged+=(s,e)=> { if (!changing) RefreshList(); };
            content.Controls.Add(search);
            hidden.Text="Скрытые";
            hidden.SetBounds(312,63,155,30);
            hidden.CheckedChanged+=(s,e)=>RefreshList();
            content.Controls.Add(hidden);
            ButtonAt(content,select,"Выделить всё",470,61,137,32,Light,Ink);
            select.Click+=(s,e)=>SelectAllRows();

            list.View=View.Details;
            list.VirtualMode=true;
            list.FullRowSelect=true;
            list.HideSelection=false;
            list.MultiSelect=true;
            list.BorderStyle=BorderStyle.None;
            list.Font=normal;
            list.ForeColor=Ink;
            list.Columns.Add("Имя",305);
            list.Columns.Add("Тип",102);
            list.Columns.Add("Размер",102,HorizontalAlignment.Right);
            list.Columns.Add("Изменён",151);
            icons.ColorDepth=ColorDepth.Depth32Bit;
            icons.ImageSize=new Size(25,27);
            for (int i=0;i<3;i++) icons.Images.Add(Glyph(i));
            list.SmallImageList=icons;
            list.RetrieveVirtualItem+=(s,e)=>
            {
                if (e.ItemIndex<0 || e.ItemIndex>=shown.Count) { e.Item=new ListViewItem(""); return; }
                var item=shown[e.ItemIndex];
                string stamp=item.Modified>0 ? DateTimeOffset.FromUnixTimeSeconds(item.Modified).LocalDateTime.ToString("dd.MM.yyyy  HH:mm") : "";
                e.Item=new ListViewItem(new[]{item.Name,item.Folder?"Папка":item.Special?"Особый":"Файл",
                    item.Folder || item.Special?"":Bin.Bytes(item.Size),stamp},item.Folder?0:item.Special?2:1);
                if (item.Special) e.Item.ForeColor=Muted;
            };
            list.ColumnClick+=(s,e)=> {descending=sortColumn==e.Column && !descending; sortColumn=e.Column; RefreshList();};
            list.ItemActivate+=(s,e)=>EnterFolder();
            list.SelectedIndexChanged+=(s,e)=>SelectionChanged();
            list.VirtualItemsSelectionRangeChanged+=(s,e)=>SelectionChanged();
            list.KeyDown+=(s,e)=>
            {
                if (e.Control && e.KeyCode==Keys.A) { SelectAllRows(); e.SuppressKeyPress=true; }
                if (e.KeyCode==Keys.Back) { ParentFolder(); e.SuppressKeyPress=true; }
            };
            content.Controls.Add(list);
            LabelAt(content,empty,"",12,115,540,200,new Font("Segoe UI",11),Muted);
            empty.TextAlign=ContentAlignment.MiddleCenter;
            empty.BringToFront();
            LabelAt(content,summary,"",18,410,460,32,small,Muted);
            LabelAt(content,count,"",480,410,186,32,small,Muted);
            count.TextAlign=ContentAlignment.MiddleRight;
            content.Resize+=(s,e)=>FitContent();
            LabelAt(bottom,status,"",21,13,495,59,normal,Ink);
            bar.Dock=DockStyle.Top;
            bar.Height=5;
            bar.Controls.Add(fill);
            bottom.Controls.Add(bar);
            ButtonAt(bottom,cancel,"Отмена",0,23,106,41,Line,Ink);
            ButtonAt(bottom,tar,"В TAR…",0,23,159,41,Color.White,Teal);
            ButtonAt(bottom,folder,"В папку…",0,23,132,41,Teal,Color.White);
            cancel.Click+=(s,e)=> { stop?.Cancel(); cancel.Enabled=false; };
            folder.Click+=(s,e)=>Save(false);
            tar.Click+=(s,e)=>Save(true);
            bottom.Resize+=(s,e)=>
            {
                folder.Left=bottom.Width-folder.Width-20;
                tar.Left=folder.Left-tar.Width-10;
                cancel.Left=tar.Left-cancel.Width-10;
                status.Width=cancel.Left-32;
            };
            help.SetToolTip(tar,"Один TAR без сжатия. Сохраняет регистр имён и жёсткие ссылки ext4.");
            help.SetToolTip(folder,"Копировать выбранное в новую папку без замены файлов.");
            help.SetToolTip(parts,"Выберите раздел для просмотра.");
            help.SetToolTip(open,"Можно перетащить файл .pvhd или .pfi на окно.");
            DragEnter+=(s,e)=> { if (!busy && e.Data.GetDataPresent(DataFormats.FileDrop)) e.Effect=DragDropEffects.Copy; };
            DragDrop+=(s,e)=> { var paths=e.Data.GetData(DataFormats.FileDrop) as string[]; if (!busy && paths?.Length==1) LoadFile(paths[0]); };
            FormClosing+=(s,e)=> { if (busy) {e.Cancel=true; afterClose=true; stop?.Cancel();} };
            FormClosed+=(s,e)=> {disk?.Dispose();};
            Disposed+=(s,e)=> { icons.Dispose(); help.Dispose(); };
            Shown+=(s,e)=>
            {
                top.PerformLayout();
                open.Left=top.Width-open.Width-22;
                folder.Left=bottom.Width-folder.Width-20;
                tar.Left=folder.Left-tar.Width-10;
                cancel.Left=tar.Left-cancel.Width-10;
                status.Width=cancel.Left-32;
                FitContent();
                RefreshList();
                Lock(false);
                if (initial!=null) LoadFile(initial);
            };
        }

        private void FitContent()
        {
            int w=content.ClientSize.Width, h=content.ClientSize.Height;
            list.SetBounds(16,108,Math.Max(360,w-32),Math.Max(80,h-151));
            list.Columns[0].Width=Math.Max(120,list.Width-list.Columns[1].Width-list.Columns[2].Width-list.Columns[3].Width-28);
            select.Left=w-select.Width-16;
            hidden.Left=select.Left-hidden.Width-5;
            search.Width=Math.Max(78,hidden.Left-search.Left-12);
            location.Width=Math.Max(60,w-location.Left-16);
            empty.SetBounds(16,113,list.Width,Math.Max(45,list.Height-12));
            summary.Top=count.Top=h-38;
            count.Left=w-count.Width-16;
            summary.Width=Math.Max(60,count.Left-22);
        }

        private static Bitmap Glyph(int type)
        {
            var b=new Bitmap(25,27);
            using (var g=Graphics.FromImage(b))
            {
                g.SmoothingMode=SmoothingMode.AntiAlias;
                if (type==0)
                {
                    using (var brush=new SolidBrush(Teal)) g.FillPolygon(brush,new[]{
                        new Point(2,6),new Point(10,6),new Point(13,9),new Point(22,9),new Point(22,21),new Point(2,21)});
                }
                else using (var p=new Pen(type==1?Muted:Color.Gray,1.4f))
                {
                    g.DrawRectangle(p,5,5,13,16);
                    g.DrawLine(p,8,11,15,11);
                    g.DrawLine(p,8,15,14,15);
                }
            }
            return b;
        }

        private void PaintPart(object sender,DrawItemEventArgs e)
        {
            if (e.Index<0) return;
            var p=(Partition)parts.Items[e.Index];
            bool marked=(e.State & DrawItemState.Selected)!=0;
            var r=e.Bounds;
            r.Height-=5;
            using (var brush=new SolidBrush(marked?Pale:Light)) e.Graphics.FillRectangle(brush,r);
            if (marked) using (var brush=new SolidBrush(Teal)) e.Graphics.FillRectangle(brush,r.X,r.Y,4,r.Height);
            TextRenderer.DrawText(e.Graphics,p.Label!="" ? p.Label : "Раздел "+p.Number,strong,
                new Rectangle(r.X+10,r.Y+6,r.Width-17,25),marked?Teal:Ink,TextFormatFlags.EndEllipsis|TextFormatFlags.NoPrefix);
            TextRenderer.DrawText(e.Graphics,"#"+p.Number+"   "+p.Type+"   ·   "+Bin.Bytes(p.Size),small,
                new Point(r.X+10,r.Y+32),Muted);
            if ((e.State & DrawItemState.Focus)!=0) e.DrawFocusRectangle();
        }

        private static void LabelAt(Control parent,Label c,string text,int x,int y,int w,int h,Font font,Color fore)
        {
            c.Text=text; c.Font=font; c.ForeColor=fore; c.TextAlign=ContentAlignment.MiddleLeft;
            c.UseMnemonic=false; c.AutoEllipsis=true; c.SetBounds(x,y,w,h); parent.Controls.Add(c);
        }
        private void ButtonAt(Control parent,Button c,string text,int x,int y,int w,int h,Color bg,Color fg)
        {
            c.Text=text; c.FlatStyle=FlatStyle.Flat; c.FlatAppearance.BorderSize=0; c.BackColor=bg;
            c.ForeColor=fg; c.Font=strong; c.Cursor=Cursors.Hand; c.SetBounds(x,y,w,h); parent.Controls.Add(c);
        }

        private void Choose()
        {
            using (var d=new OpenFileDialog { Filter="Архив pVHD|*.pvhd;*.pfi;*.pbe|Все файлы|*.*", Title="Выберите образ или индекс резервной копии" })
                if (d.ShowDialog(this)==DialogResult.OK) LoadFile(d.FileName);
        }

        private string Pick(string[] paths)
        {
            if (paths.Length==1) return paths[0];
            using (var dialog=new Form { Text="Выберите контейнер pVHD",StartPosition=FormStartPosition.CenterParent,
                ClientSize=new Size(460,300),Font=normal,MinimizeBox=false,MaximizeBox=false,FormBorderStyle=FormBorderStyle.FixedDialog })
            {
                var files=new ListBox { Dock=DockStyle.Fill };
                files.Items.AddRange(paths.Select(x=>Path.GetFileName(x)).ToArray());
                files.SelectedIndex=0;
                var accept=new Button { Dock=DockStyle.Bottom,Height=44,Text="Открыть",DialogResult=DialogResult.OK };
                dialog.Controls.Add(files); dialog.Controls.Add(accept); dialog.AcceptButton=accept;
                files.DoubleClick+=(s,e)=>accept.PerformClick();
                return dialog.ShowDialog(this)==DialogResult.OK ? paths[files.SelectedIndex] : null;
            }
        }

        private void Lock(bool value)
        {
            busy=value;
            open.Enabled=parts.Enabled=!busy;
            list.Enabled=hidden.Enabled=select.Enabled=search.Enabled=!busy && volume!=null;
            up.Enabled=!busy && trail.Count>1;
            home.Enabled=!busy && volume!=null;
            folder.Enabled=tar.Enabled=!busy && HasSelection;
            cancel.Visible=cancel.Enabled=busy;
            fill.Width=0;
            if (value) stop=new CancellationTokenSource();
            else
            {
                stop?.Dispose(); stop=null;
                if (afterClose) BeginInvoke(new Action(Close));
            }
        }

        private void Failure(Exception ex,string output=null)
        {
            if (ex is OperationCanceledException)
                status.Text="Операция отменена.";
            else status.Text="Ошибка чтения или записи.";
            if (output!=null) status.Text+=" Осталась неполная копия.";
            if (!(ex is OperationCanceledException) || output!=null)
                MessageBox.Show(this,ex.Message+(output!=null?"\n\nНеполная копия\n"+output:""),Text,MessageBoxButtons.OK,MessageBoxIcon.Warning);
        }

        private async void LoadFile(string input)
        {
            if (busy) return;
            Image next=null;
            Lock(true);
            status.Text="Чтение индекса…";
            bool ok=false;
            try
            {
                string path=Pick(await Task.Run(()=>Image.Candidates(input)));
                if (path==null) {status.Text="Открытие отменено."; return;}
                var choices=await Task.Run(()=> { next=new Image(path); return Partition.Scan(next); });
                stop.Token.ThrowIfCancellationRequested();
                disk?.Dispose(); disk=next; next=null;
                diskName.Text=Path.GetFileName(disk.FileName);
                help.SetToolTip(diskName,disk.FileName);
                diskDetails.Text=Bin.Bytes(disk.Length)+"   ·   Частей: "+disk.Parts;
                changing=true;
                parts.Items.Clear();
                parts.Items.AddRange(choices.Cast<object>().ToArray());
                parts.SelectedItem=choices.Where(x=>x.FS!=null).OrderByDescending(x=>x.Type=="ext4")
                    .ThenByDescending(x=>x.Size).FirstOrDefault() ?? choices.First();
                ok=true;
            }
            catch(Exception e) { Failure(e); }
            finally { changing=false; next?.Dispose(); Lock(false); }
            if (ok && !afterClose) OpenPartition();
        }

        private void OpenPartition()
        {
            if (busy || Selected==null) return;
            volume=Selected.FS;
            trail.Clear();
            entries.Clear();
            RefreshList();
            Lock(false);
            if (volume==null)
            {
                status.Text="Просмотр этого раздела недоступен.";
                empty.Text=Selected.Type+"\n\n"+Selected.Error;
                return;
            }
            Navigate(new List<Entry>{volume.Root});
        }

        private async void Navigate(List<Entry> route,bool homeShortcut=false)
        {
            if (busy || volume==null) return;
            Lock(true);
            status.Text="Чтение каталога…";
            try
            {
                var token=stop.Token;
                var files=await Task.Run(()=>
                {
                    if (homeShortcut)
                    {
                        var dir=volume.List(volume.Root,token.ThrowIfCancellationRequested)
                            .FirstOrDefault(n=>n.Folder && n.Name=="home");
                        if (dir==null) throw new InvalidDataException("В корне раздела нет папки /home.");
                        route.Add(dir);
                    }
                    return volume.List(route.Last(),token.ThrowIfCancellationRequested);
                });
                token.ThrowIfCancellationRequested();
                entries=files;
                trail.Clear(); trail.AddRange(route);
                changing=true; search.Clear(); changing=false;
                RefreshList();
                status.Text="Выбор нескольких объектов через Ctrl или Shift.";
            }
            catch (Exception ex) { Failure(ex); }
            finally { Lock(false); }
        }

        private void GoHome() { if (volume!=null) Navigate(new List<Entry>{volume.Root},true); }
        private void EnterFolder()
        {
            if (busy || !HasSelection) return;
            var node=shown[list.SelectedIndices[0]];
            if (node.Folder) Navigate(new List<Entry>(trail){node});
        }
        private void ParentFolder()
        {
            if (!busy && trail.Count>1) Navigate(trail.Take(trail.Count-1).ToList());
        }

        private void SelectAllRows()
        {
            if (busy || shown.Count==0) return;
            list.BeginUpdate();
            try { for(int i=0;i<shown.Count;i++) list.Items[i].Selected=true; }
            finally { list.EndUpdate(); }
            SelectionChanged();
        }

        private void SelectionChanged()
        {
            if (pendingSelection || !IsHandleCreated || IsDisposed) return;
            pendingSelection=true;
            BeginInvoke(new Action(()=>
            {
                pendingSelection=false;
                if (IsDisposed) return;
                int n=list.SelectedIndices.Count;
                count.Text=n==0 ? "" : "Выбрано: "+n;
                folder.Enabled=tar.Enabled=!busy && n>0;
            }));
        }

        private void RefreshList()
        {
            string query=search.Text.Trim();
            var items=entries.Where(x=>(hidden.Checked || !x.Hidden) &&
                x.Name.IndexOf(query,StringComparison.OrdinalIgnoreCase)>=0).ToList();
            items.Sort((a,b)=>
            {
                if (a.Folder!=b.Folder) return a.Folder ? -1 : 1;
                int c=sortColumn==2 ? a.Size.CompareTo(b.Size) : sortColumn==3 ? a.Modified.CompareTo(b.Modified)
                    : sortColumn==1 ? a.Special.CompareTo(b.Special) : 0;
                if (c==0) c=StringComparer.OrdinalIgnoreCase.Compare(a.Name,b.Name);
                return descending ? -c : c;
            });
            list.BeginUpdate();
            list.SelectedIndices.Clear();
            list.VirtualListSize=0;
            shown=items;
            list.VirtualListSize=shown.Count;
            list.EndUpdate();
            list.Invalidate();
            list.Visible=items.Count!=0;
            empty.Visible=!list.Visible;
            empty.Text=disk==null ? "Откройте архив или перетащите сюда .pfi или .pvhd.\nВсе части резервной копии должны лежать рядом."
                : entries.Count==0 ? "Здесь нет файлов." : "Нет совпадений. Проверьте фильтр и скрытые файлы.";
            summary.Text=volume==null?"":"Показано "+shown.Count+" из "+entries.Count;
            count.Text="";
            location.Text="/"+String.Join("/",trail.Skip(1).Select(x=>x.Name));
            help.SetToolTip(location,location.Text);
            SelectionChanged();
        }

        private async void Save(bool makeTar)
        {
            if (busy || volume==null || !HasSelection) return;
            var selected=list.SelectedIndices.Cast<int>().Select(i=>shown[i]).ToArray();
            string dst;
            using (var d=new FolderBrowserDialog { Description="Выберите место для новой папки с копией" })
            {
                if (d.ShowDialog(this)!=DialogResult.OK) return;
                dst=d.SelectedPath;
            }
            string prompt=(makeTar?"Создать архив Files.tar":"Скопировать в обычную папку")+
                " внутри новой папки в\n"+dst+"\n\nВыбрано объектов: "+selected.Length+
                ". Вложенные скрытые файлы включены. Символические ссылки и специальные объекты пропускаются."+
                (makeTar?"":" При совпадении имён программа добавит числовой суффикс.")+"\n\nНачать копирование?";
            if (MessageBox.Show(this,prompt,Text,MessageBoxButtons.YesNo,MessageBoxIcon.Question,MessageBoxDefaultButton.Button2)!=DialogResult.Yes) return;
            Lock(true);
            var active=stop;
            var progress=new Progress<ProgressInfo>(p=>
            {
                if (active!=stop || IsDisposed) return;
                if (p.Phase=="index")
                    status.Text="Подготовка  ·  Файлов: "+p.Files+"  ·  "+Bin.Bytes(p.Total);
                else
                {
                    fill.Width=(int)(bar.ClientSize.Width*(double)p.Done/Math.Max(1L,p.Total));
                    status.Text=Bin.Bytes(p.Done)+" из "+Bin.Bytes(p.Total)+"   ·   "+p.Speed.ToString("0.0")+" MiB/s\n"+
                        "Файлов: "+p.Completed+" из "+p.Files;
                }
            });
            var exporter=new Exporter(volume,active.Token,((IProgress<ProgressInfo>)progress).Report);
            try
            {
                var info=await Task.Run(()=>exporter.Run(selected,dst,makeTar));
                status.Text="Скопировано файлов: "+info.Completed+"  ·  "+Bin.Bytes(info.Done)+"  ·  "+info.Speed.ToString("0.0")+" MiB/s";
                MessageBox.Show(this,status.Text+"\nПропущено: "+info.Skipped+"   Переименовано: "+info.Renamed+
                    "   Жёстких ссылок: "+info.HardLinks+"\n\n"+info.Output,Text,MessageBoxButtons.OK,MessageBoxIcon.Information);
            }
            catch(Exception ex) { Failure(ex,exporter.Output); }
            finally { Lock(false); }
        }
    }
}
#endif
