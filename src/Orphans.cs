using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Microsoft.Win32;

namespace SoftwareCleanupManager
{
    /// <summary>
    /// Leftovers of apps that are no longer installed (no Apps entry any more).
    /// Two confidence levels:
    ///  - broken references (shortcut / startup entry / service / task whose program is gone, Apps entries
    ///    whose uninstaller and folder are gone): pre-ticked;
    ///  - folders and settings keys not linked to any installed app: listed, never pre-ticked (they may
    ///    belong to portable tools, SDKs or things installed without an Apps entry). Empty ones are pre-ticked.
    /// </summary>
    internal static partial class Leftovers
    {
        public const string OrphanRefPrefix = "orphan:";

        static readonly HashSet<string> OsFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Common Files", "Internet Explorer", "ModifiableWindowsApps", "MSBuild", "Reference Assemblies", "Uninstall Information",
            "dotnet", "PackageManagement", "WindowsApps", "InstallShield Installation Information", "DIFX", "Package Cache", "Packages",
            "ssh", "USOPrivate", "USOShared", "SoftwareDistribution", "Comms", "ConnectedDevicesPlatform", "CrashDumps", "D3DSCache",
            "Temp", "PeerDistRepub", "Publishers", "IsolatedStorage", "Programs", "Application Data", "Desktop", "Documents",
            "Start Menu", "Templates", "Favorites", "History", "Temporary Internet Files", "VirtualStore", "InstalledSoftwareManager", "SoftwareCleanupManager",
            "InstalledSoftwareManager.Quarantine", "SoftwareCleanupManager.Quarantine", "regid.1991-06.com.microsoft", "Sun", "Downloaded Installations", "Microsoft Help",
            "AMD", "Intel", "NVIDIA", "NVIDIA Corporation", "Realtek", "Dell", "HP", "Lenovo", "ASUS", "Acer", "Package Store",
            "CrossDevice", "SquirrelTemp", "fontconfig", "pip", "npm", "npm-cache", "NuGet", "Code Cache", "GPUCache", "WinGet",
            "assembly", "Apps", "Deployment", "INetHistory", "PlaceholderTileLogoFolder", "ToastNotificationManagerCompat", "Backup",
            "cache", "Logs", "Visual Studio Setup", "Downloaded Program Files", "ElevatedDiagnostics", "Diagnostics", "Ssh", "WER"
        };

        static string Key(string s)
        {
            var sb = new StringBuilder();
            foreach (char ch in (s ?? "").ToLowerInvariant()) if (char.IsLetterOrDigit(ch)) sb.Append(ch);
            return sb.ToString();
        }

        static readonly string[] CompanySuffixes = { " corporation", " corp.", " corp", " inc.", " inc", ", inc.", ", inc", " llc", " ltd.", " ltd",
            " gmbh", " co.", " limited", " software", " technologies", " team", " foundation", " project", " s.a.", " ag", " b.v." };

        static string StripCompany(string s)
        {
            s = (s ?? "").Trim();
            for (int round = 0; round < 3; round++)
                foreach (var suf in CompanySuffixes)
                    if (s.EndsWith(suf, StringComparison.OrdinalIgnoreCase)) s = s.Substring(0, s.Length - suf.Length).TrimEnd(' ', ',');
            return s;
        }

        static AppEntry Group(Dictionary<string, AppEntry> groups, string title)
        {
            AppEntry g;
            if (groups.TryGetValue(title, out g)) return g;
            g = new AppEntry();
            g.Ref = OrphanRefPrefix + title;
            g.Name = title;
            g.Scope = AppScope.Machine64;
            g.Sid = "";
            g.SubKey = "";
            groups[title] = g;
            return g;
        }

        static bool LocalFixed(string p)
        {
            if (p == null || p.Length < 4) return false;
            try
            {
                var d = new DriveInfo(p.Substring(0, 3));
                return d.DriveType == DriveType.Fixed && d.IsReady;
            }
            catch { return false; }
        }

        /// <summary>Path is truly gone: local fixed drive, not inside Windows, and neither file nor folder exists.</summary>
        static bool Gone(string p)
        {
            if (p == null || !LocalFixed(p)) return false;
            string win = Cleanup.Norm(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
            if (Cleanup.AtOrUnder(p, win)) return false;   // optional Windows features legitimately reference absent files
            return !File.Exists(p) && !Directory.Exists(p);
        }

        /// <summary>Uninstall-entry leftover (backed up, then deleted) - shared with Force remove.</summary>
        internal static Leftover UninstallEntry(AppEntry e, AppEntry owner)
        {
            bool user = e.Scope == AppScope.User;
            var l = new Leftover();
            l.App = owner ?? e;
            l.Kind = LeftoverKind.RegKey;
            l.AsUser = user;
            l.Hive = user ? e.Sid : "HKLM";
            l.View = user ? RegistryView.Default
                   : !Environment.Is64BitOperatingSystem ? RegistryView.Default
                   : e.Scope == AppScope.Machine32 ? RegistryView.Registry32 : RegistryView.Registry64;
            l.Path = (user ? "Software" : "SOFTWARE") + @"\Microsoft\Windows\CurrentVersion\Uninstall\" + e.SubKey;
            return l;
        }

        public static List<Leftover> FindOrphans(ScanContext c)
        {
            var list = new List<Leftover>();
            var groups = new Dictionary<string, AppEntry>(StringComparer.Ordinal);
            Func<string, string> userExpand = c.Shell != null && c.Shell.Token != IntPtr.Zero ? (Func<string, string>)c.Shell.Expand : Environment.ExpandEnvironmentVariables;

            // ---------------- broken references (high confidence)
            foreach (var sc in c.Shortcuts)
            {
                if (!Gone(sc.Item2) || !File.Exists(sc.Item1)) continue;
                var l = New(Group(groups, "Shortcuts to programs that no longer exist"), LeftoverKind.Shortcut, sc.Item1, sc.Item3, true);
                l.Note = "points to " + sc.Item2 + " (missing)";
                Add(list, l);
            }
            foreach (var rv in c.RunValues)
            {
                string bin = BinaryPath(rv.ValueData, rv.AsUser ? userExpand : Environment.ExpandEnvironmentVariables);
                if (!Gone(bin)) continue;
                var l = New(Group(groups, "Startup entries for programs that no longer exist"), LeftoverKind.RunValue, rv.Path, rv.AsUser, true);
                l.Hive = rv.Hive; l.View = rv.View; l.ValueName = rv.ValueName; l.ValueData = rv.ValueData; l.ValueKind = rv.ValueKind;
                l.Note = "starts " + bin + " (missing)";
                Add(list, l);
            }
            foreach (var s in c.Services)
            {
                if (!Gone(s.Item2) || !ServiceNameRx.IsMatch(s.Item1)) continue;
                bool driver = s.Item3 == 1 || s.Item3 == 2;
                var l = New(Group(groups, "Services whose program no longer exists"), LeftoverKind.Service, s.Item1, false, true);
                l.DefaultChecked = !driver;
                l.Note = (driver ? "DRIVER - " : "") + "runs " + s.Item2 + " (missing)";
                Add(list, l);
            }
            foreach (var t in c.Tasks)
            {
                if (t.Item2.Count == 0 || !t.Item2.TrueForAll(Gone) || t.Item1.IndexOf('"') >= 0) continue;
                var l = New(Group(groups, "Scheduled tasks whose program no longer exists"), LeftoverKind.Task, t.Item1, false, true);
                l.Note = "runs " + t.Item2[0] + " (missing)";
                Add(list, l);
            }
            foreach (var e in c.Inventory)
            {
                if (e.NoRemove || e.WindowsInstaller || Sanitize.HasControlChars(e.SubKey) || e.SubKey.IndexOf('"') >= 0) continue;
                if (e.Scope == AppScope.User && (c.Shell == null || c.Shell.Token == IntPtr.Zero ||
                    !string.Equals(e.Sid, c.Shell.Sid, StringComparison.OrdinalIgnoreCase))) continue;
                Func<string, string> ex = e.Scope == AppScope.User ? userExpand : Environment.ExpandEnvironmentVariables;
                string err;
                var plan = Planner.BuildPlan(e, false, ex, out err);
                if (plan != null || err == null || !err.StartsWith("Uninstaller not found")) continue;
                string loc = Cleanup.Norm(ex(e.RawInstallLocation ?? ""));
                if (loc != null && loc.IndexOf('%') < 0 && !Gone(loc) && Directory.Exists(loc)) continue;   // files still there: use Force remove instead
                var l = UninstallEntry(e, Group(groups, "Apps entries whose program is gone"));
                l.High = true;
                l.Note = "\"" + Sanitize.Clean(e.Name, 200) + "\": uninstaller and install folder are gone";
                Add(list, l);
            }

            // ---------------- folders / keys not linked to any installed app (listed, not pre-ticked)
            var claimedKeys = new HashSet<string>(StringComparer.Ordinal);
            var claimedPaths = new List<string>();
            var appFolders = new List<string>();   // installed apps' own folders (for "service belongs to an app")
            foreach (var o in c.Inventory)
            {
                foreach (var n in NamesOf(o)) AddKey(claimedKeys, n);
                AddKey(claimedKeys, o.Publisher);
                AddKey(claimedKeys, StripCompany(o.Publisher));
                AddKey(claimedKeys, StripCompany(VersionTailRx.Replace(o.Name ?? "", "")));
                string ol = Cleanup.Norm(Environment.ExpandEnvironmentVariables(o.RawInstallLocation ?? ""));
                if (ol != null && ol.Length > 3)
                {
                    claimedPaths.Add(ol);
                    if (Cleanup.ProtectedReason(ol) == null) appFolders.Add(ol);
                    string parent = Path.GetDirectoryName(ol);
                    if (parent != null) AddKey(claimedKeys, Path.GetFileName(parent));
                }
                string err;
                var op = Planner.BuildPlan(o, false, Environment.ExpandEnvironmentVariables, out err);
                if (op != null && !op.IsMsi)
                {
                    claimedPaths.Add(Cleanup.Norm(op.Exe));
                    string ud = Cleanup.Norm(Path.GetDirectoryName(op.Exe));
                    if (ud != null && Cleanup.ProtectedReason(ud) == null) appFolders.Add(ud);
                }
            }
            // anything that still exists and is used by a shortcut, startup entry, service or task
            foreach (var sc in c.Shortcuts) if (File.Exists(sc.Item2)) claimedPaths.Add(sc.Item2);
            foreach (var rv in c.RunValues)
            {
                string b = BinaryPath(rv.ValueData, rv.AsUser ? userExpand : Environment.ExpandEnvironmentVariables);
                if (b != null && File.Exists(b)) claimedPaths.Add(b);
            }
            foreach (var s in c.Services) if (s.Item2 != null && File.Exists(s.Item2)) claimedPaths.Add(s.Item2);
            foreach (var t in c.Tasks) foreach (var cmd in t.Item2) if (File.Exists(cmd)) claimedPaths.Add(cmd);
            // programs still in use claim their data folders by name too (Code.exe -> Roaming\Code, OneDrive.exe -> Local\OneDrive)
            foreach (var p in claimedPaths.ToArray())
            {
                if (p == null || !File.Exists(p)) continue;
                string ext = Path.GetExtension(p);
                if (ext.Equals(".exe", StringComparison.OrdinalIgnoreCase)) AddKey(claimedKeys, Path.GetFileNameWithoutExtension(p));
            }
            // anything on the machine or user PATH is in use (Chocolatey, rclone, SDKs...)
            foreach (var scope in new[] { EnvironmentVariableTarget.Machine, EnvironmentVariableTarget.User })
            {
                string path = null;
                try { path = Environment.GetEnvironmentVariable("PATH", scope); } catch { }
                if (scope == EnvironmentVariableTarget.User && c.Shell != null && c.Shell.Token != IntPtr.Zero)
                {
                    try
                    {
                        using (var hku = RegistryKey.OpenBaseKey(RegistryHive.Users, RegistryView.Default))
                        using (var k = hku.OpenSubKey(c.Shell.Sid + @"\Environment"))
                            if (k != null) path = Convert.ToString(k.GetValue("Path", "", RegistryValueOptions.DoNotExpandEnvironmentNames));
                    }
                    catch { }
                }
                foreach (var part in (path ?? "").Split(';'))
                {
                    string x = Cleanup.Norm((scope == EnvironmentVariableTarget.User ? userExpand : Environment.ExpandEnvironmentVariables)(part));
                    if (x != null && x.Length > 3 && x.IndexOf('%') < 0) claimedPaths.Add(x);
                }
            }

            var roots = new List<KeyValuePair<string, bool>>();
            foreach (var r in c.MachineRoots) roots.Add(new KeyValuePair<string, bool>(r, false));
            foreach (var r in c.UserRoots) roots.Add(new KeyValuePair<string, bool>(r, true));
            var orphanNames = new List<string>();
            var folderGroup = Group(groups, "Folders not linked to any installed app (check before removing)");
            foreach (var root in roots)
            {
                IEnumerable<string> dirs;
                try { dirs = Directory.EnumerateDirectories(root.Key); } catch { continue; }
                foreach (var d in dirs)
                {
                    string leaf = Path.GetFileName(d);
                    if (OsFolders.Contains(leaf) || leaf.StartsWith("Microsoft", StringComparison.OrdinalIgnoreCase) ||
                        leaf.StartsWith("Windows", StringComparison.OrdinalIgnoreCase) || leaf.StartsWith(".") ||
                        leaf.StartsWith("{") || leaf.StartsWith("regid.", StringComparison.OrdinalIgnoreCase)) continue;
                    FileAttributes attr;
                    try { attr = File.GetAttributes(d); } catch { continue; }
                    if ((attr & (FileAttributes.ReparsePoint | FileAttributes.System)) != 0) continue;
                    if (c.UserRoots.Exists(delegate (string u) { return Cleanup.Eq(u, d); })) continue;   // e.g. Local\Programs is itself a root
                    if (Claimed(Key(leaf), claimedKeys)) continue;
                    string n = Cleanup.Norm(d);
                    if (claimedPaths.Exists(delegate (string p) { return p != null && (Cleanup.AtOrUnder(p, n) || Cleanup.Under(n, p)); })) continue;
                    if (Cleanup.ProtectedReason(n) != null) continue;

                    bool empty;
                    try { using (var en = Directory.EnumerateFileSystemEntries(n).GetEnumerator()) empty = !en.MoveNext(); }
                    catch { continue; }
                    var l = New(folderGroup, LeftoverKind.Folder, n, root.Value, false);
                    l.Bytes = empty ? 0 : FolderSize(n);
                    l.DefaultChecked = empty;
                    l.Note = empty ? "empty folder" : "no installed app, shortcut, service or task uses it" +
                             (HasExecutable(n) ? " - contains programs (portable app?)" : " - data only");
                    Add(list, l);
                    if (NameOk(leaf)) orphanNames.Add(leaf);
                }
            }
            // settings keys with the same name as an orphan folder
            var keyGroup = Group(groups, "Settings keys not linked to any installed app (check before removing)");
            foreach (var name in orphanNames)
            {
                foreach (var view in MachineViews()) AddOrphanKey(list, keyGroup, "HKLM", view, "SOFTWARE\\" + name, false);
                if (c.Shell != null && c.Shell.Token != IntPtr.Zero) AddOrphanKey(list, keyGroup, c.Shell.Sid, RegistryView.Default, "Software\\" + name, true);
            }

            // ---------------- drivers and services
            FindDriverLeftovers(c, list, groups, claimedKeys, appFolders);
            return list;
        }

        static void AddKey(HashSet<string> set, string s)
        {
            string k = Key(s);
            if (k.Length >= 3) set.Add(k);
        }

        static bool Claimed(string folderKey, HashSet<string> claimed)
        {
            if (folderKey.Length < 3) return true;   // unnameable: never offered
            if (claimed.Contains(folderKey)) return true;
            if (folderKey.Length < 4) return false;
            foreach (var k in claimed)
                if (k.Length >= 4 && (k.StartsWith(folderKey, StringComparison.Ordinal) || folderKey.StartsWith(k, StringComparison.Ordinal))) return true;
            return false;
        }

        static bool HasExecutable(string dir)
        {
            try
            {
                int seen = 0;
                foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.TopDirectoryOnly))
                {
                    if (f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) return true;
                    if (++seen > 500) break;
                }
                foreach (var d in Directory.EnumerateDirectories(dir))
                {
                    if ((File.GetAttributes(d) & FileAttributes.ReparsePoint) != 0) continue;
                    foreach (var f in Directory.EnumerateFiles(d, "*.exe")) return true;
                }
            }
            catch { }
            return false;
        }

        static void AddOrphanKey(List<Leftover> list, AppEntry owner, string hive, RegistryView view, string rel, bool asUser)
        {
            try
            {
                using (var root = OpenHive(hive, view))
                using (var k = root.OpenSubKey(HivePath(hive, rel)))
                    if (k == null) return;
                var l = New(owner, LeftoverKind.RegKey, rel, asUser, false);
                l.Hive = hive; l.View = view;
                l.DefaultChecked = false;
                l.Note = "same name as a folder not linked to any installed app";
                Add(list, l);
            }
            catch { }
        }
    }
}
