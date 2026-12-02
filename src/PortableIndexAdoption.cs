// PortableIndexAdoption.cs - 盘内索引作为增量基线（阶段 3b-2）
// PortableIndexAdoption.cs - the on-volume index used as an incremental baseline (stage 3b-2)
// 规格来源 / spec: C:\DeepSeekHarness\qq-bridge\state\agents\fdi-portable-index-design.md
// 设计要点 / design notes:
//   1) 只有当 3a 的信任闸判定 trusted 时才采纳（PortableIndexPlan.Decide(...).UseAsBaseline）；
//      不可信一律回落全量扫描，并把原因记进日志与状态。
//      The baseline is adopted only when the stage 3a trust gate says trusted, through
//      PortableIndexPlan.Decide(...).UseAsBaseline; an untrusted index always falls back to a full scan and the reason is
//      recorded in the log and in the state.
//   2) 「跳过」必须是**真的不枚举**：采纳的目录只把盘内清单里的条目抄进本机清单，绝不调用枚举 API。
//      自检据此计数：adoptedDirs 增加时 enumeratedDirs 不得增加。
//      A skip must really mean "never enumerated": an adopted directory only copies the entries the on-volume inventory
//      already holds into the local inventory and never calls the enumeration API. The self test counts on exactly that:
//      adoptedDirs growing while enumeratedDirs does not.
//   3) 采纳是全有或全无的：只要基线覆盖整卷（盘内清单是整卷扫描的产物），就不需要再枚举任何目录。
//      目录级跳过（部分采纳）留给将来有「按目录新鲜度」证据的阶段；现在没有该证据，不做假跳过。
//      Adoption is all or nothing: when the baseline covers the whole volume (the on-volume inventory is the product of a
//      whole volume scan) no directory needs to be enumerated. Per-directory partial adoption is left for a later stage
//      that has per-directory freshness evidence; without that evidence this code will not pretend to skip.
//   4) 笔记复用：跳过目录的 .md 从盘内 notes\ 直接拷回来（按 SHA-256 比对，相同则跳过），不再重新渲染。
//      Note reuse: the .md files of skipped directories are copied back from the on-volume notes\ directory (compared by
//      SHA-256 and skipped when identical) instead of being rendered again.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace FastDiskInfo
{
    // 一次采纳所需的全部物证 / everything one adoption needs
    internal sealed class PortableBaseline
    {
        internal bool Usable;
        internal string ReasonCode = "no-index";
        internal string Detail = string.Empty;
        // 盘内索引目录的绝对路径（写回状态用）/ absolute path of the on-volume index, recorded in the state
        internal string SourceDir = string.Empty;
        internal string BuiltAt = string.Empty;
        // 已完成的目录（相对卷根，"" 表示卷根本身）/ completed directories relative to the volume root, "" being the root
        internal HashSet<string> Dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // 目录 -> 该目录下清单的原始行（按写入顺序），抄进本机清单时原样吐出
        // directory to the raw inventory lines of that directory, replayed verbatim into the local inventory
        internal Dictionary<string, List<string>> EntriesByDir =
            new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        internal long Files;
        internal long Folders;
        internal long Bytes;
        internal long Entries;
        // 盘内笔记根与卷目录名 / the on-volume notes root and the volume directory name inside it
        internal string NotesRoot = string.Empty;
        internal string NotesVolumeDir = string.Empty;
    }

    internal static class PortableIndexAdoption
    {
        // 红绿探针：短路采纳（永远全量扫描），用来证明「采纳真的在起作用」
        // red/green probe: short circuits adoption so a full scan always happens, proving that adoption really matters
        internal static bool DisableAdoptionForTest;

        // 判断是否采纳并读出基线。只读：不创建、不修改、不删除卷上的任何东西。
        // Decides whether to adopt and reads the baseline. Read-only: nothing on the volume is created, changed or deleted.
        internal static PortableBaseline TryBuild(string volumeRoot, PortableIndexExpectation expected,
            string volumeDirName, out PortableIndexPlan plan)
        {
            plan = new PortableIndexPlan();
            var baseline = new PortableBaseline();
            try
            {
                // 开关取值只影响「写不写回」，不影响「用不用基线」——这是设计文档第四节矩阵的原意
                // the switch only decides whether to write back, never whether to use the baseline; that is exactly what the
                // matrix in section four of the design document says
                PortableIndexReport detected = PortableIndex.Detect(volumeRoot, expected);
                plan = PortableIndexPlan.Decide(detected.Trusted, false);
                if (!detected.Found)
                {
                    baseline.ReasonCode = "no-index";
                    baseline.Detail = "卷上没有盘内索引 / no on-volume index";
                    return baseline;
                }
                if (!detected.Trusted)
                {
                    // 不可信一律不采纳（断言 C）：原因原样带出去 / an untrusted index is never adopted (assertion C)
                    baseline.ReasonCode = detected.ReasonCode;
                    baseline.Detail = detected.Reason;
                    return baseline;
                }
                if (DisableAdoptionForTest)
                {
                    baseline.ReasonCode = "adoption-disabled";
                    baseline.Detail = "自检把采纳短路成全量扫描 / the self test short circuited adoption into a full scan";
                    return baseline;
                }

                PortableIndexBaseline loaded = PortableIndex.LoadBaseline(volumeRoot, expected);
                if (!loaded.Usable || loaded.State == null)
                {
                    baseline.ReasonCode = loaded.ReasonCode;
                    baseline.Detail = "基线不可用 / the baseline is not usable";
                    return baseline;
                }
                // 只有「完整扫描」产出的盘内索引才能当基线：partial/interrupted 的清单必然缺条目
                // only a complete scan may serve as a baseline; a partial or interrupted inventory is missing entries by
                // definition
                if (!string.Equals(loaded.State.ScanState, "complete", StringComparison.OrdinalIgnoreCase))
                {
                    baseline.ReasonCode = "state-not-complete";
                    baseline.Detail = "盘内索引不是完整扫描 / the on-volume state is not complete: " + loaded.State.ScanState;
                    return baseline;
                }
                // 指纹必须一致：换了盘（或卷被重新格式化）就不能拿旧索引当基线
                // the fingerprints must match: a different disk, or a reformatted volume, cannot reuse the old index
                if (!loaded.SameFingerprintAs(expected))
                {
                    baseline.ReasonCode = "fingerprint";
                    baseline.Detail = "卷指纹不一致 / the volume fingerprint does not match";
                    return baseline;
                }

                baseline.SourceDir = PortableIndex.DirFor(volumeRoot);
                baseline.BuiltAt = detected.BuiltAt;
                baseline.NotesRoot = loaded.NotesDir;
                baseline.NotesVolumeDir = string.IsNullOrEmpty(volumeDirName) ? string.Empty : volumeDirName;

                long files = 0, folders = 0, bytes = 0, lines = 0, unparsed = 0;
                foreach (string line in Inventory.ReadLines(loaded.InventoryPath))
                {
                    if (string.IsNullOrEmpty(line)) continue;
                    string path;
                    bool isDir;
                    long size;
                    if (!TryParseEntry(line, out path, out isDir, out size))
                    {
                        unparsed++;
                        continue;
                    }
                    string parent = ParentOf(path);
                    List<string> bucket;
                    if (!baseline.EntriesByDir.TryGetValue(parent, out bucket))
                    {
                        bucket = new List<string>();
                        baseline.EntriesByDir[parent] = bucket;
                    }
                    bucket.Add(line);
                    baseline.Dirs.Add(parent);
                    if (isDir)
                    {
                        folders++;
                        baseline.Dirs.Add(path);
                    }
                    else
                    {
                        files++;
                        bytes += size;
                    }
                    lines++;
                }

                // 与 manifest 的条目数交叉校验：对不上说明清单被截断，宁可全量扫也不带病采纳
                // cross check against the manifest entry count: a mismatch means the inventory is truncated, and a full scan
                // is preferable to adopting a damaged baseline
                if (detected.Entries > 0 && lines != detected.Entries)
                {
                    baseline.ReasonCode = "entries-mismatch";
                    baseline.Detail = "清单条目数与 manifest 不一致 / the inventory entry count disagrees with the manifest: " +
                                      lines.ToString(CultureInfo.InvariantCulture) + " vs " +
                                      detected.Entries.ToString(CultureInfo.InvariantCulture);
                    return baseline;
                }
                if (unparsed > 0)
                {
                    baseline.ReasonCode = "unparsable";
                    baseline.Detail = "清单里有无法解析的行 / the inventory has unparsable lines: " +
                                      unparsed.ToString(CultureInfo.InvariantCulture);
                    return baseline;
                }

                baseline.Files = files;
                baseline.Folders = folders;
                baseline.Bytes = bytes;
                baseline.Entries = lines;
                baseline.Usable = true;
                baseline.ReasonCode = "trusted";
                baseline.Detail = "采纳盘内索引做基线 / the on-volume index is adopted as the baseline";
                return baseline;
            }
            catch (Exception ex)
            {
                baseline.Usable = false;
                baseline.ReasonCode = "error";
                baseline.Detail = ex.GetType().Name + ": " + ex.Message;
                Log.Warn("[portable] 读取基线失败，回落全量扫描 / cannot read the baseline, falling back to a full scan: " +
                         baseline.Detail);
                return baseline;
            }
        }

        // 把基线条目抄进本机清单：**不调用任何枚举 API**，这就是「跳过」的物理含义
        // Replays the baseline entries into the local inventory and calls no enumeration API at all, which is what "skipping"
        // physically means.
        internal static long Replay(PortableBaseline baseline, InventoryWriter inventory)
        {
            if (baseline == null || !baseline.Usable || inventory == null) return 0;
            long written = 0;
            // 按目录名排序，保证两次运行写出的清单顺序稳定（与扫描时的 DFS 顺序无关，但必须可复现）
            // directories are sorted so the replayed inventory is reproducible; the order does not have to match the DFS one
            var dirs = new List<string>(baseline.EntriesByDir.Keys);
            dirs.Sort(StringComparer.OrdinalIgnoreCase);
            foreach (string dir in dirs)
            {
                foreach (string line in baseline.EntriesByDir[dir])
                {
                    inventory.Write(line);
                    inventory.WriteLine(string.Empty);
                    written++;
                }
            }
            return written;
        }

        // 笔记复用：把盘内 notes 下**已采纳目录**的 .md 拷到本机笔记目录，相同则跳过
        // Note reuse: every .md of an adopted directory is copied from the on-volume notes into the local notes directory, and
        // identical files are skipped.
        internal static long CopyNotes(PortableBaseline baseline, string localNotesRoot, out long identical, out long failed)
        {
            identical = 0;
            failed = 0;
            if (baseline == null || !baseline.Usable) return 0;
            if (string.IsNullOrEmpty(baseline.NotesRoot) || string.IsNullOrEmpty(localNotesRoot)) return 0;
            string sourceRoot = string.IsNullOrEmpty(baseline.NotesVolumeDir)
                ? baseline.NotesRoot
                : Path.Combine(baseline.NotesRoot, baseline.NotesVolumeDir);
            if (!Directory.Exists(sourceRoot)) return 0;

            long copied = 0;
            string[] files;
            try { files = Directory.GetFiles(sourceRoot, "*.md", SearchOption.AllDirectories); }
            catch (Exception ex)
            {
                Log.Warn("[portable] 盘内笔记枚举失败 / cannot list the on-volume notes: " + ex.Message);
                failed++;
                return 0;
            }
            foreach (string file in files)
            {
                // 只带与保留清单条目对应的笔记：清单里没有的 .md 一律不带，避免把对不上的内容搬进来
                // only notes that belong to a retained inventory entry are brought over; a .md with no matching entry is
                // never copied, so unrelated files cannot sneak in
                string rel = file.Substring(sourceRoot.Length).TrimStart('\\', '/');
                string relDir = ParentOf(rel.Replace('/', '\\'));
                if (!baseline.Dirs.Contains(relDir))
                {
                    failed++;
                    continue;
                }
                string target = Path.Combine(localNotesRoot, rel);
                try
                {
                    string targetDir = Path.GetDirectoryName(target);
                    if (!string.IsNullOrEmpty(targetDir) && !Directory.Exists(targetDir)) Directory.CreateDirectory(targetDir);
                    if (File.Exists(target) && string.Equals(PortableIndex.Sha256OfFile(target),
                                                             PortableIndex.Sha256OfFile(file), StringComparison.Ordinal))
                    {
                        identical++;
                        continue;
                    }
                    File.Copy(file, target, true);
                    copied++;
                }
                catch (Exception ex)
                {
                    failed++;
                    Log.Warn("[portable] 笔记复用失败 / cannot reuse the note: " + rel + " " + ex.Message);
                }
            }
            if (copied > 0 || identical > 0)
            {
                Log.Info("[portable] 笔记复用 copied=" + copied.ToString(CultureInfo.InvariantCulture) +
                         " identical=" + identical.ToString(CultureInfo.InvariantCulture) +
                         " failed=" + failed.ToString(CultureInfo.InvariantCulture));
            }
            return copied;
        }

        // 解析一行清单条目：p = 相对路径，d = 目录标志，s = 文件大小
        // parses one inventory line: p is the relative path, d the directory flag and s the file size
        internal static bool TryParseEntry(string line, out string path, out bool isDir, out long size)
        {
            path = string.Empty;
            isDir = false;
            size = 0;
            if (string.IsNullOrEmpty(line)) return false;
            string p = Json.GetString(line, "p", string.Empty);
            if (string.IsNullOrEmpty(p)) return false;
            path = p;
            isDir = Json.GetLong(line, "d", 0) != 0;
            if (!isDir) size = Json.GetLong(line, "s", 0);
            return true;
        }

        // 条目的父目录（相对路径口径；顶层条目的父目录是 ""）
        // the parent directory of an entry in relative terms; a top level entry's parent is ""
        internal static string ParentOf(string relativePath)
        {
            if (string.IsNullOrEmpty(relativePath)) return string.Empty;
            int cut = relativePath.LastIndexOf('\\');
            return cut > 0 ? relativePath.Substring(0, cut) : string.Empty;
        }
    }
}
