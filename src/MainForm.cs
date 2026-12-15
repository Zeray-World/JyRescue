// ============================================================================
// MainForm.cs  --  主窗口
//
// 布局(小窗, 不显眼):
//   ┌──────────────────────────────┐
//   │ 优先级  极域:最低  本程序:高  │  <- 实时状态, 3 行
//   │ 全屏    未检测到 / 已遮挡     │
//   │ 键盘    前台属极域 / 已接管   │
//   ├──────────────────────────────┤
//   │ [冻结极域]                    │
//   │ [杀掉极域]                    │
//   │ [窗口置顶]                    │
//   │ [极域变无能]                  │
//   ├──────────────────────────────┤
//   │ 结果行(每个按钮点完写这里)    │
//   │ Alt+Home 隐藏/召唤   [日志]   │
//   └──────────────────────────────┘
//
// 目标: .NET 2.0 + C# 3 + Win7 SP1 32 位
// ============================================================================
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

namespace JyRescue
{
    internal class MainForm : Form
    {
        // ---------- 控件 ----------
        private Label  _lblPrioJy;
        private Label  _lblPrioMe;
        private Label  _lblFs;
        private Label  _lblKb;
        private Button _btnFreeze;
        private Button _btnKill;
        private Button _btnTop;
        private Button _btnNeutral;
        private Label  _lblResult;
        private Label  _lblHint;
        private LinkLabel _lnkLog;
        private Button _btnTest;
        private Button _btnDiag;

        // ---------- 状态 ----------
        private KeyGuard _guard;
        private Timer    _poll;
        private Timer    _guardTimer;
        private bool     _frozen     = false;
        private bool     _neutral    = false;
        private bool     _topmost    = false;
        private int      _iconicRevives = 0;
        private bool     _reallyExit = false;
        private int      _fsHits     = 0;
        private DateTime _lastToggle = DateTime.MinValue;
        private List<JyProcess> _jy  = new List<JyProcess>();
        private bool     _hotkeyOk   = false;
        private ProbeResult _lastProbe;

        private const int HOTKEY_ID = 0xB001;

        // 单实例: 第二个实例通过这个事件请已有实例现身
        private System.Threading.EventWaitHandle _showMe;
        private System.Threading.Thread _showMeThread;
        private volatile bool _showMeStop = false;

        /// <summary>收到"请现身"信号时, 由后台线程投递到 UI 线程。</summary>
        private void StartShowMeListener()
        {
            try
            {
                _showMe = new System.Threading.EventWaitHandle(
                    false, System.Threading.EventResetMode.AutoReset, "JyRescue_ShowMe_v1");
            }
            catch (Exception ex)
            {
                Log.Warn("创建唤出事件失败: " + ex.Message);
                return;
            }

            _showMeThread = new System.Threading.Thread(delegate()
            {
                while (!_showMeStop)
                {
                    try
                    {
                        if (_showMe.WaitOne(500))
                        {
                            if (_showMeStop) return;
                            try
                            {
                                this.BeginInvoke((MethodInvoker)delegate
                                {
                                    if (!Visible) ToggleVisible();
                                    else ForceForeground();
                                    Log.Info("收到第二个实例的唤出请求, 已现身");
                                });
                            }
                            catch { }
                        }
                    }
                    catch { return; }
                }
            });
            _showMeThread.IsBackground = true;
            _showMeThread.Start();
            Log.Info("单实例唤出监听已启动");
        }

        public MainForm()
        {
            Log.Section("初始化");
            BuildUi();
            LoadDisguise();

            JyEngine.EnableDebugPrivilege();
            Log.Info("已尝试提升 SeDebugPrivilege");

            bool boosted = JyEngine.BoostSelf();
            Log.Ok("自身优先级提权: " + (boosted ? "成功" : "失败(降级后仍可用)"));

            // 键盘守卫
            _guard = new KeyGuard();
            _guard.ToggleRequested += delegate { SafeToggle(); };
            _guard.ComboHandled += delegate(object s, string msg)
            {
                SetResult(msg, true);
                Log.Info("[键盘] " + msg);
            };
            bool hookOk = _guard.Install();
            Log.Info("键盘钩子: " + (hookOk ? "安装成功" : "安装失败(Alt+Home 将依赖备用热键)"));

            // 备用全局热键
            try
            {
                _hotkeyOk = Native.RegisterHotKey(this.Handle, HOTKEY_ID,
                    Native.MOD_ALT | Native.MOD_NOREPEAT, Native.VK_HOME_VAL);
            }
            catch { _hotkeyOk = false; }
            Log.Info("备用热键 Alt+Home: " + (_hotkeyOk ? "注册成功" : "注册失败(可能被占用)"));

            _poll = new Timer();
            _poll.Interval = 1500;
            _poll.Tick += delegate { Poll(); };
            _poll.Start();

            // 独立的置顶守护定时器: 80ms 一轮, 只做"检查+纠正"这一件轻量事。
            // 不进 Poll, 因为 Poll 要全量扫描进程, 在低配机上很慢。
            // 这是"兜底", 真正的主力是下面的 WinEvent 事件钩子。
            _guardTimer = new Timer();
            _guardTimer.Interval = 80;
            _guardTimer.Tick += delegate { EnsureTopmostAlive(); };
            _guardTimer.Start();
            Log.Info("置顶守护: 已启用 80ms 轮询 + 事件钩子双通道");

            // 事件驱动: 只要别的窗口抢到前台 / 刚从最小化恢复, 立刻收到回调。
            // 比轮询快得多(毫秒级响应), 这才是能压住高频抢占的关键。
            InstallWinEventHooks();

            RefreshList();
            Log.Info("首次扫描: 发现极域进程 " + _jy.Count + " 个");
            for (int i = 0; i < _jy.Count; i++)
                Log.Info("  -> PID=" + _jy[i].Pid + " " + _jy[i].Name + " | " + _jy[i].Path);

            if (_jy.Count > 0)
            {
                int n = JyEngine.DownThrottleAll(_jy);
                string raw1, raw2;
                PrioState st = Prober.ReadPriority(_jy[0].Pid, out raw1);
                PrioState me = Prober.ReadSelfPriority(out raw2);
                Log.Ok("降优先级请求成功 " + n + " 个; 实况 极域=" + Prober.PrioName(st)
                       + " 本程序=" + Prober.PrioName(me));
                SetResult("已发现极域 " + _jy.Count + " 个, 已降为最低优先级", true);
            }
            else
            {
                SetResult("未发现极域进程(仍可随时操作)", false);
            }

            StartShowMeListener();
            Poll();

            // 启动即置顶。
            // 必须放在 Show/句柄创建之后, 否则 SetWindowPos 拿不到有效的 HWND。
            // 用 BeginInvoke 推到消息循环里, 等窗口真正可见后再设, 最可靠。
            try
            {
                this.BeginInvoke((MethodInvoker)delegate { AutoTopmostOnStart(); });
            }
            catch
            {
                // 极端情况下 BeginInvoke 不可用, 直接同步调一次
                AutoTopmostOnStart();
            }
        }

        /// <summary>
        /// 启动时把窗口设成置顶。
        /// 逻辑: 以实况为准, 设置后读回校验, 并把 _topmost / 按钮文字同步成实际状态。
        /// 失败就如实退回"窗口置顶", 不让界面撒谎。
        /// </summary>
        private void AutoTopmostOnStart()
        {
            try
            {
                Native.SetWindowPos(this.Handle, Native.HWND_TOPMOST, 0, 0, 0, 0,
                    Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);

                int ex = Native.GetWindowLong(this.Handle, Native.GWL_EXSTYLE);
                bool actual = (ex & Native.WS_EX_TOPMOST) != 0;

                _topmost = actual;
                if (_btnTop != null)
                    _btnTop.Text = actual ? "取消置顶" : "窗口置顶";

                if (actual)
                    Log.Ok("启动自动置顶: 成功 (WS_EX_TOPMOST=True)");
                else
                    Log.Warn("启动自动置顶失败, 按钮已退回「窗口置顶」");
            }
            catch (Exception ex)
            {
                Log.Error("启动自动置顶异常: " + ex.Message);
            }
        }

        // ================================================================
        // UI
        // ================================================================
        private void BuildUi()
        {
            SuspendLayout();

            Text            = "Windows 资源管理器";
            ClientSize      = new Size(340, 340);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox     = false;
            MinimizeBox     = true;
            StartPosition   = FormStartPosition.Manual;
            AutoScaleMode   = AutoScaleMode.Font;
            Font            = new Font("Microsoft Sans Serif", 8.5f);
            KeyPreview      = true;
            ShowInTaskbar   = true;

            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            Location = new Point(wa.Right - Width - 12, wa.Bottom - Height - 12);

            int x = 8, w = ClientSize.Width - 16;
            int y = 6;

            // ---- 左上角署名(两行) ----
            Label lblBy = new Label();
            lblBy.AutoSize = false;
            lblBy.Location = new Point(x, y);
            lblBy.Size = new Size(w, 13);
            lblBy.TextAlign = ContentAlignment.MiddleLeft;
            lblBy.Font = new Font("Microsoft Sans Serif", 7.5f, FontStyle.Bold);
            lblBy.ForeColor = Color.FromArgb(90, 100, 115);
            lblBy.Text = "Zeray制作 仅做研究测试 —— 好好学习天天向上";
            Controls.Add(lblBy);
            y += 13;

            Label lblCompat = new Label();
            lblCompat.AutoSize = false;
            lblCompat.Location = new Point(x, y);
            lblCompat.Size = new Size(w, 12);
            lblCompat.TextAlign = ContentAlignment.MiddleLeft;
            lblCompat.Font = new Font("Microsoft Sans Serif", 7f);
            lblCompat.ForeColor = Color.FromArgb(150, 158, 170);
            lblCompat.Text = "兼容 Win7 64/32 · Win10";
            Controls.Add(lblCompat);
            y += 15;

            // 细分隔线
            Panel sep = new Panel();
            sep.Location = new Point(x, y - 2);
            sep.Size = new Size(w, 1);
            sep.BackColor = Color.FromArgb(228, 232, 240);
            Controls.Add(sep);
            y += 4;

            // ---- 状态区 ----
            _lblPrioJy = MakeLabel(x, y, w, "优先级  极域: 检测中…", Color.FromArgb(30, 30, 30));
            y += 15;
            _lblPrioMe = MakeLabel(x, y, w, "        本程序: 检测中…", Color.FromArgb(30, 30, 30));
            y += 15;
            _lblFs = MakeLabel(x, y, w, "全屏    检测中…", Color.FromArgb(30, 30, 30));
            y += 15;
            _lblKb = MakeLabel(x, y, w, "键盘    检测中…", Color.FromArgb(30, 30, 30));
            y += 18;

            // ---- 按钮区 ----
            int bh = 28, gap = 5;
            _btnFreeze = MakeButton("冻结极域", x, y, w, bh);
            _btnFreeze.Click += delegate { DoFreeze(); };
            y += bh + gap;

            _btnKill = MakeButton("杀掉极域", x, y, w, bh);
            _btnKill.Click += delegate { DoKill(); };
            y += bh + gap;

            _btnTop = MakeButton("取消置顶", x, y, w, bh);
            _btnTop.Click += delegate { DoTopmost(); };
            y += bh + gap;

            _btnNeutral = MakeButton("极域变无能", x, y, w, bh);
            _btnNeutral.Click += delegate { DoNeutral(); };
            y += bh + gap;

            // 一行两个小按钮: 叉键检测 / 一键盘查
            int halfW = (w - 6) / 2;
            int smallH = 24;
            _btnTest = MakeButton("叉键检测", x, y, halfW, smallH);
            _btnTest.Font = new Font("Microsoft Sans Serif", 8f);
            _btnTest.Click += delegate { DoKeyTest(); };

            _btnDiag = MakeButton("一键诊断", x + halfW + 6, y, halfW, smallH);
            _btnDiag.Font = new Font("Microsoft Sans Serif", 8f);
            _btnDiag.Click += delegate { DoDiag(); };
            y += smallH + 6;

            // ---- 结果行 ----
            _lblResult = MakeLabel(x, y, w, "就绪", Color.FromArgb(20, 60, 120));
            _lblResult.Font = new Font("Microsoft Sans Serif", 8.5f, FontStyle.Bold);
            _lblResult.Size = new Size(w, 30);
            y += 30;

            // ---- 底部 ----
            _lblHint = MakeLabel(x, y, w - 46, "Alt+Home 隐藏 / 召唤", Color.Gray);
            _lblHint.Font = new Font("Microsoft Sans Serif", 7.5f);

            _lnkLog = new LinkLabel();
            _lnkLog.Text = "日志";
            _lnkLog.AutoSize = false;
            _lnkLog.Location = new Point(x + w - 42, y - 1);
            _lnkLog.Size = new Size(42, 14);
            _lnkLog.Font = new Font("Microsoft Sans Serif", 7.5f);
            _lnkLog.TextAlign = ContentAlignment.MiddleRight;
            _lnkLog.LinkClicked += delegate { Log.RevealInExplorer(); };
            Controls.Add(_lnkLog);

            ResumeLayout(false);
        }

        private Label MakeLabel(int x, int y, int w, string text, Color c)
        {
            Label l = new Label();
            l.AutoSize = false;
            l.Location = new Point(x, y);
            l.Size = new Size(w, 15);
            l.TextAlign = ContentAlignment.MiddleLeft;
            l.ForeColor = c;
            l.Text = text;
            Controls.Add(l);
            return l;
        }

        private Button MakeButton(string text, int x, int y, int w, int h)
        {
            Button b = new Button();
            b.Text = text;
            b.Location = new Point(x, y);
            b.Size = new Size(w, h);
            b.FlatStyle = FlatStyle.System;
            b.UseVisualStyleBackColor = true;
            Controls.Add(b);
            return b;
        }

        private void LoadDisguise()
        {
            string winDir = Environment.GetEnvironmentVariable("windir");
            if (string.IsNullOrEmpty(winDir))
                winDir = Path.Combine(Path.GetPathRoot(Environment.SystemDirectory), "Windows");
            string explorer = Path.Combine(winDir, "explorer.exe");

            string title = "";
            try
            {
                if (File.Exists(explorer))
                {
                    FileVersionInfo vi = FileVersionInfo.GetVersionInfo(explorer);
                    if (vi.FileDescription != null && vi.FileDescription.Trim().Length > 0)
                        title = vi.FileDescription.Trim();
                }
            }
            catch (Exception ex) { Log.Warn("读 explorer.exe 版本信息失败: " + ex.Message); }
            if (title.Length == 0) title = FallbackExplorerName();
            Text = title;
            Log.Info("伪装标题: " + title);

            try
            {
                Icon big = GetShellIcon(explorer, true);
                if (big != null) this.Icon = big;
            }
            catch (Exception ex) { Log.Warn("取图标失败: " + ex.Message); }
        }

        private static string FallbackExplorerName()
        {
            try
            {
                int lang = System.Globalization.CultureInfo.InstalledUICulture.LCID;
                if (lang == 0x0804 || lang == 0x0404 || lang == 0x0C04) return "Windows 资源管理器";
                if (lang == 0x0411) return "Windows エクスプローラー";
            }
            catch { }
            return "Windows Explorer";
        }

        private static Icon GetShellIcon(string path, bool large)
        {
            try
            {
                Native.SHFILEINFO info = new Native.SHFILEINFO();
                uint flags = Native.SHGFI_ICON | (large ? Native.SHGFI_LARGEICON : Native.SHGFI_SMALLICON);
                IntPtr r = Native.SHGetFileInfo(path, 0, ref info,
                    (uint)System.Runtime.InteropServices.Marshal.SizeOf(typeof(Native.SHFILEINFO)), flags);
                if (r == IntPtr.Zero || info.hIcon == IntPtr.Zero) return null;
                Icon ic = (Icon)Icon.FromHandle(info.hIcon).Clone();
                Native.DestroyIcon(info.hIcon);
                return ic;
            }
            catch { return null; }
        }

        // ================================================================
        // 快捷键与显示
        // ================================================================
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == Native.WM_HOTKEY && m.WParam.ToInt32() == HOTKEY_ID)
            {
                SafeToggle();
                return;
            }
            base.WndProc(ref m);
        }

        private void SafeToggle()
        {
            DateTime now = DateTime.Now;
            if ((now - _lastToggle).TotalMilliseconds < 500) return;
            _lastToggle = now;
            ToggleVisible();
        }

        private void ToggleVisible()
        {
            try
            {
                if (Visible && !IsDisposed)
                {
                    Hide();
                    ShowInTaskbar = false;
                    Log.Info("窗口已隐藏 (Alt+Home 可再召唤)");
                }
                else
                {
                    ShowInTaskbar = true;
                    Show();
                    WindowState = FormWindowState.Normal;
                    BringToFront();
                    Activate();
                    ForceForeground();

                    // 实测: Hide() 会让 WS_EX_TOPMOST 丢失(True -> False)。
                    // 所以召唤回来后必须按 _topmost(用户当初的意图)重新置顶,
                    // 否则按钮显示"取消置顶"但窗口其实没置顶 —— 状态与实况不符。
                    if (_topmost)
                    {
                        Native.SetWindowPos(this.Handle, Native.HWND_TOPMOST, 0, 0, 0, 0,
                            Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
                        int ex = Native.GetWindowLong(this.Handle, Native.GWL_EXSTYLE);
                        bool nowTop = (ex & Native.WS_EX_TOPMOST) != 0;
                        if (nowTop)
                        {
                            Log.Info("召唤后已恢复置顶");
                        }
                        else
                        {
                            // 恢复不了就如实反映, 不让按钮撒谎
                            _topmost = false;
                            _btnTop.Text = "窗口置顶";
                            Log.Warn("召唤后置顶未能恢复, 已把按钮改回'窗口置顶'");
                        }
                    }

                    Log.Info("窗口已召唤到前台");
                    Poll();
                }
            }
            catch (Exception ex) { Log.Error("切换显示失败: " + ex.Message); }
        }

        private void ForceForeground()
        {
            try
            {
                IntPtr me = this.Handle;
                IntPtr fg = Native.GetForegroundWindow();
                uint dummyPid;
                uint tidFg = Native.GetWindowThreadProcessId(fg, out dummyPid);
                uint tidMe = Native.GetCurrentThreadId();
                if (tidFg != tidMe)
                {
                    Native.AttachThreadInput(tidFg, tidMe, true);
                    Native.SetForegroundWindow(me);
                    Native.BringWindowToTop(me);
                    Native.AttachThreadInput(tidFg, tidMe, false);
                }
                else
                {
                    Native.SetForegroundWindow(me);
                }
                Native.SetWindowPos(me, Native.HWND_TOPMOST, 0, 0, 0, 0,
                    Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
            }
            catch { }
        }

        // ================================================================
        // 轮询: 刷新状态行 + 保守全屏自动弹出
        // ================================================================
        private void Poll()
        {
            try
            {
                RefreshList();

                // 置顶守护已经从 Poll 里拆出去, 由独立的 _guardTimer 高频驱动。
                // 原因: 守护需要"毫秒级"响应(别的程序 800ms 抢一次, Win+D 也是瞬间
                // 把窗口收起), 而全量扫描(EnumWindows + 每进程 OpenProcess 取路径)
                // 在 1.92G 的低配机上要几十上百毫秒。两者绑在一个定时器里只能取折中,
                // 结果就是守护慢半拍、一直被压。拆开后各跑各的频率。

                // 降优先级: 不能因为 _frozen 就停。
                // 原因: (1) 冻结可能只成功了一部分, 没挂起的进程仍需压制;
                //       (2) 极域守护进程可能在冻结期间拉起新进程, 新进程是 Normal 优先级,
                //           若此时跳过, 新进程将永远不受控。
                // 对已挂起的进程调 SetPriorityClass 无副作用(挂起进程的优先级读不到时
                // OpenProcess 失败, SetPriority 返回 false, 不影响其他进程)。
                if (_jy.Count > 0) JyEngine.DownThrottleAll(_jy);

                ProbeResult pr = Prober.Probe(_jy, _guard != null && _guard.Installed);
                _lastProbe = pr;
                UpdateStatusUi(pr);

                if (pr.JyFullscreen)
                {
                    _fsHits++;
                    if (_fsHits >= 2 && !Visible)
                    {
                        _fsHits = 0;
                        ShowInTaskbar = true;
                        Show();
                        WindowState = FormWindowState.Normal;
                        ForceForeground();

                        // 同 ToggleVisible: Show() 之后置顶属性是丢的, 要按 _topmost 恢复
                        if (_topmost)
                        {
                            Native.SetWindowPos(this.Handle, Native.HWND_TOPMOST, 0, 0, 0, 0,
                                Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
                            int ex = Native.GetWindowLong(this.Handle, Native.GWL_EXSTYLE);
                            if ((ex & Native.WS_EX_TOPMOST) == 0)
                            {
                                _topmost = false;
                                _btnTop.Text = "窗口置顶";
                                Log.Warn("自动弹出后置顶未能恢复, 已改回'窗口置顶'");
                            }
                        }

                        SetResult("检测到全屏遮挡, 已自动弹出", true);
                        Log.Info("自动弹出: " + pr.FullscreenDetail);
                    }
                }
                else
                {
                    _fsHits = 0;
                }
            }
            catch (Exception ex)
            {
                Log.Error("轮询异常: " + ex.Message);
            }
        }

        /// <summary>
        /// 置顶守护。
        ///
        /// 实测结论(Windows 10/11):
        ///   Win+D 会把"置顶"窗口直接最小化 —— 置顶属性还在(WS_EX_TOPMOST 仍为 True),
        ///   但窗口 iconic=True, 屏幕上就看不见了。
        ///   WS_EX_TOOLWINDOW 也不能豁免(实测同样被最小化)。
        ///   唯一有效办法: 每轮检查, 发现被最小化就还原 + 重新置顶。
        ///
        /// 也就是说 Win+D 是"显示桌面"语义, 它不看你是否置顶, 只把可见窗口收起来。
        /// 这不是 Win11 独有的行为, Win7 上同样是这个机制 —— 只是一般人没注意
        /// "置顶窗口被 Win+D 藏起来后, 再按一次 Win+D 就回来了"。
        /// 本守护让窗口在被收起后自动回来。
        /// </summary>
        private void EnsureTopmostAlive()
        {
            if (!_topmost) return;
            if (!Visible) return;                       // 自己隐藏的不算
            if (IsDisposed) return;
            try
            {
                IntPtr h = this.Handle;
                if (h == IntPtr.Zero) return;

                bool revived = false;

                if (Native.IsIconic(h))
                {
                    // 置顶模式下窗口被最小化就还原。
                    // 无法可靠区分"Win+D 收起"和"用户点最小化按钮" —— 两者都只是
                    // IsIconic 变 true, 没有稳定的API能分辨。所以策略是:
                    // 置顶 = 用户要求窗口持续可见, 一律还原; 真想最小化就先取消置顶。
                    Native.ShowWindow(h, Native.SW_RESTORE);
                    revived = true;
                    _iconicRevives++;
                }

                // 关键改动: 每轮都无条件重设置顶, 不再"检测到丢失才设"。
                // 原因: 别的程序可能在我们判断完、还没设的间隙又抢上去 —— 只检查
                // 不重设就会漏。每次 SetWindowPos 成本极低(两个系统调用), 80ms 一轮
                // 完全负担得起, 这样才能真正压住对方的高频抢占。
                Native.SetWindowPos(h, Native.HWND_TOPMOST, 0, 0, 0, 0,
                    Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);

                // 补一步 BringWindowToTop。
                // 原因: 同为 topmost 的窗口之间, 谁最后"提上来"谁在上。
                // 对方一般只做 SetWindowPos(TOPMOST), 我们再加 BringWindowToTop,
                // 在同一层级里靠"后手"赢 —— 这是关键的一步, 少了它就会被压。
                Native.BringWindowToTop(h);

                // 日志只记状态变化, 不能每 150ms 写一次(会拖慢磁盘、撑爆日志文件)
                if (revived)
                {
                    if (_iconicRevives <= 20 || _iconicRevives % 50 == 0)
                    {
                        Log.Info("置顶守护: 窗口被最小化, 已还原 (第 "
                                 + _iconicRevives + " 次)");
                    }
                }
            }
            catch { }
        }

        private void UpdateStatusUi(ProbeResult pr)
        {
            try
            {
                // ---- 优先级 ----
                if (pr.JyFound)
                {
                    _lblPrioJy.Text = "优先级  极域: " + Prober.PrioName(pr.JyPrio)
                                    + (pr.JyPrioOk ? "  ✔" : "  ✘");
                    _lblPrioJy.ForeColor = pr.JyPrioOk ? Color.FromArgb(0, 120, 0) : Color.FromArgb(170, 60, 0);
                }
                else if (JyEngine.LastScanFailed)
                {
                    // 扫描本身失败, 不能显示"未运行" —— 那是误导
                    _lblPrioJy.Text = "优先级  极域: 扫描失败";
                    _lblPrioJy.ForeColor = Color.FromArgb(200, 30, 30);
                }
                else
                {
                    _lblPrioJy.Text = "优先级  极域: 未运行";
                    _lblPrioJy.ForeColor = Color.Gray;
                }

                _lblPrioMe.Text = "        本程序: " + Prober.PrioName(pr.SelfPrio)
                                + (pr.SelfPrioOk ? "  ✔" : "  ✘");
                _lblPrioMe.ForeColor = pr.SelfPrioOk ? Color.FromArgb(0, 120, 0) : Color.FromArgb(170, 60, 0);

                // ---- 全屏 ----
                if (pr.JyFullscreen)
                {
                    _lblFs.Text = "全屏    极域已遮挡 (" + pr.FullscreenCount + " 个窗口)";
                    _lblFs.ForeColor = Color.FromArgb(180, 30, 30);
                }
                else
                {
                    _lblFs.Text = "全屏    未遮挡";
                    _lblFs.ForeColor = Color.FromArgb(0, 120, 0);
                }

                // ---- 键盘 ----
                string kb;
                if (pr.ForegroundIsJy)
                {
                    kb = "键盘    前台属极域(" + pr.ForegroundProc + ")";
                    _lblKb.ForeColor = Color.FromArgb(180, 30, 30);
                }
                else
                {
                    kb = "键盘    前台属 " + Truncate(pr.ForegroundProc, 14);
                    _lblKb.ForeColor = Color.FromArgb(0, 120, 0);
                }
                if (pr.HookInstalled)
                    kb += pr.HookFiring ? " · 钩子活跃" : " · 钩子待命";
                else
                    kb += " · 钩子未装";
                _lblKb.Text = kb;

                // 状态变化写日志(仅在变化时, 避免刷屏)
                LogProbeChange(pr);
            }
            catch { }
        }

        private string _lastProbeSig = "";
        private void LogProbeChange(ProbeResult pr)
        {
            string sig = pr.JyFound + "|" + pr.JyPrio + "|" + pr.SelfPrio + "|" + pr.JyFullscreen
                       + "|" + pr.ForegroundIsJy + "|" + pr.FullscreenCount + "|" + pr.ForegroundProc;
            if (sig == _lastProbeSig) return;
            _lastProbeSig = sig;

            Log.Info("状态变更: 极域进程=" + pr.JyCount
                     + " 极域优先级=" + Prober.PrioName(pr.JyPrio) + "(" + pr.JyPrioRaw + ")"
                     + " 本程序优先级=" + Prober.PrioName(pr.SelfPrio) + "(" + pr.SelfPrioRaw + ")"
                     + " 全屏=" + pr.JyFullscreen + "[" + pr.FullscreenDetail + "]"
                     + " 前台=" + pr.ForegroundProc + " 前台属极域=" + pr.ForegroundIsJy);
        }

        private static string Truncate(string s, int n)
        {
            if (string.IsNullOrEmpty(s)) return "(无)";
            return s.Length <= n ? s : s.Substring(0, n) + "…";
        }

        private void RefreshList()
        {
            try { _jy = JyEngine.FindAll(); }
            catch (Exception ex)
            {
                Log.Error("扫描极域进程异常: " + ex.Message);
                _jy = new List<JyProcess>();
            }
        }

        private void SetResult(string text, bool ok)
        {
            try
            {
                if (_lblResult == null || _lblResult.IsDisposed) return;
                _lblResult.Text = text;
                _lblResult.ForeColor = ok ? Color.FromArgb(0, 110, 0) : Color.FromArgb(175, 40, 40);
            }
            catch { }
        }

        /// <summary>
        /// 每次动作前把本窗口抢回前台。
        /// 原因: 冻结/无能 会调 Desktop.Toggle() 模拟 Win+D, 那会把焦点交给桌面,
        /// 后续按钮点击就落空了 —— 这是实测踩到的坑。
        /// </summary>
        private void EnsureForegroundForAction(string action)
        {
            try
            {
                if (!Visible) Show();
                ShowInTaskbar = true;
                WindowState = FormWindowState.Normal;
                BringToFront();
                Activate();
                ForceForeground();
                Log.Info("动作前抢前台: " + action);
            }
            catch { }
        }

        // ================================================================
        // 功能: 冻结
        // ================================================================
        private void DoFreeze()
        {
            Log.Section("点击 [冻结极域]");
            EnsureForegroundForAction("冻结");
            RefreshList();

            if (_jy.Count == 0)
            {
                SetResult("失败: 没找到极域进程", false);
                Log.Error("冻结中止: 未发现极域进程");
                return;
            }

            if (!_frozen)
            {
                int ok = 0, fail = 0;
                string failReason = "";
                for (int i = 0; i < _jy.Count; i++)
                {
                    JyEngine.SetPriority(_jy[i].Pid, Native.IDLE_PRIORITY_CLASS);
                    bool r = JyEngine.SuspendProcess(_jy[i].Pid);
                    if (r) { ok++; Log.Ok("已挂起 PID=" + _jy[i].Pid + " " + _jy[i].Name); }
                    else
                    {
                        fail++;
                        failReason = "OpenProcess/NtSuspendProcess 被拒(多为驱动保护或权限不足)";
                        Log.Error("挂起失败 PID=" + _jy[i].Pid + " " + _jy[i].Name + ": " + failReason);
                    }
                }

                // 冻结后立刻让窗口让位。
                // 用超时版: 挂起后的进程会让 SetWindowPos 长时间阻塞(实测卡 74 秒),
                // 绝不能拖住 UI 线程。
                bool moved1;
                int moved = Desktop.MinimizeOverlaysWithTimeout(null, 2500, out moved1);
                Desktop.Toggle();
                Log.Info("冻结后遮罩让位: 移动 " + moved + " 个全屏窗口"
                         + (moved1 ? "" : " (超时, 已放后台继续)"));

                _frozen = ok > 0;
                _btnFreeze.Text = _frozen ? "解冻极域" : "冻结极域";
                if (_frozen)
                {
                    SetResult("冻结成功 " + ok + " 个" + (fail > 0 ? ", 失败 " + fail : "")
                              + " · 教师端仍见在线", true);
                }
                else
                {
                    SetResult("冻结失败: " + failReason, false);
                }
            }
            else
            {
                int ok = 0;
                for (int i = 0; i < _jy.Count; i++)
                {
                    if (JyEngine.ResumeProcess(_jy[i].Pid)) { ok++; Log.Ok("已恢复 PID=" + _jy[i].Pid); }
                    else Log.Error("恢复失败 PID=" + _jy[i].Pid);
                }
                _frozen = false;
                _btnFreeze.Text = "冻结极域";
                SetResult(ok > 0 ? ("已解冻 " + ok + " 个进程") : "解冻失败: 进程可能已退出", ok > 0);
            }
            Poll();
        }

        // ================================================================
        // 功能: 终止
        // ================================================================
        private void DoKill()
        {
            Log.Section("点击 [杀掉极域]");
            EnsureForegroundForAction("杀掉");
            RefreshList();

            if (_jy.Count == 0)
            {
                SetResult("失败: 没找到极域进程", false);
                Log.Error("终止中止: 未发现极域进程");
                return;
            }

            if (_frozen)
            {
                for (int i = 0; i < _jy.Count; i++) JyEngine.ResumeProcess(_jy[i].Pid);
                _frozen = false;
                _btnFreeze.Text = "冻结极域";
                Log.Info("终止前先解冻全部进程");
            }

            int ok = 0;
            string lastNote = "";
            int failedPid = 0;
            for (int i = 0; i < _jy.Count; i++)
            {
                string note;
                bool r = JyEngine.Kill(_jy[i].Pid, out note);
                if (r) { ok++; Log.Ok("终止成功 PID=" + _jy[i].Pid + " " + _jy[i].Name + " 手段=" + note); }
                else { failedPid = _jy[i].Pid; Log.Error("终止失败 PID=" + _jy[i].Pid + " " + _jy[i].Name + ": " + note); }
                lastNote = note;
            }

            // 第二重: taskkill /f /t 连子进程一起杀
            // 借鉴逆向分析里的做法 —— 极域常有守护子进程, 单杀父进程会留下它继续锁屏
            string treeDetail;
            int treeN = JyEngine.KillTreeByNames(_jy, out treeDetail);
            if (treeDetail.Length > 0)
                Log.Info("taskkill /f /t 加固: " + treeDetail);

            string svc = JyEngine.StopServices();
            if (svc.Length > 0) Log.Info("已停止服务: " + svc);
            else Log.Info("无相关服务可停(或 sc 调用失败)");

            bool movedOk;
            int moved = Desktop.MinimizeOverlaysWithTimeout(null, 2000, out movedOk);
            Log.Info("遮罩让位: 移动 " + moved + " 个全屏窗口" + (movedOk ? "" : " (超时, 后台继续)"));

            // 结果复核: 真的没了吗
            int remain = JyEngine.FindAll().Count;
            Log.Info("终止后复核: 剩余极域进程 " + remain + " 个");

            if (remain == 0)
                SetResult("已清除全部极域进程 (手段: " + lastNote + ")", true);
            else if (ok > 0 || treeN > 0)
                SetResult("部分成功, 仍剩 " + remain + " 个 (方法: " + lastNote + ")", false);
            else
                SetResult("终止失败 PID=" + failedPid + ": " + lastNote, false);

            Poll();
        }

        // ================================================================
        // 功能: 置顶
        // ================================================================
        private void DoTopmost()
        {
            Log.Section("点击 [窗口置顶]");
            try
            {
                // 目标状态 = 当前实况取反。不要用 _topmost 取反 ——
                // _topmost 是我们记忆的值, 一旦上次设置失败它就和实况脱节,
                // 用它对取反会出现"点两次才生效""点置顶反而取消"。
                // 以 GetWindowLong 的实况为唯一依据。
                int exNow = Native.GetWindowLong(this.Handle, Native.GWL_EXSTYLE);
                bool currently = (exNow & Native.WS_EX_TOPMOST) != 0;
                bool want = !currently;

                TopMost = want;
                bool r = Native.SetWindowPos(this.Handle,
                    want ? Native.HWND_TOPMOST : Native.HWND_NOTOPMOST,
                    0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE);

                int ex = Native.GetWindowLong(this.Handle, Native.GWL_EXSTYLE);
                bool actual = (ex & Native.WS_EX_TOPMOST) != 0;

                // 关键: _topmost 必须按实况回写, 不能按"我想要什么"回写。
                // 这样即使这次失败, 下次点击仍能基于正确状态计算。
                _topmost = actual;
                _btnTop.Text = actual ? "取消置顶" : "窗口置顶";

                if (r && actual == want)
                {
                    SetResult(actual ? "本窗口已置顶 ✔" : "本窗口已取消置顶 ✔", true);
                    Log.Ok("置顶切换成功, 实况 WS_EX_TOPMOST=" + actual);
                }
                else
                {
                    SetResult("置顶切换失败: SetWindowPos=" + r + " 实况=" + actual, false);
                    Log.Error("置顶失败 SetWindowPos=" + r + " 期望=" + want + " 实况=" + actual);
                }
            }
            catch (Exception ex)
            {
                // 异常时同样按实况回写, 避免状态卡住
                try
                {
                    int exNow = Native.GetWindowLong(this.Handle, Native.GWL_EXSTYLE);
                    _topmost = (exNow & Native.WS_EX_TOPMOST) != 0;
                    _btnTop.Text = _topmost ? "取消置顶" : "窗口置顶";
                }
                catch { }
                SetResult("置顶失败: " + ex.Message, false);
                Log.Error("置顶异常: " + ex.Message);
            }
        }

        // ================================================================
        // 功能: 极域变无能
        // ================================================================
        private void DoNeutral()
        {
            Log.Section("点击 [极域变无能]");
            EnsureForegroundForAction("变无能");
            RefreshList();

            if (!_neutral)
            {
                _neutral = true;
                if (_guard != null) _guard.NeutralizeKeys = true;

                int stripped = Desktop.StripTopmost(_jy);
                int untop = JyEngine.UnTopmostAll(_jy);
                bool movedOk;
                int moved = Desktop.MinimizeOverlaysWithTimeout(null, 2000, out movedOk);
                Desktop.Toggle();

                _btnNeutral.Text = "恢复极域";

                if (_jy.Count == 0)
                {
                    SetResult("已开启键盘代管(极域未运行, 无窗口可处理)", true);
                    Log.Warn("无能模式: 极域未运行, 仅启用键盘代管");
                }
                else if (stripped > 0 || moved > 0)
                {
                    SetResult("已生效: 摘置顶 " + stripped + " 个, 遮罩让位 " + moved + " 个", true);
                    Log.Ok("无能模式生效: 摘置顶=" + stripped + " UnTopmost=" + untop + " 遮罩移动=" + moved);
                }
                else
                {
                    SetResult("部分生效: 未找到可摘的置顶窗口", false);
                    Log.Warn("无能模式: 未摘到置顶窗口(可能极域没有前台窗或无权限)");
                }
            }
            else
            {
                _neutral = false;
                if (_guard != null) _guard.NeutralizeKeys = false;
                _btnNeutral.Text = "极域变无能";
                SetResult("已恢复常规模式", true);
                Log.Info("无能模式已关闭");
            }
            Poll();
        }

        // ================================================================
        // 功能: 叉键检测
        // ================================================================
        private void DoKeyTest()
        {
            Log.Section("点击 [叉键检测]");
            SetResult("正在实测快捷键…", true);

            List<KeyTestItem> items = null;
            try
            {
                items = KeyTester.RunAll();
            }
            catch (Exception ex)
            {
                Log.Error("叉键检测异常: " + ex.Message);
                SetResult("叉键检测失败: " + ex.Message, false);
                return;
            }

            int pass = 0;
            for (int i = 0; i < items.Count; i++)
            {
                if (items[i].SeenByUs) pass++;
                Log.Info("[叉键] " + items[i].Name + " -> " + items[i].Note);
            }

            string summary = KeyTester.Summarize(items);
            Log.Ok("叉键汇总: " + summary);

            // 结合极域当前状态给参考结论
            bool winDok = false, altTabOk = false;
            for (int i = 0; i < items.Count; i++)
            {
                if (items[i].Name.StartsWith("Win+D")) winDok = items[i].SeenByUs;
                if (items[i].Name.StartsWith("Alt+Tab")) altTabOk = items[i].SeenByUs;
            }

            bool fs = _lastProbe != null && _lastProbe.JyFullscreen;
            bool jyFg = _lastProbe != null && _lastProbe.ForegroundIsJy;

            string verdict;
            if (pass == items.Count && (fs || jyFg))
                verdict = "注入键全通但极域正在拦截 → 极域多半按 INJECTED 标记放行, 真机手感以你实测为准";
            else if (pass == items.Count)
                verdict = "注入键全通, 且极域未在拦截 → 当前未锁键盘";
            else if (!winDok && altTabOk)
                verdict = "Win+D 被拦, Alt+Tab 通 → 黑名单式过滤, 用「极域变无能」代做";
            else if (!winDok && !altTabOk)
                verdict = "多个组合被拦 → 拦截面较大, 建议直接「杀掉极域」";
            else
                verdict = "部分组合被阻 → 用「极域变无能」代做被拦的组合";

            SetResult("叉键 " + pass + "/" + items.Count + " 通 · " + verdict, pass > 0);
            Log.Ok("叉键参考结论: " + verdict + " (极域全屏=" + fs + ", 前台属极域=" + jyFg + ")");
        }

        // ================================================================
        // 功能: 一键诊断(把环境与能力全写进日志, 方便远程排查)
        // ================================================================
        private void DoDiag()
        {
            Log.Section("一键诊断");
            RefreshList();

            Log.Info("极域进程数: " + _jy.Count);
            for (int i = 0; i < _jy.Count; i++)
            {
                string raw;
                PrioState st = Prober.ReadPriority(_jy[i].Pid, out raw);
                bool alive = JyEngine.ProcessAlive(_jy[i].Pid);
                Log.Info("  PID=" + _jy[i].Pid + " " + _jy[i].Name
                         + " | 存活=" + alive
                         + " | 优先级=" + Prober.PrioName(st) + "(" + raw + ")"
                         + " | 路径=" + _jy[i].Path);
            }

            string meRaw;
            PrioState me = Prober.ReadSelfPriority(out meRaw);
            Log.Info("本程序优先级: " + Prober.PrioName(me) + "(" + meRaw + ")");
            Log.Info("键盘钩子: " + (_guard != null && _guard.Installed ? "已装" : "未装"));
            Log.Info("备用热键: " + (_hotkeyOk ? "已注册" : "未注册"));
            Log.Info("无能模式: " + (_neutral ? "开" : "关") + " | 冻结状态: " + (_frozen ? "已冻结" : "未冻结"));

            ProbeResult pr = Prober.Probe(_jy, _guard != null && _guard.Installed);
            Log.Info("全屏判定: " + pr.JyFullscreen + " | " + pr.FullscreenDetail);
            Log.Info("键盘证据: " + pr.KeyboardEvidence);

            // 服务状态
            for (int i = 0; i < JyEngine.KnownServices.Length; i++)
            {
                string svc = JyEngine.KnownServices[i];
                bool ok = JyEngine.RunHidden("sc.exe", "query \"" + svc + "\"");
                Log.Info("服务 " + svc + ": " + (ok ? "存在" : "不存在/查询失败"));
            }

            Log.Info("日志文件: " + Log.FilePath);
            SetResult("诊断完成, 详情已写入日志", true);
            Log.RevealInExplorer();
        }

        // ---------- WinEvent 钩子 ----------
        private IntPtr _evtForeground = IntPtr.Zero;
        private IntPtr _evtShow = IntPtr.Zero;
        private IntPtr _evtMinEnd = IntPtr.Zero;
        private IntPtr _evtReorder = IntPtr.Zero;
        private Native.WinEventProc _evtProc;      // 必须保住引用, 否则被 GC 回收

        /// <summary>
        /// 装事件钩子: 前台切换 / 窗口显示 / 最小化结束。
        /// 目的是"事件一到立刻抢回置顶", 不依赖定时器轮询。
        /// WINEVENT_SKIPOWNPROCESS 排除了自己, 避免自触发死循环。
        /// </summary>
        private void InstallWinEventHooks()
        {
            try
            {
                _evtProc = new Native.WinEventProc(OnWinEvent);

                _evtForeground = Native.SetWinEventHook(
                    Native.EVENT_SYSTEM_FOREGROUND, Native.EVENT_SYSTEM_FOREGROUND,
                    IntPtr.Zero, _evtProc, 0, 0,
                    Native.WINEVENT_OUTOFCONTEXT | Native.WINEVENT_SKIPOWNPROCESS);

                _evtShow = Native.SetWinEventHook(
                    Native.EVENT_OBJECT_SHOW, Native.EVENT_OBJECT_SHOW,
                    IntPtr.Zero, _evtProc, 0, 0,
                    Native.WINEVENT_OUTOFCONTEXT | Native.WINEVENT_SKIPOWNPROCESS);

                _evtMinEnd = Native.SetWinEventHook(
                    Native.EVENT_SYSTEM_MINIMIZEEND, Native.EVENT_SYSTEM_MINIMIZEEND,
                    IntPtr.Zero, _evtProc, 0, 0,
                    Native.WINEVENT_OUTOFCONTEXT | Native.WINEVENT_SKIPOWNPROCESS);

                // EVENT_OBJECT_REORDER: Z 序变化事件。
                // 这是最精准的一个 —— 任何窗口"提到前面"都会触发它,
                // 比 FOREGROUND 更早更全面(对方只 BringWindowToTop 不改前台也能抓到)。
                _evtReorder = Native.SetWinEventHook(
                    Native.EVENT_OBJECT_REORDER, Native.EVENT_OBJECT_REORDER,
                    IntPtr.Zero, _evtProc, 0, 0,
                    Native.WINEVENT_OUTOFCONTEXT | Native.WINEVENT_SKIPOWNPROCESS);

                int ok = 0;
                if (_evtForeground != IntPtr.Zero) ok++;
                if (_evtShow != IntPtr.Zero) ok++;
                if (_evtMinEnd != IntPtr.Zero) ok++;
                if (_evtReorder != IntPtr.Zero) ok++;
                Log.Info("事件钩子: " + ok + "/4 安装成功"
                         + (ok > 0 ? " (前台/显示/最小化结束/Z序变化)" : " (失败, 仅靠轮询)"));
            }
            catch (Exception ex)
            {
                Log.Warn("事件钩子安装异常: " + ex.Message);
            }
        }

        /// <summary>
        /// 事件回调。注意: 这个回调在系统线程上跑, 不能直接操作 WinForms 控件,
        /// 所以只调 Native API(置顶/还原), 不碰 UI。
        /// </summary>
        private void OnWinEvent(IntPtr hook, uint eventType, IntPtr hwnd,
            int idObject, int idChild, uint thread, uint ms)
        {
            try
            {
                if (!_topmost) return;
                if (IsDisposed || !Visible) return;
                if (hwnd == IntPtr.Zero) return;

                // 只关心顶层窗口(过滤子控件产生的 SHOW 事件), 否则会刷屏
                if (idObject != 0) return;

                IntPtr root = Native.GetAncestor(hwnd, Native.GA_ROOT);
                if (root == IntPtr.Zero) root = hwnd;
                if (root == this.Handle) return;      // 自己触发的不处理

                // 立刻把窗口拉回置顶
                IntPtr h = this.Handle;
                if (h == IntPtr.Zero) return;

                if (Native.IsIconic(h))
                {
                    Native.ShowWindow(h, Native.SW_RESTORE);
                    _iconicRevives++;
                }
                Native.SetWindowPos(h, Native.HWND_TOPMOST, 0, 0, 0, 0,
                    Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
                Native.BringWindowToTop(h);   // 同层级靠后手赢

                _evtCounter++;
            }
            catch { }
        }

        private long _evtCounter = 0;

        // ================================================================
        // 收尾
        // ================================================================
        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!_reallyExit)
            {
                e.Cancel = true;
                ToggleVisible();
                return;
            }
            base.OnFormClosing(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Log.Info("程序退出");
                try { _showMeStop = true; } catch { }
                try { if (_showMe != null) _showMe.Set(); } catch { }
                try { if (_showMeThread != null) _showMeThread.Join(300); } catch { }
                try { if (_showMe != null) _showMe.Close(); } catch { }
                try { if (_evtForeground != IntPtr.Zero) Native.UnhookWinEvent(_evtForeground); } catch { }
                try { if (_evtShow != IntPtr.Zero) Native.UnhookWinEvent(_evtShow); } catch { }
                try { if (_evtMinEnd != IntPtr.Zero) Native.UnhookWinEvent(_evtMinEnd); } catch { }
                try { if (_evtReorder != IntPtr.Zero) Native.UnhookWinEvent(_evtReorder); } catch { }
                try { if (_guardTimer != null) { _guardTimer.Stop(); _guardTimer.Dispose(); } } catch { }
                try { if (_poll != null) { _poll.Stop(); _poll.Dispose(); } } catch { }
                try { if (_guard != null) _guard.Dispose(); } catch { }
                try { if (_hotkeyOk) Native.UnregisterHotKey(this.Handle, HOTKEY_ID); } catch { }
            }
            base.Dispose(disposing);
        }
    }
}












