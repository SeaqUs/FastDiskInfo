// ConfigWizard.cs - 控制台配置向导 / console configuration wizard
// 为什么需要它 / why this exists:
//   常驻盘配置的数据层已经在 Config.cs 里落地，但管理员定死「首次运行必须由用户手动勾选哪些盘常驻」，
//   所以必须有一个真正可用的交互入口。本文件是形态 B（控制台向导）：纯函数层负责渲染与解析，不碰任何 IO，
//   可以脱离控制台被 --selftest 直接断言；Run 才负责读写控制台与配置文件。
//   The configuration data layer already lives in Config.cs, but the administrator fixed the rule that the user has to
//   opt in to the persistent volumes by hand on first run, so a real interactive entry point is required. This file is
//   form B (the console wizard): the pure layer renders and parses without any IO so --selftest can assert on it, while
//   Run alone talks to the console and to the configuration file.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace FastDiskInfo
{
    // 供 UI 渲染的一行 / one row rendered by the UI
    internal sealed class VolumeRow
    {
        // 8 位十六进制卷序列号（身份主键）；取不到时为空串 / volume serial (the identity key), empty when unavailable
        public string Serial = string.Empty;
        // 卷标，仅显示 / volume label, display only
        public string Label = string.Empty;
        // 盘符，形如 "C:"；离线且从未见过时可能为空 / drive letter such as "C:", may be empty when never seen
        public string Letter = string.Empty;
        // Fixed / Removable / Network / same names as DriveInfo.DriveType
        public string DriveType = string.Empty;
        // 当前是否在线（DriveInfo.IsReady 为真时才算）/ whether the volume is online right now
        public bool Online;
        // 配置里是否已勾选 / whether the configuration already lists it
        public bool IsPersistent;
        // 容量文本，如 "465.8 GB"；离线卷留空 / size text such as "465.8 GB", empty for offline volumes
        public string SizeText = string.Empty;
    }

    // 控制台抽象：生产用真实控制台，自检用脚本化控制台，这样交互流程本身也能被断言
    // console abstraction: the real console in production and a scripted one in the self test, so the interactive flow
    // itself can be asserted instead of being taken on trust
    internal interface IWizardConsole
    {
        void Write(string text);
        void WriteLine(string text);
        void WriteError(string text);
        string ReadLine();
    }

    internal static class ConfigWizard
    {
        // 输入重试上限：连续非法输入达到这个次数就放弃 / how many invalid inputs in a row are tolerated
        private const int MaxInputAttempts = 3;

        // 测试钩子：自检注入假卷列表，避免依赖真实磁盘 / test hook: the self test injects fake rows instead of using a real disk
        internal static List<VolumeRow> RowsOverride;

        // ---- 纯函数层（不得做任何 IO，自检直接断言）/ pure layer, no IO at all, asserted by the self test ----

        // 渲染盘列表：序号、盘符、类型、容量、状态、是否已常驻、卷标、序列号
        // render the volume list: index, drive letter, type, capacity, state, persistent flag, label and serial
        internal static string RenderList(IList<VolumeRow> rows)
        {
            var sb = new StringBuilder();
            sb.AppendLine("当前卷列表 / current volumes:");
            if (rows == null || rows.Count == 0)
            {
                sb.AppendLine("  (没有可显示的卷 / no volume to show)");
                return sb.ToString();
            }

            string[] head = new string[] { "序号", "盘符", "类型", "容量", "状态", "常驻", "卷标", "序列号" };
            var body = new List<string[]>();
            for (int i = 0; i < rows.Count; i++)
            {
                VolumeRow r = rows[i];
                string letter = r == null || string.IsNullOrEmpty(r.Letter) ? "?" : r.Letter;
                string type = r == null || string.IsNullOrEmpty(r.DriveType) ? "?" : r.DriveType;
                string size = r == null || string.IsNullOrEmpty(r.SizeText) ? "--" : r.SizeText;
                bool online = r != null && r.Online;
                bool persistent = r != null && r.IsPersistent;
                // 网盘在「常驻」列显式标注不支持，避免用户以为可以选它（2026-11-26 规则：网盘禁止常驻）
                // network rows say "not supported" in the persistent column so nobody expects to select them
                bool network = r != null && ConfigStore.IsNetworkType(r.DriveType);
                string label = r == null || string.IsNullOrEmpty(r.Label) ? "(无卷标)" : r.Label;
                string serial = r == null || string.IsNullOrEmpty(r.Serial) ? "(无序列号)" : r.Serial;
                body.Add(new string[]
                {
                    "[" + (i + 1).ToString(CultureInfo.InvariantCulture) + "]",
                    letter,
                    type,
                    size,
                    online ? "在线" : "离线",
                    network ? "[网盘不常驻]" : (persistent ? "[已常驻]" : ""),
                    label,
                    serial,
                });
            }

            // 每列宽度取表头与各行的最大显示宽度（中文字符按两列计）
            // every column is as wide as its widest cell, with wide (CJK) characters counting as two columns
            var widths = new int[head.Length];
            for (int c = 0; c < head.Length; c++) widths[c] = DisplayWidth(head[c]);
            foreach (string[] cells in body)
            {
                for (int c = 0; c < head.Length; c++)
                {
                    int w = DisplayWidth(cells[c]);
                    if (w > widths[c]) widths[c] = w;
                }
            }

            AppendRow(sb, head, widths);
            foreach (string[] cells in body) AppendRow(sb, cells, widths);
            return sb.ToString();
        }

        // 解析用户输入 -> 选中的 serial 列表；支持 "1,3,5" / "1-3" / "all" / "none" / 空串
        // parse the user input into the selected serial list; supports "1,3,5", "1-3", "all", "none" and the empty string
        internal static bool TryParseSelection(string input, IList<VolumeRow> rows,
                                               out List<string> serials, out string error)
        {
            serials = new List<string>();
            error = null;
            int rowCount = rows == null ? 0 : rows.Count;

            // 空输入等于「没有常驻盘」，这是合法结果而不是错误 / an empty input means "no persistent volume", a valid result
            if (input == null) return true;
            string s = input.Trim();
            if (s.Length == 0) return true;

            if (string.Equals(s, "none", StringComparison.OrdinalIgnoreCase)) return true;
            if (string.Equals(s, "all", StringComparison.OrdinalIgnoreCase))
            {
                for (int i = 0; i < rowCount; i++)
                {
                    VolumeRow r = rows[i];
                    if (r == null || string.IsNullOrEmpty(r.Serial))
                    {
                        error = "第 " + (i + 1).ToString(CultureInfo.InvariantCulture) +
                                " 行取不到卷序列号，无法设为常驻；请改用序号排除它 / row " +
                                (i + 1).ToString(CultureInfo.InvariantCulture) +
                                " has no volume serial and cannot be persistent; list the numbers you want instead";
                        serials = new List<string>();
                        return false;
                    }
                    serials.Add(r.Serial);
                }
                return true;
            }

            // 英文逗号、中文逗号、分号都当作分隔符；空项视为错误（例如 "1,,2"）
            // the ASCII comma, the full width comma and the semicolon all separate entries; an empty entry is an error
            string[] parts = s.Split(new char[] { ',', '，', ';', '；' });
            var picked = new List<int>();
            var seen = new HashSet<int>();
            foreach (string rawPart in parts)
            {
                string t = rawPart.Trim();
                if (t.Length == 0)
                {
                    error = "输入里有空白项（例如 1,,2）/ the input contains an empty entry such as 1,,2";
                    return false;
                }

                int from;
                int to;
                int dash = t.IndexOf('-');
                if (dash > 0)
                {
                    string left = t.Substring(0, dash).Trim();
                    string right = t.Substring(dash + 1).Trim();
                    if (right.IndexOf('-') >= 0)
                    {
                        error = "范围格式不正确: " + t + " / bad range: " + t;
                        return false;
                    }
                    if (!int.TryParse(left, NumberStyles.Integer, CultureInfo.InvariantCulture, out from) ||
                        !int.TryParse(right, NumberStyles.Integer, CultureInfo.InvariantCulture, out to))
                    {
                        error = "范围格式不正确: " + t + " / bad range: " + t;
                        return false;
                    }
                }
                else
                {
                    if (!int.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out from))
                    {
                        error = "无法识别的序号: " + t + " / unrecognised number: " + t;
                        return false;
                    }
                    to = from;
                }

                if (from > to)
                {
                    error = "范围起点大于终点: " + t + " / the range starts after it ends: " + t;
                    return false;
                }
                for (int k = from; k <= to; k++)
                {
                    if (k < 1 || k > rowCount)
                    {
                        error = "序号越界: " + k.ToString(CultureInfo.InvariantCulture) +
                                "（合法范围 1.." + rowCount.ToString(CultureInfo.InvariantCulture) + "）" +
                                " / out of range, valid numbers are 1.." + rowCount.ToString(CultureInfo.InvariantCulture);
                        serials = new List<string>();
                        return false;
                    }
                    if (seen.Add(k)) picked.Add(k);   // 重复输入只算一次 / a repeated number counts once
                }
            }

            foreach (int k in picked)
            {
                VolumeRow r = rows[k - 1];
                if (r == null || string.IsNullOrEmpty(r.Serial))
                {
                    error = "第 " + k.ToString(CultureInfo.InvariantCulture) +
                            " 行取不到卷序列号，无法设为常驻 / row " + k.ToString(CultureInfo.InvariantCulture) +
                            " has no volume serial and cannot be persistent";
                    serials = new List<string>();
                    return false;
                }
                serials.Add(r.Serial);
            }
            return true;
        }

        // 渲染「变更预览」：新增哪些、移除哪些、保持不变哪些 / render the change preview: added, removed and kept
        internal static string RenderDiff(IList<VolumeRow> rows, IList<string> selected)
        {
            var sb = new StringBuilder();
            sb.AppendLine("变更预览 / change preview:");
            if (rows == null || rows.Count == 0)
            {
                sb.AppendLine("  (没有可比较的卷 / nothing to compare)");
                return sb.ToString();
            }

            var want = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (selected != null)
            {
                foreach (string one in selected)
                {
                    if (!string.IsNullOrEmpty(one)) want.Add(one.Trim());
                }
            }

            var added = new List<string>();
            var removed = new List<string>();
            var kept = new List<string>();
            for (int i = 0; i < rows.Count; i++)
            {
                VolumeRow r = rows[i];
                if (r == null || string.IsNullOrEmpty(r.Serial)) continue;
                bool isSelected = want.Contains(r.Serial.Trim());
                bool wasSelected = r.IsPersistent;
                string line = "    " + (isSelected ? "+ " : "- ") + DescribeRow(i + 1, r, isSelected);
                if (isSelected && !wasSelected) added.Add(line);
                else if (!isSelected && wasSelected) removed.Add(line);
                else if (isSelected && wasSelected) kept.Add("    = " + DescribeRow(i + 1, r, true));
            }

            if (added.Count == 0 && removed.Count == 0 && kept.Count == 0)
            {
                sb.AppendLine("  (没有任何行 / no row at all)");
                return sb.ToString();
            }

            AppendGroup(sb, "新增 / add", added);
            AppendGroup(sb, "移除 / remove", removed);
            AppendGroup(sb, "保持不变 / keep", kept);
            if (added.Count == 0 && removed.Count == 0)
            {
                sb.AppendLine("  说明 / note: 与当前配置完全一致，写入不会改变任何内容 / identical to the current file, saving changes nothing");
            }
            return sb.ToString();
        }

        // 把选择应用到配置对象（不落盘）/ apply the selection to the configuration object, no IO
        internal static void Apply(VolumeConfig cfg, IList<VolumeRow> rows, IList<string> selected)
        {
            if (cfg == null || rows == null) return;

            var want = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (selected != null)
            {
                foreach (string one in selected)
                {
                    if (!string.IsNullOrEmpty(one)) want.Add(one.Trim());
                }
            }

            // 先移除不再勾选的行：已离线且被取消的常驻盘必须能从这里删掉
            // remove the rows that are no longer selected first, so an offline persistent volume can be dropped here
            for (int i = 0; i < rows.Count; i++)
            {
                VolumeRow r = rows[i];
                if (r == null || string.IsNullOrEmpty(r.Serial)) continue;
                if (want.Contains(r.Serial.Trim())) continue;
                cfg.Remove(r.Serial);
            }

            // 再新增新勾选的行；已勾选的行一律不碰，保证不产生重复、也不改写 AddedAt（幂等）
            // then add the newly selected rows; a row that is already listed is never touched, so there is no duplicate
            // entry and AddedAt is never rewritten, which makes Apply idempotent
            for (int i = 0; i < rows.Count; i++)
            {
                VolumeRow r = rows[i];
                if (r == null || string.IsNullOrEmpty(r.Serial)) continue;
                if (!want.Contains(r.Serial.Trim())) continue;
                if (cfg.IsPersistent(r.Serial)) continue;
                // 网盘不支持常驻：即使被输入选中也直接跳过（2026-11-26 规则）
                // network volumes cannot be persistent: skip them even when the input selected them
                if (ConfigStore.IsNetworkType(r.DriveType)) continue;

                var v = new PersistentVolume();
                v.Serial = r.Serial;
                v.Label = r.Label ?? string.Empty;
                v.Letter = r.Letter ?? string.Empty;
                v.DriveType = r.DriveType ?? string.Empty;
                cfg.Add(v);   // Add 负责补 AddedAt / Add fills AddedAt in
            }
        }

        // ---- 交互层（会读写控制台与文件）/ interactive layer, talks to the console and to the configuration file ----

        // 枚举当前可见的卷，并把「配置里有但当前不在线」的常驻盘也列进来（标离线，便于用户移除）
        // enumerate the visible volumes and append the persistent ones that are offline right now (marked offline so the
        // user can still remove them)
        internal static List<VolumeRow> BuildRows(VolumeConfig cfg)
        {
            var rows = new List<VolumeRow>();
            DriveInfo[] drives;
            try { drives = DriveInfo.GetDrives(); }
            catch { drives = new DriveInfo[0]; }

            foreach (DriveInfo di in drives)
            {
                if (di == null) continue;
                try { if (!di.IsReady) continue; }
                catch { continue; }

                DriveType dt;
                try { dt = di.DriveType; }
                catch { continue; }
                if (dt != DriveType.Fixed && dt != DriveType.Removable && dt != DriveType.Network) continue;

                var row = new VolumeRow();
                try { row.Letter = di.Name.Length >= 2 ? di.Name.Substring(0, 2) : di.Name; }
                catch { row.Letter = string.Empty; }
                row.DriveType = dt.ToString();
                row.Online = true;
                try { row.Label = di.VolumeLabel ?? string.Empty; }
                catch { row.Label = string.Empty; }
                try { row.SizeText = FormatSize(di.TotalSize); }
                catch { row.SizeText = string.Empty; }

                // 序列号是身份主键，取不到就留空：空序列号的行不能被勾选（Add 也会拒绝）
                // the serial is the identity key; when it cannot be read the row keeps an empty serial and cannot be
                // selected at all (Add refuses an empty serial too)
                string serial = string.Empty;
                try { serial = VolumeIdentity.Serial8(row.Letter); }
                catch { serial = string.Empty; }
                if (string.Equals(serial, VolumeIdentity.NoSerial, StringComparison.OrdinalIgnoreCase)) serial = string.Empty;
                row.Serial = serial ?? string.Empty;
                row.IsPersistent = cfg != null && !string.IsNullOrEmpty(row.Serial) && cfg.IsPersistent(row.Serial);
                rows.Add(row);
            }

            if (cfg != null)
            {
                for (int i = 0; i < cfg.PersistentVolumes.Count; i++)
                {
                    PersistentVolume pv = cfg.PersistentVolumes[i];
                    if (pv == null || string.IsNullOrEmpty(pv.Serial)) continue;

                    bool online = false;
                    for (int k = 0; k < rows.Count; k++)
                    {
                        if (rows[k] != null && string.Equals(rows[k].Serial, pv.Serial, StringComparison.OrdinalIgnoreCase))
                        {
                            online = true;
                            break;
                        }
                    }
                    if (online) continue;

                    var row = new VolumeRow();
                    row.Serial = pv.Serial;
                    row.Label = pv.Label ?? string.Empty;
                    row.Letter = pv.Letter ?? string.Empty;
                    row.DriveType = pv.DriveType ?? string.Empty;
                    row.Online = false;
                    row.IsPersistent = true;
                    row.SizeText = string.Empty;
                    rows.Add(row);
                }
            }
            return rows;
        }

        // 交互主流程：非交互环境直接拒绝，绝不尝试读输入
        // the interactive main flow: a non-interactive environment is refused outright and input is never read
        internal static int Run(Options opt)
        {
            return RunCore(opt, new RealWizardConsole(), ConfigStore.IsInteractive());
        }

        // 可注入控制台的主流程：自检用脚本化控制台把它整条链路跑一遍，生产用真实控制台
        // the main flow with an injectable console: the self test drives the whole chain through a scripted console and
        // production uses the real one
        internal static int RunCore(Options opt, IWizardConsole console, bool interactive)
        {
            if (console == null) console = new RealWizardConsole();

            // 非交互环境绝不进入向导：连一行输入都不许读 / a non-interactive environment never enters the wizard
            if (!interactive)
            {
                console.WriteError("此模式需要交互式控制台 / this mode needs an interactive console");
                Log.Warn("[wizard] 非交互环境，拒绝进入向导 / non-interactive environment, the wizard refuses to start");
                return 64;
            }
            if (opt == null) opt = new Options();

            // 显式给了 --config 就用它，否则用默认的 <out>\config.json
            // honour an explicit --config, otherwise use the default <out>\config.json
            string path = string.IsNullOrEmpty(opt.ConfigPath) ? ConfigStore.DefaultPath(opt.OutRoot) : opt.ConfigPath;
            VolumeConfig cfg = ConfigStore.Load(path);
            if (cfg == null) cfg = new VolumeConfig();   // null 等于首次运行 / null means first run

            List<VolumeRow> rows = RowsOverride ?? BuildRows(cfg);
            console.WriteLine(RenderList(rows));
            console.WriteLine("配置路径 / configuration file: " + path);
            if (rows.Count == 0)
            {
                console.WriteLine("没有枚举到任何可配置的卷，未做任何修改 / no configurable volume was found, nothing changed");
                return 0;
            }

            // 首次运行没有任何预勾选、也没有默认全选；空选择是合法结果（表示没有常驻盘）
            // on first run nothing is pre-ticked and nothing is selected by default; an empty choice is valid and means
            // that there is no persistent volume at all
            console.WriteLine("请输入要设为常驻的序号 / enter the numbers to keep as persistent volumes:");
            console.WriteLine("  逗号分隔或范围 / comma separated or a range: 1,3  /  1-3");
            console.WriteLine("  全部 / all: all      什么都不选 / select nothing: none 或者直接回车 (empty line)");

            List<string> selected = null;
            string error = null;
            for (int attempt = 1; attempt <= MaxInputAttempts; attempt++)
            {
                console.Write("> ");
                string line = console.ReadLine();
                if (line == null)
                {
                    // 输入流被关闭：按取消处理，绝不写盘 / the input stream closed: treat it as a cancel and never write
                    console.WriteLine("输入已结束，未做任何修改 / the input ended, nothing changed");
                    return 0;
                }

                if (TryParseSelection(line, rows, out selected, out error)) break;
                selected = null;
                console.WriteLine("输入无效 / invalid input: " + (error ?? "无法解析 / cannot parse"));
                if (attempt >= MaxInputAttempts)
                {
                    console.WriteError("连续 " + MaxInputAttempts.ToString(CultureInfo.InvariantCulture) +
                                       " 次输入无效，退出且未写盘 / three invalid inputs in a row, exiting without saving");
                    Log.Error("[wizard] 连续非法输入，放弃 / giving up after repeated invalid input");
                    return 2;
                }
                console.WriteLine("请重新输入 / please try again:");
            }
            if (selected == null) return 2;

            console.WriteLine(RenderDiff(rows, selected));
            console.Write("确认写入配置？输入 Y 确认，其它任意键取消 / write this configuration? type Y to confirm, any other key cancels: ");
            string answer = console.ReadLine();
            if (answer == null || !string.Equals(answer.Trim(), "Y", StringComparison.OrdinalIgnoreCase))
            {
                console.WriteLine("已取消，未写入任何改动 / cancelled, nothing was written");
                Log.Info("[wizard] 用户取消，未写盘 / the user cancelled, nothing written");
                return 0;
            }

            Apply(cfg, rows, selected);
            try
            {
                ConfigStore.Save(path, cfg);
            }
            catch (Exception ex)
            {
                console.WriteError("保存配置失败 / cannot save the configuration: " + ex.GetType().Name + ": " + ex.Message);
                Log.Error("[wizard] 保存配置失败 / cannot save the configuration: " + ex.GetType().Name + ": " + ex.Message);
                return 2;
            }

            console.WriteLine("已保存 / saved: " + path);
            console.WriteLine("最终常驻盘清单 / final persistent volume list:");
            if (cfg.PersistentVolumes.Count == 0)
            {
                console.WriteLine("  (空 / empty: 没有常驻盘, no persistent volume)");
            }
            else
            {
                for (int i = 0; i < cfg.PersistentVolumes.Count; i++)
                {
                    PersistentVolume pv = cfg.PersistentVolumes[i];
                    if (pv == null) continue;
                    console.WriteLine("  [" + (i + 1).ToString(CultureInfo.InvariantCulture) + "] serial=" + pv.Serial +
                                      " label='" + pv.Label + "' letter='" + pv.Letter + "' type=" + pv.DriveType +
                                      " addedAt=" + pv.AddedAt);
                }
            }
            Log.Info("[wizard] 已保存配置，常驻盘 " + cfg.PersistentVolumes.Count.ToString(CultureInfo.InvariantCulture) +
                     " 块 / configuration saved with " + cfg.PersistentVolumes.Count.ToString(CultureInfo.InvariantCulture) +
                     " persistent volume(s): " + path);
            return 0;
        }

        // ---- 内部辅助 / internal helpers ----

        // 真实控制台：把读写直接交给 Console / the real console, delegating straight to Console
        private sealed class RealWizardConsole : IWizardConsole
        {
            public void Write(string text)
            {
                try { Console.Write(text); } catch { }
            }

            public void WriteLine(string text)
            {
                try { Console.WriteLine(text); } catch { }
            }

            public void WriteError(string text)
            {
                try { Console.Error.WriteLine(text); } catch { }
            }

            public string ReadLine()
            {
                try { return Console.ReadLine(); }
                catch { return null; }
            }
        }

        // 一行文本用于预览 / one row rendered as text for the preview
        private static string DescribeRow(int index, VolumeRow r, bool selected)
        {
            string label = string.IsNullOrEmpty(r.Label) ? "(无卷标)" : r.Label;
            string letter = string.IsNullOrEmpty(r.Letter) ? "?" : r.Letter;
            string state = r.Online ? string.Empty : " 离线/offline";
            return "[" + index.ToString(CultureInfo.InvariantCulture) + "] " + letter + " '" + label + "' (" + r.Serial + ")" + state;
        }

        private static void AppendGroup(StringBuilder sb, string title, List<string> lines)
        {
            if (lines == null || lines.Count == 0) return;
            sb.AppendLine("  " + title + " (" + lines.Count.ToString(CultureInfo.InvariantCulture) + ")");
            foreach (string one in lines) sb.AppendLine(one);
        }

        // 容量文本：GB / MB / KB，一位小数；0 或取不到返回空串
        // size text in GB, MB or KB with one decimal; an unknown or zero size renders as the empty string
        private static string FormatSize(long bytes)
        {
            if (bytes <= 0) return string.Empty;
            double gb = bytes / 1073741824.0;
            if (gb >= 1.0) return gb.ToString("F1", CultureInfo.InvariantCulture) + " GB";
            double mb = bytes / 1048576.0;
            if (mb >= 1.0) return mb.ToString("F1", CultureInfo.InvariantCulture) + " MB";
            return (bytes / 1024.0).ToString("F1", CultureInfo.InvariantCulture) + " KB";
        }

        // 显示宽度：中日韩字符占两列，其余占一列 / display width, wide (CJK) characters take two columns
        private static int DisplayWidth(string s)
        {
            if (string.IsNullOrEmpty(s)) return 0;
            int w = 0;
            foreach (char c in s) w += (c > 0x2E80) ? 2 : 1;
            return w;
        }

        private static void AppendRow(StringBuilder sb, string[] cells, int[] widths)
        {
            sb.Append("  ");
            for (int c = 0; c < cells.Length; c++)
            {
                string text = cells[c] ?? string.Empty;
                sb.Append(text);
                if (c < cells.Length - 1)
                {
                    int pad = widths[c] - DisplayWidth(text);
                    sb.Append(' ', pad > 0 ? pad : 1);
                    sb.Append(' ');
                }
            }
            sb.AppendLine();
        }
    }
}
