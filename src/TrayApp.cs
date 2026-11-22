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
//   2) 图标不依赖任何外部文件，直接用 SystemIcons.Application，部署时不会因为缺文件而失败。
//      The icon depends on no external file; SystemIcons.Application is used directly so a missing file can never
//      break the deployment.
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

        // 入口：跑托盘消息循环并返回退出码 / entry point: run the tray message loop and return an exit code
        internal static int Run(Options opt)
        {
            try
            {
                return RunCore(opt);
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
            string message = "需要交互式桌面会话 / an interactive desktop session is required";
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

        private static int RunCore(Options opt)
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
                    exitCode = RunMessageLoop(configPath);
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
        private static int RunMessageLoop(string configPath)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            using (var context = new TrayContext(configPath))
            {
                Application.Run(context);
            }
            return 0;
        }
    }

    // 托盘上下文：持有 NotifyIcon 与菜单，负责三件事（设置 / 查看配置 / 退出）
    // the tray context: owns the NotifyIcon and its menu and handles the three actions (settings, show config, exit)
    internal sealed class TrayContext : ApplicationContext
    {
        private readonly string _configPath;
        private NotifyIcon _icon;
        private ContextMenuStrip _menu;
        private VolumeConfig _cfg;

        internal TrayContext(string configPath)
        {
            _configPath = configPath ?? string.Empty;
            _cfg = ConfigStore.Load(_configPath);   // null = 配置不存在（首次运行）/ null means the file does not exist yet

            _menu = new ContextMenuStrip();
            _menu.Items.Add("设置常驻盘…", null, delegate { OpenSettings(); });
            _menu.Items.Add("查看当前配置", null, delegate { ShowConfig(); });
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add("退出托盘", null, delegate { ExitTray(); });

            _icon = new NotifyIcon();
            _icon.Icon = SystemIcons.Application;
            _icon.Text = TrayLogic.BuildTooltip(_cfg);
            _icon.ContextMenuStrip = _menu;
            _icon.Visible = true;
            _icon.DoubleClick += delegate { OpenSettings(); };

            Log.Info("[tray] 托盘已启动 / tray started: config=" + _configPath + " tooltip='" + _icon.Text + "'");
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
                        _cfg = ConfigStore.Load(_configPath);
                        RefreshTooltip();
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

        private void RefreshTooltip()
        {
            if (_icon == null) return;
            try { _icon.Text = TrayLogic.BuildTooltip(_cfg); } catch { }
        }

        // 退出：先隐藏再释放图标，最后结束消息循环 / exit: hide then dispose the icon, then end the message loop
        private void ExitTray()
        {
            Log.Info("[tray] 用户选择退出托盘 / the user chose to exit the tray");
            DisposeIcon();
            ExitThread();
        }

        private void DisposeIcon()
        {
            NotifyIcon icon = _icon;
            _icon = null;
            if (icon == null) return;
            try { icon.Visible = false; } catch { }
            try { icon.Dispose(); } catch { }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                DisposeIcon();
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
}
