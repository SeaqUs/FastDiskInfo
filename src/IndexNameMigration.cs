using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace FastDiskInfo
{
    // 索引命名迁移（2026-12-03，去盘符）：把旧格式 <字母>_<卷标>_<serial8> 的整套名字搬到新格式 <卷标>_<serial8>
    // Index name migration (2026-12-03, drive letter removal): rewrites the whole old family <letter>_<label>_<serial8>
    // into the new <label>_<serial8> form.
    //
    // 为什么必须成套搬：目录名、目录内每个 .md 的文件名前缀、.md 内容里的 [[wikilink]]、_state 的状态/清单/队列文件键、
    // 「全部存储设备」的 <tag>.frag，全都由同一个 tag 派生。只改其中一部分，链接就会全部断掉。
    // Why the whole family has to move together: the directory name, every note file name prefix, the [[wikilinks]] inside
    // the notes, the state, inventory and queue file keys under _state and the per volume <tag>.frag all derive from the
    // same tag. Rewriting only part of them would break every link.
    internal static class IndexNameMigration
    {
        // 迁移标记：卷目录与 _state 里的文件都以它结尾 / the marker the volume directory and the _state files end with
        internal const string StateSuffix = ".state.json";
        internal const string InventorySuffix = ".inventory.jsonl";
        internal const string NotesSuffix = ".notes.json";
        internal const string QueueSuffix = ".queue.jsonl";

        // 负对照开关：把「改写 wikilink」短路掉，用来证明用例会变红（链接目标会与文件名对不上）
        // Negative control: short circuits the wikilink rewrite so the test can be shown to fail, because the link
        // targets would no longer match the renamed files.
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
        // 旧格式：<单个字母>_<其余>_<8 位十六进制序列号>；序列号全 0（本机 U:）无法从名字推出新格式所需的容量，
        // 因此不迁移、只记入告警，绝不在信息不足时硬改名。
        // Old style is <one letter>_<rest>_<eight hex digits>. A serial of all zeros (the local U: volume) cannot yield the
        // capacity the new form needs, so it is reported and left alone instead of being renamed on a guess.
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

            // 一、卷目录 / first, the volume directories
            string[] dirs;
            try { dirs = Directory.GetDirectories(outRoot); }
            catch (Exception ex)
            {
                stats.Failed++;
                stats.Warnings.Add("无法枚举输出根 / cannot enumerate the output root: " + ex.Message);
                return stats;
            }

            // 序列号 -> 新 tag，供后面的旧键文件名换算用 / serial to new tag, used to convert the old key file names
            var bySerial = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (string dir in dirs)
            {
                string oldName = Path.GetFileName(dir);
                string newTag = MapDirName(oldName);
                if (newTag == null)
                {
                    // 全 0 序列号或不是旧格式：列出来但不猜 / all zero serial or not old style: reported, never guessed
                    if (oldName.Length > 2 && oldName[1] == '_' && char.IsLetter(oldName[0]))
                    {
                        stats.Skipped++;
                        stats.Warnings.Add("目录名含旧格式前缀但缺可用序列号，未迁移（请人工确认）/ the name looks old style but has " +
                                           "no usable serial, left untouched (needs a manual decision): " + oldName);
                    }
                    continue;
                }
                if (!LooksLikeOldVolumeDir(dir, oldName))
                {
                    stats.Skipped++;
                    continue;
                }

                string target = Path.Combine(outRoot, newTag);
                stats.Lines.Add("[dir] " + oldName + " -> " + newTag);
                if (string.Equals(oldName, newTag, StringComparison.OrdinalIgnoreCase))
                {
                    stats.Skipped++;
                    continue;
                }
                bySerial[newTag.Substring(newTag.LastIndexOf('_') + 1)] = newTag;

                if (!dryRun)
                {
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
                        continue;
                    }
                }
                else
                {
                    stats.DirsRenamed++;
                }

                // 二、目录内的笔记：文件名前缀 + 内容里的 wikilink / second, the notes: file name prefix and wikilinks
                // dry-run 时目录还没改名，只能读改名前的目录；否则读到的是已就位的新目录
                // in a dry run the directory has not been renamed yet, so the source directory is read instead of the target
                MigrateNotes(dryRun ? dir : target, oldName, newTag, stats);

                // 三、全局索引片段 / third, the global index fragment
                MigrateFrag(fragDir, outRoot, oldName, newTag, stats);
            }

            // 四、_state 里的状态/清单/队列文件 / fourth, the state, inventory and queue files under _state
            MigrateStateFiles(stateDir, bySerial, stats);

            // 五、旧命名时代的孤儿状态文件：只列出来，绝不删 / fifth, orphans from the old naming: listed only, never deleted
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

        // 目录内所有 .md：改名 + 改内容里的链接 / every .md inside: rename it and rewrite the links in its text
        private static void MigrateNotes(string dir, string oldTag, string newTag, MigrationStats stats)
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
                bool mine = name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
                string text = null;
                try { text = File.ReadAllText(path, Encoding.UTF8); }
                catch (Exception ex)
                {
                    stats.Failed++;
                    stats.Warnings.Add("笔记不可读 / cannot read a note: " + path + " " + ex.Message);
                    continue;
                }

                // 内容改写：[[旧tag_...]] -> [[新tag_...]]；负对照时跳过（用例据此变红）
                // Rewrite [[oldTag_...]] into [[newTag_...]]; the negative control skips this on purpose.
                string rewritten = text;
                int hits = 0;
                if (!DisableLinkRewriteForTest)
                {
                    rewritten = RewriteLinks(text, prefix, newPrefix, out hits);
                }

                string targetName = mine ? newPrefix + name.Substring(prefix.Length) : name;
                string targetPath = Path.Combine(dir, targetName);

                if (stats.DryRun)
                {
                    if (hits > 0) stats.LinksRewritten += hits;
                    if (!string.Equals(name, targetName, StringComparison.Ordinal))
                    {
                        stats.NotesRenamed++;
                        stats.Lines.Add("[md] " + oldTag + "/" + name + " -> " + targetName + "（链接改写 " + hits + " 处）");
                    }
                    continue;
                }

                try
                {
                    if (!string.Equals(name, targetName, StringComparison.Ordinal))
                    {
                        // 先写内容再改名：中途失败最多是内容已改、名字没改，重跑可修正
                        // write the content first and rename afterwards: a failure in between leaves the new text under the
                        // old name, which a rerun fixes
                        if (hits > 0) File.WriteAllText(path, rewritten, new UTF8Encoding(false));
                        if (File.Exists(targetPath)) File.Delete(targetPath);
                        File.Move(path, targetPath);
                        stats.NotesRenamed++;
                        stats.LinksRewritten += hits;
                    }
                    else if (hits > 0)
                    {
                        File.WriteAllText(path, rewritten, new UTF8Encoding(false));
                        stats.LinksRewritten += hits;
                    }
                }
                catch (Exception ex)
                {
                    stats.Failed++;
                    stats.Warnings.Add("笔记改名/改写失败 / cannot rename or rewrite a note: " + name + " " +
                                       ex.GetType().Name + ": " + ex.Message);
                }
            }
        }

        // 把 [[旧前缀...]] 全部改写成 [[新前缀...]]；返回改写处数
        // Rewrites every [[oldPrefix...]] into [[newPrefix...]] and returns how many were rewritten.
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

        // 全局索图片段：_state\volumes\<旧tag>.frag -> <新tag>.frag，内容里的 [[旧tag_...]] 一并改
        // The global index fragment: <oldTag>.frag becomes <newTag>.frag and the links inside it are rewritten too.
        private static void MigrateFrag(string fragDir, string outRoot, string oldTag, string newTag, MigrationStats stats)
        {
            string oldPath = Path.Combine(fragDir, oldTag + ".frag");
            string newPath = Path.Combine(fragDir, newTag + ".frag");
            if (!File.Exists(oldPath))
            {
                // 旧片段可能还在更早的位置（<out>\<tag>.frag），一并处理 / an older layout kept it under the output root
                string legacy = Path.Combine(outRoot, oldTag + ".frag");
                if (File.Exists(legacy)) { oldPath = legacy; newPath = Path.Combine(fragDir, newTag + ".frag"); }
                else return;
            }

            stats.Lines.Add("[frag] " + Path.GetFileName(oldPath) + " -> " + Path.GetFileName(newPath));
            if (stats.DryRun) { stats.FragsRenamed++; return; }
            try
            {
                string text = File.ReadAllText(oldPath, Encoding.UTF8);
                int hits;
                string rewritten = DisableLinkRewriteForTest ? text
                    : RewriteLinks(text, oldTag + "_", newTag + "_", out hits);
                if (!Directory.Exists(fragDir)) Directory.CreateDirectory(fragDir);
                File.WriteAllText(newPath, rewritten, new UTF8Encoding(false));
                File.Delete(oldPath);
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
                        continue;
                    }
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
                // 两个字母的纯盘符键（E、F）或盘符加单段（E_x）：无力判断归属，只告警
                // a bare drive letter key (E, F) or a single segment: the owner cannot be decided, so report it only
                if (stem.Length == 1 && char.IsLetter(stem[0]))
                {
                    stats.Warnings.Add("旧命名时代的孤儿状态文件（未删除，请人工确认）/ orphan state file from the letter era " +
                                       "(kept on purpose): " + name);
                }
            }
        }
    }
}
