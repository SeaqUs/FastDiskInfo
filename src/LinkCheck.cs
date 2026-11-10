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

        internal bool Ok { get { return Dangling.Count == 0; } }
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

            // 收集所有笔记文件，建立「文件名 -> 路径」索引 / index every note file by file name
            var byName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var allFiles = new List<string>();
            foreach (string f in Directory.GetFiles(outRoot, "*.md", SearchOption.AllDirectories))
            {
                allFiles.Add(f);
                string name = Path.GetFileNameWithoutExtension(f);
                if (!byName.ContainsKey(name)) byName.Add(name, f);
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

            return result;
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
        internal static bool IsGeneratedNoteName(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            if (name.EndsWith("_index", StringComparison.OrdinalIgnoreCase)) return true;
            if (name.Length > 3 && name[0] == 'L' && char.IsDigit(name[1]) && name[2] == '_') return true;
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
