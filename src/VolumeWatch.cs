// VolumeWatch.cs - 设备接入检测（WMI Win32_VolumeChangeEvent + 轮询兜底）
// Device arrival detection: WMI Win32_VolumeChangeEvent with a DriveInfo polling fallback
// 说明 / note:
//   Win32_VolumeChangeEvent 的 EventType：1 = 配置改变 / 2 = 设备到达 / 3 = 设备移除 / 4 = 介质插入
//   EventType: 1 = configuration changed, 2 = device arrival, 3 = device removal, 4 = media inserted
//   WMI 在部分权限/环境下不可用（例如受限令牌），此时必须靠轮询兜底，二者可同时开启。
//   WMI may be unavailable under a restricted token; polling is the fallback and both can run together.
using System;
using System.Collections.Generic;
using System.IO;
using System.Management;

namespace FastDiskInfo
{
    internal enum VolumeEventKind
    {
        Arrival = 0,
        Removal = 1,
        MediaInsert = 2,
        Other = 3
    }

    internal sealed class VolumeEvent
    {
        internal VolumeEventKind Kind;
        internal string Drive = string.Empty;   // 形如 "E:" / e.g. "E:"
        internal string Source = string.Empty;  // wmi | poll
    }

    // WMI 监听器 / the WMI watcher
    internal sealed class WmiVolumeWatcher : IDisposable
    {
        private ManagementEventWatcher _watcher;
        private readonly Action<VolumeEvent> _onEvent;
        internal string InitError { get; private set; }

        internal WmiVolumeWatcher(Action<VolumeEvent> onEvent)
        {
            _onEvent = onEvent;
        }

        // 启动监听；失败时记录原因并返回 false（调用方据此退回轮询）
        // start watching; on failure record the reason and return false so the caller can fall back to polling
        internal bool TryStart()
        {
            try
            {
                var query = new WqlEventQuery("SELECT * FROM Win32_VolumeChangeEvent");
                _watcher = new ManagementEventWatcher(query);
                _watcher.EventArrived += OnEventArrived;
                _watcher.Start();
                Log.Info("[wmi] Win32_VolumeChangeEvent 监听已启动 / watcher started");
                return true;
            }
            catch (Exception ex)
            {
                InitError = ex.GetType().Name + ": " + ex.Message;
                Log.Warn("[wmi] 监听启动失败，退回轮询 / watcher failed, falling back to polling: " + InitError);
                if (_watcher != null)
                {
                    try { _watcher.Dispose(); } catch { }
                    _watcher = null;
                }
                return false;
            }
        }

        private void OnEventArrived(object sender, EventArrivedEventArgs e)
        {
            try
            {
                var ev = new VolumeEvent();
                ev.Source = "wmi";

                object typeObj = e.NewEvent["EventType"];
                int type = typeObj == null ? 0 : Convert.ToInt32(typeObj);
                switch (type)
                {
                    case 2: ev.Kind = VolumeEventKind.Arrival; break;
                    case 3: ev.Kind = VolumeEventKind.Removal; break;
                    case 4: ev.Kind = VolumeEventKind.MediaInsert; break;
                    default: ev.Kind = VolumeEventKind.Other; break;
                }

                object nameObj = e.NewEvent["DriveName"];
                ev.Drive = NormalizeDriveName(nameObj == null ? null : Convert.ToString(nameObj));

                _onEvent(ev);
            }
            catch (Exception ex)
            {
                Log.Warn("[wmi] 事件处理异常 / event handling error: " + ex.GetType().Name + ": " + ex.Message);
            }
        }

        // "E:" / "E:" / "\\?\Volume{...}\" 之类的原始名字统一成盘符
        // normalize a raw drive name into a drive letter
        internal static string NormalizeDriveName(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return string.Empty;
            string s = raw.Trim();
            if (s.Length >= 2 && char.IsLetter(s[0]) && s[1] == ':') return char.ToUpperInvariant(s[0]) + ":";
            return string.Empty;
        }

        public void Dispose()
        {
            if (_watcher != null)
            {
                try { _watcher.Stop(); } catch { }
                try { _watcher.Dispose(); } catch { }
                _watcher = null;
            }
        }
    }

    // 轮询检测器：对比前后两次的可用盘符集合 / polling detector comparing the ready drive set
    internal sealed class PollVolumeWatcher
    {
        private HashSet<string> _known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        internal HashSet<string> Snapshot()
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (DriveInfo di in DriveInfo.GetDrives())
                {
                    try
                    {
                        if (!di.IsReady) continue;
                    }
                    catch
                    {
                        continue;
                    }
                    string letter = di.Name.Substring(0, 1).ToUpperInvariant() + ":";
                    set.Add(letter);
                }
            }
            catch (Exception ex)
            {
                Log.Warn("[poll] 枚举盘符失败 / cannot enumerate drives: " + ex.Message);
            }
            return set;
        }

        internal void Prime()
        {
            _known = Snapshot();
        }

        // 上一轮快照里是否已经有这个盘符：一直被轮询看见 = 没有真的插入过（WMI 的卷级到达事件会对
        // 所有挂载卷一并发出来，PnP 重枚举时尤其明显）。
        // whether the previous snapshot already contained the drive: a drive that polling keeps seeing was never
        // really inserted; WMI volume-level arrival events are broadcast for every mounted volume on PnP re-enumeration.
        internal bool IsSteady(string drive)
        {
            if (string.IsNullOrEmpty(drive)) return false;
            return _known.Contains(drive);
        }


        // 与上次快照比较，返回新出现的盘 / compare with the last snapshot and return newly appeared drives
        internal List<VolumeEvent> Check()
        {
            var events = new List<VolumeEvent>();
            HashSet<string> now = Snapshot();

            foreach (string d in now)
            {
                if (!_known.Contains(d))
                {
                    var ev = new VolumeEvent();
                    ev.Kind = VolumeEventKind.Arrival;
                    ev.Drive = d;
                    ev.Source = "poll";
                    events.Add(ev);
                }
            }
            foreach (string d in _known)
            {
                if (!now.Contains(d))
                {
                    var ev = new VolumeEvent();
                    ev.Kind = VolumeEventKind.Removal;
                    ev.Drive = d;
                    ev.Source = "poll";
                    events.Add(ev);
                }
            }

            _known = now;
            return events;
        }
    }
}
