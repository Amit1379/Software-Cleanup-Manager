using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace SoftwareCleanupManager
{
    internal sealed class QuarantineItem
    {
        public string Path;
        public string Name;
        public bool Machine;      // false = the signed-in user's own quarantine (handled with that user's rights)
        public bool IsLink;       // a junction/symlink sitting in the quarantine: only the link is removed
        public long Bytes;
        public int Files;
        public DateTime? MovedOn;
        public string Root;                                      // quarantine root it lives in
        public string Origin;                                    // original folder, from the index (null = unknown)
        public string Scope;                                     // M64 / M32 / U
        public string App;
        public List<string> Backups = new List<string>();        // .reg backups taken by the same cleanup (v5.0 items)
        public string Kind = "Folder";                           // Folder | Shortcut | RegKey | RunValue | Service | Task
        public string KindText
        {
            get
            {
                switch (Kind)
                {
                    case "RegKey": return "Registry key";
                    case "RunValue": return "Startup entry";
                    case "Task": return "Scheduled task";
                    case "DriverPackage": return "Driver package";
                    default: return Kind;
                }
            }
        }
        public bool IsBackupFile { get { return Kind == "RegKey" || Kind == "RunValue" || Kind == "Service" || Kind == "Task"; } }
        public string LeafName { get { return System.IO.Path.GetFileName(Path); } }
    }

    /// <summary>
    /// Tab-separated record of where each quarantined folder came from. The machine index lives in the
    /// admin-only quarantine root; a user's index lives in (and is only ever used with) that user's rights.
    /// </summary>
    internal static class QuarantineIndex
    {
        public const string FileName = "quarantine-index.tsv";

        static readonly HashSet<string> Kinds = new HashSet<string> { "Folder", "Shortcut", "RegKey", "RunValue", "Service", "Task", "DriverPackage" };

        public static void Append(string root, string item, string origin, string scope, string app, List<string> backups, string kind)
        {
            string line = string.Join("\t", new[] { item, Sanitize.Clean(origin, 1000).Replace("\t", " "), scope, Sanitize.Clean(app, 200).Replace("\t", " "),
                                                    string.Join(";", backups), kind ?? "Folder" });
            File.AppendAllText(System.IO.Path.Combine(root, FileName), line + "\r\n", new System.Text.UTF8Encoding(false));
        }

        public static Dictionary<string, string[]> Load(string root)
        {
            var map = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
            string file = System.IO.Path.Combine(root, FileName);
            if (!File.Exists(file) || (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) return map;
            foreach (var line in File.ReadAllLines(file))
            {
                var p = line.Split('\t');
                if ((p.Length != 5 && p.Length != 6) || p[0].Length == 0 || p[0].IndexOfAny(new[] { '\\', '/' }) >= 0) continue;
                string kind = p.Length == 6 ? p[5] : "Folder";
                if (!Kinds.Contains(kind) || Sanitize.HasControlChars(p[1])) continue;
                bool isPath = kind == "Folder" || kind == "Shortcut";
                if (isPath && (p[1].Length < 4 || p[1][1] != ':' || p[1][2] != '\\')) continue;
                if (p.Length == 5) { Array.Resize(ref p, 6); p[5] = "Folder"; }
                map[p[0]] = p;
            }
            return map;
        }

        public static void Remove(string root, string item)
        {
            string file = System.IO.Path.Combine(root, FileName);
            if (!File.Exists(file)) return;
            var keep = new List<string>();
            foreach (var line in File.ReadAllLines(file))
                if (!line.StartsWith(item + "\t", StringComparison.OrdinalIgnoreCase)) keep.Add(line);
            File.WriteAllLines(file, keep, new System.Text.UTF8Encoding(false));
        }
    }

    /// <summary>
    /// Lists and permanently deletes quarantined folders. Deletion never follows a reparse point
    /// (junction/symlink/mount point): a link is removed as a link, its target is never touched.
    /// Machine items are deleted elevated, one directory at a time, after each directory has been
    /// made admin-only so nobody can swap a sub-folder for a junction mid-delete.
    /// User items are deleted while impersonating that user, so they can never exceed the user's rights.
    /// </summary>
    internal static class QuarantineStore
    {
        const FileAttributes Reparse = FileAttributes.ReparsePoint;

        public static List<string> MachineRoots(List<string> warnings)
        {
            var roots = new List<string>();
            var candidates = new List<string>();
            string pd = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            foreach (var n in new[] { AppInfo.DataName, AppInfo.LegacyDataName })
                candidates.Add(Path.Combine(Path.Combine(pd, n), "Quarantine"));
            foreach (var d in DriveInfo.GetDrives())
            {
                try
                {
                    if (d.DriveType == DriveType.Fixed && d.IsReady)
                    {
                        candidates.Add(Path.Combine(d.RootDirectory.FullName, AppInfo.DataName + ".Quarantine"));
                        candidates.Add(Path.Combine(d.RootDirectory.FullName, AppInfo.LegacyDataName + ".Quarantine"));
                    }
                }
                catch { }
            }
            foreach (var c in candidates)
            {
                if (!Directory.Exists(c)) continue;
                if (Acl.IsFolderSecure(c)) roots.Add(c);
                else warnings.Add("Not touched (unsafe ownership/permissions): " + c);
            }
            return roots;
        }

        public static string UserRoot(ShellUser shell)
        {
            if (shell == null || shell.Token == IntPtr.Zero) return null;
            string local = shell.Expand("%LOCALAPPDATA%");
            if (local.IndexOf('%') >= 0) return null;
            string r = Path.Combine(AppInfo.DataFolder(local), "Quarantine");
            return Directory.Exists(r) ? r : null;
        }

        public static List<QuarantineItem> List(ShellUser shell, List<string> warnings)
        {
            var items = new List<QuarantineItem>();
            foreach (var root in MachineRoots(warnings)) AddChildren(items, root, true);
            string ur = UserRoot(shell);
            if (ur != null)
            {
                if ((File.GetAttributes(ur) & Reparse) != 0) warnings.Add("Not touched (is a link): " + ur);
                else AddChildren(items, ur, false);
            }
            return items;
        }

        static void AddChildren(List<QuarantineItem> items, string root, bool machine)
        {
            Dictionary<string, string[]> index;
            try { index = QuarantineIndex.Load(root); }
            catch { index = new Dictionary<string, string[]>(); }
            foreach (var fsi in new DirectoryInfo(root).EnumerateFileSystemInfos())
            {
                if (string.Equals(fsi.Name, QuarantineIndex.FileName, StringComparison.OrdinalIgnoreCase)) continue;
                var it = new QuarantineItem();
                it.Root = root;
                string[] rec;
                if (index.TryGetValue(fsi.Name, out rec))
                {
                    it.Origin = rec[1];
                    it.Scope = rec[2];
                    it.App = rec[3];
                    foreach (var b in rec[4].Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries)) it.Backups.Add(b);
                    it.Kind = rec[5];
                }
                it.Path = fsi.FullName;
                it.Name = Sanitize.Clean(fsi.Name, 200);
                it.Machine = machine;
                it.IsLink = (fsi.Attributes & Reparse) != 0;
                DateTime t;
                if (fsi.Name.Length >= 15 && DateTime.TryParseExact(fsi.Name.Substring(0, 15), "yyyyMMdd_HHmmss",
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out t))
                    it.MovedOn = t;
                if (!it.IsLink) Measure(fsi, it);
                items.Add(it);
            }
        }

        static void Measure(FileSystemInfo fsi, QuarantineItem it)
        {
            try
            {
                var fi = fsi as FileInfo;
                if (fi != null) { it.Bytes += fi.Length; it.Files++; return; }
                foreach (var child in ((DirectoryInfo)fsi).EnumerateFileSystemInfos())
                {
                    if ((child.Attributes & Reparse) != 0) { it.Files++; continue; }   // never measure through a link
                    Measure(child, it);
                }
            }
            catch { /* unreadable parts are simply not counted */ }
        }

        // ------------------------------------------------------------------ deletion

        public static string Delete(QuarantineItem it, ShellUser shell)
        {
            var errors = new List<string>();
            int deleted = 0;
            try
            {
                if (it.Machine)
                {
                    EnablePrivilege("SeTakeOwnershipPrivilege");
                    DeleteTree(it.Path, true, errors, ref deleted);
                }
                else
                {
                    if (shell == null || shell.Token == IntPtr.Zero) return "Skipped: no user session";
                    using (var id = new WindowsIdentity(shell.Token))
                    using (id.Impersonate())
                        DeleteTree(it.Path, false, errors, ref deleted);
                }
            }
            catch (Exception ex)
            {
                errors.Add(ex.Message);
            }
            bool gone = !File.Exists(it.Path) && !Directory.Exists(it.Path);
            if (gone) ForgetInIndex(it, shell);
            string s = gone
                ? "Deleted" + (it.IsLink ? " (link only - target untouched)" : " (" + deleted + " items)")
                : "Partly deleted: " + errors.Count + " item(s) could not be removed" + (errors.Count > 0 ? " - " + errors[0] : "");
            Log.Info("QUARANTINE DELETE " + it.Path + ": " + s);
            return s;
        }

        static void ForgetInIndex(QuarantineItem it, ShellUser shell)
        {
            try
            {
                if (it.Machine) QuarantineIndex.Remove(it.Root, it.LeafName);
                else using (var id = new WindowsIdentity(shell.Token)) using (id.Impersonate()) QuarantineIndex.Remove(it.Root, it.LeafName);
            }
            catch (Exception ex) { Log.Warn("Index update failed: " + ex.Message); }
        }

        // ------------------------------------------------------------------ restore

        /// <summary>Moves the folder back and re-imports the registry backups taken by the same cleanup.</summary>
        public static string Restore(QuarantineItem it, ShellUser shell)
        {
            if (it.Origin == null) return "Cannot restore: the original location was not recorded";
            if (it.IsLink) return "Cannot restore: item is a link";
            if (!it.Machine && (shell == null || shell.Token == IntPtr.Zero)) return "Cannot restore: no user session";
            if (it.IsBackupFile) return RestoreBackup(it, shell);
            if (it.Kind == "DriverPackage") return RestoreDriver(it, shell);
            string folderResult;
            try
            {
                if (it.Machine) folderResult = RestoreFolder(it);
                else
                {
                    using (var id = new WindowsIdentity(shell.Token))
                    using (id.Impersonate())
                        folderResult = RestoreFolder(it);
                }
            }
            catch (Exception ex) { folderResult = "Cannot restore: " + ex.Message; }
            if (!folderResult.StartsWith("Restored")) { Log.Warn("RESTORE " + it.Path + ": " + folderResult); return folderResult; }

            var regs = new List<string>();
            foreach (var b in it.Backups) regs.Add(ImportReg(b, it, shell));
            ForgetInIndex(it, shell);
            string s = folderResult + (regs.Count > 0 ? "; registry: " + string.Join(", ", regs) : "");
            Log.Info("RESTORE " + it.Path + ": " + s);
            return s;
        }

        static string RestoreFolder(QuarantineItem it)
        {
            string origin = Cleanup.Norm(it.Origin);
            if (origin == null || origin.Length <= 3) return "Cannot restore: invalid original location";
            if (it.Kind == "Shortcut")
            {
                if (!origin.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) return "Cannot restore: not a shortcut";
            }
            else
            {
                string pr = Cleanup.ProtectedReason(origin);
                if (pr != null) return "Cannot restore: target " + pr;
            }
            if (Directory.Exists(origin) || File.Exists(origin))
                return "Cannot restore: something already exists at " + origin + " (reinstalled?)";
            string parent = System.IO.Path.GetDirectoryName(origin);
            string leaf = System.IO.Path.GetFileName(origin);

            // Refuse if any existing ancestor is a link: never create or restore through a junction.
            for (string d = parent; d != null; d = System.IO.Path.GetDirectoryName(d))
                if (Directory.Exists(d) && (File.GetAttributes(d) & Reparse) != 0)
                    return "Cannot restore: " + d + " is a link/junction";
            Directory.CreateDirectory(parent);

            using (SafeFileHandle hp = Native.CreateFile(parent, Native.FILE_ADD_SUBDIRECTORY | Native.FILE_ADD_FILE |
                       Native.FILE_READ_ATTRIBUTES | Native.SYNCHRONIZE, Native.FILE_SHARE_ALL, IntPtr.Zero,
                       Native.OPEN_EXISTING, Native.FILE_FLAG_BACKUP_SEMANTICS, IntPtr.Zero))
            {
                if (hp.IsInvalid) return "Cannot restore: cannot open " + parent + " (" + new Win32Exception().Message + ")";
                var sb = new System.Text.StringBuilder(1024);
                uint len = Native.GetFinalPathNameByHandle(hp, sb, (uint)sb.Capacity, 0);
                string final = len == 0 ? "" : sb.ToString();
                if (final.StartsWith(@"\\?\")) final = final.Substring(4);
                if (!string.Equals(final.TrimEnd('\\'), parent.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                    return "Cannot restore: " + parent + " resolves to " + final + " (link in the path)";

                using (SafeFileHandle hi = Native.CreateFile(it.Path, Native.DELETE | Native.FILE_READ_ATTRIBUTES | Native.SYNCHRONIZE,
                           Native.FILE_SHARE_ALL, IntPtr.Zero, Native.OPEN_EXISTING,
                           Native.FILE_FLAG_BACKUP_SEMANTICS | Native.FILE_FLAG_OPEN_REPARSE_POINT, IntPtr.Zero))
                {
                    if (hi.IsInvalid) return "Cannot restore: cannot open quarantined folder (" + new Win32Exception().Message + ")";
                    Native.BY_HANDLE_FILE_INFORMATION fi;
                    bool wantDir = it.Kind != "Shortcut";
                    if (!Native.GetFileInformationByHandle(hi, out fi) || ((fi.dwFileAttributes & 0x10) != 0) != wantDir || (fi.dwFileAttributes & 0x400) != 0)
                        return "Cannot restore: quarantined item is not a plain " + (wantDir ? "folder" : "file");
                    // Rename relative to the pinned parent handle: the destination cannot be redirected.
                    if (!Cleanup.RenameByHandle(hi, hp.DangerousGetHandle(), leaf))
                        return "Cannot restore: move failed (" + new Win32Exception().Message + ")";
                }
            }
            return "Restored to " + origin;
        }

        /// <summary>Exported driver package: re-added to the driver store with pnputil (devices pick it up again).</summary>
        static string RestoreDriver(QuarantineItem it, ShellUser shell)
        {
            if (!it.Machine) return "Cannot restore: not a machine item";
            if (!Directory.Exists(it.Path) || (File.GetAttributes(it.Path) & Reparse) != 0) return "Cannot restore: exported package is missing";
            var infs = Directory.GetFiles(it.Path, "*.inf", SearchOption.TopDirectoryOnly);
            if (infs.Length == 0) infs = Directory.GetFiles(it.Path, "*.inf", SearchOption.AllDirectories);
            if (infs.Length == 0) return "Cannot restore: no .inf in the exported package";
            var plan = new LaunchPlan();
            plan.Exe = System.IO.Path.Combine(Environment.SystemDirectory, "pnputil.exe");
            plan.Args = "/add-driver \"" + infs[0] + "\" /install";
            plan.WorkDir = Environment.SystemDirectory;
            plan.NoWindow = true;
            var r = Launcher.Run(plan, IntPtr.Zero, TimeSpan.FromMinutes(5), null);
            // pnputil: 0 ok, 3010 ok + restart, 259 = added but no matching device present (still restored to the store)
            if (r.Error != null || r.TimedOut || (r.ExitCode != 0 && r.ExitCode != 3010 && r.ExitCode != 259))
            {
                string f = "Restore failed (" + (r.Error ?? ("exit " + r.ExitCode)) + ")";
                Log.Warn("RESTORE driver " + it.Origin + ": " + f);
                return f;
            }
            Delete(it, shell);   // the export is no longer needed once the package is back in the store
            string s = "Driver package re-added to the driver store" + (r.ExitCode == 3010 ? " - restart required" : "");
            Log.Info("RESTORE driver " + it.Origin + ": " + s);
            return s;
        }

        /// <summary>Registry key / startup value / service / scheduled task: the quarantined item IS the backup file.</summary>
        static string RestoreBackup(QuarantineItem it, ShellUser shell)
        {
            if (!File.Exists(it.Path) || (File.GetAttributes(it.Path) & Reparse) != 0) return "Cannot restore: backup file is missing";
            if ((it.Kind == "Service" || it.Kind == "Task") && !it.Machine) return "Cannot restore: not a machine item";
            var plan = new LaunchPlan();
            plan.WorkDir = Environment.SystemDirectory;
            plan.NoWindow = true;
            string ok;
            if (it.Kind == "Task")
            {
                if (!it.Origin.StartsWith("Task \\") || it.Origin.IndexOf('"') >= 0) return "Cannot restore: invalid task name";
                plan.Exe = System.IO.Path.Combine(Environment.SystemDirectory, "schtasks.exe");
                plan.Args = "/Create /TN \"" + it.Origin.Substring(5) + "\" /XML \"" + it.Path + "\"";
                ok = "Scheduled task re-created";
            }
            else
            {
                if (!it.Path.EndsWith(".reg", StringComparison.OrdinalIgnoreCase)) return "Cannot restore: not a .reg backup";
                plan.Exe = System.IO.Path.Combine(Environment.SystemDirectory, "reg.exe");
                plan.Args = "import \"" + it.Path + "\"" + (it.Kind == "Service" || it.Scope == "M64" ? " /reg:64" : it.Scope == "M32" ? " /reg:32" : "");
                ok = it.Kind == "Service" ? "Service registration restored (active after restart)" : "Registry restored";
            }
            // User items are imported AS THE USER, so a crafted backup can never write outside that user's rights.
            var r = Launcher.Run(plan, it.Machine || !Elevation.IsElevated() ? IntPtr.Zero : shell.Token, TimeSpan.FromMinutes(2), null);
            string s;
            if (r.Error == null && !r.TimedOut && r.ExitCode == 0)
            {
                s = ok;
                try
                {
                    if (it.Machine) File.Delete(it.Path);
                    else using (var id = new WindowsIdentity(shell.Token)) using (id.Impersonate()) File.Delete(it.Path);
                }
                catch { }
                ForgetInIndex(it, shell);
            }
            else s = "Restore failed (" + (r.Error ?? ("exit " + r.ExitCode)) + ")";
            Log.Info("RESTORE " + it.KindText + " " + it.Origin + ": " + s);
            return s;
        }

        static string ImportReg(string backup, QuarantineItem it, ShellUser shell)
        {
            if (backup.IndexOfAny(new[] { '\\', '/', ':', '"' }) >= 0 || !backup.StartsWith("regbackup_") || !backup.EndsWith(".reg"))
                return backup + " skipped (invalid name)";
            string file = System.IO.Path.Combine(Log.MachineFolder, backup);
            if (!File.Exists(file)) return backup + " missing";
            var plan = new LaunchPlan();
            plan.Exe = System.IO.Path.Combine(Environment.SystemDirectory, "reg.exe");
            plan.Args = "import \"" + file + "\"" + (it.Scope == "M64" ? " /reg:64" : it.Scope == "M32" ? " /reg:32" : "");
            plan.WorkDir = Environment.SystemDirectory;
            plan.NoWindow = true;
            // Per-user backups are imported AS THE USER: a registry link in their hive can never make us write to HKLM.
            IntPtr token = it.Machine ? IntPtr.Zero : shell.Token;
            if (!it.Machine && token == IntPtr.Zero) return backup + " skipped (no user session)";
            var r = Launcher.Run(plan, token, TimeSpan.FromMinutes(2), null);
            return backup + (r.Error == null && !r.TimedOut && r.ExitCode == 0 ? " imported" : " import failed (" + (r.Error ?? ("exit " + r.ExitCode)) + ")");
        }

        /// <summary>Developer hook: restore by handle-relative rename (no registry), current user rights.</summary>
        public static string SelfTestRestore(string quarantined, string origin)
        {
            var it = new QuarantineItem();
            it.Path = quarantined; it.Origin = origin; it.Machine = true;
            return RestoreFolder(it);
        }

        static void DeleteTree(string path, bool machine, List<string> errors, ref int deleted)
        {
            FileAttributes attr = File.GetAttributes(path);
            if ((attr & Reparse) != 0)
            {
                // Remove the link itself (RemoveDirectory / DeleteFile on a reparse point never touch the target).
                if ((attr & FileAttributes.Directory) != 0) Directory.Delete(path, false); else File.Delete(path);
                deleted++;
                return;
            }
            if ((attr & FileAttributes.Directory) == 0)
            {
                DeleteFile(path, errors, ref deleted);
                return;
            }

            if (machine && !Acl.IsFolderSecure(path))
            {
                LockDown(path);
                if (!Acl.IsFolderSecure(path)) { errors.Add("cannot secure " + path); return; }
            }

            foreach (var child in Directory.EnumerateFileSystemEntries(path))
            {
                try { DeleteTree(child, machine, errors, ref deleted); }
                catch (Exception ex) { errors.Add(Sanitize.Clean(child, 200) + ": " + ex.Message); }
            }
            try
            {
                if ((attr & FileAttributes.ReadOnly) != 0) File.SetAttributes(path, FileAttributes.Directory);
                Directory.Delete(path, false);
                deleted++;
            }
            catch (Exception ex) { errors.Add(Sanitize.Clean(path, 200) + ": " + ex.Message); }
        }

        static void DeleteFile(string path, List<string> errors, ref int deleted)
        {
            try
            {
                File.Delete(path);   // works via the parent's delete-child right; never changes the file's ACL
                deleted++;
            }
            catch (UnauthorizedAccessException)
            {
                // Preferred: remove just this name, ignoring the read-only flag, without modifying the file at all.
                if (DeleteIgnoringReadOnly(path)) { deleted++; return; }
                // Fallback (older Windows): clear read-only, but only if this name is the file's only hard link -
                // otherwise we would be modifying some other file (possibly a system file) as well.
                if (LinkCount(path) == 1 && (File.GetAttributes(path) & FileAttributes.ReadOnly) != 0)
                {
                    File.SetAttributes(path, FileAttributes.Normal);
                    File.Delete(path);
                    deleted++;
                }
                else throw;
            }
        }

        /// <summary>FileDispositionInfoEx: DELETE | POSIX_SEMANTICS | IGNORE_READONLY_ATTRIBUTE (Windows 10 1809+).</summary>
        static bool DeleteIgnoringReadOnly(string path)
        {
            using (var h = Native.CreateFile(path, Native.DELETE, Native.FILE_SHARE_ALL, IntPtr.Zero,
                       Native.OPEN_EXISTING, Native.FILE_FLAG_OPEN_REPARSE_POINT, IntPtr.Zero))
            {
                if (h.IsInvalid) return false;
                IntPtr buf = Marshal.AllocHGlobal(4);
                try
                {
                    Marshal.WriteInt32(buf, 0x1 | 0x2 | 0x10);
                    return Native.SetFileInformationByHandle(h, 21 /* FileDispositionInfoEx */, buf, 4);
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
        }

        static uint LinkCount(string path)
        {
            using (var h = Native.CreateFile(path, Native.FILE_READ_ATTRIBUTES, Native.FILE_SHARE_ALL, IntPtr.Zero,
                       Native.OPEN_EXISTING, Native.FILE_FLAG_OPEN_REPARSE_POINT, IntPtr.Zero))
            {
                Native.BY_HANDLE_FILE_INFORMATION info;
                if (h.IsInvalid || !Native.GetFileInformationByHandle(h, out info)) return 0;
                return info.nNumberOfLinks;
            }
        }

        /// <summary>Owner = Administrators, protected DACL SYSTEM+Administrators only. Set by handle, no propagation.</summary>
        static void LockDown(string dir)
        {
            var owner = new RawSecurityDescriptor("O:BA");
            var dacl = new RawSecurityDescriptor("D:P(A;;FA;;;SY)(A;;FA;;;BA)");
            SetSd(dir, Native.WRITE_OWNER, Native.OWNER_SECURITY_INFORMATION, owner);
            SetSd(dir, Native.WRITE_DAC, Native.DACL_SECURITY_INFORMATION | Native.PROTECTED_DACL_SECURITY_INFORMATION, dacl);
        }

        static void SetSd(string dir, uint access, uint info, RawSecurityDescriptor sd)
        {
            using (SafeFileHandle h = Native.CreateFile(dir, access | Native.FILE_READ_ATTRIBUTES, Native.FILE_SHARE_ALL, IntPtr.Zero,
                       Native.OPEN_EXISTING, Native.FILE_FLAG_BACKUP_SEMANTICS | Native.FILE_FLAG_OPEN_REPARSE_POINT, IntPtr.Zero))
            {
                if (h.IsInvalid) throw new Win32Exception();
                Native.BY_HANDLE_FILE_INFORMATION fi;
                if (!Native.GetFileInformationByHandle(h, out fi) || (fi.dwFileAttributes & 0x10) == 0 || (fi.dwFileAttributes & 0x400) != 0)
                    throw new InvalidOperationException("not a plain directory");
                var bytes = new byte[sd.BinaryLength];
                sd.GetBinaryForm(bytes, 0);
                if (!Native.SetKernelObjectSecurity(h, info, bytes)) throw new Win32Exception();
            }
        }

        static void EnablePrivilege(string name)
        {
            IntPtr tok;
            if (!Native.OpenProcessToken(Native.GetCurrentProcess(), Native.TOKEN_ADJUST_PRIVILEGES | Native.TOKEN_QUERY, out tok)) return;
            try
            {
                var tp = new Native.TOKEN_PRIVILEGES();
                tp.PrivilegeCount = 1;
                tp.Attributes = Native.SE_PRIVILEGE_ENABLED;
                if (Native.LookupPrivilegeValue(null, name, out tp.Luid))
                    Native.AdjustTokenPrivileges(tok, false, ref tp, Marshal.SizeOf(typeof(Native.TOKEN_PRIVILEGES)), IntPtr.Zero, IntPtr.Zero);
            }
            finally { Native.CloseHandle(tok); }
        }

        public static string FormatSize(long b)
        {
            if (b >= 1L << 30) return (b / (double)(1L << 30)).ToString("0.0") + " GB";
            if (b >= 1L << 20) return (b / (double)(1L << 20)).ToString("0.0") + " MB";
            if (b >= 1L << 10) return (b / 1024.0).ToString("0") + " KB";
            return b + " B";
        }

        /// <summary>Developer hook (non-elevated, user-mode rules): delete a scratch tree and report.</summary>
        public static string SelfTestDelete(string path)
        {
            var errors = new List<string>();
            int deleted = 0;
            DeleteTree(path, false, errors, ref deleted);
            return "deleted=" + deleted + " errors=" + errors.Count + (errors.Count > 0 ? " first=" + errors[0] : "");
        }
    }
}
