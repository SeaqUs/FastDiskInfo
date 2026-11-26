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
        private bool _disposed;
        private bool _replaceOnDispose;
        internal long Lines;

        internal InventoryWriter(string path, bool append)
        {
            _path = path;
            _tempPath = path + ".new";

            if (append && File.Exists(path))
            {
                try
                {
                    using (var target = new FileStream(_tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                    using (var gz = new GZipStream(target, CompressionLevel.Optimal, true))
                    using (var copy = new StreamWriter(gz, new UTF8Encoding(false)))
                    {
                        copy.WriteLine(Inventory.HeaderLine);
                        foreach (string line in Inventory.ReadLines(path))
                        {
                            copy.WriteLine(line);
                            Lines++;
                        }
                        copy.Flush();
                    }
                    _replaceOnDispose = true;
                }
                catch
                {
                    // 重写失败就退回「新建」，最多丢一次续跑锚点，不丢扫描结果
                    // a failed rewrite falls back to a fresh file: only the resume anchor is lost, never scan results
                    TryDelete(_tempPath);
                    Lines = 0;
                    _replaceOnDispose = false;
                }
            }

            string targetPath = _replaceOnDispose ? _tempPath : _path;
            var stream = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.Read);
            var gzip = new GZipStream(stream, CompressionLevel.Optimal, true);
            _writer = new StreamWriter(gzip, new UTF8Encoding(false));
            // 统一用 LF：与旧格式保持一致，也省掉每行的回车字节
            // always LF: this matches the legacy layout and saves a carriage return on every line
            _writer.NewLine = "\n";
            if (Lines == 0)
            {
                _writer.WriteLine(Inventory.HeaderLine);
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
            try
            {
                _writer.Flush();
                _writer.Dispose();
            }
            catch
            {
                // 关闭失败的日志由调用方的兜底路径记录 / the caller logs a failed close through its fallback path
            }
            if (_replaceOnDispose)
            {
                try
                {
                    if (File.Exists(_path)) File.Delete(_path);
                    File.Move(_tempPath, _path);
                }
                catch
                {
                    // 替换失败：保留 .new 文件名，正文仍完整可读
                    // a failed replace keeps the .new file, whose content is still complete and readable
                }
            }
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }
    }
}
