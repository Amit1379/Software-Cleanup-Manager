using System;
using System.Collections.Generic;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace InstalledSoftwareManager
{
    /// <summary>
    /// Shown (elevated) after the uninstallers finished: what each removed app left behind.
    /// Nothing is removed until the user presses "Remove checked", and every removal is reversible
    /// (folders/shortcuts are quarantined, registry/services/tasks are backed up first).
    /// </summary>
    internal sealed class LeftoverForm : Form
    {
        readonly ListView list = new ListView();
        readonly Label header = new Label();
        readonly TextBox detail = new TextBox();
        readonly Button btnRemove = new Button();
        readonly Button btnClose = new Button();
        readonly Button btnRecommended = new Button();
        readonly Button btnAll = new Button();
        readonly Button btnNone = new Button();
        readonly ProgressBar progress = new ProgressBar();
        readonly List<Leftover> leftovers;
        readonly ScanContext ctx;
        bool running, finished, internalChange;

        /// <summary>Per app: "N removed, M kept" once finished (read by the broker).</summary>
        public readonly Dictionary<AppEntry, string> Summary = new Dictionary<AppEntry, string>();

        public LeftoverForm(List<Leftover> leftovers, ScanContext ctx, bool preview, bool orphans = false)
        {
            this.leftovers = leftovers;
            this.ctx = ctx;
            Text = preview ? "Leftovers found now (preview - nothing will be removed)" : "Clean up leftovers - review";
            Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            Font = new Font("Segoe UI", 9f);
            StartPosition = FormStartPosition.CenterScreen;
            Size = new Size(1200, 680);
            MinimumSize = new Size(800, 450);
            AutoScaleMode = AutoScaleMode.Font;

            list.View = View.Details;
            list.CheckBoxes = !preview;
            list.FullRowSelect = true;
            list.HideSelection = false;
            list.MultiSelect = false;
            list.Dock = DockStyle.Fill;
            list.ShowGroups = true;
            list.Columns.Add("Leftover", 470);
            list.Columns.Add("Type", 110);
            list.Columns.Add("Owner", 70);
            list.Columns.Add("Size", 75);
            list.Columns.Add("Why it was found", 280);
            list.Columns.Add("Result", 200);
            list.SelectedIndexChanged += delegate { ShowDetail(); };
            list.ItemCheck += delegate (object s, ItemCheckEventArgs e)
            {
                if ((running || finished) && !internalChange) e.NewValue = e.CurrentValue;
            };
            list.ItemChecked += delegate { if (!internalChange) UpdateButtons(); };

            var groups = new Dictionary<AppEntry, ListViewGroup>();
            int recommended = 0;
            foreach (var l in leftovers)
            {
                ListViewGroup g;
                if (!groups.TryGetValue(l.App, out g))
                {
                    g = new ListViewGroup(Sanitize.Clean(l.App.Name, 200) + (l.App.Ref != null && l.App.Ref.StartsWith(Leftovers.OrphanRefPrefix) ? "" : "  (" + l.App.ScopeText + ")"));
                    groups[l.App] = g;
                    list.Groups.Add(g);
                }
                var row = new ListViewItem(new[] {
                    Sanitize.Clean(l.Display, 1000), l.KindText, l.AsUser ? "You" : "Machine",
                    l.Kind == LeftoverKind.Folder ? QuarantineStore.FormatSize(l.Bytes) : "",
                    Sanitize.Clean(l.Note, 500), "" }, g);
                row.Tag = l;
                if (!l.DefaultChecked) row.ForeColor = Theme.Warn;
                list.Items.Add(row);
                if (l.DefaultChecked) recommended++;
            }
            internalChange = true;
            foreach (ListViewItem row in list.Items) row.Checked = !preview && ((Leftover)row.Tag).DefaultChecked;
            internalChange = false;

            header.Dock = DockStyle.Top;
            header.Height = 78;
            header.Padding = new Padding(10, 8, 10, 4);
            header.Font = new Font(Font.FontFamily, 10f, FontStyle.Bold);
            if (orphans)
                Text = preview ? "Leftovers of uninstalled apps (preview - nothing will be removed)" : "Leftovers of uninstalled apps - review";
            header.Text = orphans
                ? leftovers.Count + " leftover(s) of apps that are no longer installed. " + (preview ? "Preview only - run without Dry run to remove." : recommended + " broken references are pre-selected.") +
                  "\r\nFolders and keys that no installed app claims are listed but NOT pre-selected: they may belong to portable tools - check them." +
                  (preview ? "" : "\r\nNothing is deleted outright: everything goes to the quarantine or is backed up first, and can be restored.")
                : preview
                ? leftovers.Count + " item(s) currently belong to the selected app(s). A clean uninstall re-scans after the uninstaller has run and asks you again."
                : leftovers.Count + " leftover item(s) remain after uninstalling. " + recommended + " are pre-selected; orange rows need a closer look." +
                  "\r\nNothing is deleted outright: folders and shortcuts go to the quarantine, registry keys, startup entries, services and tasks are backed up first." +
                  "\r\nYou can bring anything back with Quarantine… > Restore.";
            if (ctx.Notes.Count > 0) header.Text += "\r\nNote: " + string.Join("  ", ctx.Notes);
            if (ctx.Notes.Count > 0) header.Height += 18;

            detail.Dock = DockStyle.Bottom;
            detail.Height = 80;
            detail.Multiline = true;
            detail.ReadOnly = true;
            detail.ScrollBars = ScrollBars.Vertical;
            detail.Font = new Font("Consolas", 9f);

            var bottom = new FlowLayoutPanel();
            bottom.Dock = DockStyle.Bottom;
            bottom.Height = 44;
            bottom.FlowDirection = FlowDirection.RightToLeft;
            bottom.Padding = new Padding(8, 6, 8, 6);
            btnClose.Text = preview ? "Close" : "Keep everything";
            btnClose.Size = new Size(140, 30);
            btnRemove.Text = "Remove checked";
            btnRemove.Size = new Size(170, 30);
            btnRemove.BackColor = Color.FromArgb(196, 43, 28);
            btnRemove.ForeColor = Color.White;
            btnRemove.FlatStyle = FlatStyle.Flat;
            btnRecommended.Text = "Recommended";
            btnAll.Text = "All";
            btnNone.Text = "None";
            foreach (var b in new[] { btnRecommended, btnAll, btnNone }) b.Size = new Size(105, 30);
            progress.Width = 200;
            progress.Margin = new Padding(3, 8, 12, 3);
            progress.Visible = false;
            bottom.Controls.AddRange(new Control[] { btnClose, btnRemove, progress, btnNone, btnAll, btnRecommended });
            if (preview) btnRemove.Visible = btnRecommended.Visible = btnAll.Visible = btnNone.Visible = false;

            Controls.Add(list);
            Controls.Add(detail);
            Controls.Add(bottom);
            Controls.Add(header);
            Theme.Dialog(this, header, preview ? Theme.Preview : Theme.HeaderBand, list, detail, bottom, btnRemove, btnClose, btnRecommended, btnAll, btnNone);
            CancelButton = btnClose;   // no AcceptButton: Enter never removes anything

            btnClose.Click += delegate { Close(); };
            btnRemove.Click += async delegate { await RemoveAsync(); };
            btnRecommended.Click += delegate { SetChecks(delegate (Leftover l) { return l.DefaultChecked; }); };
            btnAll.Click += delegate { SetChecks(delegate (Leftover l) { return true; }); };
            btnNone.Click += delegate { SetChecks(delegate (Leftover l) { return false; }); };
            FormClosing += delegate (object s, FormClosingEventArgs e)
            {
                if (running) { e.Cancel = true; return; }
                if (!finished && !preview) Log.Info("Leftover review closed: everything kept.");
            };
            UpdateButtons();
            Shown += delegate { btnClose.Focus(); };
        }

        void SetChecks(Predicate<Leftover> p)
        {
            foreach (ListViewItem row in list.Items) row.Checked = p((Leftover)row.Tag);
            UpdateButtons();
        }

        int CheckedCount { get { return list.CheckedItems.Count; } }

        void UpdateButtons()
        {
            if (running || finished) return;
            btnRemove.Enabled = CheckedCount > 0;
            btnRemove.Text = "Remove checked (" + CheckedCount + ")";
        }

        void ShowDetail()
        {
            if (list.SelectedItems.Count == 0) { detail.Text = ""; return; }
            var l = (Leftover)list.SelectedItems[0].Tag;
            var lines = new List<string>();
            lines.Add(l.KindText + ": " + Sanitize.Clean(l.Display, 2000));
            if (l.Kind == LeftoverKind.RunValue) lines.Add("Command: " + Sanitize.Clean(l.ValueData, 2000));
            lines.Add("Found because: " + Sanitize.Clean(l.Note, 1000));
            if (l.Kind == LeftoverKind.DriverPackage) lines.Add("Removal: pnputil /export-driver to the quarantine, then pnputil /delete-driver (no /force). Restore re-adds it.");
            else
            lines.Add(l.Kind == LeftoverKind.Folder || l.Kind == LeftoverKind.Shortcut
                ? "Removal: moved to the quarantine (restorable)" : "Removal: backed up to the quarantine, then deleted (restorable)");
            detail.Text = string.Join("\r\n", lines);
        }

        async Task RemoveAsync()
        {
            var todo = new List<ListViewItem>();
            foreach (ListViewItem row in list.CheckedItems) todo.Add(row);
            if (todo.Count == 0) return;
            int services = todo.FindAll(delegate (ListViewItem r) { return ((Leftover)r.Tag).Kind == LeftoverKind.Service; }).Count;
            int drivers = todo.FindAll(delegate (ListViewItem r) { return ((Leftover)r.Tag).Kind == LeftoverKind.DriverPackage; }).Count;
            if (MessageBox.Show(this, "Remove " + todo.Count + " leftover item(s)?" +
                    (services > 0 ? "\r\n\r\n" + services + " service(s) will be stopped and deleted." : "") +
                    (drivers > 0 ? "\r\n\r\n" + drivers + " driver package(s) will be exported to the quarantine, then removed from the driver store. Windows refuses any that a device uses." : "") +
                    "\r\n\r\nEverything is quarantined or backed up and can be restored from Quarantine….",
                    "Confirm cleanup", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                return;

            running = true;
            btnRemove.Enabled = btnRecommended.Enabled = btnAll.Enabled = btnNone.Enabled = false;
            btnClose.Enabled = false;
            progress.Maximum = todo.Count;
            progress.Value = 0;
            progress.Visible = true;
            Log.Info("Leftover cleanup confirmed: " + todo.Count + " item(s).");

            var removed = new Dictionary<AppEntry, int>();
            var kept = new Dictionary<AppEntry, int>();
            // Services first (they may hold files open), then tasks / startup, shortcuts, registry, folders last.
            todo.Sort(delegate (ListViewItem a, ListViewItem b) { return Order((Leftover)a.Tag).CompareTo(Order((Leftover)b.Tag)); });
            await Task.Run(delegate
            {
                int n = 0;
                foreach (var row in todo)
                {
                    var l = (Leftover)row.Tag;
                    var r = row;
                    BeginInvoke((Action)delegate { r.SubItems[5].Text = "Working…"; r.EnsureVisible(); });
                    string res = Leftovers.Remove(l, ctx);
                    l.Status = res;
                    bool ok = !res.StartsWith("Kept");
                    var d = ok ? removed : kept;
                    int c; d.TryGetValue(l.App, out c); d[l.App] = c + 1;
                    int done = ++n;
                    BeginInvoke((Action)delegate
                    {
                        r.SubItems[5].Text = res;
                        r.ForeColor = ok ? Theme.Ok : Theme.Danger;
                        progress.Value = done;
                    });
                }
            });

            foreach (var l in leftovers)
            {
                int a, b;
                removed.TryGetValue(l.App, out a);
                kept.TryGetValue(l.App, out b);
                Summary[l.App] = a + " leftover(s) removed" + (b > 0 ? ", " + b + " kept" : "");
            }
            running = false;
            finished = true;
            internalChange = true;
            internalChange = false;
            int total = 0; foreach (var v in removed.Values) total += v;
            header.Text = "Done. " + total + " of " + todo.Count + " item(s) removed. Anything removed can be restored from Quarantine…." +
                          (Log.FilePath != null ? "\r\nLog: " + Log.FilePath : "");
            btnClose.Text = "Close";
            btnClose.Enabled = true;
            btnRemove.Visible = btnRecommended.Visible = btnAll.Visible = btnNone.Visible = false;
        }

        static int Order(Leftover l)
        {
            switch (l.Kind)
            {
                case LeftoverKind.Service: return 0;
                case LeftoverKind.DriverPackage: return 1;
                case LeftoverKind.Task: return 1;
                case LeftoverKind.RunValue: return 2;
                case LeftoverKind.Shortcut: return 3;
                case LeftoverKind.RegKey: return 4;
                default: return 5;
            }
        }
    }
}
