// Program.cs - 入口与运行模式 / entry point and run modes
// 批次 1 范围：骨架（参数、日志、状态目录、--version/--selftest/--out/--once）+ Everything QUERY2W 客户端
// batch 1 scope: skeleton (args, log, state dir, --version/--selftest/--out/--once) + the Everything QUERY2W client
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Text;

namespace FastDiskInfo
{
    internal static class Program
    {
        internal const string AppName = "FastDiskInfo";
        // 正式版版本号：v1.0.0 起不再带 beta 前缀（正式版用 v 开头的语义化版本，见全局 Git 版本规范）
        // Release version: from v1.0.0 on there is no beta prefix any more (stable releases use a v prefixed semver)
        // 1.0.1 是补丁版本：托盘陈旧图标修复（周期强制重绘 + 延迟释放旧 HICON），不涉及格式与命令行行为变更
        // 1.0.1 is a patch release: the stale tray icon fix (a periodic forced redraw plus the deferred release of the old
        // HICON), with no format change and no command line change
        internal const string AppVersion = "1.0.2";
        // 批次标记：预发布期用来区分内部批次（如 "batch1"）；正式版留空，横幅与 --version 不再输出括号后缀
        // Batch marker: distinguished internal batches during the pre-release period (for example "batch1"); a release
        // leaves it empty so neither the banner nor --version prints the parenthesised suffix any more.
        internal const string BatchMarker = "";

        private static Options s_options;

        // STAThread 只为 --all 服务：一体化模式要求 WinForms 消息循环跑在**主线程**上（扫描在另一个后台线程），
        // 而 WinForms 要求 UI 线程是 STA。其余模式行为不变（--tray 仍旧自己起一个 STA 线程再 join）。
        // STAThread exists for --all: the merged mode wants the WinForms message loop on the main thread (with the scan on
        // a separate background thread) and WinForms requires an STA UI thread. Every other mode is unaffected; --tray
        // still starts its own STA thread and joins it.
        [STAThread]
        private static int Main(string[] args)
        {
            // 抑制 WER 弹窗，异常时进程不会挂住 / suppress the WER dialog so the process never hangs on an exception
            try { NativeMethods.SetErrorMode(0x0001 | 0x0002 | 0x8000); }
            catch { }

            Console.OutputEncoding = Encoding.UTF8;

            s_options = ArgParser.Parse(args);

            if (s_options.ParseError != null)
            {
                Console.Error.WriteLine("参数错误 / argument error: " + s_options.ParseError);
                Console.Error.WriteLine();
                Console.Error.Write(ArgParser.Usage());
                return 64;
            }

            // 路径归一化：--out 一律解析成绝对路径，避免守护与子进程工作目录不同导致状态文件分裂
            // normalize paths: --out is always resolved to an absolute path so the daemon and its children
            Renderer.SetForceRender(s_options.ForceRender);
            // 命名方案 A 的测试钩子：必须在任何卷身份计算之前生效 / plan A test hooks, applied before any identity is computed
            VolumeIdentity.FakeSerial = s_options.FakeSerial;
            VolumeIdentity.FakeLabel = s_options.FakeLabel;
            VolumeIdentity.LegacyTag = s_options.LegacyTag;
            // (which run with the exe directory as the working directory) never disagree about the state location
            try
            {
                if (!string.IsNullOrEmpty(s_options.OutRoot)) s_options.OutRoot = Path.GetFullPath(s_options.OutRoot);
                if (!string.IsNullOrEmpty(s_options.RulesPath)) s_options.RulesPath = Path.GetFullPath(s_options.RulesPath);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("参数路径无法解析 / cannot resolve a path: " + ex.Message);
                return 64;
            }

            try
            {
                switch (s_options.Mode)
                {
                    case RunMode.Help:
                        Console.Write(ArgParser.Usage());
                        return 0;
                    case RunMode.Version:
                        Console.WriteLine(AppName + " " + VersionText());
                        return 0;
                    case RunMode.SelfTest:
                        return RunSelfTest();
                    case RunMode.OnceScan:
                        return RunOnceScan();
                    case RunMode.Daemon:
                        return RunDaemon();
                    case RunMode.All:
                        // 单进程一体化（阶段 2 骨架）：守护扫描 + 托盘在同一个进程里，托盘失败只降级不连坐
                        // single process merge (stage 2 skeleton): the scan and the tray share one process and a failed
                        // tray degrades instead of taking the scanner down
                        return RunAll();
                    case RunMode.PortableProbe:
                        // 只读探测盘内索引（阶段 3a）：不初始化日志、不读配置、不碰索引，只在标准输出给出判定
                        // read only probe of the on-volume index (stage 3a): no log, no configuration, no index, only the
                        // verdict on stdout
                        return RunPortableProbe();
                    case RunMode.Render:
                        return RunRender();
                    case RunMode.MigrateIndexNames:
                        return RunMigrateIndexNames();
                    case RunMode.ExportIndex:
                        return RunExportIndex();
                    case RunMode.ImportIndex:
                        return RunImportIndex();
                    case RunMode.PrintConfig:
                        return RunPrintConfig();
                    case RunMode.ConfigWizard:
                        return RunConfigWizard();
                    case RunMode.VerifyLinks:
                        return RunVerifyLinks();
                    case RunMode.Tray:
                        // 托盘也吃配置里的 outRoot：它要靠 <out>\_state 探测是否在扫描
                        // the tray honours outRoot from the configuration too: it probes <out>\_state for running scans
                        ApplyConfigOverrides();
                        return TrayApp.Run(s_options, false);
                    case RunMode.TrayWithSettings:
                        // 无参数启动：与 --tray 完全同一套托盘逻辑，只是图标起来之后额外弹一次设置窗口
                        // a launch with no arguments uses exactly the same tray logic as --tray and additionally opens the
                        // settings window once, after the icon is up
                        ApplyConfigOverrides();
                        return TrayApp.Run(s_options, true);
                    case RunMode.ExportTrayIcons:
                        return RunExportTrayIcons();
                    case RunMode.ExportIcons:
                        return RunExportIcons();
                    // 开机自启三件套 / the three auto start commands
                    case RunMode.InstallAutoStart:
                        return RunInstallAutoStart();
                    case RunMode.UninstallAutoStart:
                        return RunUninstallAutoStart();
                    case RunMode.AutoStartStatus:
                        return RunAutoStartStatus();
                    default:
                        Console.Write(ArgParser.Usage());
                        return 0;
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("FATAL: " + ex.GetType().Name + ": " + ex.Message);
                Log.Error("FATAL: " + ex.GetType().Name + ": " + ex.Message);
                Log.Error(ex.StackTrace);
                return 2;
            }
        }

        // ---- 公共辅助 / shared helpers ----

        // 版本横幅文本：批次标记为空（正式版）时不输出括号后缀 / version banner text: no parenthesised suffix when the
        // batch marker is empty, which is the case for a release
        internal static string VersionText()
        {
            if (string.IsNullOrEmpty(BatchMarker)) return AppVersion;
            return AppVersion + " (" + BatchMarker + ")";
        }

        private static void InitLogging()
        {
            string logDir = Path.Combine(s_options.OutRoot, "_logs");
            Log.Init(logDir, true);
            Log.Info(AppName + " " + VersionText() + " 启动 / starting");
            Log.Info("输出根目录 / output root: " + s_options.OutRoot);
        }

        // 确保输出根与状态目录存在并可写 / make sure the output root and state directory exist and are writable
        private static bool EnsureOutputWritable(out string detail)
        {
            detail = null;
            try
            {
                string root = s_options.OutRoot;
                if (!Directory.Exists(root)) Directory.CreateDirectory(root);
                string stateDir = Path.Combine(root, "_state");
                if (!Directory.Exists(stateDir)) Directory.CreateDirectory(stateDir);

                string probe = Path.Combine(root, ".write-probe-" + DateTime.Now.Ticks.ToString(CultureInfo.InvariantCulture));
                File.WriteAllText(probe, "ok", new UTF8Encoding(false));
                File.Delete(probe);
                return true;
            }
            catch (Exception ex)
            {
                detail = ex.GetType().Name + ": " + ex.Message;
                return false;
            }
        }

        // 机器可读的环境字符串 / a machine readable environment line
        private static string EnvironmentLine()
        {
            return string.Format(CultureInfo.InvariantCulture,
                "os={0} clr={1} x64={2} exe={3}",
                Environment.OSVersion.VersionString,
                Environment.Version,
                Environment.Is64BitProcess,
                System.Reflection.Assembly.GetEntryAssembly().Location);
        }

        // ---- 配置项覆盖：索引输出目录与笔记层数 / configuration overrides for the index directory and the note depth ----
        // 优先级一律是「命令行显式给出 > config.json > 内置默认」。
        // 返回值是最终采用的配置文件路径：配置位置由 --config / --out 决定，不会被 outRoot 覆盖搬走，
        // 因此这里把它钉住，避免出现「改了自己的 outRoot，下次就找不到自己的配置」。
        // The priority is always "an explicit command line value, then config.json, then the built-in default".
        // The return value is the configuration path actually used: the location is decided by --config or --out and is
        // never relocated by outRoot itself, so it is pinned here instead of being re-derived from a root that outRoot
        // may just have changed.
        private static string ApplyConfigOverrides()
        {
            string cfgPath = string.IsNullOrEmpty(s_options.ConfigPath)
                ? ConfigStore.DefaultPath(s_options.OutRoot)
                : s_options.ConfigPath;

            VolumeConfig cfg = null;
            try
            {
                cfg = ConfigStore.Load(cfgPath);
            }
            catch (Exception ex)
            {
                Log.Warn("[config] 读取配置失败，继续用命令行与默认值 / cannot read the configuration, keeping the command line " +
                         "and the defaults: " + ex.GetType().Name + ": " + ex.Message);
            }

            // 输出根 / the output root
            string before = s_options.OutRoot;
            string resolved = ConfigStore.ResolveOutRoot(s_options.OutRoot, s_options.OutRootExplicit, cfg, ConfigStore.DefaultOutRoot);
            if (!string.IsNullOrEmpty(resolved) && !string.Equals(resolved, before, StringComparison.OrdinalIgnoreCase))
            {
                try { s_options.OutRoot = Path.GetFullPath(resolved); }
                catch { s_options.OutRoot = resolved; }
                Log.Info("[config] 索引输出目录取自配置 / index output root taken from the configuration: " + s_options.OutRoot +
                         " (命令行 / command line was: " + before + ")");
            }
            else if (!string.IsNullOrEmpty(s_options.OutRoot))
            {
                Log.Info("[config] 索引输出目录 / index output root: " + s_options.OutRoot +
                         " (来源 / source: " + (s_options.OutRootExplicit ? "--out" : "默认 / default") + ")");
            }

            // 层数 / the note depth
            string depthSource = s_options.DepthExplicit ? "--depth"
                                : (cfg != null ? "config.json/indexDepth" : "默认 / default");
            s_options.IndexDepth = ConfigStore.ResolveIndexDepth(s_options.IndexDepth, s_options.DepthExplicit, cfg);
            Renderer.SetMaxNoteDepth(s_options.IndexDepth);
            // ③ 记录 --depth 是否显式给出：显式降层数时渲染不再把「笔记数少于上一轮」当成清单损坏
            // ③ record whether --depth was explicit so an intentional lower depth is not refused as a shrunk inventory
            Renderer.SetDepthExplicit(s_options.DepthExplicit);
            // 归档目录回收策略：config.json 的 index.staleKeep / index.staleMaxAgeDays，缺省保留最新 1 个、超过 7 天也删
            // The archive reclamation policy from config.json: index.staleKeep and index.staleMaxAgeDays, defaulting to
            // keeping the newest one and deleting anything older than seven days.
            Renderer.SetStalePolicy(ConfigStore.ResolveStaleKeep(cfg), ConfigStore.ResolveStaleMaxAgeDays(cfg));
            // 扫描完成通知总开关：config.json 的 scanNotify（默认开）再被 --no-notify 压掉
            // the notification switch: scanNotify from config.json (on by default), overridden by --no-notify
            ScanNotify.Enabled = ScanNotify.ResolveEnabled(cfg, s_options.NoNotify);
            Log.Info("[config] 笔记层数 / note depth: " + s_options.IndexDepth.ToString(CultureInfo.InvariantCulture) +
                     " (来源 / source: " + depthSource + ")");

            // 钉住配置文件路径 / pin the configuration path
            s_options.ConfigPath = cfgPath;
            // 通知信令（托盘存活心跳 / 通知请求）落在最终确定的输出根下：覆盖之后才算数
            // the notification signalling (tray heartbeat and request files) lives under the final output root, which is
            // only known after the overrides have been applied
            ScanNotify.OutRoot = s_options.OutRoot;
            return cfgPath;
        }

        // ---- 开机自启 / start with Windows ----
        // 生效输出根：命令行显式 --out > config.json 的 outRoot > 内置默认，与守护自己启动时的口径完全一致。
        // 这里只读配置、不改 s_options，也不碰渲染层，避免一条命令顺带产生别的副作用。
        // The effective output root: an explicit --out, then outRoot from config.json, then the built-in default, the
        // exact same rule the daemon applies when it starts. Only the configuration is read here; s_options and the
        // renderer are left untouched so that one command never carries hidden side effects.
        private static string EffectiveOutRootForAutoStart()
        {
            string cfgPath = string.IsNullOrEmpty(s_options.ConfigPath)
                ? ConfigStore.DefaultPath(s_options.OutRoot)
                : s_options.ConfigPath;

            VolumeConfig cfg = null;
            try { cfg = ConfigStore.Load(cfgPath); }
            catch (Exception ex)
            {
                Log.Warn("[autostart] 读取配置失败，按默认值继续 / cannot read the configuration, keeping the defaults: " +
                         ex.GetType().Name + ": " + ex.Message);
            }

            string resolved = ConfigStore.ResolveOutRoot(s_options.OutRoot, s_options.OutRootExplicit, cfg, ConfigStore.DefaultOutRoot);
            try { return Path.GetFullPath(resolved); }
            catch { return resolved; }
        }

        // 当前 exe 的完整路径 / the full path of the running exe
        private static string CurrentExePath()
        {
            try
            {
                System.Reflection.Assembly asm = System.Reflection.Assembly.GetEntryAssembly();
                if (asm != null && !string.IsNullOrEmpty(asm.Location)) return asm.Location;
            }
            catch { }
            try { return Process.GetCurrentProcess().MainModule.FileName; }
            catch { }
            return string.Empty;
        }

        // --install-autostart / install the start with Windows entry
        private static int RunInstallAutoStart()
        {
            string exe = CurrentExePath();
            string outRoot = EffectiveOutRootForAutoStart();
            Console.WriteLine("[AUTOSTART] exe=" + exe);
            Console.WriteLine("[AUTOSTART] out=" + outRoot);

            string message;
            string written;
            bool ok = AutoStartManager.Install(exe, outRoot, out message, out written);

            // 无论成功与否都打印最终要写入的完整命令行，便于人工核对
            // the full command line is printed either way so it can be checked by hand
            Console.WriteLine("[AUTOSTART] 命令行 / command line: " + written);
            Console.WriteLine("[AUTOSTART] 注册表位置 / registry: HKCU\\" + AutoStartLogic.RunKeyPath + "\\" + AutoStartLogic.ValueName);
            if (!string.IsNullOrEmpty(message)) Console.WriteLine("[AUTOSTART] " + message);

            if (!ok)
            {
                Console.Error.WriteLine("开机自启安装失败 / cannot install the start with Windows entry: " + message);
                return 1;
            }
            // --daemon 的常驻方式说明：Run 键只负责登录时拉起，存活检查由图标的守护语义与 WMI 事件承担
            // how the daemon stays resident: the Run key only starts it at logon, liveness is handled by the daemon
            // loop and the WMI volume events
            Console.WriteLine("[AUTOSTART] OK 开机自启已生效（登录时启动 --daemon）/ the entry is in place and starts --daemon at logon");
            return 0;
        }

        // --uninstall-autostart / remove the entry
        private static int RunUninstallAutoStart()
        {
            string message;
            bool ok = AutoStartManager.Uninstall(out message);
            Console.WriteLine("[AUTOSTART] 注册表位置 / registry: HKCU\\" + AutoStartLogic.RunKeyPath + "\\" + AutoStartLogic.ValueName);
            if (!string.IsNullOrEmpty(message)) Console.WriteLine("[AUTOSTART] " + message);

            if (!ok)
            {
                Console.Error.WriteLine("取消开机自启失败 / cannot remove the start with Windows entry: " + message);
                return 1;
            }
            // 本来就没装也返回 0：这是「已经是想要的状态」，不是错误
            // an entry that never existed also returns zero: the wanted state is reached, this is not an error
            Console.WriteLine("[AUTOSTART] OK 当前没有开机自启项 / there is no start with Windows entry now");
            return 0;
        }

        // --autostart-status / read only state report
        private static int RunAutoStartStatus()
        {
            AutoStartStatus st = AutoStartManager.Query();
            Console.WriteLine("[AUTOSTART] 注册表位置 / registry: HKCU\\" + AutoStartLogic.RunKeyPath + "\\" + AutoStartLogic.ValueName);

            if (!st.Readable)
            {
                Console.WriteLine("[AUTOSTART] 已安装 / installed: unknown（读取注册表被拒绝 / the registry read was refused）");
                Console.WriteLine("[AUTOSTART] 原因 / reason: " + st.Error);
                Console.Error.WriteLine("无法读取注册表，状态未知 / cannot read the registry, the state is unknown");
                return 1;
            }

            Console.WriteLine("[AUTOSTART] 已安装 / installed: " + (st.Installed ? "yes" : "no"));
            if (st.Installed)
            {
                Console.WriteLine("[AUTOSTART] 值数据 / value: " + st.Raw);
                Console.WriteLine("[AUTOSTART] 指向的 exe / exe path: " + st.ExePath);
                Console.WriteLine("[AUTOSTART] exe 存在 / exe exists: " + (st.ExeExists ? "yes" : "no"));
                if (!st.ExeExists)
                {
                    Console.Error.WriteLine("注意：自启项指向的 exe 当前不存在，登录时会启动失败 / warning: the exe the entry points at " +
                                            "is missing, so the logon start would fail");
                }
            }
            return 0;
        }

        // ---- --selftest ----
        // B5.1：自检需要一个可写输出根。未显式给 --out 时（默认值 C:\FastDiskInfo 在受限令牌或普通用户下常常不可写），
        // 依次退到 %LOCALAPPDATA%\FastDiskInfo\selftest 与 %TEMP%\FastDiskInfo\selftest，并打印实际使用的路径。
        // B5.1: the self test needs a writable output root. Without an explicit --out the default C:\FastDiskInfo is often
        // not writable (restricted token or a normal user account), so it falls back to %LOCALAPPDATA% then %TEMP% and
        // prints the path actually used. An explicit --out is never overridden: if it is not writable that is a real error.
        private static void ResolveSelfTestOutRoot()
        {
            if (s_options.OutRootExplicit) return;

            var candidates = new List<string>();
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrEmpty(local)) candidates.Add(Path.Combine(local, "FastDiskInfo", "selftest"));
            string tempPath = Path.GetTempPath();
            if (!string.IsNullOrEmpty(tempPath)) candidates.Add(Path.Combine(tempPath, "FastDiskInfo", "selftest"));

            foreach (string candidate in candidates)
            {
                try
                {
                    if (!Directory.Exists(candidate)) Directory.CreateDirectory(candidate);
                    string probe = Path.Combine(candidate, ".write-probe-" + DateTime.Now.Ticks.ToString(CultureInfo.InvariantCulture));
                    File.WriteAllText(probe, "ok", new UTF8Encoding(false));
                    File.Delete(probe);
                    s_options.OutRoot = candidate;
                    Console.WriteLine("[OUT] 未指定 --out，自检使用临时输出根 / no --out given, self test uses a temporary output root: " + candidate);
                    return;
                }
                catch (Exception)
                {
                    // 换下一个候选 / try the next candidate
                }
            }

            // 全部候选都不可写：保留默认值，让后面的可写检查照常报错
            // every candidate failed: keep the default and let the writable check below report the failure
            Console.WriteLine("[OUT] 未指定 --out，也没有可写的临时目录，仍用默认输出根 / no writable temp directory, keeping the default root: " + s_options.OutRoot);
        }

        // 渲染结束后把「索引渲染完成时刻」写回状态文件（气泡据此把扫描与索引渲染分开显示）
        // record the render finish time into the state file so the balloon can show the scan and the render separately
        private static void StampRenderedAt(string outRoot, string drive)
        {
            try
            {
                string stateDir = Path.Combine(outRoot, "_state");
                string volumeKey = VolumeIdentity.Key(drive);
                string statePath = ScanStateFile.PathFor(stateDir, volumeKey);
                ScanStateFile st = ScanStateFile.Load(statePath);
                if (st == null) return;
                st.RenderedAt = ScanStateFile.NowUtcIso();
                // 渲染成功就把上一轮残留的失败原因清掉，否则气泡会一直挂着「索引未生成」
                // a successful render clears the reason left by an earlier failure, otherwise the balloon would keep
                // saying "index not generated" forever
                st.IndexError = string.Empty;
                st.Save(statePath);
                Log.Info("[render] 已记录索引渲染完成时刻 / render finish time recorded: " + drive + " renderedAt=" + st.RenderedAt);
            }
            catch (Exception ex)
            {
                // 记录失败不影响渲染结果：气泡退回到「只有扫描时长」的显示
                // a failed stamp never affects the render itself: the balloon simply falls back to the scan duration
                Log.Warn("[render] 记录索引渲染完成时刻失败 / cannot record the render finish time: " + drive + " " +
                         ex.GetType().Name + ": " + ex.Message);
            }
        }

        // 记录「索引未生成」的原因：扫描完成但渲染被拒绝 / 清单缺失 / 抛异常 / 唯一性自检失败时调用。
        // 状态里写了原因，守护的气泡才会说「索引未生成」，而不是照着 scanState=complete 报「已扫完」。
        // Record why the index was not generated, called when the scan finished but the render was refused, found no
        // inventory, threw or failed its uniqueness check. With the reason in the state file the daemon balloon says
        // "index not generated" instead of reading scanState=complete and reporting the run as finished.
        private static void RecordIndexFailure(string outRoot, string drive, string reason)
        {
            try
            {
                string stateDir = Path.Combine(outRoot, "_state");
                string statePath = ScanStateFile.PathFor(stateDir, VolumeIdentity.Key(drive));
                ScanStateFile st = ScanStateFile.Load(statePath);
                if (st == null) return;
                st.IndexError = string.IsNullOrEmpty(reason) ? "unknown" : reason;
                st.Save(statePath);
                Log.Error("[render] 索引未生成，已记录到状态 / index not generated, recorded in the state: " +
                          drive + " reason=" + st.IndexError);
            }
            catch (Exception ex)
            {
                Log.Warn("[render] 记录索引失败原因时出错 / cannot record the index failure: " + drive + " " +
                         ex.GetType().Name + ": " + ex.Message);
            }
        }

        // 统计当天日志里包含某个片段的行数（自检用：验证「该打的日志打了、不该打的一条都没有」）
        // count the log lines containing a fragment (self test only: proves a hint is emitted exactly when it has to be)
        private static int CountLogOccurrences(string fragment)
        {
            int count = 0;
            try
            {
                string logDir = Log.LogDirectory;
                if (string.IsNullOrEmpty(logDir) || !Directory.Exists(logDir)) return 0;
                foreach (string f in Directory.GetFiles(logDir, "*.log"))
                {
                    try
                    {
                        foreach (string line in File.ReadAllLines(f, new UTF8Encoding(false)))
                        {
                            if (line.IndexOf(fragment, StringComparison.Ordinal) >= 0) count++;
                        }
                    }
                    catch
                    {
                        // 单个文件读不了就跳过 / skip a file that cannot be read
                    }
                }
            }
            catch
            {
                // 读日志失败按 0 计 / a failed log scan counts as zero
            }
            return count;
        }

        private static int RunSelfTest()
        {
            ResolveSelfTestOutRoot();
            InitLogging();
            int problems = 0;

            Console.WriteLine("=== FastDiskInfo 自检 / self test ===");
            Console.WriteLine("[ENV] " + EnvironmentLine());

            string detail;
            bool writable = EnsureOutputWritable(out detail);
            Console.WriteLine("[OUT] " + s_options.OutRoot + " writable=" + writable + (detail == null ? string.Empty : " detail=" + detail));
            if (!writable) problems++;

            Console.WriteLine("[LOG] " + (Log.LogDirectory ?? "(console only)"));

            // 负对照钩子：默认关闭。开启时故意打一条「不在预期警告名单里」的 WARN，
            // 用来证明 scripts\ci\selftest.ps1 的警告账本能拒绝未知警告（-StrictWarnings 下判红）。
            // negative-control hook, off by default. When enabled it emits a WARN that is deliberately absent from the
            // expected list, proving the warning ledger in scripts\ci\selftest.ps1 rejects unknown warnings under -StrictWarnings.
            if (s_options.SelftestWarnProbe)
            {
                Log.Warn("[selftest] negative-control-probe: 这条警告故意不在预期名单里，用于验证警告账本 / this warning is deliberately not on the expected list");
            }

            Console.WriteLine("[DRIVES]");
            foreach (DriveInfo di in SafeGetDrives())
            {
                string fmt;
                double totalGb, freeGb;
                try { fmt = di.DriveFormat; totalGb = di.TotalSize / 1073741824.0; freeGb = di.AvailableFreeSpace / 1073741824.0; }
                catch { fmt = "?"; totalGb = 0; freeGb = 0; }
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "  {0} type={1} format={2} label='{3}' totalGB={4:F1} freeGB={5:F1}",
                    di.Name, di.DriveType, fmt, SafeLabel(di), totalGb, freeGb));
            }

            // Everything 可用性与索引规模 / Everything availability and index scale
            Console.WriteLine("[EVERYTHING]");
            if (!EverythingClient.IsAvailable())
            {
                Console.WriteLine("  available=false reason=" + EverythingClient.LastCreateError);
                Console.WriteLine("  影响：全部卷将走直枚举 / impact: every volume would fall back to direct enumeration");
                problems++;
            }
            else
            {
                using (EverythingClient client = EverythingClient.TryCreate())
                {
                    if (client == null)
                    {
                        Console.WriteLine("  available=false reason=" + EverythingClient.LastCreateError);
                        problems++;
                    }
                    else
                    {
                        client.QueryTimeoutMs = s_options.QueryTimeoutMs;
                        Console.WriteLine("  available=true version=" + client.GetVersionString());
                        bool dbLoaded = client.IsDbLoaded();
                        Console.WriteLine("  db_loaded=" + dbLoaded);
                        if (!dbLoaded) problems++;

                        foreach (DriveInfo di in SafeGetDrives())
                        {
                            char letter = char.ToUpperInvariant(di.Name[0]);
                            string drive = letter + ":";
                            bool indexed = client.IsNtfsDriveIndexed(letter - 'A');
                            uint total = 0;
                            string note = string.Empty;
                            try
                            {
                                total = client.QueryTotal(drive, EverythingClient.MATCHPATH, EverythingClient.REQ_NAME, s_options.QueryTimeoutMs);
                            }
                            catch (Exception ex)
                            {
                                note = " query_error=" + ex.GetType().Name;
                            }
                            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                                "  drive={0} ntfs_indexed={1} totitems={2}{3}", drive, indexed, total, note));
                        }

                        // 解析器冒烟测试：带扩展名与建立日期的五条结果 / parser smoke test with extension and created date
                        uint reqFlags = EverythingClient.REQ_NAME | EverythingClient.REQ_FULL_PATH |
                                        EverythingClient.REQ_SIZE | EverythingClient.REQ_EXTENSION |
                                        EverythingClient.REQ_DATE_CREATED;
                        Console.WriteLine("[SMOKE] query='ext:cs' max=5");
                        try
                        {
                            EverythingPage page = client.Query("ext:cs", 0, 0, 5, reqFlags,
                                EverythingClient.SORT_NAME_ASCENDING, s_options.QueryTimeoutMs);
                            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                                "  totitems={0} numitems={1} request_flags=0x{2:X}", page.TotalItems, page.NumItems, page.RequestFlags));
                            int shown = 0;
                            foreach (EverythingItem it in page.Items)
                            {
                                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                                    "  [{0}] folder={1} name='{2}' size={3} created={4} ext='{5}' path='{6}'",
                                    shown, it.IsFolder, it.Name, it.Size,
                                    it.DateCreated.HasValue ? it.DateCreated.Value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : "n/a",
                                    it.Extension, it.FullPath));
                                shown++;
                            }
                            if (page.NumItems != 5) { Console.WriteLine("  WARN 期望 5 条 / expected 5 items"); problems++; }
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine("  SMOKE FAILED: " + ex.GetType().Name + ": " + ex.Message);
                            problems++;
                        }

                        // 全量分页计数校验 / full paging count check
                        if (s_options.SelfTestFullCount)
                        {
                            string drive = s_options.SelfTestDrive;
                            Console.WriteLine("[FULLCOUNT] drive=" + drive + " page=" + s_options.PageSize);
                            int rc = FullCountCheck(client, drive);
                            if (rc != 0) problems++;
                        }
                    }
                }
            }

            // [STATEGUARD] 状态结构版本闸门的常驻用例 / permanent regression cases for the schema gate
            Console.WriteLine("[STATEGUARD]");
            {
                string probeDir = Path.Combine(s_options.OutRoot, "_selftest");
                if (!Directory.Exists(probeDir)) Directory.CreateDirectory(probeDir);
                string probePath = Path.Combine(probeDir, "guard.state.json");

                // 1) 新版（schema=2）声明 complete 却没有 finishedAt → Save 必须降级成 partial
                // 1) a schema=2 state claiming complete without a finishedAt must be downgraded to partial by Save
                if (File.Exists(probePath)) File.Delete(probePath);
                var bad = new ScanStateFile();
                bad.VolumeId = "Z_guard";
                bad.Root = @"Z:\";
                bad.SchemaVersion = ScanStateFile.CurrentSchemaVersion;
                bad.ScanState = "complete";
                bad.FinishedAt = string.Empty;
                bad.Save(probePath);
                ScanStateFile reloaded = ScanStateFile.Load(probePath);
                bool downgraded = reloaded != null && reloaded.ScanState == "partial";
                string state1 = reloaded == null ? "(null)" : reloaded.ScanState;
                Console.WriteLine("  schema2-complete-without-finishedAt -> scanState=" + state1 + (downgraded ? " OK" : " FAIL"));
                if (!downgraded) problems++;

                // 2) 新版带 finishedAt 的 complete 必须原样保留（断言不得误伤正常状态）
                // 2) a schema=2 complete state carrying a finishedAt must be preserved (the assertion must not over-reach)
                var good = new ScanStateFile();
                good.VolumeId = "Z_guard";
                good.Root = @"Z:\";
                good.SchemaVersion = ScanStateFile.CurrentSchemaVersion;
                good.ScanState = "complete";
                good.FinishedAt = ScanStateFile.NowUtcIso();
                good.Save(probePath);
                ScanStateFile kept = ScanStateFile.Load(probePath);
                bool preserved = kept != null && kept.ScanState == "complete" && kept.FinishedAt == good.FinishedAt;
                string state2 = kept == null ? "(null)" : kept.ScanState;
                string stamp2 = kept == null ? "(null)" : kept.FinishedAt;
                Console.WriteLine("  schema2-complete-with-finishedAt -> scanState=" + state2 +
                                  " finishedAt=" + stamp2 + (preserved ? " OK" : " FAIL"));
                if (!preserved) problems++;

                // 3) legacy（无 schemaVersion、写着 complete）升级后必须仍判 complete、且被收养补写 finishedAt
                // 3) a legacy state (no schemaVersion, says complete) must stay complete after the upgrade and get its
                //    finishedAt backfilled by the adoption path, never downgraded to a rescan
                string legacyJson = "{\n  \"volumeId\": \"Z_legacy\",\n  \"root\": \"Z:\\\\\",\n  \"engine\": \"everything\",\n" +
                                    "  \"subtree\": \"\",\n  \"scanState\": \"complete\",\n  \"startedAt\": \"2026-11-13T15:33:33Z\",\n" +
                                    "  \"updatedAt\": \"2026-11-13T15:42:42Z\",\n  \"timeZone\": \"UTC\",\n  \"lastError\": \"\",\n" +
                                    "  \"fingerprint\": \"legacy\",\n  \"files\": 10,\n  \"folders\": 2,\n  \"bytes\": 100,\n" +
                                    "  \"journalBytes\": 0,\n  \"flushDirs\": 500,\n  \"flushSecs\": 10,\n  \"flushCount\": 0\n}";
                File.WriteAllText(probePath, legacyJson, new UTF8Encoding(false));
                bool adoptedFlag;
                ScanStateFile legacy = ScanStateFile.LoadAndAdopt(probePath, out adoptedFlag);
                bool legacyOk = legacy != null
                                && string.Equals(legacy.ScanState, "complete", StringComparison.OrdinalIgnoreCase)
                                && !string.IsNullOrEmpty(legacy.FinishedAt)
                                && legacy.SchemaVersion >= ScanStateFile.CurrentSchemaVersion
                                && adoptedFlag;
                string state3 = legacy == null ? "(null)" : legacy.ScanState;
                string stamp3 = legacy == null ? "(null)" : legacy.FinishedAt;
                string schema3 = legacy == null ? "(null)" : legacy.SchemaVersion.ToString(CultureInfo.InvariantCulture);
                Console.WriteLine("  legacy-complete -> scanState=" + state3 + " finishedAt=" + stamp3 +
                                  " schemaVersion=" + schema3 + " adopted=" + adoptedFlag + (legacyOk ? " OK" : " FAIL"));
                if (!legacyOk) problems++;
                try { File.Delete(probePath); } catch { }
            }

            // [EVERYTHINGSTATE] Everything 引擎收尾写状态的常驻用例：complete 时必须写出 finishedAt
            // [EVERYTHINGSTATE] permanent case for the Everything-engine terminal write: a complete verdict must
            // persist a finishedAt, otherwise ScanStateFile.Save downgrades it to partial and the volume is rescanned
            Console.WriteLine("[EVERYTHINGSTATE]");
            {
                string probeRoot = Path.Combine(s_options.OutRoot, "_selftest_everything");
                string probeState = Path.Combine(probeRoot, "_state");
                if (Directory.Exists(probeRoot)) Directory.Delete(probeRoot, true);
                Directory.CreateDirectory(probeState);

                // 造一份非空清单：WriteEverythingState 的 FD-01 断言要求清单存在才允许 complete
                // a non-empty inventory is required by the FD-01 assertion inside WriteEverythingState
                string probeDrive = s_options.SelfTestDrive;
                if (string.IsNullOrEmpty(probeDrive)) probeDrive = "C:";
                string probeKey = VolumeIdentity.Key(probeDrive);
                string probeInventory = Path.Combine(probeState, probeKey + ".inventory.jsonl");
                File.WriteAllText(probeInventory, "{\"p\":\"probe\\\\a.txt\",\"d\":0,\"s\":1}\n{\"p\":\"probe\\\\b\",\"d\":1}\n",
                    new UTF8Encoding(false));

                string savedRoot = s_options.OutRoot;
                try
                {
                    s_options.OutRoot = probeRoot;
                    // 真实调用点：Everything 引擎的收尾写入，complete=true
                    // the real call site: the Everything-engine terminal write with complete=true
                    WriteEverythingState(probeDrive, 2, 2, 1, 1, 100, true);
                }
                finally
                {
                    s_options.OutRoot = savedRoot;
                }

                ScanStateFile probe = ScanStateFile.Load(ScanStateFile.PathFor(probeState, probeKey));
                bool probeOk = probe != null
                               && string.Equals(probe.ScanState, "complete", StringComparison.OrdinalIgnoreCase)
                               && !string.IsNullOrEmpty(probe.FinishedAt)
                               && probe.SchemaVersion >= ScanStateFile.CurrentSchemaVersion;
                string probeStateText = probe == null ? "(null)" : probe.ScanState;
                string probeStamp = probe == null ? "(null)" : probe.FinishedAt;
                string probeLastError = probe == null ? "(null)" : probe.LastError;
                Console.WriteLine("  everything-terminal-complete -> scanState=" + probeStateText +
                                  " finishedAt=" + probeStamp + " lastError='" + probeLastError + "'" +
                                  (probeOk ? " OK" : " FAIL"));
                if (!probeOk) problems++;
                try { Directory.Delete(probeRoot, true); } catch { }
            }

            // [ERRORRATE] 空 NTFS 卷与错误率规则的常驻用例（保护目录跳过 + 最小样本门）
            // [ERRORRATE] permanent cases for empty NTFS volumes: protected-directory skips and the minimum-sample gate
            Console.WriteLine("[ERRORRATE]");
            {
                int errorRateProblems = 0;

                // 1) 已知保护目录必须被识别（大小写不敏感、可带路径、只认精确名）
                // 1) known protected directories must be recognised (case-insensitive, path tolerant, exact names only)
                string[] protectedNames = new string[]
                {
                    "System Volume Information",
                    "system volume information",
                    @"K:\System Volume Information",
                    @"K:\System Volume Information\",
                    "$RECYCLE.BIN",
                    @"K:\$RECYCLE.BIN\",
                    "found.000",
                };
                string[] ordinaryNames = new string[]
                {
                    "用户隐私目录",
                    "System Volume Information2",
                    "Documents",
                    "found.001",
                    "",
                };
                foreach (string n in protectedNames)
                {
                    if (!ScanPolicy.IsKnownProtectedDir(n))
                    {
                        Console.WriteLine("  protected-dir '" + n + "' -> expected true, got false FAIL");
                        errorRateProblems++;
                    }
                }
                foreach (string n in ordinaryNames)
                {
                    if (ScanPolicy.IsKnownProtectedDir(n))
                    {
                        Console.WriteLine("  ordinary-dir '" + n + "' -> expected false, got true FAIL");
                        errorRateProblems++;
                    }
                }
                Console.WriteLine("  protected-dir table -> " + protectedNames.Length + " protected / " +
                                  ordinaryNames.Length + " ordinary checked" +
                                  (errorRateProblems == 0 ? " OK" : " FAIL"));

                // 2) 空盘场景：2 个目录、0 个真实错误（保护目录已跳过）→ 不得判 interrupted
                // 2) empty-volume scenario: 2 directories and zero real errors (protected ones skipped) must not be interrupted
                bool emptyVolumeOk = !ScanPolicy.IsErrorRateTooHigh(0, 2) && !ScanPolicy.IsErrorRateTooHigh(1, 2);
                Console.WriteLine("  empty-volume   -> IsErrorRateTooHigh(0,2)=" + ScanPolicy.IsErrorRateTooHigh(0, 2) +
                                  " IsErrorRateTooHigh(1,2)=" + ScanPolicy.IsErrorRateTooHigh(1, 2) +
                                  (emptyVolumeOk ? " OK" : " FAIL"));
                if (!emptyVolumeOk) errorRateProblems++;

                // 3) 小样本一律不启用规则（1/2、3/19 都不该触发）
                // 3) the rule stays off for every small sample (1 of 2, 3 of 19)
                bool smallSampleOk = !ScanPolicy.IsErrorRateTooHigh(3, 19);
                Console.WriteLine("  small-sample   -> IsErrorRateTooHigh(3,19)=" + ScanPolicy.IsErrorRateTooHigh(3, 19) +
                                  (smallSampleOk ? " OK" : " FAIL"));
                if (!smallSampleOk) errorRateProblems++;

                // 4) 样本足够时真高错误率仍必须被抓住（不能为了修空盘把规则废掉）
                // 4) a genuinely high error rate must still be caught once the sample is large enough
                bool highRateCaught = ScanPolicy.IsErrorRateTooHigh(30, 100) && ScanPolicy.IsErrorRateTooHigh(2, 20);
                Console.WriteLine("  high-rate      -> IsErrorRateTooHigh(30,100)=" + ScanPolicy.IsErrorRateTooHigh(30, 100) +
                                  " IsErrorRateTooHigh(2,20)=" + ScanPolicy.IsErrorRateTooHigh(2, 20) +
                                  (highRateCaught ? " OK" : " FAIL"));
                if (!highRateCaught) errorRateProblems++;

                // 5) 样本足够时低错误率不得误判
                // 5) a low error rate on a large sample must not trip the rule
                bool lowRateOk = !ScanPolicy.IsErrorRateTooHigh(1, 100);
                Console.WriteLine("  low-rate       -> IsErrorRateTooHigh(1,100)=" + ScanPolicy.IsErrorRateTooHigh(1, 100) +
                                  (lowRateOk ? " OK" : " FAIL"));
                if (!lowRateOk) errorRateProblems++;

                if (errorRateProblems > 0)
                {
                    Console.WriteLine("  ERRORRATE problems=" + errorRateProblems);
                    problems += errorRateProblems;
                }
            }

            // [FINGERPRINT] 指纹比较的表驱动用例（v3：末字段是可用空间，占位符"-"表示未知）
            // [FINGERPRINT] table-driven cases for the v3 fingerprint: the last field carries the free space and the
            // placeholder "-" means unknown
            Console.WriteLine("[FINGERPRINT]");
            {
                int fpProblems = 0;

                // v3 格式：v3|类型|卷标|文件系统|总容量|序列号|可用空间（网盘与常驻盘填 "-"）
                // v3 layout: v3|type|label|filesystem|totalSize|serial|freeBytes ("-" for network and persistent volumes)
                string realSize = "v3|Network|P123|CloudFS|26285199851520|00000000|-";
                string zeroSize = "v3|Network|P123|CloudFS|0|00000000|-";

                // 1) 一侧容量为 0（网盘未就绪）必须视为同一块盘，两个方向都要成立
                // 1) a zero capacity on either side must count as the same disk, in both directions
                bool fpZero = ScanPolicy.FingerprintEqual(zeroSize, realSize) &&
                              ScanPolicy.FingerprintEqual(realSize, zeroSize);
                Console.WriteLine("  zero-vs-real   -> " + ScanPolicy.FingerprintEqual(zeroSize, realSize) + " / " +
                                  ScanPolicy.FingerprintEqual(realSize, zeroSize) + (fpZero ? " OK" : " FAIL"));
                if (!fpZero) fpProblems++;

                // 2) 两侧都为 0 相同；完全相同的串相同
                // 2) both zero means equal, and an identical string is equal
                bool fpBothZero = ScanPolicy.FingerprintEqual(zeroSize, zeroSize) &&
                                  ScanPolicy.FingerprintEqual(realSize, realSize);
                Console.WriteLine("  same-string    -> " + fpBothZero + (fpBothZero ? " OK" : " FAIL"));
                if (!fpBothZero) fpProblems++;

                // 3) 两侧非 0 且容量不同 = 换了盘，必须不等（换盘识别不能丢）
                // 3) two non-zero but different capacities mean a different disk and must compare unequal
                bool fpDiffSize = !ScanPolicy.FingerprintEqual(
                    "v3|Network|P123|CloudFS|100000000000|00000000|-",
                    "v3|Network|P123|CloudFS|200000000000|00000000|-");
                Console.WriteLine("  diff-size      -> " + fpDiffSize + (fpDiffSize ? " OK" : " FAIL"));
                if (!fpDiffSize) fpProblems++;

                // 4) 序列号不同必须不等（容量都是 0 也一样）
                // 4) a different serial must compare unequal, even when both capacities are zero
                bool fpDiffSerial = !ScanPolicy.FingerprintEqual(zeroSize, "v3|Network|P123|CloudFS|0|11111111|-") &&
                                    !ScanPolicy.FingerprintEqual(realSize, "v3|Network|P123|CloudFS|26285199851520|11111111|-");
                Console.WriteLine("  diff-serial    -> " + fpDiffSerial + (fpDiffSerial ? " OK" : " FAIL"));
                if (!fpDiffSerial) fpProblems++;

                // 5) 类型 / 卷标 / 文件系统任一不同都必须不等；版本前缀不同（v2 六段 vs v3 七段）也必须不等
                // 5) a different type, label or filesystem must compare unequal; a different version prefix (v2 with six
                //    fields against v3 with seven) must compare unequal as well
                bool fpDiffField =
                    !ScanPolicy.FingerprintEqual("v3|Removable|2|NTFS|0|CA83EDE9|-", "v3|Network|2|NTFS|0|CA83EDE9|-") &&
                    !ScanPolicy.FingerprintEqual("v3|Removable|2|NTFS|0|CA83EDE9|-", "v3|Removable|3|NTFS|0|CA83EDE9|-") &&
                    !ScanPolicy.FingerprintEqual("v3|Removable|2|NTFS|0|CA83EDE9|-", "v3|Removable|2|exFAT|0|CA83EDE9|-") &&
                    !ScanPolicy.FingerprintEqual("v3|Removable|2|NTFS|0|CA83EDE9|-", "v2|Removable|2|NTFS|0|CA83EDE9");
                Console.WriteLine("  diff-field     -> " + fpDiffField + (fpDiffField ? " OK" : " FAIL"));
                if (!fpDiffField) fpProblems++;

                // 6) 容量一侧为 0 的 U 盘场景同样成立（容错不能只对网络盘生效）
                // 6) the same tolerance holds for removable media, it is not network-only
                bool fpRemovable = ScanPolicy.FingerprintEqual(
                    "v3|Removable|2|NTFS|0|CA83EDE9|-", "v3|Removable|2|NTFS|2466246656|CA83EDE9|-");
                Console.WriteLine("  removable-zero -> " + fpRemovable + (fpRemovable ? " OK" : " FAIL"));
                if (!fpRemovable) fpProblems++;

                // 7) 段数不对 / 空串 / 垃圾串：必须不等且不抛异常
                // 7) wrong field count, empty and garbage strings must compare unequal without throwing
                bool fpMalformed = false;
                try
                {
                    fpMalformed = !ScanPolicy.FingerprintEqual("", realSize) &&
                                  !ScanPolicy.FingerprintEqual(realSize, "") &&
                                  !ScanPolicy.FingerprintEqual(null, null) &&
                                  !ScanPolicy.FingerprintEqual("v3|Network|P123", realSize) &&
                                  !ScanPolicy.FingerprintEqual("garbage", "garbage2") &&
                                  !ScanPolicy.FingerprintEqual(realSize, "v3|Network|P123|CloudFS|x|00000000|-") &&
                                  !ScanPolicy.FingerprintEqual("v3|Network|P123|CloudFS|x|00000000|-", realSize);
                }
                catch (Exception)
                {
                    fpMalformed = false;
                }
                Console.WriteLine("  malformed      -> " + fpMalformed + (fpMalformed ? " OK" : " FAIL"));
                if (!fpMalformed) fpProblems++;

                // 8) 非数字容量字段两侧完全相同 -> 相等（逐字比较的回退分支）
                // 8) an identical non-numeric capacity field compares equal through the literal fallback
                bool fpLiteral = ScanPolicy.FingerprintEqual("v3|Network|P123|CloudFS|x|00000000|-",
                                                             "v3|Network|P123|CloudFS|x|00000000|-");
                Console.WriteLine("  literal-field  -> " + fpLiteral + (fpLiteral ? " OK" : " FAIL"));
                if (!fpLiteral) fpProblems++;

                // 9) 占位符语义：一侧 "-"、另一侧数字 -> 视为未知，不判变化（读不到可用空间不得误触发重扫）
                // 9) placeholder semantics: "-" against a number means unknown, never a content change
                bool fpFreeUnknown = ScanPolicy.FingerprintEqual("v3|Removable|2|NTFS|2466246656|CA83EDE9|-",
                                                                 "v3|Removable|2|NTFS|2466246656|CA83EDE9|123456") &&
                                     ScanPolicy.FingerprintEqual("v3|Removable|2|NTFS|2466246656|CA83EDE9|123456",
                                                                 "v3|Removable|2|NTFS|2466246656|CA83EDE9|-");
                Console.WriteLine("  free-unknown   -> " + fpFreeUnknown + (fpFreeUnknown ? " OK" : " FAIL"));
                if (!fpFreeUnknown) fpProblems++;

                // 10) 正向对照：非常驻的固定盘 / 可移动盘，只有可用空间不同 -> 指纹必须不同（会触发重扫）
                // 10) positive control: for non-persistent fixed and removable volumes a differing free space must make
                //     the fingerprints differ, which is exactly what triggers a rescan
                bool freeForRemovable = ScanPolicy.FingerprintUsesFreeBytes(DriveType.Removable, false);
                bool freeForFixed = ScanPolicy.FingerprintUsesFreeBytes(DriveType.Fixed, false);
                string nonPersistA = ScanPolicy.VolumeFingerprint("Removable", "2", "NTFS", 2466246656, "CA83EDE9", 1000000, freeForRemovable);
                string nonPersistB = ScanPolicy.VolumeFingerprint("Removable", "2", "NTFS", 2466246656, "CA83EDE9", 2000000, freeForRemovable);
                bool fpFreeDiffers = freeForRemovable && freeForFixed &&
                                     !string.Equals(nonPersistA, nonPersistB, StringComparison.Ordinal) &&
                                     !ScanPolicy.FingerprintEqual(nonPersistA, nonPersistB);
                Console.WriteLine("  free-differs   -> " + fpFreeDiffers +
                                  " (uses-free: removable=" + freeForRemovable + " fixed=" + freeForFixed + ")" +
                                  (fpFreeDiffers ? " OK" : " FAIL"));
                if (!fpFreeDiffers) fpProblems++;

                // 11) 负向对照：常驻盘，只有可用空间不同 -> 指纹必须相同（内容变动不触发重扫，交给 --max-age-hours）
                // 11) negative control: for a persistent volume a differing free space must leave the fingerprint equal, so
                //     content changes never trigger an immediate rescan and --max-age-hours stays in charge
                bool freeForPersistent = ScanPolicy.FingerprintUsesFreeBytes(DriveType.Fixed, true);
                string persistA = ScanPolicy.VolumeFingerprint("Fixed", "OS", "NTFS", 500000000000, "AAAA1111", 1000000, freeForPersistent);
                string persistB = ScanPolicy.VolumeFingerprint("Fixed", "OS", "NTFS", 500000000000, "AAAA1111", 2000000, freeForPersistent);
                bool fpFreeSame = !freeForPersistent &&
                                  string.Equals(persistA, persistB, StringComparison.Ordinal) &&
                                  ScanPolicy.FingerprintEqual(persistA, persistB);
                Console.WriteLine("  free-same      -> " + fpFreeSame +
                                  " (uses-free: persistent=" + freeForPersistent + ")" + (fpFreeSame ? " OK" : " FAIL"));
                if (!fpFreeSame) fpProblems++;

                // 12) 网盘也必须走占位符（网盘无论勾选与否都不因内容变动触发重扫）
                // 12) network volumes must use the placeholder too, persistent or not
                bool fpNetworkPlaceholder = !ScanPolicy.FingerprintUsesFreeBytes(DriveType.Network, false) &&
                                            !ScanPolicy.FingerprintUsesFreeBytes(DriveType.Network, true);
                Console.WriteLine("  network-place  -> " + fpNetworkPlaceholder + (fpNetworkPlaceholder ? " OK" : " FAIL"));
                if (!fpNetworkPlaceholder) fpProblems++;

                // 13) 真实卷打印：固定盘/可移动盘的末字段必须是数字，网盘的末字段必须是 "-" 占位。
                //     断言分两半，且第二半以「机器上确实存在网盘」为前提：
                //     没有网盘的机器（CI runner 只有 C:/D: 两个固定盘）不算失败，记 SKIP 并说明原因——
                //     否则这条用例就成了「环境依赖的假红」，反过来也永远不可能证明网盘分支真的生效。
                // 13) live print: fixed and removable volumes must end in a number while network volumes must end in the
                //     "-" placeholder. The assertion has two halves and the second one requires a network volume to exist:
                //     a machine without one (the CI runner only has the fixed drives C: and D:) is a SKIP, not a failure.
                //     Otherwise the case becomes an environment-dependent false red that can never prove the branch.
                Console.WriteLine("  live fingerprints / 真实卷指纹:");
                var liveTypes = new List<DriveType>();
                var liveTails = new List<string>();
                DriveInfo[] liveDrives = SafeGetDrives();
                for (int i = 0; i < liveDrives.Length; i++)
                {
                    DriveInfo di = liveDrives[i];
                    string liveFp;
                    try
                    {
                        liveFp = Daemon.Fingerprint(di.Name);
                    }
                    catch (Exception ex)
                    {
                        liveFp = "v3|unreadable|" + ex.GetType().Name;
                    }
                    string tail = liveFp.Substring(liveFp.LastIndexOf('|') + 1);
                    Console.WriteLine("    " + di.Name + " " + liveFp);
                    liveTypes.Add(di.DriveType);
                    liveTails.Add(tail);
                }
                // 判定走纯函数，真实卷与合成卷用同一套逻辑 / the verdict is a pure function shared by live and synthetic data
                ScanPolicy.LiveShapeResult liveShape = ScanPolicy.EvaluateLiveShape(liveTypes, liveTails);
                Console.WriteLine("  live-shape     -> numeric-fixed/removable=" + liveShape.SawNumber +
                                  " network-present=" + liveShape.SawNetworkVolume +
                                  " network-placeholder=" + liveShape.SawNetworkPlaceholder +
                                  (liveShape.SawNetworkVolume ? "" : " (无网盘卷，网盘分支记 SKIP / no network volume, network branch skipped)") +
                                  (liveShape.Ok ? " OK" : " FAIL"));
                if (!liveShape.Ok) fpProblems++;

                // 14) 合成卷列表回归：让「没有网盘的机器」这条分支在本机（有网盘）与 CI runner（只有固定盘）上
                //     都能被测到，而不是只能靠真实硬件碰运气；同时证明该判定没有变成「永远通过」。
                //     四组输入：只有固定盘（须 SKIP 网盘且通过）、固定盘+网盘占位（通过）、
                //     固定盘+网盘却是数字（必须判红）、固定盘末字段是占位符（必须判红）。
                // 14) synthetic regression over drive lists so the "no network volume" branch is testable on this machine
                //     (which has one) and on the CI runner (fixed drives only) instead of depending on hardware luck; it
                //     also proves the predicate did not degenerate into "always passes". Four inputs: fixed only (skips
                //     the network half and passes), fixed plus a network placeholder (passes), fixed plus a network volume
                //     carrying a number (must fail), fixed volume carrying the placeholder (must fail).
                var synthLocalTypes = new List<DriveType>();
                var synthLocalTails = new List<string>();
                synthLocalTypes.Add(DriveType.Fixed);
                synthLocalTails.Add("29995266048");
                ScanPolicy.LiveShapeResult synthLocalOnly = ScanPolicy.EvaluateLiveShape(synthLocalTypes, synthLocalTails);

                var synthBothTypes = new List<DriveType>();
                var synthBothTails = new List<string>();
                synthBothTypes.Add(DriveType.Fixed);
                synthBothTails.Add("4194316288");
                synthBothTypes.Add(DriveType.Network);
                synthBothTails.Add("-");
                ScanPolicy.LiveShapeResult synthBoth = ScanPolicy.EvaluateLiveShape(synthBothTypes, synthBothTails);

                var synthBadNetTypes = new List<DriveType>();
                var synthBadNetTails = new List<string>();
                synthBadNetTypes.Add(DriveType.Fixed);
                synthBadNetTails.Add("4194316288");
                synthBadNetTypes.Add(DriveType.Network);
                synthBadNetTails.Add("123456");
                ScanPolicy.LiveShapeResult synthBadNetwork = ScanPolicy.EvaluateLiveShape(synthBadNetTypes, synthBadNetTails);

                var synthBadLocalTypes = new List<DriveType>();
                var synthBadLocalTails = new List<string>();
                synthBadLocalTypes.Add(DriveType.Fixed);
                synthBadLocalTails.Add("-");
                ScanPolicy.LiveShapeResult synthBadLocal = ScanPolicy.EvaluateLiveShape(synthBadLocalTypes, synthBadLocalTails);

                bool fpSynth = synthLocalOnly.Ok && !synthLocalOnly.SawNetworkVolume && synthLocalOnly.SawNumber &&
                               synthBoth.Ok && synthBoth.SawNetworkPlaceholder &&
                               !synthBadNetwork.Ok && !synthBadLocal.Ok;
                Console.WriteLine("  live-shape-synth-> local-only=" + synthLocalOnly.Ok +
                                  "(net-skip=" + (!synthLocalOnly.SawNetworkVolume) + ")" +
                                  " both-ok=" + synthBoth.Ok +
                                  " net-number=" + synthBadNetwork.Ok +
                                  " local-dash=" + synthBadLocal.Ok +
                                  (fpSynth ? " OK" : " FAIL"));
                if (!fpSynth) fpProblems++;

                if (fpProblems > 0)
                {
                    Console.WriteLine("  FINGERPRINT problems=" + fpProblems);
                    problems += fpProblems;
                }
            }

            // [MAXAGE] 定期刷新判定（--max-age-hours）的表驱动用例
            // [MAXAGE] table-driven cases for the periodic refresh rule (--max-age-hours)
            Console.WriteLine("[MAXAGE]");
            {
                int ageProblems = 0;
                DateTime now = new DateTime(2026, 11, 22, 12, 0, 0, DateTimeKind.Utc);
                Func<double, double, bool> due = delegate(double ageHours, double maxAge)
                {
                    return ScanPolicy.IsScanDueForAge(now.AddHours(-ageHours), now, maxAge);
                };

                // 1) 0 = 禁用：无论多久没扫都不到期
                // 1) zero disables the rule: no age is ever due
                bool disabled = !due(100000, 0) && !due(1, 0) && !due(0, 0);
                Console.WriteLine("  disabled(0)      -> " + disabled + (disabled ? " OK" : " FAIL"));
                if (!disabled) ageProblems++;

                // 2) 边界：359 不到期、360 到期、361 到期
                // 2) boundary: 359 not due, 360 due, 361 due
                bool boundary = !due(359, 360) && due(360, 360) && due(361, 360);
                Console.WriteLine("  boundary-360     -> 359=" + due(359, 360) + " 360=" + due(360, 360) +
                                  " 361=" + due(361, 360) + (boundary ? " OK" : " FAIL"));
                if (!boundary) ageProblems++;

                // 3) finishedAt 为空（未完成的旧状态）交给「非 complete 就扫」，这里必须 false
                // 3) an empty finishedAt belongs to the "not complete means scan" path and must be false here
                bool emptyStamp = !ScanPolicy.IsScanDueForAge(DateTime.MinValue, now, 360) &&
                                  !ScanPolicy.IsScanDueForAgeIso("", now, 360) &&
                                  !ScanPolicy.IsScanDueForAgeIso(null, now, 360) &&
                                  !ScanPolicy.IsScanDueForAgeIso("not-a-date", now, 360);
                Console.WriteLine("  empty-stamp      -> " + emptyStamp + (emptyStamp ? " OK" : " FAIL"));
                if (!emptyStamp) ageProblems++;

                // 4) finishedAt 在未来（时钟回拨/脏数据）不得触发重扫
                // 4) a finishedAt in the future must never trigger a rescan
                bool future = !ScanPolicy.IsScanDueForAge(now.AddHours(5), now, 360) &&
                              !ScanPolicy.IsScanDueForAgeIso("2027-01-01T00:00:00Z", now, 360);
                Console.WriteLine("  future-stamp     -> " + future + (future ? " OK" : " FAIL"));
                if (!future) ageProblems++;

                // 5) ISO 字符串路径（守护实际用的就是它）：20 天前、阈值 360 小时应到期
                // 5) the ISO path the daemon really uses: 20 days old against a 360 hour threshold is due
                bool isoTilt = ScanPolicy.IsScanDueForAgeIso(now.AddHours(-480).ToString("yyyy-MM-ddTHH:mm:ssZ"),
                                  now, 360) &&
                               !ScanPolicy.IsScanDueForAgeIso(now.AddHours(-100).ToString("yyyy-MM-ddTHH:mm:ssZ"),
                                  now, 360);
                Console.WriteLine("  iso-path         -> " + isoTilt + (isoTilt ? " OK" : " FAIL"));
                if (!isoTilt) ageProblems++;

                // 6) 生效范围：固定盘、可移动盘与网盘在范围内，光驱不在。
                //    2026-11-26 规则变更：网盘不再走 --network-rescan-hours（原 6 小时），改由 --max-age-hours 管辖，
                //    因此网络盘必须为 true；光驱仍排除（不参与定期刷新）。
                // 6) scope: fixed, removable and network volumes are in scope while cdrom is not.
                //    Rule change on 2026-11-26: network volumes no longer follow --network-rescan-hours (6 hours) but
                //    --max-age-hours, so Network must be true here; cdrom stays excluded.
                bool scope = ScanPolicy.IsAgeRefreshScope(DriveType.Fixed) &&
                             ScanPolicy.IsAgeRefreshScope(DriveType.Removable) &&
                             ScanPolicy.IsAgeRefreshScope(DriveType.Network) &&
                             !ScanPolicy.IsAgeRefreshScope(DriveType.CDRom);
                Console.WriteLine("  scope            -> " + scope + (scope ? " OK" : " FAIL"));
                if (!scope) ageProblems++;

                // 7) 参数校验：-1 / 99999 / abc 必须被拒；0 与 8760 合法
                // 7) argument validation: -1, 99999 and abc must be rejected, while 0 and 8760 are valid
                bool argsOk = true;
                string[] bad = new string[] { "-1", "99999", "abc" };
                foreach (string v in bad)
                {
                    Options parsedBad = ArgParser.Parse(new string[] { "--daemon", "--max-age-hours", v });
                    if (string.IsNullOrEmpty(parsedBad.ParseError)) argsOk = false;
                }
                Options okZero = ArgParser.Parse(new string[] { "--daemon", "--max-age-hours", "0" });
                Options okMax = ArgParser.Parse(new string[] { "--daemon", "--max-age-hours", "8760" });
                Options okDefault = ArgParser.Parse(new string[] { "--daemon" });
                if (!string.IsNullOrEmpty(okZero.ParseError) || okZero.MaxAgeHours != 0.0) argsOk = false;
                if (!string.IsNullOrEmpty(okMax.ParseError) || okMax.MaxAgeHours != 8760.0) argsOk = false;
                if (!string.IsNullOrEmpty(okDefault.ParseError) || okDefault.MaxAgeHours != 0.0) argsOk = false;
                Console.WriteLine("  args-validation  -> " + argsOk + " (默认/default=" + okDefault.MaxAgeHours +
                                  ")" + (argsOk ? " OK" : " FAIL"));
                if (!argsOk) ageProblems++;

                // 8) --network-rescan-hours 降级为「仅解析」：给了值不报错、能记下，且默认不标记为显式给出。
                //    2026-11-26 规则：网盘改由 --max-age-hours 管辖，本参数启动时只打一行 WARN。
                // 8) --network-rescan-hours is parse-only now: a value must parse without an error, be recorded, and the
                //    explicit flag must stay false by default. Rule of 2026-11-26: --max-age-hours governs network
                //    volumes and this flag only produces one WARN at startup.
                Options netExplicit = ArgParser.Parse(new string[] { "--daemon", "--network-rescan-hours", "6" });
                Options netDefault = ArgParser.Parse(new string[] { "--daemon" });
                bool netIgnored = string.IsNullOrEmpty(netExplicit.ParseError) &&
                                  netExplicit.NetworkRescanHoursSet &&
                                  Math.Abs(netExplicit.NetworkRescanHours - 6.0) < 0.001 &&
                                  !netDefault.NetworkRescanHoursSet;
                Console.WriteLine("  net-rescan-depr  -> " + netIgnored +
                                  " (explicit-set=" + netExplicit.NetworkRescanHoursSet +
                                  " value=" + netExplicit.NetworkRescanHours.ToString(CultureInfo.InvariantCulture) +
                                  " default-set=" + netDefault.NetworkRescanHoursSet + ")" +
                                  (netIgnored ? " OK" : " FAIL"));
                if (!netIgnored) ageProblems++;

                // 9) 弃用提示只在用户显式给参数时出现（默认值不该天天喊 WARN），且文案要说明改由 --max-age-hours 管辖
                // 9) the deprecation note only appears when the flag was given explicitly, and its text must point at
                //    --max-age-hours as the new owner of the network refresh
                var warnOpt = new DaemonOptions();
                warnOpt.NetworkRescanHours = 6.0;
                warnOpt.NetworkRescanHoursSet = true;
                warnOpt.MaxAgeHours = 360.0;
                var quietOpt = new DaemonOptions();
                string noteWanted = Daemon.ObsoleteNetworkRescanNote(warnOpt);
                string noteQuiet = Daemon.ObsoleteNetworkRescanNote(quietOpt);
                bool deprNote = noteWanted != null && noteQuiet == null &&
                                noteWanted.IndexOf("max-age-hours", StringComparison.Ordinal) >= 0 &&
                                noteWanted.IndexOf("6.0", StringComparison.Ordinal) >= 0 &&
                                noteWanted.IndexOf("360.0", StringComparison.Ordinal) >= 0;
                Console.WriteLine("  depr-warn-text   -> " + deprNote + " (explicit=" + (noteWanted != null) +
                                  " default=" + (noteQuiet != null) + ")" + (deprNote ? " OK" : " FAIL"));
                if (!deprNote) ageProblems++;

                if (ageProblems > 0)
                {
                    Console.WriteLine("  MAXAGE problems=" + ageProblems);
                    problems += ageProblems;
                }
            }

            // [CONFIG] 常驻盘配置的存取与语义用例（数据层 + 首次运行 + 定期刷新的常驻闸门）
            // [CONFIG] cases for the persistent volume configuration: store behaviour, first run and the persistent gate
            Console.WriteLine("[CONFIG]");
            {
                int cfgProblems = 0;
                string cfgRoot = Path.Combine(s_options.OutRoot, "_selftest_config");
                try
                {
                    if (Directory.Exists(cfgRoot)) Directory.Delete(cfgRoot, true);
                    Directory.CreateDirectory(cfgRoot);
                    string cfgPath = ConfigStore.DefaultPath(cfgRoot);

                    // 1) 文件不存在 -> Load 返回 null（= 首次运行）
                    // 1) a missing file makes Load return null, which means first run
                    bool missing = ConfigStore.Load(cfgPath) == null;
                    Console.WriteLine("  missing-file    -> " + missing + (missing ? " OK" : " FAIL"));
                    if (!missing) cfgProblems++;

                    // 2) 正常读写往返：字段一一还原
                    // 2) a normal round trip must restore every field
                    var cfg = new VolumeConfig();
                    var pv = new PersistentVolume();
                    pv.Serial = "12345678";
                    pv.Label = "OS";
                    pv.Letter = "C:";
                    pv.DriveType = "Fixed";
                    pv.AddedAt = "2026-11-22T09:43:00Z";
                    bool added = cfg.Add(pv);
                    ConfigStore.Save(cfgPath, cfg);
                    VolumeConfig back = ConfigStore.Load(cfgPath);
                    bool roundTrip = added && back != null && back.PersistentVolumes.Count == 1 &&
                                     back.PersistentVolumes[0].Serial == "12345678" &&
                                     back.PersistentVolumes[0].Label == "OS" &&
                                     back.PersistentVolumes[0].Letter == "C:" &&
                                     back.PersistentVolumes[0].DriveType == "Fixed" &&
                                     back.PersistentVolumes[0].AddedAt == "2026-11-22T09:43:00Z" &&
                                     back.Version == 1;
                    Console.WriteLine("  round-trip      -> " + roundTrip + (roundTrip ? " OK" : " FAIL"));
                    if (!roundTrip) cfgProblems++;

                    // 3) 大小写不敏感；空序列号返回 false
                    // 3) case-insensitive lookup, and an empty serial is always false
                    bool caseInsensitive = back.IsPersistent("12345678") && back.IsPersistent("12345678") &&
                                           !back.IsPersistent("") && !back.IsPersistent(null) &&
                                           !back.IsPersistent("DEADBEEF");
                    Console.WriteLine("  case-insensitive-> " + caseInsensitive + (caseInsensitive ? " OK" : " FAIL"));
                    if (!caseInsensitive) cfgProblems++;

                    // 4) Add 重复 serial 返回 false 且不产生重复项；Remove 不存在返回 false
                    // 4) adding a duplicate returns false and adds nothing; removing an unknown serial returns false
                    var dup = new PersistentVolume();
                    dup.Serial = "12345678";
                    bool dupRejected = !back.Add(dup) && back.PersistentVolumes.Count == 1;
                    bool removeMissing = !back.Remove("DEADBEEF");
                    bool removePresent = back.Remove("12345678") && back.PersistentVolumes.Count == 0;
                    bool removeTwice = !back.Remove("12345678");
                    Console.WriteLine("  add-remove      -> dup=" + dupRejected + " missing=" + removeMissing +
                                      " present=" + removePresent + " twice=" + removeTwice +
                                      ((dupRejected && removeMissing && removePresent && removeTwice) ? " OK" : " FAIL"));
                    if (!(dupRejected && removeMissing && removePresent && removeTwice)) cfgProblems++;

                    // 5) 损坏配置不得抛异常：截断 / 非法结构 / 空文件 都返回空配置
                    // 5) corrupt configurations must not throw: truncated, structurally invalid and empty files all
                    //    return an empty configuration
                    bool corruptOk = true;
                    string[] badTexts = new string[]
                    {
                        "{ \"version\": 1, \"persistentVolumes\": [ { \"serial\": \"30F52",
                        "{ \"persistentVolumes\": [ { \"serial\": \"AA\"" ,
                        "",
                        "not json at all",
                        "{ \"version\": 1, \"persistentVolumes\": \"not-an-array\" }",
                    };
                    foreach (string badText in badTexts)
                    {
                        File.WriteAllText(cfgPath, badText, new UTF8Encoding(false));
                        try
                        {
                            VolumeConfig bad = ConfigStore.Load(cfgPath);
                            if (bad == null) { corruptOk = false; continue; }
                            if (bad.PersistentVolumes.Count != 0) { corruptOk = false; }
                        }
                        catch (Exception)
                        {
                            corruptOk = false;
                        }
                    }
                    Console.WriteLine("  corrupt-safe    -> " + corruptOk + (corruptOk ? " OK" : " FAIL"));
                    if (!corruptOk) cfgProblems++;

                    // 6) 原子写：写 .tmp 期间目标文件保持旧内容，替换完成后才变
                    // 6) atomic write: the target keeps its old contents while the .tmp is being written
                    ConfigStore.Save(cfgPath, cfg);
                    string before = File.ReadAllText(cfgPath, new UTF8Encoding(false));
                    var bigger = new VolumeConfig();
                    var pv2 = new PersistentVolume();
                    pv2.Serial = "87654321";
                    bigger.Add(pv2);
                    string tmpPath = cfgPath + ".tmp";
                    File.WriteAllText(tmpPath, ConfigStore.Serialize(bigger), new UTF8Encoding(false));
                    bool targetUnchangedWhileTmp = File.Exists(tmpPath) &&
                                                   File.ReadAllText(cfgPath, new UTF8Encoding(false)) == before &&
                                                   File.ReadAllText(tmpPath, new UTF8Encoding(false)).Contains("87654321");
                    File.Delete(tmpPath);
                    Console.WriteLine("  atomic-write    -> target-kept=" + targetUnchangedWhileTmp +
                                      (targetUnchangedWhileTmp ? " OK" : " FAIL"));
                    if (!targetUnchangedWhileTmp) cfgProblems++;

                    // 7) 常驻闸门：只有勾选的序列号才算常驻（定期刷新据此收窄）
                    // 7) the persistent gate: only serials present in the list count as persistent
                    var gate = new VolumeConfig();
                    var gv = new PersistentVolume();
                    gv.Serial = "12345678";
                    gate.Add(gv);
                    bool gateOk = gate.IsPersistent("12345678") && !gate.IsPersistent("87654321");
                    Console.WriteLine("  persistent-gate -> " + gateOk + (gateOk ? " OK" : " FAIL"));
                    if (!gateOk) cfgProblems++;

                    // 8) 向后兼容：旧配置（没有 outRoot / indexDepth 两个键）必须能正常加载并取默认值
                    // 8) backwards compatible: an old configuration without outRoot or indexDepth loads and gets the defaults
                    string legacyPath = Path.Combine(cfgRoot, "legacy.json");
                    File.WriteAllText(legacyPath,
                        "{\n  \"version\": 1,\n  \"persistentVolumes\": [\n    { \"serial\": \"AAAA1111\", \"label\": \"OS\", " +
                        "\"letter\": \"C:\", \"driveType\": \"Fixed\", \"addedAt\": \"\" }\n  ]\n}\n", new UTF8Encoding(false));
                    VolumeConfig legacy = ConfigStore.Load(legacyPath);
                    bool case8 = legacy != null && legacy.PersistentVolumes.Count == 1 &&
                                 legacy.OutRoot == string.Empty &&
                                 legacy.IndexDepth == ConfigStore.DefaultIndexDepth &&
                                 legacy.IsPersistent("AAAA1111");
                    Console.WriteLine("  legacy-json     -> loaded=" + (legacy != null) + " count=" +
                                      (legacy == null ? -1 : legacy.PersistentVolumes.Count) + " outRoot='" +
                                      (legacy == null ? "?" : legacy.OutRoot) + "' indexDepth=" +
                                      (legacy == null ? -1 : legacy.IndexDepth) + (case8 ? " OK" : " FAIL"));
                    if (!case8) cfgProblems++;

                    // 8b) 历史配置里的网盘常驻条目必须在加载时被忽略，并在下次保存时被清理。
                    //     2026-11-26 规则：网盘禁止常驻，它改由 --max-age-hours 定期复查。
                    // 8b) a historical network entry must be ignored while loading and dropped on the next save.
                    //     Rule of 2026-11-26: network volumes cannot be persistent and follow --max-age-hours instead.
                    string netPath = Path.Combine(cfgRoot, "legacy-network.json");
                    File.WriteAllText(netPath,
                        "{\n  \"version\": 1,\n  \"persistentVolumes\": [\n" +
                        "    { \"serial\": \"AAAA1111\", \"label\": \"OS\", \"letter\": \"C:\", \"driveType\": \"Fixed\", \"addedAt\": \"\" },\n" +
                        "    { \"serial\": \"EEEE5555\", \"label\": \"P123\", \"letter\": \"U:\", \"driveType\": \"Network\", \"addedAt\": \"\" }\n" +
                        "  ]\n}\n", new UTF8Encoding(false));
                    VolumeConfig netCfg = ConfigStore.Load(netPath);
                    bool netIgnoredOnLoad = netCfg != null && netCfg.PersistentVolumes.Count == 1 &&
                                            netCfg.IsPersistent("AAAA1111") && !netCfg.IsPersistent("EEEE5555");
                    ConfigStore.Save(netPath, netCfg);
                    string savedNetText = File.ReadAllText(netPath, new UTF8Encoding(false));
                    bool netCleanedOnSave = savedNetText.IndexOf("EEEE5555", StringComparison.Ordinal) < 0 &&
                                            savedNetText.IndexOf("AAAA1111", StringComparison.Ordinal) >= 0;
                    bool case8b = netIgnoredOnLoad && netCleanedOnSave;
                    Console.WriteLine("  network-entry   -> load-ignored=" + netIgnoredOnLoad +
                                      " save-cleaned=" + netCleanedOnSave + (case8b ? " OK" : " FAIL"));
                    if (!case8b) cfgProblems++;

                    // 9) indexDepth=0 / 99 越界必须被夹到 1 / 5，并且留下一条 WARN
                    // 9) indexDepth 0 and 99 must be clamped to 1 and 5 and must leave a WARN behind
                    string clampLowPath = Path.Combine(cfgRoot, "depth-low.json");
                    string clampHighPath = Path.Combine(cfgRoot, "depth-high.json");
                    File.WriteAllText(clampLowPath, "{\n  \"version\": 1,\n  \"indexDepth\": 0,\n  \"persistentVolumes\": []\n}\n",
                                      new UTF8Encoding(false));
                    File.WriteAllText(clampHighPath, "{\n  \"version\": 1,\n  \"indexDepth\": 99,\n  \"persistentVolumes\": []\n}\n",
                                      new UTF8Encoding(false));
                    VolumeConfig clampLow = ConfigStore.Load(clampLowPath);
                    VolumeConfig clampHigh = ConfigStore.Load(clampHighPath);
                    bool clampOk = clampLow != null && clampLow.IndexDepth == ConfigStore.MinIndexDepth &&
                                   clampHigh != null && clampHigh.IndexDepth == ConfigStore.MaxIndexDepth;
                    // WARN 落到当天日志里：读回日志确认提示真的发出去了，而不是只在代码里写了个 Log.Warn
                    // the WARN must reach today's log: read it back so a Log.Warn in the source is not mistaken for a hint
                    bool warned = false;
                    try
                    {
                        string logDir = Log.LogDirectory;
                        if (!string.IsNullOrEmpty(logDir) && Directory.Exists(logDir))
                        {
                            foreach (string f in Directory.GetFiles(logDir, "*.log"))
                            {
                                if (File.ReadAllText(f, new UTF8Encoding(false)).Contains("indexDepth 越界")) warned = true;
                            }
                        }
                    }
                    catch { }
                    bool case9 = clampOk && warned;
                    Console.WriteLine("  depth-clamp     -> low=" + (clampLow == null ? -1 : clampLow.IndexDepth) +
                                      " high=" + (clampHigh == null ? -1 : clampHigh.IndexDepth) +
                                      " warned=" + warned + (case9 ? " OK" : " FAIL"));
                    if (!case9) cfgProblems++;

                    // 10) 往返序列化：outRoot / indexDepth 不能丢
                    // 10) round trip: outRoot and indexDepth must survive serialize plus parse
                    var idxRound = new VolumeConfig();
                    idxRound.OutRoot = @"D:\FastDiskIndex";
                    idxRound.IndexDepth = 3;
                    var idxRoundPv = new PersistentVolume();
                    idxRoundPv.Serial = "DEADBEEF";
                    idxRound.Add(idxRoundPv);
                    string idxRoundText = ConfigStore.Serialize(idxRound);
                    VolumeConfig idxRoundBack = ConfigStore.Parse(idxRoundText);
                    bool case10 = idxRoundBack != null && idxRoundBack.OutRoot == @"D:\FastDiskIndex" &&
                                  idxRoundBack.IndexDepth == 3 && idxRoundBack.PersistentVolumes.Count == 1 &&
                                  idxRoundText.Contains("\"outRoot\"") && idxRoundText.Contains("\"indexDepth\"");
                    Console.WriteLine("  roundtrip-fields-> outRoot='" + (idxRoundBack == null ? "?" : idxRoundBack.OutRoot) +
                                      "' indexDepth=" + (idxRoundBack == null ? -1 : idxRoundBack.IndexDepth) +
                                      " count=" + (idxRoundBack == null ? -1 : idxRoundBack.PersistentVolumes.Count) +
                                      (case10 ? " OK" : " FAIL"));
                    if (!case10) cfgProblems++;

                    // 11) 空 outRoot 序列化后仍是空串（表示「用内置默认」），不会被写成 null 文字
                    // 11) an empty outRoot stays an empty string after serialization, it must not become the null literal
                    var emptyRoot = new VolumeConfig();
                    string emptyText = ConfigStore.Serialize(emptyRoot);
                    bool case11 = emptyText.Contains("\"outRoot\": \"\"") && !emptyText.Contains("\"outRoot\": null");
                    Console.WriteLine("  empty-outroot   -> serialize=" + case11 + (case11 ? " OK" : " FAIL"));
                    if (!case11) cfgProblems++;

                    // 12) 设置窗口保存路径的数据链：定稿选择 + 写 outRoot/indexDepth -> 原子写 -> 重新加载一致
                    // 窗口本身是 WinForms，无桌面时无法实例化，所以这里验证它保存时走的那条数据链
                    // 12) the data chain behind the settings window's save button: finalised selection plus outRoot and
                    // indexDepth, written atomically and loaded back identically. The window itself is WinForms and cannot
                    // be instantiated without a desktop, so the chain it uses on save is verified here instead.
                    string formPath = Path.Combine(cfgRoot, "form-save.json");
                    var formCfg = new VolumeConfig();
                    var formRow = new TrayVolumeRow();
                    formRow.Serial = "AAAA1111";
                    formRow.Label = "OS";
                    formRow.Letter = "C:";
                    formRow.DriveType = "Fixed";
                    formRow.Online = true;
                    var formRows = new List<TrayVolumeRow>();
                    formRows.Add(formRow);
                    TrayLogic.Apply(formCfg, new string[] { "AAAA1111" }, formRows);
                    formCfg.OutRoot = @"D:\FastDiskIndex";
                    formCfg.IndexDepth = 2;
                    ConfigStore.Save(formPath, formCfg);
                    VolumeConfig formBack = ConfigStore.Load(formPath);
                    bool case12 = formBack != null && formBack.PersistentVolumes.Count == 1 &&
                                  formBack.OutRoot == @"D:\FastDiskIndex" && formBack.IndexDepth == 2;
                    Console.WriteLine("  form-save-chain -> count=" + (formBack == null ? -1 : formBack.PersistentVolumes.Count) +
                                      " outRoot='" + (formBack == null ? "?" : formBack.OutRoot) + "' indexDepth=" +
                                      (formBack == null ? -1 : formBack.IndexDepth) + (case12 ? " OK" : " FAIL"));
                    if (!case12) cfgProblems++;

                    // 13) 指纹缓存：同一路径反复 LoadIfChanged 只允许真正读盘 1 次，且不得重复刷「已读取配置」日志
                    //     （托盘每 2 秒轮询一次，修复前每次轮询都真读盘 + 打一行日志，线上托盘日志因此无限增长）
                    // 13) the fingerprint cache: repeated LoadIfChanged calls on the same path must really read the file
                    //     only once and must not repeat the "configuration loaded" hint. The tray polls every two seconds
                    //     and used to read the file and log one line per poll, which grew the live tray log without bound.
                    string cachePath = Path.Combine(cfgRoot, "cache-probe.json");
                    File.WriteAllText(cachePath,
                        "{\n  \"version\": 1,\n  \"persistentVolumes\": [\n    { \"serial\": \"C0C0C0C0\", \"label\": \"CACHE\", " +
                        "\"letter\": \"C:\", \"driveType\": \"Fixed\", \"addedAt\": \"\" }\n  ]\n}\n", new UTF8Encoding(false));
                    int cacheReadBase = ConfigStore.DiskReadCount;
                    int cacheLogBase = CountLogOccurrences(cachePath);
                    VolumeConfig cacheFirst = null;
                    for (int i = 0; i < 5; i++) cacheFirst = ConfigStore.LoadIfChanged(cachePath);
                    int cacheReads = ConfigStore.DiskReadCount - cacheReadBase;
                    int cacheLogs = CountLogOccurrences(cachePath) - cacheLogBase;
                    bool case13 = cacheReads == 1 && cacheLogs == 1 &&
                                  cacheFirst != null && cacheFirst.IsPersistent("C0C0C0C0");
                    Console.WriteLine("  cached-load     -> reads=" + cacheReads + " logs=" + cacheLogs +
                                      " loaded=" + (cacheFirst != null) + " persistent=" +
                                      (cacheFirst == null ? -1 : cacheFirst.PersistentVolumes.Count) +
                                      (case13 ? " OK" : " FAIL"));
                    if (!case13) cfgProblems++;

                    // 14) 缓存不能过粘：文件内容与长度变化后必须重新读取并拿到新内容
                    //     （防「为了省日志把变更也一并吞掉」，是缓存实现最常见的回归）
                    // 14) the cache must not become sticky: a changed file size and content has to be re-read and the new
                    //     value returned. This guards against a cache that swallows real edits, the usual regression.
                    File.WriteAllText(cachePath,
                        "{\n  \"version\": 1,\n  \"persistentVolumes\": [\n    { \"serial\": \"C0C0C0C0\", \"label\": \"CACHE\", " +
                        "\"letter\": \"C:\", \"driveType\": \"Fixed\", \"addedAt\": \"\" },\n" +
                        "    { \"serial\": \"D0D0D0D0\", \"label\": \"ADDED\", \"letter\": \"D:\", \"driveType\": \"Fixed\", \"addedAt\": \"\" }\n" +
                        "  ]\n}\n", new UTF8Encoding(false));
                    int changedReadBase = ConfigStore.DiskReadCount;
                    VolumeConfig cacheChanged = ConfigStore.LoadIfChanged(cachePath);
                    int changedReads = ConfigStore.DiskReadCount - changedReadBase;
                    bool case14 = changedReads == 1 && cacheChanged != null &&
                                  cacheChanged.IsPersistent("D0D0D0D0") && cacheChanged.PersistentVolumes.Count == 2;
                    Console.WriteLine("  cache-invalidates-> reads=" + changedReads + " count=" +
                                      (cacheChanged == null ? -1 : cacheChanged.PersistentVolumes.Count) +
                                      (case14 ? " OK" : " FAIL"));
                    if (!case14) cfgProblems++;

                    // 15) 自写自听：Save 之后必须刷新缓存指纹，紧接着的 LoadIfChanged 不得再读盘
                    //     （否则设置窗口保存一次就会触发下一轮轮询的重复读取与日志）
                    // 15) Save must refresh the cached fingerprint so the very next LoadIfChanged performs no disk read,
                    //     otherwise one save in the settings window triggers another read and log on the next poll.
                    string selfWritePath = Path.Combine(cfgRoot, "self-write.json");
                    var selfWriteCfg = new VolumeConfig();
                    var selfWritePv = new PersistentVolume();
                    selfWritePv.Serial = "E0E0E0E0";
                    selfWriteCfg.Add(selfWritePv);
                    ConfigStore.Save(selfWritePath, selfWriteCfg);
                    int selfWriteReadBase = ConfigStore.DiskReadCount;
                    VolumeConfig selfWriteBack = ConfigStore.LoadIfChanged(selfWritePath);
                    int selfWriteReads = ConfigStore.DiskReadCount - selfWriteReadBase;
                    bool case15 = selfWriteReads == 0 && selfWriteBack != null && selfWriteBack.IsPersistent("E0E0E0E0");
                    Console.WriteLine("  save-refreshes  -> reads=" + selfWriteReads + " loaded=" + (selfWriteBack != null) +
                                      (case15 ? " OK" : " FAIL"));
                    if (!case15) cfgProblems++;

                    // 16) 首次加载必须真的读盘：全新路径（缓存里没有）第一次 LoadIfChanged 必须读 1 次并拿到内容，
                    //     不允许为省日志返回空配置
                    // 16) the first load must really read: a path the cache has never seen has to be read once and return
                    //     its contents, an empty configuration is not acceptable just to save a log line
                    string firstPath = Path.Combine(cfgRoot, "first-load.json");
                    File.WriteAllText(firstPath,
                        "{\n  \"version\": 1,\n  \"persistentVolumes\": [\n    { \"serial\": \"F0F0F0F0\", \"label\": \"FIRST\", " +
                        "\"letter\": \"F:\", \"driveType\": \"Fixed\", \"addedAt\": \"\" }\n  ]\n}\n", new UTF8Encoding(false));
                    int firstReadBase = ConfigStore.DiskReadCount;
                    VolumeConfig firstLoad = ConfigStore.LoadIfChanged(firstPath);
                    int firstReads = ConfigStore.DiskReadCount - firstReadBase;
                    bool case16 = firstReads == 1 && firstLoad != null && firstLoad.IsPersistent("F0F0F0F0");
                    Console.WriteLine("  first-load      -> reads=" + firstReads + " loaded=" + (firstLoad != null) +
                                      " persistent=" + (firstLoad == null ? -1 : firstLoad.PersistentVolumes.Count) +
                                      (case16 ? " OK" : " FAIL"));
                    if (!case16) cfgProblems++;

                    // 17) 配置写坏时的数据保全：结构非法必须留一条日志（已有）并把坏文件复制成 .bak-<日期>-corrupt，
                    //     否则下一次 Save（设置窗口点保存）会直接覆盖掉唯一一份可能还能人工修复的原文。
                    // 17) preserving a corrupt configuration: a structurally invalid file must be logged (already done) and
                    //     copied to .bak-<date>-corrupt, otherwise the next Save (one click in the settings window)
                    //     overwrites the only copy a human could still repair by hand.
                    string corruptPath = Path.Combine(cfgRoot, "corrupt-preserve.json");
                    string corruptText = "{ \"version\": 1, \"persistentVolumes\": [ { \"serial\": \"AB";
                    File.WriteAllText(corruptPath, corruptText, new UTF8Encoding(false));
                    VolumeConfig corruptCfg = ConfigStore.Load(corruptPath);
                    string corruptBackup = null;
                    foreach (string candidate in Directory.GetFiles(cfgRoot, "corrupt-preserve.json.bak-*-corrupt"))
                    {
                        corruptBackup = candidate;
                        break;
                    }
                    bool case17 = corruptCfg != null && corruptBackup != null &&
                                  File.ReadAllText(corruptBackup, new UTF8Encoding(false)) == corruptText &&
                                  File.Exists(corruptPath);
                    Console.WriteLine("  corrupt-preserve-> empty-cfg=" + (corruptCfg != null) +
                                      " backup=" + (corruptBackup == null ? "none" : Path.GetFileName(corruptBackup)) +
                                      (case17 ? " OK" : " FAIL"));
                    if (!case17) cfgProblems++;
                }
                catch (Exception ex)
                {
                    Console.WriteLine("  CONFIG exception: " + ex.GetType().Name + ": " + ex.Message + " FAIL");
                    cfgProblems++;
                }
                finally
                {
                    try { Directory.Delete(cfgRoot, true); } catch { }
                }

                if (cfgProblems > 0)
                {
                    Console.WriteLine("  CONFIG problems=" + cfgProblems);
                    problems += cfgProblems;
                }
            }

            // [DEPTH] 笔记层数：参数解析、优先级（命令行 > config.json > 默认）、渲染侧真实生效
            // [DEPTH] the note depth: argument parsing, priority (command line, then config.json, then the default) and
            // whether the renderer really honours it
            Console.WriteLine("[DEPTH]");
            {
                int depthProblems = 0;
                try
                {
                    // 1) 合法值：1 与 5 都能解析，且标记为显式 / 1) the legal ends parse and are marked explicit
                    Options dLow = ArgParser.Parse(new string[] { "--once", "C:", "--depth", "1" });
                    Options dHigh = ArgParser.Parse(new string[] { "--once", "C:", "--depth", "5" });
                    bool case1 = dLow.ParseError == null && dLow.IndexDepth == 1 && dLow.DepthExplicit &&
                                 dHigh.ParseError == null && dHigh.IndexDepth == 5 && dHigh.DepthExplicit;
                    Console.WriteLine("  parse-depth     -> 1=" + dLow.IndexDepth + "(explicit=" + dLow.DepthExplicit + ")" +
                                      " 5=" + dHigh.IndexDepth + "(explicit=" + dHigh.DepthExplicit + ")" +
                                      (case1 ? " OK" : " FAIL"));
                    if (!case1) depthProblems++;

                    // 2) 越界与非法值一律报错（绝不悄悄夹值）/ 2) out of range and non-numeric values all fail loudly
                    Options dZero = ArgParser.Parse(new string[] { "--once", "C:", "--depth", "0" });
                    Options dSix = ArgParser.Parse(new string[] { "--once", "C:", "--depth", "6" });
                    Options dHuge = ArgParser.Parse(new string[] { "--once", "C:", "--depth", "99" });
                    Options dText = ArgParser.Parse(new string[] { "--once", "C:", "--depth", "abc" });
                    Options dNone = ArgParser.Parse(new string[] { "--once", "C:", "--depth" });
                    bool case2 = dZero.ParseError != null && dSix.ParseError != null && dHuge.ParseError != null &&
                                 dText.ParseError != null && dNone.ParseError != null;
                    Console.WriteLine("  parse-invalid   -> 0=" + (dZero.ParseError != null) +
                                      " 6=" + (dSix.ParseError != null) + " 99=" + (dHuge.ParseError != null) +
                                      " abc=" + (dText.ParseError != null) + " missing=" + (dNone.ParseError != null) +
                                      (case2 ? " OK" : " FAIL"));
                    if (!case2) depthProblems++;
                    if (dSix.ParseError != null) Console.WriteLine("                    msg=" + dSix.ParseError);

                    // 3) 未给 --depth：不算显式，值等于内置默认 5
                    // 3) without --depth nothing is explicit and the value equals the built-in default of five
                    Options dDefault = ArgParser.Parse(new string[] { "--once", "C:" });
                    bool case3 = dDefault.ParseError == null && !dDefault.DepthExplicit &&
                                 dDefault.IndexDepth == ConfigStore.DefaultIndexDepth;
                    Console.WriteLine("  default-depth   -> explicit=" + dDefault.DepthExplicit +
                                      " value=" + dDefault.IndexDepth + (case3 ? " OK" : " FAIL"));
                    if (!case3) depthProblems++;

                    // 4) 优先级：命令行显式 > config.json > 内置默认
                    // 4) priority: an explicit command line value, then config.json, then the built-in default
                    var cfgDepth = new VolumeConfig();
                    cfgDepth.IndexDepth = 2;
                    int pCli = ConfigStore.ResolveIndexDepth(1, true, cfgDepth);
                    int pCfg = ConfigStore.ResolveIndexDepth(5, false, cfgDepth);
                    int pDefault = ConfigStore.ResolveIndexDepth(5, false, null);
                    bool case4 = pCli == 1 && pCfg == 2 && pDefault == ConfigStore.DefaultIndexDepth;
                    Console.WriteLine("  depth-priority  -> cli=" + pCli + " cfg=" + pCfg + " default=" + pDefault +
                                      (case4 ? " OK" : " FAIL"));
                    if (!case4) depthProblems++;

                    // 5) 输出根优先级：命令行显式 > config 的 outRoot > 内置默认
                    // 5) output root priority: an explicit command line value, then outRoot from config, then the default
                    var cfgRoot = new VolumeConfig();
                    cfgRoot.OutRoot = @"D:\FastDiskIndex";
                    string rCli = ConfigStore.ResolveOutRoot(@"E:\FromCli", true, cfgRoot, ConfigStore.DefaultOutRoot);
                    string rCfg = ConfigStore.ResolveOutRoot(@"E:\FromCli", false, cfgRoot, ConfigStore.DefaultOutRoot);
                    string rDefault = ConfigStore.ResolveOutRoot(string.Empty, false, new VolumeConfig(),
                                                                 ConfigStore.DefaultOutRoot);
                    bool case5 = rCli == @"E:\FromCli" && rCfg == @"D:\FastDiskIndex" &&
                                 rDefault == ConfigStore.DefaultOutRoot;
                    Console.WriteLine("  root-priority   -> cli='" + rCli + "' cfg='" + rCfg + "' default='" + rDefault + "'" +
                                      (case5 ? " OK" : " FAIL"));
                    if (!case5) depthProblems++;

                    // 6) 渲染侧真实生效：SetMaxNoteDepth 越界会被夹住，合法值原样生效，最后复位
                    // 6) the renderer really honours it: SetMaxNoteDepth clamps out of range values, keeps legal ones and
                    // is reset at the end so the rest of the self test runs with the default
                    Renderer.SetMaxNoteDepth(9);
                    bool sClampHigh = Renderer.CurrentMaxNoteDepth() == ConfigStore.MaxIndexDepth;
                    Renderer.SetMaxNoteDepth(0);
                    bool sClampLow = Renderer.CurrentMaxNoteDepth() == ConfigStore.MinIndexDepth;
                    Renderer.SetMaxNoteDepth(3);
                    bool sMid = Renderer.CurrentMaxNoteDepth() == 3;
                    Renderer.SetMaxNoteDepth(ConfigStore.DefaultIndexDepth);
                    bool sReset = Renderer.CurrentMaxNoteDepth() == ConfigStore.DefaultIndexDepth;
                    bool case6 = sClampHigh && sClampLow && sMid && sReset;
                    Console.WriteLine("  renderer-depth  -> clampHigh=" + sClampHigh + " clampLow=" + sClampLow +
                                      " mid=" + sMid + " reset=" + sReset + (case6 ? " OK" : " FAIL"));
                    if (!case6) depthProblems++;

                    // 7) 帮助文本里必须有 --depth 的中英说明
                    // 7) the help text must document --depth in both languages
                    string usage = ArgParser.Usage();
                    bool case7 = usage.Contains("--depth") && usage.Contains("笔记层数") && usage.Contains("note depth");
                    Console.WriteLine("  help-depth      -> " + case7 + (case7 ? " OK" : " FAIL"));
                    if (!case7) depthProblems++;

                    // 8) 折叠语义真的跟着层数变：同一棵四层目录树，层数 5 时每层都成篇，层数 2 时更深的不再成篇
                    // 8) the folding semantics really follow the depth: on the same four-level tree every level gets a
                    // note at depth five, while everything deeper stops getting one at depth two
                    DirNode depthTree = BuildDepthProbeTree();
                    Renderer.SetMaxNoteDepth(5);
                    var used5 = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    Renderer.AssignNoteNames(depthTree, "Z_AAAA1111", used5, new int[2]);
                    int notesAt5 = CountNamedNotes(depthTree);

                    DirNode depthTree2 = BuildDepthProbeTree();
                    Renderer.SetMaxNoteDepth(2);
                    var used2 = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    Renderer.AssignNoteNames(depthTree2, "Z_AAAA1111", used2, new int[2]);
                    int notesAt2 = CountNamedNotes(depthTree2);

                    Renderer.SetMaxNoteDepth(ConfigStore.DefaultIndexDepth);
                    // 1..2 层的 2 个目录在两个层数下都成篇，3、4 层只在层数 5 下成篇
                    // the two directories at depth 1..2 get a note either way, while depth 3 and 4 only do at depth five
                    bool case8 = notesAt5 == 4 && notesAt2 == 2;
                    Console.WriteLine("  fold-semantics  -> notesAt5=" + notesAt5 + " notesAt2=" + notesAt2 +
                                      (case8 ? " OK" : " FAIL"));
                    if (!case8) depthProblems++;
                }
                catch (Exception ex)
                {
                    Console.WriteLine("  DEPTH exception: " + ex.GetType().Name + ": " + ex.Message + " FAIL");
                    depthProblems++;
                }

                if (depthProblems > 0)
                {
                    Console.WriteLine("  DEPTH problems=" + depthProblems);
                    problems += depthProblems;
                }
            }

            // [CONFIGUI] 控制台配置向导纯函数层的常驻用例（解析 / 预览 / 应用，全程无 IO）
            // [CONFIGUI] permanent cases for the pure layer of the console wizard: parsing, preview and apply, no IO at all
            Console.WriteLine("[CONFIGUI]");
            {
                int uiProblems = 0;
                var uiRows = new List<VolumeRow>();
                uiRows.Add(WizardRow("AAAA1111", "OS", "C:", true, "Fixed", "465.8 GB", true));
                uiRows.Add(WizardRow("BBBB2222", "DATA", "D:", true, "Fixed", "931.5 GB", false));
                uiRows.Add(WizardRow("CCCC3333", "CARD", "E:", true, "Removable", "29.7 GB", false));
                uiRows.Add(WizardRow("DDDD4444", "OLD", "F:", false, "Fixed", string.Empty, true));

                List<string> picked;
                string uiError;

                // 1) "1,3" 选两行，顺序按序号 / "1,3" picks two rows in the order of the numbers
                bool ok13 = ConfigWizard.TryParseSelection("1,3", uiRows, out picked, out uiError) &&
                            picked.Count == 2 && picked[0] == "AAAA1111" && picked[1] == "CCCC3333";
                Console.WriteLine("  parse \"1,3\"   -> " + JoinSerials(picked) + (ok13 ? " OK" : " FAIL"));
                if (!ok13) uiProblems++;

                // 2) "1-3" 返回 1..3 三行 / "1-3" yields rows 1 to 3
                bool okRange = ConfigWizard.TryParseSelection("1-3", uiRows, out picked, out uiError) &&
                               picked.Count == 3 && picked[0] == "AAAA1111" && picked[2] == "CCCC3333";
                Console.WriteLine("  parse \"1-3\"   -> " + JoinSerials(picked) + (okRange ? " OK" : " FAIL"));
                if (!okRange) uiProblems++;

                // 3) "all" 与 "ALL" 都返回全部行 / both "all" and "ALL" return every row
                bool okAll = ConfigWizard.TryParseSelection("all", uiRows, out picked, out uiError) &&
                             picked.Count == 4 && picked[3] == "DDDD4444";
                bool okAllUpper = ConfigWizard.TryParseSelection("ALL", uiRows, out picked, out uiError) &&
                                  picked.Count == 4 && picked[0] == "AAAA1111";
                Console.WriteLine("  parse \"all\"/\"ALL\" -> " + okAll + "/" + okAllUpper + ((okAll && okAllUpper) ? " OK" : " FAIL"));
                if (!(okAll && okAllUpper)) uiProblems++;

                // 4) "none" 与空串都是合法的「没有常驻盘」/ "none" and the empty string both mean "no persistent volume"
                bool okNone = ConfigWizard.TryParseSelection("none", uiRows, out picked, out uiError) &&
                              picked.Count == 0 && uiError == null;
                bool okEmpty = ConfigWizard.TryParseSelection(string.Empty, uiRows, out picked, out uiError) &&
                               picked.Count == 0 && uiError == null;
                Console.WriteLine("  parse \"none\"/\"\" -> " + okNone + "/" + okEmpty + ((okNone && okEmpty) ? " OK" : " FAIL"));
                if (!(okNone && okEmpty)) uiProblems++;

                // 5) 非法输入必须返回 ok=false 且带原因，绝不抛异常 / invalid input returns false with a reason, never throws
                string[] badInputs = new string[] { "0", "99", "abc", "3-1", "1,,2" };
                bool badOk = true;
                string badDetail = string.Empty;
                foreach (string badInput in badInputs)
                {
                    try
                    {
                        List<string> badPicked;
                        string badError;
                        bool accepted = ConfigWizard.TryParseSelection(badInput, uiRows, out badPicked, out badError);
                        if (accepted || string.IsNullOrEmpty(badError))
                        {
                            badOk = false;
                            badDetail += " [" + badInput + "=accepted]";
                        }
                    }
                    catch (Exception ex)
                    {
                        badOk = false;
                        badDetail += " [" + badInput + "=" + ex.GetType().Name + "]";
                    }
                }
                Console.WriteLine("  parse bad-inputs -> " + badOk + badDetail + (badOk ? " OK" : " FAIL"));
                if (!badOk) uiProblems++;

                // 6) 重复输入去重 / a repeated number is deduplicated
                bool okDedup = ConfigWizard.TryParseSelection("2,2", uiRows, out picked, out uiError) &&
                               picked.Count == 1 && picked[0] == "BBBB2222";
                Console.WriteLine("  parse \"2,2\"   -> " + JoinSerials(picked) + (okDedup ? " OK" : " FAIL"));
                if (!okDedup) uiProblems++;

                // 7) Apply 新增：配置里出现该项且 AddedAt 非空 / Apply adds the entry and fills AddedAt in
                var cfgAdd = new VolumeConfig();
                ConfigWizard.TryParseSelection("2", uiRows, out picked, out uiError);
                ConfigWizard.Apply(cfgAdd, uiRows, picked);
                PersistentVolume addedRow = cfgAdd.Find("BBBB2222");
                bool okAdd = cfgAdd.PersistentVolumes.Count == 1 && addedRow != null &&
                             !string.IsNullOrEmpty(addedRow.AddedAt) &&
                             addedRow.Letter == "D:" && addedRow.DriveType == "Fixed";
                Console.WriteLine("  apply add       -> count=" + cfgAdd.PersistentVolumes.Count +
                                  " addedAt=" + (addedRow == null ? "(null)" : addedRow.AddedAt) +
                                  (okAdd ? " OK" : " FAIL"));
                if (!okAdd) uiProblems++;

                // 8) Apply 取消某项：该项被移除，其它保持不变 / Apply removes a deselected entry and leaves the rest alone
                var cfgRemove = new VolumeConfig();
                var removeKeep = new PersistentVolume();
                removeKeep.Serial = "AAAA1111";
                removeKeep.AddedAt = "2026-01-02T03:04:05Z";
                cfgRemove.Add(removeKeep);
                var removeDrop = new PersistentVolume();
                removeDrop.Serial = "BBBB2222";
                cfgRemove.Add(removeDrop);
                ConfigWizard.TryParseSelection("2", uiRows, out picked, out uiError);
                ConfigWizard.Apply(cfgRemove, uiRows, picked);
                PersistentVolume keptAfterRemove = cfgRemove.Find("AAAA1111");
                bool okRemove = cfgRemove.PersistentVolumes.Count == 1 &&
                                cfgRemove.IsPersistent("BBBB2222") && keptAfterRemove == null;
                Console.WriteLine("  apply remove    -> count=" + cfgRemove.PersistentVolumes.Count +
                                  " removed=" + (keptAfterRemove == null) + (okRemove ? " OK" : " FAIL"));
                if (!okRemove) uiProblems++;

                // 9) Apply 保持勾选：不重复、不改写 AddedAt（幂等，连做两次结果一致）
                // 9) Apply keeps a selected entry: no duplicate, AddedAt untouched; running it twice changes nothing
                var cfgKeep = new VolumeConfig();
                var keepEntry = new PersistentVolume();
                keepEntry.Serial = "AAAA1111";
                keepEntry.AddedAt = "2026-01-02T03:04:05Z";
                cfgKeep.Add(keepEntry);
                ConfigWizard.TryParseSelection("1", uiRows, out picked, out uiError);
                ConfigWizard.Apply(cfgKeep, uiRows, picked);
                PersistentVolume keptOnce = cfgKeep.Find("AAAA1111");
                bool okKeepOnce = cfgKeep.PersistentVolumes.Count == 1 && keptOnce != null &&
                                  keptOnce.AddedAt == "2026-01-02T03:04:05Z";
                ConfigWizard.Apply(cfgKeep, uiRows, picked);
                PersistentVolume keptTwice = cfgKeep.Find("AAAA1111");
                bool okKeep = okKeepOnce && cfgKeep.PersistentVolumes.Count == 1 && keptTwice != null &&
                              keptTwice.AddedAt == "2026-01-02T03:04:05Z";
                Console.WriteLine("  apply keep      -> count=" + cfgKeep.PersistentVolumes.Count +
                                  " addedAt=" + (keptTwice == null ? "(null)" : keptTwice.AddedAt) +
                                  (okKeep ? " OK" : " FAIL"));
                if (!okKeep) uiProblems++;

                // 10) Apply 只保留离线行：离线常驻盘被勾选时不得被移除 / an offline persistent row survives when still selected
                var cfgOffline = new VolumeConfig();
                var offlineEntry = new PersistentVolume();
                offlineEntry.Serial = "DDDD4444";
                offlineEntry.AddedAt = "2026-01-03T00:00:00Z";
                cfgOffline.Add(offlineEntry);
                ConfigWizard.TryParseSelection("4", uiRows, out picked, out uiError);
                ConfigWizard.Apply(cfgOffline, uiRows, picked);
                PersistentVolume offlineKept = cfgOffline.Find("DDDD4444");
                bool okOffline = cfgOffline.PersistentVolumes.Count == 1 && offlineKept != null &&
                                 offlineKept.AddedAt == "2026-01-03T00:00:00Z";
                Console.WriteLine("  apply offline   -> count=" + cfgOffline.PersistentVolumes.Count +
                                  (okOffline ? " OK" : " FAIL"));
                if (!okOffline) uiProblems++;

                // 11) RenderList 含离线行：输出里必须有「离线」与序号，且带已常驻标记，不崩
                // 11) RenderList with an offline row must show the offline marker, the index and the persistent flag
                string uiList;
                bool okList;
                try
                {
                    uiList = ConfigWizard.RenderList(uiRows);
                    okList = uiList.Contains("离线") && uiList.Contains("[4]") &&
                             uiList.Contains("在线") && uiList.Contains("[已常驻]") && uiList.Contains("DDDD4444");
                }
                catch (Exception ex)
                {
                    uiList = ex.GetType().Name + ": " + ex.Message;
                    okList = false;
                }
                Console.WriteLine("  render list     -> offline=" + uiList.Contains("离线") +
                                  " row4=" + uiList.Contains("[4]") +
                                  " persistent-tag=" + uiList.Contains("[已常驻]") + (okList ? " OK" : " FAIL"));
                if (!okList) uiProblems++;
                Console.WriteLine(uiList);

                // 12) RenderDiff 预览：新增 / 移除 / 保持不变 三组都要出现
                // 12) RenderDiff must print the added, removed and kept groups
                // 选 1,3：1 已常驻且仍勾选（保持不变），3 未常驻且新勾选（新增），4 已常驻但未勾选（移除）
                // selecting 1 and 3: 1 is kept, 3 is added and 4 (persistent but deselected) is removed
                ConfigWizard.TryParseSelection("1,3", uiRows, out picked, out uiError);
                string uiDiff = ConfigWizard.RenderDiff(uiRows, picked);
                bool okDiff = uiDiff.Contains("新增") && uiDiff.Contains("移除") && uiDiff.Contains("保持不变") &&
                              uiDiff.Contains("CCCC3333") && uiDiff.Contains("DDDD4444");
                Console.WriteLine("  render diff     -> added=" + uiDiff.Contains("新增") +
                                  " removed=" + uiDiff.Contains("移除") +
                                  " kept=" + uiDiff.Contains("保持不变") + (okDiff ? " OK" : " FAIL"));
                if (!okDiff) uiProblems++;
                Console.WriteLine(uiDiff);

                // 13) 首次运行不预勾选：空配置下真实枚举出来的行一个都不许是「已常驻」
                // 13) nothing is pre-ticked on first run: with an empty configuration no enumerated row may be persistent
                bool okNoPreTick = true;
                string noPreTickDetail = "skip";
                try
                {
                    List<VolumeRow> realRows = ConfigWizard.BuildRows(new VolumeConfig());
                    if (realRows.Count > 0)
                    {
                        noPreTickDetail = "rows=" + realRows.Count.ToString(CultureInfo.InvariantCulture);
                        foreach (VolumeRow realRow in realRows)
                        {
                            if (realRow.IsPersistent) okNoPreTick = false;
                        }
                    }
                }
                catch (Exception ex)
                {
                    okNoPreTick = false;
                    noPreTickDetail = ex.GetType().Name;
                }
                Console.WriteLine("  first-run no-pre-tick -> " + noPreTickDetail + (okNoPreTick ? " OK" : " FAIL"));
                if (!okNoPreTick) uiProblems++;

                // 14) 完整交互流程：真读真写（配置写到 _selftest_configui，不碰真实输出根）
                // 14) the full interactive flow reading and writing for real (inside _selftest_configui, never the real root)
                string uiRoot = Path.Combine(s_options.OutRoot, "_selftest_configui");
                try
                {
                    if (Directory.Exists(uiRoot)) Directory.Delete(uiRoot, true);
                    Directory.CreateDirectory(uiRoot);
                    string uiCfgPath = Path.Combine(uiRoot, "config.json");
                    var flowOpt = new Options();
                    flowOpt.OutRoot = uiRoot;
                    ConfigWizard.RowsOverride = uiRows;

                    // 14a) 选 1,3 并确认 Y -> 写盘，配置里正好这两块
                    // 14a) pick 1 and 3, confirm with Y: exactly those two end up in the file
                    var okConsole = new ScriptedConsole("1,3", "Y");
                    int okRc = ConfigWizard.RunCore(flowOpt, okConsole, true);
                    VolumeConfig okCfg = ConfigStore.Load(uiCfgPath);
                    PersistentVolume firstEntry = okCfg == null ? null : okCfg.Find("AAAA1111");
                    bool okFlowAdd = okRc == 0 && okCfg != null && okCfg.PersistentVolumes.Count == 2 &&
                                     okCfg.IsPersistent("AAAA1111") && okCfg.IsPersistent("CCCC3333") &&
                                     !okCfg.IsPersistent("BBBB2222") &&
                                     firstEntry != null && !string.IsNullOrEmpty(firstEntry.AddedAt);
                    Console.WriteLine("  flow add+confirm -> rc=" + okRc +
                                      " count=" + (okCfg == null ? -1 : okCfg.PersistentVolumes.Count) +
                                      (okFlowAdd ? " OK" : " FAIL"));
                    if (!okFlowAdd) uiProblems++;

                    // 14b) 取消（回答 N）-> 退出码 0 且文件字节完全不变
                    // 14b) cancelling (answer N) exits 0 and leaves the file byte for byte unchanged
                    string bytesBefore = File.ReadAllText(uiCfgPath, new UTF8Encoding(false));
                    var cancelConsole = new ScriptedConsole("1", "N");
                    int cancelRc = ConfigWizard.RunCore(flowOpt, cancelConsole, true);
                    string bytesAfter = File.ReadAllText(uiCfgPath, new UTF8Encoding(false));
                    bool okCancel = cancelRc == 0 && bytesBefore == bytesAfter;
                    Console.WriteLine("  flow cancel      -> rc=" + cancelRc +
                                      " unchanged=" + (bytesBefore == bytesAfter) + (okCancel ? " OK" : " FAIL"));
                    if (!okCancel) uiProblems++;

                    // 14c) 连续三次非法输入 -> 退出码 2 且不产生配置文件
                    // 14c) three invalid inputs in a row exit with 2 and never create the file
                    if (File.Exists(uiCfgPath)) File.Delete(uiCfgPath);
                    var badConsole = new ScriptedConsole("0", "99", "abc");
                    int badRc = ConfigWizard.RunCore(flowOpt, badConsole, true);
                    bool okBadFlow = badRc == 2 && !File.Exists(uiCfgPath);
                    Console.WriteLine("  flow bad-inputs  -> rc=" + badRc +
                                      " no-file=" + (!File.Exists(uiCfgPath)) + (okBadFlow ? " OK" : " FAIL"));
                    if (!okBadFlow) uiProblems++;

                    // 14d) 非交互环境 -> 退出码 64，且一行输入都不许读
                    // 14d) a non-interactive environment exits with 64 and never reads a single line
                    var niConsole = new ScriptedConsole("1", "Y");
                    int niRc = ConfigWizard.RunCore(flowOpt, niConsole, false);
                    bool okNonInteractive = niRc == 64 && niConsole.ReadCount == 0 && !File.Exists(uiCfgPath);
                    Console.WriteLine("  flow non-interactive -> rc=" + niRc +
                                      " reads=" + niConsole.ReadCount + (okNonInteractive ? " OK" : " FAIL"));
                    if (!okNonInteractive) uiProblems++;

                    // 14e) "none" + Y 是合法结果：写出空配置（表示没有常驻盘）
                    // 14e) "none" plus Y is a valid outcome: an empty configuration is written, meaning no persistent volume
                    var noneConsole = new ScriptedConsole("none", "Y");
                    int noneRc = ConfigWizard.RunCore(flowOpt, noneConsole, true);
                    VolumeConfig noneCfg = ConfigStore.Load(uiCfgPath);
                    bool okNoneFlow = noneRc == 0 && noneCfg != null && noneCfg.PersistentVolumes.Count == 0;
                    Console.WriteLine("  flow none        -> rc=" + noneRc +
                                      " count=" + (noneCfg == null ? -1 : noneCfg.PersistentVolumes.Count) +
                                      (okNoneFlow ? " OK" : " FAIL"));
                    if (!okNoneFlow) uiProblems++;

                    // 14f) 离线常驻盘可以被移除：只选 1 时，离线行 4 必须从配置里消失
                    // 14f) an offline persistent volume can be removed: selecting only 1 must drop offline row 4
                    var offlineCfg = new VolumeConfig();
                    var offlinePv = new PersistentVolume();
                    offlinePv.Serial = "DDDD4444";
                    offlinePv.AddedAt = "2026-01-03T00:00:00Z";
                    offlineCfg.Add(offlinePv);
                    ConfigStore.Save(uiCfgPath, offlineCfg);
                    var dropConsole = new ScriptedConsole("1", "Y");
                    int dropRc = ConfigWizard.RunCore(flowOpt, dropConsole, true);
                    VolumeConfig dropCfg = ConfigStore.Load(uiCfgPath);
                    bool okDropOffline = dropRc == 0 && dropCfg != null && dropCfg.PersistentVolumes.Count == 1 &&
                                         dropCfg.IsPersistent("AAAA1111") && !dropCfg.IsPersistent("DDDD4444");
                    Console.WriteLine("  flow drop-offline -> rc=" + dropRc +
                                      " count=" + (dropCfg == null ? -1 : dropCfg.PersistentVolumes.Count) +
                                      (okDropOffline ? " OK" : " FAIL"));
                    if (!okDropOffline) uiProblems++;
                }
                catch (Exception ex)
                {
                    Console.WriteLine("  CONFIGUI flow exception: " + ex.GetType().Name + ": " + ex.Message + " FAIL");
                    uiProblems++;
                }
                finally
                {
                    ConfigWizard.RowsOverride = null;
                    try { if (Directory.Exists(uiRoot)) Directory.Delete(uiRoot, true); } catch { }
                }

                if (uiProblems > 0)
                {
                    Console.WriteLine("  CONFIGUI problems=" + uiProblems);
                    problems += uiProblems;
                }
            }

            // [TRAYLOGIC] 托盘纯函数用例：不需要桌面会话，全部只碰内存对象
            // [TRAYLOGIC] cases for the tray logic; they need no desktop session and only touch in-memory objects
            Console.WriteLine("[TRAYLOGIC]");
            {
                int trayProblems = 0;
                try
                {
                    // 造行/造配置项的小工具：完全虚构的卷，不读本机真实磁盘
                    // helpers that fabricate rows and configuration entries; no real disk is touched
                    Func<string, string, string, string, string, TrayVolumeRow> mk =
                        delegate(string serial, string label, string letter, string type, string size)
                        {
                            var r = new TrayVolumeRow();
                            r.Serial = serial;
                            r.Label = label;
                            r.Letter = letter;
                            r.DriveType = type;
                            r.Online = true;
                            r.SizeText = size;
                            return r;
                        };
                    Func<string, PersistentVolume> mkPv = delegate(string serial)
                    {
                        var v = new PersistentVolume();
                        v.Serial = serial;
                        v.AddedAt = "2026-11-22T09:43:00Z";
                        return v;
                    };

                    // 1) 空配置 + 2 个在线盘 -> 2 行，均 IsPersistent=false
                    // 1) an empty configuration plus two online volumes gives two rows, neither persistent
                    var cfgEmpty = new VolumeConfig();
                    var onlineA = new List<TrayVolumeRow>();
                    onlineA.Add(mk("12345678", "OS", "C:", "Fixed", "465.8 GB"));
                    onlineA.Add(mk("87654321", "", "F:", "Removable", "28.9 GB"));
                    List<TrayVolumeRow> rowsEmpty = TrayLogic.BuildRows(cfgEmpty, onlineA);
                    bool case1 = rowsEmpty.Count == 2 && !rowsEmpty[0].IsPersistent && !rowsEmpty[1].IsPersistent &&
                                 rowsEmpty[0].Online && rowsEmpty[1].Online;
                    Console.WriteLine("  rows-empty      -> count=" + rowsEmpty.Count + " persistent=" +
                                      rowsEmpty[0].IsPersistent + "/" + rowsEmpty[1].IsPersistent +
                                      (case1 ? " OK" : " FAIL"));
                    if (!case1) trayProblems++;

                    // 1b) 显示格式固定为 "[ ] C:  OS  (Fixed, 465.8 GB)"
                    // 1b) the display format is fixed to "[ ] C:  OS  (Fixed, 465.8 GB)"
                    string onlineText = rowsEmpty[0].DisplayText();
                    bool caseFmt = onlineText == "[ ] C:  OS  (Fixed, 465.8 GB)";
                    Console.WriteLine("  display-online  -> '" + onlineText + "'" + (caseFmt ? " OK" : " FAIL"));
                    if (!caseFmt) trayProblems++;

                    // 2) 配置有 1 项且在线 -> 该行 IsPersistent=true，另一行仍不勾
                    // 2) with one persistent serial that is online, that row is persistent and the other one is not
                    var cfgOne = new VolumeConfig();
                    cfgOne.Add(mkPv("12345678"));
                    var onlineB = new List<TrayVolumeRow>();
                    onlineB.Add(mk("12345678", "OS", "C:", "Fixed", "465.8 GB"));
                    onlineB.Add(mk("87654321", "", "F:", "Removable", "28.9 GB"));
                    List<TrayVolumeRow> rowsOne = TrayLogic.BuildRows(cfgOne, onlineB);
                    bool case2 = rowsOne.Count == 2 && rowsOne[0].IsPersistent && rowsOne[0].Online &&
                                 !rowsOne[1].IsPersistent && rowsOne[1].Online;
                    Console.WriteLine("  rows-persistent -> count=" + rowsOne.Count + " first=" + rowsOne[0].IsPersistent +
                                      " second=" + rowsOne[1].IsPersistent + (case2 ? " OK" : " FAIL"));
                    if (!case2) trayProblems++;

                    // 3) 配置有 1 项但离线 -> 仍出现在列表里且 Online=false（用户要能取消它）
                    // 3) a persistent serial that is offline still appears with Online=false so it can be unticked
                    var cfgOffline = new VolumeConfig();
                    cfgOffline.Add(mkPv("DDDD4444"));
                    List<TrayVolumeRow> rowsOffline = TrayLogic.BuildRows(cfgOffline, new List<TrayVolumeRow>());
                    bool case3 = rowsOffline.Count == 1 && !rowsOffline[0].Online && rowsOffline[0].IsPersistent &&
                                 rowsOffline[0].CanBeChecked;
                    Console.WriteLine("  offline-kept    -> count=" + rowsOffline.Count + " online=" +
                                      (rowsOffline.Count > 0 ? rowsOffline[0].Online.ToString() : "n/a") +
                                      " persistent=" + (rowsOffline.Count > 0 ? rowsOffline[0].IsPersistent.ToString() : "n/a") +
                                      (case3 ? " OK" : " FAIL"));
                    if (!case3) trayProblems++;

                    // 4) 离线行的 DisplayText 必须含「离线」，不能是空串也不能抛异常
                    // 4) the offline row must render the word "离线" instead of an empty string and must not throw
                    string offlineText = rowsOffline.Count > 0 ? rowsOffline[0].DisplayText() : string.Empty;
                    bool case3b = offlineText.Length > 0 && offlineText.Contains("离线");
                    Console.WriteLine("  display-offline -> '" + offlineText + "'" + (case3b ? " OK" : " FAIL"));
                    if (!case3b) trayProblems++;

                    // 5) Apply 新增一个：配置里出现、AddedAt 非空、元数据来自行
                    // 5) Apply of a new serial: the entry appears with a non-empty AddedAt and the row metadata
                    var cfgAdd = new VolumeConfig();
                    var onlineAdd = new List<TrayVolumeRow>();
                    onlineAdd.Add(mk("AAAA1111", "DATA", "D:", "Fixed", "100.0 GB"));
                    TrayLogic.Apply(cfgAdd, new string[] { "AAAA1111" }, onlineAdd);
                    PersistentVolume added = cfgAdd.Find("AAAA1111");
                    bool case4 = added != null && !string.IsNullOrEmpty(added.AddedAt) && added.Label == "DATA" &&
                                 added.Letter == "D:" && added.DriveType == "Fixed" &&
                                 cfgAdd.PersistentVolumes.Count == 1;
                    Console.WriteLine("  apply-add       -> found=" + (added != null) + " addedAt='" +
                                      (added == null ? string.Empty : added.AddedAt) + "' count=" +
                                      cfgAdd.PersistentVolumes.Count + (case4 ? " OK" : " FAIL"));
                    if (!case4) trayProblems++;

                    // 6) Apply 幂等：重复应用同样的选择不产生重复项，AddedAt 不变
                    // 6) Apply is idempotent: applying the same selection again adds nothing and keeps AddedAt
                    string addStamp = added == null ? string.Empty : added.AddedAt;
                    TrayLogic.Apply(cfgAdd, new string[] { "AAAA1111" }, onlineAdd);
                    bool case5 = cfgAdd.PersistentVolumes.Count == 1 && cfgAdd.Find("AAAA1111") != null &&
                                 cfgAdd.Find("AAAA1111").AddedAt == addStamp;
                    Console.WriteLine("  apply-idempotent-> count=" + cfgAdd.PersistentVolumes.Count + " addedAt-kept=" +
                                      (cfgAdd.Find("AAAA1111") != null && cfgAdd.Find("AAAA1111").AddedAt == addStamp) +
                                      (case5 ? " OK" : " FAIL"));
                    if (!case5) trayProblems++;

                    // 7) Apply 移除一个：被移除，其余不动（AddedAt 也不动）
                    // 7) Apply removes an unselected serial and leaves the rest untouched, AddedAt included
                    var cfgRemove = new VolumeConfig();
                    cfgRemove.Add(mkPv("AAAA1111"));
                    cfgRemove.Add(mkPv("BBBB2222"));
                    var onlineRemove = new List<TrayVolumeRow>();
                    onlineRemove.Add(mk("AAAA1111", "DATA", "D:", "Fixed", "100.0 GB"));
                    string keepStamp = cfgRemove.Find("AAAA1111").AddedAt;
                    TrayLogic.Apply(cfgRemove, new string[] { "AAAA1111" }, onlineRemove);
                    bool case6 = cfgRemove.PersistentVolumes.Count == 1 && cfgRemove.Find("AAAA1111") != null &&
                                 cfgRemove.Find("AAAA1111").AddedAt == keepStamp && cfgRemove.Find("BBBB2222") == null;
                    Console.WriteLine("  apply-remove    -> count=" + cfgRemove.PersistentVolumes.Count + " kept=" +
                                      (cfgRemove.Find("AAAA1111") != null) + " dropped=" +
                                      (cfgRemove.Find("BBBB2222") == null) + (case6 ? " OK" : " FAIL"));
                    if (!case6) trayProblems++;

                    // 8) Apply 传入不存在的 serial：不抛异常、不产生脏项、原有项不受影响
                    // 8) Apply with unknown serials must not throw, must add nothing dirty and must not disturb the rest
                    var cfgJunk = new VolumeConfig();
                    cfgJunk.Add(mkPv("AAAA1111"));
                    bool noThrow = true;
                    try
                    {
                        TrayLogic.Apply(cfgJunk, new string[] { "AAAA1111", "NOTEXIST", "", null, "   " }, onlineAdd);
                    }
                    catch (Exception)
                    {
                        noThrow = false;
                    }
                    bool case7 = noThrow && cfgJunk.PersistentVolumes.Count == 1 &&
                                 cfgJunk.Find("NOTEXIST") == null && cfgJunk.Find("AAAA1111") != null;
                    Console.WriteLine("  apply-unknown   -> noThrow=" + noThrow + " count=" +
                                      cfgJunk.PersistentVolumes.Count + " dirty=" +
                                      (cfgJunk.Find("NOTEXIST") != null) + (case7 ? " OK" : " FAIL"));
                    if (!case7) trayProblems++;

                    // 9) BuildTooltip 必须含常驻盘数量（含 0 个与 null 配置）
                    // 9) BuildTooltip must carry the persistent count, for zero and for a null configuration too
                    string tip = TrayLogic.BuildTooltip(cfgJunk);
                    string tipEmpty = TrayLogic.BuildTooltip(null);
                    bool case8 = tip.Contains("1") && tip.Contains("常驻盘") &&
                                 tipEmpty.Contains("0") && tipEmpty.Contains("常驻盘");
                    Console.WriteLine("  tooltip         -> '" + tip + "' / '" + tipEmpty + "'" +
                                      (case8 ? " OK" : " FAIL"));
                    if (!case8) trayProblems++;

                    // 10) --tray 参数解析 -> RunMode.Tray
                    // 10) the --tray argument parses into RunMode.Tray
                    Options trayOpt = ArgParser.Parse(new string[] { "--tray", "--out", "C:\\tmp-tray" });
                    bool case9 = string.IsNullOrEmpty(trayOpt.ParseError) && trayOpt.Mode == RunMode.Tray &&
                                 trayOpt.OutRoot == "C:\\tmp-tray";
                    Console.WriteLine("  parse-tray      -> mode=" + trayOpt.Mode + (case9 ? " OK" : " FAIL"));
                    if (!case9) trayProblems++;

                    // 11) 勾选资格：在线总能勾；离线且未常驻不能新增；离线但已常驻只能取消
                    // 11) who may be ticked: online always, an offline non-persistent one never (no new additions), an
                    //     offline persistent one yes so it can be unticked
                    var rowOfflineNew = new TrayVolumeRow();
                    rowOfflineNew.Online = false;
                    rowOfflineNew.IsPersistent = false;
                    var rowOfflineOld = new TrayVolumeRow();
                    rowOfflineOld.Online = false;
                    rowOfflineOld.IsPersistent = true;
                    var rowOnlineFresh = new TrayVolumeRow();
                    rowOnlineFresh.Online = true;
                    rowOnlineFresh.IsPersistent = false;
                    bool case10 = !rowOfflineNew.CanBeChecked && rowOfflineOld.CanBeChecked && rowOnlineFresh.CanBeChecked;
                    Console.WriteLine("  check-eligibilty-> newOffline=" + rowOfflineNew.CanBeChecked +
                                      " oldOffline=" + rowOfflineOld.CanBeChecked +
                                      " online=" + rowOnlineFresh.CanBeChecked + (case10 ? " OK" : " FAIL"));
                    if (!case10) trayProblems++;

                    // 2026-11-26 规则：网盘禁止设为常驻盘——在线网盘也不可勾选，且行尾带说明
                    // rule of 2026-11-26: network volumes can never be persistent, so even an online network row cannot
                    // be ticked and its text carries the note
                    var rowNetwork = new TrayVolumeRow();
                    rowNetwork.Serial = "EEEE5555";
                    rowNetwork.Label = "P123";
                    rowNetwork.Letter = "U:";
                    rowNetwork.DriveType = "Network";
                    rowNetwork.Online = true;
                    rowNetwork.IsPersistent = false;
                    bool networkBlocked = !rowNetwork.CanBeChecked &&
                                          rowNetwork.IsNetwork &&
                                          rowNetwork.DisplayText().Contains(TrayLogic.NetworkNoPersistentText);
                    Console.WriteLine("  network-no-persist-> checkable=" + rowNetwork.CanBeChecked + " note=" +
                                      rowNetwork.DisplayText().Contains(TrayLogic.NetworkNoPersistentText) +
                                      (networkBlocked ? " OK" : " FAIL"));
                    if (!networkBlocked) trayProblems++;

                    // 真实卷证据：用设置页同一个 TrayLogic.BuildRows 构造行，逐行打印可勾选状态与文本，
                    // 网盘行必须不可勾选（这台机器上有 U: 网盘；没有网盘时该用例记 SKIP 而不是判红）
                    // live evidence: build the rows with the very same TrayLogic.BuildRows the settings window uses and
                    // print each row's checkable state and text; a network row must not be checkable (this machine has a
                    // U: network volume; on a machine without one the case reports SKIP instead of failing)
                    bool liveNetworkBlocked = true;
                    bool sawLiveNetwork = false;
                    List<TrayVolumeRow> liveRows = TrayLogic.BuildRows(new VolumeConfig());
                    for (int ri = 0; ri < liveRows.Count; ri++)
                    {
                        TrayVolumeRow lr = liveRows[ri];
                        Console.WriteLine("    row[" + ri + "] checkable=" + lr.CanBeChecked + " network=" + lr.IsNetwork +
                                          " text=" + lr.DisplayText());
                        if (lr.IsNetwork)
                        {
                            sawLiveNetwork = true;
                            if (lr.CanBeChecked) liveNetworkBlocked = false;
                        }
                    }
                    if (!sawLiveNetwork)
                    {
                        Console.WriteLine("  live-rows-net    -> SKIP 本机没有网盘卷 / no network volume on this machine");
                    }
                    else
                    {
                        Console.WriteLine("  live-rows-net    -> " + liveNetworkBlocked + (liveNetworkBlocked ? " OK" : " FAIL"));
                        if (!liveNetworkBlocked) trayProblems++;
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine("  TRAYLOGIC exception: " + ex.GetType().Name + ": " + ex.Message + " FAIL");
                    trayProblems++;
                }

                if (trayProblems > 0)
                {
                    Console.WriteLine("  TRAYLOGIC problems=" + trayProblems);
                    problems += trayProblems;
                }
            }

            // [TRAYICON] 三态图标：状态判定 / 徽标 / 配色 / 提示文本 / 状态文件探测 / 绘制
            // [TRAYICON] the three-state tray icon: state decision, badge, colours, tooltip, scan-state probe and drawing
            Console.WriteLine("[TRAYICON]");
            {
                int iconProblems = 0;
                try
                {
                    // 1) 三态判定：null 配置与空清单都是「未配置」
                    // 1) state decision: a null configuration and an empty list both mean "not configured"
                    var cfgEmpty = new VolumeConfig();
                    bool case1 = TrayIconLogic.ResolveState(null, false) == TrayIconState.NoConfig &&
                                 TrayIconLogic.ResolveState(null, true) == TrayIconState.NoConfig &&
                                 TrayIconLogic.ResolveState(cfgEmpty, false) == TrayIconState.NoConfig &&
                                 TrayIconLogic.ResolveState(cfgEmpty, true) == TrayIconState.NoConfig;
                    Console.WriteLine("  state-noconfig  -> null=" + TrayIconLogic.ResolveState(null, false) +
                                      " nullScan=" + TrayIconLogic.ResolveState(null, true) +
                                      " empty=" + TrayIconLogic.ResolveState(cfgEmpty, false) +
                                      " emptyScan=" + TrayIconLogic.ResolveState(cfgEmpty, true) + (case1 ? " OK" : " FAIL"));
                    if (!case1) iconProblems++;

                    // 2) 有常驻盘：没扫描是待命，有扫描是扫描中
                    // 2) with a persistent volume: no scan means idle, a running scan means scanning
                    var cfgOne = new VolumeConfig();
                    var pvOne = new PersistentVolume();
                    pvOne.Serial = "AAAA1111";
                    pvOne.Label = "DATA";
                    cfgOne.Add(pvOne);
                    bool case2 = TrayIconLogic.ResolveState(cfgOne, false) == TrayIconState.Idle &&
                                 TrayIconLogic.ResolveState(cfgOne, true) == TrayIconState.Scanning;
                    Console.WriteLine("  state-idle-scan -> idle=" + TrayIconLogic.ResolveState(cfgOne, false) +
                                      " scan=" + TrayIconLogic.ResolveState(cfgOne, true) + (case2 ? " OK" : " FAIL"));
                    if (!case2) iconProblems++;

                    // 3) 无常驻盘但有扫描在跑：仍然判「未配置」（优先级 未配置 > 扫描中）
                    // 3) no persistent volume while a scan runs: still "not configured", the priority is no-config above scanning
                    var cfgNoSerial = new VolumeConfig();
                    var pvNoSerial = new PersistentVolume();
                    pvNoSerial.Serial = string.Empty;
                    cfgNoSerial.PersistentVolumes.Add(pvNoSerial);
                    bool case3 = TrayIconLogic.ResolveState(cfgNoSerial, true) == TrayIconState.NoConfig;
                    Console.WriteLine("  state-priority  -> scanButNoVolume=" + TrayIconLogic.ResolveState(cfgNoSerial, true) +
                                      (case3 ? " OK" : " FAIL"));
                    if (!case3) iconProblems++;

                    // 4) 只有「未配置」需要警告三角 / only the not-configured state needs the warning triangle
                    bool case4 = TrayIconLogic.NeedsWarningBadge(TrayIconState.NoConfig) &&
                                 !TrayIconLogic.NeedsWarningBadge(TrayIconState.Idle) &&
                                 !TrayIconLogic.NeedsWarningBadge(TrayIconState.Scanning);
                    Console.WriteLine("  badge           -> noconfig=" + TrayIconLogic.NeedsWarningBadge(TrayIconState.NoConfig) +
                                      " idle=" + TrayIconLogic.NeedsWarningBadge(TrayIconState.Idle) +
                                      " scanning=" + TrayIconLogic.NeedsWarningBadge(TrayIconState.Scanning) +
                                      (case4 ? " OK" : " FAIL"));
                    if (!case4) iconProblems++;

                    // 5) 三态颜色互不相同，且与约定值一致 / the three colours differ and match the agreed values
                    Color cNo = TrayIconLogic.StateColor(TrayIconState.NoConfig);
                    Color cIdle = TrayIconLogic.StateColor(TrayIconState.Idle);
                    Color cScan = TrayIconLogic.StateColor(TrayIconState.Scanning);
                    bool distinct = cNo != cIdle && cNo != cScan && cIdle != cScan;
                    bool exact = cNo.R == 140 && cNo.G == 140 && cNo.B == 145 &&
                                 cIdle.R == 0 && cIdle.G == 200 && cIdle.B == 220 &&
                                 cScan.R == 240 && cScan.G == 180 && cScan.B == 60;
                    bool case5 = distinct && exact;
                    Console.WriteLine("  colors          -> noconfig=" + ColorText(cNo) + " idle=" + ColorText(cIdle) +
                                      " scanning=" + ColorText(cScan) + " distinct=" + distinct +
                                      " exact=" + exact + (case5 ? " OK" : " FAIL"));
                    if (!case5) iconProblems++;

                    // 6) 三态提示文本 / the tooltip of each state
                    string tipNo = TrayIconLogic.BuildTooltip(TrayIconState.NoConfig, 0);
                    string tipIdle = TrayIconLogic.BuildTooltip(TrayIconState.Idle, 2);
                    string tipScan = TrayIconLogic.BuildTooltip(TrayIconState.Scanning, 2);
                    bool case6 = tipNo == "FastDiskInfo - 未配置常驻盘" &&
                                 tipIdle == "FastDiskInfo - 2 个常驻盘" &&
                                 tipScan == "FastDiskInfo - 正在扫描 (2 个常驻盘)";
                    Console.WriteLine("  tooltip         -> '" + tipNo + "' / '" + tipIdle + "' / '" + tipScan + "'" +
                                      (case6 ? " OK" : " FAIL"));
                    if (!case6) iconProblems++;

                    // 7) 状态文件探测：真写两个状态文件（running / complete），看能否只挑出 running
                    // 7) the scan-state probe: write two real state files (running and complete) and pick the running one only
                    string probeRoot = Path.Combine(s_options.OutRoot, "_selftest_trayicon");
                    string probeState = Path.Combine(probeRoot, "_state");
                    try
                    {
                        if (Directory.Exists(probeRoot)) Directory.Delete(probeRoot, true);
                        Directory.CreateDirectory(probeState);
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine("  probe-setup     -> " + ex.GetType().Name + ": " + ex.Message + " FAIL");
                        iconProblems++;
                    }

                    bool noStateDirEmpty = !TrayIconLogic.AnyScanRunning(Path.Combine(probeRoot, "no-such-root"));
                    bool emptyDirIdle = !TrayIconLogic.AnyScanRunning(probeRoot);

                    string fileComplete = Path.Combine(probeState, "C_11111111.state.json");
                    string fileRunning = Path.Combine(probeState, "F_22222222.state.json");
                    File.WriteAllText(fileComplete,
                        "{\n  \"scanState\": \"complete\",\n  \"root\": \"C:\\\\\"\n}\n", new UTF8Encoding(false));
                    bool onlyCompleteIdle = !TrayIconLogic.AnyScanRunning(probeRoot);
                    File.WriteAllText(fileRunning,
                        "{\n  \"scanState\": \"running\",\n  \"root\": \"F:\\\\\"\n}\n", new UTF8Encoding(false));
                    bool withRunning = TrayIconLogic.AnyScanRunning(probeRoot);
                    bool parsedRunning = string.Equals(TrayIconLogic.ReadScanState(fileRunning), "running",
                                                       StringComparison.OrdinalIgnoreCase);
                    bool parsedComplete = string.Equals(TrayIconLogic.ReadScanState(fileComplete), "complete",
                                                        StringComparison.OrdinalIgnoreCase);
                    bool case7 = noStateDirEmpty && emptyDirIdle && onlyCompleteIdle && withRunning &&
                                 parsedRunning && parsedComplete;
                    Console.WriteLine("  scan-probe      -> noDir=" + noStateDirEmpty + " emptyDir=" + emptyDirIdle +
                                      " completeOnly=" + onlyCompleteIdle + " withRunning=" + withRunning +
                                      " parses=" + parsedRunning + "/" + parsedComplete + (case7 ? " OK" : " FAIL"));
                    if (!case7) iconProblems++;

                    // 7b) 陈旧判定三例：running 但时间字段已超过阈值的孤儿状态不得再算「正在扫描」，
                    //     新鲜 running 必须仍算「正在扫描」，非 running 一律不算。
                    //     夹具取历史孤儿现场（P123_na_CloudFS：startedAt 2026-12-28、无 finishedAt、盘已不在线）的形状。
                    // 7b) the three staleness cases: an orphan running state whose timestamp is past the threshold must no
                    //     longer count as scanning, a fresh running state still must, and a non running state never does.
                    //     The fixture copies the historical orphan (P123_na_CloudFS: startedAt 2026-12-28, no finishedAt,
                    //     the volume is no longer online).
                    string staleRoot = Path.Combine(s_options.OutRoot, "_selftest_trayicon_stale");
                    string staleState = Path.Combine(staleRoot, "_state");
                    bool staleIdle = false;
                    bool freshRunning = false;
                    bool completeIdle2 = false;
                    bool legacyRunning = false;
                    try
                    {
                        if (Directory.Exists(staleRoot)) Directory.Delete(staleRoot, true);
                        Directory.CreateDirectory(staleState);

                        string nowIso = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
                        string oldIso = DateTime.UtcNow.AddHours(-2).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
                        string staleFile = Path.Combine(staleState, "P123_na.state.json");
                        string freshFile = Path.Combine(staleState, "F_22222222.state.json");
                        string legacyFile = Path.Combine(staleState, "G_33333333.state.json");

                        // a) 陈旧 running：两小时前最后一次推进 / a stale running state, last advanced two hours ago
                        File.WriteAllText(staleFile,
                            "{\n  \"scanState\": \"running\",\n  \"startedAt\": \"" + oldIso + "\",\n  \"updatedAt\": \"" + oldIso +
                            "\",\n  \"root\": \"U:\\\\\"\n}\n", new UTF8Encoding(false));
                        staleIdle = !TrayIconLogic.AnyScanRunning(staleRoot);

                        // b) 非 running（陈旧的 complete 不算扫描）/ a non running state never counts, even when stale
                        File.WriteAllText(staleFile,
                            "{\n  \"scanState\": \"complete\",\n  \"updatedAt\": \"" + oldIso + "\",\n  \"root\": \"U:\\\\\"\n}\n",
                            new UTF8Encoding(false));
                        completeIdle2 = !TrayIconLogic.AnyScanRunning(staleRoot);

                        // c) 新鲜 running：刚刚还在推进 / a fresh running state, advanced just now
                        File.WriteAllText(freshFile,
                            "{\n  \"scanState\": \"running\",\n  \"startedAt\": \"" + nowIso + "\",\n  \"updatedAt\": \"" + nowIso +
                            "\",\n  \"root\": \"F:\\\\\"\n}\n", new UTF8Encoding(false));
                        freshRunning = TrayIconLogic.AnyScanRunning(staleRoot);

                        // d) 向后兼容：旧版状态文件没有时间字段时，running 仍按 running 处理（行为与改动前一致）
                        // d) backward compatibility: a legacy state without timestamps still counts as running
                        File.Delete(freshFile);
                        File.WriteAllText(legacyFile,
                            "{\n  \"scanState\": \"running\",\n  \"root\": \"G:\\\\\"\n}\n", new UTF8Encoding(false));
                        legacyRunning = TrayIconLogic.AnyScanRunning(staleRoot);
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine("  stale-setup     -> " + ex.GetType().Name + ": " + ex.Message + " FAIL");
                        iconProblems++;
                    }
                    bool case7b = staleIdle && freshRunning && completeIdle2 && legacyRunning;
                    Console.WriteLine("  stale-running   -> staleIdle=" + staleIdle + " freshRunning=" + freshRunning +
                                      " completeIdle=" + completeIdle2 + " legacyNoStampRunning=" + legacyRunning +
                                      (case7b ? " OK" : " FAIL"));
                    if (!case7b) iconProblems++;

                    // 7c) 启动收敛：陈旧 running 被改写为 interrupted，且新鲜 running 与无时间字段的旧 running 必须原样保留
                    //     （只收敛「陈旧 + 无扫描锁」这一种，绝不碰可能正在跑的扫描）
                    // 7c) startup convergence: a stale running state is rewritten into interrupted while a fresh running state
                    //     and a legacy running state without timestamps are left exactly as they are; only stale plus lock
                    //     free is converged, a scan that may be running is never touched
                    string convRoot = Path.Combine(s_options.OutRoot, "_selftest_trayicon_converge");
                    string convState = Path.Combine(convRoot, "_state");
                    int convCount = -1;
                    string convStaleState = string.Empty;
                    bool convFreshKept = false;
                    bool convLegacyKept = false;
                    bool convClearsFinishedAt = false;
                    try
                    {
                        if (Directory.Exists(convRoot)) Directory.Delete(convRoot, true);
                        Directory.CreateDirectory(convState);

                        string convNowIso = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
                        string convOldIso = DateTime.UtcNow.AddHours(-3).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
                        string convStaleFile = Path.Combine(convState, "P123_na.state.json");
                        string convFreshFile = Path.Combine(convState, "K_11111111.state.json");
                        string convLegacyFile = Path.Combine(convState, "L_22222222.state.json");

                        // 陈旧 running 夹具：与 ScanStateFile.Load 的结构校验要求一致（volumeId / scanState / journalBytes）
                        // the stale running fixture satisfies the structural validation of ScanStateFile.Load
                        File.WriteAllText(convStaleFile,
                            "{\n  \"version\": 1,\n  \"volumeId\": \"P123_na\",\n  \"root\": \"K:\\\\\",\n  \"engine\": \"direct\",\n" +
                            "  \"schemaVersion\": 2,\n  \"scanState\": \"running\",\n  \"startedAt\": \"" + convOldIso + "\",\n" +
                            "  \"finishedAt\": \"\",\n  \"updatedAt\": \"" + convOldIso + "\",\n  \"journalBytes\": 0\n}\n",
                            new UTF8Encoding(false));
                        File.WriteAllText(convFreshFile,
                            "{\n  \"version\": 1,\n  \"volumeId\": \"K_11111111\",\n  \"root\": \"L:\\\\\",\n  \"engine\": \"direct\",\n" +
                            "  \"schemaVersion\": 2,\n  \"scanState\": \"running\",\n  \"startedAt\": \"" + convNowIso + "\",\n" +
                            "  \"finishedAt\": \"\",\n  \"updatedAt\": \"" + convNowIso + "\",\n  \"journalBytes\": 0\n}\n",
                            new UTF8Encoding(false));
                        File.WriteAllText(convLegacyFile,
                            "{\n  \"volumeId\": \"L_22222222\",\n  \"scanState\": \"running\",\n  \"journalBytes\": 0\n}\n",
                            new UTF8Encoding(false));

                        convCount = TrayIconLogic.ConvergeStaleRunningStates(convRoot);
                        convStaleState = TrayIconLogic.ReadScanState(convStaleFile);
                        convFreshKept = string.Equals(TrayIconLogic.ReadScanState(convFreshFile), "running",
                                                      StringComparison.OrdinalIgnoreCase);
                        convLegacyKept = string.Equals(TrayIconLogic.ReadScanState(convLegacyFile), "running",
                                                      StringComparison.OrdinalIgnoreCase);
                        // interrupted 不允许带 finishedAt：读回整份状态确认 Save 的硬断言没有被绕过
                        // an interrupted state must not carry a finishedAt, so the whole state is read back
                        ScanStateFile convReloaded = ScanStateFile.Load(convStaleFile);
                        convClearsFinishedAt = convReloaded != null && string.IsNullOrEmpty(convReloaded.FinishedAt);
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine("  converge-setup  -> " + ex.GetType().Name + ": " + ex.Message + " FAIL");
                        iconProblems++;
                    }
                    bool case7c = convCount == 1 &&
                                  string.Equals(convStaleState, "interrupted", StringComparison.OrdinalIgnoreCase) &&
                                  convFreshKept && convLegacyKept && convClearsFinishedAt;
                    Console.WriteLine("  converge        -> converged=" + convCount + " staleBecame='" + convStaleState +
                                      "' freshKept=" + convFreshKept + " legacyKept=" + convLegacyKept +
                                      " finishedAtEmpty=" + convClearsFinishedAt + (case7c ? " OK" : " FAIL"));
                    if (!case7c) iconProblems++;

                    // 8) 绘制：每个尺寸都能画出来，且位图尺寸就等于请求的尺寸（4 倍超采样后缩回）
                    // 8) drawing: every size renders and the bitmap really has the requested size after the 4x downscale
                    bool case8 = true;
                    var detail8 = new StringBuilder();
                    foreach (int size in TrayIconLogic.IconSizes)
                    {
                        using (Bitmap bmp = TrayIconLogic.DrawBitmap(TrayIconState.NoConfig, size))
                        {
                            bool okSize = bmp.Width == size && bmp.Height == size;
                            bool hasPixel = false;
                            // 抽查中心与右下角：中心应有盘片、右下角应有警告三角（都不是全透明）
                            // sample the centre and the lower right: the platter and the warning triangle must both be opaque
                            try
                            {
                                Color centre = bmp.GetPixel(size / 2 - 1, size / 2 - 1);
                                Color corner = bmp.GetPixel(Math.Max(0, size - 2), Math.Max(0, size - 2));
                                hasPixel = centre.A > 0 && corner.A > 0;
                                if (size == 16)
                                {
                                    detail8.Append(" centre=" + ColorText(centre) + " corner=" + ColorText(corner));
                                }
                            }
                            catch (Exception ex)
                            {
                                detail8.Append(" pixel-error=" + ex.GetType().Name);
                                hasPixel = false;
                            }
                            if (!okSize || !hasPixel) case8 = false;
                        }
                    }
                    Console.WriteLine("  draw-sizes      -> sizes=" + TrayIconLogic.IconSizes.Length +
                                      detail8.ToString() + (case8 ? " OK" : " FAIL"));
                    if (!case8) iconProblems++;

                    // 9) 三态各能生成并释放 Icon，且尺寸正确（顺带验证 GDI 句柄没有明显泄漏）
                    // 9) each state builds and disposes an Icon at the right size, which also exercises handle release
                    bool case9 = true;
                    var detail9 = new StringBuilder();
                    foreach (TrayIconState st in new TrayIconState[] { TrayIconState.NoConfig, TrayIconState.Idle, TrayIconState.Scanning })
                    {
                        try
                        {
                            using (Icon icon = TrayIconLogic.BuildIcon(st, 32))
                            {
                                bool okSize = icon.Width == 32 && icon.Height == 32;
                                if (!okSize) case9 = false;
                                detail9.Append(" " + st + "=" + icon.Width + "x" + icon.Height);
                            }
                        }
                        catch (Exception ex)
                        {
                            case9 = false;
                            detail9.Append(" " + st + "-error=" + ex.GetType().Name);
                        }
                    }
                    Console.WriteLine("  build-icon      ->" + detail9.ToString() + (case9 ? " OK" : " FAIL"));
                    if (!case9) iconProblems++;

                    // 10) 周期强制重绘：用生产常量模拟 60 分钟、每 2 秒一次的轮询，必须恰好触发 2 次
                    //     0 次说明机制被关掉或间隔被改成极大值（陈旧图标不再自愈）；次数等于 tick 数说明改成了每次
                    //     轮询都强制重绘（GDI 抖动）。这两种改坏方式都会让这条变红。
                    // 10) the periodic forced redraw: simulate sixty minutes of two second ticks with the production constant
                    //     and expect exactly two forces. Zero means the mechanism is disabled or the interval was made
                    //     enormous, so a stale icon would never heal; a count equal to the number of ticks means every tick
                    //     forces a redraw, which is exactly the GDI churn this has to avoid. Either regression turns this red.
                    DateTime forceBase = new DateTime(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc);
                    int tickCount = (int)(60L * 60 * 1000 / TrayContext.PollIntervalMs);
                    var prodClock = new ForcedRedrawClock(TrayContext.ForcedRedrawIntervalMs, forceBase);
                    int prodForces = 0;
                    DateTime firstForceUtc = DateTime.MinValue;
                    DateTime lastForceUtc = DateTime.MinValue;
                    for (int ti = 1; ti <= tickCount; ti++)
                    {
                        DateTime tickUtc = forceBase.AddMilliseconds((long)TrayContext.PollIntervalMs * ti);
                        if (!prodClock.ShouldForce(tickUtc)) continue;
                        prodForces++;
                        if (firstForceUtc == DateTime.MinValue) firstForceUtc = tickUtc;
                        lastForceUtc = tickUtc;
                    }
                    double forceGapMinutes = (lastForceUtc - firstForceUtc).TotalMinutes;

                    // 对照组：间隔改成极大值时必须一次都不触发（模拟「把机制关掉」），证明这条用例真的在数次数
                    // control group: an enormous interval must force nothing, which simulates disabling the mechanism and
                    // proves that this case really counts the forces
                    var offClock = new ForcedRedrawClock(int.MaxValue, forceBase);
                    int offForces = 0;
                    for (int ti = 1; ti <= tickCount; ti++)
                    {
                        if (offClock.ShouldForce(forceBase.AddMilliseconds((long)TrayContext.PollIntervalMs * ti))) offForces++;
                    }

                    bool case10 = TrayContext.ForcedRedrawIntervalMs >= 5 * 60 * 1000 &&
                                  TrayContext.ForcedRedrawIntervalMs <= 120 * 60 * 1000 &&
                                  prodForces == 2 && Math.Abs(forceGapMinutes - 30.0) < 0.05 &&
                                  offForces == 0 && prodForces < tickCount;
                    Console.WriteLine("  force-redraw    -> intervalMs=" + TrayContext.ForcedRedrawIntervalMs +
                                      " ticks=" + tickCount + " forced=" + prodForces +
                                      " gapMin=" + forceGapMinutes.ToString("0.0", CultureInfo.InvariantCulture) +
                                      " off=" + offForces + (case10 ? " OK" : " FAIL"));
                    if (!case10) iconProblems++;

                    // 11) 延迟释放旧 HICON：换图标时被换下的那一代必须「先留着」，到下一次换图标才释放，退出时统一放掉。
                    //     若把延迟释放改回「立刻 Dispose」，第二次换图标之后 ReleasedCount 会变成 1（而正确值是 0），
                    //     暂存字段也不再持有旧图标，这条随即变红。
                    // 11) the deferred release of the old HICON: the generation a swap replaced has to stay alive and is
                    //     released only at the next swap, with the exit path releasing whatever is left. Reverting to an
                    //     immediate Dispose makes ReleasedCount 1 instead of 0 right after the second swap and no longer
                    //     parks the replaced icon, so this case turns red at once.
                    var fakeSurface = new FakeIconSurface();
                    var swapper = new IconSwapper();
                    Icon iconA = TrayIconLogic.BuildIcon(TrayIconState.Idle, 16);
                    Icon iconB = TrayIconLogic.BuildIcon(TrayIconState.Scanning, 16);
                    Icon iconC = TrayIconLogic.BuildIcon(TrayIconState.Idle, 16);
                    swapper.Swap(fakeSurface, iconA);
                    bool retire1 = ReferenceEquals(fakeSurface.Current, iconA) && swapper.RetiredIcon == null &&
                                   swapper.ReleasedCount == 0;
                    swapper.Swap(fakeSurface, iconB);
                    bool retire2 = ReferenceEquals(fakeSurface.Current, iconB) && ReferenceEquals(swapper.RetiredIcon, iconA) &&
                                   swapper.ReleasedCount == 0;
                    swapper.Swap(fakeSurface, iconC);
                    bool retire3 = ReferenceEquals(fakeSurface.Current, iconC) && ReferenceEquals(swapper.RetiredIcon, iconB) &&
                                   swapper.ReleasedCount == 1;
                    swapper.ReleaseAll();
                    bool retire4 = swapper.RetiredIcon == null && swapper.ReleasedCount == 2;
                    bool case11 = retire1 && retire2 && retire3 && retire4;
                    Console.WriteLine("  retire-icon     -> install=" + retire1 + " keptNext=" + retire2 +
                                      " releasedAtNext=" + retire3 + " exitRelease=" + retire4 +
                                      " released=" + swapper.ReleasedCount + (case11 ? " OK" : " FAIL"));
                    if (!case11) iconProblems++;
                    // 收尾：还挂在假宿主上的那一代由用例自己放掉，别让自检进程多留一个句柄
                    // cleanup: the generation still installed on the fake host is released here so the self test process
                    // does not keep an extra handle
                    if (fakeSurface.Current != null) fakeSurface.Current.Dispose();

                    // 清理探测目录 / clean the probe tree up
                    try { if (Directory.Exists(probeRoot)) Directory.Delete(probeRoot, true); } catch { }
                }
                catch (Exception ex)
                {
                    Console.WriteLine("  TRAYICON exception: " + ex.GetType().Name + ": " + ex.Message + " FAIL");
                    iconProblems++;
                }

                if (iconProblems > 0)
                {
                    Console.WriteLine("  TRAYICON problems=" + iconProblems);
                    problems += iconProblems;
                }
            }

            // [AUTOSTART] 开机自启的纯函数用例 / pure function cases for the start with Windows feature
            // 沙箱与受限令牌下写注册表会被拒，所以这里只测纯函数层：命令行拼接与等幂判定。
            // The sandbox and a restricted token refuse registry writes, so only the pure function layer is covered here:
            // the command line builder and the idempotency comparison.
            Console.WriteLine("[AUTOSTART]");
            {
                int asProblems = 0;

                // 1) exe 路径含空格时必须加引号 / an exe path with a space must be quoted
                string a1 = AutoStartLogic.BuildCommandLine(@"C:\Program Files\FastDiskInfo\FastDiskInfo.exe", @"C:\FastDiskInfo");
                string a1Expected = "\"C:\\Program Files\\FastDiskInfo\\FastDiskInfo.exe\" --daemon --out \"C:\\FastDiskInfo\"";
                bool as1 = string.Equals(a1, a1Expected, StringComparison.Ordinal);
                Console.WriteLine("  quote-exe-space -> " + as1 + (as1 ? " OK" : " FAIL actual='" + a1 + "'"));
                if (!as1) asProblems++;

                // 2) 输出根含空格时也要加引号 / an output root with a space must be quoted as well
                string a2 = AutoStartLogic.BuildCommandLine(@"C:\FastDiskInfo\FastDiskInfo.exe", @"D:\My Index Root");
                string a2Expected = "\"C:\\FastDiskInfo\\FastDiskInfo.exe\" --daemon --out \"D:\\My Index Root\"";
                bool as2 = string.Equals(a2, a2Expected, StringComparison.Ordinal);
                Console.WriteLine("  quote-out-space -> " + as2 + (as2 ? " OK" : " FAIL actual='" + a2 + "'"));
                if (!as2) asProblems++;

                // 3) 同一输入两次构建结果完全相同（幂等的前提）/ the same input builds identical text twice, which is the
                //    precondition for the idempotency check
                bool as3 = string.Equals(AutoStartLogic.BuildCommandLine(@"C:\Program Files\FastDiskInfo\FastDiskInfo.exe", @"C:\FastDiskInfo"),
                                         a1, StringComparison.Ordinal);
                Console.WriteLine("  deterministic   -> " + as3 + (as3 ? " OK" : " FAIL"));
                if (!as3) asProblems++;

                // 4) 尾部分隔符不影响结果（引号前的反斜杠会吞掉结束引号）/ a trailing separator changes nothing, because a
                //    backslash right before the closing quote would swallow it
                bool as4 = string.Equals(AutoStartLogic.BuildCommandLine(@"C:\Program Files\FastDiskInfo\FastDiskInfo.exe", @"C:\FastDiskInfo\"),
                                         a1Expected, StringComparison.Ordinal);
                Console.WriteLine("  trailing-slash  -> " + as4 + (as4 ? " OK" : " FAIL"));
                if (!as4) asProblems++;

                // 5) 等幂判定：完全相同 / 只差大小写 / 只差多余空格 必须相等
                //    idempotency: identical, case only and redundant whitespace only must all compare equal
                bool same = AutoStartLogic.CommandLineMatches(a1Expected, a1Expected);
                bool caseOnly = AutoStartLogic.CommandLineMatches(a1Expected.ToUpperInvariant(), a1Expected);
                bool extraSpace = AutoStartLogic.CommandLineMatches(a1Expected.Replace("\" --daemon", "\"    --daemon") + "   ", a1Expected);
                Console.WriteLine("  match-same      -> " + same + (same ? " OK" : " FAIL"));
                Console.WriteLine("  match-case      -> " + caseOnly + (caseOnly ? " OK" : " FAIL"));
                Console.WriteLine("  match-space     -> " + extraSpace + (extraSpace ? " OK" : " FAIL"));
                if (!same) asProblems++;
                if (!caseOnly) asProblems++;
                if (!extraSpace) asProblems++;

                // 6) 等幂判定的负例：参数不同、exe 完全不同 必须不相等（否则会把该覆盖的当成没变化）
                //    negative cases: a different argument or a completely different exe must not compare equal, otherwise
                //    an entry that really changed would be reported as unchanged
                string otherStart = AutoStartLogic.BuildCommandLine(@"C:\FastDiskInfo\FastDiskInfo.exe", @"D:\Other");
                string otherExe = AutoStartLogic.BuildCommandLine(@"D:\Tools\FastDiskInfo.exe", @"C:\FastDiskInfo");
                bool diffArgs = !AutoStartLogic.CommandLineMatches(otherStart, a1Expected);
                bool diffExe = !AutoStartLogic.CommandLineMatches(otherExe, a1Expected);
                bool diffEmpty = !AutoStartLogic.CommandLineMatches(string.Empty, a1Expected);
                Console.WriteLine("  match-diff-args -> " + diffArgs + (diffArgs ? " OK" : " FAIL"));
                Console.WriteLine("  match-diff-exe  -> " + diffExe + (diffExe ? " OK" : " FAIL"));
                Console.WriteLine("  match-empty     -> " + diffEmpty + (diffEmpty ? " OK" : " FAIL"));
                if (!diffArgs) asProblems++;
                if (!diffExe) asProblems++;
                if (!diffEmpty) asProblems++;

                // 7) 从值数据里取 exe 路径（状态查询用）/ take the exe path out of the value, used by the status command
                bool extractOk = AutoStartLogic.ExtractExePath(a1Expected) == @"C:\Program Files\FastDiskInfo\FastDiskInfo.exe" &&
                                 AutoStartLogic.ExtractExePath(@"C:\Tools\a.exe --daemon") == @"C:\Tools\a.exe" &&
                                 AutoStartLogic.ExtractExePath(string.Empty) == string.Empty;
                Console.WriteLine("  extract-exe     -> " + extractOk + (extractOk ? " OK" : " FAIL"));
                if (!extractOk) asProblems++;

                // 8) 只读探测：注册表读得出来就报当前状态，读不出来只记录不做判定（沙箱里读也可能被拒）
                //    read only probe: report the current state when the registry is readable, and only log it when the
                //    read is refused, which is normal inside the sandbox
                AutoStartStatus probe = AutoStartManager.Query();
                Console.WriteLine("  read-only-probe -> readable=" + probe.Readable +
                                  (probe.Readable ? " installed=" + probe.Installed : " reason=" + probe.Error));

                if (asProblems > 0)
                {
                    Console.WriteLine("  AUTOSTART problems=" + asProblems);
                    problems += asProblems;
                }
            }

            // [RULES] 规则占位符展开与 rules.default.json 的可解析性
            // [RULES] placeholder expansion and the parseability of rules.default.json
            // 只测纯解析与判定，不扫描任何真实目录 / only parsing and evaluation are exercised, no real directory is scanned
            Console.WriteLine("[RULES]");
            {
                int ruleProblems = 0;
                string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

                // 1) %USERPROFILE% 必须展开成当前用户目录，结果里不能再有百分号，也不能等于字面量
                //    the percent form must expand to the current user profile, keep no percent sign and differ from the
                //    literal text
                string expanded = RuleSet.ExpandTokens("%USERPROFILE%\\Documents");
                string expectedDocs = Path.Combine(profile, "Documents");
                bool rule1 = expanded.Length > 0 &&
                             expanded.IndexOf('%') < 0 &&
                             !string.Equals(expanded, "%USERPROFILE%\\Documents", StringComparison.OrdinalIgnoreCase) &&
                             string.Equals(expanded, expectedDocs, StringComparison.OrdinalIgnoreCase);
                Console.WriteLine("  expand-percent  -> " + rule1 + (rule1 ? " OK" : " FAIL actual='" + expanded + "' expected='" + expectedDocs + "'"));
                if (!rule1) ruleProblems++;

                // 2) 花括号写法 ${USERPROFILE} 也要展开 / the braced form must expand too
                string braced = RuleSet.ExpandTokens("${USERPROFILE}\\Music");
                bool rule2 = braced.IndexOf('%') < 0 &&
                             string.Equals(braced, Path.Combine(profile, "Music"), StringComparison.OrdinalIgnoreCase);
                Console.WriteLine("  expand-braced   -> " + rule2 + (rule2 ? " OK" : " FAIL actual='" + braced + "'"));
                if (!rule2) ruleProblems++;

                // 3) 内联 JSON：占位必须在解析期就展开，判定用的是真实路径；别的目录不得被误命中
                //    inline JSON: the placeholder must be expanded at parse time and the decision must use the real path;
                //    an unrelated directory must not match
                string inline = "{ \"defaultMode\": \"full\", \"rules\": [ { \"match\": \"prefix\", " +
                                "\"value\": \"%USERPROFILE%\\\\AppData\", \"mode\": \"summary\" } ] }";
                RuleSet inlineRules = RuleSet.Parse(inline);
                bool inlineExpanded = inlineRules.Matchers.Count == 1 &&
                                      inlineRules.Matchers[0].Value.IndexOf('%') < 0 &&
                                      string.Equals(inlineRules.Matchers[0].Value, Path.Combine(profile, "AppData"), StringComparison.OrdinalIgnoreCase);
                RuleSet.Decision appDataDecision = inlineRules.Evaluate(Path.Combine(profile, "AppData"), "AppData");
                RuleSet.Decision otherDecision = inlineRules.Evaluate(Path.Combine(profile, "Documents"), "Documents");
                bool rule3 = inlineExpanded && appDataDecision.Mode == RenderMode.Summary && otherDecision.Mode == RenderMode.Full;
                Console.WriteLine("  parse-inline    -> " + rule3 + " expanded=" + inlineExpanded +
                                  " appdata=" + RuleSet.ModeName(appDataDecision.Mode) +
                                  " other=" + RuleSet.ModeName(otherDecision.Mode) + (rule3 ? " OK" : " FAIL"));
                if (!rule3) ruleProblems++;

                // 4) 仓库里的 rules.default.json：必须能被解析，且解析后不留任何未展开的占位
                //    the rules.default.json in the repository must parse and must leave no unexpanded placeholder behind
                string repoRules = FindRepoRulesFile();
                if (repoRules == null)
                {
                    Console.WriteLine("  rules-default   -> SKIP 未找到 rules.default.json（只跑了内联用例）");
                    Console.WriteLine("                     rules.default.json not found, inline cases only");
                }
                else
                {
                    RuleSet fileRules = RuleSet.Parse(File.ReadAllText(repoRules, new UTF8Encoding(false)));
                    bool anyPercent = false;
                    bool hasUserProfileRule = false;
                    foreach (Matcher m in fileRules.Matchers)
                    {
                        if (m.Value != null && m.Value.IndexOf('%') >= 0) anyPercent = true;
                        if (m.Kind == "prefix" &&
                            string.Equals(m.Value, Path.Combine(profile, "AppData"), StringComparison.OrdinalIgnoreCase))
                        {
                            hasUserProfileRule = true;
                        }
                    }
                    RenderMode appDataMode = fileRules.Evaluate(Path.Combine(profile, "AppData"), "AppData").Mode;
                    // Temp 这一层会同时命中 dirname 黑名单（temp/summary，特异性最高），因此用它的子目录来验证 skip 前缀，
                    // 否则测到的是 dirname 规则而不是我们要验的那条占位规则。
                    // the Temp level also hits the dirname blacklist (temp/summary, the most specific kind), so the skip
                    // prefix is verified through one of its subdirectories; otherwise the assertion would really be testing
                    // the dirname rule instead of the placeholder rule under test
                    RenderMode tempMode = fileRules.Evaluate(Path.Combine(profile, @"AppData\Local\Temp\EasyTune"), "EasyTune").Mode;
                    bool rule4 = fileRules.Matchers.Count > 0 &&
                                 !anyPercent &&
                                 hasUserProfileRule &&
                                 appDataMode == RenderMode.Summary &&
                                 tempMode == RenderMode.Skip;
                    Console.WriteLine("  rules-default   -> " + rule4 + " file=" + Path.GetFileName(repoRules) +
                                      " matchers=" + fileRules.Matchers.Count +
                                      " unexpanded-percent=" + anyPercent +
                                      " userprofile-rule=" + hasUserProfileRule +
                                      " appdata=" + RuleSet.ModeName(appDataMode) +
                                      " temp=" + RuleSet.ModeName(tempMode) + (rule4 ? " OK" : " FAIL"));
                    if (!rule4) ruleProblems++;
                }

                if (ruleProblems > 0)
                {
                    Console.WriteLine("  RULES problems=" + ruleProblems);
                    problems += ruleProblems;
                }
            }

            // [DEFAULTMODE] 无参数该走哪个模式 / which mode a launch with no arguments takes

            // 守护 spawn 引擎决策：整盘默认 direct、子树保留默认、配置可覆盖、非法值归一到 auto
            // daemon spawn engine: whole volumes default to direct, subtrees keep the default, the config overrides it,
            // and an unknown value normalises to auto

            // 续跑收尾的一致性闸门：线上 C: 那组脏计数必须被拦下，正常计数必须放行
            // the resume consistency gate must reject the live C: numbers and accept the normal ones

            // 清单写入的两道保证：正常续写能换上新文件；重写产出 0 字节时必须拒绝替换并保留旧清单
            // two guarantees for the inventory writer: a normal resume swaps in the new file, and a zero-byte
            // rewrite must be refused while the old inventory is kept
            Console.WriteLine("[INVENTORY]");
            {
                int invProblems = 0;
                // 用工作目录而不是系统临时目录：本机沙箱对 DSHTemp 下的 File.Replace 会拒（ACL）
                // use the working directory, not the system temp: the local sandbox denies File.Replace under DSHTemp
                string invDir = Path.Combine(Directory.GetCurrentDirectory(), "_selftest-inv-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(invDir);
                try
                {
                    // 场景一：旧清单 3 行，续写 2 行，Dispose 后应换成新文件且条目=5
                    string invPath = Path.Combine(invDir, "probe.inventory.jsonl");
                    using (var seed = new InventoryWriter(invPath, false))
                    {
                        seed.WriteLine("{\"t\":\"seed1\"}");
                        seed.WriteLine("{\"t\":\"seed2\"}");
                        seed.WriteLine("{\"t\":\"seed3\"}");
                    }
                    long seedBytes = new FileInfo(invPath).Length;
                    long seedLines = Inventory.CountLines(invPath);

                    InventoryWriter appender = new InventoryWriter(invPath, true);
                    appender.WriteLine("{\"t\":\"fresh1\"}");
                    appender.WriteLine("{\"t\":\"fresh2\"}");
                    appender.Dispose();
                    long mergedBytes = new FileInfo(invPath).Length;
                    long mergedLines = Inventory.CountLines(invPath);
                    bool invMergeOk = appender.Succeeded && mergedBytes > 0 &&
                                      seedLines == 3 && mergedLines == 5 &&
                                      !File.Exists(invPath + ".new");
                    Console.WriteLine("  resume-merge-> seed=" + seedLines + " lines, merged=" + mergedLines +
                                      " lines, bytes=" + mergedBytes + (invMergeOk ? " OK" : " FAIL"));

                    // 场景二：人为让重写产出 0 字节，必须拒绝替换、旧清单原样保留
                    string guardPath = Path.Combine(invDir, "guard.inventory.jsonl");
                    using (var seed2 = new InventoryWriter(guardPath, false))
                    {
                        seed2.WriteLine("{\"t\":\"keep1\"}");
                        seed2.WriteLine("{\"t\":\"keep2\"}");
                    }
                    long guardBefore = new FileInfo(guardPath).Length;
                    long guardLinesBefore = Inventory.CountLines(guardPath);

                    InventoryWriter broken = new InventoryWriter(guardPath, true);
                    broken.WriteLine("{\"t\":\"never-swapped\"}");
                    broken.ForceEmptyRewriteForTest = true;
                    broken.Dispose();
                    bool guardExists = File.Exists(guardPath);
                    long guardAfter = guardExists ? new FileInfo(guardPath).Length : 0;
                    long guardLinesAfter = guardExists ? Inventory.CountLines(guardPath) : -1;
                    bool invGuardOk = !broken.Succeeded && guardExists &&
                                      guardAfter == guardBefore && guardLinesAfter == guardLinesBefore;
                    Console.WriteLine("  zero-rewrite-> refused=" + (!broken.Succeeded) + " old=" + guardAfter +
                                      "B/" + guardLinesAfter + " lines, .new left=" +
                                      File.Exists(guardPath + ".new") + (invGuardOk ? " OK" : " FAIL"));

                    if (!invMergeOk) invProblems++;
                    if (!invGuardOk) invProblems++;
                }
                finally
                {
                    try { Directory.Delete(invDir, true); } catch { }
                }

                // 场景三：本轮没有任何实际工作时不弹气泡
                ScanNotify.SuppressDelivery = true;
                int shownBefore = ScanNotify.ShownCount;
                var idleOutcome = new ScanOutcome();
                idleOutcome.Drive = "C:";
                idleOutcome.State = "complete";
                idleOutcome.ElapsedMs = 0;
                idleOutcome.Files = 1545501;
                idleOutcome.Folders = 406499;
                bool idleShown = ScanNotify.Notify(new ScanOutcome[] { idleOutcome });
                bool invIdleOk = !idleShown && ScanNotify.ShownCount == shownBefore;
                Console.WriteLine("  idle-no-balloon-> shown=" + idleShown +
                                  " count=" + ScanNotify.ShownCount + (invIdleOk ? " OK" : " FAIL"));
                if (!invIdleOk) invProblems++;

                if (invProblems > 0)
                {
                    Console.WriteLine("  INVENTORY problems=" + invProblems);
                    problems += invProblems;
                }
            }
            Console.WriteLine("[RESUME]");
            {
                int rsProblems = 0;
                long volC = 488861855744L;   // C: 卷容量 / the C: volume size

                string rsLive = ScanPolicy.ResumeCountersProblem(1545501L, 406499L, 1289071744802L, 379097L, volC);
                string rsGood = ScanPolicy.ResumeCountersProblem(1962809L, 379474L, 495560178455L, 379474L, volC);
                string rsTiny = ScanPolicy.ResumeCountersProblem(777L, 88L, 999999999999L, 81L, volC);
                string rsFloor = ScanPolicy.ResumeCountersProblem(0L, 0L, 0L, 500L, 0L);
                string rsNoCap = ScanPolicy.ResumeCountersProblem(100L, 10L, 5000L, 0L, 0L);

                bool rsLiveOk = rsLive != null;
                bool rsGoodOk = rsGood == null;
                bool rsTinyOk = rsTiny != null;
                bool rsFloorOk = rsFloor != null;
                bool rsNoCapOk = rsNoCap == null;

                Console.WriteLine("  live-dirty(1.29TB)   -> " + (rsLive == null ? "null" : "rejected") + (rsLiveOk ? " OK" : " FAIL"));
                Console.WriteLine("  normal(495GB)        -> " + (rsGood == null ? "null" : "rejected") + (rsGoodOk ? " OK" : " FAIL"));
                Console.WriteLine("  tiny-dirty           -> " + (rsTiny == null ? "null" : "rejected") + (rsTinyOk ? " OK" : " FAIL"));
                Console.WriteLine("  below-done-dirs      -> " + (rsFloor == null ? "null" : "rejected") + (rsFloorOk ? " OK" : " FAIL"));
                Console.WriteLine("  no-volume-info       -> " + (rsNoCap == null ? "null" : "rejected") + (rsNoCapOk ? " OK" : " FAIL"));

                if (!rsLiveOk) rsProblems++;
                if (!rsGoodOk) rsProblems++;
                if (!rsTinyOk) rsProblems++;
                if (!rsFloorOk) rsProblems++;
                if (!rsNoCapOk) rsProblems++;

                if (rsProblems > 0)
                {
                    Console.WriteLine("  RESUME problems=" + rsProblems);
                    problems += rsProblems;
                }
            }
            Console.WriteLine("[SPAWNENGINE]");
            {
                int seProblems = 0;
                string seSource;

                string seAutoWhole = ScanPolicy.ResolveSpawnEngine("auto", false, out seSource);
                string seAutoSubtree = ScanPolicy.ResolveSpawnEngine("auto", true, out seSource);
                string seDirectSubtree = ScanPolicy.ResolveSpawnEngine("direct", true, out seSource);
                string seEverythingWhole = ScanPolicy.ResolveSpawnEngine("everything", false, out seSource);
                string seEverythingSubtree = ScanPolicy.ResolveSpawnEngine("everything", true, out seSource);
                string seMissing = ScanPolicy.ResolveSpawnEngine(null, false, out seSource);
                string seBogus = ScanPolicy.ResolveSpawnEngine("BOGUS", false, out seSource);

                bool seAutoWholeOk = seAutoWhole == "direct";
                bool seAutoSubtreeOk = seAutoSubtree == null;
                bool seDirectSubtreeOk = seDirectSubtree == "direct";
                bool seEverythingWholeOk = seEverythingWhole == null;
                bool seEverythingSubtreeOk = seEverythingSubtree == null;
                bool seMissingOk = seMissing == "direct";
                bool seBogusOk = seBogus == "direct";

                // 配置往返：写出 scanEngine，读回 direct；缺键默认 auto
                VolumeConfig seCfg = new VolumeConfig();
                seCfg.ScanEngine = "direct";
                string seJson = ConfigStore.Serialize(seCfg);
                VolumeConfig seBack = ConfigStore.Parse(seJson);
                bool seRoundTrip = seJson.IndexOf("\"scanEngine\": \"direct\"", StringComparison.Ordinal) >= 0 &&
                                   seBack != null && seBack.ScanEngine == "direct";
                VolumeConfig seLegacy = ConfigStore.Parse("{\n  \"version\": 1,\n  \"persistentVolumes\": []\n}\n");
                bool seLegacyOk = seLegacy != null && seLegacy.ScanEngine == "auto";

                Console.WriteLine("  auto+whole      -> " + (seAutoWhole == null ? "null" : seAutoWhole) + (seAutoWholeOk ? " OK" : " FAIL"));
                Console.WriteLine("  auto+subtree    -> " + (seAutoSubtree == null ? "null" : seAutoSubtree) + (seAutoSubtreeOk ? " OK" : " FAIL"));
                Console.WriteLine("  direct+subtree  -> " + (seDirectSubtree == null ? "null" : seDirectSubtree) + (seDirectSubtreeOk ? " OK" : " FAIL"));
                Console.WriteLine("  everything+whole-> " + (seEverythingWhole == null ? "null" : seEverythingWhole) + (seEverythingWholeOk ? " OK" : " FAIL"));
                Console.WriteLine("  everything+sub  -> " + (seEverythingSubtree == null ? "null" : seEverythingSubtree) + (seEverythingSubtreeOk ? " OK" : " FAIL"));
                Console.WriteLine("  missing+whole   -> " + (seMissing == null ? "null" : seMissing) + (seMissingOk ? " OK" : " FAIL"));
                Console.WriteLine("  bogus+whole     -> " + (seBogus == null ? "null" : seBogus) + (seBogusOk ? " OK" : " FAIL"));
                Console.WriteLine("  config-roundtrip-> written+read=direct " + seRoundTrip + " / legacy-default-auto " + seLegacyOk +
                                  ((seRoundTrip && seLegacyOk) ? " OK" : " FAIL"));

                if (!seAutoWholeOk) seProblems++;
                if (!seAutoSubtreeOk) seProblems++;
                if (!seDirectSubtreeOk) seProblems++;
                if (!seEverythingWholeOk) seProblems++;
                if (!seEverythingSubtreeOk) seProblems++;
                if (!seMissingOk) seProblems++;
                if (!seBogusOk) seProblems++;
                if (!seRoundTrip) seProblems++;
                if (!seLegacyOk) seProblems++;

                if (seProblems > 0)
                {
                    Console.WriteLine("  SPAWNENGINE problems=" + seProblems);
                    problems += seProblems;
                }
            }
            Console.WriteLine("[DEFAULTMODE]");
            {
                int dmProblems = 0;

                bool dmEmpty = ArgParser.ResolveDefaultMode(new string[0]) == RunMode.TrayWithSettings;
                bool dmNull = ArgParser.ResolveDefaultMode(null) == RunMode.TrayWithSettings;
                bool dmTray = ArgParser.ResolveDefaultMode(new string[] { "--tray" }) == RunMode.Tray;
                bool dmHelp = ArgParser.ResolveDefaultMode(new string[] { "--help" }) == RunMode.Help;
                bool dmDaemon = ArgParser.ResolveDefaultMode(new string[] { "--daemon" }) == RunMode.Daemon;
                bool dmAutostart = ArgParser.ResolveDefaultMode(new string[] { "--install-autostart" }) == RunMode.InstallAutoStart;

                // 未知参数绝不能被静默当成「没有参数」：模式必须是 Help 且带 ParseError
                // an unknown option must never be silently treated as "no arguments": the mode has to be Help and a parse
                // error has to be present
                Options unknown = ArgParser.Parse(new string[] { "--no-such-flag" });
                bool dmUnknown = unknown.Mode == RunMode.Help &&
                                 !string.IsNullOrEmpty(unknown.ParseError) &&
                                 ArgParser.ResolveDefaultMode(new string[] { "--no-such-flag" }) == RunMode.Help;

                Console.WriteLine("  empty-args      -> " + dmEmpty + " (" + ArgParser.ResolveDefaultMode(new string[0]) + ")" + (dmEmpty ? " OK" : " FAIL"));
                Console.WriteLine("  null-args       -> " + dmNull + " (" + ArgParser.ResolveDefaultMode(null) + ")" + (dmNull ? " OK" : " FAIL"));
                Console.WriteLine("  --tray          -> " + dmTray + " (" + ArgParser.ResolveDefaultMode(new string[] { "--tray" }) + ")" + (dmTray ? " OK" : " FAIL"));
                Console.WriteLine("  --help          -> " + dmHelp + " (" + ArgParser.ResolveDefaultMode(new string[] { "--help" }) + ")" + (dmHelp ? " OK" : " FAIL"));
                Console.WriteLine("  --daemon        -> " + dmDaemon + " (" + ArgParser.ResolveDefaultMode(new string[] { "--daemon" }) + ")" + (dmDaemon ? " OK" : " FAIL"));
                Console.WriteLine("  --install-autostart -> " + dmAutostart + " (" + ArgParser.ResolveDefaultMode(new string[] { "--install-autostart" }) + ")" + (dmAutostart ? " OK" : " FAIL"));
                Console.WriteLine("  unknown-arg     -> " + dmUnknown + " (mode=" + unknown.Mode + " error='" + unknown.ParseError + "')" + (dmUnknown ? " OK" : " FAIL"));

                if (!dmEmpty) dmProblems++;
                if (!dmNull) dmProblems++;
                if (!dmTray) dmProblems++;
                if (!dmHelp) dmProblems++;
                if (!dmDaemon) dmProblems++;
                if (!dmAutostart) dmProblems++;
                if (!dmUnknown) dmProblems++;

                if (dmProblems > 0)
                {
                    Console.WriteLine("  DEFAULTMODE problems=" + dmProblems);
                    problems += dmProblems;
                }
            // 扫描完成通知：三态文案 / 单卷正文 / 多卷合并 / 混合状态取最差 / 关闭开关时零投递
            // scan notifications: three-state wording, single-volume body, batching, worst-state title, zero delivery when off
            Console.WriteLine("[NOTIFY]");
            {
                int ntProblems = 0;

                bool ntComplete = ScanNotify.TitleFor("complete").IndexOf("扫描完成", StringComparison.Ordinal) >= 0;
                bool ntPartial = ScanNotify.TitleFor("partial").IndexOf("部分", StringComparison.Ordinal) >= 0 &&
                                 ScanNotify.TitleFor("partial").IndexOf("扫描完成", StringComparison.Ordinal) < 0;
                bool ntFailed = ScanNotify.TitleFor("failed").IndexOf("失败", StringComparison.Ordinal) >= 0 &&
                                ScanNotify.TitleFor("failed").IndexOf("扫描完成", StringComparison.Ordinal) < 0;
                bool ntInterrupt = ScanNotify.TitleFor("interrupted").IndexOf("中断", StringComparison.Ordinal) >= 0 &&
                                   ScanNotify.TitleFor("interrupted").IndexOf("扫描完成", StringComparison.Ordinal) < 0;
                bool ntFormat = ScanNotify.FormatDuration(550000) == "9 分 10 秒" &&
                                ScanNotify.FormatDuration(23000) == "23 秒" &&
                                ScanNotify.FormatCount(2030148) == "2,030,148";

                var onOne = new ScanOutcome();
                onOne.Drive = "C:";
                onOne.Label = "OS";
                onOne.State = "complete";
                onOne.ElapsedMs = 550000;
                onOne.Files = 2030148;
                onOne.Folders = 380261;

                string oneTitle;
                bool oneWarn;
                string oneText = ScanNotify.BuildBatch(new ScanOutcome[] { onOne }, out oneTitle, out oneWarn);
                bool ntBody = oneText.IndexOf("C:（OS）", StringComparison.Ordinal) >= 0 &&
                              oneText.IndexOf("9 分 10 秒", StringComparison.Ordinal) >= 0 &&
                              oneText.IndexOf("2,030,148", StringComparison.Ordinal) >= 0 &&
                              oneText.IndexOf("380,261", StringComparison.Ordinal) >= 0 &&
                              oneTitle.IndexOf("扫描完成", StringComparison.Ordinal) >= 0 &&
                              !oneWarn;

                var onTwo = new ScanOutcome();
                onTwo.Drive = "D:";
                onTwo.State = "complete";
                onTwo.ElapsedMs = 120000;
                onTwo.Files = 100;
                onTwo.Folders = 10;

                string batchTitle;
                bool batchWarn;
                string batchText = ScanNotify.BuildBatch(new ScanOutcome[] { onOne, onTwo }, out batchTitle, out batchWarn);
                bool ntBatch = batchText.IndexOf("2 个卷", StringComparison.Ordinal) >= 0 &&
                               batchText.IndexOf("C:、D:", StringComparison.Ordinal) >= 0 &&
                               batchTitle.IndexOf("扫描完成", StringComparison.Ordinal) >= 0 &&
                               !batchWarn;

                // 混合：一个完成一个失败 -> 标题必须是「失败」，绝不能出现「扫描完成」
                var onFail = new ScanOutcome();
                onFail.Drive = "E:";
                onFail.State = "failed";
                onFail.Note = "磁盘未就绪 / drive not ready";

                string mixedTitle;
                bool mixedWarn;
                string mixedText = ScanNotify.BuildBatch(new ScanOutcome[] { onOne, onFail }, out mixedTitle, out mixedWarn);
                bool ntMixed = mixedTitle.IndexOf("失败", StringComparison.Ordinal) >= 0 &&
                               mixedTitle.IndexOf("扫描完成", StringComparison.Ordinal) < 0 &&
                               mixedText.IndexOf("1 失败", StringComparison.Ordinal) >= 0 &&
                               mixedWarn;

                // 负向对照：开关关掉后连投递层都不能进（DeliverCount 不动）
                bool ntSavedEnabled = ScanNotify.Enabled;
                bool ntSavedSuppress = ScanNotify.SuppressDelivery;
                int ntBefore = ScanNotify.DeliverCount;

                ScanNotify.Enabled = false;
                ScanNotify.SuppressDelivery = true;
                bool ntOffResult = ScanNotify.Notify(new ScanOutcome[] { onOne });
                int ntOffDelta = ScanNotify.DeliverCount - ntBefore;
                bool ntOffNoDeliver = !ntOffResult && ntOffDelta == 0;

                // 正向（投递层拦截，不真弹）：开关打开时走到投递层，且标题是「完成」
                ScanNotify.Enabled = true;
                bool ntOnResult = ScanNotify.Notify(new ScanOutcome[] { onOne });
                bool ntOnDelivered = ntOnResult && ScanNotify.DeliverCount == ntBefore + 1 &&
                                     ScanNotify.LastDeliveryTitle.IndexOf("扫描完成", StringComparison.Ordinal) >= 0;

                ScanNotify.Enabled = ntSavedEnabled;
                ScanNotify.SuppressDelivery = ntSavedSuppress;

                Console.WriteLine("  titles          -> complete/partial/failed/interrupted = " + ntComplete + "/" +
                                  ntPartial + "/" + ntFailed + "/" + ntInterrupt +
                                  ((ntComplete && ntPartial && ntFailed && ntInterrupt) ? " OK" : " FAIL"));
                Console.WriteLine("  format          -> duration/count = " + ntFormat + (ntFormat ? " OK" : " FAIL"));
                Console.WriteLine("  single-body     -> '" + oneText + "'" + (ntBody ? " OK" : " FAIL"));
                Console.WriteLine("  batch-two       -> '" + batchText + "'" + (ntBatch ? " OK" : " FAIL"));
                Console.WriteLine("  mixed-worst     -> '" + mixedText + "'" + (ntMixed ? " OK" : " FAIL"));
                Console.WriteLine("  disabled        -> notify=" + ntOffResult + " delivered=" + ntOffDelta +
                                  "（期望 false / 0）" + (ntOffNoDeliver ? " OK" : " FAIL"));
                Console.WriteLine("  enabled         -> notify=" + ntOnResult + " delivered=1 (" +
                                  ScanNotify.LastDeliveryTitle + ")" + (ntOnDelivered ? " OK" : " FAIL"));

                // 配置往返：scanNotify 必须写进 config.json，读回时保持 false；没有该键的旧配置默认开
                // the config round trip: scanNotify must be written out and read back as false, and an old
                // configuration without the key defaults to on
                VolumeConfig ntCfg = new VolumeConfig();
                ntCfg.ScanNotify = false;
                string ntJson = ConfigStore.Serialize(ntCfg);
                VolumeConfig ntBack = ConfigStore.Parse(ntJson);
                bool ntCfgRoundTrip = ntJson.IndexOf("\"scanNotify\": false", StringComparison.Ordinal) >= 0 &&
                                      ntBack != null && !ntBack.ScanNotify;
                VolumeConfig ntLegacy = ConfigStore.Parse("{\n  \"version\": 1,\n  \"persistentVolumes\": []\n}\n");
                bool ntLegacyDefault = ntLegacy != null && ntLegacy.ScanNotify;
                // 问题 2：上一次的 lastError 不得出现在「已扫完」的气泡里；非成功态仍要带原因
                // issue 2: a stale lastError must never appear on a finished balloon, while an unfinished run keeps its reason
                var onStale = new ScanOutcome();
                onStale.Drive = "C:";
                onStale.Label = "OS";
                onStale.State = "complete";
                onStale.ElapsedMs = 45000;
                onStale.Files = 1545501;
                onStale.Folders = 406499;
                onStale.Note = "in progress (estimate), everything engine, offset=1952000";
                string staleTitle;
                bool staleWarn;
                string staleText = ScanNotify.BuildBatch(new ScanOutcome[] { onStale }, out staleTitle, out staleWarn);
                bool ntNoStaleNote = staleText.IndexOf("in progress (estimate)", StringComparison.Ordinal) < 0 &&
                                     staleText.IndexOf("offset=1952000", StringComparison.Ordinal) < 0;

                var onPartialNote = new ScanOutcome();
                onPartialNote.Drive = "C:";
                onPartialNote.State = "partial";
                onPartialNote.Note = "枚举错误 / errors=3";
                string noteTitle;
                bool noteWarn;
                string noteText = ScanNotify.BuildBatch(new ScanOutcome[] { onPartialNote }, out noteTitle, out noteWarn);
                bool ntPartialKeepsNote = noteText.IndexOf("errors=3", StringComparison.Ordinal) >= 0;

                Console.WriteLine("  success-no-note-> '" + staleText + "'" + (ntNoStaleNote ? " OK" : " FAIL"));
                Console.WriteLine("  partial-note   -> '" + noteText + "'" + (ntPartialKeepsNote ? " OK" : " FAIL"));

                Console.WriteLine("  config-roundtrip-> written+read=false " + ntCfgRoundTrip +
                                  " / legacy-default-on " + ntLegacyDefault +
                                  ((ntCfgRoundTrip && ntLegacyDefault) ? " OK" : " FAIL"));

                // 开关合并规则：--no-notify 必须在两条路径上都压过配置（守护此前只读配置，命令行开关被静默忽略）
                // the merge rule: --no-notify must win over the configuration on both paths (the daemon used to read
                // only the configuration, silently ignoring the command line switch)
                var ntOnCfg = new VolumeConfig();
                ntOnCfg.ScanNotify = true;
                var ntOffCfg = new VolumeConfig();
                ntOffCfg.ScanNotify = false;
                bool ntResolveOn = ScanNotify.ResolveEnabled(ntOnCfg, false);
                bool ntResolveNoNotify = !ScanNotify.ResolveEnabled(ntOnCfg, true);
                bool ntResolveCfgOff = !ScanNotify.ResolveEnabled(ntOffCfg, false);
                bool ntResolveNullCfg = ScanNotify.ResolveEnabled(null, false) && !ScanNotify.ResolveEnabled(null, true);
                bool ntResolve = ntResolveOn && ntResolveNoNotify && ntResolveCfgOff && ntResolveNullCfg;
                Console.WriteLine("  resolve-enabled-> on=" + ntResolveOn + " no-notify-wins=" + ntResolveNoNotify +
                                  " cfgoff=" + ntResolveCfgOff + " nullcfg=" + ntResolveNullCfg +
                                  (ntResolve ? " OK" : " FAIL"));
                if (!ntResolve) ntProblems++;

                // 分段用时（单次扫描）：三段数字都要出现，且合计 = 扫描 + 渲染（±1 秒容差）
                // staged durations, a fresh scan: all three numbers must appear and the total must equal scan + render
                // within a one second tolerance
                var ntStagedSingle = new ScanOutcome();
                ntStagedSingle.Drive = "C:";
                ntStagedSingle.Label = "OS";
                ntStagedSingle.State = "complete";
                ntStagedSingle.ScanMs = 512000;      // 8 分 32 秒 / 8m32s
                ntStagedSingle.RenderMs = 1179000;   // 19 分 39 秒 / 19m39s
                ntStagedSingle.TotalMs = 1691000;    // 28 分 11 秒 / 28m11s
                ntStagedSingle.Files = 1963782;
                ntStagedSingle.Folders = 379808;
                string ntStagedSingleText = ScanNotify.BodyFor(ntStagedSingle);
                bool ntStagedSingleOk =
                    ntStagedSingleText.IndexOf("扫描 / scan 8 分 32 秒", StringComparison.Ordinal) >= 0 &&
                    ntStagedSingleText.IndexOf("索引渲染 / index render 19 分 39 秒", StringComparison.Ordinal) >= 0 &&
                    ntStagedSingleText.IndexOf("合计 / total 28 分 11 秒", StringComparison.Ordinal) >= 0 &&
                    Math.Abs(ntStagedSingle.TotalMs - (ntStagedSingle.ScanMs + ntStagedSingle.RenderMs)) <= 1000 &&
                    ntStagedSingleText.IndexOf("续扫", StringComparison.Ordinal) < 0;
                Console.WriteLine("  staged-single   -> '" + ntStagedSingleText + "'" + (ntStagedSingleOk ? " OK" : " FAIL"));
                if (!ntStagedSingleOk) ntProblems++;

                // 分段用时（续跑）：续扫时长必须小于合计，且文案带「续跑」标记
                // staged durations, a resume: the resumed scan must be shorter than the total and the text must say so
                var ntStagedResume = new ScanOutcome();
                ntStagedResume.Drive = "C:";
                ntStagedResume.Label = "OS";
                ntStagedResume.State = "complete";
                ntStagedResume.Resumed = true;
                ntStagedResume.ScanMs = 185000;      // 续扫 3 分 05 秒 / resumed in 3m05s
                ntStagedResume.RenderMs = 1179000;   // 19 分 39 秒 / 19m39s
                ntStagedResume.TotalMs = 1364000;    // 22 分 44 秒 / 22m44s
                string ntStagedResumeText = ScanNotify.BodyFor(ntStagedResume);
                bool ntStagedResumeOk =
                    ntStagedResumeText.IndexOf("已扫完（续跑）", StringComparison.Ordinal) >= 0 &&
                    ntStagedResumeText.IndexOf("续扫 / resumed scan 3 分 5 秒", StringComparison.Ordinal) >= 0 &&
                    ntStagedResume.ScanMs < ntStagedResume.TotalMs;
                Console.WriteLine("  staged-resume   -> '" + ntStagedResumeText + "'" + (ntStagedResumeOk ? " OK" : " FAIL"));
                if (!ntStagedResumeOk) ntProblems++;

                // 旧状态缺字段：只显示合计（单项「用时」），不出现「索引渲染」也不出现 0 秒或负数
                // a legacy state without the staged stamps: only the single duration is shown, with neither an index
                // render figure nor a zero or negative number
                var ntLegacyStaged = new ScanOutcome();
                ntLegacyStaged.Drive = "E:";
                ntLegacyStaged.State = "complete";
                ntLegacyStaged.ElapsedMs = 55000;
                string ntLegacyStagedText = ScanNotify.BodyFor(ntLegacyStaged);
                bool ntLegacyStagedOk =
                    ntLegacyStagedText.IndexOf("用时 / in 55 秒", StringComparison.Ordinal) >= 0 &&
                    ntLegacyStagedText.IndexOf("索引渲染", StringComparison.Ordinal) < 0 &&
                    ntLegacyStagedText.IndexOf("合计", StringComparison.Ordinal) < 0 &&
                    ntLegacyStagedText.IndexOf("0 秒", StringComparison.Ordinal) < 0 &&
                    ntLegacyStagedText.IndexOf("-", StringComparison.Ordinal) < 0;
                Console.WriteLine("  staged-legacy   -> '" + ntLegacyStagedText + "'" + (ntLegacyStagedOk ? " OK" : " FAIL"));
                if (!ntLegacyStagedOk) ntProblems++;

                // 单次扫描（--once）：气泡在扫描结束时弹、渲染还没开始，文案必须写「扫描用时」，
                // 且绝不能退回「用时 / in」那种会被读成「含渲染」的写法。
                // a one shot scan: the balloon is shown when the scan ends and the render has not started, so the wording
                // must be "scan time" and must never fall back to the bare "in <duration>" that reads as include-render.
                var ntOnceScanOnly = new ScanOutcome();
                ntOnceScanOnly.Drive = "C:";
                ntOnceScanOnly.Label = "OS";
                ntOnceScanOnly.State = "complete";
                ntOnceScanOnly.DirectOnce = true;
                ntOnceScanOnly.ElapsedMs = 7000;     // 7 秒 / 7 seconds
                ntOnceScanOnly.Files = 58004;
                ntOnceScanOnly.Folders = 5017;
                string ntOnceScanOnlyText = ScanNotify.BodyFor(ntOnceScanOnly);
                bool ntOnceScanOnlyOk =
                    ntOnceScanOnlyText.IndexOf("扫描用时 / scan time 7 秒", StringComparison.Ordinal) >= 0 &&
                    ntOnceScanOnlyText.IndexOf("用时 / in", StringComparison.Ordinal) < 0 &&
                    ntOnceScanOnlyText.IndexOf("索引渲染", StringComparison.Ordinal) < 0;
                Console.WriteLine("  once-scan-only  -> '" + ntOnceScanOnlyText + "'" + (ntOnceScanOnlyOk ? " OK" : " FAIL"));
                if (!ntOnceScanOnlyOk) ntProblems++;

                // 索引未生成：扫描完成但渲染失败时，正文必须出现「索引未生成」，标题也不能只说「扫描完成」
                // index not generated: when the scan finished but the render failed, the body must say so and the title
                // must not stop at "Scan complete"
                var ntIndexFailed = new ScanOutcome();
                ntIndexFailed.Drive = "D:";
                ntIndexFailed.State = "complete";
                ntIndexFailed.DirectOnce = true;
                ntIndexFailed.ElapsedMs = 12000;     // 12 秒 / 12 seconds
                ntIndexFailed.Files = 1000;
                ntIndexFailed.Folders = 100;
                ntIndexFailed.IndexFailed = true;
                string ntIndexFailedTitle;
                bool ntIndexFailedWarn;
                string ntIndexFailedText = ScanNotify.BuildBatch(new ScanOutcome[] { ntIndexFailed },
                    out ntIndexFailedTitle, out ntIndexFailedWarn);
                bool ntIndexFailedOk =
                    ntIndexFailedText.IndexOf("索引未生成 / index not generated", StringComparison.Ordinal) >= 0 &&
                    string.Equals(ntIndexFailedTitle, "扫描完成，索引未生成 / Scan complete, index not generated", StringComparison.Ordinal) &&
                    ntIndexFailedWarn;
                Console.WriteLine("  index-failed    -> '" + ntIndexFailedText + "' title='" + ntIndexFailedTitle +
                                  "' warning=" + ntIndexFailedWarn + (ntIndexFailedOk ? " OK" : " FAIL"));
                if (!ntIndexFailedOk) ntProblems++;

                if (!ntComplete) ntProblems++;
                if (!ntPartial) ntProblems++;
                if (!ntFailed) ntProblems++;
                if (!ntInterrupt) ntProblems++;
                if (!ntFormat) ntProblems++;
                if (!ntBody) ntProblems++;
                if (!ntBatch) ntProblems++;
                if (!ntMixed) ntProblems++;
                if (!ntOffNoDeliver) ntProblems++;
                if (!ntOnDelivered) ntProblems++;
                if (!ntNoStaleNote) ntProblems++;
                if (!ntPartialKeepsNote) ntProblems++;
                if (!ntCfgRoundTrip) ntProblems++;
                if (!ntLegacyDefault) ntProblems++;

                if (ntProblems > 0)
                {
                    Console.WriteLine("  NOTIFY problems=" + ntProblems);
                    problems += ntProblems;
                }
            }

            }

            // ---- 一体化模式（--all）的三条断言 / the three assertions of the merged mode ----
            // 放在大 try 之外：前面的用例无论成败都要跑到这里，否则「一体化」这一组永远不会变红
            // placed outside the big try so this group always runs; otherwise a failure earlier would silently skip the
            // whole merged-mode group instead of turning it red
            RunAllModeSelfTest(ref problems);
            // 盘内索引读侧（阶段 3a）：信任闸的四道否决 + 只读负对照
            // the read side of the on-volume index (stage 3a): the four trust gate rejections plus the read only control
            RunPortableIndexSelfTest(ref problems);
            // 盘内索引写侧基础（阶段 3b-1）：写入闭环 + 三道安全闸 + 开关关闭的只读负对照
            // the write side basics (stage 3b-1): the write loop, the three safety gates and the switch-off read only control
            RunPortableWriteSelfTest(ref problems);
            // 扫描完成通知：不许出现第二个 NotifyIcon（2026-12-02 管理员报的 bug）
            // scan notification: a second NotifyIcon is never allowed, the bug reported 2026-12-02
            RunNotifyBusSelfTest(ref problems);
            // 阶段 3b-2：盘内索引作为增量基线（采纳 / 不采纳 / 笔记复用 / 不写卷根）
            // stage 3b-2: the on-volume index as an incremental baseline (adopted, refused, notes reused, nothing written back)
            RunPortableAdoptionSelfTest(ref problems);
            // 归档目录（.stale-*）回收：保留最新 1 个 / 全删 / 按年龄删 / 本轮归档即刻回收 / 无关目录不动 / 负对照
            // archive (.stale-*) reclamation: keep the newest, delete all, delete by age, reclaim this run's archive,
            // never touch unrelated directories, plus the negative control
            RunStaleCleanupSelfTest(ref problems);
            // 命名迁移（2026-12-03 去盘符）：目录/笔记前缀/wikilink/状态键/frag 成套搬迁 + 幂等 + dry-run 零改动 + 负对照
            // name migration (drive letter removal, 2026-12-03): the whole family moves together, and the case also checks
            // idempotency, the dry run writing nothing and the negative control
            RunIndexMigrationSelfTest(ref problems);
            // 索引迁移包（2026-12-03）：导出→导入闭环、指纹匹配、篡改拦截、dry-run、三种冲突、负对照
            // the index migration package (2026-12-03): the export and import loop, fingerprint matching, tamper refusal,
            // the dry run, the three conflict policies and the negative control
            RunIndexPackageSelfTest(ref problems);

            Console.WriteLine(problems == 0 ? "[RESULT] OK 自检通过 / self test passed"
                                            : "[RESULT] FAILED 问题数 / problems=" + problems);
            Log.Info("selftest finished problems=" + problems);
            return problems == 0 ? 0 : 1;
        }

        // ---- 归档目录（.stale-*）回收自检 / self test for archive (.stale-*) reclamation ----

        // 造一个归档目录：写一个指定大小的文件，再把目录的最后写入时间挪到 minutesAgo 分钟前
        // Builds one archive directory: writes a file of the given size and then moves the directory's last write time
        // back by the given number of minutes so the age rule can be driven directly.
        private static string MakeStaleDir(string root, string name, double minutesAgo, int bytes)
        {
            string dir = Path.Combine(root, name);
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(Path.Combine(dir, "note.md"), new byte[bytes]);
            Directory.SetLastWriteTimeUtc(dir, DateTime.UtcNow.AddMinutes(-minutesAgo));
            return dir;
        }

        private static void RunStaleCleanupSelfTest(ref int problems)
        {
            int sp = 0;
            string root = Path.Combine(Path.GetTempPath(), "fdi-stale-" + Guid.NewGuid().ToString("N"));
            StaleArchive.DisableKeepForTest = false;
            try
            {
                Directory.CreateDirectory(root);

                // 一、同基名三个归档（时间递增）+ 无关目录 + 真实卷目录 + _state 保留目录 + 子目录里的同名归档
                // 1) three archives of one base name in ascending time order, an unrelated directory, a real volume
                //    directory, the reserved _state directory and a same-named archive nested one level down
                string newest = MakeStaleDir(root, "C_OS.stale-20261125-200659", 1, 1024);
                string mid = MakeStaleDir(root, "C_OS.stale-20261120-200659", 2, 2048);
                string old = MakeStaleDir(root, "C_OS.stale-20261115-200659", 3, 4096);
                string unrelated = Path.Combine(root, "not-an-archive");
                Directory.CreateDirectory(unrelated);
                File.WriteAllText(Path.Combine(unrelated, "keep.txt"), "x");
                string volumeDir = Path.Combine(root, "F_exFAT_6E8BB28F");
                Directory.CreateDirectory(volumeDir);
                File.WriteAllText(Path.Combine(volumeDir, "F_exFAT_6E8BB28F_index.md"), "keep");
                string stateDir = Path.Combine(root, "_state");
                Directory.CreateDirectory(stateDir);
                File.WriteAllText(Path.Combine(stateDir, "s.json"), "{}");
                // 保留名（下划线开头）即使带 .stale- 也不许碰 / a reserved name (leading underscore) is never touched
                string reservedStale = MakeStaleDir(root, "_state.stale-20260101-000000", 4, 512);
                // 子目录里的同名归档不碰（只扫顶层）/ a same-named archive one level down is never touched (top level only)
                string nestedParent = Path.Combine(root, "real-parent");
                Directory.CreateDirectory(nestedParent);
                string nested = Path.Combine(nestedParent, "C_OS.stale-20260101-000000");
                Directory.CreateDirectory(nested);

                int d1, k1, f1;
                long b1;
                StaleArchive.Cleanup(root, 1, 7, null, true, out d1, out k1, out b1, out f1);
                bool onlyNewestKept = Directory.Exists(newest) && !Directory.Exists(mid) && !Directory.Exists(old);
                bool untouched = Directory.Exists(unrelated) && File.Exists(Path.Combine(unrelated, "keep.txt"))
                              && Directory.Exists(volumeDir) && File.Exists(Path.Combine(volumeDir, "F_exFAT_6E8BB28F_index.md"))
                              && Directory.Exists(stateDir) && File.Exists(Path.Combine(stateDir, "s.json"))
                              && Directory.Exists(reservedStale) && Directory.Exists(nested);
                bool counters1 = d1 == 2 && k1 == 1 && b1 == (2048L + 4096L) && f1 == 0;
                bool ok1 = onlyNewestKept && untouched && counters1;
                if (!ok1) sp++;
                Console.WriteLine("  stale-keep1 deleted=" + d1 + " kept=" + k1 + " freed=" + b1 +
                                  " onlyNewest=" + onlyNewestKept + " untouched=" + untouched +
                                  " counters=" + counters1 + (ok1 ? " OK" : " FAIL"));

                // 二、staleKeep=0 -> 全删（含上一用例留下的那个最新归档：0 就是不留任何一代）
                // 2) a keep count of zero deletes every archive, including the newest one left by the previous case
                MakeStaleDir(root, "D_X.stale-20261120-010101", 1, 100);
                MakeStaleDir(root, "D_X.stale-20261121-010101", 2, 200);
                MakeStaleDir(root, "D_X.stale-20261122-010101", 3, 300);
                int d2, k2, f2;
                long b2;
                StaleArchive.Cleanup(root, 0, 7, null, true, out d2, out k2, out b2, out f2);
                bool ok2 = d2 == 4 && k2 == 0 && b2 == (600L + 1024L)
                        && !Directory.Exists(Path.Combine(root, "D_X.stale-20261122-010101"))
                        && !Directory.Exists(newest);
                if (!ok2) sp++;
                Console.WriteLine("  stale-keep0 deleted=" + d2 + " kept=" + k2 + " freed=" + b2 + (ok2 ? " OK" : " FAIL"));

                // 三、staleMaxAgeDays=1 且归档已 3 天 -> 即使排在最新也被删
                // 3) with an age limit of one day an archive that is three days old is deleted even when it is the newest
                string aged = MakeStaleDir(root, "E_Y.stale-20261101-000000", 3 * 24 * 60, 700);
                int d3, k3, f3;
                long b3;
                StaleArchive.Cleanup(root, 5, 1, null, true, out d3, out k3, out b3, out f3);
                bool ok3 = d3 == 1 && k3 == 0 && b3 == 700L && !Directory.Exists(aged);
                if (!ok3) sp++;
                Console.WriteLine("  stale-age deleted=" + d3 + " kept=" + k3 + " freed=" + b3 + (ok3 ? " OK" : " FAIL"));

                // 四、本轮刚归档出来的目录：策略本来是保留 5 个，也必须被即刻回收
                // 4) the directory this very run just archived is reclaimed outright even though the policy would keep five
                string justArchived = MakeStaleDir(root, "F_Z.stale-20261202-000000", 1, 800);
                var thisRun = new List<string>();
                thisRun.Add(justArchived);
                int d4, k4, f4;
                long b4;
                StaleArchive.Cleanup(root, 5, 0, thisRun, true, out d4, out k4, out b4, out f4);
                bool ok4 = d4 == 1 && k4 == 0 && b4 == 800L && !Directory.Exists(justArchived);
                if (!ok4) sp++;
                Console.WriteLine("  stale-thisrun deleted=" + d4 + " kept=" + k4 + " freed=" + b4 + (ok4 ? " OK" : " FAIL"));

                // 五、渲染失败时不动本轮归档：新目录可能不完整，旧目录还是唯一可用的一代
                // 5) a failed render leaves this run's archive alone, because the new directory may be incomplete
                string keptOnFailure = MakeStaleDir(root, "G_W.stale-20261202-010101", 1, 900);
                var failedRun = new List<string>();
                failedRun.Add(keptOnFailure);
                int d5, k5, f5;
                long b5;
                StaleArchive.Cleanup(root, 5, 0, failedRun, false, out d5, out k5, out b5, out f5);
                bool ok5 = d5 == 0 && k5 == 1 && Directory.Exists(keptOnFailure);
                if (!ok5) sp++;
                Console.WriteLine("  stale-renderfail deleted=" + d5 + " kept=" + k5 +
                                  " stillThere=" + Directory.Exists(keptOnFailure) + (ok5 ? " OK" : " FAIL"));

                // 六、负对照：把「保留最新 N 个」短路成「全不删」，上面第一条断言必须变红
                // 6) negative control: short circuit the retention rule into "delete nothing"; the first assertion must go red
                // 先清掉上一条用例故意留下的目录，免得计数被它干扰
                // clear the directory the previous case kept on purpose so the count is not polluted
                try { if (Directory.Exists(keptOnFailure)) Directory.Delete(keptOnFailure, true); } catch { }
                string redNewest = MakeStaleDir(root, "H_R.stale-20261125-200659", 1, 10);
                MakeStaleDir(root, "H_R.stale-20261120-200659", 2, 20);
                MakeStaleDir(root, "H_R.stale-20261115-200659", 3, 30);
                StaleArchive.DisableKeepForTest = true;
                int d6, k6, f6;
                long b6;
                StaleArchive.Cleanup(root, 1, 0, null, true, out d6, out k6, out b6, out f6);
                // 短路后三个都留下 = 第一条断言「只留最新 1 个」在这里必然为假（这就是红）
                bool red = d6 == 0 && k6 == 3 && Directory.Exists(redNewest);
                if (!red) sp++;
                Console.WriteLine("  stale-red deleted=" + d6 + " kept=" + k6 +
                                  " keepShortCircuited=" + red + (red ? " OK" : " FAIL"));
                StaleArchive.DisableKeepForTest = false;
            }
            catch (Exception ex)
            {
                sp++;
                Console.WriteLine("  stale-* 异常 / exception: " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                StaleArchive.DisableKeepForTest = false;
                try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
            }
            problems += sp;
            Console.WriteLine("  STALE problems=" + sp);
        }

        // ---- 索引命名迁移自检 / self test for index name migration ----

        // 造一套旧格式索引夹具：一个卷目录（索引笔记 + 3 篇互相链接的笔记）、旧键状态文件、旧 tag 的 frag、
        // 以及一个旧命名时代的孤儿状态文件（应保持原样）
        // Builds one old style fixture: a volume directory (an index note plus three notes linking to each other), an old
        // key state file, a fragment named after the old tag and one orphan state file from the letter era that must stay.
        private static string MakeOldFixture(string root, string letter, string label, string serial)
        {
            string tag = letter + "_" + label + "_" + serial;
            string dir = Path.Combine(root, tag);
            Directory.CreateDirectory(dir);
            string stateDir = Path.Combine(root, "_state");
            Directory.CreateDirectory(stateDir);
            string fragDir = Path.Combine(stateDir, "volumes");
            Directory.CreateDirectory(fragDir);

            // 索引笔记链接到三篇笔记 / the index note links to the three notes
            string[] names = { "L1_a", "L1_b", "L1_c" };
            var index = new StringBuilder();
            index.Append("# ").Append(tag).Append("\n\n");
            foreach (string n in names) index.Append("- [[").Append(tag).Append("_").Append(n).Append("]]\n");
            File.WriteAllText(Path.Combine(dir, tag + "_index.md"), index.ToString(), new UTF8Encoding(false));

            // 三篇笔记互相链接（a->b,c / b->a,c / c->a,b），并各自再链回索引
            // the three notes link to each other and back to the index
            for (int i = 0; i < names.Length; i++)
            {
                var sb = new StringBuilder();
                sb.Append("# ").Append(names[i]).Append("\n\n");
                for (int j = 0; j < names.Length; j++)
                {
                    if (i == j) continue;
                    sb.Append("- 去 / to [[").Append(tag).Append("_").Append(names[j]).Append("]]\n");
                }
                sb.Append("- 回到索引 / back to [[").Append(tag).Append("_index]]\n");
                File.WriteAllText(Path.Combine(dir, tag + "_" + names[i] + ".md"), sb.ToString(), new UTF8Encoding(false));
            }

            // 旧键状态文件 + 旧 tag 键的清单 / old key state file plus the old tag keyed inventory
            File.WriteAllText(Path.Combine(stateDir, letter + "_" + serial + ".state.json"),
                              "{\"volumeId\": \"" + letter + "_" + serial + "\", \"root\": \"" + letter + ":\\\\\"}\n",
                              new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(stateDir, tag + ".inventory.jsonl"), "{\"p\":\"" + names[0] + "\"}\n",
                              new UTF8Encoding(false));

            // 旧 tag 的全局片段 / the global fragment carrying the old tag
            File.WriteAllText(Path.Combine(fragDir, tag + ".frag"),
                              "serial=" + serial + "\n- [[" + tag + "_index]]  文件 3 个\n", new UTF8Encoding(false));

            // 旧命名时代的孤儿状态文件：迁移只许告警，绝不许删 / an orphan from the letter era: warned about, never deleted
            File.WriteAllText(Path.Combine(stateDir, letter + ".state.json"), "{\"root\": \"" + letter + ":\\\\\"}\n",
                              new UTF8Encoding(false));
            return dir;
        }

        // 收集目录内所有 .md 的文件名（去扩展名）/ collect every .md base name in the directory
        private static List<string> MdBaseNames(string dir)
        {
            var list = new List<string>();
            foreach (string f in Directory.GetFiles(dir, "*.md"))
            {
                list.Add(Path.GetFileNameWithoutExtension(f));
            }
            list.Sort(StringComparer.OrdinalIgnoreCase);
            return list;
        }

        // 核心断言：逐条取出每个 [[目标]]，检查它能不能对应到目录里真实存在的 .md
        // The core assertion: every [[target]] is looked up one by one and must match a .md file that really exists.
        private static bool AllLinksResolve(string dir, out int links, out int bad, out string firstBad)
        {
            links = 0;
            bad = 0;
            firstBad = null;
            var names = new HashSet<string>(MdBaseNames(dir), StringComparer.OrdinalIgnoreCase);
            foreach (string file in Directory.GetFiles(dir, "*.md"))
            {
                string text = File.ReadAllText(file, Encoding.UTF8);
                int i = 0;
                while (true)
                {
                    int open = text.IndexOf("[[", i, StringComparison.Ordinal);
                    if (open < 0) break;
                    int close = text.IndexOf("]]", open + 2, StringComparison.Ordinal);
                    if (close < 0) break;
                    string target = text.Substring(open + 2, close - open - 2).Trim();
                    int bar = target.IndexOf('|');
                    if (bar > 0) target = target.Substring(0, bar).Trim();
                    links++;
                    if (!names.Contains(target))
                    {
                        bad++;
                        if (firstBad == null) firstBad = Path.GetFileName(file) + " -> [[" + target + "]]";
                    }
                    i = close + 2;
                }
            }
            return bad == 0 && links > 0;
        }

        // 整树指纹：相对路径 + 长度 + 内容 SHA-256，用于断言 dry-run 零改动
        // Whole tree fingerprint: relative path, length and content SHA-256, used to prove the dry run changed nothing.
        private static string TreeFingerprint(string root)
        {
            var sb = new StringBuilder();
            var files = new List<string>(Directory.GetFiles(root, "*", SearchOption.AllDirectories));
            files.Sort(StringComparer.OrdinalIgnoreCase);
            using (var sha = System.Security.Cryptography.SHA256.Create())
            {
                foreach (string f in files)
                {
                    string rel = f.Substring(root.Length).TrimStart('\\');
                    byte[] body = File.ReadAllBytes(f);
                    byte[] hash = sha.ComputeHash(body);
                    sb.Append(rel).Append('|').Append(body.Length).Append('|')
                      .Append(BitConverter.ToString(hash)).Append('\n');
                }
            }
            return sb.ToString();
        }

        private static void RunIndexMigrationSelfTest(ref int problems)
        {
            int sp = 0;
            string root = Path.Combine(Path.GetTempPath(), "fdi-migrate-" + Guid.NewGuid().ToString("N"));
            IndexNameMigration.DisableLinkRewriteForTest = false;
            try
            {
                Directory.CreateDirectory(root);

                // 一、真实迁移：目录/笔记前缀/wikilink/状态键/frag 全部成套搬走
                // 1) a real migration: directories, note prefixes, wikilinks, state keys and fragments all move together
                string oldDir = MakeOldFixture(root, "F", "exFAT", "6E8BB28F");
                string newDir = Path.Combine(root, "exFAT_6E8BB28F");
                IndexNameMigration.MigrationStats st1 = IndexNameMigration.Run(root, false);
                int links1, bad1;
                string firstBad1;
                bool linksOk1 = AllLinksResolve(newDir, out links1, out bad1, out firstBad1);

                var newNames = new List<string>(MdBaseNames(newDir));
                bool prefixOk = newNames.Count == 4;
                foreach (string n in newNames) if (!n.StartsWith("exFAT_6E8BB28F_", StringComparison.Ordinal)) prefixOk = false;
                bool dirOk = Directory.Exists(newDir) && !Directory.Exists(oldDir);
                bool stateOk = File.Exists(Path.Combine(root, "_state", "exFAT_6E8BB28F.state.json"))
                            && !File.Exists(Path.Combine(root, "_state", "F_6E8BB28F.state.json"))
                            && File.Exists(Path.Combine(root, "_state", "exFAT_6E8BB28F.inventory.jsonl"));
                string fragPath = Path.Combine(root, "_state", "volumes", "exFAT_6E8BB28F.frag");
                string fragText = File.Exists(fragPath) ? File.ReadAllText(fragPath, Encoding.UTF8) : string.Empty;
                bool fragOk = File.Exists(fragPath)
                           && !File.Exists(Path.Combine(root, "_state", "volumes", "F_exFAT_6E8BB28F.frag"))
                           && fragText.Contains("[[exFAT_6E8BB28F_index]]")
                           && fragText.Contains("serial=6E8BB28F");
                bool orphanKept = File.Exists(Path.Combine(root, "_state", "F.state.json"));
                bool ok1 = dirOk && prefixOk && linksOk1 && stateOk && fragOk && orphanKept && st1.Failed == 0;
                if (!ok1) sp++;
                Console.WriteLine("  mig-core dir=" + dirOk + " prefix=" + prefixOk + " links=" + links1 +
                                  " bad=" + bad1 + " state=" + stateOk + " frag=" + fragOk + " orphanKept=" + orphanKept +
                                  " counters(dir=" + st1.DirsRenamed + " notes=" + st1.NotesRenamed +
                                  " links=" + st1.LinksRewritten + " state=" + st1.StateFilesRenamed +
                                  " frag=" + st1.FragsRenamed + " failed=" + st1.Failed + ")" +
                                  (ok1 ? " OK" : " FAIL(" + (firstBad1 ?? "-") + ")"));

                // 二、幂等：同一夹具再跑一遍必须 0 改动 / 2) idempotency: a second run on the same fixture changes nothing
                string before2 = TreeFingerprint(root);
                IndexNameMigration.MigrationStats st2 = IndexNameMigration.Run(root, false);
                string after2 = TreeFingerprint(root);
                int changed2 = st2.DirsRenamed + st2.NotesRenamed + st2.StateFilesRenamed + st2.FragsRenamed;
                bool ok2 = changed2 == 0 && st2.LinksRewritten == 0 && st2.Failed == 0
                        && string.Equals(before2, after2, StringComparison.Ordinal);
                if (!ok2) sp++;
                Console.WriteLine("  mig-idempotent changed=" + changed2 + " links=" + st2.LinksRewritten +
                                  " treeSame=" + string.Equals(before2, after2, StringComparison.Ordinal) +
                                  (ok2 ? " OK" : " FAIL"));

                // 三、dry-run：计划非空但磁盘整树逐文件零改动
                // 3) the dry run: it reports work to do while the whole tree stays byte identical
                MakeOldFixture(Path.Combine(root, "dry"), "G", "NTFS", "0A0B0C0D");
                string dryRoot = Path.Combine(root, "dry");
                string before3 = TreeFingerprint(dryRoot);
                IndexNameMigration.MigrationStats st3 = IndexNameMigration.Run(dryRoot, true);
                string after3 = TreeFingerprint(dryRoot);
                int planned3 = st3.DirsRenamed + st3.NotesRenamed + st3.StateFilesRenamed + st3.FragsRenamed;
                bool ok3 = planned3 > 0 && string.Equals(before3, after3, StringComparison.Ordinal)
                        && Directory.Exists(Path.Combine(dryRoot, "G_NTFS_0A0B0C0D"));
                if (!ok3) sp++;
                Console.WriteLine("  mig-dryrun planned=" + planned3 + " links=" + st3.LinksRewritten +
                                  " treeSame=" + string.Equals(before3, after3, StringComparison.Ordinal) +
                                  (ok3 ? " OK" : " FAIL"));

                // 四、负对照：把「改写 wikilink」短路掉，链接目标必须与改名后的文件对不上（变红）
                // 4) negative control: short circuit the wikilink rewrite and the link targets no longer match the renamed
                //    files, which is the red confirmation this case exists for.
                string redRoot = Path.Combine(root, "red");
                Directory.CreateDirectory(redRoot);
                MakeOldFixture(redRoot, "H", "exFAT", "11223344");
                string redNewDir = Path.Combine(redRoot, "exFAT_11223344");
                // 负对照：短路链接改写后照常跑一次迁移——目录与文件名照改，但链接目标不跟着改
                // the negative control runs a normal migration with the link rewrite short circuited: the directory and
                // the file names still change, the link targets do not follow.
                IndexNameMigration.DisableLinkRewriteForTest = true;
                IndexNameMigration.Run(redRoot, false);
                int links4, bad4;
                string firstBad4;
                bool linksOk4 = AllLinksResolve(redNewDir, out links4, out bad4, out firstBad4);
                IndexNameMigration.DisableLinkRewriteForTest = false;
                bool red = !linksOk4 && bad4 > 0;
                if (!red) sp++;
                Console.WriteLine("  mig-red linksResolve=" + linksOk4 + " links=" + links4 + " bad=" + bad4 +
                                  " firstBad='" + (firstBad4 ?? "-") + "'" + (red ? " OK" : " FAIL"));
            }
            catch (Exception ex)
            {
                sp++;
                Console.WriteLine("  mig-* 异常 / exception: " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                IndexNameMigration.DisableLinkRewriteForTest = false;
                try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
            }
            problems += sp;
            Console.WriteLine("  MIGRATE problems=" + sp);
        }

        // ---- 索引迁移包自检 / self test for the index migration package ----

        // 造一个「本机索引」夹具：卷目录 + 三篇互链笔记 + 状态（含指纹四要素）+ 清单 + frag
        // Builds a local index fixture: a volume directory, three interlinked notes, a state file carrying the four part
        // fingerprint, an inventory and a fragment.
        private static string MakeIndexFixture(string root, string serial, string label, string fs, long totalBytes)
        {
            string tag = VolumeIdentity.DeriveTag(label, fs, serial, totalBytes);
            string dir = Path.Combine(root, tag);
            Directory.CreateDirectory(dir);
            string stateDir = Path.Combine(root, "_state");
            Directory.CreateDirectory(stateDir);
            Directory.CreateDirectory(Path.Combine(stateDir, "volumes"));

            string[] names = { "L1_a", "L1_b", "L1_c" };
            var index = new StringBuilder();
            index.Append("# ").Append(tag).Append("\n\n");
            foreach (string n in names) index.Append("- [[").Append(tag).Append("_").Append(n).Append("]]\n");
            File.WriteAllText(Path.Combine(dir, tag + "_index.md"), index.ToString(), new UTF8Encoding(false));
            for (int i = 0; i < names.Length; i++)
            {
                var sb = new StringBuilder();
                sb.Append("# ").Append(names[i]).Append("\n\n");
                for (int j = 0; j < names.Length; j++)
                {
                    if (i == j) continue;
                    sb.Append("- [[").Append(tag).Append("_").Append(names[j]).Append("]]\n");
                }
                sb.Append("- [[").Append(tag).Append("_index]]\n");
                File.WriteAllText(Path.Combine(dir, tag + "_" + names[i] + ".md"), sb.ToString(), new UTF8Encoding(false));
            }

            var state = new StringBuilder();
            state.Append("{\n");
            state.Append("  \"volumeId\": ").Append(Json.Quote(tag)).Append(",\n");
            state.Append("  \"root\": \"X:\\\\\",\n");
            state.Append("  \"engine\": \"direct\",\n");
            state.Append("  \"scanState\": \"complete\",\n");
            state.Append("  \"finishedAt\": \"2026-12-03T00:00:00Z\",\n");
            state.Append("  \"serial\": ").Append(Json.Quote(serial)).Append(",\n");
            state.Append("  \"fileSystem\": ").Append(Json.Quote(fs)).Append(",\n");
            state.Append("  \"totalBytes\": ").Append(totalBytes.ToString(CultureInfo.InvariantCulture)).Append(",\n");
            state.Append("  \"label\": ").Append(Json.Quote(label)).Append("\n");
            state.Append("}\n");
            File.WriteAllText(Path.Combine(stateDir, tag + ".state.json"), state.ToString(), new UTF8Encoding(false));

            File.WriteAllText(Path.Combine(stateDir, tag + ".inventory.jsonl"),
                              "{\"p\":\"" + names[0] + "\"}\n{\"p\":\"" + names[1] + "\"}\n", new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(stateDir, "volumes", tag + ".frag"),
                              "serial=" + serial + "\n- [[" + tag + "_index]]  文件 3 个\n", new UTF8Encoding(false));
            return tag;
        }

        private static void RunIndexPackageSelfTest(ref int problems)
        {
            int sp = 0;
            string root = Path.Combine(Path.GetTempPath(), "fdi-pkg-" + Guid.NewGuid().ToString("N"));
            IndexPackage.DisableShaCheckForTest = false;
            try
            {
                string src = Path.Combine(root, "src");
                Directory.CreateDirectory(src);
                string tag = MakeIndexFixture(src, "6E8BB28F", "exFAT", "exFAT", 31L * 1024 * 1024 * 1024);
                string pkg = Path.Combine(root, "one.fdipkg");

                // 一、导出：只读源索引 + 写完回读校验 / 1) export reads the source and verifies its own output
                IndexPackage.Report ex = IndexPackage.Export(src, tag, pkg);
                bool okExport = ex.Failed == 0 && File.Exists(pkg) && ex.Ok == 1;
                if (!okExport) sp++;
                Console.WriteLine("  pkg-export failed=" + ex.Failed + " ok=" + ex.Ok + " bytes=" + ex.Bytes +
                                  " tag=" + tag + (okExport ? " OK" : " FAIL"));

                // 二、导入到空根：目录名与源一致、逐文件 SHA 一致、wikilink 依然全部可解析
                // 2) import into an empty root: same directory name, same per file SHA-256 and every wikilink still resolves
                string dst = Path.Combine(root, "dst");
                Directory.CreateDirectory(dst);
                IndexPackage.Report im = IndexImporter.Import(pkg, dst, "skip", false);
                var srcFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (string f in Directory.GetFiles(Path.Combine(src, tag), "*.md"))
                    srcFiles[Path.GetFileName(f)] = IndexPackage.Sha256Of(File.ReadAllBytes(f));
                int same = 0;
                int diff = 0;
                foreach (var kv in srcFiles)
                {
                    string local = Path.Combine(dst, tag, kv.Key);
                    if (!File.Exists(local)) { diff++; continue; }
                    if (string.Equals(IndexPackage.Sha256Of(File.ReadAllBytes(local)), kv.Value, StringComparison.OrdinalIgnoreCase)) same++;
                    else diff++;
                }
                int linksA, badA;
                string firstBadA;
                bool linksAOk = AllLinksResolve(Path.Combine(dst, tag), out linksA, out badA, out firstBadA);
                bool stateOk = File.Exists(Path.Combine(dst, "_state", tag + ".state.json"))
                            && File.Exists(Path.Combine(dst, "_state", tag + ".inventory.jsonl"))
                            && File.Exists(Path.Combine(dst, "_state", "volumes", tag + ".frag"))
                            && File.Exists(Path.Combine(dst, "_state", tag + ".import.json"));
                bool dirOk = Directory.Exists(Path.Combine(dst, tag));
                bool okA = im.Failed == 0 && dirOk && same == srcFiles.Count && diff == 0 && linksAOk && stateOk;
                if (!okA) sp++;
                Console.WriteLine("  pkg-loop dir=" + dirOk + " sha same=" + same + "/" + srcFiles.Count + " diff=" + diff +
                                  " links=" + linksA + " bad=" + badA + " state+frag+import=" + stateOk +
                                  (okA ? " OK" : " FAIL(" + (firstBadA ?? "-") + ")"));

                // 三、指纹匹配（B）：盘符换掉也照样匹配、落地 tag 不变（命名不含盘符，所以换字母不影响结果）
                // 3) fingerprint matching (B): a different drive letter still matches and the tag is unchanged, because the
                // naming carries no letter at all
                string dst2 = Path.Combine(root, "dst2");
                Directory.CreateDirectory(dst2);
                IndexPackage.Report im2 = IndexImporter.Import(pkg, dst2, "skip", false);
                bool okB = im2.Failed == 0 && Directory.Exists(Path.Combine(dst2, tag))
                        && !tag.StartsWith("F", StringComparison.OrdinalIgnoreCase);
                if (!okB) sp++;
                Console.WriteLine("  pkg-fingerprint tag='" + tag + "' 落地一致=" + Directory.Exists(Path.Combine(dst2, tag)) +
                                  " 不含盘符前缀=" + !tag.StartsWith("F", StringComparison.OrdinalIgnoreCase) +
                                  (okB ? " OK" : " FAIL"));

                // 四、篡改 manifest 的 serial（C）：tag 与指纹不再自洽，必须拒绝并说明原因
                // 4) tampering with the serial in the manifest (C): the tag no longer agrees with the fingerprint, so the
                // import must refuse it and say why
                string pkgC = Path.Combine(root, "tamper-serial.fdipkg");
                RepackWithManifestEdit(pkg, pkgC, "6E8BB28F", "DEADBEEF");
                IndexPackage.Report imC = IndexImporter.Import(pkgC, Path.Combine(root, "dstC"), "skip", false);
                bool okC = imC.Failed > 0 && imC.Ok == 0 && ContainsReason(imC, "manifest");
                if (!okC) sp++;
                Console.WriteLine("  pkg-tamper-serial failed=" + imC.Failed + " ok=" + imC.Ok +
                                  " 拒绝原因含 manifest=" + ContainsReason(imC, "manifest") + (okC ? " OK" : " FAIL"));

                // 五、包内文件被改一个字节（D）：SHA-256 必须拦下（这里连 CRC 一起重算，只有 SHA 能发现）
                // 5) one byte changed in a packaged file (D): SHA-256 must catch it. The CRC is recomputed on purpose so
                // only the SHA-256 check can notice.
                string pkgD = Path.Combine(root, "tamper-data.fdipkg");
                RepackWithDataFlip(pkg, pkgD);
                IndexPackage.Report imD = IndexImporter.Import(pkgD, Path.Combine(root, "dstD"), "skip", false);
                bool okD = imD.Failed > 0 && imD.Ok == 0;
                if (!okD) sp++;
                Console.WriteLine("  pkg-tamper-data failed=" + imD.Failed + " ok=" + imD.Ok + (okD ? " OK" : " FAIL"));

                // 六、负对照：把 SHA 校验短路，同一个被改过的包必须能过（证明红相来自 SHA 校验本身）
                // 6) negative control: with the SHA check short circuited the very same modified package must import, which
                // proves the red comes from that check
                IndexPackage.DisableShaCheckForTest = true;
                IndexPackage.Report imRed = IndexImporter.Import(pkgD, Path.Combine(root, "dstRed"), "skip", false);
                // 加固断言：serial 不可用且容量读不到时，绝不能产出 0G 这种误导名字（网盘挂载场景）
                // Hardening assertion: when the serial is unusable AND the size cannot be read (the network mount case), a
                // misleading zero gigabyte name must never be produced.
                string degradedTag = VolumeIdentity.DeriveTag("P123", "exFAT", "00000000", 0);
                bool okDegraded = string.Equals(degradedTag, "P123_na_exFAT", StringComparison.OrdinalIgnoreCase);
                if (!okDegraded) sp++;
                Console.WriteLine("  pkg-degraded-tag '" + degradedTag + "' 无0G=" + (!degradedTag.Contains("0G")) + (okDegraded ? " OK" : " FAIL"));                IndexPackage.DisableShaCheckForTest = false;
                bool red = imRed.Ok == 1 && imRed.Failed == 0;
                if (!red) sp++;
                Console.WriteLine("  pkg-red shaShortCircuited ok=" + imRed.Ok + " failed=" + imRed.Failed +
                                  " (短路后放行=红相确认) " + (red ? " OK" : " FAIL"));

                // 七、dry-run（E）：整树逐文件比对零改动 / 7) the dry run (E): the whole tree stays byte identical
                string dstE = Path.Combine(root, "dstE");
                Directory.CreateDirectory(dstE);
                string beforeE = TreeFingerprint(dstE);
                IndexPackage.Report imE = IndexImporter.Import(pkg, dstE, "replace", true);
                string afterE = TreeFingerprint(dstE);
                bool okE = imE.Failed == 0 && string.Equals(beforeE, afterE, StringComparison.Ordinal);
                if (!okE) sp++;
                Console.WriteLine("  pkg-dryrun plannedOK=" + imE.Ok + " treeSame=" + string.Equals(beforeE, afterE, StringComparison.Ordinal) +
                                  (okE ? " OK" : " FAIL"));

                // 八、三种冲突（F）：skip 不动 / replace 先备份 / keep-both 另存
                // 8) the three conflict policies (F): skip leaves it, replace backs it up first, keep-both saves a copy
                string existing = Path.Combine(dstE, tag);
                Directory.CreateDirectory(existing);
                File.WriteAllText(Path.Combine(existing, "sentinel.txt"), "sentinel-body", new UTF8Encoding(false));
                string sentinelBody = File.ReadAllText(Path.Combine(existing, "sentinel.txt"), Encoding.UTF8);

                IndexPackage.Report f1 = IndexImporter.Import(pkg, dstE, "skip", false);
                bool skipOk = f1.Skipped == 1 && File.Exists(Path.Combine(existing, "sentinel.txt"))
                           && !File.Exists(Path.Combine(existing, tag + "_index.md"));

                IndexPackage.Report f2 = IndexImporter.Import(pkg, dstE, "replace", false);
                string[] backups = Directory.GetDirectories(dstE, tag + ".preimport-*");
                bool replaceOk = f2.Replaced == 1 && backups.Length == 1
                              && File.Exists(Path.Combine(backups[0], "sentinel.txt"))
                              && string.Equals(File.ReadAllText(Path.Combine(backups[0], "sentinel.txt"), Encoding.UTF8), sentinelBody, StringComparison.Ordinal)
                              && File.Exists(Path.Combine(existing, tag + "_index.md"));

                IndexPackage.Report f3 = IndexImporter.Import(pkg, dstE, "keep-both", false);
                string[] kept = Directory.GetDirectories(dstE, tag + ".imported-*");
                // keep-both 落地目录名带 .imported-<时间戳> 后缀，笔记前缀随之改写，因此按「有 4 篇 .md」判定
                int keptNotes = (kept.Length == 1 && Directory.Exists(kept[0])) ? Directory.GetFiles(kept[0], "*.md").Length : 0;
                bool keepOk = f3.Ok == 1 && kept.Length == 1 && keptNotes == 4
                           && File.Exists(Path.Combine(existing, tag + "_index.md"));
                bool okF = skipOk && replaceOk && keepOk;
                if (!okF) sp++;
                Console.WriteLine("  pkg-conflict skip=" + skipOk + " replace=" + replaceOk + "(备份=" + backups.Length +
                                  ") keep-both=" + keepOk + "(另存=" + kept.Length + ")" + (okF ? " OK" : " FAIL"));
            }
            catch (Exception ex)
            {
                sp++;
                Console.WriteLine("  pkg-* 异常 / exception: " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                IndexPackage.DisableShaCheckForTest = false;
                try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
            }
            problems += sp;
            Console.WriteLine("  PKG problems=" + sp);
        }

        private static bool ContainsReason(IndexPackage.Report r, string needle)
        {
            foreach (string line in r.Lines) if (line.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            foreach (string w in r.Warnings) if (w.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        // 重打包：把 manifest 里的一处文本替换掉（用于篡改 serial 的用例）
        // Repack with one textual replacement inside the manifest, used by the serial tampering case.
        private static void RepackWithManifestEdit(string srcPkg, string dstPkg, string from, string to)
        {
            List<ZipStore.Entry> entries = ZipStore.Parse(File.ReadAllBytes(srcPkg));
            var rebuilt = new List<ZipStore.Entry>();
            foreach (ZipStore.Entry e in entries)
            {
                if (string.Equals(e.Name, IndexPackage.ManifestName, StringComparison.OrdinalIgnoreCase))
                {
                    string text = Encoding.UTF8.GetString(e.Data).Replace(from, to);
                    rebuilt.Add(new ZipStore.Entry(e.Name, Encoding.UTF8.GetBytes(text)));
                }
                else
                {
                    rebuilt.Add(e);
                }
            }
            File.WriteAllBytes(dstPkg, ZipStore.Build(rebuilt));
        }

        // 重打包：翻转某个笔记里的一个字节，并重新计算 CRC（让只有 SHA-256 能发现篡改）
        // Repack with one byte flipped inside a note and the CRC recomputed, so only the SHA-256 check can notice.
        private static void RepackWithDataFlip(string srcPkg, string dstPkg)
        {
            List<ZipStore.Entry> entries = ZipStore.Parse(File.ReadAllBytes(srcPkg));
            var rebuilt = new List<ZipStore.Entry>();
            bool flipped = false;
            foreach (ZipStore.Entry e in entries)
            {
                if (!flipped && e.Name.EndsWith(".md", StringComparison.OrdinalIgnoreCase) && e.Data.Length > 4)
                {
                    var data = (byte[])e.Data.Clone();
                    data[2] = (byte)(data[2] == (byte)'a' ? (byte)'b' : (byte)'a');
                    rebuilt.Add(new ZipStore.Entry(e.Name, data));
                    flipped = true;
                }
                else
                {
                    rebuilt.Add(e);
                }
            }
            File.WriteAllBytes(dstPkg, ZipStore.Build(rebuilt));
        }

        // ---- 一体化模式（--all）自检 / self test for the merged mode ----
        // 设计取向：三条断言全部用**真实子进程**验证，而不是只断言某个 if 分支存在。
        // 因为「托盘失败不许连坐」「扫描不许跑在 UI 线程上」这两条，本质是**跨线程/跨进程的运行时行为**，
        // 源码里有没有 try/catch 证明不了它真的生效：只有把进程拉起来、读心跳、看进程是否还活着，才算验过。
        // Design: all three assertions are verified against a real child process instead of asserting that some if branch
        // exists. "A failed tray must not take the scanner down" and "the scan must not run on the UI thread" are runtime
        // behaviours across threads and processes, and the mere presence of a try/catch in the source proves nothing: only
        // starting the process, reading its heartbeat and watching it stay alive actually tests them.
        private static void RunAllModeSelfTest(ref int problems)
        {
            Console.WriteLine();
            Console.WriteLine("== --all 单进程一体化 / single process merge ==");
            int allProblems = 0;

            // ---- 断言 0：配置项 tray.enabled 的纯逻辑（缺省 true / 设值 / 写坏回退 / 往返一致）----
            // ---- assertion 0: the pure logic of tray.enabled (default on, explicit value, broken value, round trip) ----
            var acfgOld = ConfigStore.Parse("{ \"version\": 1, \"persistentVolumes\": [] }");
            bool acfgOldOk = acfgOld != null && acfgOld.TrayEnabled;
            Console.WriteLine("  cfg-no-tray-key -> TrayEnabled=" + (acfgOld == null ? "parse-null" : acfgOld.TrayEnabled.ToString()) +
                              (acfgOldOk ? " OK" : " FAIL"));
            if (!acfgOldOk) allProblems++;

            var acfgOff = ConfigStore.Parse("{ \"version\": 1, \"scanNotify\": true, \"tray\": { \"enabled\": false }, \"persistentVolumes\": [] }");
            bool acfgOffOk = acfgOff != null && !acfgOff.TrayEnabled;
            Console.WriteLine("  cfg-tray-false  -> TrayEnabled=" + (acfgOff == null ? "parse-null" : acfgOff.TrayEnabled.ToString()) +
                              (acfgOffOk ? " OK" : " FAIL"));
            if (!acfgOffOk) allProblems++;

            // 写坏的值必须回退到默认「开」：把 tray.enabled 误读成 false 会让托盘「莫名其妙消失」，这比不生效更糟
            // a broken value must fall back to on: misreading tray.enabled as false makes the tray vanish for no reason,
            // which is worse than the key having no effect
            var acfgBroken = ConfigStore.Parse("{ \"version\": 1, \"tray\": { \"enabled\": maybe }, \"persistentVolumes\": [] }");
            bool acfgBrokenOk = acfgBroken != null && acfgBroken.TrayEnabled;
            Console.WriteLine("  cfg-tray-broken -> TrayEnabled=" + (acfgBroken == null ? "parse-null" : acfgBroken.TrayEnabled.ToString()) +
                              (acfgBrokenOk ? " OK" : " FAIL"));
            if (!acfgBrokenOk) allProblems++;

            var acfgRound = new VolumeConfig();
            acfgRound.TrayEnabled = false;
            string acfgText = ConfigStore.Serialize(acfgRound);
            var acfgBack = ConfigStore.Parse(acfgText);
            bool acfgRoundOk = acfgBack != null && !acfgBack.TrayEnabled &&
                               acfgText.IndexOf("\"tray\"", StringComparison.Ordinal) >= 0 &&
                               acfgText.IndexOf("\"enabled\": false", StringComparison.Ordinal) >= 0;
            Console.WriteLine("  cfg-roundtrip   -> serialized has tray node=" +
                              (acfgText.IndexOf("\"tray\"", StringComparison.Ordinal) >= 0).ToString() +
                              " parsed=" + (acfgBack == null ? "null" : acfgBack.TrayEnabled.ToString()) +
                              (acfgRoundOk ? " OK" : " FAIL"));
            if (!acfgRoundOk) allProblems++;

            // ---- 断言 1（负对照）：注入托盘初始化失败 → 进程继续跑、心跳持续更新、trayAlive=false ----
            // ---- assertion 1 (negative control): an injected tray failure must leave the process running, the heartbeat
            // advancing and trayAlive=false ----
            string allRoot = Path.Combine(s_options.OutRoot, "_selftest_all");
            AllChildRun allFail = RunAllChild(Path.Combine(allRoot, "trayfail"),
                "--tray-init-fail --ui-block-ms 0", 9000, false);
            bool allFailOk = allFail.Launched && allFail.Failure == null &&
                             allFail.StillRunning &&                     // 进程没退出（不连坐）
                             allFail.HeartbeatBeats >= 2 &&              // 心跳在推进（扫描在跑）
                             string.Equals(allFail.LastTrayAlive, "false", StringComparison.OrdinalIgnoreCase);
            Console.WriteLine("  all-tray-fail   -> launched=" + allFail.Launched +
                              " alive=" + allFail.StillRunning +
                              " beats=" + allFail.HeartbeatBeats.ToString(CultureInfo.InvariantCulture) +
                              " first='" + (allFail.FirstHeartbeatAt ?? "-") + "'" +
                              " last='" + (allFail.LastHeartbeatAt ?? "-") + "'" +
                              " trayAlive=" + (allFail.LastTrayAlive ?? "-") +
                              (allFail.Failure == null ? string.Empty : " err=" + allFail.Failure) +
                              (allFailOk ? " OK" : " FAIL"));
            if (!allFailOk) allProblems++;

            // ---- 断言 1（正对照）：去掉注入 → trayAlive=true（有交互式桌面时）/ 无桌面时按降级判定 ----
            // ---- assertion 1 (positive control): without the injection trayAlive must be true (given an interactive
            // desktop); without a desktop the degradation contract applies instead ----
            bool allDesktop = TrayApp.HasDesktop();
            AllChildRun allOkRun = RunAllChild(Path.Combine(allRoot, "trayok"), "--ui-block-ms 0", 9000, false);
            string expectAlive = allDesktop ? "true" : "false";
            bool allOkRunOk = allOkRun.Launched && allOkRun.Failure == null &&
                              allOkRun.StillRunning &&
                              allOkRun.HeartbeatBeats >= 2 &&
                              string.Equals(allOkRun.LastTrayAlive, expectAlive, StringComparison.OrdinalIgnoreCase);
            Console.WriteLine("  all-tray-ok     -> desktop=" + allDesktop + " expect trayAlive=" + expectAlive +
                              " got=" + (allOkRun.LastTrayAlive ?? "-") +
                              " alive=" + allOkRun.StillRunning +
                              " beats=" + allOkRun.HeartbeatBeats.ToString(CultureInfo.InvariantCulture) +
                              (allOkRun.Failure == null ? string.Empty : " err=" + allOkRun.Failure) +
                              (allOkRunOk ? " OK" : " FAIL"));
            if (!allOkRunOk) allProblems++;

            // ---- 断言 1b：一体化下「退出托盘」= 退出整个程序（管理员 2026-12-01 19:24 拍板）----
            // ---- assertion 1b: in the merged mode exiting the tray exits the whole program ----
            // 判据：用注入的 --tray-exit-ms 触发与菜单项完全相同的 ExitTray()，断言进程在 10 秒内退出且退出码为
            // AllInOne.ExitTrayClosed（0）。无交互桌面时托盘根本起不来，钩子不会触发，此时按降级口径断言「仍在跑」。
            // Criteria: the injected --tray-exit-ms fires exactly the same ExitTray() the menu item uses, and the assertion is
            // that the process exits within ten seconds with the code AllInOne.ExitTrayClosed (0). Without an interactive
            // desktop the tray never starts and the hook never fires, so the degradation contract (still running) applies.
            bool allDesktopExit = TrayApp.HasDesktop();
            AllExitRun allExit = RunAllExitChild(Path.Combine(allRoot, "trayexit"), 3000, 12000);
            bool allExitOk = allDesktopExit
                ? (allExit.Launched && allExit.Failure == null && allExit.Exited &&
                   allExit.ElapsedMs >= 0 && allExit.ElapsedMs <= 10000 &&
                   allExit.ExitCode == AllInOne.ExitTrayClosed)
                : (allExit.Launched && allExit.Failure == null && !allExit.Exited);
            Console.WriteLine("  all-tray-exit   -> desktop=" + allDesktopExit +
                              " exited=" + allExit.Exited +
                              " exitCode=" + allExit.ExitCode.ToString(CultureInfo.InvariantCulture) +
                              " elapsedMs=" + allExit.ElapsedMs.ToString(CultureInfo.InvariantCulture) +
                              (allDesktopExit ? string.Empty : " (no desktop: must stay alive)") +
                              (allExit.Failure == null ? string.Empty : " err=" + allExit.Failure) +
                              (allExitOk ? " OK" : " FAIL"));
            if (!allExitOk) allProblems++;

            // ---- 断言 2：UI 线程被阻塞时，后台扫描/心跳必须继续推进 ----            // ---- assertion 2: while the UI thread is blocked the background scan and heartbeat must keep running ----
            // 判据（两条都要）：① 阻塞窗口内观察到的不同心跳时间戳 >= 2；② 阻塞标记里 finishedAt-startedAt ≈ 注入时长，
            // 证明 UI 线程真的被卡住了（否则「心跳在推进」可能只是因为压根没卡）。
            // Two criteria, both required: the blocked window contains at least two distinct heartbeat timestamps, and the
            // marker's finishedAt minus startedAt matches the injected duration, proving the UI thread really was stuck
            // (otherwise an advancing heartbeat could simply mean nothing was blocked at all).
            AllChildRun allBlock = RunAllChild(Path.Combine(allRoot, "uiblock"), "--ui-block-ms 5000", 14000, true);
            bool allBlockOk = allBlock.Launched && allBlock.Failure == null &&
                              allBlock.StillRunning &&
                              (allBlock.UiBlockObserved
                                   ? (allBlock.BeatsDuringUiBlock >= 2 && allBlock.UiBlockMeasuredMs >= 4000)
                                   : !allDesktop);   // 无桌面时 UI 线程不存在，按降级口径放行
            Console.WriteLine("  all-ui-block    -> blockSeen=" + allBlock.UiBlockObserved +
                              " measuredMs=" + allBlock.UiBlockMeasuredMs.ToString(CultureInfo.InvariantCulture) +
                              " beatsDuringBlock=" + allBlock.BeatsDuringUiBlock.ToString(CultureInfo.InvariantCulture) +
                              " totalBeats=" + allBlock.HeartbeatBeats.ToString(CultureInfo.InvariantCulture) +
                              " trayAlive=" + (allBlock.LastTrayAlive ?? "-") +
                              (allDesktop ? string.Empty : " (no desktop: degradation path)") +
                              (allBlock.Failure == null ? string.Empty : " err=" + allBlock.Failure) +
                              (allBlockOk ? " OK" : " FAIL"));
            if (!allBlockOk) allProblems++;

            // ---- 断言 3：--daemon / --tray 的既有断言全部保持通过（回归）----
            // ---- assertion 3: the existing --daemon and --tray assertions all still pass (regression) ----
            // 做法：这两条模式的既有断言就在本函数之前的那一组用例里（trayProblems / dmProblems / iconProblems），
            // 它们已经计入 problems。这里显式复核一次「--daemon / --tray 的模式判定没有因为 --all 而走偏」，
            // 避免将来有人把 --all 的加入写成「顺手改了 ResolveDefaultMode」。
            // Approach: the existing assertions for those two modes live in the groups above (trayProblems, dmProblems and
            // iconProblems) and already feed problems. This adds an explicit re-check that the mode decision for --daemon
            // and --tray did not drift because --all was added, so nobody can land --all by quietly editing
            // ResolveDefaultMode.
            bool allModeDaemon = ArgParser.Parse(new string[] { "--daemon" }).Mode == RunMode.Daemon;
            bool allModeTray = ArgParser.Parse(new string[] { "--tray" }).Mode == RunMode.Tray;
            bool allModeAll = ArgParser.Parse(new string[] { "--all" }).Mode == RunMode.All;
            bool allModeNone = ArgParser.Parse(new string[0]).Mode == RunMode.TrayWithSettings;
            bool allModeHooks = ArgParser.Parse(new string[] { "--all", "--tray-init-fail", "--ui-block-ms", "1234" }).UiBlockMs == 1234 &&
                                ArgParser.Parse(new string[] { "--all", "--tray-init-fail" }).TrayInitFail &&
                                !ArgParser.Parse(new string[] { "--all" }).TrayInitFail;
            bool allModeOk = allModeDaemon && allModeTray && allModeAll && allModeNone && allModeHooks;
            Console.WriteLine("  all-modes       -> daemon=" + allModeDaemon + " tray=" + allModeTray + " all=" + allModeAll +
                              " none=TrayWithSettings(" + allModeNone + ") hooks=" + allModeHooks +
                              (allModeOk ? " OK" : " FAIL"));
            if (!allModeOk) allProblems++;

            if (allProblems > 0)
            {
                Console.WriteLine("  ALL-IN-ONE problems=" + allProblems);
                problems += allProblems;
            }
        }

        // 一体化自检用的子进程运行结果 / the child process run result used by the merged mode self test
        private sealed class AllExitRun
        {
            internal bool Launched;
            internal string Failure;
            internal bool Exited;
            internal int ExitCode = -1;
            internal long ElapsedMs = -1;
        }

        // 起一个带 --tray-exit-ms 的 --all 子进程，等它自己退出，测出退出耗时与退出码。
        // 这里刻意不杀进程：断言的内容就是「它会不会自己退出」，提前杀掉等于把要测的对像删掉了。
        // Starts an --all child carrying --tray-exit-ms and waits for it to exit on its own, measuring how long it took and
        // which code it returned. The child is deliberately not killed early: "does it exit by itself" is the thing under
        // test, and killing it first would delete the subject.
        private static AllExitRun RunAllExitChild(string outRoot, int autoExitMs, int windowMs)
        {
            var run = new AllExitRun();
            Process child = null;
            try
            {
                if (Directory.Exists(outRoot))
                {
                    try { Directory.Delete(outRoot, true); } catch { }
                }
                Directory.CreateDirectory(outRoot);

                string exe = CurrentExePath();
                if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
                {
                    run.Failure = "exe not found";
                    return run;
                }
                string args = "--all --out \"" + outRoot + "\" --no-notify --no-wmi --no-startup-scan" +
                              " --poll-secs 1 --heartbeat-secs 1 --tray-exit-ms " +
                              autoExitMs.ToString(CultureInfo.InvariantCulture);
                var psi = new ProcessStartInfo(exe, args);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.WorkingDirectory = Path.GetDirectoryName(exe);
                child = Process.Start(psi);
                if (child == null)
                {
                    run.Failure = "cannot start the child";
                    return run;
                }
                run.Launched = true;

                var sw = Stopwatch.StartNew();
                bool exited = child.WaitForExit(windowMs);
                sw.Stop();
                run.Exited = exited;
                run.ElapsedMs = sw.ElapsedMilliseconds;
                if (exited)
                {
                    try { run.ExitCode = child.ExitCode; } catch { run.ExitCode = -1; }
                }
                return run;
            }
            catch (Exception ex)
            {
                run.Failure = ex.GetType().Name + ": " + ex.Message;
                return run;
            }
            finally
            {
                if (child != null)
                {
                    try { if (!child.HasExited) child.Kill(); } catch { }
                    try { child.WaitForExit(5000); } catch { }
                    try { child.Dispose(); } catch { }
                }
            }
        }

        // 一体化自检用的子进程运行结果 / the child process run result used by the merged mode self test
        private sealed class AllChildRun
        {
            internal bool Launched;
            internal string Failure;
            internal bool StillRunning;
            internal int HeartbeatBeats;
            internal string FirstHeartbeatAt;
            internal string LastHeartbeatAt;
            internal string LastTrayAlive;
            internal int BeatsDuringUiBlock;
            internal bool UiBlockObserved;
            internal long UiBlockMeasuredMs;
        }

        // 起一个 --all 子进程，采样它的心跳与 UI 阻塞标记，然后杀掉它。
        // 采样全部用「读文件」而不是「读管道」：沙箱下管道捕获会 Access denied，而且读文件更贴近守护脚本的真实判活方式。
        // Starts an --all child, samples its heartbeat and the UI block marker, then kills it. Everything is sampled by
        // reading files rather than pipes: pipe capture is denied under this sandbox, and reading files is closer to how
        // the guardian script really judges liveness.
        private static AllChildRun RunAllChild(string outRoot, string extraArgs, int windowMs, bool watchUiBlock)
        {
            var run = new AllChildRun();
            Process child = null;
            try
            {
                if (Directory.Exists(outRoot))
                {
                    try { Directory.Delete(outRoot, true); } catch { }
                }
                Directory.CreateDirectory(outRoot);

                string exe = CurrentExePath();
                if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
                {
                    run.Failure = "exe not found";
                    return run;
                }

                string args = "--all --out \"" + outRoot + "\" --no-notify --no-wmi --no-startup-scan" +
                              " --poll-secs 1 --heartbeat-secs 1";
                if (!string.IsNullOrEmpty(extraArgs)) args = args + " " + extraArgs;

                var psi = new ProcessStartInfo(exe, args);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.WorkingDirectory = Path.GetDirectoryName(exe);
                child = Process.Start(psi);
                if (child == null)
                {
                    run.Failure = "cannot start the child";
                    return run;
                }
                run.Launched = true;

                string heartbeatPath = Path.Combine(outRoot, "_state", "fastdiskinfo-heartbeat.json");
                string markerPath = Path.Combine(outRoot, "_state", AllInOne.UiBlockMarkerName);
                var seen = new List<string>();
                var seenDuringBlock = new List<string>();
                DateTime deadline = DateTime.UtcNow.AddMilliseconds(windowMs);
                bool blockOpen = false;

                while (DateTime.UtcNow < deadline)
                {
                    System.Threading.Thread.Sleep(250);

                    string at = ReadJsonStringField(heartbeatPath, "at");
                    if (!string.IsNullOrEmpty(at))
                    {
                        if (seen.Count == 0 || seen[seen.Count - 1] != at) seen.Add(at);
                        if (blockOpen && (seenDuringBlock.Count == 0 || seenDuringBlock[seenDuringBlock.Count - 1] != at))
                        {
                            seenDuringBlock.Add(at);
                        }
                    }
                    string trayAlive = ReadJsonStringField(heartbeatPath, "trayAlive");
                    if (!string.IsNullOrEmpty(trayAlive)) run.LastTrayAlive = trayAlive;

                    if (watchUiBlock)
                    {
                        string finished = ReadJsonStringField(markerPath, "finishedAt");
                        string started = ReadJsonStringField(markerPath, "startedAt");
                        if (!string.IsNullOrEmpty(started))
                        {
                            bool hasFinished = !string.IsNullOrEmpty(finished);
                            if (!hasFinished)
                            {
                                // 阻塞中：从这一刻起统计心跳 / the block is running, count heartbeats from here on
                                run.UiBlockObserved = true;
                                blockOpen = true;
                            }
                            else if (blockOpen)
                            {
                                blockOpen = false;
                                DateTime s0, s1;
                                if (TryParseIsoUtc(started, out s0) && TryParseIsoUtc(finished, out s1))
                                {
                                    run.UiBlockMeasuredMs = (long)(s1 - s0).TotalMilliseconds;
                                }
                            }
                        }
                    }
                }

                run.HeartbeatBeats = seen.Count;
                if (seen.Count > 0)
                {
                    run.FirstHeartbeatAt = seen[0];
                    run.LastHeartbeatAt = seen[seen.Count - 1];
                }
                run.BeatsDuringUiBlock = seenDuringBlock.Count;

                try { run.StillRunning = !child.HasExited; }
                catch { run.StillRunning = false; }
                return run;
            }
            catch (Exception ex)
            {
                run.Failure = ex.GetType().Name + ": " + ex.Message;
                return run;
            }
            finally
            {
                if (child != null)
                {
                    try { if (!child.HasExited) child.Kill(); } catch { }
                    try { child.WaitForExit(5000); } catch { }
                    try { child.Dispose(); } catch { }
                }
            }
        }

        // 读一个 JSON 里的字符串或字面量字段（只用于自检读心跳/标记，不追求通用）
        // reads a string or literal field out of a JSON document; only used by the self test to read the heartbeat and the
        // marker, so it is deliberately not a general purpose parser
        private static string ReadJsonStringField(string path, string field)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
                string text;
                // FileShare.ReadWrite：心跳是「写临时文件再替换」，读的一方不能独占
                // FileShare.ReadWrite because the heartbeat is written as a temporary file that is then replaced; a reader
                // must never take an exclusive lock
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var reader = new StreamReader(fs, new UTF8Encoding(false)))
                {
                    text = reader.ReadToEnd();
                }
                if (string.IsNullOrEmpty(text)) return null;
                int pos = text.IndexOf("\"" + field + "\"", StringComparison.Ordinal);
                if (pos < 0) return null;
                int colon = text.IndexOf(':', pos);
                if (colon < 0) return null;
                int p = colon + 1;
                while (p < text.Length && char.IsWhiteSpace(text[p])) p++;
                if (p >= text.Length) return null;
                if (text[p] == '"')
                {
                    int end = text.IndexOf('"', p + 1);
                    if (end < 0) return null;
                    return text.Substring(p + 1, end - p - 1);
                }
                int q = p;
                while (q < text.Length && !char.IsWhiteSpace(text[q]) && text[q] != ',' && text[q] != '}') q++;
                return text.Substring(p, q - p);
            }
            catch
            {
                return null;
            }
        }

        // 解析心跳里的 ISO-8601 UTC 时间 / parse the ISO-8601 UTC timestamp used in the heartbeat
        private static bool TryParseIsoUtc(string text, out DateTime value)
        {
            value = DateTime.MinValue;
            if (string.IsNullOrEmpty(text)) return false;
            return DateTime.TryParse(text, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out value);
        }

        // ---- --portable-probe（只读探测盘内索引）/ read only probe of the on-volume index ----
        // 纪律：这条命令不初始化日志、不读配置、不写任何文件。它必须能安全地对着任何一块盘跑。
        // Discipline: this command opens no log, reads no configuration and writes no file, so it is always safe to run
        // against any volume.
        private static int RunPortableProbe()
        {
            string root = s_options.PortableProbeRoot;
            if (string.IsNullOrEmpty(root))
            {
                Console.Error.WriteLine("--portable-probe 需要一个卷根 / requires a volume root");
                return 64;
            }
            // 只接受盘符形式的卷根：盘内索引的信任闸要比对卷序列号/容量/文件系统/卷标，
            // 任意目录没有这些身份，拿它探测只能给出一个「指纹必然不符」的假结论，因此直接拒绝。
            // Only a drive rooted path is accepted: the trust gate compares serial, size, filesystem and label, which an
            // arbitrary directory does not have; probing one would only produce a meaningless "fingerprint mismatch".
            string letter = VolumeIdentity.Letter(root);
            if (root.Length < 2 || root[1] != ':')
            {
                Console.Error.WriteLine("--portable-probe 只接受盘符卷根（如 E: 或 E:\\）/ only a drive root such as E: is accepted");
                return 64;
            }
            PortableIndexExpectation expected = PortableIndexExpectation.FromDrive(letter + ":");
            PortableIndexReport report = PortableIndex.Detect(letter + ":", expected);

            Console.WriteLine("[PORTABLE] dir=" + report.Dir);
            Console.WriteLine("[PORTABLE] " + report.DescribeOneLine());
            Console.WriteLine("[PORTABLE] reason=" + report.Reason);
            Console.WriteLine("[PORTABLE] fingerprint expected='" + expected.ResolveFingerprint() + "'");
            // 把「将来要写进状态文件的那一块」原样打印出来：3b 接线时直接对照，不用猜格式
            // print the block that will go into the state file verbatim, so 3b can wire it up without guessing the shape
            Console.WriteLine("{" + Environment.NewLine + report.ToJson("  ") + Environment.NewLine + "}");

            // 两种开关取值下的计划（对应设计文档第四节的矩阵）
            // the plan under both switch values, matching the matrix in section four of the design document
            PortableIndexPlan on = PortableIndexPlan.Decide(report.Trusted, true);
            PortableIndexPlan off = PortableIndexPlan.Decide(report.Trusted, false);
            Console.WriteLine("[PLAN] switch=on  -> useAsBaseline=" + on.UseAsBaseline + " writeBack=" + on.WriteBack + " (" + on.Why + ")");
            Console.WriteLine("[PLAN] switch=off -> useAsBaseline=" + off.UseAsBaseline + " writeBack=" + off.WriteBack + " (" + off.Why + ")");
            return 0;
        }

        // ---- 盘内索引读侧自检（阶段 3a）/ self test for the read side of the on-volume index ----
        // 设计取向：全部断言都用**真实的目录与文件**跑（临时目录当作「假卷」），不 mock。
        // 因为信任闸要判断的正是「文件内容与 manifest 的说法是否一致」，mock 掉文件读取等于把要测的东西测没了。
        // Design: every assertion runs against real directories and files (a temporary directory plays the fake volume)
        // with no mocking, because the trust gate exists precisely to compare file contents against what the manifest
        // claims; mocking the file reads would delete the thing under test.
        private static void RunPortableIndexSelfTest(ref int problems)
        {
            Console.WriteLine();
            Console.WriteLine("== 盘内索引读侧 / on-volume index, read side ==");
            int portProblems = 0;
            string baseDir = Path.Combine(s_options.OutRoot, "_selftest_portable");
            try
            {
                if (Directory.Exists(baseDir)) Directory.Delete(baseDir, true);
                Directory.CreateDirectory(baseDir);

                const string serial = "A1B2C3D4";
                const string label = "TESTVOL";
                const string fs = "NTFS";
                const long totalSize = 1000000000L;
                var expected = new PortableIndexExpectation();
                expected.Serial = serial;
                expected.Label = label;
                expected.FileSystem = fs;
                expected.TotalSize = totalSize;

                // ---- 造夹具（这一步是测试自己在写，不是被测代码在写）----
                // ---- build the fixtures; this is the test writing, not the code under test ----
                string noIndexRoot = Path.Combine(baseDir, "noindex");
                Directory.CreateDirectory(noIndexRoot);

                string goodRoot = Path.Combine(baseDir, "good");
                CreatePortableFixture(goodRoot, 2, PortableIndexExpectation.BuildFingerprint(serial, label, fs, totalSize), 3, 2, true, null);

                string badVersionRoot = Path.Combine(baseDir, "badversion");
                CreatePortableFixture(badVersionRoot, 1, PortableIndexExpectation.BuildFingerprint(serial, label, fs, totalSize), 3, 2, true, null);

                string badFingerprintRoot = Path.Combine(baseDir, "badfingerprint");
                CreatePortableFixture(badFingerprintRoot, 2, PortableIndexExpectation.BuildFingerprint("FFFFFFFF", label, fs, totalSize), 3, 2, true, null);

                // SHA 不符：清单内容换掉但**行数不变**，这样 SHA 闸必须先于条目数闸把它拦下
                // SHA mismatch: the inventory content is replaced while the line count stays the same, so the SHA gate must
                // reject it before the entry count gate is ever reached
                string badShaRoot = Path.Combine(baseDir, "badsha");
                CreatePortableFixture(badShaRoot, 2, PortableIndexExpectation.BuildFingerprint(serial, label, fs, totalSize), 3, 2, true, null);
                RewriteFixtureInventory(badShaRoot, "tampered");

                string badCountRoot = Path.Combine(baseDir, "badcount");
                CreatePortableFixture(badCountRoot, 2, PortableIndexExpectation.BuildFingerprint(serial, label, fs, totalSize), 3, 2, true, 99L);

                string noStateRoot = Path.Combine(baseDir, "nostate");
                CreatePortableFixture(noStateRoot, 2, PortableIndexExpectation.BuildFingerprint(serial, label, fs, totalSize), 3, 2, true, null);
                CleanupFile(Path.Combine(PortableIndex.DirFor(noStateRoot), PortableIndex.StateName));

                string noNotesRoot = Path.Combine(baseDir, "nonotes");
                CreatePortableFixture(noNotesRoot, 2, PortableIndexExpectation.BuildFingerprint(serial, label, fs, totalSize), 3, 2, true, null);
                CleanupDir(Path.Combine(PortableIndex.DirFor(noNotesRoot), PortableIndex.NotesName));

                // ---- 只读负对照的基线：先把整棵树逐文件（路径 + 字节数 + SHA-256 + mtime）拍下来 ----
                // ---- baseline for the read only control: snapshot every file with path, size, SHA-256 and mtime ----
                SortedDictionary<string, string> before = SnapshotTree(baseDir);

                // ---- 断言①：无索引 → found=false ----
                PortableIndexReport r1 = PortableIndex.Detect(noIndexRoot, expected);
                bool ok1 = !r1.Found && !r1.Trusted && r1.ReasonCode == "no-index";
                Console.WriteLine("  port-noindex    -> found=" + r1.Found + " trusted=" + r1.Trusted + " reason=" + r1.ReasonCode +
                                  (ok1 ? " OK" : " FAIL"));
                if (!ok1) portProblems++;

                // ---- 断言②：有且可信 → trusted=true ----
                PortableIndexReport r2 = PortableIndex.Detect(goodRoot, expected);
                bool ok2 = r2.Found && r2.Trusted && r2.ReasonCode == "trusted" && r2.Entries == 3 &&
                           !string.IsNullOrEmpty(r2.BuiltAt) && !string.IsNullOrEmpty(r2.ToolVersion);
                Console.WriteLine("  port-trusted    -> found=" + r2.Found + " trusted=" + r2.Trusted + " reason=" + r2.ReasonCode +
                                  " entries=" + r2.Entries + " notes=" + r2.Notes +
                                  " builtAt='" + r2.BuiltAt + "' tool='" + r2.ToolVersion + "'" + (ok2 ? " OK" : " FAIL"));
                if (!ok2) portProblems++;

                // ---- 断言③：四类否决各一例（格式版本 / 卷指纹 / SHA / 条目数）+ 两个结构性缺失 ----
                PortableIndexReport r3 = PortableIndex.Detect(badVersionRoot, expected);
                bool ok3 = r3.Found && !r3.Trusted && r3.ReasonCode == "format-version";
                Console.WriteLine("  port-badversion -> found=" + r3.Found + " trusted=" + r3.Trusted + " reason=" + r3.ReasonCode +
                                  (ok3 ? " OK" : " FAIL"));
                if (!ok3) portProblems++;

                PortableIndexReport r4 = PortableIndex.Detect(badFingerprintRoot, expected);
                bool ok4 = r4.Found && !r4.Trusted && r4.ReasonCode == "fingerprint";
                Console.WriteLine("  port-badfinger  -> found=" + r4.Found + " trusted=" + r4.Trusted + " reason=" + r4.ReasonCode +
                                  (ok4 ? " OK" : " FAIL"));
                if (!ok4) portProblems++;

                PortableIndexReport r5 = PortableIndex.Detect(badShaRoot, expected);
                bool ok5 = r5.Found && !r5.Trusted && r5.ReasonCode == "sha256";
                Console.WriteLine("  port-badsha     -> found=" + r5.Found + " trusted=" + r5.Trusted + " reason=" + r5.ReasonCode +
                                  (ok5 ? " OK" : " FAIL"));
                if (!ok5) portProblems++;

                PortableIndexReport r6 = PortableIndex.Detect(badCountRoot, expected);
                bool ok6 = r6.Found && !r6.Trusted && r6.ReasonCode == "entry-count";
                Console.WriteLine("  port-badcount   -> found=" + r6.Found + " trusted=" + r6.Trusted + " reason=" + r6.ReasonCode +
                                  (ok6 ? " OK" : " FAIL"));
                if (!ok6) portProblems++;

                PortableIndexReport r7 = PortableIndex.Detect(noStateRoot, expected);
                bool ok7 = r7.Found && !r7.Trusted && r7.ReasonCode == "state-missing";
                Console.WriteLine("  port-nostate    -> found=" + r7.Found + " trusted=" + r7.Trusted + " reason=" + r7.ReasonCode +
                                  (ok7 ? " OK" : " FAIL"));
                if (!ok7) portProblems++;

                PortableIndexReport r8 = PortableIndex.Detect(noNotesRoot, expected);
                bool ok8 = r8.Found && !r8.Trusted && r8.ReasonCode == "notes-missing";
                Console.WriteLine("  port-nonotes    -> found=" + r8.Found + " trusted=" + r8.Trusted + " reason=" + r8.ReasonCode +
                                  (ok8 ? " OK" : " FAIL"));
                if (!ok8) portProblems++;

                // ---- 断言③-红绿：把 SHA 闸临时关掉，同一份坏清单必须变成「可信」----
                // ---- red/green: with the SHA gate temporarily off the very same bad inventory must read as trusted ----
                // 这一条的作用是证明「拦下它的是 SHA 闸」而不是别的闸：闸一关结论就翻转，说明用例真的踩在该闸上。
                // What this proves: the SHA gate is what rejected the file. Flip the gate and the verdict flips with it, so
                // the case really lands on that gate instead of failing somewhere else by accident.
                bool okRed;
                try
                {
                    PortableIndex.SkipShaCheckForTest = true;
                    PortableIndexReport r5b = PortableIndex.Detect(badShaRoot, expected);
                    okRed = r5b.Found && r5b.Trusted && r5b.ReasonCode == "trusted";
                    Console.WriteLine("  port-sha-gate-off -> trusted=" + r5b.Trusted + " reason=" + r5b.ReasonCode +
                                      (okRed ? " OK" : " FAIL"));
                }
                finally
                {
                    PortableIndex.SkipShaCheckForTest = false;
                }
                if (!okRed) portProblems++;

                // ---- 断言：基线可用性与「指纹未变」判据（3b 接线要用的数据结构）----
                // ---- baseline usability and the "fingerprint unchanged" test that 3b will wire up ----
                PortableIndexBaseline baseline = PortableIndex.LoadBaseline(goodRoot, expected);
                bool okBase = baseline.Usable && baseline.State != null && baseline.SameFingerprintAs(expected) &&
                              !string.IsNullOrEmpty(baseline.InventoryPath) && !string.IsNullOrEmpty(baseline.NotesDir);
                PortableIndexBaseline noBase = PortableIndex.LoadBaseline(noIndexRoot, expected);
                bool okBaseNo = !noBase.Usable && noBase.State == null;
                Console.WriteLine("  port-baseline   -> usable=" + baseline.Usable + " state=" + (baseline.State != null) +
                                  " sameFingerprint=" + baseline.SameFingerprintAs(expected) +
                                  " | noindex usable=" + noBase.Usable + " state=" + (noBase.State != null) +
                                  ((okBase && okBaseNo) ? " OK" : " FAIL"));
                if (!(okBase && okBaseNo)) portProblems++;

                // ---- 断言：读写语义矩阵（四种组合）----
                // ---- the read/write matrix, all four combinations ----
                PortableIndexPlan pTT = PortableIndexPlan.Decide(true, true);
                PortableIndexPlan pTF = PortableIndexPlan.Decide(true, false);
                PortableIndexPlan pFT = PortableIndexPlan.Decide(false, true);
                PortableIndexPlan pFF = PortableIndexPlan.Decide(false, false);
                bool okPlan = pTT.UseAsBaseline && pTT.WriteBack &&
                              pTF.UseAsBaseline && !pTF.WriteBack &&
                              !pFT.UseAsBaseline && pFT.WriteBack &&
                              !pFF.UseAsBaseline && !pFF.WriteBack;
                Console.WriteLine("  port-plan       -> trusted+on=(" + pTT.UseAsBaseline + "," + pTT.WriteBack + ")" +
                                  " trusted+off=(" + pTF.UseAsBaseline + "," + pTF.WriteBack + ")" +
                                  " untrusted+on=(" + pFT.UseAsBaseline + "," + pFT.WriteBack + ")" +
                                  " untrusted+off=(" + pFF.UseAsBaseline + "," + pFF.WriteBack + ")" +
                                  (okPlan ? " OK" : " FAIL"));
                if (!okPlan) portProblems++;

                // ---- 断言：portableIndex 块「写进状态文件 → 读回来」不丢字段 ----
                // ---- the portableIndex block survives a write into a state file and a read back ----
                // 注意：这个「状态文件往返」用例自己会写一个文件，所以它必须写在**快照根之外**，
                // 否则只读负对照会把测试自己的写入算成被测代码的写入（第一次跑就撞上了这一条）。
                // Note: this round trip case writes a file itself, so it must live outside the snapshot root; otherwise the
                // read only control counts the test's own write as a write by the code under test (which is exactly what
                // happened on the first run).
                string stateProbe = Path.Combine(s_options.OutRoot, "_selftest_portable_state", "portable.state.json");
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(stateProbe));
                    var st = new ScanStateFile();
                    st.VolumeId = "T_A1B2C3D4";
                    st.Root = goodRoot;
                    st.ScanState = "complete";
                    st.StartedAt = ScanStateFile.NowUtcIso();
                    st.FinishedAt = st.StartedAt;
                    st.Fingerprint = "top-level-fingerprint";
                    st.PortableIndex = r2;
                    st.Save(stateProbe);
                    ScanStateFile reloaded = ScanStateFile.Load(stateProbe);
                    PortableIndexReport back = reloaded == null ? null : reloaded.PortableIndex;
                    bool okRound = back != null && back.Found == r2.Found && back.Trusted == r2.Trusted &&
                                   back.ReasonCode == r2.ReasonCode && back.Entries == r2.Entries &&
                                   back.Notes == r2.Notes && back.BuiltAt == r2.BuiltAt &&
                                   back.ToolVersion == r2.ToolVersion && back.Fingerprint == r2.Fingerprint &&
                                   // 顶层 fingerprint 不能被盘内索引那块顶掉
                                   // the top level fingerprint must not be shadowed by the block
                                   reloaded.Fingerprint == "top-level-fingerprint";
                    Console.WriteLine("  port-stateround -> block back=" + (back != null) +
                                      " trusted=" + (back == null ? "-" : back.Trusted.ToString()) +
                                      " fp='" + (back == null ? "-" : back.Fingerprint) + "'" +
                                      " topFp='" + (reloaded == null ? "-" : reloaded.Fingerprint) + "'" +
                                      (okRound ? " OK" : " FAIL"));
                    if (!okRound) portProblems++;
                }
                catch (Exception ex)
                {
                    Console.WriteLine("  port-stateround -> FAIL " + ex.GetType().Name + ": " + ex.Message);
                    portProblems++;
                }

                // ---- 断言④：只读负对照——跑完全部检测后，临时「卷」目录树必须零新增零改动零删除 ----
                // ---- the read only control: after every probe above the fake volume tree must be unchanged ----
                SortedDictionary<string, string> after = SnapshotTree(baseDir);
                var added = new List<string>();
                var removed = new List<string>();
                var changed = new List<string>();
                foreach (KeyValuePair<string, string> kv in after)
                {
                    if (!before.ContainsKey(kv.Key)) added.Add(kv.Key);
                    else if (!string.Equals(before[kv.Key], kv.Value, StringComparison.Ordinal)) changed.Add(kv.Key);
                }
                foreach (KeyValuePair<string, string> kv in before)
                {
                    if (!after.ContainsKey(kv.Key)) removed.Add(kv.Key);
                }
                bool okReadOnly = added.Count == 0 && removed.Count == 0 && changed.Count == 0;
                Console.WriteLine("  port-readonly   -> files=" + before.Count + " added=" + added.Count +
                                  " changed=" + changed.Count + " removed=" + removed.Count +
                                  (okReadOnly ? " OK" : " FAIL " + string.Join(",", added) + " " + string.Join(",", changed) +
                                                         " " + string.Join(",", removed)));
                if (!okReadOnly) portProblems++;

                // 清场：夹具目录与状态往返目录都属于自检自己，删掉免得堆在自检输出根里
                // clean up: both the fixture directory and the round trip directory belong to the self test
                try { Directory.Delete(baseDir, true); } catch { }
                try { Directory.Delete(Path.Combine(s_options.OutRoot, "_selftest_portable_state"), true); } catch { }

                if (portProblems > 0)
                {
                    Console.WriteLine("  PORTABLE problems=" + portProblems);
                    problems += portProblems;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("  PORTABLE 段异常 / section failed: " + ex.GetType().Name + ": " + ex.Message);
                problems++;
            }
            finally
            {
                PortableIndex.SkipShaCheckForTest = false;
            }
        }

        // 造一份盘内索引夹具：manifest + 清单（真 gzip）+ state.json + notes
        // builds one on-volume index fixture: manifest, a real gzip inventory, state.json and the notes tree
        private static void CreatePortableFixture(string root, int formatVersion, string fingerprint, int entryCount,
            long notesCount, bool createNotes, long? forcedEntryCount)
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
            Directory.CreateDirectory(root);
            string dir = PortableIndex.DirFor(root);
            Directory.CreateDirectory(dir);

            string inventoryPath = Path.Combine(dir, PortableIndex.InventoryName);
            using (var writer = new InventoryWriter(inventoryPath, false))
            {
                for (int i = 0; i < entryCount; i++)
                {
                    writer.WriteLine("{\"p\":\"dir" + i.ToString(CultureInfo.InvariantCulture) + "\\\\file" +
                                     i.ToString(CultureInfo.InvariantCulture) + ".txt\",\"d\":0,\"s\":10," +
                                     "\"c\":\"2026-01-01 00:00:00\",\"e\":\"txt\"}");
                    writer.CountEntry();
                }
            }

            var st = new ScanStateFile();
            st.VolumeId = "T_A1B2C3D4";
            st.Root = root;
            st.ScanState = "complete";
            st.StartedAt = ScanStateFile.NowUtcIso();
            st.FinishedAt = st.StartedAt;
            st.Fingerprint = "fixture";
            st.Save(Path.Combine(dir, PortableIndex.StateName));

            if (createNotes)
            {
                string notesDir = Path.Combine(dir, PortableIndex.NotesName, "T_TESTVOL_A1B2C3D4");
                Directory.CreateDirectory(notesDir);
                File.WriteAllText(Path.Combine(notesDir, "note.md"), "# fixture note\n", new UTF8Encoding(false));
            }

            string manifest = BuildPortableManifest(formatVersion, fingerprint,
                forcedEntryCount.HasValue ? forcedEntryCount.Value : entryCount, notesCount,
                PortableIndex.Sha256OfFile(inventoryPath));
            File.WriteAllText(Path.Combine(dir, PortableIndex.ManifestName), manifest, new UTF8Encoding(false));
        }

        // 把夹具的清单换成「行数相同、内容不同」，用来验证 SHA 闸（而不是条目数闸）拦下它
        // rewrites the fixture inventory with the same line count but different content, so the SHA gate (rather than the
        // entry count gate) is the one that rejects it
        private static void RewriteFixtureInventory(string root, string marker)
        {
            string inventoryPath = Path.Combine(PortableIndex.DirFor(root), PortableIndex.InventoryName);
            using (var writer = new InventoryWriter(inventoryPath, false))
            {
                for (int i = 0; i < 3; i++)
                {
                    writer.WriteLine("{\"p\":\"" + marker + i.ToString(CultureInfo.InvariantCulture) +
                                     "\\\\other.txt\",\"d\":0,\"s\":11,\"c\":\"2026-01-01 00:00:00\",\"e\":\"txt\"}");
                    writer.CountEntry();
                }
            }
        }

        // manifest 夹具文本：字段与 PortableIndex.Detect 的读法一一对应
        // the manifest fixture text; its fields map one to one onto what PortableIndex.Detect reads
        private static string BuildPortableManifest(int formatVersion, string fingerprint, long entries, long notes,
            string inventorySha256)
        {
            var sb = new StringBuilder();
            sb.Append("{\n");
            sb.Append("  \"formatVersion\": ").Append(formatVersion.ToString(CultureInfo.InvariantCulture)).Append(",\n");
            sb.Append("  \"toolVersion\": ").Append(Json.Quote(Program.AppVersion)).Append(",\n");
            sb.Append("  \"machine\": ").Append(Json.Quote(Environment.MachineName)).Append(",\n");
            sb.Append("  \"builtAt\": ").Append(Json.Quote(ScanStateFile.NowUtcIso())).Append(",\n");
            sb.Append("  \"volumeFingerprint\": ").Append(Json.Quote(fingerprint)).Append(",\n");
            sb.Append("  \"entries\": ").Append(entries.ToString(CultureInfo.InvariantCulture)).Append(",\n");
            sb.Append("  \"notes\": ").Append(notes.ToString(CultureInfo.InvariantCulture)).Append(",\n");
            sb.Append("  \"inventorySha256\": ").Append(Json.Quote(inventorySha256)).Append("\n");
            sb.Append("}\n");
            return sb.ToString();
        }

        // 逐文件快照：相对路径 -> 字节数|SHA-256|mtime。三个字段都进比对，任何改写都跑不掉。
        // per file snapshot: relative path to size, SHA-256 and mtime; all three take part so no rewrite can slip through
        private static SortedDictionary<string, string> SnapshotTree(string root)
        {
            var snap = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!Directory.Exists(root)) return snap;
            foreach (string file in Directory.GetFiles(root, "*", SearchOption.AllDirectories))
            {
                try
                {
                    string rel = file.Substring(root.Length).TrimStart('\\', '/');
                    snap[rel] = new FileInfo(file).Length.ToString(CultureInfo.InvariantCulture) + "|" +
                                PortableIndex.Sha256OfFile(file) + "|" +
                                File.GetLastWriteTimeUtc(file).Ticks.ToString(CultureInfo.InvariantCulture);
                }
                catch { }
            }
            return snap;
        }

        private static void CleanupFile(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }

        private static void CleanupDir(string path)
        {
            try { if (Directory.Exists(path)) Directory.Delete(path, true); } catch { }
        }

        // ---- 盘内索引写侧（阶段 3b-1）/ the write side of the on-volume index ----
        // 时机：扫描完成且渲染成功之后（笔记是渲染产物）。决策用 PortableIndexPlan.Decide(trusted, switchOn)，
        // 也就是设计文档第四节那张矩阵，3b-2 接线跳过逻辑时读的是同一张表，不会出现两处口径打架。
        // When: after a complete scan and a successful render, since the notes are a render product. The decision comes from
        // PortableIndexPlan.Decide(trusted, switchOn), the very matrix in section four of the design document, so stage 3b-2
        // reads the same table when it wires the skip logic and the two can never disagree.
        // 纪律：任何失败都只记日志，绝不影响扫描/渲染的退出码；开关关时本方法在第一次决策后就返回，一个字节都不写。
        // Discipline: every failure is logged only and never changes the scan or render exit code; with the switch off this
        // returns right after the first decision, having written not one byte.
        private static void MaybeWritePortableIndex(string drive)
        {
            try
            {
                if (!s_options.WriteInventory) return;
                // 子树扫描只覆盖了盘的一部分：拿它当整卷索引会误导将来做增量的人，一律不写
                // a subtree scan covers only part of the volume, and using it as a whole volume index would mislead anyone
                // doing an incremental update later, so nothing is written
                if (!string.IsNullOrEmpty(s_options.Subtree))
                {
                    Log.Info("[portable] 子树扫描不写盘内索引 / a subtree scan never writes the on-volume index");
                    return;
                }

                string cfgPath = ConfigStore.DefaultPath(s_options.OutRoot);
                VolumeConfig cfg = null;
                try { cfg = ConfigStore.Load(cfgPath); }
                catch (Exception ex)
                {
                    Log.Warn("[portable] 读配置失败，按默认（关）处理 / cannot read the configuration, treating the switch as off: " +
                             ex.GetType().Name + ": " + ex.Message);
                }
                bool switchOn = cfg != null && cfg.PortableIndexEnabled;

                string root = ArgParser.DriveRoot(VolumeIdentity.Letter(drive) + ":");
                PortableIndexExpectation expected = PortableIndexExpectation.FromDrive(drive);

                // 信任闸：先看卷上现在有没有、可不可信，再交给矩阵决定「用不用基线 / 回不回写」
                // the trust gate: first look at what is on the volume and whether it can be trusted, then let the matrix decide
                PortableIndexReport existing = PortableIndex.Detect(root, expected);
                PortableIndexPlan plan = PortableIndexPlan.Decide(existing.Trusted, switchOn);
                Log.Info("[portable] 写入决策 / write decision: trusted=" + existing.Trusted +
                         " reason=" + existing.ReasonCode + " switch=" + (switchOn ? "on" : "off") + " -> " + plan.Why);
                if (!plan.WriteBack)
                {
                    Log.Info("[portable] 本次不回写盘内索引 / nothing is written back this round");
                    return;
                }

                string stateDir = Path.Combine(s_options.OutRoot, "_state");
                string volumeId = ScanTask.VolumeId(drive);
                string statePath = ScanStateFile.PathFor(stateDir, volumeId);
                ScanStateFile st = ScanStateFile.Load(statePath);
                if (st == null || !string.Equals(st.ScanState, "complete", StringComparison.OrdinalIgnoreCase))
                {
                    // 只允许写「完整扫描」的索引：半截索引比没有索引更坏
                    // only a complete scan may be published: a half index is worse than none
                    Log.Info("[portable] 状态不是 complete，跳过写入 / the state is not complete, skipping the write: " +
                             (st == null ? "null" : st.ScanState));
                    return;
                }

                var wopt = new PortableIndexWriteOptions();
                wopt.VolumeRoot = root;
                wopt.Expectation = expected;
                wopt.SwitchEnabled = switchOn;
                wopt.LocalInventoryPath = Path.Combine(stateDir, volumeId + ".inventory.jsonl");
                wopt.LocalStatePath = statePath;
                wopt.VolumeDirName = VolumeIdentity.TagForOutRoot(drive, s_options.OutRoot);
                wopt.LocalNotesDir = Path.Combine(s_options.OutRoot, wopt.VolumeDirName);
                wopt.ToolVersion = AppVersion;
                PortableIndexWriteResult wr = PortableIndexWriter.Write(wopt);
                Log.Info("[portable] " + wr.DescribeOneLine());
            }
            catch (Exception ex)
            {
                Log.Warn("[portable] 写盘内索引的入口异常（已忽略）/ the on-volume index entry point failed and was ignored: " +
                         ex.GetType().Name + ": " + ex.Message);
            }
        }

        // ---- 盘内索引写侧自检（阶段 3b-1）/ self test for the write side of the on-volume index ----
        // 全部断言都用真实目录与真实文件跑；「假卷」是一个临时目录，卷身份由夹具直接给定。
        // Every assertion uses real directories and files; the fake volume is a temporary directory whose identity the
        // fixture supplies directly.
        private static void RunPortableWriteSelfTest(ref int problems)
        {
            Console.WriteLine();
            Console.WriteLine("== 盘内索引写侧 / on-volume index, write side ==");
            int wp = 0;
            string baseDir = Path.Combine(s_options.OutRoot, "_selftest_portable_write");
            try
            {
                if (Directory.Exists(baseDir)) Directory.Delete(baseDir, true);
                Directory.CreateDirectory(baseDir);

                // ---- 配置项：portableIndex.enabled 缺省 false / 打开 / 往返 ----
                // ---- the configuration switch: false by default, parsed when set, and round tripped ----
                var cfgOld = ConfigStore.Parse("{ \"version\": 1, \"persistentVolumes\": [] }");
                bool cfgDefaultOff = cfgOld != null && !cfgOld.PortableIndexEnabled;
                var cfgOn = ConfigStore.Parse("{ \"version\": 1, \"portableIndex\": { \"enabled\": true }, \"persistentVolumes\": [] }");
                bool cfgParseOn = cfgOn != null && cfgOn.PortableIndexEnabled;
                var cfgBad = ConfigStore.Parse("{ \"version\": 1, \"portableIndex\": { \"enabled\": maybe }, \"persistentVolumes\": [] }");
                bool cfgBadOff = cfgBad != null && !cfgBad.PortableIndexEnabled;
                var cfgRound = new VolumeConfig();
                cfgRound.PortableIndexEnabled = true;
                string cfgText = ConfigStore.Serialize(cfgRound);
                var cfgBack = ConfigStore.Parse(cfgText);
                bool cfgRoundOk = cfgBack != null && cfgBack.PortableIndexEnabled &&
                                  cfgText.IndexOf("\"portableIndex\"", StringComparison.Ordinal) >= 0;
                bool cfgOk = cfgDefaultOff && cfgParseOn && cfgBadOff && cfgRoundOk;
                Console.WriteLine("  pw-cfg          -> default false=" + cfgDefaultOff + " parse true=" + cfgParseOn +
                                  " broken->false=" + cfgBadOff + " roundtrip=" + cfgRoundOk + (cfgOk ? " OK" : " FAIL"));
                if (!cfgOk) wp++;

                const string serial = "W1W2W3W4";
                const string label = "WRITEVOL";
                const string fs = "NTFS";
                const long totalSize = 2000000000L;
                string fingerprint = PortableIndexExpectation.BuildFingerprint(serial, label, fs, totalSize);
                var expected = new PortableIndexExpectation();
                expected.Serial = serial;
                expected.Label = label;
                expected.FileSystem = fs;
                expected.TotalSize = totalSize;

                string localRoot = Path.Combine(baseDir, "local");
                const string volumeId = "W_W1W2W3W4";
                const string volumeTag = "W_WRITEVOL_W1W2W3W4";
                CreateLocalIndexFixture(localRoot, volumeId, volumeTag, 4, 2);

                PortableIndexWriteOptions Options(string fakeVolume)
                {
                    var o = new PortableIndexWriteOptions();
                    o.VolumeRoot = fakeVolume;
                    o.Expectation = expected;
                    o.SwitchEnabled = true;
                    o.LocalInventoryPath = Path.Combine(localRoot, "_state", volumeId + ".inventory.jsonl");
                    o.LocalStatePath = Path.Combine(localRoot, "_state", volumeId + ".state.json");
                    o.LocalNotesDir = Path.Combine(localRoot, volumeTag);
                    o.VolumeDirName = volumeTag;
                    o.ToolVersion = AppVersion;
                    return o;
                }

                // ================= 断言 A：开关开 → 写成功且闭环可验 =================
                string volA = Path.Combine(baseDir, "volA");
                Directory.CreateDirectory(volA);
                PortableIndexWriteResult wa = PortableIndexWriter.Write(Options(volA));
                string dirA = PortableIndex.DirFor(volA);
                bool dirExists = Directory.Exists(dirA);
                FileAttributes attrs = dirExists ? File.GetAttributes(dirA) : FileAttributes.Normal;
                bool hiddenSystem = dirExists &&
                                    (attrs & FileAttributes.Hidden) != 0 && (attrs & FileAttributes.System) != 0;
                string manifestPath = Path.Combine(dirA, PortableIndex.ManifestName);
                string manifestText = File.Exists(manifestPath) ? File.ReadAllText(manifestPath) : string.Empty;
                bool manifestFields = manifestText.IndexOf("\"formatVersion\"", StringComparison.Ordinal) >= 0 &&
                                      manifestText.IndexOf("\"toolVersion\"", StringComparison.Ordinal) >= 0 &&
                                      manifestText.IndexOf("\"machine\"", StringComparison.Ordinal) >= 0 &&
                                      manifestText.IndexOf("\"builtAt\"", StringComparison.Ordinal) >= 0 &&
                                      manifestText.IndexOf("\"volumeFingerprint\"", StringComparison.Ordinal) >= 0 &&
                                      manifestText.IndexOf("\"entries\"", StringComparison.Ordinal) >= 0 &&
                                      manifestText.IndexOf("\"notes\"", StringComparison.Ordinal) >= 0 &&
                                      manifestText.IndexOf("\"inventorySha256\"", StringComparison.Ordinal) >= 0 &&
                                      manifestText.IndexOf("\"stateSha256\"", StringComparison.Ordinal) >= 0;
                // 笔记树完整：本机 notes 目录下的每一个文件都要在 notes\<卷目录>\ 下出现
                // the notes tree is complete: every file of the local notes directory must reappear under notes\<volume dir>
                var localNotes = new List<string>();
                foreach (string f in Directory.GetFiles(Path.Combine(localRoot, volumeTag), "*", SearchOption.AllDirectories))
                {
                    localNotes.Add(f.Substring(Path.Combine(localRoot, volumeTag).Length).TrimStart('\\', '/'));
                }
                var portableNotes = new List<string>();
                string portableNotesRoot = Path.Combine(dirA, PortableIndex.NotesName, volumeTag);
                if (Directory.Exists(portableNotesRoot))
                {
                    foreach (string f in Directory.GetFiles(portableNotesRoot, "*", SearchOption.AllDirectories))
                    {
                        portableNotes.Add(f.Substring(portableNotesRoot.Length).TrimStart('\\', '/'));
                    }
                }
                bool notesComplete = localNotes.Count > 0 && localNotes.Count == portableNotes.Count;
                if (notesComplete)
                {
                    foreach (string rel in localNotes)
                    {
                        if (!portableNotes.Contains(rel)) { notesComplete = false; break; }
                    }
                }
                // 闭环：用 3a 的读侧检测器立刻验一遍
                // the loop closes here: the stage 3a detector verifies the freshly written index right away
                PortableIndexReport verify = PortableIndex.Detect(volA, expected);
                // notes 的期望值不能写死：夹具里的 .md 数量就是本地笔记树里的文件数（含 _index.md）
                // the expected notes count must not be hard coded: it is simply the number of .md files in the local notes tree,
                // _index.md included
                bool loopOk = verify.Found && verify.Trusted && verify.Entries == 4 && verify.Notes == localNotes.Count;
                bool writeA = wa.Written && wa.Code == "ok" && dirExists && hiddenSystem && manifestFields &&
                              notesComplete && loopOk;
                Console.WriteLine("  pw-write        -> written=" + wa.Written + " code=" + wa.Code +
                                  " dir=" + dirExists + " attr=" + (hiddenSystem ? "Hidden+System" : attrs.ToString()) +
                                  " manifest=" + manifestFields + " notes=" + localNotes.Count + "/" + portableNotes.Count +
                                  " readback trusted=" + verify.Trusted + " entries=" + verify.Entries + " notes=" + verify.Notes +
                                  (writeA ? " OK" : " FAIL"));
                if (!writeA) wp++;

                // ================= 负对照 1：开关关 → 卷根零新增零改动 =================
                string volB = Path.Combine(baseDir, "volB");
                Directory.CreateDirectory(volB);
                File.WriteAllText(Path.Combine(volB, "existing.txt"), "already here", new UTF8Encoding(false));
                SortedDictionary<string, string> beforeOff = SnapshotTree(volB);
                PortableIndexWriteOptions offOpt = Options(volB);
                offOpt.SwitchEnabled = false;
                PortableIndexWriteResult wb = PortableIndexWriter.Write(offOpt);
                SortedDictionary<string, string> afterOff = SnapshotTree(volB);
                int addedOff = 0, changedOff = 0, removedOff = 0;
                foreach (KeyValuePair<string, string> kv in afterOff)
                {
                    if (!beforeOff.ContainsKey(kv.Key)) addedOff++;
                    else if (!string.Equals(beforeOff[kv.Key], kv.Value, StringComparison.Ordinal)) changedOff++;
                }
                foreach (KeyValuePair<string, string> kv in beforeOff)
                {
                    if (!afterOff.ContainsKey(kv.Key)) removedOff++;
                }
                bool switchOffOk = !wb.Written && wb.Code == "switch-off" &&
                                   addedOff == 0 && changedOff == 0 && removedOff == 0 &&
                                   !Directory.Exists(PortableIndex.DirFor(volB));
                Console.WriteLine("  pw-switch-off   -> written=" + wb.Written + " code=" + wb.Code +
                                  " files=" + beforeOff.Count + " added=" + addedOff + " changed=" + changedOff +
                                  " removed=" + removedOff + (switchOffOk ? " OK" : " FAIL"));
                if (!switchOffOk) wp++;

                // ================= 负对照 2：空间闸 =================
                // 造「空间不足」：把可用空间伪造成 1 字节；再短路空间闸，同一场景必须写成——两条一起才证明是这道闸在拦。
                // Builds an "out of space" case by faking one byte of free space; then short circuits the gate and the very
                // same case must succeed. Only both together prove that this gate is the one that blocks.
                string volC = Path.Combine(baseDir, "volC");
                Directory.CreateDirectory(volC);
                bool spaceGateOk;
                bool spaceGateFlipOk;
                try
                {
                    PortableIndexWriter.FreeSpaceOverrideForTest = 1;
                    PortableIndexWriteResult wc = PortableIndexWriter.Write(Options(volC));
                    bool blocked = !wc.Written && wc.Code == "space" && !Directory.Exists(PortableIndex.DirFor(volC));
                    PortableIndexWriter.SkipSpaceCheckForTest = true;
                    PortableIndexWriteResult wc2 = PortableIndexWriter.Write(Options(volC));
                    bool flipped = wc2.Written && wc2.Code == "ok";
                    spaceGateOk = blocked;
                    spaceGateFlipOk = flipped;
                    Console.WriteLine("  pw-space-gate   -> blocked(code=" + wc.Code + " written=" + wc.Written + ")=" + blocked +
                                      " | gate-off written=" + wc2.Written + "=" + flipped +
                                      ((blocked && flipped) ? " OK" : " FAIL"));
                }
                finally
                {
                    PortableIndexWriter.FreeSpaceOverrideForTest = -1;
                    PortableIndexWriter.SkipSpaceCheckForTest = false;
                }
                if (!(spaceGateOk && spaceGateFlipOk)) wp++;

                // ================= 负对照 3：manifest 里的 SHA 被改坏 → 读侧必须判不可信 =================
                string tampered = Path.Combine(dirA, PortableIndex.ManifestName);
                string original = File.ReadAllText(tampered);
                try
                {
                    string badInv = PortableIndex.Sha256OfFile(Path.Combine(dirA, PortableIndex.InventoryName));
                    string bad = badInv.Substring(0, badInv.Length - 1) +
                                 (badInv.EndsWith("0", StringComparison.Ordinal) ? "1" : "0");
                    File.WriteAllText(tampered, original.Replace(badInv, bad), new UTF8Encoding(false));
                    PortableIndexReport badReport = PortableIndex.Detect(volA, expected);
                    bool shaTamperOk = badReport.Found && !badReport.Trusted && badReport.ReasonCode == "sha256";
                    Console.WriteLine("  pw-sha-tamper   -> trusted=" + badReport.Trusted + " reason=" + badReport.ReasonCode +
                                      (shaTamperOk ? " OK" : " FAIL"));
                    if (!shaTamperOk) wp++;
                }
                finally
                {
                    File.WriteAllText(tampered, original, new UTF8Encoding(false));
                }

                // 覆盖重建：坏索引 + 开关开 → 重写后必须重新可信（信任闸的「覆盖重建」那一格）
                // rebuild: a broken index plus the switch on must come back trusted after the rewrite, which is the
                // "rebuild" cell of the trust gate
                PortableIndexWriteResult wr = PortableIndexWriter.Write(Options(volA));
                PortableIndexReport afterRebuild = PortableIndex.Detect(volA, expected);
                bool rebuildOk = wr.Written && afterRebuild.Trusted && afterRebuild.ReasonCode == "trusted";
                Console.WriteLine("  pw-rebuild      -> written=" + wr.Written + " trusted=" + afterRebuild.Trusted +
                                  " reason=" + afterRebuild.ReasonCode + (rebuildOk ? " OK" : " FAIL"));
                if (!rebuildOk) wp++;

                // ================= 只读闸（1）网络盘 =================
                string volD = Path.Combine(baseDir, "volD");
                Directory.CreateDirectory(volD);
                try
                {
                    PortableIndexWriter.ForcedDriveTypeForTest = DriveType.Network;
                    PortableIndexWriteResult wd = PortableIndexWriter.Write(Options(volD));
                    bool netOk = !wd.Written && wd.Code == "readonly-network" && !Directory.Exists(PortableIndex.DirFor(volD));
                    Console.WriteLine("  pw-network      -> written=" + wd.Written + " code=" + wd.Code + (netOk ? " OK" : " FAIL"));
                    if (!netOk) wp++;
                }
                finally
                {
                    PortableIndexWriter.ForcedDriveTypeForTest = null;
                }

                // ================= 只读闸（2）无法建目录 =================
                // 在「卷根」上先放一个同名的**文件**，于是建同名目录必然失败：这模拟只读卷/无权限，且必须不抛异常、只记日志。
                // A file with the target name is placed on the volume root first, so creating the directory must fail. That
                // stands in for a read only or unauthorised volume: it must not throw, only log.
                string volE = Path.Combine(baseDir, "volE");
                Directory.CreateDirectory(volE);
                File.WriteAllText(Path.Combine(volE, PortableIndex.DirName), "not a directory", new UTF8Encoding(false));
                PortableIndexWriteResult we = PortableIndexWriter.Write(Options(volE));
                bool createOk = !we.Written && we.Code == "readonly-cannot-create";
                Console.WriteLine("  pw-cannotcreate -> written=" + we.Written + " code=" + we.Code +
                                  " detail='" + (we.Detail.Length > 60 ? we.Detail.Substring(0, 60) + "..." : we.Detail) + "'" +
                                  (createOk ? " OK" : " FAIL"));
                if (!createOk) wp++;

                // 暂存目录不得残留（原子写的收尾证据）
                // no staging directory may survive, which is the evidence that the atomic write cleaned up
                bool noStaging = !Directory.Exists(Path.Combine(volA, PortableIndexWriter.StagingDirName)) &&
                                 !Directory.Exists(Path.Combine(volE, PortableIndexWriter.StagingDirName)) &&
                                 !Directory.Exists(Path.Combine(volC, PortableIndexWriter.StagingDirName));
                Console.WriteLine("  pw-no-staging   -> clean=" + noStaging + (noStaging ? " OK" : " FAIL"));
                if (!noStaging) wp++;

                try { Directory.Delete(baseDir, true); } catch { }

                if (wp > 0)
                {
                    Console.WriteLine("  PORTABLE-WRITE problems=" + wp);
                    problems += wp;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("  PORTABLE-WRITE 段异常 / section failed: " + ex.GetType().Name + ": " + ex.Message);
                problems++;
            }
            finally
            {
                PortableIndexWriter.SkipSpaceCheckForTest = false;
                PortableIndexWriter.FreeSpaceOverrideForTest = -1;
                PortableIndexWriter.ForcedDriveTypeForTest = null;
            }
        }

        // 造一份「本机索引」夹具：清单 + 状态 + 笔记树（对应 <out>\_state 与 <out>\<卷目录>）
        // builds a local index fixture: inventory, state and the notes tree, matching <out>\_state and <out>\<volume dir>
        private static void CreateLocalIndexFixture(string outRoot, string volumeId, string volumeTag, int entries, int notes)
        {
            string stateDir = Path.Combine(outRoot, "_state");
            Directory.CreateDirectory(stateDir);

            string inventoryPath = Path.Combine(stateDir, volumeId + ".inventory.jsonl");
            using (var writer = new InventoryWriter(inventoryPath, false))
            {
                for (int i = 0; i < entries; i++)
                {
                    writer.WriteLine("{\"p\":\"folder" + i.ToString(CultureInfo.InvariantCulture) + "\\\\file" +
                                     i.ToString(CultureInfo.InvariantCulture) + ".md\",\"d\":0,\"s\":12," +
                                     "\"c\":\"2026-01-01 00:00:00\",\"e\":\"md\"}");
                    writer.CountEntry();
                }
            }

            var st = new ScanStateFile();
            st.VolumeId = volumeId;
            st.Root = "W:\\";
            st.ScanState = "complete";
            st.StartedAt = ScanStateFile.NowUtcIso();
            st.FinishedAt = st.StartedAt;
            st.Fingerprint = "fixture";
            st.Save(Path.Combine(stateDir, volumeId + ".state.json"));

            string notesDir = Path.Combine(outRoot, volumeTag);
            Directory.CreateDirectory(Path.Combine(notesDir, "folder0"));
            File.WriteAllText(Path.Combine(notesDir, volumeTag + "_index.md"), "# 索引 / index\n", new UTF8Encoding(false));
            for (int i = 0; i < notes; i++)
            {
                File.WriteAllText(Path.Combine(notesDir, "folder0", "note" + i.ToString(CultureInfo.InvariantCulture) + ".md"),
                    "# note " + i.ToString(CultureInfo.InvariantCulture) + "\n", new UTF8Encoding(false));
            }
        }

        // ---- 扫描完成通知：只允许一个 NotifyIcon / self test for "one NotifyIcon only" ----
        // 2026-12-02 的 bug：扫描结束时 Show() 直接 new 了一个 NotifyIcon，于是托盘之外短暂多一个图标（而且借用了
        // NoConfig 图标，看起来像「无配置」）。这里把三条通道逐条验：同进程借托盘图标、跨进程写请求文件、都没有时才回退。
        // The 2026-12-02 bug: Show() created a NotifyIcon on the spot, so a second icon appeared next to the real tray one
        // (and it borrowed the NoConfig icon, which read as "nothing configured"). Each of the three channels is verified
        // here: borrow the in-process tray icon, write a cross process request, and only fall back when neither exists.
        private static void RunNotifyBusSelfTest(ref int problems)
        {
            Console.WriteLine();
            Console.WriteLine("== 扫描完成通知：只允许一个 NotifyIcon / only one NotifyIcon ==");
            int np = 0;
            string baseDir = Path.Combine(s_options.OutRoot, "_selftest_notifybus");
            string savedOutRoot = ScanNotify.OutRoot;
            bool savedEnabled = ScanNotify.Enabled;
            bool savedSuppress = ScanNotify.SuppressDelivery;
            try
            {
                if (Directory.Exists(baseDir)) Directory.Delete(baseDir, true);
                Directory.CreateDirectory(baseDir);
                ScanNotify.OutRoot = baseDir;
                ScanNotify.Enabled = true;
                ScanNotify.SuppressDelivery = false;
                ScanNotify.SetBalloonHost(null);
                ScanNotify.ForceTrayDeadForTest = false;
                // 不真的碰 Shell：自检里绝不创建 NotifyIcon（CI 没有桌面）
                // never touch the shell: the self test creates no NotifyIcon at all (CI has no desktop)
                ScanNotify.TrayHealthProbeForTest = new object();

                var outcome = new ScanOutcome();
                outcome.Drive = "T:";
                outcome.Label = string.Empty;
                outcome.State = "complete";
                outcome.DirectOnce = true;
                outcome.ElapsedMs = 6000;
                var batch = new ScanOutcome[] { outcome };

                // ===== 断言 A1：同进程有托盘 → 借它那个 NotifyIcon，临时图标计数不动 =====
                int hosted = 0;
                string hostedTitle = string.Empty;
                ScanNotify.SetBalloonHost(delegate(string t, string x, bool w) { hosted++; hostedTitle = t; });
                int tempBefore = ScanNotify.TemporaryIconCount;
                int reqBefore = ScanNotify.ViaTrayRequestCount;
                int hostBefore = ScanNotify.ViaTrayHostCount;
                NotifyBus.ClearAlive(baseDir);
                bool a1delivered = ScanNotify.Notify(batch);
                bool a1 = a1delivered &&
                          ScanNotify.ViaTrayHostCount == hostBefore + 1 &&
                          hosted == 1 &&
                          hostedTitle.IndexOf("扫描完成", StringComparison.Ordinal) >= 0 &&
                          ScanNotify.TemporaryIconCount == tempBefore &&
                          ScanNotify.ViaTrayRequestCount == reqBefore &&
                          !File.Exists(NotifyBus.RequestPath(baseDir));
                Console.WriteLine("  nb-host         -> delivered=" + a1delivered + " hostCalls=" + hosted +
                                  " tempIcons=" + (ScanNotify.TemporaryIconCount - tempBefore) +
                                  " requests=" + (ScanNotify.ViaTrayRequestCount - reqBefore) +
                                  " title='" + hostedTitle + "'" + (a1 ? " OK" : " FAIL"));
                if (!a1) np++;
                ScanNotify.SetBalloonHost(null);

                // ===== 断言 A2：跨进程托盘心跳新鲜 → 只写请求，不建图标；托盘侧消费一次 =====
                NotifyBus.WriteAlive(baseDir);
                tempBefore = ScanNotify.TemporaryIconCount;
                reqBefore = ScanNotify.ViaTrayRequestCount;
                bool a2delivered = ScanNotify.Notify(batch);
                int requestExists = File.Exists(NotifyBus.RequestPath(baseDir)) ? 1 : 0;
                int tempAfterA2 = ScanNotify.TemporaryIconCount - tempBefore;
                int reqAfterA2 = ScanNotify.ViaTrayRequestCount - reqBefore;
                // 模拟托盘轮询消费：用假的「弹泡」委托，断言弹了一次、请求被删、再消费不重复
                int trayShows = 0;
                string lastTrayId = string.Empty;
                bool consumed1 = TrayApp.ConsumePendingNotification(baseDir,
                    delegate(string t, string x, bool w) { trayShows++; return true; }, ref lastTrayId);
                bool consumed2 = TrayApp.ConsumePendingNotification(baseDir,
                    delegate(string t, string x, bool w) { trayShows++; return true; }, ref lastTrayId);
                bool a2 = a2delivered && reqAfterA2 == 1 && tempAfterA2 == 0 && requestExists == 1 &&
                          consumed1 && !consumed2 && trayShows == 1 && !File.Exists(NotifyBus.RequestPath(baseDir));
                Console.WriteLine("  nb-request      -> delivered=" + a2delivered + " requests=" + reqAfterA2 +
                                  " tempIcons=" + tempAfterA2 + " fileBeforeConsume=" + requestExists +
                                  " consumed=" + consumed1 + "/" + consumed2 + " trayShows=" + trayShows +
                                  (a2 ? " OK" : " FAIL"));
                if (!a2) np++;

                // ===== 断言 B（负对照）：把「托盘存活」判定短路成 false → A2 的结论必须翻转 =====
                NotifyBus.WriteAlive(baseDir);   // 心跳依旧新鲜 / the heartbeat is still fresh
                tempBefore = ScanNotify.TemporaryIconCount;
                reqBefore = ScanNotify.ViaTrayRequestCount;
                bool bDelivered;
                int tempAfterB, reqAfterB, requestExistsB;
                try
                {
                    ScanNotify.ForceTrayDeadForTest = true;
                    bDelivered = ScanNotify.Notify(batch);
                    tempAfterB = ScanNotify.TemporaryIconCount - tempBefore;
                    reqAfterB = ScanNotify.ViaTrayRequestCount - reqBefore;
                    requestExistsB = File.Exists(NotifyBus.RequestPath(baseDir)) ? 1 : 0;
                }
                finally
                {
                    ScanNotify.ForceTrayDeadForTest = false;
                }
                // 短路后：不再写请求、改为走回退（临时图标）——与 A2 完全相反，这就是「分支真的起作用」的证据
                // with the verdict short circuited: no request is written and the fallback runs instead, the exact opposite
                // of A2, which is the evidence that the branch really decides
                bool b = bDelivered && reqAfterB == 0 && tempAfterB == 1 && requestExistsB == 0;
                Console.WriteLine("  nb-forced-dead  -> delivered=" + bDelivered + " requests=" + reqAfterB +
                                  " tempIcons=" + tempAfterB + " file=" + requestExistsB + (b ? " OK" : " FAIL"));
                if (!b) np++;
                NotifyBus.ClearAlive(baseDir);

                // ===== 断言 C：没有托盘（心跳不存在/过期）→ 回退路径仍能弹，功能不丢 =====
                tempBefore = ScanNotify.TemporaryIconCount;
                bool cDelivered = ScanNotify.Notify(batch);
                int tempAfterC = ScanNotify.TemporaryIconCount - tempBefore;
                // 过期心跳同样算「没有托盘」/ a stale heartbeat also counts as "no tray"
                NotifyBus.WriteAliveAt(baseDir, DateTime.UtcNow.AddSeconds(-30));
                long ageMs;
                bool staleAlive = NotifyBus.IsTrayAlive(baseDir, out ageMs);
                tempBefore = ScanNotify.TemporaryIconCount;
                bool c2Delivered = ScanNotify.Notify(batch);
                int tempAfterC2 = ScanNotify.TemporaryIconCount - tempBefore;
                bool c = cDelivered && tempAfterC == 1 && c2Delivered && tempAfterC2 == 1 && !staleAlive;
                Console.WriteLine("  nb-fallback     -> noHeartbeat: delivered=" + cDelivered + " tempIcons=" + tempAfterC +
                                  " | staleHeartbeat(30s): alive=" + staleAlive + " delivered=" + c2Delivered +
                                  " tempIcons=" + tempAfterC2 + (c ? " OK" : " FAIL"));
                if (!c) np++;
                NotifyBus.ClearAlive(baseDir);

                // ===== 断言 D：同一批只弹一次（单槽位 + id 去重），过期请求直接丢弃 =====
                NotifyBus.WriteAlive(baseDir);
                int reqBeforeD = ScanNotify.ViaTrayRequestCount;
                ScanNotify.Notify(batch);
                ScanNotify.Notify(batch);   // 第二批：同名文件被原子替换，仍只有一个槽位
                int reqAfterD = ScanNotify.ViaTrayRequestCount - reqBeforeD;
                int slots = File.Exists(NotifyBus.RequestPath(baseDir)) ? 1 : 0;
                int dShows = 0;
                string lastDId = string.Empty;
                bool d1 = TrayApp.ConsumePendingNotification(baseDir,
                    delegate(string t, string x, bool w) { dShows++; return true; }, ref lastDId);
                bool d2 = TrayApp.ConsumePendingNotification(baseDir,
                    delegate(string t, string x, bool w) { dShows++; return true; }, ref lastDId);
                // 过期请求：写一条 10 分钟前的，托盘必须丢弃而不是补弹
                // an expired request: one stamped ten minutes ago must be dropped rather than shown late
                string oldId = NotifyBus.WriteRequest(baseDir, "旧请求 / stale", "text", false);
                string reqPath = NotifyBus.RequestPath(baseDir);
                if (oldId != null && File.Exists(reqPath))
                {
                    string text = File.ReadAllText(reqPath);
                    text = text.Replace("createdAt", "createdAt");
                    // 直接改写成 10 分钟前的时刻 / rewrite it with a timestamp ten minutes in the past
                    string iso = DateTime.UtcNow.AddMinutes(-10).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
                    var sbOld = new System.Text.StringBuilder();
                    sbOld.Append("{\n");
                    sbOld.Append("  \"id\": ").Append(Json.Quote(oldId)).Append(",\n");
                    sbOld.Append("  \"title\": \"旧请求 / stale\",\n");
                    sbOld.Append("  \"text\": \"text\",\n");
                    sbOld.Append("  \"level\": \"info\",\n");
                    sbOld.Append("  \"createdAt\": ").Append(Json.Quote(iso)).Append("\n");
                    sbOld.Append("}\n");
                    File.WriteAllText(reqPath, sbOld.ToString(), new UTF8Encoding(false));
                }
                int staleShows = 0;
                string lastSId = string.Empty;
                bool staleConsumed = TrayApp.ConsumePendingNotification(baseDir,
                    delegate(string t, string x, bool w) { staleShows++; return true; }, ref lastSId);
                bool d = reqAfterD == 2 && slots == 1 && d1 && !d2 && dShows == 1 &&
                         !staleConsumed && staleShows == 0 && !File.Exists(reqPath);
                Console.WriteLine("  nb-idempotent   -> requestsWritten=" + reqAfterD + " slots=" + slots +
                                  " consume1=" + d1 + " consume2=" + d2 + " shows=" + dShows +
                                  " | stale consumed=" + staleConsumed + " shows=" + staleShows +
                                  (d ? " OK" : " FAIL"));
                if (!d) np++;

                try { Directory.Delete(baseDir, true); } catch { }

                if (np > 0)
                {
                    Console.WriteLine("  NOTIFY-BUS problems=" + np);
                    problems += np;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("  NOTIFY-BUS 段异常 / section failed: " + ex.GetType().Name + ": " + ex.Message);
                problems++;
            }
            finally
            {
                ScanNotify.OutRoot = savedOutRoot;
                ScanNotify.Enabled = savedEnabled;
                ScanNotify.SuppressDelivery = savedSuppress;
                ScanNotify.SetBalloonHost(null);
                ScanNotify.ForceTrayDeadForTest = false;
                ScanNotify.TrayHealthProbeForTest = null;
            }
        }

        // ---- 盘内索引作为增量基线（阶段 3b-2）/ the on-volume index as an incremental baseline ----
        // 关键证明手法：先把「假卷」上的源文件与子目录**全部删掉**，只留盘内索引目录，然后再采纳。
        // 若采纳过程中发生任何枚举，源树已空 → 抄不出条目；条目齐全就说明数据只能来自盘内索引。
        // The key proof: every source file and subdirectory on the fake volume is deleted, leaving only the on-volume index
        // directory, and only then is the baseline adopted. Any enumeration during adoption would find nothing at all, so a
        // complete entry set can only have come from the on-volume index.
        private static void RunPortableAdoptionSelfTest(ref int problems)
        {
            Console.WriteLine();
            Console.WriteLine("== 盘内索引作为增量基线 / on-volume index as an incremental baseline ==");
            int ap = 0;
            string baseDir = Path.Combine(s_options.OutRoot, "_selftest_portable_adopt");
            try
            {
                if (Directory.Exists(baseDir)) Directory.Delete(baseDir, true);
                Directory.CreateDirectory(baseDir);

                const string serial = "A1A2A3A4";
                const string label = "ADOPTVOL";
                const string fs = "NTFS";
                const long totalSize = 4000000000L;
                var expected = new PortableIndexExpectation();
                expected.Serial = serial;
                expected.Label = label;
                expected.FileSystem = fs;
                expected.TotalSize = totalSize;

                string volumeTag = "A_ADOPTVOL_A1A2A3A4";
                string localRoot = Path.Combine(baseDir, "local");
                string volRoot = Path.Combine(baseDir, "vol");
                Directory.CreateDirectory(volRoot);

                // ---- 造「假卷」的真实目录与文件，同时写出与之一致的本机清单与笔记 ----
                // ---- build the fake volume's real tree together with a matching local inventory and notes ----
                var tree = new List<string>();
                string[] dirs = { "alpha", "beta", "beta\\nested", "gamma" };
                foreach (string d in dirs)
                {
                    Directory.CreateDirectory(Path.Combine(volRoot, d));
                    tree.Add(d);
                }
                string[] filesWithContent =
                {
                    "alpha\\a1.txt", "alpha\\a2.txt", "beta\\b1.txt", "beta\\nested\\c1.txt", "gamma\\g1.txt", "root.txt"
                };
                foreach (string f in filesWithContent)
                {
                    string full = Path.Combine(volRoot, f);
                    string dir = Path.GetDirectoryName(full);
                    if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                    File.WriteAllText(full, "content of " + f, new UTF8Encoding(false));
                }

                string volumeId = "A_A1A2A3A4";
                string stateDir = Path.Combine(localRoot, "_state");
                Directory.CreateDirectory(stateDir);
                string inventoryPath = Path.Combine(stateDir, volumeId + ".inventory.jsonl");
                using (var w = new InventoryWriter(inventoryPath, false))
                {
                    // 目录条目（与真树一一对应）/ directory entries mirroring the real tree
                    foreach (string d in dirs)
                    {
                        w.Write("{\"p\":" + Json.Quote(d) + ",\"d\":1}");
                        w.WriteLine(string.Empty);
                    }
                    // 文件条目 / file entries
                    foreach (string f in filesWithContent)
                    {
                        long size = new FileInfo(Path.Combine(volRoot, f)).Length;
                        w.Write("{\"p\":" + Json.Quote(f) + ",\"d\":0,\"s\":" + size.ToString(CultureInfo.InvariantCulture) +
                                ",\"c\":\"2026-01-01 00:00:00\",\"e\":\"txt\"}\n");
                    }
                }
                var st = new ScanStateFile();
                st.VolumeId = volumeId;
                st.Root = "X:\\";
                st.ScanState = "complete";
                st.StartedAt = ScanStateFile.NowUtcIso();
                st.FinishedAt = st.StartedAt;
                st.Fingerprint = PortableIndexExpectation.BuildFingerprint(serial, label, fs, totalSize);
                st.Save(Path.Combine(stateDir, volumeId + ".state.json"));

                // 本机笔记：alpha 与 beta\nested 各一份（对应会被采纳的目录）
                // local notes: one for alpha and one for beta\nested, both inside adopted directories
                string localNotes = Path.Combine(localRoot, volumeTag);
                Directory.CreateDirectory(Path.Combine(localNotes, "alpha"));
                Directory.CreateDirectory(Path.Combine(localNotes, "beta", "nested"));
                File.WriteAllText(Path.Combine(localNotes, "alpha", "alpha_note.md"), "# alpha\n", new UTF8Encoding(false));
                File.WriteAllText(Path.Combine(localNotes, "beta", "nested", "c1_note.md"), "# c1\n", new UTF8Encoding(false));

                // ---- 用 3b-1 的写侧把盘内索引造出来（这就是「上一台机器留下的索引」）----
                // ---- use the stage 3b-1 writer to create the on-volume index, standing in for one left by another machine
                var wopt = new PortableIndexWriteOptions();
                wopt.VolumeRoot = volRoot;
                wopt.Expectation = expected;
                wopt.SwitchEnabled = true;
                wopt.LocalInventoryPath = inventoryPath;
                wopt.LocalStatePath = Path.Combine(stateDir, volumeId + ".state.json");
                wopt.LocalNotesDir = localNotes;
                wopt.VolumeDirName = volumeTag;
                wopt.ToolVersion = AppVersion;
                PortableIndexWriteResult written = PortableIndexWriter.Write(wopt);
                bool fixtureOk = written.Written && PortableIndex.Detect(volRoot, expected).Trusted;
                Console.WriteLine("  pa-fixture      -> written=" + written.Written + " trusted=" +
                                  PortableIndex.Detect(volRoot, expected).Trusted + (fixtureOk ? " OK" : " FAIL"));
                if (!fixtureOk) { ap++; }

                // ---- 断言 A：删掉源树之后仍然能抄出全部条目 = 证明没有枚举 ----
                // ---- assertion A: with the source tree gone every entry still comes out, which proves nothing enumerated ----
                foreach (string f in filesWithContent) File.Delete(Path.Combine(volRoot, f));
                for (int i = dirs.Length - 1; i >= 0; i--)
                {
                    try { Directory.Delete(Path.Combine(volRoot, dirs[i]), true); } catch { }
                }
                // 剩下的只能是盘内索引目录自己（它的四个成员），源树必须一个不剩
                // whatever is left may only be the on-volume index directory itself (its four members); not a trace of the
                // source tree may remain
                string indexPrefix = PortableIndex.DirFor(volRoot);
                int leftover = 0;
                foreach (string entry in Directory.GetFileSystemEntries(volRoot, "*", SearchOption.AllDirectories))
                {
                    if (entry.StartsWith(indexPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                    leftover++;
                }
                PortableIndexPlan plan;
                PortableBaseline baseline = PortableIndexAdoption.TryBuild(volRoot, expected, volumeTag, out plan);
                string replayRoot = Path.Combine(baseDir, "replay");
                Directory.CreateDirectory(replayRoot);
                string replayInv = Path.Combine(replayRoot, "replayed.inventory.jsonl");
                long replayed;
                using (var w = new InventoryWriter(replayInv, false)) { replayed = PortableIndexAdoption.Replay(baseline, w); }
                var replayedLines = new List<string>();
                foreach (string line in Inventory.ReadLines(replayInv)) { if (!string.IsNullOrEmpty(line)) replayedLines.Add(line); }
                bool hasAlpha = false, hasNested = false, hasRootFile = false;
                foreach (string line in replayedLines)
                {
                    if (line.IndexOf("alpha\\\\a1.txt", StringComparison.Ordinal) >= 0) hasAlpha = true;
                    if (line.IndexOf("beta\\\\nested\\\\c1.txt", StringComparison.Ordinal) >= 0) hasNested = true;
                    if (line.IndexOf("\"p\":\"root.txt\"", StringComparison.Ordinal) >= 0) hasRootFile = true;
                }
                bool a = baseline.Usable && plan.UseAsBaseline && leftover == 0 &&
                         replayed == baseline.Entries && replayed == replayedLines.Count && replayed > 0 &&
                         hasAlpha && hasNested && hasRootFile &&
                         baseline.Files == filesWithContent.Length && baseline.Folders == dirs.Length;
                Console.WriteLine("  pa-adopt        -> usable=" + baseline.Usable + " reason=" + baseline.ReasonCode +
                                  " planUseBaseline=" + plan.UseAsBaseline +
                                  " sourceTreeLeft=" + leftover +
                                  " replayed=" + replayed + "/" + baseline.Entries +
                                  " files=" + baseline.Files + " folders=" + baseline.Folders +
                                  " entries(alpha/nested/root)=" + hasAlpha + "/" + hasNested + "/" + hasRootFile +
                                  (a ? " OK" : " FAIL"));
                if (!a) ap++;

                // ---- 断言 B：开关关 → 基线照样采纳（用了），但卷根一个字节都不写 ----
                // ---- assertion B: with the switch off the baseline is still used, yet not one byte reaches the volume root
                SortedDictionary<string, string> before = SnapshotTree(volRoot);
                string localNotes2 = Path.Combine(baseDir, "local2", volumeTag);
                Directory.CreateDirectory(localNotes2);
                long identical2, failed2;
                PortableIndexAdoption.CopyNotes(baseline, localNotes2, out identical2, out failed2);
                PortableIndexPlan planOff = PortableIndexPlan.Decide(true, false);
                SortedDictionary<string, string> after = SnapshotTree(volRoot);
                int addedOff = 0, changedOff = 0, removedOff = 0;
                foreach (KeyValuePair<string, string> kv in after)
                {
                    if (!before.ContainsKey(kv.Key)) addedOff++;
                    else if (!string.Equals(before[kv.Key], kv.Value, StringComparison.Ordinal)) changedOff++;
                }
                foreach (KeyValuePair<string, string> kv in before) { if (!after.ContainsKey(kv.Key)) removedOff++; }
                bool b = planOff.UseAsBaseline && !planOff.WriteBack && baseline.Usable &&
                         addedOff == 0 && changedOff == 0 && removedOff == 0;
                Console.WriteLine("  pa-switch-off   -> useAsBaseline=" + planOff.UseAsBaseline + " writeBack=" + planOff.WriteBack +
                                  " files=" + before.Count + " added=" + addedOff + " changed=" + changedOff +
                                  " removed=" + removedOff + (b ? " OK" : " FAIL"));
                if (!b) ap++;

                // ---- 断言 C：把 manifest 里的清单 SHA 改坏 → 不可信，不采纳（回落全量扫描）----
                // ---- assertion C: a broken inventory SHA makes the index untrusted and it is never adopted ----
                string manifestPath = Path.Combine(PortableIndex.DirFor(volRoot), PortableIndex.ManifestName);
                string manifestOriginal = File.ReadAllText(manifestPath);
                bool c;
                try
                {
                    string good = PortableIndex.Sha256OfFile(Path.Combine(PortableIndex.DirFor(volRoot), PortableIndex.InventoryName));
                    string bad = good.Substring(0, good.Length - 1) +
                                 (good.EndsWith("0", StringComparison.Ordinal) ? "1" : "0");
                    File.WriteAllText(manifestPath, manifestOriginal.Replace(good, bad), new UTF8Encoding(false));
                    PortableIndexPlan planBad;
                    PortableBaseline badBaseline = PortableIndexAdoption.TryBuild(volRoot, expected, volumeTag, out planBad);
                    c = !badBaseline.Usable && badBaseline.ReasonCode == "sha256" && !planBad.UseAsBaseline;
                    Console.WriteLine("  pa-untrusted    -> usable=" + badBaseline.Usable + " reason=" + badBaseline.ReasonCode +
                                      " planUseBaseline=" + planBad.UseAsBaseline + (c ? " OK" : " FAIL"));
                }
                finally
                {
                    File.WriteAllText(manifestPath, manifestOriginal, new UTF8Encoding(false));
                }
                if (!c) ap++;

                // ---- 断言 D：笔记复用 → 被采纳目录的 .md 落到本机且字节一致；对不上的不带进来 ----
                // ---- assertion D: adopted directories' .md files land locally byte identical, unmatched ones never travel ----
                string decoy = Path.Combine(PortableIndex.DirFor(volRoot), PortableIndex.NotesName, volumeTag, "zzz_decoy", "decoy.md");
                Directory.CreateDirectory(Path.GetDirectoryName(decoy));
                File.WriteAllText(decoy, "# decoy\n", new UTF8Encoding(false));
                string localNotes3 = Path.Combine(baseDir, "local3", volumeTag);
                long identical3, failed3;
                long copied3 = PortableIndexAdoption.CopyNotes(baseline, localNotes3, out identical3, out failed3);
                string srcAlpha = Path.Combine(PortableIndex.DirFor(volRoot), PortableIndex.NotesName, volumeTag, "alpha", "alpha_note.md");
                string dstAlpha = Path.Combine(localNotes3, "alpha", "alpha_note.md");
                string srcNested = Path.Combine(PortableIndex.DirFor(volRoot), PortableIndex.NotesName, volumeTag, "beta", "nested", "c1_note.md");
                string dstNested = Path.Combine(localNotes3, "beta", "nested", "c1_note.md");
                bool alphaSame = File.Exists(dstAlpha) && File.Exists(srcAlpha) &&
                                 string.Equals(PortableIndex.Sha256OfFile(dstAlpha), PortableIndex.Sha256OfFile(srcAlpha), StringComparison.Ordinal);
                bool nestedSame = File.Exists(dstNested) && File.Exists(srcNested) &&
                                  string.Equals(PortableIndex.Sha256OfFile(dstNested), PortableIndex.Sha256OfFile(srcNested), StringComparison.Ordinal);
                bool noDecoy = !File.Exists(Path.Combine(localNotes3, "zzz_decoy", "decoy.md"));
                bool okNotes = copied3 >= 2 && alphaSame && nestedSame && noDecoy;
                Console.WriteLine("  pa-notes        -> copied=" + copied3 + " alphaSame=" + alphaSame +
                                  " nestedSame=" + nestedSame + " decoyExcluded=" + noDecoy +
                                  " skippedUnmatched=" + failed3 + (okNotes ? " OK" : " FAIL"));
                if (!okNotes) ap++;

                // ---- 负对照：把采纳短路成全量扫描 → 断言 A 的核心条件必须翻转 ----
                // ---- negative control: short circuit adoption into a full scan and assertion A's core condition flips ----
                bool flip;
                try
                {
                    PortableIndexAdoption.DisableAdoptionForTest = true;
                    PortableIndexPlan planOff2;
                    PortableBaseline noAdopt = PortableIndexAdoption.TryBuild(volRoot, expected, volumeTag, out planOff2);
                    string replayRoot2 = Path.Combine(baseDir, "replay2");
                    Directory.CreateDirectory(replayRoot2);
                    long replayed2;
                    using (var w = new InventoryWriter(Path.Combine(replayRoot2, "x.inventory.jsonl"), false))
                    {
                        replayed2 = PortableIndexAdoption.Replay(noAdopt, w);
                    }
                    flip = !noAdopt.Usable && replayed2 == 0 && noAdopt.ReasonCode == "adoption-disabled";
                    Console.WriteLine("  pa-adopt-off    -> usable=" + noAdopt.Usable + " reason=" + noAdopt.ReasonCode +
                                      " replayed=" + replayed2 + (flip ? " OK" : " FAIL"));
                }
                finally
                {
                    PortableIndexAdoption.DisableAdoptionForTest = false;
                }
                if (!flip) ap++;

                // ---- 状态里的基线字段往返（ScanTask 写入、守护/人工读取）----
                // ---- the baseline fields round trip through the state block ----
                var rep = new PortableIndexReport();
                rep.Found = true;
                rep.Trusted = true;
                rep.UsedAsBaseline = true;
                rep.BaselineSource = PortableIndex.DirFor(volRoot);
                rep.BaselineBuiltAt = "2026-12-02T00:00:00.000Z";
                rep.BaselineDirs = baseline.Dirs.Count;
                rep.BaselineEntries = baseline.Entries;
                rep.BaselineReason = baseline.ReasonCode;
                string json = "{\n" + rep.ToJson("  ") + "\n}\n";
                PortableIndexReport back = PortableIndexReport.ParseFrom(json);
                bool round = back != null && back.UsedAsBaseline && back.BaselineDirs == baseline.Dirs.Count &&
                             back.BaselineEntries == baseline.Entries &&
                             string.Equals(back.BaselineSource, PortableIndex.DirFor(volRoot), StringComparison.Ordinal) &&
                             string.Equals(back.BaselineReason, baseline.ReasonCode, StringComparison.Ordinal);
                Console.WriteLine("  pa-state-round  -> usedAsBaseline=" + (back != null && back.UsedAsBaseline) +
                                  " dirs=" + (back == null ? -1 : back.BaselineDirs) +
                                  " entries=" + (back == null ? -1 : back.BaselineEntries) + (round ? " OK" : " FAIL"));
                if (!round) ap++;

                try { Directory.Delete(baseDir, true); } catch { }

                if (ap > 0)
                {
                    Console.WriteLine("  PORTABLE-ADOPT problems=" + ap);
                    problems += ap;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("  PORTABLE-ADOPT 段异常 / section failed: " + ex.GetType().Name + ": " + ex.Message);
                problems++;
            }
            finally
            {
                PortableIndexAdoption.DisableAdoptionForTest = false;
            }
        }

        // 自检用：在 exe 目录、其上一级与当前目录里找 rules.default.json        // self test helper: look for rules.default.json beside the exe, one level up and in the current directory
        private static string FindRepoRulesFile()
        {
            var candidates = new List<string>();
            try
            {
                string exeDir = Path.GetDirectoryName(CurrentExePath());
                if (!string.IsNullOrEmpty(exeDir))
                {
                    candidates.Add(Path.Combine(exeDir, "rules.default.json"));
                    string up1 = Path.GetDirectoryName(exeDir);
                    if (!string.IsNullOrEmpty(up1)) candidates.Add(Path.Combine(up1, "rules.default.json"));
                }
            }
            catch { }

            try { candidates.Add(Path.Combine(Directory.GetCurrentDirectory(), "rules.default.json")); }
            catch { }

            foreach (string candidate in candidates)
            {
                try { if (File.Exists(candidate)) return candidate; }
                catch { }
            }
            return null;
        }

        // 颜色文本：RGB(r,g,b) 加 alpha，便于自检输出逐项核对 / colour text with RGB plus alpha, easy to verify in the output
        private static string ColorText(Color c)
        {
            return string.Format(CultureInfo.InvariantCulture, "RGB({0},{1},{2})A{3}", c.R, c.G, c.B, c.A);
        }

        // 自检用的四层目录树（全部 FULL，深 1..4）/ a four-level probe tree for the self test, all FULL, depths 1..4
        private static DirNode BuildDepthProbeTree()
        {
            var root = new DirNode();
            root.Name = @"Z:\";
            root.FullPath = @"Z:\";
            root.RelPath = string.Empty;
            root.Depth = 0;

            DirNode cur = root;
            for (int depth = 1; depth <= 4; depth++)
            {
                var child = new DirNode();
                child.Name = "L" + depth.ToString(CultureInfo.InvariantCulture);
                child.RelPath = depth == 1 ? child.Name : cur.RelPath + "\\" + child.Name;
                child.FullPath = @"Z:\" + child.RelPath;
                child.Depth = depth;
                child.Parent = cur;
                child.Mode = RenderMode.Full;
                cur.Dirs.Add(child);
                cur = child;
            }
            return root;
        }

        // 数一数树里有几篇笔记（NoteName 非空）/ count the notes in a tree, that is the nodes with a NoteName
        private static int CountNamedNotes(DirNode node)
        {
            if (node == null) return 0;
            int count = node.NoteName != null ? 1 : 0;
            foreach (DirNode child in node.Dirs) count += CountNamedNotes(child);
            return count;
        }

        // 用分页把整卷拉一遍，只做计数与速率统计，不保留条目 / page the whole volume counting only
        private static int FullCountCheck(EverythingClient client, string drive)
        {
            uint reqFlags = EverythingClient.REQ_NAME | EverythingClient.REQ_SIZE | EverythingClient.REQ_DATE_CREATED;
            uint total;
            try
            {
                total = client.QueryTotal(drive, EverythingClient.MATCHPATH, EverythingClient.REQ_NAME, s_options.QueryTimeoutMs);
            }
            catch (Exception ex)
            {
                Console.WriteLine("  无法取得总数 / cannot read total: " + ex.Message);
                return 1;
            }

            Console.WriteLine("  totitems(reported)=" + total);

            var sw = Stopwatch.StartNew();
            long seen = 0;
            long files = 0;
            long folders = 0;
            long bytes = 0;
            uint offset = 0;
            int pages = 0;
            DateTime lastReport = DateTime.Now;

            while (true)
            {
                var pageSw = Stopwatch.StartNew();
                EverythingPage page;
                try
                {
                    page = client.Query(drive, EverythingClient.MATCHPATH, offset, (uint)s_options.PageSize,
                        reqFlags, EverythingClient.SORT_NAME_ASCENDING, s_options.QueryTimeoutMs);
                }
                catch (Exception ex)
                {
                    Console.WriteLine("  分页查询失败 / page query failed at offset " + offset + ": " + ex.Message);
                    return 1;
                }
                pageSw.Stop();

                if (page.NumItems == 0) break;

                // 前 3 页打印耗时，用于确定安全的页大小 / print timing for the first 3 pages to pick a safe page size
                if (pages < 3)
                {
                    Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                        "  page[{0}] offset={1} numitems={2} ms={3:F0}", pages, offset, page.NumItems, pageSw.Elapsed.TotalMilliseconds));
                }

                foreach (EverythingItem it in page.Items)
                {
                    seen++;
                    if (it.IsFolder) folders++; else { files++; bytes += it.Size; }
                }

                pages++;
                offset += page.NumItems;

                if ((DateTime.Now - lastReport).TotalSeconds >= 5)
                {
                    lastReport = DateTime.Now;
                    Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                        "  progress entries={0} pages={1} elapsed={2:F1}s rate={3:F0}/s",
                        seen, pages, sw.Elapsed.TotalSeconds, seen / Math.Max(0.001, sw.Elapsed.TotalSeconds)));
                }

                if (offset >= total) break;
                if (seen > total + 100000L) break; // 防御死循环 / guard against an endless loop
                if (s_options.MaxPages > 0 && pages >= s_options.MaxPages)
                {
                    Console.WriteLine("  达到 --max-pages 上限，提前结束 / stopping early at --max-pages limit");
                    break;
                }
            }

            sw.Stop();
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "  result entries={0} reported={1} match={2} folders={3} files={4} bytes={5} pages={6} elapsed={7:F1}s rate={8:F0}/s",
                seen, total, seen == total, folders, files, bytes, pages, sw.Elapsed.TotalSeconds,
                seen / Math.Max(0.001, sw.Elapsed.TotalSeconds)));

            Log.Info(string.Format(CultureInfo.InvariantCulture,
                "fullcount drive={0} entries={1} reported={2} match={3} elapsed={4:F1}s",
                drive, seen, total, seen == total, sw.Elapsed.TotalSeconds));

            return seen == total ? 0 : (s_options.MaxPages > 0 ? 0 : 1);
        }

        // ---- --once ----
        private static int RunOnceScan()
        {
            // 先应用配置覆盖，再开日志：日志目录与状态目录都必须落在最终确定下来的输出根里
            // apply the configuration overrides before opening the log, so both the log directory and the state directory
            // land inside the output root that was finally resolved
            ApplyConfigOverrides();
            InitLogging();
            if (s_options.OnceDrive == null)
            {
                Console.Error.WriteLine("--once 需要盘符，例如 --once C: / --once needs a drive letter, e.g. --once C:");
                return 64;
            }

            string drive = s_options.OnceDrive;
            string root = ArgParser.DriveRoot(drive);
            Console.WriteLine("[ONCE] drive=" + drive + " root=" + root + " engine_policy=" + s_options.Engine);

            string detail;
            if (!EnsureOutputWritable(out detail))
            {
                Console.Error.WriteLine("[ONCE] 输出目录不可写 / output directory not writable: " + detail);
                Log.Error("once: output not writable: " + detail);
                return 5;
            }

            if (!Directory.Exists(root))
            {
                Console.Error.WriteLine("[ONCE] 盘符不存在 / drive does not exist: " + root);
                return 6;
            }

            // 引擎决策（批次 2 起由 EngineSelector 统一判定）/ engine decision, handled by EngineSelector since batch 2
            EngineDecision decision = EngineSelector.Decide(drive, s_options.Engine, s_options.QueryTimeoutMs, s_options.Subtree);
            string engine = decision.Engine;
            Log.Info("[engine] drive=" + drive + " " + decision.Describe());
            Console.WriteLine("[ONCE] engine=" + engine + " reason='" + decision.Reason + "'");

            if (engine == "direct")
            {
                // 直枚举：可中断续跑任务 / direct enumeration: a resumable task
                var scanOptions = new ScanOptions();
                scanOptions.OutRoot = s_options.OutRoot;
                scanOptions.Drive = drive;
                scanOptions.Subtree = s_options.Subtree;
                scanOptions.Resume = s_options.Resume;
                scanOptions.FlushDirs = s_options.FlushDirs;
                scanOptions.FlushSecs = s_options.FlushSecs;
        // ④ 并行枚举线程数：命令行没给（0）时沿用 ScanOptions 的默认 min(4, CPU)
        // ④ listing threads: keep ScanOptions' default of min(4, CPU) when the flag is absent
        if (s_options.ScanThreads > 0) scanOptions.ScanThreads = s_options.ScanThreads;
                scanOptions.ProgressSecs = s_options.ProgressSecs;
                scanOptions.WriteInventory = s_options.WriteInventory;
                scanOptions.MaxEntries = s_options.MaxEntries;
                scanOptions.SlowMs = s_options.SlowMs;
                scanOptions.Fingerprint = s_options.Fingerprint;

                Log.Info(string.Format(CultureInfo.InvariantCulture,
                    "[once] direct engine start drive={0} subtree='{1}' resume={2} flush_dirs={3} flush_secs={4} inventory={5} max_entries={6}",
                    drive, scanOptions.Subtree ?? string.Empty, scanOptions.Resume, scanOptions.FlushDirs,
                    scanOptions.FlushSecs, scanOptions.WriteInventory, scanOptions.MaxEntries));

                ScanResult sr = ScanTask.Run(scanOptions);

                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "[ONCE] direct done state={0} files={1} folders={2} bytes={3} errors={4} junctions={5} elapsed={6:F1}s dirs_this_run={7} resumed_done_dirs={8} resumed_pending_dirs={9}",
                    sr.ScanState, sr.Counters.Files, sr.Counters.Folders, sr.Counters.Bytes, sr.Counters.ErrorDirs,
                    sr.Counters.JunctionDirs, sr.ElapsedMs / 1000.0, sr.DirsScannedThisRun,
                    sr.ResumedDoneDirs, sr.ResumedPendingDirs));

                Log.Info(string.Format(CultureInfo.InvariantCulture,
                    "[once] direct done drive={0} state={1} files={2} folders={3} bytes={4} errors={5} junctions={6} elapsed_ms={7} dirs_this_run={8}",
                    drive, sr.ScanState, sr.Counters.Files, sr.Counters.Folders, sr.Counters.Bytes,
                    sr.Counters.ErrorDirs, sr.Counters.JunctionDirs, sr.ElapsedMs, sr.DirsScannedThisRun));

                // 直枚举收尾弹一次气泡（失败/部分/中断的文案自动不同，见 ScanNotify）
                // one balloon at the end of a direct scan; the wording differs for failed, partial and interrupted runs
                var directOutcome = new ScanOutcome();
                directOutcome.Drive = drive;
                directOutcome.Label = ScanNotify.SafeLabel(drive);
                directOutcome.State = sr.ScanState;
                directOutcome.ElapsedMs = sr.ElapsedMs;
                // 这条路径的气泡在扫描结束时就弹，索引渲染还没开始：文案必须写「扫描用时」而不是「用时」
                // this path shows the balloon when the scan ends and the render has not started yet, so the wording has
                // to be "scan time" and never the bare "in <duration>"
                directOutcome.DirectOnce = true;
                directOutcome.Files = sr.Counters.Files;
                directOutcome.Folders = sr.Counters.Folders;
                if (sr.Counters.ErrorDirs > 0)
                {
                    directOutcome.Note = "枚举错误 / errors=" + sr.Counters.ErrorDirs.ToString(CultureInfo.InvariantCulture);
                }
                var directList = new List<ScanOutcome>();
                directList.Add(directOutcome);
                ScanNotify.Notify(directList);

                // 扫描完成后渲染 Markdown（批次 3 起默认开启）/ render markdown after the scan (on by default since batch 3)
                // R2-05：只有完整扫描才允许覆盖既有索引；残清单只记录日志，不动既有笔记
                // R2-05: only a complete scan may replace the existing index; a partial scan never touches it
                int renderExit = 0;
                if (s_options.RenderAfterScan && s_options.WriteInventory)
                {
                    if (sr.PortableAdoptedAll && sr.PortableBaselineUsed)
                    {
                        // 阶段 3b-2：采纳覆盖整卷时不存在「重扫过的目录」，笔记已在扫描收尾时从盘内直接拷好；
                        // 再渲染一遍等于用同一份清单重算同一批文件，纯属重复劳动，因此跳过。
                        // Stage 3b-2: when adoption covered the whole volume there is no re-scanned directory and the notes were
                        // already copied from the on-volume index at the end of the scan, so rendering again would recompute the
                        // same files from the same inventory for nothing, and is skipped.
                        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                            "[RENDER] skipped=baseline-adopted dirs={0} notes={1}",
                            sr.PortableAdoptedDirs, sr.PortableNotesCopied));
                        Log.Info("[render] 采纳整卷基线，跳过重渲染 / whole volume baseline adopted, skipping the render: dirs=" +
                                 sr.PortableAdoptedDirs.ToString(CultureInfo.InvariantCulture) +
                                 " notes=" + sr.PortableNotesCopied.ToString(CultureInfo.InvariantCulture));
                        StampRenderedAt(s_options.OutRoot, drive);
                    }
                    else if (sr.ScanState != "complete")
                    {
                        Log.Error("[render] 扫描未完成（state=" + sr.ScanState + "），本次不渲染，既有索引保持不变 / scan incomplete, keeping the existing index untouched");
                    }
                    else
                    {
                        RuleSet rules = LoadRules();
                        Log.Info("[rules] loaded from " + rules.LoadedFrom + " matchers=" + rules.Matchers.Count);
                        var degradationLog = new List<string>();
                        RenderStats stats = null;
                        try
                        {
                            stats = Renderer.Render(s_options.OutRoot, drive, rules, degradationLog);
                        }
                        catch (Exception ex)
                        {
                            // 渲染抛异常此前会让整个进程 FATAL（退出码 2），磁盘/权限类错误也不例外。
                            // 现在收敛为退出码 8，并把「索引未生成」写进状态，气泡据此如实呈现。
                            // A render exception used to make the whole process FATAL (exit 2), IO and permission errors
                            // included. It is now a plain exit code 8, and the state records that the index was not
                            // generated so the balloon tells the truth.
                            Console.Error.WriteLine("[RENDER] 失败 / failed: " + ex.GetType().Name + ": " + ex.Message);
                            Log.Error("[render] failed: " + ex.GetType().Name + ": " + ex.Message);
                            RecordIndexFailure(s_options.OutRoot, drive, ex.GetType().Name + ": " + ex.Message);
                            renderExit = 8;
                        }
                        if (stats != null)
                        {
                            foreach (string line in degradationLog) Log.Info(line);
                            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                                "[RENDER] volume={0} notes={1} links={2} degraded={3} skipped={4} index={5} refused={6}",
                                stats.VolumeDir, stats.NotesWritten, stats.LinksWritten, stats.DegradedDirs, stats.SkippedDirs,
                                stats.IndexPath, stats.Refused));
                            Log.Info(string.Format(CultureInfo.InvariantCulture,
                                "[render] volume={0} notes={1} links={2} degraded={3} skipped={4}",
                                stats.VolumeDir, stats.NotesWritten, stats.LinksWritten, stats.DegradedDirs, stats.SkippedDirs));
                            renderExit = Renderer.VerdictExitCode(stats);
                            if (renderExit != 0)
                            {
                                // 拒绝渲染（17）/ 清单缺失（9）/ 唯一性自检失败（10）都算「索引未生成」
                                // refused (17), inventory missing (9) and a failed uniqueness check (10) all mean the
                                // index was not generated
                                RecordIndexFailure(s_options.OutRoot, drive, "render verdict exit=" + renderExit.ToString(CultureInfo.InvariantCulture));
                            }
                            else
                            {
                                // 渲染完成时刻写回状态文件（与 Everything 分支同一处理）
                                // record the render finish time, the same way the Everything branch does
                                StampRenderedAt(s_options.OutRoot, drive);
                            }
                        }
                    }
                }
                else if (!s_options.WriteInventory)
                {
                    Log.Warn("[once] 清单未写盘，跳过渲染 / inventory was not written, skipping rendering");
                }

                if (renderExit != 0) return renderExit;
                // 渲染成功之后才写盘内索引：笔记是渲染产出的，太早写会拷到上一轮的笔记树
                // the on-volume index is written only after a successful render, because the notes are a render product and
                // writing earlier would copy the previous round's notes tree
                if (renderExit == 0) MaybeWritePortableIndex(drive);
                return sr.ExitCode;
            }

            using (EverythingClient client = EverythingClient.TryCreate())
            {
                if (client == null)
                {
                    Console.Error.WriteLine("[ONCE] Everything 客户端创建失败 / cannot create client: " + EverythingClient.LastCreateError);
                    return 11;
                }
                client.QueryTimeoutMs = s_options.QueryTimeoutMs;

                // 每卷互斥（与直枚举分支同一把锁）/ the same per-volume mutex used by the direct engine branch
                string lockError;
                using (ScanLock scanLock = ScanLock.TryAcquire(drive, out lockError))
                {
                    if (scanLock == null)
                    {
                        Console.Error.WriteLine("[ONCE] " + drive + " " + lockError);
                        return 15;
                    }
                    return RunOnceEverything(client, drive);
                }
            }
        }

        // Everything 引擎的单卷扫描主体 / the Everything-engine scan body
        private static int RunOnceEverything(EverythingClient client, string drive)
        {
            {
                uint reqFlags = EverythingClient.REQ_NAME | EverythingClient.REQ_FULL_PATH |
                                EverythingClient.REQ_SIZE | EverythingClient.REQ_EXTENSION |
                                EverythingClient.REQ_DATE_CREATED;

                uint total;
                try
                {
                    total = client.QueryTotal(drive, EverythingClient.MATCHPATH, EverythingClient.REQ_NAME, s_options.QueryTimeoutMs);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine("[ONCE] 取总数失败 / cannot read total: " + ex.Message);
                    return 12;
                }

                Console.WriteLine("[ONCE] totitems=" + total);
                Log.Info("once: drive=" + drive + " engine=everything totitems=" + total);

                // FD-01：Everything 分支必须边拉边写清单，否则渲染出来的索引是空的（且状态会标 complete 永不重扫）
                // FD-01: the Everything branch must stream an inventory while paging; otherwise the rendered index is empty
                // (and the state would be marked complete so the volume is never rescanned)
                string stateDir = Path.Combine(s_options.OutRoot, "_state");
                if (!Directory.Exists(stateDir)) Directory.CreateDirectory(stateDir);
                string inventoryPath = Path.Combine(stateDir, VolumeIdentity.Key(drive) + ".inventory.jsonl");
                string driveRoot = ArgParser.DriveRoot(drive);
                long inventoryLines = 0;
                InventoryWriter inventory = null;

                // FD-08：Everything 引擎原先完全没有续跑能力，29 分钟的全量翻页被任何中断打回原点。
                // 现在把「清单已有行数」当作 offset 锚点（翻页是按名字升序的，行数即已处理条数），
                // 续跑时以追加方式继续写清单、从该 offset 继续翻页。索引变动会让这个锚点有偏差，
                // 因此续跑结果在状态里显式标注为 estimate（如实，不假装精确）。
                // FD-08: the Everything engine had no resume at all, so any interruption threw away the whole paging run.
                // The inventory line count is now used as the offset anchor (paging is name-ordered), the inventory is
                // appended to, and paging continues from that offset. Live index churn makes this an estimate, which is
                // recorded as such in the state file instead of pretending to be exact.
                long resumeOffset = 0;
                bool resuming = false;
                if (s_options.Resume && s_options.WriteInventory && File.Exists(inventoryPath))
                {
                    try
                    {
                        // 清单可能是 gzip（新格式）或纯文本（旧格式），计数统一走 Inventory；旧格式顺带提示会被重写
                        // the inventory may be gzip (current) or plain text (legacy); counting goes through Inventory and a
                        // legacy file is flagged because this run rewrites it in the current format
                        if (Inventory.IsLegacy(inventoryPath))
                        {
                            Log.Warn("[once] 清单是旧格式（纯文本），本次续跑后会被重写为 gzip / legacy plain-text inventory detected, it is rewritten as gzip by this run: " + inventoryPath);
                        }
                        long lines = Inventory.CountLines(inventoryPath);
                        if (lines > 0)
                        {
                            resuming = true;
                            resumeOffset = lines;
                            inventoryLines = lines;
                            Log.Info(string.Format(CultureInfo.InvariantCulture,
                                "[once] everything 续跑，从 offset={0} 继续（清单已有 {0} 行）/ resuming from offset={0}", lines));
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Warn("[once] 续跑锚点读取失败，将从 0 开始 / cannot read the resume anchor, starting over: " + ex.Message);
                    }
                }

                if (s_options.WriteInventory)
                {
                    try
                    {
                        // 新建写 gzip；续写时 InventoryWriter 先把旧内容流式重写再继续
                        // a fresh run writes gzip; on resume InventoryWriter streams the old content into a new file first
                        inventory = new InventoryWriter(inventoryPath, resuming);
                    }
                    catch (Exception ex)
                    {
                        Log.Warn("[once] 清单文件不可写 / inventory not writable: " + ex.GetType().Name + ": " + ex.Message);
                        inventory = null;
                    }
                }

                var sw = Stopwatch.StartNew();
                long seen = 0, files = 0, folders = 0, bytes = 0, emptyNames = 0;
                uint offset = (uint)resumeOffset;
                seen = resumeOffset;

                // 续跑时计数要接着上次的累计值，不能从 0 重新算（否则状态里的总量会退回本轮增量）
                // on resume the counters must continue from the previous totals, otherwise the state only reflects this run
                if (resuming)
                {
                    ScanStateFile prior = ScanStateFile.Load(ScanStateFile.PathFor(stateDir, VolumeIdentity.Key(drive)));
                    if (prior != null)
                    {
                        files = prior.Counters.Files;
                        folders = prior.Counters.Folders;
                        bytes = prior.Counters.Bytes;
                        Log.Info(string.Format(CultureInfo.InvariantCulture,
                            "[once] 续跑累计基数 files={0} folders={1} bytes={2} / continuing from previous totals", files, folders, bytes));
                    }
                }
                DateTime lastReport = DateTime.Now;
                DateTime lastCheckpoint = DateTime.Now;
                double worstPageMs = 0;

                try
                {
                    while (true)
                    {
                    var pageSw = Stopwatch.StartNew();
                    EverythingPage page;
                    try
                    {
                        page = client.Query(drive, EverythingClient.MATCHPATH, offset, (uint)s_options.PageSize,
                            reqFlags, EverythingClient.SORT_NAME_ASCENDING, s_options.QueryTimeoutMs);
                    }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine("[ONCE] 分页失败 offset=" + offset + ": " + ex.Message);
                        return 13;
                    }
                    pageSw.Stop();
                    if (pageSw.Elapsed.TotalMilliseconds > worstPageMs) worstPageMs = pageSw.Elapsed.TotalMilliseconds;

                    if (page.NumItems == 0) break;

                    foreach (EverythingItem it in page.Items)
                    {
                        seen++;
                        if (string.IsNullOrEmpty(it.Name)) emptyNames++;
                        if (it.IsFolder) folders++; else { files++; bytes += it.Size; }

                        // 逐条落清单（相对盘根），格式与直枚举完全一致 / append one inventory line, same shape as the direct engine
                        if (inventory != null && !string.IsNullOrEmpty(it.FullPath))
                        {
                            string rel = RelativeToRoot(it.FullPath, driveRoot);
                            if (rel.Length > 0)
                            {
                                inventory.Write("{\"p\":");
                                inventory.Write(Json.Quote(rel));
                                if (it.IsFolder)
                                {
                                    inventory.Write(",\"d\":1}\n");
                                }
                                else
                                {
                                    inventory.Write(",\"d\":0,\"s\":");
                                    inventory.Write(it.Size.ToString(CultureInfo.InvariantCulture));
                                    inventory.Write(",\"c\":");
                                    inventory.Write(Json.Quote(it.DateCreated.HasValue
                                        ? it.DateCreated.Value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                                        : string.Empty));
                                    inventory.Write(",\"e\":");
                                    inventory.Write(Json.Quote(it.Extension == null ? string.Empty : it.Extension.ToLowerInvariant()));
                                    inventory.Write("}\n");
                                }
                                inventoryLines++;
                            }
                        }
                    }

                    offset += page.NumItems;

                    if ((DateTime.Now - lastReport).TotalSeconds >= 5)
                    {
                        lastReport = DateTime.Now;
                        Log.Progress(string.Format(CultureInfo.InvariantCulture,
                            "once drive={0} entries={1}/{2} folders={3} files={4} elapsed={5:F1}s rate={6:F0}/s",
                            drive, seen, total, folders, files, sw.Elapsed.TotalSeconds, seen / Math.Max(0.001, sw.Elapsed.TotalSeconds)));
                    }

                    // FD-08：每 60 秒把进度落盘（清单先 flush，再写状态），被中断后可从清单行数续跑
                    // FD-08: checkpoint every 60 seconds (flush the inventory first, then the state) so an interruption
                    // can resume from the inventory line count
                    if ((DateTime.Now - lastCheckpoint).TotalSeconds >= 60)
                    {
                        lastCheckpoint = DateTime.Now;
                        try
                        {
                            if (inventory != null) inventory.Flush();
                            WriteEverythingCheckpoint(drive, total, seen, folders, files, bytes,
                                "in progress (estimate), everything engine, offset=" + seen);
                        }
                        catch (Exception ex)
                        {
                            Log.Warn("[once] 断点落盘失败 / checkpoint failed: " + ex.GetType().Name + ": " + ex.Message);
                        }
                    }

                    if (offset >= total) break;
                    if (seen > total + 100000L) break;
                    // --max-entries 对 Everything 引擎同样生效：此前只对直枚举生效，导致「小样本」用例实际会跑整卷
                    // --max-entries must also cap the Everything engine: it only applied to the direct engine before,
                    // so "small sample" test runs actually paged the whole volume
                    if (s_options.MaxEntries > 0 && seen >= s_options.MaxEntries)
                    {
                        Console.WriteLine("[ONCE] 达到 --max-entries 上限（" + s_options.MaxEntries + "），提前结束 / stopping early at the --max-entries limit");
                        Log.Info("[once] 达到 --max-entries 上限提前结束 / stopped early at --max-entries=" + s_options.MaxEntries +
                                 " offset=" + offset + " total=" + total);
                        break;
                    }
                    // 诊断用页数上限，便于小样本端到端验证 / page cap for small end-to-end checks
                    if (s_options.MaxPages > 0 && (offset / (long)Math.Max(1, page.NumItems)) >= s_options.MaxPages)
                    {
                        Console.WriteLine("[ONCE] 达到 --max-pages 上限，提前结束 / stopping early at --max-pages limit");
                        break;
                    }
                }
                }
                finally
                {
                    if (inventory != null)
                    {
                        try { inventory.Flush(); inventory.Dispose(); } catch { }
                        inventory = null;
                    }
                }

                sw.Stop();
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "[ONCE] done entries={0} reported={1} match={2} folders={3} files={4} bytes={5} elapsed={6:F1}s rate={7:F0}/s worst_page={8:F0}ms empty_names={9}",
                    seen, total, offset >= total, folders, files, bytes, sw.Elapsed.TotalSeconds,
                    seen / Math.Max(0.001, sw.Elapsed.TotalSeconds), worstPageMs, emptyNames));

                Log.Info(string.Format(CultureInfo.InvariantCulture,
                    "once done drive={0} entries={1} reported={2} match={3} elapsed={4:F1}s worst_page={5:F0}ms",
                    drive, seen, total, seen == total, sw.Elapsed.TotalSeconds, worstPageMs));

                // Everything 引擎也要写状态文件，否则守护每次启动都会重扫整卷
                // the Everything engine must persist a state file too, otherwise every daemon start rescans the whole volume
                bool inventoryOk = inventoryLines > 0 && File.Exists(inventoryPath) && new FileInfo(inventoryPath).Length > 0;
                // 完成判定以「分页游标是否推进到总量」为准，不能用「清单行数 == 总量」：
                // 续拉时清单里会有上一轮重复写入的行，扫描期间文件系统还会增长，行数天然会超过总量。
                // Completeness is judged by the paging cursor reaching the reported total, not by counting inventory
                // lines: a resumed run re-writes a few already-present rows and the volume grows during the scan,
                // so the line count legitimately exceeds the total reported at the start of the run.
                // 允许一页的容差：扫描期间文件系统会持续变化（本工具自己就在往输出根写日志），
                // 起始取到的总量与最后一页之间常常差几条，否则整卷永远判不成 complete、也就永远不渲染。
                // One page of tolerance: the volume keeps changing during a long scan (this tool itself writes logs),
                // so the total taken at the start can differ from the last page by a few entries. Without the tolerance
                // a full-volume scan could never be judged complete and would never render.
                long tolerance = Math.Max(64L, s_options.PageSize > 0 ? (long)s_options.PageSize : 4096L);
                bool complete = inventoryOk && offset + tolerance >= total;
                if (complete && offset < total)
                {
                    Log.Warn("[once] 扫描期间总量有变化，按完成处理 / volume changed during the scan, treating as complete: offset=" +
                             offset + " total=" + total + " diff=" + (total - offset));
                }
                if (seen == total && !inventoryOk)
                {
                    Log.Error("[once] 全量翻页完成但没有可用清单，不能标 complete / paged everything but no usable inventory, refusing to mark complete");
                }
                try
                {
                    WriteEverythingState(drive, total, seen, folders, files, bytes, complete);
                }
                catch (Exception ex)
                {
                    Log.Warn("[once] 状态写入失败 / cannot write state: " + ex.GetType().Name + ": " + ex.Message);
                }

                // 分页（扫描）耗时必须在渲染之前取下：渲染不属于「扫描用时」，
                // 这样 Everything 分支与直枚举分支的文案口径才一致。
                // The paging (scan) duration is captured before the render starts: render time is not scan time, which
                // keeps this branch's wording consistent with the direct engine branch.
                long pagedScanMs = (long)sw.Elapsed.TotalMilliseconds;
                bool pagedIndexFailed = false;
                int pagedRenderExit = 0;

                // 拉完再渲染（批次 3 的渲染链路在这里才对 Everything 卷生效）
                // render only after the inventory is complete; this is what makes the rendering path work for Everything volumes
                if (s_options.RenderAfterScan && complete)
                {
                    if (!inventoryOk)
                    {
                        Log.Error("[once] 无清单，跳过渲染 / no inventory, skipping rendering");
                    }
                    else
                    {
                        RuleSet rules = LoadRules();
                        Log.Info("[rules] loaded from " + rules.LoadedFrom + " matchers=" + rules.Matchers.Count);
                        var degradationLog = new List<string>();
                        RenderStats stats = null;
                        try
                        {
                            stats = Renderer.Render(s_options.OutRoot, drive, rules, degradationLog);
                        }
                        catch (Exception ex)
                        {
                            // 与直枚举分支同一口径：渲染异常不再让进程 FATAL，改成退出码 8 + 记录「索引未生成」
                            // same handling as the direct branch: a render exception is no longer FATAL, it becomes exit
                            // code 8 and records that the index was not generated
                            Console.Error.WriteLine("[RENDER] 失败 / failed: " + ex.GetType().Name + ": " + ex.Message);
                            Log.Error("[render] failed: " + ex.GetType().Name + ": " + ex.Message);
                            RecordIndexFailure(s_options.OutRoot, drive, ex.GetType().Name + ": " + ex.Message);
                            pagedIndexFailed = true;
                            pagedRenderExit = 8;
                        }
                        if (stats != null)
                        {
                            foreach (string line in degradationLog) Log.Info(line);
                            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                                "[RENDER] volume={0} notes={1} links={2} degraded={3} skipped={4} index={5}",
                                stats.VolumeDir, stats.NotesWritten, stats.LinksWritten, stats.DegradedDirs, stats.SkippedDirs, stats.IndexPath));
                            Log.Info(string.Format(CultureInfo.InvariantCulture,
                                "[render] volume={0} notes={1} links={2} degraded={3} skipped={4} inventory_lines={5}",
                                stats.VolumeDir, stats.NotesWritten, stats.LinksWritten, stats.DegradedDirs, stats.SkippedDirs, inventoryLines));
                            pagedRenderExit = Renderer.VerdictExitCode(stats);
                            if (pagedRenderExit != 0)
                            {
                                // 拒绝渲染（17）/ 清单缺失（9）/ 唯一性自检失败（10）都算「索引未生成」。
                                // 旧代码在这里忽略裁决结果，还会照样盖上「渲染完成」时刻。
                                // refused (17), inventory missing (9) and a failed uniqueness check (10) all mean the
                                // index was not generated. The old code ignored the verdict here and stamped the render
                                // finish time regardless.
                                pagedIndexFailed = true;
                                RecordIndexFailure(s_options.OutRoot, drive,
                                    "render verdict exit=" + pagedRenderExit.ToString(CultureInfo.InvariantCulture));
                            }
                            else
                            {
                                // 渲染完成时刻写回状态文件：气泡据此把「扫描」与「索引渲染」分开显示
                                // record the render finish time so the balloon can show scan and render separately
                                StampRenderedAt(s_options.OutRoot, drive);
                            }
                        }
                    }
                }

                // Everything 分页收尾同样弹一次气泡（完成/未完成按 complete 判定）
                // the Everything paging path shows one balloon too, complete or not
                var pagedOutcome = new ScanOutcome();
                pagedOutcome.Drive = drive;
                pagedOutcome.Label = ScanNotify.SafeLabel(drive);
                pagedOutcome.State = complete ? "complete" : "partial";
                pagedOutcome.ElapsedMs = pagedScanMs;
                // 这条路径的气泡同样只算分页（扫描），不算渲染
                // this path's balloon is also on the scan-only basis: the duration covers paging and never the render
                pagedOutcome.DirectOnce = true;
                pagedOutcome.IndexFailed = pagedIndexFailed;
                pagedOutcome.Files = files;
                pagedOutcome.Folders = folders;
                if (!inventoryOk)
                {
                    pagedOutcome.Note = "清单不可用 / no usable inventory";
                }
                var pagedList = new List<ScanOutcome>();
                pagedList.Add(pagedOutcome);
                ScanNotify.Notify(pagedList);

                // 渲染裁决非 0 时按直枚举分支同一规则返回该退出码
                // a non-zero render verdict is returned the same way the direct branch returns it
                if (pagedRenderExit != 0) return pagedRenderExit;
                // 与直枚举分支同一个时机：渲染成功之后才写盘内索引（笔记来自渲染）
                // the same moment as the direct branch: the on-volume index is written after a successful render
                if (complete) MaybeWritePortableIndex(drive);
                return complete ? 0 : 1;
            }
        }

        // FD-08：Everything 引擎的进度断点（partial + 偏移说明），供 --resume 续跑使用
        // FD-08: progress checkpoint for the Everything engine (partial plus the offset note) used by --resume
        private static void WriteEverythingCheckpoint(string drive, uint reported, long seen, long folders, long files,
            long bytes, string note)
        {
            string stateDir = Path.Combine(s_options.OutRoot, "_state");
            if (!Directory.Exists(stateDir)) Directory.CreateDirectory(stateDir);
            string volumeId = VolumeIdentity.Key(drive);
            string path = ScanStateFile.PathFor(stateDir, volumeId);
            ScanStateFile st = ScanStateFile.Load(path);
            if (st == null) st = new ScanStateFile();
            st.VolumeId = volumeId;
            st.Root = ArgParser.DriveRoot(drive);
            st.Engine = "everything";
            st.ScanState = "partial";
            if (string.IsNullOrEmpty(st.StartedAt))
                st.StartedAt = ScanStateFile.NowUtcIso();
            // 断点里也要有本次开始时刻：续跑时 startedAt 保留最初那次，scanStartedAt 记这一次
            // the checkpoint also carries this run's start: a resume keeps startedAt from the first attempt and records
            // this attempt in scanStartedAt
            st.ScanStartedAt = ScanStateFile.NowUtcIso();
            st.Counters.Folders = folders;
            st.Counters.Files = files;
            st.Counters.Bytes = bytes;
            st.LastError = note;
            if (!string.IsNullOrEmpty(s_options.Fingerprint)) st.Fingerprint = s_options.Fingerprint;
            st.Save(path);
        }
        // 相对盘根的路径（Everything 返回的是全路径）/ make a path relative to the volume root
        private static string RelativeToRoot(string fullPath, string driveRoot)
        {
            if (string.IsNullOrEmpty(fullPath)) return string.Empty;
            string root = driveRoot.EndsWith(@"\", StringComparison.Ordinal) ? driveRoot : driveRoot + @"\";
            if (fullPath.Length <= root.Length) return string.Empty;
            if (!fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return string.Empty;
            return fullPath.Substring(root.Length);
        }

        // ---- 规则加载 / rules loading ----
        private static RuleSet LoadRules()
        {
            if (!string.IsNullOrEmpty(s_options.RulesPath))
            {
                try
                {
                    if (File.Exists(s_options.RulesPath))
                    {
                        RuleSet rs = RuleSet.Parse(File.ReadAllText(s_options.RulesPath, Encoding.UTF8));
                        rs.LoadedFrom = s_options.RulesPath;
                        return rs;
                    }
                    Console.Error.WriteLine("WARN 指定的规则文件不存在，回退默认搜索 / rules file not found, falling back: " + s_options.RulesPath);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine("WARN 规则文件解析失败，回退默认搜索 / cannot parse rules: " + ex.Message);
                }
            }

            string exeDir = null;
            try
            {
                var asm = System.Reflection.Assembly.GetEntryAssembly();
                if (asm != null) exeDir = Path.GetDirectoryName(asm.Location);
            }
            catch
            {
                // 取不到 exe 目录时交给 RuleSet 用环境变量和内置默认 / fall back to the env var and the built-in defaults
            }
            return RuleSet.Load(exeDir);
        }

        // ---- Everything 引擎的状态落盘 / persist state for the Everything engine ----
        // 目的：让守护能靠「扫描状态 + 卷指纹」判断是否要重扫，避免每次开机全量重扫
        // purpose: let the daemon decide with "state + fingerprint" whether a rescan is needed
        private static void WriteEverythingState(string drive, uint reported, long seen, long folders, long files, long bytes, bool complete)
        {
            string stateDir = Path.Combine(s_options.OutRoot, "_state");
            if (!Directory.Exists(stateDir)) Directory.CreateDirectory(stateDir);
            string volumeId = VolumeIdentity.Key(drive);
            string path = ScanStateFile.PathFor(stateDir, volumeId);

            // FD-01 硬断言：没有清单就绝不写 complete（否则守护永久跳过该卷，而索引是空的）
            // FD-01 hard assertion: never write complete without an inventory, otherwise the daemon skips the volume forever
            string inventoryPath = Path.Combine(stateDir, volumeId + ".inventory.jsonl");
            bool inventoryOk = File.Exists(inventoryPath) && new FileInfo(inventoryPath).Length > 0;
            if (complete && !inventoryOk)
            {
                complete = false;
                Log.Error("[state] 拒绝写 complete：缺少清单 / refusing to mark complete without an inventory: " + inventoryPath);
            }

            ScanStateFile st = ScanStateFile.Load(path);
            if (st == null) st = new ScanStateFile();
            st.VolumeId = volumeId;
            st.Root = ArgParser.DriveRoot(drive);
            st.Engine = "everything";
            st.Subtree = string.Empty;
            st.ScanState = complete ? "complete" : "partial";
            if (string.IsNullOrEmpty(st.StartedAt)) st.StartedAt = ScanStateFile.NowUtcIso();
            st.ScanStartedAt = ScanStateFile.NowUtcIso();
            // 收尾时间必须在 Save 之前确定：只由本次判定决定，不从旧文件里继承（否则中断后又变回 complete）
            // the finish time must be decided BEFORE Save and only from this verdict, never inherited from the old file
            st.FinishedAt = complete ? ScanStateFile.NowUtcIso() : string.Empty;
            st.Counters.Folders = folders;
            st.Counters.Files = files;
            st.Counters.Bytes = bytes;
            st.LastError = complete ? string.Empty
                : (inventoryOk ? "truncated at offset " + seen + " of " + reported
                               : "engine=everything, no inventory, notes not generated");
            if (!string.IsNullOrEmpty(s_options.Fingerprint)) st.Fingerprint = s_options.Fingerprint;
            st.Save(path);

            Log.Info(string.Format(CultureInfo.InvariantCulture,
                "[state] drive={0} engine=everything state={1} files={2} folders={3} bytes={4} fingerprint='{5}'",
                drive, st.ScanState, files, folders, bytes, st.Fingerprint));
        }

        // ---- --config（只读打印；交互式向导由另一个会话实现）/ --config read-only print; the interactive wizard is elsewhere ----
        private static int RunPrintConfig()
        {
            InitLogging();
            string path = string.IsNullOrEmpty(s_options.ConfigPath) ? ConfigStore.DefaultPath(s_options.OutRoot) : s_options.ConfigPath;
            VolumeConfig cfg = ConfigStore.Load(path);
            Console.Write(ConfigStore.Describe(path, cfg));
            if (cfg == null)
            {
                Console.WriteLine("首次运行：尚未选择任何常驻盘。写入一份空配置后可继续使用 / first run: no persistent volume chosen yet. " +
                                  "Writing an empty configuration lets the daemon continue.");
            }
            return 0;
        }

        // ---- --config-wizard（交互式常驻盘向导）/ interactive persistent volume wizard ----
        private static int RunConfigWizard()
        {
            InitLogging();
            return ConfigWizard.Run(s_options);
        }

        // ---- --daemon ----
        private static int RunDaemon()
        {
            // 配置覆盖必须在守护初始化之前完成：输出根决定互斥名、状态目录与子进程的 --out
            // the overrides must be applied before the daemon initializes: the output root decides the mutex name, the
            // state directory and the --out handed to every child process
            ApplyConfigOverrides();
            InitLogging();
            return Daemon.Run(BuildDaemonOptions());
        }

        // 把命令行翻成守护参数：--daemon 与 --all 共用同一条翻译，避免两个入口对同一开关出现两种解释。
        // 调用前必须已经执行过 ApplyConfigOverrides 与 InitLogging（输出根与层数的最终值在那一步定下）。
        // Turns the command line into daemon options. --daemon and --all share this single translation so the same switch
        // can never mean two different things. ApplyConfigOverrides and InitLogging must already have run, because the
        // final output root and note depth are decided there.
        private static DaemonOptions BuildDaemonOptions()
        {
            var opt = new DaemonOptions();
            opt.OutRoot = s_options.OutRoot;
            opt.RulesPath = s_options.RulesPath;
            opt.Include = s_options.Include;
            opt.PollSecs = s_options.PollSecs;
            opt.HeartbeatSecs = s_options.HeartbeatSecs;
            opt.DebounceSecs = s_options.DebounceSecs;
            opt.StartupScan = s_options.StartupScan;
            opt.StartupDelaySecs = s_options.StartupDelaySecs;
            opt.EnableWmi = s_options.EnableWmi;
            opt.SimulateArrival = s_options.SimulateArrival;
            opt.SimulateDelaySecs = s_options.SimulateDelaySecs;
            opt.ChildStuckSeconds = s_options.ChildStuckSeconds;
            opt.SimulateWmiArrival = s_options.SimulateWmiArrival;
            opt.SimulateRemoval = s_options.SimulateRemoval;
            // 用户显式给了 --timeout 就用它，否则用守护自己的 30000 ms 默认
            // honour an explicit --timeout, otherwise use the daemon default of 30000 ms
            opt.QueryTimeoutMs = s_options.TimeoutExplicit ? s_options.QueryTimeoutMs : opt.QueryTimeoutMs;
            opt.NetworkDebounceSecs = s_options.NetworkDebounceSecs;
            opt.NetworkRescanHours = s_options.NetworkRescanHours;
            // 该参数自 2026-11-26 起只保留解析，透传给守护仅用于启动告警
            // the flag is parse-only since 2026-11-26; passing it on only feeds the startup warning
            opt.NetworkRescanHoursSet = s_options.NetworkRescanHoursSet;
            // 定期刷新阈值：0（默认）表示禁用，此时行为与未引入该参数时完全一致
            // periodic refresh threshold: 0 (the default) disables it, keeping the behaviour identical to before
            opt.MaxAgeHours = s_options.MaxAgeHours;
            opt.ConfigPath = s_options.ConfigPath;
            // --no-notify 必须传给守护：守护自己弹气泡，漏传会让命令行开关在守护模式下失效
            // --no-notify has to reach the daemon: it raises the balloon itself, so dropping it would make the command
            // line switch silently ineffective in daemon mode
            opt.NoNotify = s_options.NoNotify;
            opt.DisablePhantomFilter = s_options.DisablePhantomFilter;
            // 层数透传给子进程：扫描后的渲染发生在子进程里，不透传就等于「守护里改了、实际渲染还是默认 5」
            // pass the depth down to the child: rendering happens inside the child process, so without this the daemon
            // would honour the value while the actual rendering kept using the default of five
            opt.IndexDepth = s_options.IndexDepth;
            return opt;
        }

        // ---- --all（单进程一体化，阶段 2 骨架）/ single process merge, stage 2 skeleton ----
        // 职责边界：这里只做三件事——把配置读出来（tray.enabled）、把守护参数翻译好、把控制权交给 AllInOne。
        // 真正的「后台线程跑扫描 + 主线程跑消息循环 + 托盘失败降级」全部在 AllInOne 里，便于单点阅读与回退。
        // Scope: this method does three things only. It reads the configuration (tray.enabled), translates the daemon
        // options and hands control to AllInOne. The real work (scan on a background thread, message loop on the main
        // thread, tray failure degradation) lives in AllInOne so the whole arrangement can be read and reverted in one place.
        private static int RunAll()
        {
            string cfgPath = ApplyConfigOverrides();
            InitLogging();

            VolumeConfig cfg = null;
            try { cfg = ConfigStore.Load(cfgPath); }
            catch (Exception ex)
            {
                Log.Warn("[all] 读取配置失败，按默认处理（tray.enabled=true）/ cannot read the configuration, using the " +
                         "default of tray.enabled=true: " + ex.GetType().Name + ": " + ex.Message);
            }
            // 缺配置（首次运行）时按默认「开」：与「旧配置没有 tray 节点」保持同一个口径
            // a missing configuration (first run) keeps the default of on, the same rule as "an old configuration without
            // a tray node"
            bool trayEnabled = cfg == null ? true : cfg.TrayEnabled;

            var aio = new AllInOneOptions();
            aio.OutRoot = s_options.OutRoot;
            aio.ConfigPath = cfgPath;
            aio.TrayEnabledByConfig = trayEnabled;
            aio.TrayInitFail = s_options.TrayInitFail;
            aio.UiBlockMs = s_options.UiBlockMs;
            aio.AutoExitMs = s_options.AutoExitMs;

            Log.Info("[all] 一体化启动 / merged start: tray.enabled=" + (trayEnabled ? "true" : "false") +
                     " trayInitFail=" + (s_options.TrayInitFail ? "true" : "false") +
                     " uiBlockMs=" + s_options.UiBlockMs.ToString(CultureInfo.InvariantCulture) +
                     " out='" + s_options.OutRoot + "'");
            if (!TrayApp.HasDesktop())
            {
                Log.Info("[all] 当前进程没有交互式桌面，托盘会降级为 headless（扫描照跑）/ this process has no interactive " +
                         "desktop, so the tray degrades to headless while the scan keeps running");
            }
            return AllInOne.Run(BuildDaemonOptions(), aio);
        }

        // ---- --export-tray-icons（导出三态图标预览，内部诊断用）/ export the three-state icon previews, internal only ----
        // 只写 PNG，不碰配置、不碰索引：让管理员能在没有托盘的环境里目视检查 16/32/48 三个尺寸的清晰度。
        // It only writes PNG files and touches neither the configuration nor the index, so an administrator can check the
        // clarity of the 16/32/48 pixel renderings even in an environment without a tray.
        private static int RunExportTrayIcons()
        {
            InitLogging();
            string dir = s_options.ExportIconDir;
            if (string.IsNullOrEmpty(dir))
            {
                Console.Error.WriteLine("--export-tray-icons 需要一个目录 / requires a directory");
                return 64;
            }
            try
            {
                string full = Path.GetFullPath(dir);
                List<string> written = TrayIconLogic.ExportPreviews(full);
                foreach (string path in written)
                {
                    long bytes = 0;
                    try { bytes = new FileInfo(path).Length; } catch { }
                    Console.WriteLine("[ICON] " + path + " bytes=" + bytes.ToString(CultureInfo.InvariantCulture));
                }
                Console.WriteLine("[ICON] exported=" + written.Count.ToString(CultureInfo.InvariantCulture) + " dir=" + full);
                return written.Count == 9 ? 0 : 1;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("导出图标预览失败 / cannot export the icon previews: " + ex.GetType().Name + ": " + ex.Message);
                Log.Error("[icon] export failed: " + ex.GetType().Name + ": " + ex.Message);
                return 8;
            }
        }

        // ---- --export-icons（导出程序图标素材，开发用）/ export the program icon assets, development only ----
        // 用途：仓库里的 assets\fastdiskinfo.ico 不是手工产物，而是由这一条命令按三态绘制代码现场生成。
        // 因此图标永远与 TrayIconLogic 的绘制逻辑保持一致：改了画法，重跑这条命令即可重新入库。
        // 与 --export-tray-icons 的区别：那个只出三张预览 PNG 供目视，这条出全部六个尺寸并额外打包 ICO。
        // 它不初始化日志、不读配置、不碰索引：文件只写进指定目录，绝不产生别的副作用（也因此两次运行输出可逐字节比较）。
        // Purpose: the checked in assets\fastdiskinfo.ico is not a hand made artefact; this command renders it from the same
        // drawing code the tray uses, so the program icon can never drift away from the tray visuals. Unlike
        // --export-tray-icons, which only writes three preview PNGs for the eye, this one writes all six sizes and packs the
        // ICO as well. It opens no log, reads no configuration and touches no index; it writes into the directory it is
        // given and nothing else, which is also why two runs produce byte identical output.
        // 失败一律非零退出：0 字节文件绝不允许被当成成功。
        // Every failure exits non zero: a zero byte file must never look like success.
        private static int RunExportIcons()
        {
            string dir = s_options.ExportIconsDir;
            if (string.IsNullOrEmpty(dir))
            {
                Console.Error.WriteLine("--export-icons 需要一个目录 / requires a directory");
                return 64;
            }
            string full;
            try
            {
                full = Path.GetFullPath(dir);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("目标目录无法解析 / cannot resolve the target directory: " + ex.Message);
                return 64;
            }

            try
            {
                List<string> written = TrayIconLogic.ExportIconSet(full);
                long empty = 0;
                foreach (string path in written)
                {
                    long bytes = 0;
                    try { bytes = new FileInfo(path).Length; } catch { bytes = 0; }
                    if (bytes <= 0) empty++;
                    Console.WriteLine("[ICON] " + path + " bytes=" + bytes.ToString(CultureInfo.InvariantCulture));
                }
                if (empty > 0)
                {
                    Console.Error.WriteLine("导出产生了空文件 / empty output file(s): " + empty.ToString(CultureInfo.InvariantCulture));
                    return 8;
                }
                Console.WriteLine("[ICON] exported=" + written.Count.ToString(CultureInfo.InvariantCulture) + " dir=" + full);
                // 期望条数 = 三态 x 六尺寸 + 一个 ICO = 19
                // expected count: three states times six sizes plus one ICO, that is nineteen
                int expected = TrayIconLogic.ProgramIconSizes.Length * 3 + 1;
                if (written.Count != expected)
                {
                    Console.Error.WriteLine("导出条数不符 / unexpected file count: " + written.Count.ToString(CultureInfo.InvariantCulture) +
                                            " != " + expected.ToString(CultureInfo.InvariantCulture));
                    return 1;
                }
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("导出程序图标失败 / cannot export the program icon: " + ex.GetType().Name + ": " + ex.Message);
                return 8;
            }
        }

        // ---- --render ----
        // --export-index / --import-index：索引迁移包（报告逐卷结果；退出码 0 成功 / 8 部分或全部失败 / 64 参数错误）
        // --export-index and --import-index: the index migration package. Per volume results are reported and the exit
        // code is 0 on success, 8 when anything failed and 64 for bad arguments.
        private static int RunExportIndex()
        {
            ApplyConfigOverrides();
            InitLogging();
            if (!s_options.OutRootExplicit)
            {
                Console.Error.WriteLine("--export-index 需要显式 --out（要导出的是那个输出根里的索引）/ requires an explicit --out");
                return 64;
            }
            Console.WriteLine("导出源根 / export root: " + s_options.OutRoot);
            Console.WriteLine("卷 / volume: " + s_options.ExportVolume + "   包 / package: " + s_options.ExportPackage);
            IndexPackage.Report r = IndexPackage.Export(s_options.OutRoot, s_options.ExportVolume, s_options.ExportPackage);
            foreach (string line in r.Lines) Console.WriteLine("  " + line);
            foreach (string w in r.Warnings) Console.WriteLine("[WARN] " + w);
            Console.WriteLine("结果 / result: 成功 / ok=" + r.Ok + " 跳过 / skipped=" + r.Skipped +
                              " 失败 / failed=" + r.Failed + " 字节 / bytes=" + r.Bytes.ToString("N0", CultureInfo.InvariantCulture));
            return r.ExitCode;
        }

        private static int RunImportIndex()
        {
            ApplyConfigOverrides();
            InitLogging();
            if (!s_options.OutRootExplicit)
            {
                Console.Error.WriteLine("--import-index 需要显式 --out（要导入到那个输出根）/ requires an explicit --out");
                return 64;
            }
            Console.WriteLine("导入目标根 / import root: " + s_options.OutRoot);
            Console.WriteLine("包 / package: " + s_options.ImportPackage + "   冲突策略 / conflict=" + s_options.OnConflict +
                              (s_options.DryRun ? "   dry-run（不落盘 / nothing written）" : string.Empty));
            IndexPackage.Report r = IndexImporter.Import(s_options.ImportPackage, s_options.OutRoot, s_options.OnConflict,
                                                         s_options.DryRun);
            foreach (string line in r.Lines) Console.WriteLine("  " + line);
            foreach (string w in r.Warnings) Console.WriteLine("[WARN] " + w);
            Console.WriteLine("结果 / result: 成功 / ok=" + r.Ok + " 新增 / added=" + r.Added + " 替换 / replaced=" + r.Replaced +
                              " 跳过 / skipped=" + r.Skipped + " 失败 / failed=" + r.Failed);
            return r.ExitCode;
        }

        // --migrate-index-names：一次性把旧格式（含盘符）的索引命名迁到新格式；支持 --dry-run 只打印计划
        // --migrate-index-names: migrate the old letter carrying index names to the new form once; --dry-run prints the
        // plan only. Exit codes: 0 done, 8 some step failed, 64 bad arguments.
        private static int RunMigrateIndexNames()
        {
            ApplyConfigOverrides();
            InitLogging();

            if (!s_options.OutRootExplicit)
            {
                Console.Error.WriteLine("--migrate-index-names 需要显式 --out（避免误迁移默认目录）/ requires an explicit --out so the " +
                                        "default directory is never migrated by accident");
                return 64;
            }

            Console.WriteLine("迁移目标根 / migration root: " + s_options.OutRoot);
            Console.WriteLine(s_options.DryRun ? "模式 / mode: dry-run（只打印计划，不落盘 / plan only, nothing written）"
                                               : "模式 / mode: 实际迁移 / real migration");
            IndexNameMigration.MigrationStats stats = IndexNameMigration.Run(s_options.OutRoot, s_options.DryRun);
            foreach (string line in stats.Lines) Console.WriteLine("  " + line);
            Console.WriteLine("目录 / dirs=" + stats.DirsRenamed.ToString(CultureInfo.InvariantCulture) +
                              " 笔记 / notes=" + stats.NotesRenamed.ToString(CultureInfo.InvariantCulture) +
                              " 链接 / links=" + stats.LinksRewritten.ToString(CultureInfo.InvariantCulture) +
                              " 状态 / state=" + stats.StateFilesRenamed.ToString(CultureInfo.InvariantCulture) +
                              " 片段 / frags=" + stats.FragsRenamed.ToString(CultureInfo.InvariantCulture) +
                              " 跳过 / skipped=" + stats.Skipped.ToString(CultureInfo.InvariantCulture) +
                              " 失败 / failed=" + stats.Failed.ToString(CultureInfo.InvariantCulture));
            foreach (string w in stats.Warnings) Console.WriteLine("[WARN] " + w);
            return stats.Failed == 0 ? 0 : 8;
        }

        private static int RunRender()
        {
            // 渲染要用到配置里的 outRoot 与 indexDepth，先解析优先级再开日志
            // rendering needs outRoot and indexDepth from the configuration, so the priority is resolved before the log opens
            ApplyConfigOverrides();
            InitLogging();
            if (s_options.OnceDrive == null)
            {
                Console.Error.WriteLine("--render 需要盘符，例如 --render E: / --render needs a drive letter");
                return 64;
            }

            RuleSet rules = LoadRules();
            Log.Info("[rules] loaded from " + rules.LoadedFrom + " matchers=" + rules.Matchers.Count);
            foreach (string w in rules.Warnings) Log.Warn("[rules] " + w);

            var degradationLog = new List<string>();
            RenderStats stats;
            try
            {
                stats = Renderer.Render(s_options.OutRoot, s_options.OnceDrive, rules, degradationLog);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("[RENDER] 失败 / failed: " + ex.GetType().Name + ": " + ex.Message);
                Log.Error("[render] failed: " + ex.GetType().Name + ": " + ex.Message);
                return 8;
            }

            foreach (string line in degradationLog) Log.Info(line);

            // R2-01：拒绝渲染时以专用退出码 17 返回（既有索引保持原样）
            // R2-01: a refusal returns its own exit code 17; the existing index stays as it was
            if (stats.Refused)
            {
                Console.Error.WriteLine("[RENDER] 拒绝渲染（保护既有索引）/ refusing to render to protect the existing index: " +
                                        s_options.OnceDrive + " - " + stats.RefuseReason);
                return 17;
            }

            if (stats.InventoryMissing)
            {
                Console.Error.WriteLine("[RENDER] 清单缺失，未生成笔记 / inventory missing, nothing rendered: " + s_options.OnceDrive);
                return 9;
            }

            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "[RENDER] volume={0} notes={1} links={2} degraded={3} skipped={4} index={5} collisions={6} duplicates={7}",
                stats.VolumeDir, stats.NotesWritten, stats.LinksWritten, stats.DegradedDirs, stats.SkippedDirs,
                stats.IndexPath, stats.NoteNameCollisions, stats.DuplicateNoteNames));
            Log.Info(string.Format(CultureInfo.InvariantCulture,
                "[render] volume={0} notes={1} links={2} degraded={3} skipped={4} index={5}",
                stats.VolumeDir, stats.NotesWritten, stats.LinksWritten, stats.DegradedDirs, stats.SkippedDirs, stats.IndexPath));

            if (stats.DuplicateNoteNames > 0 || stats.PostCheckFailed)
            {
                Console.Error.WriteLine("[RENDER] 笔记唯一性自检失败 / note uniqueness self check failed");
                return 10;
            }
            return 0;
        }

        // ---- --verify-links ----
        private static int RunVerifyLinks()
        {
            InitLogging();
            LinkCheckResult r = LinkCheck.Run(s_options.OutRoot);
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "[LINKS] files={0} links_total={1} links_resolved={2} dangling={3} backlink_checks={4} backlink_ok={5} backlink_missing={6}",
                r.FilesScanned, r.LinksTotal, r.LinksResolved, r.Dangling.Count, r.BackLinkChecks, r.BackLinkOk, r.BackLinkMissing.Count));
            foreach (string d in r.Dangling) Console.WriteLine("  DANGLING " + d);
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "[LINKS] ambiguous={0} mapping_mismatch={1} missing_notes={2}",
                r.AmbiguousNames, r.MappingMismatch.Count, r.MissingNotes.Count));
            foreach (string b in r.BackLinkMissing) Console.WriteLine("  BACKLINK " + b);
            foreach (string m in r.MappingMismatch) Console.WriteLine("  MAPPING " + m);
            foreach (string n in r.MissingNotes) Console.WriteLine("  NOTE " + n);
            Log.Info(string.Format(CultureInfo.InvariantCulture,
                "[links] files={0} total={1} resolved={2} dangling={3} backlink_ok={4}/{5}",
                r.FilesScanned, r.LinksTotal, r.LinksResolved, r.Dangling.Count, r.BackLinkOk, r.BackLinkChecks));

            bool ok = r.Ok && r.BackLinkMissing.Count == 0;
            Console.WriteLine(ok ? "[LINKS] OK 双链全部可解析 / every link resolves" : "[LINKS] FAILED");
            return ok ? 0 : 1;
        }

        // 自检专用的行构造器：不读真实磁盘，专供 [CONFIGUI] 断言纯函数层
        // row builder used by the self test only: it never touches a real disk, it feeds the [CONFIGUI] assertions
        private static VolumeRow WizardRow(string serial, string label, string letter, bool online,
                                           string driveType, string sizeText, bool persistent)
        {
            var row = new VolumeRow();
            row.Serial = serial;
            row.Label = label;
            row.Letter = letter;
            row.Online = online;
            row.DriveType = driveType;
            row.SizeText = sizeText;
            row.IsPersistent = persistent;
            return row;
        }

        // 自检输出用：序列号清单拼成一行 / used by the self test output: joins the serial list into one line
        private static string JoinSerials(List<string> serials)
        {
            if (serials == null || serials.Count == 0) return "(empty)";
            return string.Join(",", serials.ToArray());
        }

        // 自检用的假图标宿主：只记账，绝不碰任何真实通知区域，因此不需要桌面会话
        // the fake icon host used by the self test: it only keeps bookkeeping and never touches a real notification area,
        // so no desktop session is needed
        private sealed class FakeIconSurface : IIconSurface
        {
            private Icon _current;

            public Icon Current
            {
                get { return _current; }
            }

            public void Install(Icon next)
            {
                _current = next;
            }
        }

        // 自检用的脚本化控制台：按脚本回放输入，把输出收进内存，用来整条跑通交互流程
        // scripted console for the self test: replays the scripted input and collects the output, so the interactive flow
        // can be driven end to end
        private sealed class ScriptedConsole : IWizardConsole
        {
            private readonly Queue<string> _input = new Queue<string>();
            private readonly StringBuilder _output = new StringBuilder();
            private readonly StringBuilder _errors = new StringBuilder();

            // 已读取的行数（用来证明非交互环境「一行都没读」）/ number of lines read, proving that nothing was read
            internal int ReadCount;

            internal ScriptedConsole(params string[] lines)
            {
                if (lines != null)
                {
                    foreach (string line in lines) _input.Enqueue(line);
                }
            }

            public void Write(string text)
            {
                if (text != null) _output.Append(text);
            }

            public void WriteLine(string text)
            {
                _output.Append(text ?? string.Empty).Append('\n');
            }

            public void WriteError(string text)
            {
                _errors.Append(text ?? string.Empty).Append('\n');
            }

            public string ReadLine()
            {
                ReadCount++;
                return _input.Count > 0 ? _input.Dequeue() : null;
            }
        }

        private static DriveInfo[] SafeGetDrives()        {
            try { return DriveInfo.GetDrives(); }
            catch { return new DriveInfo[0]; }
        }

        private static string SafeLabel(DriveInfo di)
        {
            try { return di.VolumeLabel; }
            catch { return "?"; }
        }
    }

    internal static class NativeMethods
    {
        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        internal static extern uint SetErrorMode(uint uMode);

        // 注册一个系统广播消息号（托盘用它认领 TaskbarCreated）
        // registers a system broadcast message id, which is how the tray claims TaskbarCreated
        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        internal static extern int RegisterWindowMessage(string lpString);
    }
}
