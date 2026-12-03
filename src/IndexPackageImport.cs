using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace FastDiskInfo
{
    // 迁移包的导入侧：校验（格式版本 + manifest 完整性 + 每文件 SHA-256）、指纹匹配、冲突处理、落地、标记可信基线。
    // The import side of a migration package: validation (format version, manifest integrity, per file SHA-256),
    // fingerprint matching, conflict handling, landing and trust marking.
    internal static class IndexImporter
    {
        internal sealed class VolumeResult
        {
            internal string PackageTag = string.Empty;
            internal string LandedTag = string.Empty;
            internal string Status = string.Empty;      // added / skipped / replaced / kept-both / rejected
            internal string Reason = string.Empty;
            internal string DriveLetter = string.Empty; // 命中时本机的盘符，未命中为空 / the local drive letter when matched
            internal bool Matched;
            internal int Files;
            internal long Bytes;
        }

        private sealed class ParsedVolume
        {
            internal IndexPackage.ManifestVolume Manifest = new IndexPackage.ManifestVolume();
            internal bool TagMatchesFingerprint;
        }

        internal static IndexPackage.Report Import(string packagePath, string outRoot, string conflictMode, bool dryRun)
        {
            var report = new IndexPackage.Report();
            report.DryRun = dryRun;

            string mode = string.IsNullOrEmpty(conflictMode) ? "skip" : conflictMode.Trim().ToLowerInvariant();
            if (mode != "skip" && mode != "replace" && mode != "keep-both")
            {
                report.Failed++;
                report.Warnings.Add("--on-conflict 只接受 skip / replace / keep-both / only skip, replace and keep-both are accepted: " + mode);
                return report;
            }

            if (!File.Exists(packagePath))
            {
                report.Failed++;
                report.Warnings.Add("包不存在 / the package does not exist: " + packagePath);
                return report;
            }

            List<ZipStore.Entry> entries;
            try { entries = ZipStore.Parse(File.ReadAllBytes(packagePath)); }
            catch (Exception ex)
            {
                report.Failed++;
                report.Warnings.Add("包无法解析（zip 损坏或 CRC 不符）/ cannot parse the package: " + ex.Message);
                return report;
            }

            var byName = new Dictionary<string, ZipStore.Entry>(StringComparer.OrdinalIgnoreCase);
            foreach (ZipStore.Entry e in entries) byName[e.Name] = e;

            ZipStore.Entry manifestEntry;
            if (!byName.TryGetValue(IndexPackage.ManifestName, out manifestEntry))
            {
                report.Failed++;
                report.Warnings.Add("包里没有 manifest.json / the package has no manifest.json");
                return report;
            }
            string manifest = Encoding.UTF8.GetString(manifestEntry.Data);

            int formatVersion = (int)Json.GetLong(manifest, "formatVersion", 0);
            if (formatVersion != IndexPackage.FormatVersion)
            {
                report.Failed++;
                report.Warnings.Add("格式版本不支持（包 " + formatVersion + "，本工具 " + IndexPackage.FormatVersion +
                                    "）/ unsupported format version");
                return report;
            }

            List<ParsedVolume> volumes = ParseVolumes(manifest);
            if (volumes.Count == 0)
            {
                report.Failed++;
                report.Warnings.Add("manifest 里没有卷 / the manifest carries no volume");
                return report;
            }

            // manifest 自身完整性：重算摘要并与包内记录比对
            // manifest integrity: the digest is recomputed and compared with the recorded one
            var manifestVolumes = new List<IndexPackage.ManifestVolume>();
            foreach (ParsedVolume pv in volumes) manifestVolumes.Add(pv.Manifest);
            string expectedDigest = Json.GetString(manifest, "manifestDigest", string.Empty);
            string actualDigest = IndexPackage.DigestOf(manifestVolumes);
            if (!string.Equals(expectedDigest, actualDigest, StringComparison.OrdinalIgnoreCase))
            {
                report.Failed++;
                report.Warnings.Add("manifest 自身被改动（摘要不符）/ the manifest itself was modified, the digest does not match");
                return report;
            }

            var localDrives = LocalVolumeIndex();

            foreach (ParsedVolume pv in volumes)
            {
                IndexPackage.ManifestVolume vol = pv.Manifest;
                var result = new VolumeResult();
                result.PackageTag = vol.Tag;
                result.LandedTag = vol.Tag;

                // 一、指纹与 tag 必须自洽：篡改 serial 会让 tag 与指纹对不上
                // 1) the fingerprint and the tag must agree, so tampering with the serial makes them disagree
                if (!pv.TagMatchesFingerprint)
                {
                    result.Status = "rejected";
                    result.Reason = "manifest 内部不一致：tag 与指纹推导结果不符 / the tag disagrees with its fingerprint";
                    report.Failed++;
                    report.Lines.Add(Describe(result));
                    continue;
                }

                // 二、包内每个文件的 SHA-256 必须与 manifest 记录一致
                // 2) every packaged file must match its recorded SHA-256
                bool fileProblem = false;
                foreach (IndexPackage.ManifestFile f in vol.Files)
                {
                    ZipStore.Entry e;
                    if (!byName.TryGetValue(f.Name, out e))
                    {
                        report.Failed++;
                        report.Warnings.Add("包里缺少文件 / the package is missing a file: " + f.Name);
                        fileProblem = true;
                        continue;
                    }
                    if (e.Data.Length != f.Bytes)
                    {
                        report.Failed++;
                        report.Warnings.Add("文件长度不符 / the length does not match: " + f.Name + " expected=" + f.Bytes + " actual=" + e.Data.Length);
                        fileProblem = true;
                    }
                    if (!IndexPackage.DisableShaCheckForTest)
                    {
                        string actual = IndexPackage.Sha256Of(e.Data);
                        if (!string.Equals(actual, f.Sha256, StringComparison.OrdinalIgnoreCase))
                        {
                            report.Failed++;
                            report.Warnings.Add("SHA-256 不符（包内文件被改过）/ SHA-256 mismatch, the file was modified: " + f.Name);
                            fileProblem = true;
                        }
                    }
                }
                if (fileProblem)
                {
                    result.Status = "rejected";
                    result.Reason = "包内文件校验失败 / a packaged file failed validation";
                    report.Lines.Add(Describe(result));
                    continue;
                }

                // 三、指纹匹配：在本机当前可见的卷里找同一块盘（不认盘符）
                // 3) fingerprint match: look for the same disk among the volumes visible right now, ignoring letters
                string fingerprint = IndexPackage.FingerprintOf(vol);
                string drive;
                if (localDrives.TryGetValue(fingerprint, out drive))
                {
                    result.Matched = true;
                    result.DriveLetter = drive;
                    // 用本机引擎按本机卷信息算 tag（卷标在本机可能被改过）
                    // the tag comes from the local engine and the locally observed volume, whose label may have changed
                    PortableIndexExpectation live = PortableIndexExpectation.FromDrive(drive);
                    result.LandedTag = VolumeIdentity.DeriveTag(live.Label, live.FileSystem, live.Serial, live.TotalSize);
                }

                // 四、冲突处理 / 4) conflict handling
                string volumeDir = Path.Combine(outRoot, result.LandedTag);
                string statePath = ScanStateFile.PathFor(Path.Combine(outRoot, "_state"), result.LandedTag);
                bool conflict = Directory.Exists(volumeDir) || File.Exists(statePath);
                string stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
                string backupDir = null;

                if (conflict)
                {
                    if (mode == "skip")
                    {
                        result.Status = "skipped";
                        result.Reason = "目标已存在，按 skip 未改动 / the target already exists and skip was requested";
                        report.Skipped++;
                        report.Lines.Add(Describe(result));
                        continue;
                    }
                    if (mode == "keep-both")
                    {
                        result.LandedTag = result.LandedTag + ".imported-" + stamp;
                        volumeDir = Path.Combine(outRoot, result.LandedTag);
                        statePath = ScanStateFile.PathFor(Path.Combine(outRoot, "_state"), result.LandedTag);
                        result.Status = "kept-both";
                    }
                    else
                    {
                        // replace：先把现有备份成 <tag>.preimport-<时间戳>，再写新数据，绝不静默覆盖
                        // replace: back the existing generation up as <tag>.preimport-<timestamp> before writing, never a
                        // silent overwrite
                        backupDir = result.LandedTag + ".preimport-" + stamp;
                        result.Status = "replaced";
                    }
                }
                else
                {
                    result.Status = "added";
                }

                if (dryRun)
                {
                    result.Files = countNotes(vol);
                    result.Bytes = SumBytes(vol);
                    if (result.Status == "added") report.Added++;
                    else if (result.Status == "replaced") report.Replaced++;
                    else report.Skipped++;
                    report.Ok++;
                    report.Lines.Add(Describe(result) + "（dry-run / plan only）");
                    continue;
                }

                try
                {
                    string stateDir = Path.Combine(outRoot, "_state");
                    string fragDir = Path.Combine(stateDir, "volumes");
                    if (!Directory.Exists(stateDir)) Directory.CreateDirectory(stateDir);
                    if (!Directory.Exists(fragDir)) Directory.CreateDirectory(fragDir);

                    if (backupDir != null)
                    {
                        // 目录与状态文件一起备份，避免新旧两代混在同一个 state 键下
                        // the directory and the state files are backed up together so two generations never share a key
                        if (Directory.Exists(volumeDir)) Directory.Move(volumeDir, Path.Combine(outRoot, backupDir));
                        BackupStateFiles(stateDir, result.LandedTag, stamp);
                    }
                    if (!Directory.Exists(volumeDir)) Directory.CreateDirectory(volumeDir);

                    // 落地笔记：必要时把文件名前缀与内部链接从包内 tag 改成本机 tag
                    // land the notes, rewriting the file name prefix and the links from the packaged tag to the local tag
                    foreach (IndexPackage.ManifestFile f in vol.Files)
                    {
                        if (!f.Name.StartsWith(IndexPackage.VolumePrefix, StringComparison.OrdinalIgnoreCase)) continue;
                        string rest = f.Name.Substring(IndexPackage.VolumePrefix.Length);
                        int slash = rest.IndexOf('/');
                        if (slash < 0) continue;
                        string inner = rest.Substring(slash + 1);

                        if (inner.StartsWith(IndexPackage.NotesPrefix, StringComparison.OrdinalIgnoreCase))
                        {
                            string noteName = inner.Substring(IndexPackage.NotesPrefix.Length);
                            string text = Encoding.UTF8.GetString(byName[f.Name].Data);
                            int hits;
                            string rewritten = string.Equals(result.LandedTag, vol.Tag, StringComparison.OrdinalIgnoreCase)
                                ? text
                                : IndexNameMigration.RewriteLinks(text, vol.Tag + "_", result.LandedTag + "_", out hits);
                            string localName = noteName.StartsWith(vol.Tag + "_", StringComparison.OrdinalIgnoreCase)
                                ? result.LandedTag + noteName.Substring(vol.Tag.Length)
                                : noteName;
                            File.WriteAllText(Path.Combine(volumeDir, localName), rewritten, new UTF8Encoding(false));
                            result.Files++;
                            result.Bytes += byName[f.Name].Data.Length;
                        }
                        else if (string.Equals(inner, "inventory.jsonl", StringComparison.OrdinalIgnoreCase))
                        {
                            File.WriteAllBytes(Path.Combine(stateDir, result.LandedTag + ".inventory.jsonl"), byName[f.Name].Data);
                            result.Bytes += byName[f.Name].Data.Length;
                        }
                        else if (string.Equals(inner, "state.json", StringComparison.OrdinalIgnoreCase))
                        {
                            File.WriteAllBytes(Path.Combine(stateDir, result.LandedTag + ".state.json"), byName[f.Name].Data);
                            result.Bytes += byName[f.Name].Data.Length;
                        }
                    }

                    // 「全部设备」那一行：包内 tag 可能是旧的，落地时改成本机 tag
                    // the "all devices" line: the packaged tag may be stale, so the local tag is written instead
                    ZipStore.Entry fragEntry;
                    if (byName.TryGetValue(vol.Tag + ".frag", out fragEntry))
                    {
                        string fragText = Encoding.UTF8.GetString(fragEntry.Data);
                        int hits2;
                        if (!string.Equals(result.LandedTag, vol.Tag, StringComparison.OrdinalIgnoreCase))
                        {
                            fragText = IndexNameMigration.RewriteLinks(fragText, vol.Tag + "_", result.LandedTag + "_", out hits2);
                        }
                        File.WriteAllText(Path.Combine(fragDir, result.LandedTag + ".frag"), fragText, new UTF8Encoding(false));
                    }

                    // 可信基线标记：状态已就位（scanState 完整 + 指纹齐），下次扫描按指纹命中走增量而不是全量
                    // trust marker: the state is in place with a complete scanState and a full fingerprint, so the next scan
                    // matches by fingerprint and continues incrementally instead of rescanning everything
                    string importNote = Path.Combine(stateDir, result.LandedTag + ".import.json");
                    var sb = new StringBuilder();
                    sb.Append("{\n");
                    sb.Append("  \"fingerprint\": ").Append(Json.Quote(fingerprint)).Append(",\n");
                    sb.Append("  \"importedAt\": ").Append(Json.Quote(DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture))).Append(",\n");
                    sb.Append("  \"package\": ").Append(Json.Quote(Path.GetFileName(packagePath))).Append(",\n");
                    sb.Append("  \"sourceTag\": ").Append(Json.Quote(vol.Tag)).Append(",\n");
                    sb.Append("  \"localTag\": ").Append(Json.Quote(result.LandedTag)).Append(",\n");
                    sb.Append("  \"trusted\": true\n");
                    sb.Append("}\n");
                    File.WriteAllText(importNote, sb.ToString(), new UTF8Encoding(false));

                    if (result.Status == "added") report.Added++;
                    else if (result.Status == "replaced") report.Replaced++;
                    else if (result.Status == "kept-both") report.Added++;
                    report.Ok++;
                }
                catch (Exception ex)
                {
                    report.Failed++;
                    result.Status = "rejected";
                    result.Reason = ex.GetType().Name + ": " + ex.Message;
                }
                report.Lines.Add(Describe(result));
            }
            return report;
        }

        private static int countNotes(IndexPackage.ManifestVolume vol)
        {
            int n = 0;
            foreach (IndexPackage.ManifestFile f in vol.Files)
            {
                if (f.Name.StartsWith(IndexPackage.VolumePrefix, StringComparison.OrdinalIgnoreCase)
                    && f.Name.Contains("/" + IndexPackage.NotesPrefix)) n++;
            }
            return n;
        }

        private static long SumBytes(IndexPackage.ManifestVolume vol)
        {
            long total = 0;
            foreach (IndexPackage.ManifestFile f in vol.Files) total += f.Bytes;
            return total;
        }

        // replace 模式下把该 tag 的四类状态文件也备份掉 / in replace mode the four state files of that tag are backed up too
        private static void BackupStateFiles(string stateDir, string tag, string stamp)
        {
            string[] suffixes = { ".state.json", ".inventory.jsonl", ".notes.json", ".queue.jsonl", ".import.json" };
            foreach (string suffix in suffixes)
            {
                string src = Path.Combine(stateDir, tag + suffix);
                if (!File.Exists(src)) continue;
                string dst = Path.Combine(stateDir, tag + suffix + ".preimport-" + stamp);
                try { File.Move(src, dst); } catch { }
            }
        }

        private static string Describe(VolumeResult r)
        {
            string where = r.Matched ? ("本机盘符 / local drive=" + r.DriveLetter) : "该卷当前未插入 / volume not present";
            return "[" + r.Status + "] " + r.PackageTag + (string.Equals(r.LandedTag, r.PackageTag, StringComparison.OrdinalIgnoreCase)
                ? string.Empty : " -> " + r.LandedTag)
                + " 文件 / files=" + r.Files + " 字节 / bytes=" + r.Bytes.ToString("N0", CultureInfo.InvariantCulture)
                + " " + where + (string.IsNullOrEmpty(r.Reason) ? string.Empty : " · " + r.Reason);
        }

        // 本机当前可见的卷：指纹 -> 盘符（FingerprintOf 与 PortableIndexExpectation 同一套口径）
        // The volumes visible right now, mapped from fingerprint to drive letter, using the same recipe as
        // PortableIndexExpectation.
        private static Dictionary<string, string> LocalVolumeIndex()
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (DriveInfo di in DriveInfo.GetDrives())
                {
                    try
                    {
                        if (!di.IsReady) continue;
                        if (di.DriveType == DriveType.NoRootDirectory) continue;
                    }
                    catch { continue; }
                    PortableIndexExpectation e = PortableIndexExpectation.FromDrive(di.Name);
                    string fp = e.ResolveFingerprint();
                    if (!map.ContainsKey(fp)) map[fp] = di.Name.TrimEnd('\\');
                }
            }
            catch { }
            return map;
        }

        // ---- manifest 解析（结构固定，按括号层级扫描，不引入通用 JSON 解析器）----
        // Manifest parsing. The structure is fixed, so it is scanned by bracket depth instead of introducing a general
        // JSON parser.
        private static List<ParsedVolume> ParseVolumes(string manifest)
        {
            var list = new List<ParsedVolume>();
            string arrayBody = ExtractArrayAfter(manifest, "volumes");
            if (arrayBody == null) return list;
            foreach (string obj in SplitObjects(arrayBody))
            {
                var pv = new ParsedVolume();
                IndexPackage.ManifestVolume v = pv.Manifest;
                v.Tag = Json.GetString(obj, "tag", string.Empty);
                v.BuiltAt = Json.GetString(obj, "builtAt", string.Empty);
                v.Entries = Json.GetLong(obj, "entries", 0);
                v.Notes = Json.GetLong(obj, "notes", 0);

                string fpBody = ExtractObjectAfter(obj, "fingerprint");
                if (fpBody != null)
                {
                    v.Serial = Json.GetString(fpBody, "serial", string.Empty);
                    v.FileSystem = Json.GetString(fpBody, "fs", string.Empty);
                    v.TotalBytes = Json.GetLong(fpBody, "totalBytes", 0);
                    v.Label = Json.GetString(fpBody, "label", string.Empty);
                }

                string filesBody = ExtractArrayAfter(obj, "files");
                if (filesBody != null)
                {
                    foreach (string f in SplitObjects(filesBody))
                    {
                        var mf = new IndexPackage.ManifestFile();
                        mf.Name = Json.GetString(f, "name", string.Empty);
                        mf.Bytes = Json.GetLong(f, "bytes", 0);
                        mf.Sha256 = Json.GetString(f, "sha256", string.Empty);
                        if (mf.Name.Length > 0) v.Files.Add(mf);
                    }
                }

                pv.TagMatchesFingerprint = string.Equals(v.Tag, IndexPackage.DeriveTag(v), StringComparison.OrdinalIgnoreCase);
                list.Add(pv);
            }
            return list;
        }

        // 取出 "key": [ ... ] 的方括号内文本 / the text inside the brackets of "key": [ ... ]
        private static string ExtractArrayAfter(string json, string key)
        {
            int i = json.IndexOf("\"" + key + "\"", StringComparison.Ordinal);
            if (i < 0) return null;
            int lb = json.IndexOf('[', i);
            if (lb < 0) return null;
            int depth = 0;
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
                if (c == '[') depth++;
                else if (c == ']')
                {
                    depth--;
                    if (depth == 0) return json.Substring(lb + 1, p - lb - 1);
                }
            }
            return null;
        }

        private static string ExtractObjectAfter(string json, string key)
        {
            int i = json.IndexOf("\"" + key + "\"", StringComparison.Ordinal);
            if (i < 0) return null;
            int lb = json.IndexOf('{', i);
            if (lb < 0) return null;
            int depth = 0;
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
                if (c == '{') depth++;
                else if (c == '}')
                {
                    depth--;
                    if (depth == 0) return json.Substring(lb + 1, p - lb - 1);
                }
            }
            return null;
        }

        // 把数组体按顶层对象切开 / split an array body into its top level objects
        private static List<string> SplitObjects(string body)
        {
            var list = new List<string>();
            int depth = 0;
            int start = -1;
            bool inString = false;
            for (int p = 0; p < body.Length; p++)
            {
                char c = body[p];
                if (inString)
                {
                    if (c == '\\') { p++; continue; }
                    if (c == '"') inString = false;
                    continue;
                }
                if (c == '"') { inString = true; continue; }
                if (c == '{')
                {
                    if (depth == 0) start = p;
                    depth++;
                }
                else if (c == '}')
                {
                    depth--;
                    if (depth == 0 && start >= 0)
                    {
                        list.Add(body.Substring(start, p - start + 1));
                        start = -1;
                    }
                }
            }
            return list;
        }
    }
}
