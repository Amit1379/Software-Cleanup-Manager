using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace InstalledSoftwareManager
{
    /// <summary>Unelevated browser. Never runs an uninstaller itself; it asks the elevated broker (UAC) to.</summary>
    internal sealed class MainForm : Form
    {
        public const int MaxBatch = 50;

        // ---- controls ----
        readonly Theme.Band header = new Theme.Band(Theme.HeaderBand);
        readonly Panel dryBanner = new Panel();
        readonly Label dryText = new Label();
        readonly DataGridView grid = new DataGridView();
        readonly TextBox search = new TextBox();
        readonly ComboBox filter = new ComboBox();
        readonly Button btnRefresh = Theme.Make("Refresh", Theme.Secondary);
        readonly Button btnUninstall = Theme.Make("Clean uninstall…", Theme.Primary, 170);
        readonly Button btnForce = Theme.Make("Force remove…", Theme.Secondary);
        readonly Button btnOrphans = Theme.Make("Find leftovers…", Theme.Secondary);
        readonly Button btnEmptyQ = Theme.Make("Quarantine…", Theme.Secondary);
        readonly Button btnMore = Theme.Make("More ▾", Theme.Secondary);
        readonly CheckBox chkSilent = new CheckBox();
        readonly CheckBox chkCleanup = new CheckBox();
        readonly CheckBox chkDryRun = new CheckBox();
        readonly ContextMenuStrip moreMenu = new ContextMenuStrip();
        readonly ContextMenuStrip rowMenu = new ContextMenuStrip();
        readonly ToolTip tips = new ToolTip();
        readonly StatusStrip status = new StatusStrip();
        readonly ToolStripStatusLabel lblCount = new ToolStripStatusLabel();
        readonly ToolStripStatusLabel lblChecked = new ToolStripStatusLabel();
        readonly ToolStripProgressBar progress = new ToolStripProgressBar();
        readonly ToolStripStatusLabel lblMode = new ToolStripStatusLabel();
        readonly List<Control> actionControls = new List<Control>();

        // ---- state ----
        List<AppEntry> all = new List<AppEntry>();
        readonly Dictionary<string, Assessment> preview = new Dictionary<string, Assessment>(StringComparer.Ordinal);
        readonly HashSet<string> checkedRefs = new HashSet<string>(StringComparer.Ordinal);
        readonly Dictionary<string, Image> icons = new Dictionary<string, Image>(StringComparer.Ordinal);
        readonly string mySid = Elevation.CurrentUserSid();
        readonly Font pillFont = Theme.Semibold(8.5f);
        readonly Font nameFont = Theme.UiFont(9.5f);
        bool busy, loaded;
        int iconGeneration;

        static readonly string[] Filters = { "All apps", "Ready to uninstall", "Needs caution", "Blocked", "Installed for me", "Installed for all users", "Checked" };

        void UpdateUninstallText()
        {
            string verb = chkCleanup.Checked ? "Clean uninstall" : "Uninstall";
            string count = checkedRefs.Count > 0 ? " (" + checkedRefs.Count + ")" : "";
            btnUninstall.Text = (chkDryRun.Checked ? "Preview " + verb.ToLowerInvariant() : verb) + count + "…";
        }

        public MainForm()
        {
            Theme.Window(this);
            Text = "Installed Software Manager " + Program.VersionText;
            Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            StartPosition = FormStartPosition.CenterScreen;
            Size = new Size(Theme.S(1320), Theme.S(800));
            MinimumSize = new Size(Theme.S(980), Theme.S(540));
            KeyPreview = true;

            // ---- header ----
            header.SetText("Installed Software Manager",
                "Clean uninstall runs the app's own uninstaller, then finds the files, settings, shortcuts and startup entries it left behind. " +
                "Every removal asks for administrator approval and can be restored from the quarantine.");

            // ---- dry-run banner ----
            dryBanner.Dock = DockStyle.Top;
            dryBanner.Height = Theme.S(34);
            dryBanner.BackColor = Theme.AccentSoft;
            dryBanner.Padding = new Padding(Theme.S(16), 0, Theme.S(16), 0);
            dryBanner.Visible = false;
            dryText.Dock = DockStyle.Fill;
            dryText.TextAlign = ContentAlignment.MiddleLeft;
            dryText.ForeColor = Theme.Preview;
            dryText.Font = Theme.Semibold(9f);
            dryText.Text = "Dry run is on: buttons show previews only. Nothing is uninstalled or removed, and no administrator approval is asked for.";
            dryBanner.Controls.Add(dryText);

            // ---- action row: primary action and its options on the left, other tools on the right ----
            chkCleanup.Text = "Remove leftovers";
            chkCleanup.Checked = true;
            chkSilent.Text = "Silent";
            chkDryRun.Text = "Dry run";
            foreach (var c in new[] { chkCleanup, chkSilent, chkDryRun })
            {
                c.AutoSize = true;
                c.Margin = new Padding(Theme.S(10), Theme.S(9), 0, 0);
                c.ForeColor = Theme.Ink;
                c.Cursor = Cursors.Hand;
            }
            var left = Flow();
            left.Controls.AddRange(new Control[] { btnUninstall, chkCleanup, chkSilent, chkDryRun });
            var right = Flow();
            right.Controls.AddRange(new Control[] { btnForce, btnOrphans, btnEmptyQ, btnMore });
            var actionRow = Row(left, right, Theme.S(10), Theme.S(4));

            // ---- filter row ----
            search.Width = Theme.S(320);
            search.Font = Theme.UiFont(10f);
            search.BorderStyle = BorderStyle.FixedSingle;
            search.Margin = new Padding(Theme.S(3), Theme.S(7), Theme.S(6), Theme.S(3));
            Theme.Placeholder(search, "Search name, publisher, version or folder   (Ctrl+F)");
            filter.DropDownStyle = ComboBoxStyle.DropDownList;
            filter.FlatStyle = FlatStyle.System;
            filter.Font = Theme.UiFont(9.5f);
            filter.Width = Theme.S(190);
            filter.Margin = new Padding(Theme.S(3), Theme.S(6), Theme.S(6), Theme.S(3));
            filter.Items.AddRange(Filters);
            filter.SelectedIndex = 0;
            var fleft = Flow();
            fleft.Controls.AddRange(new Control[] { search, filter, btnRefresh });
            var fright = Flow();
            var lnkAll = Link("Check all shown", delegate { CheckVisible(true); });
            var lnkNone = Link("Uncheck all", delegate { checkedRefs.Clear(); Populate(); });
            fright.Controls.AddRange(new Control[] { lnkAll, lnkNone });
            var filterRow = Row(fleft, fright, Theme.S(4), Theme.S(8));

            // ---- more menu / row menu ----
            moreMenu.Font = Theme.UiFont(9.5f);
            moreMenu.Items.Add("Details of selected app", null, delegate { ShowDetails(CurrentEntry()); });
            moreMenu.Items.Add("Export list to CSV…", null, delegate { ExportCsv(); });
            moreMenu.Items.Add("Open log folder", null, delegate { OpenLogs(); });
            btnMore.Click += delegate { moreMenu.Show(btnMore, new Point(0, btnMore.Height)); };

            rowMenu.Font = Theme.UiFont(9.5f);
            var miDetails = rowMenu.Items.Add("Details…", null, delegate { ShowDetails(CurrentEntry()); });
            miDetails.Font = Theme.Semibold(9.5f);
            var miCheck = (ToolStripMenuItem)rowMenu.Items.Add("Checked", null, delegate { ToggleCurrent(); });
            var miFolder = rowMenu.Items.Add("Open install folder", null, delegate { OpenInstallFolder(CurrentEntry()); });
            rowMenu.Items.Add("Copy name", null, delegate { var e = CurrentEntry(); if (e != null) try { Clipboard.SetText(e.Name); } catch { } });
            rowMenu.Items.Add(new ToolStripSeparator());
            var miUninstall = rowMenu.Items.Add("Uninstall this app…", null, async delegate { var e = CurrentEntry(); if (e != null) await UninstallAsync(false, e.Ref); });
            var miForce = rowMenu.Items.Add("Force remove this entry…", null, async delegate { var e = CurrentEntry(); if (e != null) await UninstallAsync(true, e.Ref); });
            rowMenu.Opening += delegate (object s, CancelEventArgs ce)
            {
                var e = CurrentEntry();
                if (e == null || busy) { ce.Cancel = true; return; }
                Assessment a;
                preview.TryGetValue(e.Ref, out a);
                bool blocked = a != null && a.Blocked;
                miCheck.Checked = checkedRefs.Contains(e.Ref);
                miCheck.Enabled = !blocked;
                miUninstall.Enabled = !blocked;
                miUninstall.Text = (chkDryRun.Checked ? "Preview uninstall of " : "Uninstall ") + Short(e.Name) + "…";
                miForce.Text = chkDryRun.Checked ? "Preview force remove…" : "Force remove this entry…";
                miFolder.Enabled = FolderOf(e) != null;
            };

            // ---- grid ----
            BuildGrid();

            // ---- status ----
            status.SizingGrip = false;
            status.BackColor = Theme.Canvas;
            status.Font = Theme.UiFont(9f);
            status.Padding = new Padding(Theme.S(12), Theme.S(2), Theme.S(12), Theme.S(2));
            lblChecked.ForeColor = Theme.Accent;
            lblChecked.Margin = new Padding(Theme.S(16), 0, 0, 0);
            progress.Style = ProgressBarStyle.Marquee;
            progress.AutoSize = false;
            progress.Margin = new Padding(Theme.S(16), Theme.S(4), 0, Theme.S(4));
            progress.Visible = false;
            progress.Size = new Size(Theme.S(120), Theme.S(14));
            lblMode.Spring = true;
            lblMode.TextAlign = ContentAlignment.MiddleRight;
            lblMode.ForeColor = Theme.Muted;
            lblMode.Text = Elevation.IsElevated()
                ? "Running as administrator (not needed: each removal asks for approval on its own)"
                : "Standard rights · each removal asks for administrator approval (UAC)";
            status.Items.AddRange(new ToolStripItem[] { lblCount, lblChecked, progress, lblMode });

            var line = new Panel();
            line.Dock = DockStyle.Top;
            line.Height = 1;
            line.BackColor = Theme.Line;

            Controls.Add(grid);
            Controls.Add(line);
            Controls.Add(filterRow);
            Controls.Add(actionRow);
            Controls.Add(dryBanner);
            Controls.Add(header);
            Controls.Add(status);

            actionControls.AddRange(new Control[] { btnUninstall, chkCleanup, chkSilent, chkDryRun, btnForce, btnOrphans, btnEmptyQ, btnMore,
                                                    search, filter, btnRefresh, lnkAll, lnkNone });

            // ---- tooltips ----
            tips.AutoPopDelay = 20000;
            tips.SetToolTip(btnUninstall, "Asks for administrator approval (UAC), then shows a detailed confirmation before anything runs.");
            tips.SetToolTip(chkCleanup, "Clean uninstall (default): after the uninstaller has run, scan for leftover folders, registry keys, shortcuts, " +
                                        "startup entries, services and scheduled tasks, and let you review them. Everything removed is quarantined or " +
                                        "backed up and can be restored. Untick for a plain uninstall.");
            tips.SetToolTip(chkSilent, "Use the vendor's quiet uninstall (/qn for MSI). Off: the uninstaller's own window is shown.");
            tips.SetToolTip(chkDryRun, "Preview exactly what would be uninstalled and cleaned up. No admin rights needed, nothing is changed.");
            tips.SetToolTip(btnForce, "For broken entries (uninstaller missing or failing): does NOT run the uninstaller. Backs up and deletes the Apps entry, " +
                                      "then scans for the app's leftovers for you to review. Everything is restorable. Asks for UAC and for typing FORCE.");
            tips.SetToolTip(btnOrphans, "Finds leftovers of apps that are already uninstalled: broken shortcuts, startup entries, services, tasks, Apps entries, " +
                                        "unused driver packages, and folders and settings keys no installed app claims. You review everything; removal is restorable.");
            tips.SetToolTip(btnEmptyQ, "Restore or permanently delete what earlier clean-ups removed. Asks for administrator approval.");
            tips.SetToolTip(btnRefresh, "Read the installed apps again (F5)");

            // ---- events ----
            chkDryRun.CheckedChanged += delegate
            {
                UpdateUninstallText();
                dryBanner.Visible = chkDryRun.Checked;
                tips.SetToolTip(btnUninstall, chkDryRun.Checked
                    ? "Shows the full safety evaluation for the checked apps. Nothing is run or changed."
                    : "Asks for administrator approval (UAC), then shows a detailed confirmation before anything runs.");
            };
            chkCleanup.CheckedChanged += delegate { UpdateUninstallText(); };
            search.TextChanged += delegate { Populate(); };
            filter.SelectedIndexChanged += delegate { Populate(); };
            btnRefresh.Click += async delegate { await RefreshAsync(); };
            btnUninstall.Click += async delegate { await UninstallAsync(false, null); };
            btnForce.Click += async delegate { await UninstallAsync(true, null); };
            btnOrphans.Click += async delegate { await FindOrphansAsync(); };
            btnEmptyQ.Click += async delegate { await EmptyQuarantineAsync(); };
            KeyDown += async delegate (object s, KeyEventArgs k)
            {
                if (busy) return;
                if (k.KeyCode == Keys.F5) { k.Handled = true; await RefreshAsync(); }
                else if (k.Control && k.KeyCode == Keys.F) { k.Handled = true; search.Focus(); search.SelectAll(); }
                else if (k.KeyCode == Keys.Escape && search.Focused && search.Text.Length > 0) { k.Handled = true; search.Clear(); }
            };
            UpdateUninstallText();
            Shown += async delegate { await RefreshAsync(); };
        }

        static FlowLayoutPanel Flow()
        {
            var p = new FlowLayoutPanel();
            p.AutoSize = true;
            p.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            p.WrapContents = false;
            p.Margin = Padding.Empty;
            p.Padding = Padding.Empty;
            return p;
        }

        static TableLayoutPanel Row(Control left, Control right, int top, int bottom)
        {
            var t = new TableLayoutPanel();
            t.Dock = DockStyle.Top;
            t.AutoSize = true;
            t.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            t.ColumnCount = 2;
            t.RowCount = 1;
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            t.Padding = new Padding(Theme.S(12), top, Theme.S(12), bottom);
            t.BackColor = Theme.Surface;
            left.Anchor = AnchorStyles.Left | AnchorStyles.Top;
            right.Anchor = AnchorStyles.Right | AnchorStyles.Top;
            t.Controls.Add(left, 0, 0);
            t.Controls.Add(right, 1, 0);
            return t;
        }

        static LinkLabel Link(string text, EventHandler click)
        {
            var l = new LinkLabel();
            l.Text = text;
            l.AutoSize = true;
            l.LinkColor = Theme.Accent;
            l.ActiveLinkColor = Theme.Preview;
            l.LinkBehavior = LinkBehavior.HoverUnderline;
            l.Margin = new Padding(Theme.S(12), Theme.S(10), 0, 0);
            l.LinkClicked += delegate { click(l, EventArgs.Empty); };
            return l;
        }

        static string Short(string s) { return s == null ? "" : s.Length > 40 ? s.Substring(0, 39) + "…" : s; }

        void BuildGrid()
        {
            grid.Dock = DockStyle.Fill;
            grid.AllowUserToAddRows = false;
            grid.AllowUserToDeleteRows = false;
            grid.AllowUserToResizeRows = false;
            grid.RowHeadersVisible = false;
            grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            grid.MultiSelect = false;
            grid.BackgroundColor = Theme.Surface;
            grid.BorderStyle = BorderStyle.None;
            grid.AutoGenerateColumns = false;
            grid.ShowCellToolTips = true;
            grid.CellBorderStyle = DataGridViewCellBorderStyle.None;   // row lines are drawn in OnCellPainting
            grid.GridColor = Theme.Line;
            grid.EnableHeadersVisualStyles = false;
            grid.ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None;
            grid.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
            grid.ColumnHeadersHeight = Theme.S(36);
            grid.ColumnHeadersDefaultCellStyle.BackColor = Theme.Canvas;
            grid.ColumnHeadersDefaultCellStyle.ForeColor = Theme.Muted;
            grid.ColumnHeadersDefaultCellStyle.SelectionBackColor = Theme.Canvas;
            grid.ColumnHeadersDefaultCellStyle.Font = Theme.Semibold(9f);
            grid.ColumnHeadersDefaultCellStyle.Padding = new Padding(Theme.S(6), 0, Theme.S(6), 0);
            grid.RowTemplate.Height = Theme.S(34);
            grid.DefaultCellStyle.Font = nameFont;
            grid.DefaultCellStyle.BackColor = Theme.Surface;
            grid.DefaultCellStyle.ForeColor = Theme.Ink;
            grid.DefaultCellStyle.SelectionBackColor = Theme.AccentSoft;
            grid.DefaultCellStyle.SelectionForeColor = Theme.Ink;
            grid.DefaultCellStyle.Padding = new Padding(Theme.S(6), 0, Theme.S(6), 0);
            grid.AlternatingRowsDefaultCellStyle.BackColor = Color.FromArgb(250, 250, 251);
            typeof(DataGridView).GetProperty("DoubleBuffered", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                .SetValue(grid, true, null);

            var chk = new DataGridViewCheckBoxColumn();
            chk.Name = "chk"; chk.HeaderText = ""; chk.Width = Theme.S(38);
            chk.SortMode = DataGridViewColumnSortMode.NotSortable;
            chk.DefaultCellStyle.Padding = Padding.Empty;
            grid.Columns.Add(chk);
            var ic = new DataGridViewImageColumn();
            ic.Name = "Icon"; ic.HeaderText = ""; ic.Width = Theme.S(34);
            ic.ImageLayout = DataGridViewImageCellLayout.Normal;
            ic.DefaultCellStyle.Padding = Padding.Empty;
            ic.DefaultCellStyle.NullValue = null;
            grid.Columns.Add(ic);
            var name = AddText("Name", "Application", 250);
            name.DefaultCellStyle.Font = Theme.Semibold(9.5f);
            name.DefaultCellStyle.Padding = new Padding(Theme.S(2), 0, Theme.S(6), 0);
            AddText("Version", "Version", 95);
            AddText("Publisher", "Publisher", 160);
            AddText("Scope", "Installed for", 115);
            var size = AddText("Size", "Size", 80);
            size.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight;
            size.HeaderCell.Style.Alignment = DataGridViewContentAlignment.MiddleRight;
            AddText("Date", "Installed", 95);
            AddText("Status", "Safety check", 280);

            var loc = AddText("Location", "Location", 200);
            loc.AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
            loc.DefaultCellStyle.ForeColor = Theme.Muted;
            loc.MinimumWidth = Theme.S(60);

            grid.Columns["Version"].DefaultCellStyle.ForeColor = Theme.Muted;
            grid.Columns["Date"].DefaultCellStyle.ForeColor = Theme.Muted;


            grid.CurrentCellDirtyStateChanged += delegate
            {
                if (grid.IsCurrentCellDirty) grid.CommitEdit(DataGridViewDataErrorContexts.Commit);
            };
            grid.CellValueChanged += OnCellValueChanged;
            grid.CellFormatting += OnCellFormatting;
            grid.CellPainting += OnCellPainting;
            grid.Paint += OnGridPaint;
            // Double-click = details (read-only). It never uninstalls.
            grid.CellDoubleClick += delegate (object s, DataGridViewCellEventArgs e)
            {
                if (e.RowIndex >= 0 && e.ColumnIndex != 0) ShowDetails(grid.Rows[e.RowIndex].Tag as AppEntry);
            };
            grid.CellMouseDown += delegate (object s, DataGridViewCellMouseEventArgs e)
            {
                if (e.Button == MouseButtons.Right && e.RowIndex >= 0)
                    grid.CurrentCell = grid.Rows[e.RowIndex].Cells[Math.Max(1, e.ColumnIndex)];
            };
            grid.ContextMenuStrip = rowMenu;
            grid.KeyDown += delegate (object s, KeyEventArgs k)
            {
                if (k.KeyCode == Keys.Space && grid.CurrentCell != null && grid.CurrentCell.ColumnIndex != 0) { k.Handled = true; ToggleCurrent(); }
                else if (k.KeyCode == Keys.Enter) { k.Handled = true; ShowDetails(CurrentEntry()); }
            };
        }

        DataGridViewTextBoxColumn AddText(string name, string header, int width)
        {
            var c = new DataGridViewTextBoxColumn();
            c.Name = name; c.HeaderText = header; c.Width = Theme.S(width); c.ReadOnly = true;
            c.SortMode = DataGridViewColumnSortMode.Automatic;
            grid.Columns.Add(c);
            return c;
        }

        static string FormatSize(long kb)
        {
            if (kb <= 0) return "";
            if (kb < 1024) return kb + " KB";
            if (kb < 1024L * 1024) return (kb / 1024.0).ToString(kb < 10L * 1024 ? "0.0" : "0") + " MB";
            return (kb / (1024.0 * 1024)).ToString("0.0") + " GB";
        }

        void OnCellFormatting(object sender, DataGridViewCellFormattingEventArgs e)
        {
            if (e.RowIndex < 0) return;
            if (grid.Columns[e.ColumnIndex].Name == "Size" && e.Value is long)
            {
                e.Value = FormatSize((long)e.Value);
                e.FormattingApplied = true;
            }
        }

        enum Health { Ready, Caution, Blocked, Unknown }

        static Health HealthOf(Assessment a)
        {
            if (a == null) return Health.Unknown;
            if (a.Blocked) return Health.Blocked;
            return a.Warnings.Count > 0 ? Health.Caution : Health.Ready;
        }

        void OnCellPainting(object sender, DataGridViewCellPaintingEventArgs e)
        {
            if (e.RowIndex < 0 || e.ColumnIndex < 0) return;
            e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.None;
            if (grid.Columns[e.ColumnIndex].Name != "Status")
            {
                // own borders: one light line under each row, no vertical lines, no focus rectangle
                bool sel = (e.State & DataGridViewElementStates.Selected) != 0;
                using (var bg = new SolidBrush(sel ? e.CellStyle.SelectionBackColor : e.CellStyle.BackColor))
                    e.Graphics.FillRectangle(bg, e.CellBounds);
                DrawCell(e, sel);
                using (var p = new Pen(Theme.Line))
                    e.Graphics.DrawLine(p, e.CellBounds.Left, e.CellBounds.Bottom - 1, e.CellBounds.Right, e.CellBounds.Bottom - 1);
                e.Handled = true;
                return;
            }
            var app = grid.Rows[e.RowIndex].Tag as AppEntry;
            if (app == null) return;
            Assessment a;
            preview.TryGetValue(app.Ref, out a);
            var h = HealthOf(a);
            bool selected = (e.State & DataGridViewElementStates.Selected) != 0;
            e.PaintBackground(e.CellBounds, selected);
            string label; Color back, fore; string detail;
            switch (h)
            {
                case Health.Ready: label = "Ready"; back = Theme.OkSoft; fore = Theme.Ok; detail = "Uninstaller checks passed"; break;
                case Health.Caution: label = "Caution"; back = Theme.WarnSoft; fore = Theme.Warn; detail = a.Warnings[0]; break;
                case Health.Blocked: label = "Blocked"; back = Theme.BlockSoft; fore = Theme.Muted; detail = a.Blocks[0]; break;
                default: label = "…"; back = Theme.BlockSoft; fore = Theme.Muted; detail = ""; break;
            }
            int pillW = Theme.S(70);
            var pillRect = new Rectangle(e.CellBounds.X, e.CellBounds.Y, pillW + Theme.S(8), e.CellBounds.Height);
            Theme.Pill(e.Graphics, pillRect, label, back, fore, pillFont);
            var textRect = new Rectangle(e.CellBounds.X + pillW + Theme.S(12), e.CellBounds.Y, e.CellBounds.Width - pillW - Theme.S(16), e.CellBounds.Height);
            TextRenderer.DrawText(e.Graphics, detail, grid.DefaultCellStyle.Font, textRect,
                h == Health.Caution ? Theme.Warn : Theme.Muted,
                TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
            using (var p = new Pen(Theme.Line))
                    e.Graphics.DrawLine(p, e.CellBounds.Left, e.CellBounds.Bottom - 1, e.CellBounds.Right, e.CellBounds.Bottom - 1);
            e.Handled = true;
        }

        void DrawCell(DataGridViewCellPaintingEventArgs e, bool sel)
        {
            var b = e.CellBounds;
            if (e.ColumnIndex == 0)
            {
                bool on = true.Equals(e.Value);
                bool ro = grid.Rows[e.RowIndex].Cells[0].ReadOnly;
                var st = on ? (ro ? System.Windows.Forms.VisualStyles.CheckBoxState.CheckedDisabled : System.Windows.Forms.VisualStyles.CheckBoxState.CheckedNormal)
                            : (ro ? System.Windows.Forms.VisualStyles.CheckBoxState.UncheckedDisabled : System.Windows.Forms.VisualStyles.CheckBoxState.UncheckedNormal);
                var sz = CheckBoxRenderer.GetGlyphSize(e.Graphics, st);
                CheckBoxRenderer.DrawCheckBox(e.Graphics, new Point(b.X + (b.Width - sz.Width) / 2, b.Y + (b.Height - sz.Height) / 2), st);
                return;
            }
            var img = e.Value as Image;
            if (img != null)
            {
                e.Graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                e.Graphics.DrawImage(img, b.X + (b.Width - img.Width) / 2, b.Y + (b.Height - img.Height) / 2, img.Width, img.Height);
                return;
            }
            string text = e.FormattedValue == null ? "" : e.FormattedValue.ToString();
            if (text.Length == 0) return;
            var pad = e.CellStyle.Padding;
            var r = new Rectangle(b.X + pad.Left, b.Y, b.Width - pad.Horizontal, b.Height);
            var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
            if (e.CellStyle.Alignment == DataGridViewContentAlignment.MiddleRight) flags |= TextFormatFlags.Right;
            TextRenderer.DrawText(e.Graphics, text, e.CellStyle.Font, r, sel ? e.CellStyle.SelectionForeColor : e.CellStyle.ForeColor, flags);
        }

        void OnGridPaint(object sender, PaintEventArgs e)
        {
            if (grid.Rows.Count > 0 || busy || !loaded) return;
            string msg = all.Count == 0 ? "No applications found." : "No apps match this search or filter.";
            var r = new Rectangle(0, grid.ColumnHeadersHeight + Theme.S(40), grid.Width, Theme.S(40));
            TextRenderer.DrawText(e.Graphics, msg, Theme.UiFont(11f), r, Theme.Muted, TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPrefix);
        }

        void SetBusy(bool b, string msg)
        {
            busy = b;
            foreach (var c in actionControls) c.Enabled = !b;
            grid.Enabled = !b;
            progress.Visible = b;
            UseWaitCursor = b;
            if (msg != null) lblCount.Text = msg;
            grid.Invalidate();
        }

        async Task RefreshAsync()
        {
            if (busy) return;
            SetBusy(true, "Reading installed apps…");
            try
            {
                string sid = mySid;
                var result = await Task.Run(delegate
                {
                    var list = Inventory.Scan();
                    var map = new Dictionary<string, Assessment>(StringComparer.Ordinal);
                    foreach (var e in list)
                        map[e.Ref] = Planner.Assess(e, false, sid, null, false, Environment.ExpandEnvironmentVariables, false, IntPtr.Zero);
                    return Tuple.Create(list, map);
                });
                all = result.Item1;
                preview.Clear();
                foreach (var kv in result.Item2) preview[kv.Key] = kv.Value;
                var present = new HashSet<string>(StringComparer.Ordinal);
                foreach (var e in all) present.Add(e.Ref);
                checkedRefs.IntersectWith(present);
                loaded = true;
                Log.Info("Inventory: " + all.Count + " entries.");
            }
            catch (Exception ex)
            {
                Log.Error("Scan failed: " + ex);
                MessageBox.Show(this, "Inventory scan failed:\r\n\r\n" + ex.Message, "Scan error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                SetBusy(false, null);
                Populate();
            }
            LoadIconsAsync();
        }

        /// <summary>Reads each app's DisplayIcon resource in the background (resources only, nothing is run).</summary>
        void LoadIconsAsync()
        {
            int gen = ++iconGeneration;
            var work = new List<AppEntry>(all);
            int px = Theme.S(20);
            Task.Run(delegate
            {
                var found = new Dictionary<string, Image>(StringComparer.Ordinal);
                foreach (var e in work)
                {
                    if (gen != iconGeneration) return;
                    var b = AppIcons.FromDisplayIcon(e.RawDisplayIcon, Environment.ExpandEnvironmentVariables, px);
                    if (b != null) found[e.Ref] = b;
                }
                try
                {
                    BeginInvoke((MethodInvoker)delegate
                    {
                        if (gen != iconGeneration) return;
                        foreach (var kv in found) icons[kv.Key] = kv.Value;
                        foreach (DataGridViewRow r in grid.Rows)
                        {
                            var e = r.Tag as AppEntry;
                            Image img;
                            if (e != null && icons.TryGetValue(e.Ref, out img)) r.Cells["Icon"].Value = img;
                        }
                    });
                }
                catch (InvalidOperationException) { }   // window closed
            });
        }

        bool Matches(AppEntry e, string q)
        {
            Assessment a;
            preview.TryGetValue(e.Ref, out a);
            switch (filter.SelectedIndex)
            {
                case 1: if (HealthOf(a) != Health.Ready) return false; break;
                case 2: if (HealthOf(a) != Health.Caution) return false; break;
                case 3: if (HealthOf(a) != Health.Blocked) return false; break;
                case 4: if (e.Scope != AppScope.User || !string.Equals(e.Sid, mySid, StringComparison.OrdinalIgnoreCase)) return false; break;
                case 5: if (e.Scope == AppScope.User) return false; break;
                case 6: if (!checkedRefs.Contains(e.Ref)) return false; break;
            }
            if (q.Length == 0) return true;
            return Contains(e.Name, q) || Contains(e.Publisher, q) || Contains(e.Version, q) || Contains(e.InstallLocation, q);
        }

        static bool Contains(string s, string q) { return s != null && s.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) >= 0; }

        void Populate()
        {
            string q = search.Text.Trim();
            var sortCol = grid.SortedColumn;
            var sortDir = grid.SortOrder;
            string currentRef = CurrentEntry() != null ? CurrentEntry().Ref : null;
            int firstRow = grid.FirstDisplayedScrollingRowIndex;
            grid.SuspendLayout();
            grid.CellValueChanged -= OnCellValueChanged;
            grid.Rows.Clear();
            int shown = 0, ready = 0, caution = 0, blocked = 0;
            int tile = Theme.S(20);
            var rows = new List<DataGridViewRow>();
            foreach (var e in all)
            {
                Assessment a;
                preview.TryGetValue(e.Ref, out a);
                switch (HealthOf(a)) { case Health.Ready: ready++; break; case Health.Caution: caution++; break; case Health.Blocked: blocked++; break; }
                if (!Matches(e, q)) continue;
                Image img;
                if (!icons.TryGetValue(e.Ref, out img)) img = AppIcons.Tile(e.Name, tile);
                var row = new DataGridViewRow();
                row.CreateCells(grid, checkedRefs.Contains(e.Ref), img, e.Name, e.Version, e.Publisher, e.FriendlyScope(mySid),
                    e.SizeKb, e.DateText, a != null ? a.Summary : "", e.InstallLocation);
                row.Tag = e;
                row.Height = grid.RowTemplate.Height;
                if (a != null && a.Blocked)
                {
                    row.Cells[0].ReadOnly = true;
                    row.DefaultCellStyle.ForeColor = Theme.Muted;
                    row.Cells[grid.Columns["Name"].Index].Style.ForeColor = Theme.Muted;
                }
                if (a != null)
                {
                    var tip = new List<string>(a.Blocks.Concat(a.Warnings));
                    if (a.Plan != null) tip.Add(a.Plan.IsMsi ? "Windows Installer (MSI) package" : "Vendor uninstaller (EXE)");
                    row.Cells[grid.Columns["Status"].Index].ToolTipText = string.Join("\r\n", tip);
                }
                if (e.Scope == AppScope.User) row.Cells[grid.Columns["Scope"].Index].ToolTipText = "Per-user install, profile " + e.Sid;
                rows.Add(row);
                shown++;
            }
            grid.Rows.AddRange(rows.ToArray());
            if (sortCol != null && sortDir != SortOrder.None)
                grid.Sort(sortCol, sortDir == SortOrder.Ascending ? ListSortDirection.Ascending : ListSortDirection.Descending);
            foreach (DataGridViewRow r in grid.Rows)
            {
                var e = r.Tag as AppEntry;
                if (e != null && e.Ref == currentRef) { grid.CurrentCell = r.Cells[2]; break; }
            }
            if (firstRow > 0 && firstRow < grid.Rows.Count) try { grid.FirstDisplayedScrollingRowIndex = firstRow; } catch { }
            grid.CellValueChanged += OnCellValueChanged;
            grid.ResumeLayout();
            lblCount.Text = (shown == all.Count ? all.Count + " apps" : shown + " of " + all.Count + " apps shown") +
                            "   ·   " + ready + " ready, " + caution + " caution, " + blocked + " blocked";
            UpdateCheckedLabel();
            grid.Invalidate();
        }

        void OnCellValueChanged(object sender, DataGridViewCellEventArgs e)
        {
            if (e.RowIndex < 0 || e.ColumnIndex != 0) return;
            var row = grid.Rows[e.RowIndex];
            var app = row.Tag as AppEntry;
            if (app == null) return;
            if (true.Equals(row.Cells[0].Value)) checkedRefs.Add(app.Ref); else checkedRefs.Remove(app.Ref);
            UpdateCheckedLabel();
        }

        void ToggleCurrent()
        {
            var r = grid.CurrentRow;
            if (r == null || r.Cells[0].ReadOnly) return;
            r.Cells[0].Value = !true.Equals(r.Cells[0].Value);   // raises CellValueChanged
        }

        void UpdateCheckedLabel()
        {
            int visibleChecked = 0;
            foreach (DataGridViewRow r in grid.Rows) if (true.Equals(r.Cells[0].Value)) visibleChecked++;
            int hidden = checkedRefs.Count - visibleChecked;
            lblChecked.Text = checkedRefs.Count == 0 ? "" : checkedRefs.Count + " checked" + (hidden > 0 ? " (" + hidden + " hidden by the filter)" : "");
            UpdateUninstallText();
        }

        void CheckVisible(bool value)
        {
            foreach (DataGridViewRow r in grid.Rows)
            {
                var e = r.Tag as AppEntry;
                if (e == null || r.Cells[0].ReadOnly) continue;
                if (value) checkedRefs.Add(e.Ref); else checkedRefs.Remove(e.Ref);
            }
            Populate();
        }

        AppEntry CurrentEntry()
        {
            return grid.CurrentRow == null ? null : grid.CurrentRow.Tag as AppEntry;
        }

        static string FolderOf(AppEntry e)
        {
            if (e == null || string.IsNullOrWhiteSpace(e.InstallLocation)) return null;
            string p = e.InstallLocation.Trim().Trim('"');
            if (p.IndexOf('"') >= 0 || p.StartsWith(@"\\")) return null;
            try { return Path.IsPathRooted(p) && Directory.Exists(p) ? p : null; } catch { return null; }
        }

        void OpenInstallFolder(AppEntry e)
        {
            string p = FolderOf(e);
            if (p == null) return;
            Process.Start(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), "\"" + p + "\"");
        }

        async Task UninstallAsync(bool force, string onlyRef)
        {
            if (busy) return;
            var refs = new List<string>();
            if (onlyRef != null) refs.Add(onlyRef);
            else foreach (var e in all) if (checkedRefs.Contains(e.Ref)) refs.Add(e.Ref);
            if (refs.Count == 0)
            {
                var cur = CurrentEntry();
                Assessment a;
                if (cur != null && (force || (preview.TryGetValue(cur.Ref, out a) && !a.Blocked))) refs.Add(cur.Ref);
            }
            if (refs.Count == 0)
            {
                MessageBox.Show(this, "Check one or more applications (or select a row) first.", "Nothing selected",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (refs.Count > MaxBatch)
            {
                MessageBox.Show(this, "For safety a batch is limited to " + MaxBatch + " applications. You checked " + refs.Count + ".",
                    "Batch too large", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            if (chkDryRun.Checked)
            {
                Log.Info("Dry run for " + refs.Count + " item(s).");
                SetBusy(true, "Evaluating (dry run)…");
                try
                {
                    // Same evaluation code as the elevated confirmation, in preview mode: nothing is executed.
                    using (var preview = new BrokerForm(refs, chkSilent.Checked, chkCleanup.Checked, null, true, force))
                    {
                        SetBusy(false, null);
                        preview.ShowDialog(this);
                    }
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, "Dry run failed:\r\n\r\n" + ex.Message, "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
                finally { SetBusy(false, null); Populate(); }
                return;
            }

            var args = new StringBuilder("--broker");
            if (force) args.Append(" --force --cleanup");
            else
            {
                if (chkSilent.Checked) args.Append(" --silent");
                if (chkCleanup.Checked) args.Append(" --cleanup");
            }
            foreach (var r in refs) args.Append(' ').Append(r);   // base64 / SID tokens only: no quoting needed

            var psi = new ProcessStartInfo(Application.ExecutablePath, args.ToString());
            psi.UseShellExecute = true;
            psi.Verb = "runas";   // UAC: administrator approval for every uninstall batch
            Log.Info("Requesting elevation for " + refs.Count + " item(s).");

            SetBusy(true, "Waiting for administrator approval / uninstall window…");
            try
            {
                Process p;
                try { p = Process.Start(psi); }
                catch (Win32Exception ex)
                {
                    if (ex.NativeErrorCode == 1223)
                    {
                        Log.Info("UAC declined.");
                        MessageBox.Show(this, "Administrator approval was declined. Nothing was uninstalled.", "Cancelled",
                            MessageBoxButtons.OK, MessageBoxIcon.Information);
                        return;
                    }
                    throw;
                }
                if (p != null)
                {
                    using (p) await Task.Run(delegate { p.WaitForExit(); });
                }
                if (onlyRef == null) checkedRefs.Clear(); else checkedRefs.Remove(onlyRef);
            }
            catch (Exception ex)
            {
                Log.Error("Broker launch failed: " + ex);
                MessageBox.Show(this, "Could not start the uninstall step:\r\n\r\n" + ex.Message, "Error",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                SetBusy(false, null);
            }
            await RefreshAsync();
        }

        async Task FindOrphansAsync()
        {
            if (chkDryRun.Checked)
            {
                SetBusy(true, "Scanning for leftovers of uninstalled apps (preview)…");
                ShellUser shell = null;
                try
                {
                    ScanContext ctx = null;
                    List<Leftover> found = null;
                    shell = ShellUser.Acquire();
                    var sh = shell;
                    await Task.Run(delegate
                    {
                        ctx = Leftovers.BuildContext(Inventory.Scan(), sh);
                        found = Leftovers.FindOrphans(ctx);
                    });
                    SetBusy(false, null);
                    Log.Info("Leftover preview: " + found.Count + " item(s).");
                    if (found.Count == 0)
                        MessageBox.Show(this, "No leftovers of uninstalled apps were found.", "Find leftovers", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    else using (var f = new LeftoverForm(found, ctx, true, true)) f.ShowDialog(this);
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, "Scan failed:\r\n\r\n" + ex.Message, "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
                finally { SetBusy(false, null); if (shell != null) shell.Dispose(); }
                return;
            }
            var psi = new ProcessStartInfo(Application.ExecutablePath, "--orphans");
            psi.UseShellExecute = true;
            psi.Verb = "runas";
            SetBusy(true, "Waiting for administrator approval / leftover review…");
            try
            {
                Process p;
                try { p = Process.Start(psi); }
                catch (Win32Exception ex)
                {
                    if (ex.NativeErrorCode == 1223) { Log.Info("UAC declined (leftover scan)."); return; }
                    throw;
                }
                if (p != null) using (p) await Task.Run(delegate { p.WaitForExit(); });
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Could not start the leftover scan:\r\n\r\n" + ex.Message, "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally { SetBusy(false, null); }
            await RefreshAsync();
        }

        async Task EmptyQuarantineAsync()
        {
            var psi = new ProcessStartInfo(Application.ExecutablePath, "--empty-quarantine");
            psi.UseShellExecute = true;
            psi.Verb = "runas";
            SetBusy(true, "Waiting for the quarantine window…");
            try
            {
                Process p = Process.Start(psi);
                if (p != null) using (p) await Task.Run(delegate { p.WaitForExit(); });
            }
            catch (Win32Exception ex)
            {
                if (ex.NativeErrorCode != 1223) MessageBox.Show(this, "Could not start: " + ex.Message, "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                SetBusy(false, null);
                Populate();
            }
        }

        void ShowDetails(AppEntry e)
        {
            if (e == null) return;
            Assessment a;
            preview.TryGetValue(e.Ref, out a);
            var sb = new StringBuilder();
            sb.AppendLine("Name:              " + e.Name);
            sb.AppendLine("Version:           " + e.Version);
            sb.AppendLine("Publisher:         " + e.Publisher);
            sb.AppendLine("Scope:             " + e.ScopeText);
            sb.AppendLine("Registry key:      " + Sanitize.Clean(e.SubKey));
            sb.AppendLine("Install location:  " + e.InstallLocation);
            sb.AppendLine("Install date:      " + e.InstallDate);
            sb.AppendLine("Windows Installer: " + (e.WindowsInstaller ? "yes" : "no"));
            sb.AppendLine();
            sb.AppendLine("Registered UninstallString:");
            sb.AppendLine("  " + Sanitize.Clean(e.RawUninstall, 2000));
            sb.AppendLine("Registered QuietUninstallString:");
            sb.AppendLine("  " + Sanitize.Clean(e.RawQuiet, 2000));
            sb.AppendLine();
            if (a != null)
            {
                sb.AppendLine("Command this tool would run:");
                sb.AppendLine("  " + (a.Plan != null ? Sanitize.Clean(a.Plan.CommandLine, 2000) : "(none)"));
                foreach (var b in a.Blocks) sb.AppendLine("BLOCKED: " + b);
                foreach (var w in a.Warnings) sb.AppendLine("CAUTION: " + w);
                sb.AppendLine();
                sb.AppendLine("(Signature is verified by the elevated step, against the locked file, right before it runs.)");
            }
            using (var f = new Form())
            {
                Theme.Window(f);
                f.Text = "Details - " + e.Name;
                f.Icon = Icon;
                f.Size = new Size(Theme.S(860), Theme.S(560));
                f.StartPosition = FormStartPosition.CenterParent;
                f.MinimizeBox = false;
                var band = new Theme.Band(Theme.HeaderBand);
                var tb = new TextBox();
                tb.Multiline = true; tb.ReadOnly = true; tb.ScrollBars = ScrollBars.Both; tb.WordWrap = false;
                tb.Dock = DockStyle.Fill; Theme.DetailBox(tb); tb.Text = sb.ToString();
                var host = new Panel();
                host.Dock = DockStyle.Fill;
                host.BackColor = Theme.Canvas;
                host.Padding = new Padding(Theme.S(14), Theme.S(10), Theme.S(6), Theme.S(6));
                host.Controls.Add(tb);
                f.Controls.Add(host);
                f.Controls.Add(band);
                var bits = new List<string>();
                foreach (var x in new[] { e.Publisher, e.Version, e.FriendlyScope(mySid), a == null ? "" : a.Blocked ? "Blocked" : a.Warnings.Count > 0 ? "Caution" : "Ready" })
                    if (!string.IsNullOrEmpty(x)) bits.Add(x);
                band.SetText(e.Name, string.Join("  ·  ", bits));
                f.KeyPreview = true;
                f.KeyDown += delegate (object s2, KeyEventArgs k) { if (k.KeyCode == Keys.Escape) f.Close(); };
                f.ShowDialog(this);
            }
        }

        void ExportCsv()
        {
            using (var d = new SaveFileDialog())
            {
                d.Title = "Export installed software";
                d.Filter = "CSV files (*.csv)|*.csv";
                d.FileName = "InstalledSoftware_" + Environment.MachineName + "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".csv";
                if (d.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    var sb = new StringBuilder();
                    sb.AppendLine("\"Name\",\"Version\",\"Publisher\",\"InstallDate\",\"Scope\",\"InstallLocation\",\"UninstallString\",\"SafetyCheck\"");
                    foreach (var e in all)
                    {
                        Assessment a;
                        preview.TryGetValue(e.Ref, out a);
                        sb.AppendLine(string.Join(",", new[] {
                            Sanitize.Csv(e.Name), Sanitize.Csv(e.Version), Sanitize.Csv(e.Publisher), Sanitize.Csv(e.InstallDate),
                            Sanitize.Csv(e.ScopeText), Sanitize.Csv(e.InstallLocation), Sanitize.Csv(e.RawUninstall),
                            Sanitize.Csv(a != null ? a.Summary : "") }));
                    }
                    File.WriteAllText(d.FileName, sb.ToString(), new UTF8Encoding(true));
                    Log.Info("CSV exported: " + d.FileName);
                    MessageBox.Show(this, "Exported " + all.Count + " entries to:\r\n\r\n" + d.FileName, "Export complete",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, "Export failed:\r\n\r\n" + ex.Message, "Export error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
        }

        void OpenLogs()
        {
            string folder = Directory.Exists(Log.MachineFolder) ? Log.MachineFolder : Log.Folder;
            if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
            {
                MessageBox.Show(this, "No logs yet.", "Logs", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            Process.Start(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), "\"" + folder + "\"");
        }
    }
}
