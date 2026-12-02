// PortableIndex.cs - 盘内索引的读侧：检测 + 信任闸 + 报告 + 基线（阶段 3a，绝不写盘）
// PortableIndex.cs - the read side of the on-volume index: detection, trust gate, report and baseline (stage 3a, never writes)
// 规格来源 / spec: C:\DeepSeekHarness\qq-bridge\state\agents\fdi-portable-index-design.md
// 本文件只读：所有代码路径都只做 File.Exists / Directory.Exists / 只读文件流；写入盘内索引是 3b 的事。
// This file is read-only by construction: every path here only calls File.Exists, Directory.Exists and opens read-only
// streams. Writing the on-volume index is 3b's job.
// 为什么要有信任闸 / why the trust gate exists:
//   盘内索引是跟着磁盘到处走的文件，随时可能来自另一台机器、另一次格式化、或者被别的程序改过。用它当增量基线意味着
//   「相信它说的哪些目录已经扫完」，一旦信错，产出的索引就会缺目录且看不出来。所以先验四件事：格式版本、卷指纹、
//   文件 SHA-256、条目数；任一不符就回落全量扫描，并把原因写进报告（不可信不等于损坏：一个字节都不删不改）。
//   The on-volume index travels with the disk: it may come from another machine, another formatting, or have been edited
//   by something else. Using it as an incremental baseline means believing its claim about which directories are done, and
//   a wrong belief produces an index that is silently missing directories. Four things are therefore verified first:
//   format version, volume fingerprint, file SHA-256 and entry count. Any mismatch falls back to a full scan and the
//   reason is reported. Untrusted is not the same as damaged: nothing is deleted or modified here.
using System;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace FastDiskInfo
{
    // 期望的卷身份：由调用方给（真实驱动盘用 FromDrive，自检里的临时「假卷」直接填字段）
    // the expected volume identity: supplied by the caller (FromDrive for a real drive, or filled in directly by the
    // self test for a temporary fake volume)
    internal sealed class PortableIndexExpectation
    {
        internal string Serial = string.Empty;
        internal string Label = string.Empty;
        internal string FileSystem = string.Empty;
        internal long TotalSize;
        // 指纹由上面四个字段拼成；调用方也可以直接给（自检会这么干）
        // the fingerprint is composed from the four fields above, or supplied directly (which the self test does)
        internal string Fingerprint = string.Empty;

        // 指纹版本号：将来若改口径就换 p2，旧值自然判「不可信」而不是误判「同一块盘」
        // fingerprint revision: a future change of the recipe bumps this to p2, so old values read as untrusted instead of
        // being mistaken for the same disk
        internal const string FingerprintPrefix = "p1";

        internal static string BuildFingerprint(string serial, string label, string fileSystem, long totalSize)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0}|{1}|{2}|{3}|{4}",
                FingerprintPrefix, serial ?? string.Empty, label ?? string.Empty, fileSystem ?? string.Empty, totalSize);
        }

        internal string ResolveFingerprint()
        {
            if (!string.IsNullOrEmpty(Fingerprint)) return Fingerprint;
            return BuildFingerprint(Serial, Label, FileSystem, TotalSize);
        }

        // 从盘符取真实卷身份 / build the expectation from a real drive letter
        // 序列号走 VolumeIdentity.Serial8，因此 FakeSerial 测试钩子在这里同样生效（与其它用例保持同一口径）
        // the serial comes from VolumeIdentity.Serial8, so the FakeSerial test hook applies here as well, keeping this
        // consistent with every other case
        internal static PortableIndexExpectation FromDrive(string drive)
        {
            var e = new PortableIndexExpectation();
            string letter = VolumeIdentity.Letter(drive);
            e.Serial = VolumeIdentity.Serial8(drive);
            try
            {
                var di = new DriveInfo(letter);
                e.Label = di.VolumeLabel ?? string.Empty;
                e.FileSystem = di.DriveFormat ?? string.Empty;
                e.TotalSize = di.TotalSize;
            }
            catch
            {
                // 取不到卷信息时留空：空指纹一律判「不可信」，宁可多扫一次也不要用空身份跳过
                // volume info unavailable leaves the fields empty: an empty fingerprint is always untrusted, a rescan is
                // cheaper than skipping a volume on an empty identity
                e.Label = string.Empty;
                e.FileSystem = string.Empty;
                e.TotalSize = 0;
            }
            return e;
        }
    }

    // 检测结果（也就是要写进状态文件的那个 portableIndex 块）
    // the detection result, which is exactly the portableIndex block that goes into the state file
    internal sealed class PortableIndexReport
    {
        internal bool Found;
        internal bool Trusted;
        // 原因码是给人看也给程序判的：no-index / manifest-missing / manifest-invalid / format-version / fingerprint /
        // inventory-missing / sha256 / entry-count / state-missing / state-invalid / notes-missing / trusted
        // the reason code is both human readable and machine checkable; see the list above
        internal string ReasonCode = "no-index";
        internal string Reason = string.Empty;
        internal long Entries;
        internal long Notes;
        internal string BuiltAt = string.Empty;
        internal string ToolVersion = string.Empty;
        internal string Dir = string.Empty;
        internal string Fingerprint = string.Empty;
        internal string Machine = string.Empty;
        // 解析出来供 3b 直接用的路径（不可信时也填，便于日志与人工排查；绝不用它们做写入）
        // the paths are filled in even when the index is untrusted, purely for logging and human inspection; they are
        // never used for writing
        internal string InventoryPath = string.Empty;
        internal string StatePath = string.Empty;
        internal string NotesDir = string.Empty;
        // ---- 阶段 3b-2：本轮是否把这份盘内索引当成了增量基线 ----
        // ---- stage 3b-2: whether this run used the on-volume index as an incremental baseline ----
        internal bool UsedAsBaseline;
        internal string BaselineSource = string.Empty;
        internal string BaselineBuiltAt = string.Empty;
        internal long BaselineDirs;
        internal long BaselineEntries;
        internal string BaselineReason = string.Empty;

        // 序列化成状态文件里的那一块（缩进由调用方给，便于嵌进现有 JSON）
        // serializes into the block that lives inside the state file; the caller supplies the indentation
        internal string ToJson(string indent)
        {
            if (indent == null) indent = string.Empty;
            string inner = indent + "  ";
            var sb = new StringBuilder();
            sb.Append(indent).Append("\"portableIndex\": {\n");
            sb.Append(inner).Append("\"found\": ").Append(Found ? "true" : "false").Append(",\n");
            sb.Append(inner).Append("\"trusted\": ").Append(Trusted ? "true" : "false").Append(",\n");
            sb.Append(inner).Append("\"reasonCode\": ").Append(Json.Quote(ReasonCode)).Append(",\n");
            sb.Append(inner).Append("\"reason\": ").Append(Json.Quote(Reason)).Append(",\n");
            sb.Append(inner).Append("\"entries\": ").Append(Entries.ToString(CultureInfo.InvariantCulture)).Append(",\n");
            sb.Append(inner).Append("\"notes\": ").Append(Notes.ToString(CultureInfo.InvariantCulture)).Append(",\n");
            sb.Append(inner).Append("\"builtAt\": ").Append(Json.Quote(BuiltAt)).Append(",\n");
            sb.Append(inner).Append("\"toolVersion\": ").Append(Json.Quote(ToolVersion)).Append(",\n");
            sb.Append(inner).Append("\"fingerprint\": ").Append(Json.Quote(Fingerprint)).Append(",\n");
            sb.Append(inner).Append("\"machine\": ").Append(Json.Quote(Machine)).Append(",\n");
            // 基线采纳信息（3b-2）：usedAsBaseline 是硬证据，其余是「从哪来、什么时候建的、采纳了多少」
            // the baseline adoption block (3b-2): usedAsBaseline is the hard evidence, the rest records where the baseline came
            // from, when it was built and how much was adopted
            sb.Append(inner).Append("\"usedAsBaseline\": ").Append(UsedAsBaseline ? "true" : "false").Append(",\n");
            sb.Append(inner).Append("\"baselineSource\": ").Append(Json.Quote(BaselineSource)).Append(",\n");
            sb.Append(inner).Append("\"baselineBuiltAt\": ").Append(Json.Quote(BaselineBuiltAt)).Append(",\n");
            sb.Append(inner).Append("\"baselineDirs\": ").Append(BaselineDirs.ToString(CultureInfo.InvariantCulture)).Append(",\n");
            sb.Append(inner).Append("\"baselineEntries\": ").Append(BaselineEntries.ToString(CultureInfo.InvariantCulture)).Append(",\n");
            sb.Append(inner).Append("\"baselineReason\": ").Append(Json.Quote(BaselineReason)).Append("\n");
            sb.Append(indent).Append("}");
            return sb.ToString();
        }

        // 一行摘要：日志与界面都用它，避免两处各写一套文案
        // a one line summary used by both the log and the UI, so the wording cannot drift between them
        internal string DescribeOneLine()
        {
            return string.Format(CultureInfo.InvariantCulture,
                "portableIndex found={0} trusted={1} reason={2} entries={3} notes={4} builtAt='{5}' tool='{6}'",
                Found, Trusted, ReasonCode, Entries, Notes, BuiltAt, ToolVersion);
        }

        // 从状态文件里把这块读回来（缺字段一律取默认，绝不因为旧状态文件缺这块就报错）
        // reads the block back out of a state file; missing fields fall back to their defaults so an older state file
        // without the block never fails
        internal static PortableIndexReport ParseFrom(string text)
        {
            if (string.IsNullOrEmpty(text)) return null;
            string block = ExtractObject(text, "portableIndex");
            if (string.IsNullOrEmpty(block)) return null;
            // 必须只在块内查找：状态文件顶层也有 "fingerprint"，全文件搜索会拿到顶层的那个值
            // the lookup must stay inside the block: the state file also has a top level "fingerprint" and a whole-file
            // search would return that one instead
            var r = new PortableIndexReport();
            r.Found = ReadBool(block, "found", false);
            r.Trusted = ReadBool(block, "trusted", false);
            r.ReasonCode = ReadString(block, "reasonCode", string.Empty);
            r.Reason = ReadString(block, "reason", string.Empty);
            r.Entries = Json.GetLong(block, "entries", 0);
            r.Notes = Json.GetLong(block, "notes", 0);
            r.BuiltAt = ReadString(block, "builtAt", string.Empty);
            r.ToolVersion = ReadString(block, "toolVersion", string.Empty);
            r.Fingerprint = ReadString(block, "fingerprint", string.Empty);
            r.Machine = ReadString(block, "machine", string.Empty);
            r.UsedAsBaseline = ReadBool(block, "usedAsBaseline", false);
            r.BaselineSource = ReadString(block, "baselineSource", string.Empty);
            r.BaselineBuiltAt = ReadString(block, "baselineBuiltAt", string.Empty);
            r.BaselineDirs = Json.GetLong(block, "baselineDirs", 0);
            r.BaselineEntries = Json.GetLong(block, "baselineEntries", 0);
            r.BaselineReason = ReadString(block, "baselineReason", string.Empty);
            return r;
        }

        // 从一段 JSON 里取出某个键对应的对象原文（花括号配对，容忍字符串里的花括号）
        // extracts the raw object text for one key (brace matched, tolerating braces inside strings)
        internal static string ExtractObject(string text, string key)
        {
            int pos = text.IndexOf("\"" + key + "\"", StringComparison.Ordinal);
            if (pos < 0) return null;
            int open = text.IndexOf('{', pos);
            if (open < 0) return null;
            int depth = 0;
            bool inString = false;
            for (int i = open; i < text.Length; i++)
            {
                char c = text[i];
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
                    if (depth == 0) return text.Substring(open, i - open + 1);
                }
            }
            return null;
        }

        private static string ReadString(string text, string key, string fallback)
        {
            string v = Json.GetString(text, key, fallback);
            return v == null ? fallback : v;
        }

        // 布尔字面量：只认 true/false，其余回退。与 ConfigStore 里那条同样的取舍，写坏的值绝不当真
        // booleans accept only true/false; anything else falls back, the same trade-off as in ConfigStore, because a
        // broken value must never read as true
        private static bool ReadBool(string text, string key, bool fallback)
        {
            int pos = text.IndexOf("\"" + key + "\"", StringComparison.Ordinal);
            if (pos < 0) return fallback;
            int colon = text.IndexOf(':', pos);
            if (colon < 0) return fallback;
            int p = colon + 1;
            while (p < text.Length && char.IsWhiteSpace(text[p])) p++;
            if (p + 4 <= text.Length && string.Compare(text, p, "true", 0, 4, StringComparison.OrdinalIgnoreCase) == 0) return true;
            if (p + 5 <= text.Length && string.Compare(text, p, "false", 0, 5, StringComparison.OrdinalIgnoreCase) == 0) return false;
            return fallback;
        }
    }

    // 增量基线：可信时把盘内索引当基线（3b 用它决定哪些目录可跳过）
    // the incremental baseline: when the on-volume index is trusted, this is what 3b uses to decide which directories
    // may be skipped
    internal sealed class PortableIndexBaseline
    {
        internal bool Usable;
        internal string ReasonCode = "no-index";
        internal PortableIndexReport Report;
        // state.json 解析结果（哪些目录已完成、计数器、指纹都在里面）；不可用时为 null
        // the parsed state.json, which carries the completed directories, the counters and the fingerprint; null when
        // the baseline is not usable
        internal ScanStateFile State;
        internal string InventoryPath = string.Empty;
        internal string NotesDir = string.Empty;
        internal string Fingerprint = string.Empty;

        // 当前卷指纹是否与基线里的一致（3b 的「指纹未变可跳过」判据之一）
        // whether the current volume fingerprint matches the baseline one, one of 3b's "unchanged fingerprint" tests
        internal bool SameFingerprintAs(PortableIndexExpectation expected)
        {
            if (expected == null) return false;
            string want = expected.ResolveFingerprint();
            if (string.IsNullOrEmpty(want) || string.IsNullOrEmpty(Fingerprint)) return false;
            return string.Equals(want, Fingerprint, StringComparison.Ordinal);
        }
    }

    // 读侧判定计划：把设计文档第四节那张「读写语义矩阵」写成纯函数，3b 直接调它就能接线
    // the read side plan: the read/write matrix from section four of the design document as a pure function, so 3b can
    // wire it up without re-deriving the table
    internal struct PortableIndexPlan
    {
        internal bool UseAsBaseline;
        internal bool WriteBack;
        internal string Why;

        internal static PortableIndexPlan Decide(bool trusted, bool switchEnabled)
        {
            var plan = new PortableIndexPlan();
            // 无索引 / 有但不可信：一律回落全量扫描；只有开关开时才允许新建或覆盖重建盘内索引
            // no index, or an untrusted one: always fall back to a full scan; only with the switch on may the on-volume
            // index be created or rebuilt
            if (!trusted)
            {
                plan.UseAsBaseline = false;
                plan.WriteBack = switchEnabled;
                plan.Why = switchEnabled ? "untrusted+switch-on: 全量扫描后覆盖重建 / full scan then rebuild"
                                         : "untrusted+switch-off: 全量扫描且不写盘 / full scan, nothing written";
                return plan;
            }
            plan.UseAsBaseline = true;
            plan.WriteBack = switchEnabled;
            plan.Why = switchEnabled ? "trusted+switch-on: 用基线并回写 / baseline plus write back"
                                     : "trusted+switch-off: 用基线但不回写，只写本机 / baseline only, write the local index";
            return plan;
        }
    }

    internal static class PortableIndex
    {
        // 目录与成员名（规格第三节）/ the directory and member names from section three of the spec
        internal const string DirName = "fastdiskinfo-index";
        internal const string ManifestName = "manifest.json";
        internal const string InventoryName = "inventory.jsonl";
        internal const string StateName = "state.json";
        internal const string NotesName = "notes";

        // manifest 的格式版本：与清单格式绑定（Inventory.FormatVersion），两者必须一致，否则清单解析口径就可能不同
        // the manifest format version is tied to the inventory format: they must match, otherwise the parsing rules could
        // differ between the writer and this reader
        internal const int FormatVersion = Inventory.FormatVersion;

        // 红绿探针：跳过 SHA-256 校验（默认关闭，只有自检会临时打开，用来证明「是这道闸拦下了坏索引」）
        // red/green probe: skip the SHA-256 gate (off by default; only the self test turns it on to prove that this very
        // gate is what rejected a bad index)
        internal static bool SkipShaCheckForTest;

        internal static string DirFor(string volumeRoot)
        {
            if (string.IsNullOrEmpty(volumeRoot)) return string.Empty;
            string root = volumeRoot;
            // 卷根既可能是 "E:" 也可能是 "E:\"，统一成带分隔符的形式，避免拼出 "E:fastdiskinfo-index"
            // the volume root may arrive as "E:" or "E:\"; normalise it so the join cannot produce "E:fastdiskinfo-index"
            if (!root.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal) &&
                !root.EndsWith(Path.AltDirectorySeparatorChar.ToString(), StringComparison.Ordinal))
            {
                root = root + Path.DirectorySeparatorChar;
            }
            return Path.Combine(root, DirName);
        }

        // 检测 + 信任闸。只读：不创建、不修改、不删除任何东西（包括那个目录本身）。
        // Detection plus the trust gate. Read-only: it creates, modifies and deletes nothing, not even the directory.
        internal static PortableIndexReport Detect(string volumeRoot, PortableIndexExpectation expected)
        {
            var report = new PortableIndexReport();
            try
            {
                string dir = DirFor(volumeRoot);
                report.Dir = dir;
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
                {
                    report.Found = false;
                    report.Trusted = false;
                    report.ReasonCode = "no-index";
                    report.Reason = "卷根没有盘内索引目录 / no on-volume index directory under the volume root: " + dir;
                    return report;
                }
                report.Found = true;
                report.InventoryPath = Path.Combine(dir, InventoryName);
                report.StatePath = Path.Combine(dir, StateName);
                report.NotesDir = Path.Combine(dir, NotesName);

                // ---- 闸 1：manifest 存在且可解析 ----
                // ---- gate 1: the manifest exists and parses ----
                string manifestPath = Path.Combine(dir, ManifestName);
                if (!File.Exists(manifestPath))
                {
                    return Untrusted(report, "manifest-missing",
                        "有目录但缺 manifest.json / the directory exists but manifest.json is missing");
                }
                string manifest = ReadAllTextShared(manifestPath);
                if (string.IsNullOrEmpty(manifest))
                {
                    return Untrusted(report, "manifest-invalid",
                        "manifest.json 为空或读不出来 / manifest.json is empty or unreadable");
                }

                // ---- 闸 2：格式版本 ----
                // ---- gate 2: format version ----
                long formatVersion = Json.GetLong(manifest, "formatVersion", -1);
                if (formatVersion != FormatVersion)
                {
                    return Untrusted(report, "format-version",
                        string.Format(CultureInfo.InvariantCulture,
                            "格式版本不符 / format version mismatch: manifest={0} expected={1}", formatVersion, FormatVersion));
                }

                report.ToolVersion = Json.GetString(manifest, "toolVersion", string.Empty);
                report.BuiltAt = Json.GetString(manifest, "builtAt", string.Empty);
                report.Machine = Json.GetString(manifest, "machine", string.Empty);
                report.Entries = Json.GetLong(manifest, "entries", 0);
                report.Notes = Json.GetLong(manifest, "notes", 0);
                report.Fingerprint = Json.GetString(manifest, "volumeFingerprint", string.Empty);

                // ---- 闸 3：卷指纹（序列号+卷标+文件系统+总容量）----
                // ---- gate 3: the volume fingerprint (serial, label, filesystem, total size) ----
                string want = expected == null ? string.Empty : expected.ResolveFingerprint();
                if (string.IsNullOrEmpty(want) || string.IsNullOrEmpty(report.Fingerprint) ||
                    !string.Equals(want, report.Fingerprint, StringComparison.Ordinal))
                {
                    return Untrusted(report, "fingerprint",
                        "卷指纹不符 / volume fingerprint mismatch: manifest='" + report.Fingerprint + "' expected='" + want + "'");
                }

                // ---- 闸 4：清单存在 + SHA-256 与 manifest 记录一致 ----
                // ---- gate 4: the inventory exists and its SHA-256 matches the manifest ----
                if (!File.Exists(report.InventoryPath))
                {
                    return Untrusted(report, "inventory-missing",
                        "缺 inventory.jsonl / inventory.jsonl is missing");
                }
                if (!SkipShaCheckForTest)
                {
                    string recordedSha = Json.GetString(manifest, "inventorySha256", string.Empty);
                    string actualSha = Sha256OfFile(report.InventoryPath);
                    if (string.IsNullOrEmpty(recordedSha) ||
                        !string.Equals(recordedSha.Trim(), actualSha, StringComparison.OrdinalIgnoreCase))
                    {
                        return Untrusted(report, "sha256",
                            "清单 SHA-256 不符 / inventory SHA-256 mismatch: manifest='" + recordedSha + "' actual='" + actualSha + "'");
                    }
                }

                // ---- 闸 5：条目数与实际解析结果吻合 ----
                // ---- gate 5: the entry count matches what actually parses out ----
                long actualEntries;
                try
                {
                    actualEntries = Inventory.CountLines(report.InventoryPath);
                }
                catch (Exception ex)
                {
                    return Untrusted(report, "inventory-unreadable",
                        "清单读不出来 / the inventory cannot be read: " + ex.GetType().Name + ": " + ex.Message);
                }
                if (actualEntries != report.Entries)
                {
                    return Untrusted(report, "entry-count",
                        string.Format(CultureInfo.InvariantCulture,
                            "条目数不符 / entry count mismatch: manifest={0} actual={1}", report.Entries, actualEntries));
                }
                report.Entries = actualEntries;

                // ---- 闸 6：state.json 存在且可解析（增量基线要用它记的目录状态）----
                // ---- gate 6: state.json exists and parses, the baseline needs the directory states it records ----
                if (!File.Exists(report.StatePath))
                {
                    return Untrusted(report, "state-missing", "缺 state.json / state.json is missing");
                }
                try
                {
                    ScanStateFile state = ScanStateFile.Load(report.StatePath);
                    if (state == null)
                    {
                        return Untrusted(report, "state-invalid", "state.json 解析不出结构 / state.json does not parse");
                    }
                }
                catch (Exception ex)
                {
                    return Untrusted(report, "state-invalid",
                        "state.json 读不出来 / state.json cannot be read: " + ex.GetType().Name + ": " + ex.Message);
                }

                // ---- 闸 7：notes 目录（规格五条之一：索引含笔记）----
                // ---- gate 7: the notes directory, one of the five decisions is that the index carries the notes ----
                if (!Directory.Exists(report.NotesDir))
                {
                    return Untrusted(report, "notes-missing",
                        "缺 notes 目录（规格要求索引含笔记）/ the notes directory is missing, the spec requires the notes");
                }

                report.Trusted = true;
                report.ReasonCode = "trusted";
                report.Reason = "四道闸全部通过 / all four gates passed";
                return report;
            }
            catch (Exception ex)
            {
                // 任何意外都按「不可信」处理：宁可全量重扫，也不要拿一个来历不明的基线去跳过目录
                // any surprise counts as untrusted: a full rescan is far cheaper than skipping directories on a baseline
                // of unknown provenance
                return Untrusted(report, "error", "检测异常 / detection failed: " + ex.GetType().Name + ": " + ex.Message);
            }
        }

        private static PortableIndexReport Untrusted(PortableIndexReport report, string code, string reason)
        {
            report.Trusted = false;
            report.ReasonCode = code;
            report.Reason = reason;
            return report;
        }

        // 载入增量基线：只有可信时才给出可用的 State / 路径
        // load the incremental baseline; the state and the paths are only provided when the index is trusted
        internal static PortableIndexBaseline LoadBaseline(string volumeRoot, PortableIndexExpectation expected)
        {
            var baseline = new PortableIndexBaseline();
            PortableIndexReport report = Detect(volumeRoot, expected);
            baseline.Report = report;
            baseline.ReasonCode = report.ReasonCode;
            baseline.Usable = report.Found && report.Trusted;
            baseline.InventoryPath = report.InventoryPath;
            baseline.NotesDir = report.NotesDir;
            baseline.Fingerprint = report.Fingerprint;
            if (!baseline.Usable) return baseline;
            try
            {
                baseline.State = ScanStateFile.Load(report.StatePath);
                if (baseline.State == null) baseline.Usable = false;
            }
            catch (Exception ex)
            {
                Log.Warn("[portable] 基线 state.json 读取失败 / cannot read the baseline state.json: " + ex.Message);
                baseline.Usable = false;
            }
            return baseline;
        }

        // 文件的 SHA-256（小写十六进制）：清单是 gzip 的，这里按**原始字节**算，与 manifest 记录的口径一致
        // the SHA-256 of a file in lower case hex; the inventory is gzip, so the hash is taken over the raw bytes, which is
        // exactly what the manifest records
        internal static string Sha256OfFile(string path)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(fs);
                var sb = new StringBuilder(hash.Length * 2);
                foreach (byte b in hash) sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
                return sb.ToString();
            }
        }

        // 读一个可能正被别的进程写的文件：共享读，绝不独占
        // read a file that another process may be writing: shared read, never exclusive
        private static string ReadAllTextShared(string path)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var reader = new StreamReader(fs, new UTF8Encoding(false)))
            {
                return reader.ReadToEnd();
            }
        }
    }
}
