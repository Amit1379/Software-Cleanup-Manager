using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text;

namespace SoftwareCleanupManager
{
    /// <summary>Sanitising for anything that came from the registry before it is shown, logged or exported.</summary>
    internal static class Sanitize
    {
        public static string Clean(string s, int max = 300)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            var sb = new StringBuilder(Math.Min(s.Length, max));
            foreach (char c in s)
            {
                if (sb.Length >= max) break;
                // Control characters (CR/LF forge log lines / dialog text) and bidi overrides (visual spoofing).
                if (char.IsControl(c) || (c >= '\u202A' && c <= '\u202E') || (c >= '\u2066' && c <= '\u2069') ||
                    c == '\u200E' || c == '\u200F' || c == '\u061C')
                    sb.Append(' ');
                else
                    sb.Append(c);
            }
            string r = sb.ToString().Trim();
            if (s.Length > max) r += "…";
            return r;
        }

        public static bool HasControlChars(string s)
        {
            if (s == null) return false;
            foreach (char c in s) if (char.IsControl(c)) return true;
            return false;
        }

        /// <summary>CSV cell with formula-injection neutralisation.</summary>
        public static string Csv(string s)
        {
            s = Clean(s, 2000);
            if (s.Length > 0 && "=+-@\t\r".IndexOf(s[0]) >= 0) s = "'" + s;
            return "\"" + s.Replace("\"", "\"\"") + "\"";
        }
    }

    internal static class Elevation
    {
        public static bool IsElevated()
        {
            using (var id = WindowsIdentity.GetCurrent())
                return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }

        public static string CurrentUserSid()
        {
            using (var id = WindowsIdentity.GetCurrent())
                return id.User.Value;
        }
    }

    /// <summary>
    /// Decides whether a file could have been planted / replaced by a non-administrator.
    /// Only SYSTEM, Administrators and TrustedInstaller are trusted principals.
    /// </summary>
    internal static class Acl
    {
        const string TrustedInstaller = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
        const int GenericAll = 0x10000000;
        const int GenericWrite = 0x40000000;

        static bool IsTrusted(SecurityIdentifier sid)
        {
            if (sid == null) return false;
            string v = sid.Value;
            // CREATOR OWNER / CREATOR GROUP are inheritance placeholders that never appear in a token.
            return v == "S-1-5-18" || v == "S-1-5-32-544" || v == TrustedInstaller || v == "S-1-3-0" || v == "S-1-3-1";
        }

        static bool UntrustedHas(FileSystemSecurity sec, FileSystemRights mask)
        {
            foreach (FileSystemAccessRule r in sec.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                if (r.AccessControlType != AccessControlType.Allow) continue;
                if ((r.PropagationFlags & PropagationFlags.InheritOnly) != 0) continue;
                int rights = (int)r.FileSystemRights;
                bool hit = (rights & (int)mask) != 0 || (rights & GenericAll) != 0 || (rights & GenericWrite) != 0;
                if (!hit) continue;
                if (IsTrusted(r.IdentityReference as SecurityIdentifier)) continue;
                return true;
            }
            return false;
        }

        static bool OwnerUntrusted(FileSystemSecurity sec)
        {
            return !IsTrusted(sec.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier);
        }

        const FileSystemRights Takeover = FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;

        /// <summary>Returns null if fine. Otherwise fills block (hard stop) and/or warn.</summary>
        public static void CheckExecutable(string path, out string block, out string warn)
        {
            block = null;
            warn = null;
            try
            {
                var fileSec = File.GetAccessControl(path);
                string dir = Path.GetDirectoryName(path);
                var dirSec = Directory.GetAccessControl(dir);

                if (OwnerUntrusted(fileSec))
                { block = "The uninstaller file is owned by a non-administrator account."; return; }
                if (UntrustedHas(fileSec, FileSystemRights.WriteData | FileSystemRights.AppendData | Takeover))
                { block = "Non-administrators can modify the uninstaller file."; return; }

                bool dirCreate = UntrustedHas(dirSec, FileSystemRights.CreateFiles);
                bool fileDeletable = UntrustedHas(fileSec, FileSystemRights.Delete) ||
                                     UntrustedHas(dirSec, FileSystemRights.DeleteSubdirectoriesAndFiles);
                if (dirCreate && fileDeletable)
                { block = "Non-administrators can replace the uninstaller file (folder is writable)."; return; }

                // Walk the folder chain: a non-admin who can rename/re-ACL any ancestor can swap the whole tree.
                string d = dir;
                while (!string.IsNullOrEmpty(d))
                {
                    var sec = Directory.GetAccessControl(d);
                    string parent = Path.GetDirectoryName(d);
                    bool parentDeleteChild = parent != null &&
                        UntrustedHas(Directory.GetAccessControl(parent), FileSystemRights.DeleteSubdirectoriesAndFiles);
                    if (OwnerUntrusted(sec) || UntrustedHas(sec, Takeover | FileSystemRights.Delete) || parentDeleteChild)
                    {
                        block = "Non-administrators can rename or take over the folder \"" + d + "\".";
                        return;
                    }
                    d = parent;
                }

                if (dirCreate)
                    warn = "Non-administrators can create files next to the uninstaller (DLL planting risk).";
            }
            catch (Exception ex)
            {
                block = "Could not read file permissions: " + ex.Message;
            }
        }

        /// <summary>Folder is admin-owned, not a reparse point and not writable by non-admins.</summary>
        public static bool IsFolderSecure(string path)
        {
            try
            {
                var attr = File.GetAttributes(path);
                if ((attr & FileAttributes.ReparsePoint) != 0) return false;
                var sec = Directory.GetAccessControl(path);
                if (OwnerUntrusted(sec)) return false;
                return !UntrustedHas(sec, FileSystemRights.CreateFiles | FileSystemRights.AppendData |
                                          FileSystemRights.WriteData | FileSystemRights.Delete |
                                          FileSystemRights.DeleteSubdirectoriesAndFiles | Takeover);
            }
            catch
            {
                return false;
            }
        }

        public static DirectorySecurity SecureFolderAcl()
        {
            var ds = new DirectorySecurity();
            ds.SetAccessRuleProtection(true, false);
            var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
            ds.SetOwner(admins);
            var inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            ds.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            ds.AddAccessRule(new FileSystemAccessRule(admins, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            ds.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.ReadAndExecute, inherit, PropagationFlags.None, AccessControlType.Allow));
            return ds;
        }
    }

    internal enum SignatureState { Signed, Unsigned, NotTrusted, Rejected }

    internal static class Signature
    {
        public static SignatureState Verify(string path, IntPtr hFile, out string detail)
        {
            var fi = new Native.WINTRUST_FILE_INFO();
            fi.cbStruct = (uint)Marshal.SizeOf(typeof(Native.WINTRUST_FILE_INFO));
            fi.pcwszFilePath = path;
            fi.hFile = hFile;
            IntPtr pFile = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(Native.WINTRUST_FILE_INFO)));
            int hr;
            try
            {
                Marshal.StructureToPtr(fi, pFile, false);
                var wd = new Native.WINTRUST_DATA();
                wd.cbStruct = (uint)Marshal.SizeOf(typeof(Native.WINTRUST_DATA));
                wd.dwUIChoice = 2;          // WTD_UI_NONE
                wd.fdwRevocationChecks = 0; // WTD_REVOKE_NONE (offline-safe; see README)
                wd.dwUnionChoice = 1;       // WTD_CHOICE_FILE
                wd.pFile = pFile;
                wd.dwStateAction = 1;       // WTD_STATEACTION_VERIFY
                wd.dwProvFlags = 0x1000;    // WTD_CACHE_ONLY_URL_RETRIEVAL
                Guid action = Native.WINTRUST_ACTION_GENERIC_VERIFY_V2;
                hr = Native.WinVerifyTrust(IntPtr.Zero, ref action, ref wd);
                wd.dwStateAction = 2;       // WTD_STATEACTION_CLOSE
                Native.WinVerifyTrust(IntPtr.Zero, ref action, ref wd);
            }
            finally
            {
                Marshal.DestroyStructure(pFile, typeof(Native.WINTRUST_FILE_INFO));
                Marshal.FreeHGlobal(pFile);
            }

            uint code = unchecked((uint)hr);
            switch (code)
            {
                case 0:
                    detail = "Signed: " + SignerName(path);
                    return SignatureState.Signed;
                case 0x800B0100: // TRUST_E_NOSIGNATURE
                case 0x800B0003: // TRUST_E_SUBJECT_FORM_UNKNOWN
                case 0x800B0001: // TRUST_E_PROVIDER_UNKNOWN
                    detail = "Unsigned";
                    return SignatureState.Unsigned;
                case 0x80096010: // TRUST_E_BAD_DIGEST  -> modified after signing
                    detail = "Signature does not match file contents (tampered)";
                    return SignatureState.Rejected;
                case 0x800B0111: // TRUST_E_EXPLICIT_DISTRUST
                    detail = "Signer is explicitly distrusted";
                    return SignatureState.Rejected;
                case 0x800B010C: // CERT_E_REVOKED
                    detail = "Signing certificate revoked";
                    return SignatureState.Rejected;
                default:
                    detail = "Signature not trusted (0x" + code.ToString("X8") + ") " + SignerName(path);
                    return SignatureState.NotTrusted;
            }
        }

        static string SignerName(string path)
        {
            try
            {
                var c = new X509Certificate2(X509Certificate.CreateFromSignedFile(path));
                return Sanitize.Clean(c.GetNameInfo(X509NameType.SimpleName, false), 120);
            }
            catch
            {
                return string.Empty;
            }
        }
    }

    /// <summary>Token of the interactive (non-elevated) shell user, used to run per-user uninstallers de-elevated.</summary>
    internal sealed class ShellUser : IDisposable
    {
        public IntPtr Token = IntPtr.Zero;
        public string Sid;
        public bool Elevated;
        public string Error;

        public static ShellUser Acquire()
        {
            var su = new ShellUser();
            IntPtr hProc = IntPtr.Zero, hTok = IntPtr.Zero;
            try
            {
                IntPtr shell = Native.GetShellWindow();
                if (shell == IntPtr.Zero) { su.Error = "No desktop shell (explorer) is running."; return su; }
                uint pid;
                Native.GetWindowThreadProcessId(shell, out pid);
                hProc = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
                if (hProc == IntPtr.Zero) throw new Win32Exception();
                if (!Native.OpenProcessToken(hProc, Native.TOKEN_DUPLICATE | Native.TOKEN_QUERY, out hTok))
                    throw new Win32Exception();
                IntPtr primary;
                uint access = Native.TOKEN_QUERY | Native.TOKEN_DUPLICATE | Native.TOKEN_ASSIGN_PRIMARY |
                              Native.TOKEN_ADJUST_DEFAULT | Native.TOKEN_ADJUST_SESSIONID;
                if (!Native.DuplicateTokenEx(hTok, access, IntPtr.Zero, Native.SecurityImpersonation, Native.TokenPrimary, out primary))
                    throw new Win32Exception();
                su.Token = primary;
                using (var wi = new WindowsIdentity(primary)) su.Sid = wi.User.Value;
                int elev, len;
                if (Native.GetTokenInformation(primary, Native.TokenElevation, out elev, 4, out len))
                    su.Elevated = elev != 0;
            }
            catch (Exception ex)
            {
                su.Error = "Cannot obtain your standard-user session: " + ex.Message;
            }
            finally
            {
                if (hTok != IntPtr.Zero) Native.CloseHandle(hTok);
                if (hProc != IntPtr.Zero) Native.CloseHandle(hProc);
            }
            return su;
        }

        public string Expand(string s)
        {
            if (string.IsNullOrEmpty(s) || s.IndexOf('%') < 0) return s ?? string.Empty;
            var sb = new StringBuilder(32768);
            if (Token != IntPtr.Zero && Native.ExpandEnvironmentStringsForUser(Token, s, sb, sb.Capacity))
                return sb.ToString();
            return s; // leave unexpanded rather than expanding with the admin's environment
        }

        public void Dispose()
        {
            if (Token != IntPtr.Zero) { Native.CloseHandle(Token); Token = IntPtr.Zero; }
        }
    }

    /// <summary>
    /// App name and data-folder names. The app was called "Installed Software Manager" up to v5.1:
    /// a machine that already has the old data folder keeps using it, so logs, registry backups and
    /// quarantined items stay where Restore expects them. Nothing is moved.
    /// </summary>
    internal static class AppInfo
    {
        public const string Name = "Software Cleanup Manager";
        public const string DataName = "SoftwareCleanupManager";
        public const string LegacyDataName = "InstalledSoftwareManager";
        public const string BrokerMutex = @"Global\SoftwareCleanupManager.Broker";

        /// <summary>parent\SoftwareCleanupManager, or parent\InstalledSoftwareManager when only that one exists.</summary>
        public static string DataFolder(string parent)
        {
            string current = Path.Combine(parent, DataName);
            string legacy = Path.Combine(parent, LegacyDataName);
            return !Directory.Exists(current) && Directory.Exists(legacy) ? legacy : current;
        }

        /// <summary>X:\SoftwareCleanupManager.Quarantine, or the old name when only that one exists.</summary>
        public static string DriveQuarantine(string driveRoot)
        {
            string current = Path.Combine(driveRoot, DataName + ".Quarantine");
            string legacy = Path.Combine(driveRoot, LegacyDataName + ".Quarantine");
            return !Directory.Exists(current) && Directory.Exists(legacy) ? legacy : current;
        }
    }

    internal static class Log
    {
        static readonly object Gate = new object();
        static string _file;
        public static string Folder { get; private set; }
        public static string FilePath { get { return _file; } }

        public static string MachineFolder
        {
            get { return AppInfo.DataFolder(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)); }
        }

        /// <summary>Per-user log for the unelevated GUI.</summary>
        public static void InitUser()
        {
            try
            {
                Folder = AppInfo.DataFolder(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
                Directory.CreateDirectory(Folder);
                _file = Path.Combine(Folder, "gui.log");
            }
            catch { _file = null; }
        }

        /// <summary>Elevated broker log in a folder whose ACL is verified (or rebuilt) before use.</summary>
        public static string InitSecure()
        {
            string note = null;
            string folder = MachineFolder;
            try
            {
                if (Directory.Exists(folder) && !Acl.IsFolderSecure(folder))
                {
                    string aside = folder + ".untrusted-" + DateTime.Now.ToString("yyyyMMddHHmmss");
                    Directory.Move(folder, aside);
                    note = "Existing log folder had unsafe ownership/permissions and was moved to " + aside;
                }
                if (!Directory.Exists(folder))
                    Directory.CreateDirectory(folder, Acl.SecureFolderAcl());
                if (!Acl.IsFolderSecure(folder))
                    throw new InvalidOperationException("log folder is still not secure");

                Folder = folder;
                string name = "uninstall_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + "_" + Guid.NewGuid().ToString("N").Substring(0, 6) + ".log";
                _file = Path.Combine(folder, name);
                // CreateNew: never follow a pre-planted file/hardlink.
                using (new FileStream(_file, FileMode.CreateNew, FileAccess.Write, FileShare.Read)) { }
            }
            catch (Exception ex)
            {
                _file = null;
                note = "File logging disabled: " + ex.Message;
            }
            if (note != null) Write("WARN", note);
            return note;
        }

        public static void Write(string level, string message)
        {
            string line = string.Format("{0:yyyy-MM-dd HH:mm:ss.fff} [{1}] [{2}\\{3}] {4}",
                DateTime.Now, level, Environment.MachineName, Environment.UserName, Sanitize.Clean(message, 4000));
            lock (Gate)
            {
                if (_file == null) return;
                try { File.AppendAllText(_file, line + Environment.NewLine, Encoding.UTF8); }
                catch { }
            }
        }

        public static void Info(string m) { Write("INFO", m); }
        public static void Warn(string m) { Write("WARN", m); }
        public static void Error(string m) { Write("ERROR", m); }
    }
}
