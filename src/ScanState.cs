// ScanState.cs - 扫描状态与断点队列 / scan state and resume journal
// 说明：状态文件原子替换（temp + replace），队列日志追加写；两者以 journalBytes 对齐，保证续跑不重不漏
// Note: the state file is replaced atomically (temp + replace) and the journal is append-only;
//       both are aligned by journalBytes so a resume neither loses nor double counts entries
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace FastDiskInfo
{
    // 扫描计数 / scan counters
    internal sealed class ScanCounters
    {
        internal long Files;
        internal long Folders;
        internal long Bytes;
        internal long ErrorDirs;
        internal long JunctionDirs;
        // 已知 Windows 保护目录（System Volume Information 等）被跳过的次数：不计入 ErrorDirs
        // how many known Windows protected directories were skipped; never counted as an enumeration error
        internal long SystemSkippedDirs;

        internal void Reset()
        {
            Files = 0; Folders = 0; Bytes = 0; ErrorDirs = 0; JunctionDirs = 0; SystemSkippedDirs = 0;
        }

        internal ScanCounters Clone()
        {
            var c = new ScanCounters();
            c.Files = Files; c.Folders = Folders; c.Bytes = Bytes; c.ErrorDirs = ErrorDirs; c.JunctionDirs = JunctionDirs;
            c.SystemSkippedDirs = SystemSkippedDirs;
            return c;
        }
    }

    // 状态文件 / the state file
    internal sealed class ScanStateFile
    {
        internal string VolumeId = string.Empty;
        internal string Root = string.Empty;
        internal string Engine = "direct";
        internal string Subtree = string.Empty;
        internal string ScanState = "running";   // running / complete / partial / interrupted / failed
        // 状态文件结构版本。0 = 升级前写的旧文件（那时根本没有 finishedAt 字段），2 = 当前结构。
        // 只有 >= 2 的状态才受「complete 必须带 finishedAt」的硬断言约束；旧文件按「legacy 合法完成」收养，
        // 否则升级后第一次启动会把所有旧状态判成未完成，触发全量重扫（C: 240 万条 / U: 1.47 TB）。
        // Schema version of the state file. 0 means the legacy layout written before finishedAt existed and 2 is the
        // current layout. Only >= 2 states are subject to the "complete needs a finishedAt" assertion; legacy files are
        // adopted as legitimately complete, otherwise the first start after the upgrade would treat every old state as
        // unfinished and rescan everything (2.4M entries on C:, 1.47 TB on U:).
        internal int SchemaVersion;
        // 当前结构版本常量 / current schema version constant
        internal const int CurrentSchemaVersion = 2;
        internal string StartedAt = string.Empty;
        // 正常跑完的收尾时间。空 = 从来没有正常跑完过（中断、异常、被强杀都落不到这里）
        // completion timestamp. Empty means the scan never finished normally (interrupt, exception and SIGKILL all skip it)
        internal string FinishedAt = string.Empty;
        // 本次运行（全新扫描或本次续跑）的开始时刻。finishedAt 是「数据写完」时刻，两者之差就是本次扫描耗时。
        // 与 startedAt 的区别：startedAt 在续跑时保留最初那次（用于「这一卷从什么时候开始动」），
        // scanStartedAt 每次运行都覆写，所以「finishedAt - scanStartedAt」才是本次的真实扫描时长。
        // When this particular run (a fresh scan or this resume) started. finishedAt is when the data was written, so
        // finishedAt minus scanStartedAt is this run's scan duration. Unlike startedAt, which a resume keeps from the
        // very first attempt, scanStartedAt is overwritten by every run.
        internal string ScanStartedAt = string.Empty;
        // 索引渲染完成时刻（清单写完 -> 笔记写完）。没渲染过或旧状态为空。
        // RenderedAtSemantics: when index rendering finished (data written, then notes written). Empty when nothing was
        // rendered or on legacy states.
        internal string RenderedAt = string.Empty;
        // 索引渲染失败原因：扫描本身完成、但随后的渲染被拒绝 / 清单缺失 / 抛异常 / 唯一性自检失败时写下原因，
        // 为空表示索引是好的（或者本轮根本没渲染）。气泡据此显式写「索引未生成」。
        // why the index render failed: set when the scan itself finished but the render was refused, found no inventory,
        // threw or failed its uniqueness check. Empty means the index is fine, or that nothing was rendered this run.
        // The balloon uses it to say "index not generated" instead of presenting the run as fully complete.
        internal string IndexError = string.Empty;
        internal string UpdatedAt = string.Empty;
        internal string LastError = string.Empty;

        // 卷指纹：用于判断「卷是否还是原来那块盘」/ volume fingerprint: tells whether the volume is still the same one
        internal string Fingerprint = string.Empty;

        // 盘内索引的检测结果（阶段 3a：只记录，不参与任何扫描决策）。null 表示这一卷没有做过检测，
        // 此时状态文件与改动前逐字节一致——默认路径零变化，这也让本字段可以被安全地逐步接线。
        // The detection result of the on-volume index (stage 3a: recorded only, never part of a scan decision). A null
        // means this volume was never probed, in which case the state file is byte identical to before the change; that
        // keeps the default path untouched and lets the field be wired up gradually.
        internal PortableIndexReport PortableIndex;
        // 本次收尾是否属于续跑：scanStartedAt 与 startedAt 不同，说明 startedAt 来自更早的那一次
        // whether this run resumed: a scanStartedAt that differs from startedAt means startedAt came from an earlier run
        internal bool ResumedRun
        {
            get
            {
                if (string.IsNullOrEmpty(ScanStartedAt) || string.IsNullOrEmpty(StartedAt)) return false;
                return !string.Equals(StartedAt, ScanStartedAt, StringComparison.Ordinal);
            }
        }

        internal readonly ScanCounters Counters = new ScanCounters();

        // 与队列日志对齐的节点 / the alignment point with the journal
        internal long JournalBytes;

        // flush 策略快照 / flush policy snapshot
        internal int FlushDirs = 500;
        internal int FlushSecs = 10;
        internal long FlushCount;

        // FD-19：UTC ISO-8601 时间戳（带 Z）/ UTC ISO-8601 timestamp with the Z suffix
        internal static string NowUtcIso()
        {
            return DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        }

        // FD-19：解析时间戳。新格式是 UTC（以 Z 结尾）；旧文件里的 "yyyy-MM-dd HH:mm:ss" 按本地时间解释再转 UTC，
        // 保证升级前的状态文件仍可用，且比较基准统一到 UTC。
        // FD-19: parse a timestamp. The new format is UTC (trailing Z); legacy "yyyy-MM-dd HH:mm:ss" values are
        // interpreted as local time and converted, so pre-upgrade state files keep working with a single UTC baseline.
        internal static DateTime ParseStamp(string text)
        {
            if (string.IsNullOrEmpty(text)) return DateTime.MinValue;
            string s = text.Trim();
            DateTime parsed;
            if (s.EndsWith("Z", StringComparison.Ordinal))
            {
                if (DateTime.TryParse(s.TrimEnd('Z'), CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed))
                    return DateTime.SpecifyKind(parsed, DateTimeKind.Utc);
            }
            if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed))
            {
                if (s.Length == 19) return DateTime.SpecifyKind(parsed, DateTimeKind.Local).ToUniversalTime();
                return DateTime.SpecifyKind(parsed, DateTimeKind.Utc);
            }
            return DateTime.MinValue;
        }
        internal static string PathFor(string stateDir, string volumeId)
        {
            return Path.Combine(stateDir, volumeId + ".state.json");
        }

        internal static string JournalPathFor(string stateDir, string volumeId)
        {
            return Path.Combine(stateDir, volumeId + ".queue.jsonl");
        }

        // 读出状态；不存在返回 null / load the state, null when the file does not exist
        internal static ScanStateFile Load(string path)
        {
            if (!File.Exists(path)) return null;
            string text = File.ReadAllText(path, Encoding.UTF8);

            // FD-03：结构完整性校验。仅检查「以 { 开头」不够——截断的文件也以 { 开头但缺字段。
            // 因此要求：以 { 开头、以 } 结尾、且三个关键键都在；否则一律当成「无状态」并显式告警。
            // FD-03: structural validation. "starts with {" is not enough because a truncated file also starts with {
            // but has missing fields, so require the leading brace, the trailing brace and the three key fields.
            string trimmed = text.Trim();
            bool shaped = trimmed.Length > 2 && trimmed[0] == '{' && trimmed[trimmed.Length - 1] == '}';
            bool keys = text.IndexOf("\"volumeId\"", StringComparison.Ordinal) >= 0
                        && text.IndexOf("\"scanState\"", StringComparison.Ordinal) >= 0
                        && text.IndexOf("\"journalBytes\"", StringComparison.Ordinal) >= 0;
            if (!shaped || !keys)
            {
                Log.Warn("[state] 状态文件损坏或被截断，按「无状态」处理（会重新扫描）/ corrupted or truncated state file, treating as no state: " +
                         path + " (shaped=" + shaped + ", keys=" + keys + ", bytes=" + text.Length + ")");
                return null;
            }
            var s = new ScanStateFile();
            s.VolumeId = Json.GetString(text, "volumeId", s.VolumeId);
            s.Root = Json.GetString(text, "root", s.Root);
            s.Engine = Json.GetString(text, "engine", s.Engine);
            s.Subtree = Json.GetString(text, "subtree", s.Subtree);
            s.ScanState = Json.GetString(text, "scanState", s.ScanState);
            s.SchemaVersion = (int)Json.GetLong(text, "schemaVersion", 0);
            s.StartedAt = Json.GetString(text, "startedAt", s.StartedAt);
            s.FinishedAt = Json.GetString(text, "finishedAt", s.FinishedAt);
            s.ScanStartedAt = Json.GetString(text, "scanStartedAt", s.ScanStartedAt);
            s.RenderedAt = Json.GetString(text, "renderedAt", s.RenderedAt);
            s.IndexError = Json.GetString(text, "indexError", s.IndexError);
            s.UpdatedAt = Json.GetString(text, "updatedAt", s.UpdatedAt);
            s.LastError = Json.GetString(text, "lastError", s.LastError);
            s.Fingerprint = Json.GetString(text, "fingerprint", s.Fingerprint);
            // 盘内索引块：旧状态文件没有它是正常情况，解析不到就保持 null
            // the portable index block: an older state file simply does not have it, so a miss leaves it null
            s.PortableIndex = PortableIndexReport.ParseFrom(text);
            s.Counters.Files = Json.GetLong(text, "files", 0);
            s.Counters.Folders = Json.GetLong(text, "folders", 0);
            s.Counters.Bytes = Json.GetLong(text, "bytes", 0);
            s.Counters.ErrorDirs = Json.GetLong(text, "errorDirs", 0);
            s.Counters.JunctionDirs = Json.GetLong(text, "junctionDirs", 0);
            s.Counters.SystemSkippedDirs = Json.GetLong(text, "systemSkippedDirs", 0);
            s.JournalBytes = Json.GetLong(text, "journalBytes", 0);
            s.FlushDirs = (int)Json.GetLong(text, "flushDirs", 500);
            s.FlushSecs = (int)Json.GetLong(text, "flushSecs", 10);
            s.FlushCount = Json.GetLong(text, "flushCount", 0);
            return s;
        }
        // legacy 收养：升级前写的状态既没有 schemaVersion 也没有 finishedAt 字段。若它已经写着 complete，
        // 就按「确实正常跑完过」处理：把 updatedAt 当作收尾时间补上、标成当前结构版本，然后照常判完成。
        // 这样升级不会把四个卷全判成未完成（那会触发 C: 240 万条 + U: 1.47 TB 的全量重扫）。
        // Legacy adoption: states written before the upgrade carry neither schemaVersion nor finishedAt. A legacy state
        // that already says complete is treated as having finished normally (its updatedAt becomes the finish time) and
        // is stamped with the current schema, so the upgrade never downgrades every volume to unfinished and rescans
        // everything (2.4M entries on C: plus 1.47 TB on U:).
        internal static ScanStateFile LoadAndAdopt(string path, out bool adopted)
        {
            adopted = false;
            ScanStateFile s = Load(path);
            if (s == null) return null;
            if (s.SchemaVersion >= CurrentSchemaVersion) return s;
            if (string.Equals(s.ScanState, "complete", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrEmpty(s.FinishedAt))
                {
                    s.FinishedAt = string.IsNullOrEmpty(s.UpdatedAt) ? NowUtcIso() : s.UpdatedAt;
                }
                Log.Info("[state] 旧结构状态按「legacy 合法完成」收养，补写 finishedAt，不重扫 / " +
                         "legacy complete state adopted without a rescan: " + path + " finishedAt=" + s.FinishedAt);
                s.Save(path);
                adopted = true;
            }
            return s;
        }


        // 原子写状态：先写临时文件再替换；沙箱下 File.Replace 可能被 ACL 拒绝，逐级降级
        // atomic save: write a temp file then replace; File.Replace may be denied by the sandbox ACL, so degrade step by step
        internal void Save(string path)
        {
            // FD-19：时间一律用 UTC + ISO-8601（Z 后缀），避免与心跳的 UTC 混用、避免 DST/改表造成判活偏差
            // FD-19: timestamps are UTC ISO-8601 (Z suffix) so they never mix with the heartbeat clock or DST changes
            // 硬断言：complete 必须带 finishedAt。没有收尾时间却自称完成的状态文件，会让守护此后永久跳过该卷
            // （C 盘 2026-11-13 就是这么变成「缺 52 万文件的假完整」的），所以这里一律降级成 partial。
            // Hard assertion: complete must carry a finishedAt. A state that claims completion without ever finishing
            // makes the daemon skip the volume forever (that is exactly how C: turned into a fake-complete index on
            // 2026-11-13), so any such state is downgraded to partial right here.
            // 按「即将写出的版本」判定：Save 一律写当前结构，因此任何 complete 都必须带 finishedAt。
            // 旧结构（0）在这里已经被 LoadAndAdopt 补过时间，不会误伤。
            // judge by the version being written: Save always writes the current schema, so every complete needs a
            // finishedAt. Legacy states have already been backfilled by LoadAndAdopt, so this cannot over-reach.
            // 版本闸门只保护 legacy 收养路径：收养时已补写 finishedAt，走不到这里；其余一律按当前结构强制。
            // the version gate only guards the legacy adoption path, which backfills finishedAt before reaching here.
            if (string.Equals(ScanState, "complete", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(FinishedAt))
            {
                Log.Warn("[state] 拒绝写 complete：缺少 finishedAt，降级为 partial / refusing to write complete without a finishedAt, downgrading to partial: " +
                         path);
                ScanState = "partial";
                if (string.IsNullOrEmpty(LastError)) LastError = "complete rejected: no finishedAt recorded";
            }
            // 落盘的一律是当前结构版本 / anything written from now on carries the current schema version
            SchemaVersion = CurrentSchemaVersion;
            UpdatedAt = NowUtcIso();
            var sb = new StringBuilder();
            sb.Append("{\n");
            sb.Append("  \"version\": 1,\n");
            sb.Append("  \"volumeId\": ").Append(Json.Quote(VolumeId)).Append(",\n");
            sb.Append("  \"root\": ").Append(Json.Quote(Root)).Append(",\n");
            sb.Append("  \"engine\": ").Append(Json.Quote(Engine)).Append(",\n");
            sb.Append("  \"subtree\": ").Append(Json.Quote(Subtree)).Append(",\n");
            sb.Append("  \"schemaVersion\": ").Append(CurrentSchemaVersion.ToString(CultureInfo.InvariantCulture)).Append(",\n");
            sb.Append("  \"scanState\": ").Append(Json.Quote(ScanState)).Append(",\n");
            sb.Append("  \"startedAt\": ").Append(Json.Quote(StartedAt)).Append(",\n");
            sb.Append("  \"finishedAt\": ").Append(Json.Quote(FinishedAt)).Append(",\n");
            sb.Append("  \"scanStartedAt\": ").Append(Json.Quote(ScanStartedAt)).Append(",\n");
            sb.Append("  \"renderedAt\": ").Append(Json.Quote(RenderedAt)).Append(",\n");
            sb.Append("  \"indexError\": ").Append(Json.Quote(IndexError)).Append(",\n");
            sb.Append("  \"updatedAt\": ").Append(Json.Quote(UpdatedAt)).Append(",\n");
            sb.Append("  \"timeZone\": \"UTC\",\n");
            sb.Append("  \"lastError\": ").Append(Json.Quote(LastError)).Append(",\n");
            sb.Append("  \"fingerprint\": ").Append(Json.Quote(Fingerprint)).Append(",\n");
            sb.Append("  \"files\": ").Append(Counters.Files.ToString(CultureInfo.InvariantCulture)).Append(",\n");
            sb.Append("  \"folders\": ").Append(Counters.Folders.ToString(CultureInfo.InvariantCulture)).Append(",\n");
            sb.Append("  \"bytes\": ").Append(Counters.Bytes.ToString(CultureInfo.InvariantCulture)).Append(",\n");
            sb.Append("  \"errorDirs\": ").Append(Counters.ErrorDirs.ToString(CultureInfo.InvariantCulture)).Append(",\n");
            sb.Append("  \"junctionDirs\": ").Append(Counters.JunctionDirs.ToString(CultureInfo.InvariantCulture)).Append(",\n");
            sb.Append("  \"systemSkippedDirs\": ").Append(Counters.SystemSkippedDirs.ToString(CultureInfo.InvariantCulture)).Append(",\n");
            sb.Append("  \"journalBytes\": ").Append(JournalBytes.ToString(CultureInfo.InvariantCulture)).Append(",\n");
            sb.Append("  \"flushDirs\": ").Append(FlushDirs.ToString(CultureInfo.InvariantCulture)).Append(",\n");
            sb.Append("  \"flushSecs\": ").Append(FlushSecs.ToString(CultureInfo.InvariantCulture)).Append(",\n");
            sb.Append("  \"flushCount\": ").Append(FlushCount.ToString(CultureInfo.InvariantCulture));
            // 盘内索引块只在真的检测过时写出：没检测过的状态文件保持与改动前完全一致的字节
            // the portable index block is only written when the volume was really probed, so a state file without a probe
            // stays byte identical to what it was before this change
            if (PortableIndex != null)
            {
                sb.Append(",\n");
                sb.Append(PortableIndex.ToJson("  "));
            }
            sb.Append("\n");
            sb.Append("}\n");

            string text = sb.ToString();
            string temp = path + ".tmp";
            File.WriteAllText(temp, text, new UTF8Encoding(false));

            // 路径 1：原子替换 / path 1: atomic replace
            try
            {
                if (File.Exists(path))
                {
                    File.Replace(temp, path, null);
                    return;
                }
                File.Move(temp, path);
                return;
            }
            catch (Exception)
            {
                // 继续尝试后面的降级路径 / fall through to the degraded paths below
            }

            // 路径 2：覆盖拷贝 / path 2: overwrite by copy
            try
            {
                File.Copy(temp, path, true);
                try { File.Delete(temp); } catch { }
                return;
            }
            catch (Exception)
            {
                // 继续尝试最后一条路径 / fall through to the last resort
            }

            // 路径 3：直接覆盖写（非原子，但不至于让整轮扫描失败）
            // path 3: direct overwrite (not atomic, but it must not abort the whole scan)
            File.WriteAllText(path, text, new UTF8Encoding(false));
            try { File.Delete(temp); } catch { }
        }
    }

    // 队列日志记录 / one journal record
    internal struct JournalRecord
    {
        internal string Op;    // "push" 待处理 / pending   "done" 已完成 / finished
        internal string Dir;   // 绝对目录路径 / absolute directory path
    }

    // 队列日志：追加写 + 按字节对齐读取 / append-only journal read back by byte offset
    internal sealed class ScanJournal : IDisposable
    {
        private readonly string _path;
        private readonly StringBuilder _buffer = new StringBuilder();
        private int _bufferedRecords;

        internal long FlushedBytes;
        private FileStream _stream;
        private readonly object _sync = new object();

        internal ScanJournal(string path, long existingBytes)
        {
            _path = path;
            FlushedBytes = existingBytes;
            if (existingBytes > 0 && File.Exists(path))
            {
                // 续跑：截断到最后一次已提交的位置，丢弃未提交的尾部
                // resume: truncate to the last committed offset and drop the uncommitted tail
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    if (fs.Length > existingBytes) fs.SetLength(existingBytes);
                }
            }
        }

        internal int BufferedRecords { get { return _bufferedRecords; } }

        internal void Append(string op, string dir)
        {
            lock (_sync)
            {
                _buffer.Append("{\"op\":").Append(Json.Quote(op))
                       .Append(",\"dir\":").Append(Json.Quote(dir)).Append("}\n");
                _bufferedRecords++;
            }
        }

        // 把缓冲区落盘，返回新的已提交字节数 / flush the buffer and return the new committed offset
        internal long Flush()
        {
            lock (_sync)
            {
                if (_buffer.Length == 0) return FlushedBytes;

                if (_stream == null)
                {
                    _stream = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.Read);
                }
                byte[] bytes = new UTF8Encoding(false).GetBytes(_buffer.ToString());
                _stream.Write(bytes, 0, bytes.Length);
                _stream.Flush(true); // 真正落盘，防止强杀后丢数据 / push to disk so a hard kill does not lose it
                FlushedBytes += bytes.Length;
                _buffer.Length = 0;
                _bufferedRecords = 0;
                return FlushedBytes;
            }
        }

        // 读取前 limitBytes 字节的记录 / read the records within the first limitBytes
        internal static List<JournalRecord> ReadCommitted(string path, long limitBytes)
        {
            var list = new List<JournalRecord>();
            if (!File.Exists(path) || limitBytes <= 0) return list;

            byte[] data;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                int take = (int)Math.Min(limitBytes, fs.Length);
                data = new byte[take];
                int read = 0;
                while (read < take)
                {
                    int n = fs.Read(data, read, take - read);
                    if (n <= 0) break;
                    read += n;
                }
                if (read < take) Array.Resize(ref data, read);
            }

            string text = Encoding.UTF8.GetString(data);
            foreach (string line in text.Split(new char[] { '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string trimmed = line.Trim();
                if (trimmed.Length == 0) continue;
                var r = new JournalRecord();
                r.Op = Json.GetString(trimmed, "op", string.Empty);
                r.Dir = Json.GetString(trimmed, "dir", string.Empty);
                if (r.Dir.Length > 0) list.Add(r);
            }
            return list;
        }

        public void Dispose()
        {
            lock (_sync)
            {
                try { Flush(); } catch { }
                if (_stream != null)
                {
                    try { _stream.Dispose(); } catch { }
                    _stream = null;
                }
            }
        }
    }

    // 极简 JSON 辅助：本项目不引第三方库，只处理自己写的固定键
    // minimal JSON helper: no third party library, only the fixed keys this project writes
    internal static class Json
    {
        internal static string Quote(string s)
        {
            if (s == null) return "null";
            var sb = new StringBuilder(s.Length + 2);
            sb.Append('"');
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
            return sb.ToString();
        }

        private static string Unescape(string raw)
        {
            if (raw.IndexOf('\\') < 0) return raw;
            var sb = new StringBuilder(raw.Length);
            for (int i = 0; i < raw.Length; i++)
            {
                char c = raw[i];
                if (c != '\\' || i + 1 >= raw.Length) { sb.Append(c); continue; }
                char n = raw[++i];
                switch (n)
                {
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case 'u':
                        if (i + 4 < raw.Length)
                        {
                            int code;
                            if (int.TryParse(raw.Substring(i + 1, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out code))
                            {
                                sb.Append((char)code);
                                i += 4;
                            }
                        }
                        break;
                    // FD-14：非法转义不能静默吞掉反斜杠（否则 "a\d87\data" 会变成 "ad87data"）。
                    // 这里按标准规范「保留原文」——把反斜杠与其后的字符一起写回，并在前几次告警。
                    // FD-14: never silently swallow the backslash of an invalid escape (which turned "a\d87\data"
                    // into "ad87data"); keep the original text and warn for the first few occurrences.
                    default:
                        sb.Append('\\').Append(n);
                        if (IllegalEscapes < 5)
                        {
                            Log.Warn("[json] 非法转义序列 kept as-is: '" + '\\' + n + "' / invalid escape sequence kept literally");
                        }
                        else if (IllegalEscapes == 5)
                        {
                            Log.Warn("[json] 非法转义过多，后续不再逐条告警 / too many invalid escapes, further ones are counted only");
                        }
                        IllegalEscapes++;
                        break;
                }
            }
            return sb.ToString();
        }

        // FD-14：非法转义计数（只用于告警节流）/ FD-14: invalid escape counter, used to throttle warnings
        internal static int IllegalEscapes;

        // 取出字符串键值 / read a string value
        internal static string GetString(string json, string key, string fallback)
        {
            string marker = "\"" + key + "\"";
            int i = json.IndexOf(marker, StringComparison.Ordinal);
            if (i < 0) return fallback;
            int colon = json.IndexOf(':', i + marker.Length);
            if (colon < 0) return fallback;
            int q = json.IndexOf('"', colon + 1);
            if (q < 0) return fallback;

            var sb = new StringBuilder();
            for (int p = q + 1; p < json.Length; p++)
            {
                char c = json[p];
                if (c == '\\' && p + 1 < json.Length) { sb.Append(c); sb.Append(json[++p]); continue; }
                if (c == '"') return Unescape(sb.ToString());
                sb.Append(c);
            }
            return fallback;
        }

        // 取出字符串数组键值（支持 "key": ["a","b"]）/ read a string array value
        internal static List<string> GetStringArray(string json, string key)
        {
            var list = new List<string>();
            string marker = "\"" + key + "\"";
            int i = json.IndexOf(marker, StringComparison.Ordinal);
            if (i < 0) return list;
            int lb = json.IndexOf('[', i + marker.Length);
            if (lb < 0) return list;
            int rb = json.IndexOf(']', lb);
            if (rb < 0) return list;
            string body = json.Substring(lb + 1, rb - lb - 1);
            int p = 0;
            while (p < body.Length)
            {
                int q1 = body.IndexOf('"', p);
                if (q1 < 0) break;
                var sb = new StringBuilder();
                int k = q1 + 1;
                for (; k < body.Length; k++)
                {
                    char c = body[k];
                    if (c == '\\' && k + 1 < body.Length) { sb.Append(c); sb.Append(body[++k]); continue; }
                    if (c == '"') break;
                    sb.Append(c);
                }
                list.Add(Unescape(sb.ToString()));
                p = k + 1;
            }
            return list;
        }

        // 取出一组对象（如 "except": [ {...}, {...} ]）/ read a list of objects
        internal static List<string> GetObjects(string json, string key)
        {
            var list = new List<string>();
            string marker = "\"" + key + "\"";
            int i = json.IndexOf(marker, StringComparison.Ordinal);
            if (i < 0) return list;
            int lb = json.IndexOf('[', i + marker.Length);
            if (lb < 0) return list;

            int depth = 0;
            int objStart = -1;
            bool inString = false;
            for (int p = lb; p < json.Length; p++)
            {
                char c = json[p];
                if (inString)
                {
                    if (c == '\\') { p++; continue; }
                    if (c == '"') inString = false;
                    continue;
                }
                if (c == '"') { inString = true; continue; }
                if (c == '{')
                {
                    if (depth == 0) objStart = p;
                    depth++;
                }
                else if (c == '}')
                {
                    depth--;
                    if (depth == 0 && objStart >= 0)
                    {
                        list.Add(json.Substring(objStart, p - objStart + 1));
                        objStart = -1;
                    }
                }
                else if (c == ']' && depth == 0)
                {
                    break;
                }
            }
            return list;
        }

        // 取出长整数键值 / read a long value
        internal static long GetLong(string json, string key, long fallback)
        {
            string marker = "\"" + key + "\"";
            int i = json.IndexOf(marker, StringComparison.Ordinal);
            if (i < 0) return fallback;
            int colon = json.IndexOf(':', i + marker.Length);
            if (colon < 0) return fallback;
            int start = colon + 1;
            while (start < json.Length && (json[start] == ' ' || json[start] == '\t')) start++;
            int end = start;
            while (end < json.Length && (char.IsDigit(json[end]) || json[end] == '-' || json[end] == '+')) end++;
            if (end <= start) return fallback;
            long v;
            if (long.TryParse(json.Substring(start, end - start), NumberStyles.Integer, CultureInfo.InvariantCulture, out v)) return v;
            return fallback;
        }
    }
}
