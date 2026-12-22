using System;
using System.Collections.Generic;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace InstalledSoftwareManager
{
    /// <summary>Elevated: lists quarantined folders; restores them, or permanently deletes them after a typed confirmation.</summary>
    internal sealed class QuarantineForm : Form
    {
        const string ConfirmWord = "DELETE";
        const int ColStatus = 7;

        readonly ShellUser shell;
        readonly ListView list = new ListView();
        readonly Label header = new Label();
        readonly Label typeLabel = new Label();
        readonly TextBox typeBox = new TextBox();
        readonly Button btnDelete = new Button();
        readonly Button btnRestore = new Button();
        readonly Button btnClose = new Button();
        readonly HashSet<ListViewItem> done = new HashSet<ListViewItem>();
        List<QuarantineItem> items = new List<QuarantineItem>();
        bool running, loaded, internalChange;

        public QuarantineForm()
        {
            shell = ShellUser.Acquire();
            Text = "Quarantine - Administrator";
            Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            Font = new Font("Segoe UI", 9f);
            StartPosition = FormStartPosition.CenterScreen;
            Size = new Size(1250, 580);
            MinimumSize = new Size(860, 380);
            AutoScaleMode = AutoScaleMode.Font;

            list.View = View.Details;
            list.CheckBoxes = true;
            list.FullRowSelect = true;
            list.Dock = DockStyle.Fill;
            list.Columns.Add("Quarantined item", 260);
            list.Columns.Add("Owner", 80);
            list.Columns.Add("Size", 75, HorizontalAlignment.Right);
            list.Columns.Add("Files", 55, HorizontalAlignment.Right);
            list.Columns.Add("Moved on", 115);
            list.Columns.Add("Original location", 300);
            list.Columns.Add("Type", 110);
            list.Columns.Add("Status", 320);
            list.ItemCheck += delegate (object s, ItemCheckEventArgs e)
            {
                if (!internalChange && (running || done.Contains(list.Items[e.Index]))) e.NewValue = e.CurrentValue;   // finished rows are locked
            };
            list.ItemChecked += delegate { UpdateButtons(); };

            header.Dock = DockStyle.Top;
            header.Height = 64;
            header.Padding = new Padding(10, 8, 10, 4);
            header.Font = new Font(Font.FontFamily, 10f, FontStyle.Bold);
            header.Text = "Scanning quarantine folders…";

            var bottom = new FlowLayoutPanel();
            bottom.Dock = DockStyle.Bottom;
            bottom.Height = 44;
            bottom.FlowDirection = FlowDirection.RightToLeft;
            bottom.Padding = new Padding(8, 6, 8, 6);
            btnClose.Text = "Close";
            btnClose.Size = new Size(110, 30);
            btnDelete.Text = "Delete checked permanently";
            btnDelete.Size = new Size(200, 30);
            btnDelete.BackColor = Color.FromArgb(196, 43, 28);
            btnDelete.ForeColor = Color.White;
            btnDelete.FlatStyle = FlatStyle.Flat;
            btnRestore.Text = "Restore checked…";
            btnRestore.Size = new Size(150, 30);
            typeBox.Width = 110;
            typeBox.Margin = new Padding(3, 6, 12, 3);
            typeLabel.AutoSize = true;
            typeLabel.Margin = new Padding(3, 9, 3, 3);
            typeLabel.Text = "Type " + ConfirmWord + " to enable delete:";
            var spacer = new Label { Width = 30 };
            bottom.Controls.AddRange(new Control[] { btnClose, btnDelete, typeBox, typeLabel, spacer, btnRestore });

            Controls.Add(list);
            Controls.Add(bottom);
            Controls.Add(header);
            Theme.Dialog(this, header, Theme.HeaderBand, list, null, bottom, btnDelete, btnRestore, btnClose);

            CancelButton = btnClose;   // no AcceptButton: Enter never deletes or restores
            btnClose.Click += delegate { if (!running) Close(); };
            typeBox.TextChanged += delegate { UpdateButtons(); };
            btnDelete.Click += async delegate { await RunAsync(false); };
            btnRestore.Click += async delegate { await RunAsync(true); };
            FormClosing += delegate (object s, FormClosingEventArgs e) { if (running) e.Cancel = true; };
            Shown += async delegate { btnClose.Focus(); await LoadAsync(); };
            UpdateButtons();
        }

        List<ListViewItem> Checked()
        {
            var r = new List<ListViewItem>();
            foreach (ListViewItem row in list.Items) if (row.Checked && !done.Contains(row)) r.Add(row);
            return r;
        }

        void UpdateButtons()
        {
            var chk = Checked();
            bool anyRestorable = chk.Exists(delegate (ListViewItem r) { return ((QuarantineItem)r.Tag).Origin != null; });
            btnRestore.Enabled = loaded && !running && anyRestorable;
            btnDelete.Enabled = loaded && !running && chk.Count > 0 && typeBox.Text.Trim() == ConfirmWord;
            typeBox.Enabled = loaded && !running;
        }

        async Task LoadAsync()
        {
            var warnings = new List<string>();
            try { items = await Task.Run(delegate { return QuarantineStore.List(shell, warnings); }); }
            catch (Exception ex) { warnings.Add("Scan failed: " + ex.Message); }

            long total = 0;
            foreach (var it in items)
            {
                total += it.Bytes;
                var row = new ListViewItem(new[] {
                    it.Name + (it.IsLink ? "  [link]" : ""),
                    it.Machine ? "Machine" : "You",
                    QuarantineStore.FormatSize(it.Bytes), it.Files.ToString(),
                    it.MovedOn.HasValue ? it.MovedOn.Value.ToString("yyyy-MM-dd HH:mm") : "",
                    it.Origin != null ? Sanitize.Clean(it.Origin, 400) : "(unknown - cannot restore)",
                    it.KindText + (it.Backups.Count > 0 ? " + " + it.Backups.Count + " reg" : ""), "" });
                row.Tag = it;
                row.ToolTipText = Sanitize.Clean(it.Path, 400);
                list.Items.Add(row);
            }
            list.ShowItemToolTips = true;
            foreach (var w in warnings) Log.Warn(w);
            loaded = true;

            if (items.Count == 0)
            {
                header.Text = "The quarantine is empty." + (warnings.Count > 0 ? "\r\n" + warnings[0] : "");
                btnDelete.Visible = btnRestore.Visible = typeBox.Visible = typeLabel.Visible = false;
                return;
            }
            header.Text = items.Count + " quarantined item(s), " + QuarantineStore.FormatSize(total) +
                          ". Check items, then Restore them to their original location or delete them permanently." +
                          (warnings.Count > 0 ? "\r\n" + warnings[0] : "");
            Log.Info("Quarantine listed: " + items.Count + " item(s), " + total + " bytes.");
            UpdateButtons();
        }

        async Task RunAsync(bool restore)
        {
            var rows = Checked();
            if (restore)
            {
                rows = rows.FindAll(delegate (ListViewItem r) { return ((QuarantineItem)r.Tag).Origin != null; });
                var sb = new System.Text.StringBuilder();
                int regs = 0;
                foreach (var r in rows)
                {
                    var it = (QuarantineItem)r.Tag;
                    sb.AppendLine("• " + it.Name + "  →  " + Sanitize.Clean(it.Origin, 200));
                    regs += it.Backups.Count;
                }
                string msg = "Restore " + rows.Count + " item(s) to their original location?\r\n\r\n" + sb +
                             (regs > 0 ? "\r\n" + regs + " registry backup(s) taken during cleanup will be re-imported.\r\n" : "") +
                             "\r\nExisting folders and files are never overwritten; registry keys, startup entries, services and tasks are re-imported from their backups. Restoring files does not re-register an app as installed " +
                             "- reinstall it if it should appear in Apps again.";
                if (MessageBox.Show(this, msg, "Confirm restore", MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                        MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            }

            running = true;
            UpdateButtons();
            btnClose.Enabled = false;
            Log.Info((restore ? "QUARANTINE RESTORE" : "QUARANTINE DELETE") + " CONFIRMED by " +
                     Environment.UserDomainName + "\\" + Environment.UserName + " for " + rows.Count + " item(s)");

            int ok = 0;
            await Task.Run(delegate
            {
                foreach (var row in rows)
                {
                    var it = (QuarantineItem)row.Tag;
                    var r0 = row;
                    BeginInvoke((Action)delegate { r0.SubItems[ColStatus].Text = restore ? "Restoring…" : "Deleting…"; r0.EnsureVisible(); });
                    string r = restore ? QuarantineStore.Restore(it, shell) : QuarantineStore.Delete(it, shell);
                    bool success = r.StartsWith(restore ? "Restored" : "Deleted");
                    if (success) ok++;
                    BeginInvoke((Action)delegate
                    {
                        r0.SubItems[ColStatus].Text = r;
                        if (success) { internalChange = true; r0.Checked = false; internalChange = false; done.Add(r0); r0.ForeColor = SystemColors.GrayText; }
                    });
                }
            });

            running = false;
            btnClose.Enabled = true;
            typeBox.Text = "";
            header.Text = (restore ? "Restored " : "Deleted ") + ok + " of " + rows.Count + " item(s). See the Status column." +
                          (Log.FilePath != null ? "\r\nLog: " + Log.FilePath : "");
            UpdateButtons();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) shell.Dispose();
            base.Dispose(disposing);
        }
    }
}
