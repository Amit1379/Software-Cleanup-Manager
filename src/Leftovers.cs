using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.ServiceProcess;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using Microsoft.Win32;

namespace InstalledSoftwareManager
{
    internal enum LeftoverKind { Folder, Shortcut, RegKey, RunValue, Service, Task, DriverPackage }

    /// <summary>What belonged to an app, captured BEFORE its uninstaller runs (folders may be gone afterwards).</summary>
    internal sealed class Footprint
    {
        public readonly List<string> Anchors = new List<string>();   // folders owned by the app
        public string InstallFolder, UninstallerFolder;
        public readonly HashSet<string> Weak = new HashSet<string>(StringComparer.OrdinalIgnoreCase);       // weakly matched anchors
        public readonly HashSet<string> WeakNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);  // names derived by shortening
        public readonly List<string> Names = new List<string>();     // exact folder/key names that identify the app
        public readonly List<string> Vendors = new List<string>();
        public bool OrphanedEntry;                                    // MSI said "not installed" but the entry remained
    }

    internal sealed class Leftover
    {
        public AppEntry App;
        public LeftoverKind Kind;
        public bool AsUser;           // removed with the signed-in user's own rights
        public string Path;           // folder/shortcut path | registry key (relative to hive root) | service name | task path
        public string ValueName;      // RunValue
        public string ValueData;
        public RegistryValueKind ValueKind;
        public string Hive;           // "HKLM" or a user SID
        public RegistryView View = RegistryView.Default;
        public bool High;             // directly tied to the app (vs. matched by name)
        public bool DefaultChecked = true;
        public string Note = "";
        public long Bytes;
        public string Status = "";

        public string KindText
        {
            get
            {
                switch (Kind)
                {
                    case LeftoverKind.Folder: return "Folder";
                    case LeftoverKind.Shortcut: return "Shortcut";
                    case LeftoverKind.RegKey: return "Registry key";
                    case LeftoverKind.RunValue: return "Startup entry";
                    case LeftoverKind.Service: return "Service";
                    case LeftoverKind.DriverPackage: return "Driver package";
                    default: return "Scheduled task";
                }
            }
        }

        public string HiveText
        {
            get
            {
                if (Hive == "HKLM") return "HKLM" + (View == RegistryView.Registry32 ? " (32-bit)" : "");
                return "HKCU";
            }
        }

        public string Display
        {
            get
            {
                switch (Kind)
                {
                    case LeftoverKind.RegKey: return HiveText + "\\" + Path;
                    case LeftoverKind.RunValue: return HiveText + "\\" + Path + "  [" + ValueName + "]";
                    case LeftoverKind.Service: return Path;
                    case LeftoverKind.DriverPackage: return Path + (ValueName != null ? "  (" + ValueName + ")" : "");
                    default: return Path;
                }
            }
        }

        public string ScopeCode
        {
            get
            {
                if (AsUser) return "U";
                return View == RegistryView.Registry32 ? "M32" : "M64";
            }
        }
    }

    /// <summary>System-wide lists gathered once per scan pass (services, tasks, startup values, shortcuts).</summary>
    internal sealed class ScanContext
    {
        public List<AppEntry> Inventory;
        public ShellUser Shell;
        public readonly List<string> Notes = new List<string>();
        public readonly List<string> MachineRoots = new List<string>();
        public readonly List<string> UserRoots = new List<string>();
        public readonly List<KeyValuePair<string, bool>> ShortcutRoots = new List<KeyValuePair<string, bool>>();   // path, asUser
        public readonly List<Tuple<string, string, bool>> Shortcuts = new List<Tuple<string, string, bool>>();     // lnk, target, asUser
        public readonly List<Tuple<string, string, int>> Services = new List<Tuple<string, string, int>>();        // name, binary, type
        public readonly List<Tuple<string, List<string>>> Tasks = new List<Tuple<string, List<string>>>();          // \task\path, commands
        public readonly List<Leftover> RunValues = new List<Leftover>();                                             // all startup values
        public readonly Dictionary<string, List<string>> OtherNames = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        public string TasksDir;
    }

    internal static partial class Leftovers
    {
        const string RunKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
        const string RunOnceKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce";
        const string UninstallPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
        static readonly Regex ServiceNameRx = new Regex(@"^[A-Za-z0-9_.\- ]{1,80}$", RegexOptions.CultureInvariant);
        static readonly Regex VersionTailRx = new Regex(@"(\s+(v(ersion)?\s*)?\d+(\.\d+)+[^\s]*|\s+\((x64|x86|64-bit|32-bit|User)\)|\s+(x64|x86|64-bit|32-bit))\s*$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        static readonly HashSet<string> Generic = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Microsoft", "Microsoft Corporation", "Windows", "Common Files", "Common", "Shared", "Tools", "Tool", "Update", "Updater",
            "Setup", "Installer", "Install", "Data", "Temp", "Cache", "Logs", "Log", "Program", "Programs", "Apps", "App",
            "Application", "Applications", "Bin", "Lib", "Plugins", "Drivers", "Driver", "Intel", "Intel Corporation", "AMD",
            "NVIDIA", "NVIDIA Corporation", "Google", "Google LLC", "Adobe", "Apple", "Apple Inc.", "Oracle", "Mozilla", "Packages",
            "Users", "Default", "Public", "System", "Config", "Settings", "Downloads", "Documents", "Desktop", "Start Menu",
            "Classes", "Policies", "WOW6432Node", "Clients", "ODBC", "Khronos", "Partner", "RegisteredApplications", "Software",
            "Package Cache", "Runtime", "Runtimes", "Service", "Services", "Helper", "Launcher", "Client", "Server", "SDK",
            "current", "latest", "stable", "main", "x64", "x86", "amd64", "arm64", "win32", "win64", "uninstall", "Installer2",
            "BuildTools", "Redist", "Redistributable", "Support", "Resources", "Assets", "Extensions", "Addins", "Add-ins"
        };
        static readonly Regex GuidRx = new Regex(@"^\{?[0-9A-Fa-f]{8}-([0-9A-Fa-f]{4}-){3}[0-9A-Fa-f]{12}\}?$", RegexOptions.CultureInvariant);
        static int Letters(string s) { int n = 0; foreach (char ch in s) if (char.IsLetter(ch)) n++; return n; }

        static bool NameOk(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return false;
            s = s.Trim();
            return s.Length >= 3 && s.Length <= 80 && Letters(s) >= 3 && s.IndexOfAny(new[] { '\\', '/', ':', '*', '?', '"', '<', '>', '|' }) < 0 &&
                   !Sanitize.HasControlChars(s) && !Generic.Contains(s) && s.Trim('.').Length == s.Length;
        }

        static void AddName(List<string> list, string s)
        {
            if (!NameOk(s)) return;
            s = s.Trim();
            foreach (var x in list) if (Cleanup.Eq(x, s)) return;
            list.Add(s);
        }

        static List<string> NamesOf(AppEntry e) { return NamesOf(e, null); }

        static List<string> NamesOf(AppEntry e, HashSet<string> weak)
        {
            var n = new List<string>();
            AddName(n, e.Name);
            string stripped = e.Name ?? "";
            for (int i = 0; i < 3; i++) stripped = VersionTailRx.Replace(stripped, "");
            stripped = stripped.Trim().TrimEnd('-', ' ', ',');
            if (weak != null && NameOk(stripped) && !Cleanup.Eq(stripped, e.Name.Trim())) weak.Add(stripped.Trim());
            AddName(n, stripped);
            string loc = Cleanup.Norm(Environment.ExpandEnvironmentVariables(e.RawInstallLocation ?? ""));
            if (loc != null && loc.Length > 3 && Cleanup.ProtectedReason(loc) == null) AddName(n, Path.GetFileName(loc));
            return n;
        }

        // ================================================================== context

        public static ScanContext BuildContext(List<AppEntry> inventory, ShellUser shell)
        {
            var c = new ScanContext();
            c.Inventory = inventory;
            c.Shell = shell;
            foreach (var o in inventory) c.OtherNames[o.Ref] = NamesOf(o);

            string pf = Environment.GetEnvironmentVariable("ProgramW6432") ?? Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            AddRoot(c.MachineRoots, pf);
            AddRoot(c.MachineRoots, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));
            AddRoot(c.MachineRoots, Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData));
            bool userOk = shell != null && shell.Token != IntPtr.Zero;
            if (userOk)
            {
                foreach (var v in new[] { "%APPDATA%", "%LOCALAPPDATA%", @"%LOCALAPPDATA%\Programs", @"%USERPROFILE%\AppData\LocalLow" })
                    AddRoot(c.UserRoots, shell.Expand(v));
            }
            else c.Notes.Add("Your personal folders and HKCU were not scanned: " + (shell != null ? shell.Error : "no user session"));

            // ---- shortcuts ----
            AddShortcutRoot(c, Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), false);
            AddShortcutRoot(c, Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), false);
            if (userOk)
            {
                AddShortcutRoot(c, UserShellFolder(shell, "Programs", @"%APPDATA%\Microsoft\Windows\Start Menu\Programs"), true);
                AddShortcutRoot(c, UserShellFolder(shell, "Desktop", @"%USERPROFILE%\Desktop"), true);
            }
            foreach (var r in c.ShortcutRoots)
            {
                var root = r;
                try
                {
                    Cleanup.AsUser(shell, root.Value, delegate { CollectShortcuts(c, root.Key, root.Key, root.Value, 0); return 0; });
                }
                catch (Exception ex) { c.Notes.Add("Shortcut scan of " + root.Key + " failed: " + ex.Message); }
            }

            // ---- services ----
            try
            {
                using (var hk = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Default))
                using (var svcs = hk.OpenSubKey(@"SYSTEM\CurrentControlSet\Services"))
                {
                    foreach (var name in svcs.GetSubKeyNames())
                    {
                        try
                        {
                            using (var k = svcs.OpenSubKey(name))
                            {
                                if (k == null) continue;
                                string img = Convert.ToString(k.GetValue("ImagePath", "", RegistryValueOptions.DoNotExpandEnvironmentNames));
                                if (img.Length == 0) continue;
                                object t = k.GetValue("Type");
                                c.Services.Add(Tuple.Create(name, BinaryPath(img, Environment.ExpandEnvironmentVariables), t is int ? (int)t : 0));
                            }
                        }
                        catch { }
                    }
                }
            }
            catch (Exception ex) { c.Notes.Add("Service scan failed: " + ex.Message); }

            // ---- scheduled tasks (task store is readable by administrators only) ----
            c.TasksDir = Path.Combine(Environment.SystemDirectory, "Tasks");
            try { CollectTasks(c, c.TasksDir, 0); }
            catch (UnauthorizedAccessException) { c.Notes.Add("Scheduled tasks are only checked during the real (elevated) run."); }
            catch (Exception ex) { c.Notes.Add("Scheduled task scan failed: " + ex.Message); }

            // ---- startup (Run / RunOnce) ----
            foreach (var view in MachineViews())
            {
                CollectRun(c, "HKLM", view, RunKey, false);
                CollectRun(c, "HKLM", view, RunOnceKey, false);
            }
            if (userOk)
            {
                CollectRun(c, shell.Sid, RegistryView.Default, RunKey, true);
                CollectRun(c, shell.Sid, RegistryView.Default, RunOnceKey, true);
            }
            return c;
        }

        static void AddRoot(List<string> roots, string p)
        {
            p = Cleanup.Norm(p);
            if (p != null && p.IndexOf('%') < 0 && Directory.Exists(p)) roots.Add(p);
        }

        static void AddShortcutRoot(ScanContext c, string p, bool asUser)
        {
            p = Cleanup.Norm(p);
            if (p != null && p.IndexOf('%') < 0 && Directory.Exists(p) && (File.GetAttributes(p) & FileAttributes.ReparsePoint) == 0)
                c.ShortcutRoots.Add(new KeyValuePair<string, bool>(p, asUser));
        }

        static string UserShellFolder(ShellUser shell, string name, string fallback)
        {
            try
            {
                using (var hku = RegistryKey.OpenBaseKey(RegistryHive.Users, RegistryView.Default))
                using (var k = hku.OpenSubKey(shell.Sid + @"\Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders"))
                {
                    string v = k == null ? null : Convert.ToString(k.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames));
                    if (!string.IsNullOrEmpty(v)) return shell.Expand(v);
                }
            }
            catch { }
            return shell.Expand(fallback);
        }

        static IEnumerable<RegistryView> MachineViews()
        {
            if (Environment.Is64BitOperatingSystem) return new[] { RegistryView.Registry64, RegistryView.Registry32 };
            return new[] { RegistryView.Default };
        }

        static void CollectShortcuts(ScanContext c, string root, string dir, bool asUser, int depth)
        {
            if (depth > 4) return;
            foreach (var f in Directory.EnumerateFiles(dir, "*.lnk"))
            {
                string target = ShortcutTarget(f);
                if (target == null) continue;
                // A shortcut target is a path, not a command line (it may contain spaces and point to a document).
                target = (asUser ? (Func<string, string>)c.Shell.Expand : Environment.ExpandEnvironmentVariables)(target.Trim().Trim('"'));
                if (target.Length < 4 || !char.IsLetter(target[0]) || target[1] != ':' || target[2] != '\\' || target.IndexOf('%') >= 0) continue;
                target = Cleanup.Norm(target);
                if (target != null) c.Shortcuts.Add(Tuple.Create(f, target, asUser));
            }
            foreach (var d in Directory.EnumerateDirectories(dir))
            {
                if ((File.GetAttributes(d) & FileAttributes.ReparsePoint) != 0) continue;
                try { CollectShortcuts(c, root, d, asUser, depth + 1); } catch { }
            }
        }

        static void CollectTasks(ScanContext c, string dir, int depth)
        {
            if (depth > 6) return;
            foreach (var f in Directory.EnumerateFiles(dir))
            {
                try
                {
                    var cmds = TaskCommands(f);
                    if (cmds.Count == 0) continue;
                    string rel = f.Substring(c.TasksDir.Length);   // "\Vendor\Task"
                    c.Tasks.Add(Tuple.Create(rel, cmds));
                }
                catch { }
            }
            foreach (var d in Directory.EnumerateDirectories(dir))
            {
                if (depth == 0 && Cleanup.Eq(Path.GetFileName(d), "Microsoft")) continue;   // never touch Windows' own tasks
                if ((File.GetAttributes(d) & FileAttributes.ReparsePoint) != 0) continue;
                try { CollectTasks(c, d, depth + 1); } catch { }
            }
        }

        static List<string> TaskCommands(string file)
        {
            var list = new List<string>();
            var settings = new XmlReaderSettings();
            settings.DtdProcessing = DtdProcessing.Prohibit;
            settings.XmlResolver = null;
            using (var r = XmlReader.Create(file, settings))
            {
                while (r.Read())
                {
                    if (r.NodeType == XmlNodeType.Element && r.LocalName == "Command")
                    {
                        string cmd = r.ReadElementContentAsString();
                        string p = BinaryPath(cmd, Environment.ExpandEnvironmentVariables);
                        if (p != null) list.Add(p);
                    }
                }
            }
            return list;
        }

        static void CollectRun(ScanContext c, string hive, RegistryView view, string key, bool asUser)
        {
            try
            {
                using (var root = hive == "HKLM" ? RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view)
                                                 : RegistryKey.OpenBaseKey(RegistryHive.Users, RegistryView.Default))
                using (var k = root.OpenSubKey(hive == "HKLM" ? key : hive + "\\" + key))
                {
                    if (k == null) return;
                    foreach (var vn in k.GetValueNames())
                    {
                        var kind = k.GetValueKind(vn);
                        if (kind != RegistryValueKind.String && kind != RegistryValueKind.ExpandString) continue;
                        var l = new Leftover();
                        l.Kind = LeftoverKind.RunValue;
                        l.Hive = hive;
                        l.View = view;
                        l.AsUser = asUser;
                        l.Path = hive == "HKLM" ? key : "Software" + key.Substring("SOFTWARE".Length);
                        l.ValueName = vn;
                        l.ValueKind = kind;
                        l.ValueData = Convert.ToString(k.GetValue(vn, "", RegistryValueOptions.DoNotExpandEnvironmentNames));
                        c.RunValues.Add(l);
                    }
                }
            }
            catch { }
        }

        /// <summary>First executable path in a command line / ImagePath / shortcut target, normalised. Null if not a local absolute path.</summary>
        internal static string BinaryPath(string cmd, Func<string, string> expand)
        {
            if (string.IsNullOrWhiteSpace(cmd) || Sanitize.HasControlChars(cmd)) return null;
            string s = cmd.Trim();
            string p;
            if (s.StartsWith("\""))
            {
                int end = s.IndexOf('"', 1);
                p = end > 0 ? s.Substring(1, end - 1) : s.Trim('"');
            }
            else
            {
                var m = Regex.Match(s, @"^.*?\.(exe|sys|dll|bat|cmd|ps1|vbs|js)(?=\s|$|,)", RegexOptions.IgnoreCase);
                p = m.Success ? m.Value : s.Split(' ')[0];
            }
            p = expand(p);
            if (p.StartsWith(@"\??\")) p = p.Substring(4);
            if (p.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase))
                p = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), p.Substring(12));
            else if (p.StartsWith(@"system32\", StringComparison.OrdinalIgnoreCase))
                p = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), p);
            if (p.Length < 4 || !char.IsLetter(p[0]) || p[1] != ':' || p[2] != '\\') return null;
            return Cleanup.Norm(p);
        }

        // ================================================================== footprint

        /// <summary>Taken before the uninstaller runs.</summary>
        public static Footprint TakeFootprint(AppEntry e, LaunchPlan plan, Func<string, string> expand, ScanContext c)
        {
            var fp = new Footprint();
            string why;
            string loc = Cleanup.CheckFolder(e, expand(e.RawInstallLocation ?? ""), c.Inventory, false, out why);
            if (loc != null) { fp.Anchors.Add(loc); fp.InstallFolder = loc; }
            foreach (var n in NamesOf(e, fp.WeakNames)) AddName(fp.Names, n);

            // The uninstaller's folder counts only when it clearly belongs to this app (never a shared host such as chrome.exe).
            if (plan != null && !plan.IsMsi)
            {
                string ud = Cleanup.CheckFolder(e, Path.GetDirectoryName(plan.Exe), c.Inventory, false, out why);
                if (ud != null && OwnsUninstallerFolder(ud, loc, fp, e) && !fp.Anchors.Exists(delegate (string a) { return Cleanup.AtOrUnder(ud, a); }))
                {
                    fp.Anchors.Add(ud);
                    fp.UninstallerFolder = ud;
                }
            }
            AddName(fp.Vendors, e.Publisher);
            if (loc != null)
            {
                string parent = Path.GetDirectoryName(loc);
                if (parent != null && parent.Length > 3 && Cleanup.ProtectedReason(parent) == null) AddName(fp.Vendors, Path.GetFileName(parent));
            }
            // Name-matched folders that exist right now are part of the footprint too (services/tasks may point there).
            foreach (var f in CandidateFolders(e, fp, c))
            {
                if (fp.Anchors.Exists(delegate (string a) { return Cleanup.AtOrUnder(f.Key, a); })) continue;
                fp.Anchors.Add(f.Key);
                if (fp.WeakNames.Contains(Path.GetFileName(f.Key))) fp.Weak.Add(f.Key);
            }
            return fp;
        }

        static bool OwnsUninstallerFolder(string ud, string loc, Footprint fp, AppEntry e)
        {
            if (loc != null && Cleanup.AtOrUnder(ud, loc)) return true;
            string leaf = Path.GetFileName(ud);
            string parent = Path.GetDirectoryName(ud);
            string parentLeaf = parent == null ? "" : Path.GetFileName(parent);
            if (GuidRx.IsMatch(leaf) || leaf.EndsWith("}") && leaf.IndexOf('{') >= 0) return true;           // InstallShield / cache folders
            foreach (var n in fp.Names) if (Cleanup.Eq(n, leaf) || Cleanup.Eq(n, parentLeaf)) return true;
            if (loc != null && parent != null && Cleanup.Eq(Path.GetDirectoryName(loc), parent) && Cleanup.ProtectedReason(parent) == null) return true;  // sibling
            return false;
        }

        /// <summary>root\Name and root\Vendor\Name folders that exist and are not claimed by another installed app.</summary>
        static List<KeyValuePair<string, bool>> CandidateFolders(AppEntry e, Footprint fp, ScanContext c)
        {
            var result = new List<KeyValuePair<string, bool>>();
            var roots = new List<KeyValuePair<string, bool>>();
            if (e.Scope != AppScope.User)   // a per-user registration must never point the elevated scan at machine folders
                foreach (var r in c.MachineRoots) roots.Add(new KeyValuePair<string, bool>(r, false));
            foreach (var r in c.UserRoots) roots.Add(new KeyValuePair<string, bool>(r, true));
            foreach (var root in roots)
            {
                var paths = new List<string>();
                foreach (var n in fp.Names)
                {
                    paths.Add(Path.Combine(root.Key, n));
                    foreach (var v in fp.Vendors) paths.Add(Path.Combine(root.Key, v, n));
                }
                foreach (var p in paths)
                {
                    if (!Directory.Exists(p) || ClaimedByOther(e, Path.GetFileName(p), c)) continue;
                    string why;
                    string ok = Cleanup.CheckFolder(e, p, c.Inventory, true, out why);
                    if (ok != null && !result.Exists(delegate (KeyValuePair<string, bool> x) { return Cleanup.Eq(x.Key, ok); }))
                        result.Add(new KeyValuePair<string, bool>(ok, root.Value));
                }
            }
            return result;
        }

        static bool ClaimedByOther(AppEntry e, string name, ScanContext c)
        {
            foreach (var kv in c.OtherNames)
            {
                if (kv.Key == e.Ref) continue;
                foreach (var n in kv.Value) if (Cleanup.Eq(n, name)) return true;
            }
            return false;
        }

        static bool Anchored(string path, Footprint fp)
        {
            if (path == null) return false;
            foreach (var a in fp.Anchors) if (Cleanup.AtOrUnder(path, a)) return true;
            return false;
        }

        // ================================================================== scan

        public static List<Leftover> Scan(AppEntry e, Footprint fp, ScanContext c)
        {
            var list = new List<Leftover>();

            // ---- folders ----
            foreach (var a in fp.Anchors)
            {
                if (!Directory.Exists(a)) continue;
                string why;
                string ok = Cleanup.CheckFolder(e, a, c.Inventory, true, out why);
                if (ok == null) continue;
                bool asUser = c.UserRoots.Exists(delegate (string r) { return Cleanup.Under(ok, r); }) || e.Scope == AppScope.User;
                if (asUser && (c.Shell == null || c.Shell.Token == IntPtr.Zero)) continue;
                var l = New(e, LeftoverKind.Folder, ok, asUser, true);
                l.Bytes = FolderSize(ok);
                bool isInstall = Cleanup.Eq(ok, fp.InstallFolder), isUninst = Cleanup.Eq(ok, fp.UninstallerFolder);
                l.High = isInstall || isUninst;
                l.Note = isInstall ? "install folder" : isUninst ? "uninstaller folder" : "folder named \"" + Path.GetFileName(ok) + "\"";
                if (fp.Weak.Contains(ok)) { l.DefaultChecked = false; l.Note += " - matched by a shortened name, may be shared: check"; }
                Add(list, l);
            }

            // ---- registry keys: Software\<Name>, Software\<Vendor>\<Name> ----
            var keyRels = new List<string>();
            foreach (var n in fp.Names)
            {
                if (ClaimedByOther(e, n, c)) continue;
                keyRels.Add(n);
                foreach (var v in fp.Vendors) keyRels.Add(v + "\\" + n);
            }
            bool userApp = e.Scope == AppScope.User;   // per-user registrations only ever lead to the user's own items
            if (!userApp)
                foreach (var view in MachineViews())
                    foreach (var rel in keyRels) AddKeyIfExists(list, e, "HKLM", view, "SOFTWARE\\" + rel, false, fp);
            if (c.Shell != null && c.Shell.Token != IntPtr.Zero)
                foreach (var rel in keyRels) AddKeyIfExists(list, e, c.Shell.Sid, RegistryView.Default, "Software\\" + rel, true, fp);

            if (fp.OrphanedEntry && Inventory.Exists(e))
            {
                bool user = e.Scope == AppScope.User;
                var l = New(e, LeftoverKind.RegKey, (user ? "Software" + UninstallPath.Substring(8) : UninstallPath) + "\\" + e.SubKey, user, true);
                l.Hive = user ? e.Sid : "HKLM";
                l.View = e.Scope == AppScope.Machine32 ? RegistryView.Registry32 : user ? RegistryView.Default : RegistryView.Registry64;
                l.Note = "orphaned uninstall entry (Windows Installer reports the product is not installed)";
                Add(list, l);
            }

            // ---- startup entries ----
            foreach (var rv in c.RunValues)
            {
                if (userApp && !rv.AsUser) continue;
                string bin = BinaryPath(rv.ValueData, rv.AsUser ? (Func<string, string>)c.Shell.Expand : Environment.ExpandEnvironmentVariables);
                if (!Anchored(bin, fp)) continue;
                var l = New(e, LeftoverKind.RunValue, rv.Path, rv.AsUser, true);
                l.Hive = rv.Hive; l.View = rv.View; l.ValueName = rv.ValueName; l.ValueData = rv.ValueData; l.ValueKind = rv.ValueKind;
                l.Note = "starts " + bin + (File.Exists(bin) ? "" : " (missing)");
                Add(list, l);
            }

            // ---- services ----
            foreach (var s in c.Services)
            {
                if (userApp || !Anchored(s.Item2, fp) || !ServiceNameRx.IsMatch(s.Item1)) continue;
                var l = New(e, LeftoverKind.Service, s.Item1, false, true);
                bool exists = File.Exists(s.Item2);
                bool driver = s.Item3 == 1 || s.Item3 == 2;
                l.DefaultChecked = !exists && !driver;
                l.Note = (driver ? "DRIVER - " : "") + "runs " + s.Item2 + (exists ? " (binary still present - check carefully)" : " (binary missing)");
                Add(list, l);
            }

            // ---- scheduled tasks ----
            foreach (var t in c.Tasks)
            {
                string hit = t.Item2.Find(delegate (string cmd) { return Anchored(cmd, fp); });
                if (userApp || hit == null || t.Item1.IndexOf('"') >= 0) continue;
                var l = New(e, LeftoverKind.Task, t.Item1, false, true);
                l.Note = "runs " + hit + (File.Exists(hit) ? "" : " (missing)");
                Add(list, l);
            }

            // ---- shortcuts ----
            foreach (var sc in c.Shortcuts)
            {
                if ((userApp && !sc.Item3) || !Anchored(sc.Item2, fp) || !File.Exists(sc.Item1)) continue;
                var l = New(e, LeftoverKind.Shortcut, sc.Item1, sc.Item3, true);
                l.Note = "points to " + sc.Item2 + (File.Exists(sc.Item2) ? "" : " (missing)");
                Add(list, l);
            }
            return list;
        }

        static Leftover New(AppEntry e, LeftoverKind k, string path, bool asUser, bool high)
        {
            var l = new Leftover();
            l.App = e; l.Kind = k; l.Path = path; l.AsUser = asUser; l.High = high; l.Hive = "HKLM";
            return l;
        }

        static void Add(List<Leftover> list, Leftover l)
        {
            foreach (var x in list)
                if (x.Kind == l.Kind && Cleanup.Eq(x.Path, l.Path) && x.Hive == l.Hive && x.View == l.View && x.ValueName == l.ValueName) return;
            // a folder inside another listed folder is covered by it
            if (l.Kind == LeftoverKind.Folder && list.Exists(delegate (Leftover x) { return x.Kind == LeftoverKind.Folder && Cleanup.Under(l.Path, x.Path); })) return;
            list.RemoveAll(delegate (Leftover x) { return l.Kind == LeftoverKind.Folder && x.Kind == LeftoverKind.Folder && Cleanup.Under(x.Path, l.Path); });
            list.Add(l);
        }

        static void AddKeyIfExists(List<Leftover> list, AppEntry e, string hive, RegistryView view, string rel, bool asUser, Footprint fp)
        {
            try
            {
                using (var root = OpenHive(hive, view))
                using (var k = root.OpenSubKey(HivePath(hive, rel)))
                {
                    if (k == null) return;
                }
                var l = New(e, LeftoverKind.RegKey, rel, asUser, false);
                l.Hive = hive; l.View = view;
                string leaf = rel.Substring(rel.LastIndexOf('\\') + 1);
                l.Note = "settings key named \"" + leaf + "\"";
                if (fp.WeakNames.Contains(leaf)) { l.DefaultChecked = false; l.Note += " - matched by a shortened name, may be shared: check"; }
                Add(list, l);
            }
            catch { }
        }

        static RegistryKey OpenHive(string hive, RegistryView view)
        {
            return hive == "HKLM" ? RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view)
                                  : RegistryKey.OpenBaseKey(RegistryHive.Users, RegistryView.Default);
        }

        static string HivePath(string hive, string rel) { return hive == "HKLM" ? rel : hive + "\\" + rel; }

        static long FolderSize(string dir)
        {
            long total = 0;
            try
            {
                foreach (var f in new DirectoryInfo(dir).EnumerateFileSystemInfos())
                {
                    if ((f.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    var fi = f as FileInfo;
                    total += fi != null ? fi.Length : FolderSize(f.FullName);
                }
            }
            catch { }
            return total;
        }

        // ================================================================== removal (always reversible)

        public static string Remove(Leftover l, ScanContext c)
        {
            try
            {
                if (l.AsUser && (c.Shell == null || c.Shell.Token == IntPtr.Zero)) return "Kept: no user session";
                string r;
                switch (l.Kind)
                {
                    case LeftoverKind.Folder: r = RemoveFolder(l, c); break;
                    case LeftoverKind.Shortcut: r = RemoveShortcut(l, c); break;
                    case LeftoverKind.RegKey: r = RemoveKey(l, c); break;
                    case LeftoverKind.RunValue: r = RemoveRunValue(l, c); break;
                    case LeftoverKind.Service: r = RemoveService(l, c); break;
                    case LeftoverKind.DriverPackage: r = RemoveDriverPackage(l, c); break;
                    default: r = RemoveTask(l, c); break;
                }
                Log.Info("LEFTOVER " + l.App.Name + " | " + l.KindText + " | " + l.Display + " => " + r);
                return r;
            }
            catch (Exception ex)
            {
                Log.Error("LEFTOVER " + l.KindText + " " + l.Display + ": " + ex.Message);
                return "Kept: " + ex.Message;
            }
        }

        static string RemoveFolder(Leftover l, ScanContext c)
        {
            string why;
            string folder = Cleanup.CheckFolder(l.App, l.Path, c.Inventory, true, out why);   // re-validate now
            if (folder == null) return why == "folder already gone" ? "Already gone" : "Kept: " + why;
            string dest = null;
            string err = Cleanup.AsUser(c.Shell, l.AsUser, delegate
            {
                string d;
                string e2 = Cleanup.QuarantineMove(folder, false, l.AsUser, c.Shell, l.App.Name, l.ScopeCode, "Folder", out d);
                dest = d;
                if (e2 == null)
                {
                    // tidy an empty vendor folder left behind (never a root such as Program Files)
                    string parent = Path.GetDirectoryName(folder);
                    if (parent != null && Cleanup.ProtectedReason(parent) == null)
                        Cleanup.RemoveIfEmpty(parent, Path.GetDirectoryName(parent));
                }
                return e2;
            });
            return err == null ? "Quarantined" : "Kept: " + err;
        }

        static string RemoveShortcut(Leftover l, ScanContext c)
        {
            string root = null;
            foreach (var r in c.ShortcutRoots) if (r.Value == l.AsUser && Cleanup.Under(l.Path, r.Key)) root = r.Key;
            if (root == null || !l.Path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) return "Kept: not inside a Start menu / Desktop folder";
            string err = Cleanup.AsUser(c.Shell, l.AsUser, delegate
            {
                string d;
                string e2 = Cleanup.QuarantineMove(l.Path, true, l.AsUser, c.Shell, l.App.Name, l.ScopeCode, "Shortcut", out d);
                if (e2 == null) Cleanup.RemoveIfEmpty(Path.GetDirectoryName(l.Path), root);   // empty Start menu sub-folder
                return e2;
            });
            return err == null ? "Quarantined" : "Kept: " + err;
        }

        static string RegExportPath(Leftover l) { return (l.Hive == "HKLM" ? "HKLM\\" : "HKU\\" + l.Hive + "\\") + l.Path; }

        /// <summary>Backup file in the matching quarantine root, written with the same rights as the removal.</summary>
        static string BackupFile(Leftover l, ScanContext c, string what, string ext, out string root)
        {
            string found = null;
            string err = Cleanup.AsUser(c.Shell, l.AsUser, delegate
            {
                string r;
                string e2 = Cleanup.QuarantineRoot(null, l.AsUser, c.Shell, out r);
                found = r;
                return e2;
            });
            root = found;
            if (err != null || root == null) return null;
            return Path.Combine(root, Cleanup.NewItemName(l.App.Name, what, ext));
        }

        static int RunTool(string exe, string args, bool asUser, ScanContext c)
        {
            var plan = new LaunchPlan();
            plan.Exe = Path.Combine(Environment.SystemDirectory, exe);
            plan.Args = args;
            plan.WorkDir = Environment.SystemDirectory;
            plan.NoWindow = true;
            // Not elevated: this process already IS the user (CreateProcessWithToken would need SeImpersonate).
            var r = Launcher.Run(plan, asUser && Elevation.IsElevated() ? c.Shell.Token : IntPtr.Zero, TimeSpan.FromMinutes(2), null);
            return r.Error != null || r.TimedOut ? -1 : r.ExitCode;
        }

        static string RemoveKey(Leftover l, ScanContext c)
        {
            if (l.Path.IndexOf('"') >= 0) return "Kept: unusual key name";
            string root;
            string file = BackupFile(l, c, Path.GetFileName(l.Path) + "_key", ".reg", out root);
            if (file == null) return "Kept: no quarantine folder for the backup";
            // Per-user keys are exported, deleted and later restored AS THE USER (a registry link can't reach HKLM).
            int rc = RunTool("reg.exe", "export \"" + RegExportPath(l) + "\" \"" + file + "\" /y" + ViewSwitch(l), l.AsUser, c);
            if (rc != 0 || !File.Exists(file)) return "Kept: backup failed";

            Cleanup.AsUser(c.Shell, l.AsUser, delegate
            {
                using (var hive = OpenHive(l.Hive, l.View))
                {
                    int i = l.Path.LastIndexOf('\\');
                    string parentRel = l.Path.Substring(0, i), leaf = l.Path.Substring(i + 1);
                    using (var parent = hive.OpenSubKey(HivePath(l.Hive, parentRel), true))
                        if (parent != null) parent.DeleteSubKeyTree(leaf, false);
                    // tidy an empty vendor key (Software\Vendor) - never Software itself
                    if (parentRel.IndexOf('\\') > 0 && !parentRel.StartsWith(UninstallPath, StringComparison.OrdinalIgnoreCase))
                    {
                        using (var pk = hive.OpenSubKey(HivePath(l.Hive, parentRel)))
                        {
                            bool empty = pk != null && pk.SubKeyCount == 0 && pk.ValueCount == 0;
                            if (empty)
                            {
                                int j = parentRel.LastIndexOf('\\');
                                using (var gp = hive.OpenSubKey(HivePath(l.Hive, parentRel.Substring(0, j)), true))
                                    if (gp != null) gp.DeleteSubKey(parentRel.Substring(j + 1), false);
                            }
                        }
                    }
                }
                QuarantineIndex.Append(root, Path.GetFileName(file), l.Display, l.ScopeCode, l.App.Name, new List<string>(), "RegKey");
                return 0;
            });
            return "Deleted (backed up)";
        }

        static string ViewSwitch(Leftover l)
        {
            if (l.Hive != "HKLM") return "";
            return l.View == RegistryView.Registry32 ? " /reg:32" : " /reg:64";
        }

        static string RemoveRunValue(Leftover l, ScanContext c)
        {
            string root;
            string file = BackupFile(l, c, "startup_" + l.ValueName, ".reg", out root);
            if (file == null) return "Kept: no quarantine folder for the backup";
            string regRoot = l.Hive == "HKLM" ? "HKEY_LOCAL_MACHINE\\" : "HKEY_USERS\\" + l.Hive + "\\";
            var sb = new StringBuilder("Windows Registry Editor Version 5.00\r\n\r\n[" + regRoot + l.Path + "]\r\n");
            sb.Append(RegString(l.ValueName)).Append('=');
            if (l.ValueKind == RegistryValueKind.ExpandString)
            {
                var bytes = Encoding.Unicode.GetBytes(l.ValueData + "\0");
                sb.Append("hex(2):").Append(BitConverter.ToString(bytes).Replace("-", ",").ToLowerInvariant());
            }
            else sb.Append(RegString(l.ValueData));
            sb.Append("\r\n");

            Cleanup.AsUser(c.Shell, l.AsUser, delegate
            {
                File.WriteAllText(file, sb.ToString(), Encoding.Unicode);
                using (var hive = OpenHive(l.Hive, l.View))
                using (var k = hive.OpenSubKey(HivePath(l.Hive, l.Path), true))
                    if (k != null) k.DeleteValue(l.ValueName, false);
                QuarantineIndex.Append(root, Path.GetFileName(file), l.Display, l.ScopeCode, l.App.Name, new List<string>(), "RunValue");
                return 0;
            });
            return "Deleted (backed up)";
        }

        static string RegString(string s) { return "\"" + (s ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"") + "\""; }

        static string RemoveService(Leftover l, ScanContext c)
        {
            if (!ServiceNameRx.IsMatch(l.Path)) return "Kept: unusual service name";
            string root;
            string file = BackupFile(l, c, "service_" + l.Path, ".reg", out root);
            if (file == null) return "Kept: no quarantine folder for the backup";
            try
            {
                using (var sc = new ServiceController(l.Path))
                {
                    if (sc.Status != ServiceControllerStatus.Stopped)
                    {
                        sc.Stop();
                        sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
                    }
                }
            }
            catch (Exception ex) { Log.Warn("Service stop " + l.Path + ": " + ex.Message); }
            if (RunTool("reg.exe", "export \"HKLM\\SYSTEM\\CurrentControlSet\\Services\\" + l.Path + "\" \"" + file + "\" /y /reg:64", false, c) != 0 || !File.Exists(file))
                return "Kept: backup failed";
            int rc = RunTool("sc.exe", "delete \"" + l.Path + "\"", false, c);
            if (rc != 0 && rc != 1072 /* marked for deletion */) return "Kept: sc delete failed (" + rc + ")";
            QuarantineIndex.Append(root, Path.GetFileName(file), "Service " + l.Path, "M64", l.App.Name, new List<string>(), "Service");
            return "Deleted (backed up)" + (rc == 1072 ? " - finishes after restart" : "");
        }

        static string RemoveTask(Leftover l, ScanContext c)
        {
            if (l.Path.IndexOf('"') >= 0 || l.Path.IndexOf("..", StringComparison.Ordinal) >= 0) return "Kept: unusual task name";
            string src = c.TasksDir + l.Path;
            if (!File.Exists(src)) return "Already gone";
            string root;
            string file = BackupFile(l, c, "task_" + Path.GetFileName(l.Path), ".xml", out root);
            if (file == null) return "Kept: no quarantine folder for the backup";
            File.Copy(src, file, false);
            int rc = RunTool("schtasks.exe", "/Delete /TN \"" + l.Path + "\" /F", false, c);
            if (rc != 0) { File.Delete(file); return "Kept: schtasks failed (" + rc + ")"; }
            QuarantineIndex.Append(root, Path.GetFileName(file), "Task " + l.Path, "M64", l.App.Name, new List<string>(), "Task");
            return "Deleted (backed up)";
        }

        // ================================================================== shortcut parsing (no resolution / no disk search)

        [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
        class CShellLink { }

        [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
        interface IShellLinkW
        {
            void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cch, IntPtr pfd, uint fFlags);
            void GetIDList(out IntPtr ppidl);
            void SetIDList(IntPtr pidl);
            void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cch);
            void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
            void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cch);
            void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
            void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cch);
            void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
            void GetHotkey(out short pwHotkey);
            void SetHotkey(short wHotkey);
            void GetShowCmd(out int piShowCmd);
            void SetShowCmd(int iShowCmd);
            void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cch, out int piIcon);
            void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
            void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
            void Resolve(IntPtr hwnd, uint fFlags);
            void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
        }

        static string ShortcutTarget(string lnk)
        {
            object o = null;
            try
            {
                o = new CShellLink();
                ((IPersistFile)o).Load(lnk, 0 /* STGM_READ */);
                var sb = new StringBuilder(1024);
                ((IShellLinkW)o).GetPath(sb, sb.Capacity, IntPtr.Zero, 0x4 /* SLGP_RAWPATH: no resolution */);
                string s = sb.ToString();
                return s.Length == 0 ? null : s;   // MSI "advertised" shortcuts have no path: Windows Installer removes those itself
            }
            catch { return null; }
            finally { if (o != null) Marshal.ReleaseComObject(o); }
        }
    }
}
