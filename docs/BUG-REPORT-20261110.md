# FastDiskInfo 独立代码审计报告 / Independent Code Audit Report

审计日期 / date: 2026-11-10 20:05-20:50（北京时间 / UTC+8）
审计者 / auditor: 独立代码审阅者会话 / independent reviewer session `session-661fd2a7-4d88-4ad7-9d0c-36802579d128`
被审对象 / target: `C:\deepseekHarness_projects\FastDiskInfo`（`src\*.cs` 16 个文件 + `rules.default.json` + `DESIGN.md` + `CHANGELOG.md`）
派发方 / dispatched by: 协调会话 v6 `session-46e30f76-e86b-45dc-b868-e73a1944954f`

---

## 零、审计基线与并发修改声明（必读）

### 0.1 审计期间源码正在被并发修改 / the source tree was being modified while auditing

本次审计进行中（20:20-20:40）**另一个会话正在实时修改同一份源码并重新编译**：`src\*.cs` 的 mtime 在我阅读期间连续变化，出现了新文件 `ScanLock.cs`，`bin\FastDiskInfo.exe` 至少重建过两次（20:22:35、20:38:14）。因此：

- 本报告的**行号以固定快照为准**：`out-test\audit\snapshot-20261110-2030\`（2026-11-10 20:30 抓取，含 16 个 .cs + rules.default.json）。
- 每条发现都标注了**抓取快照时的状态**与**收尾复查（20:45）时的实时状态**（`现状`字段：`仍存在` / `已在并发修改中修复` / `修复不完整`）。
- 我未修改任何 `src\*.cs`、未改 `DESIGN.md`、未执行任何 git 操作（遵守派发纪律）。

快照 SHA-256 前 16 位 / snapshot hashes:

| 文件 | 字节 | SHA-256 前 16 位 | 文件 | 字节 | SHA-256 前 16 位 |
| --- | --- | --- | --- | --- | --- |
| Args.cs | 23394 | 069B7EF6F8B9DE1C | Program.cs | 34909 | 0F21860DC0DE62A2 |
| Daemon.cs | 21343 | 928708B2A312AF28 | Render.cs | 32631 | A0B80BEC6A0325C6 |
| DirectEnumerator.cs | 10121 | BE6A64B1CA425971 | Rules.cs | 13424 | 7860EBB81FA67AA4 |
| EngineSelector.cs | 3912 | 21DA79C7D82BA0FD | ScanLock.cs | 2479 | C5B932F0AAA4F7D9 |
| EverythingClient.cs | 20297 | 34D7DCA3BEBB4511 | ScanState.cs | 19303 | 7554A341018F3283 |
| Heartbeat.cs | 4616 | 7AC29913D15CE681 | ScanTask.cs | 20420 | 14CA04BB7AF212AB |
| LinkCheck.cs | 6964 | 0809B49E2E7FA2DD | VolumeWatch.cs | 6631 | 5E6171C7C371BACB |
| Log.cs | 4446 | 31C73FDABBE878F6 | rules.default.json | 2121 | 0E6D5C4713176240 |

`bin\FastDiskInfo.exe`：测试期间用过三个构建（18:33 / 20:22:35 / 20:38:14）。凡实测证据均注明所用构建时间。

### 0.2 测试产物位置 / test artifacts

全部落在 `out-test\audit\`（`fake\`、`resume1\`、`resume2\`、`subtree\`、`deep\`、`deepout\`、`vanish*\`、`ProbeFlags.cs|exe`、`snapshot-20261110-2030\`）。未触碰 `out-test\` 下作者既有产物，未触碰 `src\`。

---

## 一、结论摘要 / summary

共 20 条：**严重 1 / 高 4 / 中 7 / 低 8**，另附「已排查未发现问题」9 项、「运维补充缺口」5 项。

| 编号 | 严重度 | 标题（一句话） | 位置（快照行号） | 现状 |
| --- | --- | --- | --- | --- |
| FD-01 | 严重 | Everything 引擎卷永远不产出清单，渲染不出任何笔记，却被标记 complete 而不再重扫 | Program.cs 454-586 / 591-616 | 已修（4cbf76b） |
| FD-02 | 高 | 笔记名 4 位 FNV 哈希碰撞 -> 两篇笔记同名、后者覆盖前者，静默丢数据，`--verify-links` 检测不出 | Render.cs 113-124 / 271-284 | 已修（4cbf76b） |
| FD-03 | 高 | 状态文件被截断（仍以 `{` 开头）时被静默当成有效 -> `--resume` 直接收尾为 `complete`、计数全 0、退出码 0 | ScanState.cs 71-95 + ScanTask.cs 111-153 / 353-361 | 已修（4cbf76b） |
| FD-04 | 高 | WMI 回调线程与主循环共享 `s_runtime`/`s_queue` 且无锁 -> 守护可能因 `InvalidOperationException` 直接退出 | Daemon.cs 98 / 216-261 / 360-389 / 441-451 | 已修（4cbf76b） |
| FD-05 | 高 | `--resume` 续跑路径下「pending=0」被当成成功收尾，配合 FD-03 形成「什么都没扫却 complete」 | ScanTask.cs 149-151 / 353-361 | 已修（4cbf76b） |
| FD-06 | 中 | 队列条目在「state=running 且 300 s 内有更新」分支被直接丢弃，永不重排 -> 卷可能永久停在 running | Daemon.cs 281-295 | 已修（5dc6691） |
| FD-07 | 中 | 嵌套 `except` 规则（如 `C:\Windows\WinSxS -> skip`）**永远不会生效**：祖先降级即短路，子节点不再判定 | Render.cs 224-248（ApplyRulesAndAggregate）；rules.default.json 11-14 / 34-39 | 已修（4cbf76b） |
| FD-08 | 中 | Everything 引擎无断点续跑，29 分钟的全量拉取被任何中断打回原点；且 offset 分页在索引变动时会漏/重 | Program.cs 454-560 | 已修（5dc6691，续跑按清单行数锚定，属 estimate） |
| FD-09 | 中 | `--subtree` 在 Everything 引擎下被完全忽略（实测扫了全卷 12.8 万条），跨引擎语义不一致 | EngineSelector.cs 31-101；Program.cs 448 | 已修（5dc6691，带 --subtree 强制直枚举） |
| FD-10 | 中 | 多卷并发渲染时 `_全部存储设备.md` 是「读-改-写」，会丢条目；换卷标后旧条目永久残留 | Render.cs 577-622 | 已修（5dc6691） |
| FD-11 | 中 | `--verify-links` 存在盲区：同名笔记互相覆盖、跨卷同名笔记 first-wins，都会判成「全部可解析」 | LinkCheck.cs 37-44 | 已修（5dc6691） |
| FD-12 | 中 | 目录/卷在扫描中途消失被吞成「空目录、零错误」-> 扫描可能以 `complete` 收尾而实际缺内容 | DirectEnumerator.cs 101-127 | 已修（5dc6691，PATH_NOT_FOUND 计入 errorDirs + 扫描根消失即 interrupted） |
| FD-13 | 低 | 绝对路径 `--subtree` 被接受：给 `E:` 扫描却记录了 `C:\...` 的树，卷标签与内容不符 | ScanTask.cs 65-76 | 已修（本批 3，拒绝绝对路径） |
| FD-14 | 低 | 自制 JSON 解析对**非法转义**静默容忍（`a\d87\data` -> `ad87data`），损坏数据被当合法数据 | ScanState.cs 306-337 | 已修（d6a7b73） |
| FD-15 | 低 | 子进程参数拼接未转义引号（`JoinArgs` + `ProcessStartInfo.Arguments` 单字符串） | Daemon.cs 392-402 / 330-336 | 已修（本批 3，QuoteArg 标准转义） |
| FD-16 | 低 | 单实例互斥用 `Local\FastDiskInfo.Daemon`，与 `DESIGN.md` 的 `Global\` 不一致；跨登录会话可并存 | Daemon.cs 67-81 | 已修（d6a7b73，改代码用 Global + out哈希） |
| FD-17 | 低 | 文件名含 `[[`/`]]`/换行会污染表格与标题（`EscapeCell` 只处理 `|` 与 CR/LF，标题行完全未转义） | Render.cs 341 / 439 / 638-642 | 已修（本批 3，标题行亦转义） |
| FD-18 | 低 | `--child` 参数解析后无人使用（无任何语义），子进程与手工 `--once` 完全等价 | Args.cs 284-288 | 已修（d6a7b73，参数已删除） |
| FD-19 | 低 | `updatedAt` 用本地时间、心跳用 UTC，混用；DST/改表会造成 300 s 判活偏差 | ScanState.cs 101；Daemon.cs 286 | 已修（d6a7b73，统一 UTC + timeZone 标注） |
| FD-20 | 低 | `reply_hwnd` 以 `Int32` 写入 4 字节，64 位 HWND 理论可截断（当前实测 HWND 均小于 2^32） | EverythingClient.cs 277 | 已修（d6a7b73，实测 8 字节会破坏协议，改为越界抛错） |

> 修复进度：FD-01~FD-12 已全部修复（4cbf76b 修 P0 五项 + 5dc6691 修批次 2A 六项）；FD-14/16/18/19/20 已修（d6a7b73）；FD-13/15/17 亦已修（本批 3，折叠 A + 卷前缀 2 同批完成）→ 审计 20 条全部处理完毕。
> 原先由并发会话修好的两项（不作为待办，只做确认，见第六节）：五行渲染的「深层段落重复」已改对；`--render` 缺清单时会 fail-loud。

---

## 二、管理员最关心的一个问题：卷指纹抗碰撞（FD-F）

### 2.1 明确结论 / verdict

**会。在原来的 `v1|DriveType|VolumeLabel|DriveFormat|TotalSize` 方案下，两块同型号、同容量、卷标为空、文件系统相同的 U 盘会被判定为「同一个卷」。** 但影响面比预想的小：**只有「守护重启/开机时的启动扫描」这一条路径会被跳过，热插拔到达路径不比对指纹，一定会重扫**。

### 2.2 触发条件（精确）/ exact trigger

1. U 盘 A 插入 `F:`，被扫完 -> `_state\F.state.json` 里 `scanState=complete`、`fingerprint=v1|Removable||exFAT|127831900160`。
2. 拔掉 A，插入同型号同容量卷标为空的 U 盘 B 到同一个盘符 `F:`。
3. 下列任一情形让守护在 B 插着的情况下启动：机器重启/休眠唤醒后重启守护、守护被监督器重拉、`start-all-services.ps1` 重启。
4. `StartupScanPass()` 看到 `state=complete && fingerprint == 当前指纹` -> 打印 `[startup] F: 已完成且卷指纹未变，跳过` -> **B 盘从未被索引，而状态文件仍是 A 盘的内容**。

反例（不会发生）：守护正常运行期间插拔 -> `OnArrival()` **不比对指纹**（Daemon.cs 216-254 全文无 Fingerprint 调用），直接入队重扫，B 会被正确索引。

### 2.3 证据 / evidence

- 旧构建留下的真实指纹（无序列号）：`C:\deepseekHarness_projects\FastDiskInfo\out-test\_state\C.state.json` 里 `"fingerprint": "v1|Fixed|OS|NTFS|488861855744"`；`CHANGELOG.md` 批次 4 实测日志同样为 `v1|Removable||exFAT|127831900160` —— 卷标段为空、只有类型/文件系统/容量三段有区分度，两块同规格空卷标 exFAT U 盘必然生成同一串。
- 代码：快照 `Daemon.cs` 461-473 / 现网 465-478。

### 2.4 现状：并发会话已升级为 v2（含序列号），但**不能算彻底解决**

现网代码（20:45 复查）：

```csharp
string serial = DirectEnumerator.VolumeSerial(di.Name);   // GetVolumeInformationW 的卷序列号
return string.Format(..., "v2|{0}|{1}|{2}|{3}|{4}", DriveType, VolumeLabel, DriveFormat, TotalSize, serial);
```
失败时 `VolumeSerial` 返回 `"na"`（DirectEnumerator.cs 内部实现，快照内已核对）。实测现网指纹样例：`v2|Removable||exFAT|127831900160|65383633`。

仍存在的三个残余风险：

1. **序列号取不到时退回 `"na"`，等于退回 v1**。`GetVolumeInformationW` 对网络映射盘/虚拟文件系统（本机的 `U:` = CloudDrive + WinFsp）经常失败 —— 而网盘恰恰是最容易被重新挂载成同一盘符、同一卷标（`P123`）、同一容量的一类卷。`待证`：本轮无权限读取 `U:` 的 `GetVolumeInformationW` 结果（沙箱拒绝 `fsutil`/`Get-Volume`），**建议部署环境跑一次确认 U: 的指纹第五段是不是 `na`**。
2. **厂批克隆盘的卷序列号会相同**。exFAT/FAT32 的卷序列号在格式化时生成，同批次量产 / 克隆镜像的 U 盘经常拿到同一值；此时 v2 依旧碰撞。这不是掉书袋：两份"同一个镜像刷出来的启动盘"是最常见的同型号同容量空卷标组合。
3. **v1->v2 升级会让所有卷在第一轮全部重扫一次**（指纹串变了）。C 盘走 Everything 约 29 分钟，运维上要知道这一次的重扫是预期行为，不是故障。

### 2.5 建议修法 / recommended fix

按性价比排序：

1. **加入设备级标识，而不是卷级标识**：用 `IOCTL_STORAGE_GET_DEVICE_NUMBER`（拿到 DeviceNumber/PartitionNumber）或 `IOCTL_STORAGE_QUERY_PROPERTY(StorageDeviceProperty)` 的 `SerialNumber`（U 盘的 USB 序列号，克隆盘也不相同），或用 `Win32_DiskDrive.SerialNumber` / `PNPDeviceID`。指纹形如 `v3|<卷标识>|<设备序列号或 na>|<设备实例路径哈希>`。
2. **序列号取不到时不要静默降级**：把 `"na"` 当作「不可判定」处理 —— 即 `na` 时不跳过扫描（宁可多扫一次），并在日志/索引里写明 `fingerprint incomplete, forcing rescan`。
3. **补 `--force`，并把「跳过」记进索引正文**（例如总索引概要里加一行 `上次跳过扫描原因：指纹未变`），让"某盘没被索引"这件事肉眼可见。
4. 若短期只做第 2 条：`v2` 里凡是 `serial == "na"` 的卷，`StartupScanPass` 一律不跳过。这是五行代码能落地的兜底。

---

## 三、详细条目 / detailed findings

### FD-01（严重）Everything 引擎的卷永远拿不到逐文件索引，却被标记 complete 而永不重扫

- **位置**：`Program.cs` 快照 454-586（`RunOnceEverything`）+ 591-616（`WriteEverythingState`）；`EngineSelector.cs` 31-101。
- **问题**：Everything 分支只做「分页拉取 + 累加计数 + 写状态」，**既不写 `_state\<卷>.inventory.jsonl`，也不调用 `Renderer.Render`**（渲染块只存在于直枚举分支，Program.cs 408-427）。而 `Renderer.Render` 的整棵树来自清单文件（Render.cs 129-137 `BuildTree`：清单不存在就直接返回空根）。于是：
  - 被 Everything 索引的卷（`auto` 策略下 **只要 Everything 在跑且该卷被索引就首选它**，即本机 C 盘）渲染出来的总索引是「文件总数 0 / 目录总数 0 / 总容量 0 B / 笔记数 0」；
  - 扫描成功后 `WriteEverythingState` 写 `scanState=complete` + 指纹，守护此后永远跳过该卷 —— **永久错、且不会自愈**。
- **触发条件**：任一被 Everything 索引的卷（本机 C:，2,383,963 条）由守护或 `--once` 以 everything 引擎处理一次。
- **影响**：管理员的原始需求「索引包含盘内所有文件的大小/建立日期/名称/格式」在最大的一块盘上**完全没有落地**，而工具、日志、守护心跳统统报成功（退出码 0、`state=complete`）。
- **证据**（实测，exe 20:22:35 构建）：
  ```
  > FastDiskInfo.exe --once C: --page 100 --max-pages 1 --out out-test\audit2 --no-render
  [ONCE] done entries=100 reported=2383974 match=False folders=100 files=0 bytes=0 ...
  > FastDiskInfo.exe --render C: --out out-test\audit2
  [RENDER] volume=C_OS notes=0 links=1 degraded=0 skipped=0 index=...\C_OS_index.md
  ```
  生成的 `out-test\audit2\C_OS\C_OS_index.md` 概要段：`扫描引擎 everything / 扫描状态 partial / 文件总数 0 / 目录总数 0 / 总容量 0 B（0 B）/ 笔记数 0`。
  同时 `out-test\audit2\_state\` 目录下**只有 `C.state.json`，没有 `C.inventory.jsonl`**。
- **建议修法**：三条路选一，都必须在「标记 complete」之前完成：
  1. Everything 分支边拉边写清单（格式与直枚举一致：`{"p":相对路径,"d":0/1,...}`），拉完再渲染；
  2. 或者 everything 引擎**只用于快速统计**，一旦要出笔记就强制走直枚举（`--engine auto` 改成「有渲染需求时用 direct」）；
  3. 最省事的止血：`WriteEverythingState` 在「没有对应清单」时不要写 `complete`，写 `partial` 并在 `lastError` 注明 `engine=everything, no inventory, notes not generated`，让守护下次重扫 + 让索引自己说实话。

### FD-02（高）笔记名 4 位哈希碰撞 -> 笔记静默互相覆盖，且项目自带校验查不出来

- **位置**：`Render.cs` 快照 113-124（`ShortHash`，只取 4 个十六进制字符 = 16 bit）、271-284（`AssignNoteNames`：算出哈希后**不再复查是否已存在**，直接 `used.Add`）；写入侧 341-397（`File.WriteAllText` 同名覆盖，`written` 集合只记录不校验）。
- **问题**：同一层级下同名目录超过两个时，第二个拿 `L<层>_<名>_<hash4>`，第三个如果哈希相同就拿到**完全一样的笔记名**；随后两篇笔记写同一个文件路径，后写覆盖前写。`stats.NotesWritten` 照旧 +1，`--verify-links` 也全绿（两行映射都指向同一个存在的文件）。16 bit 空间 + 上千个同名目录（`cache`/`log`/`tmp`/`bin`/`obj`/`data` 这类名字在真实磁盘上极多）时碰撞概率不可忽略（n=1000 时约 7.6 次期望碰撞，n=3000 时约 68 次）。
- **触发条件**：同一层里出现 ≥3 个同名目录，且其中两个的完整路径哈希相同。真实盘上必然发生（例如深度 4/5 下成百上千个 `cache`、`node_modules` 下的同名包目录）。
- **影响**：**静默丢弃整篇笔记**（该目录的文件明细从索引里消失），映射表却仍然列出两条同名记录，使用者无法察觉。
- **证据**（实测，exe 20:38:14 构建；伪造清单 `out-test\audit\fake\_state\Q.inventory.jsonl`，三个 depth-3 的 `data` 目录，其中 `a\d87\data` 与 `a\d96\data` 的 4 位哈希同为 `9159`）：
  ```
  [RENDER] volume=Q_volume notes=9 links=23 degraded=0 skipped=0
  === note files ===
  L1_a.md L1_Android.md L2_d1.md L2_d87.md L2_d96.md L2_data.md L3_data.md L3_data_9159.md Q_volume_index.md   （只有 8 篇笔记）
  === mapping rows for L3_data ===
  | [[L3_data]]     | `Q:\a\d1\data`  |
  | [[L3_data_9159]] | `Q:\a\d87\data` |
  | [[L3_data_9159]] | `Q:\a\d96\data` |
  ```
  `L3_data_9159.md` 的内容是 `d96` 的（只有 `two.txt`），**`d87\data\one.txt` 从输出里彻底消失**；`--verify-links` 输出 `links_resolved=31 dangling=0 ... OK`。
- **建议修法**：
  1. `AssignNoteNames` 里用 `while (used.Contains(candidate)) candidate = baseName + "_" + ShortHash(fullPath + "#" + n++)` 循环到唯一（或把哈希扩到 8-12 位，并把「冲突重试次数」写进日志）；
  2. `WriteNotes` 里改成 `if (!written.Add(name + ".md")) Log.Error(...)` 并让渲染整体返回失败（fail-loud），而不是继续覆盖；
  3. `stats.NotesWritten` 与磁盘实际文件数在收尾时对比，不一致就报错。

### FD-03（高）状态文件被截断时被静默当成有效状态 -> `--resume` 直接「成功收尾」为 complete、计数全 0

- **位置**：`ScanState.cs` 快照 71-95（`Load`，纯字符串搜索解析，从不校验结构完整性）；`ScanTask.cs` 111-153（resume 回放）+ 353-361（终态 `complete` + `ExitCode=0`）。
- **问题**：状态文件是「自有格式 + 手写解析」，任何一个字段缺失都退回默认值（`scanState` 默认 `running`、`journalBytes` 默认 `0`）。当文件被截断（磁盘满、`Save` 的第 3 级降级路径直写、断电、写入中断）时，`Load` 仍返回一个「看起来正常」的对象：`journalBytes=0` -> `ReadCommitted` 返回空 -> `pending_dirs=0` -> 打印 `[resume] 无待处理目录，直接收尾` -> 写回 `scanState=complete, files=0, folders=0, bytes=0`，**退出码 0**。
- **触发条件**：状态文件被截断/半写；随后守护或人工带 `--resume` 启动该卷。
- **影响**：一个**根本没扫过的卷**被登记为「已完成、0 个文件」，守护从此跳过它（FD-F 同样的跳过路径）；索引里该卷的容量/条目全为 0。属于「静默失效 + 数据错误」，而且退出码 0 让上层监督器认为一切正常。
- **证据**（实测，exe 20:38:14 构建，含并发会话刚加的损坏护栏）：
  ```
  截断到前 200 字节的状态文件（首字符仍是 '{'）：
  { "version": 1, "volumeId": "C", "root": "C:\\...\\out-test\\_rt", "engine": "direct", "subtree": "...",
  > FastDiskInfo.exe --once C: --engine direct --subtree ... --out out-test\audit\resume2 --resume
  [resume] volume=C journal_bytes=0 records=0 done_dirs=0 pushed=0 pending_dirs=0 counters(files=0 folders=0 bytes=0)
  [WARN ] [resume] 无待处理目录，直接收尾
  [ONCE] direct done state=complete files=0 folders=0 bytes=0 ...      （无任何「损坏」告警）
  exit=0
  结果状态：scanState=complete, files=0, folders=0, bytes=0, journalBytes=0
  ```
- **为什么「修复不完整」**：并发会话在 20:37 给 `Load` 加了一个护栏 —— 但只在**首个非空白字符不是 `{`** 时告警，而且**只告警、不改变返回值**（仍然返回对象、仍然继续 resume）。上面这次实测的状态文件首字符正是 `{`，护栏完全不触发；而「写到一半」的截断文件恰好就是 `{` 开头的形态。
- **建议修法**：
  1. `Load` 做结构校验：必须能取到 `version`、`volumeId`、`scanState`、`journalBytes`，且文本以 `}` 结尾（或干脆写一行 `"checksum"`／末尾标记），任何一项不满足 -> `throw` 或返回 `null`（`null` 就让上层走「无状态->重扫」而不是「收尾」）；
  2. resume 的「pending=0」不能直接判 `complete`：要求 `journalBytes>0 && 清单文件存在 && 计数>0` 之一成立，否则判 `interrupted` 并 `lastError="state/journal inconsistent, rescan needed"`；
  3. 终态退出码应区分 `complete` / `complete-but-empty`，后者非 0。

### FD-04（高）WMI 回调线程与主循环并发操作同一批集合，且完全无锁

- **位置**：`Daemon.cs` 快照 98（`new WmiVolumeWatcher(delegate(VolumeEvent ev) { OnArrival(ev); })`）、216-261（`OnArrival` -> `Enqueue` -> `PumpQueue`）、360-389（`ReapChildren` 的 `foreach (var pair in s_runtime)`）、441-451（`GetRuntime` 往字典里插新键）、256-303（`s_queue` 是普通 `List<string>`）。
- **问题**：`ManagementEventWatcher.EventArrived` 由 WMI/线程池线程投递，不在守护主线程上；`OnArrival` 会：
  - 读改 `s_heartbeat`（另外还 `Heartbeat.Write` 落盘）；
  - 调 `GetRuntime()` -> **向 `s_runtime` 字典新增键**；
  - 调 `Enqueue/PumpQueue` -> **增删 `s_queue`**、`Process.Start`。
  与此同时主线程在 `foreach (var pair in s_runtime)`（ReapChildren）与 `for (i... s_queue.Count)`（PumpQueue）上遍历。字典在被遍历时新增键会抛 `InvalidOperationException: Collection was modified`；`List` 的并发增删会产生重复/丢失条目。异常会一路冒到 `Main` 的 catch -> 打印 `FATAL` -> `return 2`，**守护进程直接退出**（靠外部监督器重拉，每次重拉又会跑一遍启动扫描）。
- **触发条件**：WMI 可用（即部署环境的正常态）+ 一个**此前没出现过的新盘符**在 `ReapChildren` 执行的那一刻到达。DESIGN.md 17.3 已说明本沙箱 WMI 被拒，因此**这条在生产环境才是活的**。
- **影响**：守护随时可能被一个正常的热插拔事件打崩（`FATAL` + 退出码 2）；并发窗口内也可能重复拉起子进程（两个进程同时扫一个卷 —— 好在 `ScanLock` 已经能挡住写冲突）。
- **证据**：静态确证 —— 代码中不存在任何 `lock`、`Interlocked`、`ConcurrentDictionary`、`SynchronizingObject`，也没有把 WMI 事件转成主循环队列的动作；`OnArrival` 的调用点只有 WMI 回调与主循环两处。**未实测**（本环境 `ManagementEventWatcher.Start()` 报「拒绝访问」，与 DESIGN 17.3 一致）。
- **建议修法**：WMI 回调里只做一件事 —— 把事件塞进一个 `ConcurrentQueue<VolumeEvent>`（或置 `volatile` 标志），主循环每轮取空它再处理；或者给 `ManagementEventWatcher` 设 `SynchronizingObject`。所有对 `s_runtime`/`s_queue`/`s_heartbeat` 的读写统一收敛到主线程。

### FD-05（高）`--resume` 的「pending=0 即成功」判定

与 FD-03 同源，但独立成条以便单独修：`ScanTask.cs` 149-151 只打一行 `WARN 无待处理目录，直接收尾`，随后 353-361 无条件写 `complete`。任何让「pending 为空」的成因（状态损坏、日志被外部截断、清单丢失、`--subtree` 换了、卷换过）都会变成「零工作量成功」。建议：pending=0 且本轮 `DirsScannedThisRun==0` 且恢复出的计数为 0 时，判 `interrupted` 并强制重扫。

### FD-06（中）队列条目在「疑似有别的进程在扫」分支被直接丢弃且永不重排

- **位置**：`Daemon.cs` 281-295。
- **问题**：`state=running` 且 `updatedAt` 在 300 s 内 -> `s_queue.RemoveAt(i)`，日志写「本轮跳过」。但它跳过的不是"本轮"，而是**彻底移出队列**：没有任何地方会再把这卷放回队列，除非再收到一次到达事件或守护重启。
- **触发条件**：守护重启时该卷的状态仍是 `running` 且 300 s 内有更新（例如扫描进行中被重启/被监督器重拉、机器在扫描中重启后又很快起来）；或子进程被强杀但状态未写成 partial/interrupted。
- **影响**：该卷静默停摆 —— 状态永远是 `running`，索引永远不会生成，而日志只有一行「本轮跳过」。配合 FD-03/FD-12 这类「状态收尾不干净」的成因，停摆概率不低。
- **证据**：代码 + 本机实测到的真实状态就是 `"scanState": "running"` 的候选形态（曾被中断的扫描会留下 `running` + 旧 `updatedAt`）。
- **建议修法**：改成「保留在队列 + 打退避时间戳（下次再试）」，或至少「计入 `rt.LastResult = "deferred"` 并在 N 轮后重新入队」；同时把「running 且超时」的卷显式写成 `interrupted` 再续跑。

### FD-07（中）嵌套 `except` 规则永不生效：祖先一降级就短路

- **位置**：`Render.cs` 224-248 `ApplyRulesAndAggregate`（`if (inherited != RenderMode.Full) mode = inherited;` 在**任何子节点判定之前**短路）；`rules.default.json` 11-14（`C:\Windows\WinSxS -> skip`）、34-39（`AppData\Local\Temp -> skip`、`Cache -> skip`）。`DESIGN.md` 16.3 也把 `except: C:\Windows\WinSxS -> skip` 当作正式示例。
- **问题**：`C:\Windows` 命中 `summary` -> 其子节点继承 `summary`，**不再调用 `rules.Evaluate`**；于是 `C:\Windows\WinSxS`、`C:\Windows\Installer`、`AppData\Local\Temp` 这些 `except` 永远拿不到 `skip`。`except` 只对「祖先全为 FULL」的目录有效，而 `except` 的典型用法恰恰是「藏在某个降级前缀里的更细例外」。
- **触发条件**：任何在降级前缀下配置的 `except`／更具体的子规则。
- **影响**：规则文件与设计文档承诺的行为没有生效：`WinSxS`（12.4 万目录/26.6 GB）以 SUMMARY 记账而不是 SKIP（`stats.SkippedDirs` 恒偏小）；`_全部存储设备` 概要与「规则降级清单」对人误导；更关键的是「将来想用更细的规则覆盖降级前缀」这条路根本走不通 —— 例如想给 `AppData` 下一批白名单目录恢复 FULL，永远做不到。
- **证据**（实测，exe 20:38:14 构建；伪造清单 + 规则 `prefix Q:\Android -> summary`，`except prefix Q:\Android\data -> skip`）：
  ```
  [rules] SUMMARY Q:\Android (rule: prefix Q:\Android)
  [RENDER] volume=Q_volume notes=9 links=22 degraded=1 skipped=0     <- skipped=0，except 未命中
  L2_data.md 内容：
    # data
    上级：[[L1_Android]]
    原始路径：`Q:\Android\data`
    模式：SUMMARY                        <- 期望 SKIP
    汇总：文件 1 个 / 目录 0 个 / 111 B（111 B）
  ```
- **建议修法**：把「继承」从「短路」改成「默认值」——子节点总是调用 `Evaluate`，只有当子节点**没有任何匹配器命中**时才继承祖先模式；这样 `except` 与更具体的前缀才能覆盖祖先。相应地 `stats` 的统计口径要区分「直接命中」与「继承」。

### FD-08（中）Everything 引擎没有断点续跑，且 offset 分页在索引变动时会漏/重

- **位置**：`Program.cs` 454-560。
- **问题**：
  1. Everything 分支只在**结束时**写一次状态，中途没有任何持久化：29 分钟的 C 盘全量拉取若被中断（重启、被杀、超时异常 return 13），下次从 offset=0 重来，一分钱进度都不留（直枚举引擎有 `journal + journalBytes` 的续跑，两者能力不对等）。
  2. 分页是 `offset += page.NumItems`，而 Everything 每个 offset 都是**重做一次检索+排序**（DESIGN 14.3 已实测确认）。索引期间有增删时，第二次查询的结果集会平移 -> 有的条目被跳过、有的被数两遍；`seen == total` 只是「条数对上」的弱校验，无法发现「数错了一条又少了一条」。当前实现对此**没有任何检测**（不重试、不比对、不告警），只把 `match=False` 打印出来。
- **触发条件**：大卷 + 索引活跃（开机后若干分钟内、或 Everything 正在重建/监控文件变动时）。
- **影响**：`files/folders/bytes` 是小样本估计而不是精确统计；渲染（如果将来接上清单）会缺条目。属于「数据可信度」问题，不会崩。
- **建议修法**：① Everything 分支也做「按目录前缀分片 + 每片落盘」的续跑（DESIGN 14.3 自己也提过用搜索式分片替代整卷翻页）；② 收尾时用 `reported` 与 `seen` 做一次「一致性检查」，不等就重拉一次并记录；③ 明确记录「本卷统计为 estimate」并在索引里标注。

### FD-09（中）`--subtree` 在 Everything 引擎下被完全忽略

- **位置**：`EngineSelector.cs` 31-101（决策完全不看 `Subtree`）、`Program.cs` 448（直接进 `RunOnceEverything(client, drive)`，没传 subtree）。
- **问题**：`--once C: --subtree <小目录>` 在 C 盘走 Everything 时会变成「扫整个 C 盘」，参数静默失效。`--subtree` 的正当用途（大目录抽查、测试）因此只在直枚举下成立。
- **证据**（实测）：`--once C: --subtree out-test\_rt --out out-test\audit3` 跑了 120 秒仍在翻全卷：日志
  ```
  [PROG ] once drive=C: entries=128000/2384115 folders=128000 files=0 elapsed=118.4s rate=1081/s
  ```
  （`out-test\audit3\_logs\fastdiskinfo-20261110.log`）。同一条命令加 `--engine direct` 时 0.2 秒结束。
- **建议修法**：`EngineSelector.Decide` 增加一条 —— 带 `--subtree` 时强制 `direct`（并在日志里说明原因）；或在 Everything 搜索串里加路径前缀约束（`path:C:\...\subtree\`）。

### FD-10（中）`_全部存储设备.md` 的读-改-写竞态与残留条目

- **位置**：`Render.cs` 577-622 `WriteGlobalIndex`。
- **问题**：
  1. 并发：两个卷的子进程同时渲染时各自「读整文件 -> 删自己的行 -> 追加自己的行 -> 整体重写」，典型的 lost update（后写者覆盖前者新增的行）。
  2. 残留：只按 `[[<当前 volumeTag>_index]]` 剔除自己的旧行；卷标一变（`E_exFAT` -> `E_MYDISK`）旧行无人清理，留下指向已不存在笔记的悬空链接（`--verify-links` 之后会报 dangling）。
- **触发条件**：多卷同时完成扫描（作者自己也意识到 `maxConcurrentScans` 未实现）；或改动卷标。
- **影响**：全局入口丢条目 / 悬空链接。
- **建议修法**：全局索引改成「每个卷一个片段文件，入口页渲染时汇总」；或加文件锁 + 重试；或干脆由守护（单进程）在子进程结束后统一渲染。

### FD-11（中）`--verify-links` 的盲区

- **位置**：`LinkCheck.cs` 37-44（`byName` 文件名索引，`if (!byName.ContainsKey(name)) byName.Add(...)`）。
- **问题**：
  1. **同一个文件名在多卷里各有一份**时，`byName` 只保留第一个命中的路径 -> 其它卷里指向该名字的链接也被判成「可解析」，即便它其实指错了卷。
  2. **FD-02 的同名覆盖**它完全看不见（两行映射指向同一个文件，链接当然"可解析"）。
  3. 它只做「目标文件存在」的存在性检查，不校验「父链接是否指向真正的父」、不校验笔记数量与映射表行数是否一致。
- **触发条件**：多卷、同名目录、以及 FD-02 的碰撞。
- **影响**：`--verify-links` 从「护栏」退化成「安慰剂」——本报告里最严重的 FD-02 在它眼里是全绿。
- **建议修法**：增加断言「映射表行数 == 磁盘笔记文件数」「同一笔记名只允许出现一次」「每卷目录里声明的笔记都必须真实存在」；`byName` 改成 `Dictionary<string, List<string>>`，多命中就报歧义。

### FD-12（中）目录/卷在扫描中消失被吞成「空目录、零错误」-> 可能以 complete 收尾

- **位置**：`DirectEnumerator.cs` 101-127（`FindFirstFileExW` 返回 `ERROR_NO_MORE_FILES / ERROR_FILE_NOT_FOUND / ERROR_PATH_NOT_FOUND` 时统一 `win32Error = 0` 并返回 0 条）。
- **问题**：枚举失败原因被归一到「成功但零条目」。当目录在扫描途中消失（拔盘、网盘断线、临时目录被清）时，`ScanTask` 看不到任何错误：`errorDirs` 不增加、日志不报警，DFS 继续把剩余队列条目逐个"扫成空目录"，最终 `scanState=complete`（因为 `stack.Count==0`）。
- **触发条件**：可移动盘/U 盘/网盘在扫描中被拔掉或掉线（管理员原始需求里的核心场景之一）。
- **影响**：该卷被记成「扫描完成」，但内容只到断线那一刻；而 `complete` 又会让守护此后永久跳过它（只有指纹变化或再次插拔才会重扫，而重插不会换指纹 —— 见 FD-F 的镜像情形）。
- **证据**：代码路径确证（错误码归一段）；同时我做了两次「扫描中途删除子树」的动态尝试（`out-test\audit\vanish*`，`--slow-ms 250`，t≈3 s 删除被扫目录），**都没能复现出丢失条目**（删除后该目录仍被成功枚举），因此动态复现标「未证实」；正确做法是**在真机上用可移动盘拔一次**：扫描 `X:` 途中拔掉，检查最终 `scanState` 与 `errorDirs`。
- **建议修法**：把 `ERROR_PATH_NOT_FOUND`（3）与 `ERROR_NO_MORE_FILES`（18，空目录正常）分开处理：前者计入 `errorDirs` 并记日志；`ScanTask` 增加「卷根不可达」检测（`Directory.Exists(root)` 定期抽查，或累计错误超阈值）-> 直接收尾为 `partial` 并写 `lastError`。

### FD-13（低）绝对路径 `--subtree` 被接受：卷标签与内容不符

- **位置**：`ScanTask.cs` 65-76（`Path.Combine(root, opt.Subtree)`；`Path.Combine` 遇到带盘符的绝对路径会**丢弃**第一个参数）。`Args.cs` 222-228 只做了 `TrimStart('\\','/')`。
- **证据**（实测）：`--once E: --engine direct --subtree "C:\...\out-test\_rt"` 的结果：
  ```
  state=complete files=12 folders=9
  "root": "C:\\deepseekHarness_projects\\FastDiskInfo\\out-test\\_rt",
  "subtree": "C:\\deepseekHarness_projects\\FastDiskInfo\\out-test\\_rt"
  ```
  即：给 `E:` 建的状态与清单，内容其实是 C: 上的目录。渲染出来会是一篇叫 `E_exFAT` 的笔记描述 C 盘内容。
- **补充**：`..\..\` 这种相对穿越**无法跨盘**（`C:\..` == `C:\`，盘根的父亲是自己），所以"目录穿越到别的盘"只能靠绝对路径；而盘内的 `..\..` 无害（相对路径仍以 `scanRoot` 为基准，`rootLen` 也用 `scanRoot` 计算，实测正确）。
- **建议修法**：`--subtree` 校验「必须是相对路径、不含盘符、不含 `..`、规范化后仍以 `root` 为前缀」。

### FD-14（低）自制 JSON 解析对非法转义静默容忍

- **位置**：`ScanState.cs` 306-337（`Unescape` 的 `default: sb.Append(n)`）。
- **证据**（实测时误打误撞撞上）：伪造清单里写 `"p":"a\d87\data"`（单反斜杠，非法 JSON 转义），渲染出来是 `a` + `d87` + `data` 拼成了 `ad87data` 这个名字（笔记名 `L1_ad87data.md`）—— 解析器把 `\d` 当成 `d` 吃掉，路径分隔符彻底丢失，**没有任何告警**。
- **影响**：清单/状态被外部工具改坏、或跨版本格式变化时，会产生一批结构错乱但"看起来很成功"的索引。
- **建议修法**：`Unescape` 的 `default` 分支抛异常或至少 `Log.Warn` 一次；解析入口校验 `\\` 转义成对出现。

### FD-15（低）子进程参数拼接未转义引号

- **位置**：`Daemon.cs` 392-402 `JoinArgs`（仅当值含空格时加引号，不转义值里的 `"`）、330-336（`psi.Arguments` 是单个字符串，由 Windows 命令行规则再解析一次）。
- **影响**：`--out` / `--rules` 路径里带 `"` 时，参数会被拆错，子进程可能扫错目录或写错地方。属于「本机单用户 CLI」级别，风险低。
- **建议修法**：改用 `ProcessStartInfo.ArgumentList`（.NET 4.7+ 才有；本项目是 .NET Framework 4.x，可用 `QuoteArgument` 标准算法自行实现）。

### FD-16（低）单实例互斥用 `Local\`，与设计文档 `Global\` 不一致

- **位置**：`Daemon.cs` 67-81；`DESIGN.md` 第四节写的是 `Global\FastDiskInfo.Daemon`。
- **影响**：`Local\` 只在同一登录会话内互斥。换个用户会话/远程桌面会话/服务上下文再启动一个守护，两个都认为自己独占 -> 两个守护同时调度 -> 互相抢同一个卷（`ScanLock` 能挡住同卷并发写，但状态判断、全局索引写入仍会打架）。同时 `Local\` 也让「不同 `--out` 的两个守护无法共存」，与注释「同一份输出根只允许一个守护」的意图不符。
- **建议修法**：互斥名里带上 `--out` 的哈希（`Local\FastDiskInfo.Daemon.<hash>`），并按设计文档决定用 `Local\` 还是 `Global\`（后者需要相应权限）。

### FD-17（低）文件名含 `[[`、`]]`、换行会污染笔记

- **位置**：`Render.cs` 638-642 `EscapeCell`（只把 `|`->`\|`、CR/LF->空格）；标题行 341 `# <node.Name>`、439 `### 深层：<RelPath>`、343 `原始路径：\`<path>\`` **完全没有转义**。
- **影响**：文件/目录名里出现 `[[x]]` 时，Obsidian 会把文件表里的一格当成链接（多出的链接指向不存在的笔记 -> 双链图脏）；名字里带换行（NTFS 允许）会直接破坏标题结构与表格行数。反引号会破坏代码片段。
- **说明**：目录名侧已经在 `Sanitize` 里处理（`[ ] # | ^ : * ? " < > \ /` + 控制字符），`[[` 不会出现在**笔记名**里；问题只在**正文里原样展示的文件名/路径**。
- **建议修法**：正文展示名统一走一个 `EscapeInline()`（`[`->`\[`、`]`->`\]`、反引号->`\``、CR/LF->空格或 `<br>`）。

### FD-18（低）`--child` 无任何语义

- **位置**：`Args.cs` 284-288 解析进 `o.ChildMode`；全仓库无第二处使用（grep 只有定义）。
- **影响**：子进程与手工 `--once` 完全等价 —— 意味着子进程也会渲染、也会写日志、也会拿控制台输出（来源不明的行为），且"由守护拉起"这件事在行为上不可区分，排障时无法靠参数判断。建议要么真正用起来（例如子进程禁用渲染，把渲染收归守护串行做，顺带解决 FD-10），要么删掉以免误导。

### FD-19（低）本地时间与 UTC 混用

- **位置**：`ScanState.cs` 101（`UpdatedAt` = `DateTime.Now`）、`Daemon.cs` 286（用 `DateTime.Now` 与之比较）、`Heartbeat.cs` 42/44（UTC）。
- **影响**：同一个文件里两种时间基准；DST 切换或用户改表时，`(Now - UpdatedAt).TotalSeconds < 300` 会误判（可能把"正在扫"判成"已超时"从而起第二个子进程，或反过来）。

### FD-20（低）`reply_hwnd` 以 Int32 写入

- **位置**：`EverythingClient.cs` 277（`Marshal.WriteInt32(buf, p, (int)_replyWnd.ToInt64())`，结构体头 7 个 DWORD）。
- **影响**：64 位进程里 HWND 是 8 字节；当前实测窗口句柄都是小值（`0x280FC2` 量级），但理论上超过 `Int32.MaxValue` 时会截断，Everything 回不到窗口 -> 查询超时。同理 `Q2A` 用 32 位句柄是对的，`Q2W` 应按指针宽度写。实测未触发，`待证`。
- **建议修法**：按官方 `everything_ipc.h` 的 `EVERYTHING_IPC_QUERY2` 结构（`HWND` 是指针宽度）用 `Marshal.WriteIntPtr` 写，并按指针宽度计算 `headerLen`。

---

## 四、已排查、确认没问题的面（勿重复投入）/ verified-OK areas

1. **黑名单只匹配目录名、不误伤文件名** —— 成立。`Rules.Matcher.Matches(fullPath, dirName)` 只接收目录名与目录路径；`Renderer` 只对 `DirNode` 调 `ApplyRulesAndAggregate`，`FileNode` 从不参与判定。作者 `out-test\C_OS\L1_Desktop.md` 里 `tmp.txt`/`cache.log`/`logs.docx` 都正常列出，可作为反向证据。
2. **Everything 回复的 `flags`（folder 位）解析正确** —— 我一开始怀疑「`--once C:` 报 folders=全量、files=0、bytes=0 是 flags 解析错」，实测证伪：写了一个探针（`out-test\audit\ProbeFlags.cs`，`SW_HIDE` 窗口 + QUERY2W，打印前 8 条的 flags 与名称），MATCHPATH `C:` 的前 8 条确实是目录：
   ```
   [0] flags=0x00000001 folder=True name=' 我的文件' path='C:\Users\...\storage\ 我的文件'
   [4] flags=0x00000001 folder=True name='!!!SECURITY!!!' path='C:\!!!SECURITY!!!'
   [5] flags=0x00000001 folder=True name='#' path='C:\Program Files (x86)\...\es5-ext\array\#'
   [SUMMARY] dirs=8 files=0 of numitems=8
   ```
   按名称升序时「空格/`!`/`#` 开头」的目录排在最前，所以前十几万条全是目录是**正常现象**，不是 bug；`ext:cs` 的 smoke 也正确给出 `folder=False`。
3. **超长路径（> 260）处理正确** —— 实测造了一条 326 字符的深链（14 层 × 18 字符目录，每层一个文件），扫描结果 `files=15 folders=14 errors=0`，无遗漏。`WithLongPathPrefix`（≥240 字符加 `\\?\`）阈值设定合理：路径在 240-260 之间的不需要前缀，≥260 的已经被加前缀。
4. **字节累加不会溢出、目录大小不会重复计入** —— `ScanCounters.Bytes` 与 `DirNode.AggBytes` 都是 `long`（上限 9.2 EB，24 TB 网盘 × 数十次累加远未触及）；`counters.Bytes += e.Size` 只对文件执行，目录不进字节；`ApplyRulesAndAggregate` 对每个节点只访问一次，`AggBytes = 本节点直接文件 + 子节点 AggBytes`，不存在重复累加。
5. **五层汇总与第 4/6 层的计数关系正确** —— 条目计数只发生在「枚举到的直接子项」这一步，任何文件只被计一次；第 6 层及更深不建笔记只是**渲染**层面的组织，不影响计数。之前存在的「深层段落被每一级祖先重复渲染」问题已在并发修改中修好（见第五节）。
6. **`--subtree` 的目录穿越不可跨盘** —— `C:\..` == `C:\`（盘根的父亲是自身），所以 `..\..\` 无法跳出盘根；盘内 `..\..` 也被 `rootLen` 用 `scanRoot` 计算所抵消（实测 relDir 正确：`subtree=deepseekHarness_projects\...\_rt` 扫出的清单里相对路径正常）。
7. **`%USERPROFILE%` 展开不构成越权读取** —— 展开结果只用于**字符串比较**（`Matcher.Value`），从不打开、从不枚举、从不读文件内容；规则文件的来源（exe 同目录 / 环境变量 / `--rules`）都是本机用户可控路径，不存在"读取任意文件"的能力。
8. **日志不会无限增长** —— `PruneOldLogs()` 在跨天第一次写入时清理 `fastdiskinfo-YYYYMMDD.log` 中早于「今天-14 天」的文件（`Log.cs` 82-103），规则与注释一致；`Directory.GetFiles` 的 `fastdiskinfo-*.log` 通配 + 尾 8 位日期解析，写错名字的文件不会被误删。
9. **没有把用户路径拼进 shell 命令** —— 子进程用 `ProcessStartInfo` + `UseShellExecute=false` 启动 exe，不经 `cmd`/`powershell`，不存在命令注入面（引号转义问题另见 FD-15，属参数解析，不是注入）。

---

## 五、并发修改与我这两条的确认（供作者核对）/ concurrent fixes observed

审计期间另一会话在改同一份代码，其中两个改动与我独立发现的问题重合，**修法我复核后认为是对的**：

1. **五行渲染的「深层段落重复」** —— 旧构建（18:33）实测：`C:\...\out-test\_rt\chain` 深度 7 的链，`L1_chain.md`、`L2_a.md` 都各自带一份 `## 深层（第 6 层及更深…）`，其中的文件「归属」链接分别写成 `[[L1_chain]]`、`[[L2_a]]` —— 同一个文件被 5 篇笔记重复声明归属，笔记体积按层数膨胀（对 C 盘这种深树是数倍放大）。现网 `Render.cs` 改成 `if (node.Depth == MaxNoteDepth) AppendDeepSections(...)`，只由第 5 层负责，与 DESIGN 8.2 一致，**修法正确**。
2. **`--render` 拿不到清单时会 fail-loud** —— 现网 `Render.cs` 增加 `InventoryMissing` 标记，`Program.cs` 666-668 在清单缺失时写 `[RENDER] 清单缺失，未生成笔记` 并按失败处理。旧构建实测是「静默产出 0 文件索引、退出码 0」。**方向上正确**，但它只挡住了「渲染时清单不存在」；**FD-01 的根因（Everything 引擎压根不产出清单、且把卷标成 complete）没有被这条挡住**，因为那时连渲染都不会被调用。

---

## 六、运维补充缺口（作者 18 项清单之外）/ additional ops gaps

1. **扫描完成与渲染完成不是一个原子步骤**：`scanState=complete` 在扫描收尾时写（ScanTask 353-361），渲染是之后的可选动作（Program 408-427）。渲染失败/被打断/清单没写，卷依然是 `complete`，守护永不重试 -> 索引永久缺失。建议引入 `rendered=complete` 之类的独立状态，或让「守护在子进程结束后串行渲染并校验产物」。
2. **输出目录自指**：默认 `--out C:\FastDiskInfo` 位于 C 盘；用直枚举扫 C 时，索引会把自己的 `_state`/`_logs`/`.md` 也收进去，且每次重扫都在变（越扫越大）。建议把输出根（以及 `--out` 指向的任何目录）加入强制 SKIP。
3. **`_state` 无配额/无清理**：每卷一个 `inventory.jsonl`（C 盘量级 238 万行 ≈ 300 MB 级）+ `queue.jsonl`（每目录 2 行）；论文档里没有保留策略、没有压缩、没有"扫完即可归档清单"的设计。多块大盘长期使用会吃掉可观空间。
4. **没有"扫描卡住"的判据**：心跳里 `lastScan.startedAt` 有记录，但没有任何地方用「已运行 > 阈值且无进度」来告警或强杀重来；29 分钟的大扫与"挂死"在外部观察上是同一个样子。
5. **失败无退避（作者已列）+ 无并发上限（作者已列）+ 无 `--force`（作者已列）** —— 这三条作者已知，此处不重复；补充一条与之相关的：**没有"欠扫清单"**。某个卷因为 FD-06/FD-12 而停摆时，除了翻日志没有别的地方能看到"这块盘没有索引"（建议总索引或心跳里维护 `state != complete` 的卷清单）。

---

## 七、复现命令（供后人核对）/ reproduction

```powershell
cd C:\deepseekHarness_projects\FastDiskInfo
# FD-01 Everything 引擎无清单、渲染为空索引
.\bin\FastDiskInfo.exe --once C: --page 100 --max-pages 1 --out out-test\audit2 --no-render
.\bin\FastDiskInfo.exe --render C: --out out-test\audit2     # 文件总数 0 / 总容量 0 B
# FD-02 笔记名哈希碰撞导致覆盖（伪造清单已随报告提供）
.\bin\FastDiskInfo.exe --render Q: --out out-test\audit\fake
# FD-03 状态文件截断后 resume
#   先扫一个小树，再把 <out>\_state\C.state.json 截断到前 200 字节，然后
.\bin\FastDiskInfo.exe --once C: --engine direct --subtree deepseekHarness_projects\FastDiskInfo\out-test\_rt --out out-test\audit\resume2 --resume
# FD-07 except 规则不生效
.\bin\FastDiskInfo.exe --render Q: --out out-test\audit\fake --rules out-test\audit\rules-except.json
# FD-09 --subtree 在 everything 引擎下失效（注意会扫全卷，加 --max-pages 1 观察即可）
.\bin\FastDiskInfo.exe --once C: --subtree out-test\_rt --max-pages 1 --out out-test\audit3
# FD-13 绝对路径 --subtree
.\bin\FastDiskInfo.exe --once E: --engine direct --subtree "C:\deepseekHarness_projects\FastDiskInfo\out-test\_rt" --out out-test\audit\subtree --no-render
```

---

## 八、给作者的修复优先级建议 / suggested order

1. **FD-01**（否则"常驻 + 索引"这条主线在最主要的盘上不成立）-> 工作量最大，但它是"能不能上线"的门。
2. **FD-03 / FD-05**（静默数据错误 + 静默失效，改动最小：几十行结构校验 + 状态机收尾条件）。
3. **FD-02**（唯一会**丢数据**的渲染 bug，改 `AssignNoteNames` 一个循环 + 一处 fail-loud）。
4. **FD-04**（生产环境第一颗地雷：一次热插拔能把守护打崩）。
5. **FD-06 / FD-12**（"盘没被索引"的两条静默路径，直接影响管理员对工具的信任）。
6. **FD-07**（规则语义与文档不符，属于"承诺没兑现"，但不损失数据）。
7. **FD-F 的建议 2**（序列号取不到时不要跳过扫描，五行代码）。
8. 其余低危项可随迭代处理。

---

（报告结束 / end of report）
