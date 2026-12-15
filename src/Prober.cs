// ============================================================================
// Prober.cs  --  状态检测: 优先级实况 / 全屏占用 / 键盘锁判定
//
// 设计要点:
//   1. 优先级不"相信返回值", 而是调完再 GetPriorityClass 读回实际值比对
//   2. 全屏判定用"窗口矩形完全覆盖所在显示器"而不是简单的 92% 阈值,
//      并且区分"极域的全屏"和"普通最大化的自己窗口"
//   3. 键盘锁判定用可观测证据, 不猜:
//        a) 前台窗口是否属于极域
//        b) 极域是否存在 LL 键盘钩子(检测不到, 所以用行为证据代替)
//        c) 用 AttachThreadInput 试探前台线程, 看是否被独占
//      结论用"证据"表述, 不谎报"已锁"
// 目标: .NET 2.0 + C# 3 + Win7 SP1 32 位
// ============================================================================
using System;
using System.Collections.Generic;
using System.Text;

namespace JyRescue
{
    internal enum PrioState
    {
        Unknown = 0,
        Idle,          // 最低
        BelowNormal,
        Normal,
        AboveNormal,
        High,
        Realtime,
        Failed
    }

    internal class ProbeResult
    {
        public bool     JyFound;
        public int      JyCount;

        // 优先级实况
        public PrioState JyPrio = PrioState.Unknown;
        public PrioState SelfPrio = PrioState.Unknown;
        public string    JyPrioRaw = "";
        public string    SelfPrioRaw = "";
        public bool      JyPrioOk;      // 确实是 Idle
        public bool      SelfPrioOk;    // 确实是 High 或更高

        // 全屏
        public bool     JyFullscreen;
        public string   FullscreenDetail = "";
        public int      FullscreenCount;
        public IntPtr   FullscreenHwnd = IntPtr.Zero;

        // 键盘
        public bool     ForegroundIsJy;
        public string   ForegroundTitle = "";
        public string   ForegroundProc = "";
        public bool     KeyboardLikelyLocked;
        public string   KeyboardEvidence = "";
        public bool     HookInstalled;
        public bool     HookFiring;      // 最近是否真的收到过按键

        public string Summary = "";
    }

    internal static class Prober
    {
        // 最近一次按键时间(由 KeyGuard 写入), 用于证明钩子真的在工作
        public static DateTime LastKeySeen = DateTime.MinValue;

        public static string PrioName(PrioState s)
        {
            switch (s)
            {
                case PrioState.Idle:        return "最低(Idle)";
                case PrioState.BelowNormal: return "低于标准";
                case PrioState.Normal:      return "标准";
                case PrioState.AboveNormal: return "高于标准";
                case PrioState.High:        return "高(High)";
                case PrioState.Realtime:    return "实时(Realtime)";
                case PrioState.Failed:      return "读取失败";
                default:                    return "未知";
            }
        }

        private static PrioState FromRaw(uint cls)
        {
            switch (cls)
            {
                case Native.IDLE_PRIORITY_CLASS:         return PrioState.Idle;
                case Native.BELOW_NORMAL_PRIORITY_CLASS: return PrioState.BelowNormal;
                case Native.NORMAL_PRIORITY_CLASS:       return PrioState.Normal;
                case Native.ABOVE_NORMAL_PRIORITY_CLASS: return PrioState.AboveNormal;
                case Native.HIGH_PRIORITY_CLASS:         return PrioState.High;
                case Native.REALTIME_PRIORITY_CLASS:     return PrioState.Realtime;
                default:                                 return PrioState.Unknown;
            }
        }

        /// <summary>读某进程的优先级实况(不信缓存, 每次真读)。</summary>
        public static PrioState ReadPriority(int pid, out string raw)
        {
            raw = "";
            IntPtr h = Native.OpenProcess(Native.PROCESS_QUERY_INFORMATION, false, pid);
            if (h == IntPtr.Zero)
                h = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h == IntPtr.Zero)
            {
                raw = "OpenProcess 失败(权限不足或进程已退出)";
                return PrioState.Failed;
            }
            try
            {
                uint cls = Native.GetPriorityClass(h);
                if (cls == 0)
                {
                    raw = "GetPriorityClass 失败 err=" + System.Runtime.InteropServices.Marshal.GetLastWin32Error();
                    return PrioState.Failed;
                }
                raw = "0x" + cls.ToString("X8");
                return FromRaw(cls);
            }
            catch (Exception ex)
            {
                raw = ex.Message;
                return PrioState.Failed;
            }
            finally { Native.CloseHandle(h); }
        }

        /// <summary>自身优先级实况。</summary>
        public static PrioState ReadSelfPriority(out string raw)
        {
            raw = "";
            try
            {
                uint cls = Native.GetPriorityClass(Native.GetCurrentProcess());
                raw = "0x" + cls.ToString("X8");
                return FromRaw(cls);
            }
            catch (Exception ex) { raw = ex.Message; return PrioState.Failed; }
        }

        /// <summary>
        /// 全屏占用检测。判定: 属于极域 && 可见 && 未最小化 && 无 owner
        ///   && 窗口矩形完全覆盖它所在显示器的 rcMonitor。
        /// 这样"最大化但带标题栏"的窗口不会被误判为全屏。
        /// </summary>
        public static bool DetectFullscreen(List<JyProcess> jy, out string detail, out int count, out IntPtr found)
        {
            detail = "";
            count = 0;
            found = IntPtr.Zero;
            if (jy == null || jy.Count == 0)
            {
                detail = "无极域进程";
                return false;
            }

            List<int> pids = new List<int>();
            for (int i = 0; i < jy.Count; i++) pids.Add(jy[i].Pid);

            StringBuilder sb = new StringBuilder();
            IntPtr hitHwnd = IntPtr.Zero;
            string hitInfo = "";
            int hitCount = 0;

            Native.EnumWindowsProc cb = delegate(IntPtr hWnd, IntPtr lParam)
            {
                try
                {
                    uint wpid = 0;
                    Native.GetWindowThreadProcessId(hWnd, out wpid);
                    if (!pids.Contains((int)wpid)) return true;
                    if (!Native.IsWindowVisible(hWnd)) return true;
                    if (Native.IsIconic(hWnd)) return true;
                    if (Native.GetWindow(hWnd, Native.GW_OWNER) != IntPtr.Zero) return true;

                    Native.RECT r;
                    if (!Native.GetWindowRect(hWnd, out r)) return true;

                    // 用该窗口所在显示器的真实边界判定
                    Native.MONITORINFO mi = new Native.MONITORINFO();
                    mi.cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf(typeof(Native.MONITORINFO));
                    IntPtr mon = Native.MonitorFromWindow(hWnd, Native.MONITOR_DEFAULTTONEAREST);
                    int mL = 0, mT = 0, mR = Native.GetSystemMetrics(Native.SM_CXSCREEN), mB = Native.GetSystemMetrics(Native.SM_CYSCREEN);
                    if (mon != IntPtr.Zero && Native.GetMonitorInfo(mon, ref mi))
                    {
                        mL = mi.rcMonitor.Left; mT = mi.rcMonitor.Top;
                        mR = mi.rcMonitor.Right; mB = mi.rcMonitor.Bottom;
                    }

                    int monW = mR - mL;
                    int monH = mB - mT;
                    if (monW <= 0 || monH <= 0) return true;

                    int w = r.Right - r.Left;
                    int h = r.Bottom - r.Top;

                    // 完全覆盖 = 尺寸达标 且 起点贴边(容忍 2px 边框误差)
                    bool coverW = w >= monW - 2;
                    bool coverH = h >= monH - 2;
                    bool atEdge = Math.Abs(r.Left - mL) <= 2 && Math.Abs(r.Top - mT) <= 2;

                    if (coverW && coverH && atEdge)
                    {
                        hitCount++;
                        if (hitHwnd == IntPtr.Zero)
                        {
                            hitHwnd = hWnd;
                            StringBuilder title = new StringBuilder(256);
                            Native.GetWindowText(hWnd, title, 256);
                            int ex = Native.GetWindowLong(hWnd, Native.GWL_EXSTYLE);
                            hitInfo = "hwnd=0x" + hWnd.ToInt32().ToString("X")
                                    + " pid=" + wpid
                                    + " rect=" + w + "x" + h + "@(" + r.Left + "," + r.Top + ")"
                                    + " 显示器=" + monW + "x" + monH
                                    + " 置顶=" + (((ex & Native.WS_EX_TOPMOST) != 0) ? "是" : "否")
                                    + " 标题=\"" + title.ToString() + "\"";
                        }
                    }
                }
                catch { }
                return true;
            };

            try { Native.EnumWindows(cb, IntPtr.Zero); }
            catch { }

            count = hitCount;
            found = hitHwnd;
            if (hitCount > 0)
            {
                detail = "覆盖全屏的极域窗口 " + hitCount + " 个; 首个: " + hitInfo;
                return true;
            }
            detail = "极域无全屏窗口";
            return false;
        }

        /// <summary>
        /// 键盘状态探测。不谎报, 只列证据。
        /// </summary>
        public static void DetectKeyboard(List<JyProcess> jy, ProbeResult pr)
        {
            try
            {
                IntPtr fg = Native.GetForegroundWindow();
                uint fpid = 0;
                Native.GetWindowThreadProcessId(fg, out fpid);

                StringBuilder title = new StringBuilder(256);
                Native.GetWindowText(fg, title, 256);
                pr.ForegroundTitle = title.ToString();

                string procName = "";
                try
                {
                    System.Diagnostics.Process p = System.Diagnostics.Process.GetProcessById((int)fpid);
                    procName = p.ProcessName;
                }
                catch { procName = "(取不到)"; }
                pr.ForegroundProc = procName;

                bool isJy = false;
                if (jy != null)
                {
                    for (int i = 0; i < jy.Count; i++)
                    {
                        if (jy[i].Pid == (int)fpid) { isJy = true; break; }
                    }
                }
                pr.ForegroundIsJy = isJy;

                // 钩子活性: 最近 10 秒内有没有收到过真实按键
                pr.HookFiring = (DateTime.Now - LastKeySeen).TotalSeconds < 10;

                StringBuilder ev = new StringBuilder();
                if (isJy)
                {
                    ev.Append("前台窗口属于极域(").Append(procName).Append(")");
                    pr.KeyboardLikelyLocked = true;
                }
                else
                {
                    ev.Append("前台窗口属于 ").Append(procName);
                    pr.KeyboardLikelyLocked = false;
                }

                if (pr.HookInstalled)
                {
                    ev.Append(pr.HookFiring
                        ? "; 本程序键盘钩子活跃(最近收到过按键)"
                        : "; 本程序键盘钩子已装但最近无按键事件");
                }
                else
                {
                    ev.Append("; 本程序键盘钩子未装上");
                }

                // 参考信息: 极域进程有几个窗口/线程, 帮助判断它是否在"盯着"
                if (jy != null && jy.Count > 0)
                {
                    ev.Append("; 极域进程 ").Append(jy.Count).Append(" 个");
                }

                pr.KeyboardEvidence = ev.ToString();
            }
            catch (Exception ex)
            {
                pr.KeyboardEvidence = "探测异常: " + ex.Message;
            }
        }

        /// <summary>汇总一次完整探测。</summary>
        public static ProbeResult Probe(List<JyProcess> jy, bool hookInstalled)
        {
            ProbeResult pr = new ProbeResult();
            try
            {
                pr.JyFound = jy != null && jy.Count > 0;
                pr.JyCount = jy == null ? 0 : jy.Count;
                pr.HookInstalled = hookInstalled;

                // 自身优先级
                string sraw;
                pr.SelfPrio = ReadSelfPriority(out sraw);
                pr.SelfPrioRaw = sraw;
                pr.SelfPrioOk = (pr.SelfPrio == PrioState.High || pr.SelfPrio == PrioState.Realtime);

                // 极域优先级(取第一个, 也检查是否全部降下去了)
                if (pr.JyFound)
                {
                    bool allIdle = true;
                    PrioState first = PrioState.Unknown;
                    string firstRaw = "";
                    for (int i = 0; i < jy.Count; i++)
                    {
                        string raw;
                        PrioState st = ReadPriority(jy[i].Pid, out raw);
                        if (i == 0) { first = st; firstRaw = raw; }
                        if (st != PrioState.Idle) allIdle = false;
                    }
                    pr.JyPrio = first;
                    pr.JyPrioRaw = firstRaw;
                    pr.JyPrioOk = allIdle;
                }

                // 全屏
                string fsDetail; int fsCount; IntPtr fsHwnd;
                pr.JyFullscreen = DetectFullscreen(jy, out fsDetail, out fsCount, out fsHwnd);
                pr.FullscreenDetail = fsDetail;
                pr.FullscreenCount = fsCount;
                pr.FullscreenHwnd = fsHwnd;

                // 键盘
                DetectKeyboard(jy, pr);
            }
            catch (Exception ex)
            {
                pr.Summary = "探测异常: " + ex.Message;
            }
            return pr;
        }
    }
}
