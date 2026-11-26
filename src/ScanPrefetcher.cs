// ScanPrefetcher.cs - 目录枚举的并行预取（任务 7 ④）
// ScanPrefetcher.cs - parallel prefetch of directory listings (task 7 ④)
// 背景 / Background：
//   直枚举的瓶颈不在写盘而在「一次目录列举一次 syscall 延迟 + ACL 错误」，单线程串行遍历时 CPU 大量时间在等待。
//   这里把「下一批子目录的列举」放到后台线程并行做，主循环仍然单线程按 DFS 顺序消费结果——
//   于是 journal / inventory / counters 的写入顺序与语义**完全不变**（不需要分片，也不会引入竞争）。
//   The direct enumerator is not limited by disk writes but by the syscall latency and ACL errors of one listing at a
//   time; a serial walk leaves the CPU waiting. This class issues the next batch of child listings on background
//   threads while the main loop keeps consuming results in DFS order, so the order and semantics of the journal,
//   inventory and counters stay exactly as they were (no sharding, no contention).
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace FastDiskInfo
{
    internal sealed class ScanPrefetcher : IDisposable
    {
        // 一次列举的结果 / the outcome of one listing
        private sealed class Result
        {
            internal List<FoundEntry> Entries = new List<FoundEntry>();
            internal int Error;
        }

        private readonly SemaphoreSlim _gate;
        private readonly Dictionary<string, Result> _cache = new Dictionary<string, Result>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _inflight = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly object _sync = new object();
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        // 缓存上限：一条宽目录（例如 C:\Windows）可能有几千个子目录，上限太小会让预取几乎全部落空。
        // 每个条目只是一个列举结果（平均几百字节到几 KB），上限按 threads × 256 计，实测内存占用在几 MB 量级。
        // cache cap: a wide directory such as C:\Windows has thousands of children, and a tiny cap makes almost every
        // prefetch useless. Each entry is one listing result (hundreds of bytes to a few kilobytes), so the cap is
        // threads × 256, which stays in the low megabytes in practice.
        private readonly int _cacheLimit;

        internal long Hits;
        internal long Misses;
        internal readonly int Threads;

        internal ScanPrefetcher(int threads)
        {
            Threads = threads < 1 ? 1 : threads;
            _gate = new SemaphoreSlim(Threads);
            _cacheLimit = Threads * 256;
        }

        // 取命中结果（命中则填好 buffer/err 并返回 true）/ take a cached result, filling buffer and the error code
        internal bool TryTake(string dir, List<FoundEntry> buffer, out int win32Error)
        {
            Result hit = null;
            lock (_sync)
            {
                Result found;
                if (_cache.TryGetValue(dir, out found))
                {
                    hit = found;
                    _cache.Remove(dir);
                }
            }
            if (hit == null)
            {
                win32Error = 0;
                Interlocked.Increment(ref Misses);
                return false;
            }
            buffer.Clear();
            buffer.AddRange(hit.Entries);
            win32Error = hit.Error;
            Interlocked.Increment(ref Hits);
            return true;
        }

        // 对一批目录发起后台列举 / start background listings for a batch of directories
        internal void Prefetch(List<string> dirs)
        {
            if (dirs == null || dirs.Count == 0) return;
            foreach (string dir in dirs)
            {
                if (_cts.IsCancellationRequested) return;
                lock (_sync)
                {
                    if (_cache.Count >= _cacheLimit) return;
                    if (_inflight.Contains(dir) || _cache.ContainsKey(dir)) continue;
                    _inflight.Add(dir);
                }
                string captured = dir;
                Task.Run(delegate
                {
                    bool tookGate = false;
                    try
                    {
                        _gate.Wait();
                        tookGate = true;
                        if (_cts.IsCancellationRequested) return;
                        var entry = new Result();
                        int err;
                        DirectEnumerator.EnumerateChildren(captured, entry.Entries, out err);
                        entry.Error = err;
                        lock (_sync)
                        {
                            _cache[captured] = entry;
                        }
                    }
                    catch
                    {
                        // 预取失败不影响主流程：未命中的目录稍后由主循环同步枚举
                        // a failed prefetch is harmless: an unhit directory is enumerated synchronously by the main loop
                    }
                    finally
                    {
                        lock (_sync)
                        {
                            _inflight.Remove(captured);
                        }
                        if (tookGate) _gate.Release();
                    }
                });
            }
        }

        public void Dispose()
        {
            try { _cts.Cancel(); } catch { }
            try { _gate.Dispose(); } catch { }
            lock (_sync)
            {
                _cache.Clear();
                _inflight.Clear();
            }
        }
    }
}
