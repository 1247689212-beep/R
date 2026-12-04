using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Rhino.Geometry;

namespace WoodNest
{
    internal sealed class NestWizard : Form
    {
        private static readonly Color Ink = Color.FromArgb(26, 48, 61);
        private static readonly Color Accent = Color.FromArgb(13, 105, 103);
        private readonly GeometryBase[] selection;
        private readonly NestInput input;
        private readonly double mm;
        private readonly Label heading = new Label { Dock = DockStyle.Top, Height = 42, TextAlign = ContentAlignment.MiddleLeft };
        private readonly Panel body = new Panel { Dock = DockStyle.Fill };
        private readonly FlowLayoutPanel actions = new FlowLayoutPanel
            { Dock = DockStyle.Bottom, Height = 55, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(0, 7, 0, 0) };
        private readonly ComboBox board = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 220 };
        private readonly NumericUpDown spacing = new NumericUpDown
            { Name = "PartGap", Width = 108, DecimalPlaces = 2, Increment = 0.05M, Minimum = 1.5M, Maximum = 2, Value = 2 };
        private readonly NumericUpDown margin = new NumericUpDown
            { Name = "SheetMargin", Width = 108, DecimalPlaces = 2, Minimum = 6, Maximum = 6, Value = 6, Enabled = false };
        private readonly CheckBox holes = new CheckBox { Text = "把同高度的内包含闭合曲线作为孔", Checked = true, AutoSize = true };
        private Part[] parts;
        private bool busy;
        private CancellationTokenSource stop;
        internal readonly Dictionary<int, string> Rejected = new Dictionary<int, string>();

        private sealed class BoardSize
        {
            internal readonly double Width, Height;

            internal BoardSize(double width, double height) { Width = width; Height = height; }
            public override string ToString() { return SizeText(Width, Height) + " mm"; }
        }

        private static string SizeText(double width, double height)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0:0.###} × {1:0.###}", width, height);
        }

        internal Layout ResultLayout { get; private set; }
        internal long InventoryMilliseconds { get; private set; }

        internal NestWizard(GeometryBase[] selection, double mm, NestInput input = null)
        {
            this.selection = selection;
            this.mm = mm;
            this.input = input;
            Text = "WoodNest · 木板套料";
            Font = new Font("Microsoft YaHei UI", 10);
            ForeColor = Ink;
            BackColor = Color.FromArgb(244, 247, 248);
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(880, 570);
            MinimumSize = new Size(740, 500);
            AutoScaleMode = AutoScaleMode.Dpi;
            Padding = new Padding(22, 12, 22, 0);
            heading.Font = new Font(Font.FontFamily, 16, FontStyle.Bold);
            Controls.Add(body);
            Controls.Add(actions);
            Controls.Add(heading);
            board.Items.AddRange(new object[] { new BoardSize(FlatBoards.FrameWidth, FlatBoards.FrameHeight), new BoardSize(300, 225),
                new BoardSize(150, 225), new BoardSize(150, 112.5) });
            board.SelectedIndex = 0;
            var preferences = WoodNestPlugin.Preferences;
            if (input != null && preferences != null)
            {
                board.SelectedIndex = Math.Max(0, Math.Min(board.Items.Count - 1, preferences.GetInteger("Board", 0)));
                spacing.Value = (decimal)Math.Max((double)spacing.Minimum, Math.Min((double)spacing.Maximum, preferences.GetDouble("Gap", 2)));
            }
            holes.CheckedChanged += (s, e) => InventoryPage();
            FormClosing += (s, e) =>
            {
                if (!busy) return;
                if (stop != null) stop.Cancel();
                e.Cancel = true;
            };
            if (input == null) InventoryPage();
            else Shown += (s, e) => InventoryPage();
        }

        private void Page(string title)
        {
            heading.Text = title;
            while (body.Controls.Count > 0) body.Controls[0].Dispose();
            while (actions.Controls.Count > 0) actions.Controls[0].Dispose();
        }

        private Button Action(string label, Action invoke, bool primary = false)
        {
            var button = new Button { Text = label, Height = 34, AutoSize = true, MinimumSize = new Size(90, 34),
                FlatStyle = FlatStyle.Flat, BackColor = primary ? Accent : Color.White,
                ForeColor = primary ? Color.White : Ink, Margin = new Padding(8, 0, 0, 0) };
            button.FlatAppearance.BorderColor = primary ? Accent : Color.FromArgb(191, 204, 209);
            button.Click += (s, e) => invoke();
            actions.Controls.Add(button);
            return button;
        }

        private void InventoryPage()
        {
            if (busy) return;
            if (holes.Parent != null) holes.Parent.Controls.Remove(holes);
            Page("1 / 3　零件清单");
            ResultLayout = null;
            ReleaseParts();
            Rejected.Clear();
            var footer = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.TopDown,
                Height = 74, WrapContents = false, Padding = new Padding(0, 7, 0, 0) };
            footer.Controls.Add(holes);
            var read = Stopwatch.StartNew();
            try
            {
                if (selection.Length == 0) throw new InvalidOperationException("请选择已铺平零件或闭合切割轮廓。");
                bool infer = holes.Checked;
                if (input == null) parts = Inventory.ReadTolerant(selection, mm, infer, Rejected);
                else
                {
                    var copies = new GeometryBase[selection.Length];
                    busy = true;
                    heading.Text = "1 / 3　正在检查轮廓…";
                    try
                    {
                        for (int i = 0; i < copies.Length; i++)
                            try { copies[i] = selection[i].Duplicate(); }
                            catch (Exception ex)
                            {
                                if (!(ex is ArgumentException) && !(ex is InvalidOperationException)) throw;
                                Rejected[i + 1] = ex.Message;
                            }
                        parts = input.Read(copies, mm, infer, Rejected);
                    }
                    finally
                    {
                        foreach (var copy in copies) if (copy != null) copy.Dispose();
                        busy = false;
                        heading.Text = "1 / 3　零件清单";
                    }
                }
                int skipped = input == null ? 0 : input.Attach(parts, mm);
                InventoryMilliseconds = read.ElapsedMilliseconds;
                var types = parts.GroupBy(p => p.Type).ToArray();
                var table = Table();
                Columns(table, "类型", "零件数", "首件外接尺寸 (mm)");
                foreach (var group in types)
                {
                    var p = group.First();
                    table.Rows.Add(p.Type, group.Count(), string.Format("{0:0.##} × {1:0.##}", p.Box.Max.X, p.Box.Max.Y));
                }
                foreach (var issue in Rejected.OrderBy(item => item.Key))
                {
                    int index = table.Rows.Add("待查 " + issue.Key, "", issue.Value);
                    table.Rows[index].DefaultCellStyle.ForeColor = Color.Firebrick;
                }
                var canvas = new Preview();
                table.SelectionChanged += (s, e) =>
                {
                    int i = table.CurrentCell == null ? 0 : table.CurrentCell.RowIndex;
                    canvas.ShowPart(i >= 0 && i < types.Length ? types[i].First() : null);
                };
                if (types.Length > 0) canvas.ShowPart(types[0].First());
                body.Controls.Add(Split(table, canvas));
                string summary = string.Format("已选 {0} 个对象，识别 {1} 件、{2} 种零件。",
                    input == null ? selection.Length : input.Selected, parts.Length, types.Length);
                int marks = parts.Sum(p => p.Marks.Count);
                if (marks > 0) summary += " 随件压痕 " + marks + " 条。";
                if (skipped > 0) summary += " 未确认归属或位置的压痕 " + skipped + " 条保留在原处。";
                if (Rejected.Count > 0) summary += " 跳过 " + Rejected.Count + " 个待查对象。";
                footer.Controls.Add(LabelText(summary));
                if (parts.Length > 0) Action("下一步", SettingsPage, true);
            }
            catch (Exception ex)
            {
                body.Controls.Add(new Label { Text = ex.Message, Dock = DockStyle.Fill, Padding = new Padding(0, 14, 0, 0) });
            }
            body.Controls.Add(footer);
            Action("取消", () => Close());
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) ReleaseParts();
            base.Dispose(disposing);
        }

        private void ReleaseParts()
        {
            if (parts == null) return;
            foreach (var part in parts)
            {
                foreach (var loop in part.Loops) loop.Dispose();
                foreach (var mark in part.Marks) mark.Curve.Dispose();
            }
            parts = null;
        }

        private void SettingsPage()
        {
            DetachSettings();
            Page("2 / 3　木板与间距");
            var form = new TableLayoutPanel { ColumnCount = 2, Dock = DockStyle.Top, AutoSize = true,
                BackColor = Color.White, Padding = new Padding(18) };
            form.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 165));
            form.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            form.Controls.Add(LabelText("木板规格（宽 × 高）"), 0, 0);
            form.Controls.Add(board, 1, 0);
            form.Controls.Add(LabelText("零件间距（mm）"), 0, 1);
            form.Controls.Add(spacing, 1, 1);
            form.Controls.Add(LabelText("板边留量"), 0, 2);
            form.Controls.Add(margin, 1, 2);
            form.Controls.Add(LabelText("所需木板"), 0, 3);
            form.Controls.Add(LabelText("按所选规格自动增加"), 1, 3);
            form.Controls.Add(LabelText("零件方向"), 0, 4);
            form.Controls.Add(LabelText("默认尝试四个正交方向，优化时可尝试八个方向"), 1, 4);
            body.Controls.Add(form);
            Action("开始套料", () => Solve(false), true);
            Action("上一步", () => { DetachSettings(); InventoryPage(); });
            Action("取消", () => Close());
        }

        private void DetachSettings()
        {
            if (board.Parent != null) board.Parent.Controls.Remove(board);
            if (spacing.Parent != null) spacing.Parent.Controls.Remove(spacing);
            if (margin.Parent != null) margin.Parent.Controls.Remove(margin);
        }

        private async void Solve(bool optimize)
        {
            var size = (BoardSize)board.SelectedItem;
            double gap = (double)spacing.Value;
            double inset = (double)margin.Value;
            var previous = optimize ? ResultLayout : null;
            busy = true;
            body.Enabled = false;
            foreach (Control child in actions.Controls) child.Enabled = false;
            stop = new CancellationTokenSource();
            var stopButton = Action("停止搜索", () =>
            {
                stop.Cancel();
                heading.Text = "正在收尾，保留已校验方案…";
            });
            UseWaitCursor = true;
            heading.Text = optimize ? "3 / 3　正在优化排版…" : "2 / 3　正在套料…";
            string status = "";
            bool solved = false;
            try
            {
                var token = stop.Token;
                ResultLayout = await Task.Run(() => input == null ? Nesting.SolveBounded(parts, size.Width, size.Height, gap, previous, optimize, token) :
                    Nesting.SolveStock(parts, size.Width, size.Height, gap, inset, previous, optimize, token));
                solved = true;
                status = ResultLayout.Interrupted ? "搜索已停止，显示本轮已通过校验的方案。" :
                    optimize ? (ReferenceEquals(ResultLayout, previous) ? "已保留当前方案。" : "已更新优化方案。") : "";
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                UseWaitCursor = busy = false;
                stop.Dispose();
                stop = null;
                stopButton.Dispose();
                foreach (Control child in actions.Controls) child.Enabled = true;
                body.Enabled = true;
            }
            if (optimize || solved)
            {
                DetachSettings();
                ResultsPage(status);
            }
            else SettingsPage();
        }

        private void ResultsPage(string status)
        {
            Page("3 / 3　面板使用情况");
            var layout = ResultLayout;
            var table = Table();
            Columns(table, "板号", "尺寸 (mm)", "板面积 (mm²)", "零件数", "净零件面积 (mm²)", "利用率");
            double total = layout.Width * layout.Height;
            for (int i = 0; i < layout.Sheets; i++)
            {
                var items = layout.OnSheet(i);
                double area = items.Sum(p => p.Part.Area);
                table.Rows.Add(i + 1, SizeText(layout.Width, layout.Height), total, items.Length,
                    area.ToString("0.##"), (area / total).ToString("P2"));
            }
            var canvas = new Preview();
            table.SelectionChanged += (s, e) =>
                canvas.ShowSheet(layout, table.CurrentCell == null ? 0 : table.CurrentCell.RowIndex);
            canvas.ShowSheet(layout, 0);
            body.Controls.Add(Split(table, canvas));
            string summary = string.Format("{0} 张板 · 排入 {1} / {2} 件", layout.Sheets, layout.Placed.Length, parts.Length);
            summary += Environment.NewLine + string.Format("读件 {0} ms · 搜索 {1} ms · 精确复核 {2} ms（计入搜索）",
                InventoryMilliseconds, layout.SearchMilliseconds, layout.VerificationMilliseconds);
            if (layout.Unplaced.Length > 0)
                summary += " · 未排入编号 " + string.Join("、", layout.Unplaced.Select(p => p.Number));
            foreach (var issue in layout.Unplaced.Where(part => part.SearchIssue != null).GroupBy(part => part.SearchIssue))
                summary += Environment.NewLine + string.Join("、", issue.Select(part => part.Number)) + "　" + issue.Key;
            var details = new TextBox { Dock = DockStyle.Bottom, ReadOnly = true, Multiline = true,
                Height = 65, ScrollBars = ScrollBars.Vertical, BorderStyle = BorderStyle.None,
                BackColor = BackColor, Text = summary + (status.Length > 0 ? Environment.NewLine + status : "") };
            body.Controls.Add(details);
            var write = Action("写入 Rhino", () =>
            {
                if (layout.Unplaced.Length > 0 && MessageBox.Show(this,
                    "还有 " + layout.Unplaced.Length + " 件未排入。写入当前已排入的零件？",
                    Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK) return;
                var preferences = WoodNestPlugin.Preferences;
                if (input != null && preferences != null)
                {
                    preferences.SetInteger("Board", board.SelectedIndex);
                    preferences.SetDouble("Gap", (double)spacing.Value);
                    preferences.SetDouble("Margin", (double)margin.Value);
                }
                DialogResult = DialogResult.OK;
            }, true);
            write.Enabled = layout.Sheets > 0;
            Action("优化排版", () => Solve(true));
            Action("调整参数", () => { ResultLayout = null; SettingsPage(); });
            Action("取消", () => Close());
        }

        private static Label LabelText(string text)
        {
            return new Label { AutoSize = true, Text = text, Margin = new Padding(3, 8, 3, 7) };
        }

        private static DataGridView Table()
        {
            return new DataGridView { Dock = DockStyle.Fill, BackgroundColor = Color.White,
                BorderStyle = BorderStyle.None, RowHeadersVisible = false, ReadOnly = true, MultiSelect = false,
                AllowUserToAddRows = false, AllowUserToDeleteRows = false, AllowUserToResizeRows = false,
                AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize };
        }

        private static void Columns(DataGridView table, params string[] labels)
        {
            foreach (string label in labels)
                table.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = label, SortMode = DataGridViewColumnSortMode.NotSortable });
        }

        private static Control Split(Control table, Control preview)
        {
            var split = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1 };
            split.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 58));
            split.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 42));
            split.Controls.Add(table, 0, 0);
            split.Controls.Add(preview, 1, 0);
            return split;
        }

        private sealed class Preview : Control
        {
            private Part part;
            private Layout layout;
            private int sheet;

            internal Preview() { Dock = DockStyle.Fill; DoubleBuffered = true; ResizeRedraw = true; }
            internal void ShowPart(Part value) { part = value; Invalidate(); }
            internal void ShowSheet(Layout value, int index) { layout = value; sheet = index; Invalidate(); }

            protected override void OnPaint(PaintEventArgs e)
            {
                base.OnPaint(e);
                if (part == null && (layout == null || layout.Sheets == 0)) return;
                double width = part != null ? part.Box.Max.X : layout.Width;
                double height = part != null ? part.Box.Max.Y : layout.Height;
                double scale = Math.Min((ClientSize.Width - 34) / width, (ClientSize.Height - 34) / height);
                if (scale <= 0) return;
                var g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                float x = (float)((ClientSize.Width - width * scale) / 2), y = (float)((ClientSize.Height - height * scale) / 2);
                Func<Point3d, PointF> screen = p => new PointF(x + (float)(p.X * scale), y + (float)((height - p.Y) * scale));
                using (var pen = new Pen(Accent, 1.4f))
                using (var fill = new SolidBrush(Color.FromArgb(144, 205, 191)))
                {
                    if (part != null) DrawPart(part, Transform.Identity, g, pen, fill, screen);
                    else
                    {
                        g.FillRectangle(Brushes.White, x, y, (float)(width * scale), (float)(height * scale));
                        g.DrawRectangle(Pens.SlateGray, x, y, (float)(width * scale), (float)(height * scale));
                        using (var trim = new Pen(Color.LightSlateGray) { DashStyle = DashStyle.Dash })
                            g.DrawRectangle(trim, x + (float)(Nesting.Left * scale), y + (float)(Nesting.Bottom * scale),
                                (float)((width - 2 * Nesting.Left) * scale), (float)((height - 2 * Nesting.Bottom) * scale));
                        foreach (var p in layout.OnSheet(sheet))
                            DrawPart(p.Part, p.Transform, g, pen, fill, screen);
                    }
                }
            }

            private static void DrawPart(Part part, Transform transform, Graphics g, Pen pen, Brush fill,
                Func<Point3d, PointF> screen)
            {
                using (var path = new GraphicsPath(FillMode.Alternate))
                {
                    foreach (var loop in part.Polygons)
                        path.AddPolygon(loop.Select(point => { point.Transform(transform); return screen(point); }).ToArray());
                    g.FillPath(fill, path);
                    g.DrawPath(pen, path);
                }
                foreach (var mark in part.Marks)
                {
                    if (mark.Preview == null || mark.Preview.Length < 2) continue;
                    using (var stroke = new Pen(mark.Color, 1))
                        g.DrawLines(stroke, mark.Preview.Select(point =>
                        {
                            point.Transform(transform);
                            return screen(point);
                        }).ToArray());
                }
            }
        }
    }
}
