// WmProbe / WM_COPYDATA 查询协议探测
// 用途：向 Everything 发送 1.4 风格查询结构体，验证是否可收到结果列表回复
// Purpose: send a 1.4-style query struct to Everything and check whether a result list reply arrives
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace WmProbe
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
        private static extern int GetMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

        [DllImport("user32.dll")]
        private static extern bool TranslateMessage(ref MSG lpMsg);

        [DllImport("user32.dll")]
        private static extern IntPtr DispatchMessageW(ref MSG lpMsg);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetModuleHandleW(string lpModuleName);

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

        // 1.4 查询结构体（固定长度检索串）/ 1.4 query struct with fixed search string
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct IpcQueryW
        {
            public uint reply_hwnd;
            public uint reply_copydata_message;
            public uint search_flags;
            public uint offset;
            public uint max_results;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string search_string;
        }

        private const uint WM_COPYDATA = 0x004A;
        private const uint EVERYTHING_IPC_COPYDATAQUERYW = 2;   // 1.4 查询（宽字符）/ 1.4 wide query
        private const uint EVERYTHING_IPC_COPYDATA_IPC_REPLY = 0x103; // 回复标记 / reply marker
        private const uint MY_REPLY_MSG = 0x8000 + 0x123;       // 自定义回复消息 / custom reply message

        private static int s_replyCount;
        private static readonly List<string> s_replies = new List<string>();
        private static WndProcDelegate s_proc; // 保持委托存活 / keep delegate alive

        private static IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            if (msg == MY_REPLY_MSG)
            {
                int n = (int)wParam;
                string head = "numitems=" + n;
                // 尝试解析 1.4 列表头 / try to parse the 1.4 list header
                try
                {
                    var cds = (CopyDataStruct)Marshal.PtrToStructure(lParam, typeof(CopyDataStruct));
                    head += string.Format(" dwData=0x{0:X} cbData={1}", cds.dwData.ToInt64(), cds.cbData);
                    if (cds.cbData >= 24 && cds.lpData != IntPtr.Zero)
                    {
                        int totfolders = Marshal.ReadInt32(cds.lpData, 0);
                        int totfiles = Marshal.ReadInt32(cds.lpData, 4);
                        int totitems = Marshal.ReadInt32(cds.lpData, 8);
                        int numfolders = Marshal.ReadInt32(cds.lpData, 12);
                        int numfiles = Marshal.ReadInt32(cds.lpData, 16);
                        int numitems = Marshal.ReadInt32(cds.lpData, 20);
                        head += string.Format(" totfolders={0} totfiles={1} totitems={2} numfolders={3} numfiles={4} numitems={5}",
                            totfolders, totfiles, totitems, numfolders, numfiles, numitems);
                        // 解析前几个条目（1.4 item 结构：12 字节）/ parse first few items (1.4 item is 12 bytes)
                        int itemBase = 24;
                        for (int i = 0; i < Math.Min(numitems, 3); i++)
                        {
                            int off = itemBase + i * 12;
                            if (off + 12 > cds.cbData) break;
                            uint flags = (uint)Marshal.ReadInt32(cds.lpData, off);
                            int fnOff = Marshal.ReadInt32(cds.lpData, off + 4);
                            int fpOff = Marshal.ReadInt32(cds.lpData, off + 8);
                            string fn = Marshal.PtrToStringUni(new IntPtr(cds.lpData.ToInt64() + fnOff));
                            string fp = Marshal.PtrToStringUni(new IntPtr(cds.lpData.ToInt64() + fpOff));
                            head += string.Format(" | item{0}: flags=0x{1:X} name={2} path={3}", i, flags, fn, fp);
                        }
                    }
                }
                catch (Exception ex)
                {
                    head += " parse-error=" + ex.GetType().Name;
                }
                s_replies.Add(head);
                s_replyCount++;
                return IntPtr.Zero;
            }
            return DefWndProc(hWnd, msg, wParam, lParam);
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        private static IntPtr DefWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            return DefWindowProcW(hWnd, msg, wParam, lParam);
        }

        private static int Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;
            string query = args.Length > 0 ? args[0] : @"ext:cs";

            IntPtr target = FindWindowW("EVERYTHING_TASKBAR_NOTIFICATION", null);
            Console.WriteLine(string.Format("[TARGET] hwnd=0x{0:X}", target.ToInt64()));
            if (target == IntPtr.Zero)
            {
                Console.WriteLine("[RESULT] FAIL target window not found");
                return 2;
            }

            s_proc = WndProc;
            var wc = new WNDCLASS();
            wc.lpfnWndProc = s_proc;
            wc.hInstance = GetModuleHandleW(null);
            wc.lpszClassName = "FDI_WMPROBE_WND";
            ushort atom = RegisterClassW(ref wc);
            Console.WriteLine("[REGCLASS] atom=" + atom);
            IntPtr hwnd = CreateWindowExW(0, "FDI_WMPROBE_WND", "", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
            Console.WriteLine(string.Format("[MYHWND] hwnd=0x{0:X}", hwnd.ToInt64()));
            if (hwnd == IntPtr.Zero)
            {
                Console.WriteLine("[RESULT] FAIL cannot create receiver window");
                return 3;
            }

            var q = new IpcQueryW();
            q.reply_hwnd = (uint)hwnd.ToInt64();
            q.reply_copydata_message = MY_REPLY_MSG;
            q.search_flags = 0x00000001; // EVERYTHING_IPC_MATCHCASE off; use 0 for default
            q.search_flags = 0;
            q.offset = 0;
            q.max_results = 5;
            q.search_string = query;

            int size = Marshal.SizeOf(typeof(IpcQueryW));
            IntPtr buf = Marshal.AllocHGlobal(size);
            Marshal.StructureToPtr(q, buf, false);

            var cds = new CopyDataStruct();
            cds.dwData = (IntPtr)EVERYTHING_IPC_COPYDATAQUERYW;
            cds.cbData = size;
            cds.lpData = buf;

            Console.WriteLine(string.Format("[SEND] dwData=0x{0:X} cbData={1} query={2}", EVERYTHING_IPC_COPYDATAQUERYW, size, query));
            IntPtr ret = SendMessageW(target, WM_COPYDATA, hwnd, ref cds);
            Console.WriteLine(string.Format("[SEND] SendMessage returned=0x{0:X}", ret.ToInt64()));

            // 泵消息等待回复 / pump messages waiting for the reply
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline && s_replyCount == 0)
            {
                MSG msg;
                while (PeekMessageW(out msg, IntPtr.Zero, 0, 0, 1))
                {
                    TranslateMessage(ref msg);
                    DispatchMessageW(ref msg);
                }
                Thread.Sleep(50);
            }

            Marshal.FreeHGlobal(buf);

            Console.WriteLine("[REPLIES] count=" + s_replyCount);
            foreach (var r in s_replies) Console.WriteLine("  " + r);
            DestroyWindow(hwnd);
            return s_replyCount > 0 ? 0 : 4;
        }

        [DllImport("user32.dll")]
        private static extern bool PeekMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);
    }
}
