// Heartbeat.cs - 守护心跳文件 / daemon heartbeat file
// 说明：心跳字段与常见守护型工具的 heartbeat 约定保持一致：
//       pid / at（ISO-8601 UTC）/ 业务状态字段。外部守护可直接按 pid + at 的新鲜度判活。
// Note: the heartbeat fields follow the common daemon convention (pid, uptime, lastBeatAt and similar):
//       pid / at (ISO-8601 UTC) plus business state fields, so an external guardian can judge liveness by pid + freshness.
using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace FastDiskInfo
{
    internal sealed class HeartbeatState
    {
        internal string Version = string.Empty;
        internal DateTime StartedUtc = DateTime.UtcNow;
        internal string LastEventAt = string.Empty;
        internal string LastEvent = string.Empty;
        internal string LastScanDrive = string.Empty;
        internal string LastScanState = string.Empty;
        internal string LastScanStartedAt = string.Empty;
        internal string LastScanFinishedAt = string.Empty;
        internal int PendingScans;
        internal string WatchMode = "poll";
        internal int DrivesManaged;
        internal string LastScanImage = string.Empty;
    }

    internal static class Heartbeat
    {
        // 托盘是否活着：由托盘侧直接置位，心跳写入时原样读出。
        // 为什么不放进 HeartbeatState：状态对象归守护主循环独占（单线程），而托盘跑在另一个线程上，
        // 让两边同时改一个结构体会引入竞态；这里用一个 volatile 布尔，读写都是原子的。
        // Whether the tray is alive: the tray side sets it and the heartbeat writer reads it verbatim.
        // Why not a field of HeartbeatState: that object belongs to the daemon loop alone (single threaded) while the
        // tray lives on another thread, and letting both mutate one structure invites a race. A volatile bool keeps both
        // the read and the write atomic.
        // 语义 / semantics: true 表示本进程内托盘已成功初始化；false 表示没起托盘、或托盘已退出、或初始化失败降级。
        // true means the tray was initialised successfully inside this process; false means it was never started, has
        // already exited, or was degraded after a failed initialisation.
        internal static volatile bool TrayAlive;

        // 写心跳（原子替换，避免读到半个文件）/ write the heartbeat atomically so readers never see a half file
        internal static void Write(string stateDir, HeartbeatState s)
        {
            try
            {
                if (!Directory.Exists(stateDir)) Directory.CreateDirectory(stateDir);
                string path = Path.Combine(stateDir, "fastdiskinfo-heartbeat.json");

                var sb = new StringBuilder();
                sb.Append("{\n");
                sb.Append("  \"pid\": ").Append(System.Diagnostics.Process.GetCurrentProcess().Id.ToString(CultureInfo.InvariantCulture)).Append(",\n");
                sb.Append("  \"at\": ").Append(Json.Quote(DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture))).Append(",\n");
                sb.Append("  \"version\": ").Append(Json.Quote(s.Version)).Append(",\n");
                sb.Append("  \"startedAt\": ").Append(Json.Quote(s.StartedUtc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture))).Append(",\n");
                sb.Append("  \"uptimeSeconds\": ").Append(((int)(DateTime.UtcNow - s.StartedUtc).TotalSeconds).ToString(CultureInfo.InvariantCulture)).Append(",\n");
                sb.Append("  \"watchMode\": ").Append(Json.Quote(s.WatchMode)).Append(",\n");
                // 托盘是否在同一进程里活着：守护脚本与人据此判断「一体化模式是否真的起了托盘」
                // whether the tray is alive inside the same process, so the guardian script and a human can both tell
                // whether the merged mode really did bring the tray up
                sb.Append("  \"trayAlive\": ").Append(TrayAlive ? "true" : "false").Append(",\n");
                sb.Append("  \"drivesManaged\": ").Append(s.DrivesManaged.ToString(CultureInfo.InvariantCulture)).Append(",\n");
                sb.Append("  \"pendingScans\": ").Append(s.PendingScans.ToString(CultureInfo.InvariantCulture)).Append(",\n");
                sb.Append("  \"lastEventAt\": ").Append(Json.Quote(s.LastEventAt)).Append(",\n");
                sb.Append("  \"lastEvent\": ").Append(Json.Quote(s.LastEvent)).Append(",\n");
                sb.Append("  \"lastScan\": {\n");
                sb.Append("    \"drive\": ").Append(Json.Quote(s.LastScanDrive)).Append(",\n");
                sb.Append("    \"state\": ").Append(Json.Quote(s.LastScanState)).Append(",\n");
                sb.Append("    \"startedAt\": ").Append(Json.Quote(s.LastScanStartedAt)).Append(",\n");
                sb.Append("    \"finishedAt\": ").Append(Json.Quote(s.LastScanFinishedAt)).Append(",\n");
                sb.Append("    \"summary\": ").Append(Json.Quote(s.LastScanImage)).Append("\n");
                sb.Append("  }\n");
                sb.Append("}\n");

                string text = sb.ToString();
                string temp = path + ".tmp";
                File.WriteAllText(temp, text, new UTF8Encoding(false));
                try
                {
                    if (File.Exists(path))
                    {
                        File.Replace(temp, path, null);
                    }
                    else
                    {
                        File.Move(temp, path);
                    }
                }
                catch (Exception)
                {
                    // 沙箱 ACL 可能拒绝 Replace / the sandbox ACL may reject Replace
                    File.Copy(temp, path, true);
                    try { File.Delete(temp); } catch { }
                }
            }
            catch (Exception ex)
            {
                Log.Warn("[heartbeat] 写入失败 / write failed: " + ex.Message);
            }
        }
    }
}
