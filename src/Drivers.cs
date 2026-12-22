using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace InstalledSoftwareManager
{
    internal sealed class DriverPackage
    {
        public string Published;   // oem12.inf
        public string Original;    // vendor.inf
        public string Provider, Class, Version;
        public DateTime Date;
        public Version Ver;
    }

    /// <summary>
    /// Leftover drivers and services: third-party driver packages no device uses (driver store), and
    /// third-party services/drivers that no installed app, device or device filter uses.
    /// </summary>
    internal static partial class Leftovers
    {
        static readonly Regex OemInfRx = new Regex(@"^oem\d{1,5}\.inf$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly Regex DriverVerRx = new Regex(@"^(\d{1,2})/(\d{1,2})/(\d{4})\s+(\d+(\.\d+){1,3})$", RegexOptions.CultureInvariant);
        static readonly HashSet<string> BindlessClasses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {   // bound without a Class-key InfPath, or used by something other than a device node: never offered
            "Extension", "SoftwareComponent", "Printer", "PrintQueue", "WPD", "Image"
        };

        static string Pnputil { get { return Path.Combine(Environment.SystemDirectory, "pnputil.exe"); } }

        /// <summary>
        /// Parses `pnputil /enum-drivers`. Labels are localised, so fields are taken by position (published, original,
        /// provider, class) and by shape (version), never by label text.
        /// </summary>
        internal static List<DriverPackage> EnumDriverPackages(List<string> notes)
        {
            var list = new List<DriverPackage>();
            string output;
            try
            {
                var psi = new ProcessStartInfo(Pnputil, "/enum-drivers");
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.StandardOutputEncoding = Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage);
                using (var p = Process.Start(psi))
                {
                    output = p.StandardOutput.ReadToEnd();
                    p.WaitForExit(60000);
                }
            }
            catch (Exception ex) { notes.Add("Driver store could not be listed: " + ex.Message); return list; }

            var block = new List<string>();
            foreach (var raw in (output + "\n\n").Split('\n'))
            {
                string line = raw.TrimEnd('\r');
                if (line.Trim().Length == 0)
                {
                    if (block.Count >= 4 && OemInfRx.IsMatch(block[0]))
                    {
                        var d = new DriverPackage();
                        d.Published = block[0].ToLowerInvariant();
                        d.Original = block[1].ToLowerInvariant();
                        d.Provider = block[2];
                        d.Class = block[3];
                        foreach (var v in block)
                        {
                            var m = DriverVerRx.Match(v);
                            if (!m.Success) continue;
                            d.Version = v;
                            System.Version.TryParse(m.Groups[4].Value, out d.Ver);
                            try { d.Date = new DateTime(int.Parse(m.Groups[3].Value), int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value)); } catch { }
                            break;
                        }
                        if (d.Original.EndsWith(".inf") && !Sanitize.HasControlChars(d.Provider + d.Class)) list.Add(d);
                    }
                    block.Clear();
                    continue;
                }
                int colon = line.IndexOf(':');
                if (colon > 0) block.Add(line.Substring(colon + 1).Trim());
            }
            return list;
        }

        /// <summary>oemNN.inf names bound to a device node (present or not), via Control\Class\{guid}\NNNN\InfPath.</summary>
        static HashSet<string> InfsInUse()
        {
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using (var hk = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Default))
                using (var cls = hk.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class"))
                {
                    foreach (var g in cls.GetSubKeyNames())
                    {
                        try
                        {
                            using (var gk = cls.OpenSubKey(g))
                                foreach (var inst in gk.GetSubKeyNames())
                                {
                                    try
                                    {
                                        using (var ik = gk.OpenSubKey(inst))
                                        {
                                            string inf = ik == null ? null : ik.GetValue("InfPath") as string;
                                            if (!string.IsNullOrEmpty(inf)) used.Add(inf.Trim());
                                        }
                                    }
                                    catch { }
                                }
                        }
                        catch { }
                    }
                }
            }
            catch { }
            return used;
        }

        /// <summary>Services named by a device node (Service) or as a device / class filter.</summary>
        static HashSet<string> ServicesUsedByDevices(List<string> notes)
        {
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using (var hk = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Default))
                {
                    using (var en = hk.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum"))
                        foreach (var bus in en.GetSubKeyNames())
                            try
                            {
                                using (var bk = en.OpenSubKey(bus))
                                    foreach (var dev in bk.GetSubKeyNames())
                                        try
                                        {
                                            using (var dk = bk.OpenSubKey(dev))
                                                foreach (var inst in dk.GetSubKeyNames())
                                                    try { using (var ik = dk.OpenSubKey(inst)) CollectServiceRefs(ik, used); } catch { }
                                        }
                                        catch { }
                            }
                            catch { }
                    using (var cls = hk.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class"))
                        foreach (var g in cls.GetSubKeyNames())
                            try { using (var gk = cls.OpenSubKey(g)) CollectServiceRefs(gk, used); } catch { }
                }
            }
            catch (Exception ex) { notes.Add("Device list could not be read: " + ex.Message); }
            return used;
        }

        static void CollectServiceRefs(RegistryKey k, HashSet<string> used)
        {
            if (k == null) return;
            var s = k.GetValue("Service") as string;
            if (!string.IsNullOrEmpty(s)) used.Add(s);
            foreach (var v in new[] { "UpperFilters", "LowerFilters" })
            {
                var arr = k.GetValue(v) as string[];
                if (arr != null) foreach (var a in arr) if (!string.IsNullOrEmpty(a)) used.Add(a);
            }
        }

        static bool IsMicrosoftFile(string path)
        {
            try
            {
                var vi = FileVersionInfo.GetVersionInfo(path);
                string co = vi.CompanyName ?? "";
                return co.IndexOf("Microsoft", StringComparison.OrdinalIgnoreCase) >= 0;
            }
            catch { return false; }
        }

        /// <summary>Called by FindOrphans with the same "claimed" knowledge (installed app names and folders).</summary>
        static void FindDriverLeftovers(ScanContext c, List<Leftover> list, Dictionary<string, AppEntry> groups,
                                        HashSet<string> claimedKeys, List<string> appFolders)
        {
            // ---------------- driver packages in the driver store
            var pkgs = EnumDriverPackages(c.Notes);
            var inUse = InfsInUse();
            if (pkgs.Count > 0 && inUse.Count == 0) { c.Notes.Add("Device bindings unreadable: driver packages not offered."); pkgs.Clear(); }
            var byOriginal = new Dictionary<string, List<DriverPackage>>(StringComparer.OrdinalIgnoreCase);
            foreach (var d in pkgs)
            {
                List<DriverPackage> l;
                if (!byOriginal.TryGetValue(d.Original, out l)) byOriginal[d.Original] = l = new List<DriverPackage>();
                l.Add(d);
            }
            foreach (var d in pkgs)
            {
                if (inUse.Contains(d.Published) || BindlessClasses.Contains(d.Class)) continue;
                if (d.Provider.IndexOf("Microsoft", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                DriverPackage newer = null;
                foreach (var o in byOriginal[d.Original])
                {
                    if (o == d || o.Ver == null || d.Ver == null) continue;
                    if (o.Ver > d.Ver || (o.Ver == d.Ver && o.Date > d.Date))
                        if (newer == null || inUse.Contains(o.Published)) newer = o;
                }
                bool older = newer != null;
                var l = New(Group(groups, older ? "Driver packages: older versions no device uses"
                                                : "Driver packages no device uses (the hardware may only be unplugged - check)"),
                            LeftoverKind.DriverPackage, d.Published, false, older);
                l.ValueName = d.Original;
                l.ValueData = d.Provider + ", " + d.Class + ", " + d.Version;
                l.DefaultChecked = older;
                l.Note = d.Original + " - " + d.Provider + ", " + d.Class + ", " + d.Version +
                         (older ? " - superseded by " + newer.Published + " (" + newer.Version + (inUse.Contains(newer.Published) ? ", in use" : "") + ")"
                                : " - not bound to any device on this PC");
                Add(list, l);
            }

            // ---------------- third-party services / drivers nothing uses
            var deviceServices = ServicesUsedByDevices(c.Notes);
            string win = Cleanup.Norm(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
            var group = Group(groups, "Third-party services and drivers no installed app or device uses (check)");
            try
            {
                using (var hk = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Default))
                using (var svcs = hk.OpenSubKey(@"SYSTEM\CurrentControlSet\Services"))
                {
                    foreach (var s in c.Services)
                    {
                        string name = s.Item1, bin = s.Item2;
                        int type = s.Item3;
                        if (bin == null || !File.Exists(bin) || !ServiceNameRx.IsMatch(name)) continue;
                        if ((type & 0x3B) == 0) continue;   // kernel/fs drivers (1,2,8) and own/shared processes (16,32) only
                        if (deviceServices.Contains(name)) continue;
                        if (Path.GetFileName(bin).Equals("svchost.exe", StringComparison.OrdinalIgnoreCase)) continue;
                        if (appFolders.Exists(delegate (string a) { return Cleanup.AtOrUnder(bin, a); })) continue;
                        if (Cleanup.Under(bin, Path.Combine(Environment.SystemDirectory, "DriverStore"))) continue;   // managed by its driver package
                        if (IsMicrosoftFile(bin)) continue;

                        int start = 3;
                        string display = "";
                        string[] owners = null;
                        try
                        {
                            using (var k = svcs.OpenSubKey(name))
                            {
                                object st = k.GetValue("Start");
                                if (st is int) start = (int)st;
                                display = Convert.ToString(k.GetValue("DisplayName") ?? "");
                                owners = k.GetValue("Owners") as string[];
                            }
                        }
                        catch { }
                        // Owners = the INF(s) that installed it. A Windows INF -> part of Windows. An oem INF still in the
                        // store -> belongs to that driver package (the package scan covers it). All owners gone -> orphan.
                        bool packageGone = false;
                        if (owners != null && owners.Length > 0)
                        {
                            bool keep = false;
                            foreach (var o in owners)
                            {
                                string inf = (o ?? "").Trim();
                                if (!OemInfRx.IsMatch(inf)) { keep = true; break; }
                                if (File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "INF", inf))) { keep = true; break; }
                            }
                            if (keep) continue;
                            packageGone = true;
                        }
                        // an installed app's (or publisher's) name anywhere on the binary's path links it
                        bool linked = false;
                        for (string dir = Path.GetDirectoryName(bin); dir != null && dir.Length > 3; dir = Path.GetDirectoryName(dir))
                            if (Cleanup.ProtectedReason(dir) == null && Claimed(Key(Path.GetFileName(dir)), claimedKeys)) { linked = true; break; }
                        if (linked) continue;
                        bool driver = type == 1 || type == 2 || type == 8;
                        if (driver && start <= 1) continue;   // boot/system-start driver that exists: never offered
                        if (display.StartsWith("@")) display = "";
                        if (Claimed(Key(name), claimedKeys) || (display.Length > 0 && Claimed(Key(StripCompany(display)), claimedKeys))) continue;
                        string vendor = "";
                        try { vendor = (FileVersionInfo.GetVersionInfo(bin).CompanyName ?? "").Trim(); } catch { }
                        if (vendor.Length == 0 && Cleanup.AtOrUnder(bin, win)) continue;   // inside Windows with no vendor: assume it is Windows'

                        var l = New(group, LeftoverKind.Service, name, false, false);
                        l.DefaultChecked = false;
                        if (driver) l.Note = "";
                        string startText = start == 2 ? "automatic" : start == 3 ? "manual" : start == 4 ? "disabled" : "start " + start;
                        l.Note = (packageGone ? "its driver package was removed - " : "") + (driver ? "DRIVER" : "service") + (display.Length > 0 ? " \"" + Sanitize.Clean(display, 120) + "\"" : "") +
                                 " - " + (vendor.Length > 0 ? Sanitize.Clean(vendor, 80) + ", " : "") + startText + " - runs " + bin;
                        Add(list, l);
                    }
                }
            }
            catch (Exception ex) { c.Notes.Add("Service scan failed: " + ex.Message); }
        }

        // ------------------------------------------------------------------ driver package removal (export first)

        static string RemoveDriverPackage(Leftover l, ScanContext c)
        {
            if (!OemInfRx.IsMatch(l.Path)) return "Kept: unexpected driver package name";
            if (InfsInUse().Contains(l.Path)) return "Kept: a device uses it now";
            string root;
            string err = Cleanup.QuarantineRoot(null, false, c.Shell, out root);
            if (err != null) return "Kept: " + err;
            string dest = Path.Combine(root, Cleanup.NewItemName(l.App.Name.Length > 20 ? "driver" : l.App.Name, "driver_" + (l.ValueName ?? l.Path), null));
            int rc = RunTool("pnputil.exe", "/export-driver " + l.Path + " \"" + dest + "\"", false, c);
            if (rc != 0 || !Directory.Exists(dest) || Directory.GetFiles(dest, "*.inf", SearchOption.AllDirectories).Length == 0)
            {
                try { if (Directory.Exists(dest)) Directory.Delete(dest, true); } catch { }
                return "Kept: export (backup) failed (" + rc + ")";
            }
            // No /force: Windows itself refuses to delete a package that is still installed on a device.
            rc = RunTool("pnputil.exe", "/delete-driver " + l.Path, false, c);
            if (rc != 0 && rc != 3010)
            {
                try { Directory.Delete(dest, true); } catch { }
                return "Kept: Windows refused (in use or protected, code " + rc + ")";
            }
            QuarantineIndex.Append(root, Path.GetFileName(dest), "Driver package " + (l.ValueName ?? "") + " (" + l.Path + ")", "M64",
                                   "Driver " + (l.ValueName ?? l.Path), new List<string>(), "DriverPackage");
            return "Deleted (exported to quarantine)" + (rc == 3010 ? " - restart required" : "");
        }
    }
}
