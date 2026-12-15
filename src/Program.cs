// ============================================================================
// Program.cs  --  入口
// 单实例互斥: 重复双击只唤出已有窗口, 不会开第二个钩子
// 目标: .NET 2.0 + C# 3 + Win7 SP1 32 位
// ============================================================================
using System;
using System.Threading;
using System.Windows.Forms;

namespace JyRescue
{
    internal static class Program
    {
        private const string MUTEX_NAME = "Global\\JyRescue_SingleInstance_v1";
        private static Mutex _mutex;

        [STAThread]
        private static void Main()
        {
            bool createdNew;
            try
            {
                _mutex = new Mutex(true, MUTEX_NAME, out createdNew);
            }
            catch
            {
                // 权限不足建不了全局互斥 -> 退到会话级
                try { _mutex = new Mutex(true, "JyRescue_SingleInstance_v1", out createdNew); }
                catch { createdNew = true; }
            }

            if (!createdNew)
            {
                // 已有实例: 用本地命名事件请它现身
                try
                {
                    EventWaitHandle ev = EventWaitHandle.OpenExisting("JyRescue_ShowMe_v1");
                    ev.Set();
                }
                catch { }
                return;
            }

            try
            {
                // 关闭系统错误弹窗, 避免受保护进程操作失败时弹框暴露
                Native.SetErrorMode(0x0001 | 0x0002 | 0x8000);

                Log.Init();

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);

                MainForm form = new MainForm();
                form.Show();
                form.Activate();

                Application.Run(form);
            }
            catch (Exception ex)
            {
                Log.Error("启动异常: " + ex.ToString());
                try
                {
                    // 极端情况下也不要静默消失, 给一个极简提示
                    MessageBox.Show("启动失败: " + ex.Message, "Windows 资源管理器",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                catch { }
            }
            finally
            {
                try { if (_mutex != null) _mutex.ReleaseMutex(); } catch { }
            }
        }
    }
}
