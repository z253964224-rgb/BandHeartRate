# BandHeartRate

用小米手环的蓝牙心率广播，在 Windows 桌面或无边框游戏上方实时显示心率。项目使用 C#、WPF、.NET 8 和 Windows 原生蓝牙接口，应用与测试均无第三方 NuGet 依赖。

![模拟心率悬浮窗，126 BPM](docs/overlay.png)

## 核心功能

- **悬浮窗**支持置顶、鼠标穿透、拖动、50%–300% 缩放和透明度调整。可选纯数字、图标加数字、圆环或 ECG 示意波形。心跳动画只缩放图标，数字保持静止。
- **蓝牙连接**支持标准 BLE 心率服务（`0x180D`）和心率通知（`0x2A37`）。记住上次连接的设备，断开后自动重试。
- **历史统计**每 5 秒汇总一次真实心率，保留均值、最低值、最高值和峰值时刻。日视图可查看全天、最近 1 小时或 15 分钟，月视图可比较每天的心率。
- **异常事件**记录骤升、骤降和持续偏高。默认连续高于 110 BPM 达到 10 分钟时发送静音托盘提醒。可在「区间预警」调整或关闭提醒，在「历史统计」双击事件定位到曲线。

## 运行与连接

需要 **64 位 Windows 10（2004 / 内部版本 19041 或更高）或 Windows 11**、支持低功耗蓝牙（BLE）的适配器，以及能向第三方设备广播心率的手环。免安装版包含 .NET 8 桌面运行时。

1. 将 `BandHeartRate.exe` 放在可写目录，打开电脑蓝牙并启动程序。若仓库已发布版本，可在 GitHub 的 **Releases → Assets** 下载该文件。
2. 在手环上开启「心率广播」。以小米手环 10 Pro 为例，在「运动 → 运动设置 → 心率广播」中确认开启。首次连接时，建议只开启目标设备的心率广播。
3. 双击托盘心形图标打开设置。若始终显示 `--`，保持电脑程序运行，重新开启手环广播并点「重新连接」。更换手环时点「更换设备」。
4. 拖动悬浮窗调整位置，用滚轮缩放。`Ctrl + Alt + L` 切换穿透，`Ctrl + Alt + H` 显示或隐藏。关闭设置后程序继续驻留，右键托盘选择「退出」可保存未写入的记录。

没有手环时可在「常用」开启模拟心率预览。模拟期间暂停蓝牙，模拟值不写入历史，也不触发提醒。

## 编译、测试与打包

在 Windows x64 上安装 [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)，在仓库根目录打开 PowerShell。首次构建需要还原 Microsoft Windows SDK 引用包。

```powershell
dotnet build .\BandHeartRate.sln -c Release
dotnet run --project .\tests\BandHeartRate.Tests.csproj -c Release
dotnet run --project .\src\BandHeartRate.csproj -c Release
```

退出正在运行的程序后，用以下命令生成 Windows x64 单文件免安装版。

```powershell
dotnet publish .\src\BandHeartRate.csproj -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:EnableCompressionInSingleFile=true -p:DebugType=None -o .\dist\portable-win-x64
```

输出文件为 `dist\portable-win-x64\BandHeartRate.exe`。发布时只将该 EXE 作为 GitHub Release 附件上传。

## 数据与隐私

程序在本机保存 `config.json`，其中可能包含蓝牙地址和自定义图片路径。心率和事件按月写入 `history/YYYY-MM.csv`、`history/events-YYYY-MM.csv`，可通过 `HistoryDirectory` 自定义目录。这些文件是未加密的个人数据，请单独保管，勿随源码、发行包或问题截图公开。

提醒仅按心率判断，无法区分静息与运动状态。详见[连接排查、统计口径与开发说明](docs/usage.md)。
