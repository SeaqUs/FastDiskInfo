# FastDiskInfo

## 本文件夹用途

FastDiskInfo 项目目录。项目目标：存储设备接入自动索引工具，在存储设备接入时自动扫描并生成 Markdown 索引，输出到 `C:\FastDiskInfo\`。

（本文件由项目执行会话于 2026-11-10 更新；上一版本已备份为 `DSH_README.md.bak-20261110-preexec`。）

## 当前状态

第一阶段（环境核实 + 联网调研 + 架构设计）已完成，设计文档待管理员 review；尚未开始实现代码。

## 目录说明

- `.git/` 所在父仓库：`C:\deepseekHarness_projects`（本目录在其内，`git init` 已由父仓库覆盖，`dsh-turn-rewind` 可正常快照）。
- `.gitignore`：忽略 `bin/`、`obj/`、`*.exe`、`*.pdb`、`*.log`、`backup/`。
- `DESIGN.md`：架构与设计文档（第一阶段主产物，含全部实测数据）。
- `DSH_README.md`：本说明文件。
- `probe/`：环境探针程序（`EverythingProbe.cs`、`WmProbe.cs`、`Query2Probe.cs`、`HexProbe.cs` 及编译产物），用于验证 Everything IPC 可达性与回复布局；属一次性取证工具，不作为交付代码。
- `tmp/`：一次性下载物（`Everything-SDK.zip` 及其解压的 `sdk/`，含官方 `Everything.h`、`ipc/everything_ipc.h`、DLL）。仅作协议参考，不参与交付。

## 关键事实提醒

- 本机 Everything 为 1.5.0.1424b x64，安装目录内**没有** DLL；SDK 需另下载。
- 命名管道 IPC 在本机沙箱被禁，窗口消息（WM_COPYDATA QUERY2W=18）通道实测可用。
- 网盘现挂载为 **U:**（CloudFS / 卷标 P123），派发文书里的 `Y:` 已不存在；Everything 对它返回 0 条（未被索引），必须直枚举兜底。

## 最后编辑时间

2026-11-10 09:25（第一阶段收尾时更新）
