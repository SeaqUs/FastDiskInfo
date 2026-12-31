# CHANGELOG

项目 FastDiskInfo 变更记录。格式：时间 / 做了什么 / 涉及文件 / 大小变化。
（本文件代替 `<machine-root>\WorkLog`：本会话沙箱无法写该目录，改由项目内留痕，之后由有权限的会话转录。）
（注：文中提到的 `probe/*.cs` 探针源码与 `DSH_README.md` 已于 2026-11-26 移入 `_internal/` 并从版本控制移除；历史条目保留原样以便追溯。）
（发版策略 / release policy（2026-12-10 起 / effective 2026-12-10）：只有 minor 级功能更新（`vX.Y.Z` 里的 Y）才在 GitHub 发 Release 包（带可直接运行的单文件 exe + `SHA256SUMS.txt`）；补丁级（Z）只打 annotated tag，不发 Release、不上传任何资产、不改 Latest。首例是 `v1.0.1` 托盘图标自愈补丁：2026-12-10 只打 tag 指向提交 `64a0bb7`，releases 列表仍只有 v1.0.0。/ Only a minor feature release (the Y of `vX.Y.Z`) publishes a GitHub Release carrying a runnable single-file exe plus `SHA256SUMS.txt`; a patch release (Z) gets an annotated tag only, with no Release, no uploaded asset and no Latest change. The first case is `v1.0.1`, the tray icon healing patch: on 2026-12-10 it was only tagged at commit `64a0bb7`, and the releases list still holds v1.0.0 alone.）

---

## 2026-12-31（v1.0.2 补丁版）

| 时间 | 动作 | 文件 | 大小 |
| --- | --- | --- | --- |
| 22:55 | **托盘长期停在「正在扫描」的根因补丁：陈旧 running 状态判定 + 启动收敛**（版本号 `1.0.1` -> `1.0.2`，patch 级缺陷修复；按 2026-12-10 发版策略**只打 annotated tag `v1.0.2`，不创建 GitHub Release、不上传资产、不改 Latest**）。**现象**：托盘图标长时间停在琥珀色「正在扫描」，而心跳 `pendingScans=0`、实际没有任何扫描在跑（2026-12-30 实测：全天 35 条 `[tray] icon state: Scanning`；当时把 `_state\P123_na_CloudFS.state.json` 改名后 2 秒即转 `icon state: Idle`，证明诊断点就在这份状态文件）。**根因**：`TrayIconLogic.AnyScanRunning(outRoot)`（`src\TrayIconLogic.cs`）只枚举 `<outRoot>\_state\*.state.json`、读到 `scanState == "running"` 就返回 true，**既不看时间、也不看进程**。一次被强杀/重启打断的扫描会留下孤儿 `running` 状态文件（实例 root `U:\`、`startedAt` 2026-12-28T17:59:38Z、无 `finishedAt`、该卷已不在线），于是 `TrayApp.RefreshState` 判定 `Scanning` 且永不自行恢复。**判据**：状态文件里 `updatedAt` 与 `startedAt` 取较新者（`ScanStateHead.NewestStamp()`，复用既有 `ScanStateFile.ParseStamp`，UTC `Z` 后缀与 legacy 本地时间两种格式都认），比当前 UTC 早超过阈值即判陈旧；阈值常量为 `TrayIconLogic.ScanStateStaleAfter = 30 分钟`（理由写进注释：每次状态落盘都会刷新 `updatedAt`，扫描侧 flush 缺省 `FlushSecs=10` / `FlushDirs=500`，真实在跑的扫描最多落后几十秒，30 分钟无任何推进只可能是写盘进程已死；阈值比正常刷新周期大两个数量级，宁可晚半小时自愈也绝不误判活扫描）。**向后兼容**：时间字段缺失或解析不出时仍按 `running` 处理（升级前写的旧状态文件没有这些字段，判陈旧会把正常续跑一并误杀）。**改动**：① 第一层（核心）——`AnyScanRunning` 改为读 8KB 头部一次性取 `scanState` / `updatedAt` / `startedAt`（新增 `ReadStateHead`，`ReadScanState` 改为复用同一实现；新增 `ScanStateHead` 结构含 `NewestStamp()` 与 `IsRunning(nowUtc, staleAfter)`，并新增 `AnyScanRunning(outRoot, nowUtc)` 重载供自检固定时间基准）；陈旧 `running` 不视作在扫，并按路径节流发一条 `Log.Warn`（`StaleWarnThrottle = 10 分钟`，因为托盘每 2 秒复检一次，不节流会重演本项目历史上的日志膨胀事故）。② 第二层（启动收敛，保守双条件）——新增 `ConvergeStaleRunningStates(outRoot[, nowUtc])`，在 `TrayContext` 构造函数里、`RefreshState(true)` 之前调用：只把「`running` 且已陈旧 且 该卷 `ScanLock` 未被任何进程持有」的状态文件改写为 `interrupted`（`finishedAt` 清空、补 `lastError` 说明、`Log.Warn`），新鲜 `running`（可能正是启动瞬间还在跑的恢复扫描）与持锁的 `running`（另一进程正在扫）一律不碰；根字段不是盘符形式（网络路径等）时跳过锁检查，只靠陈旧条件。**为什么不做更激进的收敛**：本机守护是子进程模型，托盘进程没有任何「进程内扫描表」，所以「启动瞬间有没有恢复扫描」只能靠状态新鲜度 + 卷扫描锁两条客观证据判断，拿不准就不收敛；托盘显示的正确性由第一层的陈旧判定保证，第二层只负责把现场清干净。③ 版本与文档——`Program.AppVersion` -> `1.0.2`（`--version` -> `FastDiskInfo 1.0.2`，`--help` 首行自动跟随）、`README.md` 版本行与版本提示块、`DSH_README.md` 产品版本行同步；数据格式版本 `Inventory.FormatVersion`(2) / `Config.Version`(1) 未动。**验证（红绿对照，均为实测原文）**：先只加自检断言、用**未改动的旧实现**构建（459,264 B / sha256 `43D2E10096DB5D0773CF48FFCBBA1D0695EC437BD969FB1B904DA8329CDD9349`）跑 `--selftest --out <临时根>`：`stale-running -> staleIdle=False freshRunning=True completeIdle=False legacyNoStampRunning=True FAIL`、`TRAYICON problems=1`、`[RESULT] FAILED problems=1`、exit=1（红相确认）；落地实现后同一断言组 `stale-running -> staleIdle=True freshRunning=True completeIdle=True legacyNoStampRunning=True OK`，新增 `converge -> converged=1 staleBecame='interrupted' freshKept=True legacyKept=True finishedAtEmpty=True OK`（收敛层单独断言：陈旧 running 被改写为 interrupted、新鲜 running 与无时间字段的旧 running 原样保留、`interrupted` 不带 `finishedAt`），整轮 `[RESULT] OK 自检通过 / self test passed`、problems=0、exit=0；`STALE` / `MIGRATE` / `PKG` 三族各 problems=0。构建：`build.ps1` 确定性构建成功，`bin\FastDiskInfo.exe` 464,384 B、sha256 `35F7B3A73FD0E2D528EBCDE26C7B0C7F7AF7AC955305A6B0C1CF4B8A16E58368`、38 个源文件。**未验证/已知边界**：启动收敛只在托盘构造函数里执行（`--once` / `--daemon` 不调用，它们的正确性不依赖这一层）；托盘「陈旧 running 2 秒内退回 Idle 并在真实产线日志里出现新告警行」这一条需要部署后看日志确认，本机 selftest 只覆盖纯函数与收敛动作本身 | `src\TrayIconLogic.cs`、`src\Program.cs`、`src\TrayApp.cs`、`README.md`、`DSH_README.md` | TrayIconLogic.cs 24,825 -> 38,097（+13,272）；Program.cs 451,317 -> 461,247（+9,930）；TrayApp.cs 54,585 -> 55,824（+1,239）；README.md / DSH_README.md 同长度替换（±0） |

## 2026-12-10（v1.0.1 补丁版）

| 时间 | 动作 | 文件 | 大小 |
| --- | --- | --- | --- |
| 02:50 | **托盘陈旧图标修复：周期强制重绘 + 延迟释放旧 HICON**（版本号 `1.0.0` -> `1.0.1`，补丁修复，未打 tag、未发 Release）。**现象**：产线机器上托盘图标停在琥珀色（`ColorScanning = #F0B43C`，实测主色 `R220 G207 B176` / `R210 G194 B161`，无障碍名读到「FastDiskInfo - 正在扫描 (1 个常驻盘)」）而实际没有任何扫描在跑；同时刻只有一个 FastDiskInfo 进程、`C:\FastDiskInfo\_state` 为空、`C:\FastDiskInfo\index\_state` 下 21 个 `*.state.json` 全部 `scanState=complete`、心跳 `pendingScans=0`、全目录大小写不敏感搜 `"scanState"\s*:\s*"running"` 零命中。**关键证据**（`C:\FastDiskInfo\index\_logs\fastdiskinfo-20261209.log`）：`18:44:54 [tray] 图标状态: Idle` 之后 3 小时无任何状态变化记录，即程序内部已经是 Idle、显示停在扫描态，属「陈旧图标未被纠正」。**根因两条**：① `TrayApp.RefreshState(bool force)` 里 `if (!force && !sizeChanged && state == _state && persistentCount == _persistentCount) return;`——状态不变就永不重绘，一旦外壳掉队便无法自愈；② `TrayApp.SwapIcon` 里 `previous = _icon.Icon; _icon.Icon = next; ... previous.Dispose();`——换图后立刻销毁旧 HICON，而 Win11 通知区域已 XAML 化、外壳可能仍在引用该句柄（实测该按钮同时挂着新旧两个无障碍名，佐证 shell 侧存在旧快照）。**修复**：① 新增常量 `TrayContext.ForcedRedrawIntervalMs = 30 * 60 * 1000` 与纯时间判定对象 `ForcedRedrawClock`（`ShouldForce(nowUtc)` 到点返回 true 并推进计时起点，间隔非正数即关闭），轮询改为 `RefreshState(_forceClock.ShouldForce(DateTime.UtcNow))`——每 30 分钟无条件重画一次同状态图标，用一次多余绘制买回「外壳掉队后最终自愈」；刻意不做每 2 秒强制重绘（GDI 抖动），且 `MinReloadIntervalMs` 的配置读取去抖逻辑原样保留（`force` 只是让那一次 Tick 也重读配置，30 分钟一次，指纹缓存命中时不写日志）。② `SwapIcon` 不再立刻 `Dispose` 旧图标，改由新类 `IconSwapper` 记账：暂存字段只保留最近一代，下一次成功换代时才释放更早那一代（最多延迟一代），退出路径 `DisposeIcon` 调 `ReleaseAll()` 释放最后一代；装新图标失败时新图标由调用方回收、旧图标原封不动留在托盘上。为可测性把 `NotifyIcon` 的最小面抽成 `IIconSurface`（`Current` / `Install`），托盘侧用 `NotifyIconSurface` 包装，自检用假宿主驱动同一份生产代码。**版本一致性**：`Program.AppVersion` -> `1.0.1`；`ArgParser.Usage()` 首行改为直接拼接 `Program.AppVersion`（不再手写版本字面量，避免 `--help` 与 `--version` 漂移）；`--version` -> `FastDiskInfo 1.0.1`、`--help` 首行 -> `FastDiskInfo 1.0.1 - 存储设备快照索引 / storage snapshot indexer`。未动 `main`、未打 tag、未发 Release。**自检（红绿对照，均为实测）**：新增 `[TRAYICON]` 两条用例——`force-redraw`（用生产常量模拟 60 分钟 x 每 2 秒共 1800 次 Tick：`forced=2 gapMin=30.0 off=0`，对照组 `int.MaxValue` 间隔必须 0 次，且强制次数不得等于 Tick 数）与 `retire-icon`（三次换代：`install=True keptNext=True releasedAtNext=True exitRelease=True released=2`，即换下的一代先留着、下一次换代才释放、退出时释放剩余）。**红相**：把 `ForcedRedrawIntervalMs` 改成 `1000 * 60 * 60 * 24` 重建 -> `force-redraw ... forced=0 gapMin=0.0 FAIL`、`TRAYICON problems=1`、`--selftest` 退出码 1；把 `IconSwapper.Swap` 改回「立刻 Dispose」重建 -> `retire-icon ... keptNext=False releasedAtNext=False exitRelease=False FAIL`、`TRAYICON problems=1`、退出码 1；两处回滚后重新变绿（`problems=0`、退出码 0）。**绿相其余证据**：`bin\FastDiskInfo.exe --selftest` `problems=0`；`scripts\ci\selftest.ps1 -StrictWarnings` 退出码 0（warn 账本无 unexpected 项）；两次 clean 重建 SHA-256 一致 `715FCA2F75FA1C0C45E7EA2A3A3F1F22D4D870DA2948E008F6A6A1394BA8C766`（457,728 B，比 1.0.0 的 454,144 B 多 3,584 B）；真实状态切换验证（本机 `bin\` + 临时 outRoot `tmp\run-out`，不碰产线 `C:\FastDiskInfo` 与产线 pid 28468）：写一份 `persistentVolumes` 只含 1 项的 `config.json`，手工把 `_state\C_TEST.state.json` 置为 `running` 后起 `--tray`，日志 `02:45:27.000 [tray] 图标状态 / icon state: Scanning persistent=1 px=16`；随后把同一文件改成 `complete`，1.99 秒后日志变为 `02:45:40.992 [tray] 图标状态 / icon state: Idle persistent=1 px=16`，启动行同步给出 tooltip 由 `FastDiskInfo - 正在扫描 (1 个常驻盘)` 变为 `FastDiskInfo - 1 个常驻盘`；程序起、托盘常驻、退出正常三项另有实测：走与菜单项完全相同的 `ExitTray()`（`--all --tray-exit-ms 6000` 测试钩子）得到 `[tray] 用户选择退出托盘` + `[all] 用户退出托盘，整个进程结束` + 退出码 0，且延迟释放的暂存图标在 `DisposeIcon` 里被 `ReleaseAll()` 放掉、退出无异常。**未验证**：外壳侧「旧 HICON 快照」的真机复现（Win11 Explorer 缓存时序不可控，只能以延迟释放 + 周期重绘两条防线兜住，属静态与单元级证据）；30 分钟周期在真实产线上的长期效果（需部署后观察）；**托盘图标的可见性与右键菜单的鼠标点击未取得画面证据**——本会话沙箱（受限令牌）下 `BitBlt`/`CopyFromScreen` 截屏全黑、UIA 树里枚举不到 Win11 托盘溢出区的按钮，`PrintWindow` 也拿不到 XAML 岛内容，因此只证明了 `NotifyIcon` 注册成功（构造并 `Visible=true` 无异常）、tooltip 文本正确、菜单触发的退出路径可用，图标像素与菜单弹层需人工目视确认；Windows 10 之外的系统未验证 | `src\TrayApp.cs`、`src\Program.cs`、`src\Args.cs`、`CHANGELOG.md` | exe 454,144 -> 457,728 B |

## 2026-12-07（v1.0.0 正式版）

| 时间 | 动作 | 文件 | 大小 |
| --- | --- | --- | --- |
| 01:50 | **版本转正：`26.1130-beta (batch1)` -> `1.0.0`（v1.0.0 正式版）**（管理员拍板：原计划的 `beta-26.1203` 取消，直接发正式版）。改动点逐个如下：① `Program.AppVersion` 由 `26.1130-beta` 改为 `1.0.0`；② `Program.BatchMarker` 由 `batch1` 改为空串（批次标记只用于预发布期），并新增 `Program.VersionText()` 统一拼横幅文本——标记为空时不输出括号后缀，因此 `--version` 由 `FastDiskInfo 26.1130-beta (batch1)` 变为 `FastDiskInfo 1.0.0`，启动横幅日志同步；③ `ArgParser.Usage()` 首行由 `FastDiskInfo beta 26.1130 - ...` 改为 `FastDiskInfo 1.0.0 - ...`；④ `README.md` 版本行、下载使用一节的校验文件说明（`.sha256` -> `SHA256SUMS.txt`，与本次 Release 实际上传的资产对齐）与版本提示块（beta 内部测试版 -> v1.0.0 正式版）一并更新；⑤ `DSH_README.md` 版本行更新。**未动**：`Inventory.FormatVersion = 2`、`Config.Version = 1`（数据格式版本不是产品版本）；`CHANGELOG.md` 历史条目里的 `beta 26.1130` 保留原样（历史事实不改写，本条即为转正起点）；`rules.default.json` 与全部测试夹具里的旧版本号不动。**版本变更安全性前置核对**：盘内索引的信任闸只比对 `formatVersion` / 指纹 / SHA-256 / 条目数（`PortableIndex.cs:370`），**不比对 `toolVersion`**，因此升级到 1.0.0 不会让既有盘内索引失效（既有索引里的 `"toolVersion": "26.1130-beta"` 被原样读取、不被判不信任）。**验证**：两次 clean 重建 SHA-256 一致 `A68716D6E6D5E25F4FF0587E4841023960A2CF284426C0C50B7BD3094EBD8EEF`（454,144 B，比转正前 454,656 B 少 512 B，差额来自被删掉的两处固定字符串拼接）；`--version` -> `FastDiskInfo 1.0.0`；`--help` 首行 -> `FastDiskInfo 1.0.0 - 存储设备快照索引 / storage snapshot indexer`；`--selftest` problems=0（STALE / MIGRATE / PKG 三族各 0，216 条 OK 判定行，0 条 FAIL），`port-trusted` 用例回读 `tool='1.0.0'`；`scripts\ci\selftest.ps1 -StrictWarnings` 退出码 0（warn 账本 total=14 expected=14 unexpected=0）。**未验证**：真实卷上的全量扫描 + 渲染未重跑（版本号不参与扫描/渲染逻辑，且 `--selftest` 已覆盖渲染与盘内索引读写两族）；Windows 10/11 之外的系统未验证 | `src\Program.cs`、`src\Args.cs`、`README.md`、`DSH_README.md` | exe 454,656 -> 454,144 B |

## 2026-12-06（beta 26.1130）

| 时间 | 动作 | 文件 | 大小 |
| --- | --- | --- | --- |
| 15:50 | **索引命名迁移两项增强：覆盖离线卷 + 正文整篇改写**（`--migrate-index-names`）。**为什么改**：① 旧实现只从「目录名里的 8 位十六进制序列号」推新 tag，序列号不可用（全 0 或非十六进制，网盘 / 虚拟盘 / 部分 USB 桥接盘常见）的卷一律 `skipped`，这类卷**永远迁不了**，只能让旧命名长期留在输出根里；② 旧实现正文只改 `[[wikilink]]`，标题行、裸文本提及、markdown 链接，以及根层 `_全部存储设备.md` 与 `_state\volumes\*.frag` 都不动，迁移后文件名与正文标题对不上、跨卷双链仍指向旧名。**怎么改**：① **状态指纹兜底**——名字算不出新 tag 时，读 `_state\<旧键>.state.json` 的 `fingerprint`（`v2|类型|卷标|文件系统|总容量|序列号` 与 `v3|…|可用空间` 两种形态都认），取回卷标 / 文件系统 / 总容量 / 序列号交给与运行时**完全相同**的 `VolumeIdentity.DeriveTag` 复算，因此**盘不在本机也能迁**（离线盘、拔掉的移动盘、当轮未挂载的网盘）；`_state` 下四类键（state / inventory / notes / queue）在序列号不可用时走同一兜底；名字与指纹都算不出才 `skipped` 并留 WARN 交人工。② **两遍式 + 整篇改写**——先扫一遍算完整张 `old -> new` 映射表（另建「新 tag 序列号 -> 新 tag」反查表），再动文件；正文改写由「匹配 `[[…]]`」换成 `RewriteByMap`（整篇按映射表替换、**长旧名优先**，避免短名吃掉长名的一部分），标题行 / 裸文本 / markdown 链接 / 双链一视同仁，卷内笔记、根层笔记、全局片段全部覆盖。其余语义不变：目标已存在时先备份成 `.premigrate-<时间戳>` 再就位（绝不覆盖）、孤儿状态文件只 WARN 不删、失败只 WARN 不中断、幂等可重跑。**验证**：构建 `454,656 B`、SHA-256 `B40D12EFC0F0BE72B4E97FE3E4E49C65626E1F90CF1B3ABFB68105080AD05A03`（同一套 `build.ps1` + Roslyn deterministic，源码只有这一个文件不同，与另一台机器逐字节一致；基线 b4a9e12 为 `452,096 B`）；`--selftest` problems=0，`MIGRATE` 与 `PKG` 两族全 OK，负对照 `mig-red` 仍然变红（`linksResolve=False`、`links=12 bad=12`、firstBad 指向旧 tag）；`scripts\ci\selftest.ps1 -StrictWarnings` 退出码 0（warn 账本 total=14 expected=14 unexpected=0）。**离线卷端到端（本机 CLI 夹具，25 项断言）**：造 `U_P123_00000000`（`_index.md` 含标题行、跨卷双链、markdown 链接）+ 离线卷状态文件 `fingerprint=v2|Network|P123|CloudFS|27178416099328|00000000`，另有正常卷 `C_OS_1A2B3C4D`、根层 `_全部存储设备.md`、`_state\volumes\U_P123_00000000.frag`；跑 `--migrate-index-names --out <夹具>` 得 `dirs=2 notes=3 links=13 state=2 frags=1 skipped=0 failed=0`，新 tag 精确等于 `P123_25312G_CloudFS`（25312 = 27178416099328 向上取整的 GiB 数），标题、跨卷双链（由另一卷指向它）、根层笔记、片段、状态文件名全部跟着改；第二遍 `dirs=0 notes=0 links=0 state=0 frags=0`。**未验证**：本机没有「真实离线物理盘」可拔插演练，离线卷路径以 CLI 夹具（指纹 + 目录 + 笔记）等价覆盖；生产 `C:\FastDiskInfo` 索引未执行真实迁移（留给部署时由管理员跑），未改守护脚本、未部署。English: two enhancements to `--migrate-index-names`. (1) Volumes whose serial in the name is unusable (all zeros or not hexadecimal — common for network, virtual and some USB bridge disks) used to be skipped outright and could never migrate; the label, filesystem, total size and serial are now read back from the `fingerprint` recorded in `_state\<oldkey>.state.json` (both the six field v2 and the seven field v3 shapes are understood) and fed to the very same `VolumeIdentity.DeriveTag` the runtime uses, so a disk that is not plugged in still migrates. The four `_state` key kinds take the same fallback; only when both the name and the fingerprint fail is the volume skipped, with a warning left for a manual decision. (2) The note bodies are no longer limited to `[[wikilinks]]`: a first pass builds the complete old to new mapping (plus a new tag by serial lookup), a second pass rewrites whole files through it — longest old name first, so a short name cannot eat part of a longer one — covering heading lines, plain mentions, markdown links, the root level `_全部存储设备.md` and every `_state\volumes\*.frag`, so links coming from other volumes are corrected as well. Unchanged: an existing target is backed up to `.premigrate-<timestamp>` instead of being overwritten, orphan state files are only warned about, failures warn without aborting, and a second run changes nothing. Verified: `454,656 B`, SHA-256 `B40D12EFC0F0BE72B4E97FE3E4E49C65626E1F90CF1B3ABFB68105080AD05A03`, byte identical to the other machine's deterministic build; `--selftest` problems=0 with `MIGRATE` and `PKG` all OK and the `mig-red` negative control still red (`links=12 bad=12`); the CI strict warnings script exits 0 (warn ledger 14/14/0); the offline volume end to end produced exactly `P123_25312G_CloudFS` with headings, cross volume links, root notes, fragments and state files all following, and a second run reported zeros. Not verified: no real unplugged physical disk was exercised (an equivalent CLI fixture covers the path), the production index was not migrated (left to deployment), no service scripts were touched and nothing was deployed | `src\IndexNameMigration.cs` | exe 452,096 -> 454,656 B |

## 2026-12-03（beta 26.1130）

| 时间 | 动作 | 文件 | 大小 |
| --- | --- | --- | --- |
| 12:55 | **索引迁移包（导出 / 导入）**（管理员需求：一台机器有 fdi 且已有索引、另一台空白；单盘包与全量包都做）。新增 `--export-index <盘符\|all> <包.fdipkg>` 与 `--import-index <包.fdipkg> [--dry-run] [--on-conflict skip\|replace\|keep-both]`。包 = 自写的最小 ZIP（store 模式，规避 `System.IO.Compression.FileSystem` 依赖，保持「单文件 exe + 系统自带 .NET 4.0」），内含 `manifest.json`（formatVersion/toolVersion/exportedAt/sourceMachine/manifestDigest + 每卷 fingerprint{serial,fs,totalBytes,label}/tag/builtAt/entries/notes/files{name,bytes,sha256}）与 `volumes\<tag>\{inventory.jsonl,state.json,notes\*.md}`、`<tag>.frag`；不打包 `_logs`、`_state\trash`、`.stale-*`/`.preimport-*`/`.premigrate-*` 与其它卷。导出**只读**源索引、写完立刻回读每文件 SHA-256 与 manifest 比对。导入校验：格式版本、`manifestDigest`（manifest 被改即拒）、**tag 必须与指纹推导一致**（篡改 serial 会让两者对不上而被拒）、逐文件长度与 SHA-256。**匹配只认指纹四要素，不认盘符/目录名**：命中用本机引擎算出的 tag 落地，盘不在场也能落地并标注「该卷当前未插入」。冲突三模式：skip（缺省）/replace（先备份成 `<tag>.preimport-<ts>`）/keep-both（`<tag>.imported-<ts>`），**任何模式都不静默覆盖**。导入即基线：写 `<tag>.import.json`（指纹 + 时间 + 来源包 + trusted:true），状态完整 + 指纹齐，下次扫描按指纹命中走增量。`--dry-run` 零落盘。自检新增 8 条断言全绿：`pkg-export`（failed=0 ok=1 bytes=680）、`pkg-loop`（目录名一致、4/4 文件 SHA 相同、**12 条 wikilink 全部可解析**、state+frag+import 就位）、`pkg-fingerprint`（落地 tag 与源一致且不含盘符前缀）、`pkg-tamper-serial`（拒绝且原因含 manifest）、`pkg-tamper-data`（重算 CRC 后仍被 SHA-256 拦下）、`pkg-red`（短路 SHA 后同包放行，红相确认）、`pkg-dryrun`（整树指纹零改动）、`pkg-conflict`（skip 不动 / replace 备份 1 份且内容完整 / keep-both 另存 1 份 4 篇笔记）。两次 clean 重建 SHA-256 一致 `5D30680881F66AEBA6675BF5FA854B1105899150A3A2ED17FD87C3802783E92F`（451,584 B）；`--selftest` problems=0；`scripts\ci\selftest.ps1 -StrictWarnings` 退出码 0（账本 13/13/0）。**未验证**：单盘导出用真实盘符（`--export-index F:`）的成功路径无法离线复现，改由等价的「卷 tag」形态覆盖；生产 `C:\FastDiskInfo` 未导出未导入 | `src\IndexPackage.cs`（新）、`src\IndexPackageImport.cs`（新）、`src\VolumeIdentity.cs`、`src\Args.cs`、`src\Program.cs`、`README.md` | exe 422,400 → 451,584 B |

| 04:30 | **索引命名去盘符 + 一次性迁移**（管理员拍板：盘符会变，今天 E 明天被占用变 F 就留一个 `.stale`，一块盘用遍 21 个盘符会留 21 个）。新命名：`<清洗后卷标或文件系统>_<serial8>`（如 `exFAT_6E8BB28F`）；serial 为 `na`/全 0 时 `<卷标>_<总容量GB>G_<文件系统>`（如 `P123_31G_exFAT`，容量向上取整）；撞名追加 `_2/_3`（同一输出根内确定性选槽，判「槽位是否我的」靠该槽位状态文件记录的 root 序列号，读不到即视为占用）。状态/队列/清单/笔记清单的键一并改为该 tag（`Key(drive)` 直接返回 tag）。新增 `--migrate-index-names [--dry-run]`：成套搬目录名 + 目录内 `.md` 文件名前缀 + `.md` 内 `[[wikilink]]` 目标 + `_state` 四类文件键 + `<tag>.frag` 及其内容；目标已存在时先把目标备份成 `<目标>.premigrate-<时间戳>` 再就位（绝不覆盖）；孤儿状态文件（`E.state.json`）只 WARN 不删；失败只 WARN 不中断；幂等可重跑。**修掉一处会致命的旧写法**：`Render.cs` 原用 `volumeTag.Substring(0,1)` 反推盘符取序列号，新 tag 首字符已非盘符（构建能过但运行会算错 frag 的 serial，进而错判换卷标归档），改为直接用 drive；`WriteGlobalIndex` 增参传 drive。自检新增 4 条断言全绿：`mig-core`（目录 / 4 个笔记前缀 / 12 条链接全部解析到真实文件 / 状态键 / frag / 孤儿保留，counters dir=1 notes=4 links=12 state=2 frag=1 failed=0）、`mig-idempotent`（第二遍 changed=0 links=0 且整树指纹相同）、`mig-dryrun`（计划 8 项 + 12 处链接，磁盘整树 SHA-256 指纹零改动）、`mig-red`（短路 wikilink 改写 → 12 条链接全部对不上、`linksResolve=False`，红相确认）。CLI 端到端另跑：`--dry-run` 退出码 0 且（排除 `_logs` 命令日志）整树零改动；真实迁移后目录/笔记/链接/状态/frag 全部就位。两次 clean 重建 SHA-256 一致 `33E23A818BC57392799C727FBD33180EF641265407D7F85089595A2B492B5A51`（422,400 B）；`--selftest` problems=0；`scripts\ci\selftest.ps1 -StrictWarnings` 退出码 0（账本 13/13/0，新增「旧命名时代的孤儿状态文件」一条入账）。**未动** `C:\FastDiskInfo` 生产索引（真实迁移由管理员部署时执行），未改守护脚本，未部署，未提权 | `src\VolumeIdentity.cs`、`src\IndexNameMigration.cs`（新）、`src\Render.cs`、`src\ScanTask.cs`、`src\Args.cs`、`src\Program.cs`、`scripts\ci\selftest.ps1`、`README.md` | exe 408,064 → 422,400 B |

## 2026-12-02（beta 26.1130）

| 时间 | 动作 | 文件 | 大小 |
| --- | --- | --- | --- |
| 20:30 | **`.stale-*` 归档目录自动回收**（不改命名规则，命名改动等管理员拍板）：卷身份用序列号，盘符变了不会产生垃圾目录；只有同一块盘换卷标时渲染才把旧卷目录改名归档成 `<旧卷目录名>.stale-yyyyMMdd-HHmmss`，而这类目录全仓没有读取方（笔记巡检显式跳过 `.stale-`），留着只白占空间（本机实测 5 个历史归档共 173.07 MB，其中一份 C: 归档 141.51 MB）。新行为：① **本轮刚归档的那一个**在新卷目录完整写完（渲染成功）后**立即删除**，渲染失败则保留旧一代并留 WARN；② 每轮渲染收尾扫 `<out>` 顶层的 `*.stale-*`，同一旧卷名按最后写入时间保留最新 `index.staleKeep`（缺省 1）个，并删除超过 `index.staleMaxAgeDays`（缺省 7，`0` = 不按年龄删）天的；③ 统计 `staleDeleted` / `staleKept` / `staleBytesFreed` / `staleDeleteFailed` 进渲染统计与日志；④ **绝不触碰**非 `.stale-` 目录、真实卷目录、`_state`、`_logs`、`config.json` 与下划线开头的保留名（即使名字含 `.stale-`），且只扫顶层不递归。`--help` 未新增开关（仅配置项）。自检新增六条断言并实测全绿：`stale-keep1`（3 个同基名 + 无关目录 + 真实卷目录 → deleted=2 kept=1 freed=6144 onlyNewest=True untouched=True）、`stale-keep0`（全删 deleted=4 freed=1624）、`stale-age`（3 天前 + 限 1 天 → deleted=1）、`stale-thisrun`（策略本可留 5 个也即刻回收）、`stale-renderfail`（渲染失败保留旧一代）、`stale-red`（把保留规则短路成「全不删」→ 第一条断言必须变红）。**红相实测**：把 `effectiveKeep` 强制成 `int.MaxValue` 后 `stale-keep1` FAIL（onlyNewest=False）、`STALE problems=6`、`--selftest` 退出码 1；回滚后 `STALE problems=0`、退出码 0。另：`scripts\ci\selftest.ps1 -StrictWarnings` 退出码 0（账本 9/9/0，新增「渲染未成功，保留本轮归档目录」一条入账）。两次 clean 重建 SHA-256 一致 `B43A64E1…32F95`（408,064 B） | `src\StaleArchive.cs`（新）、`src\Render.cs`、`src\Config.cs`、`src\Program.cs`、`scripts\ci\selftest.ps1`、`README.md` | exe 382,976 → 408,064 B |

## 2026-11-30（beta 26.1130）

| 时间 | 动作 | 文件 | 大小 |
| --- | --- | --- | --- |
| 20:30 | **全仓体检 + 修复 Everything 分支的渲染失败处理**：体检逐项结论见本轮报告（扫描/清单/渲染/守护通知/托盘配置六个面向；两条上轮遗留局限的判读：托盘不显示 `indexError` 判为「功能增强、非 bug」故未改；Everything 分支计时口径判为「真缺陷」故修）。真缺陷：`--once` 走 Everything 分页时，渲染段**没有 try/catch**（异常→进程 FATAL 2）、**忽略渲染裁决**（拒绝 17 / 清单缺失 9 / 唯一性自检失败 10 仍照常 `StampRenderedAt` 并报 complete），与上一轮修好的直枚举分支不等价。修法：① 分页耗时在渲染前取值（`pagedScanMs`），气泡只说「扫描用时」，与直枚举口径统一（置 `DirectOnce`）；② 渲染段加 try/catch，异常收敛为退出码 8 并 `RecordIndexFailure`；③ 裁决非 0 一律记录 `indexError` 且不再盖「渲染完成」时刻；④ 气泡带 `IndexFailed`，正文写「索引未生成」、标题升级为警告。红绿：直枚举分支的同类修法已在 11-30 当天用「同名文件占住卷目录」实测证明（`state=complete` + `renderedAt=""` → 修复后 `EXIT=8` + `indexError` 写入）；Everything 分支无法在不整盘分页的前提下构造红相，**如实标注未验证**，其复用同一 `RecordIndexFailure`/`StampRenderedAt`/`ScanOutcome` 路径，文案侧由自检 `index-failed` 断言覆盖 | `src\Program.cs` | — |
| 20:20 | 版本号改为 **beta 26.1130**（内部测试版）：机读 `26.1130-beta`（`Program.AppVersion`，供 `--version`、启动横幅、守护心跳 `version` 字段使用），人读 `beta 26.1130`（`--help` 首行与 README 版本行）。数据格式版本 `Inventory.FormatVersion = 2` 与 `Config.Version = 1` **未动**（它们不是产品版本）。实测：`--version` → `FastDiskInfo 26.1130-beta (batch1)`；`--help` 首行 → `FastDiskInfo beta 26.1130 - 存储设备快照索引 / storage snapshot indexer`；临时 `--out` 起的 daemon 横幅与 `_state\fastdiskinfo-heartbeat.json` 的 `"version": "26.1130-beta"` 与之一致 | `src\Program.cs`、`src\Args.cs` | — |
| 20:15 | README 现代化：① 新增「下载使用」一节（Releases 下载单文件 exe + `SHA256SUMS.txt`/`.sha256` 校验、免安装免管理员、仅需系统自带 .NET Framework 4.0+、标明 beta 26.1130 内部测试版）；② 特性表补 4 条（分段耗时气泡、索引未生成显式上报、清单损坏保护、续跑两道一致性闸门）；③ 参数表与 `--help` 机械核对（`--help` 里的 24 个开关全部在 README 中有对应行；README 额外记录的开发/模拟开关逐个回查 `Args.cs` 确认存在）；④ 修掉一处**文档虚指**：4.3 节原写「`--child`（守护拉起的子进程）」，代码里从未实现该开关（守护实际传 `--once … --no-notify`），已删除并加注说明；⑤ 术语与当前行为对齐（「扫描用时」「索引未生成」） | `README.md` | 34,565 → 36,902 B |
| 20:10 | 仓库根清理：把 9 个本机历史备份（`CHANGELOG.md.bak-*`×2、`DESIGN.md.bak-*`×2、`DSH_README.md.bak-*`×2、`README.md.bak-20261123-pre-opensource`、`.gitignore.bak-20261110-pre-out-test`、运行产物 `selftest.log`）先复制到 `_internal\local-backups\` 并逐个核对字节数一致，再从仓库根移除。**实测澄清**：这 9 个文件**从未被 git 跟踪**（`.gitignore` 的 `*.bak-*` 与 `*.log` 早已覆盖），因此从未进入公开仓库，本次只是本机工作树整理；`.gitignore` 无需改动 | `.gitignore`、`_internal\local-backups\`（均在忽略范围内） | 9 文件 322,237 B 迁出根目录 |

## Unreleased（2026-11-26）

| 时间 | 动作 | 文件 | 大小 |
| --- | --- | --- | --- |
| — | **气泡口径修复（`--once` 把「扫描用时」说成「用时」）**：单次扫描的气泡在扫描结束时就弹出，此时索引渲染还没开始，但文案写的是「用时 / in N 秒」，用户会以为这些秒数含渲染（实测 `--subtree DeepSeekHarness`：气泡写「用时 7 秒」，渲染之后又跑了约 10 秒，墙钟共 20 秒）。修法是最小改动、不改弹气泡时机：`ScanOutcome` 增加 `DirectOnce` 标记，由 `--once` 路径显式置位，`BodyFor` 据此改写成「扫描用时 / scan time N」；守护路径「历史状态缺分段字段」的兜底文案保持「用时 / in N」不变（两条路径用显式标记区分，不靠时间戳猜）。自检新增 `once-scan-only` 断言；红相已验证：把该分支打桩成 `false &&` 后该断言 FAIL 且文案回到旧的「用时 / in 7 秒」，同时 `staged-single` / `staged-resume` / `staged-legacy` 三条逐字不变仍 OK（证明守护侧文案未被波及） | `src\ScanNotify.cs`、`src\Program.cs` | — |
| — | **索引未生成不再谎报完成**：扫描完成时就会把 `scanState=complete` 写进状态文件，而渲染在扫描之后才跑；渲染失败（被拒绝 17 / 清单缺失 9 / 抛异常 / 唯一性自检失败 10）时状态仍是 complete，守护读状态弹气泡就会说「已扫完」，而索引其实没生成或没更新。实测确证：把卷目录名占成同名文件后跑 `--once C: --subtree DeepSeekHarness`，扫描 `state=complete` → 渲染抛 `IOException: 无法创建…C_OS_30F52398` → 进程 FATAL 退出码 2，状态文件里 `scanState=complete` 且 `renderedAt=""`（疑点成立，不是误报）。修复：① 状态文件新增 `indexError` 字段（渲染成功时清空、失败时写原因）；② `--once` 渲染段加 try/catch，异常收敛为退出码 8 并记录 `indexError`（原来会 FATAL 退出码 2）；③ 渲染裁决非 0（17/9/10）同样记录 `indexError`；④ 守护 `QueueScanNotify` 读该字段置 `ScanOutcome.IndexFailed`，气泡正文追加「索引未生成 / index not generated」、标题改为「扫描完成，索引未生成 / Scan complete, index not generated」并按警告图标呈现。自检新增 `index-failed` 断言；红相已验证：把该分支打桩成 `false &&` 后断言 FAIL。端到端复测：失败场景退出码 8 + `indexError` 写入 + `renderedAt` 为空；成功场景退出码 0 + `renderedAt` 写入 + `indexError` 清空 + 笔记 1174 篇 | `src\ScanState.cs`、`src\ScanNotify.cs`、`src\Daemon.cs`、`src\Program.cs` | — |
| — | **数据损坏修复（清单丢失）**：`InventoryWriter` 续写时底层 `FileStream` 从未关闭（`GZipStream` 用 `leaveOpen=true`，只关到它），`.new` 停在 0 字节且句柄被占；`Dispose()` 又「先 `File.Delete` 正式清单、再 `File.Move` 换名」，换名因句柄占用失败被 `catch` 吞掉 → **正式清单被删、只剩 0 字节 `.new`，而 state 标 complete**（2026-11-27 线上 C: 事故）。修复：① 显式持有并关闭 `FileStream`/`GZipStream`；② 重写改为**在同一条 gzip 流上继续写**（原来重写完用 `FileMode.Create` 重开会截断重写结果，实测续跑后清单只剩新条目）；③ 替换前校验：`.new` 为 0 字节或条目数少于旧清单 → 拒绝替换、保留旧清单、`[inventory]` ERROR、当轮不标 complete；④ 替换改成「旧文件改名让位 + 新文件就位 + 失败回滚」（`File.Replace` 在受限令牌沙箱下被拒）；⑤ 新增清单闸门：清单读不出或 0 条而队列已有 done（强杀会让清单没落盘）时拒绝续跑、改全新直枚举；⑥ 本轮无实际工作（全部成功且耗时 < 1 秒）不弹气泡；⑦ 日志按 16 MB 滚动（守护脚本用 `-RedirectStandardOutput` 覆盖，程序日志不能依赖它）。验证：全新扫描与 kill+resume 的清单**行数与字节数完全一致**（7320 行 / 21233 B）；人为构造 0 字节重写被拒绝且旧清单 2 行原样保留；清单完整时的续跑不误伤 | `src\Inventory.cs`、`src\ScanTask.cs`、`src\ScanNotify.cs`、`src\Log.cs`、`src\Program.cs`、`README.md`、`scripts/ci/selftest.ps1` | — |
| — | **数据正确性修复（续跑混算）**：① `--resume` 不再跨引擎续跑——状态里 `engine` 不是 `direct` 时拒绝续跑、改为全新直枚举（原来会静默把 `state.Engine` 改写成 `direct`，把 Everything 分页口径的 counters 与直枚举的 queue 混在一起）；② 续跑收尾前新增一致性闸门 `ScanPolicy.ResumeCountersProblem`：字节数超过卷容量（+5% 余量）或计数少于已扫目录数时判 `interrupted` 并给出原因，让守护重扫；③ `complete` 时清空 `lastError`（旧文本会被通知层当成未完成原因）。线上事故：C: 的 partial 状态 counters 是分页口径（bytes **1.29 TB** 超过该卷 488 GB、files 少 21%、folders 恰好等于旧值），queue 里 push 全 done，于是 resume 一行没扫（`elapsed=0.0s dirs_done=0`）就把脏值标 complete。复现与验证：注入脏状态 → 修复前原样接受，修复后被两道闸门分别拦下；同一 out 连续 3 轮 kill+resume 仍精确等于全量（14,400 文件 / 240 目录 / 921,600 B）。④ 气泡不再显示上一轮的 `lastError`（`ScanNotify.BodyFor` 成功态忽略 Note + daemon 只在非 complete 时取 `lastError`），自检新增 `[NOTIFY]` 两条断言（成功态不含 lastError、部分完成仍带原因）与 `[RESUME]` 五项断言 | `src\ScanTask.cs`、`src\ScanPolicy.cs`、`src\Daemon.cs`、`src\ScanNotify.cs`、`src\Program.cs`、`README.md`、`scripts/ci/selftest.ps1` | — |
| — | 扫描完成通知：扫描结束时弹一次约 10 秒的托盘气泡（`NotifyIcon.ShowBalloonTip`，**不使用 `Windows.UI.Notifications`**，保持单 exe + .NET Framework 4.0 口径）。三种文案严格区分：`扫描完成` / `扫描未完成（部分）` / `扫描失败`（中断与运行中另有文案）；正文含卷标识（盘符+卷标）+ 用时 + 文件/目录数 + 失败原因摘要。同一轮多个卷完成**合并成一条**（守护给子进程传 `--no-notify`，由守护主进程以 3 秒窗口聚合）。配置项 `scanNotify`（默认 `true`）+ 设置页勾选框「扫描完成时弹提示」+ 命令行 `--no-notify`。自检新增 `[NOTIFY]` 八项断言：三态标题、时长/千分位格式、单卷正文、两卷合并成「2 个卷」、混合状态取最差（`1 完成，1 失败` 且标题为失败）、关闭开关时投递次数为 0、开启时投递 1 次、配置往返 `false` 与旧配置默认开 | `src\ScanNotify.cs`（新建）、`src\Config.cs`、`src\Args.cs`、`src\Config.cs`、`src\SettingsForm.cs`、`src\Daemon.cs`、`src\Program.cs`、`README.md` | 新建 1 文件 |
| — | ⑤ 落盘节奏：`--flush-dirs` / `--flush-secs` **早已可配**（默认 500/10，非硬编码），本次只补文档与实测——60,000 文件/1,800 目录同一子树：默认 9.09 s（3 次落盘）、`2000/30` 7.17 s（0 次）、`1/1` 49.41 s（1,801 次，慢 5.4×）；README/DEPLOYMENT 给出「慢介质用 2000/30、不要用 1/1」的建议，默认值未改 | `README.md`、`docs\DEPLOYMENT.md` | — |
| — | ④ 并行目录枚举：新增 `--scan-threads`（默认 `min(4,CPU)`，`1`=串行）+ `src\ScanPrefetcher.cs`，只把「目录列举」放到后台预取，主循环仍单线程 DFS，journal/清单/计数写入顺序不变。实测（真实 C 盘整盘 2.46M 条目/485.9 GB/`--engine direct`/`--no-render`）：串行 245.5 s → 4 线程 223.6 s（**-9%**），同配置两次相差 10%；合成树 60k 文件 0.8 s → 0.7 s 且计数完全一致。**负面结论**：SSD 上瓶颈在清单 gzip 压缩与 journal 落盘，并行列举收益不稳定（204.4/223.6/225.3 s 三个样本），另发现整盘 `--once C:` 默认走 Everything 分页而非直枚举，对比必须显式 `--engine direct` | `src\ScanPrefetcher.cs`（新建）、`src\ScanTask.cs`、`src\Args.cs`、`src\Program.cs`、`README.md` | 新建 1 文件 |
| — | ③ 渲染规模控制：`--depth` 显式降层数时不再被「笔记数少于上一轮」的保护拒绝（只 WARN）；README 补实测对比（depth 2 → 47 篇/48 md/902 KB；depth 5 → 147 篇/124 md/921 KB，**降层数主要省文件数、几乎不省字节**，因为链接集中在 index） | `src\Render.cs`、`src\Program.cs`、`README.md` | — |
| — | ② 清单改为 gzip（首行 `{"v":2}` 版本头，读端自动识别旧纯文本格式并提示一次）。实测：真实内容子树 8,657 文件 913,019 B → 104,274 B（**8.75×**）；60,000 文件合成树 4,581,908 B → 184,697 B（**24.8×**）；同一卷 gzip 与旧纯文本两种格式渲染结果完全一致（`notes=147 links=8375`）。续写（`--resume`）时先把旧文件流式重写再继续 | `src\Inventory.cs`（新建）、`src\ScanTask.cs`、`src\Program.cs`、`src\Render.cs` | 新建 1 文件 |
| — | ① 扫描完成后回收队列：`state=complete` 且无未决目录时删除 `_state\<vol>.queue.jsonl`（本机实测 67,746 B / 296,780 B 两种规模均回收；`partial`/中断态一律保留，`--resume` 仍可续跑收敛） | `src\ScanTask.cs` | — |
| — | 卷指纹 v2 → v3：末字段加入「可用空间」，**仅非常驻的固定盘/可移动盘**写真实字节数，常驻盘与网盘写 `-` 占位；比对时 `-` 视为未知、不判内容变化。代价：版本号升级会让所有盘一次性重扫 | `src\ScanPolicy.cs`、`src\Daemon.cs`、`src\Program.cs` | — |
| — | 网盘统一按 `--max-age-hours` 复查（本机 360 小时 = 15 天），`--network-rescan-hours` 降级为「仅解析 + 启动 WARN」 | `src\Args.cs`、`src\Daemon.cs`、`src\ScanPolicy.cs` | — |
| — | 网盘禁止设为常驻盘：设置页勾不上并标注、向导列表标注「网盘不常驻」且 Apply 跳过、`config.json` 残留网盘条目加载时忽略并 WARN、保存时清理 | `src\TrayLogic.cs`、`src\SettingsForm.cs`、`src\ConfigWizard.cs`、`src\Config.cs` | — |
| — | 自检新增用例：free-differs（非常驻盘可用空间变动必判不同）、free-same（常驻盘必判相同）、free-unknown（`-` 占位不判变化）、network-place（网盘必为占位）、live-shape（真实卷指纹形状）、live-rows-net（真实网盘行不可勾选）、network-entry（配置忽略 + 保存清理）、net-rescan-depr 与 depr-warn-text（废弃参数只解析 + WARN 文案） | `src\Program.cs` | — |
| — | 许可证更换：`License: MIT -> PolyForm Noncommercial 1.0.0（禁止未经授权的商业使用）`。此前以 MIT 发布的副本仍受当时的 MIT 约束；本仓库自本次提交起适用新许可 | `LICENSE`、`README.md`、`CONTRIBUTING.md` | — |
| — | 新增 `CONTRIBUTING.md`：提交 PR 即视为同意贡献以 PolyForm Noncommercial 1.0.0 发布，并允许版权方另行以其他许可（含商业许可）分发 | `CONTRIBUTING.md` | 新建 |
| — | 引擎可见性：设置窗口新增一行只读引擎状态、守护启动横幅补引擎汇总、README 新增「可选加速器：Everything」一节（不内嵌 DLL、不建管道，仅 WM_COPYDATA）、DEPLOYMENT 补一句可选安装建议 | `src\SettingsForm.cs`、`src\Daemon.cs`、`README.md`、`docs\DEPLOYMENT.md` | — |
| — | README / DEPLOYMENT / DESIGN / `--help` 文本同步 | `README.md`、`docs\DEPLOYMENT.md`、`DESIGN.md`、`src\Args.cs` | — |

## 2026-11-10 09:06-09:26 第一阶段（设计）

| 时间 | 动作 | 文件 | 大小 |
| --- | --- | --- | --- |
| 09:08 | 发现工作目录不存在，用 write 工具创建（连带 `.gitignore`） | `<workspace>\FastDiskInfo\` | 新建目录 |
| 09:10 | 派发的一次性会话完成 git init / `.gitignore` / `DSH_README.md` | `.git/`、`.gitignore`、`DSH_README.md` | `.gitignore` 36 B、`DSH_README.md` 627 B |
| 09:19 | 探针 1：Everything 窗口类/命名管道/DLL 存在性 | `probe/EverythingProbe.cs` / `.exe` | 5314 / 7680 B |
| 09:19 | 探针 2：首版 WM_COPYDATA 查询（布局假设错误，被探针 4 取代） | `probe/WmProbe.cs` / `.exe` | 10406 / 9216 B |
| 09:20 | 探针 3：QUERY2W 可行性 + 各盘索引规模 | `probe/Query2Probe.cs` / `.exe` | 14567 / 10752 B |
| 09:22 | 探针 4：hexdump 精确锁定 LIST2 布局 | `probe/HexProbe.cs` / `.exe` | 7381 / 7168 B |
| 09:15 | 下载官方 Everything-SDK.zip 取权威头文件 | `tmp/Everything-SDK.zip`、`tmp/sdk/` | 238231 B（zip） |
| 09:24 | 写架构与设计文档 | `DESIGN.md` | 新建 21750 B |
| 09:20-09:25 | 更新项目说明（原文件已备份） | `DSH_README.md`、`DSH_README.md.bak-20261110-preexec` | 627 → 1765 B（+1138） |
| 09:25 | U: 网盘直枚举速率实测（后台任务） | 无文件产出 | 31169 条 / 286.8 s = 109 条/秒 |
| 09:26 | 广播 FD-PROGRESS-01、FD-DESIGN-READY | 无文件产出 | — |

## 2026-11-10 11:50-12:xx 批次 1（骨架 + Everything 客户端）

| 时间 | 动作 | 文件 | 大小 |
| --- | --- | --- | --- |
| 11:52 | 日志模块（UTF-8 按天滚动、14 天清理、控制台双写） | `src/Log.cs` | 新建 4097 B |
| 11:53 | 命令行解析（`--help/--version/--selftest/--once/--daemon/--out/--engine/--page/--timeout/--max-pages/--drive/--full-count/--offpeak-only`） | `src/Args.cs` | 新建 8036 B |
| 11:54 | Everything QUERY2W 客户端（窗口消息，无 DLL 无管道；LIST2 解析；分页） | `src/EverythingClient.cs` | 新建 15536 B |
| 11:55 | 入口与三种模式（版本 / 自检 / 单次扫描） | `src/Program.cs` | 新建 19594 B |
| 11:56 | 首次编译 + 自检：暴露解析器字段顺序错误（EXTENSION 在 SIZE 之前） | `bin/FastDiskInfo.exe` | 31744 B |
| 11:57 | 探针 4 扩展为可传请求位，实测 0x09 / 0x3D / 0x1FD 三种组合锁定字段顺序 | `probe/HexProbe.cs`、`probe/HexProbe2.exe` | 7381 → 8357 B（+976）、7168 B |
| 11:57 | 修正解析器顺序后自检通过（真实名称/大小/建立日期/扩展名/全路径全部正确） | `src/EverythingClient.cs` | 15536 → 15644 B（+108） |
| 11:58 | 实测页大小：4000≈2.4 s/页、16000≈9 s/页、32768 起超时；吞吐稳定 ~1700 条/秒 | 无文件产出 | — |
| 11:59 | 默认页大小 65536 → 8000（附实测依据注释）；新增 `--max-pages` 诊断开关与逐页耗时输出 | `src/Args.cs`、`src/Program.cs` | Args +731 B、Program +674 B |
| 12:0x | 建立本 CHANGELOG | `CHANGELOG.md` | 新建 |
| 12:11-12:39 | **C: 全量分页校验**（后台跑满 298 页）：2382859 条、414009 目录、1968850 文件、1461485713971 字节、1720.8 秒、均速 1385 条/秒 | 无文件产出 | — |
| 12:39 | 依据实测给 DESIGN.md 追加第十四节（字段顺序/页大小/吞吐/规则铁律） | `DESIGN.md` | 21750 → 25175 B（+3425） |
| 12:40 | `--once` 增加 `--max-pages` 支持并验证分支：U: 正确判定 direct（退出 10），C: 正确判定 everything 并分页 | `src/Program.cs` | +555 B |

### 批次 1 关键实测数据
- Everything 1.5.0.1424：`db_loaded=True`，`C:` totitems ≈ 2382770（实时微增）。
- QUERY2W 回复真实字段顺序（**与官方头文件注释不一致，以实测为准**）：
  `NAME → PATH → FULL_PATH → EXTENSION → SIZE → DATE_CREATED → DATE_MODIFIED → DATE_ACCESSED → ATTRIBUTES`
  每条字符串为「DWORD 字符数 + UTF-16 文本 + 2 字节 0」；SIZE 为 LARGE_INTEGER；日期为 FILETIME。
- 分页上限：`max_results` ≥ 32768 时回复不可靠（超时），安全区间 4000-16000。
- 吞吐瓶颈是 Everything 每页重做一次检索/排序（约 1700 条/秒），不是数据传输量。

## 2026-11-10 13:00-13:40 批次 2（直枚举 + 队列持久化 + 续跑 + 决策树）

| 时间 | 动作 | 文件 | 大小 |
| --- | --- | --- | --- |
| 13:01 | 直枚举引擎：`FindFirstFileExW` + `FindExInfoBasic` + `FIND_FIRST_EX_LARGE_FETCH`，跳过 `.`/`..`，不进入重解析点，超长路径 `\\?\` 重试 | `src\DirectEnumerator.cs` | 新建 6542 B |
| 13:03 | 状态与断点队列：状态文件原子写（三级降级）+ 追加式 `push/done` 队列日志，以 `journalBytes` 对齐 | `src\ScanState.cs` | 新建 16291 B |
| 13:05 | 扫描任务：DFS 栈、flush 策略（目录数/秒数可调）、进度输出、清单落盘、中断收尾 | `src\ScanTask.cs` | 新建 17070 B |
| 13:06 | 引擎决策树：everything 不可用/DB 未加载/该卷 totitems=0 一律降级 direct 而不是报错退出 | `src\EngineSelector.cs` | 新建 3566 B |
| 13:07 | 新增参数：`--resume` `--subtree` `--flush-dirs` `--flush-secs` `--progress-secs` `--no-inventory` `--max-entries` `--slow-ms` | `src\Args.cs` | 10363 → 14311 B（+3948） |
| 13:08 | `--once` 接入直枚举分支，`--once X:` 现在真的能扫 | `src\Program.cs` | 23504 → 25402 B（+1898） |
| 13:11 | 修复 bug 1：`File.Replace` 在沙箱 ACL 下抛 `UnauthorizedAccessException` → 改为三级降级（Replace → Copy → 直写） | `src\ScanState.cs` | +1266 B |
| 13:11 | 修复 bug 2：扫描异常后 `throw` 导致整轮失败 → 改为标记 interrupted 并返回已落盘结果 | `src\ScanTask.cs` | +215 B |
| 13:20 | 增加 `dirs_done` 进度字段与 `dup_skipped`、终局统计，用于量化续跑重复量 | `src\ScanTask.cs` | +430 B |
| 13:24 | 增加测试钩子 `--slow-ms`（每目录延迟，仅测试用），使杀进程时机可控 | `src\Args.cs`、`src\ScanTask.cs`、`src\Program.cs` | 合计 +402 B |
| 13:29 | 增加防御性去重：已提交完成的目录再次出栈时跳过 | `src\ScanTask.cs` | +222 B |
| 13:41 | `.gitignore` 扩充（排除 `out-test/`、`tmp/`、`*.bak-*` 等），避免 2 万测试文件撑爆回退快照；原文件备份为 `.gitignore.bak-20261110-pre-out-test` | `.gitignore` | 36 → 465 B（+429） |

### 批次 2 关键实测数据（续跑一致性 / 速率）

**续跑一致性（clean 与 kill+resume 对比，共三棵树）**

| 测试树 | 一次跑完（clean） | 强杀后续跑（resume） | 结论 |
| --- | --- | --- | --- |
| 受控静态树（工作区内 240 目录 / 20000 文件） | files=20000 folders=240 dirs=241 | files=20000 folders=240 dirs=161（另 80 已提交跳过） | **完全一致** |
| `C:\Windows\WinSxS`（静态真实树） | files=183439 folders=124303 bytes=26607657102 | files=183439 folders=124303 bytes=26607657102 | **逐字节一致** |
| `C:\Windows`（含系统变动） | files=263622 folders=134467 bytes=53316851210 | files=263622 folders=134467 bytes=53316851434 | 条目数一致，字节 +224 = 期间真实文件变动 |

**重复量（可量化）**：`C:\Windows` 杀进程样本中，已提交完成目录 85800 个，续跑遍历 48668 个，两者之和 134468 恰好等于全树目录数 → **续跑遍历的目录与「未提交」集合完全重合，重复计数为 0**；「重复做工」上界由 flush 窗口决定（默认 200 目录 / 5 秒，实测该样本 ~0-200 个目录）。

**直枚举速率对比**

| 目标 | 条目数 | 耗时 | 速率 | 备注 |
| --- | --- | --- | --- | --- |
| `C:\Windows`（NTFS，含 50 个拒绝访问目录） | 398089 | 93.8 s | **4244 条/秒** | 文件系统已预热 |
| `C:\Windows\WinSxS`（冷启动） | 307742 | 86.5 s | **3558 条/秒** | 124303 目录 |
| 受控树（2 万文件，冷） | 20240 | 8.9 s | **2274 条/秒** | 小样本 |
| `U:\MAA-v5.11.1-win-x64`（CloudFS 网盘） | 11096 | 79.5 s | **140 条/秒** | 见下 |
| U: 基线（批次 1 用 PowerShell 递归，31169 条样本） | 31169 | 286.8 s | **109 条/秒** | 参照值 |

网盘：`FindFirstFileExW` 实测 **140 条/秒** vs 旧法 **109 条/秒**，提升约 **28%**（子树不同、同盘同介质，如实标注）。结论：直枚举在网盘的瓶颈是 CloudDrive 的目录往返延迟，换 API 只有小幅收益，不能指望数量级改善。

## 2026-11-10 14:12-14:30 批次 3（Markdown 渲染 + 三态规则 + 双链）

| 时间 | 动作 | 文件 | 大小 |
| --- | --- | --- | --- |
| 14:14 | 三态规则引擎：`prefix`（路径前缀，边界感知）/`dirname`（目录名精确匹配）+ `except` 例外 + 特异性排序（dirname > 前缀，长前缀优先）；支持 `%USERPROFILE%` 展开 | `src\Rules.cs` | 新建 13424 B |
| 14:18 | Markdown 渲染：五层笔记、第 6 层及更深收进第 5 层、双链（总索引↔层/父↔子/子→父「上级：」/文件条目→归属笔记）、笔记名清洗与哈希去重、映射表、降级清单 | `src\Render.cs` | 新建 31481 B |
| 14:21 | 双链机械校验：抽取全部 `[[目标]]` 检查可解析、并校验每篇笔记的「上级」反链 | `src\LinkCheck.cs` | 新建 6032 B |
| 14:22 | 新增参数 `--render` / `--verify-links` / `--rules` / `--no-render`；`--once` 扫描后自动渲染 | `src\Args.cs`、`src\Program.cs` | Args 15795→17944（+2149）、Program 24172→30177（+6005） |
| 14:15 | 规则文件落盘（prefix + dirname + except 示例） | `rules.default.json` | 新建 2121 B |
| 14:24 | 修复 bug 3：C# 5 下 `sb.Append("...".Append(x))` 写错（漏了 `)` 位置），编译报 CS1026 | `src\Render.cs` | 同文件 |
| 14:25 | 修复 bug 4：双链校验里「上级：[[」长度按 4 算（中文字符在 UTF-16 里也是 1 char，实际为 5）导致反链全误判 | `src\LinkCheck.cs` | +340 B |
| 14:27 | 修复 bug 5：`_全部存储设备.md` 每次只写当前卷、会覆盖其它卷 → 改为按卷合并更新 | `src\Render.cs` | +1010 B |
| 14:27 | 去掉两个未使用字段（`FilesListed`/`DirsListed`）消除 CS0649 警告，最终 **0 警告** | `src\Render.cs` | −110 B |

### 批次 3 关键验收数据

**验收 1：文件名不被黑名单误伤（正反两例）**
测试树：`out-test\_rt\Desktop\` 下放 `tmp.txt` `cache.log` `logs.docx` `node_modules.txt` 四个文件 + 一个 `tmp\` 目录（内含 `inside_tmp_dir.txt`）。
渲染结果（`L1_Desktop.md` 实际内容）：
```
# Desktop
上级：[[C_OS_index]]

原始路径：`...\out-test\_rt\Desktop`
模式：FULL（规则：prefix ...\out-test\_rt\Desktop）
本目录：文件 4 个 / 子目录 1 个 / 合计文件 5 个，5 B（5 B）

## 子目录

- [[L2_tmp]]  （文件 1 个，1 B（1 B）） · SUMMARY

## 文件

| 名称 | 大小 | 建立日期 | 格式 | 归属 |
| cache.log | 1 B（1 B） | ... | log | [[L1_Desktop]] |
| logs.docx | 1 B（1 B） | ... | docx | [[L1_Desktop]] |
| node_modules.txt | 1 B（1 B） | ... | txt | [[L1_Desktop]] |
| tmp.txt | 1 B（1 B） | ... | txt | [[L1_Desktop]] |
```
反例（`L2_tmp.md`，目录名命中 `tmp`）：
```
# tmp
上级：[[L1_Desktop]]
模式：SUMMARY（规则：dirname tmp）
汇总：文件 1 个 / 目录 0 个 / 1 B（1 B）

只出汇总，不列文件名。
```
日志：`[rules] SUMMARY ...\_rt\Desktop\tmp (rule: dirname tmp)`。

**验收 2：五层边界（深度 7 链）**
目录链 `_rt\chain\a\b\c\d\e\f`，每层一个文件。结果：L1_chain / L2_a / L3_b / L4_c / L5_d 各自成note，`e`(第 6 层) 与 `f`(第 7 层) **全部出现在 `L5_d.md`**：
```
## 深层（第 6 层及更深，全部收在本笔记）

### 深层：chain\a\b\c\d\e
| Efile.txt | 1 B（1 B） | ... | [[L5_d]] |

### 深层：chain\a\b\c\d\e\f
| Ffile.txt | 1 B（1 B） | ... | [[L5_d]] |
```
第 5 层笔记同时含自身文件 `Dfile.txt`（"本目录：文件 1 个 … 合计文件 3 个"），符合「收纳自身及全部更深子孙」。

**验收 3：双链可解析性（机械校验）**
`--verify-links` 实跑：`files=52 links_total=349 links_resolved=349 dangling=0 backlink_checks=49 backlink_ok=49 backlink_missing=0` → **悬空 0，反链 49/49 成立**。

**E: 真实样例**：43 篇笔记、262 条双链、降级 6 个目录（其中跳过 5 个）、总容量 73.2 GB、索引 `out-test\E_exFAT\E_exFAT_index.md`。

## 2026-11-10 18:12-18:35 批次 4（守护 + 接入片段）

| 时间 | 动作 | 文件 | 大小 |
| --- | --- | --- | --- |
| 18:16 | 心跳写入（字段对齐 daemon-heartbeat.json：pid / at ISO-8601 UTC / 业务字段），原子替换 + 沙箱降级 | `src\Heartbeat.cs` | 新建 4628 B |
| 18:18 | 设备检测：WMI `Win32_VolumeChangeEvent`（EventType 2/3/4）+ DriveInfo 轮询兜底，二者可并行 | `src\VolumeWatch.cs` | 新建 7259 B |
| 18:22 | 守护主体：单实例互斥、启动扫描判定（状态+卷指纹）、60 秒去抖、排队与子进程调度、子进程回收、心跳 | `src\Daemon.cs` | 新建 14.9 KB |
| 18:24 | 状态文件增加 `fingerprint` 字段；`ScanOptions` 增加 `Fingerprint` 并由守护传给子进程 | `src\ScanState.cs`、`src\ScanTask.cs` | ScanState +412 B、ScanTask +206 B |
| 18:25 | 新增参数 `--child` `--include` `--fingerprint` `--poll-secs` `--heartbeat-secs` `--debounce-secs` `--startup-delay` `--no-startup-scan` `--no-wmi` `--simulate-arrival` `--simulate-delay` | `src\Args.cs` | 17944 → 25142 B（+7198） |
| 18:26 | `--daemon` 接入；编译需引用 `System.Management.dll` | `src\Program.cs` | 30177 → 34180 B（+4003） |
| 18:28 | **端到端实测 1**：启动扫描（E: 无状态→扫→complete 176 文件 44 目录）+ 伪造到达触发二次扫描 + 去抖日志 + 心跳落盘 | 无代码改动 | — |
| 18:30 | **端到端实测 2**：重启守护 → `[startup] E: 已完成且卷指纹未变，跳过`（不重扫） | 无代码改动 | — |
| 18:31 | **端到端实测 3（孤儿策略）**：守护带 C: 子进程 → 强杀守护 → **子进程仍存活并继续跑** | 无代码改动 | — |
| 18:32 | 修复 bug 6：Everything 引擎分支不写状态文件 → 守护每次启动都会重扫整卷。新增 `WriteEverythingState`（含指纹、截断时记 partial） | `src\Program.cs` | +1596 B |
| 18:34 | 接入片段文本落盘（未改脚本） | `_internal\README.md`（接入片段，内部资料，未纳入版本控制） | 新建 5.0 KB |

### 批次 4 关键实测数据

- **WMI 在本机沙箱不可用**：`ManagementException: 拒绝访问` → 自动退回轮询（`watchMode: "poll (wmi failed: ...)"` 写进心跳）。**真实热插拔未验证**（`subst`/新建盘符在本沙箱被整体拒绝，也无物理 U 盘）。
- 子进程调度：`[spawn] E: 子进程已启动 pid=484364 args=--once E: --child --out ... --fingerprint v1|Removable||exFAT|127831900160`。
- 去抖：`[debounce] E: arrival ignored (scanned 5s ago, debounce 60s)`。
- 重启跳过：`[startup] E: 已完成且卷指纹未变，跳过 / already complete with unchanged fingerprint, skip (fingerprint=v1|Removable||exFAT|127831900160)`。
- 孤儿：杀守护前后 `Get-Process FastDiskInfo` 由 2 个变 1 个（子进程存活）。
- 心跳样例：`{"pid":483300,"at":"2026-11-10T10:29:51.925Z","version":"0.1.0","watchMode":"poll (wmi failed: ...)","drivesManaged":1,"pendingScans":0,"lastScan":{"drive":"E:","state":"complete","summary":"files=176 folders=44 bytes=78642714278"}}`。
- 编译：`csc /platform:x64 /optimize+ /warn:4 /r:System.Management.dll` → **0 警告 0 错误**，产物 90624 B。

## 2026-11-10 20:05-20:40 交 GitHub + 自查修复

| 时间 | 动作 | 文件 | 大小 |
| --- | --- | --- | --- |
| 20:10 | 创建私有仓 `SeaqUs/FastDiskInfo`（API POST /user/repos，201，private=true），推送首个 commit `ce2c876` + annotated tag `v0.1.0` | — | 25 文件 / 301 KB |
| 20:12 | 补 `README.md`（用途 / csc 编译命令 / 参数表 / 输出结构 / 规则铁律 / 已知限制） | `README.md` | 新建 8025 B |
| 20:16-20:24 | 自查取证：造边界树（`a[[b]].txt`、200 字符名、430 字符深路径、`hash#tag.txt`）实测 | — | — |
| 20:20 | 修 H-1：深层段落原先在 L1-L4 也重复输出 → 仅第 5 层输出 | `src\Render.cs` | +4 行 |
| 20:21 | 修 H-2：`EscapeCell` 未转义方括号 → `[`/`]` 转义（同时转义反斜杠） | `src\Render.cs` | +3 行 |
| 20:22 | 修 M-4：`--verify-links` 把外部 md 当笔记 → 只校验 `L<数字>_*` 与 `*_index` | `src\LinkCheck.cs` | +15 行 |
| 20:23 | 修 H-3（重点）：卷指纹加入 `GetVolumeInformationW` 卷序列号，v1→v2 | `src\DirectEnumerator.cs`、`src\Daemon.cs` | +40 行 |
| 20:23 | 修 M-1：`--out`/`--rules` 启动时 `Path.GetFullPath` 归一化 | `src\Program.cs` | +14 行 |
| 20:24 | 修 M-2：新增每卷扫描互斥 `ScanLock`（`Local\FastDiskInfo.Scan.<盘>`） | `src\ScanLock.cs` | 新建 73 行 |
| 20:29 | 修 M-3：清单缺失时 fail-loud（`InventoryMissing` + 退出码 9） | `src\Render.cs`、`src\Program.cs` | +24 行 |
| 20:36 | 修 M-5：规则搜索加入 `exeDir\rules.default.json`，回退内置时显式告警；构建把该文件复制到 `bin\` | `src\Rules.cs` | +10 行 |
| 20:37 | 修 L-1：全局索引写入加命名互斥；修 L-2：损坏状态文件显式 WARN | `src\Render.cs`、`src\ScanState.cs` | +30 行 |
| 20:39 | 自查报告落盘 | `_internal\SELF-AUDIT-20261110.md`（内部资料，未纳入版本控制） | 新建 11 KB |
| 20:41 | 推送第二 commit `e2bbc2b`（10 files changed, 420 insertions） | — | — |

**自查结论**：高 3 项全修（深层重复 / `[[` 悬空链 / **卷指纹碰撞**）；中 6 项修 5（剩「失败退避」待拍板）；低 5 项修 2（内存峰值、单守护限制、竞态窗口已写明现状）。
**回归验证**：编译 0 警告；`--once E:` 43 篇笔记 / 6 降级 / 5 跳过；`--verify-links` **398/398 可解析、dangling=0、反链 62/62**；卷互斥实测 exit 15；清单缺失实测 exit 9；损坏状态实测 WARN。

## 2026-11-11 03:50-05:05 独立审计 P0 修复（FD-01/02/03/04/05/07）

独立审阅会话产出 `_internal\BUG-REPORT-20261110.md`（内部资料，未纳入版本控制）（20 条，其中高危 4 条），本批次只修协调方指定的 P0 五项。

| 时间 | 编号 | 动作 | 文件 | 变化 |
| --- | --- | --- | --- | --- |
| 04:05 | FD-01 | Everything 分支改为**边拉边写清单**（格式与直枚举一致），拉完再渲染；`WriteEverythingState` 加硬断言：无清单禁止写 complete | `src\Program.cs` | +92 行 |
| 04:22 | FD-02 | `AssignNoteNames` 改为「哈希 + 序号」循环到确定性唯一；`WriteNotes` 重名拒绝覆盖；渲染收尾比对磁盘笔记数；**比较器改 OrdinalIgnoreCase**（Windows 文件系统不区分大小写） | `src\Render.cs` | +58 行 |
| 04:31 | FD-04 | WMI 回调改为**只入队**（`ConcurrentQueue<VolumeEvent>`），主循环单线程消费共享状态 | `src\Daemon.cs` | +26 行 |
| 04:34 | FD-03 | 状态文件结构校验：必须以 `{` 开头、`}` 结尾且含三个关键键，否则按「无状态」处理并告警 | `src\ScanState.cs` | +18 行 |
| 04:34 | FD-05 | `--resume` 的 `pending=0` 不再等于成功：需 done 记录 + 非零计数 + 队列长度不小于已提交偏移，否则 `interrupted` + 退出码 16 | `src\ScanTask.cs` | +32 行 |
| 04:33 | FD-07 | 规则判定改为「本节点最具体规则优先，未命中才继承祖先」，嵌套 `except` 恢复生效；笔记模式行区分「规则」与「继承上级」 | `src\Render.cs` | +18 行 |
| 04:40 | 附带 | 修 `--verify-links` 崩溃：真实路径含 `[`/`]`（C: 上确有名为 `[[` 的目录）→ 路径输出统一转义；校验跳过围栏代码块 | `src\Render.cs`、`src\LinkCheck.cs` | +40 行 |
| 04:52 | 附带 | 渲染清理上一轮遗留笔记（改名后旧文件会堆积成幽灵条目） | `src\Render.cs` | +22 行 |

### P0 验证证据

- **FD-01 正例**：`--once C: --max-pages 15 --page 8000` → `_state\C.inventory.jsonl` **16210945 B / 120000 行**；`--render` 产出 `notes=38271 links=76531`，索引概要 `| 文件总数 | 2 |`（补入 2 条文件行后）、`| 目录总数 | 145,681 |`、`| 笔记数 | 38,271 |`。
- **FD-01 反例**：删掉 `C.inventory.jsonl` 后 `--render C:` → `[render] 清单缺失` + `[RENDER] 清单缺失，未生成笔记` + **退出码 9**；`WriteEverythingState` 亦拒绝写 complete（`lastError=engine=everything, no inventory, notes not generated`）。
- **FD-02**：用 C# 精确复刻 `ShortHash` 找到真实碰撞对（`p77\dup` 与 `p592\dup` 哈希同为 `db81`），渲染得 **`L2_dup` / `L2_dup_db81` / `L2_dup_db81_2`** 三篇独立笔记，内容分别为 `p3-file.txt` / `p592-file.txt` / `p77-file.txt`，日志 `笔记名冲突 2 次，已按序号去重`，`duplicates=0`。
- **FD-02 附带发现**：真实数据上大小写造成的重名极多 —— 120000 条样本中 `collisions=21894`（如 `Download`/`download`），修复前这些都会静默互相覆盖。
- **FD-04**：守护运行中同时投递 2 个伪造到达 + 手工并发 3 个 `--once` → 守护存活（`DAEMON_ALIVE=1`）、stderr 空、`[debounce]` 正常。
- **FD-03**：写入 `{ "version": 1, "volumeId": "E", "root": "E:\` → `[state] 状态文件损坏或被截断，按「无状态」处理 (shaped=False, keys=False, bytes=47)` → 重新完整扫描。
- **FD-05**：伪造 `journalBytes=500` + 空队列 → `[resume] 无可续跑依据（done_dirs=0 counters=0 journal_len=3 committed=500），拒绝按成功收尾` + **退出码 16** + `scanState=interrupted`。
- **FD-07**：规则 `prefix <root>\Android -> summary` + `except prefix <root>\Android\data -> skip` → `L2_data` 笔记 `模式：SKIP（规则：prefix ...\Android\data）`，`skipped=2`（修复前恒为 SUMMARY/skipped=0）。
- **回归**：编译 0 警告；`--version` / `--selftest` OK（Everything available、C: totitems=2424465）；`--once E:` 43 篇笔记 6 降级 5 跳过；`--verify-links` **85859/85859 可解析、dangling=0、反链 38337/38337**。
## 2026-11-11 12:15-13:00 批次 2A（非渲染部分：FD-06/08/09/10/11/12）

范围约定：本批**不改笔记折叠/层数结构**（管理员待拍板），只修非渲染结构类缺陷。

| 时间 | 编号 | 动作 | 文件 | 变化 |
| --- | --- | --- | --- | --- |
| 12:20 | FD-11 | `--verify-links` 增加三类断言：映射表行数 vs 磁盘笔记数、映射内重名、映射声明但文件不存在；`byName` 改一对多并统计跨卷重名歧义 | `src\LinkCheck.cs` | +93 行 |
| 12:22 | FD-11 | 输出新增 `ambiguous` / `mapping_mismatch` / `missing_notes` 三项并纳入判定 | `src\Program.cs` | +6 行 |
| 12:30 | FD-10 | 全局入口改为「每卷片段文件 + 互斥内汇总重建 + 失效片段清理」，替掉读-改-写 | `src\Render.cs` | 替换 90 行 |
| 12:26 | FD-06 | 队列「疑似有别的进程在扫」不再出队，改为退避重试（30/60/…最多 600 秒），累计 10 次判僵死并强制续跑 | `src\Daemon.cs` | +44 行 |
| 12:24 | FD-12 | `PATH_NOT_FOUND` 不再并入「空目录」，计入 `errorDirs`；扫描收尾检测扫描根是否消失，消失即 `interrupted` + `lastError` | `src\DirectEnumerator.cs`、`src\ScanTask.cs` | +32 行 |
| 12:31 | FD-09 | 带 `--subtree` 强制直枚举（Everything 无法表达子树约束），日志注明原因 | `src\EngineSelector.cs`、`src\Program.cs` | +14 行 |
| 12:32 | FD-08 | Everything 分支用「清单行数」作 offset 锚点做续跑 + 每 60 秒落盘断点 + 续跑时累计计数 | `src\Program.cs` | +80 行 |

### 批次 2A 验证证据

- **FD-11 对照（关键）**：夹具 `out-test\fd11\Q_volume`（映射表 4 行、其中 `L3_b` 重复、磁盘只有 2 篇笔记）→ `dangling=0`（**旧口径会判通过**），新口径 `mapping_mismatch=2` + `MAPPING Q_volume: 映射表有 1 行重复名字` + `映射表 3 行，磁盘笔记 2 篇` → **FAILED / 退出码 1**。
- **FD-10**：清空全局入口与片段后两卷并发渲染 → 片段 `C_OS.frag` / `E_exFAT.frag` 各一份，入口页两条都在（`[[C_OS_index]]` 12 个文件、`[[E_exFAT_index]]` 176 个文件 73.2 GB），无丢失；再造一个「卷目录已不存在」的旧片段 → `清理失效卷片段: 1`。
- **FD-06**：造 `state=running` 且 2 秒前更新的状态 + 守护 `/queue` 入队 → 日志 `[queue] E: 有其它进程在扫（state=running, 2 秒前更新），保留在队列并退避 30 秒（第 1 次）`，卷**未出队**（旧代码此处 `RemoveAt` 永久丢弃）。
- **FD-12**：`--slow-ms 120` 扫描 40 个子目录，2 秒后删掉扫描根 → `[WARN] 目录枚举失败 err=3 (路径不存在) 累计=29` + `[ERROR] 扫描根已不存在，判定为中断` → `state=interrupted files=12 folders=40 errors=29`（修复前会是 `complete` + `errors=0`）。
- **FD-09**：`--once C: --subtree <dir>` → `[engine] drive=C: engine=direct reason='--subtree requires the direct engine (Everything cannot scope a subtree)'`，0.2 秒级完成（修复前扫全卷 12.8 万条 / 120 秒）。
- **FD-08**：首跑 `--max-pages 3 --page 4000` → 清单 12000 行、`state=partial`；`--resume --max-pages 2` → 日志 `everything 续跑，从 offset=12000 继续（清单已有 12000 行）` → 清单 16000 行，计数累加（folders 4000 → 8000）而非归零。
- **回归**：编译 0 警告；`--version` / `--selftest` OK；`--once E:` 43 篇笔记 6 降级 5 跳过；`--verify-links` 94370/94370 可解析、dangling=0、反链 41226/41226、mapping_mismatch=0。

**未做（按协调方指令跳过）**：FD-13（`--subtree` 绝对路径语义）、FD-17（渲染转义，等折叠方案）、FD-18（死参数）、FD-14/15/16/19/20 低危项（不为它们额外花时间）。
## 2026-11-11 18:15-18:40 批次 2B-Lite（剩余低危项：FD-14/16/18/19/20）

范围：只动非渲染结构，不碰笔记折叠/层数/命名。

| 时间 | 编号 | 动作 | 文件 | 变化 |
| --- | --- | --- | --- | --- |
| 18:22 | FD-14 | 非法转义不再吞掉反斜杠：按原文保留（`\` + 字符）+ 前 5 次告警 + 计数节流 | `src\ScanState.cs` | +20 行 |
| 18:26 | FD-16 | 单实例互斥改为 `Global\FastDiskInfo.Daemon.<out哈希>`（跨登录会话 + 每个输出根一把锁） | `src\Daemon.cs` | +20 行 |
| 18:28 | FD-19 | 时间戳统一为 UTC ISO-8601（`Z` 后缀）+ 状态文件新增 `"timeZone": "UTC"`；新增 `NowUtcIso` / `ParseStamp`（兼容旧本地时间戳）；守护判活改用 UTC | `src\ScanState.cs`、`src\Daemon.cs`、`src\ScanTask.cs`、`src\Program.cs` | +50/-2 |
| 18:30 | FD-20 | 实测 8 字节 HWND **会破坏协议**（Everything 不再应答）→ 保持 32 位 DWORD，但越界改为抛错（绝不静默截断） | `src\EverythingClient.cs` | +11 行 |
| 18:21 | FD-18 | 删除死参数 `--child`（Args 字段、解析分支、守护侧传参） | `src\Args.cs`、`src\Daemon.cs` | -14 行 |

### 批次 2B-Lite 验证证据

- **FD-14 对照**（探针 `tmp\Fd14Probe.cs` 逐字符复刻新旧实现）：同一段 `a\d87\data` → 旧 `ad87data`（反斜杠被吞、路径分隔符丢失），新 `a\d87\data`（原样保留，渲染层 `[json] 非法转义序列 kept as-is: '\d'` 告警）；合法转义 `a\\d87\\data` 不受影响。
- **FD-14 渲染侧**：同一份非法转义清单渲染出 `L1_a.md` / `L2_d87.md` / `L3_data.md` 三层（修复前是单篇 `L1_ad87data.md`）。
- **FD-16 权限实测**：`tmp\MutexProbe.exe` 在受限令牌（`<host>\<user>`，64 位）下 `Global\FastDiskInfo.Probe.Test` 与 `Global\FastDiskInfo.Daemon` **均创建成功** → 选「改代码用 Global」，同时按报告建议加输出根哈希：同一 `--out` 起第二个守护 → `[daemon] 已有守护在运行，本实例退出` + 退出码 12；不同 `--out` 起两个 → 两个都存活（`P1_ALIVE=1 P2_ALIVE=1`）。
- **FD-19**：状态文件出现 `"startedAt": "2026-11-11T10:35:11Z"` / `"updatedAt": "2026-11-11T10:35:12Z"` / `"timeZone": "UTC"`（本地 18:35 ↔ UTC 10:35 差 8 小时，符合东八区）。
- **FD-20**：把 `reply_hwnd` 临时改成 8 字节 IntPtr 后 `--selftest` → `totitems=0`（Everything 不再应答、退出码 1）；回退 32 位并加越界抛错后 → `totitems=2428438`、自检通过。**结论：协议字段是 32 位，报告里的「理论截断」不可用扩容解决，改为显式失败。**
- **FD-18**：`--once E: --child` → `参数错误 / argument error: 无法识别的参数 / unknown option: --child` + 退出码 64。
- **回归**：编译 0 警告；`--selftest` OK（totitems=2428438）；`--once E:` 43 篇笔记 / 6 降级 / 5 跳过；`--verify-links` 94382/94382 可解析、dangling=0、反链 41229/41229、mapping_mismatch=0。
## 2026-11-12 00:00-00:35 批次 3（折叠方案 A + 命名方案 2 + FD-13/15/17）

管理员决定：折叠方案 A、命名方案 2，做完再全盘复查与部署。

| 时间 | 项 | 动作 | 文件 | 变化 |
| --- | --- | --- | --- | --- |
| 00:02 | 折叠 A | `AssignNoteNames` 只给「FULL 且真实深度 1..5」的节点命名；SUMMARY/SKIP 及其继承子树一律不建笔记 | `src\Render.cs` | 重写 ~45 行 |
| 00:04 | 折叠 A | `WriteNotes` 重写：父链接取「最近的非折叠祖先」；新增「层级」行（真实路径深度）；子目录区把折叠子目录写成一行汇总（`· SUMMARY · 已折叠`） | `src\Render.cs` | 重写 ~90 行 |
| 00:06 | 折叠 A | 新 `AppendFoldedSections`：所有没有笔记的子孙（第 6 层及更深 + 折叠目录下的内容）按真实相对路径写成 `### 深层：…` 段落 | `src\Render.cs` | +75 行 |
| 00:09 | 折叠 A | 新 `AppendHangingNotes`（递归）：折叠目录下更深处成篇的笔记在父笔记与总索引里给出链接，保证可达 | `src\Render.cs` | +30 行 |
| 00:03 | 命名 2 | 笔记名改 `<卷标识>_L<层>_<清洗名>`（冲突再加 `_<hash4>` / `_2`），总索引/映射表/双链同步 | `src\Render.cs` | 见上 |
| 00:08 | 命名 2 | `IsGeneratedNoteName` 同时识别新格式（含 `_L<数字>_`）与旧格式，保证改名后能清理旧文件 | `src\LinkCheck.cs` | +12 行 |
| 00:16 | 修正 | 校验器只排除「本卷总索引」，不再把真实目录 `index` 生成的笔记（`C_OS_L5_index`）当成索引漏算 | `src\LinkCheck.cs` | +3 行 |
| 00:28 | 修正 | 歧义统计只针对生成的笔记名；全局入口 `_全部存储设备.md` 每个输出根一份，不算歧义 | `src\LinkCheck.cs` | +3 行 |
| 00:19 | FD-17 | 标题行也转义方括号（`# <目录名>`），避免目录名里的 `[ ]` 变成链接 | `src\Render.cs` | +2 行 |
| 00:20 | FD-13 | `--subtree` 拒绝绝对路径（含盘符），报错退出码 64，不再让 `Path.Combine` 丢掉盘根 | `src\Args.cs` | +10 行 |
| 00:21 | FD-15 | 新增 `QuoteArg` 按 Windows 规则转义（含反斜杠成对规则），`JoinArgs` 全部改用带引号形式 | `src\Daemon.cs` | +30 行 |

### 批次 3 验收实测

1. **笔记数（12 万条 C 盘样本，同一份清单）**：改前 **38,271 篇**（38272 个 .md 含索引）→ 改后 **2,205 篇**（2206 个 .md）。清理旧命名文件 38,271 个。
2. **「只有已跳过一句」的笔记**：改前 `grep '已跳过：本目录按规则不展开'` 命中 **29,384** 篇 → 改后 **0** 篇。
3. **五层边界（8 层链 chain\a..g）**：只生成 `C_OS_L1_chain` … `C_OS_L5_d`；`C_OS_L5_d.md` 内含
   `### 深层：e`（层级 第 6 层）、`### 深层：e\f`（第 7 层）、`### 深层：e\f\g`（第 8 层），各自带文件表与真实完整路径。
4. **tmp.txt 反例**：`C_OS_L2_Desktop.md` 的「## 文件」表照常列出 `cache.log` / `logs.docx` / `tmp.txt`，而 `tmp/` 只作为 `- tmp/ （文件 1 个…） · SUMMARY · 已折叠，明细见下` 一行出现，其内容在「折叠与深层明细」段落里。
5. **跨卷同名的命名证据**：同一份清单分别按 `C_OS` / `E_exFAT` / `U_P123` 三个卷标识渲染，同名目录 `Android` 得到
   `C_OS_L1_Android.md` / `E_exFAT_L1_Android.md` / `U_P123_L1_Android.md`，三卷并存时 `ambiguous=0`。
6. **校验**：三卷根 `files=2282 links_total=7196 links_resolved=7196 dangling=0 backlink 2277/2277 ambiguous=0 mapping_mismatch=0 missing_notes=0`；
   清理后根目录 `files=2244 links_total=6907 links_resolved=6907 dangling=0 backlink 2240/2240 ambiguous=0 mapping_mismatch=0`。
7. **折叠目录下 FULL 子目录（显式例外）**：规则 `Top -> summary` + `except Top\cache -> full` 时，`Top` 不建笔记，
   `C_OS_L2_cache` / `C_OS_L3_mid2` / `C_OS_L3_sub1` / `C_OS_L4_sub2` 各自成篇，`上级：[[C_OS_index]]`（最近非折叠祖先），
   并在总索引 `- Top/ … · SUMMARY · 已折叠` 行下面以 `- 子笔记：[[C_OS_L2_cache]]` 形式给出链接。
8. **回归**：编译 0 警告；`--selftest` OK；`--once E:` 37 篇笔记 / 6 降级 / 5 跳过（改前 43 篇，减少的 6 篇正是被折叠的降级目录）；`--verify-links` 全绿。
9. **FD-13**：`--subtree C:\Windows` → `参数错误：--subtree 必须是相对盘根的路径…` + 退出码 64；`--subtree Android` 正常。
## 2026-11-12 03:15-05:15 批次 4（第二轮复查 13 条：R2-01 渲染保护 / R2-02 生成清单 / R2-03~13）

基线 `b242886`，第二轮独立复查报告 `_internal\BUG-REPORT-20261112-round2.md`（内部资料，未纳入版本控制）（13 条：严重 1 / 高 1 / 中 5 / 低 6）。

| 时间 | 编号 | 动作 | 文件 | 变化 |
| --- | --- | --- | --- | --- |
| 03:30 | R2-01 | 渲染前置三重保护：①清单不存在/0 字节/0 有效行直接拒绝；②与本轮计划笔记数比较，归零或不足上一轮一半即拒绝；③新增 `--force-render` 才允许越过 | `src\Render.cs`、`src\Args.cs`、`src\Program.cs` | +120 行 |
| 03:35 | R2-01 | 旧笔记清理改为**移入 `_state\trash\<时间戳>\<卷>\`**（可回收），不再直接删除 | `src\Render.cs` | +40 行 |
| 03:40 | R2-02 | 新增 `NoteManifest`（`_state\<盘>.notes.json`）：只有上一轮清单里登记过的文件才允许清理，不再按名字猜 | `src\NoteManifest.cs`（新建） | +130 行 |
| 03:45 | R2-03 | 片段记录卷序列号；同序列号换了卷标 → 旧卷目录归档为 `<旧标签>.stale-<时间戳>`、旧片段删除 | `src\Render.cs` | +45 行 |
| 04:00 | R2-04 | 新增 `KillStuckChildren`：运行超阈值且状态停滞 → `Kill()` + 状态改 `interrupted` + 重新入队；阈值可用 `--child-stuck-seconds` 覆盖（测试钩子） | `src\Daemon.cs` | +55 行 |
| 04:05 | R2-05 | 自动渲染只在 `state == complete` 时执行；残清单只记 ERROR，不动既有索引 | `src\Program.cs` | +10 行 |
| 04:10 | R2-06 | 续跑以状态里的 `Subtree` 重建扫描根并做一致性断言（不一致拒绝续跑、退出码 16）；守护 spawn 续跑时把子树传给子进程 | `src\ScanTask.cs`、`src\Daemon.cs` | +40 行 |
| 04:12 | R2-07 | 行内代码段里的路径不再做方括号转义（反引号内反斜杠不是转义符）；`--verify-links` 相应剔除行内代码 | `src\Render.cs`、`src\LinkCheck.cs` | +25 行 |
| 04:14 | R2-08 | 折叠区「子笔记」链接按段落共享去重集合，同一条只列一次 | `src\Render.cs` | +12 行 |
| 04:16 | R2-09 | `ambiguous` 纳入失败判定 | `src\LinkCheck.cs` | +2 行 |
| 04:18 | R2-10 | 自检只统计「本轮写的 + 上一轮清单里的」文件，用户 md 不再误报；`--once` 也把渲染结论变成退出码 | `src\Render.cs`、`src\Program.cs` | +20 行 |
| 04:20 | R2-11 | README 构建命令改为**通配收集 `src\*.cs`**，杜绝清单漂移（原清单缺 `ScanLock.cs`） | `README.md` | 替换 10 行 |
| 04:22 | R2-12 | 续跑接住守护传入的新指纹；指纹变化则拒绝续跑 | `src\ScanTask.cs` | +18 行 |
| 04:24 | R2-13 | 0 条目判 `partial`；错误目录数 ×10 ≥ 已扫目录数判 `interrupted` | `src\ScanTask.cs` | +14 行 |
| 04:30 | 配套 | `--verify-links` 跳过 `_state`（含回收站）、`_logs` 与 `*.stale-*` 目录，避免回收站造成虚假歧义 | `src\LinkCheck.cs` | +15 行 |
| 04:45 | 配套 | 校验器「哪些文件是我们的」改为**逐卷查清单**（缺清单才退回名字模式），用户笔记不再参与映射/反链统计 | `src\LinkCheck.cs` | +40 行 |

### 批次 4 验收实测

1. **R2-01 三档全验**（`out-test\r8`，基线 4 篇笔记）：
   - 空目录子树完整命令 → `[scan] 扫描到 0 个条目，判为 partial` + `[render] 扫描未完成（state=partial），本次不渲染`，**笔记 4 → 4 篇不变**，退出码 1；
   - 清单清空后 `--render C:` → `[ERROR] 拒绝渲染，保留既有索引 … 清单没有任何有效行`，**退出码 17**，笔记仍 4 篇；
   - `--force-render` → 越过保护正常渲染，`旧笔记已移入回收站: 3 -> …\_state\trash\20261111-201045\C_OS`，回收站里 3 篇俱在。
2. **R2-02 双向**：卷目录放入用户笔记 `budget_L2_plan.md` 与 `MyOwnNote.md` → 渲染后**两篇都还在**（EXIT=0，无 `自检失败`）；再把两个「清单里登记过」的旧笔记写进去 → `旧笔记已移入回收站: 2`，卷目录内 0 篇残留、回收站里 2 篇。
3. **R2-03**：伪造 `C_OLDLABEL.frag`（与 `C_OS.frag` 同序列号 `12345678`）+ `C_OLDLABEL\` 目录 → 渲染时 `卷标已变更，旧卷目录已归档 … -> C_OLDLABEL.stale-20261111-201328`、`清理失效卷片段: 1`，全局入口只剩 `- [[C_OS_index]]` 一行。
4. **R2-04**：守护起 U: 扫描子进程，`--child-stuck-seconds 3` → 3 秒后 `[ERROR] [reap] U: 子进程已运行 … 状态停滞，判定僵死并终止`，随后 1.3 秒内 `[spawn] U: 子进程已启动` 重新入队（新 pid），不再永久停在 running。
5. **R2-05**：`--max-entries 1` 制造 partial 扫描 → `[ONCE] direct done state=partial`，**笔记 6 → 6 篇不变**，退出码 1。
6. **R2-06**：先 `--subtree Android` 部分扫描（state 里 `"subtree": "Android"`），再 `--resume --subtree DCIM` → `[resume] 子树不一致 … 拒绝续跑` + **退出码 16**；按状态里的子树续跑 → 清单里出现 `"p":"..` 的条目数 **0**。
7. **R2-07**：造 `D1\[[` 与 `D1\a[b]c` 两个真实目录 → 笔记标题 `# a\[b\]c`（转义），`原始路径：`C:\…\D1\a[b]c`` **原样无反斜杠**，`--verify-links` 全绿。
8. **R2-08**：`Top -> summary` + `except Top\cache -> full` 场景下，总索引的「子笔记」行只出现一次，重复计数 **0**。
9. **回归**：编译 **0 警告**；`--selftest` OK；`--once E:` 37 篇笔记；`--verify-links` 根目录 `6858/6858 可解析、dangling=0、反链 2240/2240、ambiguous=0、mapping_mismatch=0`；三卷根 `6618/6618 … ambiguous=0`。
## 2026-11-12 18:50-20:05 B5.1（维护性小修：--selftest 可写兜底 + 部署口径文档同步）

| 时间 | 项 | 动作 | 文件 | 变化 |
| --- | --- | --- | --- | --- |
| 19:05 | 参数 | 新增 `OutRootExplicit` 标记，记录 `--out` 是否显式给出 | `src\Args.cs` | +5 行 |
| 19:15 | 自检 | 新增 `ResolveSelfTestOutRoot()`：未显式给 `--out` 时依次尝试 `%LOCALAPPDATA%\FastDiskInfo\selftest` → `%TEMP%\FastDiskInfo\selftest`，打印实际路径；显式给了就不再兜底 | `src\Program.cs` | +44 行 |
| 19:40 | 文档 | README：`--selftest` 参数说明补充兜底行为；新增第 6.1 节「本机实际部署口径」 | `README.md` | +1384 字节 |
| 19:55 | 文档 | DESIGN：日志/目录/异常表口径改为「输出根」，部署判定表第 2 条更新为已处置；新增第二十二节（本机部署口径 + 自检兜底） | `DESIGN.md` | +2060 字节 |

### 红绿对照实测

| 场景 | 改前 | 改后 |
| --- | --- | --- |
| `--selftest`（不带 `--out`） | `[OUT] C:\FastDiskInfo writable=False` → `[RESULT] FAILED problems=1`，**exit 1** | `[OUT] 未指定 --out，自检使用临时输出根 …` + `writable=True` → `[RESULT] OK problems=0`，**exit 0** |
| `--selftest --out <可写目录>` | exit 0 | exit 0（不变） |
| `--selftest --out C:\FastDiskInfo`（不可写） | exit 1 | **exit 1（保持不变，这是真错误）** |
## 2026-11-15 04:10-05:05 命名方案 A（卷身份带卷序列号）

| 时间 | 项 | 动作 | 文件 | 变化 |
| --- | --- | --- | --- | --- |
| 04:20 | 新增 | `VolumeIdentity`：统一给出 `<盘符>_<serial8>` 键与 `<盘符>_<卷标>_<serial8>` 卷标识；取不到序列号写 `na` 并 WARN（每盘一次） | `src\VolumeIdentity.cs`（新建） | +135 行 |
| 04:25 | 改造 | `VolumeTag()` 委托 `VolumeIdentity.Tag()`，签名不变（`(tag, out volumeDirName)`，两者相同） | `src\Render.cs` | −21 / +11 |
| 04:30 | 改造 | 状态 / 清单 / 断点队列文件名由「盘符字母」改为 serial 键（`E_6E8BB28F.state.json` 等） | `src\Render.cs`、`src\ScanTask.cs`、`src\Program.cs`、`src\Daemon.cs` | +18 / −8 |
| 04:35 | 改造 | 校验器的清单反查改为「按卷目录名查 per-volume 清单」，不再由目录名反推盘符字母 | `src\LinkCheck.cs` | +22 / −3 |
| 04:45 | 修正 | R2-03 换标分支改用 `VolumeIdentity.Serial8`，且只在「serial 相同、tag 不同」时归档；serial 不同是另一块盘，绝不归档对方目录 | `src\Render.cs` | +7 / −4 |
| 04:40 | 测试设施 | 新增测试钩子 `--fake-serial` / `--fake-label` / `--legacy-tag`（生产不使用） | `src\Args.cs`、`src\Program.cs` | +26 |
| 05:00 | 文档 | README 输出结构改成新命名并说明为什么带序列号；DESIGN 新增第二十三节 | `README.md`、`DESIGN.md` | +838 / +3033 字节 |

### 红绿证据（`out-test\np1`、`out-test\np2`、`out-test\np-neg`）

| 场景 | 结果 |
| --- | --- |
| 两块不同 serial（同盘符 `E:`、同卷标 exFAT） | 目录 `E_exFAT_AAAA1111` 与 `E_exFAT_BBBB2222` 并存，各 38 个 md；`_state` 下两套 state/notes/inventory/queue；入口页 2 行；`--verify-links` 74 文件 480/480、ambiguous=0 |
| 同一块盘换卷标（serial 不变） | `E_OldLabel_CCCC3333` → `E_NewLabel_CCCC3333`；旧目录归档为 `…stale-20261114-204637`；磁盘 77 个 md 一篇没少；入口页只剩新行 |
| 负对照（`--legacy-tag` 退回旧命名） | 两次运行都落到同一个 `E_exFAT` → 相撞复现，用例变红 |
| 真实盘（E: 真实 serial 87654321） | 生成 `E_exFAT_87654321`，旧的 `E_exFAT` 被自动归档为 `E_exFAT.stale-…`，入口页只留一行 |
## 2026-11-15 05:10-05:45 U: 误重扫修复（WMI 噪声识别 + 网络卷约束 + 心跳次序）

| 时间 | 项 | 动作 | 文件 | 变化 |
| --- | --- | --- | --- | --- |
| 05:15 | 修法 1 | `OnArrival` 增加噪声识别：WMI 到达时若该盘符在上一次轮询快照里一直存在且无移除记录 → 判噪声、不扫描 | `src\Daemon.cs` | +45 行 |
| 05:20 | 修法 3 | 网络卷：必须「移除→到达」配对或超 `--network-rescan-hours`（默认 6h）；去抖单独 `--network-debounce-secs`（默认 600s） | `src\Daemon.cs`、`src\Args.cs`、`src\Program.cs` | +40 行 |
| 05:25 | 心跳 | `LastEvent` 从入口移到「真的安排扫描」之后，被忽略的事件不再污染心跳标签 | `src\Daemon.cs` | 移动 4 行 |
| 05:30 | 补充 | `PollVolumeWatcher.IsSteady()` 暴露快照查询；WMI/轮询两条移除路径都登记 `NoteRemoval` | `src\VolumeWatch.cs`、`src\Daemon.cs` | +18 行 |
| 05:38 | 修正 | 首版噪声识别会把「真移除后到达」也挡住（D 用例变红），改为**配对优先**：见过移除即放行 | `src\Daemon.cs` | +8 行 |
| 05:45 | 文档 | DESIGN 新增第二十四节（三层抑制 + 可证伪自测表） | `DESIGN.md` | +约 1.6 KB |

### 红绿对照

| 场景 | 结果 |
| --- | --- |
| A 噪声（`--simulate-wmi-arrival U:`） | `判为噪声…不触发扫描`，无 spawn，心跳 `lastEvent` 为空 |
| B 负对照（+`--no-phantom-filter`） | `安排扫描` + `[spawn] U:` + 心跳 `Arrival U: (wmi)` —— 用例可证伪 |
| C 本地盘（`--simulate-arrival E:`） | `安排扫描` + `[spawn] E:`，第二次到达被 60s 去抖拦住 |
| D 移除配对（`--simulate-removal U:` + WMI 到达） | `安排扫描` + `[spawn] U:` —— 网络卷没有被修死 |
## 2026-11-16 02:25-03:30 C: 三件套修正（超时透传 / 续跑解禁 / 完成判据带结构版本）

| 时间 | 项 | 动作 | 文件 | 变化 |
| --- | --- | --- | --- | --- |
| 02:40 | ① 超时 | `DaemonOptions.QueryTimeoutMs = 30000`，`TrySpawnChild` 显式透传 `--timeout`；`--timeout` 是否显式给出由 `Args.TimeoutExplicit` 记录 | `src\Daemon.cs`、`src\Args.cs`、`src\Program.cs` | +22 / −1 |
| 02:50 | ② 续跑 | spawn 条件去掉 `st.Engine == "direct"` 限制，partial/interrupted/running 一律带 `--resume`；子树只在直枚举且状态记录了子树时携带 | `src\Daemon.cs` | +12 / −9 |
| 03:00 | ③ 结构 | `ScanStateFile` 新增 `schemaVersion`（当前 = 2）与 `finishedAt`；`Save()` 增加硬断言（schema>=2 且 complete 无 finishedAt → WARN + 降级 partial） | `src\ScanState.cs` | +48 |
| 03:05 | ③ 收养 | 新增 `LoadAndAdopt`：旧结构（无 schemaVersion）的 complete 状态补写 `finishedAt = updatedAt` 并升级到当前结构，**照常判完成、不触发重扫** | `src\ScanState.cs`、`src\Daemon.cs` | +34 |
| 03:10 | ③ 判据 | 守护跳过条件改为「complete **且** 有 finishedAt **且** 指纹一致」；缺 finishedAt 的记 WARN 并重扫；原因文案区分 `complete-without-finishedAt` 与 `fingerprint changed` | `src\Daemon.cs` | +14 / −4 |
| 03:15 | ③ 收尾 | 直枚举扫描收尾时按终态写/清 `finishedAt` | `src\ScanTask.cs` | +5 |
| 03:18 | 顺带 | `--max-entries` 对 Everything 引擎生效（此前只对直枚举生效，小样本用例实际扫整卷） | `src\Program.cs` | +11 |
| 03:20 | 用例 | `--selftest` 新增 [STATEGUARD] 三例（schema2 无 finishedAt→partial / schema2 有→complete / legacy→收养） | `src\Program.cs` | +52 |
| 03:28 | 文档 | DESIGN 新增第二十五节 | `DESIGN.md` | 约 +4.5 KB |

### 红绿对照（旧 build = `tmp\red.exe`，新 build = `bin\FastDiskInfo.exe`）

| 场景 | 旧 build | 新 build |
| --- | --- | --- |
| 守护 spawn 参数 | `--once "E:" --out ... --fingerprint "v2\|Removable\|\|exFAT\|127831900160\|87654321"`（无 `--timeout`） | 同上 + `--timeout "30000"` |
| Everything 卷续跑 | `--once "C:" --out ... --fingerprint ...`（无 `--resume`） | 同上 + `--timeout "30000" --resume` |
| legacy 状态（complete、无 schemaVersion） | `[startup] E: 已完成且卷指纹未变，跳过`（碰巧正确） | `[state] 旧结构状态按「legacy 合法完成」收养，补写 finishedAt，不重扫` + 跳过（**显式保证不重扫**） |
| schema2 坏状态（complete、无 finishedAt） | `已完成且卷指纹未变，跳过`（**错误行为**） | `[WARN] 状态写着 complete 但没有 finishedAt，视为未完成，将重新扫描` + 排队 |
| `--selftest` STATEGUARD | 不适用（没有该字段） | 三例全 OK，EXIT=0 |

### 未实测（如实标注）

`--timeout` 是否真能救回 2026-11-12 那个 offset=440000 的超时，需要一次 C: 全量扫描才能验证；本轮按分工不跑 C: 全量扫描（由协调方执行）。
## 2026-11-16 04:30-05:00 修「complete 被自己的断言拒了」（自反型缺陷）

真机实测暴露：C: 全量续跑成功（清单 2,495,349 行、exit=0、渲染 5,002 篇），但收尾写状态时 `finishedAt` 为空，
新加的硬断言把它降级成 `partial` + `lastError=complete rejected: no finishedAt recorded`，于是下次守护重启会再全量重扫 20 分钟。

**根因（两处叠加）**

| # | 位置 | 问题 |
| --- | --- | --- |
| 1 | `src\Program.cs` `WriteEverythingState` | 上一轮给这里加 `st.FinishedAt = complete ? ... : ""` 的文本替换**静默未命中**（未校验返回值），实际从未写入 finishingAt。Everything 引擎是唯一走这条收尾路径的引擎，因此「续跑跑完」这条真实路径上永远是空 |
| 2 | `src\ScanState.cs` `Save()` | 断言条件用的是实例上的 `SchemaVersion`；新建状态默认 0 → 断言被跳过 → 「complete 且无 finishedAt」在**首次写出**时仍能落盘（红用例抓到的第二个漏洞） |

**修法**

- `WriteEverythingState`：在 `Save` 之前显式 `st.FinishedAt = complete ? ScanStateFile.NowUtcIso() : string.Empty;`（只由本次判定决定，不从旧文件继承）
- `Save()`：断言不再看实例上的 `SchemaVersion`，一律按「即将写出的当前结构」强制；legacy 收养路径已在 `LoadAndAdopt` 里补写时间，不会被误伤
- **断言保持不放宽**（它抓到的是真问题）

**新增常驻用例 `[EVERYTHINGSTATE]`**：直接调用真实的 `WriteEverythingState(drive, ..., complete: true)`，断言落盘的 state 必须是 `complete` 且 `finishedAt` 非空、`schemaVersion>=2`。这条覆盖的正是「Everything 引擎收尾」这条真实路径——上一轮三组红绿都没覆盖它。

**红绿**

| 版本 | 结果 |
| --- | --- |
| 修复前（`tmp\pre-fix.exe`，测试已加、修复缺位） | `everything-terminal-complete -> scanState=complete finishedAt= lastError='' FAIL`，`--selftest` EXIT=1 |
| 修复后（`tmp\FastDiskInfo.new3.exe`） | `everything-terminal-complete -> scanState=complete finishedAt=2026-11-15T20:29:45Z lastError='' OK`，EXIT=0，四条用例（STATEGUARD 三例 + EVERYTHINGSTATE 一例）全过 |

**CLI 路径复核**（`--once C: --resume`，用小样本上限跑，不动真实卷）
```
run1 --max-entries 2500 -> state=partial finishedAt="" lastError="truncated at offset 8000 of 2500379"   （截断就是 partial，空值正确）
run2 --resume --max-entries 5000 -> 日志 `everything 续跑，从 offset=8000 继续`，清单 8000 -> 16000 行，state 仍为 partial
```
## 2026-11-19 12:10-12:40 修「空 NTFS 卷建不出索引」（保护目录跳过 + 错误率最小样本门）

| 时间 | 项 | 动作 | 文件 | 变化 |
| --- | --- | --- | --- | --- |
| 12:15 | 新增 | `ScanPolicy.IsKnownProtectedDir` / `IsErrorRateTooHigh` 两个纯函数（保护目录精确匹配；错误率规则要求 dirsDone>=20） | `src\ScanPolicy.cs`（新建） | +80 行 |
| 12:20 | 计数 | `ScanCounters.SystemSkippedDirs` + 状态文件 `systemSkippedDirs` 持久化 | `src\ScanState.cs` | +6 |
| 12:25 | 扫描 | 枚举失败且 err==5 且命中保护目录 → 记跳过、不计 ErrorDirs；其余拒绝访问行为不变 | `src\ScanTask.cs` | +18 |
| 12:28 | 规则 | 错误率判定改走 `ScanPolicy.IsErrorRateTooHigh`（带最小样本门） | `src\ScanTask.cs` | +3 / −1 |
| 12:30 | 用例 | `--selftest` 新增 `[ERRORRATE]`（保护目录表 + 空盘 + 小样本 + 真高错误率 + 低错误率） | `src\Program.cs` | +62 |
| 12:35 | 修正 | 叶子名提取补 `TrimEnd('\\','/')`——自测抓到 `K:\X\` 会取成空串 | `src\ScanPolicy.cs` | +3 |
| 12:38 | 文档 | DESIGN 第二十六节 / CHANGELOG 本小节 / README 说明 | `DESIGN.md`、`CHANGELOG.md`、`README.md` | — |

### 红绿对照

| 场景 | 旧实现 | 新实现 |
| --- | --- | --- |
| `--selftest [ERRORRATE]` | 9 problems（`IsErrorRateTooHigh(1,2)=True` 误判、保护目录全 false） | 5 组全 OK，EXIT=0 |
| 真机真目录 `C:\System Volume Information` | `errorDirs=1` → `枚举错误过多（1/1）` → `interrupted` | `errorDirs=0`、`systemSkippedDirs=1` → `partial`（仅因 0 条目），无「错误过多」 |
| 空盘算术（dirsDone=2） | 判 interrupted | 判 complete（规则因样本不足不启用） |
## 2026-11-21 17:00-17:40 修 U: 网盘指纹循环（容量字段为 0 视为未知）

| 时间 | 项 | 动作 | 文件 | 变化 |
| --- | --- | --- | --- | --- |
| 17:10 | 纯函数 | 新增 `ScanPolicy.FingerprintEqual`：任一侧容量为 0 → 该字段不参与比较；其余字段仍须一致；两侧非 0 且不同仍判不等 | `src\ScanPolicy.cs` | +60 行 |
| 17:20 | 接线 | `Daemon.cs` 启动跳过判定改用该函数 | `src\Daemon.cs` | +6 / −1 |
| 17:22 | 接线 | `ScanTask.cs` 续跑拒绝判定改用该函数 | `src\ScanTask.cs` | +4 / −1 |
| 17:25 | 用例 | `--selftest` 新增 `[FINGERPRINT]` 8 组表驱动用例 | `src\Program.cs` | +83 |
| 17:35 | 文档 | DESIGN 第二十七节 / README 指纹说明 / 本小节 | `DESIGN.md`、`README.md`、`CHANGELOG.md` | — |

### 红绿

| 用例 | 旧实现 | 新实现 |
| --- | --- | --- |
| `0` vs 真实容量 | False（红） | True |
| 真实容量 vs `0` | False（红） | True |
| 可移动盘 `\|0\|` vs 真实容量 | False（红） | True |
| 两侧都 0 / 完全相同 / 两侧非 0 且不同 / 序列号不同 / 类型卷标格式不同 / 垃圾串 | 符合预期 | 符合预期 |
| 合计 | 2 problems，EXIT=1 | 8 组全 OK，EXIT=0 |

守护启动路径另做行为对照：旧版 `需要扫描（fingerprint changed）` 并起子进程，新版 `已完成且卷指纹未变，跳过`。
## 2026-11-22 15:40-16:40 新增 --max-age-hours（固定盘 / 可移动盘定期刷新）

| 时间 | 项 | 动作 | 文件 | 变化 |
| --- | --- | --- | --- | --- |
| 15:50 | 纯函数 | `ScanPolicy.IsScanDueForAge` / `IsScanDueForAgeIso` / `TryGetScanAgeHours` / `IsAgeRefreshScope` | `src\ScanPolicy.cs` | +70 行 |
| 16:00 | 参数 | `--max-age-hours <N>`（0..8760，默认 0=禁用）+ 帮助文本 + `Options.MaxAgeHours` | `src\Args.cs` | +18 行 |
| 16:10 | 守护 | `DaemonOptions.MaxAgeHours/MaxAgeCheckSecs`、启动判定分支、`AgeRefreshPass()` 每小时检查、离线卷汇总 | `src\Daemon.cs` | +105 行 |
| 16:12 | 接线 | 把选项交给守护 | `src\Program.cs` | +4 行 |
| 16:20 | 用例 | `--selftest` 新增 `[MAXAGE]` 7 组表驱动 | `src\Program.cs` | +78 行 |
| 16:30 | 文档 | DESIGN 第二十八节 / README 参数表 / 本小节 | `DESIGN.md`、`README.md`、`CHANGELOG.md` | — |

### 红绿

| 场景 | 旧 | 新 |
| --- | --- | --- |
| `[MAXAGE]` 表驱动 | 边界与 ISO 路径 FAIL（`360=False`、`iso-path -> False`），2 problems，EXIT=1 | 7 组全 OK，EXIT=0 |
| 旧二进制收到 `--max-age-hours` | `参数错误：无法识别的参数`，EXIT=64 | 正常解析 |
| 守护启动（E: 状态 20 天前、指纹一致） | 跳过 | `需要扫描（距上次扫描 20.0 天，超过阈值 15.0 天）` 并入队 |
| 守护启动（不加参数 / 阈值 1000） | 跳过 | 跳过（行为不变） |
| 5 个离线盘（G/H/I/J/K 状态 30 天前） | 不适用 | `到期 0 个卷，纳入范围但当前不在线 5 个`，spawn 行数 = 0 |

## 2026-11-22 18:20-19:40 常驻盘配置地基（config.json + 首次运行判定 + 定期刷新收窄）

| 时间 | 项 | 动作 | 文件 | 变化 |
| --- | --- | --- | --- | --- |
| 18:30 | 新文件 | `PersistentVolume` / `VolumeConfig` / `ConfigStore`（Load/Save/DefaultPath/HandleFirstRun/Describe + 手写 JSON 解析与原子写） | `src\Config.cs`（新建） | +470 行 |
| 19:00 | 参数 | `--config [路径]`（不带值 = 只读打印配置并退出）+ `RunMode.PrintConfig` + 帮助 | `src\Args.cs` | +26 行 |
| 19:10 | 守护 | 加载配置并打印清单、首次运行处理、`IsAgeRefreshCandidate` 加常驻闸门、汇总日志带常驻数 | `src\Daemon.cs` | +40 行 |
| 19:20 | 程序 | `RunPrintConfig()` 与分发接线 | `src\Program.cs` | +20 行 |
| 19:25 | 用例 | `--selftest` 新增 `[CONFIG]` 7 组（含损坏配置与原子写） | `src\Program.cs` | +130 行 |
| 19:35 | 文档 | DESIGN 第二十九节 / README 参数与 config.json 说明 / 本小节 | `DESIGN.md`、`README.md`、`CHANGELOG.md` | — |

### 红绿

| 场景 | 旧 | 新 |
| --- | --- | --- |
| `[CONFIG]` 7 组 | 不适用（旧版无该功能） | 全 OK，EXIT=0 |
| 非常驻的超龄盘（E: 20 天，配置勾的是 DEADBEEF） | `需要扫描（距上次扫描 20.0 天…）` + 起子进程 | `已完成且卷指纹未变，跳过` |
| 常驻的超龄盘（配置勾了 E:） | 重扫 | 重扫（行为保留） |
| 无配置文件 + 守护（非交互） | 无此概念 | 自动写 `{"version":1,"persistentVolumes":[]}` 并继续 |

