// Query2Probe / Everything QUERY2W 查询探针
// 用途：按 SDK 头文件 everything_ipc.h 的权威结构，用 WM_COPYDATA(18) 直接取大小/日期/名称/扩展名
// Purpose: follow the authoritative everything_ipc.h structs and use WM_COPYDATA(18) to fetch size/date/name/extension
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Query2Probe
{
    internal static class Program
    {
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindowW(string lpClassName, string lpWindowName);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessageW(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessageW(IntPtr hWnd, uint Msg, IntPtr wParam, ref CopyDataStruct lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern ushort RegisterClassW(ref WNDCLASS lpWndClass);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateWindowExW(int dwExStyle, string lpClassName, string lpWindowName,
            int dwStyle, int x, int y, int nWidth, int nHeight, IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

        [DllImport("user32.dll")]
        private static extern bool DestroyWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool PeekMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

        [DllImport("user32.dll")]
        private static extern bool TranslateMessage(ref MSG lpMsg);

        [DllImport("user32.dll")]
        private static extern IntPtr DispatchMessageW(ref MSG lpMsg);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetModuleHandleW(string lpModuleName);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WNDCLASS
        {
            public uint style;
            public WndProcDelegate lpfnWndProc;
            public int cbClsExtra;
            public int cbWndExtra;
            public IntPtr hInstance;
            public IntPtr hIcon;
            public IntPtr hCursor;
            public IntPtr hbrBackground;
            public string lpszMenuName;
            public string lpszClassName;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MSG
        {
            public IntPtr hwnd;
            public uint message;
            public IntPtr wParam;
            public IntPtr lParam;
            public uint time;
            public int ptX;
            public int ptY;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct CopyDataStruct
        {
            public IntPtr dwData;
            public int cbData;
            public IntPtr lpData;
        }

        private const uint WM_COPYDATA = 0x004A;
        private const uint WM_USER = 0x0400;

        // 请求字段（everything_ipc.h）/ request flags from everything_ipc.h
        private const uint Q2_NAME = 0x00000001;
        private const uint Q2_FULL_PATH = 0x00000004;
        private const uint Q2_EXTENSION = 0x00000008;
        private const uint Q2_SIZE = 0x00000010;
        private const uint Q2_DATE_CREATED = 0x00000020;
        private const uint Q2_ATTRIBUTES = 0x00000100;
        private const uint IPC_FOLDER_FLAG = 0x00000001;
        private const uint IPC_MATCHPATH = 0x00000004;
        private const uint SORT_NAME_ASCENDING = 1;

        private static readonly object s_lock = new object();
        private static int s_replySeq;
        private static byte[] s_lastReply;
        private static WndProcDelegate s_proc;

        private static IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            if (msg == WM_COPYDATA)
            {
                var cds = (CopyDataStruct)Marshal.PtrToStructure(lParam, typeof(CopyDataStruct));
                if (cds.cbData > 0 && cds.lpData != IntPtr.Zero)
                {
                    // 复制整块数据（Everything 要求返回前自行拷贝）/ copy the blob before returning
                    byte[] buf = new byte[cds.cbData];
                    Marshal.Copy(cds.lpData, buf, 0, cds.cbData);
                    lock (s_lock)
                    {
                        s_lastReply = buf;
                        s_replySeq++;
                    }
                }
                return (IntPtr)1;
            }
            return DefWindowProcW(hWnd, msg, wParam, lParam);
        }

        private static IntPtr s_hwnd;

        // 执行一次 QUERY2W，返回回复字节块 / run one QUERY2W and return the reply blob
        private static byte[] Query2W(IntPtr target, string search, uint searchFlags, uint maxResults, uint sortType, uint requestFlags, int timeoutMs)
        {
            lock (s_lock)
            {
                s_lastReply = null;
                s_replySeq = 0;
            }

            // 结构布局：5 个 DWORD 头 + 2 个 DWORD 头（pack(1)）+ 搜索串 / 5 DWORDs + 2 DWORDs + search string (pack 1)
            byte[] searchBytes = Encoding.Unicode.GetBytes(search + "\0");
            int headerLen = 7 * 4;
            int total = headerLen + searchBytes.Length;
            IntPtr buf = Marshal.AllocHGlobal(total);
            try
            {
                int off = 0;
                Marshal.WriteInt32(buf, off, (int)s_hwnd.ToInt64()); off += 4;      // reply_hwnd
                Marshal.WriteInt32(buf, off, 0x1234); off += 4;                    // reply_copydata_message
                Marshal.WriteInt32(buf, off, (int)searchFlags); off += 4;          // search_flags
                Marshal.WriteInt32(buf, off, 0); off += 4;                         // offset
                Marshal.WriteInt32(buf, off, (int)maxResults); off += 4;           // max_results
                Marshal.WriteInt32(buf, off, (int)requestFlags); off += 4;         // request_flags
                Marshal.WriteInt32(buf, off, (int)sortType); off += 4;             // sort_type
                Marshal.Copy(searchBytes, 0, new IntPtr(buf.ToInt64() + headerLen), searchBytes.Length);

                var cds = new CopyDataStruct();
                cds.dwData = (IntPtr)18; // EVERYTHING_IPC_COPYDATA_QUERY2W
                cds.cbData = total;
                cds.lpData = buf;
                IntPtr ret = SendMessageW(target, WM_COPYDATA, s_hwnd, ref cds);
                if (ret == IntPtr.Zero)
                {
                    Console.WriteLine("  [SEND] returned FALSE (unsupported)");
                    return null;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }

            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < deadline)
            {
                MSG m;
                while (PeekMessageW(out m, IntPtr.Zero, 0, 0, 1))
                {
                    TranslateMessage(ref m);
                    DispatchMessageW(ref m);
                }
                lock (s_lock)
                {
                    if (s_lastReply != null) return s_lastReply;
                }
                Thread.Sleep(20);
            }
            return null;
        }

        // 解析 LIST2 / parse an EVERYTHING_IPC_LIST2 blob
        private static void DumpList2(byte[] blob, int maxPrint)
        {
            int totitems = BitConverter.ToInt32(blob, 0);
            int numitems = BitConverter.ToInt32(blob, 4);
            int offset = BitConverter.ToInt32(blob, 8);
            uint reqFlags = BitConverter.ToUInt32(blob, 12);
            uint sortType = BitConverter.ToUInt32(blob, 16);
            Console.WriteLine(string.Format("  [LIST2] totitems={0} numitems={1} offset={2} request_flags=0x{3:X} sort={4}",
                totitems, numitems, offset, reqFlags, sortType));

            int itemBase = 20;
            int printed = 0;
            Console.WriteLine("  [HEX] first 96 bytes: " + BitConverter.ToString(blob, 0, Math.Min(96, blob.Length)));
            for (int i = 0; i < numitems && printed < maxPrint; i++)
            {
                try
                {
                    int p = itemBase + i * 8;
                    uint flags = BitConverter.ToUInt32(blob, p);
                    int dataOff = BitConverter.ToInt32(blob, p + 4);
                    int q = dataOff;
                    string name = "(none)", full = "(none)", ext = "(none)", created = "(none)", size = "(none)", attr = "(none)";
                    if ((reqFlags & Q2_NAME) != 0) { name = ReadLenPrefixed(blob, ref q); }
                    if ((reqFlags & Q2_FULL_PATH) != 0) { full = ReadLenPrefixed(blob, ref q); }
                    if ((reqFlags & Q2_SIZE) != 0) { long sz = BitConverter.ToInt64(blob, q); q += 8; size = sz.ToString(); }
                    if ((reqFlags & Q2_EXTENSION) != 0) { ext = ReadLenPrefixed(blob, ref q); }
                    if ((reqFlags & Q2_DATE_CREATED) != 0) { long ft = BitConverter.ToInt64(blob, q); q += 8; created = FileTimeToString(ft); }
                    if ((reqFlags & Q2_ATTRIBUTES) != 0) { uint a = BitConverter.ToUInt32(blob, q); q += 4; attr = "0x" + a.ToString("X"); }
                    Console.WriteLine(string.Format("    [{0}] dataOff={1} folder={2} name={3} | full={4} | size={5} | created={6} | ext={7} | attr={8}",
                        i, dataOff, (flags & IPC_FOLDER_FLAG) != 0, name, full, size, created, ext, attr));
                }
                catch (Exception ex)
                {
                    Console.WriteLine("    [" + i + "] PARSE-ERROR " + ex.GetType().Name + ": " + ex.Message);
                    return;
                }
                printed++;
            }
        }

        private static string ReadLenPrefixed(byte[] blob, ref int q)
        {
            int len = BitConverter.ToInt32(blob, q);
            q += 4;
            string s = Encoding.Unicode.GetString(blob, q, len * 2);
            q += len * 2 + 2; // 跳过终止符 / skip the null terminator
            return s;
        }

        private static string FileTimeToString(long ft)
        {
            try { return DateTime.FromFileTimeUtc(ft).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"); }
            catch { return "(bad)"; }
        }

        [DllImport("kernel32.dll")]
        private static extern uint SetErrorMode(uint uMode);

        private static int Main(string[] args)
        {
            // 抑制 WER 对话框，避免异常时进程挂住 / suppress WER dialog so an exception never hangs the run
            SetErrorMode(0x0001 | 0x0002 | 0x8000);
            Console.OutputEncoding = Encoding.UTF8;
            IntPtr target = FindWindowW("EVERYTHING_TASKBAR_NOTIFICATION", null);
            Console.WriteLine(string.Format("[TARGET] hwnd=0x{0:X}", target.ToInt64()));
            if (target == IntPtr.Zero) { Console.WriteLine("[FAIL] Everything not running"); return 2; }

            // 版本号与索引状态 / version and index state
            Console.WriteLine(string.Format("[VERSION] {0}.{1}.{2}.{3}",
                SendMessageW(target, WM_USER, (IntPtr)0, IntPtr.Zero),
                SendMessageW(target, WM_USER, (IntPtr)1, IntPtr.Zero),
                SendMessageW(target, WM_USER, (IntPtr)2, IntPtr.Zero),
                SendMessageW(target, WM_USER, (IntPtr)3, IntPtr.Zero)));
            Console.WriteLine("[IS_DB_LOADED] " + SendMessageW(target, WM_USER, (IntPtr)401, IntPtr.Zero));
            // C 盘是否 NTFS 索引（400，drive_index 2 = C:）/ is C: NTFS-indexed
            Console.WriteLine("[IS_NTFS_INDEXED C:] " + SendMessageW(target, WM_USER, (IntPtr)400, (IntPtr)2));

            // 创建接收窗口 / create the receiver window
            s_proc = WndProc;
            var wc = new WNDCLASS();
            wc.lpfnWndProc = s_proc;
            wc.hInstance = GetModuleHandleW(null);
            wc.lpszClassName = "FDI_QUERY2_WND";
            RegisterClassW(ref wc);
            s_hwnd = CreateWindowExW(0, "FDI_QUERY2_WND", "", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
            Console.WriteLine(string.Format("[MYHWND] hwnd=0x{0:X}", s_hwnd.ToInt64()));
            if (s_hwnd == IntPtr.Zero) return 3;

            uint fullReq = Q2_NAME | Q2_FULL_PATH | Q2_SIZE | Q2_EXTENSION | Q2_DATE_CREATED;

            // 测试 1：普通扩展名查询 / test 1: plain extension query
            Console.WriteLine("[TEST1] search='ext:cs' max=5");
            var b1 = Query2W(target, "ext:cs", 0, 5, SORT_NAME_ASCENDING, fullReq, 5000);
            if (b1 == null) Console.WriteLine("  [TEST1] NO REPLY");
            else DumpList2(b1, 5);

            // 测试 2：U: 盘是否被索引（只取 1 条，读 totitems）/ test 2: is U: indexed (max=1, read totitems)
            Console.WriteLine("[TEST2] search='U:' MATCHPATH max=1  (检查网盘是否被 Everything 索引)");
            var b2 = Query2W(target, "U:", IPC_MATCHPATH, 1, SORT_NAME_ASCENDING, fullReq, 8000);
            if (b2 == null) Console.WriteLine("  [TEST2] NO REPLY");
            else DumpList2(b2, 1);

            // 测试 3：C: 盘规模基准 / test 3: C: volume scale baseline
            Console.WriteLine("[TEST3] search='C:' MATCHPATH max=1");
            var b3 = Query2W(target, "C:", IPC_MATCHPATH, 1, SORT_NAME_ASCENDING, fullReq, 8000);
            if (b3 == null) Console.WriteLine("  [TEST3] NO REPLY");
            else DumpList2(b3, 1);

            // 测试 4：U: 盘深层路径抽样（验证是否真能返回网盘条目）/ test 4: sample a U: subtree
            Console.WriteLine("[TEST4] search='U:\\' MATCHPATH max=3");
            var b4 = Query2W(target, "U:\\", IPC_MATCHPATH, 3, SORT_NAME_ASCENDING, fullReq, 8000);
            if (b4 == null) Console.WriteLine("  [TEST4] NO REPLY");
            else DumpList2(b4, 3);

            DestroyWindow(s_hwnd);
            return 0;
        }
    }
}
