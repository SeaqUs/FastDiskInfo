# FastDiskInfo 目录说明

本文件说明本目录（`C:\deepseekHarness_projects\FastDiskInfo`）的用途、构建与自检方式、
以及当前必须知道的运维事实。面向后续接手者，不重复源码注释里的实现细节。

当前产品版本：**beta 26.1130**（机读 `26.1130-beta`；数据格式版本另计，见 `Inventory.FormatVersion` 与 `Config.Version`）。

- 本机历史备份（`*.bak-*`、`selftest.log` 等，均不被 git 跟踪）已集中到 `_internal\local-backups\`（2026-11-30）。

## 一、这个目录是干什么的

FastDiskInfo 是一个 Windows 单可执行文件（单 exe）工具：把整卷的文件清单扫成结构化数据，
再渲染成一组 Markdown 笔记与索引，供 Obsidian 一类工具直接打开，用来回答
「这块盘里的东西都在哪、占了多少、属于什么类型」。

进程形态（都是同一个 `FastDiskInfo.exe`，靠命令行参数区分）：

| 形态 | 启动方式 | 职责 |
| --- | --- | --- |
| 守护（daemon） | `--daemon` | 常驻，按调度为每个卷派生一次子进程扫描，回收子进程时合并结果并弹气泡 |
| 单卷扫描 | `--once <盘符>` | 由守护派生，扫描一个卷、写状态与清单、渲染笔记，然后退出 |
| 托盘（tray） | `--tray` | 常驻，轮询状态文件并在托盘显示各卷进度，提供菜单入口 |
| 只渲染 | `--render <盘符>` | 不扫描，只把已有清单重新渲染成笔记与索引 |
| 自检 | `--selftest` | 跑内置自检用例，退出码 0 = 全通过 |

数据落盘位置由 `--out` 决定（默认见 `config.json`）。每个卷在 `<out>\_state\` 下有
`<盘符>_<序列号8>.state.json`（进度与计数）和 `.inventory.jsonl`（gzip 清单，第一行是
`{"v":2}` 头），笔记写在 `<out>\<盘符>_<卷标>_<序列号8>\*.md`。

## 二、构建与自检

编译环境是系统自带的 .NET Framework 编译器，**不支持 C# 6 之后的语法**
（没有局部函数、没有 `out var`），改代码时不要用新语法。

```powershell
# 构建（产物 bin\FastDiskInfo.exe），/warn:4
powershell -NoProfile -ExecutionPolicy Bypass -File build.ps1

# 内置自检（退出码 0 = 全部通过）
.\bin\FastDiskInfo.exe --selftest

# CI 同款自检（严格警告账本：未登记过的 WARN 直接判失败）
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\ci\selftest.ps1 -StrictWarnings
```

两个自检脚本的注意点：

- `build.ps1` 用 `csc.exe` 编译 28 个源文件，时长约 13~17 秒。
- **`scripts\ci\selftest.ps1` 必须保存为 UTF-8 带 BOM**。PowerShell 5.1 在中文系统按 GBK
  读「无 BOM 的 UTF-8」，中文会乱码并连带吞掉后续反斜杠，脚本直接解析失败
  （`Unexpected token`）。用编辑工具改完这个文件后要复核前三个字节是 `239,187,191`。
- `-StrictWarnings` 依赖脚本内的警告账本：新增的正常告警要先登记，否则判红。

## 三、必须知道的运维事实（2026-11 更新）

### 1. 扫描引擎：整盘必须用 direct

`config.json` 的 `scanEngine` 支持 `auto` / `everything` / `direct`。

- `direct`：自己遍历卷，逐目录枚举，写路径式队列日志，可断点续跑。
- `everything`：向 Everything 客户端分页拉结果（每页 50 万行、按 offset 翻页）。
- `auto`：有 Everything 就用它，否则退回 direct。

**整盘（C: 这类 200 万条级别的卷）必须走 `direct`。** Everything 分页需要把
结果集重复翻页重建，整盘实测会退化成 200 万行规模的结果集重建，得不偿失；
`everything` 只适合小卷或子树。

### 2. 引擎一致性闸门：跨引擎不许续跑

状态文件里的 `engine` 字段记录了上一轮是谁写的。`--resume` 时若发现状态里的引擎不是
`direct`，程序会告警并**拒绝续跑**，改为对该卷重新做一次全新的 direct 扫描。

原因：两套引擎的计数口径不同（direct 按遍历累加，everything 按拉取结果累加），
混在一起会产出「字节数超过卷容量」「目录数刚好等于旧值」这类脏结果（2026-11-28 线上事故）。
拒绝续跑的代价是一次全量重扫，比留下脏数据便宜。

### 3. 收尾一致性闸门：符合条件就判 `interrupted`

一次扫描结束时，程序会把计数器与卷的真实容量、已完成目录数做一致性校验。命中任一条就
把状态降级为 `interrupted`（绝不写 `complete`）：

- `bytes` > 容量 × 1.05（多算了，物理上不可能）
- `files + folders` < 已完成目录数（条目比目录还少，说明计数丢了）

判读：`interrupted` 不是异常退出，是「这轮数据不可信，别拿它覆盖既有索引」的显式表态。

### 4. 退出码怎么看

| 退出码 | 含义 | 该做什么 |
| --- | --- | --- |
| 0 | 正常 | 无需处理 |
| 1 | 扫描未完成（partial） | 看状态文件的 `lastError` |
| 9 | 清单缺失，跳过渲染 | 先跑完扫描再 `--render` |
| 11 | 建不起 Everything 客户端 | 小卷才用 everything；整盘改 direct |
| **16** | **续跑被拒（interrupted）** | 正常表现：引擎不一致 / 卷指纹变化 / 子树不一致。程序已写成 interrupted 并会重新全量扫描，不需要人工干预；只有当它反复出现时才去查是不是盘换了或配置被改 |
| 17 | 渲染被拒（清单不可信） | 清单不可读或没有有效行；重扫 |

### 5. 日志与气泡开关

- `config.json` 的 `scanNotify`（默认 `true`）控制是否弹扫描结束气泡。
- **`--no-notify` 现在对守护也生效**（此前只有单次扫描认这个参数，守护仍会弹），
  两者合并规则收在 `ScanNotify.ResolveEnabled`：配置默认开，`--no-notify` 一律优先。
  自检用例 `[NOTIFY] resolve-enabled` 覆盖这条。
- 气泡文案分三段显示耗时：`扫描 / 续扫`、`索引渲染`、`合计`。
  索引渲染不足 5 秒不单独显示（避免「索引渲染 0 秒」的噪音）；旧状态文件缺
  `scanStartedAt` / `renderedAt` 字段时退回单项「用时」，绝不显示 0 或负数。
- 日志路径 `<out>\_logs\fastdiskinfo-YYYYMMDD.log`，单文件上限 16 MB 自动滚动，
  超过 14 天的自动清理。
- 守护的 stdout 若由外部重定向到文件（例如守护脚本里的 `-RedirectStandardOutput`），
  该文件**不在本程序的管理范围内**，不会滚动也不会清理，需要外部脚本自己处理。

### 6. 托盘读配置的注意点

托盘每 2 秒轮询一次状态文件。历史上每次轮询都无条件读一遍 `config.json` 并打一行
`[config] 已读取配置`，一天能刷出几万行日志。现在改为「指纹缓存」：
只有配置文件的 `LastWriteTimeUtc + 长度` 变化时才真正读盘。
改配置后无需重启托盘，最多等 2 秒；用 `--selftest` 的 `[CONFIG] cached-load`
与 `save-refreshes` 两个用例可以验证缓存既生效又会失效。

配置文件被写坏（JSON 解析失败）时，程序会先另存一份
`<name>.bak-YYYYMMDD-corrupt`，再走「按默认配置继续」，不会覆盖掉损坏的原文件。

## 四、部署注意事项

**构建已改为确定性（2026-12-01）。** 历史事实：.NET Framework 自带的老 `csc.exe`
（`C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe`，文件版本 14.8.10001.0）**不支持 `/deterministic`**
——实测直接报 `CS2007: 无法识别的选项`，它产出的 exe 每次重建的时间戳与模块 MVID 都不同，字节数和 SHA-256 都会变。
现在的 `build.ps1` 按下列顺序寻找**支持 `/deterministic` 的 Roslyn 版 csc**：① 环境变量 `FD_CSC`；
② Visual Studio / Build Tools 的 `MSBuild\Current\Bin\Roslyn\csc.exe`（本机实测路径
`C:\Program Files (x86)\Microsoft Visual Studio\18\BuildTools\MSBuild\Current\Bin\Roslyn\csc.exe`，
文件版本 5.900.26.35703）；③ `Framework64\*\Roslyn\csc.exe`。找到就用 `/deterministic` 编译，并在构建输出里
打印 `deterministic` 与 sha256；**找不到才退回老 csc，并显式打印「本次构建不确定」的警告**，绝不假装确定。

因此：

- 同一台机器、同一份源码、同一输出路径，**两次干净重建的 exe 字节数与 SHA-256 完全相同**（2026-12-01 实测：
  连续两次 `build.ps1` 都是 352,256 字节 / `DC8831B779ECB60012A44351DC11D712D22A73C1E097D39BED5728D17E73333A`）。
  注意输出路径本身也是输入：Roslyn 把输出文件名写进模块名，换个输出文件名必然得到不同字节，那不算「不确定」。
- **跨机器仍不要拿 SHA 当验收标准**：不同版本的 Roslyn 产出的字节不同，本机与 CI runner 的编译器版本并不相同。
- 部署时若守护与托盘都在跑，先停掉再替换 exe，否则文件被占用替换失败。
- 部署目录（例如 `C:\FastDiskInfo`）里的 `rules.json`、`config.json`、`index\` 是**线上数据**，
  测试或基准测量一律用 `--out` 指向临时目录 + 复制出来的清单副本，不要直接对线上目录跑。

## 五、本目录的测试痕迹

- `bin\` 是构建产物，`out-test\` 是自检/回归用的输出目录，都可随时重建。
- 源码备份约定：`<文件>.bak-<YYYYMMDD>-pre<用途>`，例如
  `src\Config.cs.bak-20261128-preTrayPoll`。改动前先备份，确认无误后再删。
- `tmp\` 为临时产物（已被 git 忽略），基准测量的日志与对照脚本都放这里。

---

最后编辑时间：2026-12-01 19:40（北京时间）
