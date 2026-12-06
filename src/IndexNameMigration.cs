// IndexNameMigration.cs - 索引命名去盘符的一次性迁移 / one shot migration from letter carrying index names to letter free ones
// 迁移为什么要成套搬 / why the whole set has to move together:
//   目录名、目录内每个 .md 的文件名前缀、.md 正文里的标题与 [[wikilink]]、_state 的状态/清单/队列文件键、
//   以及 _state\volumes 下的 <tag>.frag，全部都由同一个 tag 派生；只改一半就会留下断链与认不出的旧键。
//   The directory name, every note file name inside it, the headings and [[wikilinks]] in the note bodies, the state,
//   inventory and queue keys under _state and the per volume <tag>.frag all derive from one tag; migrating only half of
//   them leaves broken links and unrecognised old keys behind.
// 2026-12-06 修订 / revision 2026-12-06:
//   1. 名字里序列号不可用（全 0 或非十六进制）的卷不再一律跳过，改为从 _state\<旧键>.state.json 的 fingerprint
//      读回卷标 / 文件系统 / 总容量 / 序列号，用与运行时完全相同的 DeriveTag 算出新 tag，盘不在本机也能迁。
//   2. 正文不再只改 [[wikilink]]：整篇按整张映射表替换旧 tag，标题行、裸文本提及、markdown 链接一并更新；
//      根层的 _全部存储设备.md 与 _state\volumes\*.frag 也一起改，因此「别的盘指向它」的双链同样得到修正。
//   1. Volumes whose serial in the name is unusable (all zeros or not hexadecimal) are no longer skipped outright: the
//      label, filesystem, total size and serial are read back from the fingerprint recorded in _state\<oldkey>.state.json
//      and fed to the very same DeriveTag the runtime uses, so a disk that is not plugged in still migrates.
//   2. The note bodies are no longer limited to [[wikilinks]]: the whole text is rewritten through the full mapping, which
//      also updates the heading line, plain mentions and markdown links, and the root level _全部存储设备.md plus every
//      _state\volumes\*.frag are rewritten too, so links coming from other volumes are corrected as well.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace FastDiskInfo
{
    internal static class IndexNameMigration
    {
        // 迁移标记：卷目录与 _state 里的文件都以它结尾 / the marker the volume directory and the _state files end with
        internal const string StateSuffix = ".state.json";
        internal const string InventorySuffix = ".inventory.jsonl";
        internal const string NotesSuffix = ".notes.json";
        internal const string QueueSuffix = ".queue.jsonl";

        // 负对照开关：把「内容改写」短路掉，用来证明用例会变红（标题与链接都会与文件名对不上）
        // Negative control: short circuits the content rewrite so the test can be shown to fail, because the headings and
        // the link targets would no longer match the renamed files.
        internal static bool DisableLinkRewriteForTest;

        internal sealed class MigrationStats
        {
            internal int DirsRenamed;
            internal int NotesRenamed;
            internal int LinksRewritten;
            internal int StateFilesRenamed;
            internal int FragsRenamed;
            internal int Failed;
            internal int Skipped;
            internal List<string> Warnings = new List<string>();
            internal List<string> Lines = new List<string>();   // 计划/执行明细，dry-run 时只打印不落盘
            internal bool DryRun;
        }

        // 旧格式卷目录名 -> 新 tag；不是旧格式（或迁移不安全）返回 null
        // Maps an old style volume directory name to the new tag, or null when the name is not an old style one (or when
        // migrating it would be unsafe).
        // 旧格式：<单个字母>_<其余>_<8 位十六进制序列号>；序列号不可用时本方法返回 null，由 MapDirNameFromState 兜底。
        // Old style is <one letter>_<rest>_<eight hex digits>. When the serial is unusable this returns null and
        // MapDirNameFromState takes over.
        internal static string MapDirName(string oldName)
        {
            if (string.IsNullOrEmpty(oldName) || oldName.Length < 12) return null;
            if (oldName[1] != '_') return null;
            char letter = oldName[0];
            if (!((letter >= 'A' && letter <= 'Z') || (letter >= 'a' && letter <= 'z'))) return null;

            string rest = oldName.Substring(2);
            int cut = rest.LastIndexOf('_');
            if (cut <= 0) return null;
            string serial = rest.Substring(cut + 1);
            string middle = rest.Substring(0, cut);
            if (middle.Length == 0) return null;
            if (!VolumeIdentity.IsUsableSerial(serial)) return null;
            return middle + "_" + serial.ToUpperInvariant();
        }

        // 旧的「盘符_序列号」键（状态/清单/队列的旧键）-> 去掉盘符 / the old letter plus serial key with the letter removed
        internal static string MapKeyStem(string oldStem)
        {
            if (string.IsNullOrEmpty(oldStem) || oldStem.Length != 10) return null;
            if (oldStem[1] != '_') return null;
            char letter = oldStem[0];
            if (!((letter >= 'A' && letter <= 'Z') || (letter >= 'a' && letter <= 'z'))) return null;
            string serial = oldStem.Substring(2);
            if (!VolumeIdentity.IsUsableSerial(serial)) return null;
            return serial.ToUpperInvariant();
        }

        // 名字里算不出新 tag 时的兜底：从 _state 的状态文件读回指纹，用与运行时相同的 DeriveTag 复算。
        // 指纹两种形态都认识：v2|类型|卷标|文件系统|总容量|序列号 与 v3|类型|卷标|文件系统|总容量|序列号|可用空间。
        // Fallback when the name alone cannot yield a tag: read the fingerprint back from the state file and recompute
        // with the same DeriveTag the runtime uses. Both shapes are understood: the six field v2 and the seven field v3.
        internal static string MapDirNameFromState(string stateDir, string oldName)
        {
            if (string.IsNullOrEmpty(stateDir) || string.IsNullOrEmpty(oldName)) return null;
            string path = Path.Combine(stateDir, oldName + StateSuffix);
            if (!File.Exists(path)) return null;

            string text;
            try { text = File.ReadAllText(path, Encoding.UTF8); }
            catch { return null; }

            string fp = Json.GetString(text, "fingerprint", string.Empty);
            if (string.IsNullOrEmpty(fp)) return null;

            string[] f = fp.Split('|');
            if (f.Length < 6) return null;

            // 字段下标固定：0 版本 / 1 类型 / 2 卷标 / 3 文件系统 / 4 总容量 / 5 序列号
            // The field order is fixed: 0 revision, 1 type, 2 label, 3 filesystem, 4 total size, 5 serial.
            string label = f[2];
            string fileSystem = f[3];
            string serial = f[5];
            long total = 0;
            long.TryParse(f[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out total);
            if (string.IsNullOrEmpty(label) && string.IsNullOrEmpty(fileSystem)) return null;

            return VolumeIdentity.DeriveTag(label, fileSystem, serial, total);
        }

        // 目录里是否真有旧格式的痕迹：只有存在 <旧名>_index.md 才认为这是本工具写的卷目录
        // Whether the directory really carries the old naming: only when <oldName>_index.md exists is it treated as a
        // volume directory written by this tool.
        private static bool LooksLikeOldVolumeDir(string dir, string oldName)
        {
            try { return File.Exists(Path.Combine(dir, oldName + "_index.md")); }
            catch { return false; }
        }

        // 迁移前的备份标记：目标已存在时先把「目标」改名到这里，绝不覆盖，也绝不让 .stale 清理器误删它
        // The backup marker used when the target already exists: the target is renamed to this and never overwritten; the
        // .stale cleaner never touches it because it does not carry the .stale- marker.
        private static string BackupName(string target)
        {
            return target + ".premigrate-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        }

        // 执行一次迁移（幂等：新格式目录不会再匹配旧格式，第二遍必然是 0 改动）
        // Runs one migration. It is idempotent: a new style directory never matches the old pattern again, so a second
        // run is guaranteed to change nothing.
        internal static MigrationStats Run(string outRoot, bool dryRun)
        {
            var stats = new MigrationStats();
            stats.DryRun = dryRun;

            if (string.IsNullOrEmpty(outRoot) || !Directory.Exists(outRoot))
            {
                stats.Warnings.Add("输出根不存在，迁移未执行 / the output root does not exist, nothing migrated: " + outRoot);
                return stats;
            }

            string stateDir = Path.Combine(outRoot, "_state");
            string fragDir = Path.Combine(stateDir, "volumes");

            string[] dirs;
            try { dirs = Directory.GetDirectories(outRoot); }
            catch (Exception ex)
            {
                stats.Failed++;
                stats.Warnings.Add("无法枚举输出根 / cannot enumerate the output root: " + ex.Message);
                return stats;
            }

            // 一、先算出整张映射表，再动任何文件：正文里的跨卷双链需要「所有卷的新名字」都在手里
            // First build the whole mapping before touching anything: cross volume links in the bodies need every new name.
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var bySerial = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var owners = new List<string>();   // 参与迁移的旧目录名 / old directory names that take part

            foreach (string dir in dirs)
            {
                string oldName = Path.GetFileName(dir);
                string newTag = MapDirName(oldName);
                if (newTag == null)
                {
                    // 名字算不出：先试状态文件里的指纹（盘没插也能迁），仍算不出才跳过并告警
                    // The name is not enough: try the fingerprint in the state file (works for offline disks) and only skip
                    // with a warning when that fails too.
                    string fromState = MapDirNameFromState(stateDir, oldName);
                    if (fromState != null && !string.Equals(fromState, oldName, StringComparison.OrdinalIgnoreCase))
                    {
                        newTag = fromState;
                    }
                    else
                    {
                        if (oldName.Length > 2 && oldName[1] == '_' && char.IsLetter(oldName[0]))
                        {
                            stats.Skipped++;
                            stats.Warnings.Add("目录名含旧格式前缀，但名字与状态指纹都算不出新名字，未迁移（请人工确认）/ " +
                                               "the name looks old style but neither the name nor the state fingerprint yields a " +
                                               "new name, left untouched (needs a manual decision): " + oldName);
                        }
                        continue;
                    }
                }

                if (!LooksLikeOldVolumeDir(dir, oldName))
                {
                    stats.Skipped++;
                    continue;
                }
                if (string.Equals(oldName, newTag, StringComparison.OrdinalIgnoreCase))
                {
                    stats.Skipped++;
                    continue;
                }

                map[oldName] = newTag;
                owners.Add(oldName);
                bySerial[newTag.Substring(newTag.LastIndexOf('_') + 1)] = newTag;
                stats.Lines.Add("[dir] " + oldName + " -> " + newTag);
            }

            // 二、目录改名 / second, rename the volume directories
            foreach (string oldName in owners)
            {
                string newTag = map[oldName];
                string dir = Path.Combine(outRoot, oldName);
                string target = Path.Combine(outRoot, newTag);

                if (dryRun) { stats.DirsRenamed++; continue; }

                try
                {
                    if (Directory.Exists(target))
                    {
                        // 目标已存在（同一块盘的第二代）：先把它改名备份，再把旧目录就位，绝不静默丢数据
                        // the target already exists (a second generation of the same disk): back it up first and only
                        // then move the old directory into place, so no data is ever dropped silently
                        string backup = BackupName(target);
                        Directory.Move(target, backup);
                        stats.Warnings.Add("目标已存在，已备份 / the target existed and was backed up: " + backup);
                    }
                    Directory.Move(dir, target);
                    stats.DirsRenamed++;
                }
                catch (Exception ex)
                {
                    stats.Failed++;
                    stats.Warnings.Add("卷目录改名失败 / cannot rename the volume directory: " + oldName + " " +
                                       ex.GetType().Name + ": " + ex.Message);
                }
            }

            // 三、笔记与片段改名（只动文件名，正文统一放到第五步整篇改写）
            // Third, rename the notes and the fragments (names only; the bodies are rewritten in one pass in step five).
            foreach (string oldName in owners)
            {
                string newTag = map[oldName];
                if (dryRun)
                {
                    // dry-run 时目录还没改名，读旧目录 / in a dry run the directory is still under its old name
                    RenameNoteFiles(Path.Combine(outRoot, oldName), oldName, newTag, stats);
                    stats.FragsRenamed += PlanFrag(fragDir, outRoot, oldName, newTag, stats);
                    continue;
                }
                RenameNoteFiles(Path.Combine(outRoot, newTag), oldName, newTag, stats);
                RenameFrag(fragDir, outRoot, oldName, newTag, stats);
            }

            // 四、_state 里的状态/清单/队列文件 / fourth, the state, inventory and queue files under _state
            MigrateStateFiles(stateDir, bySerial, stats);

            // 五、整篇正文改写：卷内笔记、根层笔记、全局片段，全部按整张映射表替换
            // Fifth, rewrite the bodies: notes inside every volume, the root level notes and the fragments, all through
            // the complete mapping.
            if (!DisableLinkRewriteForTest)
            {
                foreach (string oldName in owners)
                {
                    string dir = Path.Combine(outRoot, dryRun ? oldName : map[oldName]);
                    RewriteNotesInDir(dir, map, stats);
                }
                RewriteRootNotes(outRoot, map, stats);
                RewriteFrags(fragDir, map, stats);
            }

            // 六、旧命名时代的孤儿状态文件：只列出来，绝不删 / sixth, orphans from the old naming: listed only, never deleted
            ListOrphanStateFiles(stateDir, stats);

            Log.Info("[migrate] 命名迁移完成 / name migration finished" + (dryRun ? "（dry-run 未落盘 / nothing written）" : string.Empty) +
                     ": dirs=" + stats.DirsRenamed.ToString(CultureInfo.InvariantCulture) +
                     " notes=" + stats.NotesRenamed.ToString(CultureInfo.InvariantCulture) +
                     " links=" + stats.LinksRewritten.ToString(CultureInfo.InvariantCulture) +
                     " state=" + stats.StateFilesRenamed.ToString(CultureInfo.InvariantCulture) +
                     " frags=" + stats.FragsRenamed.ToString(CultureInfo.InvariantCulture) +
                     " skipped=" + stats.Skipped.ToString(CultureInfo.InvariantCulture) +
                     " failed=" + stats.Failed.ToString(CultureInfo.InvariantCulture));
            foreach (string w in stats.Warnings) Log.Warn("[migrate] " + w);
            return stats;
        }

        // 目录内 .md 的改名：<旧tag>_xxx.md -> <新tag>_xxx.md（不碰内容）
        // Renames the notes inside one directory: <oldTag>_xxx.md becomes <newTag>_xxx.md, content untouched.
        private static void RenameNoteFiles(string dir, string oldTag, string newTag, MigrationStats stats)
        {
            string prefix = oldTag + "_";
            string newPrefix = newTag + "_";
            string[] files;
            try { files = Directory.GetFiles(dir, "*.md"); }
            catch (Exception ex)
            {
                stats.Failed++;
                stats.Warnings.Add("无法枚举目录内笔记 / cannot enumerate the notes: " + dir + " " + ex.Message);
                return;
            }

            foreach (string path in files)
            {
                string name = Path.GetFileName(path);
                if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;

                string targetName = newPrefix + name.Substring(prefix.Length);
                if (string.Equals(name, targetName, StringComparison.Ordinal)) continue;

                stats.NotesRenamed++;
                stats.Lines.Add("[md] " + oldTag + "/" + name + " -> " + targetName);
                if (stats.DryRun) continue;

                try
                {
                    string targetPath = Path.Combine(dir, targetName);
                    if (File.Exists(targetPath)) File.Delete(targetPath);
                    File.Move(path, targetPath);
                }
                catch (Exception ex)
                {
                    stats.Failed++;
                    stats.Warnings.Add("笔记改名失败 / cannot rename a note: " + name + " " +
                                       ex.GetType().Name + ": " + ex.Message);
                }
            }
        }

        // 目录内每篇笔记的正文改写 / rewrite the body of every note inside one directory
        private static void RewriteNotesInDir(string dir, Dictionary<string, string> map, MigrationStats stats)
        {
            string[] files;
            try { files = Directory.GetFiles(dir, "*.md"); }
            catch { return; }

            foreach (string path in files) RewriteFile(path, map, stats);
        }

        // 根层笔记（如 _全部存储设备.md）：它们的双链指向各卷，必须一起改
        // Root level notes such as _全部存储设备.md link into every volume, so they have to be rewritten as well.
        private static void RewriteRootNotes(string outRoot, Dictionary<string, string> map, MigrationStats stats)
        {
            string[] files;
            try { files = Directory.GetFiles(outRoot, "*.md"); }
            catch { return; }

            foreach (string path in files) RewriteFile(path, map, stats);
        }

        // 全局片段内容改写 / rewrite the content of every global fragment
        private static void RewriteFrags(string fragDir, Dictionary<string, string> map, MigrationStats stats)
        {
            string[] files;
            try { files = Directory.GetFiles(fragDir, "*.frag"); }
            catch { return; }

            foreach (string path in files) RewriteFile(path, map, stats);
        }

        // 单个文件按映射表整篇替换：先长后短，避免短名字吃掉长名字的一部分
        // Rewrites one file through the mapping, longest old name first so a short name cannot eat part of a longer one.
        private static void RewriteFile(string path, Dictionary<string, string> map, MigrationStats stats)
        {
            string text;
            try { text = File.ReadAllText(path, Encoding.UTF8); }
            catch (Exception ex)
            {
                stats.Failed++;
                stats.Warnings.Add("笔记不可读 / cannot read a note: " + path + " " + ex.Message);
                return;
            }

            int hits;
            string rewritten = RewriteByMap(text, map, out hits);
            if (hits == 0) return;

            stats.LinksRewritten += hits;
            stats.Lines.Add("[text] " + Path.GetFileName(path) + "（改写 " + hits + " 处 / replacements）");
            if (stats.DryRun) return;

            try { File.WriteAllText(path, rewritten, new UTF8Encoding(false)); }
            catch (Exception ex)
            {
                stats.Failed++;
                stats.Warnings.Add("正文改写失败 / cannot rewrite a note body: " + path + " " +
                                   ex.GetType().Name + ": " + ex.Message);
            }
        }

        // 整篇按映射表替换旧 tag -> 新 tag；返回替换处数。标题行、裸文本、[[双链]]、markdown 链接一视同仁。
        // Replaces every old tag with its new name across the whole text and returns the number of replacements. Heading
        // lines, plain text, [[wikilinks]] and markdown links are all treated the same.
        internal static string RewriteByMap(string text, Dictionary<string, string> map, out int hits)
        {
            hits = 0;
            if (string.IsNullOrEmpty(text) || map == null || map.Count == 0) return text;

            var keys = new List<string>(map.Keys);
            keys.Sort(delegate(string a, string b) { return b.Length.CompareTo(a.Length); });

            string work = text;
            foreach (string oldName in keys)
            {
                if (string.IsNullOrEmpty(oldName)) continue;
                int n = CountOccurrences(work, oldName);
                if (n == 0) continue;
                work = work.Replace(oldName, map[oldName]);
                hits += n;
            }
            return work;
        }

        private static int CountOccurrences(string text, string needle)
        {
            int n = 0;
            int i = 0;
            while (true)
            {
                int at = text.IndexOf(needle, i, StringComparison.OrdinalIgnoreCase);
                if (at < 0) return n;
                n++;
                i = at + needle.Length;
            }
        }

        // 把 [[旧前缀...]] 全部改写成 [[新前缀...]]；返回改写处数（保留给负对照与单卷场景使用）
        // Rewrites every [[oldPrefix...]] into [[newPrefix...]] and returns how many were rewritten (kept for the negative
        // control and the single volume case).
        internal static string RewriteLinks(string text, string oldPrefix, string newPrefix, out int hits)
        {
            hits = 0;
            if (string.IsNullOrEmpty(text)) return text;
            var sb = new StringBuilder(text.Length + 64);
            int i = 0;
            while (i < text.Length)
            {
                int open = text.IndexOf("[[", i, StringComparison.Ordinal);
                if (open < 0) { sb.Append(text, i, text.Length - i); break; }
                sb.Append(text, i, open - i);
                int close = text.IndexOf("]]", open + 2, StringComparison.Ordinal);
                if (close < 0) { sb.Append(text, open, text.Length - open); break; }
                string inner = text.Substring(open + 2, close - open - 2);
                if (inner.StartsWith(oldPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    sb.Append("[[").Append(newPrefix).Append(inner.Substring(oldPrefix.Length)).Append("]]");
                    hits++;
                }
                else
                {
                    sb.Append("[[").Append(inner).Append("]]");
                }
                i = close + 2;
            }
            return sb.ToString();
        }

        // dry-run 用的片段改名计数（只数不动盘）/ counts a fragment rename during a dry run without touching the disk
        private static int PlanFrag(string fragDir, string outRoot, string oldTag, string newTag, MigrationStats stats)
        {
            string oldPath = Path.Combine(fragDir, oldTag + ".frag");
            if (!File.Exists(oldPath))
            {
                string legacy = Path.Combine(outRoot, oldTag + ".frag");
                if (!File.Exists(legacy)) return 0;
            }
            stats.Lines.Add("[frag] " + oldTag + ".frag -> " + newTag + ".frag");
            return 1;
        }

        // 全局索图片段改名：_state\volumes\<旧tag>.frag -> <新tag>.frag（内容由第五步整篇改写）
        // Renames the global index fragment; its content is rewritten by the whole text pass in step five.
        private static void RenameFrag(string fragDir, string outRoot, string oldTag, string newTag, MigrationStats stats)
        {
            string oldPath = Path.Combine(fragDir, oldTag + ".frag");
            string newPath = Path.Combine(fragDir, newTag + ".frag");
            if (!File.Exists(oldPath))
            {
                // 旧片段可能还在更早的位置（<out>\<tag>.frag），一并处理 / an older layout kept it under the output root
                string legacy = Path.Combine(outRoot, oldTag + ".frag");
                if (!File.Exists(legacy)) return;
                oldPath = legacy;
            }
            if (File.Exists(newPath) && !string.Equals(oldPath, newPath, StringComparison.OrdinalIgnoreCase))
            {
                stats.Warnings.Add("片段目标已存在，未覆盖 / the fragment target already exists, left untouched: " + newPath);
                return;
            }

            stats.Lines.Add("[frag] " + Path.GetFileName(oldPath) + " -> " + Path.GetFileName(newPath));
            try
            {
                if (!Directory.Exists(fragDir)) Directory.CreateDirectory(fragDir);
                if (!string.Equals(oldPath, newPath, StringComparison.OrdinalIgnoreCase)) File.Move(oldPath, newPath);
                stats.FragsRenamed++;
            }
            catch (Exception ex)
            {
                stats.Failed++;
                stats.Warnings.Add("全局片段迁移失败 / cannot migrate the global fragment: " + oldPath + " " +
                                   ex.GetType().Name + ": " + ex.Message);
            }
        }

        // _state 里的 <旧名>.state.json / .inventory.jsonl / .notes.json / .queue.jsonl -> <新tag>.<后缀>
        // The files under _state: <oldName>.<suffix> becomes <newTag>.<suffix> for all four suffixes.
        private static void MigrateStateFiles(string stateDir, Dictionary<string, string> bySerial, MigrationStats stats)
        {
            if (!Directory.Exists(stateDir)) return;
            string[] files;
            try { files = Directory.GetFiles(stateDir); }
            catch (Exception ex)
            {
                stats.Failed++;
                stats.Warnings.Add("无法枚举 _state / cannot enumerate _state: " + ex.Message);
                return;
            }

            foreach (string path in files)
            {
                string name = Path.GetFileName(path);
                string suffix = null;
                if (name.EndsWith(StateSuffix, StringComparison.OrdinalIgnoreCase)) suffix = StateSuffix;
                else if (name.EndsWith(InventorySuffix, StringComparison.OrdinalIgnoreCase)) suffix = InventorySuffix;
                else if (name.EndsWith(NotesSuffix, StringComparison.OrdinalIgnoreCase)) suffix = NotesSuffix;
                else if (name.EndsWith(QueueSuffix, StringComparison.OrdinalIgnoreCase)) suffix = QueueSuffix;
                if (suffix == null) continue;

                string stem = name.Substring(0, name.Length - suffix.Length);
                // 两种旧键：<字母>_<卷标>_<serial8>（与旧目录同名）或 <字母>_<serial8>（旧的 Key 形态）
                // Two old key shapes: <letter>_<label>_<serial8> (same as the old directory) and <letter>_<serial8> (the old
                // Key form), the latter needing the label looked up by serial.
                string newStem = MapDirName(stem);
                if (newStem == null)
                {
                    string serialOnly = MapKeyStem(stem);
                    if (serialOnly == null)
                    {
                        // 序列号不可用的旧键：同样用状态指纹兜底，盘不在本机也能迁
                        // An old key with an unusable serial: the state fingerprint is the fallback again, so an offline disk
                        // migrates too.
                        newStem = MapDirNameFromState(stateDir, stem);
                        if (newStem == null) continue;
                    }
                    else
                    {
                        string full;
                        if (!bySerial.TryGetValue(serialOnly, out full))
                        {
                            // 找不到对应卷目录（卷当前不在线）：不猜，留给人工
                            // the volume directory is unknown because the volume is offline, so it is reported instead of guessed
                            stats.Warnings.Add("状态文件对应的卷目录未找到，未迁移 / no volume directory matches this state file, left " +
                                               "untouched: " + name);
                            continue;
                        }
                        newStem = full;
                    }
                }

                if (string.Equals(stem, newStem, StringComparison.OrdinalIgnoreCase)) continue;

                string target = Path.Combine(stateDir, newStem + suffix);
                stats.Lines.Add("[state] " + name + " -> " + newStem + suffix);
                if (stats.DryRun) { stats.StateFilesRenamed++; continue; }
                try
                {
                    if (File.Exists(target)) File.Delete(target);
                    File.Move(path, target);
                    stats.StateFilesRenamed++;
                }
                catch (Exception ex)
                {
                    stats.Failed++;
                    stats.Warnings.Add("状态文件迁移失败 / cannot migrate a state file: " + name + " " +
                                       ex.GetType().Name + ": " + ex.Message);
                }
            }
        }

        // 孤儿状态文件（旧命名时代按盘符留下的）：只列不删 / orphan state files from the letter era: listed, never deleted
        private static void ListOrphanStateFiles(string stateDir, MigrationStats stats)
        {
            if (!Directory.Exists(stateDir)) return;
            string[] files;
            try { files = Directory.GetFiles(stateDir); }
            catch { return; }
            foreach (string path in files)
            {
                string name = Path.GetFileName(path);
                if (!name.EndsWith(StateSuffix, StringComparison.OrdinalIgnoreCase)) continue;
                string stem = name.Substring(0, name.Length - StateSuffix.Length);
                // 纯盘符键（E、F）：无力判断归属，只告警 / a bare drive letter key (E, F): the owner cannot be decided, report only
                if (stem.Length == 1 && char.IsLetter(stem[0]))
                {
                    stats.Warnings.Add("旧命名时代的孤儿状态文件（未删除，请人工确认）/ orphan state file from the letter era " +
                                       "(kept on purpose): " + name);
                }
            }
        }
    }
}
