# 接入 `start-all-services.ps1` 的片段（供审核，尚未应用）

状态：**未修改** `C:\DeepSeekHarness\start-all-services.ps1`。以下为可直接插入的片段文本。

---

## 1. 变量定义（建议插在文件顶部变量区，与 `$TimerDaemonScript` / `$TimerHeartbeat` 相邻）

```powershell
# ---- FastDiskInfo 存储设备索引守护 / storage snapshot index daemon ----
$FastDiskInfoExe = 'C:\deepseekHarness_projects\FastDiskInfo\bin\FastDiskInfo.exe'
$FastDiskInfoOut = 'C:\FastDiskInfo'
$FastDiskInfoHeartbeat = Join-Path $FastDiskInfoOut '_state\fastdiskinfo-heartbeat.json'
$script:FastDiskInfoCooldownUntil = (Get-Date).AddYears(-1)   # 120 秒防抖用 / debounce cooldown
```

## 2. 活体判定函数（照 `Test-TimerDaemonAlive` 的写法）

```powershell
function Test-FastDiskInfoAlive {
    # 判据与三件套一致：心跳新鲜（<120 秒）+ 心跳里的 pid 仍存在
    # same criterion as the rest of the stack: a fresh heartbeat (<120 s) plus a live pid
    if (-not (Test-Path -LiteralPath $FastDiskInfoHeartbeat)) { return $false }
    try {
        $hb = Get-Content -LiteralPath $FastDiskInfoHeartbeat -Raw -Encoding UTF8 -ErrorAction Stop | ConvertFrom-Json
        if (-not $hb.pid) { return $false }
        $age = [int]((Get-Date) - ([datetimeoffset]::Parse([string]$hb.at)).LocalDateTime).TotalSeconds
        if ($age -gt 120) { return $false }
        return [bool](Get-Process -Id ([int]$hb.pid) -ErrorAction SilentlyContinue)
    } catch {
        return $false
    }
}
```

## 3. 启动函数（照 `Start-TimerDaemon` 的写法：冷却 → 判活 → 僵尸判定 → 拉起 → 低优先级）

```powershell
function Start-FastDiskInfo {
    # 防抖：刚拉起过 120 秒内不重复判断，避免新实例还没写心跳就被误判死亡
    # debounce: skip for 120 s after a (re)start so a fresh instance is not mistaken for dead
    if ((Get-Date) -lt $script:FastDiskInfoCooldownUntil) { return }
    if (Test-FastDiskInfoAlive) { return }
    if (-not (Test-Path -LiteralPath $FastDiskInfoExe)) { return }

    # 心跳过期不等于进程已死：先看 pid / a stale heartbeat does not mean the process died; check the pid first
    $hbPid = 0
    $hbAgeSec = -1
    try {
        $hb = Get-Content -LiteralPath $FastDiskInfoHeartbeat -Raw -Encoding UTF8 -ErrorAction Stop | ConvertFrom-Json
        if ($hb.pid) { $hbPid = [int]$hb.pid }
        if ($hb.at) { $hbAgeSec = [int]((Get-Date) - ([datetimeoffset]::Parse([string]$hb.at)).LocalDateTime).TotalSeconds }
    } catch {}
    if ($hbPid -gt 0) {
        $aliveProc = Get-Process -Id $hbPid -ErrorAction SilentlyContinue
        if ($aliveProc) {
            if ($hbAgeSec -ge 0 -and $hbAgeSec -lt 600) {
                Write-Ts "FastDiskInfo 心跳过期但 pid $hbPid 仍活着（${hbAgeSec}s 前），等其自恢复 / heartbeat stale but pid alive; skip respawn"
                return
            }
            Write-Ts "FastDiskInfo pid $hbPid 心跳过期 $hbAgeSec s，判定僵死，先终止 / stale beyond 10min, killing zombie"
            Stop-Process -Id $hbPid -Force -ErrorAction SilentlyContinue
            Start-Sleep -Seconds 1
        }
    }

    Write-Ts '检测到 FastDiskInfo 守护停止，启动中 / FastDiskInfo daemon down, starting'
    $p = Start-Process -FilePath $FastDiskInfoExe `
        -ArgumentList @('--daemon', '--out', $FastDiskInfoOut) `
        -WorkingDirectory (Split-Path -Parent $FastDiskInfoExe) `
        -RedirectStandardOutput (Join-Path $LogDir 'fastdiskinfo.out.log') `
        -RedirectStandardError  (Join-Path $LogDir 'fastdiskinfo.err.log') `
        -WindowStyle Hidden -PassThru
    Set-LowPriority $p.Id
    $script:FastDiskInfoCooldownUntil = (Get-Date).AddSeconds(120)
    Start-Sleep 2
}
```

## 4. 插入位置建议

- 函数定义：放在 `function Start-Inventory { ... }` **之后**、`# ---- DSH 主进程` 注释之前。
- 变量：放在 `$TimerHeartbeat` 等变量所在区域末尾。
- 首次启动块：在 `Start-Inventory` 下一行加 `Start-FastDiskInfo`。
- 守护循环：在 `    Start-Inventory` 下一行加 `    Start-FastDiskInfo`（与其它守护项同频，每 10 秒判定一次）。

## 5. 注意事项

1. **不要**给它注册计划任务/启动文件夹 —— 与本机铁律一致，只由三件套守护托管。
2. 首次开机启动时它会跑一次全量扫描（C 盘约 25-30 分钟），建议给 `--startup-delay 60` 等虚拟盘挂载完成（默认值即 20 秒，可按需调）。
3. 若要临时停用，直接不调 `Start-FastDiskInfo` 即可；已产出的索引不受影响。
4. 心跳文件 `C:\FastDiskInfo\_state\fastdiskinfo-heartbeat.json` 字段与 `daemon-heartbeat.json` 同风格（`pid` / `at` ISO-8601 UTC / 业务字段），可直接扩展进现有判活逻辑。
