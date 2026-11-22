# FastDiskInfo

存储设备快照索引器 / Storage device snapshot indexer

每次有新存储设备接入（含网盘）时，为该设备建立「快照式索引」——只含**文件大小、建立日期、名称、格式**，**不含文件内容**——输出为 Markdown（每盘一篇总索引 + 按目录分层的笔记），并生成 Obsidian 双链，可在 Obsidian 中直接形成关系图。

Every time a storage device is attached (including network drives), FastDiskInfo builds a snapshot index containing only **size / creation date / name / format** — never file contents — and writes it as Markdown (one master index per volume plus per-directory notes) with Obsidian wiki links so the vault forms a graph.

---

## 1. 构建 / Build

本机无 .NET SDK，只用 Framework 自带的 `csc.exe`，零第三方依赖（除框架自带 `System.Management.dll` 用于 WMI）。
There is no .NET SDK on the machine; the build uses the bundled `csc.exe` with zero third-party dependencies (only the framework's own `System.Management.dll` for WMI).

```powershell
$src = "C:\deepseekHarness_projects\FastDiskInfo\src"
$bin = "C:\deepseekHarness_projects\FastDiskInfo\bin"
# 用通配收集源文件，避免手工清单与代码漂移（R2-11 教训：曾漏掉 ScanLock.cs 导致照抄必失败）
# glob the sources so the list can never drift from the code again (R2-11: a missing ScanLock.cs broke the build)
$files = Get-ChildItem "$src\*.cs" | ForEach-Object { $_.FullName }
& "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe" `
    /nologo /platform:x64 /optimize+ /warn:4 /target:exe /r:System.Management.dll `
    /out:"$bin\FastDiskInfo.exe" $files
```

预期输出：`0 警告 0 错误`，产物 `bin\FastDiskInfo.exe`。

---

## 2. 运行参数 / Command line

| 参数 | 说明 |
| --- | --- |
| `--version` | 显示版本 |
| `--help` | 显示帮助 |
| `--selftest [--full-count --drive C: --max-pages N]` | 环境自检；`--full-count` 会整卷翻页校验计数。**不带 `--out` 时会自动改用临时输出根**（`%LOCALAPPDATA%\FastDiskInfo\selftest`，不可写则退到 `%TEMP%\FastDiskInfo\selftest`）并在 `[OUT]` 行打印实际路径，因此裸跑也能通过 |
| `--once <盘符>` | 单次扫描后退出（扫描完自动渲染 Markdown） |
| `--daemon` | 常驻守护：启动扫一次 + 新设备接入扫描 |
| `--render <盘符>` | 用已有清单重新渲染 Markdown |
| `--verify-links` | 机械校验所有 Obsidian 双链可解析 |
| `--out <目录>` | 输出根目录，默认 `C:\FastDiskInfo` |
| `--engine auto\|everything\|direct` | 引擎策略；`auto` 会先探测 Everything 能否索引该卷 |
| `--page <N>` | Everything 每页条数，默认 8000（实测安全区间 4000-16000） |
| `--timeout <毫秒>` | 单次 Everything 查询超时，默认 15000 |
| `--subtree <相对路径>` | 只扫盘内某棵子树 |
| `--resume` | 续跑上次未完成的直枚举扫描 |
| `--flush-dirs <N>` / `--flush-secs <N>` | 断点落盘策略，默认 500 目录 / 10 秒 |
| `--progress-secs <N>` | 进度输出间隔，默认 5 |
| `--no-inventory` / `--no-render` | 不写清单 / 扫描后不渲染 |
| `--rules <文件>` | 指定三态规则文件 |
| `--include <盘符,...>` | 守护只管理指定卷 |
| `--max-age-hours <N>` | **常驻盘**的定期刷新阈值（小时），`0`=禁用（默认）；网络盘不受影响，仍走 `--network-rescan-hours` |
| `--config [路径]` | 常驻盘配置文件，默认 `<out>\\config.json`；**不带参数值**时只打印当前配置并退出（只读，不做交互编辑） |
| `--poll-secs` / `--heartbeat-secs` / `--debounce-secs` | 守护轮询、心跳、去抖，默认 15 / 10 / 60 秒 |
| `--startup-delay <N>` / `--no-startup-scan` / `--no-wmi` | 守护启动行为 |
| `--child` | 由守护拉起的子进程（内部使用） |
| `--fingerprint <值>` | 卷指纹（守护传入） |
| `--slow-ms <N>` / `--max-entries <N>` | 测试钩子（放慢扫描 / 条目上限） |
| `--simulate-arrival <盘符> --simulate-delay <N>` | **测试钩子**：向真实的到达处理函数投递伪造事件 |

---

## 3. 输出结构 / Output layout

```
<out>\
├── _全部存储设备.md                 全局入口（多卷合并）
├── _state\                          扫描状态、断点队列、清单、心跳（非笔记）
│   ├── <盘符>_<serial8>.state.json   扫描状态 + 卷指纹 + 结构版本/收尾时间（如 E_6E8BB28F.state.json）
│   ├── <盘符>_<serial8>.queue.jsonl  断点队列（push/done 追加日志）
│   ├── <盘符>_<serial8>.inventory.jsonl  条目清单（渲染输入）
│   ├── <盘符>_<serial8>.notes.json   本工具写过的笔记清单（清理与自检的唯一依据）
│   └── fastdiskinfo-heartbeat.json   守护心跳
├── _logs\                            按天滚动的日志（保留 14 天）
└── <盘符>_<卷标或文件系统>_<serial8>\   卷目录（如 C_OS_A1B2C3D4 / F_exFAT_6E8BB28F）
    ├── <卷标识>_index.md             该盘总索引：概要 / 根文件 / 第一层 / 映射表 / 降级清单
    ├── <卷标识>_L1_<slug>.md         第 1 层目录笔记
    ├── <卷标识>_L2_<slug>.md … _L5_<slug>.md  第 2-5 层
    └── （第 6 层及更深不建笔记，全部收进第 5 层笔记的「深层」段落）
```

**空盘与已知保护目录**：全新空 NTFS 卷根下只有 Windows 自建的 `System Volume Information`（以及 `.BIN`、`found.000`），遍历它们必然拒绝访问。这类目录按名字精确识别后**只记跳过、不计枚举错误**（状态文件里的 `systemSkippedDirs`），且错误率规则要求目录样本 ≥ 20 才启用，因此空盘会正常判为完成并建出索引。其他任何拒绝访问仍严格计入 `errorDirs`，不会掩盖真实权限问题。

**常驻盘配置（config.json）**：程序只对用户**显式勾选**的常驻盘做定期刷新；配置文件默认 `<out>\\config.json`，结构为 `{ "version": 1, "persistentVolumes": [ { "serial": "30F52398", "label": "OS", "letter": "C:", "driveType": "Fixed", "addedAt": "...Z" } ] }`，身份主键是 8 位十六进制卷序列号。**首次运行**（文件不存在）时：交互环境只提示用 `--config` 配置、不自动创建；非交互环境（守护后台）写一份空配置并继续运行。**未勾选的盘保持原行为**（插入到达 → 指纹比对 → 决定是否扫），只是不参与定期刷新。配置文件损坏不会导致启动失败：只记 ERROR 并按空配置继续。查看当前配置用 `--config`（只读打印）。

**卷指纹与网盘就绪**：卷指纹是 `v2|类型|卷标|文件系统|总容量|序列号`。网络盘未就绪时总容量会读成 0，因此比较指纹时**任一侧容量为 0 就视为未知、不参与比较**，其余字段仍必须一致（两侧都非 0 且不同仍判换了盘）。这条避免了「未就绪时存 0、就绪后容量不同」导致每次重启白扫 1.4 TB。

**卷标识带卷序列号（命名方案 A）**：同一个读卡器先后插入两块 exFAT 卡时，只按「盘符 + 卷标」命名会让两块卡都叫 `E_exFAT`、第二块直接覆盖第一块。因此卷目录名、笔记前缀、状态文件/清单/断点队列文件名一律带上 8 位十六进制卷序列号（`GetVolumeInformationW` 的 `dwVolumeSerialNumber`，格式化时生成、跨插拔稳定）。取不到序列号时退化为 `na` 并写 WARN 日志，不会静默退回旧命名。

- 五层规则：第 1-5 层各一篇笔记；第 5 层笔记收纳**自身与全部更深子孙**。
- 双链四向：总索引 → 各层笔记；父笔记 → 子笔记；子笔记顶部 `上级：[[父]]`；每个文件条目 `归属 [[所在笔记]]`。
- 笔记名清洗：`[ ] # | ^ : * ? " < > \ /` 与控制字符 → `_`，截断 40 字符，重名追加 4 位稳定哈希，最终形态 `<卷标识>_L<层>_<清洗名>`。
- 每篇笔记写「原始路径」，总索引给完整映射表，便于对回真实路径。

---

## 4. 三态规则 / Three-state rules

默认 `rules.default.json`（载入顺序：`--rules <文件>` → exe 同目录 `rules.json` → exe 同目录 `rules.default.json` → 环境变量 `FASTDISKINFO_RULES` → 内置默认）：

- `FULL`：逐条列举文件（名称/大小/建立日期/格式）——**默认模式**。
- `SUMMARY`：只出汇总（文件数、总体积、子目录数），不列文件名。
- `SKIP`：只记一行「已跳过」。

匹配支持 `prefix`（目录路径前缀，必须在分隔符边界上）与 `dirname`（目录名精确匹配），支持 `except` 例外、`%USERPROFILE%` 占位展开。

**铁律**：黑名单**只匹配目录**，绝不匹配文件名，也绝不用「全路径 contains」判定——`Desktop\tmp.txt` 必须正常列出，只有 `Desktop\tmp\` 目录才会降级。

---

## 5. 扫描引擎 / Scan engines

1. **Everything 引擎**：通过 `WM_COPYDATA + EVERYTHING_IPC_COPYDATA_QUERY2W(=18)` 直接查询本机 Everything 1.5 的索引——**不加载 SDK DLL、不使用命名管道**，零外部依赖。
2. **直枚举引擎**：`FindFirstFileExW` + `FindExInfoBasic` + `LARGE_FETCH`，只读目录项元数据，从不打开文件。用于未被 Everything 索引的卷（如 CloudDrive 挂载的网盘）。
3. 降级链：Everything 未运行 / 数据库未加载 / 该卷 `totitems=0` / 查询超时 → 自动落直枚举并在日志标注原因。

实测速率参考：本地 NTFS 约 3500-4200 条/秒；CloudFS 网盘约 140 条/秒（瓶颈是网盘目录往返延迟）。

---

## 6. 已知限制 / Known limitations

详见 `DESIGN.md` 第十八节。要点：

- WMI `Win32_VolumeChangeEvent` 在受限令牌下可能被拒（自动退回 15 秒轮询）。
- 程序默认输出根是 `C:\FastDiskInfo`，该目录需部署身份可写；若部署身份无法在盘根建目录，用 `--out` 指向其它可写目录（本机实际部署口径见第 6.1 节）。
- C 盘首次全量扫描约 29 分钟（Everything 引擎，238 万条实测）。
- 大卷渲染将整棵清单读入内存，238 万条目内存峰值尚未实测。
- 无 `--force` 强制重扫（目前删 `_state\<卷>.state.json` 达到同样效果）。
- 子进程失败无退避、无并发上限。
- 索引为「快照」：卷内内容变化不会自动触发重扫，需手动重扫。

### 6.1 本机实际部署口径 / This machine's actual deployment layout

程序的**默认值仍是 `C:\FastDiskInfo`**（不做改动）；本机因为盘根目录 `C:\FastDiskInfo` 任何会话工作区都覆盖不到、且部署无法提权，实际部署到用户目录下：

| 用途 | 本机路径 |
| --- | --- |
| 输出根（索引 + `_state` + `_logs`） | `C:\DeepSeekHarness\FastDiskInfo\index\` |
| 可执行文件 | `C:\DeepSeekHarness\FastDiskInfo\FastDiskInfo.exe` |
| 规则文件 | `C:\DeepSeekHarness\FastDiskInfo\rules.json` |
| 日志目录 | `C:\DeepSeekHarness\FastDiskInfo\index\_logs\`（日志始终跟随 `--out`） |

启动命令（三个参数都要写全，`--out` 必须显式给出）：

```powershell
C:\DeepSeekHarness\FastDiskInfo\FastDiskInfo.exe --daemon --out C:\DeepSeekHarness\FastDiskInfo\index --rules C:\DeepSeekHarness\FastDiskInfo\rules.json
```

规则文件放在 exe 同目录，是因为载入顺序里「exe 同目录 `rules.json`」优先级高于内置默认，以后调规则不必改启动命令行。

---

## 7. 仓库结构 / Repository layout

| 路径 | 说明 |
| --- | --- |
| `src/` | 源码（14 个 C# 文件，.NET Framework 4.x，C# 5 语法） |
| `rules.default.json` | 默认三态规则 |
| `DESIGN.md` | 架构与设计文档（含全部实测数据、踩坑记录、上线前清单） |
| `CHANGELOG.md` | 变更记录（每步含时间/动作/文件/字节变化） |
| `docs/` | 接入片段、自查报告等文档 |
| `probe/` | 一次性的环境探针源码（Everything IPC 协议取证），非交付代码 |
| `DSH_README.md` | 本机 agent 用的工作区说明（与本文不同） |

测试数据、编译产物、日志一律不进仓库（见 `.gitignore`）。

---

## 8. 版本 / Version

`v0.1.0` —— Everything/direct 双引擎 + 五层 Obsidian 索引 + 常驻守护。
