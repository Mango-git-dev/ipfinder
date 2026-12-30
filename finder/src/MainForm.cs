using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

[assembly: System.Reflection.AssemblyTitle("IP Finder")]
[assembly: System.Reflection.AssemblyVersion("1.0.0.0")]

namespace IpFinder
{
    static class Program
    {
        [STAThread]
        static void Main()
        {
            bool first;
            using (new Mutex(true, "IpFinder.SingleInstance", out first))
            {
                if (!first)
                {
                    MessageBox.Show("IP Finder đang chạy rồi.", "IP Finder");
                    return;
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                var tracker = new Tracker();
                ThreadPool.QueueUserWorkItem(delegate
                {
                    try { Dns32.ReadCache(tracker.AddCachedName); }
                    catch (EntryPointNotFoundException) { } // hàm không công bố, có thể vắng ở bản Windows khác
                });
                using (var capture = new EtwCapture(tracker))
                {
                    string error = null;
                    try { capture.Start(); }
                    catch (Exception ex) { error = ex.Message; }
                    Application.Run(new MainForm(tracker, capture, new Lookup(), error));
                }
            }
        }
    }

    sealed class MainForm : Form
    {
        static readonly Color Bg = Color.FromArgb(22, 24, 29), Panel1 = Color.FromArgb(30, 33, 40),
            Sel = Color.FromArgb(46, 54, 70), Fg = Color.FromArgb(230, 233, 239),
            Dim = Color.FromArgb(150, 157, 170), Accent = Color.FromArgb(94, 214, 150),
            Bad = Color.FromArgb(255, 130, 120);

        // Không tự nhận các chương trình này là game dù chúng đang toàn màn hình.
        static readonly HashSet<string> NotGames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "explorer.exe", "chrome.exe", "msedge.exe", "firefox.exe", "opera.exe", "brave.exe", "coccoc.exe",
            "browser.exe", "vlc.exe", "SearchHost.exe", "StartMenuExperienceHost.exe", "ShellExperienceHost.exe",
            "LockApp.exe", "ApplicationFrameHost.exe", "TextInputHost.exe", "IPFinder.exe", "System" };

        readonly Tracker tracker;
        readonly EtwCapture capture;
        readonly Lookup lookup;
        readonly string error;
        readonly float scale;
        readonly SelectableText title, server, place, detail;
        readonly Label status;
        readonly Panel card, strip;
        readonly TextBox search;
        readonly Splitter splitter;
        readonly Font[] serverFonts = Array.ConvertAll(new[] { 24f, 19f, 15f, 12f, 9.5f },
            delegate(float x) { return new Font("Consolas", x, FontStyle.Bold); });
        readonly Button copy;
        readonly CheckBox auto, online, top;
        readonly DarkList apps, conns;
        readonly ImageList icons;
        readonly System.Windows.Forms.Timer timer;
        string selected;      // tên app đang xem
        string mainText;      // IP:port đang hiện trên thẻ lớn
        bool syncing;
        int copiedTicks, ticks;
        uint lost;

        int S(int v) { return (int)(v * scale); }

        public MainForm(Tracker t, EtwCapture c, Lookup l, string err)
        {
            tracker = t; capture = c; lookup = l; error = err;
            using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) scale = g.DpiX / 96f;
            Text = "IP Finder";
            Font = new Font("Segoe UI", 9.5f);
            BackColor = Bg; ForeColor = Fg;
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            ClientSize = new Size(Math.Min(S(1260), wa.Width - S(40)), Math.Min(S(600), wa.Height - S(60)));
            StartPosition = FormStartPosition.CenterScreen;
            Icon = MakeIcon();

            card = new Panel { Dock = DockStyle.Top, Height = S(136), BackColor = Panel1, Width = ClientSize.Width };
            int side = S(168), right = card.Width - S(16) - side;
            title = new SelectableText(Panel1, Dim);
            server = new SelectableText(Panel1, Accent) { Font = serverFonts[0] };
            place = new SelectableText(Panel1, Fg);
            detail = new SelectableText(Panel1, Dim);
            copy = new Button
            {
                Text = "Copy IP:port", FlatStyle = FlatStyle.Flat, Bounds = new Rectangle(right, S(12), side, S(34)),
                Anchor = AnchorStyles.Top | AnchorStyles.Right, BackColor = Sel, Enabled = false
            };
            copy.FlatAppearance.BorderSize = 0;
            copy.Click += delegate { CopyText(mainText); };
            auto = Check("Tự nhận game", right, S(54), side, true);
            online = Check("Tra host, quốc gia", right, S(80), side, true);
            online.CheckedChanged += delegate { lookup.Enabled = online.Checked; RefreshView(); };
            top = Check("Luôn nổi trên cùng", right, S(106), side, false);
            top.CheckedChanged += delegate { TopMost = top.Checked; };
            card.Controls.AddRange(new Control[] { copy, auto, online, top, title, server, place, detail });
            card.MouseDown += delegate { ActiveControl = null; }; // bấm ra ngoài để bỏ bôi đen

            strip = new Panel { Dock = DockStyle.Top, Height = S(42), BackColor = Bg };
            var box = new Panel { BackColor = Sel, Bounds = new Rectangle(S(14), S(6), S(460), S(30)) };
            search = new TextBox
            {
                BorderStyle = BorderStyle.None, BackColor = Sel, ForeColor = Fg,
                Bounds = new Rectangle(S(10), S(6), box.Width - S(44), S(20)),
                Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top
            };
            // Chữ gợi ý có sẵn của Windows quá mờ trên nền tối nên tự đặt nhãn.
            var hint = new Label
            {
                Text = "Tìm tên app, PID, IP, port, host, nhà mạng, quốc gia", ForeColor = Dim, AutoEllipsis = true,
                Cursor = Cursors.IBeam, Padding = Padding.Empty
            };
            // Chừa mép trái cho con trỏ nháy; chiều cao ô đổi theo phông nên phải đo lại.
            search.SizeChanged += delegate { hint.SetBounds(S(4), 0, search.ClientSize.Width - S(4), search.ClientSize.Height); };
            hint.SetBounds(S(4), 0, search.ClientSize.Width - S(4), search.ClientSize.Height);
            hint.MouseDown += delegate { search.Focus(); };
            var clear = new Label
            {
                Text = "✕", Dock = DockStyle.Right, Width = S(30), ForeColor = Dim, Visible = false,
                TextAlign = ContentAlignment.MiddleCenter, Cursor = Cursors.Hand
            };
            clear.Click += delegate { search.Clear(); search.Focus(); };
            search.TextChanged += delegate { clear.Visible = search.Text != ""; hint.Visible = !clear.Visible; RefreshView(); };
            search.Controls.Add(hint);
            box.Controls.Add(search);
            box.Controls.Add(clear);
            box.Click += delegate { search.Focus(); };
            // Viền sáng khi đang gõ, như thanh tìm kiếm của trình duyệt.
            box.Paint += delegate(object s, PaintEventArgs e)
            {
                if (!search.Focused) return;
                int line = Math.Max(2, S(2));
                using (var b = new SolidBrush(Accent))
                {
                    e.Graphics.FillRectangle(b, 0, 0, box.Width, line);
                    e.Graphics.FillRectangle(b, 0, box.Height - line, box.Width, line);
                    e.Graphics.FillRectangle(b, 0, 0, line, box.Height);
                    e.Graphics.FillRectangle(b, box.Width - line, 0, line, box.Height);
                }
            };
            box.Padding = new Padding(Math.Max(2, S(2)));
            box.Resize += delegate { box.Invalidate(); };
            search.GotFocus += delegate { box.Invalidate(); };
            search.LostFocus += delegate { box.Invalidate(); };
            strip.MouseDown += delegate { ActiveControl = null; };
            Shown += delegate { ActiveControl = null; }; // chưa bấm thì chưa sáng
            strip.Controls.Add(box);
            strip.Resize += delegate { box.Width = Math.Min(S(460), strip.Width - 2 * S(14)); };

            status = new Label
            {
                Dock = DockStyle.Bottom, Height = S(26), ForeColor = Dim, AutoEllipsis = true,
                TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(S(14), 0, 0, 0)
            };

            icons = new ImageList { ImageSize = new Size(S(20), S(26)), ColorDepth = ColorDepth.Depth32Bit };
            apps = new DarkList(Panel1, Sel, Fg, Dim, scale) { Dock = DockStyle.Left, Width = S(250), SmallImageList = icons };
            apps.Columns.Add("Ứng dụng", S(160));
            apps.Columns.Add("Tốc độ", S(84), HorizontalAlignment.Right);
            apps.SelectedIndexChanged += delegate
            {
                if (syncing || apps.SelectedItems.Count == 0) return;
                selected = (string)apps.SelectedItems[0].Tag;
                auto.Checked = false; // người dùng tự chọn thì giữ nguyên lựa chọn đó
                RefreshView();
            };

            var rowHeight = new ImageList { ImageSize = new Size(1, S(26)) };
            conns = new DarkList(Bg, Sel, Fg, Dim, scale) { Dock = DockStyle.Fill, FillColumn = 3, FillMin = 190,
                HideOrder = new[] { 9, 8, 7, 6, 2, 4, 5 }, SelectableCells = true, ShowItemToolTips = true, SmallImageList = rowHeight };
            conns.Columns.Add("IP", S(146));
            conns.Columns.Add("Port", S(58), HorizontalAlignment.Right);
            conns.Columns.Add("Loại", S(52), HorizontalAlignment.Center);
            conns.Columns.Add("Host name", S(200));
            conns.Columns.Add("Nhà mạng", S(144));
            conns.Columns.Add("Quốc gia", S(114));
            conns.Columns.Add("Gói/s", S(56), HorizontalAlignment.Right);
            conns.Columns.Add("Tải về", S(84), HorizontalAlignment.Right);
            conns.Columns.Add("Tải lên", S(84), HorizontalAlignment.Right);
            conns.Columns.Add("Lần cuối", S(80), HorizontalAlignment.Right);
            conns.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.Control && e.KeyCode == Keys.C && conns.SelectedItems.Count > 0) CopyText(conns.SelectedItems[0].Tag.ToString());
            };
            apps.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.Control && e.KeyCode == Keys.C && apps.SelectedItems.Count > 0) CopyText((string)apps.SelectedItems[0].Tag);
            };
            conns.ContextMenuStrip = MakeMenu();

            Controls.Add(conns);
            splitter = new Splitter { Dock = DockStyle.Left, Width = S(4), BackColor = Bg };
            Controls.Add(splitter);
            Controls.Add(apps);
            Controls.Add(status);
            Controls.Add(strip);
            Controls.Add(card);
            MinimumSize = SizeFromClientSize(new Size(S(300), card.Height));
            Arrange();

            timer = new System.Windows.Forms.Timer { Interval = 1000 };
            timer.Tick += delegate { OnTick(); };
            timer.Start();
            RefreshView();
        }

        // Cửa sổ càng nhỏ thì càng bớt thứ phụ, nhỏ nhất chỉ còn khung IP.
        void Arrange()
        {
            if (strip == null || splitter == null) return;
            int w = ClientSize.Width, h = ClientSize.Height;
            bool showSide = w >= S(560), showLists = h >= card.Height + S(120), showApps = showLists && w >= S(640);
            SuspendLayout();
            copy.Visible = auto.Visible = online.Visible = top.Visible = showSide;
            strip.Visible = status.Visible = conns.Visible = showLists;
            apps.Visible = splitter.Visible = showApps;
            int x = S(17), room = w - x - (showSide ? S(200) : S(10));
            title.SetBounds(x, S(14), room, 0, BoundsSpecified.Location | BoundsSpecified.Width);
            server.SetBounds(x - S(2), S(34) + (serverFonts[0].Height - server.Font.Height) / 2, room, 0, BoundsSpecified.Location | BoundsSpecified.Width);
            place.SetBounds(x, S(84), room, 0, BoundsSpecified.Location | BoundsSpecified.Width);
            detail.SetBounds(x, S(108), room, 0, BoundsSpecified.Location | BoundsSpecified.Width);
            ResumeLayout();
        }

        void ShowServer(string s)
        {
            if (server.Text != s) server.Text = s;
            Font f = Array.Find(serverFonts, delegate(Font x) { return TextRenderer.MeasureText(s, x).Width <= server.Width; })
                ?? serverFonts[serverFonts.Length - 1];
            if (server.Font != f) { server.Font = f; Arrange(); }
        }

        protected override void OnClientSizeChanged(EventArgs e)
        {
            base.OnClientSizeChanged(e);
            if (WindowState == FormWindowState.Minimized) return;
            Arrange();
            if (server != null) ShowServer(server.Text);
        }

        protected override bool ProcessCmdKey(ref Message m, Keys k)
        {
            if (k == (Keys.Control | Keys.F) && strip.Visible) { search.Focus(); search.SelectAll(); return true; }
            if (k == Keys.Escape && search.Focused)
            {
                if (search.Text == "") ActiveControl = null; else search.Clear();
                return true;
            }
            return base.ProcessCmdKey(ref m, k);
        }

        ContextMenuStrip MakeMenu()
        {
            var menu = new ContextMenuStrip();
            string[] names = { "Copy IP:port", "Copy IP", "Copy port", "Copy host name", "Copy nhà mạng", "Copy quốc gia", "Copy cả dòng" };
            int[] column = { -1, 0, 1, 3, 4, 5, -2 };
            for (int i = 0; i < names.Length; i++)
            {
                int c = column[i];
                menu.Items.Add(names[i], null, delegate { CopyText(CellText(c)); });
            }
            menu.Opening += delegate(object s, System.ComponentModel.CancelEventArgs e)
            {
                e.Cancel = conns.SelectedItems.Count == 0;
                for (int i = 0; i < column.Length; i++) menu.Items[i].Enabled = !string.IsNullOrEmpty(CellText(column[i]));
            };
            return menu;
        }

        string CellText(int column)
        {
            if (conns.SelectedItems.Count == 0) return null;
            ListViewItem it = conns.SelectedItems[0];
            if (column == -1) return it.Tag.ToString();
            if (column >= 0) return it.SubItems[column].Text;
            var all = new List<string>();
            foreach (ListViewItem.ListViewSubItem x in it.SubItems) all.Add(x.Text);
            return string.Join("\t", all.ToArray());
        }

        static string Plain(string s) { return s.Replace('đ', 'd').Replace('Đ', 'D'); }

        // Không phân biệt hoa thường và dấu: "viet nam" khớp "Việt Nam".
        static bool Has(string s, string q)
        {
            return !string.IsNullOrEmpty(s) && CultureInfo.InvariantCulture.CompareInfo.IndexOf(Plain(s), q,
                CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0;
        }

        bool AppMatches(AppInfo a, string q)
        {
            int pid;
            return Has(a.Name, q) || int.TryParse(q, out pid) && tracker.ByPid(pid) == a;
        }

        bool ConnMatches(AppInfo a, Conn c, string q)
        {
            Addr ip = c.Remote.Address;
            if (c.Remote.Port.ToString() == q || Has(c.Remote.ToString(), q) && !IsNumber(q) || Has(c.Remote.Ip, q)
                || Has(tracker.HostOf(a, ip), q)) return true;
            NetInfo n = lookup.Peek(ip);
            return n != null && (Has(n.Ptr, q) || Has(n.Org, q) || Has(n.Country, q));
        }

        static bool IsNumber(string q) { int x; return int.TryParse(q, out x); }

        bool AnyConn(AppInfo a, string q)
        {
            foreach (Conn c in a.Conns.Values) if (ConnMatches(a, c, q)) return true;
            return false;
        }

        CheckBox Check(string text, int x, int y, int width, bool on)
        {
            return new CheckBox
            {
                Text = text, Checked = on, AutoSize = false, Bounds = new Rectangle(x, y, width, S(22)),
                ForeColor = Fg, Anchor = AnchorStyles.Top | AnchorStyles.Right
            };
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            int on = 1;
            DwmSetWindowAttribute(Handle, 20, ref on, 4); // thanh tiêu đề tối
        }

        public void OnTick()
        {
            ticks++;
            tracker.Tick();
            if (auto.Checked) DetectGame();
            if (copiedTicks > 0 && --copiedTicks == 0) copy.Text = "Copy IP:port";
            if (WindowState == FormWindowState.Minimized) return; // không vẽ khi đang ẩn
            if (ticks % 5 == 0 && error == null) lost = capture.EventsLost();
            RefreshView();
        }

        // Game = cửa sổ không viền phủ kín màn hình. Nhớ lại sau khi alt-tab ra ngoài.
        void DetectGame()
        {
            IntPtr w = GetForegroundWindow();
            if (w == IntPtr.Zero || w == Handle) return;
            RECT r;
            if (!GetWindowRect(w, out r)) return;
            Rectangle b = Screen.FromHandle(w).Bounds;
            if (r.L > b.Left || r.T > b.Top || r.R < b.Right || r.B < b.Bottom) return;
            if ((GetWindowLongW(w, -16) & 0x00C00000) == 0x00C00000) return; // còn thanh tiêu đề
            int pid;
            GetWindowThreadProcessId(w, out pid);
            if (pid == 0) return;
            lock (tracker.Gate)
            {
                string name = tracker.Resolve(pid).Name;
                if (!NotGames.Contains(name)) selected = name;
            }
        }

        sealed class Row
        {
            public object Key; public string[] Text; public bool Hot, Faded; public string Icon, Tip = "";
        }

        public void RefreshView()
        {
            var appRows = new List<Row>();
            var connRows = new List<Row>();
            string mainDetail = null, mainPlace = null;
            mainText = null;
            DateTime now = DateTime.UtcNow;
            string q = Plain(search.Text.Trim()), view = selected, firstHit = null;
            bool viewHit = false;

            lock (tracker.Gate)
            {
                foreach (AppInfo a in tracker.Apps.Values)
                {
                    bool isSel = q == "" && a.Name == selected;
                    if (!isSel && (a.Conns.Count == 0 || (now - a.LastSeen).TotalMinutes > 5)) continue;
                    if (q != "")
                    {
                        if (!AppMatches(a, q) && !AnyConn(a, q)) continue;
                        if (a.Name == selected) viewHit = true;
                        if (firstHit == null || StringComparer.OrdinalIgnoreCase.Compare(a.Name, firstHit) < 0) firstHit = a.Name;
                    }
                    long rate = a.RateIn + a.RateOut;
                    appRows.Add(new Row
                    {
                        Key = a.Name, Text = new[] { a.Name, rate > 0 ? Speed(rate) : "" },
                        Faded = rate == 0, Icon = a.Path
                    });
                }

                // Đang tìm mà app đã chọn không khớp thì tạm xem kết quả đầu tiên; xóa ô tìm là quay lại.
                if (q != "" && !viewHit) view = firstHit;
                AppInfo app;
                if (view != null && tracker.Apps.TryGetValue(view, out app))
                {
                    bool all = q == "" || AppMatches(app, q);
                    var list = new List<Conn>(app.Conns.Values);
                    Conn main = app.Main;
                    list.Sort(delegate(Conn x, Conn y)
                    {
                        if (x == main || y == main) return x == y ? 0 : x == main ? -1 : 1;
                        int d = y.Score.CompareTo(x.Score);
                        return d != 0 ? d : y.LastSeen.CompareTo(x.LastSeen);
                    });
                    if (list.Count > 200) list.RemoveRange(200, list.Count - 200);
                    foreach (Conn c in list)
                    {
                        double age = (now - c.LastSeen).TotalSeconds;
                        if (!all && c != main && !ConnMatches(app, c, q)) continue;
                        NetInfo n = lookup.Get(c.Remote.Address);
                        string host = tracker.HostOf(app, c.Remote.Address);
                        if (host == null && n != null && !string.IsNullOrEmpty(n.Ptr)) host = "~ " + n.Ptr;
                        string org = n == null ? "" : n.Org ?? "…", land = n == null ? "" : n.Country ?? "…";
                        string about = Join("   •   ", host, org, land);
                        if (c == main) mainPlace = about;
                        if (!all && !ConnMatches(app, c, q)) continue; // server chính vẫn hiện trên thẻ lớn
                        connRows.Add(new Row
                        {
                            Key = c.Remote, Hot = c == main, Faded = age > 5, Tip = Join("\n", c.Remote.ToString(), host, org, land),
                            Text = new[] { c.Remote.Ip, c.Remote.Port.ToString(), c.Remote.Udp ? "UDP" : "TCP",
                                host ?? "", org, land,
                                c.PacketRate.ToString(), Speed(c.RateIn), Speed(c.RateOut), Ago(age) }
                        });
                    }
                    if (main != null)
                    {
                        mainText = main.Remote.ToString();
                        double age = (now - main.LastSeen).TotalSeconds;
                        mainDetail = (main.Remote.Udp ? "UDP" : "TCP") + "   •   " + main.PacketRate + " gói/s   •   ↓ "
                            + Speed(main.RateIn) + "   ↑ " + Speed(main.RateOut)
                            + (age > 5 ? "   •   không còn dữ liệu, " + Ago(age) + " trước" : "");
                    }
                }
            }
            appRows.Sort(delegate(Row x, Row y)
            {
                return StringComparer.OrdinalIgnoreCase.Compare(x.Key, y.Key);
            });

            bool noHit = q != "" && view == null;
            title.Show(noHit ? "Không có kết quả cho \"" + search.Text.Trim() + "\""
                : view == null ? "Mở game toàn màn hình, hoặc chọn ứng dụng ở danh sách bên trái"
                : "Server của " + view + (auto.Checked && view == selected ? "  (tự nhận)" : ""), false);
            server.ForeColor = mainText != null ? Accent : Dim;
            ShowServer(mainText ?? (noHit ? "Không tìm thấy" : view == null ? "Chưa chọn app" : "Đang chờ dữ liệu…"));
            place.Show(mainPlace ?? "", false);
            detail.Show(mainDetail ?? "", true);
            copy.Enabled = mainText != null;

            if (error != null)
            {
                status.ForeColor = Bad;
                status.Text = "Không bắt được dữ liệu mạng: " + error + " Hãy chạy app bằng quyền Administrator.";
            }
            else status.Text = "Kéo chuột trên ô để bôi đen, Ctrl+C để copy   •   ~ là tên tra ngược từ IP"
                + (online.Checked && lookup.Error != null ? "   •   Chưa tra được quốc gia: " + lookup.Error : "")
                + (lost > 0 ? "   •   Hệ thống quá tải, đã sót " + lost + " sự kiện" : "");

            Sync(apps, appRows, view);
            Sync(conns, connRows, null);
        }

        // Cập nhật tại chỗ để không nháy và không mất vị trí cuộn.
        void Sync(DarkList lv, List<Row> rows, string select)
        {
            syncing = true;
            lv.BeginUpdate();
            object keep = select;
            if (keep == null && lv.SelectedItems.Count > 0) keep = lv.SelectedItems[0].Tag;
            while (lv.Items.Count > rows.Count) lv.Items.RemoveAt(lv.Items.Count - 1);
            for (int i = 0; i < rows.Count; i++)
            {
                Row r = rows[i];
                if (i == lv.Items.Count) lv.Items.Add(new ListViewItem(new string[r.Text.Length]));
                ListViewItem it = lv.Items[i];
                it.Tag = r.Key;
                for (int k = 0; k < r.Text.Length; k++)
                    if (it.SubItems[k].Text != r.Text[k]) it.SubItems[k].Text = r.Text[k];
                if (it.ToolTipText != r.Tip) it.ToolTipText = r.Tip;
                Color col = r.Hot ? Accent : r.Faded ? Dim : Fg;
                if (it.ForeColor != col) it.ForeColor = col;
                if (r.Icon != null) { string k = IconKey(r.Icon); if (it.ImageKey != k) it.ImageKey = k; }
                else if (it.ImageKey != "") it.ImageKey = "";
                bool want = keep != null && keep.Equals(r.Key);
                if (it.Selected != want) it.Selected = want;
            }
            lv.EndUpdate();
            lv.FitColumns();
            syncing = false;
        }

        string IconKey(string path)
        {
            if (!icons.Images.ContainsKey(path))
            {
                var bmp = new Bitmap(icons.ImageSize.Width, icons.ImageSize.Height);
                try
                {
                    using (Icon ic = Icon.ExtractAssociatedIcon(path))
                    using (Bitmap src = ic.ToBitmap())
                    using (Graphics g = Graphics.FromImage(bmp))
                    {
                        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                        int s = S(18);
                        g.DrawImage(src, (bmp.Width - s) / 2, (bmp.Height - s) / 2, s, s);
                    }
                }
                catch { /* không lấy được icon thì để trống */ }
                icons.Images.Add(path, bmp);
            }
            return path;
        }

        void CopyText(string s)
        {
            if (string.IsNullOrEmpty(s)) return;
            try { Clipboard.SetText(s); copy.Text = "Đã copy"; }
            catch (ExternalException) { copy.Text = "Copy lỗi, thử lại"; }
            copiedTicks = 2;
        }

        static string Speed(long b)
        {
            if (b < 1024) return b + " B/s";
            if (b < 1024 * 1024) return (b / 1024.0).ToString("0.0") + " KB/s";
            return (b / 1048576.0).ToString("0.0") + " MB/s";
        }

        static string Ago(double s)
        {
            if (s < 3) return "vừa xong";
            return s < 60 ? (int)s + " giây" : (int)(s / 60) + " phút";
        }

        static string Join(string sep, params string[] parts)
        {
            return string.Join(sep, Array.FindAll(parts, delegate(string x) { return !string.IsNullOrEmpty(x) && x != "…"; }));
        }

        static Icon MakeIcon()
        {
            using (var bmp = new Bitmap(32, 32))
            using (Graphics g = Graphics.FromImage(bmp))
            using (var pen = new Pen(Accent, 3))
            using (var br = new SolidBrush(Accent))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.DrawEllipse(pen, 3, 3, 26, 26);
                g.FillEllipse(br, 11, 11, 10, 10);
                return Icon.FromHandle(bmp.GetHicon());
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        struct RECT { public int L, T, R, B; }
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr w, out RECT r);
        [DllImport("user32.dll")] static extern int GetWindowLongW(IntPtr w, int i);
        [DllImport("user32.dll")] static extern int GetWindowThreadProcessId(IntPtr w, out int pid);
        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr w, int a, ref int v, int n);
    }
}
