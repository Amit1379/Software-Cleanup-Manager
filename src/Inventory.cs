using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace InstalledSoftwareManager
{
    internal enum AppScope { Machine64, Machine32, User }

    internal sealed class AppEntry
    {
        public string Ref;           // opaque, validated reference to the registry key (what the broker receives)
        public AppScope Scope;
        public string Sid;           // user hive SID for AppScope.User
        public string SubKey;

        public string Name, Version, Publisher, InstallDate, InstallLocation;
        public string RawUninstall, RawQuiet, RawInstallLocation;   // unsanitised: parsed, never displayed raw
        public bool WindowsInstaller, NoRemove;
        public string RawDisplayIcon;   // icon resource path (read for display only)
        public long SizeKb;             // EstimatedSize, KB (vendor-reported, may be 0)

        /// <summary>InstallDate is usually yyyyMMdd; shown as yyyy-MM-dd when it parses.</summary>
        public string DateText
        {
            get
            {
                DateTime d;
                if (InstallDate != null && InstallDate.Length == 8 &&
                    DateTime.TryParseExact(InstallDate, "yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture,
                                           System.Globalization.DateTimeStyles.None, out d))
                    return d.ToString("yyyy-MM-dd");
                return InstallDate ?? "";
            }
        }

        public string FriendlyScope(string mySid)
        {
            if (Scope != AppScope.User) return "All users" + (Scope == AppScope.Machine32 ? " · 32-bit" : "");
            return string.Equals(Sid, mySid, StringComparison.OrdinalIgnoreCase) ? "Only me" : "Another user";
        }

        public string ScopeText
        {
            get
            {
                switch (Scope)
                {
                    case AppScope.Machine64: return "Machine (64-bit)";
                    case AppScope.Machine32: return "Machine (32-bit)";
                    default: return "User " + Sid;
                }
            }
        }
    }

    internal static class Inventory
    {
        const string UninstallPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
        static readonly Regex SidRx = new Regex(@"^S-1-(5-21|12-1)(-\d{1,10}){1,14}$", RegexOptions.CultureInvariant);
        static readonly HashSet<string> SkipReleaseTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Update", "Hotfix", "Security Update", "Service Pack", "Update Rollup" };

        public static List<AppEntry> Scan()
        {
            var list = new List<AppEntry>();
            if (Environment.Is64BitOperatingSystem)
            {
                ScanHive(list, RegistryHive.LocalMachine, RegistryView.Registry64, UninstallPath, AppScope.Machine64, null);
                ScanHive(list, RegistryHive.LocalMachine, RegistryView.Registry32, UninstallPath, AppScope.Machine32, null);
            }
            else
            {
                ScanHive(list, RegistryHive.LocalMachine, RegistryView.Default, UninstallPath, AppScope.Machine32, null);
            }

            try
            {
                using (var users = RegistryKey.OpenBaseKey(RegistryHive.Users, RegistryView.Default))
                {
                    foreach (string sid in users.GetSubKeyNames())
                    {
                        if (!SidRx.IsMatch(sid)) continue;
                        ScanHive(list, RegistryHive.Users, RegistryView.Default, sid + "\\" + UninstallPath, AppScope.User, sid);
                    }
                }
            }
            catch (Exception ex) { Log.Warn("HKEY_USERS enumeration failed: " + ex.Message); }

            list.Sort(delegate (AppEntry a, AppEntry b) { return string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase); });
            return list;
        }

        static void ScanHive(List<AppEntry> list, RegistryHive hive, RegistryView view, string path, AppScope scope, string sid)
        {
            try
            {
                using (var root = RegistryKey.OpenBaseKey(hive, view))
                using (var un = root.OpenSubKey(path, false))
                {
                    if (un == null) return;
                    foreach (string name in un.GetSubKeyNames())
                    {
                        try
                        {
                            using (var k = un.OpenSubKey(name, false))
                            {
                                if (k == null) continue;
                                var e = Read(k, scope, sid, name, false);
                                if (e != null) list.Add(e);
                            }
                        }
                        catch (Exception ex) { Log.Warn("Skipping key " + name + ": " + ex.Message); }
                    }
                }
            }
            catch (UnauthorizedAccessException) { /* other users' hives are unreadable without elevation: expected */ }
            catch (System.Security.SecurityException) { }
            catch (Exception ex) { Log.Warn("Scan failed for " + path + ": " + ex.Message); }
        }

        static AppEntry Read(RegistryKey k, AppScope scope, string sid, string subKey, bool includeHidden)
        {
            string display = Str(k, "DisplayName");
            if (!includeHidden)
            {
                if (string.IsNullOrWhiteSpace(display)) return null;
                if (Dword(k, "SystemComponent") == 1) return null;
                if (!string.IsNullOrWhiteSpace(Str(k, "ParentKeyName"))) return null;
                if (SkipReleaseTypes.Contains(Str(k, "ReleaseType"))) return null;
            }
            var e = new AppEntry();
            e.Scope = scope;
            e.Sid = sid;
            e.SubKey = subKey;
            e.Ref = MakeRef(scope, sid, subKey);
            e.Name = Sanitize.Clean(display, 200);
            if (e.Name.Length == 0) e.Name = Sanitize.Clean(subKey, 200);
            e.Version = Sanitize.Clean(Str(k, "DisplayVersion"), 60);
            e.Publisher = Sanitize.Clean(Str(k, "Publisher"), 120);
            e.InstallDate = Sanitize.Clean(Str(k, "InstallDate"), 20);
            e.InstallLocation = Sanitize.Clean(Str(k, "InstallLocation"), 260);
            e.RawUninstall = Str(k, "UninstallString");
            e.RawQuiet = Str(k, "QuietUninstallString");
            e.RawInstallLocation = Str(k, "InstallLocation");
            e.WindowsInstaller = Dword(k, "WindowsInstaller") == 1;
            e.NoRemove = Dword(k, "NoRemove") == 1;
            e.RawDisplayIcon = Str(k, "DisplayIcon");
            e.SizeKb = Math.Max(0, Dword(k, "EstimatedSize"));
            return e;
        }

        static string Str(RegistryKey k, string n)
        {
            object v = k.GetValue(n, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            return v == null ? string.Empty : Convert.ToString(v);
        }

        static int Dword(RegistryKey k, string n)
        {
            object v = k.GetValue(n);
            if (v is int) return (int)v;
            int r;
            return v != null && int.TryParse(Convert.ToString(v), out r) ? r : 0;
        }

        // ---------- references (the only thing passed across the elevation boundary) ----------

        static string MakeRef(AppScope scope, string sid, string subKey)
        {
            string b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(subKey));
            if (scope == AppScope.User) return "U|" + sid + "|" + b64;
            return (scope == AppScope.Machine64 ? "M64|" : "M32|") + b64;
        }

        public static bool TryParseRef(string r, out AppScope scope, out string sid, out string subKey)
        {
            scope = AppScope.Machine64; sid = null; subKey = null;
            if (string.IsNullOrEmpty(r) || r.Length > 1024) return false;
            string[] p = r.Split('|');
            string b64;
            if (p.Length == 2 && p[0] == "M64") { scope = AppScope.Machine64; b64 = p[1]; }
            else if (p.Length == 2 && p[0] == "M32") { scope = AppScope.Machine32; b64 = p[1]; }
            else if (p.Length == 3 && p[0] == "U" && SidRx.IsMatch(p[1])) { scope = AppScope.User; sid = p[1]; b64 = p[2]; }
            else return false;
            try { subKey = Encoding.UTF8.GetString(Convert.FromBase64String(b64)); }
            catch { return false; }
            if (subKey.Length == 0 || subKey.Length > 255 || subKey.IndexOf('\\') >= 0 || subKey.IndexOf('/') >= 0 ||
                Sanitize.HasControlChars(subKey) || subKey == "." || subKey == "..")
                return false;
            return true;
        }

        static RegistryKey Open(AppScope scope, string sid, string subKey, out RegistryKey root)
        {
            if (scope == AppScope.User)
            {
                root = RegistryKey.OpenBaseKey(RegistryHive.Users, RegistryView.Default);
                return root.OpenSubKey(sid + "\\" + UninstallPath + "\\" + subKey, false);
            }
            var view = !Environment.Is64BitOperatingSystem ? RegistryView.Default
                     : scope == AppScope.Machine64 ? RegistryView.Registry64 : RegistryView.Registry32;
            root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            return root.OpenSubKey(UninstallPath + "\\" + subKey, false);
        }

        /// <summary>Re-reads one entry straight from the registry (broker side). Null if gone.</summary>
        public static AppEntry Load(string r)
        {
            AppScope scope; string sid, subKey;
            if (!TryParseRef(r, out scope, out sid, out subKey)) return null;
            RegistryKey root;
            using (var k = Open(scope, sid, subKey, out root))
            {
                try { return k == null ? null : Read(k, scope, sid, subKey, true); }
                finally { root.Dispose(); }
            }
        }

        public static bool Exists(AppEntry e)
        {
            RegistryKey root;
            using (var k = Open(e.Scope, e.Sid, e.SubKey, out root))
            {
                root.Dispose();
                return k != null;
            }
        }
    }

    // =====================================================================================
    // Command planning: turns a registry entry into an exact, validated process launch.
    // =====================================================================================

    internal sealed class LaunchPlan
    {
        public bool IsMsi;
        public string ProductCode;
        public string Exe;
        public string Args;
        public string WorkDir;
        public bool UsedQuiet;

        public bool NoWindow;          // helper tools (reg.exe, sc.exe, schtasks.exe): no console window
        public string CommandLine { get { return "\"" + Exe + "\"" + (string.IsNullOrEmpty(Args) ? "" : " " + Args); } }

        public bool SameAs(LaunchPlan o)
        {
            return o != null && IsMsi == o.IsMsi &&
                   string.Equals(Exe, o.Exe, StringComparison.OrdinalIgnoreCase) && Args == o.Args;
        }
    }

    internal sealed class Assessment
    {
        public LaunchPlan Plan;
        public readonly List<string> Blocks = new List<string>();
        public readonly List<string> Warnings = new List<string>();
        public string SignatureText = "";
        public bool Blocked { get { return Blocks.Count > 0; } }

        public string Summary
        {
            get
            {
                if (Blocked) return "Blocked: " + Blocks[0];
                if (Warnings.Count > 0) return "Caution: " + Warnings[0];
                return "OK";
            }
        }
    }

    internal static class Planner
    {
        static readonly Regex GuidRx = new Regex(@"\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}", RegexOptions.CultureInvariant);
        static readonly Regex GuidOnlyRx = new Regex(@"^\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}$", RegexOptions.CultureInvariant);
        static readonly Regex MsiFirstTokenRx = new Regex(@"^\s*""?(?:[^""\s]*\\)?msiexec(?:\.exe)?""?(?:\s|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly Regex ExeEndRx = new Regex(@"\.exe(?=\s|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        static readonly HashSet<string> ScriptHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "cmd.exe", "powershell.exe", "pwsh.exe", "wscript.exe", "cscript.exe", "rundll32.exe", "mshta.exe", "regsvr32.exe", "conhost.exe" };

        static readonly Regex CautionRx = new Regex(
            @"Visual C\+\+.*Redistributable|Microsoft \.NET|\.NET (Desktop )?Runtime|ASP\.NET Core|Windows Desktop Runtime|" +
            @"Microsoft Edge|WebView2|Windows App Runtime|Windows SDK|Software Development Kit|Update Health|PC Health|" +
            @"\bDrivers?\b|Chipset|Graphics|NVIDIA|AMD Software|Realtek|Intel\(R\)|Thunderbolt|Bluetooth|Firmware|BIOS|TPM|BitLocker|" +
            @"Defender|CrowdStrike|SentinelOne|Sophos|Symantec|McAfee|Trend Micro|Carbon Black|Cylance|ESET|Kaspersky|Bitdefender|" +
            @"Malwarebytes|Tanium|Intune|Configuration Manager|Qualys|Rapid7|Tenable|Zscaler|GlobalProtect|AnyConnect|Secure Client|FortiClient",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        static string WindowsDir { get { return Environment.GetFolderPath(Environment.SpecialFolder.Windows); } }

        /// <param name="expand">environment expansion appropriate for the account that will run it</param>
        /// <param name="lockedHandle">if non-zero, signature is verified against this already-locked handle</param>
        public static Assessment Assess(AppEntry e, bool silent, string runAsSid, string runAsError, bool runAsElevated,
                                        Func<string, string> expand, bool checkSignature, IntPtr lockedHandle)
        {
            var a = new Assessment();

            if (e.NoRemove) a.Blocks.Add("The vendor marked this entry as not removable (NoRemove).");

            if (e.Scope == AppScope.User)
            {
                if (runAsError != null) a.Blocks.Add(runAsError);
                else if (!string.Equals(e.Sid, runAsSid, StringComparison.OrdinalIgnoreCase))
                    a.Blocks.Add("Belongs to another user account. Sign in as that user to remove it.");
                else if (runAsElevated)
                    a.Warnings.Add("UAC is disabled for your account: this per-user uninstaller will run with full admin rights.");
            }

            string err;
            a.Plan = BuildPlan(e, silent, expand, out err);
            if (a.Plan == null)
            {
                a.Blocks.Add(err);
                return a;
            }
            if (silent && !a.Plan.IsMsi && !a.Plan.UsedQuiet)
                a.Warnings.Add("No silent uninstall command is registered; the vendor UI will be shown.");

            if (!a.Plan.IsMsi)
            {
                string self = System.Windows.Forms.Application.ExecutablePath;
                if (string.Equals(Path.GetFullPath(a.Plan.Exe), Path.GetFullPath(self), StringComparison.OrdinalIgnoreCase))
                    a.Blocks.Add("Refusing to run this tool as an uninstaller.");

                string fileName = Path.GetFileName(a.Plan.Exe);
                if (ScriptHosts.Contains(fileName))
                    a.Warnings.Add("Runs " + fileName + " - a script host / loader whose arguments cannot be verified.");

                // Machine-scope commands run elevated: the file must be admin-controlled.
                if (e.Scope != AppScope.User)
                {
                    string block, warn;
                    Acl.CheckExecutable(a.Plan.Exe, out block, out warn);
                    if (block != null) a.Blocks.Add(block);
                    if (warn != null) a.Warnings.Add(warn);
                }

                bool inWindows = a.Plan.Exe.StartsWith(WindowsDir + "\\", StringComparison.OrdinalIgnoreCase);
                if (checkSignature)
                {
                    if (inWindows)
                        a.SignatureText = "Windows component (catalog-signed, TrustedInstaller-owned)";
                    else
                    {
                        string detail;
                        var st = Signature.Verify(a.Plan.Exe, lockedHandle, out detail);
                        a.SignatureText = detail;
                        if (st == SignatureState.Rejected) a.Blocks.Add(detail);
                        else if (st == SignatureState.Unsigned) a.Warnings.Add("Uninstaller is not digitally signed.");
                        else if (st == SignatureState.NotTrusted) a.Warnings.Add(detail);
                    }
                }
            }
            else
            {
                a.SignatureText = "Windows Installer (msiexec /x, cached package)";
            }

            if (CautionRx.IsMatch(e.Name ?? ""))
                a.Warnings.Add("Runtime, driver or security component - other software or the device may depend on it.");

            return a;
        }

        public static LaunchPlan BuildPlan(AppEntry e, bool silent, Func<string, string> expand, out string error)
        {
            error = null;
            string raw = (silent && !string.IsNullOrWhiteSpace(e.RawQuiet)) ? e.RawQuiet : e.RawUninstall;
            bool usedQuiet = silent && !string.IsNullOrWhiteSpace(e.RawQuiet);

            // ---- MSI: only the product code is taken from the registry ----
            string guid = null;
            if (e.WindowsInstaller && GuidOnlyRx.IsMatch(e.SubKey)) guid = e.SubKey;
            bool msiCommand = !string.IsNullOrEmpty(raw) && MsiFirstTokenRx.IsMatch(raw);
            if (guid == null && msiCommand)
            {
                var m = GuidRx.Match(raw);
                if (m.Success) guid = m.Value;
                else { error = "msiexec command without a valid product code."; return null; }
            }
            if (guid != null)
            {
                var p = new LaunchPlan();
                p.IsMsi = true;
                p.ProductCode = guid.ToUpperInvariant();
                p.Exe = Path.Combine(Environment.SystemDirectory, "msiexec.exe");
                p.Args = "/x " + p.ProductCode + (silent ? " /qn /norestart" : "");
                p.WorkDir = Environment.SystemDirectory;
                p.UsedQuiet = silent;
                return p;
            }

            // ---- EXE ----
            if (string.IsNullOrWhiteSpace(raw)) { error = "No uninstall command is registered."; return null; }
            if (Sanitize.HasControlChars(raw)) { error = "Uninstall command contains control characters."; return null; }
            if (raw.Length > 4000) { error = "Uninstall command is unreasonably long."; return null; }

            string s = raw.Trim();
            string exe, args;
            if (s.StartsWith("\""))
            {
                int end = s.IndexOf('"', 1);
                if (end < 0) { error = "Unbalanced quotes in uninstall command."; return null; }
                exe = s.Substring(1, end - 1);
                args = s.Substring(end + 1).Trim();
            }
            else
            {
                // Unquoted: resolve ONLY to a prefix ending in ".exe" that exists - never "C:\Program".
                exe = null; args = "";
                foreach (Match m in ExeEndRx.Matches(s))
                {
                    string cand = s.Substring(0, m.Index + 4);
                    if (File.Exists(expand(cand))) { exe = cand; args = s.Substring(m.Index + 4).Trim(); break; }
                }
                if (exe == null) { error = "Cannot locate the uninstaller executable in an unquoted command."; return null; }
            }

            exe = expand(exe).Trim();
            args = expand(args);
            if (exe.IndexOf('%') >= 0) { error = "Uninstaller path has unresolved environment variables."; return null; }
            if (exe.Length < 4 || !char.IsLetter(exe[0]) || exe[1] != ':' || exe[2] != '\\')
            { error = "Uninstaller path is not an absolute local path (UNC/relative paths are refused): " + Sanitize.Clean(exe); return null; }
            try
            {
                exe = Path.GetFullPath(exe);
                var drive = new DriveInfo(exe.Substring(0, 3));
                if (drive.DriveType != DriveType.Fixed) { error = "Uninstaller is not on a fixed local drive."; return null; }
            }
            catch (Exception ex) { error = "Invalid uninstaller path: " + ex.Message; return null; }
            if (!exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) { error = "Uninstaller is not an .exe file: " + Sanitize.Clean(exe); return null; }
            if (!File.Exists(exe)) { error = "Uninstaller not found: " + Sanitize.Clean(exe); return null; }

            var plan = new LaunchPlan();
            plan.Exe = exe;
            plan.Args = args;
            plan.WorkDir = Path.GetDirectoryName(exe);
            plan.UsedQuiet = usedQuiet;
            return plan;
        }
    }
}
