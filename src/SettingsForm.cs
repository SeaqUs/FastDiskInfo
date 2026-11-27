// SettingsForm.cs - 常驻盘与索引设置窗口 / the persistent volume and index settings window
// 为什么需要它 / why this exists:
//   "--config" 只能只读打印配置，用户没有办法在图形界面里勾选常驻盘。本窗口列出「当前可见卷 + 配置里的离线盘」，
//   已常驻的打勾，用户手动调整后点保存才会写入 config.json；点取消不改任何东西（不落盘、不改内存里的对象）。
//   --config only prints the configuration; there was no way to tick the persistent volumes in a GUI. This window
//   lists the visible volumes plus the offline entries from the configuration, ticks the ones already persistent and
//   writes config.json only when the user presses save; cancel changes nothing at all, neither on disk nor in memory.
//   本轮扩展（管理员要求）：把「索引输出目录」与「索引层数」也搬到 GUI 里。
//   This round adds, as the administrator asked: the index output directory and the note depth, both editable here.
// 说明 / note:
//   1) 本窗口一律不允许"全选"，也不预勾任何未常驻的盘——常驻盘必须是用户主动勾选的结果。
//      This window never offers a select-all button and never pre-ticks a volume that is not persistent already: the
//      persistent list must be the result of an explicit choice.
//   2) 索引输出目录留空表示「用默认的 C:\FastDiskInfo」；配置文件的**位置**不受它影响（配置仍在 <out>\config.json
//      或 --config 指定的地方），因此改这里不会把配置文件搬走。
//      An empty index output root means "use the default C:\FastDiskInfo". The *location* of the configuration file is
//      unaffected (it stays at <out>\config.json or wherever --config points), so editing this field never moves it.
//   3) 层数越大笔记越细；超过该层的文件并入上层目录的笔记。
//      A larger depth means finer notes; files below the configured depth are folded into the note of the ancestor.
//   4) 开机自启走 HKCU 的 Run 键，与 --install-autostart / --uninstall-autostart 完全同一套逻辑：
//      打开窗口时只读判定初始状态，保存时按勾选调用安装或卸载；注册表读不出来时勾选框禁用并给出原因，
//      绝不让整个设置窗口报错。失败一律弹提示，不做静默失败。
//      Start with Windows uses the HKCU Run key through exactly the same logic as --install-autostart and
//      --uninstall-autostart: the initial state is read (read only) when the window opens, and saving installs or
//      removes the entry according to the tick box. When the registry cannot be read the box is disabled and the
//      reason is shown; the settings window itself never fails. Every failure is reported, never swallowed.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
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

        // ---- 索引设置区 / the index settings area ----
        // 索引输出目录（空 = 使用默认 C:\FastDiskInfo）/ the index output root, empty means the built-in default
        private readonly TextBox _outRootBox = new TextBox();
        private readonly Button _browseButton = new Button();
        // 索引层数 1..5 / the note depth, 1..5
        private readonly NumericUpDown _depthBox = new NumericUpDown();
        private readonly Label _outRootLabel = new Label();
        private readonly Label _depthLabel = new Label();
        private readonly Label _outRootHint = new Label();

        // ---- 扫描引擎状态 / the scan engine status ----
        // 只读显示，打开窗口时刷新一次；放在索引设置区最后一行，便于用户判断「这次为什么慢」
        // read only, refreshed when the window opens, placed on the last row of the index area so users can tell why a
        // run was slow
        private readonly Label _engineLabel = new Label();

        // ---- 开机自启 / start with Windows ----
        // 勾选框与状态提示 / the tick box and the state hint
        private readonly CheckBox _autoStartBox = new CheckBox();
        private readonly Label _autoStartHint = new Label();
        // 扫描完成通知开关 / the scan-completion notification switch
        private readonly CheckBox _notifyBox = new CheckBox();
        private readonly Label _notifyHint = new Label();
        // 打开窗口时的自启状态快照（只读探测）/ the auto start snapshot taken when the window opens (read only)
        private AutoStartStatus _autoStartState;
        // 注册表是否可读：不可读时勾选框禁用 / whether the registry was readable, the box is disabled when it was not
        private bool _autoStartUsable;
        // 完整路径提示：路径常常很长，文本框放不下，用 ToolTip 显示全文
        // the full path tooltip: a path is often longer than the box, so the whole text is shown in a tooltip
        private readonly ToolTip _toolTip = new ToolTip();

        internal SettingsForm(string configPath, VolumeConfig cfg)
        {
            _configPath = configPath ?? string.Empty;
            _cfg = cfg ?? new VolumeConfig();

            Text = "FastDiskInfo 设置：常驻盘 / 索引";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterScreen;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = true;
            ClientSize = new Size(700, 616);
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

            Panel indexPanel = BuildIndexPanel();

            _hintLabel.Text = "勾选的盘为常驻盘，会参与定期刷新；未勾选的盘仍会在插入时比对指纹并可能扫描。" + Environment.NewLine +
                              "网盘不支持常驻（勾不上），它统一按 --max-age-hours 定期复查。" + Environment.NewLine +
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
            Controls.Add(indexPanel);
            Controls.Add(_pathLabel);

            CancelButton = _cancelButton;
        }

        // 索引设置区：输出目录（文本框 + 浏览）与层数（数字框）/ the index area: output root plus depth
        private Panel BuildIndexPanel()
        {
            var panel = new Panel();
            panel.Dock = DockStyle.Bottom;
            panel.Height = 228;
            panel.Padding = new Padding(0);

            // 第一行：索引输出目录 / first row: the index output root
            _outRootLabel.Text = "索引输出目录：";
            _outRootLabel.Location = new Point(12, 18);
            _outRootLabel.Size = new Size(96, 22);
            _outRootLabel.TextAlign = ContentAlignment.MiddleLeft;

            // 控件宽度按「长路径也放得下」来定：文本太长时 ToolTip 显示全文
            // the width is chosen so a long path still fits; the full text is available through the tooltip
            _outRootBox.Location = new Point(112, 16);
            _outRootBox.Size = new Size(456, 24);
            _outRootBox.Text = _cfg.OutRoot == null ? string.Empty : _cfg.OutRoot;
            _outRootBox.TextChanged += delegate { UpdateOutRootTooltip(); };
            UpdateOutRootTooltip();

            _browseButton.Text = "浏览…";
            _browseButton.Location = new Point(576, 15);
            _browseButton.Size = new Size(100, 26);
            _browseButton.Click += OnBrowse;

            _outRootHint.Text = "留空 = 默认 C:\\FastDiskInfo；只影响索引写在哪，配置文件的放法不变";
            _outRootHint.Location = new Point(112, 42);
            _outRootHint.Size = new Size(564, 18);
            _outRootHint.ForeColor = Color.DimGray;

            // 第二行：索引层数 / second row: the note depth
            _depthLabel.Text = "索引层数：";
            _depthLabel.Location = new Point(12, 68);
            _depthLabel.Size = new Size(96, 22);
            _depthLabel.TextAlign = ContentAlignment.MiddleLeft;

            _depthBox.Location = new Point(112, 66);
            _depthBox.Size = new Size(64, 24);
            _depthBox.Minimum = ConfigStore.MinIndexDepth;
            _depthBox.Maximum = ConfigStore.MaxIndexDepth;
            _depthBox.Increment = 1;
            _depthBox.Value = ClampDepthForBox(_cfg.IndexDepth);

            var depthHint = new Label();
            depthHint.Text = "层数越大笔记越细，超过该层的文件并入上层目录";
            depthHint.Location = new Point(188, 68);
            depthHint.Size = new Size(488, 22);
            depthHint.ForeColor = Color.DimGray;
            depthHint.TextAlign = ContentAlignment.MiddleLeft;

            // 第三行：开机自启 / third row: start with Windows
            _autoStartState = AutoStartManager.Query();
            _autoStartUsable = _autoStartState.Readable;

            _autoStartBox.Text = "开机自启 / Start with Windows";
            _autoStartBox.Location = new Point(8, 98);
            _autoStartBox.Size = new Size(280, 24);
            _autoStartBox.Checked = _autoStartUsable && _autoStartState.Installed;
            _autoStartBox.Enabled = _autoStartUsable;

            _autoStartHint.Location = new Point(112, 122);
            _autoStartHint.Size = new Size(564, 20);
            _autoStartHint.ForeColor = _autoStartUsable ? Color.DimGray : Color.Firebrick;
            if (_autoStartUsable)
            {
                _autoStartHint.Text = "登录时自动启动 --daemon（写 HKCU 的 Run 键，不需要管理员权限）";
            }
            else
            {
                // 读不到注册表：勾选框禁用并说明原因，窗口其余部分照常可用
                // the registry is unreadable: disable the box and say why, the rest of the window keeps working
                _autoStartHint.Text = "无法读取注册表，开机自启设置不可用 / cannot read the registry: " + _autoStartState.Error;
                _autoStartHint.Size = new Size(564, 28);
            }

            panel.Controls.Add(_outRootLabel);
            panel.Controls.Add(_outRootBox);
            panel.Controls.Add(_browseButton);
            panel.Controls.Add(_outRootHint);
            panel.Controls.Add(_depthLabel);
            panel.Controls.Add(_depthBox);
            panel.Controls.Add(depthHint);
            panel.Controls.Add(_autoStartBox);
            panel.Controls.Add(_autoStartHint);
            panel.Controls.Add(_notifyBox);
            panel.Controls.Add(_notifyHint);

            // 扫描完成通知：与开机自启同一列排版，默认勾选（配置缺省即为开）
            // the notification switch, laid out like the autostart row; checked by default because config defaults to on
            _notifyBox.Text = "扫描完成时弹提示 / Notify when a scan finishes";
            _notifyBox.Location = new Point(8, 148);
            _notifyBox.Size = new Size(360, 24);
            _notifyBox.Checked = _cfg == null || _cfg.ScanNotify;

            _notifyHint.Location = new Point(112, 172);
            _notifyHint.Size = new Size(564, 20);
            _notifyHint.ForeColor = Color.DimGray;
            _notifyHint.Text = "扫完盘在右下角弹约 10 秒的气泡（多卷完成合成一条；关掉则不弹）";

            // 第四行：扫描引擎状态（只读，无交互控件、不进配置文件）
            // fourth row: the scan engine status, read only, no interactive control and nothing written to the configuration
            _engineLabel.Text = "扫描引擎 / scan engine: " + EngineStatusText();
            _engineLabel.Location = new Point(12, 198);
            _engineLabel.Size = new Size(664, 22);
            _engineLabel.ForeColor = Color.DimGray;
            _engineLabel.TextAlign = ContentAlignment.MiddleLeft;
            panel.Controls.Add(_engineLabel);
            return panel;
        }

        // 当前扫描引擎的描述：Everything 在运行就用其索引，否则退回直枚举（功能一致，只是慢）
        // a description of the current scan engine: Everything's index while it runs, otherwise direct enumeration with the
        // same output, only slower
        internal static string EngineStatusText()
        {
            // 探测只是 FindWindow：不建立连接、不加载 DLL、不建管道 / the probe is FindWindow only, so no connection, no DLL and no pipe
            if (EverythingClient.IsAvailable())
            {
                return "Everything（已连接 / connected）";
            }
            return "直枚举（未检测到 Everything / not detected）";
        }

        // 数字框的取值范围不允许越界值（配置里若被改坏过，这里先夹住再显示）
        // the spin box has no out of range value: a hand edited configuration that went out of range is clamped first
        private static decimal ClampDepthForBox(int depth)
        {
            int clamped = ConfigStore.ClampIndexDepth(depth);
            return clamped;
        }

        // ToolTip 显示完整路径（空值给出「默认」说明）/ the tooltip shows the whole path, with an explanation when empty
        private void UpdateOutRootTooltip()
        {
            try
            {
                string text = (_outRootBox.Text ?? string.Empty).Trim();
                _toolTip.SetToolTip(_outRootBox, text.Length == 0
                    ? "留空表示使用默认目录 / empty means the default directory: " + ConfigStore.DefaultOutRoot
                    : text);
                // 路径过长时把光标移到末尾，让人一眼看到结尾的目录名
                // with a very long path move the caret to the end so the final segment is visible
                if (text.Length > 48 && _outRootBox.TextLength > 0)
                {
                    _outRootBox.SelectionStart = _outRootBox.TextLength;
                }
            }
            catch { }
        }

        // 浏览：目录选择对话框 / browse: pick a directory
        private void OnBrowse(object sender, EventArgs e)
        {
            try
            {
                using (var dialog = new FolderBrowserDialog())
                {
                    dialog.Description = "选择索引输出目录 / choose the index output directory";
                    dialog.ShowNewFolderButton = true;
                    string current = (_outRootBox.Text ?? string.Empty).Trim();
                    if (current.Length > 0)
                    {
                        try { if (Directory.Exists(current)) dialog.SelectedPath = current; } catch { }
                    }
                    if (dialog.ShowDialog(this) == DialogResult.OK && !string.IsNullOrEmpty(dialog.SelectedPath))
                    {
                        _outRootBox.Text = dialog.SelectedPath;
                        UpdateOutRootTooltip();
                    }
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(this,
                    "打开目录选择框失败 / cannot open the folder picker: " + ex.GetType().Name + ": " + ex.Message,
                    "FastDiskInfo", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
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

        // 保存：应用选择与索引设置 -> 原子写配置 -> 返回 OK
        // save: apply the selection plus the index settings, write the configuration atomically, return OK
        private void OnSave(object sender, EventArgs e)
        {
            var selected = new List<string>();
            for (int i = 0; i < _rows.Count; i++)
            {
                if (i < _list.Items.Count && _list.GetItemChecked(i)) selected.Add(_rows[i].Serial);
            }

            // 目录校验：留空合法（用默认），非空必须是绝对路径，否则不落盘并明确报错
            // path validation: empty is legal and means "use the default", while a non-empty value must be an absolute
            // path; anything else is refused loudly instead of being written to the configuration
            string outRoot = (_outRootBox.Text ?? string.Empty).Trim();
            if (outRoot.Length > 0 && !Path.IsPathRooted(outRoot))
            {
                MessageBox.Show(this,
                    "索引输出目录必须是绝对路径，例如 D:\\FastDiskIndex；留空表示使用默认目录。\n" +
                    "The index output root must be an absolute path such as D:\\FastDiskIndex; leave it empty for the default.",
                    "FastDiskInfo", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                _outRootBox.Focus();
                return;
            }

            // 开机自启：勾选状态没变时也要走一遍，因为输出根可能变了，Run 值里的 --out 需要同步刷新。
            // 两个入口本身都是幂等的（内容相同即不动、本来没装也不算错），失败时弹提示并保持窗口打开，绝不静默失败。
            // start with Windows: the call is made even when the tick did not change, because the output root may have
            // changed and the --out inside the Run value has to follow. Both entry points are idempotent (identical
            // contents are a no-op and a missing entry is not an error), and a failure is reported with the window
            // left open instead of being swallowed.
            if (_autoStartUsable)
            {
                string effectiveRoot = outRoot.Length > 0 ? outRoot : ConfigStore.DefaultOutRoot;
                string autoMessage = null;
                bool autoOk;
                if (_autoStartBox.Checked)
                {
                    string autoWritten = null;
                    autoOk = AutoStartManager.Install(Application.ExecutablePath, effectiveRoot, out autoMessage, out autoWritten);
                }
                else
                {
                    autoOk = AutoStartManager.Uninstall(out autoMessage);
                }
                if (!autoOk)
                {
                    MessageBox.Show(this,
                        "开机自启设置失败，配置未保存。\n" +
                        "The start with Windows setting failed, the configuration was not saved.\n\n" + autoMessage,
                        "FastDiskInfo", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }
            }

            try
            {
                TrayLogic.Apply(_cfg, selected, _rows);
                _cfg.OutRoot = outRoot;
                _cfg.IndexDepth = (int)_depthBox.Value;
            _cfg.ScanNotify = _notifyBox.Checked;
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
