// Args.cs - 命令行参数解析 / command line parsing
// 说明：刻意手写解析，不引入第三方库 / hand written on purpose, no third party library
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace FastDiskInfo
{
    internal enum RunMode
    {
        Help = 0,
        Version = 1,
        SelfTest = 2,
        OnceScan = 3,
        Daemon = 4,
        Render = 5,
        VerifyLinks = 6,
        PrintConfig = 7,
        // --config-wizard：交互式常驻盘配置向导 / interactive persistent volume configuration wizard
        ConfigWizard = 8,
        // --tray：系统托盘 + 常驻盘设置窗口 / system tray plus the persistent volume settings window
        Tray = 9,
        // --export-tray-icons：把三态托盘图标导出成 PNG 供人工目视（不参与运行时逻辑）
        // --export-tray-icons: export the three-state tray icons as PNG files for human inspection, not part of the runtime
        ExportTrayIcons = 10,
        // --install-autostart：写 HKCU Run 键实现开机自启 / write the HKCU Run value so the program starts with Windows
        InstallAutoStart = 11,
        // --uninstall-autostart：删除该 Run 键 / delete that Run value
        UninstallAutoStart = 12,
        // --autostart-status：只读打印自启状态 / print the auto start state read only
        AutoStartStatus = 13,
        // 不带任何参数：起托盘并立即弹出设置窗口（普通用户双击就走这条路）
        // no arguments at all: start the tray and open the settings window right away, which is what a plain double
        // click does
        TrayWithSettings = 14,
        // --export-icons：开发用开关，把三态图标按六个尺寸导出 PNG，并额外产出 exe 用的多尺寸 ICO。
        // 刻意不写进 --help：普通用户不需要它，它只是让仓库里的 assets\fastdiskinfo.ico 有可复现的来源。
        // --export-icons: a development only switch that exports the three states at six sizes as PNG files and
        // additionally produces the multi size ICO the exe uses. It is deliberately absent from --help, because end users
        // never need it; its purpose is to give the checked in assets\fastdiskinfo.ico a reproducible origin.
        ExportIcons = 15,
        // --all：单进程一体化（阶段 2 骨架）。一个进程内扫描/心跳跑在后台线程、WinForms 消息循环跑在主线程，
        // 托盘初始化失败时只降级为 headless 守护，绝不连坐退出。
        // --all: single process merge (stage 2 skeleton). Inside one process the scan/heartbeat loop runs on a
        // background thread while the WinForms message loop owns the main thread, and a failed tray initialisation only
        // degrades to the headless daemon instead of taking the scanner down with it.
        All = 16,
        // --portable-probe：只读探测某个卷根上的盘内索引（阶段 3a 的读侧诊断命令，刻意不写进 --help）
        // --portable-probe: a read only probe of the on-volume index at one volume root, the stage 3a diagnostic command;
        // it is deliberately absent from --help
        PortableProbe = 17,
        // --migrate-index-names：把旧格式（含盘符）的索引命名一次性迁到新格式（2026-12-03 去盘符）
        // --migrate-index-names: migrate the old letter carrying index names to the new letter free form once
        MigrateIndexNames = 18,
        // --export-index / --import-index：索引迁移包（2026-12-03，单盘包与全量包）
        // --export-index and --import-index: the index migration package (2026-12-03, per volume and for all volumes)
        ExportIndex = 19,
        ImportIndex = 20
    }

    internal sealed class Options
    {
        internal RunMode Mode = RunMode.Help;

        // 输出根目录；默认 C:\FastDiskInfo / output root, defaults to C:\FastDiskInfo
        internal string OutRoot = @"C:\FastDiskInfo";
        // 是否显式给了 --out：自检在未显式指定时会退到可写临时目录（B5.1）
        // whether --out was given explicitly; the self test falls back to a writable temp root when it was not
        internal bool OutRootExplicit;

        // --once 的目标盘符（形如 C: 或 C:\），null 表示未指定 / target drive for --once, null when not given
        internal string OnceDrive = null;

        // 引擎选择：auto / everything / direct / auto 为默认 / engine choice
        internal string Engine = "auto";

        // 每页条数（Everything 分页）/ page size for Everything paging
        // 实测（2026-11-10）：4000 约 2.4 秒/页、16000 约 9 秒/页、32768 起会超时；默认取 8000
        // measured: 4000 ≈ 2.4 s/page, 16000 ≈ 9 s/page, 32768 and above time out; default 8000
        internal int PageSize = 8000;

        // 查询超时毫秒 / per query timeout in milliseconds
        internal int QueryTimeoutMs = 15000;
        // --timeout 是否被显式指定：守护侧要据此决定用 30000 的默认还是用户给的值
        // whether --timeout was given explicitly: the daemon uses it to choose between its own 30000 default and the value
        internal bool TimeoutExplicit = false;

        // --depth：笔记层数 1..5，默认 5 / --depth: the note depth, 1..5, five by default
        // DepthExplicit 区分「显式给了」与「默认值」，据此决定优先级：命令行 > config.json > 内置默认
        // DepthExplicit tells "given explicitly" apart from "still the default", which decides the priority:
        // command line first, then config.json, then the built-in default
        internal int IndexDepth = ConfigStore.DefaultIndexDepth;
        internal bool DepthExplicit = false;

        // --selftest 时是否跑全量分页计数校验 / whether --selftest runs the full paging count check
        internal bool SelfTestFullCount = false;

        // --selftest 全量校验的盘符 / drive used by the full count check
        internal string SelfTestDrive = "C:";

        // 全量校验最多拉多少页（0 = 不限）/ maximum pages for the full count check (0 = unlimited)
        internal int MaxPages = 0;

        // ---- 批次 2：直枚举与续跑 / batch 2: direct enumeration and resume ----
        internal bool Resume = false;          // --resume 续跑 / resume an interrupted scan
        internal string Subtree = null;        // --subtree <相对路径> 只扫子树 / scan a subtree only
        internal int FlushDirs = 500;          // --flush-dirs 每 N 个目录落盘一次 / persist every N directories
        internal int FlushSecs = 10;           // --flush-secs 每 N 秒落盘一次 / persist every N seconds
        internal int ScanThreads = 0;
        // 扫描完成不弹气泡（守护给子进程用：由守护主进程合并后统一弹一条）
        // suppress the balloon (the daemon passes it to children and batches one balloon in the parent)
        internal bool NoNotify = false;          // --scan-threads 并行目录枚举线程数（0 = 用默认 min(4,CPU)）/ listing threads, 0 = default
        internal int ProgressSecs = 5;         // --progress-secs 进度输出间隔 / progress interval
        internal bool WriteInventory = true;   // --no-inventory 关闭清单 / disable the inventory file
        internal long MaxEntries = 0;          // --max-entries 上限（测试用）/ entry cap for tests
        internal int SlowMs = 0;               // --slow-ms 每目录延迟（仅测试用，便于在确定时机杀进程）/ per-directory delay, test only

        // ---- 批次 3：渲染与规则 / batch 3: rendering and rules ----
        internal string RulesPath = null;      // --rules 显式规则文件 / explicit rules file
        internal bool RenderAfterScan = true;
        // R2-01：人工确认后才允许「清单不可信也渲染」/ only an explicit confirmation may render with an untrusted inventory
        internal bool ForceRender = false;  // --no-render 关闭扫描后自动渲染 / disable rendering after a scan

        // ---- 批次 4：守护 / batch 4: daemon ----
        internal List<string> Include = new List<string>();
        internal int PollSecs = 15;
        internal int HeartbeatSecs = 10;
        internal int DebounceSecs = 60;
        // 测试钩子：子进程僵死判定阈值（秒），0 = 使用默认 45 分钟 / test hook: stuck-child threshold in seconds
        internal int ChildStuckSeconds = 0;
        // 命名方案 A 的测试钩子（生产不要用）：伪造卷序列号 / 伪造卷标 / 退回旧命名
        // naming plan A test hooks (never used in production): fake volume serial / fake label / legacy naming
        internal string FakeSerial;
        internal string FakeLabel;
        internal bool LegacyTag;
        internal int StartupDelaySecs = 20;
        internal bool StartupScan = true;
        internal bool EnableWmi = true;
        internal string Fingerprint = null;

        // 测试钩子：伪造一次设备到达事件，走真实的 OnArrival 处理链（不 mock）
        // test hook: fabricate one arrival event that flows through the real OnArrival handler (no mocking)
        internal string SimulateArrival = null;
        // 测试钩子：伪造 WMI 到达 / 伪造移除；网络卷去抖与重扫阈值
        // test hooks: fabricated WMI arrival and removal; network debounce and rescan threshold
        internal string SimulateWmiArrival = null;
        internal string SimulateRemoval = null;
        internal bool DisablePhantomFilter = false;
        internal int NetworkDebounceSecs = 600;
        // 已废弃：网盘不再按本阈值复查（2026-11-26 起改由 MaxAgeHours 统一管辖）。
        // 参数仍然可解析以免老配置直接报错退出，但启动时会打一行 WARN 说明它不再生效。
        // deprecated: network volumes are no longer refreshed by this threshold (since 2026-11-26 MaxAgeHours governs
        // them). The flag is still parsed so old configurations do not fail to start, but a WARN is logged at startup.
        internal double NetworkRescanHours = 6.0;
        // 用户是否显式给了 --network-rescan-hours（给了才需要打那一行 WARN）
        // whether --network-rescan-hours was given explicitly, which is the only case that needs the startup WARN
        internal bool NetworkRescanHoursSet = false;
        // 定期刷新阈值（小时），0 = 禁用；作用于常驻盘、非常驻固定/可移动盘？——不，见下一行
        // periodic refresh threshold in hours, 0 = disabled; applies to persistent volumes and to every network volume
        // (network volumes moved here on 2026-11-26 and are no longer governed by NetworkRescanHours)
        internal double MaxAgeHours = 0.0;
        // 常驻盘配置路径；null 表示用默认 <out>\\config.json；ShowConfigOnly 为 --config 不带值时只读打印
        // persistent volume configuration path; null means the default <out>\\config.json. ShowConfigOnly is set when
        // --config is given without a value, which only prints the current configuration
        internal string ConfigPath = null;
        internal bool ShowConfigOnly = false;
        internal int SimulateDelaySecs = 15;

        // 预留：只跑谷时窗口（本轮不实现语义，仅记录）/ reserved: off-peak only flag, logged but not enforced
        internal bool OffPeakOnly = false;

        // 负对照钩子：自检时额外打一条「不在预期名单里」的 WARN，用来证明警告账本会拒绝未知警告（默认关闭）
        // negative-control hook: the self test emits one extra WARN that is NOT on the expected list. Off by default;
        // it exists only to prove the warning ledger rejects unknown warnings.
        internal bool SelftestWarnProbe = false;

        internal string ParseError = null;

        // --export-tray-icons 的目标目录（内部诊断用，不进正式帮助）/ the target directory of --export-tray-icons
        internal string ExportIconDir = null;

        // --export-icons 的目标目录（开发用，不进正式帮助）：导出的 PNG 与 fastdiskinfo.ico 都落在这里
        // the target directory of --export-icons, a development only switch that is absent from the help text; both the
        // exported PNG files and fastdiskinfo.ico end up in it
        internal string ExportIconsDir = null;

        // 测试钩子：强制一体化模式下的托盘初始化抛异常（默认关闭）。只用于自检验证「托盘失败必须降级、
        // 扫描不许连坐」，正式使用绝不打开；它不写进 --help。
        // test hook: force the tray initialisation of the merged mode to throw (off by default). It exists only so the
        // self test can prove that a failed tray degrades instead of taking the scanner down; it is absent from --help.
        internal bool TrayInitFail = false;

        // 测试钩子：让 UI 线程阻塞若干毫秒（默认 0 = 不阻塞）。用于自检验证「UI 线程被卡住时后台扫描与心跳仍在推进」。
        // test hook: block the UI thread for a number of milliseconds (0 means never). It exists so the self test can
        // prove the background scan and heartbeat keep running while the UI thread is stuck.
        internal int UiBlockMs = 0;

        // 测试钩子：一体化模式下 N 毫秒后自动触发「退出托盘」（默认 0 = 不触发）
        // test hook: in the merged mode, fire the tray exit after N milliseconds (0 means never)
        internal int AutoExitMs = 0;

        // --portable-probe 的目标卷根（只读诊断用，不进 --help）/ the target volume root of --portable-probe
        internal string PortableProbeRoot = null;

        // --dry-run：只打印计划不落盘（目前供 --migrate-index-names 使用）
        // --dry-run: print the plan and write nothing; currently used by --migrate-index-names
        internal bool DryRun = false;

        // --export-index 的卷参数（盘符或 all）与包路径 / the volume argument (a letter or "all") and the package path
        internal string ExportVolume = null;
        internal string ExportPackage = null;
        // --import-index 的包路径 / the package path of --import-index
        internal string ImportPackage = null;
        // --on-conflict：skip（缺省）/ replace / keep-both
        // --on-conflict: skip (default), replace or keep-both
        internal string OnConflict = "skip";
    }

    internal static class ArgParser
    {
        // 帮助文本 / usage text
        internal static string Usage()
        {
            var sb = new StringBuilder();
            // 版本号直接取 Program.AppVersion：补丁版本升级时 --help 与 --version 不会各写一份而漂移
            // the version comes straight from Program.AppVersion, so a patch bump can never make --help and --version drift
            // apart the way two hand written literals would
            sb.AppendLine("FastDiskInfo " + Program.AppVersion + " - 存储设备快照索引 / storage snapshot indexer");
            sb.AppendLine();
            sb.AppendLine("用法 / usage:");
            sb.AppendLine("  FastDiskInfo.exe                        不带参数：启动托盘并弹出设置窗口");
            sb.AppendLine("                                          no arguments: start the tray and open the settings window");
            sb.AppendLine("  FastDiskInfo.exe --help                 显示帮助 / show this help");
            sb.AppendLine("  FastDiskInfo.exe --version              显示版本 / show version");
            sb.AppendLine("  FastDiskInfo.exe --selftest [--full-count [--drive C:]]");
            sb.AppendLine("                                          环境自检 / environment self test");
            sb.AppendLine("  FastDiskInfo.exe --once <盘符> [--engine auto|everything|direct] [--out <目录>]");
            sb.AppendLine("                                          单次扫描后退出 / scan once then exit");
            sb.AppendLine("  FastDiskInfo.exe --daemon [--out <目录>]  常驻守护：启动扫一次 + 监听卷事件 + 定时刷新");
            sb.AppendLine("                                          resident daemon: one scan at startup, then volume events and timed refreshes");
            sb.AppendLine("  FastDiskInfo.exe --tray                 系统托盘：勾选常驻盘 / 查看配置 / 退出");
            sb.AppendLine("                                          system tray: pick the persistent volumes, show the configuration, exit");
            sb.AppendLine("                                          （只起托盘不弹窗口；无参数才是托盘 + 设置窗口）");
            sb.AppendLine("                                          (tray only, no window; no arguments means tray plus the settings window)");
            sb.AppendLine("  FastDiskInfo.exe --all                  一体化：单进程内同时跑守护扫描与托盘（等价 --daemon --tray）");
            sb.AppendLine("                                          merged: one process runs the resident scan and the tray together");
            sb.AppendLine("                                          （扫描跑在后台线程；托盘初始化失败或无交互桌面时只降级为 headless，进程不退出）");
            sb.AppendLine("                                          (the scan runs on a background thread; a failed tray or the absence of an");
            sb.AppendLine("                                          interactive desktop degrades to headless instead of exiting)");
            sb.AppendLine("                                          （退出托盘 = 退出整个程序：扫描与托盘一起结束，不留「关了图标还在扫」）");
            sb.AppendLine("                                          (exiting the tray exits the whole program, never an icon gone with a scan left running)");
            sb.AppendLine();
            sb.AppendLine("通用参数 / common options:");
            sb.AppendLine("  --out <目录>        输出根目录，默认 C:\\FastDiskInfo");
            sb.AppendLine("  --page <条数>       每页条数，默认 8000 / page size, default 8000");
            sb.AppendLine("  --timeout <毫秒>    单次查询超时，默认 15000 / query timeout, default 15000");
            sb.AppendLine("  --depth <N>         笔记层数 1..5，默认 5；深度大于 N 的文件并入上层笔记");
            sb.AppendLine("                      note depth 1..5, default 5; anything deeper is folded into its ancestor's note");
            sb.AppendLine("  --resume            续跑上一次未完成的直枚举 / resume the last unfinished direct scan");
            sb.AppendLine("  --no-notify         扫描完成后不弹气泡 / do not show a balloon when the scan finishes");
            sb.AppendLine("  --subtree <相对路径> 只扫盘内某个子树 / scan one subtree under the drive root");
            sb.AppendLine("  --flush-dirs <N>    每 N 个目录落盘一次，默认 500 / persist every N directories");
            sb.AppendLine("  --flush-secs <N>    每 N 秒落盘一次，默认 10 / persist every N seconds");
            sb.AppendLine("  --scan-threads <N>  并行目录枚举线程数，默认 min(4,CPU)，1=串行 / parallel listing threads, 1 = serial");
            sb.AppendLine("  --progress-secs <N> 进度输出间隔，默认 5 / progress interval, default 5");
            sb.AppendLine("  --no-inventory      不写清单文件 / do not write the inventory file");
            sb.AppendLine("  --max-entries <N>   条目上限（测试用，0=不限）/ entry cap for tests");
            sb.AppendLine("  --render <盘符>     用已有清单渲染 Markdown / render markdown from the existing inventory");
            sb.AppendLine("  --verify-links      机械校验所有 Obsidian 双链 / mechanically verify every wiki link");
            sb.AppendLine("  --migrate-index-names 把旧格式（含盘符）索引命名一次性迁到新格式（需 --out，幂等）");
            sb.AppendLine("                      migrate old letter carrying index names to the new form, idempotent, needs --out");
            sb.AppendLine("  --dry-run           配合 --migrate-index-names 只打印计划不落盘 / plan only, write nothing");
            sb.AppendLine("  --export-index <盘符|all> <包.fdipkg>  导出索引迁移包（只读源索引，写完回读校验）");
            sb.AppendLine("                      export an index migration package from one volume or all of them");
            sb.AppendLine("  --import-index <包.fdipkg> [--dry-run] [--on-conflict skip|replace|keep-both]");
            sb.AppendLine("  --on-conflict       导入冲突处理：skip（缺省，不动）/ replace（先备份）/ keep-both（新数据另存）");
            sb.AppendLine("                      conflict policy on import: skip (default), replace (with a backup) or keep both");
            sb.AppendLine("  --rules <文件>      指定规则文件 / use a specific rules file");
            sb.AppendLine("  --no-render         扫描后不做渲染 / skip rendering after a scan");
            sb.AppendLine("  --max-age-hours <N> 定期刷新阈值（小时，0=禁用，默认 0）：常驻盘与网盘都按它复查");
            sb.AppendLine("                      periodic refresh for persistent volumes and network volumes in hours, 0 disables it");
            sb.AppendLine("  --network-rescan-hours <N> 已废弃，仅保留解析（网盘改由 --max-age-hours 管辖，启动会打 WARN）");
            sb.AppendLine("                      deprecated, parsed only; network volumes are governed by --max-age-hours now");
            sb.AppendLine("  --config [路径]     常驻盘配置文件，默认 <out>\\config.json；不带参数时只打印当前配置");
            sb.AppendLine("                      persistent volume config file, defaults to <out>\\config.json; without a value it only");
            sb.AppendLine("                      prints the current configuration");
            sb.AppendLine("  --config-wizard     交互式勾选常驻盘（需要交互式控制台）/ interactively choose the persistent volumes");
            sb.AppendLine("                      (needs an interactive console; nothing is pre-ticked on first run)");
            sb.AppendLine("  --install-autostart 开机自启：写 HKCU 的 Run 键（不需要管理员权限，可重复执行）");
            sb.AppendLine("                      start with Windows: writes the HKCU Run value, needs no administrator rights, safe to");
            sb.AppendLine("                      run repeatedly (the same contents are a no-op)");
            sb.AppendLine("  --uninstall-autostart 取消开机自启 / remove the Run value");
            sb.AppendLine("  --autostart-status  只读查看自启是否已安装 / print the auto start state without changing anything");
            sb.AppendLine("  --offpeak-only      预留开关（本轮不改变行为）/ reserved flag, no behaviour change yet");
            return sb.ToString();
        }

        // 「该走哪个模式」的纯函数判定，供入口与自检共用 / the pure "which mode" decision, shared by the entry point and
        // the self test so both can never disagree
        // 判定规则 / rules:
        //   1) args 为 null 或空 -> TrayWithSettings（托盘 + 设置窗口）
        //      null or empty means the tray plus the settings window
        //   2) 只要给了任何参数，就完全交给 Parse 决定；未知参数仍按原行为报错并落回 Help，
        //      绝不会被静默当成「没有参数」
        //      any argument at all is decided by Parse; an unknown option still fails loudly and falls back to Help,
        //      it is never silently treated as "no arguments"
        // 这里刻意只做转发、不重复写一遍空参数判定：重复实现会让用例在入口已经回归时照样全绿（本函数的红绿验证就撞过这一条）。
        // this deliberately forwards to Parse instead of re-implementing the empty case: duplicated logic would let the
        // cases stay green while the real entry point regressed, which is exactly what the red check of this function hit.
        internal static RunMode ResolveDefaultMode(string[] args)
        {
            return Parse(args).Mode;
        }

        internal static Options Parse(string[] args)
        {
            var o = new Options();
            // 不带任何参数：普通用户双击的场景，走「托盘 + 设置窗口」
            // no arguments at all is the plain double click case, so it starts the tray and opens the settings window
            if (args == null || args.Length == 0) { o.Mode = RunMode.TrayWithSettings; return o; }

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (a == null) continue;
                string key = a.Trim();

                if (string.Equals(key, "--help", StringComparison.OrdinalIgnoreCase) || key == "-h" || key == "/?")
                {
                    o.Mode = RunMode.Help;
                    return o;
                }
                if (string.Equals(key, "--version", StringComparison.OrdinalIgnoreCase) || key == "-v")
                {
                    o.Mode = RunMode.Version;
                    continue;
                }
                if (string.Equals(key, "--selftest", StringComparison.OrdinalIgnoreCase))
                {
                    o.Mode = RunMode.SelfTest;
                    continue;
                }
                if (string.Equals(key, "--full-count", StringComparison.OrdinalIgnoreCase))
                {
                    o.SelfTestFullCount = true;
                    continue;
                }
                if (string.Equals(key, "--offpeak-only", StringComparison.OrdinalIgnoreCase))
                {
                    o.OffPeakOnly = true;
                    continue;
                }
                if (string.Equals(key, "--selftest-warn-probe", StringComparison.OrdinalIgnoreCase))
                {
                    // 负对照钩子：自检时额外打一条预期名单外的 WARN，用于证明警告账本能拒绝未知警告
                    // negative-control hook: emit one WARN outside the expected list so the warning ledger can be proven
                    // to reject unknown warnings
                    o.SelftestWarnProbe = true;
                    continue;
                }
                if (string.Equals(key, "--daemon", StringComparison.OrdinalIgnoreCase))
                {
                    o.Mode = RunMode.Daemon;
                    continue;
                }
                if (string.Equals(key, "--tray", StringComparison.OrdinalIgnoreCase))
                {
                    o.Mode = RunMode.Tray;
                    continue;
                }
                if (string.Equals(key, "--all", StringComparison.OrdinalIgnoreCase))
                {
                    // 单进程一体化：守护扫描 + 托盘在同一个进程里跑，托盘失败只降级不连坐
                    // single process merge: the resident scan and the tray live in one process, and a failed tray only
                    // degrades instead of taking the scanner down with it
                    o.Mode = RunMode.All;
                    continue;
                }
                if (string.Equals(key, "--portable-probe", StringComparison.OrdinalIgnoreCase))
                {
                    // 只读诊断：打印某个卷根上的盘内索引检测结果与两种开关取值下的计划，绝不写盘
                    // read only diagnostic: print the on-volume index verdict for one volume root plus the plan under both
                    // switch values; it never writes anything
                    string v = NextValue(args, ref i);
                    if (v == null) { o.ParseError = "--portable-probe 需要一个卷根参数 / requires a volume root"; return o; }
                    o.PortableProbeRoot = v;
                    o.Mode = RunMode.PortableProbe;
                    continue;
                }
                if (string.Equals(key, "--migrate-index-names", StringComparison.OrdinalIgnoreCase))
                {
                    // 一次性命名迁移（幂等）：把旧格式 <盘符>_<卷标>_<serial8> 的目录/笔记/状态/frag 迁到新格式。
                    // 配合 --dry-run 只打印计划、不落盘，用于在生产索引上先做人工确认。
                    // one shot, idempotent name migration from the old <letter>_<label>_<serial8> family to the new form;
                    // with --dry-run it only prints the plan so production data can be reviewed first.
                    o.Mode = RunMode.MigrateIndexNames;
                    continue;
                }
                if (string.Equals(key, "--export-index", StringComparison.OrdinalIgnoreCase))
                {
                    // --export-index <盘符|all> <输出.fdipkg>：只读导出，写完立刻回读校验
                    // --export-index <letter|all> <output.fdipkg>: a read only export that verifies its own output
                    string vol = NextValue(args, ref i);
                    if (vol == null) { o.ParseError = "--export-index 需要卷参数（盘符或 all）/ needs a volume argument"; return o; }
                    string pkg = NextValue(args, ref i);
                    if (pkg == null) { o.ParseError = "--export-index 需要输出包路径 / needs an output package path"; return o; }
                    o.ExportVolume = vol;
                    o.ExportPackage = pkg;
                    o.Mode = RunMode.ExportIndex;
                    continue;
                }
                if (string.Equals(key, "--import-index", StringComparison.OrdinalIgnoreCase))
                {
                    string pkg = NextValue(args, ref i);
                    if (pkg == null) { o.ParseError = "--import-index 需要包路径 / needs a package path"; return o; }
                    o.ImportPackage = pkg;
                    o.Mode = RunMode.ImportIndex;
                    continue;
                }
                if (string.Equals(key, "--on-conflict", StringComparison.OrdinalIgnoreCase))
                {
                    string v = NextValue(args, ref i);
                    if (v == null) { o.ParseError = "--on-conflict 需要取值 skip|replace|keep-both / needs skip, replace or keep-both"; return o; }
                    o.OnConflict = v;
                    continue;
                }
                if (string.Equals(key, "--dry-run", StringComparison.OrdinalIgnoreCase))
                {
                    // 只打印计划不落盘：目前只有 --migrate-index-names 使用它
                    // print the plan without writing anything; currently only --migrate-index-names honours it
                    o.DryRun = true;
                    continue;
                }
                if (string.Equals(key, "--tray-exit-ms", StringComparison.OrdinalIgnoreCase))
                {
                    // 测试钩子：一体化模式下自动触发「退出托盘」，让自检能无人值守地验证「退出托盘=退出程序」
                    // test hook: fire the tray exit automatically in the merged mode so the self test can verify
                    // "exiting the tray exits the program" unattended
                    string v = NextValue(args, ref i);
                    if (v == null) { o.ParseError = "--tray-exit-ms 需要毫秒整数 / requires a millisecond value"; return o; }
                    int exitMs;
                    if (!int.TryParse(v, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out exitMs) || exitMs < 0 || exitMs > 600000)
                    {
                        o.ParseError = "--tray-exit-ms 需要 0..600000 的整数";
                        return o;
                    }
                    o.AutoExitMs = exitMs;
                    continue;
                }
                if (string.Equals(key, "--tray-init-fail", StringComparison.OrdinalIgnoreCase))                {
                    // 测试钩子：强制托盘初始化失败，用于验证「降级而不是连坐」/ test hook: force the tray init to fail
                    o.TrayInitFail = true;
                    continue;
                }
                if (string.Equals(key, "--ui-block-ms", StringComparison.OrdinalIgnoreCase))
                {
                    // 测试钩子：让 UI 线程阻塞若干毫秒，验证后台扫描/心跳与 UI 线程互相独立
                    // test hook: block the UI thread so the self test can prove the background loop is independent of it
                    string v = NextValue(args, ref i);
                    if (v == null) { o.ParseError = "--ui-block-ms 需要毫秒整数 / requires a millisecond value"; return o; }
                    int ms;
                    if (!int.TryParse(v, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out ms) || ms < 0 || ms > 600000)
                    {
                        o.ParseError = "--ui-block-ms 需要 0..600000 的整数";
                        return o;
                    }
                    o.UiBlockMs = ms;
                    continue;
                }
                if (string.Equals(key, "--install-autostart", StringComparison.OrdinalIgnoreCase))
                {
                    // 无值开关：写 HKCU 的 Run 键 / a valueless switch that writes the HKCU Run value
                    o.Mode = RunMode.InstallAutoStart;
                    continue;
                }
                if (string.Equals(key, "--uninstall-autostart", StringComparison.OrdinalIgnoreCase))
                {
                    o.Mode = RunMode.UninstallAutoStart;
                    continue;
                }
                if (string.Equals(key, "--autostart-status", StringComparison.OrdinalIgnoreCase))
                {
                    o.Mode = RunMode.AutoStartStatus;
                    continue;
                }
                if (string.Equals(key, "--export-tray-icons", StringComparison.OrdinalIgnoreCase))
                {
                    // 内部诊断用：把三态 x 三尺寸的图标导出成 PNG，供人工目视检查清晰度
                    // internal diagnostic: export the three states at three sizes as PNG files for a visual clarity check
                    string v = NextValue(args, ref i);
                    if (v == null) { o.ParseError = "--export-tray-icons 需要一个目录参数 / requires a directory argument"; return o; }
                    o.ExportIconDir = v;
                    o.Mode = RunMode.ExportTrayIcons;
                    continue;
                }
                if (string.Equals(key, "--export-icons", StringComparison.OrdinalIgnoreCase))
                {
                    // 开发用：导出三态 x 六尺寸的 PNG，并额外打包 assets 里入库的多尺寸 ICO（不进 --help）
                    // development only: export the three states at six sizes as PNG files and additionally pack the multi
                    // size ICO that is checked in under assets. It is absent from --help on purpose.
                    string v = NextValue(args, ref i);
                    if (v == null) { o.ParseError = "--export-icons 需要一个目录参数 / requires a directory argument"; return o; }
                    o.ExportIconsDir = v;
                    o.Mode = RunMode.ExportIcons;
                    continue;
                }
                if (string.Equals(key, "--once", StringComparison.OrdinalIgnoreCase))
                {
                    string v = NextValue(args, ref i);
                    if (v == null) { o.ParseError = "--once 需要一个盘符参数 / --once requires a drive argument"; return o; }
                    o.OnceDrive = NormalizeDrive(v);
                    o.Mode = RunMode.OnceScan;
                    continue;
                }
                if (string.Equals(key, "--drive", StringComparison.OrdinalIgnoreCase))
                {
                    string v = NextValue(args, ref i);
                    if (v == null) { o.ParseError = "--drive 需要一个盘符参数 / --drive requires a drive argument"; return o; }
                    o.SelfTestDrive = NormalizeDrive(v);
                    continue;
                }
                if (string.Equals(key, "--out", StringComparison.OrdinalIgnoreCase))
                {
                    string v = NextValue(args, ref i);
                    if (v == null) { o.ParseError = "--out 需要一个目录参数 / --out requires a directory argument"; return o; }
                    o.OutRoot = v;
                    o.OutRootExplicit = true;
                    continue;
                }
                if (string.Equals(key, "--engine", StringComparison.OrdinalIgnoreCase))
                {
                    string v = NextValue(args, ref i);
                    if (v == null) { o.ParseError = "--engine 需要一个取值 / --engine requires a value"; return o; }
                    string e = v.Trim().ToLowerInvariant();
                    if (e != "auto" && e != "everything" && e != "direct")
                    {
                        o.ParseError = "--engine 只能是 auto / everything / direct，收到: " + v;
                        return o;
                    }
                    o.Engine = e;
                    continue;
                }
                if (string.Equals(key, "--page", StringComparison.OrdinalIgnoreCase))
                {
                    string v = NextValue(args, ref i);
                    int n;
                    if (v == null || !int.TryParse(v, out n) || n <= 0 || n > 1048576)
                    {
                        o.ParseError = "--page 需要 1..1048576 的整数 / --page needs an integer in 1..1048576";
                        return o;
                    }
                    o.PageSize = n;
                    continue;
                }
                if (string.Equals(key, "--resume", StringComparison.OrdinalIgnoreCase))
                {
                    o.Resume = true;
                    continue;
                }
                if (string.Equals(key, "--no-notify", StringComparison.OrdinalIgnoreCase))
                {
                    o.NoNotify = true;
                    continue;
                }
                if (string.Equals(key, "--no-inventory", StringComparison.OrdinalIgnoreCase))
                {
                    o.WriteInventory = false;
                    continue;
                }
                if (string.Equals(key, "--subtree", StringComparison.OrdinalIgnoreCase))
                {
                    string v = NextValue(args, ref i);
                    if (v == null) { o.ParseError = "--subtree 需要一个相对路径 / --subtree requires a relative path"; return o; }
                    string raw = v.Trim();
                    // FD-13：绝对路径会被 Path.Combine 丢弃盘根，导致「给 E: 扫却记录了 C:\... 的树」——
                    // 卷标与实际内容不符。这里直接拒绝，而不是悄悄接受一个语义错误的值。
                    // FD-13: an absolute path makes Path.Combine drop the volume root, so scanning E: would record a C:\
                    // tree (the tag and the content disagree). Refuse it instead of silently accepting a wrong value.
                    if (Path.IsPathRooted(raw) || (raw.Length >= 2 && raw[1] == ':'))
                    {
                        o.ParseError = "--subtree 必须是相对盘根的路径，不接受绝对路径 / --subtree must be relative to the volume root, absolute paths are rejected: " + raw;
                        return o;
                    }
                    o.Subtree = raw.TrimStart('\\', '/');
                    continue;
                }
                if (string.Equals(key, "--flush-dirs", StringComparison.OrdinalIgnoreCase))
                {
                    string v = NextValue(args, ref i);
                    int n;
                    if (v == null || !int.TryParse(v, out n) || n < 1 || n > 1000000)
                    {
                        o.ParseError = "--flush-dirs 需要 1..1000000 的整数 / --flush-dirs needs an integer in 1..1000000";
                        return o;
                    }
                    o.FlushDirs = n;
                    continue;
                }
                if (string.Equals(key, "--flush-secs", StringComparison.OrdinalIgnoreCase))
                {
                    string v = NextValue(args, ref i);
                    int n;
                    if (v == null || !int.TryParse(v, out n) || n < 1 || n > 3600)
                    {
                        o.ParseError = "--flush-secs 需要 1..3600 的整数 / --flush-secs needs an integer in 1..3600";
                        return o;
                    }
                    o.FlushSecs = n;
                    continue;
                }
                if (string.Equals(key, "--scan-threads", StringComparison.OrdinalIgnoreCase))
                {
                    // ④ 并行目录枚举的线程数：1 = 串行（旧行为），上限 16 防止把机械盘/host 打满
                    // ④ listing threads: 1 is the old serial behaviour; the upper bound keeps a spinning disk or a host busy
                    string v = NextValue(args, ref i);
                    int n;
                    if (v == null || !int.TryParse(v, out n) || n < 1 || n > 16)
                    {
                        o.ParseError = "--scan-threads 需要 1..16 的整数 / --scan-threads needs an integer in 1..16";
                        return o;
                    }
                    o.ScanThreads = n;
                    continue;
                }
                if (string.Equals(key, "--progress-secs", StringComparison.OrdinalIgnoreCase))
                {
                    string v = NextValue(args, ref i);
                    int n;
                    if (v == null || !int.TryParse(v, out n) || n < 1 || n > 3600)
                    {
                        o.ParseError = "--progress-secs 需要 1..3600 的整数 / --progress-secs needs an integer in 1..3600";
                        return o;
                    }
                    o.ProgressSecs = n;
                    continue;
                }
                if (string.Equals(key, "--simulate-wmi-arrival", StringComparison.OrdinalIgnoreCase))
                {
                    o.SimulateWmiArrival = NextValue(args, ref i);
                    continue;
                }
                if (string.Equals(key, "--simulate-removal", StringComparison.OrdinalIgnoreCase))
                {
                    o.SimulateRemoval = NextValue(args, ref i);
                    continue;
                }
                if (string.Equals(key, "--no-phantom-filter", StringComparison.OrdinalIgnoreCase))
                {
                    // 负对照专用：关掉「WMI 噪声识别」，让用例能变红 / negative control: disable phantom filtering
                    o.DisablePhantomFilter = true;
                    continue;
                }                if (string.Equals(key, "--network-debounce-secs", StringComparison.OrdinalIgnoreCase))
                {
                    string v = NextValue(args, ref i);
                    int n;
                    if (v == null || !int.TryParse(v, out n) || n < 0 || n > 86400)
                    {
                        o.ParseError = "--network-debounce-secs 需要 0..86400 的整数"; return o;
                    }
                    o.NetworkDebounceSecs = n;
                    continue;
                }
                if (string.Equals(key, "--config-wizard", StringComparison.OrdinalIgnoreCase))
                {
                    // 无值开关：进入交互式常驻盘向导 / a valueless switch that enters the interactive persistent volume wizard
                    o.Mode = RunMode.ConfigWizard;
                    continue;
                }
                if (string.Equals(key, "--config", StringComparison.OrdinalIgnoreCase))
                {
                    // 不带值 = 只读打印当前配置并退出；带值 = 覆盖配置路径
                    // no value means "print the current configuration and exit"; a value overrides the configuration path
                    if (i + 1 >= args.Length || (args[i + 1] != null && args[i + 1].TrimStart().StartsWith("--")))
                    {
                        o.ShowConfigOnly = true;
                        o.Mode = RunMode.PrintConfig;
                        continue;
                    }
                    string v = NextValue(args, ref i);
                    if (v == null) { o.ParseError = "--config 需要一个路径 / --config requires a path"; return o; }
                    o.ConfigPath = v;
                    continue;
                }                if (string.Equals(key, "--max-age-hours", StringComparison.OrdinalIgnoreCase))
                {
                    string v = NextValue(args, ref i);
                    double d;
                    if (v == null || !double.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out d) || d < 0 || d > 8760)
                    {
                        o.ParseError = "--max-age-hours 需要 0..8760 的数字（0 表示禁用）/ needs a number in 0..8760, 0 disables it";
                        return o;
                    }
                    o.MaxAgeHours = d;
                    continue;
                }                if (string.Equals(key, "--network-rescan-hours", StringComparison.OrdinalIgnoreCase))
                {
                    string v = NextValue(args, ref i);
                    double d;
                    if (v == null || !double.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out d) || d < 0 || d > 8760)
                    {
                        o.ParseError = "--network-rescan-hours 需要 0..8760 的数字"; return o;
                    }
                    // 仅保留解析：值记下来但不再驱动任何判定，启动时打一行 WARN
                    // parse only: the value is recorded but drives nothing, a WARN is logged at startup
                    o.NetworkRescanHours = d;
                    o.NetworkRescanHoursSet = true;
                    continue;
                }                if (string.Equals(key, "--simulate-arrival", StringComparison.OrdinalIgnoreCase))
                {
                    string v = NextValue(args, ref i);
                    string d = NormalizeDrive(v);
                    if (d == null) { o.ParseError = "--simulate-arrival 需要盘符 / requires a drive letter"; return o; }
                    o.SimulateArrival = d;
                    continue;
                }
                if (string.Equals(key, "--simulate-delay", StringComparison.OrdinalIgnoreCase))
                {
                    string v = NextValue(args, ref i);
                    int n;
                    if (v == null || !int.TryParse(v, out n) || n < 0 || n > 3600)
                    {
                        o.ParseError = "--simulate-delay 需要 0..3600 的整数"; return o;
                    }
                    o.SimulateDelaySecs = n;
                    continue;
                }
                if (string.Equals(key, "--no-startup-scan", StringComparison.OrdinalIgnoreCase))
                {
                    o.StartupScan = false;
                    continue;
                }
                if (string.Equals(key, "--no-wmi", StringComparison.OrdinalIgnoreCase))
                {
                    o.EnableWmi = false;
                    continue;
                }
                if (string.Equals(key, "--include", StringComparison.OrdinalIgnoreCase))
                {
                    string v = NextValue(args, ref i);
                    if (v == null) { o.ParseError = "--include 需要盘符列表 / --include requires a drive list"; return o; }
                    foreach (string part in v.Split(','))
                    {
                        string d = NormalizeDrive(part);
                        if (d == null) { o.ParseError = "--include 里有无法识别的盘符: " + part; return o; }
                        o.Include.Add(d);
                    }
                    continue;
                }
                if (string.Equals(key, "--fingerprint", StringComparison.OrdinalIgnoreCase))
                {
                    string v = NextValue(args, ref i);
                    if (v == null) { o.ParseError = "--fingerprint 需要一个值 / --fingerprint requires a value"; return o; }
                    o.Fingerprint = v;
                    continue;
                }
                if (string.Equals(key, "--poll-secs", StringComparison.OrdinalIgnoreCase))
                {
                    string v = NextValue(args, ref i);
                    int n;
                    if (v == null || !int.TryParse(v, out n) || n < 1 || n > 3600)
                    {
                        o.ParseError = "--poll-secs 需要 1..3600 的整数"; return o;
                    }
                    o.PollSecs = n;
                    continue;
                }
                if (string.Equals(key, "--heartbeat-secs", StringComparison.OrdinalIgnoreCase))
                {
                    string v = NextValue(args, ref i);
                    int n;
                    if (v == null || !int.TryParse(v, out n) || n < 1 || n > 3600)
                    {
                        o.ParseError = "--heartbeat-secs 需要 1..3600 的整数"; return o;
                    }
                    o.HeartbeatSecs = n;
                    continue;
                }
                if (string.Equals(key, "--fake-serial", StringComparison.OrdinalIgnoreCase))
                {
                    o.FakeSerial = NextValue(args, ref i);
                    continue;
                }
                if (string.Equals(key, "--fake-label", StringComparison.OrdinalIgnoreCase))
                {
                    o.FakeLabel = NextValue(args, ref i);
                    continue;
                }
                if (string.Equals(key, "--legacy-tag", StringComparison.OrdinalIgnoreCase))
                {
                    o.LegacyTag = true;
                    continue;
                }                if (string.Equals(key, "--child-stuck-seconds", StringComparison.OrdinalIgnoreCase))
                {
                    string v = NextValue(args, ref i);
                    int n;
                    if (v == null || !int.TryParse(v, out n) || n < 0 || n > 86400)
                    {
                        o.ParseError = "--child-stuck-seconds 需要 0..86400 的整数"; return o;
                    }
                    o.ChildStuckSeconds = n;
                    continue;
                }
                if (string.Equals(key, "--debounce-secs", StringComparison.OrdinalIgnoreCase))
                {
                    string v = NextValue(args, ref i);
                    int n;
                    if (v == null || !int.TryParse(v, out n) || n < 0 || n > 86400)
                    {
                        o.ParseError = "--debounce-secs 需要 0..86400 的整数"; return o;
                    }
                    o.DebounceSecs = n;
                    continue;
                }
                if (string.Equals(key, "--startup-delay", StringComparison.OrdinalIgnoreCase))
                {
                    string v = NextValue(args, ref i);
                    int n;
                    if (v == null || !int.TryParse(v, out n) || n < 0 || n > 3600)
                    {
                        o.ParseError = "--startup-delay 需要 0..3600 的整数"; return o;
                    }
                    o.StartupDelaySecs = n;
                    continue;
                }
                if (string.Equals(key, "--render", StringComparison.OrdinalIgnoreCase))
                {
                    string v = NextValue(args, ref i);
                    if (v == null) { o.ParseError = "--render 需要一个盘符 / --render requires a drive letter"; return o; }
                    o.OnceDrive = NormalizeDrive(v);
                    if (o.OnceDrive == null) { o.ParseError = "--render 的盘符无法识别: " + v; return o; }
                    o.Mode = RunMode.Render;
                    continue;
                }
                if (string.Equals(key, "--verify-links", StringComparison.OrdinalIgnoreCase))
                {
                    o.Mode = RunMode.VerifyLinks;
                    continue;
                }
                if (string.Equals(key, "--rules", StringComparison.OrdinalIgnoreCase))
                {
                    string v = NextValue(args, ref i);
                    if (v == null) { o.ParseError = "--rules 需要一个文件路径 / --rules requires a file path"; return o; }
                    o.RulesPath = v;
                    continue;
                }
                if (string.Equals(key, "--force-render", StringComparison.OrdinalIgnoreCase))
                {
                    o.ForceRender = true;
                    continue;
                }                if (string.Equals(key, "--no-render", StringComparison.OrdinalIgnoreCase))
                {
                    o.RenderAfterScan = false;
                    continue;
                }
                if (string.Equals(key, "--slow-ms", StringComparison.OrdinalIgnoreCase))
                {
                    string v = NextValue(args, ref i);
                    int n;
                    if (v == null || !int.TryParse(v, out n) || n < 0 || n > 10000)
                    {
                        o.ParseError = "--slow-ms 需要 0..10000 的整数 / --slow-ms needs an integer in 0..10000";
                        return o;
                    }
                    o.SlowMs = n;
                    continue;
                }
                if (string.Equals(key, "--max-entries", StringComparison.OrdinalIgnoreCase))
                {
                    string v = NextValue(args, ref i);
                    long n;
                    if (v == null || !long.TryParse(v, out n) || n < 0)
                    {
                        o.ParseError = "--max-entries 需要 >=0 的整数 / --max-entries needs an integer >= 0";
                        return o;
                    }
                    o.MaxEntries = n;
                    continue;
                }
                if (string.Equals(key, "--max-pages", StringComparison.OrdinalIgnoreCase))
                {                    string v = NextValue(args, ref i);
                    int n;
                    if (v == null || !int.TryParse(v, out n) || n < 0)
                    {
                        o.ParseError = "--max-pages 需要 >=0 的整数 / --max-pages needs an integer >= 0";
                        return o;
                    }
                    o.MaxPages = n;
                    continue;
                }
                if (string.Equals(key, "--timeout", StringComparison.OrdinalIgnoreCase))
                {                    string v = NextValue(args, ref i);
                    int n;
                    if (v == null || !int.TryParse(v, out n) || n < 100 || n > 600000)
                    {
                        o.ParseError = "--timeout 需要 100..600000 的整数 / --timeout needs an integer in 100..600000";
                        return o;
                    }
                    o.QueryTimeoutMs = n;
                o.TimeoutExplicit = true;
                    continue;
                }
                if (string.Equals(key, "--depth", StringComparison.OrdinalIgnoreCase))
                {
                    // 层数只在 1..5 之间有意义（折叠方案 A 的层数上限），越界直接报错而不是悄悄夹值
                    // the depth is only meaningful between 1 and 5 (the ceiling of folding plan A), so an out of range
                    // value is refused loudly instead of being silently clamped
                    string v = NextValue(args, ref i);
                    int n;
                    if (v == null || !int.TryParse(v, out n) || n < ConfigStore.MinIndexDepth || n > ConfigStore.MaxIndexDepth)
                    {
                        o.ParseError = "--depth 需要 " + ConfigStore.MinIndexDepth + ".." + ConfigStore.MaxIndexDepth +
                                       " 的整数 / --depth needs an integer in " + ConfigStore.MinIndexDepth +
                                       ".." + ConfigStore.MaxIndexDepth;
                        return o;
                    }
                    o.IndexDepth = n;
                    o.DepthExplicit = true;
                    continue;
                }

                // 未识别参数：明确报错而不是静默忽略 / unknown option: fail loudly instead of silently ignoring
                o.ParseError = "无法识别的参数 / unknown option: " + a;
                return o;
            }

            return o;
        }

        private static string NextValue(string[] args, ref int i)
        {
            if (i + 1 >= args.Length) return null;
            i++;
            return args[i];
        }

        // 把 "c" / "c:" / "c:\" 统一成 "C:" / normalize a drive argument to "X:"
        internal static string NormalizeDrive(string raw)
        {
            if (raw == null) return null;
            string s = raw.Trim();
            if (s.Length == 0) return null;
            // 只取盘符部分 / take the drive letter part only
            char letter = char.ToUpperInvariant(s[0]);
            if (letter >= 'A' && letter <= 'Z')
            {
                if (s.Length == 1 || s[1] == ':' || s[1] == '\\' || s[1] == '/') return letter + ":";
            }
            return null;
        }

        // 盘符 -> 根路径 "C:\" / drive letter to root path
        internal static string DriveRoot(string drive)
        {
            if (string.IsNullOrEmpty(drive)) return null;
            return drive.Substring(0, 1).ToUpperInvariant() + @":\";
        }
    }
}
