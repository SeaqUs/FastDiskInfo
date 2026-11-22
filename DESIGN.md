# FastDiskInfo 设计文档 / Design Document

版本 0.1（第一阶段产物，待管理员 review）
日期 2026-11-10
作者 FastDiskInfo 执行会话 session-27c6f586-3824-4b6b-9a51-aea779288490
状态 设计待评审，未开始实现

---

## 一、需求与硬约束

管理员原话目标：开发一个随系统常驻的程序，每次有新存储设备接入（含网盘）时，对该设备建立「快照式索引」，包含盘内所有文件的大小、建立日期、名称、格式等信息；系统启动时扫描一次，之后常驻静默，只在新设备接入时扫描该设备。索引不含文件内容，只含概览。索引以 Markdown 形式存在 `C:\FastDiskInfo\` 下，每个盘一个文件。

已拍板的三项决策（不作二次讨论）：
1. 扫描引擎内嵌 Everything 1.5 SDK（以实测为准）。
2. 网盘要全量枚举，必须支持进度输出、可中断续跑、失败重试，不阻塞主守护。
3. 输出结构：每盘一个总索引 md；按目录分文件夹存明细 md，深度不超过 5 层；第 6 层及更深全部写入第 5 层 md；必须生成 Obsidian 双链；处理双链名冲突与非法字符；总索引给出映射表。

不可违反的本机铁律（来自 AGENTS.md 与派发要求）：
- 进程由 `C:\DeepSeekHarness\start-all-services.ps1` 托管常驻；不注册 Windows 服务、不建计划任务、不进启动文件夹。
- 代码注释中英双语、换行不空行；全部文件不得包含 emoji；文本一律 UTF-8。
- 现有文档、配置、他人文件一律先备份再改。

---

## 二、环境实测事实（2026-11-10 09:00-10:30 全部实测，非记忆）

| 项目 | 实测结果 | 影响 |
| --- | --- | --- |
| Everything 版本 | `1.5.0.1424b` x64，进程 pid 34620（会话 1），另 pid 29216 为服务（会话 0） | 与派发描述一致 |
| Everything 目录内容 | `C:\Program Files\Everything` 下只有 `Everything.exe` / `Everything.ini` / `Everything.lng`，**没有任何 DLL** | 「内嵌 SDK」前置条件原本不成立 |
| SDK 来源 | 官方 `https://www.voidtools.com/Everything-SDK.zip`（238231 字节）可下载，内含 `Everything64.dll`、`Everything.h`、`ipc\everything_ipc.h` | 已下载到项目 `tmp/sdk` 并取出权威头文件 |
| 命名管道 IPC | `\\.\pipe\Everything IPC`、`...\Everything IPC Session 1`、`\\.\pipe\Everything Service` 三条全部 `Access denied` | 本会话沙箱禁命名管道；DLL 方案在会话内无法验证（部署环境另说） |
| 窗口消息 IPC | 类名 `EVERYTHING_TASKBAR_NOTIFICATION` 可 `FindWindow` 到（hwnd 0x280FC2）；`SendMessage(WM_COPYDATA, dwData=18)` 返回 1 且收到完整回复 | **不走 DLL、不走管道也能查**（关键发现） |
| QUERY2W 协议 | 按 `everything_ipc.h`：`EVERYTHING_IPC_COPYDATA_QUERY2W=18`，请求 7 个 DWORD + 宽字符搜索串；回复 `LIST2` 头 20 字节 + 每项 8 字节（flags、data_offset），数据区逐字段为「DWORD 长度 + 文本 + 2 字节 0」/ LARGE_INTEGER / FILETIME | 可一次拿到 名称、全路径、大小、建立日期、扩展名 |
| Everything 索引规模 | `C:` MATCHPATH 得 totitems = **2382736**；`ext:cs` 得 210 条；`IS_DB_LOADED=1`；`IS_NTFS_DRIVE_INDEXED(C:)=1` | C 盘走 Everything 引擎可行 |
| 网盘是否被索引 | `U:` 与 `U:\` 的 QUERY2W 得 totitems = **0** | **网盘未被 Everything 索引，必须直枚举兜底** |
| 驱动器具状 | `C:` Fixed / NTFS / 455.3GB；`E:` Removable / exFAT / 119.1GB；`U:` **Network / CloudFS / 卷标 P123 / 24480GB 容量、23097GB 可用**（CloudDrive+WinFsp 挂载）；`D:`、`Y:`、`Z:` 均不存在 | 派发文书里的 Y: 已不存在，网盘现为 U:；盘符不可写死 |
| .NET 工具链 | `dotnet --version` 失败（未装 .NET SDK）；`C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe` 可用，已实测编译 4 个探针程序与运行 | 走 csc + .NET Framework 4.x，零第三方依赖 |
| 沙箱写入边界 | 写 `C:\FastDiskInfo\` 与 `C:\DeepSeekHarness\WorkLog\` 均 `Access denied`；写项目工作区正常 | 本轮无法产出索引样例与 WorkLog 留痕；实现阶段须在部署环境验证 |
| 工作区初始化 | 目录原本不存在，已创建；`init-rewind-workspace.ps1` 报「已在 Git 仓库内（父仓库 C:\deepseekHarness_projects）」，快照 4 文件 / 0.02MB，未提权 | 回退可用 |

---

## 三、联网调研结论（管理员要求先搜）

检索关键词与命中：
- `Everything SDK file index markdown export` / `Everything 1.5 network drive index API`
- `disk inventory markdown snapshot tool`
- `Win32_VolumeChangeEvent C# new volume detect`

命中与结论：

1. **Everything 官方 SDK**（[SDK 页](https://www.voidtools.com/support/everything/sdk/)、[IPC 页](https://www.voidtools.com/support/everything/sdk/ipc/)）：SDK 本质是 IPC 包装，提供 DLL/lib 接口，也明确支持用 WM_COPYDATA 做 IPC。官方另有 [C# 示例](https://www.voidtools.com/support/everything/sdk/csharp/)、[C 示例](https://www.voidtools.com/support/everything/sdk/ipc_c_example/)、第三方 CLI [dipique/everythingio](https://github.com/dipique/everythingio)。
   - 能直接用：协议规范与结构体定义（已取得 `Everything.h` / `everything_ipc.h`）。
   - 不能直接用：SDK DLL 依赖命名管道 IPC，在本机被沙箱禁用；且 Everything 官方未提供「导出 Markdown 索引」的任何接口。
2. **Everything Server / ETP / HTTP Server**（[Everything Server](https://www.voidtools.com/en-us/support/everything/everything_server/)、[HTTP Server](https://www.voidtools.com/support/everything/http/)）：可作为网络访问通道，但需要改 Everything 配置并重启 Everything，属于改动用户既有软件状态，且仍然只覆盖 Everything 已索引的卷（网盘照样索引不到）。结论：**不作为主路径**，仅在窗口消息通道不可用时作为备选。
3. **磁盘清单类现成工具**：检索到的同类多为「系统信息 Markdown 报告」类小工具（如 ls-system-info 一类技能/脚本），产出的是 CPU/内存/磁盘容量等汇总，不含逐文件快照；商业/开源磁盘清单工具（TreeSize、WizTree、du 类）导出的是 CSV/HTML/TXT，且无 Obsidian 双链、无 5 层目录笔记拆分、无网盘全量兜底。
   - 能借鉴设计：目录聚合策略（按目录汇总条目数与体积）、体积单位与摘要表结构。
4. **卷接入检测**：`Win32_VolumeChangeEvent`（WMI 事件，EventType 2=Arrival、3=Removal）是标准做法（[StackOverflow 讨论](https://stackoverflow.com/feeds/question/8188876)）；另有 `RegisterDeviceNotification`（WM_DEVICECHANGE，DBT_DEVICEARRIVAL）可用。两者都不覆盖「网络盘映射新建」，需轮询 `DriveInfo.GetDrives()` 兜底。

**为什么仍需自研**：管理员的四条硬要求在现成方案里没有交集——① 常驻静默、只在设备接入时扫；② 输出到固定目录 `C:\FastDiskInfo\` 且为 Markdown；③ 每盘一个总索引 + 按目录 5 层拆分 + 第 6 层并入第 5 层；④ Obsidian 双链关系图。任何现成工具都不产出这套结构与语义，改造别人的导出器比自己实现（约 3000-4000 行 C#）风险更高。

---

## 四、进程形态与部署

- 单一可执行文件 `FastDiskInfo.exe`（C# / .NET Framework 4.x / `csc.exe` 编译 / 零第三方依赖）。
- 两种运行模式，同一 exe：
  - `FastDiskInfo.exe`（无参）：常驻守护（device watcher + 任务调度 + 落盘），无窗口、无托盘。
  - `FastDiskInfo.exe --scan-volume <卷标识>`：单卷扫描子进程（可被中断、可续跑）。
- 守护只负责：检测设备变化 → 排队 → 拉起扫描子进程 → 监控进度 → 汇总写总索引。**重活全部在子进程**，守护被杀死或重启不影响已完成的扫描结果。
- 部署与托管：由 `C:\DeepSeekHarness\start-all-services.ps1` 增加 `Start-FastDiskInfo` 段落拉起（掉线重拉）；**不注册服务、不建计划任务、不写启动文件夹**。
- 日志：`<输出根>\_logs\`（UTF-8，按天滚动，保留 14 天）。输出根默认 `C:\FastDiskInfo\`，本机实际部署口径见第二十二节。
- 单实例：命名互斥体（`Global\FastDiskInfo.Daemon`）；子进程用每个卷各自的互斥体防并发重复扫描。

---

## 五、设备检测

1. 主通道：WMI `ManagementEventWatcher`，`SELECT * FROM Win32_VolumeChangeEvent`，EventType 2（接入）/ 3（移除）。
2. 兜底通道：30 秒间隔轮询 `DriveInfo.GetDrives()` 与内存集合求差（覆盖网络映射盘新建/断开，以及 WMI 不可用的情况，例如权限不足）。
3. 启动时：等待 60 秒（等 CloudDrive 等虚拟盘完成挂载）→ 枚举当前全部可用卷 → 与状态目录 `_state\volumes.json` 比对，发现新卷或卷序列号变化即排队扫描。
4. 卷标识（volume id）：固定盘用「盘符 + 卷序列号」，网络盘用「盘符 + 卷标 + 文件系统」；卷标识用于索引目录名与状态文件命名，保证同一物理盘换盘符后仍能对应上。

---

## 六、扫描引擎决策树

对每个待扫卷，按顺序判定：

1. **Everything 试查询**：`FindWindow("EVERYTHING_TASKBAR_NOTIFICATION")` 成功 → 发 `QUERY2W`（`<盘符>:` + `MATCHPATH`，`max_results=1`）。
   - `totitems > 0` 且返回条目的全路径确实以 `<盘符>:\` 开头 → 判定「该卷被 Everything 索引」，使用 **Everything 引擎**。
   - `totitems == 0` 或没有回复 → 判定「未被索引」，跳到 3。
2. **Everything 引擎**：按 `SORT_NAME_ASCENDING`（官方说明此排序零性能损耗）分页拉取，每页 `max_results=65536`，`offset` 递增，直到取满 `totitems`；请求字段 `NAME|FULL_PATH|SIZE|DATE_CREATED|EXTENSION|ATTRIBUTES`。
3. **直枚举引擎**（兜底，用于网盘 / 未索引卷）：`FindFirstFileExW` 包装（`Directory.EnumerateFileSystemEntries` 为等价托管实现，内部走同一 API），DFS 遍历，只取 `WIN32_FIND_DATA` 里的 `nFileSizeHigh/Low`、`ftCreationTime`、`cFileName`、`dwFileAttributes`，不打开任何文件句柄读取内容。
4. **会话内不可验证项（如实标注）**：SDK DLL 路径（`Everything64.dll` + 命名管道）在本会话沙箱被禁，无法在本轮实测；如管理员坚持走 DLL，需在部署环境验证。

引擎选择结果记录进状态文件（`engine: everything | enum`），供总索引展示与排障。

---

## 七、网盘全量枚举（可恢复任务）

设计要点（对应管理员「不能卡死主守护」的要求）：

- **任务化**：单卷扫描是一个持久化任务，状态文件 `_state\<volumeId>.json`：
  `{volumeId, root, engine, scanState: running|complete|partial|interrupted|failed, startedAt, updatedAt, scannedFiles, scannedDirs, scannedBytes, cursor, errorCount}`。
- **断点续跑**：遍历栈持久化到 `_state\<volumeId>.queue.jsonl`（追加写，每 5000 个目录或每 10 秒 flush 一次，含已出栈目录的 `done` 标记）；子进程被杀死后，下次启动读回栈并从断点继续，`scanState=interrupted` 只在「进程非正常退出」时出现。
- **进度输出**：子进程每 10 秒向守护输出一行进度（已扫条目数、已扫目录数、当前路径、耗时、速率），守护写入日志并在索引文件的 `scanState` 段落里更新；同时每 5 分钟原子替换一次总索引（先写 `.tmp` 再 `File.Replace`），保证即使中断也有可用快照。
- **失败重试**：单个目录枚举异常（`ERROR_ACCESS_DENIED` / `ERROR_NO_MORE_FILES` / 网络超时）不计为致命，累计到 `errorCount` 并记入 `_logs`，继续遍历其余目录；连续 50 次异常或 5 分钟内零进展 → 判定该卷本轮 `partial` 并退出，等待下一轮。
- **限速与让路**：可配置 `maxEntriesPerSecond`（默认 0=不限）与 `niceDelayMs`（默认 0）；网盘建议 20000/s 上限，避免把 CloudDrive 打到超时。
- **并发**：同一时间只允许 1 个卷在扫（`maxConcurrentScans=1`），其余排队；守护本身只做轻量循环，扫描期间 CPU 占用应接近 0。
- **实测数据**：U: 直接枚举速率实测见第八节末尾（后台任务结果）。

---

## 八、Markdown 输出布局与双链规则

### 8.1 目录结构

```
<输出根>\（默认 C:\FastDiskInfo\，本机实际 C:\DeepSeekHarness\FastDiskInfo\index\）
├── _全部存储设备.md                     所有卷的总入口（总索引的索引）
├── C_OS\                                盘目录：<盘符>_<卷标>
│   ├── C_OS_index.md                    该盘总索引
│   ├── L1_Users.md                      第 1 层目录笔记
│   ├── L2_Users_王嘉乐.md                第 2 层
│   ├── L3_...md
│   └── ...
├── U_P123\
│   ├── U_P123_index.md
│   └── L1_....md
├── _state\                              扫描状态与断点（非笔记）
└── _logs\                               运行日志
```

- 卷标为空或含非法字符时，用盘符 + 简短文件系统名（如 `E_exFAT`）。
- 笔记文件名 = `<层级前缀>_<目录 slug>`；层级前缀 `L1`..`L5` 保证全库唯一，同时天然表达深度。

### 8.2 五层规则

- 第 1 层 = 盘根下的直接子目录；第 5 层 = 第 5 级目录。
- 第 1-4 层笔记：写「本目录直接包含的文件条目 + 子目录双链」。
- 第 5 层笔记：写「本目录直接包含的文件条目 + 所有更深层（第 6 层及以下）子孙目录的二级标题段落，其下逐层列出文件条目」。深层段落的标题形如 `## 深层：docs/api/v2/`。
- 盘根直接包含的文件写在总索引的「根目录文件」段落（不单独建 L0 笔记）。

### 8.3 双链

- 总索引 → 该盘所有层级笔记：`[[L1_Users]]`、`[[L2_Users_王嘉乐]]`……（同时给出映射表，见 8.4）
- 父笔记 → 子笔记：子目录段落用 `[[L2_Users_王嘉乐]]`。
- 子笔记 → 父笔记：笔记顶部固定一行 `上级：[[L1_Users]]`（盘根层写 `上级：[[C_OS_index]]`），保证 backlinks 双向成立。
- 文件条目 → 所属文件夹笔记：每条文件行尾带 `· 归属 [[L3_Users_王嘉乐_Docs]]`；对于深层文件，归属即第 5 层笔记自身。
- 全部使用 Obsidian 简洁格式 `[[笔记名]]`（不带路径、不带 `.md`），因为笔记名在库里唯一（层级前缀保证）。
- 需要禁用「文件名含 # 或 | 导致解析成标题/别名」的情况：见 8.4 字符清洗。

### 8.4 命名、非法字符与冲突

- 非法字符集：`[ ] # | ^ : * ? " < > \ /` 以及控制字符 → 统一替换为 `_`。
- 其他规则：连续 `_` 折叠为一个；首尾 `_` 去掉；名字长度截断到 48 字符；保留原始名映射。
- 冲突处理：即使清洗后同名（不同目录、同层级同名的兄弟），追加 4 位稳定哈希（对「卷标识 + 完整相对路径」做 FNV-1a 32 位，取十六进制），形如 `L3_Users_王嘉乐_1a2b`。
- 每个笔记正文固定头部：
  - `原始路径：U:\Users\王嘉乐（含特殊字符时原样保留）`
  - 这样即使文件名被清洗也能对回真实路径。
- 总索引必须给出**映射表**：`笔记名 → 原始路径`（表格形式，按层级分组）。

### 8.5 笔记内容格式（示例）

```markdown
# Users
上级：[[C_OS_index]]

原始路径：`C:\Users`
扫描引擎：everything
本目录：文件 12 个 / 子目录 6 个

## 子目录

- [[L2_Users_Public]]  （文件 120 个，合计 1.2 GB）
- [[L2_Users_王嘉乐]]  （文件 48000 个，合计 210 GB）

## 文件

| 名称 | 大小 | 建立日期 | 格式 | 归属 |
| --- | --- | --- | --- | --- |
| desktop.ini | 402 B | 2025-03-01 12:31:09 | ini | [[L1_Users]] |
```

- 大小：人类可读（B/KB/MB/GB/TB，1 位小数）+ 精确字节数写在括号里，便于检索。
- 建立日期：本地时间 `yyyy-MM-dd HH:mm:ss`；取不到时写 `未知`。
- 格式：扩展名（小写，无扩展名写 `无`）。
- 表格行数超过 2000 行的笔记，改为「分段表格 + 每段 2000 行」并在笔记顶部生成段落目录（Obsidian 可折叠）。

---

## 九、增量与续跑策略

- 每次扫描都是**全量快照**（管理员要求「快照式索引」），但落盘是增量的：每完成一个目录笔记就写一次；总索引最后统一重写。
- 卷未变化（同 volumeId 且 `lastScanEnd` 之后的卷事件未触发）时不重复扫描；手动触发参数 `--force`。
- 中断恢复：`--scan-volume <id> --resume` 读队列文件续跑；若队列文件与卷根不一致（卷换了盘）则丢弃队列重来。
- 保留历史：每卷保留最近 3 次快照的摘要（条目数/总体积/耗时）在总索引的「历史」段落，明细不保留。

---

## 十、错误与降级

| 场景 | 处理 |
| --- | --- |
| Everything 未运行 | 全部卷走直枚举；日志记一条 `everything-unavailable` |
| Everything DB 未加载完 | 等待最多 120 秒，仍不可用则直枚举 |
| QUERY2W 无回复 / 返回错误 | 该卷降级直枚举，并记录 `engine-fallback` |
| 卷在扫描中断开 | 子进程捕获 IO 异常，`scanState=partial`，索引保留已扫部分并标注 |
| 单目录拒绝访问 | 记 `errorCount`，跳过该目录，笔记里标注 `（无法枚举：拒绝访问）` |
| 磁盘满 / 写入失败 | 守护写 `_logs` 并停止写新笔记，保留旧索引；不删除任何既有索引 |
| 索引目录不存在 | 启动时在输出根下自动创建 `_state`、`_logs`（输出根默认 `C:\FastDiskInfo\`，本机口径见第二十二节） |

---

## 十一、需要管理员拍板的三个岔路（阻塞项）

**A. Everything 引擎走哪条通道**
实测：SDK DLL 未安装，且命名管道在本会话沙箱被禁；但**窗口消息通道（WM_COPYDATA QUERY2W）可用**，已实测拿到名称/全路径/大小/建立日期。
建议：**不引入 SDK DLL**，自实现 QUERY2W 客户端（零依赖、无管道、部署零风险）。
备选：把 SDK 的 `Everything64.dll` 随程序分发，走 DLL 接口（需要 IPC 管道，只能在部署环境验证）。

**B. C 盘 238 万条目如何在 Markdown 里落地**
严格全量会产生极大文本（2.38M 行表格，粗估 400-600MB）。需要一个边界：
- 方案 1（建议）：文件条目全量保留，但每个笔记超过 20000 行时分段；总量不设上限，接受体积。
- 方案 2：单卷总体上限（例如 200 万条），超出部分只统计不列明细，索引里标注 `partial(limit)`。
- 方案 3：只对「非系统盘 + 网盘」全量，C 盘按目录聚合（不含逐文件明细）。
这是需求边界问题，必须由管理员定，不自行降级。

**C. 网盘 U: 全量枚举的现实代价**
U: 容量 24TB（已用约 1.4TB），CloudFS 虚拟文件系统。实测枚举速率见下（若单盘超过 2 小时），需要确认：
- 是否接受「首次全量跑几个小时、期间索引标 `partial` 逐渐补全」；
- 是否需要限速（默认不限速）；
- 扫描窗口是否限定在谷时（12:00-14:00 / 18:00 后）执行。

**实测数据（U: 直枚举速率）**：从 `U:\` 起深度优先枚举，30000 条上限，实测 **31169 条 / 3858 个目录 / 0 错误 / 286.8 秒 = 109 条每秒**（单线程 `Directory.EnumerateFileSystemEntries`）。

由此推算：若 U: 全盘 30 万条 → 约 46 分钟；100 万条 → 约 2.5 小时；速率瓶颈来自 CloudDrive 每次目录枚举的往返延迟，而非本地 CPU。阶段二可评估两种提速：① 多线程并行枚举顶层子树（预估 2-4 倍，但可能被 CloudDrive 串行化）；② 改用 `FindFirstFileExW` + `FindExInfoBasic`（跳过 8.3 短名解析，通常有可观提升）。无论用哪种，`109 条/秒` 这个量级已经足以证明「必须可中断续跑 + 进度输出」不是过度设计。

---

## 十二、阶段二实现拆分与估算（12:00 后谷时执行）

| 步骤 | 内容 | 预估 | 验收标准 |
| --- | --- | --- | --- |
| 1 | 骨架：单实例互斥、日志、配置加载、状态目录 | 30 分钟 | `--version`/`--selftest` 可跑，日志落盘 |
| 2 | Everything 客户端（QUERY2W + LIST2 解析 + 分页） | 60 分钟 | 对 C: 拉满 238 万条目计数一致 |
| 3 | 直枚举引擎（FindFirstFileExW + 队列持久化 + 断点） | 90 分钟 | 杀进程后 `--resume` 续跑，计数不重不漏 |
| 4 | 卷探测决策树 + 双引擎切换 | 45 分钟 | U: 自动判定 enum，C: 自动判定 everything |
| 5 | Markdown 渲染（命名清洗、5 层规则、双链、映射表） | 90 分钟 | 抽样 3 个目录，Obsidian 打开 backlinks 成立 |
| 6 | 守护：WMI 事件 + 轮询兜底 + 子进程监控 | 60 分钟 | 插拔 U 盘触发扫描；杀子进程守护继续运行 |
| 7 | 自测与验收（含 embed 到 start-all-services.ps1） | 60 分钟 | 全流程跑通 + 修改清单留痕 |

合计约 7 小时，拆成 7 个可独立验收的小任务，按谷时窗口分批执行。

---

## 十三、本轮已产出与未完成

已产出：
- 环境实测结论（第二节，全部为本轮实测）。
- 联网调研结论（第三节）。
- 本设计文档。
- 探针程序：`probe/EverythingProbe.cs`（窗口/管道/DLL 可达性）、`probe/WmProbe.cs`（首版查询，布局错误已废弃）、`probe/Query2Probe.cs`（QUERY2W 可行性 + 盘规模）、`probe/HexProbe.cs`（回复布局精确判定）。

未能完成（受沙箱限制，如实记录）：
- 无法写 `C:\FastDiskInfo\`：无法产出真实索引样例。
- 无法写 `C:\DeepSeekHarness\WorkLog\`：规则 12 的留痕本轮无法执行。
- 无法验证 SDK DLL 路径（命名管道被禁）。

---

## 十四、实现期修正记录（批次 1 实测，2026-11-10 11:50 起）

管理员对三条岔路的拍板：**A = 走 QUERY2W 窗口消息（不引入 SDK DLL）**；**B = 三态模式 FULL / SUMMARY / SKIP，默认 FULL，只有黑名单降级，且黑名单只匹配目录名、绝不匹配文件名**；**C = 网盘不限速、先写 partial 再补成 complete、大扫描窗口不写死在工具里**。另加工程要求：`--out`、`--once`、项目内 `CHANGELOG.md`。

### 14.1 QUERY2W 回复字段顺序（重要，与官方头文件注释不一致）

官方 `everything_ipc.h` 的注释顺序是 NAME → PATH → FULL_PATH → **SIZE** → **EXTENSION** → TYPE_NAME → DATE_CREATED...
**Everything 1.5.0.1424 的实际实现是 EXTENSION 在 SIZE 之前**，实测三种请求位组合（0x09 / 0x3D / 0x1FD）后确认：

```
NAME → PATH → FULL_PATH → EXTENSION → SIZE → DATE_CREATED → DATE_MODIFIED → DATE_ACCESSED → ATTRIBUTES
```

- 每个字符串字段编码为：`DWORD 字符数` + `UTF-16 文本` + `2 字节 0`。
- SIZE 为 LARGE_INTEGER（8 字节，小端）；日期为 FILETIME（8 字节）。
- 一次单条请求 `0x1FD` 的回复块大小 318 字节，逐字节核对通过（SIZE=11936、ATTRIBUTES=0x20 ARCHIVE）。
- 教训：**以实测为准，不能照抄头文件注释**；解析器必须做边界校验，否则一个字段错位会读成天文数字长度。

### 14.2 分页参数的安全区间

| 每页条数 | 单页耗时 | 状态 |
| --- | --- | --- |
| 4000 | ≈2.4 s | 正常 |
| 8000 | ≈4-5 s | 正常（**已定为默认**） |
| 16000 | ≈9 s | 正常但偏慢 |
| 32768 | 14-18 s | 第 3 页起超时，不可靠 |
| 65536 | — | 首屏即超时（回复块约 3 MB） |

结论：`max_results` 的安全区间是 **4000-16000**，默认 8000。

### 14.3 吞吐与瓶颈判定

- 全量拉 C:（约 238 万条）实测吞吐在 **2100 条/秒（前 12 万条）逐步衰减到约 1400 条/秒**，整卷预计 **25-30 分钟**。
- 页大小从 4000 加到 16000，吞吐几乎不变（1669 → 1791 条/秒）→ **瓶颈不是数据传输量，而是 Everything 每次查询都重做一次检索+排序**（每个 offset 都是一次全新 query）。
- 因此后续优化方向（批次 2/3 评估）：① 用多个回复窗口并发查询不同 offset（Everything 每个窗口一次查询，窗口之间互不阻塞）；② 用更窄的搜索条件（如按目录前缀分片）替代整卷 offset 翻页；③ 直枚举引擎本来就不受此限。

### 14.4 已实现的命令行（批次 1）

`--help` / `--version` / `--selftest`（可加 `--full-count --drive C: --max-pages N`）/ `--once <盘符>` / `--daemon`（未实现，返回 3）/ 通用 `--out <目录>` / `--engine auto|everything|direct` / `--page <条数>` / `--timeout <毫秒>` / `--offpeak-only`（预留，不改行为）。

`--once` 在批次 1 只做「引擎判定 + 分页拉取 + 计数/体积统计」，Markdown 渲染在批次 3 接入。

### 14.5 B 条规则铁律（写进代码时的硬约束）

> **黑名单只匹配「目录名」，不匹配「文件名」。**

- 判定只发生在**目录节点**上；**文件节点永不因黑名单降级**。示例：`C:\Users\X\Desktop\tmp.txt` 必须正常列举，即使文件名含 `tmp`。
- 命中方式：**目录名精确匹配** 或 **已知路径前缀**；**禁止**用「全路径 contains」或「文件名 contains」判定。
- 默认 FULL，只有命中黑名单才降级；未命中一律 FULL（宁可多列，不可误伤）。
- 每条降级都要在日志留一行：`[rules] SUMMARY C:\Windows\... (rule: prefix C:\Windows)`。

---

## 十五、批次 2 实现记录（直枚举 + 续跑 + 决策树）

### 15.1 断点续跑的机制与正确性证明

机制：`_state\<卷>.queue.jsonl` 追加写 `push/done` 两类记录，`_state\<卷>.state.json` 记录计数与 `journalBytes`。**每次 flush 先写日志再原子替换状态**，两者以 `journalBytes` 对齐；续跑时把日志截断到该偏移，只回放已提交部分。
由此得到的性质：**「已提交完成」与「未提交」两个集合互斥**，未提交的目录既没进计数也没进 done 集合，续跑会且只会重走它们 —— 所以既不漏也不重复计数。

实测证明（三棵树，clean 与 kill+resume 对比）：

| 测试树 | clean | kill + resume | 结论 |
| --- | --- | --- | --- |
| 受控静态树 240 目录 / 20000 文件 | 20000 / 240 / 241 目录 | 20000 / 240 / 161+80 | 完全一致 |
| `C:\Windows\WinSxS` | 183439 / 124303 / 26607657102 B | 183439 / 124303 / 26607657102 B | 逐字节一致 |
| `C:\Windows`（活树） | 263622 / 134467 | 263622 / 134467（字节 +224） | 条目一致，字节差为期间真实变动 |

**重复量**：`C:\Windows` 样本中已提交目录 85800 + 续跑遍历 48668 = 134468 = 全树目录数，说明续跑遍历集合与「未提交」集合完全重合，**重复计数 0**；重复做功的上界就是一个 flush 窗口（默认 200 目录 / 5 秒）。

### 15.2 flush 策略（可调参数，日志可见）

`--flush-dirs`（默认 500）/ `--flush-secs`（默认 10）。每次落盘都打一行：
`[flush] dirs=200 secs=0.2 journal_bytes=... files=... folders=... errors=...`
杀进程测试即用 `--flush-dirs 200 --flush-secs 5`。

### 15.3 直枚举速率实测

| 目标 | 条目数 | 耗时 | 速率 |
| --- | --- | --- | --- |
| `C:\Windows`（NTFS，50 个拒绝访问目录） | 398089 | 93.8 s | 4244 条/秒 |
| `C:\Windows\WinSxS`（冷） | 307742 | 86.5 s | 3558 条/秒 |
| 受控树（2 万文件，冷） | 20240 | 8.9 s | 2274 条/秒 |
| `U:` 子树（CloudFS） | 11096 | 79.5 s | **140 条/秒** |
| U: 旧法基线（批次 1，PowerShell） | 31169 | 286.8 s | 109 条/秒 |

结论：`FindFirstFileExW` + `FindExInfoBasic` + `LARGE_FETCH` 相比旧法在网盘上提升约 28%，量级不变——**网盘瓶颈是 CloudDrive 的目录往返延迟**，换 API 无法数量级改善。本地盘 3500-4200 条/秒，全量 C: 直枚举约 10 分钟，可接受的兜底路径。

### 15.4 两个实现期 bug（已修，记录以备后人）

1. `File.Replace` 在本机沙箱 ACL 下抛 `UnauthorizedAccessException`（首轮扫描第二次 flush 即炸）→ 改为三级降级：`Replace` → `Copy(overwrite)` → 直接覆盖写。
2. 扫描异常后向上 `throw` 会让整轮已扫结果白跑 → 改为标记 `interrupted` 并返回已落盘结果。

### 15.5 测试钩子

`--slow-ms N`：每处理完一个目录 sleep N 毫秒，仅用于在确定时机强杀进程验证续跑（生产默认 0，不改变行为）。
`--max-entries N`：条目上限，便于小样本验证。
`--subtree <相对路径>`：只扫盘内某棵子树，测试与大目录抽查都用它。

---

## 十六、批次 3 实现记录（Markdown 渲染 + 三态规则 + 双链）

### 16.1 输出布局（已实现）

```
<out>\
├── _全部存储设备.md                       全局入口（多卷合并更新，不覆盖其它卷）
├── _state\                               清单与断点（非笔记）
└── <盘符_卷标>\
    ├── <盘标识>_index.md                  该盘总索引：概要 / 根文件 / 第一层 / 映射表 / 降级清单
    ├── L1_<slug>.md                       第 1 层目录笔记
    ├── L2_<slug>.md ... L5_<slug>.md      第 2-5 层
    └── （第 6 层及更深不建笔记，全部收进第 5 层笔记的「深层」段落）
```

### 16.2 五层与蓝图的差异（以实测为准）

- 第 5 层笔记同时包含：自身文件表 + `## 深层（第 6 层及更深，全部收在本笔记）` 段落，段落内按深层目录分 `### 深层：<相对路径>` 小节。
- 深层小节同样遵守三态：SUMMARY 深层目录只给一行汇总，SKIP 深层目录只写「已跳过」。
- 盘根文件写在总索引的「根目录文件」表里（不单独建 L0 笔记）。

### 16.3 三态规则（`rules.default.json` schema）

```json
{
  "version": 1,
  "defaultMode": "full",
  "rules": [
    {
      "match": "prefix",                       // prefix | dirname
      "value": "C:\\Windows",                  // 单值；或 "values": ["...", "..."]
      "mode": "summary",                       // full | summary | skip
      "except": [                              // 例外：命中后覆盖本条（更具体的模式优先）
        { "match": "prefix", "value": "C:\\Windows\\WinSxS", "mode": "skip" }
      ]
    },
    { "match": "dirname", "values": ["node_modules", "tmp", "cache"], "mode": "summary" }
  ]
}
```

- 载入顺序：`--rules <文件>` → exe 同目录 `rules.json` → 环境变量 `FASTDISKINFO_RULES` → 内置默认。
- 值里支持 `%USERPROFILE%` / `${USERPROFILE}` 占位展开。
- **匹配语义（铁律）**：`prefix` 是**目录路径前缀且必须在分隔符边界上**（`C:\Windows` 命中 `C:\Windows\X`，不命中 `C:\WindowsXYZ`）；`dirname` 是**目录名精确匹配**（大小写不敏感）。**两者都只作用于目录节点，文件节点永不降级；绝不使用全路径 contains，也绝不匹配文件名。**
- 特异性：`dirname` 高于任何 `prefix`；`prefix` 越长越具体；`except` 条目作为独立匹配器参与同一比较。
- SUMMARY 与 SKIP 会**向下继承**：命中后整棵子树不再逐条判定、不再建子笔记（SUMMARY 只给汇总，SKIP 只写一行）。
- 每条降级都写日志一行：`[rules] SUMMARY <完整路径> (rule: dirname tmp)`，并汇总进总索引的「规则降级清单」（最多 500 条）。

### 16.4 双链与笔记命名

- 双链形式：`[[笔记名]]`（不带路径、不带 `.md`），笔记名在同一个输出根内唯一。
- 命名：`L<层>_<清洗后的目录名>`；清洗规则把 `[ ] # | ^ : * ? " < > \ /` 与控制字符替换为 `_`，折叠连续下划线、去首尾 `_`，截断 48 字符；重名时追加 `_<4 位 FNV-1a 哈希>`（哈希基于完整路径，稳定）。
- 四类双链：总索引→各层笔记；父笔记→子笔记；子笔记顶部 `上级：[[父]]`（保证 backlinks 双向）；每个文件条目尾部 `归属 [[所在笔记]]`。
- 每篇笔记都写「原始路径：`<绝对路径>`」，即使笔记名被清洗也能对回真实路径；总索引给完整「笔记映射表」。

### 16.5 双链机械校验（`--verify-links`）

- 抽取输出根下所有 `.md` 里的 `[[目标]]`（自动剥离 `|别名` 与 `#锚点`），逐个检查目标笔记文件真实存在。
- 同时校验每篇非索引笔记都有 `上级：[[父]]` 且父笔记存在。
- 输出：`files / links_total / links_resolved / dangling / backlink_checks / backlink_ok`；悬空数或反链缺失数非 0 即退出码 1。

### 16.6 批次 3 修复的三个 bug（记录备查）

1. C# 5 下 `sb.Append("上级：[[".Append(x))` 括号错位 → 编译 CS1026。
2. 双链校验把「上级：[[」当 4 个字符（实际 5 个，中文字符在 UTF-16 里也是 1 个 char）→ 反链全部误判为失败。
3. `_全部存储设备.md` 每次只写当前卷，多卷渲染互相覆盖 → 改为按卷合并更新。

---

## 十七、批次 4 实现记录（守护 + 接入）

### 17.1 守护结构

```
FastDiskInfo.exe --daemon
  ├─ 单实例：Local\FastDiskInfo.Daemon 互斥
  ├─ 设备检测：WmiVolumeWatcher（Win32_VolumeChangeEvent）+ PollVolumeWatcher（DriveInfo 差分，15 s）
  ├─ 启动扫描：遍历可用卷 → 读 _state\<卷>.state.json → 比对卷指纹 → 决定扫/跳过
  ├─ 调度：队列 + 去抖（60 s）+ 每卷一个子进程（FastDiskInfo.exe --once <盘> --child）
  ├─ 心跳：_state\fastdiskinfo-heartbeat.json（每 10 s + 每次事件）
  └─ 子进程回收：读取状态文件更新心跳与日志
```

### 17.2 关键决策

- **启动不无条件重扫**：状态 `scanState == complete` 且 `fingerprint == 当前卷指纹` → 跳过。指纹 = `v1|<DriveType>|<VolumeLabel>|<DriveFormat>|<TotalSize>`，换盘/改卷标/扩容都会变。
- **去抖**：同一卷 60 s 内重复到达只处理一次，日志 `[debounce] E: arrival ignored (scanned 5s ago, debounce 60s)`；正在扫的卷不再起第二个子进程。
- **孤儿策略（选「继续跑」）**：主守护被杀时，正在执行的扫描子进程继续跑完。理由：扫描幂等且可续跑，杀掉会浪费已扫结果；子进程自身结束即退出，不会残留循环。守护重启后靠「状态 + 指纹」识别已完成，不会重复扫描。实测：杀守护前 2 个进程（守护 + 子进程），杀后剩 1 个（子进程存活）。
- **状态写入覆盖双引擎**：Everything 引擎原先只有直枚举写状态，导致守护每次启动都重扫整卷 —— 批次 4 补上 `WriteEverythingState`（含指纹；被 `--max-pages` 截断时记 `partial` 而不是 `complete`）。

### 17.3 WMI 在本机的实测结论

`new ManagementEventWatcher("SELECT * FROM Win32_VolumeChangeEvent")` 在本会话沙箱内 **`ManagementException: 拒绝访问`**，守护自动退回轮询并把原因写进心跳的 `watchMode`。→ **真实热插拔事件未在本机验证**；部署环境（普通用户令牌、非沙箱）需复核一次。

### 17.4 测试钩子（生产默认关闭）

- `--simulate-arrival <盘符> --simulate-delay <秒>`：在指定延迟后向**同一个 `OnArrival` 处理函数**投递两个伪造到达事件（第二个用于验证去抖）。它只替代「OS 事件源」，其余链路（去抖/排队/子进程/扫描/渲染/心跳）全部是真实代码。
- `--include <盘符,...>`：限制守护管理的卷（测试时避免扫 C 盘 238 万条）。
- `--no-startup-scan` / `--no-wmi` / `--poll-secs` / `--heartbeat-secs` / `--debounce-secs` / `--startup-delay`。

---

## 十八、上线前还缺什么（如实清单，不粉饰）

| # | 项目 | 现状 | 必须上线前处理？ |
| --- | --- | --- | --- |
| 1 | **WMI 事件在本机被拒**（`ManagementException: 拒绝访问`） | 只有轮询兜底（15 s 精度） | 需要：在部署环境（非沙箱、普通用户令牌）复核一次；若仍不可用，15 s 轮询亦可接受但要接受延迟 |
| 2 | **默认输出根 `C:\FastDiskInfo` 的写入权限** | 沙箱与普通用户身份均不可写（Access denied）；本机已改为部署到 `C:\DeepSeekHarness\FastDiskInfo\index\`（第二十二节），程序默认值仍保留 `C:\FastDiskInfo` | 已处置：`--selftest` 新增可写兜底，裸跑不再必然失败 |
| 3 | **C 盘首次全量扫描耗时** | Everything 引擎实测 2382859 条 / 1720.8 s（约 29 分钟） | 必须知情：首次上线要留这段时间；期间索引为 `partial`，守护下次启动会重扫（因状态非 complete） |
| 4 | **大卷渲染内存** | 渲染把整棵清单读进内存；E:（219 条）与测试树没问题，C 盘 238 万条**未实测** | 必须测一次：建议上线前跑 `--once C:` 完整一次，观察内存峰值（估数百 MB） |
| 5 | **缺少 `--force` 强制重扫** | 现在只能删 `_state\<卷>.state.json` 达到目的 | 建议补：一个开关，避免教管理员删文件 |
| 6 | **网盘全量耗时未知** | U: 实测 140 条/秒；若 30 万条 ≈ 36 分钟、100 万条 ≈ 2 小时 | 需知情：首次接入网盘要规划时间窗；可中断续跑已有（`--resume`） |
| 7 | **失败退避缺失** | 子进程反复失败会持续重排（无失败计数与退避） | 建议补：连续失败 N 次后冷却 M 分钟 |
| 8 | **无并发上限** | 多个卷可同时扫描（各自子进程） | 视需要：机械盘多卷并发会互相拖慢，可加 `maxConcurrentScans` |
| 9 | **`rules.default.json` 里用户名硬编码**（`C:\Users\王嘉乐\...`） | 代码支持 `%USERPROFILE%` 占位，但配置里写的是字面量 | 换机前需改配置（或改用 `%USERPROFILE%`） |
| 10 | **索引不检测盘内内容变化** | 只按卷指纹判断是否重扫；卷内文件增删不会触发重扫 | 设计如此（管理员要求「快照式」），但需明确告知：想更新快照要手动重扫 |
| 11 | 托盘/通知 | 无 GUI，纯后台 | 非必须 |
| 12 | 日志轮转 | 已有：按天滚动、保留 14 天 | 已完成 |

---

## 十九、独立审计 P0 修复记录（2026-11-11）

独立审阅会话的完整报告见 `docs\BUG-REPORT-20261110.md`（20 条）。本节只记本批次修掉的 P0 五项及附带修复。

### 19.1 FD-01 Everything 引擎没有逐文件索引却被标记 complete

- **根因**：`RunOnceEverything` 只做分页 + 计数 + 写状态，既不写 `_state\<卷>.inventory.jsonl` 也不调用渲染；而 `WriteEverythingState` 照旧写 `complete`，于是被 Everything 索引的卷（C:）渲染为空索引且守护永久跳过。
- **修法（两道一起做，缺一不可）**：
  1. **功能**：Everything 分支边翻页边写清单（`{"p":相对路径,"d":0/1,"s":..,"c":..,"e":..}`，与直枚举完全一致），翻页结束后再走渲染链路；
  2. **防回归**：`WriteEverythingState` 在「没有对应清单文件且非空」时**禁止**写 `complete`，强制 `partial` + `lastError=engine=everything, no inventory, notes not generated`。
- **证据**：120000 条样本 → 清单 16.2 MB；删清单后 `--render` 退出码 9。

### 19.2 FD-02 笔记名碰撞导致静默覆盖

- **根因**：4 位 FNV 哈希只有 16 bit，且算出后不复查唯一性，直接 `used.Add`。
- **修法**：`base + "_" + hash` 后**循环加序号直到唯一**；写入前先登记名字，重名拒绝覆盖并计入失败；渲染收尾比对「磁盘 .md 数 == 统计笔记数 + 1」，不符即 fail-loud（退出码 10）。
- **附带发现（重要）**：`used` 集合原先用 `StringComparer.Ordinal`，而 **Windows 文件系统大小写不敏感** —— `Download` 与 `download` 会被算成两个名字却写同一个文件。已改为 `OrdinalIgnoreCase`。真实 120000 条样本中此类冲突达 **21894 次**。
- **证据**：构造真实哈希碰撞对后得到 `L2_dup` / `L2_dup_db81` / `L2_dup_db81_2` 三篇独立笔记。

### 19.3 FD-04 WMI 回调与主循环并发

- **修法**：回调**只做 `ConcurrentQueue.Enqueue`**，不触碰任何共享结构；主循环每轮先 `TryDequeue` 再处理。共享状态（`s_runtime` / `s_queue` / 心跳）从此只被主线程读写。
- **证据**：守护运行中 2 个伪造到达 + 3 个并发 `--once`，守护存活、stderr 为空。（本机 WMI 被沙箱拒绝，回调路径本身无法真跑，此处只能验证「并发不致死」。）

### 19.4 FD-03 截断状态文件 / FD-05 resume 假成功

- **FD-03**：`ScanStateFile.Load` 增加结构校验 —— 首字符 `{`、末字符 `}`、且含 `volumeId` / `scanState` / `journalBytes` 三个键，任一不满足即按「无状态」处理并告警。
- **FD-05**：`pending=0` 不再等于完成。需同时满足：存在 done 记录、计数非零、队列文件长度 ≥ 已提交偏移、偏移 > 0；否则标 `interrupted` + `ExitCode=16`，让守护重扫。
- **证据**：空队列 + `journalBytes=500` → 退出码 16；截断状态 → `shaped=False, keys=False` 告警。

### 19.5 FD-07 嵌套 except 永不生效

- **根因**：旧逻辑「祖先已降级就短路整棵子树」，于是 `C:\Windows\WinSxS -> skip` 这类藏在降级前缀里的例外永远拿不到。
- **修法**：每个节点**先算自己的最具体规则**，命中就用它（哪怕是升级为 FULL / 降为 SKIP），未命中才继承祖先。笔记的模式行区分「（规则：...）」与「（继承上级 / inherited from ancestor）」。
- **证据**：`Android -> summary` + `except Android\data -> skip` → `L2_data` 显示 `模式：SKIP（规则：prefix ...\Android\data）`。

### 19.6 附带修复（审计报告未列，实测中发现）

1. **`--verify-links` 崩溃**：真实路径可能含 `[` / `]`（C: 上确实存在名为 `[[` 的目录），被原样写进 `### 深层：` 标题与 `原始路径：` 行后形成假链接，`Path.GetFileNameWithoutExtension` 抛 `ArgumentException` 让整个校验退出码 2。修法：路径输出统一 `EscapeBrackets`；校验前剔除 ``` 围栏代码块；Path 调用加防护。
2. **遗留笔记堆积**：笔记名规则变更后，旧名字的文件会残留在卷目录里成为幽灵条目并让自检误报。修法：渲染结束后删除「符合生成命名规则但不在本轮集合内」的 .md，并计入 `stale` 统计。
---

## 二十、批次 3：折叠方案 A + 命名方案 2（管理员拍板）

### 20.1 折叠方案 A（谁是笔记的主人）

- **只有 FULL 且真实深度 1..5 的目录才有独立笔记**。`SUMMARY` / `SKIP` 目录（含因继承而为 SUMMARY 的整棵子树）**不生成 .md**。
- 每个有笔记的节点，其「上级」= **最近的非折叠祖先**（沿父链上溯到第一个有笔记的节点，找不到就是本卷总索引）。
- 折叠掉的子孙按**真实相对路径**写成 `### 深层：a\b\c` 段落，收在最近非折叠祖先的笔记里；段落内带真实完整路径、真实深度（`层级：第 N 层`）、模式与规则来源、以及文件明细表。
- 折叠目录下若更深处又有成篇的笔记（只能由显式 FULL 规则造成，例如 `Top -> summary` + `except Top\cache -> full`），这些笔记会在**父笔记与总索引**里以 `- 子笔记：[[…]]` 形式列出，保证可达；它们自身的「上级」仍指向最近非折叠祖先。
- **深度口径**：一律用真实路径深度，折叠不会让深层目录看起来更浅。这个口径写在每篇笔记的 `层级：第 N 层（按真实路径深度）` 行里，便于核对。

**效果实测（12 万条 C 盘样��）**：笔记 38,271 → 2,205；「只有一句『已跳过』」的笔记 29,384 → 0。

### 20.2 命名方案 2（卷前缀）

- 笔记名 = `<卷标识>_L<层>_<清洗名>`，例如 `C_OS_L1_Windows`。卷标识与总索引文件名前缀一致（总索引仍是 `<卷标识>_index.md`）。
- 同卷同层同名目录冲突时追加 `<路径哈希4>`，仍冲突再追加 `_2`/`_3`（确定性、绝不覆盖）。
- 总索引、映射表、所有双链、全局入口全部使用新名字；改名后旧命名的 .md 由「遗留清理」按旧格式识别删除。
- **跨卷同名彻底消失**：`Android` 在三个卷里分别得到 `C_OS_L1_Android` / `E_exFAT_L1_Android` / `U_P123_L1_Android`，`--verify-links` 的 `ambiguous` 从 2869 → **0**。

### 20.3 校验器同步收紧（配合上面两项）

- 「本卷是否有对应笔记」的判定只排除**本卷总索引**那一个文件（真实目录 `index` 生成的 `C_OS_L5_index` 必须计入）。
- 歧义统计只针对**生成的笔记名**；`_全部存储设备.md` 每个输出根一份，不计为歧义。
---

## 二十一、批次 4：渲染安全边界（第二轮复查整改）

### 21.1 渲染不再信任输入

1. **清单可信度**：不存在 / 0 字节 / 0 个有效行 → 拒绝渲染（退出码 17），既有索引原样保留。
2. **规模骤变保护**：本轮计划笔记数为 0 或不足上一轮的一半 → 同样拒绝。
3. **人工例外**：`--force-render` 才允许越过上述两道闸门（它仍然会把旧笔记移进回收站，不会真删）。
4. **只在完整扫描后渲染**：`state != complete` 时不渲染，只记 ERROR。

### 21.2 生成物所有权：清单代替命名约定

- `_state\<盘>.notes.json` 记录本轮写出的全部笔记名（含 `inventoryLines`、`renderedAt`、`volumeTag`）。
- 清理只针对「上一份清单有、本轮没有」的文件，且移入 `_state\trash\<UTC 时间戳>\<卷>\`，保留可回收。
- 收尾自检与 `--verify-links` 的「哪些文件是我们的」判断都以此清单为准；用户自己的 Markdown 既不参与清理，也不参与映射表/反链统计。
- 卷目录里出现用户笔记不再触发 `自检失败`（R2-10 的误报已消除）。

### 21.3 卷身份：序列号

- 全局入口的片段文件首行记录 `serial=<卷序列号>`；重建入口页时，同序列号但卷标不同的片段被判为「换标残留」：
  旧卷目录整体归档为 `<旧标签>.stale-<时间戳>`、旧片段删除，入口页只保留当前卷标一行。

### 21.4 守护侧的兜底

- **僵死子进程回收**：子进程运行超过阈值（默认 45 分钟）且状态文件停滞（默认 10 分钟）→ `Kill()`、状态改 `interrupted`、重新入队。
- **续跑一致性**：续跑以状态里的 `Subtree` 为准；与命令行不一致、或卷指纹变化，一律拒绝续跑（退出码 16）。
---

## 二十二、本机部署口径（2026-11-12 定）

### 22.1 程序默认值不变，部署路径因权限而调整

程序的默认输出根**仍然是 `C:\FastDiskInfo`**（不改代码里的默认值，保持与管理员最初的要求一致）。但本机实际部署时该路径不可用：`C:\FastDiskInfo` 在盘根，任何会话工作区都覆盖不到，写入需要提权，而部署阶段管理员明确拒绝提权。

因此本机实际部署到用户目录下：

| 用途 | 本机路径 |
| --- | --- |
| 输出根（索引 + `_state` + `_logs`） | `C:\DeepSeekHarness\FastDiskInfo\index\` |
| 可执行文件 | `C:\DeepSeekHarness\FastDiskInfo\FastDiskInfo.exe` |
| 规则文件 | `C:\DeepSeekHarness\FastDiskInfo\rules.json` |
| 日志目录 | `C:\DeepSeekHarness\FastDiskInfo\index\_logs\`（日志始终跟随 `--out`） |

启动命令（`--out` 必须显式给出）：

```powershell
C:\DeepSeekHarness\FastDiskInfo\FastDiskInfo.exe --daemon --out C:\DeepSeekHarness\FastDiskInfo\index --rules C:\DeepSeekHarness\FastDiskInfo\rules.json
```

### 22.2 `--selftest` 的可写兜底（B5.1）

裸跑 `--selftest`（不带 `--out`）时，默认输出根在受限令牌或普通用户下不可写，自检必然失败。现在的行为：

1. 未显式给 `--out` → 依次尝试 `%LOCALAPPDATA%\FastDiskInfo\selftest` → `%TEMP%\FastDiskInfo\selftest`，取第一个可写的作为本次自检的输出根；
2. 实际使用的路径会在 `[OUT] 未指定 --out，自检使用临时输出根 …` 一行里打印；
3. **显式给了 `--out` 就不做任何兜底**：不可写照旧报错（那是真错误）；
4. 两个候选都不可写时保留默认值，由原有的可写检查如实报失败。
---

## 二十三、命名方案 A：卷身份带卷序列号（2026-11-15）

### 23.1 要解决的问题

原来的卷目录名与笔记前缀只用「盘符 + 卷标（或文件系统）」生成（`E_exFAT`）。同一个读卡器先后插入两块 exFAT 卡时，两块卡拿到同一个名字：**第二块盘的索引与笔记直接覆盖第一块**；而且状态文件按**盘符字母**索引（`_state\E.state.json`），程序认为「还是同一块盘」，不重扫也不告警。

### 23.2 命名规则

| 对象 | 规则 | 例子 |
| --- | --- | --- |
| 卷目录名 / 笔记前缀 | `<盘符>_<清洗后卷标或文件系统>_<serial8>` | `F_exFAT_6E8BB28F`、`C_OS_A1B2C3D4` |
| 状态文件 | `_state\<盘符>_<serial8>.state.json` | `_state\E_6E8BB28F.state.json` |
| 断点队列 / 条目清单 | 同上键 | `_state\E_6E8BB28F.queue.jsonl` |
| 笔记清单（NoteManifest） | 同上键 | `_state\E_6E8BB28F.notes.json` |
| 全局入口片段 | 跟卷标识走 | `_state\volumes\F_exFAT_6E8BB28F.frag` |

`serial8` 是 `GetVolumeInformationW` 的 `dwVolumeSerialNumber`（8 位十六进制）：格式化时生成、跨插拔稳定、同型号同容量也能区分。取不到时统一写 `na` 并 WARN，**不静默退回旧命名**——旧命名正是撞名的根源。

### 23.3 为什么清单必须跟着换键（本方案最危险的一条）

渲染层的两道保护（清单不可信拒绝渲染、旧笔记移进回收站）都以 `_state\<键>.notes.json` 为唯一依据。如果清单仍按盘符字母索引，两块卡就会共用同一份清单：第二块盘渲染时会认为第一块盘的全部笔记「本轮没生成」，把它们整体移进回收站——**跨盘误删**。因此状态、清单、断点队列三者必须与卷目录名用同一套 serial 键。

### 23.4 换卷标与换盘的区分

- **换卷标（同一块盘）**：serial 不变、tag 变 → 旧目录归档为 `<旧标识>.stale-<时间戳>`（不删除，可回收），入口页只保留新行。
- **换盘（不同盘、同盘符同卷标）**：serial 不同 → 两份目录并存，互不归档、互不覆盖。
- 全局入口片段里记录 `serial=<值>`；判定「换标残留」只在 **serial 相同且 tag 不同** 时触发，避免把另一块盘的目录归档掉。

### 23.5 自测与负对照（可证伪）

`--fake-serial` / `--fake-label` / `--legacy-tag` 是仅用于自动化测试的钩子：

| 场景 | 期望 | 实测结果 |
| --- | --- | --- |
| 两块不同 serial（同盘符同卷标） | 两个卷目录、两套 state/notes、入口两行、链接全解析 | `E_exFAT_AAAA1111` + `E_exFAT_BBBB2222` 并存，各 38 个 md；480/480 链接可解析，ambiguous=0 |
| 同一块盘换卷标 | 旧目录归档、笔记不丢、入口只留新行 | 旧目录 `…stale-20261114-204637`，磁盘 77 个 md 一篇没少 |
| 负对照（`--legacy-tag` 退回旧命名） | 两块盘塌成同一个目录 | 两次运行都落到 `E_exFAT`，相撞复现（用例变红成立） |
---

## 二十四、WMI 噪声与网络卷重扫抑制（2026-11-15）

### 24.1 现象与根因

插拔一块 U 盘时，网络盘 `U:`（CloudDrive/WinFsp 挂载，1.47TB）也收到一条 `[event] U: 到达（wmi）` 并触发整卷重扫。根因不是轮询，而是 **WMI 的 `Win32_VolumeChangeEvent` 是卷级事件**：PnP 重新枚举设备时，系统会为**每个挂载卷**各发一条 `EventType=2`（DeviceArrival），网络卷也在内。而 `OnArrival` 当时只有 60 秒去抖这一道闸，不校验「这个卷到底有没有真的变过」。

### 24.2 三层抑制

1. **噪声识别（主修）**：WMI 到达事件到达时，若该盘符在**上一次轮询快照**里就已经存在，且期间没有收到过它的移除事件，判为噪声——只记 INFO，不触发扫描。依据是「轮询一直看得见它 = 它没有离开过」。
2. **网络卷额外约束**：`DriveType.Network` 的卷，必须见过**「移除 → 到达」配对**，或距上次扫描超过 `--network-rescan-hours`（默认 6 小时）才允许重扫；网络卷的去抖单独用 `--network-debounce-secs`（默认 600 秒，其余卷仍是 60 秒）。
3. **心跳标签只在真处理时写**：`LastEvent` 原先在 `OnArrival` 入口就写，于是被去抖/忽略吞掉的重复事件会覆盖标签，造成「心跳说 poll、日志说 wmi」的自相矛盾。现在只有事件**真的被接受并安排扫描**时才写。

### 24.3 为什么不会把热插拔修死

「见过移除」是放行条件：只要收到过该盘符的移除事件（WMI 或轮询任一路径），后续到达一律放行，即使轮询快照里它还在（快照尚未刷新）。因此「拔掉再插回」始终能触发重扫。

### 24.4 可证伪自测（`out-test\ufix-*`）

| 场景 | 参数 | 期望 | 实测 |
| --- | --- | --- | --- |
| A 噪声 | `--include U --simulate-wmi-arrival U:` | 判噪声、不扫描、心跳不变 | `phantom arrival rejected…` + 无 spawn + `lastEvent` 空 |
| B 负对照 | 同上 + `--no-phantom-filter` | 触发扫描（证实用例会红） | `安排扫描` + `[spawn] U:` + `lastEvent=Arrival U: (wmi)` |
| C 本地盘仍能触发 | `--include E --simulate-arrival E:` | 触发扫描 | `安排扫描` + `[spawn] E:` + 去抖生效（第二次被拦） |
| D 移除配对 | `--include U --simulate-removal U: --simulate-wmi-arrival U:` | 触发扫描（证明网络卷未被修死） | `安排扫描` + `[spawn] U:` |

测试钩子：`--simulate-wmi-arrival`、`--simulate-removal`、`--no-phantom-filter`（生产不使用）。
---

## 二十五、扫描状态的结构版本与完成判据（2026-11-16）

### 25.1 三个叠加的问题

1. **超时不可配到守护侧**：守护拉起子进程时没有透传 `--timeout`，子进程一律用 `EverythingClient` 的默认 15000 ms。空载够用，有负载时不够（2026-11-12 实测在 offset=440000 处超时退出，整卷重来）。
2. **续跑只对直枚举 spawn**：`Daemon.TrySpawnChild` 原先只在 `st.Engine == "direct"` 时加 `--resume`，因此 Everything 引擎的卷（C:）一旦中断，守护再拉起时不带续跑参数，从头再来。
3. **状态文件没有 finishedAt 字段**：`ScanStateFile` 的结构里只有 `startedAt`/`updatedAt`，**没有任何字段表示「正常跑完」**。于是「写成 complete 但其实没跑完」这件事在文件层面完全不可辨——C: 的 2026-11-13 状态就是 `scanState=complete`、`files=1,911,433`（真实约 243 万）、没有任何收尾时间，守护据此永久跳过该卷。

### 25.2 修法

| 项 | 修法 |
| --- | --- |
| 超时 | `DaemonOptions.QueryTimeoutMs` 默认 **30000 ms**，并在 `TrySpawnChild` 里显式 `--timeout <ms>` 透传；用户显式给 `--timeout` 时以用户值为准 |
| 续跑 | spawn 条件改为「状态是 partial/interrupted/running」即续跑，不再限定直枚举；子树参数只在直枚举且状态里记了子树时才带 |
| 完成判据 | `ScanStateFile` 新增 `schemaVersion` 与 `finishedAt`；`Save()` 里做**硬断言**：schema>=2 且 `scanState=complete` 却没有 `finishedAt` → WARN 并降级为 `partial` |

### 25.3 为什么必须带 schemaVersion（关键）

升级前磁盘上的四个状态文件**全都是「complete 且没有 finishedAt 字段」**（字段本来就不存在）。若直接执行「complete 无 finishedAt 就当未完成重扫」，升级后第一次启动会把 C:（240 万条）与 U:（1.47 TB）全部重扫。因此：

- 读到 **schemaVersion 缺失（= 旧结构）且 `scanState=complete`** → 视为**legacy 合法完成**：把 `updatedAt` 当作收尾时间补写、标记为当前结构版本，**照常判完成、绝不重扫**，只记一条 INFO（`LoadAndAdopt`）。
- 只有 **schema>=2** 的状态才受硬断言约束；schema>=2 却缺 `finishedAt` 的（只可能来自手工改文件或旧逻辑残留）才降级为 partial 并重扫。

### 25.4 为什么 30000 ms

单页 8000 条，空载实测约 1900-2100 条/秒（4 秒左右一页），15000 ms 已有约 3.7 倍余量；有负载时（Everything 在重建索引、磁盘同时在跑别的扫描）实测会在深偏移处卡住。取 30000 ms = 原有值 2 倍，给到约 7 倍余量，同时把「真卡死」的等待上界压在 30 秒——超过 30 秒基本可判定 Everything 侧正在重建索引，重试也不会更快。

### 25.5 红绿自测

| 场景 | 期望 | 实测 |
| --- | --- | --- |
| 守护 spawn 参数（超时） | 新 build 带 `--timeout 30000`；旧 build 不带 | 旧：`...--fingerprint "v2|..."`；新：`...--fingerprint "..." --timeout "30000"` |
| 守护 spawn 参数（续跑） | Everything 卷的 partial 状态也带 `--resume` | 旧：无 `--resume`；新：`--timeout "30000" --resume` |
| legacy 状态（无 schemaVersion、complete） | 补写 finishedAt、仍判完成、**不重扫** | `旧结构状态按「legacy 合法完成」收养...不重扫` + `[startup] E: 已完成且卷指纹未变，跳过` |
| schema2 的坏状态（complete 无 finishedAt） | WARN + 按未完成重扫 | 新 build：`状态写着 complete 但没有 finishedAt，视为未完成，将重新扫描` + 排队扫描；旧 build：**跳过**（错误行为，证明用例能变红） |
| `--selftest` 的 [STATEGUARD] | 三例全过 | schema2 无 finishedAt→partial OK；schema2 有 finishedAt→complete OK；legacy→complete+adopt OK |

### 25.6 顺带修正

`--max-entries` 原先只对直枚举生效，Everything 引擎会忽略它（小样本用例实际会扫整卷）。现在分页循环也检查该上限，便于端到端小样本验证。
### 25.7 补记：complete 被自己的断言拒了（2026-11-16 真机实测）

上线后发现 C: 全量续跑成功却被判成 `partial`：`WriteEverythingState` 里「写 finishedAt」的改动**静默未命中**（文本替换没校验返回值），而 `Save()` 的断言又按实例上的 `SchemaVersion` 判断（新建状态默认 0 → 断言跳过），两个问题叠加成「首次写出能落 complete 但无时间、再次写出被降级」。修法：收尾写入在 `Save` 之前显式确定 `finishedAt`；断言改为按「即将写出的当前结构」无条件强制。断言本身不放宽——它抓到的正是真问题。新增 `[EVERYTHINGSTATE]` 用例直接调用真实收尾函数，覆盖「Everything 引擎 + 续跑收尾」这条此前没被红绿覆盖的路径。
---

## 二十六、空 NTFS 卷建不出索引（2026-11-19）

### 26.1 现象

插入 6 个 U 盘，只有 F 正常建索引，G/H/I/J/K 全部失败，状态都是

```
[WARN ] [scan] 目录枚举失败 dir='K:\System Volume Information' err=5 (拒绝访问)
[ERROR] [scan] 枚举错误过多（1/2），判为 interrupted
[ERROR] [render] 扫描未完成（state=interrupted），本次不渲染
```

### 26.2 根因（两个缺陷叠加）

1. **已知保护目录被当成错误**：全新空 NTFS 盘根下只有 Windows 自建的 `System Volume Information`（还有 `$RECYCLE.BIN`、`found.000` 这类）。遍历它们必然 `E_ACCESSDENIED`，而旧代码把它计入 `ErrorDirs`。
2. **错误率规则没有最小样本门**：旧规则是 `ErrorDirs * 10 >= dirsDone`。空盘只有 2 个目录（根 + SVI），1 个失败即 50% ≥ 10%，立刻判 `interrupted`，于是索引永远建不出来——这是**比例在小样本上失去意义**的经典误用。

### 26.3 修法

新增 `src\ScanPolicy.cs`，把两个判定抽成纯函数（便于表驱动自测）：

| 函数 | 规则 |
| --- | --- |
| `IsKnownProtectedDir(name)` | 精确匹配 `System Volume Information` / `$RECYCLE.BIN` / `found.000`（大小写不敏感、容忍路径与尾部分隔符）。**只认这几个名字** |
| `IsErrorRateTooHigh(errorDirs, dirsDone)` | `dirsDone < 20` 时**一律返回 false**（样本不足不启用规则）；否则仍按 `errorDirs * 10 >= dirsDone` |

扫描侧对应改动：枚举失败且 `err == 5` 且目录名命中保护目录时，`SystemSkippedDirs++` 并记 INFO，**不计 `ErrorDirs`**；其他任何拒绝访问仍然计入 `ErrorDirs`——真实权限问题绝不能被「跳过」掩盖。新增计数 `systemSkippedDirs` 落进状态文件，便于事后核对「跳过几个、错几个」。

### 26.4 空盘的预期终态

| 量 | 值 | 说明 |
| --- | --- | --- |
| dirsDone | 2 | 根 + SVI |
| errorDirs | 0 | SVI 走跳过通道 |
| systemSkippedDirs | 1 | 就是 SVI |
| files / folders | 0 / 1 | SVI 在根枚举时已计入「文件夹」1 个 |
| 条目总数 | 1 | 不触发 R2-13 的「0 条目判 partial」 |
| **终态** | **complete** | 错误率规则因样本不足不启用 → 渲染正常产出索引 |

### 26.5 红绿自测

纯函数表驱动（`--selftest` 的 `[ERRORRATE]`）：修复前 9 个问题全红（含 `IsErrorRateTooHigh(1,2)` 误判为 true、保护目录全部识别失败），修复后 5 组全绿。

真机等效端到端（本机真实被拒目录 `C:\System Volume Information`，同一命令跑新旧两版）：

| 版本 | 日志与状态 |
| --- | --- |
| 旧 | `目录枚举失败 dir='C:\System Volume Information' err=5` → `枚举错误过多（1/1）` → `scanState=interrupted`、`errorDirs=1` |
| 新 | `已知保护目录，跳过 ... 累计跳过=1` → 无「错误过多」 → `scanState=partial`（仅因 0 条目）、`errorDirs=0`、`systemSkippedDirs=1` |
---

## 二十七、指纹比较容忍 TotalSize=0（2026-11-21）

### 27.1 现象

网络盘 `U:` 每次重启都可能被判「指纹变了」而白扫 1.46 TB（约 90 分钟），2026-11-20 与 11-21 各发生一次：

```
[startup] U: 需要扫描（fingerprint changed）
  --fingerprint "v2|Network|P123|CloudFS|0|00000000"           <- 网盘未就绪时 TotalSize 读出 0
  存旧指纹 "v2|Network|P123|CloudFS|26285199851520|00000000"    <- 盘就绪时的真实容量
```

因果链：某次扫描时网盘未就绪 → 存下 `|0|` → 下次就绪报真实容量 → 字符串不等 → 再扫一遍，且这个循环可以无限重复。

### 27.2 规则

`ScanPolicy.FingerprintEqual(stored, current)`：

| 情况 | 结果 |
| --- | --- |
| 任一侧为空 | **不等**（宁可多扫一次，不用空指纹跳过该卷） |
| 两串完全相同 | 相等 |
| 段数不等于 6 | 不等 |
| 容量字段任一侧为 **0** | 该字段视为「未知」，不参与比较；其余字段仍须逐字相等 |
| 容量字段非数字 | 退回逐字比较（垃圾串不能被当成「未知」放过） |
| 两侧容量都非 0 且不同 | **不等**（换盘识别不能丢） |
| 类型 / 卷标 / 文件系统 / 序列号任一不同 | 不等 |

### 27.3 比较点（全仓 grep 确认只有两处，均改用该函数）

| 位置 | 用途 |
| --- | --- |
| `Daemon.cs` 启动跳过判定 | `stateDated && ScanPolicy.FingerprintEqual(st.Fingerprint, fp)` → 决定「已完成且指纹未变，跳过」还是重扫 |
| `ScanTask.cs` 续跑门 | `!ScanPolicy.FingerprintEqual(loaded.Fingerprint, opt.Fingerprint)` → 决定是否拒绝续跑 |

其余出现 `fingerprint` 的地方都是**写入**（守护算指纹传给子进程、状态文件落盘）或**日志打印**，不参与判定。

### 27.4 红绿自测

`--selftest` 的 `[FINGERPRINT]` 表驱动 8 组：`zero-vs-real`（双向）、`same-string`、`diff-size`、`diff-serial`、`diff-field`（类型/卷标/格式/版本）、`removable-zero`、`malformed`（空串/段数不足/垃圾串/non-numeric 容量）、`literal-field`。

| 版本 | 结果 |
| --- | --- |
| 旧（严格逐字比较） | `zero-vs-real -> False / False FAIL`、`removable-zero -> False FAIL`，2 problems，EXIT=1 |
| 新 | 8 组全 OK，EXIT=0 |

守护启动路径的行为对照（构造「存储容量为 0、当前真实容量」的 E: 状态）：

| 版本 | 日志 |
| --- | --- |
| 旧 | `[startup] E: 需要扫描（fingerprint changed）` + 起子进程重扫 |
| 新 | `[startup] E: 已完成且卷指纹未变，跳过（fingerprint=v2|Removable||exFAT|127831900160|65383633）` |
---

## 二十八、定期刷新与卷存在性前置判定（2026-11-22）

### 28.1 需求

固定盘此前**永不自动重扫**：只有「卷指纹变化」或「state 非 complete」才扫。管理员要求 C: 每 15 天自动重扫一次，因此做成通用参数而不是给 C: 写死。

### 28.2 参数与语义

`--max-age-hours <N>`：某卷 `state=complete` 且 `now - finishedAt > N 小时` → 触发重扫。

| 规则 | 说明 |
| --- | --- |
| 默认 `0` | **禁用**。不加该参数时行为与引入前完全一致，绝不会突然开始扫所有盘 |
| 取值范围 | `0..8760`（0..365 天），非法值拒启动并给出明确报错 |
| 边界 | 取「大于等于」：`finishedAt` 差 360 小时、阈值 360 小时即到期 |
| `finishedAt` 缺失 | 视为未到期，交给既有的「非 complete 就扫」逻辑，不重复判 |
| `finishedAt` 在未来 | 视为未到期（时钟回拨/脏数据不得导致无限重扫） |
| 判定函数 | `ScanPolicy.IsScanDueForAge` / `IsScanDueForAgeIso`（纯函数，表驱动自测） |

### 28.3 为什么网络盘不受影响

网络盘已有 `--network-rescan-hours`（默认 **6 小时**）的刷新语义，并且还要与「移除 -> 到达」配对规则一起看。若把 15 天阈值套到网盘上，反而比现在的 6 小时**更慢**，等于把既有的关键能力削弱。因此生效范围由 `ScanPolicy.IsAgeRefreshScope` 卡死：只有 `DriveType.Fixed` 与 `DriveType.Removable` 在范围内，`Network` 与 `CDRom` 明确排除。

### 28.4 为什么必须做卷存在性前置判定

E/F/G/H/I/J/K 这些 U 盘平时是**拔掉**的，但它们的 `finishedAt` 会一直变旧，于是每一天都会「到期」一次。若不判定在线状态，守护会对着 8 个不存在的盘反复 `[spawn]` -> 反复失败 -> 刷日志、白耗 CPU 与磁盘。三层防护：

1. `ManagedDrives()` 只返回 `DriveInfo.IsReady == true` 的卷，**拔掉的盘根本不在遍历列表里**；
2. 到期检查 `AgeRefreshPass()` 只遍历 `ManagedDrives()`，因此离线卷连一次判定都不会进入；
3. `Enqueue()` 对已在队列中的卷去重、`PumpQueue()` 对正在跑的子进程直接跳过、卷消失时直接出队——三重幂等。

### 28.5 检查时机

| 时机 | 行为 |
| --- | --- |
| 启动扫描判定 | 指纹一致后再判是否到期：到期记 `[startup] C: 需要扫描（距上次扫描 15.2 天，超过阈值 15.0 天）`，标识 `rescan(max-age)` |
| 周期轮询 | `AgeRefreshPass()` 默认 **每小时**一次（`MaxAgeCheckSecs=3600`），不跟着 15 秒轮询白算；每次检查留一条汇总「到期 N 个、纳入范围但离线 M 个」 |

### 28.6 红绿自测

`--selftest` 的 `[MAXAGE]` 表驱动 7 组（禁用/边界 359-360-361/空值/未来值/ISO 路径/生效范围/参数校验）。守护路径行为对照（E: 状态 20 天前、指纹一致）：

| 版本 | 日志 |
| --- | --- |
| 旧（无到期概念） | `[startup] E: 已完成且卷指纹未变，跳过` |
| 新 + `--max-age-hours 360` | `[startup] E: 需要扫描（距上次扫描 20.0 天，超过阈值 15.0 天）` -> `[queue] E: 入队（startup:max-age）` -> `[spawn]` |
| 新 + 不加参数（默认 0） | `[startup] E: 已完成且卷指纹未变，跳过` |
| 新 + `--max-age-hours 1000`（未到阈值） | 同上跳过 |

离线卷验证（为 G/H/I/J/K 造 30 天前的 complete 状态，E: 造 1 天前状态，`--include G:,H:,I:,J:,K:,E: --max-age-hours 360`）：

```
[startup] E: 已完成且卷指纹未变，跳过
[max-age] 定期检查完成：到期 0 个卷，纳入范围但当前不在线 5 个（不产生任何扫描）
spawn 行数=0
```

---

## 二十九、常驻盘配置模型与首次运行判定（2026-11-22）

### 29.1 为什么要有配置

此前程序对所有卷一视同仁：插上就比对指纹、决定扫不扫，固定盘则永久不重扫。管理员要求「用户首次使用时手动勾选哪些盘常驻」，之后可通过 UI 修改，形态为 **A+B 混合**（B：首次运行控制台向导；A：日常托盘设置窗口）。本轮只做**地基**：数据层 + 守护接线 + 首次运行判定，交互 UI 由另外两个会话按本文契约实现。

### 29.2 数据模型（`src\Config.cs`）

```
PersistentVolume  { Serial, Label, Letter, DriveType, AddedAt }
VolumeConfig      { Version=1, List<PersistentVolume> PersistentVolumes,
                    IsPersistent(serial), Add(v), Remove(serial), Find(serial) }
ConfigStore       { DefaultPath(outRoot), Load(path), Save(path, cfg) }
```

- 身份主键是 **8 位十六进制卷序列号**（复用 `VolumeIdentity.Serial8`），盘符与卷标只作显示/提示，换盘符不影响身份。
- `IsPersistent` / `Remove` / `Find` 一律大小写不敏感；`serial` 为空一律 false。
- `Add` 对已存在的序列号返回 false 且不产生重复项，并自动补 `AddedAt`。

### 29.3 存取的健壮性

| 场景 | 行为 |
| --- | --- |
| 文件不存在 | `Load` 返回 **null**（= 首次运行） |
| 空文件 / 截断 JSON / 结构非法 | **不抛异常**，记 ERROR，返回空配置（`PersistentVolumes` 为空），程序照常运行 |
| 正常写 | **原子写**：先写 `config.json.tmp`，再 `File.Replace` 替换（不支持时退化为删除+移动）。写 `.tmp` 期间目标文件保持旧内容 |
| 序列化 | 复用既有的手写 `Json.Quote` / `Json.GetString`，不引入新依赖；对象用花括号配对提取，容忍字符串内的括号 |

### 29.4 首次运行判定

判据只有一个：`config.json` **不存在**。

| 环境 | 行为 |
| --- | --- |
| 交互（`Console` 可用且未重定向） | 打印「首次运行，请用 `--config` 进行常驻盘配置」，**不阻塞、不自动创建** |
| 非交互（服务 / 重定向 / `--daemon` 后台） | 写一份 `{ "version": 1, "persistentVolumes": [] }` 并记 INFO，行为等同「没有常驻盘」，照常运行 |

### 29.5 常驻 vs 未勾选的语义（关键，别搞反）

| 卷 | 行为 |
| --- | --- |
| **勾选**（在 `PersistentVolumes` 里） | 守护启动时参与检查；**受 `--max-age-hours` 定期刷新管辖** |
| **未勾选** | 维持今天的现有行为：插入到达 → 指纹比对 → 决定是否扫。**不因未勾选就完全不理** |
| 网络盘 | 两种情况下都仍走 `--network-rescan-hours`（默认 6 小时），不受 `--max-age-hours` 影响 |

因此 `--max-age-hours` 的生效范围从「所有 Fixed/Removable」**收窄为「仅常驻盘」**：`IsAgeRefreshCandidate` 里增加了 `s_config.IsPersistent(VolumeIdentity.Serial8(drive))` 闸门。

### 29.6 守护接线与可观测性

- 启动时加载配置，并打印一次来源与清单：`[config] 配置路径 / config path: ... 常驻盘 / persistent=N`，逐个 `[config] 常驻盘 / persistent volume [i] serial=... label=... letter=... type=... addedAt=...`。
- 每小时的定期检查汇总附带常驻盘数：`[max-age] 定期检查完成：常驻 2 个卷，到期 0 个，纳入范围但当前不在线 1 个`。

### 29.7 红绿自测

`--selftest` 的 `[CONFIG]` 7 组：缺失文件返回 null / 读写往返 / 大小写不敏感 / Add 去重与 Remove 不存在 / 五种损坏配置不抛异常 / 原子写期间目标不变 / 常驻闸门。

守护路径行为对照（E: 状态 20 天前、`--max-age-hours 360`）：

| 场景 | 旧（无常驻闸门） | 新 |
| --- | --- | --- |
| 配置里勾的是**别的盘** | `[startup] E: 需要扫描（距上次扫描 20.0 天…）` → 起子进程 | `[startup] E: 已完成且卷指纹未变，跳过` |
| 配置里**勾了 E:** | 重扫 | 重扫（`距上次扫描 20.0 天，超过阈值 15.0 天`） |
| 无配置文件（守护非交互） | — | 自动写空配置，`常驻 0 个卷`，跳过 |

