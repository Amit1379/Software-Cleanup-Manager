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

        readonly DataGridView grid = new DataGridView();
        readonly ToolStrip bar = new ToolStrip();
        readonly ToolStripTextBox search = new ToolStripTextBox();
        readonly ToolStripButton btnRefresh = new ToolStripButton("Refresh");
        readonly ToolStripButton btnSelectAll = new ToolStripButton("Check visible");
        readonly ToolStripButton btnClear = new ToolStripButton("Uncheck all");
        readonly ToolStripButton btnUninstall = new ToolStripButton("Clean uninstall checked…");
        readonly ToolStripButton btnForce = new ToolStripButton("Force remove…");
        readonly ToolStripButton btnOrphans = new ToolStripButton("Find leftovers…");
        readonly CheckBox chkSilent = new CheckBox();
        readonly CheckBox chkCleanup = new CheckBox();
        readonly CheckBox chkDryRun = new CheckBox();
        readonly ToolStripButton btnDetails = new ToolStripButton("Details");
        readonly ToolStripButton btnExport = new ToolStripButton("Export CSV…");
        readonly ToolStripButton btnLogs = new ToolStripButton("Open log folder");
        readonly ToolStripButton btnEmptyQ = new ToolStripButton("Quarantine…");
        readonly StatusStrip status = new StatusStrip();
        readonly ToolStripStatusLabel lblCount = new ToolStripStatusLabel();
        readonly ToolStripStatusLabel lblChecked = new ToolStripStatusLabel();
        readonly ToolStripStatusLabel lblMode = new ToolStripStatusLabel();

        List<AppEntry> all = new List<AppEntry>();
        readonly Dictionary<string, Assessment> preview = new Dictionary<string, Assessment>(StringComparer.Ordinal);
        readonly HashSet<string> checkedRefs = new HashSet<string>(StringComparer.Ordinal);
        bool busy;

        void UpdateUninstallText()
        {
            string verb = chkCleanup.Checked ? "Clean uninstall" : "Uninstall";
            btnUninstall.Text = chkDryRun.Checked ? "Preview " + verb.ToLowerInvariant() + "…" : verb + " checked…";
        }

        public MainForm()
        {
            Text = "Installed Software Manager " + Program.VersionText;
            Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            StartPosition = FormStartPosition.CenterScreen;
            Size = new Size(1280, 780);
            MinimumSize = new Size(900, 500);
            Font = new Font("Segoe UI", 9f);
            AutoScaleMode = AutoScaleMode.Font;

            // ---- toolbar ----
            bar.GripStyle = ToolStripGripStyle.Hidden;
            bar.Padding = new Padding(6, 4, 6, 4);
            search.Size = new Size(260, 25);
            search.ToolTipText = "Filter by name, publisher, version or location";
            btnUninstall.Font = new Font(Font, FontStyle.Bold);
            btnUninstall.ToolTipText = "Asks for administrator approval (UAC), then shows a detailed confirmation.";
            chkSilent.Text = "Silent";
            chkSilent.BackColor = Color.Transparent;
            chkSilent.AutoSize = true;
            chkCleanup.Text = "Remove leftovers";
            chkCleanup.BackColor = Color.Transparent;
            chkCleanup.AutoSize = true;
            chkCleanup.Checked = true;
            var cleanupHost = new ToolStripControlHost(chkCleanup);
            cleanupHost.ToolTipText = "Clean uninstall (default): after the uninstaller has run, scan for leftover folders, registry keys, shortcuts, startup entries, services and scheduled tasks, and let you review them. Everything removed is quarantined or backed up and can be restored. Untick for a plain uninstall.";
            chkDryRun.Text = "Dry run";
            chkDryRun.BackColor = Color.Transparent;
            chkDryRun.AutoSize = true;
            var dryHost = new ToolStripControlHost(chkDryRun);
            dryHost.ToolTipText = "Preview exactly what would be uninstalled and cleaned up - no admin rights needed, nothing is changed.";
            chkDryRun.CheckedChanged += delegate
            {
                UpdateUninstallText();
                btnUninstall.ToolTipText = chkDryRun.Checked
                    ? "Shows the full safety evaluation for the checked apps. Nothing is run or changed."
                    : "Asks for administrator approval (UAC), then shows a detailed confirmation.";
            };
            chkCleanup.CheckedChanged += delegate { UpdateUninstallText(); };
            var silentHost = new ToolStripControlHost(chkSilent);
            silentHost.ToolTipText = "Use the vendor's quiet uninstall (/qn for MSI). Off = the uninstaller's own UI is shown.";
            bar.Items.AddRange(new ToolStripItem[] {
                new ToolStripLabel("Search:"), search, new ToolStripSeparator(),
                btnRefresh, btnSelectAll, btnClear, new ToolStripSeparator(),
                btnUninstall, cleanupHost, dryHost, silentHost, btnForce, btnOrphans, new ToolStripSeparator(),
                btnDetails, btnExport, btnLogs, btnEmptyQ });

            // ---- grid ----
            grid.Dock = DockStyle.Fill;
            grid.AllowUserToAddRows = false;
            grid.AllowUserToDeleteRows = false;
            grid.AllowUserToResizeRows = false;
            grid.RowHeadersVisible = false;
            grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            grid.MultiSelect = false;
            grid.BackgroundColor = SystemColors.Window;
            grid.BorderStyle = BorderStyle.None;
            grid.AutoGenerateColumns = false;
            grid.ShowCellToolTips = true;

            var chk = new DataGridViewCheckBoxColumn();
            chk.Name = "chk"; chk.HeaderText = ""; chk.Width = 32;
            chk.SortMode = DataGridViewColumnSortMode.NotSortable;
            grid.Columns.Add(chk);
            AddText("Name", "Application", 280);
            AddText("Version", "Version", 110);
            AddText("Publisher", "Publisher", 180);
            AddText("Scope", "Scope", 120);
            AddText("Type", "Type", 50);
            AddText("Status", "Safety check", 300);
            AddText("Date", "Installed", 80);
            var loc = AddText("Location", "Location", 200);
            loc.AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;

            // ---- status ----
            lblCount.Spring = false;
            lblMode.Spring = true;
            lblMode.TextAlign = ContentAlignment.MiddleRight;
            status.Items.AddRange(new ToolStripItem[] { lblCount, lblChecked, lblMode });
            lblMode.Text = Elevation.IsElevated()
                ? "Running elevated (not needed - the uninstall step asks for UAC on its own)"
                : "Standard rights - every uninstall asks for administrator approval (UAC)";

            Controls.Add(grid);
            Controls.Add(bar);
            Controls.Add(status);

            // ---- events ----
            search.TextChanged += delegate { Populate(); };
            btnRefresh.Click += async delegate { await RefreshAsync(); };
            btnSelectAll.Click += delegate { CheckVisible(true); };
            btnClear.Click += delegate { checkedRefs.Clear(); Populate(); };
            btnUninstall.Click += async delegate { await UninstallAsync(false); };
            btnForce.Click += async delegate { await UninstallAsync(true); };
            btnOrphans.Click += async delegate { await FindOrphansAsync(); };
            btnOrphans.ToolTipText = "Finds leftovers of apps that are already uninstalled: broken shortcuts, startup entries, services, tasks and Apps entries, " +
                                     "plus folders and settings keys no installed app claims. You review everything; removal is restorable. " +
                                     "Asks for UAC (with Dry run: preview only, no UAC).";
            btnForce.ToolTipText = "For broken entries (uninstaller missing or failing): does NOT run the uninstaller. Backs up and deletes the Apps entry, " +
                                   "then scans for the app's leftovers for you to review. Everything is restorable. Asks for UAC and for typing FORCE.";
            btnDetails.Click += delegate { ShowDetails(CurrentEntry()); };
            btnExport.Click += delegate { ExportCsv(); };
            btnLogs.Click += delegate { OpenLogs(); };
            btnEmptyQ.ToolTipText = "Restore or permanently delete leftovers removed by a clean uninstall (folders, shortcuts, registry, startup entries, services, tasks). Asks for administrator approval.";
            btnEmptyQ.Click += async delegate { await EmptyQuarantineAsync(); };
            grid.CurrentCellDirtyStateChanged += delegate
            {
                if (grid.IsCurrentCellDirty) grid.CommitEdit(DataGridViewDataErrorContexts.Commit);
            };
            grid.CellValueChanged += OnCellValueChanged;
            // Double-click = details (read-only). It never uninstalls.
            grid.CellDoubleClick += delegate (object s, DataGridViewCellEventArgs e)
            {
                if (e.RowIndex >= 0 && e.ColumnIndex != 0) ShowDetails(grid.Rows[e.RowIndex].Tag as AppEntry);
            };
            Shown += async delegate { await RefreshAsync(); };
        }

        DataGridViewTextBoxColumn AddText(string name, string header, int width)
        {
            var c = new DataGridViewTextBoxColumn();
            c.Name = name; c.HeaderText = header; c.Width = width; c.ReadOnly = true;
            c.SortMode = DataGridViewColumnSortMode.Automatic;
            grid.Columns.Add(c);
            return c;
        }

        void SetBusy(bool b, string msg)
        {
            busy = b;
            foreach (ToolStripItem i in bar.Items) if (!(i is ToolStripLabel)) i.Enabled = !b;
            grid.Enabled = !b;
            UseWaitCursor = b;
            if (msg != null) lblCount.Text = msg;
        }

        async Task RefreshAsync()
        {
            if (busy) return;
            SetBusy(true, "Scanning…");
            try
            {
                string mySid = Elevation.CurrentUserSid();
                var result = await Task.Run(delegate
                {
                    var list = Inventory.Scan();
                    var map = new Dictionary<string, Assessment>(StringComparer.Ordinal);
                    foreach (var e in list)
                        map[e.Ref] = Planner.Assess(e, false, mySid, null, false, Environment.ExpandEnvironmentVariables, false, IntPtr.Zero);
                    return Tuple.Create(list, map);
                });
                all = result.Item1;
                preview.Clear();
                foreach (var kv in result.Item2) preview[kv.Key] = kv.Value;
                var present = new HashSet<string>(StringComparer.Ordinal);
                foreach (var e in all) present.Add(e.Ref);
                checkedRefs.IntersectWith(present);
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
        }

        bool Matches(AppEntry e, string q)
        {
            if (q.Length == 0) return true;
            return Contains(e.Name, q) || Contains(e.Publisher, q) || Contains(e.Version, q) || Contains(e.InstallLocation, q);
        }

        static bool Contains(string s, string q) { return s != null && s.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) >= 0; }

        void Populate()
        {
            string q = search.Text.Trim();
            grid.SuspendLayout();
            grid.CellValueChanged -= OnCellValueChanged;
            grid.Rows.Clear();
            int shown = 0;
            foreach (var e in all)
            {
                if (!Matches(e, q)) continue;
                Assessment a;
                preview.TryGetValue(e.Ref, out a);
                int i = grid.Rows.Add(checkedRefs.Contains(e.Ref), e.Name, e.Version, e.Publisher, e.ScopeText,
                    a != null && a.Plan != null ? (a.Plan.IsMsi ? "MSI" : "EXE") : "",
                    a != null ? a.Summary : "", e.InstallDate, e.InstallLocation);
                var row = grid.Rows[i];
                row.Tag = e;
                if (a != null && a.Blocked)
                {
                    row.Cells[0].ReadOnly = true;
                    row.DefaultCellStyle.ForeColor = SystemColors.GrayText;
                }
                else if (a != null && a.Warnings.Count > 0)
                {
                    row.Cells["Status"].Style.ForeColor = Color.DarkOrange;
                }
                if (a != null) row.Cells["Status"].ToolTipText = string.Join("\r\n", a.Blocks.Concat(a.Warnings));
                shown++;
            }
            grid.CellValueChanged += OnCellValueChanged;
            grid.ResumeLayout();
            lblCount.Text = shown == all.Count ? all.Count + " applications" : shown + " of " + all.Count + " shown";
            UpdateCheckedLabel();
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

        void UpdateCheckedLabel()
        {
            int visibleChecked = 0;
            foreach (DataGridViewRow r in grid.Rows) if (true.Equals(r.Cells[0].Value)) visibleChecked++;
            int hidden = checkedRefs.Count - visibleChecked;
            lblChecked.Text = "Checked: " + checkedRefs.Count + (hidden > 0 ? " (" + hidden + " hidden by filter)" : "");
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

        async Task UninstallAsync(bool force)
        {
            var refs = new List<string>();
            foreach (var e in all) if (checkedRefs.Contains(e.Ref)) refs.Add(e.Ref);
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
                checkedRefs.Clear();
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
                f.Text = "Details - " + e.Name;
                f.Size = new Size(820, 520);
                f.StartPosition = FormStartPosition.CenterParent;
                f.Font = Font;
                var tb = new TextBox();
                tb.Multiline = true; tb.ReadOnly = true; tb.ScrollBars = ScrollBars.Both; tb.WordWrap = false;
                tb.Dock = DockStyle.Fill; tb.Font = new Font("Consolas", 9.5f); tb.Text = sb.ToString();
                f.Controls.Add(tb);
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
