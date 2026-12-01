// Daemon.cs - 常驻守护（启动即扫一次 + 新设备接入扫描 + 子进程调度 + 心跳）
// Resident daemon: one scan at startup, scan on new device arrival, child-process dispatch, heartbeat
// 设计要点 / design notes:
//   1) 启动时不无条件重扫：状态为 complete 且卷指纹未变则跳过（C 盘 238 万条重扫要 10 分钟）
//      no unconditional rescan at startup: skip when the state is complete and the volume fingerprint is unchanged
//   2) 去抖：同一卷 60 秒内重复到达只处理一次；正在扫的卷不再起第二个子进程
//      debounce: repeated arrivals within 60 s are handled once; a volume already scanning is never duplicated
//   3) 子进程隔离：每个卷的扫描跑在独立子进程里，主守护只调度不干活
//      isolation: every volume scan runs in its own child process; the daemon only schedules
//   4) 孤儿策略：主守护被杀时，正在跑的子进程**继续跑完**（扫描幂等且可续跑，杀掉会浪费已扫结果）；
//      守护重启后靠「卷指纹 + 状态文件」识别已完成，不会重复扫描
//      orphan policy: a running child keeps going when the daemon is killed (scans are idempotent and resumable;
//      killing would waste the partial result); after a restart the fingerprint plus state file prevent a rescan
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;

namespace FastDiskInfo
{
    internal sealed class DaemonOptions
    {
        internal string OutRoot = @"C:\FastDiskInfo";
        internal string RulesPath;
        internal List<string> Include = new List<string>();   // 空 = 全部卷 / empty means every volume
        internal int PollSecs = 15;
        // 子进程单次查询超时：空载 15000 够用，有负载时不够（2026-11-12 实测在 offset=440000 处超时退出）。
        // 守护默认给 30000 ms：是原来的 2 倍，单页 8000 条在 15 秒内约 2000 条/秒的余量下再留一倍冗余，
        // 又不至于让一次真的卡死的查询等太久（超过 30 秒基本可判定 Everything 侧在重建索引）。
        // per-query timeout for the child process: 15000 is enough when idle but not under load (measured timeout at
        // offset 440000 on 2026-11-12). The daemon default is 30000 ms: twice the old value, which keeps a full page of
        // 8000 entries at about 2000/s with a 2x headroom, without letting a truly stuck query hang much longer.
        internal int QueryTimeoutMs = 30000;
        // 笔记层数：守护本身不用它，只负责透传给子进程（渲染发生在子进程里）
        // the note depth: the daemon does not use it itself, it only forwards it to the child, where rendering happens
        internal int IndexDepth = ConfigStore.DefaultIndexDepth;
        internal int HeartbeatSecs = 10;
        internal int DebounceSecs = 60;
        // 测试钩子：子进程僵死判定阈值（秒），0 = 使用默认 45 分钟 / test hook: stuck-child threshold in seconds
        internal int ChildStuckSeconds = 0;
        internal bool StartupScan = true;
        internal int StartupDelaySecs = 20;                   // 等虚拟盘（CloudDrive 等）挂载完成 / wait for virtual volumes to mount
        internal bool EnableWmi = true;

        // 测试钩子（默认关闭）：伪造设备到达事件，走同一个 OnArrival 处理链
        // test hook (off by default): fabricate an arrival event that goes through the same OnArrival path
        internal string SimulateArrival = null;
        // 网络卷（网盘）的去抖时长与「无移除配对时」的最短重扫间隔（小时）
        // network volumes: debounce length and the minimum rescan interval when no removal/arrival pair was seen
        internal int NetworkDebounceSecs = 600;
        // 已废弃：网盘不再按本阈值复查（2026-11-26 起改由 MaxAgeHours 统一管辖），值只用于启动告警
        // deprecated: network volumes are no longer refreshed by this threshold (MaxAgeHours governs them since
        // 2026-11-26); the value only feeds the startup warning
        internal double NetworkRescanHours = 6.0;
        // 用户是否显式给了 --network-rescan-hours / whether --network-rescan-hours was given explicitly
        internal bool NetworkRescanHoursSet = false;
        // 固定盘 / 可移动盘定期刷新阈值（小时），0 = 禁用 / periodic refresh threshold in hours, 0 disables it
        internal double MaxAgeHours = 0.0;
        // 常驻盘配置文件路径；null 用默认 <out>\\config.json / configuration path, null means the default <out>\\config.json
        internal string ConfigPath = null;
        // 命令行显式 --no-notify：守护也必须认它（此前守护只读配置，命令行开关被静默忽略）
        // an explicit --no-notify on the command line, which the daemon must honour too (it used to read only the
        // configuration, silently ignoring the command line switch)
        internal bool NoNotify = false;
        // 定期刷新的检查间隔：每小时查一次就够，不必跟着 15 秒的轮询跑
        // how often the age refresh is evaluated: once an hour is enough, no need to follow the 15 second poll
        internal int MaxAgeCheckSecs = 3600;
        // 测试钩子：伪造一条 WMI 来源的到达（用于验证噪声识别）/ test hook: fabricate a WMI-sourced arrival
        internal string SimulateWmiArrival = null;
        // 测试钩子：伪造一条移除事件（用于验证「移除 -> 到达」配对）/ test hook: fabricate a removal event
        internal string SimulateRemoval = null;
        // 负对照钩子：关掉噪声识别（用来证明用例会变红）/ negative-control hook: disable the phantom filter
        internal bool DisablePhantomFilter = false;
        internal int SimulateDelaySecs = 15;
    }

    internal sealed class DriveRuntime
    {
        internal string Drive = string.Empty;
        internal DateTime LastHandledUtc = DateTime.MinValue;
        internal DateTime LastScanStartUtc = DateTime.MinValue;
        internal DateTime LastScanEndUtc = DateTime.MinValue;
        internal string LastResult = string.Empty;
        internal Process Child;
        internal string ChildStartedAt = string.Empty;
        // FD-06：因「疑似有别的进程在扫」而退避的次数与下次允许尝试的时间
        // FD-06: how many times the volume was deferred because another process seemed to be scanning, and when to retry
        internal int DeferCount;
        internal DateTime DeferUntil = DateTime.MinValue;
    }

    internal static class Daemon
    {
        private static DaemonOptions s_opt;
        // 上一次定期到期检查的时间，用于把检查频率限制为每小时一次
        // timestamp of the last periodic due check, used to throttle it to once an hour
        private static DateTime s_lastAgeCheckUtc = DateTime.MinValue;
        // 当前生效的常驻盘配置；null 表示未加载（此时不做定期刷新）
        // the active persistent volume configuration; null means not loaded, in which case no periodic refresh happens
        private static VolumeConfig s_config;
        private static readonly Dictionary<string, DriveRuntime> s_runtime = new Dictionary<string, DriveRuntime>(StringComparer.OrdinalIgnoreCase);
        private static readonly List<string> s_queue = new List<string>();
    // 待合并的扫描完成事件：多卷几乎同时结束时合成一条气泡，避免连发刷屏
    // pending scan completions: several volumes finishing together collapse into one balloon instead of a burst
    private static readonly List<ScanOutcome> s_notifyPending = new List<ScanOutcome>();
    private static readonly object s_notifyLock = new object();
    private static System.Threading.Timer s_notifyTimer;
        // FD-04：WMI 回调与主循环之间的唯一通道（线程安全队列，只有主线程从里面取）
        // FD-04: the only channel between the WMI callback and the main loop; only the main thread drains it
        private static readonly System.Collections.Concurrent.ConcurrentQueue<VolumeEvent> s_eventQueue =
            new System.Collections.Concurrent.ConcurrentQueue<VolumeEvent>();
        private static HeartbeatState s_heartbeat;
        private static string s_stateDir;

        // FD-16：单实例互斥名。Global\ 前缀让它跨登录会话生效；后缀是输出根路径的 FNV-1a 哈希，
        // 保证不同输出根的守护互不干扰。
        // FD-16: the singleton mutex name. The Global\ prefix makes it effective across logon sessions, and the
        // trailing FNV-1a hash of the output root keeps daemons with different output roots independent.
        private static string s_mutexName;
        internal static string MutexNameFor(string outRoot)
        {
            string key = (outRoot ?? string.Empty).ToLowerInvariant();
            uint hash = 2166136261u;
            foreach (char c in key)
            {
                hash ^= (byte)(c & 0xFF);
                hash *= 16777619u;
            }
            return @"Global\FastDiskInfo.Daemon." + hash.ToString("x8", System.Globalization.CultureInfo.InvariantCulture);
        }
        internal static int Run(DaemonOptions opt)
        {
            s_opt = opt;
            // 通知信令的落点：守护自己可能带 --out，覆盖配置里解析出来的值
            // where the notification signalling goes: the daemon may carry its own --out, overriding whatever the
            // configuration resolved to
            ScanNotify.OutRoot = opt.OutRoot;
            // 常驻盘配置：首次运行（文件不存在）在非交互环境写空配置；交互环境只提示
            // persistent volume configuration: a first run writes an empty file when non-interactive and only prints a
            // hint when interactive
            string cfgPath = string.IsNullOrEmpty(opt.ConfigPath) ? ConfigStore.DefaultPath(opt.OutRoot) : opt.ConfigPath;
            ConfigStore.HandleFirstRun(cfgPath);
            s_config = ConfigStore.Load(cfgPath);
    // 扫描完成通知：配置默认开，守护给子进程传 --no-notify，由这里合并后统一弹
    // scan notifications: on by default; children get --no-notify and this process batches one balloon
            ScanNotify.Enabled = ScanNotify.ResolveEnabled(s_config, opt.NoNotify);
            if (s_config == null) s_config = new VolumeConfig();
            // 打印一次配置来源与常驻盘清单，让人一眼看出「它认了哪些盘」
            // print the configuration source and the persistent volume list once, so it is obvious which volumes it honours
            Log.Info("[config] 配置路径 / config path: " + cfgPath + " 常驻盘 / persistent=" + s_config.PersistentVolumes.Count);
            if (s_config.PersistentVolumes.Count == 0)
            {
                Log.Info("[config] 尚无常驻盘：定期刷新不会作用于任何盘（未勾选的盘仍按插拔事件与指纹决定是否扫描）/ " +
                         "no persistent volume yet: the periodic refresh applies to nothing, while arrival plus " +
                         "fingerprint still decide scans for every other volume");
            }
            else
            {
                for (int ci = 0; ci < s_config.PersistentVolumes.Count; ci++)
                {
                    PersistentVolume pv = s_config.PersistentVolumes[ci];
                    if (pv == null) continue;
                    Log.Info("[config] 常驻盘 / persistent volume [" + (ci + 1) + "] serial=" + pv.Serial +
                             " label=" + pv.Label + " letter=" + pv.Letter + " type=" + pv.DriveType +
                             " addedAt=" + pv.AddedAt);
                }
            }
            // --network-rescan-hours 自 2026-11-26 起不再生效：网盘改由 --max-age-hours 统一管辖。
            // 保留解析只为避免老配置直接报错退出，这里显式告警，免得有人以为它还在起作用。
            // --network-rescan-hours has had no effect since 2026-11-26: network volumes are governed by
            // --max-age-hours now. Parsing is kept so old configurations do not fail to start; this WARN makes it clear.
            string obsoleteNote = ObsoleteNetworkRescanNote(opt);
            if (obsoleteNote != null) Log.Warn(obsoleteNote);
            if (opt.ChildStuckSeconds > 0)
            {
                // 测试钩子同时缩短「状态停滞」阈值，便于用几秒钟验证回收逻辑
                // the test hook shortens the stale-state threshold too, so reaping can be verified within seconds
                ChildStuckAfter = TimeSpan.FromSeconds(opt.ChildStuckSeconds);
                ChildStateStaleAfter = TimeSpan.FromSeconds(Math.Min(opt.ChildStuckSeconds, 5));
            }            s_stateDir = Path.Combine(opt.OutRoot, "_state");
            if (!Directory.Exists(s_stateDir)) Directory.CreateDirectory(s_stateDir);

            // 单实例：同一份输出根只允许一个守护 / singleton: one daemon per output root
            // FD-16：改用 Global\（跨登录会话也互斥，实测本机受限令牌下可创建），并带上输出根哈希，
            // 使「同一份输出根只允许一个守护」这条注释真正成立（不同 --out 的守护可以共存）。
            // FD-16: use Global\ (mutual exclusion across logon sessions; creation verified under the restricted token)
            // plus a hash of the output root, so "one daemon per output root" is what the code actually enforces.
            if (string.IsNullOrEmpty(s_mutexName)) s_mutexName = MutexNameFor(opt.OutRoot);
            var mutex = new Mutex(false, s_mutexName);
            bool acquired = false;
            try
            {
                acquired = mutex.WaitOne(0);
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }
            if (!acquired)
            {
                Log.Error("[daemon] 已有守护在运行，本实例退出 / another daemon is already running, exiting");
                return 12;
            }

            s_heartbeat = new HeartbeatState();
            s_heartbeat.Version = Program.AppVersion;
            s_heartbeat.StartedUtc = DateTime.UtcNow;

            Log.Info(string.Format(CultureInfo.InvariantCulture,
                "[daemon] 启动 / starting version={0} out='{1}' include=[{2}] poll={3}s heartbeat={4}s debounce={5}s startupScan={6}",
                Program.AppVersion, opt.OutRoot, string.Join(",", opt.Include.ToArray()),
                opt.PollSecs, opt.HeartbeatSecs, opt.DebounceSecs, opt.StartupScan));

            // 引擎汇总：首次判定前先说明「当前机器会用哪个引擎」，便于排查「这次为什么慢」
            // an engine summary before the first decision, so a slow run can be explained at a glance
            Log.Info("[daemon] 扫描引擎 / scan engine: " + SettingsForm.EngineStatusText());

            var poll = new PollVolumeWatcher();
            poll.Prime();
            // 交给事件处理做「噪声识别」的交叉核对 / handed to the event handler so it can cross-check phantom arrivals
            s_poll = poll;

            WmiVolumeWatcher wmi = null;
            if (opt.EnableWmi)
            {
                // FD-04：WMI 回调跑在 WMI/线程池线程上，绝不在这里改共享结构；只入队，由主循环单线程消费
                // FD-04: the WMI callback runs on a WMI/thread-pool thread; it must not touch shared state here.
                // It only enqueues, and the main loop drains the queue on its own thread.
                wmi = new WmiVolumeWatcher(delegate(VolumeEvent ev) { s_eventQueue.Enqueue(ev); });
                if (!wmi.TryStart())
                {
                    s_heartbeat.WatchMode = "poll (wmi failed: " + (wmi.InitError ?? "unknown") + ")";
                }
                else
                {
                    s_heartbeat.WatchMode = "wmi+poll";
                }
            }
            else
            {
                s_heartbeat.WatchMode = "poll";
            }

            Heartbeat.Write(s_stateDir, s_heartbeat);

            try
            {
                // ---- 启动即扫一次（只扫未完成或指纹变化的卷）/ one startup scan, only for unfinished or changed volumes
                if (opt.StartupScan)
                {
                    if (opt.StartupDelaySecs > 0)
                    {
                        Log.Info("[daemon] 启动扫描前等待 " + opt.StartupDelaySecs + " 秒（等虚拟盘挂载）/ waiting before the startup scan");
                        Thread.Sleep(opt.StartupDelaySecs * 1000);
                    }
                    StartupScanPass();
                }

                DateTime lastHeartbeat = DateTime.UtcNow;

                // ---- 测试钩子：伪造两次到达（第二次用于验证去抖）/ test hook: two fabricated arrivals (the second proves debounce)
                if (!string.IsNullOrEmpty(opt.SimulateArrival))
                {
                    Log.Warn("[test] 伪造到达事件已启用（真实热插拔未覆盖）/ fabricated arrival enabled (real hot-plug not covered)");
                    Thread.Sleep(opt.SimulateDelaySecs * 1000);

                    var sim1 = new VolumeEvent();
                    sim1.Kind = VolumeEventKind.Arrival;
                    sim1.Drive = opt.SimulateArrival;
                    sim1.Source = "simulated";
                    OnArrival(sim1);


                    Thread.Sleep(5000);

                    var sim2 = new VolumeEvent();
                    sim2.Kind = VolumeEventKind.Arrival;
                    sim2.Drive = opt.SimulateArrival;
                    sim2.Source = "simulated(dup)";
                    OnArrival(sim2);
                }

                // 测试钩子：伪造「移除」与「WMI 来源的到达」（独立于 --simulate-arrival，用于验证噪声识别与配对规则）
                // test hooks: fabricate a removal and a WMI-sourced arrival, independent of --simulate-arrival
                if (!string.IsNullOrEmpty(opt.SimulateRemoval) || !string.IsNullOrEmpty(opt.SimulateWmiArrival))
                {
                    if (opt.SimulateDelaySecs > 0) Thread.Sleep(opt.SimulateDelaySecs * 1000);
                    if (!string.IsNullOrEmpty(opt.SimulateRemoval))
                    {
                        Log.Warn("[test] 伪造移除事件 / fabricated removal: " + opt.SimulateRemoval);
                        NoteRemoval(opt.SimulateRemoval);
                    }
                    if (!string.IsNullOrEmpty(opt.SimulateWmiArrival))
                    {
                        Log.Warn("[test] 伪造 WMI 到达事件 / fabricated WMI arrival: " + opt.SimulateWmiArrival);
                        var simWmi = new VolumeEvent();
                        simWmi.Kind = VolumeEventKind.Arrival;
                        simWmi.Drive = opt.SimulateWmiArrival;
                        simWmi.Source = "wmi";
                        OnArrival(simWmi);
                    }
                }

                // ---- 主循环 / main loop ----
                while (true)
                {
                    // 0) 消费 WMI 投递的事件（主线程独占共享状态）/ drain the events the WMI thread enqueued
                    VolumeEvent queued;
                    while (s_eventQueue.TryDequeue(out queued))
                    {
                        if (queued.Kind == VolumeEventKind.Arrival) OnArrival(queued);
                        else if (queued.Kind == VolumeEventKind.Removal)
                        {
                            Log.Info("[wmi] 卷移除 / volume removed: " + queued.Drive);
                            NoteRemoval(queued.Drive);
                        }
                        else Log.Info("[wmi] 其它卷事件，忽略 / other volume event ignored: " + queued.Kind);
                    }

                    // 1) 轮询兜底 / polling fallback
                    foreach (VolumeEvent ev in poll.Check())
                    {
                        if (ev.Kind == VolumeEventKind.Arrival) OnArrival(ev);
                        else if (ev.Kind == VolumeEventKind.Removal)
                        {
                            Log.Info("[poll] 卷离线 / volume removed: " + ev.Drive);
                            NoteRemoval(ev.Drive);
                        }
                    }
                    // 2) 处理排队中的扫描 / handle queued scans
                    PumpQueue();

                    // 2b) 定期刷新检查（默认每小时一次，未设 --max-age-hours 时直接返回）
                    // 2b) periodic refresh check, once an hour by default; returns immediately without --max-age-hours
                    AgeRefreshPass();

                    // 3) 回收已结束的子进程 / reap finished children
                    KillStuckChildren();
                    ReapChildren();

                    // 4) 心跳 / heartbeat
                    if ((DateTime.UtcNow - lastHeartbeat).TotalSeconds >= opt.HeartbeatSecs)
                    {
                        lastHeartbeat = DateTime.UtcNow;
                        s_heartbeat.PendingScans = s_queue.Count;
                        s_heartbeat.DrivesManaged = ManagedDrives().Count;
                        Heartbeat.Write(s_stateDir, s_heartbeat);
                    }

                    Thread.Sleep(opt.PollSecs * 1000);
                }
            }
            finally
            {
                if (wmi != null) wmi.Dispose();
                try { mutex.ReleaseMutex(); } catch { }
                try { mutex.Dispose(); } catch { }
            }
        }


        // 定期刷新的候选判定：指纹一致、状态 complete、属于固定盘或可移动盘、且距上次收尾超过阈值
        // candidate test for the periodic refresh: matching fingerprint, complete state, fixed or removable volume, and
        // finishedAt older than the threshold
        private static bool IsAgeRefreshCandidate(string drive, ScanStateFile st, out string why)
        {
            why = null;
            if (s_opt == null || s_opt.MaxAgeHours <= 0) return false;
            if (st == null || st.ScanState != "complete" || string.IsNullOrEmpty(st.FinishedAt)) return false;
            // 定期刷新作用于「用户勾选的常驻盘」与「全部网盘」：
            // 2026-11-26 规则变更后，网盘禁止设为常驻盘，但网盘同样由 --max-age-hours 管辖（本机 15 天），
            // 所以这里对网盘放行；其余未勾选的固定/可移动盘维持既有行为（插入到达 -> 指纹比对 -> 决定是否扫）。
            // The periodic refresh applies to user-selected persistent volumes and to every network volume: since the
            // 2026-11-26 rule change network volumes can no longer be persistent yet they are still governed by
            // --max-age-hours (15 days here), so they pass here; other non-persistent fixed/removable volumes keep the
            // current behaviour: arrival, fingerprint comparison, then a decision whether to scan.
            DriveType type;
            if (!TryGetDriveType(drive, out type)) return false;
            bool persistent = s_config != null && s_config.IsPersistent(VolumeIdentity.Serial8(drive));
            if (!persistent && type != DriveType.Network) return false;
            if (!ScanPolicy.IsAgeRefreshScope(type)) return false;
            DateTime now = DateTime.UtcNow;
            double hours;
            if (!ScanPolicy.TryGetScanAgeHours(st.FinishedAt, now, out hours)) return false;
            if (hours < s_opt.MaxAgeHours) return false;
            why = string.Format(CultureInfo.InvariantCulture,
                "距上次扫描 {0:F1} 天，超过阈值 {1:F1} 天 / last scan {0:F1} days ago, threshold {1:F1} days",
                hours / 24.0, s_opt.MaxAgeHours / 24.0);
            return true;
        }

        // 取盘类型；取不到（卷刚拔掉等）返回 false，调用方按「不处理」对待
        // reads the drive type; a volume that just disappeared yields false and callers treat it as "leave alone"
        private static bool TryGetDriveType(string drive, out DriveType type)
        {
            type = DriveType.Unknown;
            try
            {
                type = new DriveInfo(drive.Substring(0, 1)).DriveType;
                return true;
            }
            catch
            {
                return false;
            }
        }

        // 周期性到期检查：默认每小时跑一次（opt.MaxAgeCheckSecs），避免跟着 15 秒轮询白算。
        // 关键安全点：只遍历 ManagedDrives()，它只返回 IsReady 的卷——拔掉的 U 盘根本不在列表里，
        // 因此绝不会对不在线的盘反复 spawn。
        // Periodic due check, once per hour by default (opt.MaxAgeCheckSecs) so it does not run on every 15 second poll.
        // Key safety property: it only walks ManagedDrives(), which returns ready volumes only, so an unplugged USB disk
        // never appears here and can never be spawned repeatedly.
        private static void AgeRefreshPass()
        {
            if (s_opt == null || s_opt.MaxAgeHours <= 0) return;
            DateTime now = DateTime.UtcNow;
            if (s_lastAgeCheckUtc != DateTime.MinValue &&
                (now - s_lastAgeCheckUtc).TotalSeconds < s_opt.MaxAgeCheckSecs) return;
            s_lastAgeCheckUtc = now;

            int due = 0;
            foreach (string drive in ManagedDrives())
            {
                DriveRuntime rt = GetRuntime(drive);
                // 正在扫的卷不重复入队：幂等由这里和 Enqueue 的去重共同保证
                // a volume with a live child is never queued again; idempotency comes from this check plus Enqueue dedupe
                if (rt.Child != null && !rt.Child.HasExited) continue;
                ScanStateFile st = LoadState(drive);
                string why;
                if (!IsAgeRefreshCandidate(drive, st, out why)) continue;
                due++;
                Log.Info(string.Format(CultureInfo.InvariantCulture,
                    "[max-age] {0} 到期，重新扫描（{1}）/ due for a periodic refresh: {1}", drive, why));
                Enqueue(drive, "max-age");
            }
            // 每次检查都留一条汇总：让运维能确认「到期几个、离线几个」，离线卷不会产生任何 spawn
            // one summary per check so operators can confirm "how many due, how many offline"; offline volumes never spawn
            Log.Info(string.Format(CultureInfo.InvariantCulture,
                "[max-age] 定期检查完成：常驻 {0} 个卷，到期 {1} 个，纳入范围但当前不在线 {2} 个 / check done: {0} persistent, {1} due, {2} offline",
                s_config == null ? 0 : s_config.PersistentVolumes.Count, due, CountIncludedOffline()));
        }

        // 统计「纳入范围但当前不在线」的卷数量，仅供日志汇总，不触发任何动作
        // counts included-but-offline volumes for the log summary only; it never triggers any action
        private static int CountIncludedOffline()
        {
            int n = 0;
            for (char c = 'A'; c <= 'Z'; c++)
            {
                string drive = c + ":";
                if (!IsIncluded(drive)) continue;
                try
                {
                    var di = new DriveInfo(c.ToString());
                    if (!di.IsReady) n++;
                }
                catch
                {
                    n++;
                }
            }
            return n;
        }
        // ---- 启动扫描判定 / startup scan decision ----
        private static void StartupScanPass()
        {
            foreach (string drive in ManagedDrives())
            {
                DriveRuntime rt = GetRuntime(drive);
                ScanStateFile st = LoadState(drive);
                string fp = Fingerprint(drive);

                // complete 必须带 finishedAt 才算真的完成：状态文件里 complete 却没有收尾时间的（C: 2026-11-13 那种），
                // 一律当作未完成重新扫描，这就是「自动治愈」既有坏状态的入口
                // a complete state only counts when it carries a finishedAt; a state that claims completion without ever
                // finishing (the C: case of 2026-11-13) is treated as unfinished and rescanned, which self-heals old state files
                bool stateComplete = st != null && st.ScanState == "complete";
                bool stateDated = stateComplete && !string.IsNullOrEmpty(st.FinishedAt);
                if (stateComplete && !stateDated)
                {
                    Log.Warn("[startup] " + drive + " 状态写着 complete 但没有 finishedAt，视为未完成，将重新扫描 / " +
                             "state claims complete without a finishedAt, treating it as unfinished and rescanning");
                    rt.LastResult = "rescan(complete-without-finishedAt)";
                }
                                // 指纹比较统一走 ScanPolicy.FingerprintEqual：容量字段为 0（网盘未就绪）时该字段不计入比较，
                // 否则「上次 0 / 这次真实容量」会被判成换了盘而白扫（详见 ScanPolicy 注释）
                // fingerprint comparison goes through ScanPolicy.FingerprintEqual so a zero capacity (network volume not
                // ready) is ignored instead of looking like a different disk
                if (stateDated && ScanPolicy.FingerprintEqual(st.Fingerprint, fp))
                {
                    // 指纹没变但可能已过期：固定盘 / 可移动盘距上次收尾超过 --max-age-hours 就重扫；
                    // 网络盘不参与这条规则（仍走 NetworkRescanHours），否则 15 天阈值会把 6 小时覆盖掉
                    // the fingerprint matches but the scan may be stale: fixed and removable volumes are rescanned once
                    // finishedAt is older than --max-age-hours. Network volumes are excluded so their 6 hour rule stays.
                    string ageWhy;
                    if (IsAgeRefreshCandidate(drive, st, out ageWhy))
                    {
                        Log.Info(string.Format(CultureInfo.InvariantCulture,
                            "[startup] {0} 需要扫描（{1}）/ needs a scan: {1}", drive, ageWhy));
                        rt.LastResult = "rescan(max-age)";
                        Enqueue(drive, "startup:max-age");
                        continue;
                    }
                    Log.Info(string.Format(CultureInfo.InvariantCulture,
                        "[startup] {0} 已完成且卷指纹未变，跳过 / already complete with unchanged fingerprint, skip (fingerprint={1})", drive, fp));
                    rt.LastResult = "skipped(complete)";
                    continue;
                }

                string reason;
                if (st == null) reason = "no state";
                else if (st.ScanState != "complete") reason = "state=" + st.ScanState;
                else reason = "fingerprint changed";

                Log.Info(string.Format(CultureInfo.InvariantCulture,
                    "[startup] {0} 需要扫描（{1}）/ needs a scan: {1}", drive, reason));
                Enqueue(drive, "startup:" + reason);
            }
        }

        // ---- 事件处理 / event handling ----
        // 上一轮轮询快照（用于识别「其实没插拔」的 WMI 噪声）/ the last polling snapshot, used to reject phantom arrivals
        private static PollVolumeWatcher s_poll;
        // 最近一次「移除」事件时间（网络卷要用它做「移除 -> 到达」配对）/ last removal time per drive, for the network pairing rule
        private static readonly Dictionary<string, DateTime> s_lastRemovalUtc =
            new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        private static void NoteRemoval(string drive)
        {
            if (string.IsNullOrEmpty(drive)) return;
            s_lastRemovalUtc[drive] = DateTime.UtcNow;
        }

        // 网络卷的重扫规则：必须见过「移除 -> 到达」配对，否则视为噪声（交给 --max-age-hours 定期复查）。
        // 2026-11-26 规则变更：网盘不再按 --network-rescan-hours（原默认 6 小时）复查，改由 --max-age-hours 管辖
        // （本机 360 小时 = 15 天），所以这里删掉了「距上次扫描超过 N 小时就放行」的旧分支——网盘的定期刷新
        // 统一由 IsAgeRefreshCandidate + 每小时到期检查承担。
        // network volumes only rescan after a real removal/arrival pair, otherwise the arrival counts as noise and the
        // periodic --max-age-hours check takes over. Rule change on 2026-11-26: network volumes no longer refresh on
        // --network-rescan-hours (6 hours by default) but on --max-age-hours (360 hours here), so the old "older than N
        // hours means allow" branch is gone; the periodic refresh is IsAgeRefreshCandidate plus the hourly due check.
        private static bool NetworkArrivalAllowed(string drive, DriveRuntime rt, out string why)
        {
            why = null;
            DateTime lastRemoval;
            if (s_lastRemovalUtc.TryGetValue(drive, out lastRemoval) &&
                (rt.LastHandledUtc == DateTime.MinValue || lastRemoval > rt.LastHandledUtc))
            {
                // 见过移除，说明确实重连过 / a removal was seen, so the volume really reconnected
                return true;
            }
            if (rt.LastHandledUtc == DateTime.MinValue) return true;
            why = string.Format(CultureInfo.InvariantCulture,
                "网络卷没有移除配对（本卷不再按 --network-rescan-hours 复查，定期刷新改由 --max-age-hours 管辖）/ " +
                "no removal pair for this network volume; it is no longer refreshed by --network-rescan-hours but by --max-age-hours");
            return false;
        }

        private static void OnArrival(VolumeEvent ev)
        {
            // 心跳的 LastEvent 只在「事件真的被处理」之后写（见方法末尾）。以前在入口处就写，
            // 于是被去抖或忽略吞掉的重复事件会把心跳标签覆盖成与日志不一致的样子。
            // The heartbeat LastEvent is written only for events that are actually handled (see the end of this method).
            // It used to be written on entry, so ignored duplicates overwrote the label and made it disagree with the log.
            if (string.IsNullOrEmpty(ev.Drive))
            {
                // WMI 有时给不出盘符，用轮询补齐 / WMI sometimes has no drive name; let polling fill the gap
                Log.Info("[event] 到达事件无盘符，交给轮询处理 / arrival without a drive name, handled by polling");
                return;
            }
            if (!IsIncluded(ev.Drive))
            {
                Log.Info("[event] " + ev.Drive + " 不在 --include 范围内，忽略 / not included, ignored");
                return;
            }

            DriveRuntime rt = GetRuntime(ev.Drive);

            // 是否见过「移除 -> 到达」配对：见过就说明这块盘确实离开过又重新出现，绝不能因为
            // 「轮询快照里它还在」（快照还没来得及刷新）而把它当噪声丢掉——那会把热插拔修死。
            // Whether a removal/arrival pair was seen: if so the drive really went away and came back, so it must never
            // be dropped as noise just because the polling snapshot still contains it (that would break hot-plug).
            DateTime removalAt;
            bool paired = s_lastRemovalUtc.TryGetValue(ev.Drive, out removalAt) &&
                          (rt.LastHandledUtc == DateTime.MinValue || removalAt > rt.LastHandledUtc);

            // 修法 1：WMI 的卷级到达事件在 PnP 重枚举时会给所有挂载卷各发一条（网络卷也在内）。
            // 若该盘符在上一次轮询快照里就已经存在且没有移除记录，说明它根本没有离开过，判为噪声。
            // Fix 1: WMI volume-level arrival events are broadcast to every mounted volume during PnP re-enumeration.
            // If the drive was already in the previous snapshot and no removal was seen, it never went away: noise.
            if (!s_opt.DisablePhantomFilter && !paired &&
                string.Equals(ev.Source, "wmi", StringComparison.OrdinalIgnoreCase) && s_poll != null && s_poll.IsSteady(ev.Drive))
            {
                Log.Info("[event] " + ev.Drive + " 到达（wmi）判为噪声：该盘在上一次轮询快照里一直存在且没有移除记录，不触发扫描 / " +
                         "phantom arrival rejected: the drive has been in the polling snapshot all along and no removal was seen");
                return;
            }
            // 修法 3：网络卷额外约束 + 更长的去抖 / Fix 3: extra constraints and a longer debounce for network volumes
            bool isNetwork;
            try
            {
                isNetwork = new DriveInfo(ev.Drive.Substring(0, 1)).DriveType == DriveType.Network;
            }
            catch
            {
                isNetwork = false;
            }

            int debounceSecs = isNetwork ? s_opt.NetworkDebounceSecs : s_opt.DebounceSecs;
            double ageSec = (DateTime.UtcNow - rt.LastHandledUtc).TotalSeconds;
            if (rt.LastHandledUtc != DateTime.MinValue && ageSec < debounceSecs)
            {
                Log.Info(string.Format(CultureInfo.InvariantCulture,
                    "[debounce] {0} arrival ignored (scanned {1:F0}s ago, debounce {2}s, network={3})",
                    ev.Drive, ageSec, debounceSecs, isNetwork));
                return;
            }

            if (isNetwork)
            {
                string why;
                if (!NetworkArrivalAllowed(ev.Drive, rt, out why))
                {
                    Log.Info("[event] " + ev.Drive + " 到达被网络卷规则拦下 / network arrival suppressed: " + why);
                    return;
                }
            }

            if (rt.Child != null && !rt.Child.HasExited)
            {
                Log.Info("[event] " + ev.Drive + " 正在扫描中，忽略重复到达 / already scanning, duplicate arrival ignored");
                return;
            }

            // 只有真的被处理的事件才写心跳标签 / only handled events update the heartbeat label
            s_heartbeat.LastEventAt = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
            s_heartbeat.LastEvent = string.Format(CultureInfo.InvariantCulture, "{0} {1} ({2})",
                ev.Kind, ev.Drive, ev.Source);

            Log.Info(string.Format(CultureInfo.InvariantCulture,
                "[event] {0} 到达（{1}），安排扫描 / arrival, scheduling a scan", ev.Drive, ev.Source));
            Enqueue(ev.Drive, "arrival:" + ev.Source);
        }

        private static void Enqueue(string drive, string reason)
        {
            if (!s_queue.Contains(drive)) s_queue.Add(drive);
            Log.Info("[queue] " + drive + " 入队（" + reason + "）/ queued");
            PumpQueue();
        }

        // ---- 子进程调度 / child dispatch ----
        // FD-06：退避上限（累计 10 次 x 最多 600 秒 ≈ 判断僵死的门槛）/ FD-06: deferral cap before declaring the running state stale
        private const int MaxDeferrals = 10;

        private static void PumpQueue()
        {
            for (int i = 0; i < s_queue.Count; i++)
            {
                string drive = s_queue[i];
                DriveRuntime rt = GetRuntime(drive);

                if (rt.Child != null && !rt.Child.HasExited) continue;

                if (!Directory.Exists(ArgParser.DriveRoot(drive)))
                {
                    Log.Warn("[queue] " + drive + " 已不存在，出队 / no longer present, dropped");
                    s_queue.RemoveAt(i);
                    i--;
                    continue;
                }

                // 别的进程正在扫同一卷？看状态文件的更新时间 / is another process scanning this volume?
                // FD-06：这里以前直接 RemoveAt 把卷彻底移出队列，导致该卷永久停在 running 且永不重排。
                // 现在改为「保留在队列 + 退避重试」，退避次数过多才判为僵死并强制续跑。
                // FD-06: this used to RemoveAt the volume from the queue, leaving it stuck in "running" forever.
                // Now it stays queued with a backoff, and only after too many deferrals is it treated as stale.
                if (rt.DeferUntil > DateTime.Now)
                {
                    continue;
                }

                ScanStateFile st = LoadState(drive);
                if (st != null && st.ScanState == "running")
                {
                    // FD-19：统一用 UTC 比较（ParseStamp 兼容旧的本地时间戳）
                    // FD-19: compare in UTC; ParseStamp also understands legacy local timestamps
                    DateTime updatedUtc = ScanStateFile.ParseStamp(st.UpdatedAt);
                    if (updatedUtc != DateTime.MinValue
                        && (DateTime.UtcNow - updatedUtc).TotalSeconds < 300)
                    {
                        rt.DeferCount++;
                        if (rt.DeferCount <= MaxDeferrals)
                        {
                            int backoff = Math.Min(600, 30 * rt.DeferCount);
                            rt.DeferUntil = DateTime.Now.AddSeconds(backoff);
                            Log.Info("[queue] " + drive + " 有其它进程在扫（state=running, " +
                                     (int)(DateTime.UtcNow - updatedUtc).TotalSeconds + " 秒前更新），保留在队列并退避 " +
                                     backoff + " 秒（第 " + rt.DeferCount + " 次）/ kept in queue, deferring " + backoff + "s");
                            continue;
                        }

                        // 累计退避超过上限仍不见进展：判定为僵死状态，改写 interrupted 让它走续跑
                        Log.Error("[queue] " + drive + " 连续 " + rt.DeferCount + " 次因 state=running 退避，判定僵死并强制续跑 / stale running state, forcing a resume");
                        st.ScanState = "interrupted";
                        st.LastError = "daemon: state stayed running with no progress; forced resume";
                        try { st.Save(ScanStateFile.PathFor(s_stateDir, VolumeIdentity.Key(drive))); } catch { }
                    }
                }
                else if (rt.DeferCount > 0 && st != null && st.ScanState == "complete" && !string.IsNullOrEmpty(st.FinishedAt))
                {
                    rt.DeferCount = 0;
                }

                if (TrySpawnChild(drive, rt, st))
                {
                    s_queue.RemoveAt(i);
                    i--;
                }
            }
        }

        private static bool TrySpawnChild(string drive, DriveRuntime rt, ScanStateFile st)
        {
            try
            {
                string exe = System.Reflection.Assembly.GetEntryAssembly().Location;
                var args = new List<string>();
                args.Add("--once");
                args.Add(drive);
                args.Add("--out");
                args.Add(s_opt.OutRoot);
                if (!string.IsNullOrEmpty(s_opt.RulesPath))
                {
                    args.Add("--rules");
                    args.Add(s_opt.RulesPath);
                }
                args.Add("--fingerprint");
                args.Add(Fingerprint(drive));
                // 单次查询超时透传给子进程：不传的话子进程用 15000，有负载时会在深偏移处超时退出
                // forward the per-query timeout to the child: without it the child uses 15000 and dies on deep offsets under load
                args.Add("--timeout");
                args.Add(s_opt.QueryTimeoutMs.ToString(CultureInfo.InvariantCulture));
                // 层数透传：与 --timeout 同一套写法，子进程只有拿到它才会按配置的层数建笔记
                // forward the depth the same way --timeout is forwarded: only then will the child build notes at the
                // configured depth instead of the built-in default
                args.Add("--depth");
                args.Add(ConfigStore.ClampIndexDepth(s_opt.IndexDepth).ToString(CultureInfo.InvariantCulture));
                // 引擎：整盘默认强制直枚举（Everything 分页在整盘上几乎走不动，见 ScanPolicy.ResolveSpawnEngine）
                // the engine: whole volumes are forced to the direct enumerator by default; see ResolveSpawnEngine
                bool hasSubtree = st != null && st.Engine == "direct" && !string.IsNullOrEmpty(st.Subtree);
                string engineSource;
                string spawnEngine = ScanPolicy.ResolveSpawnEngine(
                    s_config == null ? "auto" : s_config.ScanEngine, hasSubtree, out engineSource);
                if (!string.IsNullOrEmpty(spawnEngine))
                {
                    args.Add("--engine");
                    args.Add(spawnEngine);
                }
                Log.Info("[engine] " + drive + " " + (hasSubtree ? "子树 / subtree" : "整盘 / whole volume") +
                         " -> " + (string.IsNullOrEmpty(spawnEngine) ? "默认判定 / default" : spawnEngine) +
                         "（来源 / source: " + engineSource + "）");
                // 气泡由守护主进程统一发（同一轮多卷才能合并），子进程一律静默
                // the balloon is shown by the daemon so several volumes can be merged; children stay silent
                args.Add("--no-notify");
                // 续跑：everything 引擎也有续跑能力（按清单行数当锚点），因此不再只对直枚举续跑；
                // 否则 C: 这种整卷 2.5M 条的卷一旦中断就只能从头再来
                // resume: the Everything engine resumes too (the inventory line count is the anchor), so do not restrict it
                // to the direct engine any more; otherwise a 2.5M-entry volume like C: restarts from zero on every interrupt
                // 上次没扫完 → 续跑（两个引擎都支持；子树只对直枚举有意义）
                // 只有直枚举写下的状态才续跑：别的引擎（Everything 分页）的 counters 与 queue 是两套口径，
                // 混在一起会把脏计数当成最终结果（2026-11-28 线上 C: 事故）
                // only resume state written by the direct engine: another engine's counters and this queue follow
                // different accounting and mixing them accepts dirty numbers as the result (live incident, 2026-11-28)
                bool resumableEngine = st == null || string.IsNullOrEmpty(st.Engine) ||
                                       string.Equals(st.Engine, "direct", StringComparison.OrdinalIgnoreCase);
                if (st != null && resumableEngine && (st.ScanState == "partial" || st.ScanState == "interrupted" || st.ScanState == "running"))
                {
                    args.Add("--resume");
                    if (st.Engine == "direct" && !string.IsNullOrEmpty(st.Subtree))
                    {
                        args.Add("--subtree");
                        args.Add(st.Subtree);
                    }
                }

                var psi = new ProcessStartInfo();
                psi.FileName = exe;
                psi.Arguments = JoinArgs(args);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.WindowStyle = ProcessWindowStyle.Hidden;
                psi.WorkingDirectory = Path.GetDirectoryName(exe);

                rt.ChildStartedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                rt.LastScanStartUtc = DateTime.UtcNow;
                rt.LastHandledUtc = DateTime.UtcNow;
                rt.Child = Process.Start(psi);

                s_heartbeat.LastScanDrive = drive;
                s_heartbeat.LastScanState = "running";
                s_heartbeat.LastScanStartedAt = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
                s_heartbeat.LastScanFinishedAt = string.Empty;
                Heartbeat.Write(s_stateDir, s_heartbeat);

                Log.Info("[spawn] " + drive + " 子进程已启动 pid=" + rt.Child.Id + " args=" + psi.Arguments);
                return true;
            }
            catch (Exception ex)
            {
                Log.Error("[spawn] " + drive + " 子进程启动失败 / cannot start child: " + ex.GetType().Name + ": " + ex.Message);
                rt.LastHandledUtc = DateTime.UtcNow;
                return false;
            }
        }

        // R2-04：子进程卡死不退出时的兜底。直枚举走到断线的网络盘、Everything 底层阻塞都可能挂住，
        // 挂住时 HasExited 永远为 false，该卷就再也不被调度（状态永久 running）。这里按「运行时长 + 状态停滞」双条件判僵死。
        // R2-04: a hung child never reports HasExited, so the volume would never be scheduled again (state stuck at
        // running forever). Both a long run time and a stale state file are required before it is treated as hung.
        // 可用 --child-stuck-seconds 覆盖（测试钩子）/ overridable via --child-stuck-seconds (test hook)
        private static TimeSpan ChildStuckAfter = TimeSpan.FromMinutes(45);
        private static TimeSpan ChildStateStaleAfter = TimeSpan.FromMinutes(10);

        private static void KillStuckChildren()
        {
            foreach (var pair in s_runtime)
            {
                DriveRuntime rt = pair.Value;
                if (rt.Child == null || rt.Child.HasExited) continue;
                if (rt.LastScanStartUtc == DateTime.MinValue) continue;

                TimeSpan alive = DateTime.UtcNow - rt.LastScanStartUtc;
                if (alive < ChildStuckAfter) continue;

                ScanStateFile st = LoadState(pair.Key);
                DateTime updatedUtc = st == null ? DateTime.MinValue : ScanStateFile.ParseStamp(st.UpdatedAt);
                bool stale = updatedUtc == DateTime.MinValue || (DateTime.UtcNow - updatedUtc) > ChildStateStaleAfter;
                if (!stale) continue;

                Log.Error(string.Format(CultureInfo.InvariantCulture,
                    "[reap] {0} 子进程已运行 {1:F0} 分钟且状态停滞，判定僵死并终止 / child stuck for {1:F0} minutes with a stale state, killing it",
                    pair.Key, alive.TotalMinutes));

                try { rt.Child.Kill(); } catch (Exception ex)
                {
                    Log.Warn("[reap] 终止子进程失败 / cannot kill the child: " + ex.GetType().Name + ": " + ex.Message);
                }
                try
                {
                    if (!rt.Child.WaitForExit(10000))
                    {
                        Log.Warn("[reap] 子进程 10 秒内未退出 / the child did not exit within 10 seconds");
                    }
                }
                catch { }

                // 状态改写为 interrupted 并重新入队，让下一轮重新调度
                // mark the state interrupted and queue the volume again so the next round reschedules it
                if (st != null)
                {
                    st.ScanState = "interrupted";
                    st.LastError = "child process was killed after " + (int)alive.TotalMinutes + " minutes without progress";
                    try { st.Save(ScanStateFile.PathFor(s_stateDir, VolumeIdentity.Key(pair.Key))); } catch { }
                }
                rt.LastResult = "killed (stuck)";
                if (!s_queue.Contains(pair.Key)) s_queue.Add(pair.Key);
                try { rt.Child.Dispose(); } catch { }
                rt.Child = null;
                rt.DeferCount = 0;
                rt.DeferUntil = DateTime.MinValue;
            }
        }

        private static void ReapChildren()
        {
            foreach (var pair in s_runtime)
            {
                DriveRuntime rt = pair.Value;
                if (rt.Child == null || !rt.Child.HasExited) continue;

                int code = 0;
                try { code = rt.Child.ExitCode; } catch { }
                rt.LastScanEndUtc = DateTime.UtcNow;
                ScanStateFile st = LoadState(pair.Key);
                rt.LastResult = (st != null ? st.ScanState : "unknown") + " exit=" + code;

                s_heartbeat.LastScanDrive = pair.Key;
                s_heartbeat.LastScanState = st != null ? st.ScanState : "unknown";
                s_heartbeat.LastScanFinishedAt = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
                s_heartbeat.LastScanImage = string.Format(CultureInfo.InvariantCulture,
                    "files={0} folders={1} bytes={2}", st != null ? st.Counters.Files : 0,
                    st != null ? st.Counters.Folders : 0, st != null ? st.Counters.Bytes : 0);
                Heartbeat.Write(s_stateDir, s_heartbeat);

                Log.Info(string.Format(CultureInfo.InvariantCulture,
                    "[reap] {0} 子进程结束 exit={1} state={2} files={3} folders={4}",
                    pair.Key, code, st != null ? st.ScanState : "unknown",
                    st != null ? st.Counters.Files : 0, st != null ? st.Counters.Folders : 0));

                try { rt.Child.Dispose(); } catch { }
                rt.Child = null;

                QueueScanNotify(pair.Key, st, rt);
            }
        }

        // 把一次子进程的结束加入待发队列；3 秒内没有新的完成事件就合成一条气泡发出去
        // queue one completion; if nothing else finishes within three seconds the batch is shown as one balloon
        private static void QueueScanNotify(string drive, ScanStateFile st, DriveRuntime rt)
        {
            if (!ScanNotify.Enabled) return;
            var outcome = new ScanOutcome();
            outcome.Drive = drive;
            outcome.Label = ScanNotify.SafeLabel(drive);
            outcome.State = st != null ? st.ScanState : "failed";
            if (rt != null && rt.LastScanStartUtc != DateTime.MinValue)
            {
                outcome.ElapsedMs = (long)(DateTime.UtcNow - rt.LastScanStartUtc).TotalMilliseconds;
            }
            if (st != null)
            {
                // 分段耗时：从状态文件取三个时刻（本次扫描开始 / 数据写完 / 索引渲染完成）。
                // 三段齐全且时序自洽才启用分开显示，否则保持 -1，气泡退回单项「用时」。
                // staged durations come from the three stamps in the state file: this run's start, when the data was
                // written and when the render finished. Only a complete and consistent triple unlocks the staged
                // display; otherwise they stay -1 and the balloon falls back to the single duration.
                DateTime scanStart = ScanStateFile.ParseStamp(st.ScanStartedAt);
                DateTime dataDone = ScanStateFile.ParseStamp(st.FinishedAt);
                DateTime renderedAt = ScanStateFile.ParseStamp(st.RenderedAt);
                if (scanStart != DateTime.MinValue && dataDone != DateTime.MinValue && renderedAt != DateTime.MinValue &&
                    dataDone >= scanStart && renderedAt >= dataDone)
                {
                    outcome.ScanMs = (long)(dataDone - scanStart).TotalMilliseconds;
                    outcome.RenderMs = (long)(renderedAt - dataDone).TotalMilliseconds;
                    outcome.TotalMs = (long)(renderedAt - scanStart).TotalMilliseconds;
                    outcome.Resumed = st.ResumedRun;
                }
                outcome.Files = st.Counters.Files;
                outcome.Folders = st.Counters.Folders;
                // 索引未生成：扫描完成后渲染被拒绝 / 清单缺失 / 抛异常时状态里会写 indexError。
                // 不带这个标记，scanState=complete 会让气泡把「索引没更新」说成「已扫完」。
                // index not generated: the state carries indexError when the post-scan render was refused, found no
                // inventory or threw. Without this flag scanState=complete would make the balloon report the run as
                // finished even though the index was never written.
                outcome.IndexFailed = !string.IsNullOrEmpty(st.IndexError);
                // 只有未完成的轮次才把 lastError 当原因带出去；成功完成时那是上一轮留下的旧文本
                // only an unfinished run treats lastError as the reason; on a completed run it is stale text from a
                // previous round
                if (!ScanNotify.IsSuccess(st.ScanState) && !string.IsNullOrEmpty(st.LastError))
                {
                    outcome.Note = st.LastError;
                }
            }
            lock (s_notifyLock)
            {
                s_notifyPending.Add(outcome);
                if (s_notifyTimer == null)
                {
                    s_notifyTimer = new System.Threading.Timer(FlushScanNotify, null, ScanNotify.BatchWindowMs, System.Threading.Timeout.Infinite);
                }
                else
                {
                    s_notifyTimer.Change(ScanNotify.BatchWindowMs, System.Threading.Timeout.Infinite);
                }
            }
        }

        // 到点把攒下的事件合成一条气泡；异常只记日志，绝不影响守护主循环
        // show the accumulated events as one balloon; a failure only logs and never disturbs the daemon loop
        private static void FlushScanNotify(object ignored)
        {
            List<ScanOutcome> batch;
            lock (s_notifyLock)
            {
                if (s_notifyPending.Count == 0) return;
                batch = new List<ScanOutcome>(s_notifyPending);
                s_notifyPending.Clear();
            }
            try
            {
                ScanNotify.Notify(batch);
            }
            catch (Exception ex)
            {
                Log.Warn("[notify] 合并通知失败 / batched notification failed: " + ex.GetType().Name + ": " + ex.Message);
            }
        }

        // ---- 辅助 / helpers ----
        // FD-15：按 Windows 命令行规则给每个参数加引号（反斜杠只在引号前需要成对转义），
        // 避免输出根/规则路径里出现空格或引号时参数被截断、或被子进程解析成别的选项
        // FD-15: quote every argument following the Windows command line rules, so spaces or quotes in the output root
        // or rules path can never truncate an argument or turn into a different option
        internal static string QuoteArg(string value)
        {
            if (value == null) return "\"\"";
            var sb = new System.Text.StringBuilder(value.Length + 2);
            sb.Append('"');
            int backslashes = 0;
            foreach (char c in value)
            {
                if (c == '\\') { backslashes++; continue; }
                if (c == '"')
                {
                    sb.Append('\\', backslashes * 2 + 1);
                    sb.Append('"');
                    backslashes = 0;
                    continue;
                }
                if (backslashes > 0)
                {
                    sb.Append('\\', backslashes);
                    backslashes = 0;
                }
                sb.Append(c);
            }
            if (backslashes > 0) sb.Append('\\', backslashes * 2);
            sb.Append('"');
            return sb.ToString();
        }

        private static string JoinArgs(List<string> args)
        {
            var sb = new System.Text.StringBuilder();
            foreach (string a in args)
            {
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(QuoteArg(a));
            }
            return sb.ToString();
        }

        private static bool IsIncluded(string drive)
        {
            if (s_opt.Include == null || s_opt.Include.Count == 0) return true;
            foreach (string inc in s_opt.Include)
            {
                if (string.Equals(inc, drive, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        private static List<string> ManagedDrives()
        {
            var list = new List<string>();
            try
            {
                foreach (DriveInfo di in DriveInfo.GetDrives())
                {
                    try
                    {
                        if (!di.IsReady) continue;
                    }
                    catch
                    {
                        continue;
                    }
                    string letter = di.Name.Substring(0, 1).ToUpperInvariant() + ":";
                    if (!IsIncluded(letter)) continue;
                    list.Add(letter);
                }
            }
            catch (Exception ex)
            {
                Log.Warn("[daemon] 枚举盘符失败 / cannot enumerate drives: " + ex.Message);
            }
            return list;
        }

        private static DriveRuntime GetRuntime(string drive)
        {
            DriveRuntime rt;
            if (!s_runtime.TryGetValue(drive, out rt))
            {
                rt = new DriveRuntime();
                rt.Drive = drive;
                s_runtime[drive] = rt;
            }
            return rt;
        }

        private static ScanStateFile LoadState(string drive)
        {
            // 状态文件按 <盘符>_<serial8> 索引，两块的卡不会互相读到对方的状态
            // the state file is keyed by <letter>_<serial8>, so two cards never read each other's state
            // 用收养版：旧结构（无 schemaVersion）的 complete 状态会被补写 finishedAt 并保持完成，绝不触发误重扫
            // use the adopting loader: a legacy (no schemaVersion) complete state gets a finishedAt backfilled and stays
            // complete, so the upgrade never triggers a spurious full rescan
            bool adopted;
            return ScanStateFile.LoadAndAdopt(ScanStateFile.PathFor(s_stateDir, VolumeIdentity.Key(drive)), out adopted);
        }

        // --network-rescan-hours 的弃用提示（纯函数，便于自检断言；未显式给出时返回 null，
        // 避免默认值也天天喊 WARN）
        // the deprecation note for --network-rescan-hours, as a pure function so the self test can assert on it. It
        // returns null when the flag was not given explicitly, so the built-in default never spams the log.
        internal static string ObsoleteNetworkRescanNote(DaemonOptions opt)
        {
            if (opt == null || !opt.NetworkRescanHoursSet) return null;
            return string.Format(CultureInfo.InvariantCulture,
                "[config] --network-rescan-hours {0:F1} 已忽略：网盘现已统一按 --max-age-hours 复查（当前 {1:F1} 小时）/ " +
                "ignored: network volumes are now refreshed by --max-age-hours ({1:F1} hours)",
                opt.NetworkRescanHours, opt.MaxAgeHours);
        }

        // 卷指纹（v3）：类型 + 卷标 + 文件系统 + 容量 + 卷序列号 + 可用空间
        // 说明：仅靠「类型+卷标+格式+容量」会让两块同型号同容量的 U 盘碰撞（都被当成同一个卷而跳过扫描），
        //       因此加入 GetVolumeInformation 的卷序列号；取不到序列号时退回 "na"，由容量/卷标兜底。
        //       v3 再给末尾加一个「可用空间」字段：非常驻的固定盘/可移动盘填真实可用空间（已用空间一变就重扫），
        //       常驻盘与网盘填 "-" 占位（内容变动不触发重扫，继续走 --max-age-hours 周期复查）。
        // volume fingerprint (v3): type + label + filesystem + capacity + volume serial number + free space
        // note: type/label/filesystem/capacity alone collide for two identical drives, which would wrongly skip a scan,
        //       so the volume serial number is included; when it cannot be read "na" is used and the other parts carry the weight.
        //       v3 appends a free-space field: non-persistent fixed and removable volumes record the real free bytes so
        //       any change of used space triggers a rescan, while persistent and network volumes use the "-" placeholder
        //       and keep the periodic --max-age-hours refresh instead.
        internal static string Fingerprint(string drive)
        {
            try
            {
                var di = new DriveInfo(drive.Substring(0, 1));
                string serial = DirectEnumerator.VolumeSerial(di.Name);
                bool persistent = s_config != null && s_config.IsPersistent(VolumeIdentity.Serial8(drive));
                bool useFree = ScanPolicy.FingerprintUsesFreeBytes(di.DriveType, persistent);
                long freeBytes = 0;
                if (useFree && !TryReadFreeBytes(drive, di, out freeBytes))
                {
                    // 读不到可用空间：退回占位符，绝不能让一次读取失败变成「内容变了」而全量重扫
                    // cannot read the free space: fall back to the placeholder, a read failure must never look like a
                    // content change and trigger a full rescan
                    useFree = false;
                    LogFreeBytesUnavailable(drive);
                }
                return ScanPolicy.VolumeFingerprint(di.DriveType.ToString(), di.VolumeLabel, di.DriveFormat,
                    di.TotalSize, serial, freeBytes, useFree);
            }
            catch (Exception ex)
            {
                return "v3|unknown|" + ex.GetType().Name;
            }
        }

        // 读取卷当前可用空间；网络抖动、权限不足、卷刚拔掉都可能失败
        // reads the volume's current free space; network jitter, missing permissions or an unplugged volume can fail
        private static bool TryReadFreeBytes(string drive, DriveInfo di, out long freeBytes)
        {
            freeBytes = 0;
            try
            {
                if (!di.IsReady) return false;
                freeBytes = di.AvailableFreeSpace;
                return freeBytes >= 0;
            }
            catch
            {
                return false;
            }
        }

        // 每块盘只告警一次，避免轮询把日志刷满 / warn once per drive so polling does not flood the log
        private static readonly HashSet<string> s_freeBytesWarned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private static void LogFreeBytesUnavailable(string drive)
        {
            string key = VolumeIdentity.Letter(drive);
            lock (s_freeBytesWarned)
            {
                if (!s_freeBytesWarned.Add(key)) return;
            }
            Log.Warn("[fingerprint] " + drive + " 读不到可用空间，指纹末字段改用占位符 " + ScanPolicy.FingerprintFreePlaceholder +
                     "（本卷不会因此被判成内容变化，重扫交给 --max-age-hours）/ cannot read the free space, the last " +
                     "fingerprint field falls back to the placeholder so this volume is never mistaken for a content change");
        }
    }
}
