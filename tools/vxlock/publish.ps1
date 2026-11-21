<#
.SYNOPSIS
    VxLock 发布脚本 — 生成分发产物与 SHA256 校验和

.DESCRIPTION
    1. CLI zip：dist/VxLock-{ver}-win-x64.zip (包含 vxlock.exe)
    2. 直运可执行文件：dist/vxlock.exe
    3. 校验和：dist/SHA256SUMS.txt
#>

param(
    [string]$Version = ""
)

$ErrorActionPreference = "Stop"
$repoRoot = $PSScriptRoot
$distDir = Join-Path $repoRoot "dist"
$pubTemp = Join-Path $repoRoot "temp" "pub"

# 1. 自动提取版本号
if ([string]::IsNullOrWhiteSpace($Version)) {
    $buildProps = [xml](Get-Content (Join-Path $repoRoot "Directory.Build.props") -Raw)
    $pg = $buildProps.Project.PropertyGroup | Where-Object { $_.Major } | Select-Object -First 1
    $Version = "$($pg.Major).$($pg.Minor).$($pg.Patch)"
}

Write-Host "========================================" -ForegroundColor Cyan
Write-Host "  VxLock 发布脚本 (v$Version)" -ForegroundColor Cyan
Write-Host "========================================" -ForegroundColor Cyan

# 2. 运行单元测试
Write-Host "[1/4] 执行全量单元测试..." -ForegroundColor Yellow
dotnet test (Join-Path $repoRoot "tests\VxLock.Tests\VxLock.Tests.csproj") -c Release --nologo
if ($LASTEXITCODE -ne 0) {
    throw "Unit tests failed! 发布中止。"
}

# 3. 准备产物目录
Write-Host "[2/4] 准备产物目录..." -ForegroundColor Yellow
if (Test-Path $distDir) {
    Get-ChildItem -Path $distDir -Force | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
} else {
    New-Item -ItemType Directory -Path $distDir -Force | Out-Null
}

if (Test-Path $pubTemp) {
    Get-ChildItem -Path $pubTemp -Force | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
} else {
    New-Item -ItemType Directory -Path $pubTemp -Force | Out-Null
}

$cliPubDir = Join-Path $pubTemp "cli"

# 4. 发布 CLI
Write-Host "[3/4] 构建发布 CLI (vxlock)..." -ForegroundColor Yellow
dotnet publish (Join-Path $repoRoot "src\VxLock.Cli\VxLock.Cli.csproj") `
    -c Release -r win-x64 --self-contained false `
    -p:PublishSingleFile=true -o $cliPubDir --nologo
if ($LASTEXITCODE -ne 0) { throw "CLI publish failed (exit $LASTEXITCODE)" }

# 复制免安装执行文件到 dist/ 根目录
Copy-Item (Join-Path $cliPubDir "vxlock.exe") (Join-Path $distDir "vxlock.exe") -Force

# 5. 打包 Zip 与生成 SHA256SUMS
Write-Host "[4/4] 打包 Zip 与计算 SHA-256 校验和..." -ForegroundColor Yellow
$cliZip = Join-Path $distDir "VxLock-$Version-win-x64.zip"
Compress-Archive -Path "$cliPubDir\*" -DestinationPath $cliZip -CompressionLevel Optimal

$sums = @()
$hashExe = (Get-FileHash (Join-Path $distDir "vxlock.exe") -Algorithm SHA256).Hash.ToLowerInvariant()
$hashZip = (Get-FileHash $cliZip -Algorithm SHA256).Hash.ToLowerInvariant()

$sums += "$hashZip  $(Split-Path $cliZip -Leaf)"
$sums += "$hashExe  vxlock.exe"
$sums | Out-File -FilePath (Join-Path $distDir "SHA256SUMS.txt") -Encoding ascii

Write-Host "`n✓ VxLock 发布完成！" -ForegroundColor Green
Get-ChildItem -Path $distDir | Select-Object Name, Length
