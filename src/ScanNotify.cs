// ScanNotify.cs - 扫描完成通知（托盘气泡，约 10 秒）/ scan completion notification (tray balloon, about 10 seconds)
// 背景 / Background：
//   扫完盘没有任何提示，用户不知道何时扫完，容易在扫描中拔盘（对移动盘有数据损坏风险）。
//   这里用 NotifyIcon.ShowBalloonTip 弹一次气泡：实现最简单、Win7 起全版本可用；Win10/11 由系统转成 Toast 呈现。
//   明确不使用 Windows.UI.Notifications：它需要 WinRT 与打包应用身份，不符合「单个 exe、.NET Framework 4.0+」的约束。
//   A finished scan used to be silent, so users could not tell when it was safe to unplug a drive. This uses
//   NotifyIcon.ShowBalloonTip once per round: the simplest form that works from Windows 7 on (10/11 turn it into a
//   toast). Windows.UI.Notifications is deliberately not used: it needs WinRT and a packaged app identity, which
//   conflicts with the single-exe, .NET Framework 4.0+ constraint.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Text;
using System.Windows.Forms;

namespace FastDiskInfo
{
    // 一次扫描的结果摘要，用来拼通知文案 / one scan's summary, used to build the notification text
    internal sealed class ScanOutcome
    {
        internal string Drive = string.Empty;
        internal string Label = string.Empty;
        internal string State = "complete";
        internal long ElapsedMs;
        // 分段耗时：扫描本身（scanStartedAt -> dataFinishedAt）与随后的索引渲染（dataFinishedAt -> renderedAt）。
        // -1 表示未知（旧状态文件没有这些字段），此时文案退回「用时」单项显示，绝不显示 0 或负数。
        // Staged durations: the scan itself and the index render that follows it. -1 means unknown (a legacy state has
        // no such fields); the text then falls back to the single "in <duration>" wording and never shows 0 or a
        // negative number.
        internal long ScanMs = -1;
        internal long RenderMs = -1;
        internal long TotalMs = -1;
        // 本次是不是续跑（决定「已扫完（续跑）」与「续扫」的措辞）
        // whether this run was a resume, which drives the "finished (resumed)" and "resumed scan" wording
        internal bool Resumed;
        // 单次扫描（--once）专用标记：这条路径的气泡在扫描结束时就弹出，索引渲染此时还没开始，
        // 因此耗时只能叫「扫描用时」，绝不能让用户以为秒数里含渲染。
        // direct --once flag: this path shows its balloon when the scan ends, before the index render even starts, so the
        // duration may only be labelled "scan time" and never read as if the render were included.
        internal bool DirectOnce;
        // 索引未生成标记：扫描本身完成了，但随后的渲染被拒绝 / 清单缺失 / 抛异常 / 唯一性自检失败。
        // 由状态文件的 indexError 字段带出来，气泡据此显式写「索引未生成」，绝不把索引没更新说成完成。
        // index-not-generated flag: the scan itself finished but the render that follows was refused, found no inventory,
        // threw or failed its uniqueness check. It comes from the indexError field of the state file so the balloon can
        // say "index not generated" instead of reporting the run as fully complete.
        internal bool IndexFailed;
        internal long Files;
        internal long Folders;
        internal string Note = string.Empty;
    }

    internal static class ScanNotify
    {
        // 气泡停留时间（毫秒）：规格要求约 10 秒 / how long the balloon stays, about 10 seconds as specified
        internal const int BalloonMs = 10000;
        // 多卷合并窗口：子进程密集结束时的等待时间，用来把同一轮的多个卷合成一条
        // batch window: how long to wait so several volumes finishing in one round collapse into one balloon
        internal const int BatchWindowMs = 3000;
        // 投递等待：给 Shell 一点时间把气泡交给通知区域，再撤图标（气泡本身由系统继续显示）
        // delivery wait: give the shell a moment to hand the balloon to the notification area before the icon goes away
        internal const int DeliveryWaitMs = 1200;
        // 低于这个耗时且全部成功 = 「已是最新，无需扫描」，不弹气泡 / under this duration with all-complete results
        // the run did nothing, so no balloon is shown
        internal const int IdleThresholdMs = 1000;
        // 索引渲染低于这个时长就不单独显示：否则「索引渲染 1 秒」只是噪音，扫描时长已经说明了一切
        // below this duration the render is not shown on its own: "index render 1 second" is pure noise while the scan
        // duration already tells the story
        internal const int RenderNoiseThresholdMs = 5000;

        // 总开关，由 config.json 的 scanNotify 决定，默认开 / master switch taken from config, on by default
        internal static bool Enabled = true;

        // 输出根：文件信令（NotifyBus）的落点。由 Program.Main 与 Daemon.Run 在解析完路径后设置。
        // the output root the file signalling (NotifyBus) lives under; set by Program.Main and Daemon.Run once paths are
        // resolved
        internal static string OutRoot = string.Empty;

        // 同进程气泡宿主：托盘（TrayContext）起来后注入自己那个 NotifyIcon 的弹泡委托，退出时注入 null。
        // 注入后**绝不**再 new 第二个 NotifyIcon —— 这正是 2026-12-02 那个「扫描时多冒一个图标」的根因。
        // the in-process balloon host: TrayContext injects a delegate that uses its own NotifyIcon once the tray is up, and
        // injects null on exit. While a host is present this code never creates a second NotifyIcon, which is exactly the
        // root cause of the duplicate icon reported on 2026-12-02.
        private static Action<string, string, bool> s_balloonHost;
        internal static void SetBalloonHost(Action<string, string, bool> host)
        {
            s_balloonHost = host;
        }
        internal static bool HasBalloonHost
        {
            get { return s_balloonHost != null; }
        }

        // ---- 自检计数：三条通道各走没走，必须能被观测（否则「没多图标」只是一句空话）----
        // ---- self test counters: which of the three channels ran must be observable, otherwise "no extra icon" is just a claim
        // 走同进程托盘 / went through the in-process tray host
        internal static int ViaTrayHostCount;
        // 走跨进程请求文件 / went through the cross process request file
        internal static int ViaTrayRequestCount;
        // 建了临时 NotifyIcon（回退路径，只允许在没有托盘时发生）/ a temporary NotifyIcon was created, the fallback only
        internal static int TemporaryIconCount;
        // 测试钩子：把「托盘存活」判定强制成 false，用来证明分支确实在起作用（负对照 B）
        // test hook: forces the "tray alive" verdict to false, which proves the branch really matters (negative control B)
        internal static bool ForceTrayDeadForTest;

        // 开关合并规则（守护与单卷扫描共用）：配置默认开，--no-notify 一律优先。
        // 抽成纯函数是为了让自检能直接验证两条路径（守护 / 单次扫描）的合并结果一致，
        // 而不是各自写一份布尔表达式、漏掉其中一条分支。
        // The merge rule shared by the daemon and the one shot scan: on by default from the configuration, and
        // --no-notify always wins. It is a pure function so the self test can verify both paths agree instead of each
        // site keeping its own boolean expression and one of them forgetting a branch.
        internal static bool ResolveEnabled(VolumeConfig cfg, bool noNotify)
        {
            // 配置缺失时按「默认开」，但只要命令行给了 --no-notify 就必须关：两条路径（守护 / 单次扫描）一致
            // a missing configuration means "on by default", but an explicit --no-notify always wins, identically on both
            // paths (daemon and one shot scan)
            return (cfg == null || cfg.ScanNotify) && !noNotify;
        }

        // 便于自检核对：最近一次是否真的调用了气泡接口 / lets the self test check whether the balloon call happened
        internal static string LastShownTitle = string.Empty;
        internal static string LastShownText = string.Empty;
        internal static int ShownCount;

        // 自检专用：为 true 时只走到「投递」这一层就停下，绝不真的弹气泡（CI 上没有桌面）
        // self test only: when true the flow stops at the delivery layer and never pops a real balloon (CI has no desktop)
        internal static bool SuppressDelivery;
        internal static int DeliverCount;
        internal static string LastDeliveryTitle = string.Empty;
        internal static string LastDeliveryText = string.Empty;
        internal static bool LastDeliveryWarning;

        // 卷标：取不到就返回空串（盘符就够了，绝不因为取卷标失败而抛）
        // the volume label, or an empty string when it cannot be read (the drive letter alone is enough, never throw)
        internal static string SafeLabel(string drive)
        {
            try
            {
                if (string.IsNullOrEmpty(drive)) return string.Empty;
                var di = new System.IO.DriveInfo(drive);
                return di.IsReady ? di.VolumeLabel : string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        internal static bool IsSuccess(string state)
        {
            return string.Equals(state, "complete", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsPartial(string state)
        {
            return string.Equals(state, "partial", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsInterrupted(string state)
        {
            return string.Equals(state, "interrupted", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(state, "running", StringComparison.OrdinalIgnoreCase);
        }

        // 三态标题：完成 / 部分完成 / 失败（中断也算失败口径，但文案单独区分）
        // the three title states: complete / partial / failed (an interruption is a failure, with its own wording)
        internal static string TitleFor(string state)
        {
            if (IsSuccess(state)) return "扫描完成 / Scan complete";
            if (IsPartial(state)) return "扫描未完成（部分）/ Scan incomplete (partial)";
            if (IsInterrupted(state)) return "扫描被中断 / Scan interrupted";
            return "扫描失败 / Scan failed";
        }

        // 是否该按「警告」图标呈现 / whether the balloon should read as a warning
        internal static bool IsWarning(string state)
        {
            return !IsSuccess(state);
        }

        // 用时：秒 / 分秒 / 时分，与渲染日志里的中文口径一致
        // duration in seconds, minutes+seconds, or hours+minutes, matching the Chinese wording used elsewhere
        internal static string FormatDuration(long elapsedMs)
        {
            if (elapsedMs < 0) elapsedMs = 0;
            long seconds = elapsedMs / 1000;
            if (seconds < 60)
            {
                return seconds.ToString(CultureInfo.InvariantCulture) + " 秒";
            }
            long minutes = seconds / 60;
            long restSeconds = seconds % 60;
            if (minutes < 60)
            {
                return restSeconds == 0
                    ? minutes.ToString(CultureInfo.InvariantCulture) + " 分钟"
                    : minutes.ToString(CultureInfo.InvariantCulture) + " 分 " + restSeconds.ToString(CultureInfo.InvariantCulture) + " 秒";
            }
            long hours = minutes / 60;
            long restMinutes = minutes % 60;
            return hours.ToString(CultureInfo.InvariantCulture) + " 小时 " + restMinutes.ToString(CultureInfo.InvariantCulture) + " 分";
        }

        // 千分位数字，例如 2,030,148 / thousands separator, e.g. 2,030,148
        internal static string FormatCount(long value)
        {
            return value.ToString("N0", CultureInfo.InvariantCulture);
        }

        // 卷标识：盘符 + 卷标（没有卷标就只写盘符）/ volume identity: drive letter plus label when there is one
        internal static string VolumeTag(ScanOutcome o)
        {
            if (o == null) return string.Empty;
            if (string.IsNullOrEmpty(o.Label)) return o.Drive;
            return o.Drive + "（" + o.Label + "）";
        }

        // 是否具备分段耗时（三段都已知且自洽）。旧状态文件缺字段时一律为 false，文案退回「用时」单项。
        // whether the staged durations are usable: all three are known and consistent. A legacy state returns false here
        // and the text falls back to the single duration.
        internal static bool HasStagedDurations(ScanOutcome o)
        {
            if (o == null) return false;
            if (o.ScanMs < 0 || o.RenderMs < 0 || o.TotalMs < 0) return false;
            if (o.TotalMs < o.ScanMs || o.ScanMs < 0) return false;
            return o.ScanMs > 0 || o.RenderMs > 0;
        }

        // 单卷正文：卷标识 + 用时 + 文件/目录数（失败/部分再补原因摘要）
        // single-volume body: identity, duration, file and folder counts, plus the reason for a failure or a partial run
        internal static string BodyFor(ScanOutcome o)
        {
            if (o == null) return string.Empty;
            var sb = new StringBuilder();
            sb.Append(VolumeTag(o));
            if (IsSuccess(o.State))
            {
                // 续跑收尾明确写「续跑」，让「续扫 3 分」不会被误读成整卷只花了 3 分钟
                // a resumed run says so explicitly, so "resumed scan 3 minutes" is never read as the whole volume
                // having taken three minutes
                sb.Append(o.Resumed ? " 已扫完（续跑）/ finished (resumed)" : " 已扫完 / finished");
            }
            else if (IsPartial(o.State))
            {
                sb.Append(" 未扫完（部分）/ partial");
            }
            else if (IsInterrupted(o.State))
            {
                sb.Append(" 被中断 / interrupted");
            }
            else
            {
                sb.Append(" 失败 / failed");
            }
            if (HasStagedDurations(o))
            {
                // 分开显示：扫描 / 索引渲染 / 合计（三段数字必须自洽，合计 = 扫描 + 渲染）
                // staged display: the scan, the index render and the total, and the three numbers must agree
                sb.Append(" · ").Append(o.Resumed ? "续扫 / resumed scan " : "扫描 / scan ")
                  .Append(FormatDuration(o.ScanMs));
                if (o.RenderMs >= RenderNoiseThresholdMs)
                {
                    sb.Append(" · 索引渲染 / index render ").Append(FormatDuration(o.RenderMs));
                    sb.Append("（合计 / total ").Append(FormatDuration(o.TotalMs)).Append("）");
                }
                else
                {
                    // 渲染耗时很短就不单独写，免得出现「索引渲染 0 秒」这种噪音；有实质合计才补上合计
                    // a very short render is not shown on its own (no "index render 0 seconds" noise); the total is
                    // added only when it actually differs from the scan duration
                    if (o.TotalMs - o.ScanMs >= IdleThresholdMs)
                    {
                        sb.Append("（合计 / total ").Append(FormatDuration(o.TotalMs)).Append("）");
                    }
                }
            }
            else if (o.DirectOnce)
            {
                // 单次扫描：气泡在扫描结束时就弹，渲染还没开始，所以只能写「扫描用时」
                // a one shot scan: the balloon is shown when the scan ends and the render has not started yet, so the
                // label must say "scan time" and nothing else
                sb.Append(" · 扫描用时 / scan time ").Append(FormatDuration(o.ElapsedMs));
            }
            else
            {
                // 旧状态没有分段时刻：退回单项「用时」，绝不显示 0 或负数
                // a legacy state has no staged timestamps: fall back to the single duration, never to 0 or a negative
                sb.Append(" · 用时 / in ").Append(FormatDuration(o.ElapsedMs));
            }
            sb.Append(" · ").Append(FormatCount(o.Files)).Append(" 文件 / files");
            sb.Append(" / ").Append(FormatCount(o.Folders)).Append(" 目录 / dirs");
            // 索引没有生成时必须明说：文件与目录数只说明扫描完整，不说明索引可用
            // when the index was not generated the text has to say so: the file and folder counts only prove the scan
            // was complete, never that the index is usable
            if (o.IndexFailed)
            {
                sb.Append(" · 索引未生成 / index not generated");
            }
            // 成功完成态绝不显示 Note：调用方可能把上一次的 state.lastError 传进来，
            // 已扫完却带上「in progress (estimate)」这类旧文本会让人以为没扫完。
            // A successful run never shows the note: callers may pass a stale state.lastError, and showing
            // something like "in progress (estimate)" on a finished scan makes it look unfinished.
            if (!string.IsNullOrEmpty(o.Note) && !IsSuccess(o.State))
            {
                sb.Append(" · ").Append(o.Note);
            }
            return sb.ToString();
        }

        // 多卷合并：1 个卷给明细，多个卷合成一条汇总，避免连发气泡刷屏
        // batch: one volume keeps its detail line, several volumes collapse into one summary so the tray is not spammed
        internal static string BuildBatch(IList<ScanOutcome> list, out string title, out bool warning)
        {
            title = TitleFor("complete");
            warning = false;
            if (list == null || list.Count == 0) return string.Empty;

            int ok = 0, partial = 0, failed = 0;
            long files = 0, folders = 0, longest = 0;
            var drives = new StringBuilder();
            for (int i = 0; i < list.Count; i++)
            {
                ScanOutcome o = list[i];
                if (o == null) continue;
                if (IsSuccess(o.State)) ok++;
                else if (IsPartial(o.State)) partial++;
                else failed++;
                files += o.Files;
                folders += o.Folders;
                if (o.ElapsedMs > longest) longest = o.ElapsedMs;
                if (drives.Length > 0) drives.Append("、");
                drives.Append(o.Drive);
            }

            if (list.Count == 1)
            {
                title = TitleFor(list[0].State);
                warning = IsWarning(list[0].State);
                // 扫描完成但索引没生成：标题必须点明，否则「扫描完成」会让人以为索引已经更新
                // the scan finished but the index was not generated: the title has to say so, otherwise "Scan complete"
                // reads as if the index had been updated
                if (list[0].IndexFailed && IsSuccess(list[0].State))
                {
                    title = "扫描完成，索引未生成 / Scan complete, index not generated";
                    warning = true;
                }
                return BodyFor(list[0]);
            }

            // 多卷汇总里只要有一卷索引没生成，就按警告呈现（正文由各卷自己的行说明）
            // in the multi-volume summary a single missing index already flips the icon to a warning; the detail lines
            // of each volume carry the wording
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i] != null && list[i].IndexFailed) { warning = true; break; }
            }

            // 多个卷：按最差状态定标题，绝不把「有失败」说成「完成」
            // several volumes: the title follows the worst state, a failure is never reported as complete
            if (failed > 0)
            {
                title = "扫描失败 / Scan failed";
                warning = true;
            }
            else if (partial > 0)
            {
                title = "扫描未完成（部分）/ Scan incomplete (partial)";
                warning = true;
            }
            else
            {
                title = "扫描完成 / Scan complete";
            }

            var sb = new StringBuilder();
            sb.Append(list.Count).Append(" 个卷 / volumes: ").Append(drives.ToString());
            sb.Append(" · ");
            sb.Append(ok).Append(" 完成 / ok");
            if (partial > 0) sb.Append("，").Append(partial).Append(" 部分 / partial");
            if (failed > 0) sb.Append("，").Append(failed).Append(" 失败 / failed");
            sb.Append(" · 合计 ").Append(FormatCount(files)).Append(" 文件 / files");
            sb.Append(" / ").Append(FormatCount(folders)).Append(" 目录 / dirs");
            sb.Append(" · 最长用时 / longest ").Append(FormatDuration(longest));
            return sb.ToString();
        }

        // 回退路径：只在「进程内没有托盘、且另一个进程也没有托盘」时才临时建一个 NotifyIcon 弹泡。
        // 图标不再借 NoConfig 语义（那是「没有配置」的意思，拿来表示「索引未生成/部分完成」会误导人）：
        // 这里统一用 Idle 图标，严重程度全部由气泡自身的 ToolTipIcon.Warning/Info 表达。
        // The fallback: only used when there is no tray in this process and no tray in another process either. The icon no
        // longer borrows the NoConfig meaning, because that means "nothing configured" and using it for "index not
        // generated" or "partial" is misleading; the Idle icon is used instead and the severity is carried by the balloon's
        // own ToolTipIcon.
        private static bool ShowTemporaryIcon(string title, string text, bool warning)
        {
            Icon icon = null;
            NotifyIcon balloon = null;
            try
            {
                icon = TrayIconLogic.BuildIcon(TrayIconState.Idle, 32);
                balloon = new NotifyIcon();
                balloon.Icon = icon;
                balloon.Text = "FastDiskInfo";
                balloon.Visible = true;
                balloon.ShowBalloonTip(BalloonMs, title, text, warning ? ToolTipIcon.Warning : ToolTipIcon.Info);

                Log.Info("[notify] balloon shown (temporary icon, no tray is running): title='" + title + "' text='" + text +
                         "' ms=" + BalloonMs.ToString(CultureInfo.InvariantCulture) +
                         " warning=" + (warning ? "true" : "false"));

                // 给 Shell 一点时间投递并渲染，避免进程立刻退出把气泡一起带走
                // give the shell a moment to deliver and paint the balloon before this process exits
                DateTime until = DateTime.Now.AddMilliseconds(DeliveryWaitMs);
                while (DateTime.Now < until)
                {
                    Application.DoEvents();
                    System.Threading.Thread.Sleep(50);
                }
                return true;
            }
            catch (Exception ex)
            {
                Log.Warn("[notify] 气泡显示失败（已忽略，不影响扫描结果）/ balloon failed, ignored: " + ex.GetType().Name + ": " + ex.Message);
                return false;
            }
            finally
            {
                if (balloon != null)
                {
                    try { balloon.Visible = false; } catch { }
                    try { balloon.Dispose(); } catch { }
                }
                if (icon != null)
                {
                    try { icon.Dispose(); } catch { }
                }
            }
        }

        // 三选一的投递路径 / the three-way delivery decision
        //   ① 同进程有托盘 → 用它的 NotifyIcon（0 个新图标）
        //   ② 另一进程的托盘心跳新鲜 → 写请求文件，由托盘弹（0 个新图标）
        //   ③ 都没有 → 回退到临时图标（这是唯一允许新建 NotifyIcon 的分支）
        //   ① a tray in this process: use its NotifyIcon, no new icon at all
        //   ② a fresh heartbeat from a tray in another process: write a request file and let the tray show it, no new icon
        //   ③ neither: fall back to a temporary icon, the only branch allowed to create one
        internal static bool Show(string title, string text, bool warning)
        {
            if (string.IsNullOrEmpty(title) || string.IsNullOrEmpty(text))
            {
                Log.Warn("[notify] 空文案，跳过 / empty text, skipped");
                return false;
            }

            bool forcedDead = ForceTrayDeadForTest;

            // ① 同进程托盘：直接借它的图标 / the in-process tray: borrow its icon
            Action<string, string, bool> host = s_balloonHost;
            if (!forcedDead && host != null)
            {
                ViaTrayHostCount++;
                LastShownTitle = title;
                LastShownText = text;
                ShownCount++;
                Log.Info("[notify] via tray (in-process NotifyIcon): title='" + title + "' warning=" + (warning ? "true" : "false"));
                try
                {
                    host(title, text, warning);
                    return true;
                }
                catch (Exception ex)
                {
                    // 托盘宿主自己出错不能连累扫描：退到请求文件 / 临时图标继续把话说出去
                    // a broken host must not take the scan down: fall through to the request file or the temporary icon
                    Log.Warn("[notify] 托盘宿主弹泡失败，改走后续通道 / the tray host failed, falling back: " +
                             ex.GetType().Name + ": " + ex.Message);
                }
            }

            // ② 跨进程托盘：心跳新鲜就写请求 / a tray in another process: write a request when its heartbeat is fresh
            long ageMs = -1;
            bool trayAlive = false;
            if (!forcedDead && !string.IsNullOrEmpty(OutRoot)) trayAlive = NotifyBus.IsTrayAlive(OutRoot, out ageMs);
            if (trayAlive)
            {
                string id = NotifyBus.WriteRequest(OutRoot, title, text, warning);
                if (id != null)
                {
                    ViaTrayRequestCount++;
                    LastShownTitle = title;
                    LastShownText = text;
                    ShownCount++;
                    Log.Info("[notify] via tray (cross-process request " + id + ", heartbeat age " +
                             ageMs.ToString(CultureInfo.InvariantCulture) + " ms): title='" + title + "'");
                    return true;
                }
            }

            // ③ 没有托盘：回退到临时图标 / no tray at all: the temporary icon is the fallback
            TemporaryIconCount++;
            LastShownTitle = title;
            LastShownText = text;
            ShownCount++;
            if (TrayHealthProbeForTest != null)
            {
                // 自检：不真的碰 Shell，只记下「走了回退路径」
                // self test: never touch the shell, only record that the fallback path was taken
                Log.Info("[notify] suppressed fallback (self test): title='" + title + "'");
                return true;
            }
            return ShowTemporaryIcon(title, text, warning);
        }

        // 自检用：非 null 时不真的建 NotifyIcon（CI 上没有桌面），只让计数与日志说明路径
        // self test only: when not null no NotifyIcon is created at all (CI has no desktop); the counters and the log still
        // show which path was taken
        internal static object TrayHealthProbeForTest;

        // 投递层：自检时可以拦住，正常运行时就是走三条通道之一的 Show
        // the delivery layer: interceptable in the self test, and a real Show through one of the three channels otherwise
        internal static bool Deliver(string title, string text, bool warning)
        {
            DeliverCount++;
            LastDeliveryTitle = title;
            LastDeliveryText = text;
            LastDeliveryWarning = warning;
            if (SuppressDelivery)
            {
                // 自检的「只到投递层」模式：仍然记录路径计数，但不碰 Shell
                // the self test's "stop at delivery" mode: still record which path would run, but never touch the shell
                Log.Info("[notify] suppressed (self test): title='" + title + "' text='" + text + "'");
                return true;
            }
            return Show(title, text, warning);
        }

        // 对外入口：开关关掉时什么都不做（连 ShowBalloonTip 都不调用）
        // public entry: when the switch is off nothing happens, not even a ShowBalloonTip call
        internal static bool Notify(IList<ScanOutcome> list)
        {
            // 开关关闭优先判定：测试与脚本化使用一律靠「--no-notify 或 scanNotify=false」压掉气泡，
            // 这条必须排在最前面，否则日志会被「无实际工作」掩盖、看不出到底是哪个开关生效的
            // the switch is checked first: tests and scripted runs rely on --no-notify or scanNotify=false, and this
            // must come before the idle check so the log says which switch actually took effect
            if (!Enabled)
            {
                Log.Info("[notify] 已关闭（--no-notify 或 scanNotify=false），不显示气泡 / notification disabled by --no-notify or scanNotify=false, no balloon");
                return false;
            }

            // 本轮没有任何实际工作（全部成功且耗时不足 1 秒）就不打扰：弹「用时 0 秒」只会让人以为没扫
            // never interrupt when nothing was actually done (all complete and under a second): a "0 seconds"
            // balloon only makes people think the scan never ran
            if (list != null && list.Count > 0)
            {
                bool trivial = true;
                for (int i = 0; i < list.Count; i++)
                {
                    ScanOutcome o = list[i];
                    if (o == null) continue;
                    if (!IsSuccess(o.State) || o.ElapsedMs >= IdleThresholdMs) { trivial = false; break; }
                }
                if (trivial)
                {
                    Log.Info("[notify] 本轮无实际工作（已是最新），不弹气泡 / nothing to report, skipping the balloon");
                    return false;
                }
            }
            string title;
            bool warning;
            string body = BuildBatch(list, out title, out warning);
            if (string.IsNullOrEmpty(body)) return false;
            return Deliver(title, body, warning);
        }
    }
}
