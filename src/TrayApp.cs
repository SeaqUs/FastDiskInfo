// TrayApp.cs - 系统托盘宿主 / the system tray host
// 为什么需要它 / why this exists:
//   程序是常驻守护式使用的，用户需要一个随时可见、随时能改常驻盘清单的入口。托盘的右键菜单给出
//   「设置常驻盘 / 查看当前配置 / 退出托盘」，双击图标也能直接打开设置窗口。
//   The program runs as a resident daemon, so the user needs an always visible entry point for editing the persistent
//   volume list. The tray menu offers "settings", "show the current configuration" and "exit", and double clicking the
//   icon opens the settings window directly.
// 健壮性 / robustness:
//   1) 无交互式桌面会话（后台 / Session 0）时创建窗口会抛异常：捕获后打印「需要交互式桌面会话」并返回 64。
//      Without an interactive desktop session (background or session 0) creating a window throws: the exception is
//      caught, "an interactive desktop session is required" is printed and the exit code is 64.
//   2) 图标不依赖任何外部图片文件：全部由 TrayIconLogic 用 GDI+ 代码绘制（盘片 + 扫描弧，未配置时常驻盘时再叠一个
//      黄色警告三角），部署时不会因为缺文件而失败。每 2 秒复检一次状态（配置 + _state 目录），只有状态真的变了才换
//      图标，换下来的旧 Icon 立即 Dispose，避免 GDI 句柄泄漏。
//      The icon depends on no external image file: TrayIconLogic draws it with GDI+ (a platter plus a scan arc, with a
//      yellow warning triangle layered on top when no persistent volume is configured), so a missing file can never break
//      the deployment. The state (configuration plus the _state directory) is re-checked every two seconds and the icon
//      is swapped only when it really changed; the replaced Icon is disposed right away to avoid leaking GDI handles.
//   3) 退出时先把 NotifyIcon 置为不可见再 Dispose，避免通知区域里残留一个死图标。
//      On exit the NotifyIcon is made invisible before being disposed, so no dead icon is left in the notification area.
using System;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Windows.Forms;

namespace FastDiskInfo
{
    internal static class TrayApp
    {
        // 无交互式桌面会话时的退出码 / the exit code used when there is no interactive desktop session
        internal const int ExitNoDesktop = 64;

        // 无交互式桌面的标准提示：托盘与一体化模式共用同一条文案，避免两处写法漂移
        // the canonical "no interactive desktop" message, shared so the tray and the merged mode cannot drift apart
        internal const string NoDesktopMessage = "需要交互式桌面会话 / an interactive desktop session is required";

        // 消费一条待弹的通知请求（静态，便于自检直接驱动）：弹成功一次才删掉，并按 id 去重。
        // show 返回 false（例如 explorer 正在重启、图标还没注册好）时**保留**请求，下一次轮询再试；
        // 只有超过 NotifyBus 的过期上限才会被丢弃，避免一次失败就把提示吞掉。
        // Consumes one pending notification request; it is static so the self test can drive it directly. The request is
        // deleted only after the balloon was really shown, and duplicates are filtered by id. When show returns false (for
        // example explorer is restarting and the icon is not registered yet) the request is KEPT for the next tick and only
        // the age limit in NotifyBus eventually drops it, so a single failure never swallows the notification.
        internal static bool ConsumePendingNotification(string outRoot, Func<string, string, bool, bool> show, ref string lastId)
        {
            if (show == null || string.IsNullOrEmpty(outRoot)) return false;
            NotifyRequest req = NotifyBus.ReadRequest(outRoot);
            if (req == null) return false;

            // 过期请求：丢弃，不做任何提示（例如托盘在扫描结束很久之后才起来）
            // an expired request is dropped silently, for example when the tray only started long after the scan ended
            if (!NotifyBus.IsRequestFresh(req, DateTime.UtcNow))
            {
                NotifyBus.DeleteRequest(outRoot, req.Id);
                try { Log.Info("[tray] 丢弃过期的通知请求 / dropped an expired notification request: " + req.Id); } catch { }
                return false;
            }

            // 同一条请求只弹一次 / one request is shown exactly once
            if (!string.IsNullOrEmpty(lastId) && string.Equals(lastId, req.Id, StringComparison.Ordinal))
            {
                NotifyBus.DeleteRequest(outRoot, req.Id);
                return false;
            }

            bool warning = string.Equals(req.Level, "warning", StringComparison.OrdinalIgnoreCase);
            bool shown;
            try
            {
                shown = show(req.Title, req.Text, warning);
            }
            catch (Exception ex)
            {
                try { Log.Warn("[tray] 弹泡委托抛异常，请求保留待下次轮询 / the balloon delegate threw, keeping the request: " + ex.Message); } catch { }
                return false;
            }
            if (!shown) return false;   // 没弹成：留着下次再试 / not shown, retry on the next tick

            lastId = req.Id;
            NotifyBus.DeleteRequest(outRoot, req.Id);
            return true;
        }

        // 在当前线程上直接跑消息循环（供 --all 使用）：主线程必须是 UI 线程，扫描线程是另一个后台线程。        // 与 Run 的区别只在「谁来跑消息循环」：Run 另起一个 STA 线程并 join，RunInline 就地跑完（--tray 的行为不变）。
        // Runs the message loop on the calling thread, used by --all: the main thread becomes the UI thread while the scan
        // runs on its own background thread. The only difference from Run is who hosts the loop: Run starts an STA thread
        // and joins it, while RunInline blocks right here. The --tray behaviour is untouched.
        internal static int RunInline(string configPath, string outRoot, int uiBlockMs, string stateDir, int autoExitMs)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            using (var context = new TrayContext(configPath, outRoot, false))
            {
                // 测试钩子：进入消息循环后把 UI 线程卡住一段时间（0 = 不启用）
                // test hook: block the UI thread once the loop is running, 0 disables it
                if (uiBlockMs > 0) context.ScheduleUiBlock(uiBlockMs, stateDir);
                // 测试钩子：稍后自动走一次「退出托盘」（0 = 不启用），让自检不必靠人手点菜单
                // test hook: fire the tray exit a moment later, 0 disables it, so the self test never needs a human click
                if (autoExitMs > 0) context.ScheduleAutoExit(autoExitMs);
                Application.Run(context);
            }
            return 0;
        }

        // 入口：跑托盘消息循环并返回退出码 / entry point: run the tray message loop and return an exit code
        // openSettingsOnStart 为真时，图标起来之后再弹一次设置窗口（无参数启动就是这条路）
        // when openSettingsOnStart is true the settings window pops up right after the icon is up, which is what a
        // launch with no arguments does
        internal static int Run(Options opt, bool openSettingsOnStart)
        {
            try
            {
                return RunCore(opt, openSettingsOnStart);
            }
            catch (Exception ex)
            {
                ReportNoDesktop(ex);
                return ExitNoDesktop;
            }
        }

        // 打印「需要交互式桌面会话」并记日志 / print the "interactive desktop required" message and log it
        private static void ReportNoDesktop(Exception ex)
        {
            string message = NoDesktopMessage;
            if (ex != null) message = message + " (" + ex.GetType().Name + ": " + ex.Message + ")";
            try { Console.Error.WriteLine(message); } catch { }
            try { Log.Error("[tray] " + message); } catch { }
        }

        // 当前进程是否有交互式桌面 / whether this process has an interactive desktop
        internal static bool HasDesktop()
        {
            try
            {
                return Environment.UserInteractive;
            }
            catch
            {
                return false;
            }
        }

        private static int RunCore(Options opt, bool openSettingsOnStart)
        {
            if (opt == null) opt = new Options();

            try { Log.Init(Path.Combine(opt.OutRoot, "_logs"), true); } catch { }

            if (!HasDesktop())
            {
                ReportNoDesktop(null);
                return ExitNoDesktop;
            }

            string configPath = string.IsNullOrEmpty(opt.ConfigPath)
                ? ConfigStore.DefaultPath(opt.OutRoot)
                : opt.ConfigPath;

            // WinForms 要求 STA：在独立线程上开消息循环，这样 Main 不需要加 [STAThread]（那是另一个会话也会改的热点文件）
            // WinForms requires STA: the message loop runs on its own thread so Main does not need [STAThread], which is a
            // hot spot in a file the parallel session also edits
            int exitCode = 0;
            Exception failure = null;
            var thread = new Thread(delegate()
            {
                try
                {
                    exitCode = RunMessageLoop(configPath, opt.OutRoot, openSettingsOnStart);
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.IsBackground = false;
            thread.Start();
            thread.Join();

            if (failure != null) throw failure;
            return exitCode;
        }

        // 真正跑消息循环 / actually run the message loop
        private static int RunMessageLoop(string configPath, string outRoot, bool openSettingsOnStart)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            using (var context = new TrayContext(configPath, outRoot, openSettingsOnStart))
            {
                Application.Run(context);
            }
            return 0;
        }
    }

    // 托盘上下文：持有 NotifyIcon 与菜单，负责三件事（设置 / 查看配置 / 退出），并每 2 秒复检图标状态
    // the tray context: owns the NotifyIcon and its menu and handles the three actions (settings, show config, exit);
    // it also re-checks the icon state every two seconds
    internal sealed class TrayContext : ApplicationContext
    {
        // 状态复检间隔（毫秒）/ the state re-check interval in milliseconds
        private const int PollIntervalMs = 2000;
        // 配置重载的最小间隔（毫秒）：距上次 reload 不足该值时，本次 Tick 直接跳过读取
        // the minimum interval between two configuration reloads in milliseconds; a tick inside this window skips the load
        private const int MinReloadIntervalMs = 2000;
        // 无参数启动时弹出设置窗口的延迟（毫秒）/ the delay before the settings window pops up on a no argument launch
        private const int SettingsOpenDelayMs = 300;

        private readonly string _configPath;
        // 输出根：用来探测 <out>\_state\*.state.json 是否在扫描 / the output root used to probe <out>\_state for running scans
        private readonly string _outRoot;
        private NotifyIcon _icon;
        private ContextMenuStrip _menu;
        private VolumeConfig _cfg;
        // 状态复检定时器（WinForms 定时器，跑在 UI 线程，因此可以直接换图标）
        // the re-check timer; a WinForms timer ticks on the UI thread, so it may swap the icon directly
        private System.Windows.Forms.Timer _poll;
        // 当前图标状态与常驻盘数量；-1 表示尚未画过任何图标 / the current state and persistent count; -1 means no icon drawn yet
        private TrayIconState _state = (TrayIconState)(-1);
        private int _persistentCount = -1;
        // 当前图标按哪个像素尺寸绘制（跟随系统小图标尺寸，避免被外壳缩放而发糊）
        // the pixel size the current icon was drawn at; it follows the system small icon size so the shell never scales it
        private int _iconPixelSize;
        // 上次真正读取配置的时刻（UTC）；用于 reload 去抖 / when the configuration was really loaded last (UTC), used for debouncing
        private DateTime _lastReloadUtc = DateTime.MinValue;
        // 任务栏重建的监听器（explorer 重启后图标要靠它重新插回通知区域）
        // the taskbar rebuild listener, which is what puts the icon back after explorer restarts
        private TaskbarCreatedWatcher _taskbarWatcher;
        // 已消费的通知请求 id：同一条请求只弹一次 / the id of the last consumed request, so each one is shown once
        private string _lastNotifyId = string.Empty;
        // 托盘自己弹过多少次气泡（自检与日志都看它）/ how many balloons this tray has shown, read by the self test and the log
        internal static int TrayBalloonShownCount;

        internal TrayContext(string configPath, string outRoot)
            : this(configPath, outRoot, false)
        {
            // 兼容旧调用（只起托盘，不自动弹设置窗口）
            // keeps the old call shape: tray only, the settings window is not opened automatically
        }

        internal TrayContext(string configPath, string outRoot, bool openSettingsOnStart)
        {
            _configPath = configPath ?? string.Empty;
            _outRoot = outRoot ?? string.Empty;
            _cfg = ConfigStore.LoadIfChanged(_configPath);   // null = 配置不存在（首次运行）/ null means the file does not exist yet

            _menu = new ContextMenuStrip();
            _menu.Items.Add("设置常驻盘…", null, delegate { OpenSettings(); });
            _menu.Items.Add("查看当前配置", null, delegate { ShowConfig(); });
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add("退出托盘", null, delegate { ExitTray(); });

            _icon = new NotifyIcon();
            _icon.ContextMenuStrip = _menu;
            _icon.DoubleClick += delegate { OpenSettings(); };
            _icon.Visible = true;

            // 先按当前状态画一次图标，再启动复检 / draw the icon once, then start re-checking
            RefreshState(true);

            _poll = new System.Windows.Forms.Timer();
            _poll.Interval = PollIntervalMs;
            // 轮询里顺带做两件事：写「托盘存活」心跳、消费扫描侧留下的通知请求（都用托盘自己的图标弹，不建第二个）
            // the tick does two extra jobs: write the tray liveness heartbeat and consume notification requests left by a
            // scan, showing them through this very NotifyIcon instead of creating a second one
            _poll.Tick += delegate { RefreshState(false); PollNotifyBus(); };
            _poll.Start();

            // 任务栏重建：explorer.exe 重启（崩溃、更新、注销重登）会把通知区域整体清空，外壳随后广播
            // 「TaskbarCreated」。不监听它，图标就永久消失，用户只能重启整个托盘进程。
            // 这里在构造函数里就挂上监听，保证「图标出现」与「图标可恢复」是同一时刻成立的。
            // Taskbar rebuild: an explorer.exe restart wipes the whole notification area and the shell then broadcasts
            // "TaskbarCreated". Without listening for it the icon disappears for good and the only fix is restarting the
            // tray process. The listener is installed right here so "the icon appears" and "the icon can come back" hold
            // at the same moment.
            _taskbarWatcher = new TaskbarCreatedWatcher(delegate { OnTaskbarCreated(); });

            // 托盘确实活着了：写进心跳的 trayAlive，让守护脚本与人都能看出「托盘在不在」
            // the tray is genuinely up: record it in the heartbeat's trayAlive so the guardian script and a human can both
            // tell whether the tray is present
            Heartbeat.TrayAlive = true;

            // 同进程的通知宿主：把「弹气泡」这件事绑到托盘自己的 NotifyIcon 上。
            // 只要宿主在，ScanNotify 就绝不会再 new 第二个 NotifyIcon（2026-12-02 多出图标的根因）。
            // the in-process balloon host binds "show a balloon" to this very NotifyIcon. While the host is installed,
            // ScanNotify never creates a second NotifyIcon, which is the root cause of the duplicate icon seen 2026-12-02.
            ScanNotify.SetBalloonHost(delegate(string title, string text, bool warning) { ShowBalloon(title, text, warning); });

            // 立刻写一次心跳，别让扫描等满两秒才看见托盘 / write the heartbeat right away so a scan does not have to wait
            // a full tick before it can see the tray
            PollNotifyBus();

            Log.Info("[tray] 托盘已启动 / tray started: config=" + _configPath +
                     " state=" + _state.ToString() + " tooltip='" + (_icon == null ? string.Empty : _icon.Text) + "'");

            // 无参数启动：等消息循环真正跑起来之后再弹设置窗口，保证托盘图标先出现在通知区域。
            // 单次定时器（300 毫秒）比在构造函数里直接 ShowDialog 更稳：后者会在图标注册完成前就抢走消息循环。
            // a launch with no arguments opens the settings window only after the message loop is running, so the tray
            // icon appears first. A one shot timer is safer than calling ShowDialog inside the constructor, which would
            // take the message loop over before the shell has registered the icon.
            if (openSettingsOnStart)
            {
                var startupTimer = new System.Windows.Forms.Timer();
                startupTimer.Interval = SettingsOpenDelayMs;
                startupTimer.Tick += delegate
                {
                    startupTimer.Stop();
                    startupTimer.Dispose();
                    OpenSettings();
                };
                startupTimer.Start();
                Log.Info("[tray] 无参数启动，稍后弹出设置窗口 / launched without arguments, opening the settings window shortly");
            }
        }

        // 打开设置窗口；保存成功后重新读盘并刷新提示 / open the settings window and reload the configuration after a save
        private void OpenSettings()
        {
            try
            {
                VolumeConfig current = ConfigStore.Load(_configPath);
                if (current == null) current = new VolumeConfig();

                using (var form = new SettingsForm(_configPath, current))
                {
                    DialogResult result = form.ShowDialog();
                    if (result == DialogResult.OK)
                    {
                        // 配置变了：立即复检一次（force = true 让图标无条件重画，设置窗口里可能同时改了层数/目录）
                        // the configuration changed: re-check right away, forcing a redraw because the settings window may
                        // also have changed the index directory or the depth
                        RefreshState(true);
                        Log.Info("[tray] 设置已保存 / settings saved: persistent=" +
                                 (_cfg == null ? 0 : _cfg.PersistentVolumes.Count).ToString(CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        Log.Info("[tray] 设置已取消，配置未改动 / settings cancelled, nothing changed");
                    }
                }
            }
            catch (Exception ex)
            {
                ShowMessage("打开设置窗口失败 / cannot open the settings window: " + ex.GetType().Name + ": " + ex.Message,
                            MessageBoxIcon.Error);
            }
        }

        // 查看当前配置：控制台打印一份，同时弹窗（托盘进程通常没有控制台）
        // show the current configuration: print it to the console and also show it in a message box, since a tray process
        // usually has no console
        private void ShowConfig()
        {
            _cfg = ConfigStore.Load(_configPath);
            string text = ConfigStore.Describe(_configPath, _cfg);
            try { Console.WriteLine(text); } catch { }
            ShowMessage(text, MessageBoxIcon.Information);
        }

        private void ShowMessage(string text, MessageBoxIcon icon)
        {
            try
            {
                MessageBox.Show(text, "FastDiskInfo", MessageBoxButtons.OK, icon);
            }
            catch (Exception ex)
            {
                // 没有桌面时弹窗会失败：退回控制台 / showing a box fails without a desktop, so fall back to the console
                try { Console.Error.WriteLine(text); } catch { }
                try { Log.Error("[tray] 消息框失败 / message box failed: " + ex.GetType().Name + ": " + ex.Message); } catch { }
            }
        }

        // ---- 图标状态复检 / icon state re-checking ----

        // 复检：重读配置 + 探测 _state 目录，状态或常驻盘数变了才换图标；force 为真时无条件重画
        // re-check: reload the configuration and probe the _state directory; the icon is swapped only when the state or
        // the persistent count changed, unless force is set, which always redraws
        private void RefreshState(bool force)
        {
            int persistentCount = 0;
            TrayIconState state;
            try
            {
                // reload 去抖：距上次真实读取不足 MinReloadIntervalMs 时，本次 Tick 直接沿用现有 _cfg，不再读盘。
                // 配合 ConfigStore.LoadIfChanged 的指纹缓存，只有「文件真的变了」才会重新加载并打一行日志，
                // 避免每 2 秒刷一行「已读取配置」把托盘日志写爆（线上曾按 399 B / 6 秒无限增长）。
                // debounce the reload: a tick less than MinReloadIntervalMs after the last real read reuses the current
                // _cfg and touches no file. Together with the fingerprint cache in ConfigStore only a real change
                // reloads and logs, so the log is never rewritten with one "configuration loaded" line every two seconds
                // (it used to grow by about 399 bytes every six seconds on the live machine).
                DateTime nowUtc = DateTime.UtcNow;
                bool reloadDue = force || (nowUtc - _lastReloadUtc).TotalMilliseconds >= MinReloadIntervalMs;
                if (reloadDue)
                {
                    _cfg = ConfigStore.LoadIfChanged(_configPath);
                    _lastReloadUtc = nowUtc;
                }
                persistentCount = _cfg == null ? 0 : _cfg.Serials().Count;
                bool running = TrayIconLogic.AnyScanRunning(_outRoot);
                state = TrayIconLogic.ResolveState(_cfg, running);
            }
            catch (Exception ex)
            {
                // 复检失败不能让托盘消失：保持原状，只记一条日志
                // a failed re-check must never make the tray disappear: keep the current icon and just log it
                try { Log.Warn("[tray] 状态复检失败 / the state re-check failed: " + ex.GetType().Name + ": " + ex.Message); } catch { }
                return;
            }

            if (_icon == null) return;

            // 系统小图标尺寸变化（换到不同 DPI 的显示器）时也要重画，否则外壳会把图标缩放得发糊
            // a change of the system small icon size (moving to a display with another DPI) also forces a redraw, otherwise
            // the shell would scale the icon and blur it
            int pixelSize = SmallIconSize();
            bool sizeChanged = pixelSize != _iconPixelSize;

            if (!force && !sizeChanged && state == _state && persistentCount == _persistentCount) return;

            _state = state;
            _persistentCount = persistentCount;

            try
            {
                _icon.Text = TrayIconLogic.BuildTooltip(state, persistentCount);
            }
            catch (Exception ex)
            {
                try { Log.Warn("[tray] 设置提示文本失败 / cannot set the tooltip: " + ex.Message); } catch { }
            }

            SwapIcon(state, pixelSize, force || sizeChanged);

            try
            {
                Log.Info("[tray] 图标状态 / icon state: " + state.ToString() +
                         " persistent=" + persistentCount.ToString(CultureInfo.InvariantCulture) +
                         " px=" + pixelSize.ToString(CultureInfo.InvariantCulture));
            }
            catch { }
        }

        // 系统托盘小图标的像素尺寸（100% 缩放通常是 16，150% 是 24，200% 是 32）
        // the pixel size the shell uses for a tray icon (16 at 100% scaling, 24 at 150%, 32 at 200%)
        private static int SmallIconSize()
        {
            try
            {
                Size size = SystemInformation.SmallIconSize;
                if (size.Width >= 8 && size.Width <= 64) return size.Width;
            }
            catch { }
            return 16;
        }

        // 换图标：先建新的，再换，最后释放旧的（旧 Icon 必须 Dispose，否则每 2 秒泄漏一个 GDI 句柄）
        // swap the icon: build the new one, assign it, then dispose the old one, which must be released or the process
        // would leak one GDI handle per two-second tick
        private void SwapIcon(TrayIconState state, int pixelSize, bool redraw)
        {
            if (_icon == null) return;
            if (!redraw && _icon.Icon != null) return;

            Icon next = null;
            try
            {
                next = TrayIconLogic.BuildIcon(state, pixelSize);
            }
            catch (Exception ex)
            {
                try { Log.Error("[tray] 绘制图标失败 / cannot draw the icon: " + ex.GetType().Name + ": " + ex.Message); } catch { }
                return;
            }

            Icon previous = null;
            try
            {
                previous = _icon.Icon;
                _icon.Icon = next;
                _iconPixelSize = pixelSize;
            }
            catch (Exception ex)
            {
                try { Log.Error("[tray] 设置图标失败 / cannot assign the icon: " + ex.GetType().Name + ": " + ex.Message); } catch { }
                try { next.Dispose(); } catch { }
                return;
            }

            if (previous != null)
            {
                try { previous.Dispose(); } catch { }
            }
        }

        // ---- 通知总线：心跳 + 消费请求 / the notification bus: heartbeat and request consumption ----

        // 一次轮询里做两件事：写托盘存活心跳、把扫描侧留下的通知请求用本托盘图标弹掉
        // one tick does two things: write the tray liveness heartbeat and show any notification request a scan left behind,
        // through this tray's own icon
        private void PollNotifyBus()
        {
            NotifyBus.WriteAlive(_outRoot);
            try
            {
                bool shown = TrayApp.ConsumePendingNotification(_outRoot, ShowBalloon, ref _lastNotifyId);
                if (shown) Log.Info("[tray] 已消费跨进程通知请求 / consumed a cross process notification request");
            }
            catch (Exception ex)
            {
                // 消费失败不能让托盘停摆 / a failed consume must never stall the tray
                try { Log.Warn("[tray] 消费通知请求失败 / cannot consume the notification request: " + ex.GetType().Name + ": " + ex.Message); } catch { }
            }
        }

        // 消费一条待弹的通知请求：见 TrayApp.ConsumePendingNotification（静态实现放在外层类，便于自检直接驱动）
        // consuming a pending request lives in TrayApp.ConsumePendingNotification, a static so the self test can drive it

        // 用托盘自己的图标弹一次气泡（绝不新建 NotifyIcon）/ shows one balloon through this tray's own icon, never a new one
        // 返回是否真的弹成了：false 时上层会保留请求、下次轮询再试（例如 explorer 正在重启）
        // Returns whether the balloon really went out; a false keeps the request alive for the next tick, for example while
        // explorer is restarting.
        internal bool ShowBalloon(string title, string text, bool warning)
        {
            try
            {
                if (_icon == null) return false;
                TrayBalloonShownCount++;
                _icon.ShowBalloonTip(ScanNotify.BalloonMs, title, text, warning ? ToolTipIcon.Warning : ToolTipIcon.Info);
                try
                {
                    Log.Info("[tray] 气泡 / balloon: title='" + title + "' warning=" + (warning ? "true" : "false") +
                             " shown=" + TrayBalloonShownCount.ToString(CultureInfo.InvariantCulture));
                }
                catch { }
                return true;
            }
            catch (Exception ex)
            {
                // 弹泡失败只记日志：托盘本体必须活着 / a failed balloon only logs; the tray itself must stay up
                try { Log.Warn("[tray] 气泡显示失败 / the balloon failed: " + ex.GetType().Name + ": " + ex.Message); } catch { }
                return false;
            }
        }

        // 收到 TaskbarCreated 后把图标重新插回通知区域并强制重画
        // after TaskbarCreated the icon is added back to the notification area and forced to redraw
        private void OnTaskbarCreated()
        {
            try
            {
                if (_icon == null) return;
                // 先置不可见再置可见：通知区域已被清空，单纯重设 Icon 不会重新注册，必须走一次「加回」。
                // 顺序不能省：New NotifyIcon 的注册发生在 Visible 由 false 变 true 的那一刻。
                // hide then show: the notification area was wiped, so assigning the Icon again does not re-register it and
                // an explicit "add back" is required. The order matters because the registration happens on the
                // false to true transition of Visible.
                _icon.Visible = false;
                _icon.Visible = true;
                RefreshState(true);
                Log.Info("[tray] 检测到任务栏重建，图标已重新注册 / the taskbar was rebuilt, the icon was registered again");
            }
            catch (Exception ex)
            {
                // 重插失败也不能让托盘进程死掉：只记一条错误，等下一次广播或下一次轮询
                // a failed re-registration must never kill the tray: log it and wait for the next broadcast or tick
                try { Log.Error("[tray] 任务栏重建后重插图标失败 / cannot re-register the icon after the taskbar rebuild: " + ex.GetType().Name + ": " + ex.Message); } catch { }
            }
        }

        // 测试钩子：消息循环启动后把 UI 线程阻塞一段时间，并写出起止时间供自检判定
        // test hook: block the UI thread once the message loop is up and record the start and end for the self test
        internal void ScheduleUiBlock(int blockedMs, string stateDir)
        {
            if (blockedMs <= 0) return;
            bool done = false;
            EventHandler onIdle = null;
            onIdle = delegate(object sender, EventArgs e)
            {
                if (done) return;
                done = true;
                try { Application.Idle -= onIdle; } catch { }
                // 故意用 Thread.Sleep 占住 UI 线程：这正是要验证的场景——UI 线程被卡死时后台扫描与心跳必须照跑
                // Thread.Sleep on purpose: this is exactly the scenario under test, the UI thread is stuck while the
                // background scan and heartbeat must keep going
                DateTime startedUtc = DateTime.UtcNow;
                AllInOne.WriteUiBlockStart(stateDir, startedUtc, blockedMs);
                try { Log.Info("[all] UI 线程开始阻塞 " + blockedMs.ToString(CultureInfo.InvariantCulture) + " 毫秒（测试钩子）/ the UI thread starts blocking for the test hook"); } catch { }
                try { Thread.Sleep(blockedMs); } catch { }
                DateTime finishedUtc = DateTime.UtcNow;
                AllInOne.WriteUiBlockFinish(stateDir, startedUtc, blockedMs, finishedUtc);
                try { Log.Info("[all] UI 线程阻塞结束 / the UI thread is unblocked"); } catch { }
            };
            Application.Idle += onIdle;
        }

        // 测试钩子：消息循环启动后 N 毫秒自动触发「退出托盘」，走的是与菜单项完全相同的 ExitTray()。
        // 为什么要注入而不是模拟点击：自检跑在无人值守的环境里，弹菜单再点需要交互式输入且不可靠；
        // 走同一个 ExitTray() 才能保证验的是真实处理路径。
        // test hook: fire the tray exit N milliseconds after the loop starts, through exactly the same ExitTray() the menu
        // item uses. Why inject instead of simulating a click: the self test runs unattended, and popping a menu and
        // clicking it would need interactive input and stay unreliable; going through the same ExitTray() is what makes the
        // real handling path the thing under test.
        internal void ScheduleAutoExit(int afterMs)
        {
            if (afterMs <= 0) return;
            var timer = new System.Windows.Forms.Timer();
            timer.Interval = afterMs;
            timer.Tick += delegate
            {
                timer.Stop();
                timer.Dispose();
                try { Log.Info("[all] 测试钩子触发「退出托盘」/ the test hook triggers the tray exit"); } catch { }
                ExitTray();
            };
            timer.Start();
        }

        // 退出：先隐藏再释放图标，最后结束消息循环 / exit: hide then dispose the icon, then end the message loop
        private void ExitTray()
        {
            Log.Info("[tray] 用户选择退出托盘 / the user chose to exit the tray");
            DisposePoll();
            DisposeIcon();
            ExitThread();
        }

        private void DisposePoll()
        {
            System.Windows.Forms.Timer timer = _poll;
            _poll = null;
            if (timer == null) return;
            try { timer.Stop(); } catch { }
            try { timer.Dispose(); } catch { }
        }

        private void DisposeIcon()
        {
            // 托盘一消失，心跳里的 trayAlive 必须立刻变成 false：它是外部判断「托盘在不在」的唯一依据
            // the moment the tray goes away trayAlive must become false, since it is the only signal an outside observer
            // has for "is the tray there"
            Heartbeat.TrayAlive = false;
            // 同时撤掉同进程宿主并清掉存活心跳：扫描侧据此立刻改走回退路径，不会再往一个死托盘写请求
            // the in-process host is removed and the liveness heartbeat cleared, so a scan immediately falls back and never
            // writes a request to a dead tray
            try { ScanNotify.SetBalloonHost(null); } catch { }
            try { NotifyBus.ClearAlive(_outRoot); } catch { }
            NotifyIcon icon = _icon;
            _icon = null;
            if (icon == null) return;
            try { icon.Visible = false; } catch { }
            // NotifyIcon.Dispose 不负责释放 Icon：自己换上去的图标要自己释放
            // NotifyIcon.Dispose does not release the Icon, so the one assigned above has to be released here
            Icon own = null;
            try { own = icon.Icon; } catch { }
            try { icon.Dispose(); } catch { }
            if (own != null)
            {
                try { own.Dispose(); } catch { }
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                DisposePoll();
                DisposeIcon();
                TaskbarCreatedWatcher watcher = _taskbarWatcher;
                _taskbarWatcher = null;
                if (watcher != null)
                {
                    try { watcher.Detach(); } catch { }
                }
                ContextMenuStrip menu = _menu;
                _menu = null;
                if (menu != null)
                {
                    try { menu.Dispose(); } catch { }
                }
            }
            base.Dispose(disposing);
        }
    }

    // 任务栏重建监听器 / the taskbar rebuild listener
    // 为什么用一个隐藏的 NativeWindow 而不是普通控件：我们只需要收一条广播消息，不需要任何可见窗口或布局；
    // NativeWindow 直接拿到窗口句柄，开销最小，也不会插进设置窗口的控件树。
    // Why a hidden NativeWindow instead of an ordinary control: only one broadcast message has to be received, no visible
    // window or layout is needed. NativeWindow gives a window handle with the least overhead and never enters the control
    // tree of the settings window.
    internal sealed class TaskbarCreatedWatcher : NativeWindow
    {
        private readonly int _taskbarCreatedMessage;
        private readonly Action _onCreated;

        internal TaskbarCreatedWatcher(Action onCreated)
        {
            _onCreated = onCreated;
            // 消息号由系统在运行时分配，必须现场注册；注册失败时给出 0，此时监听自动失效但绝不影响托盘
            // the message id is assigned by the system at run time, so it must be registered here. A failed registration
            // yields 0, which disables the listener without ever affecting the tray itself.
            try { _taskbarCreatedMessage = NativeMethods.RegisterWindowMessage("TaskbarCreated"); }
            catch { _taskbarCreatedMessage = 0; }

            var cp = new CreateParams();
            cp.Caption = "FastDiskInfoTaskbarWatcher";
            cp.Style = 0;
            cp.ExStyle = 0;
            CreateHandle(cp);
        }

        protected override void WndProc(ref Message m)
        {
            if (_taskbarCreatedMessage != 0 && m.Msg == _taskbarCreatedMessage && _onCreated != null)
            {
                try { _onCreated(); } catch { }
            }
            base.WndProc(ref m);
        }

        // 释放窗口句柄：托盘销毁时一并摘掉，避免句柄泄漏
        // release the window handle together with the tray so no handle is leaked
        internal void Detach()
        {
            try { DestroyHandle(); } catch { }
        }
    }
}
