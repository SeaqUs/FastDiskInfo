// Rules.cs - 三态降级规则（FULL / SUMMARY / SKIP）
// Three-state degradation rules (FULL / SUMMARY / SKIP)
// 铁律 / hard rule:
//   黑名单只匹配「目录名」与「目录路径前缀」，绝不匹配文件名，也绝不用「全路径 contains」判定。
//   文件节点永不因黑名单降级；只有目录节点参与判定。
//   The blacklist matches directory names and directory path prefixes only. It never matches file names
//   and never uses a "full path contains" test. File nodes are never degraded; only directory nodes are judged.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace FastDiskInfo
{
    internal enum RenderMode
    {
        Full = 0,
        Summary = 1,
        Skip = 2
    }

    // 一条匹配器 / one matcher
    internal sealed class Matcher
    {
        internal string Kind = "prefix";   // prefix | dirname
        internal string Value = string.Empty;
        internal RenderMode Mode = RenderMode.Full;
        internal string Explain = string.Empty;   // 写进日志的说明 / text used in the log

        // 特异性：dirname 高于任何前缀；前缀越长越具体
        // specificity: dirname beats every prefix; longer prefixes are more specific
        internal int Specificity
        {
            get
            {
                if (Kind == "dirname") return 100000;
                return Value.Length;
            }
        }

        // 目录是否命中本匹配器 / whether a directory matches this matcher
        internal bool Matches(string fullPath, string dirName)
        {
            if (Kind == "dirname")
            {
                // 目录名精确匹配（大小写不敏感），不是 Contains
                // exact directory-name match (case-insensitive), never Contains
                return string.Equals(dirName, Value, StringComparison.OrdinalIgnoreCase);
            }
            return PathHasPrefix(fullPath, Value);
        }

        // 路径前缀匹配，且必须在分隔符边界上 / prefix match that must end on a separator boundary
        internal static bool PathHasPrefix(string path, string prefix)
        {
            if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(prefix)) return false;
            string p = TrimTrailingSeparator(path);
            string q = TrimTrailingSeparator(prefix);
            if (p.Length < q.Length) return false;
            if (!p.StartsWith(q, StringComparison.OrdinalIgnoreCase)) return false;
            if (p.Length == q.Length) return true;
            return p[q.Length] == '\\';
        }

        internal static string TrimTrailingSeparator(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            return s.TrimEnd('\\');
        }
    }

    // 规则集 / the rule set
    internal sealed class RuleSet
    {
        internal RenderMode DefaultMode = RenderMode.Full;
        internal readonly List<Matcher> Matchers = new List<Matcher>();
        internal string LoadedFrom = "(built-in)";
        internal readonly List<string> Warnings = new List<string>();

        // 命中后的判定结果 / the decision for one directory
        internal sealed class Decision
        {
            internal RenderMode Mode = RenderMode.Full;
            internal string RuleText = string.Empty;
        }

        // 判定一个目录 / decide the mode of one directory
        internal Decision Evaluate(string fullPath, string dirName)
        {
            Decision best = null;
            int bestSpec = -1;

            foreach (Matcher m in Matchers)
            {
                if (!m.Matches(fullPath, dirName)) continue;
                if (m.Specificity > bestSpec)
                {
                    bestSpec = m.Specificity;
                    best = new Decision();
                    best.Mode = m.Mode;
                    best.RuleText = m.Explain;
                }
            }

            if (best == null)
            {
                var d = new Decision();
                d.Mode = DefaultMode;
                d.RuleText = string.Empty;
                return d;
            }
            return best;
        }

        // ---- 载入 / loading ----
        // 搜索顺序：exe 同目录 rules.json → 环境变量 FASTDISKINFO_RULES → 内置默认
        // search order: rules.json beside the exe → FASTDISKINFO_RULES → built-in defaults
        internal static RuleSet Load(string exeDirectory)
        {
            var candidates = new List<string>();
            if (!string.IsNullOrEmpty(exeDirectory))
            {
                candidates.Add(Path.Combine(exeDirectory, "rules.json"));
                // 兼容仓库里的规则模板：构建时把它复制到 exe 同目录即可自动生效
                // also accept the repository template so copying it next to the exe is enough
                candidates.Add(Path.Combine(exeDirectory, "rules.default.json"));
            }
            string fromEnv = Environment.GetEnvironmentVariable("FASTDISKINFO_RULES");
            if (!string.IsNullOrEmpty(fromEnv)) candidates.Add(fromEnv);

            foreach (string candidate in candidates)
            {
                try
                {
                    if (File.Exists(candidate))
                    {
                        RuleSet rs = Parse(File.ReadAllText(candidate, Encoding.UTF8));
                        rs.LoadedFrom = candidate;
                        return rs;
                    }
                }
                catch (Exception ex)
                {
                    // 外部规则坏了不能静默：记警告并继续尝试下一个 / a broken external file must be reported, then keep looking
                    Console.Error.WriteLine("WARN 规则文件无法解析 / cannot parse rules file '" + candidate + "': " + ex.Message);
                }
            }

            RuleSet builtin = BuildBuiltIn();
            builtin.LoadedFrom = "(built-in defaults)";
            // 内置默认是「最后兜底」：它与 rules.default.json 的两处差别是 AppData 下的 Cache/Caches/Code Cache
            // 例外（内置不支持「前缀 + 目录名」的与组合），因此必须显式提醒，避免误以为是同一套规则。
            // the built-in defaults are a last resort: they differ from rules.default.json in the AppData
            // Cache/Caches/Code Cache exceptions (compound prefix+dirname matching is not modelled), so warn explicitly.
            builtin.Warnings.Add("使用内置默认规则，未加载 rules.default.json（AppData 下的 Cache/Caches/Code Cache 例外不生效）/ " +
                                 "built-in defaults in use, rules.default.json was not loaded (AppData cache exceptions do not apply)");
            Log.Warn("[rules] 未找到外部规则文件，回退内置默认 / no external rules file found, using built-in defaults");
            return builtin;
        }

        // 解析 JSON（手工解析，本项目不引第三方库）/ parse the JSON by hand, this project has no third party libraries
        internal static RuleSet Parse(string json)
        {
            var rs = new RuleSet();
            string defMode = Json.GetString(json, "defaultMode", "full");
            rs.DefaultMode = ParseMode(defMode);

            int pos = 0;
            while (true)
            {
                int i = json.IndexOf("\"match\"", pos, StringComparison.OrdinalIgnoreCase);
                if (i < 0) break;

                // 取这一条规则的范围：从所在对象 { 到匹配的 } / find the enclosing object bounds
                int objStart = json.LastIndexOf('{', i);
                int objEnd = FindMatchingBrace(json, objStart);
                if (objStart < 0 || objEnd < 0) break;
                string obj = json.Substring(objStart, objEnd - objStart + 1);

                string kind = Json.GetString(obj, "match", "prefix");
                string modeText = Json.GetString(obj, "mode", "full");
                RenderMode mode = ParseMode(modeText);

                var values = new List<string>();
                string single = Json.GetString(obj, "value", null);
                if (!string.IsNullOrEmpty(single)) values.Add(single);
                values.AddRange(Json.GetStringArray(obj, "values"));

                foreach (string v in values)
                {
                    var m = new Matcher();
                    m.Kind = kind;
                    m.Value = ExpandTokens(v);
                    m.Mode = mode;
                    m.Explain = kind + " " + m.Value;
                    rs.Matchers.Add(m);
                }

                // except 例外：单独成为高优先级匹配器 / except entries become their own high priority matchers
                foreach (string exceptObj in Json.GetObjects(obj, "except"))
                {
                    string ekind = Json.GetString(exceptObj, "match", "prefix");
                    string emode = Json.GetString(exceptObj, "mode", "skip");
                    var evalues = new List<string>();
                    string esingle = Json.GetString(exceptObj, "value", null);
                    if (!string.IsNullOrEmpty(esingle)) evalues.Add(esingle);
                    evalues.AddRange(Json.GetStringArray(exceptObj, "values"));
                    foreach (string ev in evalues)
                    {
                        var em = new Matcher();
                        em.Kind = ekind;
                        em.Value = ExpandTokens(ev);
                        em.Mode = ParseMode(emode);
                        em.Explain = ekind + " " + em.Value;
                        rs.Matchers.Add(em);
                    }
                }

                pos = objEnd + 1;
            }

            if (rs.Matchers.Count == 0) rs.Warnings.Add("规则文件里没有任何规则 / no rules parsed from the file");
            return rs;
        }

        // 取与 objStart 处 '{' 匹配的 '}' / find the matching closing brace
        private static int FindMatchingBrace(string json, int objStart)
        {
            if (objStart < 0 || objStart >= json.Length || json[objStart] != '{') return -1;
            int depth = 0;
            bool inString = false;
            for (int i = objStart; i < json.Length; i++)
            {
                char c = json[i];
                if (inString)
                {
                    if (c == '\\') { i++; continue; }
                    if (c == '"') inString = false;
                    continue;
                }
                if (c == '"') { inString = true; continue; }
                if (c == '{') depth++;
                else if (c == '}')
                {
                    depth--;
                    if (depth == 0) return i;
                }
            }
            return -1;
        }

        // 展开 %USERPROFILE% 与 ${USERPROFILE} 之类的占位 / expand %USERPROFILE% and ${USERPROFILE} style tokens
        internal static string ExpandTokens(string value)
        {
            if (string.IsNullOrEmpty(value)) return value;
            string s = value;
            s = s.Replace("%USERPROFILE%", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
            s = s.Replace("${USERPROFILE}", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
            return Matcher.TrimTrailingSeparator(s);
        }

        internal static RenderMode ParseMode(string text)
        {
            if (string.IsNullOrEmpty(text)) return RenderMode.Full;
            switch (text.Trim().ToLowerInvariant())
            {
                case "summary": return RenderMode.Summary;
                case "skip": return RenderMode.Skip;
                default: return RenderMode.Full;
            }
        }

        internal static string ModeName(RenderMode m)
        {
            switch (m)
            {
                case RenderMode.Summary: return "SUMMARY";
                case RenderMode.Skip: return "SKIP";
                default: return "FULL";
            }
        }

        // 内置默认规则（与 rules.default.json 保持一致的兜底）/ built-in defaults, mirroring rules.default.json
        internal static RuleSet BuildBuiltIn()
        {
            var rs = new RuleSet();
            rs.DefaultMode = RenderMode.Full;

            AddPrefix(rs, @"C:\Windows", RenderMode.Summary);
            AddPrefix(rs, @"C:\Windows\WinSxS", RenderMode.Skip);
            AddPrefix(rs, @"C:\Windows\Installer", RenderMode.Skip);
            AddPrefix(rs, @"C:\Program Files", RenderMode.Summary);
            AddPrefix(rs, @"C:\Program Files (x86)", RenderMode.Summary);
            AddPrefix(rs, @"C:\ProgramData", RenderMode.Summary);
            AddPrefix(rs, @"C:\$Recycle.Bin", RenderMode.Skip);
            AddPrefix(rs, @"C:\System Volume Information", RenderMode.Skip);
            AddPrefix(rs, @"C:\Recovery", RenderMode.Skip);
            // 用户目录一律用运行时的当前用户目录拼出来，绝不写死某个用户名：
            // 开源版的规则必须对任何账号都成立，写死用户名等于对别人完全失效。
            // the user directories are built from the current user profile at runtime and never hard code a user name:
            // the open source rules must hold for any account, and a hard coded name would simply not match for anyone else.
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrEmpty(profile))
            {
                // 取不到用户目录时退到公共桌面目录的上一级（即公共用户目录），它同样不含任何本机用户名
                // when the user profile is unavailable fall back to the parent of the public desktop directory, which
                // names no local user either
                try { profile = Path.GetDirectoryName(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory)); }
                catch { profile = null; }
            }

            if (!string.IsNullOrEmpty(profile))
            {
                AddPrefix(rs, Path.Combine(profile, "AppData"), RenderMode.Summary);
                AddPrefix(rs, Path.Combine(profile, @"AppData\Local\Temp"), RenderMode.Skip);
                AddPrefix(rs, Path.Combine(profile, "Documents"), RenderMode.Full);
                AddPrefix(rs, Path.Combine(profile, "Desktop"), RenderMode.Full);
                AddPrefix(rs, Path.Combine(profile, "Downloads"), RenderMode.Full);
                AddPrefix(rs, Path.Combine(profile, "Pictures"), RenderMode.Full);
                AddPrefix(rs, Path.Combine(profile, "Videos"), RenderMode.Full);
                AddPrefix(rs, Path.Combine(profile, "Music"), RenderMode.Full);
            }

            string[] dirnames = new string[]
            {
                "Cache", "Caches", "cache", "temp", "tmp", "logs",
                "node_modules", "__pycache__", ".venv", "bin", "obj", ".git"
            };
            foreach (string dn in dirnames) AddDirname(rs, dn, RenderMode.Summary);

            return rs;
        }

        private static void AddPrefix(RuleSet rs, string value, RenderMode mode)
        {
            var m = new Matcher();
            m.Kind = "prefix";
            m.Value = Matcher.TrimTrailingSeparator(value);
            m.Mode = mode;
            m.Explain = "prefix " + m.Value;
            rs.Matchers.Add(m);
        }

        private static void AddDirname(RuleSet rs, string value, RenderMode mode)
        {
            var m = new Matcher();
            m.Kind = "dirname";
            m.Value = value;
            m.Mode = mode;
            m.Explain = "dirname " + value;
            rs.Matchers.Add(m);
        }
    }
}
