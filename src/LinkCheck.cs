// LinkCheck.cs - Obsidian 双链机械校验 / mechanical wiki-link verification
// 用途 / purpose:
//   抽出所有 [[目标]]，检查每一个目标都能解析到真实存在的笔记文件；悬空链接必须为 0 才算通过。
//   extract every [[target]] and check that each target resolves to a real note file. Any dangling link fails.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace FastDiskInfo
{
    internal sealed class LinkCheckResult
    {
        internal int FilesScanned;
        internal int LinksTotal;
        internal int LinksResolved;
        internal readonly List<string> Dangling = new List<string>();
        internal readonly List<string> BackLinkMissing = new List<string>();
        internal int BackLinkChecks;
        internal int BackLinkOk;
        // FD-11：新增的三类可失败断言 / three new failing assertions introduced by FD-11
        internal int AmbiguousNames;                  // 同名笔记跨多个位置（Obsidian 解析会歧义）
        internal readonly List<string> MappingMismatch = new List<string>();   // 映射表与磁盘笔记数不符
        internal readonly List<string> MissingNotes = new List<string>();      // 映射表列了但磁盘没有

        internal bool Ok { get { return Dangling.Count == 0 && MappingMismatch.Count == 0 && MissingNotes.Count == 0; } }
    }

    internal static class LinkCheck
    {
        internal static LinkCheckResult Run(string outRoot)
        {
            var result = new LinkCheckResult();
            if (!Directory.Exists(outRoot))
            {
                result.Dangling.Add("输出目录不存在 / output directory missing: " + outRoot);
                return result;
            }

            // 收集所有笔记文件，建立「文件名 -> 路径列表」索引 / index every note file, keeping every path per name
            // FD-11：改成一对多。原先「第一个命中即保留」，跨卷同名笔记会让第二个卷里的同名链接被判成可解析，
            // 从而掩盖「指错了卷」这类问题。
            // FD-11: one-to-many. The old "keep the first hit" rule made same-named notes in a second volume look
            // resolvable, hiding links that actually point at the wrong volume.
            var byName = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var allFiles = new List<string>();
            foreach (string f in Directory.GetFiles(outRoot, "*.md", SearchOption.AllDirectories))
            {
                allFiles.Add(f);
                string name = Path.GetFileNameWithoutExtension(f);
                List<string> list;
                if (!byName.TryGetValue(name, out list))
                {
                    list = new List<string>();
                    byName.Add(name, list);
                }
                list.Add(f);
            }

            foreach (string file in allFiles)
            {
                string fileNameOnly = Path.GetFileNameWithoutExtension(file);
                // 只检查本项目生成的笔记（L<数字>_ 前缀或 *_index），避免把用户自己的 md 当成笔记误判
                // only check notes this project generated (L<digit>_ prefix or *_index) so foreign md files are not misjudged
                bool generated = IsGeneratedNoteName(fileNameOnly);
                if (!generated) continue;

                result.FilesScanned++;
                string text = StripFencedBlocks(File.ReadAllText(file, Encoding.UTF8));
                foreach (string raw in ExtractLinks(text))
                {
                    result.LinksTotal++;
                    string target = NormalizeTarget(raw);
                    if (target.Length == 0) continue;

                    bool resolved = byName.ContainsKey(target);
                    if (!resolved)
                    {
                        // 允许带相对路径的写法：[[目录/笔记]] / allow path-qualified targets
                        // 注意：链接目标可能含路径非法字符（文件名里的控制字符等），Path API 会抛异常，必须防护
                        // note: a link target may contain characters that are invalid in paths, so guard the Path calls
                        try
                        {
                            string baseName = Path.GetFileNameWithoutExtension(target.Replace('/', '\\'));
                            if (!string.IsNullOrEmpty(baseName) && byName.ContainsKey(baseName)) resolved = true;
                        }
                        catch (ArgumentException)
                        {
                            Log.Warn("[links] 链接目标含非法路径字符，判为悬空 / link target contains invalid path characters: '" +
                                     target + "' (in " + Path.GetFileName(file) + ")");
                        }
                        catch (NotSupportedException)
                        {
                            Log.Warn("[links] 链接目标格式不支持，判为悬空 / unsupported link target: '" + target + "'");
                        }
                    }

                    if (resolved) result.LinksResolved++;
                    else result.Dangling.Add(Path.GetFileName(file) + " -> [[" + raw + "]]");
                }

                // 反向链接检查：除总索引外，每篇笔记都应有「上级：[[...]]」指回父笔记
                // back link check: every note except the master index must point back to its parent
                string fileName = Path.GetFileNameWithoutExtension(file);
                if (fileName.EndsWith("_index", StringComparison.OrdinalIgnoreCase)) continue;
                if (fileName.StartsWith("_", StringComparison.Ordinal)) continue;

                result.BackLinkChecks++;
                const string BackLinkMarker = "上级：[[";
                int idx = text.IndexOf(BackLinkMarker, StringComparison.Ordinal);
                if (idx >= 0)
                {
                    int end = text.IndexOf("]]", idx, StringComparison.Ordinal);
                    if (end > idx)
                    {
                        // 注意：中文字符在 UTF-16 里也是 1 个 char，长度必须用常量长度而不是估算
                        // note: CJK characters are one UTF-16 code unit each, so use the marker length itself
                        int start = idx + BackLinkMarker.Length;
                        string parent = text.Substring(start, end - start);
                        string pn = NormalizeTarget(parent);
                        if (byName.ContainsKey(pn)) result.BackLinkOk++;
                        else result.BackLinkMissing.Add(fileName + " -> 上级 [[" + parent + "]]");
                    }
                    else
                    {
                        result.BackLinkMissing.Add(fileName + " -> 上级链接格式异常");
                    }
                }
                else
                {
                    result.BackLinkMissing.Add(fileName + " -> 缺少「上级：[[...]]」行");
                }
            }

            // FD-11：同名笔记跨多个位置时，Obsidian 的 [[名字]] 解析会有歧义（它只取其中一份）
            // FD-11: a note name that exists in more than one place is ambiguous for Obsidian, which picks just one
            foreach (var pair in byName)
            {
                // 只统计「生成的笔记名」的歧义：全局入口 `_全部存储设备.md` 每个输出根一份，重复是正常的
                // only note names count as ambiguous; the global entry page exists once per output root by design
                if (!IsGeneratedNoteName(pair.Key)) continue;
                if (pair.Value.Count > 1)
                {
                    result.AmbiguousNames += pair.Value.Count - 1;
                    if (result.AmbiguousNames <= 5)
                    {
                        Log.Warn("[links] 同名笔记多处存在（链接有歧义）/ duplicated note name: '" + pair.Key + "' x" + pair.Value.Count);
                    }
                }
            }

            // FD-11：逐卷核对「映射表行数 / 笔记是否真实存在 / 同一名字是否重复」——这三项能抓住
            // 「两行映射指向同一个文件」这类被 FD-02 掩盖的静默覆盖，而单纯的链接存在性检查永远看不见。
            // FD-11: per-volume check of mapping rows, note existence and duplicate names. These catch silent overwrites
            // (two mapping rows pointing at one file), which a pure "target exists" check can never see.
            VerifyVolumeMappings(outRoot, result);

            return result;
        }

        // 逐卷核对映射表 / per-volume mapping verification
        private static void VerifyVolumeMappings(string outRoot, LinkCheckResult result)
        {
            foreach (string volumeDir in Directory.GetDirectories(outRoot))
            {
                string dirName = Path.GetFileName(volumeDir);
                if (dirName.StartsWith("_", StringComparison.Ordinal)) continue;
                string indexPath = Path.Combine(volumeDir, dirName + "_index.md");
                if (!File.Exists(indexPath)) continue;

                string text;
                try { text = File.ReadAllText(indexPath, Encoding.UTF8); }
                catch { continue; }

                // 映射表行形如：| [[L3_xxx]] | `C:\path\to\dir` |
                var mappedNames = new List<string>();
                var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                int dupInMapping = 0;
                using (var reader = new StringReader(text))
                {
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        string trimmed = line.TrimStart();
                        if (!trimmed.StartsWith("| [[", StringComparison.Ordinal)) continue;
                        int open = trimmed.IndexOf("[[", StringComparison.Ordinal);
                        int close = trimmed.IndexOf("]]", open + 2, StringComparison.Ordinal);
                        if (open < 0 || close <= open) continue;
                        string name = NormalizeTarget(trimmed.Substring(open + 2, close - open - 2));
                        if (name.Length == 0) continue;
                        // 总索引自己那一行（指向卷根）不计入「笔记行数」/ the row pointing at the volume root is not a note row
                        if (string.Equals(name, dirName + "_index", StringComparison.OrdinalIgnoreCase)) continue;
                        mappedNames.Add(name);
                        if (!seenNames.Add(name)) dupInMapping++;
                    }
                }

                int onDisk = 0;
                foreach (string f in Directory.GetFiles(volumeDir, "*.md"))
                {
                    string n = Path.GetFileNameWithoutExtension(f);
                    // 只排除「本卷总索引」这一个文件；真实目录名 index 生成的笔记（如 C_OS_L1_index）必须计入
                    // exclude only this volume's master index; a note for a real directory named "index" must be counted
                    if (string.Equals(n, dirName + "_index", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!IsGeneratedNoteName(n)) continue;
                    onDisk++;
                    if (!seenNames.Contains(n))
                    {
                        if (result.MissingNotes.Count < 20)
                            result.MissingNotes.Add(dirName + ": 笔记存在但不在映射表 / on disk but not mapped: " + n);
                    }
                }

                if (dupInMapping > 0)
                {
                    result.MappingMismatch.Add(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                        "{0}: 映射表有 {1} 行重复名字 / {1} duplicate names in the mapping table", dirName, dupInMapping));
                }

                if (mappedNames.Count != onDisk)
                {
                    result.MappingMismatch.Add(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                        "{0}: 映射表 {1} 行，磁盘笔记 {2} 篇 / mapping rows {1} vs notes on disk {2}", dirName, mappedNames.Count, onDisk));
                }

                // 映射表里声明的笔记必须真实存在 / every mapped note must exist on disk
                foreach (string name in mappedNames)
                {
                    if (!File.Exists(Path.Combine(volumeDir, name + ".md")))
                    {
                        if (result.MissingNotes.Count < 20)
                            result.MissingNotes.Add(dirName + ": 映射表声明但文件不存在 / mapped but missing: " + name);
                    }
                }
            }
        }

        // 围栏代码块里的 [[...]] 不是链接（例如规则降级清单里的路径），校验前先剔除
        // [[...]] inside fenced code blocks is not a link (e.g. paths in the rules degradation list), so strip them first
        internal static string StripFencedBlocks(string text)
        {
            if (string.IsNullOrEmpty(text) || text.IndexOf("```", StringComparison.Ordinal) < 0) return text;
            var sb = new StringBuilder(text.Length);
            using (var reader = new StringReader(text))
            {
                bool inFence = false;
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
                    {
                        inFence = !inFence;
                        continue;
                    }
                    if (!inFence) sb.Append(line).Append('\n');
                }
            }
            return sb.ToString();
        }

        // 命名约定：L<层>_<slug> 或 <卷标识>_index / naming convention used to recognise generated notes
        // 命名约定：<卷前缀>_L<层>_<名>（命名方案 2）、旧格式 L<层>_<名>、以及 <卷前缀>_index
        // naming: <volume>_L<level>_<name> (plan 2), the legacy L<level>_<name>, and <volume>_index
        internal static bool IsGeneratedNoteName(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            if (name.EndsWith("_index", StringComparison.OrdinalIgnoreCase)) return true;
            // 旧格式（批次 1-2）：L<数字>_ 开头，保留识别以便改名后清理旧文件
            // legacy format: starts with L<digit>_; still recognised so renamed files can be cleaned up
            if (name.Length > 3 && name[0] == 'L' && char.IsDigit(name[1]) && name[2] == '_') return true;
            // 新格式（命名方案 2）：任意位置出现 _L<数字>_
            // new format: _L<digit>_ anywhere in the name
            for (int i = 0; i + 3 < name.Length; i++)
            {
                if (name[i] == '_' && name[i + 1] == 'L' && char.IsDigit(name[i + 2]) && name[i + 3] == '_') return true;
            }
            return false;
        }

        // 抽出所有 [[...]] / extract every wiki link target
        private static List<string> ExtractLinks(string text)
        {
            var list = new List<string>();
            int i = 0;
            while (true)
            {
                int start = text.IndexOf("[[", i, StringComparison.Ordinal);
                if (start < 0) break;
                int end = text.IndexOf("]]", start + 2, StringComparison.Ordinal);
                if (end < 0) break;
                list.Add(text.Substring(start + 2, end - start - 2));
                i = end + 2;
            }
            return list;
        }

        // 规范化目标：去掉别名（| 之后）与标题锚点（# 之后）
        // normalize: drop the alias (after |) and any heading anchor (after #)
        private static string NormalizeTarget(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return string.Empty;
            string s = raw.Trim();
            int pipe = s.IndexOf('|');
            if (pipe >= 0) s = s.Substring(0, pipe);
            int hash = s.IndexOf('#');
            if (hash >= 0) s = s.Substring(0, hash);
            s = s.Trim();
            if (s.EndsWith(".md", StringComparison.OrdinalIgnoreCase)) s = s.Substring(0, s.Length - 3);
            return s;
        }
    }
}
