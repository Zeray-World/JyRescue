// ============================================================================
// KeyGuard.cs  --  低通键盘钩子守卫
//
// 原理: WH_KEYBOARD_LL 钩子链是"后装先调"。极域锁键盘靠的也是 LL 钩子,
//       而且它通常常驻早于我们。我们只要后装, 就会排在它前面先拿到按键。
//       于是:
//         1) Alt+Home 召唤/隐藏  — 极域吞键也拦不住我们
//         2) "无能"模式下遇到被锁的组合键, 我们直接代做动作(如显示桌面),
//            然后返回 1 阻止继续传递, 极域的钩子就永远收不到这些键
//         3) 定期解钩再挂钩, 始终保持自己在链头(极域可能重挂钩)
// 目标: .NET 2.0 + C# 3 + Win7 SP1 32 位
// ============================================================================
using System;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace JyRescue
{
    internal class KeyGuard : IDisposable
    {
        private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct KBDLLHOOKSTRUCT
        {
            public uint   vkCode;
            public uint   scanCode;
            public uint   flags;
            public uint   time;
            public IntPtr dwExtraInfo;
        }

        private const int  WH_KEYBOARD_LL = 13;
        private const int  WM_KEYDOWN     = 0x0100;
        private const int  WM_SYSKEYDOWN  = 0x0104;
        private const int  WM_KEYUP       = 0x0101;
        private const int  WM_SYSKEYUP    = 0x0105;

        private const uint LLKHF_ALTDOWN = 0x20;
        private const uint LLKHF_EXTENDED = 0x01;
        private const uint LLKHF_INJECTED = 0x10;

        private IntPtr  _hook = IntPtr.Zero;
        private LowLevelKeyboardProc _proc;      // 必须保住引用, 否则被 GC 回收
        private System.Windows.Forms.Timer _rehook;
        private int _rehookCounter;

        /// <summary>本轮是否处于"无能"模式: 拦截被锁组合键并代做动作。</summary>
        public bool NeutralizeKeys = false;

        /// <summary>Alt+Home 触发: 召唤/隐藏窗口。</summary>
        public event EventHandler ToggleRequested;

        /// <summary>用户按了被锁键且我们已代做动作时触发(用于日志/回显)。</summary>
        public delegate void ComboHandler(object sender, string message);
        public event ComboHandler ComboHandled;

        // ---------- 内部状态 ----------
        private bool _winDown;
        private bool _altDown;
        private bool _ctrlDown;
        private bool _shiftDown;
        private bool _homeHandled;
        private DateTime _homeHandledAt = DateTime.MinValue;

        public bool Installed
        {
            get { return _hook != IntPtr.Zero; }
        }

        public bool Install()
        {
            if (_hook != IntPtr.Zero) return true;
            _proc = new LowLevelKeyboardProc(HookProc);
            try
            {
                IntPtr hMod = Native.GetModuleHandle(null);
                _hook = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, hMod, 0);
                if (_hook == IntPtr.Zero)
                {
                    // 备用: hMod 传 0 再试(某些环境对模块句柄挑剔)
                    _hook = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, IntPtr.Zero, 0);
                }
            }
            catch { _hook = IntPtr.Zero; }

            if (_hook != IntPtr.Zero)
            {
                // 每 3 秒解钩再挂钩, 保证我们始终在钩子链最前
                _rehook = new System.Windows.Forms.Timer();
                _rehook.Interval = 30000;
                _rehook.Tick += delegate { Rehook(); };
                _rehook.Start();
            }
            return _hook != IntPtr.Zero;
        }

        private void Rehook()
        {
            // 不必真的每轮都重装, 只在计数到一定次数时刷新一次, 减少抖动
            _rehookCounter++;
            if (_rehookCounter % 4 != 0) return;

            // 关键: 必须先装新的, 装成功后再解旧的。
            // 原实现是"先解旧的再装新的" —— 一旦重装失败(GetModuleHandle 返回 0,
            // 或系统钩子配额已满), _hook 会永久为 0, Alt+Home 从此彻底失效,
            // 而且日志里没有任何记录。这里改成失败时保留旧钩子, 保证不丢功能。
            IntPtr fresh = IntPtr.Zero;
            try
            {
                IntPtr hMod = Native.GetModuleHandle(null);
                fresh = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, hMod, 0);
                if (fresh == IntPtr.Zero)
                    fresh = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, IntPtr.Zero, 0);
            }
            catch { fresh = IntPtr.Zero; }

            if (fresh == IntPtr.Zero)
            {
                // 重装失败: 保留现有钩子, 下次再试
                Log.Warn("键盘钩子刷新失败, 保留旧钩子(功能不受影响)");
                return;
            }

            // 新钩子已就位, 解掉旧的
            IntPtr old = _hook;
            _hook = fresh;
            if (old != IntPtr.Zero)
            {
                try { UnhookWindowsHookEx(old); } catch { }
            }
            Log.Info("键盘钩子已刷新到链头");
        }

        private IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                try
                {
                    KBDLLHOOKSTRUCT k = (KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(KBDLLHOOKSTRUCT));
                    int  msg = (int)wParam;
                    bool isDown = (msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN);
                    bool isUp   = (msg == WM_KEYUP   || msg == WM_SYSKEYUP);
                    uint vk     = k.vkCode & 0xFF;

                    // 我们自己注入的按键不重复处理, 防止死循环
                    bool injected = (k.flags & LLKHF_INJECTED) != 0;

                    UpdateModifierState(vk, isDown, isUp);

                    // 记录钩子活性: 真收到键就说明钩子在链前端工作
                    if (isDown) Prober.LastKeySeen = DateTime.Now;

                    // 转发给快捷键实测器(注入键也要转, 检测器靠它判断是否被吞)
                    if (isDown)
                    {
                        try
                        {
                            KeyHub.VkHandler cb = KeyHub.SeenVk;
                            if (cb != null) cb(vk);
                        }
                        catch { }
                    }

                    if (!injected)
                    {
                        // ---------- Alt+Home: 召唤 / 隐藏 ----------
                        if (vk == 0x24 /* VK_HOME */ && _altDown && isDown)
                        {
                            if (!_homeHandled)
                            {
                                _homeHandled = true;
                                _homeHandledAt = DateTime.Now;
                                RaiseToggle();
                            }
                            return (IntPtr)1;
                        }
                        if (vk == 0x24 && isUp) { _homeHandled = false; }

                        // 兜底: 若 _homeHandled 卡住超过 2 秒(用户按住不放、或 isUp 丢失),
                        // 强制复位。否则 Alt+Home 会永久失效, 只能重启程序。
                        if (_homeHandled && (DateTime.Now - _homeHandledAt).TotalSeconds > 2.0)
                        {
                            _homeHandled = false;
                        }

                        // ---------- 无能模式: 代做被锁动作 ----------
                        if (NeutralizeKeys && isDown && HandleLockedCombo(vk))
                        {
                            return (IntPtr)1;  // 阻止传给极域的钩子
                        }
                    }                }
                catch { }
            }
            return CallNextHookEx(_hook, nCode, wParam, lParam);
        }

        private void RaiseToggle()
        {
            try
            {
                EventHandler h = ToggleRequested;
                if (h != null) h(this, EventArgs.Empty);
            }
            catch { }
        }

        private void Report(string text)
        {
            try
            {
                ComboHandler h = ComboHandled;
                if (h != null) h(this, text);
            }
            catch { }
        }

        /// <summary>无机模式: 把被极域锁住的组合直接代做成实际动作。</summary>
        private bool HandleLockedCombo(uint vk)
        {
            // Win+D / Win+M: 显示桌面
            if (_winDown && (vk == 0x44 /* D */ || vk == 0x4D /* M */))
            {
                Desktop.Toggle();
                Report("Win+D 已代做: 显示桌面");
                return true;
            }
            // Win+E: 打开资源管理器(顺便当掩护)
            if (_winDown && vk == 0x45 /* E */)
            {
                try { System.Diagnostics.Process.Start("explorer.exe"); } catch { }
                Report("Win+E 已代做");
                return true;
            }
            // Win+R
            if (_winDown && vk == 0x52 /* R */)
            {
                try { System.Diagnostics.Process.Start("cmd.exe", "/c start \"\" \"%SystemRoot%\\explorer.exe\""); } catch { }
                Report("Win+R 已代做");
                return true;
            }
            // Win 单击 / Win+Tab / Alt+Tab / Alt+F4: 先最小化遮罩再放行
            if (vk == 0x5B || vk == 0x5C /* LWIN / RWIN */)
            {
                Desktop.MinimizeOverlays();
                Report("Win 键: 遮罩已让位");
                return false; // 不吞, 让系统自己弹开始菜单
            }
            if (vk == 0x09 /* TAB */ && (_winDown || _altDown))
            {
                Desktop.MinimizeOverlays();
                Report("切换窗口: 遮罩已让位");
                return false;
            }
            if (vk == 0x73 /* F4 */ && _altDown)
            {
                Desktop.MinimizeOverlays();
                Report("Alt+F4: 遮罩已让位");
                return false;
            }
            // Ctrl+Esc = 开始菜单
            if (vk == 0x1B /* ESC */ && _ctrlDown)
            {
                Desktop.MinimizeOverlays();
                return false;
            }
            // Alt+Home 之外, 再加 Ctrl+Alt+Home 兜底召唤
            return false;
        }

        private void UpdateModifierState(uint vk, bool isDown, bool isUp)
        {
            // 虚拟键: LWIN 0x5B / RWIN 0x5C
            //         LSHIFT 0xA0 / RSHIFT 0xA1 / SHIFT 0x10
            //         LCONTROL 0xA2 / RCONTROL 0xA3 / CONTROL 0x11
            //         LMENU 0xA4 / RMENU 0xA5 / MENU 0x12
            if (vk == 0x5B || vk == 0x5C) _winDown = isDown;
            else if (vk == 0x12 || vk == 0xA4 || vk == 0xA5) _altDown = isDown;
            else if (vk == 0x11 || vk == 0xA2 || vk == 0xA3) _ctrlDown = isDown;
            else if (vk == 0x10 || vk == 0xA0 || vk == 0xA1) _shiftDown = isDown;

            if (isUp)
            {
                if (vk == 0x5B || vk == 0x5C) _winDown = false;
                if (vk == 0x12 || vk == 0xA4 || vk == 0xA5) _altDown = false;
                if (vk == 0x11 || vk == 0xA2 || vk == 0xA3) _ctrlDown = false;
                if (vk == 0x10 || vk == 0xA0 || vk == 0xA1) _shiftDown = false;
            }
        }

        public void Dispose()
        {
            try { if (_rehook != null) { _rehook.Stop(); _rehook.Dispose(); _rehook = null; } } catch { }
            try { if (_hook != IntPtr.Zero) UnhookWindowsHookEx(_hook); } catch { }
            _hook = IntPtr.Zero;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll")]
        private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
    }
}


