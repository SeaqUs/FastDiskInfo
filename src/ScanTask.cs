// ScanTask.cs - 直枚举扫描任务（遍历 + 断点续跑 + 进度 + 清单输出）
// Direct enumeration scan task (walk + resume + progress + inventory output)
// 设计要点 / design notes:
//   1) 队列日志（push/done）与状态文件以 journalBytes 对齐，续跑既不漏也不重复计数
//   2) flush 策略可调（--flush-dirs / --flush-secs），并在日志里可见
//   3) 遇重解析点（junction/symlink）不进入，只计数，避免目录环
//   1) the push/done journal and the state file are aligned by journalBytes, so a resume neither loses nor double counts
//   2) the flush policy is tunable (--flush-dirs / --flush-secs) and visible in the log
//   3) reparse points (junctions/symlinks) are never entered, only counted, so directory cycles cannot happen
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;

namespace FastDiskInfo
{
    internal sealed class ScanOptions
    {
        internal string OutRoot = @"C:\FastDiskInfo";
        internal string Drive = "E:";          // 盘符 / drive letter
        internal string Subtree = null;        // 可选：只扫某个子树（相对盘根）/ optional subtree relative to the drive root
        internal bool Resume = false;
        internal int FlushDirs = 500;
        internal int FlushSecs = 10;
        internal int ProgressSecs = 5;
        internal bool WriteInventory = true;
        internal long MaxEntries = 0;          // 0 = 不限 / unlimited
        internal int SlowMs = 0;               // 每目录延迟毫秒，仅测试用 / per-directory delay, test only
        internal string Fingerprint = null;    // 卷指纹（守护传入）/ volume fingerprint passed in by the daemon
        // ④ 并行预取的线程数：1 = 完全串行（旧行为），默认 min(4, CPU)；只并行「目录列举」，写盘顺序不变
        // ④ prefetch threads: 1 means fully serial (the old behaviour), default min(4, CPU). Only the listings run in
        // parallel; the order of everything written to disk stays the same.
        internal int ScanThreads = ScanOptions.DefaultScanThreads();

        internal static int DefaultScanThreads()
        {
            int cpu = Environment.ProcessorCount;
            return cpu < 4 ? (cpu < 1 ? 1 : cpu) : 4;
        }
    }

    internal sealed class ScanResult
    {
        internal string VolumeId = string.Empty;
        internal ScanCounters Counters = new ScanCounters();
        internal string ScanState = "failed";
        internal long ElapsedMs;
        internal long ResumedPendingDirs;
        internal long ResumedDoneDirs;
        internal long DirsScannedThisRun;
        internal string Root = string.Empty;
        internal int ExitCode;
        // ---- 阶段 3b-2：盘内索引作为增量基线的结果（采纳与否、采纳了多少、是否覆盖整卷）----
        // ---- stage 3b-2 results of using the on-volume index as an incremental baseline ----
        internal bool PortableBaselineUsed;
        internal string PortableBaselineReason = "not-tried";
        internal long PortableAdoptedDirs;
        internal long PortableAdoptedEntries;
        internal long PortableNotesCopied;
        // 覆盖整卷 = 没有任何目录需要枚举，因此也不需要重渲染
        // whole volume coverage means no directory needed enumerating and therefore no re-render is needed
        internal bool PortableAdoptedAll;
    }

    internal static class ScanTask
    {
        // 卷标识：<盘符>_<serial8>，例如 E_6E8BB28F，用于状态文件 / 清单 / 断点队列命名。
        // 只按盘符字母命名时，同一个读卡器先后插两块卡会共用一套状态，第二块盘被当成「还是同一块盘」。
        // volume id: <letter>_<serial8>, for example E_6E8BB28F, used to name the state file, inventory and journal.
        // A letter-only id made two different cards in the same reader share one state file.
        internal static string VolumeId(string drive)
        {
            if (string.IsNullOrEmpty(drive)) return "unknown";
            return VolumeIdentity.Key(drive);
        }

        internal static ScanResult Run(ScanOptions opt)
        {
            var result = new ScanResult();
            result.VolumeId = VolumeId(opt.Drive);

            // 每卷互斥：防止守护子进程与手工 --once 同时写同一套状态文件
            // per-volume mutex: prevents a daemon child and a manual --once run from writing the same state files
            string lockError;
            using (ScanLock scanLock = ScanLock.TryAcquire(opt.Drive, out lockError))
            {
                if (scanLock == null)
                {
                    Log.Error("[scan] " + opt.Drive + " " + lockError);
                    result.ScanState = "busy";
                    result.ExitCode = 15;
                    return result;
                }
                return RunCore(opt, result);
            }
        }

        private static ScanResult RunCore(ScanOptions opt, ScanResult result)
        {
            string root = ArgParser.DriveRoot(opt.Drive);
            result.Root = root;

            string scanRoot = root;
            if (!string.IsNullOrEmpty(opt.Subtree))
            {
                scanRoot = Path.Combine(root, opt.Subtree);
                if (!Directory.Exists(scanRoot))
                {
                    Log.Error("子树不存在 / subtree does not exist: " + scanRoot);
                    result.ScanState = "failed";
                    result.ExitCode = 6;
                    return result;
                }
            }

            string stateDir = Path.Combine(opt.OutRoot, "_state");
            if (!Directory.Exists(stateDir)) Directory.CreateDirectory(stateDir);
            string statePath = ScanStateFile.PathFor(stateDir, result.VolumeId);
            string journalPath = ScanStateFile.JournalPathFor(stateDir, result.VolumeId);
            string inventoryPath = Path.Combine(stateDir, result.VolumeId + ".inventory.jsonl");

            // ---- 状态与队列：新建或续跑 / state and journal: fresh or resumed ----
            ScanStateFile state;
            var stack = new List<string>();
            var doneSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            ScanJournal journal;
            long inventoryLines = 0;
            // 清单写入器：内部是 gzip，续写时先流式重写旧文件（详见 Inventory.cs）
            // the inventory writer wraps gzip and rewrites the old file on resume (see Inventory.cs)
            InventoryWriter inventory = null;
            // ① 完成态才回收队列文件；真正的删除放在 finally 里（journal 句柄关闭后文件才可删）
            // ① the queue file is reclaimed only on a completed scan; the delete itself happens in the finally block
            // because the file cannot be removed while the journal handle is still open
            bool reclaimQueue = false;

            bool resuming = false;
            if (opt.Resume)
            {
                ScanStateFile loaded = ScanStateFile.Load(statePath);
                if (loaded != null && File.Exists(journalPath))
                {
                    // R2-06：续跑必须用「状态里记录的子树」重建扫描根。守护 spawn 时不会重复传 --subtree，
                    // 若这里用本次参数重算，清单里会混进两套相对路径，渲染出 `..` 幽灵层级。
                    // R2-06: a resumed run must rebuild the scan root from the subtree recorded in the state file.
                    // The daemon does not repeat --subtree when spawning, so recomputing from this run's arguments
                    // would mix two relative-path baselines into one inventory and render phantom ".." levels.
                    string recordedSubtree = loaded.Subtree == null ? string.Empty : loaded.Subtree.Trim();
                    if (!string.IsNullOrEmpty(recordedSubtree))
                    {
                        string fromState = Path.Combine(root, recordedSubtree);
                        if (!string.Equals(Path.GetFullPath(fromState), Path.GetFullPath(scanRoot), StringComparison.OrdinalIgnoreCase))
                        {
                            Log.Error("[resume] 子树不一致：状态里是 '" + recordedSubtree + "'，本次是 '" + opt.Subtree +
                                      "'，拒绝续跑并标记为 interrupted / subtree mismatch, refusing to resume");
                            loaded.ScanState = "interrupted";
                            loaded.LastError = "resume refused: subtree mismatch between the state file and the command line";
                            try { loaded.Save(statePath); } catch { }
                            result.ScanState = "interrupted";
                            result.ExitCode = 16;
                            return result;
                        }
                    }
                    else if (!string.IsNullOrEmpty(opt.Subtree))
                    {
                        Log.Error("[resume] 状态记录的整卷扫描却给了 --subtree '" + opt.Subtree + "'，拒绝续跑 / refusing to resume");
                        loaded.ScanState = "interrupted";
                        loaded.LastError = "resume refused: subtree given for a whole-volume scan";
                        try { loaded.Save(statePath); } catch { }
                        result.ScanState = "interrupted";
                        result.ExitCode = 16;
                        return result;
                    }

                    // R2-12：续跑要接住守护传入的新指纹；换了盘则拒绝沿用旧队列
                    // R2-12: keep the fingerprint the daemon passes in; a changed volume must not reuse the old queue
                    if (!string.IsNullOrEmpty(opt.Fingerprint))
                    {
                                                // 同样走 ScanPolicy.FingerprintEqual：网盘未就绪时容量为 0 不该拒绝续跑
                        // same helper: a zero capacity while a network volume is not ready must not refuse the resume
                        if (!string.IsNullOrEmpty(loaded.Fingerprint) &&
                            !ScanPolicy.FingerprintEqual(loaded.Fingerprint, opt.Fingerprint))
                        {
                            Log.Error("[resume] 卷指纹变化（'" + loaded.Fingerprint + "' -> '" + opt.Fingerprint +
                                      "'），拒绝续跑 / volume fingerprint changed, refusing to resume");
                            loaded.ScanState = "interrupted";
                            loaded.LastError = "resume refused: volume fingerprint changed";
                            try { loaded.Save(statePath); } catch { }
                            result.ScanState = "interrupted";
                            result.ExitCode = 16;
                            return result;
                        }
                        loaded.Fingerprint = opt.Fingerprint;
                    }

                    // 跨引擎不得续跑：state 被别的引擎（Everything 分页）写过时，counters 与 queue 是两套口径，
                    // 混在一起就会出现「bytes 超过卷容量」「目录数等于旧值」这类脏结果（2026-11-28 线上事故）。
                    // A resume must never cross engines: when another engine (Everything paging) wrote the state,
                    // its counters and this queue follow different accounting, and mixing them produced the live
                    // incident of 2026-11-28 (byte count above the volume size, folder count equal to the stale one).
                    string recordedEngine = loaded.Engine == null ? string.Empty : loaded.Engine.Trim();
                    if (recordedEngine.Length > 0 && !string.Equals(recordedEngine, "direct", StringComparison.OrdinalIgnoreCase))
                    {
                        Log.Warn("[resume] 状态由其他引擎写下（engine=" + recordedEngine +
                                 "），拒绝续跑，改为全新直枚举 / state written by another engine, starting a fresh direct scan");
                        state = NewState(result.VolumeId, scanRoot, opt);
                        state.StartedAt = ScanStateFile.NowUtcIso();
                        stack.Add(scanRoot);
                        resuming = false;
                    }
                    else
                    {

                    resuming = true;
                    state = loaded;
                    if (string.IsNullOrEmpty(state.StartedAt))
                        state.StartedAt = ScanStateFile.NowUtcIso();
                    // 续跑：startedAt 保留最初那次，scanStartedAt 覆写成这一次的开始，气泡据此分开显示「续扫」与「合计」
                    // on a resume the original startedAt is kept while scanStartedAt is overwritten with this run's
                    // start, so the balloon can tell "this resume" apart from the running total
                    state.ScanStartedAt = ScanStateFile.NowUtcIso();
                    state.Engine = "direct";
                    state.ScanState = "running";

                    state.FlushDirs = opt.FlushDirs;
                    state.FlushSecs = opt.FlushSecs;

                    List<JournalRecord> records = ScanJournal.ReadCommitted(journalPath, state.JournalBytes);
                    // 回放：push 顺序保留，done 的从待处理里去掉
                    // replay: keep push order and drop finished directories from the pending list
                    foreach (JournalRecord r in records)
                    {
                        if (r.Op == "push") stack.Add(r.Dir);
                        else if (r.Op == "done") doneSet.Add(r.Dir);
                    }
                    int before = stack.Count;
                    var pending = new List<string>(stack.Count);
                    foreach (string d in stack)
                    {
                        if (!doneSet.Contains(d)) pending.Add(d);
                    }
                    stack = pending;

                    result.ResumedDoneDirs = doneSet.Count;
                    result.ResumedPendingDirs = stack.Count;
                    Log.Info(string.Format(CultureInfo.InvariantCulture,
                        "[resume] volume={0} journal_bytes={1} records={2} done_dirs={3} pushed={4} pending_dirs={5} counters(files={6} folders={7} bytes={8})",
                        result.VolumeId, state.JournalBytes, records.Count, doneSet.Count, before, stack.Count,
                        state.Counters.Files, state.Counters.Folders, state.Counters.Bytes));
                        // 清单闸门：journal 说「这些目录扫完了」，但清单可能因为在扫描途中被强杀而没落盘
                        // （gzip 文件没有 trailer、长度 0）。此时续跑会永久丢掉那部分条目，而状态仍标 complete。
                        // 只要清单读不出、或读出来 0 条而队列已有 done，就一律改为全新直枚举。
                        // Inventory gate: the journal claims directories are done, but the inventory may never have
                        // reached the disk if the process was killed mid-scan (no gzip trailer, zero length). Resuming
                        // then loses those entries for good while the state still says complete, so an unreadable or
                        // empty inventory with committed done records forces a fresh direct scan instead.
                        long existingEntries = -1;
                        try { existingEntries = Inventory.CountLines(inventoryPath); }
                        catch (Exception ex)
                        {
                            Log.Warn("[resume] 清单不可读 / the inventory cannot be read: " + ex.Message);
                        }
                        if (doneSet.Count > 0 && existingEntries <= 0)
                        {
                            Log.Warn("[resume] 清单与队列不一致（done_dirs=" + doneSet.Count +
                                     " inventory_lines=" + existingEntries +
                                     "），拒绝续跑，改为全新直枚举 / inventory and queue disagree, starting a fresh direct scan");
                            state = NewState(result.VolumeId, scanRoot, opt);
                            state.StartedAt = ScanStateFile.NowUtcIso();
                            // doneSet 也必须清空：否则根目录被当成「已完成」直接跳过，扫描 0 条
                            // doneSet must be cleared too, otherwise the root counts as finished and nothing is scanned
                            doneSet.Clear();
                            stack.Clear();
                            stack.Add(scanRoot);
                            resuming = false;
                        }

                    // FD-05：pending==0 不等于「扫完了」。必须能自证：队列确实推进过（有 done 记录）、
                    // 计数非零、且队列文件长度不小于已提交偏移；否则判为「续跑无依据」，标 interrupted 让守护重扫。
                    // FD-05: an empty pending list is not proof of completion. Require evidence: some committed
                    // done records, non-zero counters, and a journal file at least as long as the committed offset.
                    if (stack.Count == 0)
                    {
                        long journalLength = 0;
                        try { journalLength = new FileInfo(journalPath).Length; } catch { }
                        bool evidence = doneSet.Count > 0
                                        && (state.Counters.Files + state.Counters.Folders) > 0
                                        && journalLength >= state.JournalBytes
                                        && state.JournalBytes > 0;
                        if (!evidence)
                        {
                            Log.Error(string.Format(CultureInfo.InvariantCulture,
                                "[resume] 无可续跑依据（done_dirs={0} counters={1} journal_len={2} committed={3}），拒绝按成功收尾 / no resume evidence, refusing to finish as success",
                                doneSet.Count, state.Counters.Files + state.Counters.Folders, journalLength, state.JournalBytes));
                            state.ScanState = "interrupted";
                            state.LastError = "resume found no evidence of prior progress (empty pending, zero counters or truncated journal)";
                            try { state.Save(statePath); } catch { }
                            result.ScanState = "interrupted";
                            result.Counters = state.Counters;
                            result.ExitCode = 16;
                            return result;
                        }
                        // B) 完成收尾前的一致性校验：脏 counters 绝不当作最终结果
                        // B) consistency check before finishing: dirty counters are never accepted as the result
                        long volumeBytes = 0;
                        try { volumeBytes = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(scanRoot))).TotalSize; }
                        catch { volumeBytes = 0; }
                        string countersProblem = ScanPolicy.ResumeCountersProblem(
                            state.Counters.Files, state.Counters.Folders, state.Counters.Bytes, doneSet.Count, volumeBytes);
                        if (countersProblem != null)
                        {
                            Log.Error("[resume] 计数不自洽，拒绝按完成收尾 / counters are inconsistent, refusing to finish: " + countersProblem);
                            state.ScanState = "interrupted";
                            state.FinishedAt = string.Empty;
                            state.LastError = "resume counters inconsistent: " + countersProblem;
                            try { state.Save(statePath); } catch { }
                            result.ScanState = "interrupted";
                            result.Counters = state.Counters;
                            result.ExitCode = 16;
                            return result;
                        }
                        Log.Info("[resume] 无待处理目录且有完整推进证据，按完成收尾 / nothing pending and progress evidence exists, finishing");
                    }
                    }
                }
                else
                {
                    Log.Warn("[resume] 没有可续跑的状态，按新扫描开始 / no resumable state found, starting fresh");
                    state = NewState(result.VolumeId, scanRoot, opt);
                    stack.Add(scanRoot);
                }
            }
            else
            {
                state = NewState(result.VolumeId, scanRoot, opt);
                stack.Add(scanRoot);
            }

            if (!resuming)
            {
                // 新扫描：清空旧队列与清单 / fresh scan: truncate the old journal and inventory
                try
                {
                    if (File.Exists(journalPath)) File.Delete(journalPath);
                    if (File.Exists(inventoryPath)) File.Delete(inventoryPath);
                }
                catch (Exception ex)
                {
                    Log.Warn("清理旧状态失败 / cannot clear old state: " + ex.Message);
                }
                state.StartedAt = ScanStateFile.NowUtcIso();
            }

            journal = new ScanJournal(journalPath, resuming ? state.JournalBytes : 0);

            if (opt.WriteInventory)
            {
                try
                {
                    // 新建或续写都由 InventoryWriter 处理：新建写 gzip，续写先把旧文件流式重写再继续
                    // InventoryWriter handles both cases: a fresh gzip file, or a streamed rewrite before appending
                    inventory = new InventoryWriter(inventoryPath, resuming);
                }
                catch (Exception ex)
                {
                    Log.Warn("清单文件不可写，改为不落清单 / inventory not writable: " + ex.Message);
                    inventory = null;
                }
            }

            if (!resuming)
            {
                journal.Append("push", scanRoot);
            }

            // ---- 阶段 3b-2：盘内索引作为增量基线（只读采纳，绝不枚举被采纳的目录）----
            // ---- stage 3b-2: the on-volume index as an incremental baseline; adopting never enumerates those directories ----
            // 触发条件：非续跑、整卷（非子树）、要写清单。子树扫描的清单只覆盖半棵树，不能拿整卷基线去对。
            // Trigger conditions: not a resume, a whole volume rather than a subtree, and an inventory is wanted. A subtree
            // inventory covers only half the tree and must never be compared against a whole volume baseline.
            PortableBaseline baseline = null;
            if (!resuming && string.IsNullOrEmpty(opt.Subtree) && inventory != null)
            {
                try
                {
                    PortableIndexExpectation expected = PortableIndexExpectation.FromDrive(opt.Drive);
                    PortableIndexPlan plan;
                    baseline = PortableIndexAdoption.TryBuild(root, expected, VolumeIdentity.TagForOutRoot(opt.Drive, opt.OutRoot), out plan);
                    result.PortableBaselineReason = baseline.ReasonCode;
                    Log.Info("[portable] 基线判定 / baseline decision: usable=" + baseline.Usable +
                             " reason=" + baseline.ReasonCode + " plan='" + plan.Why + "' detail='" + baseline.Detail + "'");
                    if (baseline.Usable)
                    {
                        // 抄条目：**没有任何枚举调用**，这是「跳过」的物理含义
                        // replay the entries with no enumeration call whatsoever, which is what "skip" physically means
                        long replayed = PortableIndexAdoption.Replay(baseline, inventory);
                        inventoryLines += replayed;
                        // 把盘内已完成目录全部灌进 doneSet：DFS 取到它们时直接 continue，绝不 EnumerateChildren
                        // seed every completed directory into doneSet, so the DFS continues past them and never calls
                        // EnumerateChildren on them
                        foreach (string rel in baseline.Dirs)
                        {
                            string abs = string.IsNullOrEmpty(rel) ? scanRoot : Path.Combine(scanRoot, rel);
                            if (doneSet.Add(abs)) result.PortableAdoptedDirs++;
                        }
                        if (doneSet.Add(scanRoot) == false) { /* 已在集合里，根目录本来就采纳了 */ }
                        // counters 变量在下面才声明，这里直接用 state.Counters（同一个对象）
                        // the counters variable is declared further down, so state.Counters is used here directly (same object)
                        state.Counters.Files += baseline.Files;
                        state.Counters.Folders += baseline.Folders;
                        state.Counters.Bytes += baseline.Bytes;
                        result.PortableBaselineUsed = true;
                        result.PortableAdoptedEntries = replayed;
                        // 覆盖整卷：盘内清单是整卷扫描的产物，因此不需要再枚举任何目录（也就不需要重渲染）
                        // whole volume coverage: the on-volume inventory came from a whole volume scan, so no directory needs
                        // enumerating and consequently no re-render is needed
                        result.PortableAdoptedAll = true;
                        Log.Info("[portable] 采纳盘内索引做基线 / adopted the on-volume index: dirs=" +
                                 result.PortableAdoptedDirs.ToString(CultureInfo.InvariantCulture) +
                                 " entries=" + replayed.ToString(CultureInfo.InvariantCulture) +
                                 " files=" + baseline.Files.ToString(CultureInfo.InvariantCulture) +
                                 " folders=" + baseline.Folders.ToString(CultureInfo.InvariantCulture) +
                                 " builtAt='" + baseline.BuiltAt + "'");
                    }
                }
                catch (Exception ex)
                {
                    // 采纳失败绝不能让扫描失败：回落全量扫描即可 / a failed adoption must never fail the scan; full scan instead
                    baseline = null;
                    result.PortableBaselineUsed = false;
                    result.PortableBaselineReason = "error";
                    Log.Warn("[portable] 基线采纳失败，回落全量扫描 / adoption failed, falling back to a full scan: " +
                             ex.GetType().Name + ": " + ex.Message);
                }
            }

            var counters = state.Counters;
            var buffer = new List<FoundEntry>(512);
            // ④ 本层待预取的子目录（每层处理完就交给后台线程）/ ④ child directories to prefetch for this level
            var prefetchDirs = new List<string>();
            var sw = Stopwatch.StartNew();
            int dirsSinceFlush = 0;
            DateTime lastFlush = DateTime.Now;
            DateTime lastProgress = DateTime.Now;
            bool stopRequested = false;
            long entriesSeen = 0;
            long dirsDone = 0;   // 本轮已完成目录数（用于量化续跑重复量）/ directories finished this run, used to quantify resume duplication
            long duplicateDirsSkipped = 0; // 被去重跳过的重复 push 数 / duplicate pushes skipped by the dedupe guard

            ConsoleCancelEventHandler handler = delegate(object sender, ConsoleCancelEventArgs e)
            {
                e.Cancel = true;
                stopRequested = true;
                Log.Warn("[scan] 收到中断信号，收尾中 / interrupted, finishing up");
            };
            Console.CancelKeyPress += handler;

            int rootLen = scanRoot.EndsWith(@"\", StringComparison.Ordinal) ? scanRoot.Length : scanRoot.Length + 1;

            // ④ 并行目录列举：主循环仍是单线程 DFS，只是把「下一批子目录的列举」提前放到后台线程
            // ④ parallel listings: the main loop stays a single-threaded DFS; only the next batch of child listings runs
            // ahead on background threads
            ScanPrefetcher prefetch = opt.ScanThreads > 1 ? new ScanPrefetcher(opt.ScanThreads) : null;
            if (prefetch != null)
            {
                Log.Info("[scan] 并行目录枚举 threads=" + prefetch.Threads + "（写盘顺序不变 / write order unchanged）");
            }

            try
            {
                while (stack.Count > 0)
                {
                    if (stopRequested) break;

                    // 取栈顶（DFS）/ take the top of the stack (depth first)
                    string dir = stack[stack.Count - 1];
                    stack.RemoveAt(stack.Count - 1);

                    // 防御性去重：已提交完成的目录不再重复遍历（并发写盘/改名可能造成二次 push）
                    // defensive dedupe: never walk a directory that is already committed as done
                    if (doneSet.Contains(dir))
                    {
                        duplicateDirsSkipped++;
                        continue;
                    }

                    int err;
                    if (prefetch == null || !prefetch.TryTake(dir, buffer, out err))
                    {
                        DirectEnumerator.EnumerateChildren(dir, buffer, out err);
                    }
                    if (err != 0)
                    {
                        // 已知 Windows 保护目录（System Volume Information 等）在空盘上必然 E_ACCESSDENIED：
                        // 它们本来就不该被遍历，因此只记跳过、不计错误。判定只认精确目录名，
                        // 其他任何拒绝访问都仍然计入 ErrorDirs（不能让真实权限问题被「跳过」掩盖）。
                        // Known Windows protected directories always fail with E_ACCESSDENIED on an empty volume. They are
                        // not meant to be walked, so they count as skipped and never as an error. Only the exact directory
                        // names qualify; any other denial still counts towards ErrorDirs so real permission problems can
                        // never be hidden as a skip.
                        if (err == 5 && ScanPolicy.IsKnownProtectedDir(dir))
                        {
                            counters.SystemSkippedDirs++;
                            Log.Info("[scan] 已知保护目录，跳过 / known protected directory skipped: dir='" + dir +
                                     "' err=5 (拒绝访问 / access denied) 累计跳过 / skipped so far=" + counters.SystemSkippedDirs);
                        }
                        else
                        {
                            counters.ErrorDirs++;
                            if (counters.ErrorDirs <= 20 || counters.ErrorDirs % 100 == 0)
                            {
                                Log.Warn(string.Format(CultureInfo.InvariantCulture,
                                    "[scan] 目录枚举失败 dir='{0}' err={1} ({2}) 累计={3}",
                                    dir, err, DirectEnumerator.DescribeError(err), counters.ErrorDirs));
                            }
                        }
                    }

                    string relDir = dir.Length >= rootLen ? dir.Substring(rootLen) : string.Empty;

                    foreach (FoundEntry e in buffer)
                    {
                        entriesSeen++;
                        if (e.IsDir)
                        {
                            counters.Folders++;
                            if (inventory != null)
                            {
                                inventory.Write("{\"p\":");
                                inventory.Write(Json.Quote(Combine(relDir, e.Name)));
                                inventory.Write(",\"d\":1}");
                                inventory.WriteLine(string.Empty);
                                inventoryLines++;
                            }

                            // 重解析点不进 / never enter a reparse point
                            if (e.IsReparsePoint)
                            {
                                counters.JunctionDirs++;
                            }
                            else
                            {
                                string child = Path.Combine(dir, e.Name);
                                stack.Add(child);
                                journal.Append("push", child);
                                if (prefetch != null) prefetchDirs.Add(child);
                            }
                        }
                        else
                        {
                            counters.Files++;
                            counters.Bytes += e.Size;
                            if (inventory != null)
                            {
                                inventory.Write("{\"p\":");
                                inventory.Write(Json.Quote(Combine(relDir, e.Name)));
                                inventory.Write(",\"d\":0,\"s\":");
                                inventory.Write(e.Size.ToString(CultureInfo.InvariantCulture));
                                inventory.Write(",\"c\":");
                                DateTime? created = DirectEnumerator.FileTimeToLocal(e.CreationFileTime);
                                inventory.Write(Json.Quote(created.HasValue
                                    ? created.Value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                                    : string.Empty));
                                inventory.Write(",\"e\":");
                                inventory.Write(Json.Quote(GetExtension(e.Name)));
                                inventory.Write("}\n");
                                inventoryLines++;
                            }
                        }
                    }

                    journal.Append("done", dir);
                    dirsSinceFlush++;
                    result.DirsScannedThisRun++;
                    dirsDone++;

                    // ④ 把这一层要遍历的子目录交给后台预取（只影响耗时，不影响写盘顺序）。
                    // 栈是 LIFO：最后 push 的子目录最先被处理，所以逆序提交，让「下一个要扫的」最先进预取队列。
                    // ④ hand this level's child directories to the background prefetcher; only the wall clock changes.
                    // The stack is LIFO, so the last pushed child is scanned first: submit in reverse so the directory
                    // that is scanned next enters the prefetch queue first.
                    if (prefetch != null && prefetchDirs.Count > 0)
                    {
                        prefetchDirs.Reverse();
                        prefetch.Prefetch(prefetchDirs);
                        prefetchDirs.Clear();
                    }

                    // 测试专用：放慢扫描，便于在确定时机杀进程验证续跑
                    // test only: slow the walk down so a kill can be timed precisely
                    if (opt.SlowMs > 0) System.Threading.Thread.Sleep(opt.SlowMs);

                    if (opt.MaxEntries > 0 && entriesSeen >= opt.MaxEntries)
                    {
                        Log.Warn("[scan] 达到 --max-entries 上限 / reached --max-entries");
                        break;
                    }

                    // ---- flush 判定 / flush decision ----
                    double secsSinceFlush = (DateTime.Now - lastFlush).TotalSeconds;
                    if (dirsSinceFlush >= opt.FlushDirs || secsSinceFlush >= opt.FlushSecs)
                    {
                        long offset = journal.Flush();
                        state.JournalBytes = offset;
                        state.FlushCount++;
                        state.ScanState = "running";
                        // 清单不可信（重写 0 字节 / 条目骤减 / 替换失败）时绝不标 complete：
                // 那会让守护凭一个空清单永久跳过该卷（2026-11-27 线上 C: 事故）
                // an untrustworthy inventory must never be marked complete: the daemon would skip the volume forever
                // while its notes are empty (live incident, 2026-11-27)
                if (inventory != null && !inventory.Succeeded && state.ScanState == "complete")
                {
                    state.ScanState = "interrupted";
                    state.LastError = "inventory not trustworthy: " + inventory.FailureReason;
                    Log.Error("[scan] 清单不可信，拒绝标 complete / refusing to mark complete: " + inventory.FailureReason);
                }

                // 只有 complete 才写收尾时间；partial/interrupted 清空，配合 ScanStateFile.Save 的硬断言
                // only a complete scan records a finish time; partial and interrupted clear it, which pairs with the
                // hard assertion inside ScanStateFile.Save
                state.FinishedAt = state.ScanState == "complete" ? ScanStateFile.NowUtcIso() : string.Empty;
                state.Save(statePath);
                        Log.Info(string.Format(CultureInfo.InvariantCulture,
                            "[flush] dirs={0} secs={1:F1} journal_bytes={2} files={3} folders={4} errors={5}",
                            dirsSinceFlush, secsSinceFlush, offset, counters.Files, counters.Folders, counters.ErrorDirs));
                        dirsSinceFlush = 0;
                        lastFlush = DateTime.Now;
                    }

                    // ---- 进度输出 / progress output ----
                    if ((DateTime.Now - lastProgress).TotalSeconds >= opt.ProgressSecs)
                    {
                        lastProgress = DateTime.Now;
                        double rate = counters.Files + counters.Folders;
                        rate = rate / Math.Max(0.001, sw.Elapsed.TotalSeconds);
                        string current = dir.Length > 90 ? dir.Substring(0, 90) + "..." : dir;
                        Log.Progress(string.Format(CultureInfo.InvariantCulture,
                            "[scan] entries={0} files={1} folders={2} bytes={3} errors={4} junctions={5} dirs_done={6} pending={7} elapsed={8:F1}s rate={9:F0}/s current='{10}'",
                            counters.Files + counters.Folders, counters.Files, counters.Folders, counters.Bytes,
                            counters.ErrorDirs, counters.JunctionDirs, dirsDone, stack.Count, sw.Elapsed.TotalSeconds, rate, current));
                    }
                }

                sw.Stop();

                // 收尾：提交剩余队列、写终态 / finalize: commit the remaining journal and write the final state
                long finalOffset = journal.Flush();
                state.JournalBytes = finalOffset;

                // FD-12：卷根/子树根在扫描途中消失（拔盘、网盘断线）时不能按 complete 收尾，
                // 否则守护此后永久跳过该卷，索引只到断线那一刻却装作完整。
                // FD-12: if the scan root vanished mid-scan (unplugged drive, dropped network share) never finish as
                // complete, otherwise the daemon would skip the volume forever and the index would silently be partial.
                bool rootGone = !Directory.Exists(scanRoot);
                if (rootGone)
                {
                    counters.ErrorDirs++;
                    Log.Error("[scan] 扫描根已不存在，判定为中断 / scan root no longer exists, marking interrupted: " + scanRoot);
                    state.LastError = "scan root disappeared during the scan (unplugged or dropped): " + scanRoot;
                }

                state.ScanState = (stopRequested || stack.Count > 0 || rootGone) ? "partial" : "complete";
                if (rootGone) state.ScanState = "interrupted";

                // R2-13：0 条目或错误率过高都不能算完成，否则守护永久跳过该卷（读卡器无介质、网盘半断线都是这种形态）
                // R2-13: an empty result or a high error rate must never count as complete, otherwise the daemon would skip
                // the volume forever (an empty card reader or a half-dropped network share look exactly like this)
                long totalEntries = counters.Files + counters.Folders;
                if (totalEntries == 0 && !rootGone)
                {
                    state.ScanState = "partial";
                    state.LastError = "scan produced 0 entries (volume empty, unreadable or not ready)";
                    Log.Error("[scan] 扫描到 0 个条目，判为 partial 而不是 complete / zero entries, marking partial instead of complete");
                }
                // 错误率规则带最小样本门：空盘只有 2 个目录，样本不足时比例没有意义（详见 ScanPolicy）
                // the error-rate rule needs a minimum sample: an empty volume has two directories and the ratio is noise
                if (ScanPolicy.IsErrorRateTooHigh((int)counters.ErrorDirs, (int)dirsDone))
                {
                    state.ScanState = "interrupted";
                    state.LastError = "too many enumeration errors: " + counters.ErrorDirs + " of " + dirsDone + " directories failed";
                    Log.Error("[scan] 枚举错误过多（" + counters.ErrorDirs + "/" + dirsDone + "），判为 interrupted / too many errors, marking interrupted");
                }
                // 只有 complete 才写收尾时间；partial/interrupted 清空，配合 ScanStateFile.Save 的硬断言
                // only a complete scan records a finish time; partial and interrupted clear it, which pairs with the
                // hard assertion inside ScanStateFile.Save
                state.FinishedAt = state.ScanState == "complete" ? ScanStateFile.NowUtcIso() : string.Empty;
                // 完成时清空 lastError：它是上一轮留下的旧文本，留着会被通知层当成「未扫完」的原因显示
                // clear lastError on completion: it is stale text from an earlier round and the notifier would show it
                if (state.ScanState == "complete") state.LastError = string.Empty;
                // 盘内索引（阶段 3a 读侧）：只检测并记录，不参与本轮的任何一个决策。
                // 放在最终 Save 之前，这样报告与扫描结果落进同一次写盘，不会多出一次额外写入。
                // The portable index (stage 3a, read side): detected and recorded only, it takes part in none of this run's
                // decisions. It happens before the final Save so the report lands in the same write as the scan result,
                // which avoids an extra state write.
                AttachPortableIndexReport(state, opt);
                // 采纳标记写进状态：usedAsBaseline / 来源路径 / 盘内 builtAt（3b-2 要求的三个字段）
                // the adoption flags go into the state: usedAsBaseline, the source path and the on-volume build time,
                // exactly the three fields stage 3b-2 asks for
                if (state.PortableIndex != null)
                {
                    state.PortableIndex.UsedAsBaseline = result.PortableBaselineUsed;
                    if (result.PortableBaselineUsed && baseline != null)
                    {
                        state.PortableIndex.BaselineSource = baseline.SourceDir;
                        state.PortableIndex.BaselineBuiltAt = baseline.BuiltAt;
                        state.PortableIndex.BaselineDirs = result.PortableAdoptedDirs;
                        state.PortableIndex.BaselineEntries = result.PortableAdoptedEntries;
                    }
                    state.PortableIndex.BaselineReason = result.PortableBaselineReason;
                }
                state.Save(statePath);

                // 笔记复用：被采纳（= 不再重渲染）的目录，其 .md 直接从盘内拷贝落地
                // note reuse: the .md files of adopted (that is, never re-rendered) directories are copied straight from the
                // on-volume index
                if (result.PortableBaselineUsed && baseline != null && opt.WriteInventory)
                {
                    try
                    {
                        string localNotes = Path.Combine(opt.OutRoot, VolumeIdentity.TagForOutRoot(opt.Drive, opt.OutRoot));
                        long identical, failed;
                        long copied = PortableIndexAdoption.CopyNotes(baseline, localNotes, out identical, out failed);
                        result.PortableNotesCopied = copied;
                        Log.Info("[portable] 笔记复用 / notes reused: copied=" + copied.ToString(CultureInfo.InvariantCulture) +
                                 " identical=" + identical.ToString(CultureInfo.InvariantCulture) +
                                 " skipped=" + failed.ToString(CultureInfo.InvariantCulture));
                    }
                    catch (Exception ex)
                    {
                        Log.Warn("[portable] 笔记复用异常（已忽略）/ note reuse failed and was ignored: " +
                                 ex.GetType().Name + ": " + ex.Message);
                    }
                }

                // ① 完成且无未决目录 = 队列已无续跑价值，回收它（本机 C 盘实测遗留 102.5 MB）。
                // partial / interrupted 一律保留：那是 --resume 的唯一依据，删了就等于丢掉断点。
                // ① complete with no pending directories means the journal has no resume value any more (the author's C:
                // drive carried a 102.5 MB leftover). partial and interrupted always keep it, because it is the only
                // input --resume has: dropping it would throw the breakpoint away.
                reclaimQueue = state.ScanState == "complete" && stack.Count == 0;

                result.Counters = counters;
                result.ScanState = state.ScanState;
                result.ElapsedMs = sw.ElapsedMilliseconds;
                result.ExitCode = state.ScanState == "complete" ? 0 : 1;

                Log.Info(string.Format(CultureInfo.InvariantCulture,
                    "[scan] 结束 state={0} files={1} folders={2} bytes={3} errors={4} junctions={5} pending={6} elapsed={7:F1}s inventory_lines={8} dirs_done={9} dup_skipped={10}",
                    state.ScanState, counters.Files, counters.Folders, counters.Bytes, counters.ErrorDirs,
                    counters.JunctionDirs, stack.Count, sw.Elapsed.TotalSeconds, inventoryLines, dirsDone, duplicateDirsSkipped));
            }
            catch (Exception ex)
            {
                sw.Stop();
                result.ScanState = "interrupted";
                result.ElapsedMs = sw.ElapsedMilliseconds;
                result.ExitCode = 7;
                result.Counters = counters;
                try
                {
                    state.LastError = ex.GetType().Name + ": " + ex.Message;
                    state.ScanState = "interrupted";
                    // 只有 complete 才写收尾时间；partial/interrupted 清空，配合 ScanStateFile.Save 的硬断言
                // only a complete scan records a finish time; partial and interrupted clear it, which pairs with the
                // hard assertion inside ScanStateFile.Save
                state.FinishedAt = state.ScanState == "complete" ? ScanStateFile.NowUtcIso() : string.Empty;
                state.Save(statePath);
                }
                catch
                {
                    // 连状态都写不了就只能记日志 / if even the state cannot be written, fall back to the log
                }
                Log.Error("[scan] 异常终止 / aborted: " + ex.GetType().Name + ": " + ex.Message);
                // 不向上抛：已经落盘的部分才算真结果，抛出去会让整轮白跑
                // do not rethrow: the part already persisted is the real result, rethrowing would waste the whole run
                return result;
            }
            finally
            {
                Console.CancelKeyPress -= handler;
                journal.Dispose();

                // ④ 预取线程收尾并记录命中率（命中率过低说明磁盘已饱和，再加线程没有意义）
                // ④ shut the prefetcher down and log its hit rate: a low rate means the disk is already saturated
                if (prefetch != null)
                {
                    Log.Info(string.Format(CultureInfo.InvariantCulture,
                        "[scan] 并行枚举收尾 threads={0} hits={1} misses={2}",
                        prefetch.Threads, prefetch.Hits, prefetch.Misses));
                    prefetch.Dispose();
                    prefetch = null;
                }

                // ① 队列回收：只删 queue 文件，绝不动 state.json；失败只告警，不影响扫描结果与退出码
                // ① reclaim the queue: only the queue file is removed, never state.json. A failure only warns and never
                // touches the scan result or the exit code.
                if (reclaimQueue)
                {
                    try
                    {
                        if (File.Exists(journalPath))
                        {
                            long reclaimed = new FileInfo(journalPath).Length;
                            File.Delete(journalPath);
                            Log.Info("[scan] 队列已回收 / queue reclaimed: bytes=" + reclaimed + " path=" + journalPath);
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Warn("[scan] 队列文件回收失败（不影响本次结果）/ failed to reclaim the queue file: " + ex.Message);
                    }
                }

                if (inventory != null)
                {
                    try { inventory.Flush(); inventory.Dispose(); } catch { }
                }
            }

            return result;
        }

        // 检测卷根上的盘内索引并把结果挂到状态上（只读，绝不写盘内索引）
        // probes the on-volume index at the volume root and attaches the result to the state (read only, it never writes
        // the on-volume index)
        // 任何异常都只记日志：检测失败绝不能影响这一轮扫描的成败与退出码
        // any failure is logged only: a failed probe must never change the outcome or the exit code of the scan
        private static void AttachPortableIndexReport(ScanStateFile state, ScanOptions opt)
        {
            if (state == null || opt == null) return;
            try
            {
                string root = ArgParser.DriveRoot(VolumeIdentity.Letter(opt.Drive) + ":");
                PortableIndexExpectation expected = PortableIndexExpectation.FromDrive(opt.Drive);
                state.PortableIndex = PortableIndex.Detect(root, expected);
                Log.Info("[portable] " + state.PortableIndex.DescribeOneLine());
            }
            catch (Exception ex)
            {
                Log.Warn("[portable] 盘内索引检测失败，已忽略 / the on-volume index probe failed and was ignored: " +
                         ex.GetType().Name + ": " + ex.Message);
            }
        }

        private static ScanStateFile NewState(string volumeId, string scanRoot, ScanOptions opt)        {
            var s = new ScanStateFile();
            s.VolumeId = volumeId;
            s.Root = scanRoot;
            s.Engine = "direct";
            s.Subtree = opt.Subtree ?? string.Empty;
            s.ScanState = "running";
            // 全新扫描：本次开始时刻与「这一卷最初开始」同一时刻，两者相等即表示没有续跑
            // a fresh scan: this run started now, and the volume started now as well, so the two timestamps are equal,
            // which is exactly how "not a resume" is detected downstream
            string startedNow = ScanStateFile.NowUtcIso();
            s.StartedAt = startedNow;
            s.ScanStartedAt = startedNow;
            s.Counters.Reset();
            s.JournalBytes = 0;
            s.FlushDirs = opt.FlushDirs;
            s.FlushSecs = opt.FlushSecs;
            s.FlushCount = 0;
            s.Fingerprint = opt.Fingerprint ?? string.Empty;
            return s;
        }

        private static string Combine(string relDir, string name)
        {
            if (string.IsNullOrEmpty(relDir)) return name;
            return relDir + @"\" + name;
        }

        private static string GetExtension(string name)
        {
            int dot = name.LastIndexOf('.');
            if (dot <= 0 || dot == name.Length - 1) return string.Empty;
            return name.Substring(dot + 1).ToLowerInvariant();
        }
    }
}
