// ScanPolicy.cs - 扫描策略的可测判定（纯函数，便于表驱动自测）
// Scan policy predicates, kept as pure functions so they can be table-tested from --selftest
// 背景 / background:
//   全新空 NTFS 盘根下只有 Windows 自己生成的 System Volume Information（还有 $RECYCLE.BIN、found.000 这类），
//   遍历它们必然 E_ACCESSDENIED。旧实现把这类拒绝计入枚举错误，再用「错误率 >= 10%」判 interrupted，
//   于是 dirsDone=2 / errorDirs=1（50%）把空盘直接判成 interrupted，索引永远建不出来。
//   A brand new empty NTFS volume only holds folders Windows creates itself (System Volume Information,
//   $RECYCLE.BIN, found.000). Enumerating them always fails with E_ACCESSDENIED. The old code counted those as
//   enumeration errors and applied a ">= 10% errors means interrupted" rule, so dirsDone=2 / errorDirs=1 (50%)
//   marked every empty volume interrupted and its index could never be built.
using System;
using System.Globalization;
using System.IO;

namespace FastDiskInfo
{
    internal static class ScanPolicy
    {
        // 错误率规则启用所需的最小目录样本数：样本太小时比例没有统计意义（空盘只有 2 个目录）
        // minimum directory sample before the error-rate rule applies at all; with two directories the ratio is noise
        internal const int MinDirsForErrorRate = 20;

        // 已知的 Windows 自动生成保护目录（按目录名精确匹配，大小写不敏感）
        // known Windows-generated protected directories, matched on the exact directory name, case-insensitive
        private static readonly string[] s_protectedNames = new string[]
        {
            "System Volume Information",
            "$RECYCLE.BIN",
            "found.000",
        };

        // 目录名是否属于「已知保护目录」。只认这几个精确名字，绝不把任意拒绝访问都当跳过——
        // 真实权限问题（例如某个用户目录读不了）仍必须计入枚举错误，否则会把「扫描不完整」掩盖掉。
        // Whether the directory name is one of the known protected ones. Only these exact names qualify; an arbitrary
        // access denial is never treated as a skip, otherwise real permission problems would be hidden as completeness.
        internal static bool IsKnownProtectedDir(string dirName)
        {
            if (string.IsNullOrEmpty(dirName)) return false;
            // 先去掉尾部分隔符，否则 'K:\X\' 取叶子会得到空串（自测抓到的边角）
            // strip trailing separators first, otherwise the leaf of 'K:\X\' comes out empty (caught by the self test)
            string name = dirName.TrimEnd('\\', '/');
            int cut = name.LastIndexOfAny(new char[] { '\\', '/' });
            if (cut >= 0) name = name.Substring(cut + 1);
            name = name.Trim();
            if (name.Length == 0) return false;
            for (int i = 0; i < s_protectedNames.Length; i++)
            {
                if (string.Equals(name, s_protectedNames[i], StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        // 错误率是否已经高到必须判 interrupted。
        // 规则：样本不足（目录数 < MinDirsForErrorRate）时一律不启用——空盘只有 2 个目录，1 个失败就是 50%，
        // 这个比例不携带任何信息。样本足够时仍按「错误数 * 10 >= 目录数」（即 >= 10%）判定。
        // Whether the error rate is high enough to force the interrupted state. The rule is disabled when the sample is
        // too small (fewer than MinDirsForErrorRate directories) because an empty volume has two directories and one
        // failure already reads as 50%, which carries no information. With a large enough sample the >= 10% rule applies.
        internal static bool IsErrorRateTooHigh(int errorDirs, int dirsDone)
        {
            if (errorDirs <= 0) return false;
            if (dirsDone < MinDirsForErrorRate) return false;
            return errorDirs * 10 >= dirsDone;
        }

        // 卷指纹的字段数：v2|类型|卷标|文件系统|总容量|序列号
        // field count of a volume fingerprint: v2|type|label|filesystem|totalSize|serial
        internal const int FingerprintFields = 6;

        // 指纹里「总容量」字段的下标 / index of the total-size field inside a fingerprint
        private const int FingerprintSizeIndex = 4;

        // 比较两个卷指纹是否代表同一块盘。
        // 关键例外：网络盘（CloudDrive/WinFsp 之类）未就绪时 TotalSize 读出来是 0，就绪后变成真实容量，
        // 于是「上次存 0、这次是 26 TB」被判成换了盘，白扫一遍 1.46 TB（实测 2026-11-20、11-21 各一次）。
        // 因此任一侧容量字段为 0 时该字段视为「未知」、不参与比较，其余字段仍必须完全一致；
        // 两侧都非 0 且容量不同 = 真的换了盘，仍然必须重扫，换盘识别不能丢。
        // Compares two volume fingerprints to decide whether they describe the same disk.
        // Key exception: a network volume (CloudDrive/WinFsp and the like) reports TotalSize 0 while it is not ready and
        // its real capacity once it is, so "0 stored last time, 26 TB now" looked like a different disk and wasted a
        // 1.46 TB rescan (measured 2026-11-20 and 2026-11-21). A zero on either side therefore means "unknown" for that
        // one field; every other field must still match exactly. Two non-zero capacities that differ mean a genuinely
        // different disk and still force a rescan, so swap detection is not weakened.
        internal static bool FingerprintEqual(string stored, string current)
        {
            // 任一侧缺失一律按「无法证明相同」处理：宁可多扫一次，也不要用空指纹跳过该卷
            // a missing side cannot prove equality: a rescan is cheaper than skipping a volume on an empty fingerprint
            if (string.IsNullOrEmpty(stored) || string.IsNullOrEmpty(current)) return false;
            if (string.Equals(stored, current, StringComparison.Ordinal)) return true;

            string[] a = stored.Split('|');
            string[] b = current.Split('|');
            if (a.Length != FingerprintFields || b.Length != FingerprintFields) return false;

            for (int i = 0; i < FingerprintFields; i++)
            {
                if (i == FingerprintSizeIndex)
                {
                    long sizeA;
                    long sizeB;
                    bool parsedA = long.TryParse(a[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out sizeA);
                    bool parsedB = long.TryParse(b[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out sizeB);
                    // 解析不出来就退回逐字比较：垃圾串不能被当成「未知」而放过
                    // fall back to a literal comparison when the field is not numeric; garbage must not count as unknown
                    if (!parsedA || !parsedB)
                    {
                        if (!string.Equals(a[i], b[i], StringComparison.Ordinal)) return false;
                        continue;
                    }
                    if (sizeA == 0 || sizeB == 0) continue;   // 容量未知，跳过该字段 / capacity unknown, skip this field
                    if (sizeA != sizeB) return false;
                    continue;
                }
                if (!string.Equals(a[i], b[i], StringComparison.Ordinal)) return false;
            }
            return true;
        }

        // 固定盘 / 可移动盘的定期刷新：上次扫描收尾时间距现在超过阈值小时数即到期。
        // 语义要点（与需求严格对齐）：maxAgeHours<=0 表示禁用、恒为 false；finishedAt 缺失表示「不是一次完成的扫描」，
        // 交给现有的「非 complete 就扫」逻辑判断，这里不重复判；finishedAt 落在未来（时钟回拨或脏数据）一律视为未到期，
        // 否则时间异常会导致无限重扫。边界取「大于等于」：差 360 小时、阈值 360 小时即到期。
        // Periodic refresh for fixed and removable volumes: the scan is due once finishedAt is older than the threshold.
        // Contract: maxAgeHours<=0 disables the rule and always returns false; a missing finishedAt means "not a completed
        // scan" and is left to the existing "not complete means scan" path; a finishedAt in the future (clock skew or dirty
        // data) never counts as due, otherwise a broken clock would loop rescans forever. The comparison is inclusive, so
        // exactly 360 hours against a 360 hour threshold is due.
        internal static bool IsScanDueForAge(DateTime finishedAtUtc, DateTime nowUtc, double maxAgeHours)
        {
            if (maxAgeHours <= 0) return false;
            if (finishedAtUtc == DateTime.MinValue) return false;
            if (finishedAtUtc > nowUtc) return false;
            return (nowUtc - finishedAtUtc).TotalHours >= maxAgeHours;
        }

        // 同上，输入是状态文件里的 ISO 时间字符串；解析不了按「未到期」处理，绝不因为脏数据就触发重扫
        // Same rule with the ISO string from the state file; an unparsable value counts as "not due" so dirty data cannot
        // trigger a rescan
        internal static bool IsScanDueForAgeIso(string finishedAtIso, DateTime nowUtc, double maxAgeHours)
        {
            double hours;
            if (!TryGetScanAgeHours(finishedAtIso, nowUtc, out hours)) return false;
            return hours >= maxAgeHours;
        }

        // 把 ISO 收尾时间换算成「距今多少小时」；空串、解析失败、未来时间一律返回 false（调用方按未到期处理）
        // Converts the ISO finish time into age hours; empty, unparsable or future values return false so callers treat
        // them as not due
        internal static bool TryGetScanAgeHours(string finishedAtIso, DateTime nowUtc, out double hours)
        {
            hours = 0;
            if (string.IsNullOrEmpty(finishedAtIso)) return false;
            DateTime parsed;
            if (!DateTime.TryParse(finishedAtIso, CultureInfo.InvariantCulture,
                                   DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out parsed))
            {
                return false;
            }
            if (parsed > nowUtc) return false;
            hours = (nowUtc - parsed).TotalHours;
            return true;
        }

        // 定期刷新只作用于固定盘与可移动盘：网络盘仍走 NetworkRescanHours（默认 6 小时），
        // 把 15 天阈值套到网盘上反而比现有的 6 小时更慢，所以这里显式排除
        // The periodic refresh applies to fixed and removable volumes only. Network volumes keep NetworkRescanHours
        // (6 hours by default); a 15 day threshold would refresh them less often than today, so they are excluded here.
        internal static bool IsAgeRefreshScope(DriveType type)
        {
            return type == DriveType.Fixed || type == DriveType.Removable;
        }
    }
}
