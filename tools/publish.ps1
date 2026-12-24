# 打包发行文件到 dist\release：
#   MacDesk-<版本>-win-x64.exe       独立版，自带 .NET 运行时
#   MacDesk-<版本>-win-x64-lite.exe  精简版，需要已安装 .NET 桌面运行时
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$proj = Join-Path $root 'src\MacDesk.csproj'
$out = Join-Path $root 'dist\release'
$version = ([xml](Get-Content $proj)).Project.PropertyGroup.Version

Remove-Item $out -Recurse -Force -ErrorAction SilentlyContinue
# 两种打包方式共用中间目录会互相污染，每次都清掉
Remove-Item (Join-Path $root 'src\obj'), (Join-Path $root 'src\bin') -Recurse -Force -ErrorAction SilentlyContinue

# 开机先导要先编译好，两个版本都会嵌进去
& (Join-Path $PSScriptRoot 'build-boot.ps1')

# 独立版必须用 IncludeAllContentForSelfExtract：WPF 的 DirectWriteForwarder 是混合模式程序集，
# 不能从单文件包里直接加载，不完整解压的话启动就会崩溃（BadImageFormatException）。
dotnet publish $proj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true `
    -p:EnableCompressionInSingleFile=true -p:IncludeAllContentForSelfExtract=true -p:DebugType=none `
    -p:NoWarn=NETSDK1244 -o "$out\full" -nologo -v q
if ($LASTEXITCODE -ne 0) { throw '独立版打包失败' }

Remove-Item (Join-Path $root 'src\obj'), (Join-Path $root 'src\bin') -Recurse -Force -ErrorAction SilentlyContinue
dotnet publish $proj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true `
    -p:DebugType=none -o "$out\lite" -nologo -v q
if ($LASTEXITCODE -ne 0) { throw '精简版打包失败' }

Copy-Item "$out\full\MacDesk.exe" "$out\MacDesk-$version-win-x64.exe"
Copy-Item "$out\lite\MacDesk.exe" "$out\MacDesk-$version-win-x64-lite.exe"

# 冒烟测试：两个文件都要能启动并正常退出（--restore 只恢复任务栏状态然后退出）
foreach ($exe in "$out\MacDesk-$version-win-x64.exe", "$out\MacDesk-$version-win-x64-lite.exe") {
    if (Get-Process MacDesk* -ErrorAction SilentlyContinue) { Write-Warning "MacDesk 正在运行，跳过冒烟测试：$exe"; continue }
    $p = Start-Process $exe -ArgumentList '--restore' -PassThru -Wait
    if ($p.ExitCode -ne 0) { throw "冒烟测试失败（退出码 $($p.ExitCode)）：$exe" }
}
Get-ChildItem $out -File | Select-Object Name, Length

# 本机装了的话先更新成新版，再去上传 GitHub Release
& (Join-Path $PSScriptRoot 'install-local.ps1') -Exe "$out\MacDesk-$version-win-x64.exe" -Version $version
