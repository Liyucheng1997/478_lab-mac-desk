# 把刚打包好的 MacDesk 换到本机安装位置，然后重新打开。本机没装过就跳过。
# 用法：powershell -File tools\install-local.ps1 -Exe dist\release\MacDesk-1.2.3-win-x64.exe -Version 1.2.3
param([Parameter(Mandatory)][string]$Exe, [Parameter(Mandatory)][string]$Version)
$ErrorActionPreference = 'Stop'

$target = Join-Path $env:LOCALAPPDATA 'Programs\MacDesk\MacDesk.exe'
if (-not (Test-Path $target)) { Write-Host '本机没有安装 MacDesk，跳过本地更新。'; exit 0 }
Write-Host "本地 $((Get-Item $target).VersionInfo.ProductVersion) → $Version（$target）"

# 让正在运行的那个正常退出（会恢复任务栏和桌面图标），不能直接强行结束
$running = @(Get-Process MacDesk -ErrorAction SilentlyContinue)
if ($running) {
    Start-Process $target -ArgumentList '--quit' -Wait
    $running | Wait-Process -Timeout 20
}

# 先备份再替换，换失败就还原
$old = "$target.old"
Copy-Item $target $old -Force
try { Copy-Item $Exe $target -Force } catch { Copy-Item $old $target -Force; throw }
Remove-Item $old -Force -ErrorAction SilentlyContinue

$now = (Get-Item $target).VersionInfo.FileVersion
if ($now -notlike "$Version*") { throw "换完后本地版本是 $now，不是 $Version" }

# 通过资源管理器启动，不跟着当前终端一起退出
Start-Process explorer.exe -ArgumentList "`"$target`""
for ($i = 0; $i -lt 30 -and -not (Get-Process MacDesk -ErrorAction SilentlyContinue); $i++) { Start-Sleep 1 }
if (-not (Get-Process MacDesk -ErrorAction SilentlyContinue)) { throw '新版没有启动起来' }
Write-Host "本地已更新到 $Version 并重新打开。"
