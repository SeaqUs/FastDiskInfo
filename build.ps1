# 构建脚本：封装 README 第 9.1 节的手工 csc 命令 / Build script wrapping the manual csc command from README section 9.1
# 用途：一条命令把 src\*.cs 编译成 bin\FastDiskInfo.exe / Purpose: one command compiles src\*.cs into bin\FastDiskInfo.exe
# 背景：本机没有安装 .NET SDK（dotnet build 不可用），因此使用 .NET Framework 自带的 csc.exe / Background: no .NET SDK is installed here, so the built-in .NET Framework csc.exe is used
# 要点：必须是 /target:exe 而不是 /target:winexe，否则自检（selftest）没有控制台输出 / Note: use /target:exe, not /target:winexe, or the self test prints nothing to the console

$ErrorActionPreference = 'Stop'

# 仓库根 = 脚本所在目录 / repository root = the directory that holds this script
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$src = Join-Path $root 'src'
$outDir = Join-Path $root 'bin'
$outExe = Join-Path $outDir 'FastDiskInfo.exe'
$csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'

if (-not (Test-Path $csc)) {
    Write-Host "找不到 csc.exe：$csc / csc.exe not found"
    exit 1
}

# 按通配收集源文件，新增 .cs 无需改脚本 / collect sources by wildcard so new .cs files need no edit here
$files = @(Get-ChildItem (Join-Path $src '*.cs') | ForEach-Object { $_.FullName })
if ($files.Count -eq 0) {
    Write-Host "src 目录下没有 .cs 文件 / no .cs files under src"
    exit 1
}

New-Item -ItemType Directory -Force -Path $outDir | Out-Null

& $csc /nologo /platform:x64 /optimize+ /warn:4 /target:exe `
    /r:System.Management.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll `
    /out:$outExe $files
$code = $LASTEXITCODE

if ($code -ne 0) {
    Write-Host "构建失败，csc 退出码 $code / build failed with csc exit code $code"
    exit $code
}

$bytes = (Get-Item $outExe).Length
Write-Host ("构建成功 / build succeeded: {0}（{1} 字节 / bytes，{2} 个源文件 / sources）" -f $outExe, $bytes, $files.Count)
exit 0
