// ============================================================================
// Desktop.cs  --  桌面脱出动作: 显示桌面 / 遮罩让位
// 目标: .NET 2.0 + C# 3 + Win7 SP1 32 位
// ============================================================================
using System;
using System.Collections.Generic;

namespace JyRescue
{
    internal static class Desktop
    {
        /// <summary>
        /// 显示桌面: 优先模拟 Win+D, 失败则手动最小化所有顶层窗口。
        ///
        /// 重要: keybd_event 注入 Win+D 会同步等待 shell 处理。若极域被挂起
        /// 或 shell 卡住, 这里能卡住几十秒 —— 实测踩到过 (冻结后卡 74 秒)。
        /// 所以放到后台线程去做, 并给调用方一个超时上限, 绝不阻塞 UI。
        /// </summary>
        public static void Toggle()
        {
            try
            {
                System.Threading.Thread t = new System.Threading.Thread(delegate()
                {
                    try { JyEngine.PressWinD(); } catch { }
                });
                t.IsBackground = true;   // 主线程退出时不拖累进程
                t.Start();
            }
            catch { }
        }

        /// <summary>
        /// 异步版遮罩让位: 后台执行, 最多等 timeoutMs 返回结果。
        /// 极域被挂起后 SetWindowPos/ShowWindow 可能长时间阻塞, UI 不能等它。
        /// </summary>
        public static int MinimizeOverlaysWithTimeout(List<int> excludePids, int timeoutMs, out bool finished)
        {
            int result = 0;
            bool done = false;
            System.Threading.Thread t = new System.Threading.Thread(delegate()
            {
                try { result = MinimizeOverlays(excludePids); }
                catch { }
                finally { done = true; }
            });
            t.IsBackground = true;
            t.Start();

            int waited = 0;
            while (waited < timeoutMs && !done)
            {
                System.Threading.Thread.Sleep(50);
                waited += 50;
            }
            finished = done;
            return result;
        }

        /// <summary>
        /// 让全屏遮罩让位。只动"覆盖 >=92% 屏幕且非最小化"的可见顶层窗口,
        /// 不动自己的窗口, 不动普通小窗。
        /// </summary>
        public static int MinimizeOverlays()
        {
            return MinimizeOverlays(new List<int>());
        }

        /// <summary>同上, 可指定排除的 PID 列表。</summary>
        public static int MinimizeOverlays(List<int> excludePids)
        {
            int screenW = Native.GetSystemMetrics(Native.SM_CXSCREEN);
            int screenH = Native.GetSystemMetrics(Native.SM_CYSCREEN);
            if (screenW <= 0 || screenH <= 0) return 0;

            int selfPid = JyEngine.SelfPid;
            int count = 0;

            Native.EnumWindowsProc cb = delegate(IntPtr hWnd, IntPtr lParam)
            {
                try
                {
                    uint wpid = 0;
                    Native.GetWindowThreadProcessId(hWnd, out wpid);
                    int pid = (int)wpid;

                    if (pid == selfPid) return true;
                    if (excludePids != null && excludePids.Contains(pid)) return true;
                    if (!Native.IsWindowVisible(hWnd)) return true;
                    if (Native.IsIconic(hWnd)) return true;
                    if (Native.GetWindow(hWnd, Native.GW_OWNER) != IntPtr.Zero) return true;

                    Native.RECT r;
                    if (!Native.GetWindowRect(hWnd, out r)) return true;

                    int w = r.Right - r.Left;
                    int h = r.Bottom - r.Top;
                    if (w < (int)(screenW * 0.92) || h < (int)(screenH * 0.92)) return true;

                    // 全屏遮罩: 先挪到屏幕外, 再最小化, 双保险
                    Native.SetWindowPos(hWnd, IntPtr.Zero, -32000, -32000, 0, 0,
                        Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
                    Native.ShowWindow(hWnd, Native.SW_MINIMIZE);
                    count++;
                }
                catch { }
                return true;
            };

            try { Native.EnumWindows(cb, IntPtr.Zero); }
            catch { }
            return count;
        }

        /// <summary>摘下所有极域窗口的置顶属性(不含全屏处理)。</summary>
        public static int StripTopmost(List<JyProcess> jy)
        {
            if (jy == null || jy.Count == 0) return 0;

            List<int> pids = new List<int>();
            for (int i = 0; i < jy.Count; i++) pids.Add(jy[i].Pid);

            int count = 0;
            Native.EnumWindowsProc cb = delegate(IntPtr hWnd, IntPtr lParam)
            {
                try
                {
                    uint wpid = 0;
                    Native.GetWindowThreadProcessId(hWnd, out wpid);
                    if (!pids.Contains((int)wpid)) return true;

                    // 用 SetWindowPos 取消置顶。这是唯一可靠的途径:
                    // 实测 SetWindowLong(GWL_EXSTYLE, ex & ~WS_EX_TOPMOST) 无效 —— 
                    // 写完后 GetWindowLong 读回 WS_EX_TOPMOST 仍是 1, 而且把错误的
                    // 样式值写进窗口会破坏样式与系统状态的一致性。
                    Native.SetWindowPos(hWnd, Native.HWND_NOTOPMOST, 0, 0, 0, 0,
                        Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);

                    count++;
                }
                catch { }
                return true;
            };

            try { Native.EnumWindows(cb, IntPtr.Zero); }
            catch { }
            return count;
        }
    }
}

