// ScanLock.cs - 每卷扫描互斥 / per-volume scan mutex
// 目的 / purpose:
//   防止「守护的子进程」与「手工 --once」同时对同一卷扫描，避免两个进程同时追加同一个断点队列与状态文件。
//   Prevent a daemon child and a manual --once run from scanning the same volume at the same time; two writers
//   would otherwise append to the same journal and state files concurrently.
using System;
using System.Threading;

namespace FastDiskInfo
{
    internal sealed class ScanLock : IDisposable
    {
        private Mutex _mutex;
        private bool _held;

        internal static string LockName(string drive)
        {
            string letter = string.IsNullOrEmpty(drive) ? "X" : drive.Substring(0, 1).ToUpperInvariant();
            return @"Local\FastDiskInfo.Scan." + letter;
        }

        // 尝试获取；已被占用返回 null 并给出原因 / try to acquire; returns null with a reason when already held
        internal static ScanLock TryAcquire(string drive, out string error)
        {
            error = null;
            var m = new Mutex(false, LockName(drive));
            bool got;
            try
            {
                got = m.WaitOne(0);
            }
            catch (AbandonedMutexException)
            {
                // 上一个持有者异常死亡，锁已自动释放 / the previous owner died, the mutex was released
                got = true;
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name + ": " + ex.Message;
                try { m.Dispose(); } catch { }
                return null;
            }

            if (!got)
            {
                try { m.Dispose(); } catch { }
                error = "另一进程正在扫描该卷 / another process is already scanning this volume (" + LockName(drive) + ")";
                return null;
            }

            var l = new ScanLock();
            l._mutex = m;
            l._held = true;
            return l;
        }

        public void Dispose()
        {
            if (_mutex == null) return;
            try
            {
                if (_held) _mutex.ReleaseMutex();
            }
            catch
            {
                // 释放失败不应影响退出 / a failing release must not break shutdown
            }
            try { _mutex.Dispose(); } catch { }
            _mutex = null;
            _held = false;
        }
    }
}
