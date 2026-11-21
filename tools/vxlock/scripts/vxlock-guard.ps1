<#
.SYNOPSIS
    VxLock 锁屏自动安全守护脚本 (Stage 2)
.DESCRIPTION
    监听 Windows 锁屏事件 (SessionLock)。当用户锁定屏幕 (Win+L) 时，自动安全卸载并混淆锁定指定的 VHDX 虚拟硬盘。
    当用户重新解锁登录时，可选择自动重挂载或待命。
.EXAMPLE
    .\vxlock-guard.ps1 -VhdxPath "E:\Temp\mydata.vhdx" -Pin "123456" -AutoMountOnStart
#>

[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$VhdxPath,

    [Parameter(Mandatory = $false)]
    [string]$Pin,

    [Parameter(Mandatory = $false)]
    [int]$Head = 8,

    [Parameter(Mandatory = $false)]
    [string]$Algo = "1",

    [Parameter(Mandatory = $false)]
    [switch]$AutoMountOnStart,

    [Parameter(Mandatory = $false)]
    [switch]$AutoRemountOnUnlock,

    [Parameter(Mandatory = $false)]
    [string]$CliPath
)

$VhdxPath = [System.IO.Path]::GetFullPath($VhdxPath)

# 寻找 vxlock 可执行程序
if ([string]::IsNullOrWhiteSpace($CliPath)) {
    $scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
    $candidates = @(
        "$scriptDir\..\src\VxLock.Cli\bin\Release\net8.0\win-x64\publish\vxlock.exe",
        "$scriptDir\..\src\VxLock.Cli\bin\Release\net8.0\vxlock.exe",
        "$scriptDir\..\src\VxLock.Cli\bin\Debug\net8.0\vxlock.exe",
        "$scriptDir\..\dist\vxlock.exe"
    )
    foreach ($c in $candidates) {
        if (Test-Path $c) {
            $CliPath = [System.IO.Path]::GetFullPath($c)
            break
        }
    }
}

if (-not $CliPath -or -not (Test-Path $CliPath)) {
    # 尝试使用 dotnet run
    $CliProject = [System.IO.Path]::GetFullPath("$PSScriptRoot\..\src\VxLock.Cli\VxLock.Cli.csproj")
    if (Test-Path $CliProject) {
        $UseDotnetRun = $true
    } else {
        Write-Error "未找到 vxlock 可执行程序或项目，请先编译。"
        exit 1
    }
}

function Invoke-VxLock {
    param([string[]]$Arguments)
    if ($UseDotnetRun) {
        & dotnet run --project $CliProject --no-build -- $Arguments
    } else {
        & $CliPath $Arguments
    }
}

# 提示输入密码（如果未传参）
if ([string]::IsNullOrEmpty($Pin)) {
    $Pin = Read-Host "请输入保护密码 (PIN)" -AsSecureString
    $Pin = [System.Runtime.InteropServices.Marshal]::PtrToStringAuto([System.Runtime.InteropServices.Marshal]::SecureStringToBSTR($Pin))
}

Write-Host "========================================" -ForegroundColor Cyan
Write-Host "VxLock 锁屏守护引擎已启动" -ForegroundColor Green
Write-Host "保护目标 : $VhdxPath"
Write-Host "锁定范围 : ${Head} MB (算法: $Algo)"
Write-Host "========================================"

if ($AutoMountOnStart) {
    Write-Host "[初始挂载] 正在挂载虚拟磁盘..." -ForegroundColor Yellow
    Invoke-VxLock @("mount", $VhdxPath, "--pin", $Pin, "--head", "$Head", "--algo", $Algo)
}

# 注册 Windows 锁屏事件监听
Add-Type -AssemblyName Microsoft.Win32.SystemEvents
$EventSource = [Microsoft.Win32.SystemEvents]

$Action = {
    $reason = $EventArgs.Reason
    if ($reason -eq [Microsoft.Win32.SessionSwitchReason]::SessionLock) {
        $timestamp = (Get-Date).ToString("yyyy-MM-dd HH:mm:ss")
        Write-Host "[$timestamp] [锁屏事件] 检测到 Windows 锁屏，正在紧急卸载并锁定 VHDX..." -ForegroundColor Yellow
        
        # 卸载并重新加锁
        Invoke-VxLock @("unmount", $VhdxPath, "--relock", "--pin", $Pin, "--head", "$Head", "--algo", $Algo)
        Write-Host "[$timestamp] [安全] 虚拟磁盘已完成卸载与原地混淆锁定。" -ForegroundColor Green
    }
    elseif ($reason -eq [Microsoft.Win32.SessionSwitchReason]::SessionUnlock) {
        $timestamp = (Get-Date).ToString("yyyy-MM-dd HH:mm:ss")
        Write-Host "[$timestamp] [解锁事件] 检测到 Windows 登录解锁。" -ForegroundColor Cyan
        if ($AutoRemountOnUnlock) {
            Write-Host "[$timestamp] 正在自动重新挂载..." -ForegroundColor Yellow
            Invoke-VxLock @("mount", $VhdxPath, "--pin", $Pin, "--head", "$Head", "--algo", $Algo)
        }
    }
}

$Job = Register-ObjectEvent -InputObject $EventSource -EventName "SessionSwitch" -Action $Action

Write-Host "守护进程正在后台监听锁屏事件 (按 Ctrl+C 退出)..." -ForegroundColor Gray

try {
    while ($true) {
        Start-Sleep -Seconds 1
    }
}
finally {
    Unregister-Event -SourceIdentifier $Job.Name -ErrorAction SilentlyContinue
    Remove-Job -Id $Job.Id -Force -ErrorAction SilentlyContinue
    Write-Host "`n[守护已停止] 事件监听已清理。" -ForegroundColor Gray
}
