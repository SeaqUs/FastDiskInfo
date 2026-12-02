using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace FastDiskInfo
{
    // 归档目录（<旧卷目录名>.stale-yyyyMMdd-HHmmss）的回收策略与执行器
    // The policy and executor that reclaim archived index directories named <oldTag>.stale-yyyyMMdd-HHmmss
    //
    // 为什么可以直接删：.stale 目录在仓库里只有一个写入点（渲染时因卷标变更，把旧卷目录整目录改名归档），
    // 而没有任何读取方（LinkCheck 枚举笔记时显式跳过 .stale-）。旧目录与新目录是同一块物理盘的前后两代，
    // 新的一代已完整落盘，旧的一代属于纯归档、没有消费者，留着只会白占空间（实测一份 C: 归档 141.51 MB）。
    // Why deleting is safe: the .stale directory has exactly one writer in the whole tree (the render renames
    // the previous volume directory when the volume was relabelled) and no reader at all (the note walker in
    // LinkCheck skips .stale- explicitly). Old and new are the two generations of one physical disk, the new
    // one is fully written, so the old one is a pure archive with no consumer that only wastes space (a C:
    // archive measured 141.51 MB).
    internal static class StaleArchive
    {
        // 归档标记：与 Render 里生成归档目录名时使用的字面量必须保持一致
        // the archive marker; it must stay identical to the literal Render uses when it builds the archive name
        internal const string Marker = ".stale-";

        // 缺省保留数与缺省最大年龄（天），与 config.json 的 index.staleKeep / index.staleMaxAgeDays 对应
        // the default retention count and maximum age in days, matching index.staleKeep / index.staleMaxAgeDays
        internal const int DefaultKeep = 1;
        internal const int DefaultMaxAgeDays = 7;

        // 负对照开关：把「同一基名下保留最新 N 个」短路成「全部保留」，用来证明保留规则真的在起作用
        // Negative control: short circuits the "keep the newest N per base name" rule into "keep everything",
        // which proves the retention rule really takes effect.
        internal static bool DisableKeepForTest;

        // 一个归档目录候选：名字、全路径、最后写入时间（UTC）与占用字节数
        // one archive candidate: its name, full path, last write time in UTC and the bytes it occupies
        internal sealed class Candidate
        {
            internal string Name = string.Empty;
            internal string FullPath = string.Empty;
            internal DateTime LastWriteUtc = DateTime.MinValue;
            internal long Bytes;
        }

        // 是不是归档目录名：名字里出现 .stale- 且标记前还有基名（".stale-x" 这种没有基名的不算）
        // whether a directory name is an archive name: it contains .stale- and has a base name before the marker
        // (a name such as ".stale-x" with an empty base name does not count)
        internal static bool IsArchiveName(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            int idx = name.IndexOf(Marker, StringComparison.OrdinalIgnoreCase);
            return idx > 0;
        }

        // 归档目录的基名（老卷目录名）：C_OS.stale-20261115-200659 -> C_OS
        // the base name of an archive (the old volume directory name)
        internal static string BaseNameOf(string name)
        {
            if (string.IsNullOrEmpty(name)) return string.Empty;
            int idx = name.IndexOf(Marker, StringComparison.OrdinalIgnoreCase);
            return idx > 0 ? name.Substring(0, idx) : string.Empty;
        }

        // 基名是否带下划线开头：_state / _logs 这类保留目录一律不碰，即使有人把它们改名成带 .stale- 的样子
        // whether the base name starts with an underscore: reserved names such as _state and _logs are never
        // touched, even if somebody renames them into something containing .stale-
        private static bool IsReservedBase(string baseName)
        {
            return !string.IsNullOrEmpty(baseName) && baseName[0] == '_';
        }

        // 纯函数：给定候选清单，算出要删除的那一批（不做任何磁盘 IO，便于自检直接驱动）
        // Pure function: given the candidates it decides which ones to delete, touching no disk so the self test
        // can drive it directly.
        // 规则 / rules:
        //   1) 同一基名下按最后写入时间倒序，排名 >= keep 的删除（keep=0 即全删）
        //      within one base name, ordered by last write time descending, everything ranked >= keep is deleted
        //      (keep = 0 deletes all of them)
        //   2) maxAgeDays > 0 时，年龄超过该天数的也删除（即使它排名靠前）
        //      when maxAgeDays > 0, anything older than that many days is deleted even if it ranks first
        internal static List<Candidate> DecideDeletions(IList<Candidate> items, int keep, int maxAgeDays, DateTime nowUtc)
        {
            var doomed = new List<Candidate>();
            if (items == null || items.Count == 0) return doomed;

            int effectiveKeep = keep < 0 ? 0 : keep;
            if (DisableKeepForTest) effectiveKeep = int.MaxValue;   // 负对照：全保留 / negative control: keep all
            int effectiveAge = maxAgeDays < 0 ? 0 : maxAgeDays;

            // 按基名分组：不同基名各自独立计数，互不影响
            // group by base name: every base name counts on its own and never affects another one
            var groups = new Dictionary<string, List<Candidate>>(StringComparer.OrdinalIgnoreCase);
            var order = new List<string>();
            foreach (Candidate c in items)
            {
                if (c == null || string.IsNullOrEmpty(c.Name)) continue;
                string baseName = BaseNameOf(c.Name);
                if (baseName.Length == 0) continue;
                if (IsReservedBase(baseName)) continue;
                List<Candidate> bucket;
                if (!groups.TryGetValue(baseName, out bucket))
                {
                    bucket = new List<Candidate>();
                    groups[baseName] = bucket;
                    order.Add(baseName);
                }
                bucket.Add(c);
            }

            foreach (string baseName in order)
            {
                List<Candidate> bucket = groups[baseName];
                // 时间倒序；时间完全相同时用名字倒序兜底（名字里带时间戳，字典序即时间序）
                // newest first; identical times fall back to the name, which embeds the timestamp so its ordinal
                // order matches chronological order
                bucket.Sort(delegate(Candidate a, Candidate b)
                {
                    int byTime = b.LastWriteUtc.CompareTo(a.LastWriteUtc);
                    if (byTime != 0) return byTime;
                    return string.Compare(b.Name, a.Name, StringComparison.OrdinalIgnoreCase);
                });

                for (int i = 0; i < bucket.Count; i++)
                {
                    Candidate c = bucket[i];
                    bool byCount = i >= effectiveKeep;
                    bool byAge = false;
                    if (effectiveAge > 0 && c.LastWriteUtc != DateTime.MinValue)
                    {
                        double days = (nowUtc - c.LastWriteUtc).TotalDays;
                        byAge = days > effectiveAge;
                    }
                    if (byCount || byAge) doomed.Add(c);
                }
            }
            return doomed;
        }

        // 递归求一个目录的占用字节数（读不到的文件按 0 计，绝不让统计把清理搞崩）
        // Sums the bytes a directory occupies; unreadable files count as zero so the statistics can never break
        // the cleanup.
        internal static long DirSize(string dir)
        {
            long total = 0;
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return 0;
            try
            {
                foreach (string f in Directory.GetFiles(dir))
                {
                    try { total += new FileInfo(f).Length; } catch { }
                }
                foreach (string d in Directory.GetDirectories(dir))
                {
                    total += DirSize(d);
                }
            }
            catch { }
            return total;
        }

        // 只枚举 <outRoot> 顶层的 *.stale-* 目录：不递归、不碰子目录里的同名目录，避免误删用户自己的东西
        // Enumerates only the top level *.stale-* directories of outRoot: it never recurses, so a same-named
        // directory deeper inside somebody else's tree can never be hit.
        internal static List<Candidate> Scan(string outRoot)
        {
            var found = new List<Candidate>();
            if (string.IsNullOrEmpty(outRoot) || !Directory.Exists(outRoot)) return found;
            string[] dirs;
            try { dirs = Directory.GetDirectories(outRoot); }
            catch (Exception ex)
            {
                Log.Warn("[stale] 无法枚举输出根 / cannot enumerate the output root: " + outRoot + " " + ex.Message);
                return found;
            }
            foreach (string full in dirs)
            {
                string name = Path.GetFileName(full);
                if (!IsArchiveName(name)) continue;                          // 非 .stale- 后缀一律不碰
                if (IsReservedBase(BaseNameOf(name))) continue;              // _state / _logs 一类保留名不碰
                var c = new Candidate();
                c.Name = name;
                c.FullPath = full;
                try { c.LastWriteUtc = Directory.GetLastWriteTimeUtc(full); }
                catch { c.LastWriteUtc = DateTime.MinValue; }
                found.Add(c);
            }
            return found;
        }

        // 删一个归档目录：先算体积再删，删前记日志，失败必须 Warn 并计数（绝不静默）
        // Deletes one archive: the size is measured first, a log line is written before the delete, and a failure
        // is always warned about and counted (never silent).
        private static bool DeleteDir(Candidate c, out long bytes, out string error)
        {
            bytes = 0;
            error = string.Empty;
            try
            {
                bytes = DirSize(c.FullPath);
                Log.Info("[stale] 删除归档目录 / deleting archived directory: " + c.FullPath +
                         "（" + bytes.ToString("N0", CultureInfo.InvariantCulture) + " B，" +
                         "最后写入 / last write " + c.LastWriteUtc.ToString("s", CultureInfo.InvariantCulture) + "）");
                Directory.Delete(c.FullPath, true);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name + ": " + ex.Message;
                return false;
            }
        }

        // 执行一轮回收：
        //   archivedThisRun —— 本轮因换卷标刚归档出来的目录（renderSucceeded 为真时直接回收，不再保留）
        //   其余 —— 按 keep / maxAgeDays 策略处理历史遗留
        // Runs one round of reclamation: archivedThisRun holds the directories this very run archived because a
        // volume was relabelled (they are reclaimed outright when the render succeeded), and everything else is
        // governed by the keep / maxAgeDays policy.
        internal static void Cleanup(string outRoot, int keep, int maxAgeDays, List<string> archivedThisRun,
            bool renderSucceeded, out int deleted, out int kept, out long bytesFreed, out int failed)
        {
            deleted = 0;
            kept = 0;
            bytesFreed = 0;
            failed = 0;
            if (string.IsNullOrEmpty(outRoot)) return;

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // 渲染失败时保留下来的本轮归档也计入「保留」，否则统计会少算一张真在盘上的目录
            // archives kept because the render failed are counted as kept, otherwise the statistics would miss a
            // directory that really is still on disk
            int keptFromThisRun = 0;

            // 一、本轮归档即刻回收：旧目录与新目录是同一块盘的前后两代，新一代已完整落盘，旧的一代没有读取方。
            // 一、reclaim what this run just archived: old and new are two generations of one disk, the new one is
            // fully written and the old one has no reader.
            if (renderSucceeded && archivedThisRun != null)
            {
                foreach (string path in archivedThisRun)
                {
                    if (string.IsNullOrEmpty(path)) continue;
                    string name = Path.GetFileName(path.TrimEnd('\\', '/'));
                    if (!IsArchiveName(name) || IsReservedBase(BaseNameOf(name))) continue;
                    if (!Directory.Exists(path)) continue;
                    var c = new Candidate();
                    c.Name = name;
                    c.FullPath = path;
                    try { c.LastWriteUtc = Directory.GetLastWriteTimeUtc(path); } catch { }
                    long bytes;
                    string error;
                    if (DeleteDir(c, out bytes, out error))
                    {
                        deleted++;
                        bytesFreed += bytes;
                        seen.Add(path);
                    }
                    else
                    {
                        failed++;
                        Log.Warn("[stale] 本轮归档目录回收失败 / cannot reclaim the directory archived by this run: " +
                                 path + " " + error);
                        seen.Add(path);   // 已失败的不再让策略重复尝试
                    }
                }
            }
            else if (archivedThisRun != null && archivedThisRun.Count > 0)
            {
                // 渲染没成功就不动本轮归档：新目录可能不完整，旧目录还是唯一可用的一代
                // a failed render leaves this run's archives alone: the new directory may be incomplete and the old
                // one is still the only usable generation
                Log.Warn("[stale] 渲染未成功，保留本轮归档目录 / render did not succeed, keeping this run's archives: " +
                         archivedThisRun.Count.ToString(CultureInfo.InvariantCulture));
                foreach (string path in archivedThisRun)
                {
                    if (string.IsNullOrEmpty(path)) continue;
                    seen.Add(path);
                    if (Directory.Exists(path)) keptFromThisRun++;
                }
            }

            // 二、历史遗留：按 keep / maxAgeDays 处理
            // 二、the historical leftovers, governed by keep / maxAgeDays
            List<Candidate> all = Scan(outRoot);
            var remaining = new List<Candidate>();
            foreach (Candidate c in all)
            {
                if (seen.Contains(c.FullPath)) continue;
                remaining.Add(c);
            }
            foreach (Candidate c in remaining) c.Bytes = 0;   // 先不量体积，只有真删才量 / measured only when deleting

            List<Candidate> doomed = DecideDeletions(remaining, keep, maxAgeDays, DateTime.UtcNow);
            var doomedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Candidate c in doomed) doomedPaths.Add(c.FullPath);

            foreach (Candidate c in doomed)
            {
                long bytes;
                string error;
                if (DeleteDir(c, out bytes, out error))
                {
                    deleted++;
                    bytesFreed += bytes;
                }
                else
                {
                    failed++;
                    Log.Warn("[stale] 归档目录删除失败 / cannot delete the archived directory: " + c.FullPath + " " + error);
                }
            }
            foreach (Candidate c in remaining)
            {
                if (!doomedPaths.Contains(c.FullPath)) kept++;
            }
            kept += keptFromThisRun;

            Log.Info("[stale] 归档目录回收完成 / archive reclamation finished: deleted=" +
                     deleted.ToString(CultureInfo.InvariantCulture) +
                     " kept=" + kept.ToString(CultureInfo.InvariantCulture) +
                     " freed=" + bytesFreed.ToString("N0", CultureInfo.InvariantCulture) + " B" +
                     " failed=" + failed.ToString(CultureInfo.InvariantCulture) +
                     "（策略 / policy keep=" + keep.ToString(CultureInfo.InvariantCulture) +
                     " maxAgeDays=" + maxAgeDays.ToString(CultureInfo.InvariantCulture) + "）");
        }
    }
}
