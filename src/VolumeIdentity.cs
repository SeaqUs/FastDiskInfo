// VolumeIdentity.cs - 卷身份：盘符 + 卷序列号 / volume identity: drive letter plus volume serial number
// 为什么需要它 / why this exists:
//   只按「盘符 + 卷标」命名时，同一个读卡器先后插入两块 exFAT 卡会得到同一个名字（E_exFAT），
//   结果第二块盘的索引与笔记直接覆盖第一块，而且状态文件按盘符字母索引，程序认为「还是同一块盘」。
//   卷序列号（GetVolumeInformationW 的 dwVolumeSerialNumber）随格式化生成、跨插拔稳定、同型号同容量也能区分，
//   把它拼进目录名 / 笔记前缀 / 状态文件名，就能让两块盘彻底互不干扰。
//   Naming only by "drive letter + label" makes two exFAT cards used in the same card reader collide (E_exFAT):
//   the second card overwrites the first card's index and notes, and the per-letter state file makes the daemon
//   believe it is the same volume. The volume serial number is assigned at format time, survives replugging and
//   distinguishes two identical drives, so putting it into the directory name, note prefix and state file names
//   keeps every physical volume strictly separate.
using System;
using System.Collections.Generic;
using System.IO;

namespace FastDiskInfo
{
    internal static class VolumeIdentity
    {
        // 取不到序列号时的占位：明确写成 na 而不是悄悄退回旧格式，否则又会撞名
        // placeholder when the serial cannot be read; never silently fall back to the old naming, that collides again
        internal const string NoSerial = "na";

        // 测试钩子（仅自动化测试使用，生产不要设置）：伪造序列号 / 伪造卷标 / 退回旧命名
        // test hooks used by the automated tests only (do not set them in production)
        internal static string FakeSerial;
        internal static string FakeLabel;
        internal static bool LegacyTag;

        private static readonly HashSet<string> s_warned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 盘符字母（大写）/ the drive letter in upper case
        internal static string Letter(string drive)
        {
            if (string.IsNullOrEmpty(drive)) return "?";
            return drive.Substring(0, 1).ToUpperInvariant();
        }

        // 8 位十六进制卷序列号；取不到返回 na 并告警（每块盘只告警一次）
        // eight hex digits of the volume serial; "na" plus a warning when unavailable (once per drive)
        internal static string Serial8(string drive)
        {
            if (!string.IsNullOrEmpty(FakeSerial)) return FakeSerial.Trim().ToUpperInvariant();

            string letter = Letter(drive);
            string serial = DirectEnumerator.VolumeSerial(ArgParser.DriveRoot(letter + ":"));
            if (string.IsNullOrEmpty(serial) || string.Equals(serial, NoSerial, StringComparison.OrdinalIgnoreCase))
            {
                lock (s_warned)
                {
                    if (s_warned.Add(letter))
                    {
                        Log.Warn("[volume] 取不到卷序列号，卷标识退化为 na（两块同标签盘仍可能相撞）/ cannot read the volume serial, " +
                                 "the identifier falls back to \"na\" and two identically labelled drives may still collide: " + letter);
                    }
                }
                return NoSerial;
            }
            return serial.ToUpperInvariant();
        }

        // 状态文件 / 清单 / 断点队列的键：与卷 tag 完全一致（2026-12-03 去盘符）
        // key used for the state file, inventory and note manifest: identical to the volume tag (letter removed 2026-12-03)
        internal static string Key(string drive)
        {
            return Tag(drive);
        }

        // 清洗卷标里对 Obsidian 非法的字符；与 Render.Sanitize 保持同一套规则（此处单独实现以免相互依赖）
        // sanitize the label for Obsidian file names; same rule set as Render.Sanitize, duplicated to avoid a cycle
        private static string SanitizeTagPart(string raw, int maxLen)
        {
            if (string.IsNullOrEmpty(raw)) return "_";
            var sb = new System.Text.StringBuilder(raw.Length);
            foreach (char c in raw)
            {
                switch (c)
                {
                    case '[': case ']': case '#': case '|': case '^': case ':':
                    case '*': case '?': case '"': case '<': case '>': case '\\': case '/':
                        sb.Append('_');
                        break;
                    default:
                        sb.Append(char.IsControl(c) ? '_' : c);
                        break;
                }
            }
            string s = sb.ToString().Trim();
            if (s.Length == 0) return "_";
            if (s.Length > maxLen) s = s.Substring(0, maxLen);
            return s;
        }
        // 卷目录名 = 笔记前缀 = 状态文件键（2026-12-03 起不再含盘符：盘符会变，序列号才是身份）
        // 正常：<清洗后卷标或文件系统>_<serial8>，例如 exFAT_6E8BB28F
        // 序列号取不到或全 0：<卷标>_<总容量GB>G_<文件系统>，例如 P123_31G_exFAT（身份退化，但同样不含盘符）
        // The volume directory name, note prefix and state key. Since 2026-12-03 they no longer contain the drive letter
        // because the letter changes while the serial number is the real identity:
        //   normal: <sanitized label or filesystem>_<serial8>, for example exFAT_6E8BB28F
        //   no usable serial: <label>_<total GB>G_<filesystem>, for example P123_31G_exFAT (weaker identity, still letter free)
        internal const string ZeroSerial = "00000000";

        // 卷信息辅助：总容量与文件系统（FakeLabel 生效时仍要读真实文件系统，否则测试与生产两头都不对）
        // Volume information helpers: total size and filesystem. They read the real values even when FakeLabel is set,
        // otherwise neither the tests nor production would be right.
        private static long TotalBytesOf(string letter)
        {
            try { return new DriveInfo(letter).TotalSize; } catch { return 0; }
        }

        private static string FormatOf(string letter)
        {
            try { return new DriveInfo(letter).DriveFormat; } catch { return string.Empty; }
        }

        // 序列号是否可用（8 位十六进制且不是全 0）/ whether the serial is usable (eight hex digits, not all zeros)
        internal static bool IsUsableSerial(string serial)
        {
            if (string.IsNullOrEmpty(serial) || serial.Length != 8) return false;
            if (string.Equals(serial, ZeroSerial, StringComparison.OrdinalIgnoreCase)) return false;
            foreach (char c in serial)
            {
                if (!Uri.IsHexDigit(c)) return false;
            }
            return true;
        }

        internal static string Tag(string drive)
        {
            string letter = Letter(drive);
            string label = FakeLabel;
            string format = string.Empty;
            long totalBytes = 0;
            if (label == null)
            {
                try
                {
                    var di = new DriveInfo(letter);
                    label = di.VolumeLabel;
                    format = di.DriveFormat;
                    totalBytes = di.TotalSize;
                }
                catch
                {
                    // 取不到卷信息时退回文件系统名 / fall back to the filesystem name when volume info is unavailable
                    label = string.Empty;
                }
            }
            else
            {
                // 测试钩子给了假卷标：文件系统与容量仍读真盘，避免两种模式口径不一致
                // the test hook supplied a fake label, so the format and size still come from the real drive
                format = FormatOf(letter);
                totalBytes = TotalBytesOf(letter);
            }

            string suffix = !string.IsNullOrWhiteSpace(label) ? label : format;
            if (string.IsNullOrWhiteSpace(suffix)) suffix = "volume";

            string head = SanitizeTagPart(suffix, 24);
            if (LegacyTag)
            {
                // 负对照专用：故意退回旧命名（盘符_卷标），用来证明用例会变红
                // negative control only: deliberately fall back to the old naming so the tests can be shown to fail
                return letter + "_" + head;
            }

            return DeriveTag(label, format, Serial8(drive), totalBytes);
        }

        // 纯函数版命名规则：给定卷标 / 文件系统 / 序列号 / 总容量即可算出 tag，不需要盘在场。
        // 迁移包导入时正是用它——包里只有指纹，盘可能没插在本机，也要能算出「本机会用的」那个 tag。
        // The naming rule as a pure function: label, filesystem, serial and total size are enough and the drive itself is
        // not needed. The package import uses exactly this, because a package only carries a fingerprint while its tag
        // still has to be reproduced even when the disk is not plugged in.
        internal static string DeriveTag(string label, string fileSystem, string serial, long totalBytes)
        {
            string suffix = !string.IsNullOrWhiteSpace(label) ? label : fileSystem;
            if (string.IsNullOrWhiteSpace(suffix)) suffix = "volume";
            string head = SanitizeTagPart(suffix, 24);

            if (IsUsableSerial(serial)) return head + "_" + serial.ToUpperInvariant();

            string fs = string.IsNullOrWhiteSpace(fileSystem) ? "fs" : SanitizeTagPart(fileSystem, 12);

            // 容量也取不到（网盘挂载如 CloudDrive 常报错或给 0）：绝不允许产出 `P123_0G_exFAT` 这种看着像「0 GB 的盘」的
            // 误导性名字，退化成 <卷标>_na_<文件系统>，并（每个卷标一次）记一条 WARN。
            // The size is unavailable as well (network mounts such as CloudDrive often throw or report zero). A misleading name
            // like P123_0G_exFAT, which reads as a zero gigabyte disk, must never be produced, so the tag degrades to
            // <label>_na_<filesystem> and a warning is logged once per name.
            if (totalBytes <= 0)
            {
                string degraded = head + "_na_" + fs;
                lock (s_warned)
                {
                    if (s_warned.Add("size:" + degraded))
                    {
                        Log.Warn("[volume] 卷容量读不到（网盘挂载常见），卷标识退化为 " + degraded +
                                 "；仍不含盘符、同一块盘反复挂载得到同一个名字 / cannot read the volume size, common for network " +
                                 "mounts; the identifier degrades to " + degraded + ", which still carries no drive letter and " +
                                 "stays stable across remounts");
                    }
                }
                return degraded;
            }

            // 序列号不可用：改用「卷标_总容量G_文件系统」；容量向上取整，避免 0G
            // the serial is unusable, so fall back to label plus total gigabytes plus filesystem; the size is rounded up
            // so a small volume never shows up as zero
            long gb = (totalBytes + (1L << 30) - 1) >> 30;
            return head + "_" + gb.ToString(System.Globalization.CultureInfo.InvariantCulture) + "G_" + fs;
        }

        // 撞名消解：同标签的另一块盘已经占了 <out>\<tag> 或它的状态文件，就依次尝试 _2、_3……
        // 判定「这个槽位是不是我的」：槽位既没有目录也没有状态文件 = 空，可以用；否则读它状态里的 root，
        // 序列号与我相同才算我的（不存在的 root 视为占用，宁可换槽也不覆盖别人的数据）。
        // Collision resolution: when another volume already occupies <out>\<tag> (directory or state file) the code tries
        // _2, _3 and so on. A slot is mine when it is empty, or when the serial recorded in its state root equals mine;
        // an unreadable root counts as occupied, because taking another volume's slot is never acceptable.
        internal static string TagForOutRoot(string drive, string outRoot)
        {
            string baseTag = Tag(drive);
            if (string.IsNullOrEmpty(outRoot)) return baseTag;
            string serial = Serial8(drive);
            for (int n = 1; n <= 99; n++)
            {
                string candidate = n == 1 ? baseTag
                    : baseTag + "_" + n.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (SlotIsMine(outRoot, candidate, serial)) return candidate;
            }
            return baseTag + "_99";
        }

        private static bool SlotIsMine(string outRoot, string tag, string serial)
        {
            string dir = Path.Combine(outRoot, tag);
            string statePath = Path.Combine(outRoot, "_state", tag + ".state.json");
            bool dirExists = Directory.Exists(dir);
            bool stateExists = File.Exists(statePath);
            if (!dirExists && !stateExists) return true;

            // 槽位被占：读它的 root，比对序列号 / the slot is taken, so compare the serial of the recorded root
            if (!stateExists) return false;
            string root = string.Empty;
            try
            {
                string text = File.ReadAllText(statePath, System.Text.Encoding.UTF8);
                root = Json.GetString(text, "root", string.Empty);
            }
            catch { return false; }
            if (string.IsNullOrEmpty(root)) return false;
            string otherSerial;
            try { otherSerial = DirectEnumerator.VolumeSerial(root); }
            catch { return false; }
            return string.Equals(otherSerial, serial, StringComparison.OrdinalIgnoreCase);
        }
    }
}
