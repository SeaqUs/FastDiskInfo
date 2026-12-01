// AllInOne.cs - 单进程一体化（阶段 2 骨架）/ single process merge, stage 2 skeleton
// 为什么要有它 / why this file exists:
//   过去托盘与守护是两个进程（守护 --daemon 负责扫描与心跳，托盘 --tray 负责通知区域交互），守护脚本分别拉两个。
//   方案 A 要把它们合到一个进程里，但必须可回退、分阶段落地：本阶段只搭骨架，不动守护脚本、不动盘内索引。
//   The tray and the daemon used to be two processes (the daemon scanned and wrote the heartbeat, the tray owned the
//   notification area) and the guardian script started both. Plan A merges them into one process, but the landing has
//   to stay revertible and staged: this stage only lays the skeleton down. The guardian script and the on-disk index are
//   deliberately untouched.
// 线程模型（本文件最核心的一条约束）/ the threading model, the single most important rule here:
//   扫描与心跳一律跑在**独立的后台线程**上（见 Run 里的 daemonThread），WinForms 消息循环独占主线程（Application.Run）。
//   控制台输出、日志、心跳文件都不允许在 UI 线程上做——UI 线程一旦被某个对话框或长任务卡住，索引就会跟着停。
//   这条约束是结构性的：扫描函数只在这个文件里被 daemonThread 调用一次，UI 侧没有任何通往 Daemon.Run 的调用路径。
//   The scan and the heartbeat always run on a dedicated background thread (daemonThread in Run) while the WinForms
//   message loop owns the main thread (Application.Run). Console output, logging and the heartbeat file must never be
//   done on the UI thread: the moment a dialog or a long task blocks the UI thread, the index would stop with it. That
//   rule is structural here, not a convention: the scan entry point is invoked exactly once, from daemonThread, and the
//   UI side has no call path to Daemon.Run at all.
// 降级原则 / the degradation rule:
//   托盘是可选件，扫描是主功能。托盘初始化（创建 NotifyIcon、画图标、建菜单）任何一步失败、或进程没有交互式桌面，
//   都只记日志并把心跳里的 trayAlive 置 false，然后继续 headless 扫描，**进程绝不因此退出**。
//   The tray is optional, the scan is the product. Any failure while initialising the tray (creating the NotifyIcon,
//   drawing the icon, building the menu) or the absence of an interactive desktop only logs, sets trayAlive to false in
//   the heartbeat and continues headless; the process never exits because of the tray.
using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace FastDiskInfo
{
    // 一体化模式的运行参数 / the run parameters of the merged mode
    internal sealed class AllInOneOptions
    {
        // 输出根（与守护用同一份）/ the output root, shared with the daemon
        internal string OutRoot = string.Empty;
        // 实际使用的配置文件路径 / the configuration file actually used
        internal string ConfigPath = string.Empty;
        // 配置里的 tray.enabled（缺省 true）/ tray.enabled from the configuration, on by default
        internal bool TrayEnabledByConfig = true;
        // 测试钩子：强制托盘初始化失败 / test hook: force the tray initialisation to fail
        internal bool TrayInitFail = false;
        // 测试钩子：让 UI 线程阻塞的毫秒数（0 = 不阻塞）/ test hook: how long the UI thread is blocked, 0 means never
        internal int UiBlockMs = 0;

        // 测试钩子：N 毫秒后自动触发「退出托盘」，等价于点菜单里的「退出托盘」（绕过人手点击）
        // test hook: trigger the tray exit after N milliseconds, the same code path as the menu item, so no human has to
        // click anything
        internal int AutoExitMs = 0;
    }

    internal static class AllInOne
    {
        // UI 阻塞标记文件名：自检靠它拿到「UI 线程被卡住的起止时间」，再与心跳时间戳比对
        // the UI block marker file: the self test reads the start and end of the UI blockage from it and compares those
        // against the heartbeat timestamps
        internal const string UiBlockMarkerName = "all-ui-block.json";

        // 入口 / entry point
        // 返回码语义：正常情况下一体化进程不会自己结束（守护循环是无限的），返回值只在
        // 「扫描线程先行失败」或「配置明确关掉托盘且扫描线程也结束」时用得上。
        // Return code semantics: a merged process normally never returns on its own because the daemon loop is infinite;
        // the value matters only when the scan thread fails first.
        internal static int Run(DaemonOptions daemon, AllInOneOptions aio)
        {
            if (aio == null) aio = new AllInOneOptions();
            if (daemon == null) throw new ArgumentNullException("daemon");

            // 进程级的托盘标志先归零：这一行保证「同一进程里第二次进入」不会读到上一次的值
            // reset the process wide tray flag first so a second entry into the merged mode never reads a stale value
            Heartbeat.TrayAlive = false;

            var daemonResult = new DaemonRunResult();
            Exception daemonFailure = null;
            var daemonThread = new Thread(delegate()
            {
                try
                {
                    daemonResult.Code = Daemon.Run(daemon);
                }
                catch (Exception ex)
                {
                    // 扫描线程的异常在这里收口：既保证它不会变成 AppDomain 级未处理异常把进程打死，
                    // 也保证主线程拿得到退出原因。扫描线程是后台线程，因此主线程结束时它能被正常回收。
                    // Failures of the scan thread are absorbed here: it never becomes an AppDomain level unhandled
                    // exception that kills the process, and the main thread still learns why it stopped. The thread is a
                    // background thread, so it is reclaimed as soon as the main thread ends.
                    daemonFailure = ex;
                    try { Log.Error("[all] 扫描线程异常 / the scan thread failed: " + ex.GetType().Name + ": " + ex.Message); } catch { }
                    try { Log.Error(ex.StackTrace); } catch { }
                }
            });
            // 后台线程：托盘退出或主线程结束时进程能真正结束（否则一体化进程会「关不掉」）
            // a background thread: the process really ends when the tray exits or the main thread ends, otherwise a
            // merged process would refuse to shut down
            daemonThread.IsBackground = true;
            daemonThread.Name = "FastDiskInfo-scan";
            daemonThread.Start();
            Log.Info("[all] 扫描/心跳线程已启动（后台线程）/ the scan and heartbeat thread is running (background thread)");

            // 托盘要不要起：配置开关是硬门（阶段 4 的守护脚本也按它决定起一个还是两个进程）
            // whether to start the tray: the configuration switch is the hard gate, and the stage 4 guardian script will
            // decide "one process or two" from the same value
            string stateDir = Path.Combine(aio.OutRoot ?? string.Empty, "_state");
            bool desktop = TrayApp.HasDesktop();
            if (!aio.TrayEnabledByConfig)
            {
                Heartbeat.TrayAlive = false;
                Log.Info("[all] 配置 tray.enabled=false，只跑 headless 守护 / the tray is disabled in the configuration, " +
                         "running the headless daemon only");
                return JoinDaemon(daemonThread, daemonResult, daemonFailure);
            }

            Exception trayFailure = null;
            int trayCode = 0;
            try
            {
                // 异常兜底必须先装：WinForms 要求在任何窗口创建之前设定未处理异常模式
                // the guards must go in first: WinForms requires the unhandled exception mode to be chosen before any
                // window is created
                InstallExceptionGuards();

                // 测试钩子：模拟「托盘初始化这一步抛异常」。刻意抛在创建 NotifyIcon 之前但**同一个 try 里**，
                // 这样它走的是与真实失败完全相同的降级路径（否则用例只能证明「有个 if 分支」，证明不了降级）。
                // test hook: simulate a throwing tray initialisation. It deliberately throws inside the same try that
                // creates the NotifyIcon, so it takes exactly the same degradation path as a real failure; throwing it
                // somewhere else would only prove that an if branch exists, not that the degradation works.
                if (aio.TrayInitFail)
                {
                    throw new InvalidOperationException(
                        "托盘初始化被测试钩子强制失败 / the tray initialisation was forced to fail by the test hook");
                }
                // 没有交互式桌面时不必尝试（创建窗口必失败），但仍走同一个 catch：降级路径只有一条
                // without an interactive desktop there is no point in trying, yet it still goes through the same catch so
                // there is exactly one degradation path
                if (!desktop)
                {
                    throw new InvalidOperationException(TrayApp.NoDesktopMessage);
                }

                trayCode = TrayApp.RunInline(aio.ConfigPath, aio.OutRoot, aio.UiBlockMs, stateDir, aio.AutoExitMs);
            }
            catch (Exception ex)
            {
                trayFailure = ex;
            }

            if (trayFailure != null)
            {
                // ---- 降级：托盘失败，扫描继续，进程不退出 ---- / degradation: the tray failed, the scan continues
                Heartbeat.TrayAlive = false;
                string message = "托盘初始化失败，已降级为 headless 守护（扫描继续）/ the tray failed to initialise and the " +
                                 "process degrades to a headless daemon, the scan keeps running: " +
                                 trayFailure.GetType().Name + ": " + trayFailure.Message;
                try { Log.Error("[all] " + message); } catch { }
                try { Console.Error.WriteLine("[all] " + message); } catch { }
                return JoinDaemon(daemonThread, daemonResult, daemonFailure);
            }

            // ---- 正常路径：消息循环结束 = 用户选了「退出托盘」----
            // 语义（管理员 2026-12-01 19:24 拍板，取代阶段 2 的「只关托盘」）：一体化模式下**退出托盘就是退出整个程序**，
            // 扫描与托盘一起结束。理由是「有托盘就有扫描程序，退出托盘就是退出程序」——不能出现「图标关掉了、后台还在扫」
            // 这种用户不可感知的状态。因此这里直接返回，主线程结束 → 后台线程是 IsBackground，进程随之退出。
            // 降级路径（trayFailure 分支）不受影响：那时根本没有托盘可退，继续 headless 扫描是对的。
            // Semantics (decided 2026-12-01 19:24, replacing stage 2's "close the tray only"): in the merged mode exiting the
            // tray exits the whole program, so the scan and the tray end together. The rule is "if there is a tray there is a
            // scanner, so exiting the tray exits the program": a state where the icon is gone while the scan keeps running in
            // the background is invisible to the user and therefore unacceptable. Returning here ends the main thread, and
            // since the scan thread is an IsBackground thread the process goes with it. The degradation path above is
            // untouched: there is no tray to exit in that case, so continuing headless is the correct behaviour.
            Heartbeat.TrayAlive = false;
            Log.Info("[all] 用户退出托盘，整个进程结束（扫描一并停止）/ the tray exited, so the whole process ends and the " +
                     "scan stops with it");
            return ExitTrayClosed;
        }

        // 「退出托盘」导致的正常退出码 / the exit code used when the user closed the tray
        // 用 0：这是用户主动的正常退出，不是错误（守护脚本据此也不会把它当成崩溃）。
        // Zero, because this is a deliberate, normal shutdown rather than an error; the guardian script uses that to avoid
        // treating it as a crash.
        internal const int ExitTrayClosed = 0;

        // 等守护线程结束（守护循环是无限的，所以这里通常一直等下去）
        // wait for the scan thread; the daemon loop is infinite, so this normally waits forever
        private static int JoinDaemon(Thread daemonThread, DaemonRunResult result, Exception failure)
        {
            try { daemonThread.Join(); } catch { }
            if (failure != null) throw new InvalidOperationException(
                "扫描线程已失败 / the scan thread failed: " + failure.GetType().Name + ": " + failure.Message, failure);
            return result.Code;
        }

        // 全局异常兜底：UI 侧异常只记日志，绝不终止进程
        // global guards: an exception raised on the UI side is only logged and never terminates the process
        private static void InstallExceptionGuards()
        {
            try { Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException); }
            catch (Exception ex) { SafeWarn("[all] 设置未处理异常模式失败 / cannot choose the unhandled exception mode: " + ex.Message); }

            // WinForms 消息循环里的异常走这里：捕获后进程继续跑（前提是 CatchException 生效）
            // exceptions on the WinForms message loop land here and the process keeps running, given CatchException above
            try
            {
                Application.ThreadException += delegate(object sender, ThreadExceptionEventArgs e)
                {
                    ReportUiException("Application.ThreadException", e == null ? null : e.Exception);
                };
            }
            catch (Exception ex) { SafeWarn("[all] 挂接 ThreadException 失败 / cannot hook ThreadException: " + ex.Message); }

            // 非 UI 线程的未处理异常：.NET Framework 不允许取消终止，这里只能保证「先把现场落盘再死」
            // an unhandled exception on a non UI thread cannot be cancelled by .NET Framework, so the only thing possible
            // is to persist the evidence before the process goes down
            try
            {
                AppDomain.CurrentDomain.UnhandledException += delegate(object sender, UnhandledExceptionEventArgs e)
                {
                    ReportUiException("AppDomain.UnhandledException", e == null ? null : e.ExceptionObject as Exception);
                };
            }
            catch (Exception ex) { SafeWarn("[all] 挂接 UnhandledException 失败 / cannot hook UnhandledException: " + ex.Message); }
        }

        private static void ReportUiException(string source, Exception ex)
        {
            try
            {
                string text = ex == null ? "(null)" : (ex.GetType().Name + ": " + ex.Message);
                Log.Error("[all] UI 异常已捕获，进程继续 / a UI exception was caught and the process continues: " + source + ": " + text);
                if (ex != null) Log.Error(ex.StackTrace);
            }
            catch { }
        }

        private static void SafeWarn(string text)
        {
            try { Log.Warn(text); } catch { }
        }

        // 把「UI 线程开始阻塞」写成标记文件：finishedAt 先留空，阻塞结束后再补写一次。
        // 两段式是为了让外部观察者能判断「现在是阻塞中」还是「已经结束」——
        // 只写一次（阻塞结束后才落盘）的话，观察者永远看不到阻塞中的窗口，也就没法证明「阻塞期间心跳仍在推进」。
        // Writes the "the UI thread starts blocking" marker with finishedAt left empty; the second write fills it in when
        // the block ends. Two phases let an outside observer tell "blocked right now" from "already finished". A single
        // write after the block would never expose the blocked window, so nothing could prove the heartbeat kept running
        // while the UI thread was stuck.
        internal static void WriteUiBlockStart(string stateDir, DateTime startedUtc, int blockedMs)
        {
            WriteUiBlockMarkerCore(stateDir, startedUtc, blockedMs, false, DateTime.MinValue);
        }

        // 阻塞结束：补写 finishedAt / the block ended: fill in finishedAt
        internal static void WriteUiBlockFinish(string stateDir, DateTime startedUtc, int blockedMs, DateTime finishedUtc)
        {
            WriteUiBlockMarkerCore(stateDir, startedUtc, blockedMs, true, finishedUtc);
        }

        private static void WriteUiBlockMarkerCore(string stateDir, DateTime startedUtc, int blockedMs, bool finished, DateTime finishedUtc)
        {
            try
            {
                if (string.IsNullOrEmpty(stateDir)) return;
                if (!Directory.Exists(stateDir)) Directory.CreateDirectory(stateDir);
                var sb = new StringBuilder();
                sb.Append("{\n");
                sb.Append("  \"startedAt\": ").Append(Json.Quote(Iso(startedUtc))).Append(",\n");
                sb.Append("  \"blockedMs\": ").Append(blockedMs.ToString(CultureInfo.InvariantCulture)).Append(",\n");
                sb.Append("  \"finishedAt\": ").Append(Json.Quote(finished ? Iso(finishedUtc) : string.Empty)).Append("\n");
                sb.Append("}\n");
                // 先写临时文件再替换：观察者可能正好在两次写入之间读盘，绝不能让它读到半个 JSON
                // write a temporary file and replace: the observer may read between the two writes and must never see half
                // a JSON document
                string path = Path.Combine(stateDir, UiBlockMarkerName);
                string temp = path + ".tmp";
                File.WriteAllText(temp, sb.ToString(), new UTF8Encoding(false));
                try
                {
                    if (File.Exists(path)) File.Replace(temp, path, null);
                    else File.Move(temp, path);
                }
                catch (Exception)
                {
                    // 沙箱 ACL 可能拒绝 Replace / the sandbox ACL may reject Replace
                    File.Copy(temp, path, true);
                    try { File.Delete(temp); } catch { }
                }
            }
            catch (Exception ex)
            {
                SafeWarn("[all] 写 UI 阻塞标记失败 / cannot write the UI block marker: " + ex.Message);
            }
        }

        private static string Iso(DateTime utc)
        {
            return utc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
        }

        // 扫描线程的返回值载体 / the carrier for the scan thread's exit code
        private sealed class DaemonRunResult
        {
            internal int Code = 0;
        }
    }
}
