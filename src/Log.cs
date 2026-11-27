// Log.cs - 运行日志 / runtime log
// 说明：UTF-8 按天滚动，保留 14 天；同时输出到控制台 / UTF-8 daily rolling log, 14 days kept, also echoed to console
using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace FastDiskInfo
{
    internal static class Log
    {
        private static readonly object SyncRoot = new object();
        private static string s_logDir;
        private static string s_currentFile;
        private static DateTime s_currentDay = DateTime.MinValue;
        private static bool s_echoToConsole = true;
        // 单个日志文件上限：16 MB 后滚动一份 / roll one file over after 16 MB
        private const long MaxLogBytes = 16L * 1024L * 1024L;

        // 初始化日志目录 / initialize the log directory
        internal static void Init(string logDir, bool echoToConsole)
        {
            lock (SyncRoot)
            {
                s_logDir = logDir;
                s_echoToConsole = echoToConsole;
                try
                {
                    if (!Directory.Exists(s_logDir)) Directory.CreateDirectory(s_logDir);
                }
                catch (Exception ex)
                {
                    // 日志目录不可写时退回控制台 / fall back to console when the log directory is not writable
                    Console.Error.WriteLine("WARN cannot create log dir '" + s_logDir + "': " + ex.Message);
                    s_logDir = null;
                }
            }
        }

        internal static string LogDirectory { get { return s_logDir; } }

        internal static void Info(string message) { Write("INFO ", message); }
        internal static void Warn(string message) { Write("WARN ", message); }
        internal static void Error(string message) { Write("ERROR", message); }

        // 进度行：单独前缀，便于事后过滤 / progress lines get their own prefix so they are easy to filter afterwards
        internal static void Progress(string message) { Write("PROG ", message); }

        private static void Write(string level, string message)
        {
            string line = string.Format(CultureInfo.InvariantCulture, "{0} [{1}] {2}",
                DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture), level, message);

            lock (SyncRoot)
            {
                if (s_echoToConsole) Console.WriteLine(line);

                if (s_logDir == null) return;
                try
                {
                    DateTime today = DateTime.Now.Date;
                    if (today != s_currentDay || s_currentFile == null)
                    {
                        s_currentDay = today;
                        s_currentFile = Path.Combine(s_logDir, "fastdiskinfo-" + today.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".log");
                        PruneOldLogs();
                    }
                    // 单文件超过上限就滚动一份：守护脚本用 -RedirectStandardOutput 重启时是覆盖模式，
                    // 程序自身的日志不能依赖它，必须自己保证历史不丢
                    // roll over when one file gets too big: the supervisor restarts with a truncating
                    // -RedirectStandardOutput, so the program must keep its own history
                    try
                    {
                        var cur = new FileInfo(s_currentFile);
                        if (cur.Exists && cur.Length > MaxLogBytes)
                        {
                            string rolled = Path.Combine(s_logDir, "fastdiskinfo-" +
                                s_currentDay.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + "-" +
                                DateTime.Now.ToString("HHmmss", CultureInfo.InvariantCulture) + ".log");
                            File.Move(s_currentFile, rolled);
                        }
                    }
                    catch
                    {
                        // 滚动失败不影响写日志 / a failed rollover must not stop logging
                    }

                    // 直接追加 UTF-8（无 BOM），避免每次打开关闭的开销 / append UTF-8 without BOM to avoid open/close overhead
                    using (var fs = new FileStream(s_currentFile, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
                    using (var sw = new StreamWriter(fs, new UTF8Encoding(false)))
                    {
                        sw.WriteLine(line);
                    }
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine("WARN log write failed: " + ex.Message);
                    s_logDir = null;
                }
            }
        }

        // 清理 14 天前的日志 / delete logs older than 14 days
        private static void PruneOldLogs()
        {
            try
            {
                DateTime cutoff = DateTime.Now.Date.AddDays(-14);
                foreach (string f in Directory.GetFiles(s_logDir, "fastdiskinfo-*.log"))
                {
                    string name = Path.GetFileNameWithoutExtension(f);
                    if (name.Length < "fastdiskinfo-YYYYMMDD".Length) continue;
                    string stamp = name.Substring(name.Length - 8);
                    DateTime d;
                    if (DateTime.TryParseExact(stamp, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out d))
                    {
                        if (d < cutoff) File.Delete(f);
                    }
                }
            }
            catch
            {
                // 清理失败不影响主流程 / pruning failure must never break the main flow
            }
        }
    }
}
