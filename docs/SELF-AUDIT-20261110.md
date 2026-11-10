# FastDiskInfo 自查报告 / Self Audit

- 日期 / date: 2026-11-10
- 执行 / by: FastDiskInfo 执行会话 session-27c6f586-3824-4b6b-9a51-aea779288490
- 范围 / scope: 批次 1-4 已实现代码（14 个 C# 源文件），重点为协调方指定的五类风险面
- 方法 / method: **实测取证**（构造边界输入、跑真进程、看真日志），非静态推理；每条都附可复现命令
- 与外部审计的分工 / division: 本项目另有独立审阅会话做外部代码审计；本文件只覆盖「作者自己知道最可疑」的点

---

## 一、总览 / Summary

| 严重度 | 发现数 | 已修 | 未修（待拍板） |
| --- | --- | --- | --- |
| 高 | 3 | 3 | 0 |
| 中 | 6 | 5 | 1 |
| 低 | 5 | 2 | 3 |
| 信息 | 3 | - | - |

编译状态：`csc /platform:x64 /optimize+ /warn:4 /r:System.Management.dll` → **0 警告 0 错误**。

---

## 二、高严重度 / High

### H-1 深层内容在祖先笔记里重复（已修）

- **现象**：一棵深度 ≥6 的树，`L1`~`L4` 笔记里也各自输出了第 6 层及更深的 `### 深层` 段落，同一批文件在 5 篇笔记里重复出现，索引体积膨胀且与「第 5 层笔记收纳全部更深子孙」的设计冲突。
- **根因**：`AppendDeepSections` 对所有 FULL 节点都调用，而 `CollectDeep` 会一路下钻到深度 >5 的节点，于是每个祖先都各自收集了一份。
- **证据（修复前）**：`out-test\C_OS\L1_level01_abcdef.md` 含 20 个 `### 深层：` 小节；`--verify-links` 仍 0 悬空（所以单看链接检查发现不了）。
- **修复**：只有 `node.Depth == MaxNoteDepth（5）` 才输出深层段落。
- **证据（修复后）**：`L1_level01_abcdef.md` 的 `### 深层` 计数 **0**，`L5_level05_abcdef.md` **20**。
- **复现**：造 25 层目录链（每层放一个文件）→ `--once C: --engine direct --subtree <该链> --out <dir>` → 查 `L1_*.md` 是否含 `### 深层`。

### H-2 文件名含 `[[` / `]]` 会制造悬空双链（已修）

- **现象**：文件名 `a[[b]].txt` 被原样写进表格，Obsidian 会把 `[[b]]` 当成 wiki 链接，`--verify-links` 报 `DANGLING ... -> [[b]]`。
- **根因**：`EscapeCell` 只转义了 `|` 与换行，没有处理方括号。
- **修复**：`EscapeCell` 增加 `[` → `\[`、`]` → `\]`（并顺带转义反斜杠，避免出现 `\\[`）。
- **证据（修复后）**：索引里显示 `| a\[\[b\]\].txt |`、`| link\]\]name.txt |`；`--verify-links` → `links_total=398 links_resolved=398 dangling=0`。

### H-3 卷指纹抗碰撞不足（已修，**这是协调方点名的重点**）

- **结论：风险成立。** 原指纹 `v1|DriveType|VolumeLabel|DriveFormat|TotalSize` 只含四个易重复的属性；两块**同型号同容量**的 U 盘（卷标都为空、都是 exFAT、都是 128 GB）会得到**完全相同**的指纹 → 第二块盘插入时守护判定「已完成且指纹未变」→ **跳过扫描，索引里永远是第一块盘的内容**。
- **修复**：指纹升级为 `v2|DriveType|VolumeLabel|DriveFormat|TotalSize|VolumeSerial`，卷序列号通过 `GetVolumeInformationW` 取得（Windows 上每个卷在格式化时生成，物理盘之间冲突概率极低）。
- **证据**：实测 E: 的指纹由 `v1|Removable||exFAT|127831900160` 变为 `v2|Removable||exFAT|127831900160|65383633`（daemon 日志 `[spawn] ... --fingerprint v2|...|65383633`，状态文件同步）。
- **残余风险（如实记录）**：
  1. **网络盘/虚拟盘**若 `GetVolumeInformationW` 失败，序列号退化为 `na`，此时仍可能碰撞（例如两个同容量、同格式、同（空）卷标的 CloudDrive 挂载）。
  2. 指纹格式从 v1 升到 v2，**升级后首次启动会把所有卷判为「指纹变化」重扫一次**（一次性成本，属预期）。
- **建议（未做，等拍板）**：对 `serial == "na"` 的卷，把「首次挂载时间」或「卷根目录的最后写入时间」纳入指纹；或直接对这类卷禁用「跳过」，每次都扫。

---

## 三、中严重度 / Medium

### M-1 `--out` 相对路径未归一化（已修）

- **现象**：`--out ..\out-test\relout` 时，守护进程用 exe 目录做 `WorkingDirectory` 拉子进程，两边解析出的绝对路径不同 → **状态/清单/笔记可能分裂到两个目录**，表现为「扫了但索引是空的」。
- **修复**：`Main` 解析参数后立刻 `Path.GetFullPath()` 归一化 `--out` 与 `--rules`。
- **证据**：从 `src\` 目录执行 `--render E: --out "..\out-test\relout"`，落盘位置为 `C:\deepseekHarness_projects\FastDiskInfo\out-test\relout\E_exFAT\`（绝对路径），日志也打印绝对路径。

### M-2 缺「每卷扫描互斥」（已修）

- **现象**：守护的子进程与手工 `--once <同一盘>` 可同时跑，两者会同时追加 `_state\<卷>.queue.jsonl` 并各自原子写状态文件 → 断点队列可能互相污染（重复 push / 丢 done）。
- **修复**：新增 `ScanLock`（命名互斥 `Local\FastDiskInfo.Scan.<盘符>`），直枚举与 Everything 两条分支都先取锁。
- **证据（实测）**：先起一个 `--slow-ms 300` 的扫描，2 秒后再起第二个 → 第二个输出
  `[ERROR] [scan] C: 另一进程正在扫描该卷 / another process is already scanning this volume (Local\FastDiskInfo.Scan.C)`，`state=busy`，退出码 **15**。

### M-3 清单缺失时静默产出空索引（已修）

- **现象**：`--render` 在缺少 `<卷>.inventory.jsonl` 时仍写出笔记与总索引（全 0），人会以为「该盘是空的」。
- **修复**：`RenderStats.InventoryMissing` 标记 + `--render` 退出码 9 + 明确错误行。
- **证据**：`[ERROR] [render] 清单缺失 / inventory missing: ...\relout\_state\E.inventory.jsonl` → `[RENDER] 清单缺失，未生成笔记` → `EXIT=9`。

### M-4 `--verify-links` 把输出目录里的外部 md 当笔记（已修）

- **现象**：输出根下若有别人放的 `readme.md`（测试时真实出现），会被报「缺少 `上级：[[...]]` 行」，形成假阳性。
- **修复**：只校验命名约定内的生成笔记（`L<数字>_*` 或 `*_index`）。
- **证据**：修复前 `backlink_checks=48 backlink_ok=47 backlink_missing=1 → BACKLINK readme`；修复后 `62/62`，悬空 0。

### M-5 内置默认规则与 `rules.default.json` 行为不一致（已修 + 明确告警）

- **现象**：内置默认（`BuildBuiltIn`）缺少 AppData 下 `Cache/Caches/Code Cache → SKIP` 的例外，与随仓库发布的 `rules.default.json` 行为不同；且该 json 放在**项目根**，默认根本不会被加载（只找 exe 同目录）。
- **实测差异**：同一块 E:，用内置默认为 `degraded=6 skipped=0`，加载 json 后为 `degraded=6 skipped=5`。
- **修复**：规则搜索顺序改为 `--rules` → `exeDir\rules.json` → **`exeDir\rules.default.json`** → `FASTDISKINFO_RULES` → 内置；回退内置时**必须**打告警（说明 AppData 例外不生效）。构建后把 `rules.default.json` 复制到 `bin\`。
- **证据**：复制后 `--render E:` 日志 `degraded=6 skipped=5`，与 json 语义一致。

### M-6 子进程失败无退避（未修，待拍板）

- **现象**：某卷持续扫描失败（例如盘拔了但盘符还在、权限问题）时，守护会不断重排、反复起子进程，形成忙循环写日志。
- **建议方案**：`DriveRuntime` 增加 `ConsecutiveFailures` 与 `BackoffUntil`；连续失败 3 次后冷却 10 分钟，指数退避上限 2 小时；成功一次清零。
- **工作量**：约 40 行。

---

## 四、低严重度 / Low

### L-1 `_全部存储设备.md` 多卷并发写会互相覆盖（已修）

- 该全局文件是「读-改-写」，两个卷同时渲染会丢条目。已加命名互斥 `Local\FastDiskInfo.GlobalIndex`（30 秒超时，超时也写但记警告）。

### L-2 损坏的状态文件静默回落（已修）

- 现象：`C.state.json` 写坏后 `Load` 返回默认值，行为上等于「没扫过」，无任何提示。
- 修复：读入时若首个非空字符不是 `{` → `[state] 状态文件损坏，按「无状态」处理`。
- 证据：实测写入 `garbage {` 后输出该 WARN。

### L-3 渲染把整棵树读进内存（未修）

- E:（219 条）/ 测试树无问题；C: 238 万条的峰值**未实测**。估算 2-4 KB/节点 → 数百 MB 级。
- 建议：上线前跑一次完整 `--once C:` 观察峰值；若过高，改成「按顶层目录分片渲染 → 合并」。

### L-4 同一台机器只能有一个守护（设计如此，需写明）

- 单实例互斥是全局名 `Local\FastDiskInfo.Daemon`，**不区分 `--out`**：两个不同 `--out` 的守护会互相排斥（第二个直接退出，退出码 12）。
- 影响：不能同时维护两套索引目录。若将来需要，把 `--out` 的哈希拼进互斥名即可。

### L-5 守护读状态的竞态窗口（已缓解，未彻底消除）

- 守护判断「别的进程是否在扫」靠「`state=running` 且 `updatedAt` < 300 秒」。极端情况：子进程刚写完 `complete` 又被杀 → 守护看到 `running` 会跳过本轮（正确）；反过来若子进程卡住超过 5 分钟不 flush（正常每 10 秒 flush 一次，几乎不可能），守护可能误启第二个子进程 —— 但**此时 `ScanLock` 会拦住它**（退出码 15），因此结果是「多一次无害的重试」而不是双写。

---

## 五、信息级（验证通过，供参考）

- **I-1 长路径**：430 字符深的目录链（25 层）扫描与渲染均正常（`FindFirstFileExW` + `\\?\` 回退生效）。
- **I-2 超长文件名**：200 字符文件名正常列出，表格单元格不被截断。
- **I-3 特殊字符**：`hash#tag.txt` 正常（表格里的 `#` 不构成锚点）；`|` 是 Windows 非法字符，无需处理；换行在 Windows 文件名中不可构造，`EscapeCell` 仍做了替换兜底。
- **I-4 双链全量校验**：当前输出根 `files=69 links_total=398 links_resolved=398 dangling=0 backlink 62/62`。
- **I-5 断点续跑**：批次 2 已用三棵树证明（受控树 / WinSxS / C:\Windows），本次未重复。

---

## 六、复现命令 / Reproduction

```powershell
$exe = "C:\deepseekHarness_projects\FastDiskInfo\bin\FastDiskInfo.exe"
$out = "C:\deepseekHarness_projects\FastDiskInfo\out-test"

# H-1 深层重复 / deep duplication
$exe --once C: --engine direct --subtree "deepseekHarness_projects\FastDiskInfo\out-test\_edge" --out $out
Select-String -Path "$out\C_OS\L1_level01_abcdef.md" -Pattern "### 深层："

# H-2 / M-4 链接与反链校验 / link and backlink verification
$exe --verify-links --out $out

# H-3 卷指纹 / fingerprint
#   让守护打印指纹（[spawn] ... --fingerprint v2|...|<serial>）
$exe --daemon --include E --out $out --startup-delay 0

# M-1 相对路径 / relative --out
cd "C:\deepseekHarness_projects\FastDiskInfo\src"
$exe --render E: --out "..\out-test\relout"

# M-2 卷互斥 / per-volume mutex
Start-Process $exe -ArgumentList '--once','C:','--engine','direct','--subtree','...\_edge','--out',$out,'--slow-ms','300'
Start-Sleep 2; $exe --once C: --engine direct --subtree "...\_edge" --out $out   # 期望 exit 15

# M-3 清单缺失 / missing inventory
$exe --render E: --out "$out\relout"     # 期望 exit 9

# L-2 损坏状态 / corrupted state
Set-Content "$out\_state\C.state.json" "garbage {" -Encoding UTF8
$exe --render C: --out $out              # 期望 [state] 状态文件损坏 WARN
```

---

## 七、结论 / Conclusion

- 三条高严重度问题（深层重复、`[[` 悬空链、**卷指纹碰撞**）全部**当场修复并实测验证**；其中卷指纹是协调方预判的正确风险，已升级到 v2 并记录残余风险。
- 五条中严重度已修四条（路径归一化、卷互斥、空索引 fail-loud、外部 md 误判、规则一致性），剩「失败退避」待拍板。
- 低严重度修了两条（全局索引互斥、损坏状态告警），三条（内存峰值、单守护限制、竞态窗口）写清现状与建议。
- 所有改动均已通过 `--version / --once E: / --verify-links` 回归，编译 0 警告。
