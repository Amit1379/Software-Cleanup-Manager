using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace InstalledSoftwareManager
{
    /// <summary>
    /// Elevated step. Receives only registry references, re-reads and re-validates everything itself,
    /// shows the authoritative confirmation, then runs uninstallers one at a time.
    /// </summary>
    internal sealed class BrokerForm : Form
    {
        readonly string ConfirmWord = "UNINSTALL";
        static readonly TimeSpan PerAppTimeout = TimeSpan.FromMinutes(60);

        sealed class Item
        {
            public string Ref;
            public AppEntry Entry;
            public Assessment Check;
            public ListViewItem Row;
            public Footprint Fp;          // taken before the uninstaller runs
            public int FoundNow;          // items attributed to the app right now (preview)
            public bool Removed;          // removal confirmed: eligible for the leftover scan
            public bool Force;            // force-remove mode: the uninstaller is NOT run
            public string ForceBlock;     // why force removal is refused
            public readonly List<string> ForceWarn = new List<string>();
            public bool Runnable
            {
                get
                {
                    if (Force) return Entry != null && ForceBlock == null;
                    return Entry != null && Check != null && !Check.Blocked;
                }
            }
        }

        readonly List<Item> items = new List<Item>();
        readonly bool silent;
        readonly bool cleanup;
        readonly bool dryRun;
        readonly bool force;
        readonly Button btnSave = new Button();
        List<AppEntry> inventory = new List<AppEntry>();
        ScanContext ctx;
        readonly ShellUser shell;
        readonly ListView list = new ListView();
        readonly Label header = new Label();
        readonly TextBox detail = new TextBox();
        readonly Label typeLabel = new Label();
        readonly TextBox typeBox = new TextBox();
        readonly Button btnGo = new Button();
        readonly Button btnCancel = new Button();
        readonly ProgressBar progress = new ProgressBar();
        bool needTyped, running, finished;
        volatile bool stopRequested;

        /// <param name="dryRun">Preview only: same evaluation as a real run, but nothing is executed or changed.</param>
        /// <param name="force">Force remove: never runs the uninstaller; backs up + deletes the entry, then the leftover review.</param>
        public BrokerForm(IList<string> refs, bool silent, bool cleanup, string logNote, bool dryRun = false, bool force = false)
        {
            this.dryRun = dryRun;
            this.force = force;
            if (force) { cleanup = true; silent = false; ConfirmWord = "FORCE"; }
            this.silent = silent;
            this.cleanup = cleanup;
            shell = ShellUser.Acquire();
            if (shell.Error != null) Log.Warn(shell.Error);
            else Log.Info("Shell user SID=" + shell.Sid + " elevated=" + shell.Elevated);
            if (cleanup)
            {
                try
                {
                    inventory = Inventory.Scan();
                    ctx = Leftovers.BuildContext(inventory, shell);
                }
                catch (Exception ex) { Log.Error("Leftover scan setup failed: " + ex.Message); }
            }

            Text = dryRun ? "Dry run - preview only, nothing will be changed"
                 : force ? "Confirm FORCE REMOVE - Administrator"
                 : cleanup ? "Confirm clean uninstall - Administrator" : "Confirm uninstall - Administrator";
            Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            Font = new Font("Segoe UI", 9f);
            StartPosition = FormStartPosition.CenterScreen;
            Size = new Size(1150, 640);
            MinimumSize = new Size(800, 450);
            TopMost = true;
            AutoScaleMode = AutoScaleMode.Font;

            list.View = View.Details;
            list.FullRowSelect = true;
            list.HideSelection = false;
            list.MultiSelect = false;
            list.Dock = DockStyle.Fill;
            list.Columns.Add("Application", 260);
            list.Columns.Add("Version", 90);
            list.Columns.Add("Publisher", 150);
            list.Columns.Add("Scope", 110);
            list.Columns.Add("Signature", 190);
            list.Columns.Add("Status", 320);
            if (cleanup) list.Columns.Add("Leftovers", 420);
            list.SelectedIndexChanged += delegate { ShowDetail(); };
            if (dryRun && cleanup) list.DoubleClick += delegate { PreviewLeftovers(); };

            header.Dock = DockStyle.Top;
            header.Height = 70;
            header.Padding = new Padding(10, 8, 10, 4);
            header.Font = new Font(Font.FontFamily, 10f, FontStyle.Bold);

            detail.Dock = DockStyle.Bottom;
            detail.Height = 110;
            detail.Multiline = true;
            detail.ReadOnly = true;
            detail.ScrollBars = ScrollBars.Vertical;
            detail.Font = new Font("Consolas", 9f);

            var bottom = new FlowLayoutPanel();
            bottom.Dock = DockStyle.Bottom;
            bottom.Height = 44;
            bottom.FlowDirection = FlowDirection.RightToLeft;
            bottom.Padding = new Padding(8, 6, 8, 6);
            btnCancel.Text = "Cancel";
            btnCancel.Size = new Size(150, 30);
            btnGo.Text = force ? "Force remove" : cleanup ? "Clean uninstall" : "Uninstall";
            btnGo.Size = new Size(150, 30);
            btnGo.BackColor = Color.FromArgb(196, 43, 28);
            btnGo.ForeColor = Color.White;
            btnGo.FlatStyle = FlatStyle.Flat;
            btnGo.Enabled = false;
            typeBox.Width = 140;
            typeBox.Margin = new Padding(3, 6, 12, 3);
            typeLabel.AutoSize = true;
            typeLabel.Margin = new Padding(3, 9, 3, 3);
            progress.Width = 220;
            progress.Margin = new Padding(3, 8, 12, 3);
            progress.Visible = false;
            bottom.Controls.AddRange(new Control[] { btnCancel, btnGo, typeBox, typeLabel, progress });
            if (dryRun)
            {
                btnSave.Text = "Save report…";
                btnSave.Size = new Size(130, 30);
                btnSave.Click += delegate { SaveReport(); };
                bottom.Controls.Add(btnSave);
            }

            Controls.Add(list);
            Controls.Add(detail);
            Controls.Add(bottom);
            Controls.Add(header);
            Theme.Dialog(this, header, dryRun ? Theme.Preview : force ? Theme.WarnBand : Theme.HeaderBand, list, detail, bottom, dryRun ? null : btnGo, btnCancel, btnSave, dryRun ? btnGo : null);

            CancelButton = btnCancel;   // Esc = cancel; there is deliberately no AcceptButton (Enter never confirms)
            btnCancel.Click += delegate { OnCancel(); };
            btnGo.Click += async delegate { await RunAsync(); };
            typeBox.TextChanged += delegate { UpdateGo(); };
            FormClosing += OnClosing;

            Log.Info((dryRun ? "DRY RUN" : "Broker") + " started. Items=" + refs.Count + " silent=" + silent + " cleanup=" + cleanup);
            if (logNote != null) Log.Warn(logNote);
            foreach (var r in refs) Evaluate(r);
            Layout0(logNote);
            Shown += delegate { btnCancel.Focus(); TopMost = false; Activate(); };
        }

        string RunAsSid { get { return shell.Error == null ? shell.Sid : null; } }

        Assessment AssessEntry(AppEntry e, IntPtr lockedHandle)
        {
            Func<string, string> expand = e.Scope == AppScope.User
                ? (Func<string, string>)shell.Expand
                : Environment.ExpandEnvironmentVariables;
            return Planner.Assess(e, silent, RunAsSid, shell.Error, shell.Elevated, expand, true, lockedHandle);
        }

        void Evaluate(string r)
        {
            var it = new Item();
            it.Ref = r;
            it.Force = force;
            try
            {
                it.Entry = Inventory.Load(r);
                if (it.Entry != null) it.Check = AssessEntry(it.Entry, IntPtr.Zero);
            }
            catch (Exception ex)
            {
                Log.Error("Evaluate failed: " + ex.Message);
            }
            if (force && it.Entry != null) AssessForce(it);

            if (cleanup && it.Runnable && ctx != null)
            {
                try
                {
                    Func<string, string> ex2 = it.Entry.Scope == AppScope.User ? (Func<string, string>)shell.Expand : Environment.ExpandEnvironmentVariables;
                    it.Fp = Leftovers.TakeFootprint(it.Entry, it.Check.Plan, ex2, ctx);
                    it.FoundNow = Leftovers.Scan(it.Entry, it.Fp, ctx).Count;
                }
                catch (Exception ex) { Log.Error("Footprint failed: " + ex.Message); }
            }

            var e = it.Entry;
            string status = e == null ? "Skipped: entry no longer exists or reference is invalid"
                          : it.Check == null ? "Blocked: evaluation failed"
                          : it.Check.Summary;
            if (force && e != null)
                status = it.ForceBlock != null ? "Refused: " + it.ForceBlock
                       : (dryRun ? "Would force-remove" : "Will force-remove") + " (uninstaller is NOT run)" +
                         (it.ForceWarn.Count > 0 ? " - caution: " + it.ForceWarn[0] : "");
            else if (dryRun && it.Runnable)
                status = "Would uninstall" + (it.Check.Warnings.Count > 0 ? " - caution: " + it.Check.Warnings[0] : "");
            it.Row = new ListViewItem(new[] {
                e != null ? e.Name : "(unknown)", e != null ? e.Version : "", e != null ? e.Publisher : "",
                e != null ? e.ScopeText : "", it.Check != null ? it.Check.SignatureText : "", status });
            if (cleanup) it.Row.SubItems.Add(DescribeFp(it));
            if (!it.Runnable) it.Row.ForeColor = SystemColors.GrayText;
            else if (force ? it.ForceWarn.Count > 0 : it.Check.Warnings.Count > 0) it.Row.ForeColor = Theme.Warn;
            it.Row.Tag = it;
            list.Items.Add(it.Row);
            items.Add(it);

            if (e != null && it.Check != null)
                Log.Info("Evaluated: " + e.Name + " | " + e.ScopeText + " | plan=" +
                         (it.Check.Plan != null ? it.Check.Plan.CommandLine : "-") + " | " + status + " | " + it.Check.SignatureText);
        }

        /// <summary>Force removal deletes only registry data and moves files reversibly - nothing is executed.</summary>
        void AssessForce(Item it)
        {
            var e = it.Entry;
            if (e.NoRemove) { it.ForceBlock = "the publisher marked this entry as not removable (NoRemove)"; return; }
            if (e.Scope == AppScope.User && (shell.Error != null || !string.Equals(e.Sid, shell.Sid, StringComparison.OrdinalIgnoreCase)))
            { it.ForceBlock = "belongs to another user (only your own per-user entries can be force-removed)"; return; }
            if (Sanitize.HasControlChars(e.SubKey) || e.SubKey.IndexOf('"') >= 0) { it.ForceBlock = "unusual registry key name"; return; }
            if (it.Check != null && !it.Check.Blocked)
                it.ForceWarn.Add("the uninstaller looks usable - a normal clean uninstall removes the app properly; force only if it fails");
            if (e.WindowsInstaller)
                it.ForceWarn.Add("Windows Installer product: its MSI registration stays (use only when msiexec can no longer remove it)");
            if (it.Check != null)
                foreach (var w in it.Check.Warnings)
                    if (w.IndexOf("runtime", StringComparison.OrdinalIgnoreCase) >= 0 || w.IndexOf("driver", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        w.IndexOf("security", StringComparison.OrdinalIgnoreCase) >= 0)
                        it.ForceWarn.Add(w);
        }

        void Layout0(string logNote)
        {
            int runnable = 0, warned = 0;
            foreach (var it in items)
            {
                if (!it.Runnable) continue;
                runnable++;
                if (force ? it.ForceWarn.Count > 0 : it.Check.Warnings.Count > 0) warned++;
            }
            int skipped = items.Count - runnable;
            // Leftover removal has its own review + confirmation after the uninstallers ran, and is reversible.
            needTyped = runnable > 1 || warned > 0 || silent || force;

            if (dryRun)
            {
                int elevated = 0, asUser = 0;
                foreach (var it in items)
                    if (it.Runnable) { if (it.Entry.Scope == AppScope.User) asUser++; else elevated++; }
                header.Text = "DRY RUN - nothing will be uninstalled or changed.  Would " + (force ? "force-remove " : "uninstall ") + runnable +
                              " (" + elevated + " elevated, " + asUser + " as you), skip " + skipped + "." +
                              (silent ? "  Silent mode." : "") + (cleanup ? "  Double-click an app to see its leftovers." : "") +
                              "\r\nA real run would ask for UAC" + (needTyped ? " and for typing " + ConfirmWord : "") +
                              ", and re-checks everything first (other users' apps are only visible to the elevated run).";
                btnGo.Visible = typeBox.Visible = typeLabel.Visible = false;
                btnCancel.Text = "Close";
                if (list.Items.Count > 0) list.Items[0].Selected = true;
                return;
            }

            if (runnable == 0)
            {
                header.Text = force ? "None of the selected entries can be force-removed. See the Status column."
                                    : "None of the selected applications can be uninstalled safely. See the Status column.";
                btnGo.Visible = typeBox.Visible = typeLabel.Visible = false;
                btnCancel.Text = "Close";
                return;
            }
            if (force)
                header.Text = "FORCE REMOVE " + runnable + " entr" + (runnable == 1 ? "y" : "ies") + ": the uninstaller is NOT run." +
                              (skipped > 0 ? "  " + skipped + " refused." : "") +
                              "\r\nEach Apps entry is backed up to the quarantine and deleted, then the leftover scan lists the app's files, keys, shortcuts," +
                              "\r\nstartup entries, services and tasks for your review. Everything can be restored from Quarantine…." +
                              (logNote != null ? "\r\n" + logNote : "");
            else
            header.Text = runnable + " application(s) will be " + (cleanup ? "clean-" : "") + "uninstalled, one at a time. The uninstall itself cannot be undone." +
                          (skipped > 0 ? "  " + skipped + " will be skipped." : "") +
                          (silent ? "  SILENT mode." : "") +
                          (cleanup ? "\r\nCLEAN UNINSTALL: afterwards the tool scans for leftover folders, registry keys, shortcuts, startup entries, services and tasks, and lets you review them before anything is removed (reversibly)." : "") +
                          (logNote != null ? "\r\n" + logNote : "");
            if (needTyped)
            {
                typeLabel.Text = "Type " + ConfirmWord + " to confirm:";
            }
            else
            {
                typeLabel.Visible = typeBox.Visible = false;
            }
            UpdateGo();
            if (list.Items.Count > 0) list.Items[0].Selected = true;
        }

        void SaveReport()
        {
            using (var d = new SaveFileDialog())
            {
                d.Title = "Save dry-run report";
                d.Filter = "CSV files (*.csv)|*.csv";
                d.FileName = "UninstallDryRun_" + Environment.MachineName + "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".csv";
                if (d.ShowDialog(this) != DialogResult.OK) return;
                var sb = new System.Text.StringBuilder();
                sb.AppendLine("\"Application\",\"Version\",\"Publisher\",\"Scope\",\"Verdict\",\"RunsAs\",\"Command\",\"Signature\",\"Blocked\",\"Cautions\",\"Cleanup\"");
                foreach (var it in items)
                {
                    var e = it.Entry;
                    var a = it.Check;
                    sb.AppendLine(string.Join(",", new[] {
                        Sanitize.Csv(e != null ? e.Name : "(unknown)"), Sanitize.Csv(e != null ? e.Version : ""),
                        Sanitize.Csv(e != null ? e.Publisher : ""), Sanitize.Csv(e != null ? e.ScopeText : ""),
                        Sanitize.Csv(it.Row.SubItems[5].Text),
                        Sanitize.Csv(!it.Runnable ? "" : e.Scope == AppScope.User ? "standard user" : "administrator"),
                        Sanitize.Csv(a != null && a.Plan != null ? a.Plan.CommandLine : ""),
                        Sanitize.Csv(a != null ? a.SignatureText : ""),
                        Sanitize.Csv(a != null ? string.Join(" | ", a.Blocks) : ""),
                        Sanitize.Csv(a != null ? string.Join(" | ", a.Warnings) : ""),
                        Sanitize.Csv(cleanup ? DescribeFp(it) : "") }));
                }
                try
                {
                    System.IO.File.WriteAllText(d.FileName, sb.ToString(), new System.Text.UTF8Encoding(true));
                    Log.Info("Dry-run report saved: " + d.FileName);
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, "Could not save the report:\r\n\r\n" + ex.Message, "Save failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
        }

        void UpdateGo()
        {
            if (running || finished) return;
            btnGo.Enabled = !needTyped || typeBox.Text.Trim() == ConfirmWord;
        }

        void ShowDetail()
        {
            if (list.SelectedItems.Count == 0) { detail.Text = ""; return; }
            var it = (Item)list.SelectedItems[0].Tag;
            var lines = new List<string>();
            if (force)
            {
                lines.Add("FORCE REMOVE - the uninstaller is not run. Registered uninstall command (ignored): " +
                          (it.Entry != null ? Sanitize.Clean(it.Entry.RawUninstall, 1000) : ""));
                if (it.ForceBlock != null) lines.Add("REFUSED: " + it.ForceBlock);
                foreach (var w in it.ForceWarn) lines.Add("CAUTION: " + w);
                if (it.Check != null) foreach (var b in it.Check.Blocks) lines.Add("Why a normal uninstall is not possible: " + b);
            }
            else if (it.Check != null && it.Check.Plan != null) lines.Add((dryRun ? "Would run: " : "Will run: ") + Sanitize.Clean(it.Check.Plan.CommandLine, 2000) +
                (it.Entry.Scope == AppScope.User ? "   [as your standard user, NOT elevated]" : "   [elevated]"));
            if (it.Check != null && !force)
            {
                foreach (var b in it.Check.Blocks) lines.Add("BLOCKED: " + b);
                foreach (var w in it.Check.Warnings) lines.Add("CAUTION: " + w);
            }
            if (it.Entry != null && !string.IsNullOrEmpty(it.Entry.InstallLocation)) lines.Add("Location: " + it.Entry.InstallLocation);
            if (it.Fp != null)
            {
                lines.Add("Leftover scan covers: " + string.Join(", ", it.Fp.Anchors.ConvertAll(delegate (string a) { return Sanitize.Clean(a, 300); })) +
                          (it.Fp.Anchors.Count == 0 ? "(no folders)" : "") + "  + registry/shortcuts/startup/services/tasks matching " +
                          string.Join(" / ", it.Fp.Names));
                if (dryRun) lines.Add("Double-click to list the " + it.FoundNow + " item(s) that belong to it right now.");
            }
            detail.Text = string.Join("\r\n", lines);
        }

        string DescribeFp(Item it)
        {
            if (!it.Runnable) return "";
            if (it.Fp == null) return ctx == null ? "leftover scan unavailable" : "footprint failed - no leftover scan";
            return (dryRun ? "Would scan after uninstall" : "Scan after uninstall") + " - " + it.FoundNow + " item(s) belong to it now";
        }

        void PreviewLeftovers()
        {
            if (list.SelectedItems.Count == 0) return;
            var it = (Item)list.SelectedItems[0].Tag;
            if (it.Fp == null) return;
            var found = Leftovers.Scan(it.Entry, it.Fp, ctx);
            using (var f = new LeftoverForm(found, ctx, true)) f.ShowDialog(this);
        }

        void OnCancel()
        {
            if (running)
            {
                stopRequested = true;
                btnCancel.Enabled = false;
                btnCancel.Text = "Stopping after current…";
                Log.Warn("Stop requested by user.");
                return;
            }
            Close();
        }

        void OnClosing(object sender, FormClosingEventArgs e)
        {
            if (running)
            {
                e.Cancel = true;
                MessageBox.Show(this, "An uninstaller is still running. Use \"Stop after current\" and wait for it to finish.",
                    "Please wait", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            else if (!finished)
            {
                Log.Info("Batch cancelled at confirmation.");
            }
        }

        void SetStatus(Item it, string s)
        {
            BeginInvoke((Action)delegate
            {
                it.Row.SubItems[5].Text = s;
                it.Row.EnsureVisible();
            });
        }

        async Task RunAsync()
        {
            running = true;
            btnGo.Enabled = false;
            typeBox.Enabled = false;
            btnCancel.Text = "Stop after current";
            progress.Visible = true;
            var todo = items.FindAll(delegate (Item i) { return i.Runnable; });
            progress.Maximum = todo.Count;
            Log.Info("CONFIRMED by " + Environment.UserDomainName + "\\" + Environment.UserName + ". Running " + todo.Count + " item(s).");

            int ok = 0, failed = 0, other = 0;
            await Task.Run(delegate
            {
                for (int n = 0; n < todo.Count; n++)
                {
                    var it = todo[n];
                    if (stopRequested) { SetStatus(it, "Not run (stopped)"); other++; continue; }
                    SetStatus(it, "Running… (" + (n + 1) + "/" + todo.Count + ")");
                    bool stopBatch;
                    string outcome = Execute(it, out stopBatch);
                    SetStatus(it, outcome);
                    if (outcome.StartsWith("Removed")) ok++;
                    else if (outcome.StartsWith("Failed") || outcome.StartsWith("Blocked") || outcome.StartsWith("Timed out")) failed++;
                    else other++;
                    int done = n + 1;
                    BeginInvoke((Action)delegate { progress.Value = done; });
                    if (stopBatch) stopRequested = true;
                }
            });

            string summary = "Finished. Removed: " + ok + "   Failed/blocked: " + failed + "   Other: " + other;
            if (cleanup && items.Exists(delegate (Item i) { return i.Removed && i.Fp != null; }))
            {
                header.Text = summary + "\r\nScanning for leftovers…";
                await ReviewLeftoversAsync();
            }
            running = false;
            finished = true;
            Log.Info(summary);
            header.Text = summary + (Log.FilePath != null ? "\r\nLog: " + Log.FilePath : "");
            btnCancel.Text = "Close";
            btnCancel.Enabled = true;
            typeBox.Visible = typeLabel.Visible = btnGo.Visible = false;
        }

        /// <summary>Runs one item. Everything is re-derived and re-checked after the file is locked.</summary>
        string Execute(Item it, out bool stopBatch)
        {
            stopBatch = false;
            string name = it.Entry.Name;
            Log.Info("---- " + name);
            if (force) return ExecuteForce(it);

            if (!Launcher.WaitForMsiIdle(TimeSpan.FromMinutes(10), delegate { return stopRequested; }))
                return Fail(name, "Not run: another installation is still in progress");

            var fresh = Inventory.Load(it.Ref);
            if (fresh == null) return WithCleanup(it, it.Entry, false, "Removed (entry was already gone)");

            Func<string, string> expand = fresh.Scope == AppScope.User ? (Func<string, string>)shell.Expand : Environment.ExpandEnvironmentVariables;
            string err;
            var plan = Planner.BuildPlan(fresh, silent, expand, out err);
            if (plan == null) return Fail(name, "Blocked: " + err);
            if (!plan.SameAs(it.Check.Plan)) return Fail(name, "Blocked: the uninstall command changed after you confirmed");

            FileStream lockFs = null;
            try
            {
                // Deny write/delete to everyone else from now until the uninstaller exits (TOCTOU).
                if (!plan.IsMsi) lockFs = new FileStream(plan.Exe, FileMode.Open, FileAccess.Read, FileShare.Read);
                var check = AssessEntry(fresh, lockFs != null ? lockFs.SafeFileHandle.DangerousGetHandle() : IntPtr.Zero);
                if (check.Blocked) return Fail(name, "Blocked: " + check.Blocks[0]);
                if (check.Warnings.Count > it.Check.Warnings.Count)
                    return Fail(name, "Blocked: new safety warning since confirmation: " + check.Warnings[check.Warnings.Count - 1]);

                IntPtr token = fresh.Scope == AppScope.User ? shell.Token : IntPtr.Zero;
                Log.Info("Launch " + (token != IntPtr.Zero ? "(as standard user)" : "(elevated)") + ": " + plan.CommandLine);

                LaunchResult r = null;
                for (int attempt = 1; attempt <= 3; attempt++)
                {
                    DateTime t0 = DateTime.Now;
                    r = Launcher.Run(plan, token, PerAppTimeout, delegate { if (lockFs != null) { lockFs.Dispose(); lockFs = null; } });
                    Log.Info("Exit=" + r.ExitCode + " timedOut=" + r.TimedOut + " tree=" + r.TrackedTree +
                             " seconds=" + (int)(DateTime.Now - t0).TotalSeconds + (r.Error != null ? " error=" + r.Error : ""));
                    if (r.Error != null || r.ExitCode != 1618) break;
                    Log.Warn("MSI busy (1618); waiting and retrying (" + attempt + "/3).");
                    Thread.Sleep(15000);
                    Launcher.WaitForMsiIdle(TimeSpan.FromMinutes(10), delegate { return stopRequested; });
                }

                if (r.Error != null) return Fail(name, "Failed to start: " + r.Error);
                if (r.TimedOut) { stopBatch = true; return Fail(name, "Timed out after " + PerAppTimeout.TotalMinutes + " min (still running) - batch stopped"); }
                if (r.ExitCode == 1641) stopBatch = true;

                bool gone = !Inventory.Exists(fresh);
                switch (r.ExitCode)
                {
                    case 1602:
                    case 1223: return Done(name, "Cancelled in the uninstaller");
                    case 1605: return WithCleanup(it, fresh, !gone, gone ? "Removed (was not installed)" : "Removed (orphaned entry: MSI reports not installed)");
                    case 1641: return Done(name, (gone ? "Removed" : "Pending") + " - Windows is restarting; batch stopped" + (cleanup ? " (cleanup skipped)" : ""));
                    case 3010:
                        if (!gone) return Done(name, "Pending - restart required" + (cleanup ? " (cleanup skipped)" : ""));
                        return WithCleanup(it, fresh, false, "Removed - restart required");
                }
                if (gone) return WithCleanup(it, fresh, false, "Removed" + (r.ExitCode != 0 ? " (exit " + r.ExitCode + ")" : ""));
                if (r.ExitCode == 0) return Done(name, "Uninstaller finished but the entry is still present (cancelled or needs restart?)" + (cleanup ? " - cleanup skipped" : ""));
                return Fail(name, "Failed (exit code " + r.ExitCode + ")");
            }
            catch (Exception ex)
            {
                return Fail(name, "Failed: " + ex.Message);
            }
            finally
            {
                if (lockFs != null) lockFs.Dispose();
            }
        }

        string ExecuteForce(Item it)
        {
            string name = it.Entry.Name;
            var fresh = Inventory.Load(it.Ref);
            if (fresh == null) { it.Removed = true; return Done(name, "Removed (entry was already gone)"); }
            if (fresh.NoRemove || fresh.SubKey != it.Entry.SubKey) return Fail(name, "Blocked: the entry changed after you confirmed");
            if (ctx == null) return Fail(name, "Blocked: leftover scanner unavailable (see log)");
            var l = Leftovers.UninstallEntry(fresh, it.Entry);
            Log.Info("FORCE REMOVE " + name + ": " + l.Display + " (uninstaller not run: " + Sanitize.Clean(fresh.RawUninstall, 500) + ")");
            string r = Leftovers.Remove(l, ctx);
            if (Inventory.Exists(fresh)) return Fail(name, "Failed: entry still present (" + r + ")");
            it.Removed = true;
            return Done(name, "Removed (forced) - Apps entry backed up to quarantine and deleted" +
                              (fresh.WindowsInstaller ? "; MSI registration left in place" : ""));
        }

        /// <summary>Only ever called once removal is confirmed (entry gone) or MSI reports the product not installed.</summary>
        string WithCleanup(Item it, AppEntry e, bool orphaned, string outcome)
        {
            it.Removed = true;
            if (it.Fp != null) it.Fp.OrphanedEntry = orphaned;
            return Done(e.Name, outcome);
        }

        /// <summary>After the whole batch: re-scan against the post-uninstall state and let the user pick what goes.</summary>
        async Task ReviewLeftoversAsync()
        {
            var removed = items.FindAll(delegate (Item i) { return i.Removed && i.Fp != null; });
            var found = new List<Leftover>();
            ScanContext now = null;
            await Task.Run(delegate
            {
                try
                {
                    Thread.Sleep(3000);   // uninstallers often finish deleting files in a detached child for a moment
                    now = Leftovers.BuildContext(Inventory.Scan(), shell);
                    foreach (var it in removed) found.AddRange(Leftovers.Scan(it.Entry, it.Fp, now));
                }
                catch (Exception ex) { Log.Error("Leftover scan failed: " + ex.Message); }
            });
            Log.Info("Leftover scan: " + found.Count + " item(s) for " + removed.Count + " app(s).");
            foreach (var l in found) Log.Info("  found " + l.KindText + ": " + l.Display + " (" + l.Note + ")");
            if (now == null) { foreach (var it in removed) it.Row.SubItems[6].Text = "leftover scan failed (see log)"; return; }
            if (found.Count == 0) { foreach (var it in removed) it.Row.SubItems[6].Text = "Clean - nothing left behind"; return; }

            using (var f = new LeftoverForm(found, now, false))
            {
                f.ShowDialog(this);
                foreach (var it in removed)
                {
                    int n = found.FindAll(delegate (Leftover l) { return l.App == it.Entry; }).Count;
                    string s;
                    if (n == 0) s = "Clean - nothing left behind";
                    else if (!f.Summary.TryGetValue(it.Entry, out s)) s = n + " leftover(s) found, kept";
                    it.Row.SubItems[6].Text = s;
                }
            }
        }

        static string Done(string name, string s) { Log.Info("RESULT " + name + ": " + s); return s; }
        static string Fail(string name, string s) { Log.Error("RESULT " + name + ": " + s); return s; }

        protected override void Dispose(bool disposing)
        {
            if (disposing) shell.Dispose();
            base.Dispose(disposing);
        }
    }
}

