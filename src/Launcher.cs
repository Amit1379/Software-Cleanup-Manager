using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace InstalledSoftwareManager
{
    internal sealed class LaunchResult
    {
        public int ExitCode = -1;
        public bool TimedOut;
        public bool TrackedTree;   // whole process tree tracked via a Job Object
        public string Error;
    }

    internal static class Launcher
    {
        /// <summary>
        /// Starts the plan suspended, puts it in a Job Object, resumes, and waits for the main process
        /// AND every child it spawned (NSIS/Inno re-launch themselves from %TEMP%).
        /// userToken == IntPtr.Zero runs with this (elevated) process' token; otherwise as that user.
        /// </summary>
        public static LaunchResult Run(LaunchPlan plan, IntPtr userToken, TimeSpan timeout, Action onCreated)
        {
            var res = new LaunchResult();
            var si = new Native.STARTUPINFO();
            si.cb = Marshal.SizeOf(typeof(Native.STARTUPINFO));
            si.lpDesktop = @"winsta0\default";
            var pi = new Native.PROCESS_INFORMATION();
            IntPtr env = IntPtr.Zero, job = IntPtr.Zero;
            var cmd = new StringBuilder(plan.CommandLine, plan.CommandLine.Length + 1);

            try
            {
                bool ok;
                if (userToken != IntPtr.Zero)
                {
                    if (!Native.CreateEnvironmentBlock(out env, userToken, false)) throw new Win32Exception();
                    ok = Native.CreateProcessWithTokenW(userToken, Native.LOGON_WITH_PROFILE, plan.Exe, cmd,
                        Native.CREATE_SUSPENDED | Native.CREATE_UNICODE_ENVIRONMENT | (plan.NoWindow ? 0x08000000u : 0u), env, plan.WorkDir, ref si, out pi);
                }
                else
                {
                    // lpApplicationName is the full path: no search-path / unquoted-path resolution by Windows.
                    ok = Native.CreateProcess(plan.Exe, cmd, IntPtr.Zero, IntPtr.Zero, false,
                        Native.CREATE_SUSPENDED | (plan.NoWindow ? 0x08000000u : 0u), IntPtr.Zero, plan.WorkDir, ref si, out pi);
                }
                if (!ok) throw new Win32Exception();

                job = Native.CreateJobObject(IntPtr.Zero, null);
                res.TrackedTree = job != IntPtr.Zero && Native.AssignProcessToJobObject(job, pi.hProcess);
                if (!res.TrackedTree) Log.Warn("Job object assignment failed (" + Marshal.GetLastWin32Error() + "); only the main process is tracked.");
                // Image is mapped now; let the caller drop its anti-swap lock so the uninstaller can delete itself.
                if (onCreated != null) onCreated();
                Native.ResumeThread(pi.hThread);

                DateTime deadline = DateTime.UtcNow + timeout;
                while (Native.WaitForSingleObject(pi.hProcess, 500) != Native.WAIT_OBJECT_0)
                {
                    if (DateTime.UtcNow > deadline) { res.TimedOut = true; return res; }
                }
                uint code;
                Native.GetExitCodeProcess(pi.hProcess, out code);
                res.ExitCode = unchecked((int)code);

                if (res.TrackedTree)
                {
                    while (true)
                    {
                        Native.JOBOBJECT_BASIC_ACCOUNTING_INFORMATION info;
                        if (!Native.QueryInformationJobObject(job, Native.JobObjectBasicAccountingInformation, out info,
                                Marshal.SizeOf(typeof(Native.JOBOBJECT_BASIC_ACCOUNTING_INFORMATION)), IntPtr.Zero))
                            break;
                        if (info.ActiveProcesses == 0) break;
                        if (DateTime.UtcNow > deadline) { res.TimedOut = true; break; }
                        Thread.Sleep(500);
                    }
                }
            }
            catch (Exception ex)
            {
                res.Error = ex.Message;
            }
            finally
            {
                if (pi.hThread != IntPtr.Zero) Native.CloseHandle(pi.hThread);
                if (pi.hProcess != IntPtr.Zero) Native.CloseHandle(pi.hProcess);
                if (job != IntPtr.Zero) Native.CloseHandle(job);   // no KILL_ON_JOB_CLOSE: never kill an uninstaller mid-way
                if (env != IntPtr.Zero) Native.DestroyEnvironmentBlock(env);
            }
            return res;
        }

        /// <summary>Waits while another Windows Installer transaction holds the global _MSIExecute mutex.</summary>
        public static bool WaitForMsiIdle(TimeSpan max, Func<bool> cancelled)
        {
            DateTime deadline = DateTime.UtcNow + max;
            while (DateTime.UtcNow < deadline)
            {
                try
                {
                    Mutex m;
                    if (!Mutex.TryOpenExisting(@"Global\_MSIExecute", System.Security.AccessControl.MutexRights.Synchronize, out m)) return true;
                    m.Dispose();
                }
                catch (UnauthorizedAccessException) { /* exists but not openable: treat as busy */ }
                if (cancelled()) return false;
                Thread.Sleep(2000);
            }
            return false;
        }
    }
}

