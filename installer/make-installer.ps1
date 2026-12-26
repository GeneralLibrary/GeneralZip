# GeneralZip 安装包一键构建脚本
# 用法:
#   .\installer\make-installer.ps1              # 发布 Shell + 同步 gpack 路径/版本
#   .\installer\make-installer.ps1 -FullBuild   # 先跑完整 build.ps1（含 Rust 原生核心）
#
# 步骤: ① 确保原生核心 dll 在位 + cargo 构建右键菜单 COM 扩展 ② dotnet publish(自包含单文件) 到 installer/publish
#       ③ 复制 generalzip_native.dll / generalzip_shellext.dll 到 publish 根目录 ④ 同步 gpack 的路径与版本号
# 之后在 GeneralPack GUI 打开 installer\GeneralZip.gpack 点「制作」得到 Setup exe。

param(
    [switch]$FullBuild
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
$publishDir = Join-Path $PSScriptRoot "publish"

Write-Host "=== GeneralZip installer prep ===" -ForegroundColor Cyan
Write-Host "repo: $repoRoot"

# ---------- 1) 原生核心 ----------
$nativeDll = Join-Path $repoRoot "src\GeneralZip\runtimes\win-x64\native\generalzip_native.dll"
if ($FullBuild -or -not (Test-Path $nativeDll)) {
    Write-Host ""
    Write-Host "--- [1/4] building native core + solution (build.ps1) ---" -ForegroundColor Yellow
    & (Join-Path $repoRoot "build\build.ps1") -NoTest
    if ($LASTEXITCODE -ne 0) { throw "build.ps1 failed" }
}
else {
    Write-Host ""
    Write-Host "--- [1/4] native core found: $nativeDll ---" -ForegroundColor DarkGray
}

# 右键菜单 COM 扩展（Rust cdylib，与 generalzip-native 同构的独立 crate）：增量 cargo 构建只需几秒，每次都跑以保证最新
$shellExtDll = Join-Path $repoRoot "native\generalzip-shellext\target\release\generalzip_shellext.dll"
Write-Host ""
Write-Host "--- [1/4] building shell extension generalzip_shellext.dll (cargo) ---" -ForegroundColor Yellow
Push-Location (Join-Path $repoRoot "native\generalzip-shellext")
try {
    cargo build --release
    $cargoExit = $LASTEXITCODE
}
finally { Pop-Location }
if ($cargoExit -ne 0) { throw "cargo build (generalzip-shellext) failed" }
if (-not (Test-Path $shellExtDll)) { throw "generalzip_shellext.dll not produced" }

# ---------- 2) publish Shell（自包含单文件） ----------
Write-Host ""
Write-Host "--- [2/4] dotnet publish GeneralZip.Shell (self-contained single-file) ---" -ForegroundColor Yellow
dotnet publish (Join-Path $repoRoot "src\GeneralZip.Shell\GeneralZip.Shell.csproj") `
    -c Release -p:SelfContained=true -o $publishDir --nologo -v q
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed" }

# ---------- 3) 复制原生核心与右键菜单扩展到 publish 根目录 ----------
# csproj 的 runtimes/** 只进 NuGet 包不进 publish 输出；NativeCoreLoader 探测
# <baseDir>\generalzip_native.dll（根目录候选）即可命中
# generalzip_shellext.dll 由 gpack 的 afterInstall RegDLL 注册；DLL 运行时按自身路径找同目录的 GeneralZip.Shell.exe
Write-Host ""
Write-Host "--- [3/4] copying generalzip_native.dll + generalzip_shellext.dll to publish root ---" -ForegroundColor Yellow
Copy-Item $nativeDll $publishDir -Force
Copy-Item $shellExtDll $publishDir -Force
Get-ChildItem $publishDir | Format-Table Name, Length -AutoSize

# ---------- 4) 同步 gpack 的绝对路径与版本号 ----------
Write-Host ""
Write-Host "--- [4/4] syncing gpack paths + version (python) ---" -ForegroundColor Yellow
$propsText = Get-Content (Join-Path $repoRoot "Directory.Build.props") -Raw
if ($propsText -notmatch '<Version>([^<]+)</Version>') { throw "Version not found in Directory.Build.props" }
$version = $Matches[1].Trim()

# PS5.1 的 ConvertFrom/To-Json 对该文件的中文转义往返不稳定，改用 python 做 JSON 同步
$syncPy = Join-Path $PSScriptRoot "sync_gpack.py"
python -I $syncPy $version $publishDir
if ($LASTEXITCODE -ne 0) { throw "sync_gpack.py failed" }

Write-Host ""
Write-Host "=== prep done ===" -ForegroundColor Green
Write-Host "version : $version"
Write-Host "publish : $publishDir"
Write-Host "next    : 在 GeneralPack GUI 打开 installer\GeneralZip.gpack，点「制作」"
Write-Host "          产出 installer\output\GeneralZip-Setup-$version.exe"
