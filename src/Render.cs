// Render.cs - Markdown 渲染（五层笔记 + Obsidian 双链 + 三态规则）
// Markdown rendering (five-level notes + Obsidian wiki links + three-state rules)
// 布局 / layout:
//   <out>\<盘符_卷标>\<盘标识>_index.md         每盘总索引 / per-volume master index
//   <out>\<盘符_卷标>\L<n>_<slug>.md            第 n 层目录笔记 / level n directory note
//   第 6 层及更深的目录与文件，全部写进第 5 层那篇笔记的「深层」段落
//   directories and files at level 6 and deeper are all rendered inside the level 5 note
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace FastDiskInfo
{
    // 文件节点 / a file node
    internal sealed class FileNode
    {
        internal string Name = string.Empty;
        internal long Size;
        internal DateTime? Created;
        internal string Ext = string.Empty;
    }

    // 目录节点 / a directory node
    internal sealed class DirNode
    {
        internal string Name = string.Empty;
        internal string FullPath = string.Empty;
        internal string RelPath = string.Empty;
        internal int Depth;
        internal DirNode Parent;
        internal readonly List<DirNode> Dirs = new List<DirNode>();
        internal readonly List<FileNode> Files = new List<FileNode>();

        internal long AggFiles;
        internal long AggDirs;
        internal long AggBytes;

        internal string NoteName;             // null 表示没有独立笔记 / null means no own note
        internal RenderMode Mode = RenderMode.Full;
        internal string RuleText = string.Empty;
    }

    internal sealed class RenderStats
    {
        internal int NotesWritten;
        internal int LinksWritten;
        internal int DegradedDirs;
        internal int SkippedDirs;
        internal int DuplicateNoteNames;     // FD-02：出现重名即为失败 / any duplicate note name means failure
        internal int NoteNameCollisions;     // 命名时发生过撞名（已去重）的次数 / how many names needed deduplication
        internal int StaleNotesRemoved;      // 清理掉的上一轮遗留笔记数 / notes deleted because a previous run left them
        internal int GlobalIndexVolumes;     // 全局索引里汇总到的卷数 / how many volumes the global index lists
        internal bool PostCheckFailed;       // 收尾自检失败（磁盘笔记数与统计不符）/ final self check failed
        internal int PlannedNotes;           // 本轮计划写出的笔记数 / how many notes this run plans to write
        internal long InventoryLines;        // 清单有效行数 / number of valid inventory lines
        internal bool Refused;               // R2-01：因清单不可信而拒绝渲染 / refused to render because the inventory is untrusted
        internal string RefuseReason = string.Empty;
        internal int BackupMoved;            // R2-01：移入回收站的旧笔记数 / old notes moved into the trash folder
        internal int StaleVolumeDirs;        // R2-03：因换卷标而归档的旧卷目录数 / old volume directories archived after a relabel
        // 归档目录回收（2026-12-02）：删除数、保留数、释放字节数、删除失败数
        // archive reclamation (2026-12-02): deleted count, kept count, bytes freed and failed deletions
        internal int StaleDeleted;
        internal int StaleKept;
        internal long StaleBytesFreed;
        internal int StaleDeleteFailed;
        // 本轮因换卷标刚归档出来的目录全路径（渲染成功后立即回收，不再保留）
        // the full paths this run just archived because a volume was relabelled; they are reclaimed right after a
        // successful render instead of being kept
        internal List<string> ArchivedStaleThisRun = new List<string>();
        internal string VolumeDir = string.Empty;
        internal string IndexPath = string.Empty;
        // 清单缺失标记：拿不到清单时不能静默产出空索引 / set when the inventory is missing so we never emit an empty index silently
        internal bool InventoryMissing;
    }

    internal static class Renderer
    {
        // R2-01：只有显式 --force-render 才允许「清单不可信也渲染」/ only an explicit --force-render may bypass the guard
        private static bool s_forceRender;
        internal static void SetForceRender(bool value) { s_forceRender = value; }

        // 渲染结论 -> 退出码：拒绝 17、重名/自检失败 10、否则 0 / render verdict to exit code
        internal static int VerdictExitCode(RenderStats stats)
        {
            if (stats == null) return 10;
            if (stats.Refused) return 17;
            if (stats.DuplicateNoteNames > 0 || stats.PostCheckFailed) return 10;
            return 0;
        }
        // 统计树里会成篇的节点数 / count the nodes that will get their own note
        private static int CountPlannedNotes(DirNode node)
        {
            int count = node.NoteName != null ? 1 : 0;
            foreach (DirNode child in node.Dirs) count += CountPlannedNotes(child);
            return count;
        }
        // 笔记层数（折叠方案 A）：真实深度 1..s_maxNoteDepth 的目录才有独立笔记；默认 5
        // 层数可由三处决定，优先级：--depth 显式给出 > config.json 的 indexDepth > 内置默认 5
        // the note depth (folding plan A): only directories at a real depth of 1..s_maxNoteDepth get their own note.
        // Three places decide it, in this priority: an explicit --depth, then indexDepth from config.json, then the
        // built-in default of five.
        private static int s_maxNoteDepth = ConfigStore.DefaultIndexDepth;

        // 用户是否在命令行显式给了 --depth：显式降层数时允许笔记数减少（③）
        // whether --depth was given explicitly: an explicit lower depth is allowed to write fewer notes (③)
        private static bool s_depthExplicit;

        internal static void SetDepthExplicit(bool explicitDepth)
        {
            s_depthExplicit = explicitDepth;
        }

        // 归档目录（.stale-*）回收策略：保留数与最大年龄，由 config.json 的 index 节点决定
        // The archive (.stale-*) reclamation policy: the keep count and the maximum age, taken from the index node of
        // config.json.
        private static int s_staleKeep = ConfigStore.DefaultStaleKeep;
        private static int s_staleMaxAgeDays = ConfigStore.DefaultStaleMaxAgeDays;

        internal static void SetStalePolicy(int keep, int maxAgeDays)
        {
            // 负数一律按 0 处理：0 个保留 = 全删、0 天 = 不按年龄删，语义明确且不会误伤
            // negatives become zero: a keep count of zero deletes everything and an age of zero disables the age rule,
            // both with clear semantics and no collateral damage
            s_staleKeep = keep < 0 ? 0 : keep;
            s_staleMaxAgeDays = maxAgeDays < 0 ? 0 : maxAgeDays;
            Log.Info("[render] 归档目录回收策略 / archive reclamation policy: staleKeep=" +
                     s_staleKeep.ToString(CultureInfo.InvariantCulture) +
                     " staleMaxAgeDays=" + s_staleMaxAgeDays.ToString(CultureInfo.InvariantCulture));
        }

        internal static int CurrentStaleKeep() { return s_staleKeep; }
        internal static int CurrentStaleMaxAgeDays() { return s_staleMaxAgeDays; }

        // 设置层数（越界一律夹到 1..5，保证任何调用路径都拿不到非法值）
        // set the depth; anything out of range is clamped into 1..5 so no call path can install an illegal value
        internal static void SetMaxNoteDepth(int depth)
        {
            s_maxNoteDepth = ConfigStore.ClampIndexDepth(depth);
        }

        // 当前生效的层数（自检与日志用）/ the depth currently in effect, used by the self test and the logs
        internal static int CurrentMaxNoteDepth()
        {
            return s_maxNoteDepth;
        }

        // 卷目录名与盘标识 / volume directory name and volume tag
        // 命名方案 A：<盘符>_<清洗后卷标或文件系统>_<serial8>，例如 F_exFAT_6E8BB28F。
        // 序列号保证同一个读卡器上的两块卡不再同名（只按盘符加卷标会让第二块盘覆盖第一块）。
        // Naming plan A: <letter>_<sanitized label or filesystem>_<serial8>. The serial number keeps two cards used in
        // the same reader apart; letter plus label alone made the second card overwrite the first one.
        internal static string VolumeTag(string drive, out string volumeDirName)
        {
            string tag = VolumeIdentity.Tag(drive);
            volumeDirName = tag;
            return tag;
        }

        // 文件名清洗：Obsidian 不允许 [ ] # | ^ : * ? " < > \ / / sanitize for Obsidian file names
        internal static string Sanitize(string raw, int maxLen)
        {
            if (string.IsNullOrEmpty(raw)) return "_";
            var sb = new StringBuilder(raw.Length);
            foreach (char c in raw)
            {
                switch (c)
                {
                    case '[': case ']': case '#': case '|': case '^': case ':':
                    case '*': case '?': case '"': case '<': case '>': case '\\': case '/':
                        sb.Append('_');
                        break;
                    default:
                        if (char.IsControl(c)) sb.Append('_');
                        else sb.Append(c);
                        break;
                }
            }
            string s = sb.ToString();
            // 折叠连续下划线 / collapse runs of underscores
            while (s.Contains("__")) s = s.Replace("__", "_");
            s = s.Trim('_', ' ', '.');
            if (s.Length == 0) s = "_";
            if (s.Length > maxLen) s = s.Substring(0, maxLen).TrimEnd('_', ' ', '.');
            if (s.Length == 0) s = "_";
            return s;
        }

        // 稳定哈希（FNV-1a 32 位）用于同名笔记去重 / stable FNV-1a hash used to dedupe note names
        internal static string ShortHash(string text)
        {
            uint hash = 2166136261u;
            foreach (char c in text)
            {
                hash ^= (byte)(c & 0xFF);
                hash *= 16777619u;
                hash ^= (byte)((c >> 8) & 0xFF);
                hash *= 16777619u;
            }
            return hash.ToString("x8").Substring(0, 4);
        }

        // ---- 清单读取 -> 目录树 / inventory to directory tree ----
        // 清单读取 -> 目录树。entryCount 输出本次实际读到的有效条目数（版本头行与空行不算），
        // 让调用方不必再为了拿行数而把整个清单重读一遍。
        // inventory to directory tree. entryCount returns how many real entries were read (the version header and empty
        // lines do not count), so the caller never has to re-read the whole inventory just to learn the line count.
        internal static DirNode BuildTree(string inventoryPath, string volumeRoot, out long entryCount)
        {
            entryCount = 0;
            var root = new DirNode();
            root.Name = volumeRoot;
            root.FullPath = volumeRoot;
            root.RelPath = string.Empty;
            root.Depth = 0;

            if (!File.Exists(inventoryPath)) return root;

            using (var reader = Inventory.OpenReader(inventoryPath))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    if (line.Length == 0) continue;
                    string rel = Json.GetString(line, "p", string.Empty);
                    if (rel.Length == 0) continue;
                    entryCount++;
                    bool isDir = Json.GetLong(line, "d", 0) == 1L;
                    string[] parts = rel.Split('\\');

                    if (isDir)
                    {
                        DirNode cur = root;
                        var acc = new StringBuilder();
                        foreach (string part in parts)
                        {
                            if (acc.Length > 0) acc.Append('\\');
                            acc.Append(part);
                            DirNode child = null;
                            foreach (DirNode d in cur.Dirs)
                            {
                                if (string.Equals(d.Name, part, StringComparison.OrdinalIgnoreCase)) { child = d; break; }
                            }
                            if (child == null)
                            {
                                child = new DirNode();
                                child.Name = part;
                                child.RelPath = acc.ToString();
                                child.FullPath = Combine(volumeRoot, child.RelPath);
                                child.Depth = cur.Depth + 1;
                                child.Parent = cur;
                                cur.Dirs.Add(child);
                            }
                            cur = child;
                        }
                    }
                    else
                    {
                        if (parts.Length == 0) continue;
                        DirNode parent = root;
                        var acc = new StringBuilder();
                        for (int i = 0; i < parts.Length - 1; i++)
                        {
                            if (acc.Length > 0) acc.Append('\\');
                            acc.Append(parts[i]);
                            DirNode child = null;
                            foreach (DirNode d in parent.Dirs)
                            {
                                if (string.Equals(d.Name, parts[i], StringComparison.OrdinalIgnoreCase)) { child = d; break; }
                            }
                            if (child == null)
                            {
                                child = new DirNode();
                                child.Name = parts[i];
                                child.RelPath = acc.ToString();
                                child.FullPath = Combine(volumeRoot, child.RelPath);
                                child.Depth = parent.Depth + 1;
                                child.Parent = parent;
                                parent.Dirs.Add(child);
                            }
                            parent = child;
                        }

                        var f = new FileNode();
                        f.Name = parts[parts.Length - 1];
                        f.Size = Json.GetLong(line, "s", 0);
                        f.Ext = Json.GetString(line, "e", string.Empty);
                        string c = Json.GetString(line, "c", string.Empty);
                        DateTime parsed;
                        if (c.Length > 0 && DateTime.TryParse(c, CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed)) f.Created = parsed;
                        parent.Files.Add(f);
                    }
                }
            }

            return root;
        }

        private static string Combine(string root, string rel)
        {
            if (string.IsNullOrEmpty(rel)) return root;
            if (root.EndsWith(@"\", StringComparison.Ordinal)) return root + rel;
            return root + @"\" + rel;
        }

        // ---- 规则判定 + 聚合 / rule evaluation and aggregation ----
        internal static void ApplyRulesAndAggregate(DirNode node, RuleSet rules, RenderMode inherited, RenderStats stats, List<string> degradationLog)
        {
            // FD-07：每个节点先按自己的最具体规则判定，只有没命中任何规则时才继承祖先的模式。
            // 之前的写法是「祖先一降级就短路」，导致 C:\Windows\WinSxS -> skip 这类嵌套 except 永远拿不到。
            // FD-07: resolve the node's own (most specific) rule first and only inherit when nothing matched.
            // The old code short-circuited as soon as an ancestor degraded, so nested except rules never applied.
            RuleSet.Decision d = rules.Evaluate(node.FullPath, node.Name);
            bool matched = d != null && d.RuleText != null && d.RuleText.Length > 0;
            RenderMode mode = matched ? d.Mode : inherited;
            node.Mode = mode;
            node.RuleText = matched ? d.RuleText : string.Empty;

            if (matched && mode != RenderMode.Full && node.Depth >= 1)
            {
                stats.DegradedDirs++;
                if (mode == RenderMode.Skip) stats.SkippedDirs++;
                if (degradationLog != null && degradationLog.Count < 500)
                {
                    degradationLog.Add(string.Format(CultureInfo.InvariantCulture,
                        "[rules] {0} {1} (rule: {2})", RuleSet.ModeName(mode), node.FullPath, d.RuleText));
                }
            }

            long files = node.Files.Count;
            long bytes = 0;
            foreach (FileNode f in node.Files) bytes += f.Size;
            long dirs = 0;

            foreach (DirNode child in node.Dirs)
            {
                ApplyRulesAndAggregate(child, rules, mode, stats, degradationLog);
                files += child.AggFiles;
                dirs += child.AggDirs + 1;
                bytes += child.AggBytes;
            }

            node.AggFiles = files;
            node.AggDirs = dirs;
            node.AggBytes = bytes;
        }

        // ---- 笔记命名 / note naming ----
        // FD-02：4 位哈希只有 16 bit，同层同名目录一多就会撞名并互相覆盖 → 这里循环到「确定性唯一」
        // FD-02: a 4-hex hash is only 16 bits, so many same-named siblings can collide and overwrite each other;
        //        loop until the name is deterministically unique
        internal static void AssignNoteNames(DirNode node, string volumeTag, HashSet<string> used, int[] collisions)
        {
            // 折叠方案 A：只有 FULL 且真实深度 1..s_maxNoteDepth 的目录才有独立笔记；
            // SUMMARY / SKIP 目录不单独成篇，内容收进最近的非折叠祖先笔记。
            // folding plan A: only FULL nodes with a real depth of 1..s_maxNoteDepth get their own note;
            // SUMMARY / SKIP directories never get one, their content belongs to the nearest non-folded ancestor.
            bool needsNote = node.Depth >= 1 && node.Depth <= s_maxNoteDepth && node.Mode == RenderMode.Full;
            if (needsNote)
            {
                if (node.NoteName == null)
                {
                    // 命名方案 2：卷前缀 + 层级前缀 + 清洗名，跨卷唯一（obsidian 里 [[卷前缀_L1_x]] 唯一可解析）
                    // naming plan 2: volume prefix + level prefix + sanitized name, unique across volumes
                    string baseName = volumeTag + "_L" + node.Depth.ToString(CultureInfo.InvariantCulture) +
                                      "_" + Sanitize(node.Name, 40);
                    string candidate = baseName;
                    if (used.Contains(candidate))
                    {
                        if (collisions != null) collisions[0]++;
                        string hashed = baseName + "_" + ShortHash(node.FullPath);
                        candidate = hashed;
                        int bump = 2;
                        // 冲突就加序号，绝不覆盖 / bump a counter on collision, never overwrite
                        while (used.Contains(candidate))
                        {
                            if (collisions != null) collisions[1]++;
                            candidate = hashed + "_" + bump.ToString(CultureInfo.InvariantCulture);
                            bump++;
                        }
                    }
                    used.Add(candidate);
                    node.NoteName = candidate;
                }
            }
            else
            {
                node.NoteName = null;
            }
            foreach (DirNode child in node.Dirs) AssignNoteNames(child, volumeTag, used, collisions);
        }

        // 最近的非折叠祖先笔记（找不到就落到总索引）/ nearest ancestor note, falling back to the master index
        internal static string ParentNoteOf(DirNode node, string volumeTag)
        {
            DirNode cur = node.Parent;
            while (cur != null)
            {
                if (cur.NoteName != null) return cur.NoteName;
                cur = cur.Parent;
            }
            return volumeTag + "_index";
        }

        // 相对某个祖先的路径（用于深层段落标题）/ path relative to an ancestor, used by the folded section headings
        private static string RelativeTo(DirNode ancestor, DirNode node)
        {
            string root = ancestor.FullPath;
            if (!root.EndsWith(@"\", StringComparison.Ordinal)) root += @"\";
            if (node.FullPath.Length <= root.Length) return node.Name;
            return node.FullPath.Substring(root.Length);
        }

        // 收集所有「没有独立笔记」的子孙（遇到有笔记的就停，归那篇笔记管）
        // collect every descendant that has no note of its own; stop at nodes that do, they own their subtree
        private static void CollectFolded(DirNode owner, List<DirNode> sink)
        {
            foreach (DirNode child in owner.Dirs)
            {
                if (child.NoteName != null) continue;
                sink.Add(child);
                CollectFolded(child, sink);
            }
        }

        // 该折叠节点下、拥有独立笔记的「挂靠子笔记」（其父没有笔记，因此需要在这里给出链接）
        // notes that hang below a folded node; their parent has no note, so the link has to live here
        private static void AppendHangingNotes(StringBuilder sb, DirNode folded, List<string> links, HashSet<string> emitted)
        {
            // 折叠目录下可能有多层：中间层若也被折叠，就把更深处成篇的笔记一并列出，保证可达。
            // R2-08：同一篇子笔记只列一次（emitted 由调用方跨段落共享）。
            // a folded directory may have several levels; list every note further down so nothing becomes unreachable.
            // R2-08: never list the same hanging note twice; the emitted set is shared across the whole note.
            AppendHangingNotesCore(sb, folded, links, emitted, 0);
        }

        private static void AppendHangingNotesCore(StringBuilder sb, DirNode folded, List<string> links,
            HashSet<string> emitted, int guard)
        {
            if (guard > 64) return;
            foreach (DirNode child in folded.Dirs)
            {
                if (child.NoteName != null)
                {
                    if (emitted != null && !emitted.Add(child.NoteName)) continue;
                    sb.Append("- 子笔记：[[").Append(child.NoteName).Append("]]  （真实路径 `")
                      .Append(child.FullPath).Append("`）\n");
                    links.Add(child.NoteName);
                }
                else
                {
                    AppendHangingNotesCore(sb, child, links, emitted, guard + 1);
                }
            }
        }

        // ---- 主入口 / main entry ----
        internal static RenderStats Render(string outRoot, string drive, RuleSet rules, List<string> degradationLog)
        {
            var stats = new RenderStats();
            string volumeDirName;
            // 2026-12-03 起卷 tag 不再含盘符，撞名时由 TagForOutRoot 在同一个输出根内追加 _2/_3 消解
            // since 2026-12-03 the tag carries no drive letter, and TagForOutRoot resolves collisions inside one output
            // root by appending _2 or _3
            string volumeTag = VolumeIdentity.TagForOutRoot(drive, outRoot);
            volumeDirName = volumeTag;
            stats.VolumeDir = volumeDirName;

            string letter = drive.Substring(0, 1).ToUpperInvariant();
            string volumeRoot = letter + @":\";
            string stateDir = Path.Combine(outRoot, "_state");
            // 清单 / 状态 / 笔记清单与卷目录同键（2026-12-03 起这个键就是卷 tag，不含盘符）
            // the inventory, state and note manifest share the key of the volume directory; since 2026-12-03 that key is
            // the volume tag and carries no drive letter
            string volumeKey = VolumeIdentity.Key(drive);
            string inventoryPath = Path.Combine(stateDir, volumeKey + ".inventory.jsonl");
            string statePath = ScanStateFile.PathFor(stateDir, volumeKey);

            ScanStateFile state = ScanStateFile.Load(statePath);
            if (state != null && !string.IsNullOrEmpty(state.Root)) volumeRoot = state.Root;

            // R2-01：清单可信度前置校验 —— 不存在 / 0 字节 / 0 个有效行都算不可用，
            // 绝不允许走到「清理既有笔记」的分支（那是不可逆的数据销毁）。
            // R2-01: validate the inventory first. Missing, zero-byte or zero-line inventories are unusable and must
            // never reach the cleanup branch, which would destroy the existing index irreversibly.
            string inventoryProblem = null;
            if (File.Exists(inventoryPath))
            {
                try
                {
                    if (new FileInfo(inventoryPath).Length == 0)
                    {
                        inventoryProblem = "清单文件为 0 字节 / inventory file is empty (0 bytes)";
                    }
                    // 行数不再单独跑一趟：有效条目数由下面的 BuildTree 顺带统计（单次解析）
                    // the line count is no longer scanned on its own: BuildTree below counts the entries during its
                    // single pass
                }
                catch (Exception ex)
                {
                    inventoryProblem = "清单不可读 / inventory cannot be read: " + ex.GetType().Name + ": " + ex.Message;
                }
            }
            else
            {
                inventoryProblem = "清单文件不存在 / inventory file does not exist";
            }

            // R2-02 / R2-10：上一轮「本工具写过的文件」清单
            // R2-02 / R2-10: the previous manifest of files this tool wrote
            string manifestPath = NoteManifest.PathFor(stateDir, volumeKey);
            NoteManifest previous = NoteManifest.Load(manifestPath);

            if (!File.Exists(inventoryPath))
            {
                // 没有清单就没有条目：报错而不是产出一份「空索引」骗人
                // without an inventory there are no entries: fail loudly instead of writing an empty index
                stats.InventoryMissing = true;
                Log.Error("[render] 清单缺失 / inventory missing: " + inventoryPath);
            }

            // 旧格式（纯文本 JSONL）仍能读，但提示一次：下次扫描会写成 gzip
            // a legacy plain-text inventory is still readable; warn once because the next scan rewrites it as gzip
            if (File.Exists(inventoryPath) && Inventory.IsLegacy(inventoryPath))
            {
                Log.Warn("[render] 清单是旧格式（纯文本），已按旧格式读取 / legacy plain-text inventory read as-is: " + inventoryPath);
            }

            // 单次解析：建树的同时统计有效条目数。原先是「CountLines 全量数一遍 + BuildTree 全量建一遍」，
            // 37 MB / 200 万行的清单因此被解压两次（C: 实测约 18 分钟浪费在这里）。
            // A single pass: the tree build counts the entries as it goes. The old code ran CountLines over the whole
            // inventory and then BuildTree over the whole inventory again, decompressing a 37 MB / 2M line inventory
            // twice (about eighteen minutes wasted on the live C: volume).
            DirNode root;
            long entryCount = 0;
            try
            {
                root = BuildTree(inventoryPath, volumeRoot, out entryCount);
                stats.InventoryLines = entryCount;
                if (entryCount == 0 && inventoryProblem == null)
                {
                    inventoryProblem = "清单没有任何有效行 / inventory has no valid lines";
                }
            }
            catch (Exception ex)
            {
                // 读到一半失败：按「清单不可读」拒绝渲染，绝不带着半截树去覆盖既有索引
                // a read failure mid-way refuses the render; a half built tree must never replace the existing index
                root = new DirNode();
                root.Name = volumeRoot;
                root.FullPath = volumeRoot;
                root.RelPath = string.Empty;
                root.Depth = 0;
                stats.InventoryLines = 0;
                inventoryProblem = "清单不可读 / inventory cannot be read: " + ex.GetType().Name + ": " + ex.Message;
            }
            ApplyRulesAndAggregate(root, rules, RenderMode.Full, stats, degradationLog);

            // 0 = 首次撞名次数，1 = 加序号总次数 / [0] first-level collisions, [1] total bumped attempts
            int[] collisions = new int[2];
            AssignNoteNames(root, volumeTag, new HashSet<string>(StringComparer.OrdinalIgnoreCase), collisions);
            stats.NoteNameCollisions = collisions[0];
            if (collisions[0] > 0)
            {
                Log.Warn(string.Format(CultureInfo.InvariantCulture,
                    "[render] 笔记名冲突 {0} 次，已按序号去重（追加序号 {1} 次）/ note name collisions={0}, bumped {1} times",
                    collisions[0], collisions[1]));
            }

            // R2-01 第二道闸门：与本轮计划笔记数比较，归零或骤减（不足一半）一律拒绝。
            // 例外：用户显式降 --depth 时笔记数本来就会减少，那不是清单出了问题，只提示不拒绝（③）。
            // R2-01 second gate: refuse when the planned note count is zero or drops below half of the previous run.
            // Exception: an explicit lower --depth legitimately writes fewer notes, so that case only warns (③).
            stats.PlannedNotes = CountPlannedNotes(root);
            if (inventoryProblem == null && previous != null && previous.Notes.Length > 0)
            {
                int prevNotes = previous.Notes.Length;
                if (stats.PlannedNotes == 0)
                {
                    inventoryProblem = string.Format(CultureInfo.InvariantCulture,
                        "本轮计划写出 0 篇笔记，上一轮是 {0} 篇 / this run plans 0 notes while the previous run wrote {0}", prevNotes);
                }
                else if (stats.PlannedNotes * 2 < prevNotes)
                {
                    string fewer = string.Format(CultureInfo.InvariantCulture,
                        "本轮计划 {0} 篇，不足上一轮 {1} 篇的一半 / this run plans {0} notes, fewer than half of the previous {1}",
                        stats.PlannedNotes, prevNotes);
                    if (s_depthExplicit)
                    {
                        // 显式降层数：这是用户要求的效果，不是清单损坏
                        // an explicit lower depth is the requested effect, not a damaged inventory
                        Log.Warn("[render] 显式 --depth 生效，笔记数按层数减少（" + fewer +
                                 "）；旧的高层笔记文件不会被本次渲染更新 / explicit --depth in effect: " + fewer);
                    }
                    else
                    {
                        inventoryProblem = fewer;
                    }
                }
            }

            if (inventoryProblem != null && !s_forceRender)
            {
                stats.Refused = true;
                stats.RefuseReason = inventoryProblem;
                stats.InventoryMissing = true;
                Log.Error("[render] 拒绝渲染，保留既有索引 / refusing to render, the existing index is left untouched: " + inventoryProblem);
                return stats;
            }
            if (inventoryProblem != null)
            {
                Log.Warn("[render] --force-render 已指定，仍然渲染 / --force-render given, rendering anyway: " + inventoryProblem);
            }

            string volumeDir = Path.Combine(outRoot, volumeDirName);
            if (!Directory.Exists(volumeDir)) Directory.CreateDirectory(volumeDir);

            var links = new List<string>();
            var mapping = new List<string>();
            var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 逐个目录写笔记 / write one note per directory that has a note name
            WriteNotes(root, volumeDir, volumeTag, links, mapping, written, stats);

            // 总索引 / the per-volume master index
            string indexPath = Path.Combine(volumeDir, volumeTag + "_index.md");
            WriteIndex(indexPath, root, state, volumeTag, volumeDirName, drive, rules, links, mapping, degradationLog, stats);
            written.Add(Path.GetFileName(indexPath));
            stats.IndexPath = indexPath;

            stats.LinksWritten = links.Count;

            // R2-02：只清理「上一份清单里登记过、本轮不再生成」的文件，绝不按名字猜；
            // 而且不直接删除，先移进 _state\trash\<时间戳>\ 保留，随时可回收。
            // R2-02: only clean files recorded in the previous manifest that this run no longer produces; never guess by
            // name, and move them into _state\trash\<timestamp>\ instead of deleting them outright.
            if (previous == null)
            {
                Log.Info("[render] 无上一轮笔记清单，本轮不做任何清理 / no previous manifest, skipping cleanup entirely");
            }
            else
            {
                string trashDir = Path.Combine(outRoot, "_state", "trash",
                    DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture), volumeDirName);
                foreach (string prevName in previous.Notes)
                {
                    string fileName = prevName + ".md";
                    if (written.Contains(fileName)) continue;
                    string source = Path.Combine(volumeDir, fileName);
                    if (!File.Exists(source)) continue;
                    try
                    {
                        if (!Directory.Exists(trashDir)) Directory.CreateDirectory(trashDir);
                        string target = Path.Combine(trashDir, fileName);
                        if (File.Exists(target)) File.Delete(target);
                        File.Move(source, target);
                        stats.BackupMoved++;
                        stats.StaleNotesRemoved++;
                    }
                    catch (Exception ex)
                    {
                        Log.Warn("[render] 旧笔记移入回收站失败 / cannot move an old note into the trash: " +
                                 fileName + " " + ex.GetType().Name + ": " + ex.Message);
                    }
                }
                if (stats.StaleNotesRemoved > 0)
                {
                    Log.Info("[render] 旧笔记已移入回收站 / old notes moved to trash: " + stats.StaleNotesRemoved + " -> " + trashDir);
                }
            }

            // 收尾自检：磁盘上的笔记数必须与统计相符（少了就是被覆盖/写失败）
            // final self check: the note count on disk must match the counters; a shortfall means overwrite or write failure
            try
            {
                // R2-10：只统计「本轮写的 + 上一轮清单里的」，卷目录里用户自己的 md 不再触发误报
                // R2-10: count only our own files (current run plus previous manifest), so user markdown never trips this
                var ours = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string w in written) ours.Add(w);
                if (previous != null) foreach (string prevName in previous.Notes) ours.Add(prevName + ".md");
                int onDisk = 0;
                foreach (string f in Directory.GetFiles(volumeDir, "*.md"))
                {
                    if (ours.Contains(Path.GetFileName(f))) onDisk++;
                }
                int expected = stats.NotesWritten + 1; // + 总索引 / plus the master index
                if (onDisk != expected)
                {
                    stats.PostCheckFailed = true;
                    Log.Error(string.Format(CultureInfo.InvariantCulture,
                        "[render] 自检失败：磁盘笔记 {0} 篇，期望 {1} 篇（重名 {2} 次）/ post check failed: on disk {0}, expected {1}, duplicates {2}",
                        onDisk, expected, stats.DuplicateNoteNames));
                }
            }
            catch (Exception ex)
            {
                Log.Warn("[render] 收尾自检无法执行 / post check could not run: " + ex.Message);
            }

            // R2-02：把本轮写出的文件名落盘，作为下一轮清理与自检的唯一依据
            // R2-02: persist this run's file names; they are the only basis for the next cleanup and self check
            try
            {
                var noteNames = new List<string>(written.Count);
                foreach (string w in written)
                {
                    if (string.Equals(w, volumeTag + "_index.md", StringComparison.OrdinalIgnoreCase)) continue;
                    noteNames.Add(Path.GetFileNameWithoutExtension(w));
                }
                NoteManifest.Save(manifestPath, letter, volumeTag, stats.InventoryLines, noteNames);
            }
            catch (Exception ex)
            {
                Log.Warn("[render] 笔记清单保存失败 / cannot save the note manifest: " + ex.Message);
            }

            // 全局入口 / the global entry note
            WriteGlobalIndex(outRoot, volumeTag, volumeDirName, drive, root, state, stats);

            // 归档目录回收（2026-12-02）：
            //   1) 本轮因换卷标刚归档出来的目录，在新卷目录已完整写完（本轮渲染没有失败）后直接删掉；
            //   2) 其余历史遗留按 index.staleKeep / index.staleMaxAgeDays 处理。
            // 走到这里说明本轮笔记与总索引都已落盘，且状态文件在上游已是 complete（渲染只在 state=complete 时才会被调用）。
            // Reclaim the archives (2026-12-02): the directories this run archived are deleted once the new volume
            // directory is fully written (this render did not fail), and the historical leftovers follow
            // index.staleKeep / index.staleMaxAgeDays. Reaching this point means the notes and the master index are on
            // disk, and the state file was already complete upstream (a render only runs when state is complete).
            bool renderSucceeded = !stats.PostCheckFailed && stats.DuplicateNoteNames == 0 && !stats.Refused;
            try
            {
                int staleDeleted;
                int staleKept;
                long staleFreed;
                int staleFailed;
                StaleArchive.Cleanup(outRoot, s_staleKeep, s_staleMaxAgeDays, stats.ArchivedStaleThisRun,
                    renderSucceeded, out staleDeleted, out staleKept, out staleFreed, out staleFailed);
                stats.StaleDeleted = staleDeleted;
                stats.StaleKept = staleKept;
                stats.StaleBytesFreed = staleFreed;
                stats.StaleDeleteFailed = staleFailed;
                if (staleDeleted > 0 || staleFailed > 0)
                {
                    Log.Info("[render] 归档目录回收 / archive reclamation: deleted=" +
                             staleDeleted.ToString(CultureInfo.InvariantCulture) +
                             " kept=" + staleKept.ToString(CultureInfo.InvariantCulture) +
                             " freed=" + staleFreed.ToString("N0", CultureInfo.InvariantCulture) + " B" +
                             " failed=" + staleFailed.ToString(CultureInfo.InvariantCulture));
                }
            }
            catch (Exception ex)
            {
                // 回收失败绝不能影响渲染结论：只告警并计入失败数
                // reclamation must never change the render verdict: warn and count it as a failure
                stats.StaleDeleteFailed++;
                Log.Warn("[render] 归档目录回收整体失败 / archive reclamation failed as a whole: " +
                         ex.GetType().Name + ": " + ex.Message);
            }

            return stats;
        }

        private static void WriteNotes(DirNode node, string volumeDir, string volumeTag,
            List<string> links, List<string> mapping, HashSet<string> written, RenderStats stats)
        {
            if (node.NoteName != null)
            {
                string path = Path.Combine(volumeDir, node.NoteName + ".md");
                var sb = new StringBuilder();
                string parentLink = ParentNoteOf(node, volumeTag);

                // FD-17：标题行同样要转义（目录名里可能有 [ ] 之类会被当成链接的字符）
                // FD-17: the title line needs escaping too, a directory name may contain characters that look like links
                sb.Append("# ").Append(EscapeBrackets(node.Name)).Append('\n');
                sb.Append("上级：[[").Append(parentLink).Append("]]\n\n");
                sb.Append("原始路径：`").Append(node.FullPath).Append("`\n");
                // 深度口径：按真实路径深度计（折叠不会把深层目录算成浅层）
                // depth rule: the real path depth is used, folding never makes a deep directory look shallow
                sb.Append("层级：第 ").Append(node.Depth.ToString(CultureInfo.InvariantCulture)).Append(" 层（按真实路径深度）\n");
                sb.Append("模式：").Append(RuleSet.ModeName(node.Mode));
                if (node.RuleText.Length > 0) sb.Append("（规则：").Append(node.RuleText).Append("）");
                sb.Append('\n');

                sb.Append("本目录：文件 ").Append(node.Files.Count.ToString("N0", CultureInfo.InvariantCulture))
                  .Append(" 个 / 子目录 ").Append(node.Dirs.Count.ToString("N0", CultureInfo.InvariantCulture))
                  .Append(" 个 / 合计文件 ").Append(node.AggFiles.ToString("N0", CultureInfo.InvariantCulture))
                  .Append(" 个，")
                  .Append(FormatSize(node.AggBytes)).Append('\n');

                AppendChildSection(sb, node, volumeTag, links);
                AppendFileTable(sb, node, node.NoteName, links, "文件");
                AppendFoldedSections(sb, node, volumeTag, links);

                // FD-02：写入前先登记名字，重名即视为失败并拒绝覆盖（绝不允许静默丢目录）
                // FD-02: register the name before writing; a duplicate is a failure and must never overwrite
                if (!written.Add(node.NoteName + ".md"))
                {
                    stats.DuplicateNoteNames++;
                    Log.Error("[render] 笔记名重复，拒绝覆盖 / duplicate note name, refusing to overwrite: " +
                              node.NoteName + " <- " + node.FullPath);
                }
                else
                {
                    File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
                    mapping.Add(node.NoteName + "\t" + node.FullPath);
                    stats.NotesWritten++;
                }
            }

            foreach (DirNode child in node.Dirs) WriteNotes(child, volumeDir, volumeTag, links, mapping, written, stats);
        }

        // 子目录区：有独立笔记的给双链，被折叠的给一行汇总（保留「· SUMMARY / · SKIP」标注）
        // child section: link to notes, and show folded children as a single summary line with their mode
        private static void AppendChildSection(StringBuilder sb, DirNode node, string volumeTag, List<string> links)
        {
            if (node.Dirs.Count == 0) return;
            sb.Append("\n## 子目录\n\n");
            foreach (DirNode d in node.Dirs)
            {
                if (d.NoteName != null)
                {
                    sb.Append("- [[").Append(d.NoteName).Append("]]");
                    links.Add(d.NoteName);
                    sb.Append("  （文件 ").Append(d.AggFiles.ToString("N0", CultureInfo.InvariantCulture))
                      .Append(" 个，").Append(FormatSize(d.AggBytes)).Append("）");
                    if (d.Mode != RenderMode.Full) sb.Append(" · ").Append(RuleSet.ModeName(d.Mode));
                    sb.Append('\n');
                }
                else
                {
                    // 折叠节点：不建笔记，只留一行汇总（明细见下方「折叠与深层明细」）
                    // folded child: no note, just this summary line; details live in the folded section below
                    sb.Append("- ").Append(EscapeBrackets(d.Name)).Append("/ （文件 ")
                      .Append(d.AggFiles.ToString("N0", CultureInfo.InvariantCulture))
                      .Append(" 个，").Append(FormatSize(d.AggBytes))
                      .Append("，子目录 ").Append(d.AggDirs.ToString("N0", CultureInfo.InvariantCulture))
                      .Append(" 个） · ").Append(RuleSet.ModeName(d.Mode))
                      .Append(" · 已折叠，明细见下\n");
                    if (d.Mode != RenderMode.Full) { /* 模式已在行内标注 */ }
                }
            }
        }

        // 文件明细表 / the file detail table
        private static void AppendFileTable(StringBuilder sb, DirNode node, string ownerNote, List<string> links, string title)
        {
            if (node.Files.Count == 0) return;
            sb.Append("\n## ").Append(title).Append("\n\n");
            sb.Append("| 名称 | 大小 | 建立日期 | 格式 | 归属 |\n");
            sb.Append("| --- | --- | --- | --- | --- |\n");
            var sorted = new List<FileNode>(node.Files);
            sorted.Sort(delegate(FileNode a, FileNode b) { return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase); });
            foreach (FileNode f in sorted)
            {
                sb.Append("| ").Append(EscapeCell(f.Name)).Append(" | ")
                  .Append(FormatSize(f.Size)).Append(" | ")
                  .Append(f.Created.HasValue ? f.Created.Value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : "未知").Append(" | ")
                  .Append(f.Ext.Length > 0 ? EscapeCell(f.Ext) : "无").Append(" | [[")
                  .Append(ownerNote).Append("]] |\n");
                links.Add(ownerNote);
            }
        }

        // 折叠与深层明细：所有「没有独立笔记」的子孙（第 6 层及更深，以及折叠目录下的内容）
        // 全部收在最近的非折叠祖先笔记里，标题按真实路径相对祖先给出
        // folded and deep details: every descendant without its own note (deeper than level 5, or below a folded
        // directory) is written into the nearest non-folded ancestor note, titled by its real relative path
        private static void AppendFoldedSections(StringBuilder sb, DirNode owner, string volumeTag, List<string> links)
        {
            var folded = new List<DirNode>();
            CollectFolded(owner, folded);
            if (folded.Count == 0) return;

            sb.Append("\n## 折叠与深层明细（不单独成篇，全部收在本笔记）\n");
            // R2-08：整篇笔记共享一份「已列出的子笔记」，同一条只出现一次
            // R2-08: one shared set per note so a hanging note is listed exactly once
            var emitted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (DirNode d in folded)
            {
                sb.Append("\n### 深层：").Append(EscapeBrackets(RelativeTo(owner, d))).Append("\n");
                sb.Append("原始路径：`").Append(d.FullPath).Append("`\n");
                sb.Append("层级：第 ").Append(d.Depth.ToString(CultureInfo.InvariantCulture)).Append(" 层 · 模式：")
                  .Append(RuleSet.ModeName(d.Mode));
                if (d.RuleText.Length > 0) sb.Append("（规则：").Append(d.RuleText).Append("）");
                sb.Append('\n');

                if (d.Mode == RenderMode.Skip)
                {
                    sb.Append("\n已跳过：文件 ").Append(d.AggFiles.ToString("N0", CultureInfo.InvariantCulture))
                      .Append(" 个，").Append(FormatSize(d.AggBytes)).Append("（按规则不展开明细）\n");
                    AppendHangingNotes(sb, d, links, emitted);
                    continue;
                }
                if (d.Mode == RenderMode.Summary)
                {
                    sb.Append("\n汇总：文件 ").Append(d.AggFiles.ToString("N0", CultureInfo.InvariantCulture))
                      .Append(" 个 / 目录 ").Append(d.AggDirs.ToString("N0", CultureInfo.InvariantCulture))
                      .Append(" 个 / ").Append(FormatSize(d.AggBytes)).Append("（只出汇总，不列文件名）\n");
                    AppendHangingNotes(sb, d, links, emitted);
                    continue;
                }

                if (d.Files.Count == 0)
                {
                    sb.Append("\n（本层无直接文件）\n");
                }
                else
                {
                    sb.Append("\n| 名称 | 大小 | 建立日期 | 格式 | 归属 |\n");
                    sb.Append("| --- | --- | --- | --- | --- |\n");
                    var sorted = new List<FileNode>(d.Files);
                    sorted.Sort(delegate(FileNode a, FileNode b) { return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase); });
                    foreach (FileNode f in sorted)
                    {
                        sb.Append("| ").Append(EscapeCell(f.Name)).Append(" | ")
                          .Append(FormatSize(f.Size)).Append(" | ")
                          .Append(f.Created.HasValue ? f.Created.Value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : "未知").Append(" | ")
                          .Append(f.Ext.Length > 0 ? EscapeCell(f.Ext) : "无").Append(" | [[")
                          .Append(owner.NoteName).Append("]] |\n");
                        links.Add(owner.NoteName);
                    }
                }
                AppendHangingNotes(sb, d, links, emitted);
            }
        }

        // 总索引 / the per-volume master index
        private static void WriteIndex(string indexPath, DirNode root, ScanStateFile state, string volumeTag,
            string volumeDirName, string drive, RuleSet rules, List<string> links, List<string> mapping,
            List<string> degradationLog, RenderStats stats)
        {
            var sb = new StringBuilder();
            sb.Append("# ").Append(volumeTag).Append(" 存储设备索引\n\n");
            sb.Append("原始路径：`").Append(root.FullPath).Append("`\n");
            sb.Append("上级：[[_全部存储设备]]\n\n");

            sb.Append("## 概要\n\n");
            sb.Append("| 项 | 值 |\n| --- | --- |\n");
            sb.Append("| 盘符 | ").Append(drive).Append(" |\n");
            if (state != null)
            {
                sb.Append("| 扫描引擎 | ").Append(state.Engine).Append(" |\n");
                sb.Append("| 扫描状态 | ").Append(state.ScanState).Append(" |\n");
                sb.Append("| 扫描开始 | ").Append(state.StartedAt).Append(" |\n");
                sb.Append("| 扫描结束 | ").Append(state.UpdatedAt).Append(" |\n");
                sb.Append("| 枚举错误目录 | ").Append(state.Counters.ErrorDirs.ToString("N0", CultureInfo.InvariantCulture)).Append(" |\n");
            }
            sb.Append("| 文件总数 | ").Append(root.AggFiles.ToString("N0", CultureInfo.InvariantCulture)).Append(" |\n");
            sb.Append("| 目录总数 | ").Append(root.AggDirs.ToString("N0", CultureInfo.InvariantCulture)).Append(" |\n");
            sb.Append("| 总容量 | ").Append(FormatSize(root.AggBytes)).Append(" |\n");
            sb.Append("| 笔记数 | ").Append(stats.NotesWritten.ToString("N0", CultureInfo.InvariantCulture)).Append(" |\n");
            sb.Append("| 规则降级目录 | ").Append(stats.DegradedDirs.ToString("N0", CultureInfo.InvariantCulture))
              .Append("（其中跳过 ").Append(stats.SkippedDirs.ToString("N0", CultureInfo.InvariantCulture)).Append("）|\n");
            sb.Append("| 规则来源 | ").Append(rules.LoadedFrom).Append(" |\n");

            // 根目录文件 / root level files
            if (root.Files.Count > 0)
            {
                sb.Append("\n## 根目录文件\n\n");
                sb.Append("| 名称 | 大小 | 建立日期 | 格式 | 归属 |\n| --- | --- | --- | --- | --- |\n");
                var sorted = new List<FileNode>(root.Files);
                sorted.Sort(delegate(FileNode a, FileNode b) { return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase); });
                foreach (FileNode f in sorted)
                {
                    sb.Append("| ").Append(EscapeCell(f.Name)).Append(" | ").Append(FormatSize(f.Size)).Append(" | ")
                      .Append(f.Created.HasValue ? f.Created.Value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : "未知").Append(" | ")
                      .Append(f.Ext.Length > 0 ? EscapeCell(f.Ext) : "无").Append(" | [[")
                      .Append(volumeTag).Append("_index]] |\n");
                    links.Add(volumeTag + "_index");
                }
            }

            // 第一层子目录 / level 1 subdirectories
            sb.Append("\n## 第一层目录\n\n");
            // 总索引里同样去重，避免同一篇子笔记被多个折叠行重复列出 / dedupe the same way inside the master index
            var indexEmitted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (DirNode d in root.Dirs)
            {
                if (d.NoteName != null)
                {
                    sb.Append("- [[").Append(d.NoteName).Append("]]");
                    links.Add(d.NoteName);
                    sb.Append("  （文件 ").Append(d.AggFiles.ToString("N0", CultureInfo.InvariantCulture))
                      .Append(" 个，").Append(FormatSize(d.AggBytes))
                      .Append("，子目录 ").Append(d.AggDirs.ToString("N0", CultureInfo.InvariantCulture)).Append(" 个");
                    if (d.Mode != RenderMode.Full) sb.Append("，").Append(RuleSet.ModeName(d.Mode));
                    sb.Append("）\n");
                }
                else
                {
                    // 折叠方案 A：被折叠的第一层目录不单独成篇，这里给一行汇总
                    // folding plan A: a folded level-1 directory has no note, so it is listed as one summary line
                    sb.Append("- ").Append(EscapeBrackets(d.Name)).Append("/ （文件 ")
                      .Append(d.AggFiles.ToString("N0", CultureInfo.InvariantCulture))
                      .Append(" 个，").Append(FormatSize(d.AggBytes))
                      .Append("，子目录 ").Append(d.AggDirs.ToString("N0", CultureInfo.InvariantCulture)).Append(" 个） · ")
                      .Append(RuleSet.ModeName(d.Mode)).Append(" · 已折叠\n");
                    // 折叠目录下若有成篇的子笔记，必须在总索引里给出链接，否则那篇笔记只能靠映射表找到
                    // notes below a folded level-1 directory must be linked here, otherwise only the mapping table reaches them
                    AppendHangingNotes(sb, d, links, indexEmitted);
                }
            }

            // 映射表 / the note to original path mapping table
            sb.Append("\n## 笔记映射表（笔记名 → 原始路径）\n\n");
            sb.Append("| 笔记 | 原始路径 |\n| --- | --- |\n");
            sb.Append("| [[").Append(volumeTag).Append("_index]] | `").Append(root.FullPath).Append("` |\n");
            links.Add(volumeTag + "_index");
            var sortedMap = new List<string>(mapping);
            sortedMap.Sort(StringComparer.Ordinal);
            foreach (string line in sortedMap)
            {
                int tab = line.IndexOf('\t');
                if (tab < 0) continue;
                string note = line.Substring(0, tab);
                string path = line.Substring(tab + 1);
                sb.Append("| [[").Append(note).Append("]] | `").Append(path).Append("` |\n");
                links.Add(note);
            }

            // 规则降级清单（便于回答「为什么这个目录没列出来」）/ degradation list
            if (degradationLog != null && degradationLog.Count > 0)
            {
                sb.Append("\n## 规则降级清单（最多列 500 条）\n\n");
                sb.Append("```\n");
                foreach (string l in degradationLog) sb.Append(l).Append('\n');
                sb.Append("```\n");
            }

            File.WriteAllText(indexPath, sb.ToString(), new UTF8Encoding(false));
        }

        // 全局入口笔记 / the global entry note across volumes
        // 说明：多卷各自渲染时不能互相覆盖，因此按「卷」合并更新本文件
        // note: volumes are rendered independently, so this file is merged per volume instead of being overwritten
        // FD-10：全局索引用「每卷一个片段文件 + 汇总重建」代替「读整文件 -> 删自己 -> 追加 -> 重写」。
        // 旧写法有两个病：并发时后写者覆盖前者新增的行（lost update）；卷标一变，旧卷名那行没人清理，永久残留悬空链接。
        // 新写法：本卷只写自己的片段（不影响别人），然后在互斥内把所有片段汇总成入口页，并清掉「卷目录已不存在」的片段。
        // FD-10: the global index is now rebuilt from per-volume fragment files instead of read-modify-write.
        // The old form lost concurrent updates and left stale rows after a volume label change; fragments make each
        // volume independent, and the entry page is reduced inside the mutex with orphan fragments removed.
        private static void WriteGlobalIndex(string outRoot, string volumeTag, string volumeDirName, string drive,
            DirNode root, ScanStateFile state, RenderStats stats)
        {
            string path = Path.Combine(outRoot, "_全部存储设备.md");
            const string Heading = "## 设备清单";
            string fragmentDir = Path.Combine(outRoot, "_state", "volumes");

            string entry = string.Format(CultureInfo.InvariantCulture,
                "- [[{0}_index]]  文件 {1} 个，{2}{3}",
                volumeTag,
                root.AggFiles.ToString("N0", CultureInfo.InvariantCulture),
                FormatSize(root.AggBytes),
                state != null ? "，状态 " + state.ScanState : string.Empty);

            int staleFragments = 0;
            int volumeCount = 0;
            using (var indexMutex = new System.Threading.Mutex(false, @"Local\FastDiskInfo.GlobalIndex"))
            {
                bool acquired = false;
                try
                {
                    acquired = indexMutex.WaitOne(TimeSpan.FromSeconds(30));
                }
                catch (System.Threading.AbandonedMutexException)
                {
                    acquired = true;
                }
                if (!acquired) Log.Warn("[render] 全局索引互斥超时，仍继续 / global index mutex timed out, continuing anyway");

                try
                {
                    if (!Directory.Exists(fragmentDir)) Directory.CreateDirectory(fragmentDir);
                    // 命名方案 A：片段记录「卷身份模块给出的序列号」，与目录名、状态文件名同源。
                    // 换卷标识别只在「序列号相同、卷标不同」时触发；序列号不同就是另一块盘，绝不归档对方目录。
                    // Naming plan A: the fragment records the serial from the same source as the directory and
                    // state names. The relabel branch fires only when the serial matches and the tag differs; a
                    // different serial means a different disk whose directory must never be archived.
                    string mySerial = VolumeIdentity.Serial8(drive);
                    string fragBody = "serial=" + mySerial + "\n" + entry + "\n";
                    File.WriteAllText(Path.Combine(fragmentDir, volumeTag + ".frag"), fragBody, new UTF8Encoding(false));

                    var lines = new List<string>();
                    foreach (string frag in Directory.GetFiles(fragmentDir, "*.frag"))
                    {
                        string tag = Path.GetFileNameWithoutExtension(frag);
                        string text;
                        try { text = File.ReadAllText(frag, Encoding.UTF8); }
                        catch { continue; }

                        string fragSerial = string.Empty;
                        var payload = new List<string>();
                        foreach (string raw in text.Split('\n'))
                        {
                            string line = raw.TrimEnd('\r').Trim();
                            if (line.Length == 0) continue;
                            if (line.StartsWith("serial=", StringComparison.Ordinal)) fragSerial = line.Substring(7).Trim();
                            else payload.Add(line);
                        }

                        // R2-03：同一序列号却换了卷标 -> 旧卷目录整目录归档、片段删除
                        // otherwise the global index would list the same physical disk twice forever
                        if (fragSerial.Length > 0 && mySerial.Length > 0 && fragSerial == mySerial &&
                            !string.Equals(tag, volumeTag, StringComparison.OrdinalIgnoreCase))
                        {
                            string oldDir = Path.Combine(outRoot, tag);
                            if (Directory.Exists(oldDir))
                            {
                                string archive = oldDir + ".stale-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
                                try
                                {
                                    Directory.Move(oldDir, archive);
                                    stats.StaleVolumeDirs++;
                                    // 记下本次归档的目录：新卷目录写完后（渲染成功）直接回收，不再长期保留。
                                    // 旧目录与新目录是同一块物理盘的前后两代，新一代已完整落盘，旧一代没有读取方。
                                    // record the archive so the tail of the render can reclaim it once the new volume
                                    // directory is fully written. Old and new are two generations of one physical disk,
                                    // the new one is complete and the old one has no reader.
                                    stats.ArchivedStaleThisRun.Add(archive);
                                    Log.Warn("[render] 卷标已变更，旧卷目录已归档 / volume relabelled, old directory archived: " + oldDir + " -> " + archive);
                                }
                                catch (Exception ex)
                                {
                                    Log.Warn("[render] 旧卷目录归档失败 / cannot archive the old volume directory: " + ex.Message);
                                }
                            }
                            try { File.Delete(frag); } catch { }
                            staleFragments++;
                            continue;
                        }

                        // 卷目录不存在 = 该卷的笔记已不在，片段与条目一起清理
                        // a missing volume directory means the notes are gone, so drop both
                        if (!Directory.Exists(Path.Combine(outRoot, tag)))
                        {
                            try { File.Delete(frag); } catch { }
                            staleFragments++;
                            continue;
                        }
                        foreach (string line in payload) lines.Add(line);
                    }
                    lines.Sort(StringComparer.Ordinal);
                    volumeCount = lines.Count;

                    var header = new StringBuilder();
                    header.Append("# 全部存储设备\n\n");
                    header.Append("本文件由 FastDiskInfo 生成：每个存储设备一篇总索引，索引结构为「总索引 → 第一层目录 → ... → 第五层目录」，第五层笔记收纳其自身与全部更深层内容。\n\n");
                    header.Append(Heading).Append("\n\n");
                    foreach (string l in lines) header.Append(l).Append('\n');

                    // 逐字节写入 + 先在旁边写临时文件再替换，避免半截文件/半截条目
                    // write to a temporary file and replace, so a crash never leaves a half-written entry page
                    string temp = path + ".tmp";
                    File.WriteAllText(temp, header.ToString(), new UTF8Encoding(false));
                    try
                    {
                        if (File.Exists(path)) File.Replace(temp, path, null);
                        else File.Move(temp, path);
                    }
                    catch (Exception)
                    {
                        // 沙箱下 File.Replace 可能被拒，退回直接覆盖 / File.Replace may be denied in the sandbox, fall back
                        try
                        {
                            File.WriteAllText(path, header.ToString(), new UTF8Encoding(false));
                            try { File.Delete(temp); } catch { }
                        }
                        catch (Exception ex2)
                        {
                            Log.Error("[render] 全局索引写入失败 / cannot write the global index: " + ex2.Message);
                            stats.PostCheckFailed = true;
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log.Error("[render] 全局索引重建失败 / cannot rebuild the global index: " + ex.GetType().Name + ": " + ex.Message);
                    stats.PostCheckFailed = true;
                }
                finally
                {
                    if (acquired)
                    {
                        try { indexMutex.ReleaseMutex(); } catch { }
                    }
                }
            }

            stats.GlobalIndexVolumes = volumeCount;
            if (staleFragments > 0)
            {
                Log.Info("[render] 清理失效卷片段 / removed stale volume fragments: " + staleFragments);
            }
        }
        // ---- 格式化辅助 / formatting helpers ----
        internal static string FormatSize(long bytes)
        {
            string human;
            double b = bytes;
            if (bytes < 1024) human = bytes.ToString("N0", CultureInfo.InvariantCulture) + " B";
            else if (bytes < 1024L * 1024) human = (b / 1024.0).ToString("F1", CultureInfo.InvariantCulture) + " KB";
            else if (bytes < 1024L * 1024 * 1024) human = (b / (1024.0 * 1024.0)).ToString("F1", CultureInfo.InvariantCulture) + " MB";
            else if (bytes < 1024L * 1024 * 1024 * 1024) human = (b / (1024.0 * 1024.0 * 1024.0)).ToString("F1", CultureInfo.InvariantCulture) + " GB";
            else human = (b / (1024.0 * 1024.0 * 1024.0 * 1024.0)).ToString("F2", CultureInfo.InvariantCulture) + " TB";
            return human + "（" + bytes.ToString("N0", CultureInfo.InvariantCulture) + " B）";
        }

        // 原始路径里可能真的含 [ 或 ]（实测 C: 上就有名为 "[[" 的目录），直接写进正文会被当成双链
        // a real path may contain [ or ] (a directory literally named "[[" was found on C:), which would become a stray link
        // R2-07：只用于标题与普通文本；行内代码段（反引号内）里的路径不转义，否则会变成不存在的路径
        // R2-07: use this for headings and prose only. Paths inside inline code spans are NOT escaped, otherwise the
        // rendered path would contain backslashes that do not exist on disk.
        internal static string EscapeBrackets(string s)
        {
            if (string.IsNullOrEmpty(s)) return "无";
            return s.Replace("[", "\\[").Replace("]", "\\]");
        }

        // 表格单元格转义：竖线与换行会破坏 Markdown 表格；方括号会形成意外双链或让链接解析失败
        // escape table cells: pipes and newlines break markdown tables; square brackets would create stray wiki links
        internal static string EscapeCell(string s)
        {
            if (string.IsNullOrEmpty(s)) return "无";
            return s.Replace("\\", "\\\\")
                    .Replace("|", "\\|")
                    .Replace("[", "\\[")
                    .Replace("]", "\\]")
                    .Replace("\r", " ")
                    .Replace("\n", " ");
        }
    }
}
