// SettingsForm.cs - 常驻盘设置窗口 / the persistent volume settings window
// 为什么需要它 / why this exists:
//   "--config" 只能只读打印配置，用户没有办法在图形界面里勾选常驻盘。本窗口列出「当前可见卷 + 配置里的离线盘」，
//   已常驻的打勾，用户手动调整后点保存才会写入 config.json；点取消不改任何东西（不落盘、不改内存里的对象）。
//   --config only prints the configuration; there was no way to tick the persistent volumes in a GUI. This window
//   lists the visible volumes plus the offline entries from the configuration, ticks the ones already persistent and
//   writes config.json only when the user presses save; cancel changes nothing at all, neither on disk nor in memory.
// 说明 / note:
//   本窗口一律不允许"全选"，也不预勾任何未常驻的盘——常驻盘必须是用户主动勾选的结果。
//   This window never offers a select-all button and never pre-ticks a volume that is not persistent already: the
//   persistent list must be the result of an explicit choice.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace FastDiskInfo
{
    internal sealed class SettingsForm : Form
    {
        // 待显示的行（在线卷在前、离线常驻盘在后），与列表框的条目一一对应
        // the rows to show (online volumes first, offline persistent ones after them), aligned with the list items
        private readonly List<TrayVolumeRow> _rows;
        // 配置对象（保存时才会被修改）/ the configuration object, mutated only when saving
        private readonly VolumeConfig _cfg;
        // 配置文件路径 / the configuration file path
        private readonly string _configPath;

        private readonly CheckedListBox _list = new CheckedListBox();
        private readonly Label _pathLabel = new Label();
        private readonly Label _hintLabel = new Label();
        private readonly Button _saveButton = new Button();
        private readonly Button _cancelButton = new Button();

        internal SettingsForm(string configPath, VolumeConfig cfg)
        {
            _configPath = configPath ?? string.Empty;
            _cfg = cfg ?? new VolumeConfig();

            Text = "FastDiskInfo 常驻盘设置";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterScreen;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = true;
            ClientSize = new Size(700, 460);
            Font = new Font("Microsoft YaHei UI", 9F);

            _rows = TrayLogic.BuildRows(_cfg);
            BuildLayout();
        }

        // 搭界面 / lay the window out
        private void BuildLayout()
        {
            _pathLabel.Text = "配置文件 / config: " + _configPath;
            _pathLabel.Dock = DockStyle.Top;
            _pathLabel.Height = 22;
            _pathLabel.TextAlign = ContentAlignment.MiddleLeft;
            _pathLabel.AutoEllipsis = true;

            _list.Dock = DockStyle.Fill;
            _list.CheckOnClick = true;
            _list.IntegralHeight = false;
            _list.SelectionMode = SelectionMode.One;
            _list.ItemCheck += OnItemCheck;
            for (int i = 0; i < _rows.Count; i++)
            {
                // 只把已常驻的行预勾上；未常驻的一律不勾 / pre-tick only the rows that are persistent already
                _list.Items.Add(_rows[i], _rows[i].IsPersistent);
            }

            _hintLabel.Text = "勾选的盘为常驻盘，会参与定期刷新；未勾选的盘仍会在插入时比对指纹并可能扫描。" + Environment.NewLine +
                              "标记为「离线」的盘当前不可见，只能取消勾选，不能新增。";
            _hintLabel.TextAlign = ContentAlignment.MiddleLeft;

            _saveButton.Text = "保存";
            _saveButton.Size = new Size(96, 30);
            _saveButton.Click += OnSave;

            _cancelButton.Text = "取消";
            _cancelButton.Size = new Size(96, 30);
            _cancelButton.DialogResult = DialogResult.Cancel;
            _cancelButton.Click += OnCancel;

            var buttonBar = new Panel();
            buttonBar.Dock = DockStyle.Bottom;
            buttonBar.Height = 44;
            _saveButton.Location = new Point(buttonBar.Width - 216, 7);
            _cancelButton.Location = new Point(buttonBar.Width - 110, 7);
            _saveButton.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _cancelButton.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            buttonBar.Controls.Add(_saveButton);
            buttonBar.Controls.Add(_cancelButton);
            buttonBar.Resize += delegate
            {
                _saveButton.Location = new Point(buttonBar.Width - 216, 7);
                _cancelButton.Location = new Point(buttonBar.Width - 110, 7);
            };

            var bottom = new Panel();
            bottom.Dock = DockStyle.Bottom;
            bottom.Height = 52;
            _hintLabel.Dock = DockStyle.Fill;
            bottom.Controls.Add(_hintLabel);

            // 添加顺序决定停靠顺序：先 Fill，再自下而上、自上而下的 Dock
            // the order of Add decides the docking order: Fill first, then the top and bottom docks
            Controls.Add(_list);
            Controls.Add(bottom);
            Controls.Add(buttonBar);
            Controls.Add(_pathLabel);

            CancelButton = _cancelButton;
        }

        // 勾选拦截：离线且未常驻的盘不允许被勾上 / intercept ticking: an offline volume that is not persistent
        // already may never be ticked
        private void OnItemCheck(object sender, ItemCheckEventArgs e)
        {
            if (e.Index < 0 || e.Index >= _rows.Count) return;
            TrayVolumeRow row = _rows[e.Index];
            if (e.NewValue == CheckState.Checked && !row.CanBeChecked)
            {
                e.NewValue = CheckState.Unchecked;
            }
        }

        // 保存：应用选择 -> 原子写配置 -> 返回 OK / save: apply the selection, write the configuration atomically, return OK
        private void OnSave(object sender, EventArgs e)
        {
            var selected = new List<string>();
            for (int i = 0; i < _rows.Count; i++)
            {
                if (i < _list.Items.Count && _list.GetItemChecked(i)) selected.Add(_rows[i].Serial);
            }

            try
            {
                TrayLogic.Apply(_cfg, selected, _rows);
                ConfigStore.Save(_configPath, _cfg);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this,
                    "保存配置失败 / cannot save the configuration: " + ex.GetType().Name + ": " + ex.Message,
                    "FastDiskInfo", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            DialogResult = DialogResult.OK;
            Close();
        }

        // 取消：什么都不改 / cancel: change nothing
        private void OnCancel(object sender, EventArgs e)
        {
            DialogResult = DialogResult.Cancel;
            Close();
        }
    }
}
