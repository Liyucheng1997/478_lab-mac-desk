# MacDesk

把 Windows 11 的桌面变成 macOS 的样子：顶部菜单栏、底部程序坞、启动台。
C# / WPF 编写，单个 exe，退出后 Windows 桌面完全恢复原样。

## 功能

**菜单栏（屏幕顶部）**

- 毛玻璃背景，最大化的窗口会自动让开它
- 左侧显示当前应用的名字，以及 文件 / 编辑 / 显示 / 窗口 / 帮助 菜单；菜单打开后鼠标滑过标题会直接切换
- ⌘ 菜单：偏好设置、系统设置、强制退出、睡眠、重新启动、关机、锁定、退出登录
- 右侧：电池、网络、搜索、控制中心、日期时间（点击分别打开 Windows 对应的面板）
- 右侧的 ∧ 按钮：临时把 Windows 任务栏叫出来（托盘图标还在那里）

**程序坞（屏幕底部）**

- 圆角毛玻璃底板，鼠标经过时图标放大
- 首次运行自动导入任务栏上已固定的应用；正在运行的应用图标下有小圆点
- 单击：启动 / 切到前台 / 多窗口轮换 / 已在前台则最小化；启动时图标会弹跳
- 右键：窗口列表、新建窗口、在程序坞中保留 / 移除、隐藏、退出
- 废纸篓（回收站），可右键清倒
- 可选自动隐藏

**启动台**

- 全屏毛玻璃 + 所有已安装应用（包括商店应用）的图标网格
- 直接打字搜索，回车启动第一个结果，Esc 或点空白处关闭
- 右键应用可以把它固定到程序坞

**系统调整（都可还原）**

- 隐藏 Windows 任务栏
- 浅色 / 深色外观，可同时切换 Windows 的深浅色
- 可选的渐变壁纸（程序生成，关掉开关就换回原来的壁纸）
- 开机自启动
- 有全屏应用（视频、游戏）时菜单栏和程序坞自动让开

## 运行

需要 Windows 11 和 [.NET 11 SDK](https://dotnet.microsoft.com/download)。

```powershell
dotnet run --project src -c Release
```

打包成单个 exe：

```powershell
dotnet publish src -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o dist
```

## 退出与恢复

- 正常退出：⌘ 菜单 →「退出 MacDesk（恢复 Windows 桌面）」，或命令行 `MacDesk.exe --quit`
- 万一程序被强行结束、任务栏没回来：运行 `MacDesk.exe --restore`

设置保存在 `%AppData%\MacDesk\settings.json`，出错日志在同目录的 `error.log`。

## 目前做不到的

- 窗口标题栏的红黄绿按钮：需要向其他进程注入代码，这里没有做
- 菜单栏里显示的是通用菜单，不是每个应用自己的真实菜单
- 托盘图标没有搬到菜单栏，需要时用 ∧ 按钮把任务栏叫出来
- 只处理主显示器
- 程序坞的毛玻璃是模糊后的壁纸，窗口拖到它后面时不会透出来

## 代码结构

| 文件 | 作用 |
| --- | --- |
| `App.xaml.cs` | 启动、单实例、退出时的清理 |
| `MenuBarWindow` | 顶部菜单栏 |
| `DockWindow` | 程序坞：布局、放大动画、点击行为 |
| `LaunchpadWindow` | 启动台 |
| `SettingsWindow` | 偏好设置 |
| `MacMenu.cs` | macOS 风格的下拉菜单 |
| `AppTracker.cs` | 跟踪打开的窗口和前台应用 |
| `AppCatalog.cs` | 已安装应用清单 |
| `ShellUtil.cs` | 图标提取、快捷方式解析、启动应用 |
| `SystemTweaks.cs` | 隐藏任务栏、壁纸、开机自启 |
| `AppBarReg.cs` | 向系统登记占用的屏幕边缘 |
| `Theme.cs` | 浅色 / 深色配色 |
| `Native.cs` | Win32 API 声明 |

## 参考

思路参考了 [Seelen UI](https://github.com/eythaann/Seelen-UI)、MyDockFinder、TaskbarXI 等同类项目，代码为独立实现。
