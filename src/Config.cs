// Config.cs - 常驻盘配置的数据层 / data layer for the persistent volume configuration
// 为什么需要它 / why this exists:
//   程序此前对任何插上来的盘一视同仁：插上就比对指纹、决定扫不扫。管理员要求「用户首次使用时手动勾选哪些盘常驻」，
//   之后可以通过 UI 修改。本文件只放数据模型与存取（不含任何交互 UI），向导与托盘两处 UI 都按这里的接口编码。
//   Until now every volume was treated the same: plug it in, compare the fingerprint, decide whether to scan. The
//   administrator asked for an explicit opt-in list of persistent volumes that the user picks on first run and can edit
//   later through a UI. This file holds only the model and the store (no interactive UI); the wizard and the tray both
//   code against the interfaces defined here.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace FastDiskInfo
{
    // 一块常驻盘 / one persistent volume
    internal sealed class PersistentVolume
    {
        // 卷序列号（8 位十六进制），身份主键 / volume serial (8 hex digits), the identity key
        public string Serial = string.Empty;
        // 卷标，仅用于显示 / volume label, display only
        public string Label = string.Empty;
        // 最近一次见到的盘符，仅作提示 / the drive letter seen last time, a hint only
        public string Letter = string.Empty;
        // Fixed / Removable / Network（与 DriveInfo.DriveType 同名）/ same names as DriveInfo.DriveType
        public string DriveType = string.Empty;
        // 加入时间，ISO8601 UTC / when it was added, ISO8601 UTC
        public string AddedAt = string.Empty;

        internal PersistentVolume Clone()
        {
            var c = new PersistentVolume();
            c.Serial = Serial;
            c.Label = Label;
            c.Letter = Letter;
            c.DriveType = DriveType;
            c.AddedAt = AddedAt;
            return c;
        }
    }

    // 配置文件内容 / configuration file contents
    internal sealed class VolumeConfig
    {
        public int Version = 1;
        public List<PersistentVolume> PersistentVolumes = new List<PersistentVolume>();

        // 索引输出根目录；空字符串表示用内置默认 C:\FastDiskInfo
        // 为什么放进配置：输出根决定了 _state 与全部笔记的位置，管理员要求在 GUI 里改「索引存在哪」，
        // 搬索引（例如换到机械盘）不应再依赖命令行参数。
        // the index output root; an empty string means "use the built-in default C:\FastDiskInfo".
        // Why it lives here: the output root decides where _state and every note go, the administrator asked to change
        // "where the index lives" from the GUI, and moving the index elsewhere must not depend on a command line flag.
        public string OutRoot = string.Empty;

        // 笔记层数 1..5，默认 5：只有真实深度 1..IndexDepth 的目录才有独立笔记
        // the note depth, 1..5 with 5 as the default: only directories at a real depth of 1..IndexDepth get a note
        public int IndexDepth = ConfigStore.DefaultIndexDepth;

        // 扫描完成后是否弹一次托盘气泡，默认开 / whether a tray balloon is shown when a scan finishes, on by default
        public bool ScanNotify = true;

        // 扫描引擎：auto（默认：整盘→直枚举、子树→保留默认判定）/ everything / direct
        // 只影响守护 spawn 子进程时传不传 --engine，不影响手工 --once 的默认行为
        // the scan engine: auto (whole volumes go direct, subtrees keep the default), everything or direct.
        // It only decides whether the daemon passes --engine to its child; a manual --once keeps its own default.
        public string ScanEngine = "auto";

        // 托盘开关，默认开：为「一体化单进程」阶段化落地留的接口。
        // 本阶段只读不写、也不改守护脚本：--all 启动时按它决定要不要在同一进程里起托盘，
        // 将来的守护脚本再按它决定「起一个进程还是两个进程」。
        // The tray switch, on by default: the hook for landing the single-process design in stages.
        // This stage only reads it and never rewrites it, and the guardian script stays untouched: --all consults it to
        // decide whether the tray is started inside the same process, and a later stage will let the guardian script
        // decide between "one process" and "two processes" from the same value.
        public bool TrayEnabled = true;

        // 盘内索引开关，默认**关**（管理员五条之五：新功能默认关）。
        // 关：本机不写盘内索引；开：扫描收尾时把索引与笔记一并写到 <卷根>\fastdiskinfo-index\（阶段 3b-1）。
        // The on-volume index switch, off by default (the fifth of the five decisions: a new feature starts off).
        // Off: nothing is written to the volume root. On: at the end of a scan the inventory plus the notes are written to
        // <volume root>\fastdiskinfo-index\ (stage 3b-1).
        public bool PortableIndexEnabled = false;

        // 归档目录（<旧卷目录>.stale-时间戳）回收策略，配置节点 index.staleKeep / index.staleMaxAgeDays
        // 保留数缺省 1：同一老卷名（同一块盘的前几代）最多留最新 1 个；最大年龄缺省 7 天，0 表示不按年龄删
        // Reclamation policy for archive directories (<oldTag>.stale-timestamp), configured as index.staleKeep and
        // index.staleMaxAgeDays. The default keep count is one, so at most the newest archive of one old volume name
        // (the previous generations of one disk) survives; the default maximum age is seven days and zero turns the
        // age rule off.
        public int StaleKeep = ConfigStore.DefaultStaleKeep;
        public int StaleMaxAgeDays = ConfigStore.DefaultStaleMaxAgeDays;

        // 某个序列号是否在常驻清单里（大小写不敏感；空序列号一律 false）
        // whether a serial number is in the persistent list (case-insensitive; an empty serial is always false)
        public bool IsPersistent(string serial)
        {
            return Find(serial) != null;
        }

        // 按序列号查找；找不到或序列号为空返回 null
        // find by serial number; returns null when missing or when the serial is empty
        public PersistentVolume Find(string serial)
        {
            if (string.IsNullOrEmpty(serial)) return null;
            string want = serial.Trim();
            if (want.Length == 0) return null;
            for (int i = 0; i < PersistentVolumes.Count; i++)
            {
                PersistentVolume v = PersistentVolumes[i];
                if (v == null || string.IsNullOrEmpty(v.Serial)) continue;
                if (string.Equals(v.Serial.Trim(), want, StringComparison.OrdinalIgnoreCase)) return v;
            }
            return null;
        }

        // 加入一块常驻盘；同一序列号已存在时返回 false 且不产生重复项
        // add a persistent volume; returns false and adds nothing when the serial is already present
        public bool Add(PersistentVolume v)
        {
            if (v == null || string.IsNullOrEmpty(v.Serial)) return false;
            // 网盘不允许常驻（2026-11-26 规则）：这里再兜一层，GUI 之外调用也不会写进来
            // network volumes must never be persistent (rule of 2026-11-26): guard here too so non-GUI callers cannot
            if (ConfigStore.IsNetworkType(v.DriveType))
            {
                Log.Warn("[config] 网盘不支持常驻，已忽略该条目 / network volumes cannot be persistent, entry ignored: serial=" +
                         v.Serial + " type=" + v.DriveType);
                return false;
            }
            string serial = v.Serial.Trim();
            if (serial.Length == 0) return false;
            if (IsPersistent(serial)) return false;
            PersistentVolume copy = v.Clone();
            copy.Serial = serial;
            if (string.IsNullOrEmpty(copy.AddedAt)) copy.AddedAt = ScanStateFile.NowUtcIso();
            PersistentVolumes.Add(copy);
            return true;
        }

        // 按序列号移除；不存在时返回 false / remove by serial; returns false when it is not there
        public bool Remove(string serial)
        {
            if (string.IsNullOrEmpty(serial)) return false;
            string want = serial.Trim();
            for (int i = 0; i < PersistentVolumes.Count; i++)
            {
                PersistentVolume v = PersistentVolumes[i];
                if (v == null || string.IsNullOrEmpty(v.Serial)) continue;
                if (string.Equals(v.Serial.Trim(), want, StringComparison.OrdinalIgnoreCase))
                {
                    PersistentVolumes.RemoveAt(i);
                    return true;
                }
            }
            return false;
        }

        // 序列号清单，便于日志与自检打印 / serial list, used for logging and self tests
        public List<string> Serials()
        {
            var list = new List<string>();
            for (int i = 0; i < PersistentVolumes.Count; i++)
            {
                if (PersistentVolumes[i] != null && !string.IsNullOrEmpty(PersistentVolumes[i].Serial))
                {
                    list.Add(PersistentVolumes[i].Serial);
                }
            }
            return list;
        }
    }

    // 配置读写 / configuration store
    internal static class ConfigStore
    {
        // ---- 索引层数 / the note depth ----
        // 层数含义（折叠方案 A）：真实深度 1..N 的目录各自成篇；深度大于 N 的目录不再单独建笔记，其文件并入上层笔记。
        // the depth semantics (folding plan A): directories at a real depth of 1..N each get a note; anything deeper is
        // folded into the note of its nearest kept ancestor instead of getting one of its own.
        internal const int MinIndexDepth = 1;
        internal const int MaxIndexDepth = 5;
        internal const int DefaultIndexDepth = 5;

        // 归档目录回收的缺省值：同一基名保留最新 1 个、超过 7 天的也删；范围校验只要求非负
        // The defaults for archive reclamation: keep the newest one per base name and also delete anything older than
        // seven days. Validation only requires the values to be non-negative.
        internal const int DefaultStaleKeep = 1;
        internal const int DefaultStaleMaxAgeDays = 7;

        // 把层数夹到 1..5 / clamp the depth into 1..5
        internal static int ClampIndexDepth(int value)
        {
            if (value < MinIndexDepth) return MinIndexDepth;
            if (value > MaxIndexDepth) return MaxIndexDepth;
            return value;
        }

        // 层数解析：命令行显式给出 > config.json > 内置默认 5
        // resolve the depth: an explicit command line value wins, then config.json, then the built-in default of five
        internal static int ResolveIndexDepth(int cliValue, bool cliExplicit, VolumeConfig cfg)
        {
            if (cliExplicit) return ClampIndexDepth(cliValue);
            if (cfg != null && cfg.IndexDepth >= MinIndexDepth && cfg.IndexDepth <= MaxIndexDepth) return cfg.IndexDepth;
            return DefaultIndexDepth;
        }

        // 归档回收策略解析：配置值非法（负数）时回落到缺省并留 WARN，绝不让坏配置把清理逻辑带偏
        // Resolve the reclamation policy: an illegal (negative) configured value falls back to the default with a WARN,
        // so a broken configuration can never steer the cleanup logic.
        internal static int ResolveStaleKeep(VolumeConfig cfg)
        {
            if (cfg == null) return DefaultStaleKeep;
            if (cfg.StaleKeep < 0)
            {
                Log.Warn("[config] index.staleKeep 不能为负，按缺省处理 / index.staleKeep cannot be negative, using the default: " +
                         cfg.StaleKeep.ToString(CultureInfo.InvariantCulture) +
                         " -> " + DefaultStaleKeep.ToString(CultureInfo.InvariantCulture));
                return DefaultStaleKeep;
            }
            return cfg.StaleKeep;
        }

        // 归档回收的最大年龄解析：0 表示不按年龄删；负数同样回落到缺省并留 WARN
        // Resolve the maximum age: zero disables the age rule, and a negative value falls back to the default with a WARN
        internal static int ResolveStaleMaxAgeDays(VolumeConfig cfg)
        {
            if (cfg == null) return DefaultStaleMaxAgeDays;
            if (cfg.StaleMaxAgeDays < 0)
            {
                Log.Warn("[config] index.staleMaxAgeDays 不能为负，按缺省处理 / index.staleMaxAgeDays cannot be negative, " +
                         "using the default: " + cfg.StaleMaxAgeDays.ToString(CultureInfo.InvariantCulture) +
                         " -> " + DefaultStaleMaxAgeDays.ToString(CultureInfo.InvariantCulture));
                return DefaultStaleMaxAgeDays;
            }
            return cfg.StaleMaxAgeDays;
        }

        // 输出根解析：命令行显式给出 > config.json 的 outRoot > 内置默认 C:\FastDiskInfo
        internal static string ResolveOutRoot(string cliOutRoot, bool cliExplicit, VolumeConfig cfg, string fallbackRoot)
        {
            string fallback = string.IsNullOrEmpty(fallbackRoot) ? DefaultOutRoot : fallbackRoot;
            if (cliExplicit && !string.IsNullOrEmpty(cliOutRoot)) return cliOutRoot.Trim();
            if (cfg != null && !string.IsNullOrEmpty(cfg.OutRoot)) return cfg.OutRoot.Trim();
            if (!string.IsNullOrEmpty(cliOutRoot)) return cliOutRoot.Trim();
            return fallback;
        }

        // 内置默认输出根 / the built-in default output root
        internal const string DefaultOutRoot = @"C:\FastDiskInfo";

        // 卷类型字符串是否表示网盘（与 DriveInfo.DriveType.Network 同名，忽略大小写）
        // whether a volume type string means a network volume (same name as DriveInfo.DriveType.Network, case-insensitive)
        internal static bool IsNetworkType(string driveType)
        {
            if (string.IsNullOrEmpty(driveType)) return false;
            return string.Equals(driveType.Trim(), "Network", StringComparison.OrdinalIgnoreCase);
        }

        // 清理常驻清单里的网盘条目（2026-11-26 规则：网盘禁止常驻），返回清理条数
        // drops network entries from the persistent list (rule of 2026-11-26) and returns how many were removed
        internal static int RemoveNetworkEntries(VolumeConfig cfg)
        {
            if (cfg == null || cfg.PersistentVolumes == null) return 0;
            int removed = 0;
            for (int i = cfg.PersistentVolumes.Count - 1; i >= 0; i--)
            {
                PersistentVolume v = cfg.PersistentVolumes[i];
                if (v == null) continue;
                if (!IsNetworkType(v.DriveType)) continue;
                Log.Warn("[config] 保存时清理网盘常驻条目 / dropping a network volume while saving: serial=" + v.Serial +
                         " letter=" + v.Letter + " type=" + v.DriveType);
                cfg.PersistentVolumes.RemoveAt(i);
                removed++;
            }
            return removed;
        }

        // 默认路径：<outRoot>\config.json / default path: <outRoot>\config.json
        public static string DefaultPath(string outRoot)
        {
            string root = string.IsNullOrEmpty(outRoot) ? DefaultOutRoot : outRoot;
            return Path.Combine(root, "config.json");
        }

        // 读取配置：文件不存在返回 null（等于「首次运行」）；损坏时记 ERROR 并返回空配置，绝不抛异常
        // load the configuration: a missing file returns null (which means "first run"); a corrupt file logs an ERROR and
        // returns an empty configuration, and never throws
        // 实际读盘次数（自检用）：只有真正读了文件才 +1，缓存命中不累加
        // how many times the file was really read (self test only): only a real read adds one, a cache hit does not
        internal static int DiskReadCount;

        public static VolumeConfig Load(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
                DiskReadCount++;
                string text = File.ReadAllText(path, new UTF8Encoding(false));
                if (string.IsNullOrEmpty(text) || text.Trim().Length == 0)
                {
                    Log.Error("[config] 配置文件为空，按空配置处理 / the configuration file is empty, treating it as empty: " + path);
                    return new VolumeConfig();
                }

                VolumeConfig cfg = Parse(text);
                if (cfg == null)
                {
                    // 结构非法：先把原文另存一份再按空配置继续跑。下一次 Save（例如设置窗口点一下保存）会原子
                    // 覆盖配置文件，不留副本的话，那份还能人工修复的原文就彻底没了。
                    // Structurally invalid: keep a copy of the original text before continuing with an empty
                    // configuration. The next Save (one click in the settings window) atomically replaces the file, so
                    // without a copy the text a human could still repair by hand would be lost for good.
                    PreserveCorruptFile(path);
                    Log.Error("[config] 配置文件结构非法，按空配置处理（不会因为配置坏了就起不来）/ the configuration file is " +
                              "structurally invalid, treating it as empty so a broken file can never stop the program: " + path);
                    return new VolumeConfig();
                }
                Log.Info("[config] 已读取配置 / configuration loaded: " + path + " version=" + cfg.Version +
                         " persistent=" + cfg.PersistentVolumes.Count);
                return cfg;
            }
            catch (Exception ex)
            {
                Log.Error("[config] 读取配置失败，按空配置处理 / cannot read the configuration, treating it as empty: " +
                          path + " error=" + ex.GetType().Name + ": " + ex.Message);
                return new VolumeConfig();
            }
        }

        // 把写坏的配置另存一份（同一天只存一份）：下一次 Save 会覆盖原文件，不留副本就救不回原文
        // keep a copy of a corrupt configuration (once per day): the next Save overwrites the file, so without this the
        // original text could never be recovered
        internal static void PreserveCorruptFile(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
                string backup = path + ".bak-" + DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + "-corrupt";
                if (File.Exists(backup)) return;
                File.Copy(path, backup, false);
                Log.Warn("[config] 配置文件写坏，已另存为 / the configuration file is corrupt, kept a copy at: " + backup);
            }
            catch (Exception ex)
            {
                Log.Warn("[config] 另存写坏的配置失败 / cannot keep a copy of the corrupt configuration: " +
                         ex.GetType().Name + ": " + ex.Message);
            }
        }

        // ---- 配置读取缓存（按文件指纹）/ the configuration cache keyed by a file fingerprint ----        // 为什么需要它 / why this exists:
        //   托盘每 2 秒轮询一次状态，修复前每次轮询都真读 config.json 并打一行「已读取配置」，线上托盘日志因此
        //   按约 399 B / 6 秒无限增长。这里用「最后写入时间（UTC）+ 文件长度」做指纹：指纹没变就直接返回上次的
        //   实例，既不读盘也不打日志；指纹变了（或探测失败）才真正重读一次并更新指纹。
        //   The tray re-checks its state every two seconds and used to really read config.json and log one line per
        //   poll, so the live tray log grew by about 399 bytes every six seconds without bound. The fingerprint is the
        //   last write time in UTC plus the file length: an unchanged fingerprint returns the previous instance without
        //   touching the disk or the log, and a changed or unprobeable one reloads for real.
        //   注意：返回的实例是共享的，调用方不得就地修改它（要改就先自己 copy 一份，或改用 Load 取独立副本）。
        //   Note: the returned instance is shared, so callers must not mutate it in place (copy it first, or use Load
        //   when an independent copy is needed).
        private static readonly object s_cacheLock = new object();
        private static bool s_cacheValid;
        private static string s_cachePath;
        private static string s_cacheStamp;
        private static VolumeConfig s_cacheCfg;

        // 计算文件指纹：最后写入时间（UTC ticks）+ 字节长度；文件不存在返回 "missing"；探测失败返回 null
        // compute the fingerprint: last write time in UTC ticks plus the byte length; a missing file is "missing" and a
        // failed probe returns null, which forces a real load
        private static string Fingerprint(string path)
        {
            try
            {
                var fi = new FileInfo(path);
                if (!fi.Exists) return "missing";
                return fi.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture) + ":" +
                       fi.Length.ToString(CultureInfo.InvariantCulture);
            }
            catch
            {
                return null;
            }
        }

        // 写入缓存（真正读过盘之后、以及 Save 成功后都调用）
        // store the cache entry, used after a real read and after a successful Save
        private static void RememberInCache(string path, VolumeConfig cfg, string stamp)
        {
            lock (s_cacheLock)
            {
                s_cachePath = path;
                s_cacheStamp = stamp;
                s_cacheCfg = cfg;
                s_cacheValid = stamp != null;
            }
        }

        // 按指纹读取配置：指纹没变时返回缓存实例（不读盘、不打日志）；变了才真正 reload 并更新指纹。
        // 首次加载（缓存空）与探测失败时都会真正读取，绝不返回凭空构造的空配置。
        // fingerprint based load: an unchanged fingerprint returns the cached instance without a disk read or a log
        // line; a changed one reloads and refreshes the fingerprint. The first load and any failed probe really read,
        // so an empty configuration is never invented.
        public static VolumeConfig LoadIfChanged(string path)
        {
            if (string.IsNullOrEmpty(path)) return Load(path);

            string stamp = Fingerprint(path);
            if (stamp != null)
            {
                lock (s_cacheLock)
                {
                    if (s_cacheValid &&
                        string.Equals(s_cachePath, path, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(s_cacheStamp, stamp, StringComparison.Ordinal))
                    {
                        // 指纹没变：直接返回缓存实例 / an unchanged fingerprint returns the cached instance
                        return s_cacheCfg;
                    }
                }
            }

            // 指纹变了或探测失败：真正读一次，再按读后的指纹记账
            // the fingerprint changed or could not be probed: read once and record the post read fingerprint
            VolumeConfig cfg = Load(path);
            RememberInCache(path, cfg, Fingerprint(path) ?? stamp);
            return cfg;
        }

        // 原子写：先写 .tmp，成功后再替换目标文件，避免中途崩溃留下半个文件
        // atomic write: write a .tmp first and replace the target afterwards, so a crash never leaves a half written file
        public static void Save(string path, VolumeConfig cfg)
        {
            if (string.IsNullOrEmpty(path)) throw new ArgumentNullException("path");
            if (cfg == null) cfg = new VolumeConfig();

            // 落盘前顺手清理历史遗留的网盘常驻条目（2026-11-26 规则：网盘禁止常驻）
            // clean up historical network entries before writing (rule of 2026-11-26: network volumes cannot be persistent)
            RemoveNetworkEntries(cfg);

            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);

            string tmp = path + ".tmp";
            string text = Serialize(cfg);

            // 先落盘 .tmp（此期间目标文件保持原样）/ write the .tmp first, the target stays untouched meanwhile
            File.WriteAllText(tmp, text, new UTF8Encoding(false));

            // 再替换：目标存在用 File.Replace（原子替换），不存在直接移动
            // then replace: File.Replace is atomic when the target exists, otherwise move the new file into place
            if (File.Exists(path))
            {
                try
                {
                    File.Replace(tmp, path, null);
                }
                catch (Exception)
                {
                    // 某些文件系统不支持 Replace，退化为「删除 + 移动」（仍在 .tmp 写完之后）
                    // some filesystems do not support Replace, fall back to delete plus move (still after the .tmp write)
                    File.Delete(path);
                    File.Move(tmp, path);
                }
            }
            else
            {
                File.Move(tmp, path);
            }
            Log.Info("[config] 已保存配置 / configuration saved: " + path + " persistent=" + cfg.PersistentVolumes.Count);

            // 自写自听防护：写完后刷fingerprint，让紧接着的 LoadIfChanged 命中缓存而不是再读一遍
            // self-write guard: refresh the cached fingerprint after the write so the next LoadIfChanged hits the cache
            // instead of reading the file again
            string savedStamp = Fingerprint(path);
            if (savedStamp != null) RememberInCache(path, cfg, savedStamp);
        }

        // 是否交互式环境（有控制台且未被重定向）；服务 / 守护后台 / 重定向都算非交互
        // whether this is an interactive environment (a console that is not redirected); services, the background daemon
        // and redirected output all count as non-interactive
        internal static bool IsInteractive()
        {
            try
            {
                if (Console.IsOutputRedirected || Console.IsInputRedirected) return false;
                return true;
            }
            catch
            {
                return false;
            }
        }

        // 首次运行判定与处理：返回 true 表示本次是首次运行（配置原本不存在）
        // 交互环境只提示不创建；非交互环境写一份空配置，行为等同「没有常驻盘」
        // First-run detection and handling: returns true when this run is the first one (the configuration did not exist).
        // An interactive run only prints a hint and creates nothing; a non-interactive run writes an empty configuration,
        // which behaves exactly like "no persistent volumes".
        internal static bool HandleFirstRun(string path)
        {
            if (File.Exists(path)) return false;

            if (IsInteractive())
            {
                Console.WriteLine("首次运行，请用 --config 进行常驻盘配置 / first run: use --config to pick the persistent volumes");
                Log.Info("[config] 首次运行（配置不存在），交互环境下只提示不创建 / first run, interactive: hint only, nothing created: " + path);
                return true;
            }

            var empty = new VolumeConfig();
            try
            {
                Save(path, empty);
                Log.Info("[config] 首次运行（配置不存在），非交互环境写入空配置（等同没有常驻盘）/ first run, non-interactive: " +
                         "wrote an empty configuration, equivalent to having no persistent volumes: " + path);
            }
            catch (Exception ex)
            {
                Log.Error("[config] 首次运行写入空配置失败（继续运行）/ cannot write the empty configuration on first run, " +
                          "continuing anyway: " + path + " error=" + ex.GetType().Name + ": " + ex.Message);
            }
            return true;
        }

        // 供 --config 只读打印用：把配置渲染成便于人工核对的文本
        // used by the read-only --config output: renders the configuration as text that is easy to check by eye
        internal static string Describe(string path, VolumeConfig cfg)
        {
            var sb = new StringBuilder();
            sb.AppendLine("[config] path=" + path);
            if (cfg == null)
            {
                sb.AppendLine("[config] 配置文件不存在（首次运行）/ the configuration file does not exist (first run)");
                return sb.ToString();
            }
            sb.AppendLine("[config] version=" + cfg.Version.ToString(CultureInfo.InvariantCulture) +
                          " persistent=" + cfg.PersistentVolumes.Count.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("[config] outRoot=" + (string.IsNullOrEmpty(cfg.OutRoot) ? "(默认 / default) " + DefaultOutRoot : cfg.OutRoot));
            sb.AppendLine("[config] indexDepth=" + cfg.IndexDepth.ToString(CultureInfo.InvariantCulture) +
                          "（" + MinIndexDepth.ToString(CultureInfo.InvariantCulture) + ".." +
                          MaxIndexDepth.ToString(CultureInfo.InvariantCulture) + "，默认 / default " +
                          DefaultIndexDepth.ToString(CultureInfo.InvariantCulture) + "）");
            // 托盘开关也打出来：阶段 4 的守护脚本要按它选「一个进程还是两个进程」，人得能一眼看到当前取值
            // the tray switch is printed too: the stage 4 guardian script picks one or two processes from it, so the
            // current value must be visible at a glance
            sb.AppendLine("[config] tray.enabled=" + (cfg.TrayEnabled ? "true" : "false") +
                          "（默认 / default true：--all 是否在同一进程里起托盘 / whether --all starts the tray in process）");
            // 盘内索引开关：默认 false，界面/日志都要能看出当前是开还是关
            // the on-volume index switch, false by default; both the UI and the log must show which way it is set
            sb.AppendLine("[config] portableIndex.enabled=" + (cfg.PortableIndexEnabled ? "true" : "false") +
                          "（默认 / default false：是否把索引与笔记写到卷根 / whether the index and notes go to the volume root）");
            // 归档目录回收策略：让人一眼看清当前的保留数与最大年龄
            // the archive reclamation policy, so the current keep count and maximum age are visible at a glance
            sb.AppendLine("[config] index.staleKeep=" + ResolveStaleKeep(cfg).ToString(CultureInfo.InvariantCulture) +
                          "（默认 / default " + DefaultStaleKeep.ToString(CultureInfo.InvariantCulture) +
                          "：同一旧卷名下最多保留最新几个 .stale 归档 / how many archives of one old volume name survive）");
            sb.AppendLine("[config] index.staleMaxAgeDays=" + ResolveStaleMaxAgeDays(cfg).ToString(CultureInfo.InvariantCulture) +
                          "（默认 / default " + DefaultStaleMaxAgeDays.ToString(CultureInfo.InvariantCulture) +
                          "，0 = 不按年龄删 / zero turns the age rule off）");
            for (int i = 0; i < cfg.PersistentVolumes.Count; i++)
            {
                PersistentVolume v = cfg.PersistentVolumes[i];
                if (v == null) continue;
                sb.AppendLine("  [" + (i + 1).ToString(CultureInfo.InvariantCulture) + "] serial=" + v.Serial +
                              " label='" + v.Label + "' letter='" + v.Letter + "' type=" + v.DriveType +
                              " addedAt=" + v.AddedAt);
            }
            return sb.ToString();
        }

        // ---- 序列化 / serialization ----

        internal static string Serialize(VolumeConfig cfg)
        {
            if (cfg == null) cfg = new VolumeConfig();
            var sb = new StringBuilder();
            sb.Append("{\n");
            sb.Append("  \"version\": ").Append(cfg.Version.ToString(CultureInfo.InvariantCulture)).Append(",\n");
            // 索引输出目录与层数：空 outRoot 表示「用内置默认」，层数一律写出确定值
            // the index output root and the depth: an empty outRoot means "use the built-in default", and the depth is
            // always written out with a concrete value
            string outRoot = cfg.OutRoot == null ? string.Empty : cfg.OutRoot;
            sb.Append("  \"outRoot\": ").Append(Json.Quote(outRoot)).Append(",\n");
            sb.Append("  \"indexDepth\": ").Append(ClampIndexDepth(cfg.IndexDepth).ToString(CultureInfo.InvariantCulture)).Append(",\n");
            // 布尔直接写字面量：Json 辅助类只有字符串与数字读取，这里写出 true/false 更符合手改配置的习惯
            // booleans are written as literals: the Json helpers only read strings and numbers, and true/false is what
            // people expect when they edit the file by hand
            sb.Append("  \"scanNotify\": ").Append(cfg.ScanNotify ? "true" : "false").Append(",\n");
            sb.Append("  \"scanEngine\": ").Append(Json.Quote(ScanPolicy.NormalizeScanEngine(cfg.ScanEngine, false))).Append(",\n");
            // 托盘开关单独占一个对象：未来还会有 tray.autoStart 之类的子项，先固定结构免得下次改格式
            // the tray switch gets its own object: more tray.* keys are expected later, so the shape is fixed now
            sb.Append("  \"tray\": { \"enabled\": ").Append(cfg.TrayEnabled ? "true" : "false").Append(" },\n");
            // 盘内索引开关：默认 false，写出来是为了让人一眼看到当前取值（新功能默认关）
            // the on-volume index switch, false by default; it is written out so the current value is visible at a glance
            sb.Append("  \"portableIndex\": { \"enabled\": ").Append(cfg.PortableIndexEnabled ? "true" : "false").Append(" },\n");
            // 归档目录回收策略单独占一个 index 节点：index.staleKeep / index.staleMaxAgeDays
            // the archive reclamation policy gets its own index node: index.staleKeep and index.staleMaxAgeDays
            sb.Append("  \"index\": { \"staleKeep\": ").Append(ResolveStaleKeep(cfg).ToString(CultureInfo.InvariantCulture));
            sb.Append(", \"staleMaxAgeDays\": ").Append(ResolveStaleMaxAgeDays(cfg).ToString(CultureInfo.InvariantCulture)).Append(" },\n");
            sb.Append("  \"persistentVolumes\": [");
            for (int i = 0; i < cfg.PersistentVolumes.Count; i++)
            {
                PersistentVolume v = cfg.PersistentVolumes[i];
                if (v == null) continue;
                sb.Append(i == 0 ? "\n" : ",\n");
                sb.Append("    { \"serial\": ").Append(Json.Quote(v.Serial));
                sb.Append(", \"label\": ").Append(Json.Quote(v.Label));
                sb.Append(", \"letter\": ").Append(Json.Quote(v.Letter));
                sb.Append(", \"driveType\": ").Append(Json.Quote(v.DriveType));
                sb.Append(", \"addedAt\": ").Append(Json.Quote(v.AddedAt));
                sb.Append(" }");
            }
            if (cfg.PersistentVolumes.Count > 0) sb.Append("\n  ");
            sb.Append("]\n");
            sb.Append("}\n");
            return sb.ToString();
        }

        // 解析；结构非法返回 null（由调用方按空配置处理）
        // parse; returns null when the structure is invalid, and the caller then treats it as an empty configuration
        internal static VolumeConfig Parse(string text)
        {
            if (string.IsNullOrEmpty(text)) return null;
            int pos = 0;
            int version = 1;

            int vpos = text.IndexOf("\"version\"", StringComparison.Ordinal);
            if (vpos >= 0)
            {
                string raw = Json.GetString(text, "version", null);
                // version 是数字不是字符串，GetString 取不到，这里直接按数字解析
                // version is a number rather than a string, so GetString misses it and it is parsed as a number here
                int colon = text.IndexOf(':', vpos);
                if (colon > 0)
                {
                    int p = colon + 1;
                    var digits = new StringBuilder();
                    while (p < text.Length && (char.IsDigit(text[p]) || text[p] == '-'))
                    {
                        digits.Append(text[p]);
                        p++;
                    }
                    int parsedVersion;
                    if (digits.Length > 0 && int.TryParse(digits.ToString(), NumberStyles.Integer,
                                                          CultureInfo.InvariantCulture, out parsedVersion))
                    {
                        version = parsedVersion;
                    }
                }
                if (raw != null) { /* GetString 只用于确认键存在 / only used to confirm the key exists */ }
            }

            int arrayStart = text.IndexOf("\"persistentVolumes\"", StringComparison.Ordinal);
            if (arrayStart < 0) return null;
            int lb = text.IndexOf('[', arrayStart);
            if (lb < 0) return null;
            int rb = FindMatchingBracket(text, lb);
            if (rb < 0) return null;   // 截断的 JSON 会走到这里 / a truncated JSON lands here

            var cfg = new VolumeConfig();
            cfg.Version = version;

            // 向后兼容：旧配置没有 outRoot / indexDepth 这两个字段时一律取默认值，绝不报错、绝不写坏
            // backwards compatible: an old configuration without outRoot or indexDepth simply gets the defaults; it must
            // neither fail nor be rewritten into something broken
            if (text.IndexOf("\"outRoot\"", StringComparison.Ordinal) >= 0)
            {
                string rawOutRoot = Json.GetString(text, "outRoot", string.Empty);
                cfg.OutRoot = rawOutRoot == null ? string.Empty : rawOutRoot.Trim();
            }
            if (text.IndexOf("\"indexDepth\"", StringComparison.Ordinal) >= 0)
            {
                int depth = (int)Json.GetLong(text, "indexDepth", DefaultIndexDepth);
                if (depth < MinIndexDepth || depth > MaxIndexDepth)
                {
                    // 越界不静默接受：夹到合法区间并留一条 WARN，让人知道配置里写的值没被照用
                    // an out of range value is never silently accepted: it is clamped and a WARN is logged so it is clear
                    // the configured value was not used as written
                    Log.Warn("[config] indexDepth 越界，已夹到合法区间 / indexDepth is out of range and was clamped: " +
                             depth.ToString(CultureInfo.InvariantCulture) + " -> " +
                             ClampIndexDepth(depth).ToString(CultureInfo.InvariantCulture) +
                             " (允许 / allowed " + MinIndexDepth.ToString(CultureInfo.InvariantCulture) + ".." +
                             MaxIndexDepth.ToString(CultureInfo.InvariantCulture) + ")");
                }
                cfg.IndexDepth = ClampIndexDepth(depth);
            }
            // 旧配置没有 scanNotify 键时保持默认开 / an old configuration without the key keeps the default of on
            int notifyPos = text.IndexOf("\"scanNotify\"", StringComparison.Ordinal);
            if (notifyPos >= 0)
            {
                int notifyColon = text.IndexOf(':', notifyPos);
                if (notifyColon > 0)
                {
                    int p2 = notifyColon + 1;
                    while (p2 < text.Length && (text[p2] == ' ' || text[p2] == '\t' || text[p2] == '\r' || text[p2] == '\n')) p2++;
                    cfg.ScanNotify = !(p2 + 4 <= text.Length && string.Compare(text, p2, "fals", 0, 4, StringComparison.OrdinalIgnoreCase) == 0);
                }
            }
            // 旧配置没有 scanEngine 键时按 auto；取值非法则归一为 auto 并留 WARN
            // an old configuration without scanEngine gets auto; an unknown value normalises to auto with a WARN
            if (text.IndexOf("\"scanEngine\"", StringComparison.Ordinal) >= 0)
            {
                string rawEngine = Json.GetString(text, "scanEngine", string.Empty);
                cfg.ScanEngine = ScanPolicy.NormalizeScanEngine(rawEngine, true);
            }

            // 托盘开关：旧配置（没有 tray 节点）一律按默认「开」，绝不因为缺字段而把托盘关掉
            // the tray switch: an old configuration without a tray node keeps the default of on, so a missing field can
            // never silently disable the tray
            int trayPos = text.IndexOf("\"tray\"", StringComparison.Ordinal);
            if (trayPos >= 0)
            {
                int trayBrace = text.IndexOf('{', trayPos);
                if (trayBrace > 0)
                {
                    int trayEnd = FindMatchingBrace(text, trayBrace);
                    if (trayEnd > trayBrace)
                    {
                        string trayObj = text.Substring(trayBrace, trayEnd - trayBrace + 1);
                        cfg.TrayEnabled = ReadBoolLiteral(trayObj, "enabled", true);
                    }
                }
            }

            // 盘内索引开关：缺这个节点（含所有旧配置）一律按默认「关」，新功能绝不因为字段缺失而被悄悄打开
            // the on-volume index switch: a missing node (every older configuration) keeps the default of off, because a new
            // feature must never be enabled silently by an absent field
            int portablePos = text.IndexOf("\"portableIndex\"", StringComparison.Ordinal);
            if (portablePos >= 0)
            {
                int portableBrace = text.IndexOf('{', portablePos);
                if (portableBrace > 0)
                {
                    int portableEnd = FindMatchingBrace(text, portableBrace);
                    if (portableEnd > portableBrace)
                    {
                        string portableObj = text.Substring(portableBrace, portableEnd - portableBrace + 1);
                        cfg.PortableIndexEnabled = ReadBoolLiteral(portableObj, "enabled", false);
                    }
                }
            }

            // 归档目录回收策略：缺节点（含所有旧配置）一律取缺省 1 / 7，绝不因为字段缺失而把清理关掉或放大
            // the archive reclamation policy: a missing node (every older configuration) keeps the defaults of one and
            // seven days, so an absent field can neither disable nor amplify the cleanup
            int indexPos = text.IndexOf("\"index\"", StringComparison.Ordinal);
            if (indexPos >= 0)
            {
                int indexBrace = text.IndexOf('{', indexPos);
                if (indexBrace > 0)
                {
                    int indexEnd = FindMatchingBrace(text, indexBrace);
                    if (indexEnd > indexBrace)
                    {
                        string indexObj = text.Substring(indexBrace, indexEnd - indexBrace + 1);
                        cfg.StaleKeep = ReadLongLiteral(indexObj, "staleKeep", DefaultStaleKeep);
                        cfg.StaleMaxAgeDays = ReadLongLiteral(indexObj, "staleMaxAgeDays", DefaultStaleMaxAgeDays);
                    }
                }
            }

            // 逐个对象提取（花括号配对，容忍字符串里的花括号）
            // extract object by object using brace matching, tolerating braces inside strings
            pos = lb + 1;
            while (pos < rb)
            {
                int ob = text.IndexOf('{', pos);
                if (ob < 0 || ob > rb) break;
                int oe = FindMatchingBrace(text, ob);
                if (oe < 0 || oe > rb) return null;
                string obj = text.Substring(ob, oe - ob + 1);
                PersistentVolume v = ParseVolume(obj);
                if (v == null) return null;
                if (!string.IsNullOrEmpty(v.Serial))
                {
                    // 历史配置里可能残留网盘条目：2026-11-26 起网盘禁止常驻，加载时忽略并告警，
                    // 下次保存时由 Save 顺手清理（内存里也不保留，否则设置页还会显示它已常驻）
                    // a historical configuration may still hold a network volume: since 2026-11-26 network volumes
                    // cannot be persistent, so the entry is ignored with a WARN and cleaned up on the next save. It is
                    // not kept in memory either, otherwise the settings window would still show it as persistent.
                    if (ConfigStore.IsNetworkType(v.DriveType))
                    {
                        Log.Warn("[config] 网盘不支持常驻，已忽略配置里的该条目 / network volumes cannot be persistent, " +
                                 "the configuration entry is ignored: serial=" + v.Serial + " letter=" + v.Letter +
                                 " type=" + v.DriveType);
                    }
                    else
                    {
                        cfg.PersistentVolumes.Add(v);
                    }
                }
                pos = oe + 1;
            }
            return cfg;
        }

        // 读一个布尔字面量（true/false）：只认这两个词，其余一律回退到默认值。
        // 为什么不复用 scanNotify 那段内联写法：那段只判 "fals" 前缀，遇到写坏的值会静默当真，
        // 而 tray.enabled 一旦被误读成 false，托盘就会「莫名其妙消失」，必须严格。
        // Reads a boolean literal (true/false): only those two words are accepted and anything else falls back to the
        // default. Why not the inline trick used for scanNotify: that one only checks the "fals" prefix, so a broken
        // value silently reads as true, and a tray.enabled misread as false would make the tray vanish for no reason.
        private static bool ReadBoolLiteral(string text, string key, bool fallback)
        {
            if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(key)) return fallback;
            int pos = text.IndexOf("\"" + key + "\"", StringComparison.Ordinal);
            if (pos < 0) return fallback;
            int colon = text.IndexOf(':', pos);
            if (colon < 0) return fallback;
            int p = colon + 1;
            while (p < text.Length && char.IsWhiteSpace(text[p])) p++;
            if (p + 4 <= text.Length && string.Compare(text, p, "true", 0, 4, StringComparison.OrdinalIgnoreCase) == 0) return true;
            if (p + 5 <= text.Length && string.Compare(text, p, "false", 0, 5, StringComparison.OrdinalIgnoreCase) == 0) return false;
            return fallback;
        }

        // 读一个整数（非负）字面量：写坏的、超界的、缺失的一律回退默认值，并在越界时留 WARN
        // Reads a non-negative integer literal: a broken, out of range or missing value falls back to the default, and an
        // out of range value leaves a WARN.
        private static int ReadLongLiteral(string text, string key, int fallback)
        {
            if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(key)) return fallback;
            int pos = text.IndexOf("\"" + key + "\"", StringComparison.Ordinal);
            if (pos < 0) return fallback;
            int colon = text.IndexOf(':', pos);
            if (colon < 0) return fallback;
            int p = colon + 1;
            while (p < text.Length && char.IsWhiteSpace(text[p])) p++;
            long value = 0;
            bool any = false;
            while (p < text.Length && char.IsDigit(text[p]))
            {
                value = value * 10 + (text[p] - '0');
                any = true;
                p++;
                if (value > int.MaxValue) break;
            }
            if (!any) return fallback;
            if (value > int.MaxValue)
            {
                Log.Warn("[config] " + key + " 超出整数范围，按缺省处理 / " + key + " is out of range, using the default: " +
                         fallback.ToString(CultureInfo.InvariantCulture));
                return fallback;
            }
            return (int)value;
        }

        private static PersistentVolume ParseVolume(string obj)
        {
            var v = new PersistentVolume();
            v.Serial = Json.GetString(obj, "serial", string.Empty);
            v.Label = Json.GetString(obj, "label", string.Empty);
            v.Letter = Json.GetString(obj, "letter", string.Empty);
            v.DriveType = Json.GetString(obj, "driveType", string.Empty);
            v.AddedAt = Json.GetString(obj, "addedAt", string.Empty);
            if (string.IsNullOrEmpty(v.Serial)) return null;
            return v;
        }

        // 从 '[' 找到配对的 ']'；跳过字符串内的括号。找不到返回 -1
        // find the matching ']' for a '[' while skipping brackets inside strings; returns -1 when unbalanced
        private static int FindMatchingBracket(string s, int open)
        {
            int depth = 0;
            bool inString = false;
            for (int i = open; i < s.Length; i++)
            {
                char c = s[i];
                if (inString)
                {
                    if (c == '\\') { i++; continue; }
                    if (c == '"') inString = false;
                    continue;
                }
                if (c == '"') { inString = true; continue; }
                if (c == '[') depth++;
                else if (c == ']')
                {
                    depth--;
                    if (depth == 0) return i;
                }
            }
            return -1;
        }

        // 从 '{' 找到配对的 '}'；跳过字符串内的括号。找不到返回 -1
        // find the matching '}' for a '{' while skipping braces inside strings; returns -1 when unbalanced
        private static int FindMatchingBrace(string s, int open)
        {
            int depth = 0;
            bool inString = false;
            for (int i = open; i < s.Length; i++)
            {
                char c = s[i];
                if (inString)
                {
                    if (c == '\\') { i++; continue; }
                    if (c == '"') inString = false;
                    continue;
                }
                if (c == '"') { inString = true; continue; }
                if (c == '{') depth++;
                else if (c == '}')
                {
                    depth--;
                    if (depth == 0) return i;
                }
            }
            return -1;
        }
    }
}
