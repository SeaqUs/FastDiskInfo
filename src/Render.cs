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
        internal string VolumeDir = string.Empty;
        internal string IndexPath = string.Empty;
        // 清单缺失标记：拿不到清单时不能静默产出空索引 / set when the inventory is missing so we never emit an empty index silently
        internal bool InventoryMissing;
    }

    internal static class Renderer
    {
        private const int MaxNoteDepth = 5;

        // 卷目录名与盘标识 / volume directory name and volume tag
        internal static string VolumeTag(string drive, out string volumeDirName)
        {
            string letter = drive.Substring(0, 1).ToUpperInvariant();
            string label = string.Empty;
            string format = string.Empty;
            try
            {
                var di = new DriveInfo(letter);
                label = di.VolumeLabel;
                format = di.DriveFormat;
            }
            catch
            {
                // 取不到卷信息时退回盘符 / fall back to the drive letter when volume info is unavailable
            }

            string suffix = !string.IsNullOrWhiteSpace(label) ? label : format;
            if (string.IsNullOrWhiteSpace(suffix)) suffix = "volume";
            string tag = letter + "_" + Sanitize(suffix, 24);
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
        internal static DirNode BuildTree(string inventoryPath, string volumeRoot)
        {
            var root = new DirNode();
            root.Name = volumeRoot;
            root.FullPath = volumeRoot;
            root.RelPath = string.Empty;
            root.Depth = 0;

            if (!File.Exists(inventoryPath)) return root;

            using (var reader = new StreamReader(new FileStream(inventoryPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite), Encoding.UTF8))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    if (line.Length == 0) continue;
                    string rel = Json.GetString(line, "p", string.Empty);
                    if (rel.Length == 0) continue;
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
        internal static void AssignNoteNames(DirNode node, HashSet<string> used, int[] collisions)
        {
            if (node.Depth >= 1 && node.Depth <= MaxNoteDepth)
            {
                string baseName = "L" + node.Depth.ToString(CultureInfo.InvariantCulture) + "_" + Sanitize(node.Name, 48);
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
            foreach (DirNode child in node.Dirs) AssignNoteNames(child, used, collisions);
        }

        // ---- 主入口 / main entry ----
        internal static RenderStats Render(string outRoot, string drive, RuleSet rules, List<string> degradationLog)
        {
            var stats = new RenderStats();
            string volumeDirName;
            string volumeTag = VolumeTag(drive, out volumeDirName);
            stats.VolumeDir = volumeDirName;

            string letter = drive.Substring(0, 1).ToUpperInvariant();
            string volumeRoot = letter + @":\";
            string stateDir = Path.Combine(outRoot, "_state");
            string inventoryPath = Path.Combine(stateDir, letter + ".inventory.jsonl");
            string statePath = ScanStateFile.PathFor(stateDir, letter);

            ScanStateFile state = ScanStateFile.Load(statePath);
            if (state != null && !string.IsNullOrEmpty(state.Root)) volumeRoot = state.Root;

            if (!File.Exists(inventoryPath))
            {
                // 没有清单就没有条目：报错而不是产出一份「空索引」骗人
                // without an inventory there are no entries: fail loudly instead of writing an empty index
                stats.InventoryMissing = true;
                Log.Error("[render] 清单缺失 / inventory missing: " + inventoryPath);
            }

            DirNode root = BuildTree(inventoryPath, volumeRoot);
            ApplyRulesAndAggregate(root, rules, RenderMode.Full, stats, degradationLog);

            // 0 = 首次撞名次数，1 = 加序号总次数 / [0] first-level collisions, [1] total bumped attempts
            int[] collisions = new int[2];
            AssignNoteNames(root, new HashSet<string>(StringComparer.OrdinalIgnoreCase), collisions);
            stats.NoteNameCollisions = collisions[0];
            if (collisions[0] > 0)
            {
                Log.Warn(string.Format(CultureInfo.InvariantCulture,
                    "[render] 笔记名冲突 {0} 次，已按序号去重（追加序号 {1} 次）/ note name collisions={0}, bumped {1} times",
                    collisions[0], collisions[1]));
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

            // 清理上一轮遗留的生成笔记：名字规则变了（去重/转义）会让旧文件堆积，索引里出现幽灵条目
            // remove generated notes left over from a previous run: renamed notes would otherwise pile up as ghosts
            try
            {
                foreach (string stale in Directory.GetFiles(volumeDir, "*.md"))
                {
                    string name = Path.GetFileName(stale);
                    if (written.Contains(name)) continue;
                    if (!LinkCheck.IsGeneratedNoteName(Path.GetFileNameWithoutExtension(stale))) continue;
                    File.Delete(stale);
                    stats.StaleNotesRemoved++;
                }
                if (stats.StaleNotesRemoved > 0)
                {
                    Log.Info("[render] 清理上一轮遗留笔记 / removed stale notes: " + stats.StaleNotesRemoved);
                }
            }
            catch (Exception ex)
            {
                Log.Warn("[render] 清理遗留笔记失败 / cannot remove stale notes: " + ex.Message);
            }

            // 收尾自检：磁盘上的笔记数必须与统计相符（少了就是被覆盖/写失败）
            // final self check: the note count on disk must match the counters; a shortfall means overwrite or write failure
            try
            {
                int onDisk = Directory.GetFiles(volumeDir, "*.md").Length;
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

            // 全局入口 / the global entry note
            WriteGlobalIndex(outRoot, volumeTag, volumeDirName, root, state, stats);

            return stats;
        }

        private static void WriteNotes(DirNode node, string volumeDir, string volumeTag,
            List<string> links, List<string> mapping, HashSet<string> written, RenderStats stats)
        {
            if (node.NoteName != null)
            {
                string path = Path.Combine(volumeDir, node.NoteName + ".md");
                var sb = new StringBuilder();
                string parentLink = node.Parent == null ? null
                    : (node.Parent.NoteName != null ? node.Parent.NoteName : volumeTag + "_index");
                if (parentLink == null) parentLink = volumeTag + "_index";

                sb.Append("# ").Append(node.Name).Append('\n');
                sb.Append("上级：[[").Append(parentLink).Append("]]\n\n");
                sb.Append("原始路径：`").Append(EscapeBrackets(node.FullPath)).Append("`\n");
                sb.Append("模式：").Append(RuleSet.ModeName(node.Mode));
                if (node.RuleText.Length > 0) sb.Append("（规则：").Append(node.RuleText).Append("）");
                else if (node.Mode != RenderMode.Full) sb.Append("（继承上级 / inherited from ancestor）");
                sb.Append('\n');

                if (node.Mode == RenderMode.Full)
                {
                    sb.Append("本目录：文件 ").Append(node.Files.Count.ToString("N0", CultureInfo.InvariantCulture))
                      .Append(" 个 / 子目录 ").Append(node.Dirs.Count.ToString("N0", CultureInfo.InvariantCulture))
                      .Append(" 个 / 合计文件 ").Append(node.AggFiles.ToString("N0", CultureInfo.InvariantCulture))
                      .Append(" 个，")
                      .Append(FormatSize(node.AggBytes)).Append('\n');
                }
                else
                {
                    sb.Append("汇总：文件 ").Append(node.AggFiles.ToString("N0", CultureInfo.InvariantCulture))
                      .Append(" 个 / 目录 ").Append(node.AggDirs.ToString("N0", CultureInfo.InvariantCulture))
                      .Append(" 个 / ").Append(FormatSize(node.AggBytes)).Append('\n');
                }

                if (node.Mode == RenderMode.Skip)
                {
                    sb.Append("\n已跳过：本目录按规则不展开（连体积也不统计明细）。\n");
                }
                else if (node.Mode == RenderMode.Summary)
                {
                    sb.Append("\n只出汇总，不列文件名。\n");
                    AppendChildLinks(sb, node, links);
                }
                else
                {
                    AppendChildLinks(sb, node, links);
                    AppendFileTable(sb, node, node.NoteName, links, "文件");
                    // 深层内容只由「第 5 层」那篇笔记负责，否则每级祖先都会重复一遍
                    // deep content is owned by the level-5 note only; otherwise every ancestor would repeat it
                    if (node.Depth == MaxNoteDepth) AppendDeepSections(sb, node, node.NoteName, links);
                }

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

        // 子目录双链 / child directory wiki links
        private static void AppendChildLinks(StringBuilder sb, DirNode node, List<string> links)
        {
            var visible = new List<DirNode>();
            foreach (DirNode d in node.Dirs) if (d.NoteName != null) visible.Add(d);
            if (visible.Count == 0) return;

            sb.Append("\n## 子目录\n\n");
            foreach (DirNode d in visible)
            {
                sb.Append("- [[").Append(d.NoteName).Append("]]");
                links.Add(d.NoteName);
                sb.Append("  （文件 ").Append(d.AggFiles.ToString("N0", CultureInfo.InvariantCulture))
                  .Append(" 个，").Append(FormatSize(d.AggBytes)).Append("）");
                if (d.Mode != RenderMode.Full) sb.Append(" · ").Append(RuleSet.ModeName(d.Mode));
                sb.Append('\n');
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

        // 第 6 层及更深：全部收进当前（第 5 层）笔记 / level 6 and deeper, all folded into this note
        private static void AppendDeepSections(StringBuilder sb, DirNode level5, string ownerNote, List<string> links)
        {
            // 找到所有「深度 > 5」的节点，按相对路径分组渲染 / find every node deeper than 5 and group by relative path
            var deepNodes = new List<DirNode>();
            CollectDeep(level5, deepNodes);
            if (deepNodes.Count == 0) return;

            sb.Append("\n## 深层（第 6 层及更深，全部收在本笔记）\n");
            foreach (DirNode d in deepNodes)
            {
                string section = string.IsNullOrEmpty(d.RelPath) ? d.Name : d.RelPath;
                sb.Append("\n### 深层：").Append(EscapeBrackets(section)).Append("\n");
                sb.Append("原始路径：`").Append(EscapeBrackets(d.FullPath)).Append("`\n");
                if (d.Mode == RenderMode.Skip)
                {
                    sb.Append("\n已跳过（规则：").Append(d.RuleText).Append("）。\n");
                    continue;
                }
                if (d.Mode == RenderMode.Summary)
                {
                    sb.Append("\n汇总：文件 ").Append(d.AggFiles.ToString("N0", CultureInfo.InvariantCulture))
                      .Append(" 个 / ").Append(FormatSize(d.AggBytes)).Append("（规则：").Append(d.RuleText).Append("）\n");
                    continue;
                }
                if (d.Files.Count == 0)
                {
                    sb.Append("\n（本层无直接文件）\n");
                    continue;
                }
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
                      .Append(ownerNote).Append("]] |\n");
                    links.Add(ownerNote);
                }
            }
        }

        private static void CollectDeep(DirNode node, List<DirNode> sink)
        {
            foreach (DirNode child in node.Dirs)
            {
                if (child.Depth > MaxNoteDepth) sink.Add(child);
                else CollectDeep(child, sink);
                // 深层目录自身若还有更深的子目录，也要继续往下收集
                // keep descending below a deep directory as well
                if (child.Depth > MaxNoteDepth) CollectDeep(child, sink);
            }
        }

        // 总索引 / the per-volume master index
        private static void WriteIndex(string indexPath, DirNode root, ScanStateFile state, string volumeTag,
            string volumeDirName, string drive, RuleSet rules, List<string> links, List<string> mapping,
            List<string> degradationLog, RenderStats stats)
        {
            var sb = new StringBuilder();
            sb.Append("# ").Append(volumeTag).Append(" 存储设备索引\n\n");
            sb.Append("原始路径：`").Append(EscapeBrackets(root.FullPath)).Append("`\n");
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
            foreach (DirNode d in root.Dirs)
            {
                if (d.NoteName == null) continue;
                sb.Append("- [[").Append(d.NoteName).Append("]]");
                links.Add(d.NoteName);
                sb.Append("  （文件 ").Append(d.AggFiles.ToString("N0", CultureInfo.InvariantCulture))
                  .Append(" 个，").Append(FormatSize(d.AggBytes))
                  .Append("，子目录 ").Append(d.AggDirs.ToString("N0", CultureInfo.InvariantCulture)).Append(" 个");
                if (d.Mode != RenderMode.Full) sb.Append("，").Append(RuleSet.ModeName(d.Mode));
                sb.Append("）\n");
            }

            // 映射表 / the note to original path mapping table
            sb.Append("\n## 笔记映射表（笔记名 → 原始路径）\n\n");
            sb.Append("| 笔记 | 原始路径 |\n| --- | --- |\n");
            sb.Append("| [[").Append(volumeTag).Append("_index]] | `").Append(EscapeBrackets(root.FullPath)).Append("` |\n");
            links.Add(volumeTag + "_index");
            var sortedMap = new List<string>(mapping);
            sortedMap.Sort(StringComparer.Ordinal);
            foreach (string line in sortedMap)
            {
                int tab = line.IndexOf('\t');
                if (tab < 0) continue;
                string note = line.Substring(0, tab);
                string path = line.Substring(tab + 1);
                sb.Append("| [[").Append(note).Append("]] | `").Append(EscapeBrackets(path)).Append("` |\n");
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
        private static void WriteGlobalIndex(string outRoot, string volumeTag, string volumeDirName,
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
                    File.WriteAllText(Path.Combine(fragmentDir, volumeTag + ".frag"), entry + "\n", new UTF8Encoding(false));

                    var lines = new List<string>();
                    foreach (string frag in Directory.GetFiles(fragmentDir, "*.frag"))
                    {
                        string tag = Path.GetFileNameWithoutExtension(frag);
                        // 卷目录不存在 = 该卷的笔记已不在（改了卷标或被删），片段与条目一起清理
                        // a missing volume directory means the notes are gone (relabelled or deleted), so drop both
                        if (!Directory.Exists(Path.Combine(outRoot, tag)))
                        {
                            try { File.Delete(frag); } catch { }
                            staleFragments++;
                            continue;
                        }
                        string text;
                        try { text = File.ReadAllText(frag, Encoding.UTF8); }
                        catch { continue; }
                        foreach (string raw in text.Split('\n'))
                        {
                            string line = raw.TrimEnd('\r').Trim();
                            if (line.Length > 0) lines.Add(line);
                        }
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
