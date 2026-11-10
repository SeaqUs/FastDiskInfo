// HexProbe / QUERY2W 回复块精确定位
// 用途：对单条查询结果完整 hexdump，逐字段定位，确定 1.5 的实际回复布局
// Purpose: full hexdump of a single-result reply to pin down the actual 1.5 layout
using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace HexProbe
{
    internal static class Program
    {
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindowW(string lpClassName, string lpWindowName);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessageW(IntPtr hWnd, uint Msg, IntPtr wParam, ref CopyDataStruct lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern ushort RegisterClassW(ref WNDCLASS lpWndClass);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateWindowExW(int dwExStyle, string lpClassName, string lpWindowName,
            int dwStyle, int x, int y, int nWidth, int nHeight, IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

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

        [DllImport("kernel32.dll")]
        private static extern uint SetErrorMode(uint uMode);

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
        private static byte[] s_reply;
        private static int s_cbData;
        private static WndProcDelegate s_proc;
        private static IntPtr s_hwnd;

        private static IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            if (msg == WM_COPYDATA)
            {
                var cds = (CopyDataStruct)Marshal.PtrToStructure(lParam, typeof(CopyDataStruct));
                if (cds.cbData > 0 && cds.lpData != IntPtr.Zero)
                {
                    var buf = new byte[cds.cbData];
                    Marshal.Copy(cds.lpData, buf, 0, cds.cbData);
                    s_reply = buf;
                    s_cbData = cds.cbData;
                }
                return (IntPtr)1;
            }
            return DefWindowProcW(hWnd, msg, wParam, lParam);
        }

        private static int Main(string[] args)
        {
            SetErrorMode(0x0001 | 0x0002 | 0x8000);
            Console.OutputEncoding = Encoding.UTF8;

            string search = args.Length > 0 ? args[0] : "ext:cs";
            // 请求字段可由第二个参数指定（十六进制）/ request flags may be given as hex in the second argument
            uint reqFlags = 0x01 | 0x04 | 0x10 | 0x20;
            if (args.Length > 1)
            {
                uint parsed;
                if (uint.TryParse(args[1], System.Globalization.NumberStyles.HexNumber, CultureInfo.InvariantCulture, out parsed))
                {
                    reqFlags = parsed;
                }
            }
            uint maxResults = 1;
            if (args.Length > 2)
            {
                uint parsedMax;
                if (uint.TryParse(args[2], out parsedMax)) maxResults = parsedMax;
            }

            IntPtr target = FindWindowW("EVERYTHING_TASKBAR_NOTIFICATION", null);
            if (target == IntPtr.Zero) { Console.WriteLine("[FAIL] Everything not running"); return 2; }

            s_proc = WndProc;
            var wc = new WNDCLASS();
            wc.lpfnWndProc = s_proc;
            wc.hInstance = GetModuleHandleW(null);
            wc.lpszClassName = "FDI_HEX_WND";
            RegisterClassW(ref wc);
            s_hwnd = CreateWindowExW(0, "FDI_HEX_WND", "", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);

            byte[] sb = Encoding.Unicode.GetBytes(search + "\0");
            int headerLen = 28;
            int total = headerLen + sb.Length;
            IntPtr buf = Marshal.AllocHGlobal(total);
            int off = 0;
            Marshal.WriteInt32(buf, off, (int)s_hwnd.ToInt64()); off += 4;
            Marshal.WriteInt32(buf, off, 0x1234); off += 4;
            Marshal.WriteInt32(buf, off, 0); off += 4;
            Marshal.WriteInt32(buf, off, 0); off += 4;
            Marshal.WriteInt32(buf, off, 1); off += 4;
            Marshal.WriteInt32(buf, off, (int)reqFlags); off += 4;
            Marshal.WriteInt32(buf, off, 1); off += 4;
            Marshal.Copy(sb, 0, new IntPtr(buf.ToInt64() + headerLen), sb.Length);

            var cds = new CopyDataStruct();
            cds.dwData = (IntPtr)18;
            cds.cbData = total;
            cds.lpData = buf;
            Console.WriteLine("[SEND] dwData=18 search='" + search + "' req=0x" + reqFlags.ToString("X") + " sendret=" +
                SendMessageW(target, WM_COPYDATA, s_hwnd, ref cds).ToInt64());
            Marshal.FreeHGlobal(buf);

            var deadline = DateTime.UtcNow.AddSeconds(6);
            while (DateTime.UtcNow < deadline && s_reply == null)
            {
                MSG m;
                while (PeekMessageW(out m, IntPtr.Zero, 0, 0, 1)) { TranslateMessage(ref m); DispatchMessageW(ref m); }
                Thread.Sleep(20);
            }
            if (s_reply == null) { Console.WriteLine("[FAIL] no reply"); return 4; }

            Console.WriteLine("[REPLY] cbData=" + s_cbData + " blobLength=" + s_reply.Length);
            for (int i = 0; i < s_reply.Length; i += 16)
            {
                var line = new StringBuilder();
                line.Append(i.ToString("D4") + ": ");
                int n = Math.Min(16, s_reply.Length - i);
                for (int j = 0; j < 16; j++)
                {
                    if (j < n) line.Append(s_reply[i + j].ToString("X2") + " ");
                    else line.Append("   ");
                }
                line.Append("  ");
                for (int j = 0; j < n; j++)
                {
                    byte bb = s_reply[i + j];
                    line.Append((bb >= 32 && bb < 127) ? (char)bb : '.');
                }
                Console.WriteLine(line.ToString());
            }
            return 0;
        }
    }
}
