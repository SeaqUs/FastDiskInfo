// NotifyBus.cs - 跨进程气泡信令（托盘存活心跳 + 通知请求）/ cross process balloon signalling
// 为什么要有它 / why this file exists:
//   托盘（--tray 进程）与扫描（--daemon 进程 / --once 子进程）可能是两个进程。扫描结束时想弹气泡，
//   过去直接 new 一个 NotifyIcon —— 于是托盘本体之外会短暂多出一个图标（2026-12-02 管理员报的 bug）。
//   这里给出两条不建第二个图标的通道：
//     · 托盘每 2 秒写 <out>\_state\tray.alive.json（pid + at）证明自己活着；
//     · 扫描结束若看到托盘心跳新鲜，就写一条 <out>\_state\notify-request.json（原子写），自己不建任何图标；
//     · 托盘在自己 2 秒轮询里消费该请求，用**它自己的** NotifyIcon 弹气泡，然后删掉请求。
//   The tray (a --tray process) and the scan (a --daemon process or an --once child) may be two different processes.
//   Showing a balloon used to mean creating a NotifyIcon on the spot, which briefly added a second icon next to the real
//   tray one (the bug reported on 2026-12-02). This file provides two channels that never create a second icon: the tray
//   writes a liveness heartbeat every two seconds, a finished scan writes a single notification request when that
//   heartbeat is fresh, and the tray consumes the request in its own two second poll and shows the balloon through its own
//   NotifyIcon before deleting the request.
// 幂等 / idempotency:
//   · 请求文件只有一个槽位（同名文件原子替换），同一批扫描只会留下最新一条，绝不会堆积；
//   · 每条请求带 id 与 createdAt，托盘按 id 去重、按 age 丢弃过期请求（默认 5 分钟）。
//   · The request file is a single slot (the same name, atomically replaced), so one batch leaves exactly one entry and
//     nothing piles up. Every request carries an id and a creation time; the tray deduplicates by id and discards requests
//     older than five minutes.
using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace FastDiskInfo
{
    // 一条通知请求 / one notification request
    internal sealed class NotifyRequest
    {
        internal string Id = string.Empty;
        internal string Title = string.Empty;
        internal string Text = string.Empty;
        // info / warning：只影响气泡的提示样式，与托盘图标状态无关
        // info or warning; it only affects the balloon style and has nothing to do with the tray icon state
        internal string Level = "info";
        internal string CreatedAt = string.Empty;
        internal DateTime CreatedUtc;
    }

    internal static class NotifyBus
    {
        internal const string AliveFileName = "tray.alive.json";
        internal const string RequestFileName = "notify-request.json";

        // 托盘心跳新鲜度阈值：托盘每 2 秒写一次，10 秒还没更新就认为托盘不在了
        // how fresh the tray heartbeat must be: the tray writes every two seconds, so ten seconds of silence means gone
        internal const int AliveFreshMs = 10000;

        // 请求过期时间：超过就没有提示价值了（例如托盘在扫描结束后很久才起来），直接丢弃
        // request age limit: a request older than this is no longer useful (the tray may have started long after the scan)
        // and is dropped
        internal const int RequestMaxAgeMs = 300000;

        internal static string StateDir(string outRoot)
        {
            if (string.IsNullOrEmpty(outRoot)) return string.Empty;
            return Path.Combine(outRoot, "_state");
        }

        internal static string AlivePath(string outRoot)
        {
            string dir = StateDir(outRoot);
            return string.IsNullOrEmpty(dir) ? string.Empty : Path.Combine(dir, AliveFileName);
        }

        internal static string RequestPath(string outRoot)
        {
            string dir = StateDir(outRoot);
            return string.IsNullOrEmpty(dir) ? string.Empty : Path.Combine(dir, RequestFileName);
        }

        // 托盘写存活心跳（每 2 秒一次）/ the tray writes its liveness heartbeat, once every two seconds
        internal static void WriteAlive(string outRoot)
        {
            WriteAliveAt(outRoot, DateTime.UtcNow);
        }

        // 测试用：指定心跳时间，便于造出「过期心跳」/ test helper: stamp the heartbeat explicitly so a stale one can be built
        internal static void WriteAliveAt(string outRoot, DateTime atUtc)
        {
            string path = AlivePath(outRoot);
            if (string.IsNullOrEmpty(path)) return;
            try
            {
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                var sb = new StringBuilder();
                sb.Append("{\n");
                sb.Append("  \"pid\": ").Append(System.Diagnostics.Process.GetCurrentProcess().Id.ToString(CultureInfo.InvariantCulture)).Append(",\n");
                sb.Append("  \"at\": ").Append(Json.Quote(Iso(atUtc))).Append("\n");
                sb.Append("}\n");
                WriteTextAtomic(path, sb.ToString());
            }
            catch (Exception ex)
            {
                Log.Warn("[notify] 写托盘心跳失败 / cannot write the tray heartbeat: " + ex.GetType().Name + ": " + ex.Message);
            }
        }

        // 托盘退出时清掉心跳：让扫描立刻知道「没有托盘了」，从而走回退路径
        // the tray clears its heartbeat on exit so a scan immediately knows there is no tray and takes the fallback path
        internal static void ClearAlive(string outRoot)
        {
            string path = AlivePath(outRoot);
            if (string.IsNullOrEmpty(path)) return;
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }

        // 托盘是否活着：只看心跳时间戳（不与 pid 比对，pid 可能被系统复用，时间戳更直接）
        // whether the tray is alive: the timestamp alone decides; the pid is not compared because pids get reused and the
        // timestamp is the more direct evidence
        internal static bool IsTrayAlive(string outRoot, out long ageMs)
        {
            ageMs = -1;
            string path = AlivePath(outRoot);
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;
            try
            {
                string text = ReadTextShared(path);
                if (string.IsNullOrEmpty(text)) return false;
                string at = Json.GetString(text, "at", string.Empty);
                DateTime stamp;
                if (!TryParseIso(at, out stamp)) return false;
                ageMs = (long)(DateTime.UtcNow - stamp).TotalMilliseconds;
                if (ageMs < 0) ageMs = 0;   // 时钟回拨等异常情况当作「刚写过」
                return ageMs <= AliveFreshMs;
            }
            catch
            {
                return false;
            }
        }

        // 写一条通知请求（原子替换同一个槽位）/ write one request, atomically replacing the single slot
        internal static string WriteRequest(string outRoot, string title, string text, bool warning)
        {
            string path = RequestPath(outRoot);
            if (string.IsNullOrEmpty(path)) return null;
            try
            {
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                DateTime now = DateTime.UtcNow;
                string id = now.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture) + "-" +
                            Guid.NewGuid().ToString("n").Substring(0, 8);
                var sb = new StringBuilder();
                sb.Append("{\n");
                sb.Append("  \"id\": ").Append(Json.Quote(id)).Append(",\n");
                sb.Append("  \"title\": ").Append(Json.Quote(title ?? string.Empty)).Append(",\n");
                sb.Append("  \"text\": ").Append(Json.Quote(text ?? string.Empty)).Append(",\n");
                sb.Append("  \"level\": ").Append(Json.Quote(warning ? "warning" : "info")).Append(",\n");
                sb.Append("  \"createdAt\": ").Append(Json.Quote(Iso(now))).Append("\n");
                sb.Append("}\n");
                WriteTextAtomic(path, sb.ToString());
                return id;
            }
            catch (Exception ex)
            {
                Log.Warn("[notify] 写通知请求失败 / cannot write the notification request: " + ex.GetType().Name + ": " + ex.Message);
                return null;
            }
        }

        // 读一条请求；文件不存在或解析不出标题就返回 null（留给调用方回退）
        // reads one request; returns null when the file is missing or has no usable title so the caller can fall back
        internal static NotifyRequest ReadRequest(string outRoot)
        {
            string path = RequestPath(outRoot);
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
            try
            {
                string text = ReadTextShared(path);
                if (string.IsNullOrEmpty(text)) return null;
                var req = new NotifyRequest();
                req.Id = Json.GetString(text, "id", string.Empty);
                req.Title = Json.GetString(text, "title", string.Empty);
                req.Text = Json.GetString(text, "text", string.Empty);
                req.Level = Json.GetString(text, "level", "info");
                req.CreatedAt = Json.GetString(text, "createdAt", string.Empty);
                System.Globalization.DateTimeStyles styles =
                    System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal;
                DateTime stamp;
                if (!DateTime.TryParse(req.CreatedAt, CultureInfo.InvariantCulture, styles, out stamp)) stamp = DateTime.MinValue;
                req.CreatedUtc = stamp;
                if (string.IsNullOrEmpty(req.Title)) return null;
                return req;
            }
            catch
            {
                return null;
            }
        }

        // 请求是否还没过期 / whether the request is still fresh enough to show
        internal static bool IsRequestFresh(NotifyRequest req, DateTime nowUtc)
        {
            if (req == null) return false;
            if (req.CreatedUtc == DateTime.MinValue) return false;
            double ageMs = (nowUtc - req.CreatedUtc).TotalMilliseconds;
            return ageMs <= RequestMaxAgeMs && ageMs >= -60000;   // 允许 1 分钟的时钟偏差
        }

        // 删掉请求：只在 id 仍然匹配时删，避免把「刚到的新请求」误删
        // deletes the request only when the id still matches, so a request that just arrived is never removed by mistake
        internal static void DeleteRequest(string outRoot, string expectedId)
        {
            string path = RequestPath(outRoot);
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
            try
            {
                if (!string.IsNullOrEmpty(expectedId))
                {
                    string text = ReadTextShared(path);
                    string current = string.IsNullOrEmpty(text) ? string.Empty : Json.GetString(text, "id", string.Empty);
                    if (!string.Equals(current, expectedId, StringComparison.Ordinal)) return;
                }
                File.Delete(path);
            }
            catch (Exception ex)
            {
                Log.Warn("[notify] 删除通知请求失败 / cannot delete the notification request: " + ex.Message);
            }
        }

        // ---- 内部工具 / internals ----
        private static string Iso(DateTime utc)
        {
            return utc.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
        }

        private static bool TryParseIso(string text, out DateTime value)
        {
            value = DateTime.MinValue;
            if (string.IsNullOrEmpty(text)) return false;
            return DateTime.TryParse(text, CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal,
                out value);
        }

        private static string ReadTextShared(string path)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var reader = new StreamReader(fs, new UTF8Encoding(false)))
            {
                return reader.ReadToEnd();
            }
        }

        // 原子写：先 .tmp 再替换；受限令牌沙箱下 File.Replace 可能被拒，退回拷贝
        // atomic write: temporary file then replace, falling back to a copy because the restricted token sandbox may deny
        // File.Replace
        private static void WriteTextAtomic(string path, string text)
        {
            string temp = path + ".tmp";
            File.WriteAllText(temp, text, new UTF8Encoding(false));
            try
            {
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            catch (Exception)
            {
                File.Copy(temp, path, true);
                try { File.Delete(temp); } catch { }
            }
        }
    }
}
