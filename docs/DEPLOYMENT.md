# FastDiskInfo 部署指南

本文讲三种把 FastDiskInfo 跑起来并长期运行的方式，以及输出目录规划、权限、多盘策略、升级与卸载。
**全文不需要任何脚本**：所有操作要么是给 exe 加参数，要么是在 Windows 自带界面里点几下。

- 程序形态：单个 `FastDiskInfo.exe`，依赖于系统自带的 .NET Framework 4.0+，x64。
- 权限要求：**不需要管理员权限**（开机自启写的是当前用户的 `HKCU`，不是 `HKLM`）。
- 程序不安装服务、不写系统目录、不注册计划任务、不碰启动文件夹。

---

## 1. 三种部署方式一览

| 方式 | 适合谁 | 怎么做 | 关掉/停掉 |
|---|---|---|---|
| **A 便携运行** | 临时用、试用、只想扫一次看看 | 双击 `FastDiskInfo.exe`（托盘 + 设置窗口）配好常驻盘，再双击 `run-daemon.cmd`（或命令行 `FastDiskInfo.exe --daemon --out <目录>`） | 关闭守护那个控制台窗口（或 Ctrl+C）；托盘右键 -> 退出 |
| **B 开机自启（推荐）** | 绝大多数长期使用的用户 | 双击 exe 后在设置窗口勾「开机自启」并保存，或执行 `FastDiskInfo.exe --install-autostart` | 任务管理器「启动」页禁用，或 `--uninstall-autostart` |
| **C 交给已有守护/服务框架** | 已经有服务管理体系的进阶用户 | 把标准命令行交给 NSSM、Windows 服务包装器或自家守护 | 用对应框架自己的停止方式 |

---

## 2. 方式 A：便携运行

最省事的验证方式：exe 放在哪就从哪跑，不写注册表、不自启，关掉窗口就停。

1. 建一个固定目录，把 exe 放进去，例如 `C:\FastDiskInfo\FastDiskInfo.exe`。
2. **双击 exe**：通知区域出现托盘图标，同时弹出设置窗口——两者是同时发生的，设置窗口关掉之后图标仍在。
3. **在设置窗口里勾选常驻盘**（可选，但推荐），保存。以后再改配置有两种入口：再双击一次 exe，或右键托盘图标选「设置常驻盘…」。
   想用控制台向导也可以：`FastDiskInfo.exe --config-wizard`。
4. **启动守护**，二选一（托盘本身只负责显示与配置，真正扫描的是守护进程）：
   - 双击同目录下的 `run-daemon.cmd`（就是一个 `FastDiskInfo.exe --daemon` 的便捷入口，往后附加的参数会原样传给 exe）；
   - 或者在命令行里显式写全：
     ```powershell
     FastDiskInfo.exe --daemon --out C:\FastDiskInfo
     ```

守护会先扫一遍常驻盘，然后进入事件循环：监听卷的到达与移除、按 `--max-age-hours` 定期刷新（常驻盘与网盘同一口径，本机 360 小时 = 15 天）。
控制台里会持续打印进度与日志行；**关闭这个控制台窗口就等于停止守护**（索引与状态都是随时落盘的，不会因为强关而丢数据）。

只想扫一次、不常驻：

```powershell
FastDiskInfo.exe --once C: --out D:\FastDiskIndex
```

## 3. 方式 B：开机自启（推荐）

由 exe 自己写 `HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Run`，行为和常见桌面软件一致：
不需要管理员权限、不需要脚本、不需要快捷方式，用户自己就能启停。

### 3.1 安装与查看

```powershell
FastDiskInfo.exe --install-autostart    # 安装（幂等：内容没变就是空操作，内容不同则覆盖）
FastDiskInfo.exe --autostart-status     # 只读查看：是否已安装、值数据、指向的 exe 当前是否存在
```

安装成功后写入的值形如：

```
键：  HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Run
值名：FastDiskInfo
值数据："C:\FastDiskInfo\FastDiskInfo.exe" --daemon --out "C:\FastDiskInfo"
```

`--out` 取的是**当前实际生效的输出根**：命令行显式给的 `--out` > `config.json` 里的 `outRoot` > 内置默认 `C:\FastDiskInfo`。
所以**改过索引目录之后，重新执行一次 `--install-autostart`**，Run 值里的 `--out` 就会跟着刷新（内容不同会被覆盖并提示）。

也可以在托盘设置窗口里勾：**双击 exe**（托盘图标出现并自动弹出设置窗口，或右键托盘图标选「设置常驻盘…」）-> 勾选「开机自启 / Start with Windows」-> 保存。
如果注册表读不出来（例如受策略限制的受限账号），勾选框会自动禁用并在下方显示原因，设置窗口其余功能照常可用。

### 3.2 临时关闭（不改配置）

打开**任务管理器 -> 启动应用**（不同 Windows 版本叫「启动」），找到 `FastDiskInfo`，右键 -> **禁用**。
这一项由 `HKCU` 的 Run 键提供，所以在这里禁用/启用都等价于改那一个值，不需要管理员权限。

### 3.3 卸载自启

```powershell
FastDiskInfo.exe --uninstall-autostart
```

值本来就不存在时它会提示「未安装」并返回 0——这是「已经是想要的状态」，不是错误。

### 3.4 注意

- Run 键只负责**登录时把进程拉起来**，不负责存活检查：进程崩溃或被结束后不会自动重启。需要「掉了自动拉回」请用方式 C。
- 换过 exe 位置之后记得重跑一次 `--install-autostart`（或用 `--autostart-status` 确认「exe 存在 / exe exists: yes」）。

## 4. 方式 C：交给已有的服务 / 守护框架

如果你已经有服务管理体系（NSSM、Windows 服务包装器、自家守护进程），把 FastDiskInfo 当成一个**普通的前台常驻进程**托管即可。

标准命令行口径（把路径换成你自己的）：

```
C:\FastDiskInfo\FastDiskInfo.exe --daemon --out C:\FastDiskInfo
```

几条约束与建议：

- **它是控制台程序**（`/target:exe`，不是 GUI 子系统程序），所以需要服务框架能给它一个控制台或把 stdout 重定向到日志文件；标准输出里是进度与告警，本身也会写 `<out>\_logs` 下的滚动日志。
- **退出方式**：进程响应 Ctrl+C / 窗口关闭；服务框架停止它时请使用「请求停止 + 超时后强制结束」的策略。状态与断点随时落盘，被强杀也不会损坏索引（下次可 `--resume` 续扫）。
- **存活检查要自己实现**：程序不自带心跳上报之外的健康检查接口。最简单的判活是看 `<out>\_state\fastdiskinfo-heartbeat.json` 的修改时间是否在最近几十秒内——这是程序自己写的心跳文件，适合给外部守护当判活依据。
- **不要同时跑两份**：同一 `--out` 上并发跑两个守护会互相踩状态目录。程序内有扫描锁（`_state` 下的锁文件），但请让托管方也保证单实例。
- **提权服务的坑**：如果服务以 `LocalSystem` 或其他账号运行，输出目录与规则文件的权限必须对该账号可写可读；此时 `HKCU` 的自启项属于那个账号，和登录用户的自启项不是一回事。

## 5. 输出目录规划

建议让输出目录专用于索引，不要和其它数据混在一起：

```
<out>\
  config.json         配置（常驻盘、outRoot、indexDepth）
  _全部存储设备.md     全局入口
  _state\             扫描状态与断点（不要手工编辑；删掉某个卷的 .state.json 等于让它重扫）
  _logs\              按天滚动的日志（保留 14 天）
  <盘符_卷标_序列号>\   每块盘的索引目录
```

选择哪里放：

| 位置 | 建议 |
|---|---|
| 系统盘（`C:\FastDiskInfo`） | 默认值，够用；注意索引本身也占空间（笔记是纯文本，通常几十到几百 MB） |
| 数据盘（`D:\FastDiskIndex`） | 推荐：与系统盘解耦，重装系统不丢索引 |
| 网络盘 | 不推荐：写入延迟高、断连会让渲染变慢甚至失败 |
| 可移动盘 | 不推荐做输出目录（拔盘后状态文件不可写） |

改输出目录的三种等价方式：`--out <目录>`（命令行）、`config.json` 的 `outRoot`（注意置空表示用默认）、托盘设置窗口里的「索引输出目录」。
改完之后如果装过开机自启，记得重跑 `--install-autostart`。

## 6. 权限说明

- **不需要管理员权限**：索引写在 `<out>`，配置写在 `<out>\config.json`，开机自启写 `HKCU`，日志写在 `<out>\_logs`。
- 普通用户身份下**唯一常见的失败**是「输出根不可写」：`C:\` 盘根在部分机器上不让普通用户建目录。表现是启动时报 `[OUT] ... writable=false` 或写日志失败。解决办法就是把 `--out` 指到一个用户可写的目录（如 `D:\FastDiskIndex` 或 `%LOCALAPPDATA%\FastDiskInfo`）。
- 遇到**无法访问的目录**（`System Volume Information` 之类）不算错误：程序会按名字识别并记为「跳过」，不污染错误率。
- 提权运行不推荐：提权后的 `HKCU` 与当前用户不是同一份，自启会装到错误的位置。

## 7. 多盘与移动盘策略

- **常驻盘**（`config.json` 的 `persistentVolumes[]`）只放你希望**长期自动跟踪**的盘，一般是固定盘。身份主键是卷序列号，所以换盘符不会丢。
- **可移动盘 / U 盘 / 移动硬盘**：建议**不要**设为常驻盘。它们本来就会在插入时触发卷事件、被扫描一次；设成常驻反而会让「盘不在」时反复触发失败重试。
- **同一个读卡器换卡**：卷目录名带卷序列号，两张卡各成一个目录，不会互相覆盖（取不到序列号时退化为 `na` 并写 WARN 日志）。
- **网络盘**：**不能设为常驻盘**（设置页勾不上、向导列表里标注「网盘不常驻」、配置里残留的网盘条目加载时会被忽略并打 WARN）。它只按 `--max-age-hours` 周期复查（本机 360 小时 = 15 天），避免频繁探测拖垮共享盘；`--network-rescan-hours` 已废弃，仅保留解析并打一行 WARN。未就绪的网络盘容量读成 0，程序会把「容量为 0」当成未知，不会因此误判成换了盘。
- **临时排除某个盘**：用 `--include C:,D:` 限制守护只管理列出的卷。

## 8. 升级步骤

程序是单文件、无安装过程，升级就是**换掉 exe**：

1. 停掉正在跑的守护（关控制台窗口；自启方式下先退出托盘图标 / 结束进程）。
2. 把新 exe 覆盖到原路径（**同一个路径**，别改目录名）。
3. 重新启动，或者什么都不做等下次登录自启。

**索引与配置都不用动**：`<out>` 下的 `config.json`、`_state`、既有笔记都保持原样，新版本会接着用。
如果想借升级重扫一遍，删掉 `_state\<盘符>_<serial8>.state.json` 即可。

回滚同理：把旧 exe 放回去就行，`_state` 里的结构版本号会让程序自己判断要不要重建状态。

## 9. 卸载与清理

四步，全部不需要管理员权限：

1. **去掉自启**：`FastDiskInfo.exe --uninstall-autostart`（或在任务管理器「启动应用」里禁用/删除）。
2. **停掉进程**：托盘图标 -> 退出；便携运行就关控制台窗口。
3. **删输出目录**：索引、`config.json`、`_state`、`_logs` 都在 `<out>` 里，整个目录删掉即可。若把它当作 Obsidian 仓库用过，Obsidian 那边移除仓库即可（不会反过来删文件）。
4. **删 exe**：删掉 `FastDiskInfo.exe`（以及你可能一并放的 `rules.json`、`run-daemon.cmd`）。

程序没有留下别的东西：不装服务、不写 `Program Files`、不写 `HKLM`、不注册计划任务、不建启动文件夹快捷方式。

---

相关文档：[README](../README.md)、[DESIGN](../DESIGN.md)、[CHANGELOG](../CHANGELOG.md)。

## 11. 落盘节奏与扫描线程 / Flush cadence and scan threads

`--flush-dirs` / `--flush-secs` 默认 `500` / `10`（每 500 个目录或每 10 秒落盘一次）。被杀掉时最多丢「一个落盘周期」的进度，所以默认值本身就是安全与速度的折中。实测同一 60,000 文件子树：默认 9.09 s（3 次落盘）、`2000/30` 7.17 s（0 次落盘）、`1/1` 49.41 s（1,801 次落盘，慢 5.4 倍）。慢介质（机械盘、网络盘）建议 `2000/30`；**任何情况下都不要用 `1/1`**。

`--scan-threads` 控制并行目录枚举，默认 `min(4, CPU)`、`1` 为串行。本机 C 盘整盘实测 245.5 s → 223.6 s（约 -9%），同配置两次可差 10%——SSD 上真正的瓶颈是清单压缩与 journal 落盘，机械盘/网盘上收益更明显。

`--flush-dirs` / `--flush-secs` default to `500` / `10`. A killed run loses at most one flush period, so the default already trades safety against speed. On the same 60,000-file subtree: default 9.09 s (3 flushes), `2000/30` 7.17 s (0 flushes), `1/1` 49.41 s (1,801 flushes, 5.4x slower). Use `2000/30` on slow media and never `1/1`. `--scan-threads` defaults to `min(4, CPU)` (`1` = serial); on the author's C: drive a full run went 245.5 s → 223.6 s (-9%) with up to 10% run-to-run noise.

## 10. 可选加速器：Everything（建议安装）

大盘首次全量扫描时，装一个 [Everything](https://www.voidtools.com/) 会明显更快：程序检测到它在运行就自动借用其索引（只用 `WM_COPYDATA`，不内嵌 DLL、不建命名管道、不需要 Everything SDK、不需要管理员权限），没装或没运行则自动退回直枚举，功能完全一致。参考量级见 [README](../README.md) 第 11 节的本机实测（本机样本，仅供参考）。注意 Everything 默认只索引 NTFS 固定盘，exFAT 的 U 盘与读卡器总是走直枚举。
