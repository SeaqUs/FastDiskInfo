// EverythingClient.cs - Everything 1.5 窗口消息客户端 / Everything 1.5 window-message client
// 说明：不加载 SDK DLL、不使用命名管道，只用 WM_COPYDATA + EVERYTHING_IPC_COPYDATA_QUERY2W(=18)
// Note: no SDK DLL and no named pipe; only WM_COPYDATA with EVERYTHING_IPC_COPYDATA_QUERY2W (=18)
// 协议来源 / protocol source: 官方 Everything-SDK.zip 内 ipc\everything_ipc.h（已实测校准）
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace FastDiskInfo
{
    // 一条结果项 / one result item
    internal sealed class EverythingItem
    {
        internal uint Flags;
        internal string Name = string.Empty;
        internal string FullPath = string.Empty;
        internal string Extension = string.Empty;
        internal long Size;
        internal DateTime? DateCreated;
        internal uint Attributes;

        internal bool IsFolder { get { return (Flags & EverythingClient.ITEM_FOLDER) != 0; } }
        internal bool IsDrive { get { return (Flags & EverythingClient.ITEM_DRIVE) != 0; } }
    }

    // 一页查询结果 / one page of results
    internal sealed class EverythingPage
    {
        internal uint TotalItems;
        internal uint NumItems;
        internal uint Offset;
        internal uint RequestFlags;
        internal uint SortType;
        internal readonly List<EverythingItem> Items = new List<EverythingItem>();
    }

    internal sealed class EverythingUnavailableException : Exception
    {
        internal EverythingUnavailableException(string message) : base(message) { }
    }

    internal sealed class EverythingParseException : Exception
    {
        internal EverythingParseException(string message) : base(message) { }
    }

    internal sealed class EverythingClient : IDisposable
    {
        // ---- 协议常量，均来自 everything_ipc.h / protocol constants taken from everything_ipc.h ----
        private const string TargetWndClass = "EVERYTHING_TASKBAR_NOTIFICATION";
        private const uint WM_USER = 0x0400;
        private const uint WM_COPYDATA = 0x004A;

        internal const uint ITEM_FOLDER = 0x00000001;
        internal const uint ITEM_DRIVE = 0x00000002;

        internal const uint MATCHCASE = 0x00000001;
        internal const uint MATCHWHOLEWORD = 0x00000002;
        internal const uint MATCHPATH = 0x00000004;

        internal const uint SORT_NAME_ASCENDING = 1;

        // 请求字段位 / request flag bits
        internal const uint REQ_NAME = 0x00000001;
        internal const uint REQ_PATH = 0x00000002;
        internal const uint REQ_FULL_PATH = 0x00000004;
        internal const uint REQ_EXTENSION = 0x00000008;
        internal const uint REQ_SIZE = 0x00000010;
        internal const uint REQ_DATE_CREATED = 0x00000020;
        internal const uint REQ_DATE_MODIFIED = 0x00000040;
        internal const uint REQ_DATE_ACCESSED = 0x00000080;
        internal const uint REQ_ATTRIBUTES = 0x00000100;

        private const int QUERY_DW_DATA = 18;      // EVERYTHING_IPC_COPYDATA_QUERY2W
        private const int REPLY_MESSAGE_ID = 0x1234;

        // ---- Win32 声明 / Win32 declarations ----
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindowW(string lpClassName, string lpWindowName);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessageW(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessageW(IntPtr hWnd, uint Msg, IntPtr wParam, ref CopyDataStruct lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern ushort RegisterClassW(ref WndClass lpWndClass);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateWindowExW(int dwExStyle, string lpClassName, string lpWindowName,
            int dwStyle, int x, int y, int nWidth, int nHeight, IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

        [DllImport("user32.dll")]
        private static extern bool DestroyWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool PeekMessageW(out Msg lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

        [DllImport("user32.dll")]
        private static extern bool TranslateMessage(ref Msg lpMsg);

        [DllImport("user32.dll")]
        private static extern IntPtr DispatchMessageW(ref Msg lpMsg);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetModuleHandleW(string lpModuleName);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct CopyDataStruct
        {
            internal IntPtr dwData;
            internal int cbData;
            internal IntPtr lpData;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Msg
        {
            internal IntPtr hwnd;
            internal uint message;
            internal IntPtr wParam;
            internal IntPtr lParam;
            internal uint time;
            internal int ptX;
            internal int ptY;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WndClass
        {
            internal uint style;
            internal WndProcDelegate lpfnWndProc;
            internal int cbClsExtra;
            internal int cbWndExtra;
            internal IntPtr hInstance;
            internal IntPtr hIcon;
            internal IntPtr hCursor;
            internal IntPtr hbrBackground;
            internal string lpszMenuName;
            internal string lpszClassName;
        }

        private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        // ---- 实例状态 / instance state ----
        private IntPtr _targetWnd;
        private IntPtr _replyWnd;
        private readonly int _ownerThreadId;
        private byte[] _lastReply;
        private bool _disposed;
        private static EverythingClient s_current;
        private static WndProcDelegate s_wndProcDelegate; // 静态持有，防止被 GC 回收 / static hold so the delegate is never collected

        internal int QueryTimeoutMs = 15000;

        private EverythingClient(IntPtr target, IntPtr replyWnd)
        {
            _targetWnd = target;
            _replyWnd = replyWnd;
            _ownerThreadId = Thread.CurrentThread.ManagedThreadId;
        }

        internal static string LastCreateError { get; private set; }

        // 尝试建立客户端；失败返回 null 并给出原因 / try to create the client, return null with a reason on failure
        internal static EverythingClient TryCreate()
        {
            LastCreateError = null;
            IntPtr target = FindWindowW(TargetWndClass, null);
            if (target == IntPtr.Zero)
            {
                LastCreateError = "Everything 未运行（找不到窗口类 " + TargetWndClass + "）/ Everything is not running (window class not found)";
                return null;
            }

            if (s_wndProcDelegate == null) s_wndProcDelegate = StaticWndProc;

            var wc = new WndClass();
            wc.lpfnWndProc = s_wndProcDelegate;
            wc.hInstance = GetModuleHandleW(null);
            wc.lpszClassName = "FDI_REPLY_WND";
            RegisterClassW(ref wc);

            IntPtr reply = CreateWindowExW(0, "FDI_REPLY_WND", string.Empty, 0, 0, 0, 0, 0,
                IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
            if (reply == IntPtr.Zero)
            {
                LastCreateError = "无法创建接收回复的窗口 / cannot create the reply window";
                return null;
            }

            var client = new EverythingClient(target, reply);
            s_current = client;
            return client;
        }

        internal static bool IsAvailable()
        {
            return FindWindowW(TargetWndClass, null) != IntPtr.Zero;
        }

        private static IntPtr StaticWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            if (msg == WM_COPYDATA)
            {
                EverythingClient c = s_current;
                if (c != null)
                {
                    CopyDataStruct cds = (CopyDataStruct)Marshal.PtrToStructure(lParam, typeof(CopyDataStruct));
                    if (cds.cbData > 0 && cds.lpData != IntPtr.Zero)
                    {
                        // 立即整块复制：返回后指针即失效 / copy the whole blob at once: the pointer dies when we return
                        byte[] buf = new byte[cds.cbData];
                        Marshal.Copy(cds.lpData, buf, 0, cds.cbData);
                        c._lastReply = buf;
                    }
                }
                return (IntPtr)1;
            }
            return DefWindowProcW(hWnd, msg, wParam, lParam);
        }

        private void AssertOwnerThread()
        {
            if (Thread.CurrentThread.ManagedThreadId != _ownerThreadId)
            {
                throw new InvalidOperationException(
                    "EverythingClient 只能在创建它的线程上使用 / EverythingClient must be used on the thread that created it");
            }
        }

        // ---- 版本与索引状态查询 / version and index state ----
        internal int GetMajorVersion() { AssertOwnerThread(); return SendMessageW(_targetWnd, WM_USER, (IntPtr)0, IntPtr.Zero).ToInt32(); }
        internal int GetMinorVersion() { AssertOwnerThread(); return SendMessageW(_targetWnd, WM_USER, (IntPtr)1, IntPtr.Zero).ToInt32(); }
        internal int GetRevision() { AssertOwnerThread(); return SendMessageW(_targetWnd, WM_USER, (IntPtr)2, IntPtr.Zero).ToInt32(); }
        internal int GetBuildNumber() { AssertOwnerThread(); return SendMessageW(_targetWnd, WM_USER, (IntPtr)3, IntPtr.Zero).ToInt32(); }

        internal string GetVersionString()
        {
            return string.Format("{0}.{1}.{2}.{3}", GetMajorVersion(), GetMinorVersion(), GetRevision(), GetBuildNumber());
        }

        // 数据库是否加载完成 / whether the database finished loading
        internal bool IsDbLoaded() { AssertOwnerThread(); return SendMessageW(_targetWnd, WM_USER, (IntPtr)401, IntPtr.Zero).ToInt64() != 0; }

        // 指定盘符是否已被 NTFS 索引（driveIndex: 0=A:）/ whether the given drive is NTFS-indexed
        internal bool IsNtfsDriveIndexed(int driveIndex)
        {
            AssertOwnerThread();
            return SendMessageW(_targetWnd, WM_USER, (IntPtr)400, (IntPtr)driveIndex).ToInt64() != 0;
        }

        // ---- 查询 / query ----
        // 一次 QUERY2W：offset/limit 分页；返回解析后的一页 / one QUERY2W round trip, paged by offset
        internal EverythingPage Query(string search, uint searchFlags, uint offset, uint maxResults,
            uint requestFlags, uint sortType, int timeoutMs)
        {
            AssertOwnerThread();
            if (_disposed) throw new ObjectDisposedException("EverythingClient");
            _lastReply = null;

            byte[] searchBytes = Encoding.Unicode.GetBytes(search + "\0");
            const int headerLen = 7 * 4; // 5 个基础 DWORD + request_flags + sort_type
            int total = headerLen + searchBytes.Length;

            IntPtr buf = Marshal.AllocHGlobal(total);
            try
            {
                int p = 0;
                // FD-20：实测结论——把 reply_hwnd 改成 8 字节（IntPtr）后 Everything 1.5 不再应答（totitems=0），
                // 说明该字段在协议里就是 32 位 DWORD（Windows 用户态句柄本身也只在低 32 位有意义）。
                // 因此保持 DWORD 布局，但**绝不静默截断**：超出 32 位就报错，而不是悄悄写一个错值。
                // FD-20: measured — widening reply_hwnd to 8 bytes (IntPtr) makes Everything 1.5 stop answering
                // (totitems=0), so the field is a 32-bit DWORD in the wire protocol. The layout stays, but an
                // out-of-range handle now fails loudly instead of being silently truncated.
                long hwndValue = _replyWnd.ToInt64();
                if (hwndValue < 0 || hwndValue > uint.MaxValue)
                {
                    throw new InvalidOperationException("reply hwnd 超出协议字段范围 / reply hwnd exceeds the 32-bit protocol field: 0x" +
                        hwndValue.ToString("X", System.Globalization.CultureInfo.InvariantCulture));
                }
                Marshal.WriteInt32(buf, p, unchecked((int)(uint)hwndValue)); p += 4;   // reply_hwnd
                Marshal.WriteInt32(buf, p, REPLY_MESSAGE_ID); p += 4;                  // reply_copydata_message
                Marshal.WriteInt32(buf, p, unchecked((int)searchFlags)); p += 4;       // search_flags
                Marshal.WriteInt32(buf, p, unchecked((int)offset)); p += 4;            // offset
                Marshal.WriteInt32(buf, p, unchecked((int)maxResults)); p += 4;        // max_results
                Marshal.WriteInt32(buf, p, unchecked((int)requestFlags)); p += 4;      // request_flags
                Marshal.WriteInt32(buf, p, unchecked((int)sortType)); p += 4;          // sort_type
                Marshal.Copy(searchBytes, 0, new IntPtr(buf.ToInt64() + headerLen), searchBytes.Length);

                CopyDataStruct cds = new CopyDataStruct();
                cds.dwData = (IntPtr)QUERY_DW_DATA;
                cds.cbData = total;
                cds.lpData = buf;

                IntPtr ret = SendMessageW(_targetWnd, WM_COPYDATA, _replyWnd, ref cds);
                if (ret == IntPtr.Zero)
                {
                    throw new EverythingUnavailableException(
                        "Everything 拒绝查询（返回 FALSE）/ Everything rejected the query (returned FALSE)");
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }

            // 等待回复：Everything 可能在 SendMessage 期间同步回送，也可能随后异步发送
            // wait for the reply: Everything may answer synchronously inside SendMessage or asynchronously afterwards
            var sw = Stopwatch.StartNew();
            byte[] reply = null;
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                Msg m;
                while (PeekMessageW(out m, IntPtr.Zero, 0, 0, 1))
                {
                    TranslateMessage(ref m);
                    DispatchMessageW(ref m);
                }
                reply = _lastReply;
                if (reply != null) break;
                Thread.Sleep(5);
            }

            if (reply == null)
            {
                throw new EverythingUnavailableException(
                    "查询超时，未收到回复（" + timeoutMs + " ms）/ query timed out without a reply");
            }

            return ParsePage(reply);
        }

        // 只要总数：用 max_results=1 的轻量查询取 totitems / total only: lightweight query with max_results=1
        internal uint QueryTotal(string search, uint searchFlags, uint requestFlags, int timeoutMs)
        {
            EverythingPage page = Query(search, searchFlags, 0, 1, requestFlags, SORT_NAME_ASCENDING, timeoutMs);
            return page.TotalItems;
        }

        // ---- 解析 / parsing ----
        private static EverythingPage ParsePage(byte[] blob)
        {
            if (blob.Length < 20)
            {
                throw new EverythingParseException("回复块过短（" + blob.Length + " 字节）/ reply blob too short");
            }

            var page = new EverythingPage();
            page.TotalItems = BitConverter.ToUInt32(blob, 0);
            page.NumItems = BitConverter.ToUInt32(blob, 4);
            page.Offset = BitConverter.ToUInt32(blob, 8);
            page.RequestFlags = BitConverter.ToUInt32(blob, 12);
            page.SortType = BitConverter.ToUInt32(blob, 16);

            long need = 20L + (long)page.NumItems * 8L;
            if (need > blob.Length)
            {
                throw new EverythingParseException(string.Format(
                    "结果项区域超出回复块（需要 {0} 字节，实际 {1} 字节）/ item area exceeds the blob", need, blob.Length));
            }

            for (uint i = 0; i < page.NumItems; i++)
            {
                int itemPos = 20 + (int)i * 8;
                uint flags = BitConverter.ToUInt32(blob, itemPos);
                int dataOffset = BitConverter.ToInt32(blob, itemPos + 4);

                if (dataOffset <= 0 || dataOffset >= blob.Length)
                {
                    throw new EverythingParseException(string.Format(
                        "第 {0} 项 data_offset 非法: {1} / invalid data_offset", i, dataOffset));
                }

                var item = new EverythingItem();
                item.Flags = flags;
                int q = dataOffset;

                // 字段顺序依 Everything 1.5 实测校准（注意：EXTENSION 在 SIZE 之前，官方头文件注释写反了）
                // field order calibrated against Everything 1.5 behaviour
                // (note: EXTENSION comes BEFORE SIZE; the official header comment has these two swapped)
                if ((page.RequestFlags & REQ_NAME) != 0) item.Name = ReadString(blob, ref q);
                if ((page.RequestFlags & REQ_PATH) != 0) ReadString(blob, ref q); // 未使用的路径前缀 / unused path prefix
                if ((page.RequestFlags & REQ_FULL_PATH) != 0) item.FullPath = ReadString(blob, ref q);
                if ((page.RequestFlags & REQ_EXTENSION) != 0) item.Extension = ReadString(blob, ref q);
                if ((page.RequestFlags & REQ_SIZE) != 0) item.Size = ReadInt64(blob, ref q);
                if ((page.RequestFlags & REQ_DATE_CREATED) != 0) item.DateCreated = ReadFileTime(blob, ref q);
                if ((page.RequestFlags & REQ_DATE_MODIFIED) != 0) ReadFileTime(blob, ref q);
                if ((page.RequestFlags & REQ_DATE_ACCESSED) != 0) ReadFileTime(blob, ref q);
                if ((page.RequestFlags & REQ_ATTRIBUTES) != 0) item.Attributes = ReadUInt32(blob, ref q);

                if (string.IsNullOrEmpty(item.FullPath) && !string.IsNullOrEmpty(item.Name))
                {
                    // 未请求全路径时，用名称占位，避免上层空引用 / when full path was not requested keep the name to avoid nulls upwards
                    item.FullPath = item.Name;
                }

                page.Items.Add(item);
            }

            return page;
        }

        // 读取「DWORD 字符数 + UTF-16 文本 + 2 字节 0」/ read "DWORD char count + UTF-16 text + 2-byte zero"
        private static string ReadString(byte[] blob, ref int q)
        {
            if (q + 4 > blob.Length) throw new EverythingParseException("字符串长度字段越界 / string length field out of range");
            int len = BitConverter.ToInt32(blob, q);
            q += 4;
            if (len < 0 || q + (long)len * 2 > blob.Length)
            {
                throw new EverythingParseException("字符串内容越界: len=" + len + " at " + q);
            }
            string s = Encoding.Unicode.GetString(blob, q, len * 2);
            q += len * 2;
            // 官方结构在文本后还有一个 2 字节的 0 / the official struct keeps a 2-byte zero after the text
            q += 2;
            return s;
        }

        private static long ReadInt64(byte[] blob, ref int q)
        {
            if (q + 8 > blob.Length) throw new EverythingParseException("Int64 越界 / Int64 out of range");
            long v = BitConverter.ToInt64(blob, q);
            q += 8;
            return v;
        }

        private static uint ReadUInt32(byte[] blob, ref int q)
        {
            if (q + 4 > blob.Length) throw new EverythingParseException("UInt32 越界 / UInt32 out of range");
            uint v = BitConverter.ToUInt32(blob, q);
            q += 4;
            return v;
        }

        private static DateTime? ReadFileTime(byte[] blob, ref int q)
        {
            long ft = ReadInt64(blob, ref q);
            if (ft <= 0) return null;
            try
            {
                return DateTime.FromFileTimeUtc(ft).ToLocalTime();
            }
            catch
            {
                return null;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                if (_replyWnd != IntPtr.Zero) DestroyWindow(_replyWnd);
            }
            catch
            {
                // 释放失败不应影响退出 / a failing cleanup must not break shutdown
            }
            _replyWnd = IntPtr.Zero;
            if (ReferenceEquals(s_current, this)) s_current = null;
        }
    }
}
