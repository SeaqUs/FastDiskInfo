# 自检断言脚本：在 CI 上运行 bin\FastDiskInfo.exe --selftest 并做环境感知判定 / Self test assertion script: runs bin\FastDiskInfo.exe --selftest on CI with an environment-aware verdict
# 背景：干净 runner 上没有 Everything，自检会把这一条计为 problems 并返回 1，属于环境差异而非代码缺陷 / Background: a clean runner has no Everything, which the self test counts as one problem and returns 1, an environment gap rather than a code defect
# 原则：只有逐条判定行末尾的 " FAIL" 与 "SMOKE FAILED" 视为真实断言失败；其余 problems 超出环境容差即判红 / Principle: only per-case verdict lines ending with " FAIL" and "SMOKE FAILED" count as real assertion failures; any other problems beyond the environment tolerance fail the job
# 注意：本文件必须保存为 UTF-8 with BOM，否则 Windows PowerShell 5.1 会按 ANSI 解码导致中文引号被吞（CI 上曾因此解析失败）/ Note: this file must stay UTF-8 with BOM, otherwise Windows PowerShell 5.1 decodes it as ANSI and Chinese quotes break parsing
# 警告账本：自检会故意触发若干 WARN（例如用例本身就在验证「配置里的网盘条目被忽略」），这些属于预期告警；
# 账本把它们标成 expected-warn 并看得见地打印出来，而未入账的告警在 -StrictWarnings 下会直接判红 / warning ledger:
# the self test deliberately triggers some WARN lines (a case literally verifies that a network config entry is
# ignored). They are marked expected-warn and still printed; any warning outside the ledger fails the run under
# -StrictWarnings.

param(
    # 严格模式：出现未入账告警即判红（CI 使用它，防止新的意外告警被静默吞掉）/ strict mode: any warning outside the
    # ledger fails the run. CI uses it so new unexpected warnings can never be swallowed silently.
    [switch]$StrictWarnings
)

$ErrorActionPreference = 'Continue'

# 让父进程按 UTF-8 解码子进程输出（程序内已设 Console.OutputEncoding = UTF8）/ decode child output as UTF-8, the program already sets Console.OutputEncoding to UTF8
try { [Console]::OutputEncoding = [System.Text.Encoding]::UTF8 } catch { }

# 仓库根 = scripts\ci 的上两级目录 / repository root = two levels above scripts\ci
$repoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$exePath = Join-Path $repoRoot 'bin\FastDiskInfo.exe'
$logPath = Join-Path $repoRoot 'selftest.log'

# 环境容差：干净 runner 上唯一允许的问题是 Everything 缺失 / environment tolerance: the only tolerated problem on a clean runner is the missing Everything
$maxEnvironmentalProblems = 1

# 预期告警名单（子串匹配）：本次特性故意触发 + 已知环境会稳定产生的 WARN。
# 名单外的 WARN 会被记为 unexpected-warn，在 -StrictWarnings 下判红。
# expected warning ledger (substring match): triggered on purpose by the current feature set plus warnings the known
# environments always produce. Anything outside it becomes an unexpected-warn and fails the run under -StrictWarnings.
$expectedWarnPatterns = @(
    '拒绝写 complete：缺少 finishedAt',                       # [STATEGUARD] 用例故意构造的半截状态 / the state guard case builds a half state on purpose
    '网盘不支持常驻，已忽略配置里的该条目',                    # [CONFIG] network-entry 用例故意写入网盘条目 / the network-entry case writes a network entry on purpose
    'indexDepth 越界，已夹到合法区间',                        # 越界用例故意触发 / the clamping cases go out of range on purpose
    '非交互环境，拒绝进入向导',                               # 向导在无交互控制台时的正常拒绝 / the wizard correctly refuses without a console
    '读不到可用空间，指纹末字段改用占位符',                    # 未就绪卷（本机 D:）的正常降级 / a not-ready volume degrades normally
    '已废弃，仅保留解析',                                      # 废弃参数提示（若未来用例显式给出该参数）/ the deprecated flag notice
    '队列文件回收失败'                                         # ① 队列回收失败只告警（磁盘占用/权限异常时才出现）/ a failed queue reclaim only warns, IO errors only,
    '清单是旧格式'                                            # ② 旧格式清单按纯文本读取时的正常提示 / expected notice when a legacy plain-text inventory is read,
    '显式 --depth 生效'                                        # ③ 显式降层数时笔记数减少属预期 / an explicit lower depth is expected to write fewer notes,
    '气泡显示失败'                                            # 无桌面/通知区域不可用时气泡失败只告警 / a balloon failure only warns when no desktop or tray is available,
    'scanEngine 取值非法'                                     # scanEngine 非法值归一为 auto 时的正常提示 / expected notice when scanEngine falls back to auto,
    '状态由其他引擎写下'                                     # 跨引擎拒绝续跑时的正常提示 / expected notice when a resume is refused across engines
    '计数不自洽'                                             # 续跑收尾一致性闸门拦下脏计数 / expected notice when the resume consistency gate rejects counters,
    '清单与队列不一致'                                       # journal 已推进但清单没落盘时的正常提示 / expected notice when the journal ran ahead of the inventory
    '清单不可读'                                             # 旧清单读不出来时改为全新写入 / expected notice when the old inventory cannot be read
    '配置文件写坏，已另存为'                                  # [CONFIG] corrupt-preserve 用例故意写坏配置 / the corrupt-preserve case writes a broken configuration on purpose
    '渲染未成功，保留本轮归档目录'                            # [STALE] 渲染失败用例故意让它保住本轮归档 / the failed-render case keeps this run's archive on purpose
    '旧命名时代的孤儿状态文件'                                # [MIGRATE] 迁移夹具故意放一个旧命名时代的孤儿状态文件 / the migration fixture plants an orphan from the letter era on purpose
    '卷容量读不到'                                            # [MIGRATE] 加固断言故意用「序列号不可用 + 容量 0」的假卷触发退化命名 / the hardening case uses a zero size fake volume on purpose
    'running 状态已陈旧，不视作正在扫描'                      # [TRAYICON] stale-running 用例故意放一份三小时前的孤儿 running 状态 / the stale-running case plants a three-hour-old orphan running state on purpose
    '启动收敛：陈旧 running 状态已改写为 interrupted'          # [TRAYICON] converge 用例故意让启动收敛改写那份陈旧的 running 状态 / the converge case lets startup convergence rewrite that stale running state on purpose
)

if (-not (Test-Path $exePath)) {
    Write-Host "::error::self test aborted, executable not found: $exePath"
    exit 1
}

# 允许通过环境变量给自检追加参数（负对照：PROBE 时传 --selftest-warn-probe 证明账本能拒绝未知告警）
# extra arguments may be supplied through an environment variable; the negative control passes --selftest-warn-probe
$extraArgs = @()
if ($env:FD_SELFTEST_EXTRA_ARGS) { $extraArgs = $env:FD_SELFTEST_EXTRA_ARGS.Split(' ', [System.StringSplitOptions]::RemoveEmptyEntries) }

# 运行自检并把 stdout/stderr 一并写入日志 / run the self test and capture stdout plus stderr into the log
& $exePath --selftest @extraArgs *> $logPath
$code = $LASTEXITCODE

Get-Content $logPath | ForEach-Object { Write-Host $_ }
Write-Host "selftest exit code = $code"

# ---- 警告账本 / warning ledger ----
$warnLines = @(Select-String -Path $logPath -Pattern '\[WARN')
$unexpectedWarns = New-Object System.Collections.ArrayList
foreach ($w in $warnLines) {
    $lineText = $w.Line
    $matched = $false
    foreach ($p in $expectedWarnPatterns) {
        if ($lineText -like ('*' + $p + '*')) { $matched = $true; break }
    }
    if ($matched) {
        Write-Host ('  expected-warn  : ' + $lineText)
    } else {
        [void]$unexpectedWarns.Add($lineText)
        Write-Host ('  unexpected-warn: ' + $lineText)
    }
}
$expectedCount = $warnLines.Count - $unexpectedWarns.Count
Write-Host "warn-ledger: total=$($warnLines.Count) expected=$expectedCount unexpected=$($unexpectedWarns.Count)"

if ($unexpectedWarns.Count -gt 0) {
    if ($StrictWarnings) {
        Write-Host "::error::unexpected warning(s) rejected by the ledger under -StrictWarnings (count=$($unexpectedWarns.Count))"
        exit 1
    }
    Write-Host "::warning::ledger saw $($unexpectedWarns.Count) warning(s) outside the expected list; they do not count as problems, add -StrictWarnings to fail on them"
}

if ($code -eq 0) {
    Write-Host 'PASS: 自检全绿 / self test passed with problems=0'
    exit 0
}

# 只匹配逐条判定行末尾的 " FAIL" 与 SMOKE FAILED；宽松的 FAIL 会误命中 [RESULT] FAILED 汇总行 / match only per-case verdict lines ending with " FAIL" plus SMOKE FAILED, a loose FAIL match would hit the [RESULT] FAILED summary line
$failLines = @(Select-String -Path $logPath -Pattern '(^|\s)FAIL$|SMOKE FAILED')
$problemLine = Select-String -Path $logPath -Pattern 'problems=(\d+)' | Select-Object -Last 1
$problems = 999
if ($problemLine) { $problems = [int]$problemLine.Matches[0].Groups[1].Value }
$everythingGap = @(Select-String -Path $logPath -Pattern 'available=false').Count -gt 0

if ($failLines.Count -eq 0 -and $everythingGap -and $problems -le $maxEnvironmentalProblems) {
    Write-Host "::warning::自检在 CI 上因缺少 Everything 降级（problems=$problems，容差 $maxEnvironmentalProblems），逐条判定用例全部通过 / self test degraded only by the missing Everything"
    exit 0
}

# 如实打印问题明细，便于按证据决定容差策略，而不是为了变绿吞掉差异 / print every problem line so the tolerance is decided on evidence instead of being widened to go green
Write-Host '--- problem lines / 问题明细 ---'
Select-String -Path $logPath -Pattern '(^|\s)FAIL$|SMOKE FAILED|writable=False|WARN' | ForEach-Object { Write-Host ("  " + $_.Line) }

Write-Host "::error::self test failed (problems=$problems, fail-lines=$($failLines.Count), everything-gap=$everythingGap, tolerance=$maxEnvironmentalProblems)"
exit 1
