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
using System.Collections.Generic;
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
        // 续跑收尾前的一致性校验：返回 null 表示通过，否则返回拒绝原因。
        // 背景（2026-11-28 线上事故）：C: 的 partial 状态里 counters 是 Everything 分页口径写下的脏值
        // （bytes 1.29 TB，超过该卷 488 GB 总容量），而 queue 里 push 全 done，于是 resume 一行没扫就
        // 把这个脏值当最终结果标 complete。物理上任何一卷的字节总和都不可能显著超过卷容量，这条不等式是硬闸门。
        // Consistency check before a resumed run is allowed to finish; null means OK, otherwise the refusal reason.
        // Background (live incident 2026-11-28): the C: partial state carried counters written by the Everything
        // paging path (bytes 1.29 TB against a 488 GB volume) while every queued push was already done, so the
        // resume scanned nothing and marked that dirty value complete. A volume's total byte count can never
        // meaningfully exceed the volume size, which makes that inequality a hard gate.
        internal static string ResumeCountersProblem(long files, long folders, long bytes, long doneDirs, long volumeBytes)
        {
            // 已扫目录数是最低证据：文件 + 目录数不该少于已完成的目录数
            // the number of finished directories is the floor: files plus folders cannot be below it
            if (doneDirs > 0 && files + folders < doneDirs)
            {
                return "计数少于已扫目录数 / counters below the number of finished directories: files+" +
                       "folders=" + (files + folders).ToString(CultureInfo.InvariantCulture) +
                       " done_dirs=" + doneDirs.ToString(CultureInfo.InvariantCulture);
            }
            // 卷容量是硬上界：留 5% 余量给「扫描期间卷在膨胀」与簇对齐误差
            // the volume size is a hard ceiling; 5% covers a volume growing during the scan and cluster rounding
            if (volumeBytes > 0 && bytes > volumeBytes + volumeBytes / 20)
            {
                return "字节数超过卷容量 / byte count exceeds the volume size: bytes=" +
                       bytes.ToString(CultureInfo.InvariantCulture) + " volume=" +
                       volumeBytes.ToString(CultureInfo.InvariantCulture);
            }
            return null;
        }

        // 守护 spawn 子进程时的引擎参数：返回 null 表示「不传 --engine」，保留 --once 自己的默认判定。
        // 背景：整盘走 Everything 分页时，每取一页都要重建 240 万条结果集，实测 C: 跑 27 分钟只推进 38 MB
        // 索引、Everything 自身吃满单核；直枚举同一卷 245 秒。所以整盘默认强制直枚举，子树仍保留原有判定。
        // The engine argument the daemon passes when spawning a child; null means "pass no --engine" so the
        // child keeps its own default decision. Background: paging a whole volume through Everything rebuilds a
        // 2.4M-row result set per page (C: advanced 38 MB in 27 minutes and pinned one core), while the direct
        // enumerator finished the same volume in 245 seconds. Whole volumes therefore default to direct; subtrees
        // keep the previous behaviour.
        internal static string ResolveSpawnEngine(string configured, bool hasSubtree, out string source)
        {
            string mode = NormalizeScanEngine(configured, false);
            if (mode == "direct")
            {
                source = "config/direct";
                return "direct";
            }
            if (mode == "everything")
            {
                // 不传参数：Everything 不可用时子进程还能自己回退直枚举，写死 everything 会把回退路径堵掉
                // nothing is passed, so the child can still fall back to the direct engine when Everything is
                // unavailable; passing everything explicitly would remove that fallback
                source = "config/everything（不传，保留回退 / keep fallback）";
                return null;
            }
            if (hasSubtree)
            {
                source = "auto/子树保留默认判定 / subtree keeps the default";
                return null;
            }
            source = "auto/整盘强制直枚举 / whole volume forced to direct";
            return "direct";
        }

        // scanEngine 取值归一：只认 auto / everything / direct，其他一律当 auto 并留一条 WARN
        // normalise scanEngine: only auto, everything and direct are accepted, anything else becomes auto with a WARN
        internal static string NormalizeScanEngine(string configured, bool warn)
        {
            if (string.IsNullOrEmpty(configured)) return "auto";
            string mode = configured.Trim().ToLowerInvariant();
            if (mode == "auto" || mode == "everything" || mode == "direct") return mode;
            if (warn)
            {
                Log.Warn("[config] scanEngine 取值非法，已按 auto 处理 / scanEngine is not a known value, treated as auto: " + configured);
            }
            return "auto";
        }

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

        // 卷指纹的字段数：v3|类型|卷标|文件系统|总容量|序列号|可用空间
        // field count of a volume fingerprint: v3|type|label|filesystem|totalSize|serial|freeBytes
        internal const int FingerprintFields = 7;

        // 指纹里「总容量」字段的下标 / index of the total-size field inside a fingerprint
        private const int FingerprintSizeIndex = 4;

        // 指纹里「可用空间」字段的下标（v3 新增）/ index of the free-bytes field added in v3
        private const int FingerprintFreeIndex = 6;

        // 可用空间字段的占位符：常驻盘、网盘、以及读取失败时都填它
        // placeholder of the free-bytes field: used for persistent volumes, network volumes and read failures
        internal const string FingerprintFreePlaceholder = "-";

        // 真实卷指纹形状判定结果 / the verdict for the live fingerprint shape check
        internal struct LiveShapeResult
        {
            // 判定是否通过 / whether the shape check passed
            internal bool Ok;
            // 是否见到「固定盘/可移动盘带数字末字段」/ whether a numeric last field was seen on a local volume
            internal bool SawNumber;
            // 本机是否存在网盘卷 / whether a network volume exists on this machine
            internal bool SawNetworkVolume;
            // 网盘末字段是否就是占位符 / whether the network volume ended in the placeholder
            internal bool SawNetworkPlaceholder;
        }

        // 真实卷指纹形状的纯函数判定：输入每块盘的类型与末字段，得出是否通过。
        // 规则：固定盘/可移动盘必须至少有一个带数字末字段；网盘必须带 "-" 占位。
        // 关键：机器上没有网盘时该分支按 SKIP 处理（Ok 不受它影响），否则在只有固定盘的 CI runner 上
        // 这条用例会假红，而且永远无法证明网盘分支本身是否正确。
        // Pure verdict for the live fingerprint shape: feed it each drive's type and last field.
        // Rule: at least one fixed/removable volume must carry a numeric last field, and a network volume must carry
        // the "-" placeholder. Crucially, a machine without any network volume skips that half (it does not affect Ok),
        // otherwise the case goes falsely red on a runner that only has fixed drives and the network branch could never
        // be proven at all.
        internal static LiveShapeResult EvaluateLiveShape(IList<DriveType> types, IList<string> tails)
        {
            LiveShapeResult result = new LiveShapeResult();
            result.Ok = false;
            if (types == null || tails == null) return result;
            int count = types.Count < tails.Count ? types.Count : tails.Count;
            for (int i = 0; i < count; i++)
            {
                string tail = tails[i] == null ? string.Empty : tails[i];
                bool placeholder = tail.Length == 0 ||
                                   string.Equals(tail, FingerprintFreePlaceholder, StringComparison.Ordinal);
                if (types[i] == DriveType.Network)
                {
                    result.SawNetworkVolume = true;
                    if (placeholder) result.SawNetworkPlaceholder = true;
                }
                else if (types[i] == DriveType.Fixed || types[i] == DriveType.Removable)
                {
                    if (!placeholder) result.SawNumber = true;
                }
            }
            result.Ok = result.SawNumber && (!result.SawNetworkVolume || result.SawNetworkPlaceholder);
            return result;
        }

        // 指纹里是否该填「可用空间」（而不是占位符）。
        // 规则（管理员 2026-11-26 拍板）：只有「非常驻」的固定盘与可移动盘填真实可用空间——
        // 这样它们的内容/已用空间一变就立刻触发重扫；常驻盘继续走 --max-age-hours 周期复查，
        // 网盘一律不因内容变动触发重扫（同常驻盘口径，改由 --max-age-hours 管辖）。
        // Whether the fingerprint carries the real free bytes instead of the placeholder.
        // Rule (decided 2026-11-26): only non-persistent fixed and removable volumes record the real free bytes, so
        // any change to their used space triggers an immediate rescan; persistent volumes keep the periodic
        // --max-age-hours refresh, and network volumes never rescan on content changes at all.
        internal static bool FingerprintUsesFreeBytes(DriveType type, bool persistent)
        {
            if (persistent) return false;
            return type == DriveType.Fixed || type == DriveType.Removable;
        }

        // 构造函数化指纹（纯函数，便于表驱动自测）。
        // 参数 includeFreeBytes 决定末字段写真实可用空间还是 "-" 占位符。
        // Builds a fingerprint as a pure function so the table-driven self test can drive it directly.
        // includeFreeBytes decides whether the last field is the real free space or the "-" placeholder.
        internal static string VolumeFingerprint(string type, string label, string fileSystem, long totalSize,
                                                string serial, long freeBytes, bool includeFreeBytes)
        {
            string last = includeFreeBytes
                ? freeBytes.ToString(CultureInfo.InvariantCulture)
                : FingerprintFreePlaceholder;
            return string.Format(CultureInfo.InvariantCulture, "v3|{0}|{1}|{2}|{3}|{4}|{5}",
                type ?? string.Empty, label ?? string.Empty, fileSystem ?? string.Empty, totalSize,
                serial ?? string.Empty, last);
        }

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
                if (i == FingerprintFreeIndex)
                {
                    // 占位符（常驻盘 / 网盘 / 读取失败）一律视为「未知」，不参与比较：
                    // 这样「读不到可用空间」绝不会被误判成「内容变了」而触发全量重扫。
                    // The placeholder (persistent volume, network volume, or a read failure) means "unknown" and is
                    // skipped, so failing to read the free space can never look like a content change.
                    if (IsFreePlaceholder(a[i]) || IsFreePlaceholder(b[i])) continue;
                    long freeA;
                    long freeB;
                    bool parsedFreeA = long.TryParse(a[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out freeA);
                    bool parsedFreeB = long.TryParse(b[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out freeB);
                    // 解析不出来退回逐字比较：垃圾串不能被当成「未知」而放过
                    // fall back to a literal comparison when the field is not numeric; garbage must not count as unknown
                    if (!parsedFreeA || !parsedFreeB)
                    {
                        if (!string.Equals(a[i], b[i], StringComparison.Ordinal)) return false;
                        continue;
                    }
                    if (freeA != freeB) return false;
                    continue;
                }
                if (!string.Equals(a[i], b[i], StringComparison.Ordinal)) return false;
            }
            return true;
        }

        // 可用空间字段是不是占位符（空串也按占位符处理，宁可少判一次变化也不要误扫）
        // Whether the free-bytes field is a placeholder; an empty value counts as one too, so a missing value can
        // never force a spurious rescan
        private static bool IsFreePlaceholder(string field)
        {
            if (string.IsNullOrEmpty(field)) return true;
            return string.Equals(field, FingerprintFreePlaceholder, StringComparison.Ordinal);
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

        // 定期刷新的生效范围：固定盘、可移动盘，以及网盘。
        // 2026-11-26 规则变更：网盘不再走 --network-rescan-hours（原默认 6 小时），改由 --max-age-hours 统一管辖
        // （本机 360 小时 = 15 天），与常驻盘同一口径；因此 Network 已纳入本范围。
        // Scope of the periodic refresh: fixed, removable and network volumes.
        // Rule change on 2026-11-26: network volumes no longer follow --network-rescan-hours (6 hours by default) but
        // are governed by --max-age-hours (360 hours = 15 days here) exactly like persistent volumes, so Network is
        // inside this scope now.
        internal static bool IsAgeRefreshScope(DriveType type)
        {
            return type == DriveType.Fixed || type == DriveType.Removable || type == DriveType.Network;
        }
    }
}
