using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace IpFinder
{
    // Trông như nhãn nhưng bôi đen và Ctrl+C được.
    class SelectableText : TextBox
    {
        public SelectableText(Color back, Color fore)
        {
            ReadOnly = true; BorderStyle = BorderStyle.None; TabStop = false;
            BackColor = back; ForeColor = fore;
        }

        // Giữ nguyên phần đang bôi đen: chỉ gán khi nội dung đổi, hoặc hoãn lại nếu số liệu nhảy liên tục.
        public void Show(string s, bool holdWhileSelecting)
        {
            if (Text == s || holdWhileSelecting && Focused && SelectionLength > 0) return;
            Text = s;
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            SendMessage(Handle, 0xD3, (IntPtr)3, IntPtr.Zero); // EM_SETMARGINS = 0
        }

        protected override bool ProcessCmdKey(ref Message m, Keys k)
        {
            if (k == (Keys.Control | Keys.A)) { SelectAll(); return true; }
            // Chưa bôi đen gì thì Ctrl+C copy cả ô.
            if (k == (Keys.Control | Keys.C) && SelectionLength == 0) SelectAll();
            return base.ProcessCmdKey(ref m, k);
        }

        [DllImport("user32.dll")]
        protected static extern IntPtr SendMessage(IntPtr w, int msg, IntPtr wp, IntPtr lp);
    }

    sealed class DarkList : ListView
    {
        readonly Color back, sel, dim;
        readonly float scale;
        public int FillColumn;            // cột giãn theo bề ngang cửa sổ
        public int FillMin = 60;          // cột giãn hẹp hơn mức này thì ẩn bớt cột khác
        public int[] HideOrder = new int[0]; // cột kém quan trọng bị ẩn trước
        public bool SelectableCells;
        int[] widths;                     // bề ngang mong muốn, kể cả của cột đang ẩn
        bool darkScroll, fitting;

        SelectableText cell;              // phủ lên ô đang bôi đen
        object cellKey;
        int cellColumn;

        public DarkList(Color back, Color sel, Color fore, Color dim, float scale)
        {
            this.scale = scale;
            this.back = back; this.sel = sel; this.dim = dim;
            BackColor = back; ForeColor = fore;
            View = View.Details; FullRowSelect = true; MultiSelect = false; HideSelection = false;
            BorderStyle = BorderStyle.None; HeaderStyle = ColumnHeaderStyle.Nonclickable;
            OwnerDraw = true; DoubleBuffered = true;
        }

        protected override CreateParams CreateParams
        {
            get { CreateParams p = base.CreateParams; p.Style |= 0x02000000; return p; } // WS_CLIPCHILDREN
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            SetWindowTheme(Handle, "DarkMode_CFD", null);
            darkScroll = false;
            // Không có dòng này thì chú thích nằm khuất sau cửa sổ khi bật "Luôn nổi trên cùng".
            IntPtr tip = SendMessage(Handle, 0x104E, IntPtr.Zero, IntPtr.Zero); // LVM_GETTOOLTIPS
            if (tip != IntPtr.Zero) SetWindowPos(tip, (IntPtr)(-1), 0, 0, 0, 0, 0x13);
        }

        // Vừa khít bề ngang: ẩn bớt cột phụ khi hẹp, phần còn lại dành cho cột giãn.
        public void FitColumns()
        {
            if (fitting || Columns.Count <= FillColumn) return;
            fitting = true;
            if (widths == null)
            {
                widths = new int[Columns.Count];
                for (int i = 0; i < widths.Length; i++) widths[i] = Columns[i].Width;
            }
            var w = (int[])widths.Clone();
            w[FillColumn] = 0;
            int others = 0;
            foreach (int x in w) others += x;
            foreach (int i in HideOrder)
            {
                if (others + FillMin * scale <= ClientSize.Width) break;
                others -= w[i];
                w[i] = 0;
            }
            w[FillColumn] = Math.Max((int)(40 * scale), ClientSize.Width - others);
            // Thu hẹp trước, nới rộng sau để thanh cuộn ngang không chớp hiện.
            for (int i = 0; i < w.Length; i++) if (w[i] < Columns[i].Width) Columns[i].Width = w[i];
            for (int i = 0; i < w.Length; i++) if (w[i] > Columns[i].Width) Columns[i].Width = w[i];

            // Theme Explorer có thanh cuộn tối nhưng kẻ vạch dọc ở vùng trống, nên chỉ dùng khi cần cuộn.
            if (IsHandleCreated)
            {
                bool need = Items.Count > 0 && (Items.Count + 1) * GetItemRect(0).Height > ClientSize.Height;
                if (need != darkScroll)
                {
                    darkScroll = need;
                    SetWindowTheme(Handle, need ? "DarkMode_Explorer" : "DarkMode_CFD", null);
                }
            }
            fitting = false;
            PlaceCell();
        }

        protected override void OnColumnWidthChanged(ColumnWidthChangedEventArgs e)
        {
            base.OnColumnWidthChanged(e);
            // Người dùng tự kéo cột thì nhớ bề ngang đó.
            if (!fitting && widths != null && Columns[e.ColumnIndex].Width > 0)
                widths[e.ColumnIndex] = Columns[e.ColumnIndex].Width;
        }

        protected override void OnClientSizeChanged(EventArgs e)
        {
            base.OnClientSizeChanged(e);
            FitColumns();
        }

        protected override void WndProc(ref Message m)
        {
            // Cột luôn vừa bề ngang nên bỏ hẳn thanh cuộn ngang (Windows hay để sót lại một vạch trắng).
            if (m.Msg == 0x83) // WM_NCCALCSIZE
            {
                int style = GetWindowLongW(Handle, -16);
                if ((style & 0x100000) != 0) SetWindowLongW(Handle, -16, style & ~0x100000);
            }
            if (m.Msg == 0x201 && SelectableCells && OpenCell(m.LParam)) return;       // WM_LBUTTONDOWN
            if (m.Msg == 0x115 || m.Msg == 0x20A || m.Msg == 0x204) CloseCell();       // cuộn, chuột phải
            base.WndProc(ref m);
        }

        // Bấm vào ô nào thì phủ một ô chữ lên đó rồi chuyển luôn cú bấm sang, nên kéo để bôi đen được ngay.
        bool OpenCell(IntPtr lp)
        {
            var p = new Point((short)((long)lp & 0xFFFF), (short)((long)lp >> 16 & 0xFFFF));
            ListViewHitTestInfo h = HitTest(p);
            int col = h.Item == null || h.SubItem == null ? -1 : h.Item.SubItems.IndexOf(h.SubItem);
            if (col < 0 || h.SubItem.Text == "") { CloseCell(); return false; }
            if (cell == null)
            {
                cell = new SelectableText(sel, ForeColor) { Visible = false };
                cell.Leave += delegate { CloseCell(); };
                cell.MouseUp += delegate { if (cell.SelectionLength == 0) cell.SelectAll(); };
                cell.MouseWheel += delegate { CloseCell(); };
                cell.KeyDown += delegate(object s, KeyEventArgs e) { if (e.KeyCode == Keys.Escape) { CloseCell(); Focus(); } };
                Controls.Add(cell);
            }
            h.Item.Selected = true;
            cellKey = h.Item.Tag; cellColumn = col;
            cell.TextAlign = Columns[col].TextAlign;
            cell.Text = h.SubItem.Text;
            cell.ForeColor = h.Item.ForeColor;
            PlaceCell();
            cell.Visible = true;
            cell.Focus();
            int x = Math.Max(0, p.X - cell.Left), y = Math.Max(0, Math.Min(cell.Height - 1, p.Y - cell.Top));
            SendMessage(cell.Handle, 0x201, (IntPtr)1, (IntPtr)(y << 16 | x));
            return true;
        }

        public void CloseCell()
        {
            if (cellKey == null) return;
            cellKey = null;
            cell.Visible = false;
        }

        // Danh sách sắp xếp lại mỗi giây nên ô chữ phải đi theo đúng dòng của nó.
        public void PlaceCell()
        {
            if (cellKey == null) return;
            ListViewItem it = null;
            foreach (ListViewItem x in Items) if (cellKey.Equals(x.Tag)) { it = x; break; }
            if (it == null || Columns[cellColumn].Width == 0) { CloseCell(); return; }

            Rectangle r = it.SubItems[cellColumn].Bounds;
            if (cellColumn == 0) r.Width = Columns[0].Width;
            int left = r.Left + Gap + 3 + (cellColumn == 0 ? Edge : 0), right = r.Right - Gap - 3;
            int full = TextRenderer.MeasureText(cell.Text, Font).Width + 4;
            if (full > right - left)
            {
                // Chữ dài bị cắt: nới ô ra để đọc được toàn bộ.
                right = Math.Min(ClientSize.Width - Gap, left + full);
                left = Math.Max(Gap, Math.Min(left, right - full));
            }
            var b = new Rectangle(left, r.Top + (r.Height - cell.Height) / 2, right - left, cell.Height);
            if (cell.Bounds != b) cell.Bounds = b;
        }

        protected override void OnDrawColumnHeader(DrawListViewColumnHeaderEventArgs e)
        {
            using (var b = new SolidBrush(back)) e.Graphics.FillRectangle(b, e.Bounds);
            DrawCell(e.Graphics, e.Header.Text, e.Bounds, dim, e.Header.TextAlign, e.ColumnIndex == 0 ? Edge : 0);
        }

        protected override void OnDrawItem(DrawListViewItemEventArgs e) { }

        protected override void OnDrawSubItem(DrawListViewSubItemEventArgs e)
        {
            Rectangle r = e.Bounds;
            using (var b = new SolidBrush(e.Item.Selected ? sel : back)) e.Graphics.FillRectangle(b, r);
            int pad = e.ColumnIndex == 0 ? Edge : 0;
            if (e.ColumnIndex == 0 && SmallImageList != null && SmallImageList.ImageSize.Width > 1)
            {
                int i = SmallImageList.Images.IndexOfKey(e.Item.ImageKey);
                if (i >= 0) SmallImageList.Draw(e.Graphics, r.Left + Gap + pad, r.Top + (r.Height - SmallImageList.ImageSize.Height) / 2, i);
                pad += SmallImageList.ImageSize.Width + Gap;
            }
            DrawCell(e.Graphics, e.SubItem.Text, r, e.Item.ForeColor, e.Header.TextAlign, pad);
        }

        int Gap { get { return (int)(6 * scale); } }
        int Edge { get { return (int)(8 * scale); } } // cột đầu thẳng lề với phần tiêu đề phía trên

        void DrawCell(Graphics g, string s, Rectangle r, Color c, HorizontalAlignment al, int pad)
        {
            r = new Rectangle(r.Left + Gap + pad, r.Top, r.Width - 2 * Gap - pad, r.Height);
            if (r.Width <= 0) return;
            TextFormatFlags f = TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis
                | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
            if (al == HorizontalAlignment.Right) f |= TextFormatFlags.Right;
            if (al == HorizontalAlignment.Center) f |= TextFormatFlags.HorizontalCenter;
            TextRenderer.DrawText(g, s, Font, r, c, f);
        }

        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
        static extern int SetWindowTheme(IntPtr w, string app, string id);
        [DllImport("user32.dll")]
        static extern IntPtr SendMessage(IntPtr w, int msg, IntPtr wp, IntPtr lp);
        [DllImport("user32.dll")]
        static extern int GetWindowLongW(IntPtr w, int i);
        [DllImport("user32.dll")]
        static extern int SetWindowLongW(IntPtr w, int i, int v);
        [DllImport("user32.dll")]
        static extern bool SetWindowPos(IntPtr w, IntPtr after, int x, int y, int cx, int cy, uint flags);
    }
}
