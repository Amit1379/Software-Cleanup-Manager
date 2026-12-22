using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace SoftwareCleanupManager
{
    /// <summary>
    /// Safe file-system primitives shared by the leftover remover and the quarantine:
    /// protected-location rules, shared-folder detection, and handle-based (junction-proof) moves.
    /// </summary>
    internal static class Cleanup
    {
        // ------------------------------------------------------------------ protected locations

        static List<string> _exact, _under;

        internal static string Norm(string p)
        {
            if (string.IsNullOrWhiteSpace(p)) return null;
            try
            {
                p = Path.GetFullPath(p.Trim().Trim('"').Trim());
                return p.Length > 3 ? p.TrimEnd('\\') : p;
            }
            catch { return null; }
        }

        internal static bool Eq(string a, string b) { return string.Equals(a, b, StringComparison.OrdinalIgnoreCase); }
        internal static bool Under(string child, string parent) { return child != null && parent != null && child.StartsWith(parent.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase); }
        internal static bool AtOrUnder(string child, string parent) { return Eq(child, parent) || Under(child, parent); }

        static void BuildProtected()
        {
            if (_exact != null) return;
            var exact = new List<string>();
            var under = new List<string>();
            foreach (Environment.SpecialFolder sf in Enum.GetValues(typeof(Environment.SpecialFolder)))
            {
                try { string p = Norm(Environment.GetFolderPath(sf)); if (p != null) exact.Add(p); } catch { }
            }
            string[] profileSubs = { "", "AppData", @"AppData\Local", @"AppData\Roaming", @"AppData\LocalLow", @"AppData\Local\Programs",
                @"AppData\Local\Temp", @"AppData\Local\Microsoft", @"AppData\Roaming\Microsoft", @"AppData\Local\Packages",
                "Desktop", "Documents", "Downloads", "Pictures", "Music", "Videos", "OneDrive", "Favorites", "Links", "Saved Games" };
            try
            {
                using (var hk = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Default))
                using (var pl = hk.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList"))
                {
                    if (pl != null)
                    {
                        foreach (string v in new[] { "ProfilesDirectory", "Public", "Default", "ProgramData" })
                        {
                            string p = Norm(Environment.ExpandEnvironmentVariables(Convert.ToString(pl.GetValue(v) ?? "")));
                            if (p != null) exact.Add(p);
                        }
                        foreach (string sid in pl.GetSubKeyNames())
                        {
                            using (var k = pl.OpenSubKey(sid))
                            {
                                string root = k == null ? null : Norm(Environment.ExpandEnvironmentVariables(Convert.ToString(k.GetValue("ProfileImagePath") ?? "")));
                                if (root == null) continue;
                                foreach (string s in profileSubs) exact.Add(s.Length == 0 ? root : Path.Combine(root, s));
                            }
                        }
                    }
                }
            }
            catch { }

            string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            string pd = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            string pf = Environment.GetEnvironmentVariable("ProgramW6432") ?? Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            under.Add(win);
            under.Add(Path.Combine(pd, "Microsoft"));
            under.Add(Path.Combine(pd, "Package Cache"));   // Burn bundle caches: removing them breaks repair/uninstall of others
            under.Add(Path.Combine(pf, "WindowsApps"));
            under.Add(Path.Combine(pf, "Common Files"));
            under.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Common Files"));
            under.Add(Path.Combine(pd, AppInfo.DataName));
            under.Add(Path.Combine(pd, AppInfo.LegacyDataName));
            under.Add(Path.GetDirectoryName(System.Windows.Forms.Application.ExecutablePath));

            _exact = exact.ConvertAll(delegate (string s) { return Norm(s); }).FindAll(delegate (string s) { return s != null; });
            _under = under.ConvertAll(delegate (string s) { return Norm(s); }).FindAll(delegate (string s) { return s != null; });
        }

        internal static string ProtectedReason(string path)
        {
            BuildProtected();
            if (path.Length <= 3) return "is a drive root";
            foreach (var x in _exact)
            {
                if (Eq(path, x)) return "is a system or shared folder";
                if (Under(x, path)) return "contains the protected folder " + x;
            }
            foreach (var u in _under)
                if (Eq(path, u) || Under(path, u) || Under(u, path)) return "is inside or contains the protected location " + u;
            return null;
        }

        /// <summary>
        /// Lexical validation of a folder that might belong to app <paramref name="e"/>. Returns the normalised
        /// path, or null with a reason. <paramref name="mustExist"/>=false is used for footprint anchors.
        /// </summary>
        internal static string CheckFolder(AppEntry e, string path, List<AppEntry> inventory, bool mustExist, out string why)
        {
            why = null;
            path = (path ?? "").Trim().Trim('"').Trim();
            if (path.Length < 4 || !char.IsLetter(path[0]) || path[1] != ':' || path[2] != '\\')
            { why = "not an absolute local path"; return null; }
            if (path.IndexOf('%') >= 0 || Sanitize.HasControlChars(path)) { why = "unresolved variables or control characters"; return null; }
            string n = Norm(path);
            if (n == null) { why = "invalid path"; return null; }
            try { if (new DriveInfo(n.Substring(0, 3)).DriveType != DriveType.Fixed) { why = "not on a fixed local drive"; return null; } }
            catch { why = "drive is not available"; return null; }
            if (mustExist && !Directory.Exists(n)) { why = "folder already gone"; return null; }
            string pr = ProtectedReason(n);
            if (pr != null) { why = "refused - " + n + " " + pr; return null; }

            foreach (var o in inventory)
            {
                if (o.Ref == e.Ref) continue;
                string ol = Norm(Environment.ExpandEnvironmentVariables(o.RawInstallLocation ?? ""));
                if (ol != null && ol.Length > 3 && (Eq(ol, n) || Under(ol, n) || Under(n, ol)))
                { why = "refused - shared with \"" + o.Name + "\""; return null; }
                string err;
                var op = Planner.BuildPlan(o, false, Environment.ExpandEnvironmentVariables, out err);
                if (op != null && !op.IsMsi && Under(op.Exe, n))
                { why = "refused - contains the uninstaller of \"" + o.Name + "\""; return null; }
            }
            return n;
        }

        internal static T AsUser<T>(ShellUser shell, bool impersonate, Func<T> f)
        {
            if (!impersonate) return f();
            using (var id = new WindowsIdentity(shell.Token))
            using (id.Impersonate())
                return f();
        }

        // ------------------------------------------------------------------ quarantine primitives

        internal static string SafeName(string s, int max)
        {
            string r = new string(Array.ConvertAll((s ?? "item").ToCharArray(),
                delegate (char c) { return char.IsLetterOrDigit(c) || c == '-' || c == '.' ? c : '_'; }));
            return r.Length > max ? r.Substring(0, max) : r;
        }

        /// <summary>New unique item name inside a quarantine root.</summary>
        internal static string NewItemName(string app, string what, string ext)
        {
            return DateTime.Now.ToString("yyyyMMdd_HHmmss") + "_" + SafeName(app, 40) + "_" + SafeName(what, 40) + "_" +
                   Guid.NewGuid().ToString("N").Substring(0, 6) + (ext ?? "");
        }

        /// <summary>
        /// Moves a folder or file into the quarantine by handle (no traversal, no junction redirection) and records
        /// it in the index. Must be called with the right identity (impersonated for per-user items).
        /// Returns null on success (dest set), otherwise the reason it was kept.
        /// </summary>
        internal static string QuarantineMove(string path, bool isFile, bool asUser, ShellUser shell,
                                              string app, string scope, string kind, out string dest)
        {
            dest = null;
            using (SafeFileHandle h = Native.CreateFile(path, Native.DELETE | Native.FILE_READ_ATTRIBUTES | Native.SYNCHRONIZE,
                       Native.FILE_SHARE_ALL, IntPtr.Zero, Native.OPEN_EXISTING,
                       Native.FILE_FLAG_BACKUP_SEMANTICS | Native.FILE_FLAG_OPEN_REPARSE_POINT, IntPtr.Zero))
            {
                if (h.IsInvalid) return "cannot open (" + new System.ComponentModel.Win32Exception().Message + ")";
                Native.BY_HANDLE_FILE_INFORMATION info;
                if (!Native.GetFileInformationByHandle(h, out info)) return "cannot read attributes";
                bool dir = (info.dwFileAttributes & 0x10) != 0;
                if (dir == isFile) return isFile ? "is a folder, expected a file" : "not a directory";
                if ((info.dwFileAttributes & 0x400) != 0) return "it is a link/junction";

                var sb = new StringBuilder(1024);
                uint len = Native.GetFinalPathNameByHandle(h, sb, (uint)sb.Capacity, 0);
                if (len == 0 || len >= sb.Capacity) return "cannot resolve final path";
                string final = sb.ToString();
                if (final.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return "network path";
                if (final.StartsWith(@"\\?\")) final = final.Substring(4);
                final = final.TrimEnd('\\');
                if (!Eq(final, Norm(path))) return "path resolves to " + final + " (link in the path)";
                if (!isFile)
                {
                    string pr = ProtectedReason(final);
                    if (pr != null) return pr;
                }

                string qroot;
                string err = QuarantineRoot(final.Substring(0, 3), asUser, shell, out qroot);
                if (err != null) return err;
                dest = Path.Combine(qroot, NewItemName(app, Path.GetFileName(final), null));
                if (!RenameByHandle(h, IntPtr.Zero, @"\??\" + dest))
                {
                    dest = null;
                    return "could not move (" + new System.ComponentModel.Win32Exception().Message + " - in use?)";
                }
                try { QuarantineIndex.Append(qroot, Path.GetFileName(dest), final, scope, app, new List<string>(), kind); }
                catch (Exception ex) { Log.Warn("Quarantine index write failed: " + ex.Message); }
                return null;
            }
        }

        /// <summary>Quarantine root for a drive ("C:\") - per-user roots are used with the user's own rights.</summary>
        internal static string QuarantineRoot(string drive, bool asUser, ShellUser shell, out string root)
        {
            root = null;
            try
            {
                if (asUser)
                {
                    string local = shell.Expand("%LOCALAPPDATA%");
                    if (local.IndexOf('%') >= 0) return "cannot find your local app-data folder";
                    root = Path.Combine(AppInfo.DataFolder(local), "Quarantine");
                    if (drive != null && !Eq(root.Substring(0, 3), drive)) { root = null; return "on a different drive than your quarantine"; }
                    Directory.CreateDirectory(root);
                    return null;
                }
                if (Log.Folder != null && (drive == null || Eq(Log.Folder.Substring(0, 3), drive)))
                {
                    root = Path.Combine(Log.Folder, "Quarantine");
                    Directory.CreateDirectory(root);   // inherits the secured log folder ACL
                }
                else
                {
                    if (drive == null) return "no secure quarantine folder";
                    root = AppInfo.DriveQuarantine(drive);
                    if (!Directory.Exists(root)) Directory.CreateDirectory(root, Acl.SecureFolderAcl());
                }
                if (!Acl.IsFolderSecure(root)) { root = null; return "quarantine folder is not admin-only"; }
                return null;
            }
            catch (Exception ex)
            {
                root = null;
                return "cannot prepare quarantine: " + ex.Message;
            }
        }

        /// <param name="root">directory handle the new name is relative to, or IntPtr.Zero with an NT path ("\??\C:\...")</param>
        internal static bool RenameByHandle(SafeFileHandle h, IntPtr root, string newName)
        {
            byte[] name = Encoding.Unicode.GetBytes(newName);
            int ptr = IntPtr.Size;
            int offLen = ptr == 8 ? 16 : 8;
            int offName = offLen + 4;
            int size = offName + name.Length + 2;
            IntPtr buf = Marshal.AllocHGlobal(size);
            try
            {
                for (int i = 0; i < size; i++) Marshal.WriteByte(buf, i, 0);   // ReplaceIfExists = FALSE
                Marshal.WriteIntPtr(buf, ptr == 8 ? 8 : 4, root);
                Marshal.WriteInt32(buf, offLen, name.Length);
                Marshal.Copy(name, 0, IntPtr.Add(buf, offName), name.Length);
                Native.IO_STATUS_BLOCK iosb;
                int st = Native.NtSetInformationFile(h, out iosb, buf, (uint)size, 10 /* FileRenameInformation */);
                if (st < 0) { Native.SetLastError(Native.RtlNtStatusToDosError(st)); return false; }
                return true;
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }

        /// <summary>Removes <paramref name="dir"/> only if it is empty, not a link, and strictly inside <paramref name="within"/>.</summary>
        internal static void RemoveIfEmpty(string dir, string within)
        {
            try
            {
                if (dir == null || !Under(dir, within) || !Directory.Exists(dir)) return;
                if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) return;
                using (var en = Directory.EnumerateFileSystemEntries(dir).GetEnumerator())
                    if (en.MoveNext()) return;
                Directory.Delete(dir, false);
                Log.Info("Removed empty folder " + dir);
            }
            catch { }
        }

        // ------------------------------------------------------------------ test hooks (non-elevated, own folders only)

        public static string SelfTestRename(string folder, string dest)
        {
            using (SafeFileHandle h = Native.CreateFile(folder, Native.DELETE | Native.FILE_READ_ATTRIBUTES | Native.SYNCHRONIZE,
                       Native.FILE_SHARE_ALL, IntPtr.Zero, Native.OPEN_EXISTING,
                       Native.FILE_FLAG_BACKUP_SEMANTICS | Native.FILE_FLAG_OPEN_REPARSE_POINT, IntPtr.Zero))
            {
                if (h.IsInvalid) return "open failed";
                var sb = new StringBuilder(1024);
                Native.GetFinalPathNameByHandle(h, sb, (uint)sb.Capacity, 0);
                return sb + " -> " + (RenameByHandle(h, IntPtr.Zero, @"\??\" + dest) ? "renamed" : "rename failed " + Marshal.GetLastWin32Error());
            }
        }

        public static string SelfTestProtected(string path)
        {
            string n = Norm(path);
            return n + " => " + (ProtectedReason(n) ?? "allowed");
        }
    }
}
