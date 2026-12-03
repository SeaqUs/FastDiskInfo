using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace FastDiskInfo
{
    // 最小 ZIP 读写（store 模式，不压缩）：只用 .NET 4.0 就有的基础类型，不引入 System.IO.Compression.FileSystem，
    // 也不改 build.ps1 的引用列表，保证「免安装单文件 + 系统自带 .NET 4.x」这条产品约束不被破坏。
    // A minimal store-only ZIP reader and writer built on nothing but the BCL types that .NET 4.0 already has. It avoids
    // System.IO.Compression.FileSystem and any change to the reference list in build.ps1, which keeps the product
    // constraint (a single portable exe on the system .NET 4.x) intact.
    internal static class ZipStore
    {
        internal sealed class Entry
        {
            internal string Name;
            internal byte[] Data;
            internal Entry(string name, byte[] data) { Name = name; Data = data; }
        }

        internal sealed class ZipError : Exception
        {
            internal ZipError(string message) : base(message) { }
        }

        private static readonly uint[] s_crcTable = BuildCrcTable();

        private static uint[] BuildCrcTable()
        {
            var table = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                uint c = i;
                for (int k = 0; k < 8; k++)
                {
                    c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
                }
                table[i] = c;
            }
            return table;
        }

        internal static uint Crc32(byte[] data)
        {
            uint crc = 0xFFFFFFFFu;
            if (data != null)
            {
                foreach (byte b in data) crc = s_crcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
            }
            return crc ^ 0xFFFFFFFFu;
        }

        // 固定的 DOS 时间戳（1980-01-01 00:00），让同样的输入产生同样的包，便于比对与复现
        // a fixed DOS timestamp (1980-01-01 00:00) so identical input produces an identical package, which keeps packages
        // comparable and reproducible
        private const ushort DosTime = 0;
        private const ushort DosDate = 0x0021;

        internal static byte[] Build(IList<Entry> entries)
        {
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms, new UTF8Encoding(false)))
            {
                var offsets = new long[entries.Count];
                var crcs = new uint[entries.Count];
                for (int i = 0; i < entries.Count; i++)
                {
                    Entry e = entries[i];
                    byte[] name = Encoding.UTF8.GetBytes(e.Name.Replace('\\', '/'));
                    uint crc = Crc32(e.Data);
                    crcs[i] = crc;
                    offsets[i] = ms.Position;
                    w.Write(0x04034b50u);
                    w.Write((ushort)20);        // version needed / version needed to extract
                    w.Write((ushort)0x0800);    // UTF-8 名字标志 / the name is UTF-8
                    w.Write((ushort)0);         // method: store / store only
                    w.Write(DosTime);
                    w.Write(DosDate);
                    w.Write(crc);
                    w.Write((uint)e.Data.Length);
                    w.Write((uint)e.Data.Length);
                    w.Write((ushort)name.Length);
                    w.Write((ushort)0);
                    w.Write(name);
                    w.Write(e.Data);
                }

                long centralStart = ms.Position;
                for (int i = 0; i < entries.Count; i++)
                {
                    Entry e = entries[i];
                    byte[] name = Encoding.UTF8.GetBytes(e.Name.Replace('\\', '/'));
                    w.Write(0x02014b50u);
                    w.Write((ushort)20);
                    w.Write((ushort)20);
                    w.Write((ushort)0x0800);
                    w.Write((ushort)0);
                    w.Write(DosTime);
                    w.Write(DosDate);
                    w.Write(crcs[i]);
                    w.Write((uint)e.Data.Length);
                    w.Write((uint)e.Data.Length);
                    w.Write((ushort)name.Length);
                    w.Write((ushort)0);
                    w.Write((ushort)0);
                    w.Write((ushort)0);
                    w.Write((ushort)0);
                    w.Write((uint)0);
                    w.Write((uint)offsets[i]);
                    w.Write(name);
                }
                long centralSize = ms.Position - centralStart;

                w.Write(0x06054b50u);
                w.Write((ushort)0);
                w.Write((ushort)0);
                w.Write((ushort)entries.Count);
                w.Write((ushort)entries.Count);
                w.Write((uint)centralSize);
                w.Write((uint)centralStart);
                w.Write((ushort)0);
                w.Flush();
                return ms.ToArray();
            }
        }

        internal static List<Entry> Parse(byte[] zip)
        {
            var list = new List<Entry>();
            if (zip == null || zip.Length < 22) throw new ZipError("包为空或过短 / the package is empty or too short");

            // 从尾部找 EOCD / locate the end of central directory record from the tail
            int eocd = -1;
            for (int i = zip.Length - 22; i >= 0 && i >= zip.Length - 22 - 65535; i--)
            {
                if (BitConverter.ToUInt32(zip, i) == 0x06054b50u) { eocd = i; break; }
            }
            if (eocd < 0) throw new ZipError("找不到中央目录（不是有效 zip）/ no central directory, not a valid zip file");

            int count = BitConverter.ToUInt16(zip, eocd + 10);
            uint cdSize = BitConverter.ToUInt32(zip, eocd + 12);
            uint cdOffset = BitConverter.ToUInt32(zip, eocd + 16);
            if (cdOffset + cdSize > (uint)zip.Length) throw new ZipError("中央目录越界（包被截断）/ the central directory runs past the end, truncated package");

            int p = (int)cdOffset;
            for (int n = 0; n < count; n++)
            {
                if (p + 46 > zip.Length || BitConverter.ToUInt32(zip, p) != 0x02014b50u)
                {
                    throw new ZipError("中央目录项损坏 / a central directory entry is damaged");
                }
                ushort method = BitConverter.ToUInt16(zip, p + 10);
                uint crc = BitConverter.ToUInt32(zip, p + 16);
                uint csize = BitConverter.ToUInt32(zip, p + 20);
                uint usize = BitConverter.ToUInt32(zip, p + 24);
                int nameLen = BitConverter.ToUInt16(zip, p + 28);
                int extraLen = BitConverter.ToUInt16(zip, p + 30);
                int commentLen = BitConverter.ToUInt16(zip, p + 32);
                uint localOffset = BitConverter.ToUInt32(zip, p + 42);
                string name = Encoding.UTF8.GetString(zip, p + 46, nameLen);
                p += 46 + nameLen + extraLen + commentLen;

                if (method != 0) throw new ZipError("只支持 store 模式（包可能被第三方工具重压）/ only the store method is supported, the package seems repacked by a third party tool");
                if (localOffset + 30 > (uint)zip.Length || BitConverter.ToUInt32(zip, (int)localOffset) != 0x04034b50u)
                {
                    throw new ZipError("本地头损坏 / the local header is damaged: " + name);
                }
                int lNameLen = BitConverter.ToUInt16(zip, (int)localOffset + 26);
                int lExtraLen = BitConverter.ToUInt16(zip, (int)localOffset + 28);
                int dataStart = (int)localOffset + 30 + lNameLen + lExtraLen;
                if (dataStart + (int)csize > zip.Length) throw new ZipError("数据越界 / the data runs past the end: " + name);

                var data = new byte[csize];
                Buffer.BlockCopy(zip, dataStart, data, 0, (int)csize);
                if (data.Length != usize) throw new ZipError("长度不符 / the length does not match: " + name);
                if (Crc32(data) != crc) throw new ZipError("CRC 校验失败（包内数据被改过）/ CRC mismatch, the package content was modified: " + name);
                list.Add(new Entry(name, data));
            }
            return list;
        }
    }

    // 索引迁移包（导出 / 导入）：把一台机器的索引搬到另一台，关键匹配只认卷指纹（序列号 + 文件系统 + 总容量 + 卷标），
    // 不认盘符、不认目录名。命名已经去盘符，因此盘不在场时也能安全落地。
    // The index migration package: moves one machine's index to another one. Matching relies only on the volume fingerprint
    // (serial, filesystem, total size and label) and never on a drive letter or a directory name. The naming no longer
    // carries a drive letter, so landing a volume whose disk is not plugged in is safe as well.
    internal static class IndexPackage
    {
        internal const int FormatVersion = 1;
        internal const string Extension = ".fdipkg";
        internal const string ManifestName = "manifest.json";
        internal const string VolumePrefix = "volumes/";
        internal const string NotesPrefix = "notes/";

        // 负对照开关：把包内 SHA-256 校验短路掉，用来证明「篡改必须被拦下」的用例会变红
        // Negative control: short circuits the per-file SHA-256 check so the "tampering must be refused" case can be shown
        // to fail. Never set this outside the self test.
        internal static bool DisableShaCheckForTest;

        internal sealed class ManifestFile
        {
            internal string Name = string.Empty;   // 包内相对路径 / the path inside the package
            internal long Bytes;
            internal string Sha256 = string.Empty;
        }

        internal sealed class ManifestVolume
        {
            internal string Serial = string.Empty;
            internal string FileSystem = string.Empty;
            internal long TotalBytes;
            internal string Label = string.Empty;
            internal string Tag = string.Empty;
            internal string BuiltAt = string.Empty;
            internal long Entries;
            internal long Notes;
            internal string FragText = string.Empty;
            internal List<ManifestFile> Files = new List<ManifestFile>();
        }

        internal sealed class Report
        {
            internal List<string> Lines = new List<string>();
            internal List<string> Warnings = new List<string>();
            internal int Ok;
            internal int Skipped;
            internal int Replaced;
            internal int Added;
            internal int Failed;
            internal long Bytes;
            internal bool DryRun;
            internal int ExitCode { get { return Failed == 0 ? 0 : 8; } }
        }

        // ---- 指纹与 tag 推导 / fingerprint and tag derivation ----

        internal static string FingerprintOf(ManifestVolume v)
        {
            return PortableIndexExpectation.BuildFingerprint(v.Serial, v.Label, v.FileSystem, v.TotalBytes);
        }

        // 由指纹推出新命名的 tag（与 VolumeIdentity.Tag 同一套规则）——篡改 serial 后 tag 会与指纹不符，导入据此拒绝
        // Derives the new style tag from the fingerprint, using exactly the same rule as VolumeIdentity.Tag. Tampering with
        // the serial therefore makes the tag disagree with the fingerprint, which is how the import refuses such a package.
        internal static string DeriveTag(ManifestVolume v)
        {
            return VolumeIdentity.DeriveTag(v.Label, v.FileSystem, v.Serial, v.TotalBytes);
        }

        internal static string Sha256Of(byte[] data)
        {
            using (var sha = SHA256.Create())
            {
                return BitConverter.ToString(sha.ComputeHash(data)).Replace("-", string.Empty);
            }
        }

        // ---- 导出 / export ----

        // spec 是盘符（如 "F" / "F:"）或 "all"；只读源索引，写完立刻回读包内每个文件的 SHA-256 与源比对
        // spec is a drive letter ("F" or "F:") or "all". The source index is read only, and right after writing, every
        // packaged file is read back and compared with the source by SHA-256.
        internal static Report Export(string outRoot, string spec, string packagePath)
        {
            var report = new Report();
            string stateDir = Path.Combine(outRoot, "_state");
            string fragDir = Path.Combine(stateDir, "volumes");
            if (!Directory.Exists(stateDir))
            {
                report.Failed++;
                report.Warnings.Add("输出根里没有 _state，未导出 / the output root has no _state, nothing exported: " + outRoot);
                return report;
            }

            bool all = string.Equals(spec, "all", StringComparison.OrdinalIgnoreCase);
            string wantedTag = null;
            if (!all)
            {
                // 参数既可以是盘符（F / F:），也可以直接给卷 tag（盘没插时最有用）
                // the argument is either a drive letter (F or F:) or a volume tag, which is what people need when the disk
                // is not plugged in
                string bare = spec.TrimEnd(':', '\\', '/');
                if (bare.Length == 1 && char.IsLetter(bare[0]))
                {
                    // 用本机当前引擎算 tag：导出不依赖目录里写了什么名字
                    // the tag comes from the local engine, so the export never depends on the names that happen to be on disk
                    wantedTag = VolumeIdentity.TagForOutRoot(bare + ":", outRoot);
                }
                else if (bare.Length > 0 && bare.IndexOf(':') < 0 && !bare.Contains("\\"))
                {
                    wantedTag = bare;
                }
                else
                {
                    report.Failed++;
                    report.Warnings.Add("卷参数非法，应为盘符、卷 tag 或 all / the volume argument must be a drive letter, a " +
                                        "volume tag or \"all\": " + spec);
                    return report;
                }
            }

            var entries = new List<ZipStore.Entry>();
            var manifestVolumes = new List<ManifestVolume>();

            string[] volumeDirs;
            try { volumeDirs = Directory.GetDirectories(outRoot); }
            catch (Exception ex)
            {
                report.Failed++;
                report.Warnings.Add("无法枚举输出根 / cannot enumerate the output root: " + ex.Message);
                return report;
            }

            foreach (string dir in volumeDirs)
            {
                string tag = Path.GetFileName(dir);
                // 只导卷目录：跳过下划线开头的保留目录 / only volume directories: reserved underscore names are skipped
                if (tag.StartsWith("_", StringComparison.Ordinal)) continue;
                if (tag.Contains(".stale-") || tag.Contains(".preimport-") || tag.Contains(".premigrate-")) continue;
                if (!all && !string.Equals(tag, wantedTag, StringComparison.OrdinalIgnoreCase)) continue;

                var vol = new ManifestVolume();
                vol.Tag = tag;
                if (!TryReadFingerprint(stateDir, tag, vol))
                {
                    // 没有状态文件就没有指纹，无法匹配，跳过并说明 / without a state file there is no fingerprint to match
                    report.Skipped++;
                    report.Warnings.Add("缺少状态文件，跳过该卷 / no state file, volume skipped: " + tag);
                    continue;
                }
                vol.BuiltAt = ReadStateString(stateDir, tag, "finishedAt", string.Empty);
                vol.FragText = ReadFragText(fragDir, outRoot, tag);

                // 笔记 / the notes
                foreach (string note in EnumerateTopLevelNotes(dir))
                {
                    byte[] body = File.ReadAllBytes(note);
                    string name = VolumePrefix + tag + "/" + NotesPrefix + Path.GetFileName(note);
                    vol.Files.Add(new ManifestFile { Name = name, Bytes = body.Length, Sha256 = Sha256Of(body) });
                    entries.Add(new ZipStore.Entry(name, body));
                    vol.Notes++;
                    report.Bytes += body.Length;
                }

                // 清单与状态 / the inventory and the state file
                AddOne(entries, vol, Path.Combine(stateDir, tag + ".inventory.jsonl"), VolumePrefix + tag + "/inventory.jsonl", report);
                AddOne(entries, vol, Path.Combine(stateDir, tag + ".state.json"), VolumePrefix + tag + "/state.json", report);

                // 「全部设备」那一行 / the "all devices" fragment
                if (!string.IsNullOrEmpty(vol.FragText))
                {
                    byte[] frag = Encoding.UTF8.GetBytes(vol.FragText);
                    string fragName = tag + ".frag";
                    vol.Files.Add(new ManifestFile { Name = fragName, Bytes = frag.Length, Sha256 = Sha256Of(frag) });
                    entries.Add(new ZipStore.Entry(fragName, frag));
                    report.Bytes += frag.Length;
                }

                vol.Entries = CountInventoryLines(Path.Combine(stateDir, tag + ".inventory.jsonl"));
                manifestVolumes.Add(vol);
                report.Lines.Add("导出 / export " + tag + ": 文件 / files=" + vol.Notes + " 条目 / entries=" +
                                 vol.Entries.ToString("N0", CultureInfo.InvariantCulture) +
                                 " 指纹 / fingerprint=" + FingerprintOf(vol));
                report.Ok++;
            }

            if (manifestVolumes.Count == 0)
            {
                report.Failed++;
                report.Warnings.Add(all ? "输出根里没有可导出的卷 / no volume to export in the output root"
                                        : "找不到该盘对应的卷目录（盘未插入或尚未扫描）/ no volume directory matches that drive");
                return report;
            }

            // manifest 自身完整性：把「路径:sha256」按名字排序后整体再算一次 SHA-256，任何条目被增删改都会露馅
            // manifest integrity: the sorted "path:sha256" list is hashed once more, so any entry added, removed or edited
            // changes the digest
            string digest = DigestOf(manifestVolumes);
            string manifest = BuildManifest(manifestVolumes, digest);
            entries.Insert(0, new ZipStore.Entry(ManifestName, Encoding.UTF8.GetBytes(manifest)));

            try
            {
                string parent = Path.GetDirectoryName(Path.GetFullPath(packagePath));
                if (!string.IsNullOrEmpty(parent) && !Directory.Exists(parent)) Directory.CreateDirectory(parent);
                File.WriteAllBytes(packagePath, ZipStore.Build(entries));
            }
            catch (Exception ex)
            {
                report.Failed++;
                report.Warnings.Add("写包失败 / cannot write the package: " + ex.GetType().Name + ": " + ex.Message);
                return report;
            }

            // 写完立刻回读校验：包内每个文件的 SHA-256 必须与源一致
            // read the package back at once: every packaged file must match the source by SHA-256
            try
            {
                List<ZipStore.Entry> back = ZipStore.Parse(File.ReadAllBytes(packagePath));
                var byName = new Dictionary<string, ZipStore.Entry>(StringComparer.OrdinalIgnoreCase);
                foreach (ZipStore.Entry e in back) byName[e.Name] = e;
                int checkedFiles = 0;
                foreach (ManifestVolume v in manifestVolumes)
                {
                    foreach (ManifestFile f in v.Files)
                    {
                        ZipStore.Entry e;
                        if (!byName.TryGetValue(f.Name, out e))
                        {
                            report.Failed++;
                            report.Warnings.Add("回读缺少文件 / the package is missing a file: " + f.Name);
                            continue;
                        }
                        string actual = Sha256Of(e.Data);
                        if (!string.Equals(actual, f.Sha256, StringComparison.OrdinalIgnoreCase))
                        {
                            report.Failed++;
                            report.Warnings.Add("回读 SHA-256 不符 / SHA-256 mismatch on read back: " + f.Name);
                        }
                        checkedFiles++;
                    }
                }
                report.Lines.Add("回读校验 / read back verified: 文件 / files=" + checkedFiles +
                                 " 包大小 / package=" + new FileInfo(packagePath).Length.ToString("N0", CultureInfo.InvariantCulture) + " B");
            }
            catch (Exception ex)
            {
                report.Failed++;
                report.Warnings.Add("回读校验失败 / the read back check failed: " + ex.GetType().Name + ": " + ex.Message);
            }
            return report;
        }

        private static void AddOne(List<ZipStore.Entry> entries, ManifestVolume vol, string sourcePath, string packageName, Report report)
        {
            if (!File.Exists(sourcePath)) return;
            byte[] body = File.ReadAllBytes(sourcePath);
            vol.Files.Add(new ManifestFile { Name = packageName, Bytes = body.Length, Sha256 = Sha256Of(body) });
            entries.Add(new ZipStore.Entry(packageName, body));
            report.Bytes += body.Length;
        }

        private static IEnumerable<string> EnumerateTopLevelNotes(string dir)
        {
            var list = new List<string>();
            try
            {
                foreach (string f in Directory.GetFiles(dir, "*.md")) list.Add(f);
            }
            catch { }
            list.Sort(StringComparer.OrdinalIgnoreCase);
            return list;
        }

        private static long CountInventoryLines(string path)
        {
            if (!File.Exists(path)) return 0;
            try
            {
                // 清单是 gzip 压缩的 JSONL：交给现成的读取器，只统计条目数
                // the inventory is a gzipped JSONL file, so the existing reader is used and only the entry count is needed
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var gz = new System.IO.Compression.GZipStream(fs, System.IO.Compression.CompressionMode.Decompress))
                using (var sr = new StreamReader(gz, Encoding.UTF8))
                {
                    long n = 0;
                    string line;
                    bool first = true;
                    while ((line = sr.ReadLine()) != null)
                    {
                        if (first) { first = false; if (line.StartsWith("{", StringComparison.Ordinal) && line.Contains("\"formatVersion\"")) continue; }
                        if (line.Length > 0) n++;
                    }
                    return n;
                }
            }
            catch { return 0; }
        }

        private static bool TryReadFingerprint(string stateDir, string tag, ManifestVolume vol)
        {
            string path = Path.Combine(stateDir, tag + ".state.json");
            if (!File.Exists(path)) return false;
            string text;
            try { text = File.ReadAllText(path, Encoding.UTF8); }
            catch { return false; }
            vol.Serial = Json.GetString(text, "serial", string.Empty);
            vol.FileSystem = Json.GetString(text, "fileSystem", string.Empty);
            vol.Label = Json.GetString(text, "label", string.Empty);
            vol.TotalBytes = Json.GetLong(text, "totalBytes", 0);
            // 指纹四要素齐全才算可匹配 / all four parts are needed before a fingerprint may be used for matching
            return !string.IsNullOrEmpty(vol.Serial) && !string.IsNullOrEmpty(vol.FileSystem) && vol.TotalBytes > 0;
        }

        private static string ReadStateString(string stateDir, string tag, string key, string fallback)
        {
            string path = Path.Combine(stateDir, tag + ".state.json");
            if (!File.Exists(path)) return fallback;
            try { return Json.GetString(File.ReadAllText(path, Encoding.UTF8), key, fallback); }
            catch { return fallback; }
        }

        private static string ReadFragText(string fragDir, string outRoot, string tag)
        {
            string a = Path.Combine(fragDir, tag + ".frag");
            if (File.Exists(a)) { try { return File.ReadAllText(a, Encoding.UTF8); } catch { } }
            string b = Path.Combine(outRoot, tag + ".frag");
            if (File.Exists(b)) { try { return File.ReadAllText(b, Encoding.UTF8); } catch { } }
            return string.Empty;
        }

        internal static string DigestOf(List<ManifestVolume> volumes)
        {
            var sb = new StringBuilder();
            sb.Append("formatVersion=").Append(FormatVersion.ToString(CultureInfo.InvariantCulture)).Append('\n');
            foreach (ManifestVolume v in volumes)
            {
                sb.Append(FingerprintOf(v)).Append('\n');
                var names = new List<string>();
                foreach (ManifestFile f in v.Files) names.Add(f.Name + ":" + f.Sha256);
                names.Sort(StringComparer.OrdinalIgnoreCase);
                foreach (string n in names) sb.Append(n).Append('\n');
            }
            return Sha256Of(Encoding.UTF8.GetBytes(sb.ToString()));
        }

        private static string BuildManifest(List<ManifestVolume> volumes, string digest)
        {
            var sb = new StringBuilder();
            sb.Append("{\n");
            sb.Append("  \"formatVersion\": ").Append(FormatVersion.ToString(CultureInfo.InvariantCulture)).Append(",\n");
            sb.Append("  \"toolVersion\": ").Append(Json.Quote(Program.AppVersion)).Append(",\n");
            sb.Append("  \"exportedAt\": ").Append(Json.Quote(DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture))).Append(",\n");
            sb.Append("  \"sourceMachine\": ").Append(Json.Quote(Environment.MachineName)).Append(",\n");
            sb.Append("  \"manifestDigest\": ").Append(Json.Quote(digest)).Append(",\n");
            sb.Append("  \"volumes\": [\n");
            for (int i = 0; i < volumes.Count; i++)
            {
                ManifestVolume v = volumes[i];
                sb.Append("    {\n");
                sb.Append("      \"tag\": ").Append(Json.Quote(v.Tag)).Append(",\n");
                sb.Append("      \"builtAt\": ").Append(Json.Quote(v.BuiltAt)).Append(",\n");
                sb.Append("      \"entries\": ").Append(v.Entries.ToString(CultureInfo.InvariantCulture)).Append(",\n");
                sb.Append("      \"notes\": ").Append(v.Notes.ToString(CultureInfo.InvariantCulture)).Append(",\n");
                sb.Append("      \"fingerprint\": { \"serial\": ").Append(Json.Quote(v.Serial))
                  .Append(", \"fs\": ").Append(Json.Quote(v.FileSystem))
                  .Append(", \"totalBytes\": ").Append(v.TotalBytes.ToString(CultureInfo.InvariantCulture))
                  .Append(", \"label\": ").Append(Json.Quote(v.Label)).Append(" },\n");
                sb.Append("      \"files\": [\n");
                for (int j = 0; j < v.Files.Count; j++)
                {
                    ManifestFile f = v.Files[j];
                    sb.Append("        { \"name\": ").Append(Json.Quote(f.Name))
                      .Append(", \"bytes\": ").Append(f.Bytes.ToString(CultureInfo.InvariantCulture))
                      .Append(", \"sha256\": ").Append(Json.Quote(f.Sha256)).Append(" }");
                    sb.Append(j + 1 < v.Files.Count ? ",\n" : "\n");
                }
                sb.Append("      ]\n");
                sb.Append(i + 1 < volumes.Count ? "    },\n" : "    }\n");
            }
            sb.Append("  ]\n}\n");
            return sb.ToString();
        }
    }
}
