# 构建脚本：封装 README 第 9.1 节的手工 csc 命令 / Build script wrapping the manual csc command from README section 9.1
# 用途：一条命令把 src\*.cs 编译成 bin\FastDiskInfo.exe / Purpose: one command compiles src\*.cs into bin\FastDiskInfo.exe
# 背景：本机与 CI runner 都使用 .NET Framework 自带的 csc.exe，不依赖 .NET SDK / Background: both this machine and CI runners use the built-in .NET Framework csc.exe, no .NET SDK needed
# 要点：必须是 /target:exe 而不是 /target:winexe，否则自检（selftest）没有控制台输出 / Note: use /target:exe, not /target:winexe, or the self test prints nothing to the console

$ErrorActionPreference = 'Stop'

# 仓库根 = 脚本所在目录 / repository root = the directory that holds this script
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$src = Join-Path $root 'src'
$outDir = Join-Path $root 'bin'
$outExe = Join-Path $outDir 'FastDiskInfo.exe'

# 首选本机已知的 64 位 csc 路径 / preferred known 64-bit csc path
$csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'

if (-not (Test-Path $csc)) {
    # 兜底：在 Windows 目录的 Framework64 下扫描所有版本子目录里的 csc.exe / fallback: scan every versioned folder under Framework64 for csc.exe
    $framework64 = Join-Path $env:WINDIR 'Microsoft.NET\Framework64'
    $candidates = @()
    if (Test-Path $framework64) {
        $candidates = @(Get-ChildItem $framework64 -Directory | Where-Object { Test-Path (Join-Path $_.FullName 'csc.exe') })
    }
    # 目录名形如 v2.0.50727 / v3.5 / v4.0.30319，按名字倒序即等价于版本号从高到低 / names look like v4.0.30319, so a descending name sort picks the highest version
    if ($candidates.Count -gt 0) {
        $picked = $candidates | Sort-Object Name -Descending | Select-Object -First 1
        $csc = Join-Path $picked.FullName 'csc.exe'
        Write-Host "使用兜底 csc 路径 / using fallback csc: $csc"
    }
}

if (-not (Test-Path $csc)) {
    Write-Host "找不到 csc.exe：$csc / csc.exe not found in any Framework64 version folder"
    exit 1
}

# 按通配收集源文件，新增 .cs 无需改脚本 / collect sources by wildcard so new .cs files need no edit here
$files = @(Get-ChildItem (Join-Path $src '*.cs') | ForEach-Object { $_.FullName })
if ($files.Count -eq 0) {
    Write-Host "src 目录下没有 .cs 文件 / no .cs files under src"
    exit 1
}

New-Item -ItemType Directory -Force -Path $outDir | Out-Null

# 程序图标：仓库里的 assets\fastdiskinfo.ico 会作为 RT_GROUP_ICON 资源编进 exe，任务管理器与资源管理器显示的就是它。
# csc 解析 /win32icon 时按它自己的工作目录相对路径展开，所以这里必须给绝对路径；
# 图标文件缺失时必须当场失败，否则某天会悄悄又变回「任务管理器里是通用空白图标」还不自知。
# The program icon: assets\fastdiskinfo.ico in the repository is compiled into the exe as its RT_GROUP_ICON resource,
# which is what Task Manager and Explorer display. csc resolves /win32icon against its own working directory, so an
# absolute path is mandatory here. A missing icon file must fail the build on the spot; otherwise the exe can quietly go
# back to showing the generic Windows icon in Task Manager without anyone noticing.
$iconPath = Join-Path $root 'assets\fastdiskinfo.ico'
if (-not (Test-Path -LiteralPath $iconPath)) {
    Write-Host "缺少图标文件，构建中止 / icon file not found, aborting the build: $iconPath"
    exit 1
}

& $csc /nologo /platform:x64 /optimize+ /warn:4 /target:exe `
    /r:System.Management.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll `
    ('/win32icon:' + $iconPath) `
    /out:$outExe $files
$code = $LASTEXITCODE

if ($code -ne 0) {
    Write-Host "构建失败，csc 退出码 $code / build failed with csc exit code $code"
    exit $code
}

$bytes = (Get-Item $outExe).Length
Write-Host ("构建成功 / build succeeded: {0}（{1} 字节 / bytes，{2} 个源文件 / sources）" -f $outExe, $bytes, $files.Count)
exit 0
