// Inventory.cs - 清单文件（inventory.jsonl）读写：gzip 压缩 + 首行版本头 + 兼容旧格式
// Inventory.cs - read/write for the inventory file: gzip compression, a version header line and legacy compatibility
// 背景 / Background：
//   旧格式是每行一条 `{"p":"相对路径","d":0|1,"s":大小,"c":"创建时间","e":"扩展名"}` 的纯文本 JSONL，路径前缀与键名逐行重复，
//   本机 C 盘实测 232 B/文件（1.91M 文件 = 422.8 MB）。改成整文件 gzip 后，压缩比稳定在 5 倍以上，读取仍是纯顺序消费，无随机访问问题。
//   The legacy format was one plain-text JSONL record per entry with the path prefix and key names repeated on every
//   line, measured at 232 B per file on the author's C: drive (1.91M files = 422.8 MB). A whole-file gzip keeps the
//   read path sequential (no random access is needed) and compresses the same content by more than 5x.
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace FastDiskInfo
{
    internal static class Inventory
    {
        // 当前清单格式：2 = gzip 压缩 + 首行版本头；1 = 升级前的纯文本旧格式（无版本头）
        // current inventory format: 2 = gzip with a header line; 1 = the legacy plain-text layout without a header
        internal const int FormatVersion = 2;
        internal const string HeaderLine = "{\"v\":2}";

        // 只看前两字节判断是否 gzip（1F 8B）/ the gzip magic number is 1F 8B
        private static bool LooksGzip(FileStream fs)
        {
            int b0 = fs.ReadByte();
            int b1 = fs.ReadByte();
            fs.Seek(0, SeekOrigin.Begin);
            return b0 == 0x1F && b1 == 0x8B;
        }

        // 文件是否存在且为旧格式（用于给出「下次扫描会重写」的提示）
        // whether the file exists in the legacy plain-text layout, used to warn that the next scan rewrites it
        internal static bool IsLegacy(string path)
        {
            try
            {
                if (!File.Exists(path)) return false;
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    return !LooksGzip(fs);
                }
            }
            catch
            {
                return false;
            }
        }

        // 打开一个只读文本流：gzip 自动解压，旧格式按纯文本；调用方负责 Dispose
        // open a read-only text stream: gzip is decompressed, a legacy file is read as plain text; the caller disposes it
        internal static TextReader OpenReader(string path)
        {
            var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            try
            {
                Stream inner = LooksGzip(fs) ? (Stream)new GZipStream(fs, CompressionMode.Decompress) : fs;
                return new StreamReader(inner, Encoding.UTF8);
            }
            catch
            {
                fs.Dispose();
                throw;
            }
        }

        // 逐行读取：gzip 自动解压，并跳过版本头行；老格式按纯文本读（不崩）
        // read line by line: gzip is decompressed and the header line is skipped; a legacy file is read as plain text
        internal static IEnumerable<string> ReadLines(string path)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                Stream inner = LooksGzip(fs) ? (Stream)new GZipStream(fs, CompressionMode.Decompress) : fs;
                using (var reader = new StreamReader(inner, Encoding.UTF8))
                {
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        if (line.Length == 0) continue;
                        // 版本头不是条目，直接跳过 / the header is not an entry
                        if (line.StartsWith(HeaderLine, StringComparison.Ordinal)) continue;
                        yield return line;
                    }
                }
            }
        }

        // 有效行数（不含版本头）：续跑锚点用它 / the number of entry lines, the anchor a resume uses
        internal static long CountLines(string path)
        {
            long n = 0;
            foreach (string ignored in ReadLines(path))
            {
                n++;
            }
            return n;
        }
    }

    // 清单写入器：始终写 gzip；续写（append）时把旧文件流式重写到新文件后再继续写
    // the inventory writer always writes gzip; when appending it streams the existing content into a new file first
    // 说明：.NET Framework 的 GZipStream 读不到同一文件里的第二个 member，所以不能原地追加 gzip 成员，
    // 只能「重写一遍再继续写」，代价是续跑时多一遍读写（续跑本身少见，且仍是顺序流）。
    // Note: the .NET Framework GZipStream cannot read a second member of the same file, so members cannot simply be
    // appended in place; the content is rewritten once and the scan continues there. A resume is rare and the work
    // stays sequential.
    internal sealed class InventoryWriter : IDisposable
    {
        private readonly string _path;
        private readonly string _tempPath;
        private StreamWriter _writer;
        // 底层 FileStream 必须自己持有并显式关闭：包着它的 GZipStream 用了 leaveOpen=true，
        // 只关 StreamWriter/GZipStream 的话数据会留在 FileStream 缓冲里、句柄也不释放，
        // 于是 .new 停在 0 字节且无法改名（2026-11-27 线上 C: 清单丢失事故的根因）。
        // The underlying FileStream is held and closed explicitly: the wrapping GZipStream uses leaveOpen,
        // so closing only the writer leaves the data buffered and the handle open, which is exactly how the
        // 2026-11-27 incident produced a zero-byte .new that could not be renamed over the real inventory.
        private FileStream _stream;
        private GZipStream _gzip;
        private bool _disposed;
        private bool _replaceOnDispose;
        private long _oldLines;
        internal long Lines;

        // 写入结果：false 表示清单不可信（重写产出 0 字节、条目数骤减、替换失败），调用方不得标 complete
        // whether the inventory is trustworthy; false means the caller must not mark the scan complete
        internal bool Succeeded = true;
        internal string FailureReason = string.Empty;

        // 仅自检用：把 .new 截成 0 字节，用来证明替换前的校验真的能拦住
        // self test only: truncate the .new file to zero bytes to prove the pre-replace check works
        internal bool ForceEmptyRewriteForTest;

        internal InventoryWriter(string path, bool append)
        {
            _path = path;
            _tempPath = path + ".new";

            // 续写：先把旧清单流式重写进 .new，然后**在同一条 gzip 流上**继续写新条目。
            // 不能重写完了再重开 .new（那会用 FileMode.Create 把刚写好的内容截断，实测续跑后清单只剩新条目）。
            // Resume: stream the old inventory into .new first and then keep writing new entries on the very same
            // gzip stream. Reopening .new afterwards would truncate the freshly rewritten content with FileMode.Create;
            // in practice that left the inventory holding only the new entries.
            _replaceOnDispose = append && File.Exists(path);
            string targetPath = _replaceOnDispose ? _tempPath : _path;
            _stream = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.Read);
            _gzip = new GZipStream(_stream, CompressionLevel.Optimal, true);
            _writer = new StreamWriter(_gzip, new UTF8Encoding(false));
            // 统一用 LF：与旧格式保持一致，也省掉每行的回车字节
            // always LF: this matches the legacy layout and saves a carriage return on every line
            _writer.NewLine = "\n";
            _writer.WriteLine(Inventory.HeaderLine);

            if (_replaceOnDispose)
            {
                try
                {
                    foreach (string line in Inventory.ReadLines(_path))
                    {
                        _writer.WriteLine(line);
                        Lines++;
                    }
                    _oldLines = Lines;
                }
                catch (Exception ex)
                {
                    // 读旧清单失败：放弃续写，改成「写到正式路径的全新文件」，绝不留半截 .new
                    // a failed read abandons the resume and writes a fresh file at the real path, never a half .new
                    MarkFailed("读旧清单失败，改为全新写入 / cannot read the old inventory, writing a fresh file: " + ex.Message);
                    try { _writer.Dispose(); } catch { }
                    try { if (_stream != null) _stream.Dispose(); } catch { }
                    TryDelete(_tempPath);
                    Lines = 0;
                    _oldLines = 0;
                    _replaceOnDispose = false;
                    _stream = new FileStream(_path, FileMode.Create, FileAccess.Write, FileShare.Read);
                    _gzip = new GZipStream(_stream, CompressionLevel.Optimal, true);
                    _writer = new StreamWriter(_gzip, new UTF8Encoding(false));
                    _writer.NewLine = "\n";
                    _writer.WriteLine(Inventory.HeaderLine);
                }
            }
        }

        internal void Write(string text)
        {
            _writer.Write(text);
        }

        internal void WriteLine(string text)
        {
            _writer.WriteLine(text);
        }

        // 记一条条目 / count one entry line
        internal void CountEntry()
        {
            Lines++;
        }

        internal void Flush()
        {
            _writer.Flush();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            // 必须按 writer -> gzip -> stream 的顺序全部关闭：stream 不关，数据不落盘、句柄不释放
            // close writer, then gzip, then the stream: without closing the stream the data stays buffered and
            // the handle stays open
            try
            {
                _writer.Flush();
                _writer.Dispose();
            }
            catch (Exception ex)
            {
                MarkFailed("清单流关闭失败 / cannot close the inventory stream: " + ex.Message);
            }
            try
            {
                if (_gzip != null) _gzip.Dispose();
            }
            catch (Exception ex)
            {
                MarkFailed("清单压缩流关闭失败 / cannot close the inventory gzip stream: " + ex.Message);
            }
            try
            {
                if (_stream != null) _stream.Dispose();
            }
            catch (Exception ex)
            {
                MarkFailed("清单文件关闭失败 / cannot close the inventory file: " + ex.Message);
            }
            if (!_replaceOnDispose) return;

            if (ForceEmptyRewriteForTest)
            {
                try { File.WriteAllBytes(_tempPath, new byte[0]); } catch { }
            }

            // 替换前先校验：0 字节、或条目数比旧清单少，一律拒绝替换并保留旧文件（fail-loud）
            // validate before replacing: a zero-byte or shrunken rewrite must never replace the old inventory
            long newBytes = -1;
            try { newBytes = new FileInfo(_tempPath).Length; }
            catch (Exception ex) { MarkFailed("读不到重写结果 / cannot stat the rewrite: " + ex.Message); }
            if (newBytes <= 0)
            {
                MarkFailed("重写产出 " + newBytes + " 字节，拒绝替换并保留旧清单 / refusing to replace: rewrite is " +
                            newBytes + " bytes");
                TryDelete(_tempPath);
                return;
            }
            if (Lines < _oldLines)
            {
                MarkFailed("重写后条目 " + Lines + " 少于旧的 " + _oldLines +
                            "，拒绝替换并保留旧清单 / refusing to replace: rewrite shrank from " +
                            _oldLines + " to " + Lines + " entries");
                TryDelete(_tempPath);
                return;
            }
            // 两步改名替换：旧文件先改名让位（可回滚），新文件就位后再删备份。
            // 不用 File.Replace：本机受限令牌沙箱下它抛 UnauthorizedAccessException。
            // two-step rename: the old file steps aside (rollback-able), the new file takes its place, then the
            // backup is removed. File.Replace is avoided because the local restricted-token sandbox denies it.
            string backup = _path + ".old";
            bool movedOld = false;
            try
            {
                if (File.Exists(_path))
                {
                    TryDelete(backup);
                    File.Move(_path, backup);
                    movedOld = true;
                }
                File.Move(_tempPath, _path);
                TryDelete(backup);
            }
            catch (Exception ex)
            {
                // 回滚：新文件还没就位就把备份移回原位，旧清单一个字节都不丢
                // rollback: put the backup back when the new file never landed, so the old inventory is intact
                if (movedOld && !File.Exists(_path))
                {
                    try { File.Move(backup, _path); } catch { }
                }
                MarkFailed("清理替换失败，旧清单已回滚 / replace failed, the old inventory was restored: " +
                            ex.GetType().Name + ": " + ex.Message);
            }
        }

        // 记录失败：既写日志也不静默吞掉，调用方据此拒绝标 complete
        // record a failure loudly; the caller uses this to refuse marking the scan complete
        private void MarkFailed(string reason)
        {
            Succeeded = false;
            if (string.IsNullOrEmpty(FailureReason)) FailureReason = reason;
            Log.Error("[inventory] " + reason);
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }
    }
}
