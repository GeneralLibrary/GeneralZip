# GeneralZip 安装包一键构建：原生核心 → 右键菜单扩展 → Shell publish → NSIS 出包
#
# 用法:
#   .\installer\make-installer.ps1                       # 版本号取 Directory.Build.props
#   .\installer\make-installer.ps1 -Version 2.1.0        # 指定版本号（Release 流水线取自 tag）
#   .\installer\make-installer.ps1 -FullBuild            # 先跑完整 build.ps1（重编 Rust 原生核心）
#   .\installer\make-installer.ps1 -NativeDll <路径>      # 用现成的 x64 原生核心（CI 下载的 release 产物）
#   .\installer\make-installer.ps1 -NoProxy              # NSIS 引导下载走直连
#   .\installer\make-installer.ps1 -NsisPath <makensis>  # 指定 makensis.exe
#
# 步骤: ① 确保 x64 原生核心在位 ② cargo 构建右键菜单 COM 扩展 ③ dotnet publish(自包含单文件) 到
#       installer\publish ④ 复制两个原生 DLL ⑤ 定位 / 引导下载 NSIS ⑥ makensis 编译 installer\GeneralZip.nsi
# 产出 installer\output\GeneralZip-Setup-<版本>.exe。
# NSIS 工具链：优先 installer\tools\nsis（get-nsis.ps1 的下载目标，不入库），其次 PATH 与常见安装位置。

param(
    [switch]$FullBuild,
    [string]$Version,
    [string]$NativeDll,
    [string]$NsisPath,
    [switch]$NoProxy
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
$publishDir = Join-Path $PSScriptRoot "publish"
$outputDir = Join-Path $PSScriptRoot "output"
$fileName = "GeneralZip-Setup-{0}.exe"

Write-Host "=== GeneralZip installer ===" -ForegroundColor Cyan
Write-Host "repo   : $repoRoot"

# ---------- 0) 版本号 ----------
if (-not $Version) {
    $propsText = Get-Content (Join-Path $repoRoot "Directory.Build.props") -Raw
    if ($propsText -notmatch '<Version>([^<]+)</Version>') { throw "Version not found in Directory.Build.props" }
    $Version = $Matches[1].Trim()
}
if ($Version -notmatch '^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?(\+[0-9A-Za-z.-]+)?$') { throw "Invalid version: $Version" }
# exe 版本资源用 X.X.X.0：预发布 / 构建元数据后缀不进入数字版本
$fileVersion = ($Version -replace '^(\d+\.\d+\.\d+).*$', '$1') + ".0"
Write-Host "version: $Version (file version $fileVersion)"

# ---------- 1) x64 原生核心 ----------
$nativeDefault = Join-Path $repoRoot "src\GeneralZip\runtimes\win-x64\native\generalzip_native.dll"
if ($NativeDll) {
    $nativeCore = (Resolve-Path $NativeDll).Path
    Write-Host ""
    Write-Host "--- [1/6] using prebuilt native core: $nativeCore ---" -ForegroundColor Yellow
}
elseif ($FullBuild -or -not (Test-Path $nativeDefault)) {
    Write-Host ""
    Write-Host "--- [1/6] building native core + solution (build.ps1) ---" -ForegroundColor Yellow
    & (Join-Path $repoRoot "build\build.ps1") -NoTest
    if ($LASTEXITCODE -ne 0) { throw "build.ps1 failed" }
    $nativeCore = $nativeDefault
}
else {
    $nativeCore = $nativeDefault
    Write-Host ""
    Write-Host "--- [1/6] native core found: $nativeCore ---" -ForegroundColor DarkGray
}
if (-not (Test-Path $nativeCore)) { throw "native core not found: $nativeCore" }

# ---------- 2) 右键菜单 COM 扩展（Rust cdylib，与 generalzip-native 同构的独立 crate） ----------
# 增量 cargo 构建只需几秒，每次都跑以保证最新。
# 静态 CRT：DLL 住在 explorer.exe 里，不能依赖目标机器装了 VC++ 运行库
# （MSVC 工具链默认动态 CRT；GNU 工具链本就静态，显式指定无副作用）。
$shellExtDll = Join-Path $repoRoot "native\generalzip-shellext\target\release\generalzip_shellext.dll"
Write-Host ""
Write-Host "--- [2/6] building shell extension generalzip_shellext.dll (cargo) ---" -ForegroundColor Yellow
if (-not (Get-Command cargo -ErrorAction SilentlyContinue)) {
    throw "cargo not found on PATH. Install Rust (https://rustup.rs) and reopen the shell."
}
Push-Location (Join-Path $repoRoot "native\generalzip-shellext")
try {
    $env:RUSTFLAGS = (($env:RUSTFLAGS + " -C target-feature=+crt-static").Trim())
    cargo build --release
    $cargoExit = $LASTEXITCODE
}
finally { Pop-Location }
if ($cargoExit -ne 0) { throw "cargo build (generalzip-shellext) failed" }
if (-not (Test-Path $shellExtDll)) { throw "generalzip_shellext.dll not produced" }

# ---------- 3) publish Shell（自包含单文件） ----------
# 先清空 publish 目录：残留的旧文件会被打进安装包
Write-Host ""
Write-Host "--- [3/6] dotnet publish GeneralZip.Shell (self-contained single-file) ---" -ForegroundColor Yellow
if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }
dotnet publish (Join-Path $repoRoot "src\GeneralZip.Shell\GeneralZip.Shell.csproj") `
    -c Release -p:SelfContained=true "-p:Version=$Version" -o $publishDir --nologo -v q
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed" }

# ---------- 4) 复制原生核心与右键菜单扩展到 publish 根目录 ----------
# csproj 的 runtimes/** 只进 NuGet 包不进 publish 输出；NativeCoreLoader 探测
# <baseDir>\generalzip_native.dll（根目录候选）即可命中。
# generalzip_shellext.dll 由安装包写注册表注册；DLL 运行时按自身路径找同目录的 GeneralZip.Shell.exe。
Write-Host ""
Write-Host "--- [4/6] copying generalzip_native.dll + generalzip_shellext.dll to publish root ---" -ForegroundColor Yellow
Copy-Item $nativeCore $publishDir -Force
Copy-Item $shellExtDll $publishDir -Force

# 安装包落盘清单（与 GeneralZip.nsi 的 File 指令一一对应）
$appFiles = @(
    (Join-Path $publishDir "GeneralZip.Shell.exe"),
    (Join-Path $publishDir "generalzip_native.dll"),
    (Join-Path $publishDir "generalzip_shellext.dll"),
    (Join-Path $publishDir "libHarfBuzzSharp.dll"),
    (Join-Path $publishDir "libSkiaSharp.dll"),
    (Join-Path $publishDir "av_libglesv2.dll"),
    (Join-Path $PSScriptRoot "license\GeneralZip-License.en-US.txt"),
    (Join-Path $PSScriptRoot "license\GeneralZip-License.zh-CN.txt")
)
foreach ($file in $appFiles) {
    if (-not (Test-Path $file)) { throw "file required by the installer is missing: $file" }
}
Get-ChildItem $publishDir -File | Where-Object { $_.Extension -in ".exe", ".dll" } | Format-Table Name, Length -AutoSize
$totalBytes = ($appFiles | ForEach-Object { (Get-Item $_).Length } | Measure-Object -Sum).Sum

# ---------- 5) NSIS 工具链 ----------
Write-Host ""
Write-Host "--- [5/6] locating NSIS ---" -ForegroundColor Yellow
function Find-RepoNsis {
    $root = Join-Path $PSScriptRoot "tools\nsis"
    if (-not (Test-Path $root)) { return $null }
    Get-ChildItem $root -Directory -Filter "nsis-*" -ErrorAction SilentlyContinue |
        Sort-Object { [version]($_.Name -replace '^nsis-', '') } -Descending |
        ForEach-Object { Join-Path $_.FullName "makensis.exe" } |
        Where-Object { Test-Path $_ } |
        Select-Object -First 1
}

if ($NsisPath) {
    $makensis = (Resolve-Path $NsisPath).Path
    Write-Host "makensis (explicit): $makensis"
}
else {
    $makensis = Find-RepoNsis
    if (-not $makensis) {
        $onPath = Get-Command makensis.exe -ErrorAction SilentlyContinue
        if ($onPath) { $makensis = $onPath.Source }
    }
    if (-not $makensis) {
        foreach ($candidate in @((Join-Path ${env:ProgramFiles(x86)} "NSIS\makensis.exe"), (Join-Path $env:ProgramFiles "NSIS\makensis.exe"))) {
            if (Test-Path $candidate) { $makensis = $candidate; break }
        }
    }
    if (-not $makensis) {
        # 仓库内没有：引导下载到 installer\tools\nsis（随后被 gitignore）
        $nsisArgs = @{}
        if ($NoProxy) { $nsisArgs["NoProxy"] = $true }
        & (Join-Path $PSScriptRoot "get-nsis.ps1") @nsisArgs
        if ($LASTEXITCODE -ne 0) { throw "get-nsis.ps1 failed" }
        $makensis = Find-RepoNsis
        if (-not $makensis) { throw "makensis.exe not found after get-nsis.ps1" }
    }
    Write-Host "makensis: $makensis"
}

# ---------- 6) makensis ----------
Write-Host ""
Write-Host "--- [6/6] makensis ---" -ForegroundColor Yellow
New-Item -ItemType Directory -Force -Path $outputDir | Out-Null
$outFile = Join-Path $outputDir ($fileName -f $Version)
if (Test-Path $outFile) { Remove-Item $outFile -Force }
$sizeKb = [int][math]::Round($totalBytes / 1024)

Push-Location $PSScriptRoot
try {
    & $makensis `
        "/DAPPVERSION=$Version" `
        "/DAPPFILEVERSION=$fileVersion" `
        "/DOUTFILE=$outFile" `
        "/DSRCDIR=$publishDir" `
        "/DESTSIZEKB=$sizeKb" `
        "GeneralZip.nsi"
    $makensisExit = $LASTEXITCODE
}
finally { Pop-Location }
if ($makensisExit -ne 0) { throw "makensis failed (exit $makensisExit)" }
if (-not (Test-Path $outFile)) { throw "installer not produced: $outFile" }

$item = Get-Item $outFile
$hash = (Get-FileHash $outFile -Algorithm SHA256).Hash
Write-Host ""
Write-Host "=== installer built ===" -ForegroundColor Green
Write-Host ("file   : {0}" -f $item.FullName)
Write-Host ("size   : {0:N1} MB" -f ($item.Length / 1MB))
Write-Host ("sha256 : {0}" -f $hash)
Write-Host "silent : GeneralZip-Setup-$Version.exe /S    (uninstall: Uninstall.exe /S)"
