# 编译开机先导 MacDeskBoot.exe 到 boot\out，编译 MacDesk 时会自动嵌进去。
# 需要 Visual Studio 的「使用 C++ 的桌面开发」（原生编译要用它的链接器）。没有它 MacDesk 也能编译，只是没有先导。
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
dotnet publish (Join-Path $root 'boot\MacDeskBoot.csproj') -c Release -o (Join-Path $root 'boot\out') -nologo -v q
if ($LASTEXITCODE -ne 0) { throw '先导编译失败' }
Get-Item (Join-Path $root 'boot\out\MacDeskBoot.exe') | Select-Object Name, Length
