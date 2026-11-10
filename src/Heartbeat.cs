// Heartbeat.cs - 守护心跳文件 / daemon heartbeat file
// 说明：字段风格对齐本机既有约定（C:\DeepSeekHarness\qq-bridge\state\agents\daemon-heartbeat.json）：
//       pid / at（ISO-8601 UTC）/ 业务状态字段。三件套守护可直接按 pid + at 新鲜度判活。
// Note: the field style follows the existing machine convention (daemon-heartbeat.json):
//       pid / at (ISO-8601 UTC) plus business state fields, so the service guardian can judge liveness by pid + freshness.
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
