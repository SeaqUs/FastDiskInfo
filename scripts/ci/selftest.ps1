# 自检断言脚本：在 CI 上运行 bin\FastDiskInfo.exe --selftest 并做环境感知判定 / Self test assertion script: runs bin\FastDiskInfo.exe --selftest on CI with an environment-aware verdict
# 背景：干净 runner 上没有 Everything，自检会把这一条计为 problems 并返回 1，属于环境差异而非代码缺陷 / Background: a clean runner has no Everything, which the self test counts as one problem and returns 1, an environment gap rather than a code defect
# 原则：只有逐条判定行末尾的 " FAIL" 与 "SMOKE FAILED" 视为真实断言失败；其余 problems 超出环境容差即判红 / Principle: only per-case verdict lines ending with " FAIL" and "SMOKE FAILED" count as real assertion failures; any other problems beyond the environment tolerance fail the job
# 注意：本文件必须保存为 UTF-8 with BOM，否则 Windows PowerShell 5.1 会按 ANSI 解码导致中文引号被吞（CI 上曾因此解析失败）/ Note: this file must stay UTF-8 with BOM, otherwise Windows PowerShell 5.1 decodes it as ANSI and Chinese quotes break parsing

$ErrorActionPreference = 'Continue'

# 让父进程按 UTF-8 解码子进程输出（程序内已设 Console.OutputEncoding = UTF8）/ decode child output as UTF-8, the program already sets Console.OutputEncoding to UTF8
try { [Console]::OutputEncoding = [System.Text.Encoding]::UTF8 } catch { }

# 仓库根 = scripts\ci 的上两级目录 / repository root = two levels above scripts\ci
$repoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$exePath = Join-Path $repoRoot 'bin\FastDiskInfo.exe'
$logPath = Join-Path $repoRoot 'selftest.log'

# 环境容差：干净 runner 上唯一允许的问题是 Everything 缺失 / environment tolerance: the only tolerated problem on a clean runner is the missing Everything
$maxEnvironmentalProblems = 1

if (-not (Test-Path $exePath)) {
    Write-Host "::error::self test aborted, executable not found: $exePath"
    exit 1
}

# 运行自检并把 stdout/stderr 一并写入日志 / run the self test and capture stdout plus stderr into the log
& $exePath --selftest *> $logPath
$code = $LASTEXITCODE

Get-Content $logPath | ForEach-Object { Write-Host $_ }
Write-Host "selftest exit code = $code"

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
