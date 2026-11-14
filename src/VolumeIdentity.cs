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

        // 状态文件 / 清单 / 断点队列的键：<盘符>_<serial8>，例如 C_A1B2C3D4
        // key used for the state file, inventory and note manifest: <letter>_<serial8>, for example C_A1B2C3D4
        internal static string Key(string drive)
        {
            return Letter(drive) + "_" + Serial8(drive);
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
        // 卷目录名 = 笔记前缀：<盘符>_<清洗后卷标或文件系统>_<serial8>，例如 F_exFAT_6E8BB28F
        // volume directory name and note prefix: <letter>_<sanitized label or filesystem>_<serial8>
        internal static string Tag(string drive)
        {
            string letter = Letter(drive);
            string label = FakeLabel;
            string format = string.Empty;
            if (label == null)
            {
                try
                {
                    var di = new DriveInfo(letter);
                    label = di.VolumeLabel;
                    format = di.DriveFormat;
                }
                catch
                {
                    // 取不到卷信息时退回文件系统名 / fall back to the filesystem name when volume info is unavailable
                    label = string.Empty;
                }
            }

            string suffix = !string.IsNullOrWhiteSpace(label) ? label : format;
            if (string.IsNullOrWhiteSpace(suffix)) suffix = "volume";

            string tag = letter + "_" + SanitizeTagPart(suffix, 24);
            if (LegacyTag)
            {
                // 负对照专用：故意退回旧命名（盘符_卷标），用来证明用例会变红
                // negative control only: deliberately fall back to the old naming so the tests can be shown to fail
                return tag;
            }
            return tag + "_" + Serial8(drive);
        }
    }
}
