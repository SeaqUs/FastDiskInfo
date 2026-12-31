// TrayIconLogic.cs - 托盘图标的三态判定与绘制 / the three-state decision and the drawing of the tray icon
// 为什么需要它 / why this exists:
//   托盘此前一律显示 SystemIcons.Application，用户看不出「到底有没有配置常驻盘」，也看不出「是不是正在扫描」。
//   本文件把状态判定（纯函数，--selftest 可红绿自测）与图标绘制（纯 GDI+ 代码绘制，不依赖任何外部图片文件）
//   放在一起：托盘只负责定时复检 + 状态变化时换图标，视觉与语义都集中在这里，便于单独验证。
//   The tray used to show SystemIcons.Application unconditionally, so the user could neither tell whether any
//   persistent volume is configured nor whether a scan is running. This file keeps the state decision (pure functions,
//   covered by --selftest) next to the drawing code (GDI+ only, no external image file). The tray itself does nothing
//   but re-check on a timer and swap the icon when the state really changed, which makes both parts independently
//   verifiable.
// 清晰度要求 / clarity requirements:
//   1) 每个尺寸独立绘制：16 / 20 / 24 / 32 / 48 各画各的，绝不把 32 缩成 16（缩出来的小图标边缘发糊）。
//      Every size is drawn on its own: 16 / 20 / 24 / 32 / 48 never share one source, because downscaling a 32px
//      drawing to 16px blurs the edges.
//   2) 超采样：每个尺寸先按 4 倍画布绘制（16px 先画 64px），再用 HighQualityBicubic + PixelOffsetMode.HighQuality
//      缩到目标尺寸，圆边与警告三角的斜边都不会出现台阶。
//      Supersampling: each size is first drawn on a 4x canvas (16px is drawn at 64px) and then scaled down with
//      HighQualityBicubic plus PixelOffsetMode.HighQuality, so neither the round rim nor the slanted edges of the
//      warning triangle show stair steps.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace FastDiskInfo
{
    // 托盘的三种视觉状态 / the three visual states of the tray icon
    internal enum TrayIconState
    {
        // 未配置：config.json 不存在，或者 persistentVolumes 为空
        // not configured: config.json is missing, or persistentVolumes is empty
        NoConfig = 0,
        // 待命：配置里有常驻盘，且当前没有任何扫描在跑
        // idle: the configuration lists persistent volumes and no scan is running
        Idle = 1,
        // 扫描中：配置里有常驻盘，且 _state\*.state.json 里至少有一个 scanState == "running"
        // scanning: the configuration lists persistent volumes and at least one _state\*.state.json says "running"
        Scanning = 2
    }

    // 托盘图标：状态判定 + 提示文本 + GDI+ 绘制 / the tray icon: state decision, tooltip text and the GDI+ drawing
    internal static class TrayIconLogic
    {
        // 超采样倍数：4 倍画布再缩回目标尺寸 / supersample factor: draw at 4x, then scale back to the target size
        internal const int SupersampleFactor = 4;

        // 需要独立绘制的尺寸清单 / the sizes that each get their own drawing
        internal static readonly int[] IconSizes = new int[] { 16, 20, 24, 32, 48 };

        // 导出预览图用的尺寸（三态 x 三尺寸 = 9 张）/ the sizes used for the exported previews, three states times three sizes
        internal static readonly int[] PreviewSizes = new int[] { 16, 32, 48 };

        // 程序图标（exe 里的 RT_GROUP_ICON 资源）用的尺寸：托盘那五个独立绘制的尺寸再加 256。
        // 256 是任务管理器大图标与资源管理器超大图标视图要用的那一档，必须单独绘制一遍，不能靠把 48 放大。
        // the sizes used by the program icon, that is the five tray sizes drawn independently plus 256. The 256 entry is
        // what the Task Manager large-icon and Explorer extra-large-icon views pick, and it has to be drawn on its own
        // rather than upscaled from the 48 pixel drawing.
        internal static readonly int[] ProgramIconSizes = new int[] { 16, 20, 24, 32, 48, 256 };

        // 程序图标文件名（构建脚本把 assets\ 下的这个文件交给 csc 的 /win32icon）
        // the program icon file name; the build script hands assets\<this name> to csc through /win32icon
        internal const string ProgramIconFileName = "fastdiskinfo.ico";

        // 三态主色 / the primary colour of each state
        private static readonly Color ColorNoConfig = Color.FromArgb(255, 140, 140, 145);   // 灰 / grey
        private static readonly Color ColorIdle = Color.FromArgb(255, 0, 200, 220);         // 青 / cyan
        private static readonly Color ColorScanning = Color.FromArgb(255, 240, 180, 60);    // 琥珀 / amber

        // 警告徽标的配色：深色描边、黄色三角、近乎黑色的感叹号
        // the warning badge palette: a dark rim, a yellow triangle and a near black exclamation mark
        private static readonly Color ColorBadgeRim = Color.FromArgb(255, 32, 32, 36);
        private static readonly Color ColorBadgeFill = Color.FromArgb(255, 250, 200, 50);
        private static readonly Color ColorBadgeMark = Color.FromArgb(255, 24, 24, 26);

        // 盘片内圈与中心轴孔的叠色 / the overlay colours of the inner ring and the centre hub
        private static readonly Color ColorInnerRing = Color.FromArgb(96, 0, 0, 0);
        private static readonly Color ColorHub = Color.FromArgb(200, 20, 20, 24);
        // 扫描弧的颜色（半透明白，任何主色上都看得见）/ the scan arc colour, semi transparent white that reads on any base colour
        private static readonly Color ColorScanArc = Color.FromArgb(215, 255, 255, 255);

        // ---- 状态判定 / state decision ----

        // 三态判定，优先级：未配置 > 扫描中（没配常驻盘就该一直显示警告催配置）
        // decide the state; the priority is "not configured" above "scanning", because with no persistent volume the
        // warning should stay on screen until the user configures one
        internal static TrayIconState ResolveState(VolumeConfig cfg, bool anyScanRunning)
        {
            int count = cfg == null ? 0 : cfg.Serials().Count;
            if (count == 0) return TrayIconState.NoConfig;
            if (anyScanRunning) return TrayIconState.Scanning;
            return TrayIconState.Idle;
        }

        // 该状态是否要画右下角的黄色警告三角 / whether this state gets the yellow warning triangle in the lower right
        internal static bool NeedsWarningBadge(TrayIconState st)
        {
            return st == TrayIconState.NoConfig;
        }

        // 该状态的主色 / the primary colour of this state
        internal static Color StateColor(TrayIconState st)
        {
            switch (st)
            {
                case TrayIconState.NoConfig: return ColorNoConfig;
                case TrayIconState.Scanning: return ColorScanning;
                default: return ColorIdle;
            }
        }

        // 状态的英文短名，用于导出预览图的文件名 / the short English slug of a state, used in exported file names
        internal static string StateSlug(TrayIconState st)
        {
            switch (st)
            {
                case TrayIconState.NoConfig: return "noconfig";
                case TrayIconState.Scanning: return "scanning";
                default: return "idle";
            }
        }

        // 托盘提示文本 / the tray tooltip text
        internal static string BuildTooltip(TrayIconState st, int persistentCount)
        {
            if (persistentCount < 0) persistentCount = 0;
            string count = persistentCount.ToString(CultureInfo.InvariantCulture);
            switch (st)
            {
                case TrayIconState.NoConfig:
                    return "FastDiskInfo - 未配置常驻盘";
                case TrayIconState.Scanning:
                    return "FastDiskInfo - 正在扫描 (" + count + " 个常驻盘)";
                default:
                    return "FastDiskInfo - " + count + " 个常驻盘";
            }
        }

        // ---- 扫描状态探测 / scan-state probing ----

        // 陈旧阈值：状态文件的时间字段（updatedAt 与 startedAt 取较新者）比当前时刻早超过该值，就判定这个 running
        // 是孤儿状态（扫描进程被强杀或机器重启打断后留下的残留），不再视作「正在扫描」。
        // 为什么取 30 分钟：ScanStateFile.Save 每落一次状态都会把 updatedAt 刷成当前 UTC，而扫描侧的 flush 策略缺省是
        // FlushSecs=10 秒 / FlushDirs=500，即真实在跑的扫描最多落后几十秒；连 30 分钟都没有任何推进，只可能是写这份
        // 状态文件的进程已经不在了。阈值比正常刷新周期大两个数量级：宁可晚半小时自愈，也绝不把正常扫描判成陈旧。
        // The staleness threshold: when the newer of the state file's timestamps (updatedAt and startedAt) is more than
        // this far behind now, the running state is an orphan left by a hard kill or a restart and no longer counts as
        // scanning. Why thirty minutes: every ScanStateFile.Save refreshes updatedAt to the current UTC time, and the
        // scanner flushes every ten seconds (FlushSecs) or every five hundred directories, so a live scan never lags
        // more than a few tens of seconds. Thirty minutes without a single update can only mean the writer is gone. The
        // threshold sits two orders of magnitude above the normal refresh period: healing half an hour late is far
        // better than calling a live scan stale.
        internal static readonly TimeSpan ScanStateStaleAfter = TimeSpan.FromMinutes(30);

        // 陈旧告警的节流间隔：托盘每 2 秒复检一次，不节流会把日志写爆（本项目历史上出过 399 B / 6 秒的日志膨胀事故）
        // the throttle interval of the stale warning: the tray re-checks every two seconds, so an unthrottled warning
        // would flood the log, and this project has already been through a log growth incident of 399 B every six seconds
        internal static readonly TimeSpan StaleWarnThrottle = TimeSpan.FromMinutes(10);

        // 陈旧告警的上次打印时刻，按状态文件路径记账（仅内存，进程内节流用）
        // the last printed time of the stale warning per state file path; in memory only, throttling is per process
        private static readonly Dictionary<string, DateTime> s_staleWarnedUtc = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        // 一份状态文件的头部探测结果：状态字符串与两个时间字段
        // the head probe result of one state file: the state string plus both timestamp fields
        internal struct ScanStateHead
        {
            internal string ScanState;
            internal string UpdatedAt;
            internal string StartedAt;

            // 判定用的时间戳：updatedAt 与 startedAt 取较新者；两者都解析不出则为 DateTime.MinValue
            // the timestamp used for the decision: the newer of updatedAt and startedAt, MinValue when neither parses
            internal DateTime NewestStamp()
            {
                DateTime updated = ScanStateFile.ParseStamp(UpdatedAt);
                DateTime started = ScanStateFile.ParseStamp(StartedAt);
                return updated > started ? updated : started;
            }

            // 是否真实地表示「正在扫描」：状态为 running 且时间戳未超阈值。
            // 时间字段缺失或解析不出时按旧行为仍算在扫——升级前写的状态文件没有这些字段，把它们一律判成陈旧会把
            // 正常续跑的状态一并误杀；向后兼容优先于激进自愈。
            // whether this genuinely means running: the state is running and the timestamp is within the threshold. A
            // missing or unparseable timestamp keeps the old behaviour and still counts as running, because state files
            // written before this change carry no timestamps and treating them as stale would kill healthy resumes;
            // backward compatibility comes before aggressive self healing.
            internal bool IsRunning(DateTime nowUtc, TimeSpan staleAfter)
            {
                if (!string.Equals(ScanState, "running", StringComparison.OrdinalIgnoreCase)) return false;
                DateTime stamp = NewestStamp();
                if (stamp == DateTime.MinValue) return true;
                return (nowUtc - stamp) <= staleAfter;
            }
        }

        // <outRoot>\_state 下是否有任何一个 *.state.json 真实地报告「正在扫描」（running 且时间未超阈值）
        // whether any *.state.json under <outRoot>\_state genuinely reports scanning: running with a timestamp inside
        // the threshold
        // 只读文件开头 8KB：scanState 与时间字段都在状态文件的前段，这样每 2 秒复检也不会把整个状态文件读进内存。
        // only the first 8 KB are read: scanState and the timestamps all sit in the leading part of a state file, so a
        // two-second re-check never pulls a whole state file into memory.
        internal static bool AnyScanRunning(string outRoot)
        {
            return AnyScanRunning(outRoot, DateTime.UtcNow);
        }

        // 同上，但由调用方给出「当前时刻」：自检用它固定时间基准，使陈旧判定可红绿验证
        // the same probe with the current time supplied by the caller: the self test needs a fixed time base to make
        // the staleness decision verifiable
        internal static bool AnyScanRunning(string outRoot, DateTime nowUtc)
        {
            try
            {
                if (string.IsNullOrEmpty(outRoot)) return false;
                string stateDir = Path.Combine(outRoot, "_state");
                if (!Directory.Exists(stateDir)) return false;

                string[] files;
                try
                {
                    files = Directory.GetFiles(stateDir, "*.state.json");
                }
                catch (Exception ex)
                {
                    Log.Warn("[trayicon] 无法枚举状态目录 / cannot enumerate the state directory: " + stateDir +
                             " error=" + ex.GetType().Name + ": " + ex.Message);
                    return false;
                }

                foreach (string file in files)
                {
                    ScanStateHead head = ReadStateHead(file);
                    if (head.IsRunning(nowUtc, ScanStateStaleAfter)) return true;
                    // 是 running 但已陈旧：按「没在扫」处理，同时留一条节流告警便于现场排查
                    // running but stale: treat it as not scanning and leave a throttled warning for field diagnosis
                    if (string.Equals(head.ScanState, "running", StringComparison.OrdinalIgnoreCase))
                    {
                        WarnStaleOnce(file, head, nowUtc);
                    }
                }
                return false;
            }
            catch (Exception ex)
            {
                // 探测失败一律按「没在扫」处理：图标退回待命，绝不因为读不到状态就阻止托盘显示
                // a failed probe always means "not scanning": the icon falls back to idle instead of hiding the tray
                try
                {
                    Log.Warn("[trayicon] 扫描状态探测失败 / probing the scan state failed: " + ex.GetType().Name + ": " + ex.Message);
                }
                catch { }
                return false;
            }
        }

        // 陈旧告警（按路径节流）/ the stale warning, throttled per path
        private static void WarnStaleOnce(string file, ScanStateHead head, DateTime nowUtc)
        {
            try
            {
                lock (s_staleWarnedUtc)
                {
                    DateTime last;
                    if (s_staleWarnedUtc.TryGetValue(file, out last) && (nowUtc - last) < StaleWarnThrottle) return;
                    s_staleWarnedUtc[file] = nowUtc;
                }
                Log.Warn("[trayicon] running 状态已陈旧，不视作正在扫描 / stale running state ignored: " + file +
                         " newestStamp=" + head.NewestStamp().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture) +
                         " thresholdMinutes=" + ((int)ScanStateStaleAfter.TotalMinutes).ToString(CultureInfo.InvariantCulture));
            }
            catch { }
        }

        // 从状态文件开头取 scanState 的值；取不到返回空串
        // read the scanState value from the head of a state file; an empty string means it could not be read
        internal static string ReadScanState(string path)
        {
            return ReadStateHead(path).ScanState;
        }

        // 从状态文件开头一次性取出 scanState / updatedAt / startedAt（8KB 头部，字段顺序与 ScanStateFile.Save 一致）
        // read scanState, updatedAt and startedAt in one pass over the first 8 KB of a state file; the field order
        // matches ScanStateFile.Save
        internal static ScanStateHead ReadStateHead(string path)
        {
            var head = new ScanStateHead();
            head.ScanState = string.Empty;
            head.UpdatedAt = string.Empty;
            head.StartedAt = string.Empty;
            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var reader = new StreamReader(fs, Encoding.UTF8))
                {
                    char[] buffer = new char[8192];
                    int read = reader.Read(buffer, 0, buffer.Length);
                    if (read <= 0) return head;
                    string text = new string(buffer, 0, read);
                    head.ScanState = Json.GetString(text, "scanState", string.Empty);
                    head.UpdatedAt = Json.GetString(text, "updatedAt", string.Empty);
                    head.StartedAt = Json.GetString(text, "startedAt", string.Empty);
                }
            }
            catch
            {
                // 读不到就保持空字段：scanState 为空即不视作在扫，时间字段为空即按「无时间戳」处理
                // an unreadable head keeps the empty fields: an empty scanState means not scanning, and an empty
                // timestamp is handled as "no timestamp"
            }
            return head;
        }

        // 启动收敛：把「running 但已陈旧、且没有任何进程持有该卷扫描锁」的状态文件改写为 interrupted。
        // 为什么是保守的双条件：新鲜 running 可能正是启动瞬间还在跑的恢复扫描，持锁的 running 说明另一进程正在扫，
        // 两种情况都不能碰；只有「陈旧 + 无锁」才既不可能在跑、也不会有别的进程替我们把状态刷回去。
        // 拿不准时宁可不收敛：这一层只负责把现场清干净，托盘的显示正确性由第一层的陈旧判定保证。
        // Startup convergence: rewrite state files that say running while being stale and while no process holds the
        // scan lock of that volume into interrupted. Why the two conditions are conservative: a fresh running state may
        // be a resumed scan that is literally running right now, and a locked running state means another process is
        // scanning, so neither may be touched. Only stale plus lock free can neither be running nor get its state
        // refreshed by somebody else. When in doubt it converges nothing: this layer only cleans the scene, and the
        // tray display is guaranteed by the staleness decision of the first layer.
        internal static int ConvergeStaleRunningStates(string outRoot)
        {
            return ConvergeStaleRunningStates(outRoot, DateTime.UtcNow);
        }

        // 同上，由调用方给出「当前时刻」/ the same with the current time supplied by the caller
        internal static int ConvergeStaleRunningStates(string outRoot, DateTime nowUtc)
        {
            int converged = 0;
            try
            {
                if (string.IsNullOrEmpty(outRoot)) return 0;
                string stateDir = Path.Combine(outRoot, "_state");
                if (!Directory.Exists(stateDir)) return 0;

                string[] files;
                try
                {
                    files = Directory.GetFiles(stateDir, "*.state.json");
                }
                catch (Exception ex)
                {
                    Log.Warn("[trayicon] 启动收敛：无法枚举状态目录 / startup convergence cannot enumerate the state directory: " +
                             stateDir + " error=" + ex.GetType().Name + ": " + ex.Message);
                    return 0;
                }

                foreach (string file in files)
                {
                    try
                    {
                        ScanStateHead head = ReadStateHead(file);
                        // 只处理「running 且陈旧」的文件，其余（含新鲜 running 与时间字段缺失的旧文件）一律不碰
                        // only files that are running and stale are handled; everything else is left alone, including a
                        // fresh running state and legacy files without timestamps
                        if (head.IsRunning(nowUtc, ScanStateStaleAfter)) continue;
                        if (!string.Equals(head.ScanState, "running", StringComparison.OrdinalIgnoreCase)) continue;

                        ScanStateFile st = ScanStateFile.Load(file);
                        if (st == null) continue;

                        // 该卷的扫描锁被持有 = 有进程在扫，绝不改写
                        // a held scan lock means another process is scanning, so the file is never rewritten
                        string drive = DriveOfRoot(st.Root);
                        if (drive != null)
                        {
                            string lockError;
                            using (ScanLock lockHandle = ScanLock.TryAcquire(drive, out lockError))
                            {
                                if (lockHandle == null) continue;
                            }
                        }

                        st.ScanState = "interrupted";
                        st.FinishedAt = string.Empty;
                        if (string.IsNullOrEmpty(st.LastError))
                        {
                            st.LastError = "stale running state converged at startup (no scan in progress)";
                        }
                        st.Save(file);
                        converged++;
                        Log.Warn("[trayicon] 启动收敛：陈旧 running 状态已改写为 interrupted / startup convergence rewrote a stale " +
                                 "running state into interrupted: " + file +
                                 " root=" + st.Root + " newestStamp=" +
                                 head.NewestStamp().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
                    }
                    catch (Exception ex)
                    {
                        Log.Warn("[trayicon] 启动收敛：处理单个状态文件失败 / startup convergence failed on one state file: " +
                                 file + " error=" + ex.GetType().Name + ": " + ex.Message);
                    }
                }
            }
            catch (Exception ex)
            {
                try
                {
                    Log.Warn("[trayicon] 启动收敛失败 / startup convergence failed: " + ex.GetType().Name + ": " + ex.Message);
                }
                catch { }
            }
            return converged;
        }

        // 从状态文件的 root 字段取盘符（形如 "U:\" 取 "U:"）；不是盘符形式（网络路径等）返回 null
        // take the drive out of the state file's root field ("U:\" yields "U:"); a non drive form such as a network path
        // returns null
        private static string DriveOfRoot(string root)
        {
            if (string.IsNullOrEmpty(root)) return null;
            if (root.Length < 2) return null;
            if (root[1] != ':') return null;
            char letter = root[0];
            if (!char.IsLetter(letter)) return null;
            return char.ToUpperInvariant(letter).ToString() + ":";
        }

        // ---- 绘制 / drawing ----

        // 生成目标尺寸的位图（4 倍超采样后 HighQualityBicubic 缩回）/ build the bitmap at the target size
        internal static Bitmap DrawBitmap(TrayIconState st, int size)
        {
            if (size < 8) size = 8;
            if (size > 256) size = 256;
            Bitmap canvas = DrawCanvas(st, size * SupersampleFactor);
            try
            {
                return Downscale(canvas, size);
            }
            finally
            {
                canvas.Dispose();
            }
        }

        // 生成托盘用的 Icon（调用方负责 Dispose）/ build the Icon for the tray, the caller owns the returned handle
        internal static Icon BuildIcon(TrayIconState st, int size)
        {
            Bitmap bitmap = DrawBitmap(st, size);
            try
            {
                return ToIcon(bitmap);
            }
            finally
            {
                bitmap.Dispose();
            }
        }

        // 在 4 倍画布上绘制「盘片 + 扫描弧（+ 警告徽标）」/ draw "platter plus scan arc (plus the warning badge)" at 4x
        private static Bitmap DrawCanvas(TrayIconState st, int s)
        {
            var bmp = new Bitmap(s, s, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            using (var stateBrush = new SolidBrush(StateColor(st)))
            using (var ringBrush = new SolidBrush(ColorInnerRing))
            using (var hubBrush = new SolidBrush(ColorHub))
            using (var arcPen = new Pen(ColorScanArc, Math.Max(1.0f, s * 0.075f)))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.CompositingQuality = CompositingQuality.HighQuality;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.Clear(Color.Transparent);

                bool badge = NeedsWarningBadge(st);

                // 有徽标时盘片左移并缩小，让右下角留出警告三角的位置
                // with a badge the platter moves up-left and shrinks, leaving the lower right corner to the triangle
                float cx = badge ? s * 0.44f : s * 0.50f;
                float cy = badge ? s * 0.44f : s * 0.50f;
                float r = badge ? s * 0.40f : s * 0.46f;

                // 盘片本体 / the platter itself
                g.FillEllipse(stateBrush, cx - r, cy - r, r * 2f, r * 2f);

                // 内圈：小尺寸下靠这层暗环把「盘片」与「一个圆点」区分开
                // the inner ring: at small sizes this dark band is what separates "a platter" from "a dot"
                float rInner = r * 0.62f;
                g.FillEllipse(ringBrush, cx - rInner, cy - rInner, rInner * 2f, rInner * 2f);

                // 中心轴孔 / the centre hub
                float rHub = r * 0.26f;
                g.FillEllipse(hubBrush, cx - rHub, cy - rHub, rHub * 2f, rHub * 2f);

                // 扫描弧：沿盘片外沿的白色弧，表达「扫描中」这个共同的图形语义
                // the scan arc: a white arc along the outer rim, the shared visual motif of scanning
                float rArc = r * 0.84f;
                g.DrawArc(arcPen, cx - rArc, cy - rArc, rArc * 2f, rArc * 2f, 190.0f, 155.0f);

                if (badge) DrawWarningBadge(g, s);
            }
            return bmp;
        }

        // 右下角的黄色警告三角 + 黑色感叹号 / the yellow warning triangle with a black exclamation mark, lower right
        private static void DrawWarningBadge(Graphics g, int s)
        {
            // 三角几何：顶点朝上，底边贴近画布右下（1.5 倍外扩后正好铺到画布边缘）
            // triangle geometry: apex up, base hugging the lower right after the 1.5x expansion
            float apexX = s * 0.72f;
            float apexY = s * 0.50f;
            float halfW = s * 0.21f;
            float baseY = s * 0.97f;

            var tri = new PointF[]
            {
                new PointF(apexX, apexY),
                new PointF(apexX - halfW, baseY),
                new PointF(apexX + halfW, baseY)
            };

            using (var rimBrush = new SolidBrush(ColorBadgeRim))
            using (var fillBrush = new SolidBrush(ColorBadgeFill))
            using (var markBrush = new SolidBrush(ColorBadgeMark))
            {
                // 1) 深色三角先按 1.5 倍外扩铺一层：小尺寸下正是这圈深色描边让徽标从盘片上「跳」出来
                // 1) lay down a dark triangle expanded 1.5x: at small sizes this rim is what makes the badge pop off
                //    the platter instead of blending into it
                PointF[] rim = ScaleAboutCentroid(tri, 1.5f);
                g.FillPolygon(rimBrush, rim);

                // 2) 黄色三角本体 / 2) the yellow triangle itself
                g.FillPolygon(fillBrush, tri);

                // 3) 黑色感叹号：竖条 + 圆点，两者都留在黄色区域内
                // 3) the black exclamation mark: a bar plus a dot, both kept inside the yellow area
                float barW = s * 0.078f;
                float barTop = s * 0.610f;
                float barBottom = s * 0.755f;
                g.FillRectangle(markBrush, apexX - barW * 0.5f, barTop, barW, barBottom - barTop);

                float dotR = s * 0.062f;
                float dotY = s * 0.845f;
                g.FillEllipse(markBrush, apexX - dotR, dotY - dotR, dotR * 2f, dotR * 2f);
            }
        }

        // 以三角形重心为中心按倍数缩放三个顶点 / scale the three vertices about the centroid of the triangle
        private static PointF[] ScaleAboutCentroid(PointF[] tri, float factor)
        {
            float cx = (tri[0].X + tri[1].X + tri[2].X) / 3f;
            float cy = (tri[0].Y + tri[1].Y + tri[2].Y) / 3f;
            var scaled = new PointF[tri.Length];
            for (int i = 0; i < tri.Length; i++)
            {
                scaled[i] = new PointF(cx + (tri[i].X - cx) * factor, cy + (tri[i].Y - cy) * factor);
            }
            return scaled;
        }

        // 高质量缩放到目标尺寸 / scale down to the target size with the highest quality settings
        private static Bitmap Downscale(Bitmap source, int size)
        {
            var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.CompositingQuality = CompositingQuality.HighQuality;
                g.Clear(Color.Transparent);
                g.DrawImage(source, new Rectangle(0, 0, size, size), 0, 0, source.Width, source.Height, GraphicsUnit.Pixel);
            }
            return bmp;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyIcon(IntPtr handle);

        // 位图 -> Icon：Clone 出一份自持句柄的托管图标，原句柄立即销毁
        // bitmap to Icon: Clone yields a managed icon that owns its own handle, then the original handle is destroyed
        // 不销毁原句柄的话，托盘每 2 秒换一次图标就会泄漏一个 GDI 句柄。
        // without destroying the original handle, swapping the tray icon every two seconds would leak a GDI handle each time.
        private static Icon ToIcon(Bitmap bitmap)
        {
            IntPtr handle = bitmap.GetHicon();
            try
            {
                using (Icon borrowed = Icon.FromHandle(handle))
                {
                    return (Icon)borrowed.Clone();
                }
            }
            finally
            {
                try { DestroyIcon(handle); } catch { }
            }
        }

        // ---- 预览图导出（供人工目视，不参与运行时逻辑）/ preview export, for human inspection only ----

        // 导出三态 x 三尺寸的 PNG，返回写出的文件清单 / export the 9 preview PNGs and return the written paths
        internal static List<string> ExportPreviews(string directory)
        {
            var written = new List<string>();
            if (string.IsNullOrEmpty(directory)) return written;
            if (!Directory.Exists(directory)) Directory.CreateDirectory(directory);

            var states = new TrayIconState[] { TrayIconState.NoConfig, TrayIconState.Idle, TrayIconState.Scanning };
            foreach (TrayIconState st in states)
            {
                foreach (int size in PreviewSizes)
                {
                    string name = StateSlug(st) + "-" + size.ToString(CultureInfo.InvariantCulture) + ".png";
                    string path = Path.Combine(directory, name);
                    using (Bitmap bmp = DrawBitmap(st, size))
                    {
                        bmp.Save(path, ImageFormat.Png);
                    }
                    written.Add(path);
                }
            }
            return written;
        }

        // ---- 程序图标导出（三态 PNG + 多尺寸 ICO；开发用，不进运行时）/ program icon export, development only ----

        // 导出三态在六个尺寸上的 PNG，再把 Idle 态打成多尺寸 ICO，返回写出的文件清单
        // export the three states at six sizes as PNG files and pack the Idle state into a multi size ICO; the list of
        // written paths comes back so the caller can report byte sizes instead of assuming success
        // 失败一律抛异常：绝不静默生成空文件（调用方据此以非零码退出）
        // any failure throws, so a zero byte file can never be produced silently and the caller exits non zero
        internal static List<string> ExportIconSet(string directory)
        {
            if (string.IsNullOrEmpty(directory)) throw new ArgumentException("a target directory is required / 需要目标目录");
            Directory.CreateDirectory(directory);

            var written = new List<string>();
            var states = new TrayIconState[] { TrayIconState.NoConfig, TrayIconState.Idle, TrayIconState.Scanning };

            // 1) 三态 x 六尺寸的 PNG（命名与既有预览导出一致：idle-16.png 这种）
            // 1) three states times six sizes as PNG, named like the existing preview export, for example idle-16.png
            foreach (TrayIconState st in states)
            {
                foreach (int size in ProgramIconSizes)
                {
                    string path = Path.Combine(directory, StateSlug(st) + "-" + size.ToString(CultureInfo.InvariantCulture) + ".png");
                    using (Bitmap bmp = DrawBitmap(st, size))
                    {
                        bmp.Save(path, ImageFormat.Png);
                    }
                    written.Add(path);
                }
            }

            // 2) ICO：只收 Idle 态（待命是程序最常处于的样子），十六到二五六六个尺寸各一块 PNG
            // 2) the ICO carries the Idle state only, which is what the program looks like most of the time, with one PNG
            //    block per size from 16 up to 256
            var sizes = new List<int>();
            var payloads = new List<byte[]>();
            foreach (int size in ProgramIconSizes)
            {
                using (Bitmap bmp = DrawBitmap(TrayIconState.Idle, size))
                {
                    sizes.Add(size);
                    payloads.Add(IconPack.EncodePng(bmp));
                }
            }
            byte[] ico = IconPack.BuildIco(sizes, payloads);
            // 写完立刻回读校验，避免把一个结构错的 ICO 交给 csc
            // validate the bytes right away so a structurally wrong ICO is never handed to csc
            IconPack.ValidateIco(ico, sizes.Count);
            string icoPath = Path.Combine(directory, ProgramIconFileName);
            File.WriteAllBytes(icoPath, ico);
            written.Add(icoPath);
            return written;
        }
    }
}
