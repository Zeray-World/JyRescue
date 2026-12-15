// ============================================================================
// Log.cs  --  文件日志
// 输出到 exe 所在目录的 JyRescue.log, 目录不可写时退到 %TEMP%
// 目标: .NET 2.0 + C# 3 + Win7 SP1 32 位
// ============================================================================
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace JyRescue
{
    internal static class Log
    {
        private static readonly object _lock = new object();
        private static string _path = "";
        private static bool   _failed = false;

        public static string FilePath
        {
            get { return _path; }
        }

        public static void Init()
        {
            lock (_lock)
            {
                string dir = "";
                try { dir = Application.StartupPath; }
                catch { }

                string candidate = "";
                if (!string.IsNullOrEmpty(dir))
                {
                    try
                    {
                        candidate = Path.Combine(dir, "JyRescue.log");
                        // 可写性探测
                        using (FileStream fs = new FileStream(candidate, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
                        {
                            // 打开成功即认为可写
                        }
                    }
                    catch
                    {
                        candidate = "";
                    }
                }

                if (candidate.Length == 0)
                {
                    try
                    {
                        candidate = Path.Combine(Path.GetTempPath(), "JyRescue.log");
                    }
                    catch { candidate = ""; }
                }

                _path = candidate;

                Write("===== 启动 =====");
                WriteEnv();
            }
        }

        private static void WriteEnv()
        {
            try
            {
                Write("程序版本     : 1.3");
                Write("程序路径     : " + Safe(Application.ExecutablePath));
                Write("工作目录     : " + Safe(Environment.CurrentDirectory));
                Write("操作系统     : " + Safe(Environment.OSVersion.VersionString));
                Write("系统版本号   : " + Environment.OSVersion.Version.Major + "."
                                        + Environment.OSVersion.Version.Minor + " build "
                                        + Environment.OSVersion.Version.Build);
                Write("CLR 版本     : " + Safe(Environment.Version.ToString())
                      + "  (2.0.x=Win7 原生, 4.0.x=Win10 或装了 .NET4)");
                Write("位数         : " + (IntPtr.Size == 8 ? "64 位进程" : "32 位进程")
                      + (IsWow64() ? " [跑在 64 位系统的 WOW64 下]" : ""));
                Write("管理员权限   : " + (IsAdmin() ? "是" : "否(权限不足会限制大量功能)"));
                Write("当前用户     : " + Safe(Environment.UserName));
                Write("计算机名     : " + Safe(Environment.MachineName));
                Write("屏幕         : " + Native.GetSystemMetrics(Native.SM_CXSCREEN) + "x"
                                     + Native.GetSystemMetrics(Native.SM_CYSCREEN));
                Write("自身 PID     : " + JyEngine.SelfPid);
                WriteEnvSelfCheck();
                Write("========================================");
            }
            catch { }
        }

        /// <summary>关键结构体尺寸自检: 尺寸不对会导致 API 静默失败, 提前记进日志。</summary>
        private static void WriteEnvSelfCheck()
        {
            try
            {
                Write("结构体自检   : PROCESSENTRY32=" + Marshal.SizeOf(typeof(Native.PROCESSENTRY32))
                      + " THREADENTRY32=" + Marshal.SizeOf(typeof(Native.THREADENTRY32))
                      + " MONITORINFO=" + Marshal.SizeOf(typeof(Native.MONITORINFO))
                      + " RECT=" + Marshal.SizeOf(typeof(Native.RECT))
                      + " SHFILEINFO=" + Marshal.SizeOf(typeof(Native.SHFILEINFO)));
            }
            catch { }
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        private static extern bool IsWow64Process(IntPtr h, out bool wow);

        private static bool IsWow64()
        {
            try
            {
                bool w;
                if (IsWow64Process(System.Diagnostics.Process.GetCurrentProcess().Handle, out w)) return w;
            }
            catch { }
            return false;
        }

        public static bool IsAdmin()
        {
            try
            {
                System.Security.Principal.WindowsIdentity id =
                    System.Security.Principal.WindowsIdentity.GetCurrent();
                System.Security.Principal.WindowsPrincipal p =
                    new System.Security.Principal.WindowsPrincipal(id);
                return p.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
            }
            catch { return false; }
        }

        private static string Safe(string s)
        {
            return s == null ? "(null)" : s;
        }

        public static void Write(string message)
        {
            lock (_lock)
            {
                if (_failed || _path.Length == 0) return;
                try
                {
                    string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "  " + message + "\r\n";
                    File.AppendAllText(_path, line, Encoding.UTF8);
                }
                catch
                {
                    // 写一次失败就不再重试, 免得拖慢 UI
                    _failed = true;
                }
            }
        }

        public static void Info(string message)  { Write("[信息] " + message); }
        public static void Ok(string message)    { Write("[成功] " + message); }
        public static void Warn(string message)  { Write("[警告] " + message); }
        public static void Error(string message) { Write("[失败] " + message); }

        public static void Section(string title)
        {
            Write("---------- " + title + " ----------");
        }

        /// <summary>打开日志所在文件夹(供排查用)。</summary>
        public static void RevealInExplorer()
        {
            try
            {
                if (_path.Length == 0) return;
                if (!File.Exists(_path))
                {
                    // 日志还没落盘, 打开目录即可
                    string d = Path.GetDirectoryName(_path);
                    if (!string.IsNullOrEmpty(d)) System.Diagnostics.Process.Start("explorer.exe", "\"" + d + "\"");
                    return;
                }
                System.Diagnostics.Process.Start("explorer.exe", "/select,\"" + _path + "\"");
            }
            catch { }
        }
    }
}

