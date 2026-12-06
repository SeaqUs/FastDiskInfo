# FastDiskInfo

> 把本机每一块磁盘的完整目录树，变成一份可以直接在 Obsidian 里翻的 Markdown 笔记库。

一句话定位：**本机磁盘全量索引 -> Markdown 笔记**，供 Obsidian 等 Markdown 工具检索、双链跳转与关系图。

索引只记录**文件大小、建立日期、名称、格式**这类元数据，**从不读取、也从不写入任何文件内容**。

- 平台：Windows x64（只依赖系统自带的 .NET Framework 4.0 或更高版本）
- 形态：**单个 exe，零外部依赖**，拷过去就能用（命令行程序，参数见第 4 节）
- 许可：**PolyForm Noncommercial 1.0.0**（source-available，非开源；见 [LICENSE](LICENSE)）
- 版本：**1.0.0**（正式版 / stable release；机读版本号 `1.0.0`）

## 下载使用

1. 打开本仓库的 **Releases** 页面，下载 `FastDiskInfo.exe` 与同页的 `SHA256SUMS.txt` 校验文件。
2. 校验（可选但推荐）：`certutil -hashfile FastDiskInfo.exe SHA256`，与 `SHA256SUMS.txt` 里的值逐字比对。
3. 把 `FastDiskInfo.exe` 放到一个固定目录（例如 `C:\FastDiskInfo\`），双击即可：出现托盘图标并弹出设置窗口。
4. 无需安装、无需安装包、**不需要管理员权限**、不写系统目录；依赖只有系统自带的 .NET Framework 4.0 或更高版本（Windows 10/11 已内置）。

> 当前是 **v1.0.0 正式版**：命令行参数与配置项在本版本内保持稳定；索引格式仍带格式版本号（`Inventory.FormatVersion`），
> 跨版本升级时程序会自行判断要不要重建状态，但仍建议升级前先备份 `<out>` 目录。

---

## 1. 特性

| 特性 | 说明 |
|---|---|
| 单 exe 零依赖 | 一个 `FastDiskInfo.exe` 走遍天下：不装运行库、不写系统目录、不需要管理员权限、不需要任何安装脚本 |
| 增量扫描 | 每个目录都记录扫描状态，已经扫过的目录不再重复枚举，中断后下次接着扫 |
| 常驻盘配置 | 勾选哪几块盘需要长期跟踪，只有它们参与定期刷新；没勾的盘仍然会在插入时按指纹判断要不要扫 |
| 层数可配 | 笔记细化到第几层目录可以调（`--depth 1..5`），更深的目录折叠进上层笔记 |
| 扫完提示 | 扫描结束时在右下角弹一次约 10 秒的托盘气泡（完成 / 部分完成 / 失败三种文案，同一轮多卷合成一条）；配置 `scanNotify` 或设置页勾选框可关；`--no-notify` 可临时压掉 |
| 三态托盘 | 托盘图标三种状态：未配置常驻盘（警示）/ 空闲（青）/ 正在扫描（琥珀），悬停显示当前状态 |
| WMI 卷事件 | 监听卷的到达与移除：插盘自动识别并扫描，拔盘自动收尾；WMI 不可用时自动退回轮询 |
| 断点续扫 | 扫描状态写在 `<out>\_state`，进程被杀、机器重启之后可以用 `--resume` 续上 |
| 双引擎 | Everything 的 IPC 直查（最快，需要 Everything 正在运行）与系统 API 直枚举（零依赖），自动降级 |
| Obsidian 友好 | 笔记之间用 `[[双链]]` 互连，`--verify-links` 可以机械校验每条链接是否解析得到 |
| 三态降级规则 | 系统目录、回收站之类可以只出汇总（`summary`）或整段跳过（`skip`），规则文件可自行编辑 |
| 开机自启 | exe 自己写 `HKCU` 的 Run 键，即装即用、随时可撤，不需要安装脚本、快捷方式或提权 |
| 分段耗时气泡 | 守护气泡把「扫描 / 索引渲染 / 合计」分三段显示，续跑时明确写「续扫」；渲染不足 5 秒不单列，历史状态缺这些字段时退回单项「用时」，绝不显示 0 或负数 |
| 索引未生成显式上报 | 扫描完成但渲染被拒 / 清单缺失 / 抛异常 / 唯一性自检失败时，状态文件写 `indexError`，气泡正文写「索引未生成」并把标题升级为警告，不会假装成功 |
| 清单损坏保护 | 清单重写前校验（0 字节或条目变少就拒绝替换并保留旧清单），损坏的清单不会被用来覆盖既有索引，渲染阶段直接拒绝而不是崩进程 |
| 续跑一致性闸门 | 两道闸门：字节数超过卷容量 5% 余量、或 `文件+目录` 少于已完成目录数时判 `interrupted`；跨引擎（Everything ↔ direct）一律拒绝续跑，改为全新直枚举 |

## 2. 五分钟快速开始

1. **下载**：拿到 `FastDiskInfo.exe`（Release 页面的产物，或按第 9 节自行编译）。
2. **放到一个固定目录**，例如 `C:\FastDiskInfo\FastDiskInfo.exe`。放好之后不要再随手挪动——索引状态、日志、开机自启项都以这个路径为基准。
3. **双击 exe**：通知区域出现托盘图标，同时弹出设置窗口。
4. **勾选常驻盘**：在设置窗口里勾选要长期跟踪的盘（例如系统盘），保存；顺手把「开机自启」勾上更好。
5. **让它开始工作**：索引由常驻守护进程完成，而托盘本身只负责显示与配置——
   - 勾了「开机自启」：下次登录自动开始；
   - 想立刻开始：`FastDiskInfo.exe --install-autostart` 之后再手动跑一次，或者直接 `FastDiskInfo.exe --daemon --out C:\FastDiskInfo`。
6. 扫描完成后索引就在 `<out>` 目录下（默认 `C:\FastDiskInfo`）。用 Obsidian 把 `<out>` 打开为仓库，从 `_全部存储设备.md` 开始翻。

> 想先用控制台向导（而不是图形窗口）勾选常驻盘：`FastDiskInfo.exe --config-wizard`。
> 只想看看它扫得对不对、不要常驻：`FastDiskInfo.exe --once C: --out D:\FastDiskIndex`。

只想先看看它扫得对不对，可以只扫单盘、不常驻：

```powershell
FastDiskInfo.exe --once C: --out D:\FastDiskIndex
```

环境自检（不碰任何真实数据，只验证运行环境与内部用例，全绿退出码 0）：

```powershell
FastDiskInfo.exe --selftest
```

## 3. 开机自启（像其他软件那样，不需要任何脚本）

开机自启由 exe 自己写注册表完成，写的是当前用户的
`HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Run`，
**不需要管理员权限**，也不需要安装脚本、批处理文件或启动文件夹快捷方式。

```powershell
# 安装（可重复执行：内容没变就是空操作，内容不同则覆盖）
FastDiskInfo.exe --install-autostart

# 查看当前状态（只读，不改任何东西）
FastDiskInfo.exe --autostart-status

# 取消
FastDiskInfo.exe --uninstall-autostart
```

也可以完全不碰命令行：右键托盘图标 -> **设置常驻盘…** -> 勾选 **「开机自启 / Start with Windows」** -> 保存。

安装后写入的注册表值形如：

```
值名：FastDiskInfo
值数据："C:\FastDiskInfo\FastDiskInfo.exe" --daemon --out "C:\FastDiskInfo"
```

其中 `--out` 用**当前实际生效的输出根**（命令行显式给的值 > `config.json` 里的 `outRoot` > 内置默认 `C:\FastDiskInfo`），
因此索引目录换过位置时，重新执行一次 `--install-autostart` 就会把 Run 值同步刷新。

想临时关掉但保留配置：打开**任务管理器 -> 启动**页，把 `FastDiskInfo` 这一项禁用即可；想彻底去掉就执行 `--uninstall-autostart`。

## 4. 命令行参数

参数顺序无关，模式和选项可以混着给。

### 4.1 运行模式（通常只给一个）

| 参数 | 作用 |
|---|---|
| **（不带任何参数）** | **启动托盘图标，并立即弹出设置窗口**——普通用户双击 exe 走的就是这条路 |
| `--help` / `-h` | 显示帮助 |
| `--version` / `-v` | 显示版本 |
| `--selftest` | 环境自检与内部用例，全绿退出码 0；不带 `--out` 时自动改用可写的临时输出根 |
| `--once <盘符>` | 扫一遍这块盘，渲染完就退出 |
| `--daemon` | 常驻守护：启动扫一次 + 监听卷事件 + 按时刷新常驻盘 |
| `--tray` | 托盘图标 + 设置窗口（常驻盘 / 索引目录 / 层数 / 开机自启）；只起托盘、不自动弹窗 |
| `--render <盘符>` | 不重新扫描，只用已有清单重新渲染 Markdown |
| `--verify-links` | 机械校验所有 Obsidian 双链，报出解析不到的目标 |
| `--config [路径]` | 不带值：只读打印当前配置并退出；带值：使用指定的配置文件 |
| `--config-wizard` | 交互式勾选常驻盘（需要交互式控制台；首次运行不预勾任何盘） |
| `--install-autostart` | 安装开机自启（写 HKCU 的 Run 键，幂等） |
| `--uninstall-autostart` | 取消开机自启（本来没装也返回 0，不算错误） |
| `--autostart-status` | 只读打印：是否已安装、值数据、指向的 exe 当前是否存在 |

### 4.2 常用选项

| 参数 | 默认 | 说明 |
|---|---|---|
| `--out <目录>` | `C:\FastDiskInfo` | 输出根目录：索引、`config.json`、`_state`、`_logs` 都在它下面 |
| `--no-notify` | 关 | 扫描完成后不弹气泡（守护给子进程用它，改由守护合并后统一弹一条） |
| `--depth <N>` | `5` | 笔记层数 `1..5`；真实深度大于 N 的目录不单独建笔记，文件并入上层笔记 |
| `--max-age-hours <N>` | `0`（禁用） | 定期刷新阈值（小时）：**常驻盘与网盘**都按它复查（本机守护用 `360` = 15 天）；非常驻盘靠指纹里的可用空间变化即时触发 |
| `--network-rescan-hours <N>` | 已废弃 | 网盘不再按它复查（改由 `--max-age-hours` 管辖）；参数仍可解析，启动时打一行 WARN |
| `--network-debounce-secs <N>` | `600` | 网络卷事件的去抖时间 |
| `--engine auto\|everything\|direct` | `auto` | 扫描引擎；`auto` 会先探测 Everything 能否索引该卷，不能就落直枚举 |
| `--page <条数>` | `8000` | Everything 每页条数（实测安全区间 4000-16000，再大会超时） |
| `--timeout <毫秒>` | `15000` | 单次查询超时 |
| `--rules <文件>` | 内置默认规则 | 三态降级规则文件（`full` / `summary` / `skip`） |
| `--no-render` | 否 | 扫描后不渲染 |
| `--force-render` | 否 | 清单被判为不可信时也强制渲染（人工确认后才该用） |
| `--resume` | 否 | 续跑上一次未完成的直枚举。**只在状态由同一引擎写下时续跑**：状态被另一引擎（Everything 分页）写过时一律改为全新直枚举——两套口径混算会把脏计数当结果（2026-11-28 线上 C: 事故：bytes 1.29 TB 超过该卷 488 GB、文件数少 21%）。收尾前还有一致性闸门：字节数超过卷容量（+5%）或计数少于已扫目录数时判 `interrupted`，交给守护重扫。**清单文件本身也有闸门**：续写时若重写产出 0 字节、或条目数比旧清单少，一律拒绝替换、保留旧清单并报错（`[inventory]` ERROR），该轮不得标 `complete`；清单读不出或 0 条而队列已有 done 记录时同样改为全新直枚举（强杀会让清单没落盘，续跑会永久丢条目） |
| `--subtree <相对路径>` | 空（整盘） | 只扫盘内某个子树；必须相对盘根，绝对路径会被拒绝 |
| `--include <C:,D:>` | 空 | 守护只管理列出的卷 |
| `--no-inventory` | 否 | 不写清单文件 |
| `--flush-dirs <N>` / `--flush-secs <N>` | `500` / `10` | 每 N 个目录或每 N 秒把进度落盘一次。越密越安全（被杀时丢得少）但越慢：实测 60,000 文件 / 1,800 目录同一子树，默认 `500/10` 用时 **9.09 s（3 次落盘）**，`2000/30` 用时 **7.17 s（0 次落盘）**，而 `1/1` 因为每个目录都 fsync 变成 **49.41 s（1,801 次落盘，慢 5.4 倍）**。机械盘、网盘这类慢介质上建议放大到 `2000/30`；**不要设成 `1/1`** |
| `--engine <auto\|everything\|direct>` | `auto` | 强制扫描引擎。**整盘扫描建议 `direct`**：Everything 分页在整盘上每页都要重建数百万条结果集（实测 C: 跑 27 分钟只推进 38 MB 索引，Everything 同时吃满单核），直枚举同卷约 245–270 秒 |
| `--scan-threads <N>` | `min(4, CPU)` | 并行目录枚举的线程数；`1` = 完全串行。只并行「目录列举」，journal / 清单 / 计数的写入顺序不变。实测本机 C 盘整盘（2.46M 条目、485.9 GB、`--engine direct`）**245.5 s → 223.6 s（约 -9%）**，同配置两次相差可达 10%，说明 SSD 上真正的瓶颈是清单 gzip 压缩与 journal 落盘；机械盘与网盘上收益预期更明显，写盘不吃紧时可试 8 |
| `--progress-secs <N>` | `5` | 进度输出间隔 |
| `--poll-secs <N>` / `--heartbeat-secs <N>` | `15` / `10` | 守护轮询与心跳间隔 |
| `--debounce-secs <N>` | `60` | 常规卷事件的去抖时间 |
| `--startup-delay <N>` | `20` | 守护启动后延迟多久开始首次扫描（秒） |
| `--no-startup-scan` | 否 | 守护启动时不扫描，只等卷事件 |
| `--no-wmi` | 否 | 关闭 WMI 卷事件监听（退回纯轮询） |
| `--offpeak-only` | 否 | 预留开关，当前不改变行为 |

### 4.3 内部与测试开关（正常使用不需要）

`--fingerprint <值>`（守护传入的卷指纹）、
`--full-count [--drive C:]`、`--max-pages <N>`、`--max-entries <N>`、`--slow-ms <N>`、`--child-stuck-seconds <N>`、
`--simulate-arrival <盘符>`、`--simulate-wmi-arrival <盘符>`、`--simulate-removal <盘符>`、`--simulate-delay <N>`、
`--no-phantom-filter`、`--fake-serial <值>`、`--fake-label <值>`、`--legacy-tag`、`--export-tray-icons <目录>`。

> 注：守护拉起子进程用的是 `--once <盘符> --out … --no-notify …`，**没有** `--child` 这个开关
> （早期文档里写过，代码中从未实现，已从本表删除）。

这些是给自己验红绿、构造故障用的钩子，生产环境不要使用。

## 5. 配置文件 `config.json`

位置：`<out>\config.json`。用 `--config <路径>` 可以指到别处；**配置文件的存放位置不受它内部 `outRoot` 影响**，
所以改 `outRoot` 不会把配置本身搬走（避免「改了一处下次就找不到自己的配置」）。

```json
{
  "version": 1,
  "outRoot": "C:\\FastDiskInfo",
  "indexDepth": 5,
  "index": { "staleKeep": 1, "staleMaxAgeDays": 7 },
  "persistentVolumes": [
    {
      "serial": "12345678",
      "label": "OS",
      "letter": "C:",
      "driveType": "Fixed",
      "addedAt": "2026-11-22T09:43:00Z"
    }
  ]
}
```

| 字段 | 类型 | 默认值 | 说明 |
|---|---|---|---|
| `version` | 整数 | `1` | 配置结构版本 |
| `outRoot` | 字符串 | 空（= 内置默认 `C:\FastDiskInfo`） | 索引输出根。留空表示用默认值；优先级：命令行 `--out` > 本字段 > 内置默认 |
| `indexDepth` | 整数 | `5` | 笔记层数，取值 `1..5`，越界会被夹到范围内；命令行 `--depth` 优先 |
| `scanEngine` | 字符串 | `auto` | 守护启动扫描时用哪个引擎：`auto` = 整盘强制直枚举、子树保留原判定；`everything` / `direct` = 一律按该值。只影响守护 spawn 的子进程，手工 `--once` 的默认行为不变 |
| `scanNotify` | 布尔 | `true` | 扫描完成时是否弹托盘气泡；缺少该键的旧配置按 `true` 处理，设置页勾选框与它同步 |
| `persistentVolumes[]` | 数组 | 空 | 常驻盘列表，每一项代表一块被长期跟踪的卷 |
| `persistentVolumes[].serial` | 字符串 | — | 8 位十六进制卷序列号，**卷的身份主键**：盘符变了也认得出来 |
| `persistentVolumes[].label` | 字符串 | — | 卷标，只用于生成可读的目录名与显示 |
| `persistentVolumes[].letter` | 字符串 | — | 记录时的盘符，仅作参考，每次都会重新解析 |
| `persistentVolumes[].driveType` | 字符串 | — | 卷类型：`Fixed` / `Removable` / `Network` 等 |
| `persistentVolumes[].addedAt` | 字符串 | — | 加入时间（ISO 8601，UTC） |
| `index.staleKeep` | 整数 | `1` | 同一旧卷目录名（即同一块盘的前几代）下最多保留几个 `.stale-*` 归档目录，`0` = 全删。负数按缺省处理并记 WARN |
| `index.staleMaxAgeDays` | 整数 | `7` | `.stale-*` 归档目录的最大保留天数，超过即删，`0` = 不按年龄删。负数按缺省处理并记 WARN |

### 5.1 归档目录 `.stale-*` 的回收

卷身份用「卷序列号」而不是盘符，所以**盘符变了不会产生垃圾目录**；只有**同一块盘换了卷标**时，渲染会把旧卷目录整目录改名归档成
`<旧卷目录名>.stale-yyyyMMdd-HHmmss`。这类目录全仓**没有任何读取方**（笔记巡检显式跳过 `.stale-`），旧目录与新目录是同一块物理盘的前后两代，
新的一代已完整落盘，因此留着只会白占空间（本机实测一份 C: 归档 141.51 MB）。

回收规则（每轮渲染收尾执行，配置项见上表）：

1. **本轮刚归档的那一个**：在本轮新卷目录完整写完（渲染成功）之后**直接删除**，不再保留。渲染失败时反过来——保留旧的一代，因为新目录可能不完整，
   此时日志会留一条 WARN 说明它被保住了。
2. **历史遗留**：扫 `<out>` 顶层的 `*.stale-*`，同一旧卷目录名下按最后写入时间保留最新 `index.staleKeep` 个，并删除超过
   `index.staleMaxAgeDays` 天的。
3. **绝不触碰**：非 `.stale-` 后缀的目录、真实卷目录、`_state`、`_logs`、`config.json`，以及下划线开头的保留名（即使名字里含 `.stale-`）；
   只扫顶层、不递归，子目录里的同名目录一律不碰。
4. 统计进渲染日志：`deleted` / `kept` / `freed`（释放字节数）/ `failed`（删除失败数）。删除失败只告警并计数，绝不影响渲染结论。


首次运行（配置文件不存在）时：交互环境只提示用 `--config` / 托盘设置去配置，不自动创建；
非交互环境（守护后台）会写一份空配置并继续运行。**配置文件被手工改坏也不会导致程序起不来**：
解析失败只记一条 ERROR，并按空配置继续。

## 6. 索引产物结构

输出根 `<out>` 下大致是这样：

```
<out>\
├── config.json                        配置
├── _全部存储设备.md                    全局入口（一份），链到每块盘的总索引
├── _state\                            扫描状态（不是笔记）
│   ├── <卷tag>.state.json              扫描状态 + 卷指纹 + 结构版本 / 收尾时间
│   ├── <卷tag>.queue.jsonl             断点队列（push / done 追加日志）
│   ├── <卷tag>.inventory.jsonl         条目清单（渲染输入）
│   ├── <卷tag>.notes.json              本工具写过的笔记清单（清理与自检的唯一依据）
│   └── fastdiskinfo-heartbeat.json    守护心跳（托盘与外部靠它判断是否在跑）
├── _logs\                             按天滚动的日志（保留 14 天）
└── <卷tag>\                           卷目录，例如 exFAT_6E8BB28F（不含盘符）
    ├── <卷tag>_index.md               该盘总索引：概要 / 根文件 / 第一层 / 映射表 / 降级清单
    ├── <卷tag>_L1_<slug>.md           第 1 层目录笔记
    ├── <卷tag>_L2_<slug>.md …          第 2-5 层
    └── （第 6 层及更深不建笔记，全部收进第 5 层笔记的「深层」段落）
```

要点：

- **卷 tag 里没有盘符（2026-12-03 起）**：卷身份是卷序列号，不是盘符——盘符会变（今天 E、明天被占用变 F），旧的 `<盘符>_<卷标>_<serial8>` 命名每变一次盘符就多留一个 `.stale-*`。现在的规则：
  - 正常：`<清洗后卷标或文件系统>_<serial8>`，例如 `exFAT_6E8BB28F`；
  - 序列号取不到（`na`）或全 0：`<卷标>_<总容量GB>G_<文件系统>`，例如 `P123_31G_exFAT`（容量向上取整）；
  - 两块盘仍撞名时追加 `_2`、`_3`…（同一输出根内确定性地取第一个空槽或本盘自己的槽）。
  - 目录名、笔记文件名前缀、笔记里的 `[[双链]]` 目标、`_state` 下的状态/队列/清单/笔记清单键、`_state\volumes\<卷tag>.frag` 全部由同一个 tag 派生。
- **旧索引一次性迁移**：`FastDiskInfo.exe --migrate-index-names --out <out>` 会把旧格式的整套名字搬到新格式（目录名、目录内 `.md` 文件名前缀、`.md` 里的 `[[链接]]` 目标、`_state` 里的四类文件键、`.frag` 及内容）。它是幂等的（新格式不会再次匹配），先跑 `--migrate-index-names --dry-run` 可只打印计划、磁盘零改动（该命令自身只会在 `_logs` 写一行日志）。旧命名时代按盘符留下的孤儿状态文件（如 `E.state.json`）**不会被删**，只在日志里 WARN 列出，交人判断。目录改名时若目标已存在，会先把目标备份成 `<目标>.premigrate-<时间戳>` 再就位，绝不覆盖。
- **折叠规则**：只有 `full` 状态、且真实深度落在 `1..--depth` 的目录才有自己的笔记；更深的目录与文件全部写进第 N 层那篇笔记的「深层」段落。层数给 1 就是「每盘一篇总索引 + 第一层目录各一篇」。
- **双链四向**：总索引 -> 各层笔记；父笔记 -> 子笔记；子笔记顶部 `上级：[[父]]`；每个文件条目标注 `归属 [[所在笔记]]`。笔记名会清洗掉 `[ ] # | ^ : * ? " < > \ /` 等字符、截断 40 字符、重名补 4 位稳定哈希。
- **三态降级**：`full` 逐条列文件（默认）；`summary` 只出文件数 / 总体积 / 子目录数，不列文件名（适合系统目录）；`skip` 只记一行「已跳过」。规则里 `prefix` 按目录路径前缀匹配、`dirname` 按目录名精确匹配，支持 `except` 例外，并支持 `%USERPROFILE%`（或 `${USERPROFILE}`）占位——会在解析时展开成当前用户目录，所以默认规则对任何账号都成立。**铁律：只匹配目录，绝不匹配文件名**，也绝不用「全路径 contains」判定——`Desktop\tmp.txt` 必须正常列出，只有 `Desktop\tmp\` 目录才降级。
- 规则载入顺序：`--rules <文件>` -> exe 同目录 `rules.json` -> exe 同目录 `rules.default.json` -> 环境变量 `FASTDISKINFO_RULES` -> 内置默认。
- `*.stale-<时间戳>\` 是命名方案或指纹变旧之后留下的旧目录，确认没用了可以直接删。
- 用 Obsidian 把 `<out>` 直接打开为仓库即可，`.obsidian` 会自己生成。

### 6.1 索引迁移包（把索引搬到另一台机器）

一台机器已经有索引、另一台什么都没有时，用迁移包搬过去，不用在第二台重扫整盘：

```bat
REM 导出（只读源索引，写完立刻回读校验）
FastDiskInfo.exe --export-index F:  D:\F.fdipkg          REM 单盘包（也可以写卷 tag：--export-index exFAT_6E8BB28F）
FastDiskInfo.exe --export-index all D:\all.fdipkg        REM 全量包

REM 导入（先 dry-run 看计划）
FastDiskInfo.exe --import-index D:\all.fdipkg --out C:\FastDiskInfo --dry-run
FastDiskInfo.exe --import-index D:\all.fdipkg --out C:\FastDiskInfo
```

- **包格式**：zip（store 模式，不压缩，只用 .NET 4.0 自带能力），内含 `manifest.json` 和每卷的
  `volumes\<卷tag>\inventory.jsonl`、`volumes\<卷tag>\state.json`、`volumes\<卷tag>\notes\*.md`、`<卷tag>.frag`。
  `manifest.json` 记录 `formatVersion` / `toolVersion` / `exportedAt` / `sourceMachine` / `manifestDigest`，
  以及每卷的 `fingerprint{serial, fs, totalBytes, label}`、`tag`、`builtAt`、`entries`、`notes` 和逐文件 `{name, bytes, sha256}`。
- **不打包**：`_logs`、`_state\trash`、`.stale-*` / `.preimport-*` / `.premigrate-*` 这些归档目录，以及其它卷的内容。
- **匹配只认指纹**（序列号 + 文件系统 + 总容量 + 卷标），不认盘符、不认目录名：A 机的 E 盘到 B 机变成 G 盘照样对得上；
  命中时用**本机**引擎按本机卷信息算出的 tag 落地。盘不在场时也能导入，落地为包里的 tag，并在报告里标注「该卷当前未插入」。
- **校验**：格式版本、`manifestDigest`（manifest 自身被改过就拒绝）、`tag` 必须与指纹推导一致（篡改 serial 会让两者对不上而被拒）、
  每个包内文件的长度与 SHA-256。
- **冲突**（目标已存在）：`--on-conflict skip`（缺省，不动现有，只报告）/ `replace`（先把现有备份成 `<tag>.preimport-<时间戳>` 再写）/
  `keep-both`（新数据落到 `<tag>.imported-<时间戳>`）。**任何模式都不会静默覆盖。**
- **导入即基线**：落地后写一份 `<tag>.import.json`（指纹 + 导入时间 + 来源包 + `"trusted": true`），状态文件里的
  `scanState` 与指纹已齐，下次扫描按指纹命中走增量，不再全量重扫。
- 退出码：`0` 成功 / `8` 有失败 / `64` 参数错误。

### 渲染规模控制 / Render scale

笔记层数由 `--depth 1..5` 控制（优先级：`--depth` > `config.json` 的 `indexDepth` > 内置默认 5）。层数越少，独立笔记文件越少，更深的内容折叠进祖先笔记。

实测对比（同一份清单，8,657 个文件、326 个目录，本机样本、仅供参考）：

| `--depth` | 笔记数 | 产出 md 文件 | 产出总字节 |
| --- | --- | --- | --- |
| 2 | 47 | 48 | 约 902 KB |
| 5（默认） | 147 | 124 | 约 921 KB |

两点结论：**降层数主要减少文件数，几乎不减少字节数**——链接都集中在每个卷的 `*_index.md` 里（本机 C 盘实测单个 index 有 31,201 条链接），所以「5,000 个小文件的元数据压力」远大于它们的体积本身；如果你在意的是文件数（SSD 元数据、同步工具开销），降 `--depth` 是最直接的办法。显式给出 `--depth` 时，渲染不再把「本轮笔记数少于上一轮」当成清单损坏而拒绝（只有清单缺失/为空/格式异常才拒绝）。

Note depth is set with `--depth 1..5` (explicit `--depth` beats `config.json`'s `indexDepth`, which beats the built-in default of 5). A lower depth writes fewer standalone notes and folds deeper content into its ancestors. Measured on the author's machine for one inventory (8,657 files, 326 directories): depth 2 gives 47 notes / 48 md files / ~902 KB, depth 5 gives 147 notes / 124 md files / ~921 KB — **a lower depth cuts the number of files far more than the number of bytes**, because the links live in each volume's `*_index.md`. An explicit `--depth` is no longer refused when this run plans fewer notes than the previous one.

## 7. 常见问题

**第一次扫描很慢？**
正常。第一次是全量枚举，之后交给增量与定期刷新。参考速率：本地 NTFS 约 3500-4200 条/秒（Everything 引擎），网盘等网络卷受目录往返延迟限制约 140 条/秒；系统盘首次全量实测约 29 分钟（238 万条）。想先试试手感就 `--once D: --out <临时目录>` 扫一块小盘，或者用 `--subtree` 只扫一个子目录。

**网络盘为什么不自动复查？**
网络盘的可达性与内容变化既慢又不可靠，频繁探测会把共享盘拖垮。所以网盘**不再做小时级复查**：它与常驻盘同一口径，只按 `--max-age-hours` 周期复查（本机守护设 360 小时 = 15 天），平时完全被动：等卷事件或到点才动。旧的 `--network-rescan-hours` 已废弃（仍可解析，只打一行 WARN）。

**`--max-age-hours` 到底管什么？**
管**常驻盘与网盘的定期刷新**：索引超过 N 小时就重扫一遍，`0` 表示不按时间刷新（默认）。它**不作用于**非常驻的固定盘/可移动盘——那些盘靠指纹末字段（可用空间）一变就即时重扫；也不影响插拔事件触发的即时扫描。**网盘禁止设为常驻盘**，但它仍由本参数管辖。

**索引到底在哪？**
在 `<out>` 下，默认 `C:\FastDiskInfo`。不确定当前生效值就查两处：`FastDiskInfo.exe --config`（只读打印当前配置）或托盘设置窗口里的「索引输出目录」。

**内容改了为什么索引没变？**
索引是**快照**：卷内文件变化不会自动触发重扫。要么删掉 `_state\<盘符>_<serial8>.state.json` 让它重扫，要么设一个 `--max-age-hours` 让常驻盘按时刷新，要么换 `--out` 重扫。

**能扫 Linux / macOS 的盘吗？**
只能读 Windows 能挂载、有盘符且能枚举的卷。ext4 之类 Windows 不认的文件系统读不了。

**会不会把整盘文件名都塞进笔记、把 Obsidian 撑爆？**
用 `--depth` 控制笔记数量，用三态规则把系统目录降级成汇总或跳过。默认规则已经处理了 `Windows`、`Program Files`、`ProgramData`、回收站、卷影类目录。

**怎么彻底卸载？**
四步：① `FastDiskInfo.exe --uninstall-autostart`（或在任务管理器「启动」页禁用那一项）；② 托盘图标 -> 退出，确认进程不再运行；③ 删掉输出目录（索引 + 配置 + 日志都在里面）；④ 删掉 exe 本身。程序不装服务、不写系统目录、不留注册表垃圾。

## 8. 已知限制

- 索引是快照式：卷内容变化需要靠定期刷新或手动重扫来更新。
- WMI 卷事件在受限令牌下可能被拒绝，此时自动退回 15 秒轮询。
- 大卷渲染会把整棵清单读进内存，内存峰值随条目数增长。
- 没有 `--force` 强制重扫开关（删 `_state\<卷>.state.json` 等效）。
- 子进程失败后没有退避与并发上限。
- 输出根需要部署身份可写；盘根不可写时用 `--out` 指到别的可写目录。

## 9. 开发

### 9.1 编译

只需要 .NET Framework 自带的 64 位 `csc.exe`：没有 MSBuild、没有 NuGet、没有第三方包。

```powershell
$src   = "<仓库路径>\src"
$files = Get-ChildItem "$src\*.cs" | ForEach-Object { $_.FullName }
& "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /platform:x64 /optimize+ /warn:4 /target:exe `
   /r:System.Management.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll /out:"<输出目录>\FastDiskInfo.exe" $files
```

预期输出「0 警告 0 错误」。两个容易踩的点：

- **必须是 `/target:exe`，不能是 `/target:winexe`**，否则 `--selftest` 没有控制台输出，等于看不见自检结果。
- **源文件用通配收集，不要手写清单**：手写清单迟早和代码漂移（历史上就因为漏写一个源文件，导致「照抄编译命令必失败」）。

也可直接 `powershell -File build.ps1`（PowerShell 7 上则为 `pwsh -File build.ps1`）：脚本封装了上面这条 csc 命令（源文件同样用 `src\*.cs` 通配收集），产物固定输出到 `bin\FastDiskInfo.exe`，适合一条命令构建。
本机没有安装 .NET SDK（`dotnet build` 报 "No .NET SDKs were found"），因此仓库不提供 `.csproj`；装了 SDK 之后再补项目文件才有意义。

### 9.2 自检

```powershell
FastDiskInfo.exe --selftest
```

分组输出（`[ENV]` / `[OUT]` / `[DRIVES]` / `[EVERYTHING]` / `[STATEGUARD]` / `[ERRORRATE]` / `[FINGERPRINT]` /
`[MAXAGE]` / `[CONFIG]` / `[DEPTH]` / `[CONFIGUI]` / `[TRAYLOGIC]` / `[TRAYICON]` / `[AUTOSTART]` ...），
最后一行是 `[RESULT] OK` 或 `[RESULT] FAILED`，退出码 0 / 1。

`[AUTOSTART]` 只覆盖**纯函数层**：命令行拼接（含空格与尾反斜杠）、等幂判定（大小写与多余空白容错）、exe 路径提取。
**注册表的真实读写不在自检里做**——受限环境下写注册表会被拒绝，开机自启的写入请在普通权限下手动跑一次
`--install-autostart` 验证（再用 `--autostart-status` 回读核对）。

### 9.3 目录说明

```
src\                全部 C# 源码（手写参数解析，无任何第三方库）
docs\               部署说明、缺陷报告与自审记录
rules.default.json  内置的三态降级规则
probe\              一次性环境探针（协议取证用，非交付代码）
tmp\                本地编译与测试产物（不进版本库）
```

主要源文件：

| 文件 | 职责 |
|---|---|
| `Program.cs` | 入口、运行模式分发、`--selftest` 全部分组 |
| `Args.cs` | 命令行解析与帮助文本 |
| `AutoStart.cs` | 开机自启：纯函数层 `AutoStartLogic` + 注册表层 `AutoStartManager` |
| `Config.cs` | `config.json` 读写、输出根与层数解析、首次运行 |
| `Daemon.cs` / `VolumeWatch.cs` / `Heartbeat.cs` | 常驻守护循环、WMI 卷事件、心跳 |
| `DirectEnumerator.cs` / `EverythingClient.cs` / `EngineSelector.cs` | 两种扫描引擎与选择策略 |
| `ScanState.cs` / `ScanTask.cs` / `ScanLock.cs` / `ScanPolicy.cs` | 扫描状态、断点续扫、锁与策略 |
| `Render.cs` / `Rules.cs` / `NoteManifest.cs` / `LinkCheck.cs` | Markdown 渲染、三态规则、笔记清单、双链校验 |
| `TrayApp.cs` / `TrayIconLogic.cs` / `TrayLogic.cs` / `SettingsForm.cs` | 托盘、三态图标、设置窗口 |
| `VolumeIdentity.cs` / `Log.cs` | 卷身份与卷指纹、按天滚动的运行日志 |

### 9.4 更多文档

- [DESIGN.md](DESIGN.md)：架构、协议细节、实测数据与踩坑记录
- [CHANGELOG.md](CHANGELOG.md)：逐条变更记录
- [docs/DEPLOYMENT.md](docs/DEPLOYMENT.md)：三种部署方式（便携运行 / 开机自启 / 交给已有守护框架）

## 10. 许可

本项目采用 **[PolyForm Noncommercial License 1.0.0](LICENSE)**。Copyright (c) 2026 SeaqUs。

**这是 source-available（源码公开），不是 open source（开源）。** PolyForm Noncommercial 1.0.0 未通过 OSI 认证，不属于 OSI 定义的开源许可；源码公开是为了让使用者能审计、构建、二次开发，而不是放弃商业权利。

**免费使用范围（非商业）**：个人使用、研究与实验、测试、学习、业余爱好项目、私人娱乐；以及注册慈善机构、教育机构、公共研究机构、公共安全或卫生机构、环保机构、政府机构的非商业使用。

**商业用途需另行授权**：如果你要在公司内部生产环境使用、或把它（含二次开发版本）用于任何产生收入的产品与服务，请通过仓库 Issues 或主页联系方式提出申请，说明使用场景与规模。

其它两点常被问到的事实：本项目**不内嵌 Everything**（只在检测到它正在运行时通过 WM_COPYDATA 借用其索引，否则自动退回直枚举，见第 11 节）；运行时只依赖 Windows 自带的 .NET Framework，不随包分发任何第三方代码。

---

## 11. 可选加速器：Everything

程序自带的直枚举引擎零依赖、开箱即用，但它要真的把目录树走一遍，大盘会慢。若本机安装了 [Everything](https://www.voidtools.com/)，程序会**自动**借用它的索引，速度提升明显——**不需要安装 Everything SDK，也不需要管理员权限**。

- **怎么通信**：只用 `WM_COPYDATA`（`QUERY2W = 18`，协议常量来自 Everything SDK 的 `everything_ipc.h`）向**正在运行的** Everything 窗口发查询。程序**不内嵌、不加载** Everything 的 DLL，也**不建命名管道**，Everything 关掉就完全不涉及它。
- **装了并在运行**：自动使用其索引，日志里是 `engine=everything`。
- **没装或没运行**：自动退回直枚举，日志里是 `engine=direct reason='everything unavailable'`，**功能完全一致**（同样的清单、同样的笔记、同样的双链），只是慢一些。
- **只索引 NTFS 固定盘**：Everything 默认不索引 exFAT 的 U 盘、读卡器等可移动介质，这些卷实际上**总是**走直枚举，属正常现象。

本机实测对比（**本机样本、仅供参考**，你的机器与文件数不同，数字会变）：

| 引擎 | 规模 | 耗时 |
| --- | --- | --- |
| 直枚举 | 1,911,433 个文件 / 488 GB | 549.7 s（约 3,478 文件/秒） |
| Everything 索引 | 2,495,344 条条目 | 179.7 s |

设置窗口里会直接显示当前引擎状态（「扫描引擎：Everything（已连接）」或「扫描引擎：直枚举（未检测到 Everything）」），守护启动横幅也会打印一行汇总，便于判断「这次为什么慢」。

## 12. 开发工具说明

本项目在开发过程中使用 AI 编程助手（DeepSeek 系列模型 / DeepSeek Harness）辅助编写、审查与测试代码。**全部代码的著作权归仓库作者所有**，AI 工具不享有著作权，也不是本项目的版权人或共同作者。AI 辅助产生的代码在合并前均经过构建、自检与人工复核。

## English

**FastDiskInfo** turns the full directory tree of every local disk into a browsable Markdown vault, ready for Obsidian.

- Windows x64, one self-contained `FastDiskInfo.exe`, no external dependencies, no administrator rights, no install scripts.
- It indexes metadata only — name, size, creation date, extension — and never opens or writes file contents.
- Scan once (`--once <drive>`), continuously (`--daemon`), on WMI volume arrival, or after an interruption (`--resume`).
- Incremental: per-volume state and a resumable breakpoint queue live in `<out>\_state`, so an interrupted scan continues where it stopped.
- Choose which volumes stay tracked (persistent volumes); `--depth 1..5` sets how deep notes go, and deeper directories are folded into their ancestor's note.
- Three-state rules (`full` / `summary` / `skip`) keep system directories, recycle bins and similar trees out of the way. Rules match directories only, never file names.
- Output goes under `<out>` (default `C:\FastDiskInfo`): one folder per volume named after letter, label and volume serial, a per-volume master index, one note per directory level, plus a global `_全部存储设备.md`.
- Notes are cross-linked with Obsidian wiki links; `--verify-links` checks that every link resolves.
- Start with Windows is handled by the exe itself through the `HKCU\...\Run` key: `--install-autostart`, `--uninstall-autostart`, `--autostart-status`, or just tick the box in the tray settings window. It is idempotent and needs no elevation.
- Two scan engines: Everything's WM_COPYDATA IPC (fastest, needs Everything running) and direct `FindFirstFileExW` enumeration (zero dependencies), with automatic fallback.
- Build with the bundled .NET Framework `csc.exe` (section 9); `/target:exe` is required so `--selftest` can print to the console.
- Source-available under the PolyForm Noncommercial License 1.0.0 (not an OSI-approved open source licence); commercial use requires a separate licence.

Quick start: put the exe in a permanent folder and double click it — the tray icon appears and the settings window opens.
Tick the volumes you want tracked and save (ticking "Start with Windows" as well is a good idea). The index itself is
produced by the resident daemon, so either let the logon entry start it or run `--install-autostart` / `--daemon --out <dir>`
by hand. Finally open `<out>` as an Obsidian vault and start at `_全部存储设备.md`.

### Optional accelerator: Everything

The bundled direct enumerator needs nothing installed, but it has to walk the whole tree, which is slow on large disks. If [Everything](https://www.voidtools.com/) is installed **and running**, the program automatically borrows its index — **no Everything SDK, no administrator rights**.

- It talks to the running Everything window over `WM_COPYDATA` (`QUERY2W = 18`, constants from the Everything SDK's `everything_ipc.h`). It never embeds or loads Everything's DLL and never opens a named pipe; with Everything closed, it is not involved at all.
- Everything running: its index is used (`engine=everything`). Not installed or not running: automatic fallback to direct enumeration (`engine=direct reason='everything unavailable'`) with identical output, just slower.
- Everything indexes NTFS fixed disks only by default, so exFAT USB sticks and card readers always go through direct enumeration.
- Measured on the author's machine (**a sample, for reference only**): direct enumeration 1,911,433 files / 488 GB in 549.7 s (~3,478 files/s); Everything index 2,495,344 entries in 179.7 s.
- The settings window shows the current engine ("Scan engine: Everything (connected)" or "Scan engine: direct (Everything not detected)"), and the daemon startup banner prints a one-line summary.

### Development tooling

AI coding assistants (DeepSeek models / DeepSeek Harness) were used to help write, review and test code. **Copyright in all code remains with the repository author**; the AI tools hold no copyright and are neither the licensor nor co-authors of this project. Every AI-assisted change was built, self-tested and reviewed by hand before being merged.

## 脱敏占位符说明 / Redaction placeholders

为保证可公开性，本仓库的历史提交与少量文档中使用下列占位符替换原作者本地环境的真实名称与路径。
To keep this repository publishable, the following placeholders replace the original author's
real machine names and paths in history and in a few documents.

| 占位符 / Placeholder | 含义 / Meaning |
|---|---|
| `<user>` | Windows 账户名 / the Windows account name |
| `<host>` | 计算机名 / the machine (host) name |
| `<home>` | 用户主目录，通常为 `C:\Users\<user>` / the user profile directory |
| `<local-root>` | 作者机器上自建的部署根目录 / a self-hosted deployment root on the author's machine |
| `<projects-root>` | 作者机器上自建的源码根目录 / a self-hosted source-code root |
| `<bridge>` | 自建的消息桥接组件 / a self-hosted message bridge component |
| `<guardian-script>` | 自建的服务守护脚本 / a self-hosted service guardian script |
| `<temp-root>` | 会话级临时目录根 / a per-session temporary directory root |
| `12345678` / `87654321` | 虚构的卷序列号示例，不对应任何真实设备 / fictional volume serial examples |

这些占位符只影响文档与代码注释的可读性，不影响任何功能；程序运行时使用的真实路径由使用者自行配置。
These placeholders only affect documentation readability and never change behaviour; real paths at
runtime are supplied by whoever deploys the program.
