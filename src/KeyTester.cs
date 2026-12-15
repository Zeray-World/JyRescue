// ============================================================================
// KeyTester.cs  --  实测哪些快捷键被极域拦掉
//
// 背景(用户实测): Win+D 无效, 但 Ctrl+Shift 能被搜狗输入法捕捉到。
//   说明极域用的是"黑名单式 LL 钩子": 不做全键盘封锁, 只吞特定组合。
//
// 局限必须说清:
//   我们用 keybd_event 注入的键带 LLKHF_INJECTED 标记, 极域很可能据此
//   直接放行(它防的是"学生模拟按键解锁")。所以本检测器测出来的是
//   "按键能否通过整条钩子链到达系统", 不等于"真人按键是否被吞"。
//   为了让结论有用, 我们同时给出两个指标:
//     a) 注入键是否被我们自己的钩子看到  -> 链是否通
//     b) 极域是否在前台且全屏            -> 极域大概率正在拦截
//   并在日志里标注"参考结论", 不谎报。
// 目标: .NET 2.0 + C# 3 + Win7 SP1 32 位
// ============================================================================
using System;
using System.Collections.Generic;
using System.Text;

namespace JyRescue
{
    internal class KeyTestItem
    {
        public string Name = "";
        public bool   SeenByUs;      // 我们的钩子是否看到注入的键
        public string Note = "";
    }

    internal static class KeyTester
    {
        private const int WAIT_MS = 260;

        private static readonly List<uint> _seen = new List<uint>();

        public static void BeginCapture()
        {
            lock (_seen) { _seen.Clear(); }
            KeyHub.SeenVk = delegate(uint vk)
            {
                lock (_seen) { _seen.Add(vk); }
            };
        }

        public static void EndCapture()
        {
            KeyHub.SeenVk = null;
        }

        private static bool WaitFor(uint vk)
        {
            int waited = 0;
            while (waited < WAIT_MS)
            {
                lock (_seen) { if (_seen.Contains(vk)) return true; }
                System.Threading.Thread.Sleep(12);
                waited += 12;
            }
            return false;
        }

        /// <summary>
        /// 清空累积的按键记录。
        /// 每个组合开测前必须调用: _seen 是 8 个组合共用的, 若只在 BeginCapture
        /// 清一次, 前一个组合注入的键会残留, 让后一个组合"假通过"
        /// (例如 Win 单击留下 0x5B 后, 下一个含 Win 的组合会立刻命中残留)。
        /// </summary>
        private static void ResetSeen()
        {
            lock (_seen) { _seen.Clear(); }
        }

        private static void SendDown(uint vk, bool extended)
        {
            uint f = extended ? Native.KEYEVENTF_EXTENDEDKEY : 0;
            Native.keybd_event((byte)vk, 0, f, UIntPtr.Zero);
        }

        private static void SendUp(uint vk, bool extended)
        {
            uint f = Native.KEYEVENTF_KEYUP | (extended ? Native.KEYEVENTF_EXTENDEDKEY : 0);
            Native.keybd_event((byte)vk, 0, f, UIntPtr.Zero);
        }

        public static List<KeyTestItem> RunAll()
        {
            List<KeyTestItem> list = new List<KeyTestItem>();
            BeginCapture();
            try
            {
                list.Add(TestCombo("Win+D 显示桌面", new uint[] { 0x5B, 0x44 }, new bool[] { true, false }));
                list.Add(TestCombo("Win+M 最小化全部", new uint[] { 0x5B, 0x4D }, new bool[] { true, false }));
                list.Add(TestCombo("Win 单击", new uint[] { 0x5B }, new bool[] { true }));
                list.Add(TestCombo("Alt+Tab 切换", new uint[] { 0x12, 0x09 }, new bool[] { false, false }));
                list.Add(TestCombo("Ctrl+Esc 开始菜单", new uint[] { 0x11, 0x1B }, new bool[] { false, false }));
                list.Add(TestCombo("Alt+F4 关闭", new uint[] { 0x12, 0x73 }, new bool[] { false, false }));
                list.Add(TestCombo("Ctrl+Shift 输入法", new uint[] { 0x11, 0xA0 }, new bool[] { false, false }));
                list.Add(TestCombo("Win+Home", new uint[] { 0x5B, 0x24 }, new bool[] { true, true }));
            }
            finally { EndCapture(); }
            return list;
        }

        private static KeyTestItem TestCombo(string label, uint[] keys, bool[] ext)
        {
            KeyTestItem it = new KeyTestItem();
            it.Name = label;
            try
            {
                // 先清残留, 否则上一个组合注入的键会让本次误判为"已到达"
                ResetSeen();

                for (int i = 0; i < keys.Length; i++)
                {
                    SendDown(keys[i], ext[i]);
                    System.Threading.Thread.Sleep(12);
                }

                uint mainKey = keys[keys.Length - 1];
                it.SeenByUs = WaitFor(mainKey);

                for (int i = keys.Length - 1; i >= 0; i--)
                {
                    SendUp(keys[i], ext[i]);
                    System.Threading.Thread.Sleep(10);
                }
                System.Threading.Thread.Sleep(50);

                it.Note = it.SeenByUs ? "注入键到达本程序钩子" : "注入键未到达(链被阻断)";
            }
            catch (Exception ex)
            {
                it.Note = "测试异常: " + ex.Message;
            }
            return it;
        }

        public static string Summarize(List<KeyTestItem> list)
        {
            if (list == null || list.Count == 0) return "未测试";
            int ok = 0;
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].SeenByUs) ok++;
                sb.Append(list[i].Name).Append("=");
                sb.Append(list[i].SeenByUs ? "通" : "阻");
                if (i < list.Count - 1) sb.Append("; ");
            }
            sb.Append("  [").Append(ok).Append("/").Append(list.Count).Append("]");
            return sb.ToString();
        }
    }
}
