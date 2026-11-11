// EngineSelector.cs - 引擎决策树 / engine decision tree
// 规则 / rules:
//   1) 显式 --engine everything/direct 优先，但 everything 不可用时必须降级而不是报错退出
//   2) auto：Everything 可用 + 数据库已加载 + 该卷 totitems > 0 → everything，否则 direct
//   1) an explicit --engine wins, but an unavailable everything engine must degrade instead of failing
//   2) auto: everything is available, the db is loaded and the volume returns totitems > 0 → everything, otherwise direct
using System;
using System.Globalization;

namespace FastDiskInfo
{
    internal sealed class EngineDecision
    {
        internal string Engine = "direct";
        internal string Reason = string.Empty;
        internal uint EverythingTotal;
        internal bool EverythingAvailable;
        internal bool DbLoaded;

        internal string Describe()
        {
            return string.Format(CultureInfo.InvariantCulture,
                "engine={0} reason='{1}' everything_available={2} db_loaded={3} totitems={4}",
                Engine, Reason, EverythingAvailable, DbLoaded, EverythingTotal);
        }
    }

    internal static class EngineSelector
    {
        // 对指定卷决定用哪个引擎 / decide the engine for one volume
        internal static EngineDecision Decide(string drive, string forcedEngine, int timeoutMs, string subtree)
        {
            var d = new EngineDecision();
            d.EverythingAvailable = EverythingClient.IsAvailable();

            // FD-09：带 --subtree 时 Everything 引擎无法表达子树约束（它只会整卷翻页），必须强制直枚举，
            // 否则 --subtree 会被静默忽略、整卷被扫一遍（实测 12.8 万条 / 120 秒）。
            // FD-09: with --subtree the Everything engine cannot express the constraint (it pages the whole volume),
            // so force the direct engine; otherwise --subtree would be silently ignored and the whole volume scanned.
            if (!string.IsNullOrEmpty(subtree))
            {
                d.Engine = "direct";
                d.Reason = "--subtree requires the direct engine (Everything cannot scope a subtree)";
                return d;
            }

            // 显式指定直枚举：不需要探测 Everything / explicit direct: no probe needed
            if (string.Equals(forcedEngine, "direct", StringComparison.OrdinalIgnoreCase))
            {
                d.Engine = "direct";
                d.Reason = "forced by --engine direct";
                return d;
            }

            if (!d.EverythingAvailable)
            {
                d.Engine = "direct";
                d.Reason = "everything unavailable (window not found)";
                return d;
            }

            using (EverythingClient client = EverythingClient.TryCreate())
            {
                if (client == null)
                {
                    d.Engine = "direct";
                    d.Reason = "everything client not available: " + (EverythingClient.LastCreateError ?? "unknown");
                    return d;
                }

                client.QueryTimeoutMs = timeoutMs;
                d.DbLoaded = client.IsDbLoaded();

                if (!d.DbLoaded)
                {
                    if (string.Equals(forcedEngine, "everything", StringComparison.OrdinalIgnoreCase))
                    {
                        d.Engine = "direct";
                        d.Reason = "forced everything but the db is not loaded yet";
                    }
                    else
                    {
                        d.Engine = "direct";
                        d.Reason = "everything db not loaded";
                    }
                    return d;
                }

                try
                {
                    d.EverythingTotal = client.QueryTotal(drive, EverythingClient.MATCHPATH, EverythingClient.REQ_NAME, timeoutMs);
                }
                catch (Exception ex)
                {
                    d.Engine = "direct";
                    d.Reason = "everything query failed: " + ex.GetType().Name;
                    return d;
                }

                if (d.EverythingTotal > 0)
                {
                    d.Engine = "everything";
                    d.Reason = "probe returned totitems=" + d.EverythingTotal;
                }
                else
                {
                    d.Engine = "direct";
                    d.Reason = "probe returned totitems=0 (volume not indexed by everything)";
                }
                return d;
            }
        }
    }
}
