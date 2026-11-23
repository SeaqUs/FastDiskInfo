# FastDiskInfo

> 本文件是本项目在作者本机的内部运维说明，开源使用者不需要它。

## 本文件夹用途

FastDiskInfo 项目目录。项目目标：存储设备接入自动索引工具，在存储设备接入时自动扫描并生成 Markdown 索引，输出到 `C:\FastDiskInfo\`。

（本文件由项目执行会话于 2026-11-23 更新；上一版本已备份为 `DSH_README.md.bak-20261110-preexec`。）

## 当前状态

已实现并交付：参数/日志/状态目录、Everything 与直枚举双引擎、守护、渲染（折叠方案 A）、链接校验、常驻盘配置（config.json）、控制台配置向导、托盘 + 设置窗口。2026-11-23 新增：托盘三态图标（未配置/待命/扫描中）、索引输出目录与笔记层数可配置（GUI + CLI）；同日开源化：开机自启三件套（`--install-autostart` / `--uninstall-autostart` / `--autostart-status`，写 HKCU Run 键、零脚本零提权）、设置窗口「开机自启」勾选框、README 重写、MIT LICENSE 与 `docs/DEPLOYMENT.md`。开源化 P2：**无参数启动 = 托盘 + 立即弹设置窗口**（`RunMode.TrayWithSettings`，`--tray` 保持只起托盘，`--help` 保持帮助）、`rules.default.json` 与内置默认规则改用 `%USERPROFILE%` 占位（不再是作者用户名）、自检新增 `[RULES]` 与 `[DEFAULTMODE]` 两组。

## 构建 / Build

```powershell
$src = "<projects-root>\FastDiskInfo\src"
$bin = "<projects-root>\FastDiskInfo\bin"
$files = Get-ChildItem "$src\*.cs" | ForEach-Object { $_.FullName }
& "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe" `
    /nologo /platform:x64 /optimize+ /warn:4 /target:exe /r:System.Management.dll `
    /out:"$bin\FastDiskInfo.exe" $files
```

当前源文件数 **25** 个（`src\*.cs`，含 2026-11-23 新增的 `AutoStart.cs`），预期 `0 警告 0 错误`。
编译口径补充：**必须 `/target:exe`，不能 `/target:winexe`**，否则 `--selftest` 没有控制台输出。

## 2026-11-23 新增能力速查

| 能力 | 用法 | 说明 |
| --- | --- | --- |
| 托盘三态图标 | `--tray` | 灰盘片+黄警告三角（未配置）/ 青盘片（待命）/ 琥珀盘片（扫描中）；每 2 秒复检，变化才换图标；图形全部 GDI+ 代码绘制，无外部图片文件 |
| 图标预览导出 | `--export-tray-icons <目录>` | 导出三态 × 16/32/48 = 9 张 PNG，供人工目视检查清晰度（内部诊断用） |
| 索引输出目录 | `--out <目录>`，或 config.json 的 `outRoot`，或在设置窗口里选 | 优先级：命令行显式 > config.json > 默认 `C:\FastDiskInfo`；配置文件的**位置**不受 `outRoot` 影响 |
| 笔记层数 | `--depth <1..5>`，或 config.json 的 `indexDepth`，或设置窗口的数字框 | 默认 5；深度大于 N 的目录不再单独成篇，其文件并入上层笔记；守护会把该值透传给子进程 |
| 设置窗口 | 托盘右键「设置常驻盘…」 | 现在同时提供「索引输出目录」（文本框 + 浏览）与「索引层数」（数字框 1..5） |

## 目录说明

- `.git/` 所在父仓库：`<projects-root>`（本目录在其内，`git init` 已由父仓库覆盖，`dsh-turn-rewind` 可正常快照）。
- `.gitignore`：忽略 `bin/`、`obj/`、`*.exe`、`*.pdb`、`*.log`、`backup/`。
- `src/`：全部交付源码（25 个 .cs）。其中 `TrayIconLogic.cs` 是托盘图标的状态判定与绘制层（纯代码绘图，含 4 倍超采样）；`AutoStart.cs` 是开机自启的纯函数层（`AutoStartLogic`）+ 注册表层（`AutoStartManager`）。
- `docs/`：审计报告、缺陷清单等过程文档。
- `DESIGN.md`：架构与设计文档（含实测数据）。
- `README.md`：构建命令、参数表、输出结构。
- `probe/`：环境探针程序（`EverythingProbe.cs`、`WmProbe.cs`、`Query2Probe.cs`、`HexProbe.cs`），一次性取证工具，不作为交付代码。
- `tmp/`：一次性产物（SDK 参考、各阶段编译产物、`tray-icon-preview/` 图标预览等），不参与交付。

## 关键事实提醒

- 本机 Everything 为 1.5.0.1424b x64，安装目录内**没有** DLL；SDK 需另下载。
- 命名管道 IPC 在本机沙箱被禁，窗口消息（WM_COPYDATA QUERY2W=18）通道实测可用。
- 网盘现挂载为 **U:**（CloudFS / 卷标 P123），派发文书里的 `Y:` 已不存在；Everything 对它返回 0 条（未被索引），必须直枚举兜底。
- 生产守护由 `<local-root>\<guardian-script>` 的 `Start-FastDiskInfo` 托管（掉线约 1 分钟内自动拉回）；**不要用 `Get-Process FastDiskInfo | Stop-Process` 做清理**，那会连生产守护一起杀掉。

## 最后编辑时间

2026-11-23 21:50
