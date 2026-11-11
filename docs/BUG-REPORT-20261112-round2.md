# FastDiskInfo 部署前独立复查报告（第二轮全盘复查）

- 复查角色：独立代码审阅者（未参与本项目开发），由协调会话 v6（session-46e30f76-e86b-45dc-b868-e73a1944954f）派发
- 复查会话：session-32309fab-7d85-45df-923f-ac6e1769a763
- 复查时间：2026-11-12 02:18 ~ 02:50（北京时间）
- **基线 commit：`b24288639936770b92538e3e2a98af1b431829d8`**（feat(B3): 折叠方案 A + 卷前缀命名方案 2 + FD-13/15/17）
- 基线状态：工作树干净（`git status --short` 无输出）；本轮未改动任何 `src\*.cs`、未改动 DESIGN/CHANGELOG、未做任何 git 操作
- 编译验证：用 README 的文件清单直接编译 **失败**（见 R2-11）；补上 `src\ScanLock.cs` 后 `/warn:4` **0 警告 0 错误**，产物 `bin\FastDiskInfo.exe`（114,688 字节）
- 测试产物：`out-test\r2`（折叠/命名合成用例）、`out-test\r3`（续跑与子树）、`out-test\r4 space`（守护端到端 + 含空格输出根）、`out-test\r6`（空清单销毁复现）、`out-test\r7`（tmp.txt 反例）、`tmp\r2-*.log`、`tmp\r2-mk.py`

---

## 0. 结论摘要

| 严重度 | 条数 | 编号 |
| --- | --- | --- |
| 严重 | 1 | R2-01 |
| 高 | 1 | R2-02 |
| 中 | 5 | R2-03 / R2-04 / R2-05 / R2-06 / R2-07 |
| 低 | 6 | R2-08 / R2-09 / R2-10 / R2-11 / R2-12 / R2-13 |

**是否发现「比上一轮更严重」的问题：是。**
R2-01（空清单/清单缺失时渲染会静默删除该卷全部笔记并返回退出码 0）属于**不可逆的数据销毁**，严重度高于上一轮最高的 FD-02（同名笔记互相覆盖）：FD-02 只是单篇被覆盖，R2-01 是一次误操作整卷索引归零，且**没有任何报错信号**。上一轮报告里没有这一类「渲染层不校验清单可信度」的条目。

折叠方案 A 与卷前缀命名的**主干逻辑经合成用例与真实数据双重验证是正确的**：上溯挂靠、深层段落层级、跨卷唯一命名、五层边界、标题转义均无错。问题集中在**渲染层的「清理」与「信任输入」策略**，以及**续跑的状态字段一致性**上。

---

## 1. 详细发现

### R2-01（严重）空清单或清单缺失时，渲染会静默删除该卷全部笔记，并以退出码 0 收尾

- 文件:行号
  - `src\Render.cs:394-400`（`InventoryMissing` 只判「文件不存在」，不判「文件为空」）
  - `src\Render.cs:436-454`（遗留笔记清理：`written` 里没有的一律 `File.Delete`）
  - `src\Render.cs:458-473`（收尾自检只写日志，不阻断已发生的删除）
  - `src\Program.cs:408-421`（`--once` 分支不检查 `InventoryMissing`/`PostCheckFailed`，直接返回 `sr.ExitCode`）
  - `src\Program.cs:673-678`（Everything 分支把「清单非空」当作 `complete` 的前置条件，但渲染侧不看这个条件）
  - `src\ScanTask.cs:392-399`（0 条目的扫描照样判 `complete`）
- 触发条件（任一即可）
  1. `--once <盘> --subtree <一个空目录或不可枚举目录>`：清单被重写为 0 行，随即渲染；
  2. 扫描进程在「删除旧清单 -> 写入第一行」之间被杀（磁盘满、强杀、拔盘、断电）；
  3. `_state\<盘>.inventory.jsonl` 被人工清理、被同步工具截断、或卷可挂载但枚举返回 0 条（本机的 E: 读卡器无介质时 `Directory.Exists("E:\")` 为真、枚举 0 条，属此类）。
- 影响：该卷目录下**全部已生成的笔记被删除**（不可恢复，项目没有任何备份机制），总索引被重写为「扫描状态 complete、零条目」的空索引，退出码 0，守护记 `complete` 不重扫。用户侧表现是「索引突然全空了，日志里没有任何 ERROR」。
- 证据（实测复现，两次）

  实测 A —— 清单文件缺失（`out-test\r2`，渲染前 19 篇 md）：
  ```
  [ERROR] [render] 清单缺失 / inventory missing: ...\out-test\r2\_state\C.inventory.jsonl
  [INFO ] [render] 清理上一轮遗留笔记 / removed stale notes: 17
  [ERROR] [render] 自检失败：磁盘笔记 2 篇，期望 1 篇（重名 0 次）/ post check failed: on disk 2, expected 1
  EXIT=9        <-- 退出码非 0，但 17 篇笔记已经被删掉了
  ```

  实测 B —— 清单存在但为 0 字节（更有代表性，**退出码 0**）：
  ```
  EXIT=0
  [INFO ] [render] 清理上一轮遗留笔记 / removed stale notes: 17
  [RENDER] volume=C_OS notes=0 links=1 degraded=0 skipped=0 ...
  after: 1 md   （只剩 C_OS_index.md）
  ```

  实测 C —— 端到端真实命令（`out-test\r6`，未做任何人工干预，只有一条正常命令行）：
  ```
  FastDiskInfo.exe --once C: --subtree deepseekHarness_projects\FastDiskInfo\tmp\empty-dir --engine direct --out out-test\r6 --rules out-test\r6\rules.json
  EXIT=0
  [INFO ] [scan] 结束 state=complete files=0 folders=0 bytes=0 errors=0 junctions=0 pending=0 ... inventory_lines=0
  [INFO ] [render] 清理上一轮遗留笔记 / removed stale notes: 17
  r6 notes before: 18  ->  r6 notes after: 1
  index: | 扫描状态 | complete |   原始路径：`C:\deepseekHarness_projects\FastDiskInfo\tmp\empty-dir`
  ```
- 建议修法（三条都要）
  1. **渲染前置硬校验**：`Render()` 在 `BuildTree` 之后、任何 `File.Delete` 之前，把「清单行数」与「上一次成功渲染的笔记数」比对（建议持久化到 `_state\<盘>.render.json`）；行数为 0，或新笔记数 < 上次的 50%，一律**拒绝清理并跳过写盘**，退出码非 0（例如 17）并写 ERROR。`InventoryMissing` 的判断同时改为「文件不存在 **或** 文件长度 0 **或** 有效行数 0」。
  2. **清理只在清洁成功时执行**：把遗留清理挪到 `stats.PostCheckFailed == false` 判定之后，并且仅当本轮 `NotesWritten > 0`。
  3. **扫描侧降级**：`ScanTask` 在 `files + folders == 0` 时不要把状态写成 `complete`（见 R2-13），否则守护侧会认为卷已完成。

---

### R2-02（高）卷目录里用户自己放的 Markdown 会被当成「上一轮遗留笔记」删除

- 文件:行号
  - `src\Render.cs:438-449`（`written` 之外、且匹配 `IsGeneratedNoteName` 的 `*.md` 一律 `File.Delete`）
  - `src\LinkCheck.cs:264-278`（`IsGeneratedNoteName`：名字里**任意位置**出现 `_L<数字>_` 即判为本工具生成）
- 触发条件：输出根就是 Obsidian 库的根，用户在 `<out>\<盘标识>\` 目录下自己建/改名一篇笔记，名字里恰好含 `_L<数字>_`（例如 `2026_L1_计划.md`、`budget_L2_plan.md`、`项目_L3_清单.md`）。下一次该卷扫描/渲染即被删除。
- 影响：用户笔记被静默删除（Obsidian 库内数据丢失，不可恢复）。
- 证据（实测）
  ```
  写入 out-test\r2\C_OS\MyOwnNote.md
  写入 out-test\r2\C_OS\budget_L2_plan.md
  FastDiskInfo.exe --render C: --out out-test\r2 --rules out-test\r2\rules.json
  EXIT=10
  [INFO ] [render] 清理上一轮遗留笔记 / removed stale notes: 1
  [ERROR] [render] 自检失败：磁盘笔记 19 篇，期望 18 篇
  渲染后目录内容：只剩 MyOwnNote.md（budget_L2_plan.md 已被删除）
  ```
- 建议修法：把「本工具写过哪些文件」持久化（`_state\<盘>.notes.json`，本轮写完 `written` 后整体覆盖保存）。遗留清理只删**上一份清单里有、本轮清单里没有**的文件，不再靠名字模式猜。名字模式只用于 `--verify-links` 的识别，不用于删除。

---

### R2-03（中）换卷标后旧卷目录与旧片段永久残留，全局入口永久重复列出同一块盘（FD-10 声称已修，实测未修）

- 文件:行号：`src\Render.cs:788-801`（片段清理条件是「卷目录不存在」，而换卷标时旧目录恰恰**存在**）
- 触发条件：给某块盘改卷标（Windows 常见操作），再次扫描该盘。`VolumeTag()` 用 `盘符_卷标` 生成目录名与笔记前缀，卷标一变目录名与全部笔记名都变。
- 影响
  1. 旧 `<盘符>_<旧卷标>\` 目录与其中全部笔记永久留在库里（体积随时间线性增长）；
  2. `_全部存储设备.md` 的「设备清单」永久出现两行指向同一块盘的陈旧条目（旧行的文件数/容量永远是旧值，属**陈旧数据**）；
  3. 旧片段 `<旧卷标>.frag` 永不清理，`LinkCheck` 在旧索引格式不一致时会持续报 `mapping_mismatch`（实测 exit 1）。
  4. 因为名字前缀不同，`ambiguous` 仍是 0，**现有校验器不会报警**——属静默失效。
- 证据（实测，模拟「上次的卷标已变」）
  ```
  预置：out-test\r2\C_OLDLABEL\（含 C_OLDLABEL_index.md）+ _state\volumes\C_OLDLABEL.frag
  执行：FastDiskInfo.exe --render C: --out out-test\r2 --rules out-test\r2\rules.json  (EXIT=0)
  结果：_全部存储设备.md 仍有两行
        - [[C_OLDLABEL_index]]  文件 999 个，9.9 GB（999 B）
        - [[C_OS_index]]  文件 18 个，1.8 KB（1,800 B）
        frags: C_OLDLABEL.frag 仍在；C_OLDLABEL 目录仍在
  ```
- 建议修法：片段内容里带上卷的身份（`Daemon.Fingerprint` 里的卷序列号），重建入口页时按序列号判重：同一序列号只保留当前卷标一条，并删除旧片段的对应卷目录（或先把旧目录整目录改名为 `<旧标签>.stale-<日期>` 并记日志，让用户知情）。另加一条「同一盘符只允许一个卷目录」的不变式检查。

---

### R2-04（中）子进程僵死永不回收，卷会永久停在 running

- 文件:行号：`src\Daemon.cs:286`、`src\Daemon.cs:315`、`src\Daemon.cs:429-458`（`ReapChildren` 只处理 `HasExited`）
- 触发条件：子进程卡住不退出。真实来源很明确：直枚举走到断线的网络盘/掉线的 USB（SMB 挂起可长达数十分钟甚至永久）、Everything 查询在 15 s 超时之外仍有底层阻塞。全仓 **没有任何 `WaitForExit(timeout)` / `Child.Kill()`**（`Select-String "WaitForExit|\.Kill\("` 零命中）。
- 影响
  1. `PumpQueue` 的 `if (rt.Child != null && !rt.Child.HasExited) continue;` 使该卷**永远不再被调度**，且队列条目在 spawn 时已 `RemoveAt`，不会自行重排；
  2. 期间所有到达事件被 `[event] ... 正在扫描中，忽略重复到达` 吞掉；
  3. 状态文件停在 `running`，FD-06 的「僵死判定」分支（`Daemon.cs:336-360`）**只在子进程已退出时才可能走到**，因此永远不会被触发；
  4. 心跳仍在正常写（`at` 一直新鲜），外部看门狗看不出异常。用户侧表现：插拔该盘无数次也不再更新索引，直到重启守护。
- 证据（代码，静态确证）
  ```
  Daemon.cs:315  if (rt.Child != null && !rt.Child.HasExited) continue;   // 子进程活着就完全不看状态文件
  Daemon.cs:336  if (st != null && st.ScanState == "running") { ... }      // 只有上面这行不 continue 时才可能执行
  全仓 grep：WaitForExit 0 处，.Kill( 0 处
  rt.ChildStartedAt 已记录（Daemon.cs:407）但从未被读取
  ```
- 建议修法：在主循环里对每个 `rt.Child` 做超时判定：`(UtcNow - rt.LastScanStartUtc) > 阈值`（建议 6 小时，或 `state.updatedAt` 停滞超过 10 分钟且清单/队列字节数不再增长）-> 记 ERROR、`Child.Kill()`、把状态改写为 `interrupted`、重新入队。另把「子进程存活时长」写进心跳，便于外部看门狗判读。

---

### R2-05（中）中断的部分扫描也会立即渲染，用残清单覆盖上一份完整索引

- 文件:行号
  - `src\Program.cs:407-421`（直枚举分支：`ScanTask.Run` 返回后**不看** `sr.ScanState` 就渲染）
  - `src\Program.cs:690-710`（Everything 分支：只要求清单非空，不看 `complete`）
  - `src\ScanTask.cs:392-399`（`partial` / `interrupted` 的退出码是 1，但这条路径照样走到渲染）
- 触发条件：扫描被 Ctrl-C / `--max-entries` / 拔盘中断，或 Everything 分页在某一页超时后提前结束。
- 影响：上一份完整索引被残缺索引替换（配合 R2-02/R2-01 的清理机制，旧笔记直接被删）。索引里虽然有 `| 扫描状态 | partial |` 字段可自证，但**没有任何醒目标记**，且旧数据已经没了。实测 `out-test\r3` 就是这种产物：`inventory_lines=42488` 的残清单渲染出 4 万目录的树。
- 证据
  ```
  tmp\r2-resume.log
  [INFO ] [scan] 结束 state=partial files=41 folders=42565 ... pending=42561
  [ONCE] direct done state=partial ...
  [WARN ] [render] 笔记名冲突 30096 次，已按序号去重（追加序号 11 次）   <-- 随即开始渲染
  ```
- 建议修法：渲染前置条件改为 `state == complete`（或至少 `pending == 0`）；非 complete 时只写一篇 `<卷>_partial.md` 覆盖页并明确「本次扫描未完成，索引保留自 yyyy-mm-dd HH:mm」，绝不动既有笔记。

---

### R2-06（中）从 `--subtree` 扫描续跑时，两套相对路径被混进同一份清单，渲染出 `..` 幽灵节点

- 文件:行号
  - `src\ScanTask.cs:83-94`（每次运行都用**本次参数**重算 `scanRoot`，不从状态恢复 `Subtree`）
  - `src\ScanTask.cs:111-182`（续跑分支直接复用旧状态与旧队列，但 `scanRoot`/`rootLen` 已是新的）
  - `src\ScanTask.cs:244`（`rootLen` 按新的 `scanRoot` 计算，`relDir` 随之错位）
  - `src\Daemon.cs:392-397`（spawn 时只追加 `--resume`，**从不传 `--subtree`**）
  - `src\Render.cs:391-392`（渲染时 `volumeRoot` 取 `state.Root`）
- 触发条件：先手工 `--once <盘> --subtree <X>` 且被中断（state=partial/interrupted，engine=direct），随后守护按 FD-06 逻辑 spawn `--once <盘> --resume`（不带 `--subtree`）。这是守护的正常路径，**不需要用户再做任何错事**。
- 影响：同一份清单里前半段是「相对子树」的路径（`appcompat`），后半段是「相对盘根」的路径（`..\Windows\zh-CN\...`）。渲染时把这些 `..` 当成真实目录名，树里出现 `..` 与 `Windows` 两个幽灵层级，层级数虚增 2，笔记名被清洗成 `C_OS_L1__`，总索引与映射表里的「原始路径」全部变成 `C:\..\Windows\..\Windows\...` 这种非法串。属**静默的数据错误**，校验器查不出（链接都自洽）。
- 证据（实测）
  ```
  out-test\r3 状态：{"root": "C:\\..\\Windows", "subtree": "..\\Windows", "scanState": "partial"}
  执行：FastDiskInfo.exe --once C: --resume --engine direct --max-entries 40 --out out-test\r3
  [resume] volume=C journal_bytes=4470 records=91 done_dirs=1 pushed=90 pending_dirs=89
  [scan] 结束 state=partial ... inventory_lines=42488
  清单第 117-121 行（续跑追加的部分）：
  {"p":"zh-CN","d":1}
  {"p":"{427AB09C-...}","d":1}
  {"p":"..\\Windows\\{427AB09C-...}\\DellUpdateApp.msi","d":0,...}
  {"p":"..\\Windows\\zh-CN\\bfsvc.exe.mui","d":0,...}
  ```
- 建议修法：续跑分支必须以 `state.Subtree`（配合 `ArgParser.DriveRoot`）重建 `scanRoot`，并把它与命令行传入值做一致性断言，不一致就拒绝续跑（改写 `interrupted` 让守护重扫）；或者干脆在状态里记录「清单路径的基准根」`inventoryRoot`，渲染时用 `inventoryRoot` 而不是 `scanRoot`/`Root`。另：`Daemon.TrySpawnChild` 应把 `state.Subtree` 一并传给子进程。

---

### R2-07（中）目录名含 `[` `]` 时，「原始路径」被写成带双重反斜杠的非法串（数据错误）

- 文件:行号
  - `src\Render.cs:492`（标题行：正确）
  - `src\Render.cs:494`、`src\Render.cs:597`、`src\Render.cs:650`、`src\Render.cs:721`、`src\Render.cs:731`（都在 `` ` `` 代码段内调用 `EscapeBrackets`）
  - `src\Render.cs:879-883`（`EscapeBrackets` 只是插入反斜杠）
- 触发条件：任何真实目录名含 `[` 或 `]`（本项目上一轮已实测本机 C: 上存在名为 `[[` 的真实目录，不是假想）。
- 影响：Markdown 代码段（`` `...` ``）里反斜杠不是转义符（CommonMark 规定代码段内反斜杠原样显示），所以 Obsidian 里显示、复制出来的是 `C:\D1\\[\[` —— **一个不存在的路径**。而「原始路径 / 映射表」正是本产品唯一用于「回查磁盘」的字段，一旦被污染就失去用途。
- 证据（实测）
  ```
  笔记 # \[\[           <-- 标题正确，渲染为 [[
  原始路径：`C:\D1\\[\[`   <-- 应为 C:\D1\[[ ，实际多出反斜杠
  映射表：| [[C_OS_L2__]] | `C:\D1\\[\[` |
  笔记 # a\[b\]c        <-- 标题正确
  原始路径：`C:\D1\a\[b\]c`  <-- 应为 C:\D1\a[b]c
  ```
- 建议修法：代码段内不要用反斜杠转义。方括号在代码段里本来就不会被解析成双链，直接原样输出即可；若担心某些解析器，可把代码段换成加零宽字符/全角括号，或改为普通文本 + `\[` 转义（此时反斜杠才生效）。标题行与表格单元格的 `EscapeBrackets`/`EscapeCell` 保持现状（实测有效）。

---

### R2-08（低）折叠段落里同一篇子笔记被重复列出两次

- 文件:行号：`src\Render.cs:587-640`（`AppendFoldedSections` 对每个折叠节点都调 `AppendHangingNotes`）+ `src\Render.cs:352-375`（该函数会递归到全部更深层）
- 触发条件：折叠链长度 >= 2，且更深处有成篇的子笔记（`except -> full`）。本项目的规则文件里 `C:\Windows -> summary` + `WinSxS -> skip` 就是这种结构。
- 影响：同一篇笔记在父笔记里出现两次，读者无法判断它到底挂在哪一层；`LinksWritten` 计数虚高。
- 证据（实测 `out-test\r2\C_OS\C_OS_L1_A.md`）
  ```
  ### 深层：F1
  汇总：文件 3 个 / 目录 3 个 ...
  - 子笔记：[[C_OS_L3_S1]]  （真实路径 `C:\A\F1\S1`）
  - 子笔记：[[C_OS_L4_S2]]  （真实路径 `C:\A\F1\F2\S2`）

  ### 深层：F1\F2
  汇总：文件 2 个 / 目录 1 个 ...
  - 子笔记：[[C_OS_L4_S2]]  （真实路径 `C:\A\F1\F2\S2`）      <-- 重复
  ```
- 建议修法：`AppendFoldedSections` 里维护一个 `HashSet<string> emitted`，`AppendHangingNotes` 输出前判重（只在该笔记自己的折叠区第一次出现时列出）。

---

### R2-09（低）`--verify-links` 的 `ambiguous` 不参与失败判定，命名回归会静默通过

- 文件:行号：`src\LinkCheck.cs:22-26`（`Ok` 不含 `AmbiguousNames`）+ `src\Program.cs:915`（`ok = r.Ok && BackLinkMissing.Count == 0`）
- 触发条件：任何导致跨卷/跨目录同名笔记的回归（例如卷前缀方案被改回旧格式）。
- 影响：`ambiguous` 的 2869 -> 0 是本轮的核心卖点之一，但它**只是一行打印，不进退出码**。一旦回归，CI/人眼都不会被拦下。
- 证据
  ```
  LinkCheck.cs:26  internal bool Ok { get { return Dangling.Count == 0 && MappingMismatch.Count == 0 && MissingNotes.Count == 0; } }
  Program.cs:915    bool ok = r.Ok && r.BackLinkMissing.Count == 0;
  ```
- 建议修法：`Ok` 加入 `AmbiguousNames == 0`；若确有「允许歧义」的场景，用独立开关显式打开。

---

### R2-10（低）`--once` 不检查渲染自检结果；而卷目录里出现任何非生成 md 都会触发自检失败（误报）

- 文件:行号
  - `src\Program.cs:407-421`（`--once` 只用 `stats` 打印，从不看 `PostCheckFailed`/`DuplicateNoteNames`，最终返回 `sr.ExitCode`）
  - `src\Program.cs:888-892`（`--render` 分支才检查）
  - `src\Render.cs:458-467`（`onDisk != NotesWritten + 1` 即失败，但 `onDisk` 统计的是目录下**全部** `*.md`）
- 触发条件：卷目录里存在任何非本工具生成的 `*.md`（用户笔记、Obsidian 同步产物、`.bak` 之类）。
- 影响
  1. 守护的每一个子进程都会在日志里写 `[render] 自检失败` 却仍以 0 退出，把「真故障」和「误报」混在一起，自检信号失效；
  2. 反过来，真正的重复/覆盖故障在 `--once` 路径下也没有任何非零退出码传给守护。
- 证据（实测）：`out-test\r2` 放入 `MyOwnNote.md` 后 `--render` 返回 `EXIT=10`，日志 `自检失败：磁盘笔记 19 篇，期望 18 篇`（实际没有任何笔记丢失）。
- 建议修法：`onDisk` 只统计「本轮 `written` 集合 + 由 `_state\<盘>.notes.json` 记录的历史集合」里的名字（与 R2-02 的修法共用一份清单）；`--once` 路径在 `PostCheckFailed || DuplicateNoteNames > 0` 时也要让子进程返回非零码。

---

### R2-11（低）README 的构建命令缺少 `src\ScanLock.cs`，照抄必失败

- 文件:行号：`README.md:24-33`
- 触发条件：按文档执行构建。
- 影响：全新部署者第一条命令就失败（本项目只有这一份构建说明），且 `ScanTask.cs:65` / `Program.cs:441` 都依赖 `ScanLock`。
- 证据（实测）
  ```
  csc.exe ...（按 README 的 14 个文件）... 
  src\ScanTask.cs(65,20): error CS0246: 未能找到类型或命名空间名"ScanLock"
  src\Program.cs(441,24): error CS0246: 未能找到类型或命名空间名"ScanLock"
  EXIT=1
  ```
  补上 `src\ScanLock.cs` 后：`EXIT=0`，`/warn:4` 零警告，产物 114,688 字节。
- 建议修法：在 README 的 csc 文件清单里加入 `"$src\ScanLock.cs"`；更好的是改成用通配或 `@rsp` 文件，避免以后再漂移。

---

### R2-12（低）续跑会丢弃守护传入的新卷指纹，续跑完成后下次启动仍会全量重扫

- 文件:行号：`src\ScanTask.cs:113-124`（续跑分支 `state = loaded;` 之后未用 `opt.Fingerprint` 更新）+ `src\ScanTask.cs:455`（只有 `NewState` 才写 `Fingerprint`）
- 触发条件：守护 spawn `--once <盘> --resume --fingerprint v2|...`（`Daemon.cs:390-397` 每次都传），且该卷之前留有 partial/interrupted 状态。
- 影响：续跑结束时状态文件里的 `fingerprint` 仍是上一次运行的值；`Daemon.StartupScanPass`（`Daemon.cs:237`）要求 `st.Fingerprint == 当前指纹`，一旦两者不同就重扫整卷（C: 约 10 分钟）。
- 证据（实测）：`out-test\r3` 续跑前后状态里的 `"fingerprint": ""` 保持为空（本次手工未传 `--fingerprint`，代码路径一致：`state = loaded` 后没有任何赋值）。
- 建议修法：续跑分支里 `if (!string.IsNullOrEmpty(opt.Fingerprint)) { state.Fingerprint = opt.Fingerprint; }`；同时对「指纹变化却仍在续跑」的情况显式拒绝续跑（换了盘不该沿用旧队列）。

---

### R2-13（低）零条目 / 高错误率的扫描仍判 `complete`，守护因此不再重扫

- 文件:行号：`src\ScanTask.cs:384-399`（仅当扫描根消失才 `interrupted`；`stack` 空即 `complete`）
- 触发条件：卷可挂载但枚举返回 0 条（读卡器无介质、即将失效的 U 盘、断线后部分恢复的网盘），或绝大多数子目录 `err != 0`。
- 影响：状态 `complete` + 指纹一致 -> 守护永久跳过该卷；配合 R2-01 会同时把旧索引删空。`counters.ErrorDirs` 虽写进总索引，但没有任何门限。
- 证据（实测）：`out-test\r6` 的 `--subtree <空目录>` 得到 `state=complete files=0 folders=0 errors=0`、`EXIT=0`。
- 建议修法：`files + folders == 0` 时判 `partial`（并写 `LastError`）；另加门限：`errorDirs > 0 && errorDirs * 10 >= 目录总数` 时判 `interrupted`。

---

## 2. 已排查、未发现问题（附理由，避免后人重复投入）

1. **折叠「上溯找最近非折叠祖先」**（`Render.cs:318-327`）：合成用例覆盖了三种形态 —— 单折叠层（`A\G\S3`）、两层折叠套叠（`A\F1\F2\S2`）、折叠节点即第一层且祖先只能是总索引（`E1`，其子 `deep` 也是折叠）。全部正确挂到最近的非折叠祖先（或 `_index`），无漏挂、无错挂。
2. **「真实深度」与「笔记链深度」是否可能不一致**（`Render.cs:282` + `BuildTree` 的 `Depth = parent.Depth + 1`）：层级完全由清单里的相对路径切分得出，与折叠无关；实测 8 层链 `B\D1..D8` 只有 D1..D4 成篇（真实深度 2..5），D5/D6/D7/D8 收在 `C_OS_L5_D4.md` 的深层段落里，且层级分别标注「第 6/7/8/9 层」。**不存在「第 6 层被当第 5 层」**。
3. **兄弟折叠节点同名时的撞名与挂错父**（`Render.cs:276-315` + `LinkCheck.cs:264-278`）：`Cx\X\Android` 与 `Cx\Y\Android` 得到 `C_OS_L3_Android` 与 `C_OS_L3_Android_6be6`，父链接各自指向 `C_OS_L1_Cx`，子笔记链接分别出现在 `深层：X` 与 `深层：Y` 段落下。真实数据同样成立（`E_exFAT_L3_com.hermes.mk` / `_f2c8`、`E_exFAT_L5_Download` / `_39d2`）。大样本下 30096 次撞名、仅 11 次需要追加序号，`duplicates=0`，无覆盖。
4. **五层边界**：成立（见第 2 条）。总索引「设备清单」说明文字与实际行为一致。
5. **FD-17 标题行转义**：`# \[\[`、`# a\[b\]c` 均正确渲染为原目录名，标题层级未被破坏；表格单元格里 `EscapeCell` 同时处理 `|`、`\`、`[`、`]`、CR/LF，含方括号的文件名/目录名不破坏表格（实测 `C_OS_L5_...` 各行）。**但代码段内的路径转义是错的，见 R2-07**。
6. **FD-13 绝对路径拒绝**：`--subtree "C:\Windows"` 与 `--subtree "\Windows"` 都返回 `EXIT=64` 并给出明确中文说明。附带核查「`..` 能否跨卷」：**不能** —— Win32 在卷根处夹紧 `..`（`E:\..\..\Windows` 解析为 `E:\Windows`），因此不会出现「给 E: 扫却记录 C: 内容」的跨卷错标；`--subtree ..\Windows` 只会记录成非规范前缀 `C:\..\Windows`（低危、未单列，建议顺带 `Path.GetFullPath` 归一化）。
7. **FD-15 `QuoteArg` / `JoinArgs`**：转义算法符合 Windows 规则（反斜杠仅在引号前成对、结尾反斜杠成对）。端到端实测：守护以含空格的 `--out "out-test\r4 space"` 启动，子进程参数日志为 `args="--once" "E:" "--out" "C:\...\out-test\r4 space" "--fingerprint" "v2|Removable||exFAT|127831900160|65383633"`，输出正确落在含空格的目录，`exit=0 state=complete files=176 folders=44`，未截断、未错解。
8. **守护 与 子进程 与 状态文件竞态（FD-04/06 修法）**：WMI 回调仅 `ConcurrentQueue.Enqueue`、主线程独占消费；`--simulate-arrival` 端到端验证了「入队 -> spawn -> reap -> 心跳更新」全链路；重复到达 5 秒后正确被 60 s 去抖拦截（`[debounce] E: arrival ignored (scanned 5s ago, debounce 60s)`）；FD-06 的把卷留在队列 + 退避（`DeferCount`/`DeferUntil`）逻辑正确。**唯一缺口是「子进程不退出」这条分支，见 R2-04**。
9. **状态文件损坏（FD-03）**：把 `C.state.json` 截断到 40% 后 `--resume`，日志 `状态文件损坏或被截断，按「无状态」处理（会重新扫描）(shaped=False, keys=False, bytes=187)`，并按新扫描重来，未误判为 complete。`timeZone` 新字段只写不读，`ParseStamp` 对旧本地时间戳仍兼容，续跑不受影响。
10. **多卷并发渲染 + 全局入口片段机制（FD-10 修法主干）**：每卷只写自己的 `<卷标识>.frag`，再在 `Local\FastDiskInfo.GlobalIndex` 互斥内汇总重建、`File.Replace` 原子换页。C: 与 E: 分别渲染后入口页正确含两条，无丢条目。**残留问题是「卷目录仍存在」时的旧片段无法识别，见 R2-03**。
11. **日志轮转**：按天滚动 + 保留 14 天（`PruneOldLogs` 用 `TryParseExact`，解析失败即忽略，不会误删）；日志目录不可写时退化为纯控制台并置 `s_logDir=null`，不抛异常。
12. **心跳字段**：`pid` / `at`（UTC ISO-8601 带 Z）/ `version` / `uptimeSeconds` / `watchMode` / `lastEvent*` / `lastScan.*` 齐全，可被外部看门狗按 `pid + at` 新鲜度判活（实测 496 秒运行期间 `at` 持续推进）。
13. **`--out` 归一化**：`Path.GetFullPath` 后传给子进程的是绝对路径，且子进程 `WorkingDirectory` 固定为 exe 目录，不会出现「守护与子进程对状态目录理解不一致」；含空格路径实测通过。
14. **`--once E:` 37 篇**：实测复现（`out-test\r4 space\E_exFAT\` 中 38 个 md = 37 篇笔记 + 1 篇总索引），与作者 claim 一致。
15. **README/types 与临时黑名单隔离（tmp.txt 反例）**：重建 `Desktop\{tmp.txt, cache.log, logs.docx, node_modules.txt}` + `Desktop\tmp\inside_tmp_dir.txt` + `dirname tmp -> summary` 规则，渲染结果：`tmp.txt` 等四个**文件**全部照常列入「## 文件」表，只有 `tmp/` 目录作为 `- tmp/ （文件 1 个…）· SUMMARY · 已折叠，明细见下` 一行出现，其内容进「折叠与深层明细」。黑名单未误伤文件名，成立。
16. **JSON 非法转义（FD-14）**：保留原文 + 前 5 次告警并计数，不再吞掉反斜杠。

### 本轮未能实测的部分（如实标注）

- **Everything 引擎路径（FD-01/08/20）**：本机 Everything 未运行/未加载数据库（`engine=direct reason='... db_loaded=False totitems=0'`，`--selftest` 报 `available=true db_loaded=false`），Everything 分支只能做静态复查：「边拉边写清单」「按清单行数续跑」「无清单拒绝写 complete」三条逻辑自洽；**但 `--resume` 用「清单行数」当 offset 锚点的前提是「每个条目都写进了清单」，而 `RelativeToRoot` 对不在卷根下的条目返回空串并跳过写清单（`Program.cs:586-611` / `741-748`），此时锚点会偏小，续跑会重复拉取并写出重复清单行**（`BuildTree` 对目录名去重、但 `FileNode` 不去重，重复行会在文件表里重复出现）。标为**待证**，需在装了 Everything 的机器上验证。
- **磁盘写满**：无法在不影响本机的前提下制造写满，只做代码复查：`ScanTask` 的清单写入在 try 内（IOException -> `interrupted` + exit 7，`finally` 会 flush 并吞掉二次异常，可接受）；`Render` 的 `WriteNotes`/`WriteIndex` **没有** try，异常直接冒到 `Program.Main` -> exit 2，而状态此时已是 `complete`（`ScanTask.cs:394` 早于 `Program.cs:413`）-> 守护不会重扫、索引缺失。这一条与 R2-10 同源，已在建议里合并处理。
- **真实热插拔（WMI `Win32_VolumeChangeEvent`）**：只能用 `--simulate-arrival` 走同一处理链，真实 WMI 事件未在本轮制造。

---

## 3. 作者 10 条验收 claim 的独立复现结果

| # | claim | 复现结果 | 证据 |
| --- | --- | --- | --- |
| 1 | 笔记数 38,271 -> 2,205 | **对** | `out-test\v3\C_OS` 共 2206 个 md = 2205 篇笔记 + 1 篇总索引 |
| 2 | `ambiguous` 2869 -> 0 | **对** | `--verify-links --out out-test\v3`：`ambiguous=0 mapping_mismatch=0 missing_notes=0` |
| 3 | `dangling=0` | **对** | 同上：`links_total=6618 links_resolved=6618 dangling=0 backlink_ok=2203/2203`；合成用例（`out-test\r2`）同样 `dangling=0`（69/69） |
| 4 | 五层边界成立 | **对** | 8 层链实测：D1..D4 成篇，D5..D8 收在 `C_OS_L5_D4.md` 深层段，标注第 6/7/8/9 层 |
| 5 | `tmp.txt` 反例通过 | **对** | `out-test\r7`：四个同名撞黑名单的**文件**正常列出，只有 `tmp/` 目录降级 |
| 6 | `--once E:` 37 篇 | **对** | `out-test\r4 space\E_exFAT`：38 个 md = 37 + 索引；子进程 `state=complete files=176 folders=44` |
| 7 | 8 层链 6/7/8 层内容收在 `C_OS_L5_d` | **对** | 同 #4 |
| 8 | 同名目录 Android 在三个卷得到三个不同笔记名 | **部分对（只能验两处）** | 本机 `out-test\v3` 现只剩 C_OS 一卷，E/U 产物在 `out-test\E_exFAT`；单卷内两处 Android 正确去重（`_6be6`）。跨卷同名未在本轮的单一输出根里复现，标「未验证」 |
| 9 | 三卷根 verify-links 7196/7196 dangling=0 ambiguous=0 mapping_mismatch=0 | **未验证** | `out-test\v3` 目录下现在只有 `C_OS` 一卷（7196 这一组数据无法复现）；可复现的是单卷 6618 条全部可解析 |
| 10 | 编译 0 警告 | **对（前提修正）** | 按 README 清单编译**报 2 个错误**（R2-11）；补 `ScanLock.cs` 后 `/warn:4` 零警告零错误。作者显然用了另一份文件清单，README 与代码已经漂移 |

---

## 3.5 修复状态（2026-11-12 批次 4，commit 见 git log）
全部 13 条均已修复：R2-01（渲染三重保护 + 回收站）、R2-02（NoteManifest 生成清单）、R2-03（序列号识别换卷标）、R2-04（僵死子进程回收）、R2-05（仅 complete 才渲染）、R2-06（续跑子树一致性）、R2-07（代码段路径不再转义）、R2-08（子笔记去重）、R2-09（歧义纳入失败）、R2-10（自检按清单口径）、R2-11（README 通配编译）、R2-12（续跑接住指纹）、R2-13（0 条目/高错误率不判 complete）。详见 `CHANGELOG.md` 批次 4 一节与 `DESIGN.md` 第二十一节。

## 4. 建议的处置优先级

1. **R2-01 必须先修**（部署前阻塞项）：渲染层加「清单可信度」前置校验 + 清理前置条件；这是唯一会造成整卷索引不可逆丢失的缺陷。
2. **R2-02 与 R2-10 一起修**：都指向同一件事 —— 用一份持久化的「本工具写过的文件清单」替代「按名字猜」。
3. **R2-04、R2-06、R2-05** 属守护长期运行的静默失效与数据错位，建议同批修。
4. **R2-03** 需要在片段里引入卷身份（卷序列号已有 `DirectEnumerator.VolumeSerial`）。
5. **R2-07、R2-08、R2-09、R2-11、R2-12、R2-13** 可随后修，其中 R2-11 只改文档、成本最低。

---

## 5. 复现命令附录

```powershell
# 构建（注意：README 的清单缺 ScanLock.cs，见 R2-11）
$src = "C:\deepseekHarness_projects\FastDiskInfo\src"
& "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /platform:x64 /optimize+ /warn:4 `
  /target:exe /r:System.Management.dll /out:"C:\deepseekHarness_projects\FastDiskInfo\bin\FastDiskInfo.exe" `
  "$src\Log.cs" "$src\Args.cs" "$src\EverythingClient.cs" "$src\DirectEnumerator.cs" "$src\ScanState.cs" `
  "$src\ScanLock.cs" "$src\ScanTask.cs" "$src\EngineSelector.cs" "$src\Rules.cs" "$src\Render.cs" `
  "$src\LinkCheck.cs" "$src\VolumeWatch.cs" "$src\Heartbeat.cs" "$src\Daemon.cs" "$src\Program.cs"

# R2-01-C：空子树扫描把整卷索引删空（退出码 0）
& bin\FastDiskInfo.exe --once C: --subtree deepseekHarness_projects\FastDiskInfo\tmp\empty-dir `
  --engine direct --out out-test\r6 --rules out-test\r6\rules.json

# R2-03：换卷标后旧片段/旧目录残留
New-Item -ItemType Directory -Force out-test\r2\C_OLDLABEL | Out-Null
Set-Content out-test\r2\C_OLDLABEL\C_OLDLABEL_L1_OldDir.md "# OldDir" -Encoding UTF8
Set-Content out-test\r2\_state\volumes\C_OLDLABEL.frag "- [[C_OLDLABEL_index]]  x" -Encoding UTF8
& bin\FastDiskInfo.exe --render C: --out out-test\r2 --rules out-test\r2\rules.json
Get-Content out-test\r2\_全部存储设备.md -Encoding UTF8

# R2-06：从 --subtree 扫描续跑导致路径基准错位
& bin\FastDiskInfo.exe --once C: --resume --engine direct --max-entries 40 --out out-test\r3
Get-Content out-test\r3\_state\C.inventory.jsonl -Encoding UTF8 | Select-Object -Skip 116 -First 6

# R2-02 / R2-10：卷目录里的用户 md
Set-Content out-test\r2\C_OS\budget_L2_plan.md "user file" -Encoding UTF8
& bin\FastDiskInfo.exe --render C: --out out-test\r2 --rules out-test\r2\rules.json   # exit 10，且该文件被删
```

（本报告只读复查，未修改任何源码。全部测试产物位于 `out-test\r2`、`out-test\r3`、`out-test\r4 space`、`out-test\r6`、`out-test\r7` 与 `tmp\r2-*.log`、`tmp\r2-mk.py`。）
