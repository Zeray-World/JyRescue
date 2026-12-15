// ============================================================================
// JyEngine.cs  --  极域识别 / 优先级压制 / 冻结(挂起) / 分级终止 / 窗口解绑
// 目标: .NET 2.0 + C# 3 语法 + Win7 SP1 32 位
// 设计原则: 每一步都有降级路径, 任何 API 失败都不抛到 UI 层
// ============================================================================
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace JyRescue
{
    internal class JyProcess
    {
        public int    Pid;
        public string Name = "";
        public string Path = "";

        public string Label
        {
            get { return Name + " (" + Pid + ")"; }
        }
    }

    internal static class JyEngine
    {
        // ---- 已知极域学生端/服务端进程名(小写) ----
        private static readonly string[] KnownNames = new string[]
        {
            "studentmain.exe", "studentmain64.exe", "student.exe", "studentclient.exe",
            "studentwnd.exe", "studentrun.exe", "studenthelper.exe", "studenthlp.exe",
            "teachsvc.exe", "mcast.exe", "odfc.exe", "odfcw.exe",
            "topdomainstudent.exe", "tdstudent.exe", "classmaster.exe",
            "mystudent.exe", "jyclient.exe", "vdstudent.exe"
        };

        // ---- 已知极域服务名 ----
        public static readonly string[] KnownServices = new string[]
        {
            "StudentService", "ClassMaster", "McastSrv",
            "TopDomainService", "MythwareService", "StudentMonitor"
        };

        // ---- 路径/厂商关键词 ----
        private static readonly string[] PathKeywords = new string[]
        {
            "topdomain", "mythware", "\u6781\u57df", "classmaster", "mcast"
        };

        private static readonly string[] CompanyKeywords = new string[]
        {
            "mythware", "topdomain", "\u6781\u57df", "\u5357\u4eac\u6781\u57df"
        };

        // 当前自身 PID, 永不误杀
        public static int SelfPid = Process.GetCurrentProcess().Id;

        // ====================================================================
        // 1. 进程发现
        // ====================================================================
        /// <summary>上一次 FindAll 是否失败。供 UI 区分"没有极域"和"扫描不出来"。</summary>
        public static bool LastScanFailed = false;
        public static string LastScanError = "";

        public static List<JyProcess> FindAll()
        {
            LastScanFailed = false;
            LastScanError = "";

            List<JyProcess> result = new List<JyProcess>();
            IntPtr snap = Native.CreateToolhelp32Snapshot(Native.TH32CS_SNAPPROCESS, 0);
            if (snap == Native.INVALID_HANDLE_VALUE)
            {
                // 原来这里直接 return 空列表, UI 会显示"未发现极域进程",
                // 让人误以为机器上没装极域 —— 实际是快照失败。
                LastScanFailed = true;
                LastScanError = "CreateToolhelp32Snapshot 失败 err="
                              + Marshal.GetLastWin32Error();
                return result;
            }

            try
            {
                Native.PROCESSENTRY32 pe = new Native.PROCESSENTRY32();
                pe.dwSize = (uint)Marshal.SizeOf(typeof(Native.PROCESSENTRY32));
                bool ok = Native.Process32First(snap, ref pe);
                if (!ok)
                {
                    int err = Marshal.GetLastWin32Error();
                    // ERROR_NO_MORE_FILES(18) 表示确实没有进程, 属正常
                    if (err != 18)
                    {
                        LastScanFailed = true;
                        LastScanError = "Process32First 失败 err=" + err
                                      + " (结构体尺寸=" + pe.dwSize + ")";
                        return result;
                    }
                }
                while (ok)
                {
                    int pid = (int)pe.th32ProcessID;
                    if (pid > 4 && pid != SelfPid)
                    {
                        string name = pe.szExeFile == null ? "" : pe.szExeFile;
                        if (LooksLikeJy(pid, name))
                        {
                            JyProcess p = new JyProcess();
                            p.Pid  = pid;
                            p.Name = name;
                            p.Path = GetProcessPath(pid);
                            result.Add(p);
                        }
                    }
                    ok = Native.Process32Next(snap, ref pe);
                }
            }
            catch (Exception ex)
            {
                LastScanFailed = true;
                LastScanError = "枚举进程异常: " + ex.Message;
            }
            finally { Native.CloseHandle(snap); }

            return result;
        }

        /// <summary>三层判定: 进程名 -> 路径关键词 -> 版本信息厂商</summary>
        private static bool LooksLikeJy(int pid, string name)
        {
            string lower = (name ?? "").ToLowerInvariant();
            bool nameHit = false;
            for (int i = 0; i < KnownNames.Length; i++)
            {
                if (lower == KnownNames[i]) { nameHit = true; break; }
            }
            if (nameHit) return true;

            // 名字带可疑片段时才继续做更贵的检查, 避免遍历全部进程的版本信息
            bool suspicious = lower.IndexOf("student") >= 0
                           || lower.IndexOf("teach") >= 0
                           || lower.IndexOf("class") >= 0
                           || lower.IndexOf("mcast") >= 0
                           || lower.IndexOf("odfc") >= 0
                           || lower.IndexOf("topdomain") >= 0
                           || lower.IndexOf("td") == 0;
            if (!suspicious) return false;

            string path = GetProcessPath(pid);
            if (path.Length > 0)
            {
                string lp = path.ToLowerInvariant();
                for (int i = 0; i < PathKeywords.Length; i++)
                {
                    if (lp.IndexOf(PathKeywords[i]) >= 0) return true;
                }
            }

            try
            {
                if (path.Length > 0)
                {
                    FileVersionInfo vi = FileVersionInfo.GetVersionInfo(path);
                    string probe = ((vi.CompanyName ?? "") + " " + (vi.ProductName ?? "") + " "
                                  + (vi.FileDescription ?? "")).ToLowerInvariant();
                    for (int i = 0; i < CompanyKeywords.Length; i++)
                    {
                        if (probe.IndexOf(CompanyKeywords[i]) >= 0) return true;
                    }
                }
            }
            catch { }

            return false;
        }

        public static string GetProcessPath(int pid)
        {
            IntPtr h = Native.OpenProcess(Native.PROCESS_QUERY_INFORMATION | Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h == IntPtr.Zero)
            {
                h = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            }
            if (h == IntPtr.Zero) return "";

            try
            {
                StringBuilder sb = new StringBuilder(1024);
                int size = sb.Capacity;
                if (Native.QueryFullProcessImageName(h, 0, sb, ref size)) return sb.ToString();
            }
            catch { }
            finally { Native.CloseHandle(h); }
            return "";
        }

        // ====================================================================
        // 2. 优先级压制
        // ====================================================================
        public static bool SetPriority(int pid, uint cls)
        {
            IntPtr h = Native.OpenProcess(Native.PROCESS_SET_INFORMATION, false, pid);
            if (h == IntPtr.Zero) return false;
            try { return Native.SetPriorityClass(h, cls); }
            catch { return false; }
            finally { Native.CloseHandle(h); }
        }

        /// <summary>把极域全部摁到最低优先级。返回成功次数。</summary>
        public static int DownThrottleAll(List<JyProcess> list)
        {
            int n = 0;
            if (list == null) return 0;
            for (int i = 0; i < list.Count; i++)
            {
                if (SetPriority(list[i].Pid, Native.IDLE_PRIORITY_CLASS)) n++;
                else if (SetPriority(list[i].Pid, Native.BELOW_NORMAL_PRIORITY_CLASS)) n++;
            }
            return n;
        }

        /// <summary>把自身拉到高优先级(失败就退到高于标准)。</summary>
        public static bool BoostSelf()
        {
            IntPtr me = Native.GetCurrentProcess();
            if (Native.SetPriorityClass(me, Native.HIGH_PRIORITY_CLASS)) return true;
            if (Native.SetPriorityClass(me, Native.ABOVE_NORMAL_PRIORITY_CLASS)) return true;
            return false;
        }

        /// <summary>恢复极域正常优先级。</summary>
        public static void RestorePriority(List<JyProcess> list)
        {
            if (list == null) return;
            for (int i = 0; i < list.Count; i++)
            {
                SetPriority(list[i].Pid, Native.NORMAL_PRIORITY_CLASS);
            }
        }

        // ====================================================================
        // 3. 冻结 / 解冻
        //    主路径: NtSuspendProcess (一次挂起全部线程)
        //    降级 1: 逐线程 SuspendThread
        //    降级 2: 只压制优先级(无法挂起时)
        // ====================================================================
        public static bool SuspendProcess(int pid)
        {
            // --- 主路径 ---
            IntPtr h = Native.OpenProcess(
                Native.PROCESS_SUSPEND_RESUME | Native.PROCESS_QUERY_INFORMATION, false, pid);
            if (h != IntPtr.Zero)
            {
                try
                {
                    int st = Native.NtSuspendProcess(h);
                    if (st == 0) return true;
                }
                catch { }
                finally { Native.CloseHandle(h); }
            }

            // --- 降级: 逐线程 ---
            return SuspendByThreads(pid) > 0;
        }

        public static bool ResumeProcess(int pid)
        {
            IntPtr h = Native.OpenProcess(
                Native.PROCESS_SUSPEND_RESUME | Native.PROCESS_QUERY_INFORMATION, false, pid);
            if (h != IntPtr.Zero)
            {
                try
                {
                    int st = Native.NtResumeProcess(h);
                    if (st == 0) return true;
                }
                catch { }
                finally { Native.CloseHandle(h); }
            }
            return ResumeByThreads(pid) > 0;
        }

        private static int SuspendByThreads(int pid)
        {
            int count = 0;
            IntPtr snap = Native.CreateToolhelp32Snapshot(Native.TH32CS_SNAPTHREAD, 0);
            if (snap == Native.INVALID_HANDLE_VALUE) return 0;
            try
            {
                Native.THREADENTRY32 te = new Native.THREADENTRY32();
                te.dwSize = (uint)Marshal.SizeOf(typeof(Native.THREADENTRY32));
                bool ok = Native.Thread32First(snap, ref te);
                while (ok)
                {
                    if ((int)te.th32OwnerProcessID == pid)
                    {
                        IntPtr th = Native.OpenThread(Native.THREAD_SUSPEND_RESUME, false, te.th32ThreadID);
                        if (th != IntPtr.Zero)
                        {
                            try { if (Native.SuspendThread(th) != 0xFFFFFFFF) count++; }
                            catch { }
                            finally { Native.CloseHandle(th); }
                        }
                    }
                    ok = Native.Thread32Next(snap, ref te);
                }
            }
            catch { }
            finally { Native.CloseHandle(snap); }
            return count;
        }

        private static int ResumeByThreads(int pid)
        {
            int count = 0;
            IntPtr snap = Native.CreateToolhelp32Snapshot(Native.TH32CS_SNAPTHREAD, 0);
            if (snap == Native.INVALID_HANDLE_VALUE) return 0;
            try
            {
                Native.THREADENTRY32 te = new Native.THREADENTRY32();
                te.dwSize = (uint)Marshal.SizeOf(typeof(Native.THREADENTRY32));
                bool ok = Native.Thread32First(snap, ref te);
                while (ok)
                {
                    if ((int)te.th32OwnerProcessID == pid)
                    {
                        IntPtr th = Native.OpenThread(Native.THREAD_SUSPEND_RESUME, false, te.th32ThreadID);
                        if (th != IntPtr.Zero)
                        {
                            try { if (Native.ResumeThread(th) != 0xFFFFFFFF) count++; }
                            catch { }
                            finally { Native.CloseHandle(th); }
                        }
                    }
                    ok = Native.Thread32Next(snap, ref te);
                }
            }
            catch { }
            finally { Native.CloseHandle(snap); }
            return count;
        }

        // ====================================================================
        // 4. 分级终止
        //    L1 TerminateProcess
        //    L2 提 SeDebugPrivilege 后重试
        //    L3 先全线程挂起(掐死自我复活) 再 TerminateProcess
        //    L4 TerminateThread 逐个掐线程(最后手段)
        //    L5 sc stop + sc config disabled 停服务
        // ====================================================================
        public static bool Kill(int pid, out string note)
        {
            note = "";

            // L1
            if (TryTerminate(pid)) { note = "L1 TerminateProcess"; return true; }

            // L2 提权后重试
            EnableDebugPrivilege();
            if (TryTerminate(pid)) { note = "L2 SeDebugPrivilege"; return true; }

            // L3 挂起全部线程后再杀 (对付带复活线程的保护)
            SuspendProcess(pid);
            if (TryTerminate(pid)) { note = "L3 suspend+terminate"; return true; }

            // L4 逐线程 TerminateThread
            int killed = TerminateThreads(pid);
            if (killed > 0 && !ProcessAlive(pid)) { note = "L4 TerminateThread x" + killed; return true; }

            // 还是活着
            if (!ProcessAlive(pid)) { note = "already gone"; return true; }
            note = "全部手段失败(可能受内核驱动保护)";
            return false;
        }

        private static bool TryTerminate(int pid)
        {
            IntPtr h = Native.OpenProcess(Native.PROCESS_TERMINATE | Native.PROCESS_QUERY_INFORMATION, false, pid);
            if (h == IntPtr.Zero)
                h = Native.OpenProcess(Native.PROCESS_TERMINATE, false, pid);
            if (h == IntPtr.Zero) return false;

            try
            {
                if (Native.TerminateProcess(h, 1))
                {
                    Native.CloseHandle(h);
                    System.Threading.Thread.Sleep(120);
                    return !ProcessAlive(pid);
                }
            }
            catch { }
            finally { try { Native.CloseHandle(h); } catch { } }
            return false;
        }

        private static int TerminateThreads(int pid)
        {
            int count = 0;
            IntPtr snap = Native.CreateToolhelp32Snapshot(Native.TH32CS_SNAPTHREAD, 0);
            if (snap == Native.INVALID_HANDLE_VALUE) return 0;
            try
            {
                Native.THREADENTRY32 te = new Native.THREADENTRY32();
                te.dwSize = (uint)Marshal.SizeOf(typeof(Native.THREADENTRY32));
                bool ok = Native.Thread32First(snap, ref te);
                while (ok)
                {
                    if ((int)te.th32OwnerProcessID == pid)
                    {
                        IntPtr th = Native.OpenThread(Native.THREAD_SUSPEND_RESUME, false, te.th32ThreadID);
                        if (th != IntPtr.Zero)
                        {
                            try
                            {
                                Native.ResumeThread(th);       // 先解挂, 否则 TerminateThread 会卡
                                if (Native.TerminateThread(th, 1)) count++;
                            }
                            catch { }
                            finally { Native.CloseHandle(th); }
                        }
                    }
                    ok = Native.Thread32Next(snap, ref te);
                }
            }
            catch { }
            finally { Native.CloseHandle(snap); }
            return count;
        }

        public static bool ProcessAlive(int pid)
        {
            try
            {
                Process p = Process.GetProcessById(pid);
                return !p.HasExited;
            }
            catch { return false; }
        }

        public static void EnableDebugPrivilege()
        {
            IntPtr token = IntPtr.Zero;
            try
            {
                if (!Native.OpenProcessToken(Native.GetCurrentProcess(),
                        Native.TOKEN_ADJUST_PRIVILEGES | Native.TOKEN_QUERY, out token)) return;

                Native.LUID luid;
                if (!Native.LookupPrivilegeValue(null, Native.SE_DEBUG_NAME, out luid)) return;

                Native.TOKEN_PRIVILEGES tp = new Native.TOKEN_PRIVILEGES();
                tp.PrivilegeCount = 1;
                tp.Privileges.Luid = luid;
                tp.Privileges.Attributes = Native.SE_PRIVILEGE_ENABLED;

                Native.AdjustTokenPrivileges(token, false, ref tp,
                    (uint)Marshal.SizeOf(typeof(Native.TOKEN_PRIVILEGES)), IntPtr.Zero, IntPtr.Zero);
            }
            catch { }
            finally { if (token != IntPtr.Zero) Native.CloseHandle(token); }
        }

        /// <summary>
        /// 停掉极域相关服务(需要管理员)。
        /// </summary>
        public static string StopServices()
        {
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < KnownServices.Length; i++)
            {
                bool a = RunHidden("sc.exe", "stop \"" + KnownServices[i] + "\"");
                RunHidden("sc.exe", "config \"" + KnownServices[i] + "\" start= demand");
                if (a) sb.Append(KnownServices[i]).Append(" ");
            }
            return sb.ToString();
        }

        /// <summary>
        /// 借鉴逆向分析中的做法: taskkill /f /t /im 会连子进程一起杀。
        /// /t 参数很关键 —— 极域常有守护子进程, 单独 TerminateProcess 父进程
        /// 会留下子进程继续锁屏。这是实测最省事的一招。
        /// </summary>
        public static bool KillByImageName(string exeName, out string output)
        {
            output = "";
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo("taskkill.exe",
                    "/f /t /im \"" + exeName + "\"");
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.WindowStyle = ProcessWindowStyle.Hidden;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;

                Process p = Process.Start(psi);
                if (p == null) return false;
                string o = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
                p.WaitForExit(6000);
                output = (o ?? "").Trim();
                return p.ExitCode == 0;
            }
            catch (Exception ex)
            {
                output = ex.Message;
                return false;
            }
        }

        /// <summary>
        /// 对扫描到的每个极域进程用 taskkill /f /t 再补一刀。
        /// 放在 TerminateProcess 之后作为加固步骤。
        /// </summary>
        public static int KillTreeByNames(List<JyProcess> list, out string detail)
        {
            StringBuilder sb = new StringBuilder();
            int n = 0;
            if (list == null) { detail = ""; return 0; }

            List<string> done = new List<string>();
            for (int i = 0; i < list.Count; i++)
            {
                string name = list[i].Name;
                if (string.IsNullOrEmpty(name)) continue;
                if (done.Contains(name.ToLowerInvariant())) continue;
                done.Add(name.ToLowerInvariant());

                string o;
                bool ok = KillByImageName(name, out o);
                sb.Append(name).Append(ok ? "[ok] " : "[x] ");
                if (ok) n++;
            }
            detail = sb.ToString().Trim();
            return n;
        }

        public static bool RunHidden(string exe, string args)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(exe, args);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.WindowStyle = ProcessWindowStyle.Hidden;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                Process p = Process.Start(psi);
                if (p == null) return false;
                try { p.StandardOutput.ReadToEnd(); } catch { }
                try { p.StandardError.ReadToEnd(); } catch { }
                p.WaitForExit(4000);
                return p.ExitCode == 0;
            }
            catch { return false; }
        }

        // ====================================================================
        // 5. 窗口解绑: 摘掉置顶 / 挪走全屏遮罩 / 让焦点回到用户
        // ====================================================================
        public static int UnTopmostAll(List<JyProcess> list)
        {
            if (list == null || list.Count == 0) return 0;

            List<int> pids = new List<int>();
            for (int i = 0; i < list.Count; i++) pids.Add(list[i].Pid);

            int screenW = Native.GetSystemMetrics(Native.SM_CXSCREEN);
            int screenH = Native.GetSystemMetrics(Native.SM_CYSCREEN);

            int changed = 0;
            Native.EnumWindowsProc cb = delegate(IntPtr hWnd, IntPtr lParam)
            {
                uint wpid = 0;
                Native.GetWindowThreadProcessId(hWnd, out wpid);
                if (!pids.Contains((int)wpid)) return true;

                try
                {
                    // 1) 摘置顶 —— 只用 SetWindowPos
                    // 实测 SetWindowLong(GWL_EXSTYLE, ex & ~WS_EX_TOPMOST) 对置顶无效,
                    // 还会把不一致的样式写进窗口, 故不再使用。
                    Native.SetWindowPos(hWnd, Native.HWND_NOTOPMOST, 0, 0, 0, 0,
                        Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);

                    // 2) 覆盖全屏的遮罩层 -> 最小化并挪到屏幕外
                    Native.RECT r;
                    if (Native.GetWindowRect(hWnd, out r))
                    {
                        int w = r.Right - r.Left;
                        int h = r.Bottom - r.Top;
                        bool fullscreen = (screenW > 0 && screenH > 0)
                                          && w >= (int)(screenW * 0.92)
                                          && h >= (int)(screenH * 0.92);
                        if (fullscreen && Native.IsWindowVisible(hWnd))
                        {
                            Native.ShowWindow(hWnd, Native.SW_MINIMIZE);
                            Native.SetWindowPos(hWnd, IntPtr.Zero, -32000, -32000, 0, 0,
                                Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
                            changed += 2;
                        }
                    }
                    changed++;
                }
                catch { }
                return true; // 继续枚举
            };

            try { Native.EnumWindows(cb, IntPtr.Zero); }
            catch { }
            return changed;
        }

        /// <summary>
        /// 模拟 Win+D 回到桌面(锁键时的脱出手段)。
        /// 注意: 这个调用可能被卡住的 shell 或挂起的进程拖住, 只应从后台线程调。
        /// </summary>
        public static void PressWinD()
        {
            try
            {
                Native.keybd_event(Native.VK_LWIN, 0, Native.KEYEVENTF_EXTENDEDKEY, UIntPtr.Zero);
                Native.keybd_event(Native.VK_D, 0, 0, UIntPtr.Zero);
                System.Threading.Thread.Sleep(40);
                Native.keybd_event(Native.VK_D, 0, Native.KEYEVENTF_KEYUP, UIntPtr.Zero);
                Native.keybd_event(Native.VK_LWIN, 0, Native.KEYEVENTF_EXTENDEDKEY | Native.KEYEVENTF_KEYUP, UIntPtr.Zero);
            }
            catch { }
        }

        /// <summary>
        /// 带超时的 PressWinD: 后台执行, 最多等 timeoutMs。
        /// UI 线程用它, 保证点按钮后立刻有反馈。
        /// </summary>
        public static bool PressWinDWithTimeout(int timeoutMs)
        {
            bool finished = false;
            System.Threading.Thread t = new System.Threading.Thread(delegate()
            {
                try { PressWinD(); } finally { finished = true; }
            });
            t.IsBackground = true;
            t.Start();
            int waited = 0;
            while (waited < timeoutMs && !finished)
            {
                System.Threading.Thread.Sleep(50);
                waited += 50;
            }
            return finished;
        }

        // ====================================================================
        // 6. 全屏检测(保守): 极域进程拥有一个覆盖 >=92% 屏幕的可见窗口
        // ====================================================================
        public static bool IsJyFullscreen(List<JyProcess> list)
        {
            if (list == null || list.Count == 0) return false;

            List<int> pids = new List<int>();
            for (int i = 0; i < list.Count; i++) pids.Add(list[i].Pid);

            int screenW = Native.GetSystemMetrics(Native.SM_CXSCREEN);
            int screenH = Native.GetSystemMetrics(Native.SM_CYSCREEN);
            if (screenW <= 0 || screenH <= 0) return false;

            bool found = false;
            Native.EnumWindowsProc cb = delegate(IntPtr hWnd, IntPtr lParam)
            {
                uint wpid = 0;
                Native.GetWindowThreadProcessId(hWnd, out wpid);
                if (!pids.Contains((int)wpid)) return true;

                try
                {
                    if (!Native.IsWindowVisible(hWnd)) return true;
                    if (Native.IsIconic(hWnd)) return true;
                    if (Native.GetWindow(hWnd, Native.GW_OWNER) != IntPtr.Zero) return true;

                    Native.RECT r;
                    if (!Native.GetWindowRect(hWnd, out r)) return true;

                    int w = r.Right - r.Left;
                    int h = r.Bottom - r.Top;
                    if (w >= (int)(screenW * 0.92) && h >= (int)(screenH * 0.92))
                    {
                        found = true;
                        return false; // 停
                    }
                }
                catch { }
                return true;
            };

            try { Native.EnumWindows(cb, IntPtr.Zero); }
            catch { }
            return found;
        }
    }
}
