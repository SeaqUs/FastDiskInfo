// TrayLogic.cs - 托盘 UI 的纯函数层 / the pure logic layer behind the tray UI
// 为什么需要它 / why this exists:
//   托盘设置窗口里「列哪些盘、哪些打勾、保存后配置怎么变」是这批改动里唯一有语义的部分，
//   而 WinForms 窗口在无桌面环境下无法实例化。把这一层抽成不碰 UI、不碰磁盘的纯函数，
//   既能让 --selftest 在任意环境下红绿自测，也能让设置窗口与托盘只做「显示 + 转发」。
//   Deciding which volumes to list, which ones start checked and how saving changes the configuration is the only
//   semantically interesting part of this change, while a WinForms window cannot even be created without a desktop.
//   Extracting that part into pure functions (no UI, no disk) lets --selftest cover every rule in any environment
//   and leaves the settings window and the tray with nothing but display and forwarding.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace FastDiskInfo
{
    // 设置窗口里的一行：一个可见卷或一个配置里的离线常驻盘
    // one row in the settings window: a visible volume or an offline persistent volume taken from the configuration
    internal sealed class TrayVolumeRow
    {
        // 卷序列号（身份主键）/ volume serial number, the identity key
        public string Serial = string.Empty;
        // 卷标，仅用于显示 / volume label, display only
        public string Label = string.Empty;
        // 盘符，形如 "C:" / drive letter such as "C:"
        public string Letter = string.Empty;
        // Fixed / Removable / Network / CDRom
        public string DriveType = string.Empty;
        // 本机当前是否能看到这块盘 / whether this volume is visible right now
        public bool Online;
        // 配置里是否已经把它记为常驻盘 / whether the configuration already lists it as persistent
        public bool IsPersistent;
        // 容量文本，如 "465.8 GB" / capacity text such as "465.8 GB"
        public string SizeText = string.Empty;

        // 是否允许用户把它勾上：在线的盘总能勾；离线的盘只允许「取消已勾选的」而不能新增；
        // 网盘一律不允许（2026-11-26 规则：网盘禁止常驻，改由 --max-age-hours 定期复查）
        // whether the user may tick it: an online volume always can; an offline one only if it is already persistent, so
        // it can be unticked but never newly added; network volumes never can (rule of 2026-11-26: network volumes cannot
        // be persistent and are refreshed by --max-age-hours instead)
        internal bool CanBeChecked
        {
            get
            {
                if (IsNetwork) return false;
                return Online || IsPersistent;
            }
        }

        // 是否网盘 / whether this row is a network volume
        internal bool IsNetwork
        {
            get { return ConfigStore.IsNetworkType(DriveType); }
        }

        // 列表里显示的一行文本 / the text of one line in the list
        // 形如 "[x] C:  OS  (Fixed, 465.8 GB)" 或 "[ ] F:  (Removable, 离线)"
        // for example "[x] C:  OS  (Fixed, 465.8 GB)" or "[ ] F:  (Removable, 离线)"
        internal string DisplayText()
        {
            string mark = IsPersistent ? "[x]" : "[ ]";
            string letter = string.IsNullOrEmpty(Letter) ? "?:" : Letter;
            string type = string.IsNullOrEmpty(DriveType) ? "未知" : DriveType;
            string size = Online ? (string.IsNullOrEmpty(SizeText) ? "容量未知" : SizeText) : TrayLogic.OfflineText;
            string label = string.IsNullOrEmpty(Label) ? string.Empty : Label + "  ";
            // 网盘额外标注：勾选框对它无效，免得用户以为勾了会生效
            // network volumes carry an extra note because ticking is disabled for them
            string note = IsNetwork ? TrayLogic.NetworkNoPersistentText : string.Empty;
            return mark + " " + letter + "  " + label + "(" + type + ", " + size + ")" + note;
        }

        // CheckedListBox 直接显示 ToString() 的结果 / the CheckedListBox renders whatever ToString() returns
        public override string ToString()
        {
            return DisplayText();
        }
    }

    // 托盘的纯函数层：建行、应用选择、生成提示文本 / the pure logic layer: build rows, apply a selection, build the tooltip
    internal static class TrayLogic
    {
        // 离线盘在界面上的统一说法 / the single wording used for an offline volume in the UI
        internal const string OfflineText = "离线";

        // 网盘行尾的附加说明：网盘不支持常驻（2026-11-26 规则）
        // trailing note for network rows: network volumes cannot be persistent (rule of 2026-11-26)
        internal const string NetworkNoPersistentText = "  [网盘不支持常驻]";

        // 枚举本机当前可见且已就绪的卷 / enumerate the volumes that are visible and ready right now
        internal static List<TrayVolumeRow> ScanOnlineVolumes()
        {
            var rows = new List<TrayVolumeRow>();
            DriveInfo[] drives;
            try
            {
                drives = DriveInfo.GetDrives();
            }
            catch (Exception ex)
            {
                Log.Warn("[tray] 枚举盘符失败 / cannot enumerate drives: " + ex.GetType().Name + ": " + ex.Message);
                return rows;
            }

            foreach (DriveInfo di in drives)
            {
                try
                {
                    if (di == null || !di.IsReady) continue;
                }
                catch
                {
                    continue;
                }

                var row = new TrayVolumeRow();
                row.Online = true;
                try
                {
                    string name = di.Name;
                    row.Letter = string.IsNullOrEmpty(name) ? string.Empty : name.Substring(0, Math.Min(2, name.Length));
                }
                catch
                {
                    row.Letter = string.Empty;
                }
                try
                {
                    row.Label = di.VolumeLabel ?? string.Empty;
                }
                catch
                {
                    row.Label = string.Empty;
                }
                try
                {
                    row.DriveType = di.DriveType.ToString();
                }
                catch
                {
                    row.DriveType = string.Empty;
                }
                try
                {
                    row.SizeText = FormatSize(di.TotalSize);
                }
                catch
                {
                    row.SizeText = string.Empty;
                }
                try
                {
                    row.Serial = VolumeIdentity.Serial8(row.Letter);
                }
                catch
                {
                    row.Serial = VolumeIdentity.NoSerial;
                }
                if (string.IsNullOrEmpty(row.Serial)) row.Serial = VolumeIdentity.NoSerial;

                rows.Add(row);
            }
            return rows;
        }

        // 枚举当前可见卷 + 配置里的离线常驻盘，组装设置窗口的行
        // build the rows for the settings window from the visible volumes plus the offline persistent ones
        internal static List<TrayVolumeRow> BuildRows(VolumeConfig cfg)
        {
            return BuildRows(cfg, ScanOnlineVolumes());
        }

        // 可注入在线行的重载（自检用：不依赖本机真实磁盘）/ overload taking the online rows, used by the self test
        internal static List<TrayVolumeRow> BuildRows(VolumeConfig cfg, List<TrayVolumeRow> online)
        {
            var rows = new List<TrayVolumeRow>();

            if (online != null)
            {
                foreach (TrayVolumeRow r in online)
                {
                    if (r == null) continue;
                    r.Online = true;
                    r.IsPersistent = cfg != null && !string.IsNullOrEmpty(r.Serial) && cfg.IsPersistent(r.Serial);
                    rows.Add(r);
                }
            }

            // 配置里有、但当前看不见的盘必须仍然出现，否则用户永远无法取消它
            // a volume that is in the configuration but not visible right now must still appear, otherwise the user
            // could never untick it
            if (cfg != null)
            {
                foreach (PersistentVolume v in cfg.PersistentVolumes)
                {
                    if (v == null || string.IsNullOrEmpty(v.Serial)) continue;
                    bool present = false;
                    foreach (TrayVolumeRow r in rows)
                    {
                        if (string.Equals(r.Serial, v.Serial.Trim(), StringComparison.OrdinalIgnoreCase))
                        {
                            present = true;
                            break;
                        }
                    }
                    if (present) continue;

                    var row = new TrayVolumeRow();
                    row.Serial = v.Serial.Trim();
                    row.Label = v.Label ?? string.Empty;
                    row.Letter = v.Letter ?? string.Empty;
                    row.DriveType = v.DriveType ?? string.Empty;
                    row.Online = false;
                    row.IsPersistent = true;
                    row.SizeText = string.Empty;
                    rows.Add(row);
                }
            }

            return rows;
        }

        // 把选中的序列号集合应用到配置 / apply the selected set of serial numbers to the configuration
        internal static void Apply(VolumeConfig cfg, IEnumerable<string> selectedSerials)
        {
            Apply(cfg, selectedSerials, ScanOnlineVolumes());
        }

        // 可注入已知行的重载（自检用）：只有出现在 known 里的序列号才能被新增，未知序列号直接忽略
        // overload taking the known rows, used by the self test: only serials present in known can be added, unknown
        // serials are ignored instead of creating a dirty entry
        internal static void Apply(VolumeConfig cfg, IEnumerable<string> selectedSerials, List<TrayVolumeRow> known)
        {
            if (cfg == null) return;

            var selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (selectedSerials != null)
            {
                foreach (string s in selectedSerials)
                {
                    if (string.IsNullOrEmpty(s)) continue;
                    string t = s.Trim();
                    if (t.Length > 0) selected.Add(t);
                }
            }

            // 先移除：配置里有但没被选中的，全部删掉（含离线项）/ remove first: everything in the configuration that
            // is not selected is dropped, offline entries included
            List<string> existing = cfg.Serials();
            foreach (string s in existing)
            {
                if (!selected.Contains(s)) cfg.Remove(s);
            }

            // 再新增：只接受 known 里存在的序列号，且携带它的卷标 / 盘符 / 类型；已存在的不动（幂等）
            // then add: only serials present in known are accepted, carrying its label, letter and drive type; entries
            // that already exist are left untouched, which keeps the whole call idempotent
            if (known == null) return;
            foreach (TrayVolumeRow r in known)
            {
                if (r == null || string.IsNullOrEmpty(r.Serial)) continue;
                string serial = r.Serial.Trim();
                if (serial.Length == 0) continue;
                if (!selected.Contains(serial)) continue;
                if (cfg.IsPersistent(serial)) continue;

                var pv = new PersistentVolume();
                pv.Serial = serial;
                pv.Label = r.Label ?? string.Empty;
                pv.Letter = r.Letter ?? string.Empty;
                pv.DriveType = r.DriveType ?? string.Empty;
                pv.AddedAt = string.Empty;   // Add 会补当前时间 / Add fills in the current timestamp
                cfg.Add(pv);
            }
        }

        // 托盘图标的提示文本，如 "FastDiskInfo - 2 个常驻盘"
        // the tray tooltip, for example "FastDiskInfo - 2 个常驻盘"
        internal static string BuildTooltip(VolumeConfig cfg)
        {
            int count = cfg == null ? 0 : cfg.Serials().Count;
            return "FastDiskInfo - " + count.ToString(CultureInfo.InvariantCulture) + " 个常驻盘";
        }

        // 容量文本：>= 1 GB 用一位小数的 GB，否则用整数的 MB
        // capacity text: one decimal of GB from one gigabyte up, whole megabytes below that
        internal static string FormatSize(long bytes)
        {
            if (bytes <= 0) return "0 MB";
            double gb = bytes / 1073741824.0;
            if (gb >= 1.0) return gb.ToString("F1", CultureInfo.InvariantCulture) + " GB";
            double mb = bytes / 1048576.0;
            return mb.ToString("F0", CultureInfo.InvariantCulture) + " MB";
        }
    }
}
