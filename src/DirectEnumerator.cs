// DirectEnumerator.cs - 直枚举引擎（Win32 FindFirstFileExW 包装）
// Direct enumeration engine (a thin wrapper around Win32 FindFirstFileExW)
// 说明：只读目录项元数据，从不打开文件、从不读取文件内容
// Note: only directory entry metadata is read; files are never opened and contents are never read
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace FastDiskInfo
{
    // 一条目录项（结构体，避免热路径分配）/ one directory entry (struct to avoid hot-path allocations)
    internal struct FoundEntry
    {
        internal string Name;
        internal bool IsDir;
        internal long Size;
        internal ulong CreationFileTime;
        internal uint Attributes;

        internal bool IsReparsePoint { get { return (Attributes & DirectEnumerator.FILE_ATTRIBUTE_REPARSE_POINT) != 0; } }
    }

    internal static class DirectEnumerator
    {
        internal const uint FILE_ATTRIBUTE_DIRECTORY = 0x00000010;
        internal const uint FILE_ATTRIBUTE_REPARSE_POINT = 0x00000400;

        // FindExInfoBasic：跳过 8.3 短名解析，通常更快 / skips 8.3 short-name lookup, usually faster
        private const int FindExInfoBasic = 1;
        private const int FindExSearchNameMatch = 0;
        // FIND_FIRST_EX_LARGE_FETCH：大目录一次性取更多条目 / fetch more entries per call on large directories
        private const uint FIND_FIRST_EX_LARGE_FETCH = 0x00000002;

        private const int ERROR_FILE_NOT_FOUND = 2;
        private const int ERROR_PATH_NOT_FOUND = 3;
        private const int ERROR_ACCESS_DENIED = 5;
        private const int ERROR_NO_MORE_FILES = 18;
        private const int ERROR_FILENAME_EXCED_RANGE = 206;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WIN32_FIND_DATAW
        {
            internal uint dwFileAttributes;
            internal uint ftCreationTimeLow;
            internal uint ftCreationTimeHigh;
            internal uint ftLastAccessTimeLow;
            internal uint ftLastAccessTimeHigh;
            internal uint ftLastWriteTimeLow;
            internal uint ftLastWriteTimeHigh;
            internal uint nFileSizeHigh;
            internal uint nFileSizeLow;
            internal uint dwReserved0;
            internal uint dwReserved1;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            internal string cFileName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)]
            internal string cAlternateFileName;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr FindFirstFileExW(string lpFileName, int fInfoLevelId, out WIN32_FIND_DATAW lpFindFileData,
            int fSearchOp, IntPtr lpSearchFilter, uint dwAdditionalFlags);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool FindNextFileW(IntPtr hFindFile, out WIN32_FIND_DATAW lpFindFileData);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool FindClose(IntPtr hFindFile);

        // 超长路径处理：超过 240 字符时加 \\?\ 前缀 / long path handling: add the \\?\ prefix beyond 240 chars
        private static string WithLongPathPrefix(string path)
        {
            if (path.Length < 240) return path;
            if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) return path;
            if (path.StartsWith(@"\\", StringComparison.Ordinal))
            {
                // UNC 路径：\\server\share -> \\?\UNC\server\share
                return @"\\?\UNC\" + path.Substring(2);
            }
            return @"\\?\" + path;
        }

        // 枚举一个目录的直接子项；返回条目数，win32Error 为 0 表示成功
        // enumerate the direct children of one directory; returns the count, win32Error == 0 means success
        internal static int EnumerateChildren(string directory, List<FoundEntry> buffer, out int win32Error)
        {
            buffer.Clear();
            win32Error = 0;

            string pattern = directory;
            if (!pattern.EndsWith(@"\", StringComparison.Ordinal)) pattern += @"\";
            pattern += "*";

            // 变量前置声明：本机 csc 为 C# 5，不支持 out var / declared up front because the local csc is C# 5 (no out var)
            WIN32_FIND_DATAW data;

            IntPtr handle = FindFirstFileExW(WithLongPathPrefix(pattern), FindExInfoBasic, out data,
                FindExSearchNameMatch, IntPtr.Zero, FIND_FIRST_EX_LARGE_FETCH);

            if (handle == new IntPtr(-1))
            {
                int err = Marshal.GetLastWin32Error();
                // 空目录或路径不存在都按「零条目」处理，由调用方决定是否记为错误
                // empty directories and missing paths both yield zero entries; the caller decides whether to count an error
                // FD-12：空目录（NO_MORE_FILES / FILE_NOT_FOUND）是正常的零条目；但 PATH_NOT_FOUND 意味着
                // 路径上的某一级已经不存在（扫描途中被拔盘/断线/删除），必须作为错误上报，否则会被吞成「空目录、零错误」。
                // FD-12: an empty directory (NO_MORE_FILES / FILE_NOT_FOUND) is a normal zero-entry result, but
                // PATH_NOT_FOUND means a path component vanished (unplugged, dropped or deleted mid-scan) and must be reported.
                if (err == ERROR_NO_MORE_FILES || err == ERROR_FILE_NOT_FOUND)
                {
                    win32Error = 0;
                    return 0;
                }
                if (err == ERROR_PATH_NOT_FOUND)
                {
                    win32Error = err;
                    return 0;
                }
                // 超长路径失败时用 \\?\ 前缀重试一次 / one retry with the long-path prefix when the name was too long
                if (err == ERROR_FILENAME_EXCED_RANGE)
                {
                    handle = FindFirstFileExW(@"\\?\" + pattern, FindExInfoBasic, out data,
                        FindExSearchNameMatch, IntPtr.Zero, FIND_FIRST_EX_LARGE_FETCH);
                    if (handle == new IntPtr(-1))
                    {
                        win32Error = Marshal.GetLastWin32Error();
                        return 0;
                    }
                }
                else
                {
                    win32Error = err;
                    return 0;
                }
            }

            try
            {
                while (true)
                {
                    string name = data.cFileName;
                    // 跳过 . 与 .. / skip the dot entries
                    if (!string.IsNullOrEmpty(name) && !(name == "." || name == ".."))
                    {
                        var e = new FoundEntry();
                        e.Name = name;
                        e.Attributes = data.dwFileAttributes;
                        e.IsDir = (data.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0;
                        e.Size = ((long)data.nFileSizeHigh << 32) | data.nFileSizeLow;
                        e.CreationFileTime = ((ulong)data.ftCreationTimeHigh << 32) | data.ftCreationTimeLow;
                        buffer.Add(e);
                    }

                    if (!FindNextFileW(handle, out data))
                    {
                        int last = Marshal.GetLastWin32Error();
                        // 正常结束 / normal end of enumeration
                        if (last == ERROR_NO_MORE_FILES) break;
                        // 中途失败也保留已经拿到的条目，并记录错误 / keep what we have and report the error
                        win32Error = last == 0 ? ERROR_NO_MORE_FILES : last;
                        break;
                    }
                }
            }
            finally
            {
                FindClose(handle);
            }

            return buffer.Count;
        }

        // FILETIME -> 本地时间字符串，失败返回 null / FILETIME to a local time string, null when invalid
        internal static DateTime? FileTimeToLocal(ulong fileTime)
        {
            if (fileTime == 0) return null;
            try
            {
                long ft = unchecked((long)fileTime);
                if (ft <= 0) return null;
                return DateTime.FromFileTimeUtc(ft).ToLocalTime();
            }
            catch
            {
                return null;
            }
        }

        // Win32 错误码 -> 可读文本 / win32 error code to readable text
        internal static string DescribeError(int code)
        {
            switch (code)
            {
                case ERROR_ACCESS_DENIED: return "拒绝访问 / access denied";
                case ERROR_PATH_NOT_FOUND: return "路径不存在 / path not found";
                case ERROR_FILE_NOT_FOUND: return "未找到 / not found";
                case ERROR_NO_MORE_FILES: return "枚举结束 / no more files";
                case ERROR_FILENAME_EXCED_RANGE: return "路径过长 / name too long";
                default: return "Win32 错误 / win32 error " + code;
            }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool GetVolumeInformationW(string lpRootPathName,
            System.Text.StringBuilder lpVolumeNameBuffer, int nVolumeNameSize,
            out uint lpVolumeSerialNumber, out uint lpMaximumComponentLength,
            out uint lpFileSystemFlags,
            System.Text.StringBuilder lpFileSystemNameBuffer, int nFileSystemNameSize);

        // 卷序列号：用于区分「同型号同容量的两块盘」/ volume serial number, used to tell two identical drives apart
        internal static string VolumeSerial(string driveRoot)
        {
            try
            {
                string root = driveRoot;
                if (!root.EndsWith(@"\", StringComparison.Ordinal)) root += @"\";
                uint serial, maxComponent, flags;
                var name = new System.Text.StringBuilder(261);
                var fsName = new System.Text.StringBuilder(261);
                if (GetVolumeInformationW(root, name, 260, out serial, out maxComponent, out flags, fsName, 260))
                {
                    return serial.ToString("X8");
                }
            }
            catch
            {
                // 取不到就退回 "na"，由卷标/容量兜底 / fall back to "na" and rely on label and size
            }
            return "na";
        }
    }
}
