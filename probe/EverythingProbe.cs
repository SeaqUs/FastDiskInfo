// EverythingProbe / Everything 环境探测程序
// 用途：枚举 Everything 进程的顶层窗口、测试命名管道 IPC 是否可达
// Purpose: enumerate Everything top-level windows and test named-pipe IPC reachability
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace EverythingProbe
{
    internal static class Program
    {
        // Win32 窗口枚举委托 / Win32 window enumeration delegate
        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindowW(string lpClassName, string lpWindowName);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindowExW(IntPtr hWndParent, IntPtr hWndChildAfter, string lpszClass, string lpszWindow);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessageW(IntPtr hWnd, uint Msg, IntPtr wParam, ref CopyDataStruct lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct CopyDataStruct
        {
            public IntPtr dwData;
            public int cbData;
            public IntPtr lpData;
        }

        private const uint WM_COPYDATA = 0x004A;

        private static int Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;

            // 第一部分：枚举所有 Everything 进程的窗口 / Part 1: enumerate windows of Everything processes
            var everyPids = new HashSet<uint>();
            foreach (Process p in Process.GetProcessesByName("Everything"))
            {
                everyPids.Add((uint)p.Id);
            }
            Console.WriteLine("[PIDS] Everything process ids: " + string.Join(",", everyPids));

            var found = new List<string>();
            EnumWindows(delegate(IntPtr h, IntPtr l)
            {
                uint pid;
                GetWindowThreadProcessId(h, out pid);
                if (everyPids.Contains(pid))
                {
                    var cn = new StringBuilder(512);
                    GetClassName(h, cn, cn.Capacity);
                    var tt = new StringBuilder(512);
                    GetWindowTextW(h, tt, tt.Capacity);
                    found.Add(string.Format("pid={0} hwnd=0x{1:X} class={2} title={3}", pid, h.ToInt64(), cn, tt));
                }
                return true;
            }, IntPtr.Zero);

            Console.WriteLine("[WINDOWS] count=" + found.Count);
            foreach (var s in found) Console.WriteLine("  " + s);

            // 第二部分：按已知类名查找 / Part 2: look up well-known class names
            string[] classes = new string[]
            {
                "EVERYTHING_TASKBAR_NOTIFICATION",
                "EVERYTHING_TASKBAR_NOTIFICATION_1_5",
                "EVERYTHING_TASKBAR_NOTIFICATION_1_4",
                "EVERYTHING_IPC_WNDCLASS"
            };
            foreach (var c in classes)
            {
                IntPtr h = FindWindowW(c, null);
                Console.WriteLine(string.Format("[FINDC] class={0} hwnd=0x{1:X}", c, h.ToInt64()));
            }

            // 第三部分：命名管道连通性测试 / Part 3: named-pipe connectivity test
            string[] pipes = new string[]
            {
                @"\\.\pipe\Everything IPC",
                @"\\.\pipe\Everything IPC Session 1",
                @"\\.\pipe\Everything Service"
            };
            foreach (var pn in pipes)
            {
                try
                {
                    using (var stream = new System.IO.Pipes.NamedPipeClientStream(".", pn.Replace(@"\\.\pipe\", ""), System.IO.Pipes.PipeDirection.InOut))
                    {
                        stream.Connect(1500);
                        Console.WriteLine("[PIPE] " + pn + " -> CONNECTED");
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[PIPE] " + pn + " -> FAIL " + ex.GetType().Name + ": " + ex.Message);
                }
            }

            // 第四部分：DLL 探测（仅报告是否存在）/ Part 4: DLL presence check (report only)
            string[] dllPaths = new string[]
            {
                @"C:\Program Files\Everything\Everything64.dll",
                @"C:\Program Files\Everything\Everything32.dll"
            };
            foreach (var d in dllPaths)
            {
                Console.WriteLine(string.Format("[DLL] {0} exists={1}", d, System.IO.File.Exists(d)));
            }

            return 0;
        }
    }
}
