using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Windows.Forms;

[assembly: AssemblyTitle("Installed Software Manager")]
[assembly: AssemblyProduct("Installed Software Manager")]
[assembly: AssemblyDescription("Secure inventory and uninstall tool for Windows")]
[assembly: AssemblyCopyright("Copyright (c) 2026")]
[assembly: AssemblyVersion("5.1.0.0")]
[assembly: AssemblyFileVersion("5.1.0.0")]

namespace InstalledSoftwareManager
{
    internal static class Program
    {
        public const string VersionText = "5.1";

        [STAThread]
        static int Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += delegate (object s, ThreadExceptionEventArgs e) { Fatal(e.Exception); };
            AppDomain.CurrentDomain.UnhandledException += delegate (object s, UnhandledExceptionEventArgs e) { Fatal(e.ExceptionObject as Exception); };

            if (args.Length > 0 && args[0] == "--broker") return RunBroker(args);
            if (args.Length == 1 && args[0] == "--empty-quarantine") return RunEmptyQuarantine();
            if (args.Length == 1 && args[0] == "--orphans") return RunOrphans();
            if (args.Length == 2 && args[0] == "--report") return Report(args[1]);
            if (args.Length >= 2 && args[0] == "--selftest") return SelfTest(args);

            Log.InitUser();
            Log.Info("GUI started v" + VersionText + " elevated=" + Elevation.IsElevated());
            Application.Run(new MainForm());
            return 0;
        }

        static int RunBroker(string[] args)
        {
            if (!Elevation.IsElevated())
            {
                MessageBox.Show("The uninstall step must run with administrator rights.", "Installed Software Manager",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 5;
            }

            bool silent = false, cleanup = false, force = false;
            var refs = new List<string>();
            for (int i = 1; i < args.Length; i++)
            {
                if (args[i] == "--silent") { silent = true; continue; }
                if (args[i] == "--cleanup") { cleanup = true; continue; }
                if (args[i] == "--force") { force = true; continue; }
                AppScope sc; string sid, sk;
                if (!Inventory.TryParseRef(args[i], out sc, out sid, out sk))
                {
                    MessageBox.Show("Invalid request. Nothing was uninstalled.", "Installed Software Manager",
                        MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return 2;
                }
                if (!refs.Contains(args[i])) refs.Add(args[i]);
            }
            if (refs.Count == 0 || refs.Count > MainForm.MaxBatch)
            {
                MessageBox.Show("Invalid batch size. Nothing was uninstalled.", "Installed Software Manager",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 2;
            }

            bool createdNew;
            using (var mutex = new Mutex(true, @"Global\InstalledSoftwareManager.Broker", out createdNew))
            {
                if (!createdNew)
                {
                    MessageBox.Show("Another uninstall batch is already running.", "Installed Software Manager",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return 3;
                }
                string note = Log.InitSecure();
                Application.Run(new BrokerForm(refs, silent, cleanup, note, false, force));
                mutex.ReleaseMutex();
            }
            return 0;
        }

        /// <summary>Elevated: leftovers of apps that are no longer installed, reviewed before anything is removed.</summary>
        static int RunOrphans()
        {
            if (!Elevation.IsElevated())
            {
                MessageBox.Show("Removing leftovers must run with administrator rights.", "Installed Software Manager",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 5;
            }
            bool createdNew;
            using (var mutex = new Mutex(true, @"Global\InstalledSoftwareManager.Broker", out createdNew))
            {
                if (!createdNew)
                {
                    MessageBox.Show("An uninstall batch is running. Try again when it has finished.", "Installed Software Manager",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return 3;
                }
                Log.InitSecure();
                using (var shell = ShellUser.Acquire())
                {
                    Log.Info("Leftover scan (uninstalled apps) started.");
                    var ctx = Leftovers.BuildContext(Inventory.Scan(), shell);
                    var found = Leftovers.FindOrphans(ctx);
                    Log.Info("Leftover scan found " + found.Count + " item(s).");
                    foreach (var l in found) Log.Info("  found " + l.KindText + ": " + l.Display + " (" + l.Note + ")");
                    if (found.Count == 0)
                        MessageBox.Show("No leftovers of uninstalled apps were found.", "Installed Software Manager",
                            MessageBoxButtons.OK, MessageBoxIcon.Information);
                    else
                        Application.Run(new LeftoverForm(found, ctx, false, true));
                }
                mutex.ReleaseMutex();
            }
            return 0;
        }

        static int RunEmptyQuarantine()
        {
            if (!Elevation.IsElevated())
            {
                MessageBox.Show("Emptying the quarantine must run with administrator rights.", "Installed Software Manager",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 5;
            }
            bool createdNew;
            using (var mutex = new Mutex(true, @"Global\InstalledSoftwareManager.Broker", out createdNew))
            {
                if (!createdNew)
                {
                    MessageBox.Show("An uninstall batch is running. Try again when it has finished.", "Installed Software Manager",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return 3;
                }
                Log.InitSecure();
                Application.Run(new QuarantineForm());
                mutex.ReleaseMutex();
            }
            return 0;
        }

        /// <summary>Non-destructive diagnostic: writes the inventory and the safety verdicts to a CSV.</summary>
        static int Report(string path)
        {
            var list = Inventory.Scan();
            string sid = Elevation.CurrentUserSid();
            var sb = new StringBuilder("\"Name\",\"Scope\",\"Type\",\"Command\",\"Signature\",\"Verdict\",\"AllChecks\"\r\n");
            foreach (var e in list)
            {
                var a = Planner.Assess(e, false, sid, null, false, Environment.ExpandEnvironmentVariables, true, IntPtr.Zero);
                var all = new List<string>(a.Blocks);
                all.AddRange(a.Warnings);
                sb.AppendLine(string.Join(",", new[] {
                    Sanitize.Csv(e.Name), Sanitize.Csv(e.ScopeText),
                    Sanitize.Csv(a.Plan == null ? "" : a.Plan.IsMsi ? "MSI" : "EXE"),
                    Sanitize.Csv(a.Plan == null ? "" : a.Plan.CommandLine), Sanitize.Csv(a.SignatureText),
                    Sanitize.Csv(a.Summary), Sanitize.Csv(string.Join(" | ", all)) }));
            }
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
            return 0;
        }

        /// <summary>Developer hook: protected-path verdicts and handle-based rename on folders you own.</summary>
        static int SelfTest(string[] args)
        {
            var sb = new StringBuilder();
            for (int i = 2; i < args.Length; i++)
            {
                if (args[i].StartsWith("qrestore=")) { var q = args[i].Substring(9).Split('|'); sb.AppendLine(QuarantineStore.SelfTestRestore(q[0], q[1])); continue; }
                if (args[i].StartsWith("qdelete=")) { sb.AppendLine(QuarantineStore.SelfTestDelete(args[i].Substring(8))); continue; }
                if (args[i].StartsWith("rename=")) { var p = args[i].Substring(7).Split('|'); sb.AppendLine(Cleanup.SelfTestRename(p[0], p[1])); }
                else sb.AppendLine(Cleanup.SelfTestProtected(args[i]));
            }
            // Read-only leftover attribution for every installed app (what a clean uninstall would look at).
            var inv = Inventory.Scan();
            using (var shell = ShellUser.Acquire())
            {
                var ctx = Leftovers.BuildContext(inv, shell);
                foreach (var n in ctx.Notes) sb.AppendLine("NOTE " + n);
                sb.AppendLine("CONTEXT shortcuts=" + ctx.Shortcuts.Count + " services=" + ctx.Services.Count + " tasks=" + ctx.Tasks.Count + " run=" + ctx.RunValues.Count);
                foreach (var e in inv)
                {
                    string err;
                    Func<string, string> expand = e.Scope == AppScope.User && shell.Token != IntPtr.Zero ? (Func<string, string>)shell.Expand : Environment.ExpandEnvironmentVariables;
                    var plan = Planner.BuildPlan(e, false, expand, out err);
                    var fp = Leftovers.TakeFootprint(e, plan, expand, ctx);
                    var found = Leftovers.Scan(e, fp, ctx);
                    sb.AppendLine("APP " + e.Name + " [" + e.ScopeText + "] names=" + string.Join("/", fp.Names) + " vendors=" + string.Join("/", fp.Vendors) + " anchors=" + string.Join(" ; ", fp.Anchors));
                    foreach (var l in found)
                        sb.AppendLine("    " + (l.DefaultChecked ? "[x] " : "[ ] ") + l.KindText + " | " + (l.AsUser ? "user" : "machine") + " | " + l.Display + " | " + l.Note);
                }
                foreach (var l in Leftovers.FindOrphans(ctx))
                    sb.AppendLine("ORPHAN " + (l.DefaultChecked ? "[x] " : "[ ] ") + l.App.Name + " | " + l.KindText + " | " + (l.AsUser ? "user" : "machine") + " | " + l.Display + " | " + l.Note);
            }
            File.WriteAllText(args[1], sb.ToString(), new UTF8Encoding(true));
            return 0;
        }

        static void Fatal(Exception ex)
        {
            try { Log.Error("Unhandled: " + ex); } catch { }
            MessageBox.Show("Unexpected error:\r\n\r\n" + (ex != null ? ex.Message : "unknown"), "Installed Software Manager",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}
