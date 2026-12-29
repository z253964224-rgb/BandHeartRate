# 使用与开发说明

[返回项目首页](../README.md) · [设置界面示例（模拟数据）](settings.png)

## 连接手环

1. 打开电脑蓝牙，并让手环进入支持标准 BLE 心率服务的广播或共享模式。具体入口由设备决定。仅能在厂商手机应用里看到心率的设备未必开放标准服务。
2. 首次搜索会尝试首个广播 `0x180D` 的设备。附近有多个传感器时，建议暂时只开启目标设备的心率广播。成功订阅 `0x2A37` 的 Notify 后，设置中显示设备地址。
3. 之后优先直连已记住的地址，并保留 Public / Random 地址类型。断开时清空读数，按 2、4、8、16、30 秒退避重试。找不到设备时分段扫描，连接后停止扫描。连续 15 秒没有有效通知会重新订阅。
4. 要切换手环，先停止旧手环广播，再点“更换设备”。如果蓝牙随机地址变化，也可用此按钮重新发现。若订阅被拒绝，请检查设备配对、权限和其他占用连接的客户端。

每条心率通知独立读取 flags 的第 0 位。值为 0 时取后一个字节，值为 1 时按小端顺序取后两个字节。忽略后续能量和 RR 间期字段，丢弃心率部分不完整的通知。真实读数不受模拟滑块范围限制。

## 历史统计

双击托盘图标，在设置中打开「历史统计」。选择有记录的年、月、日，或切到「月视图」。按「刷新统计」重新读取磁盘和内存中的最新数据。按「打开数据文件夹」可以备份 CSV。原「统计」页仍只显示本次运行的统计，重置不会清除历史。

- 默认使用可执行文件旁的 `history\yyyy-MM.csv`。文件为 UTF-8 纯文本，首行是 `Timestamp,Avg,Min,Max`。时间戳采用本机时间 `yyyy-MM-dd HH:mm:ss`，记录该窗口第一次达到最高心率的时刻。每 5 秒按整点对齐，平均值最多保留两位小数。每分钟后台批量追加，正常退出时补写最后一个窗口。异常断电或强制结束时，尚未落盘的记录可能丢失。
- 只收录当前蓝牙会话的 20–300 BPM 读数。模拟、过期通知、明确报告未贴肤的读数、无效值和没有通知的时段都不记。写入受阻时保留最多 17,280 个待写窗口，定时重试。文件未经加密，请妥善保管。
- 日视图按 5 秒窗口的最高值绘制红线，绿线为对应窗口的平均值。大跨度下每个横向像素保留最高的窗口，最低点独立标注。悬停可查看峰值时间及 Avg、Min、Max。最近 1 小时或 15 分钟在今天以当前时间为终点，过去日期以最后一条记录所在窗口的结束时间为终点，均不跨日。
- 卡片与前五名始终统计所选整天。有效时长按有读数的窗口数乘 5 秒计算。超阈值时长按 Max 严格超过「区间预警」当前高阈值的窗口数乘 5 秒估算。单秒尖峰也计入整个窗口，无法从四列汇总反推逐秒持续时间。并列峰值按时间先后排列。
- 月视图显示每日平均与最高心率，空白日期无数据。日均和月均都是有效窗口的 Avg 等权平均。打开历史页时才在后台按月读取，内存只保留每天汇总和选中日的明细。切离页面或关闭设置时取消读取并释放图表。

## 异常事件与休息提醒

在「设置 → 区间预警」调整检测参数。检测直接使用手环原始通知，不依赖 5 秒汇总。每次成功订阅（包括首次连接）先等待 5 秒，再开始建立基线和计时。模拟、失效会话、未贴肤或不在 20–300 BPM 内的读数不参与检测。连接断开、切换到模拟会清空基线和连续计时。冷却期在本次运行中跨重连保留。

- **骤升 / 骤降**。使用过去 15 秒有效读数的均值，至少要有两个基线样本。第一次达标时固定变化前均值。自变化前最后一个读数起，10 秒内连续两个有效读数均向同一方向偏离至少 25 BPM 才记录，可改为 1–280 BPM。两种方向共用 30 秒冷却，只记日志。
- **持续偏高**。默认开启，连续高于 110 BPM 达到 10 分钟时记一条事件，并向 Windows 托盘请求静音提醒，不激活窗口。阈值可在 20–299 BPM 间调整，也可联动「区间预警」高阈值。持续时间可设为 1–1440 分钟。回落至阈值及以下或有效读数间隔超过 5 秒会中断计时。每段连续偏高只提醒一次，两次提醒至少相隔 15 分钟。系统可能隐藏通知。程序没有运动状态数据，运动时也可能触发。
- **回看事件**。在「历史统计」展开「异常事件记录」，按月倒序显示，可筛选类型。双击一条记录定位至事件附近的 15 分钟，蓝色虚线指示确认时刻。按「刷新统计」获取最新数据。
- **事件文件**。与普通历史同目录，按月保存为 UTF-8 的 `events-YYYY-MM.csv`，与普通历史共用定时器，每分钟批量追加，正常退出时补写。依次记录确认时间、类型、变化前均值、峰值或谷值、有符号变化量、持续秒数。急剧变化的时长为变化前最后一个读数到确认的时间，极值取两次确认样本中的最高或最低。持续偏高记录截至触发的时长和峰值，基线取偏高前的均值，无先前数据时使用首个有效读数。
- **自定义目录**。程序退出后可在 `config.json` 顶层添加 `"HistoryDirectory": "HeartRecords"`。空值使用程序旁的 `history`，相对路径以程序目录为基准。新目录同时用于心率和事件，已有文件不会自动移动。

## 源码结构

```text
BandHeartRate.sln
src/
  BandHeartRate.csproj            目标框架、WPF、图标、清单
  app.manifest                    PerMonitorV2 DPI 和普通用户权限
  App.xaml / App.xaml.cs          生命周期、单实例、命令分发
  Configuration.cs                配置校验、合并保存、原子替换
  Assets/Heart.ico                程序与托盘图标
  Bluetooth/
    BleHeartRateSource.cs         BLE 广播、GATT 订阅与超时
    HeartRateMeasurement.cs       心率数据解析
    HeartRateController.cs        重连、UI 调度、模拟切换
  History/
    HeartEventDetector.cs         滑动均值、连续采样确认与冷却
    HeartEvent.cs                 异常事件模型和 CSV 转换
    HistoryStore.cs               实时汇总、缓冲、分月读写和退出保存
    HistoryReport.cs              按日及按月统计、峰值与时长
  Desktop/
    DisplayBounds.cs              多显示器工作区和 DPI 计算
    OverlayWindow.xaml[.cs]       透明悬浮窗、鼠标交互和穿透
    SettingsWindow.xaml[.cs]      设置界面
    HistoryView.xaml[.cs]         历史统计页、异步加载、日期及时间段选择
    HistoryChart.cs               WPF 矢量折线、极值与悬停读数
    TrayHost.cs                   Shell_NotifyIcon、热键、托盘菜单
tests/
  BandHeartRate.Tests.csproj
  Program.cs                      可直接运行的断言测试，无测试框架依赖
  HistoryTests.cs                 历史存储、统计、图表和资源测试
  HeartEventTests.cs              事件判定、配置、文件与界面跳转测试
```

## 编译与测试

使用 Windows x64 和 .NET 8 SDK，在仓库根目录执行下列 PowerShell 命令。初次还原需访问 NuGet 上的微软 Windows SDK 引用包。也可以用 Visual Studio 2022 打开解决方案，将 BandHeartRate 设为启动项目。

```powershell
dotnet build .\BandHeartRate.sln -c Release
dotnet run --project .\tests\BandHeartRate.Tests.csproj -c Release
dotnet run --project .\tests\BandHeartRate.Tests.csproj -c Release -- --desktop --ble-scan
dotnet run --project .\tests\BandHeartRate.Tests.csproj -c Release -- --bench
```

第二行使用虚拟数据源检查解析、配置、坐标限制和重连。第三行需要交互式 Windows 桌面，请先退出正式程序以释放热键。`--desktop` 短暂创建实际窗口和托盘，测试注册与消息处理。`--ble-scan` 只监听 3 秒广播，不连接手环。附加 `--render` 可将界面预览写入测试程序输出目录。真实手环的连接、断电恢复以及具体游戏中的覆盖效果需要相应硬件和游戏环境验证。

## 发布

```powershell
dotnet publish .\src\BandHeartRate.csproj -c Release --self-contained false -p:DebugType=None -o .\dist\light
dotnet publish .\src\BandHeartRate.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=None -o .\dist\portable-win-x64
```

实现参考 [Bluetooth SIG Heart Rate Service 1.0](https://www.bluetooth.com/wp-content/uploads/Files/Specification/HTML/HRS_v1.0/out/en/index-en.html)、[Microsoft GATT 客户端](https://learn.microsoft.com/en-us/windows/apps/develop/devices-sensors/gatt-client)、[Windows BLE 广播过滤器](https://learn.microsoft.com/en-us/uwp/api/windows.devices.bluetooth.advertisement.bluetoothleadvertisementfilter) 和 [Win32 分层窗口](https://learn.microsoft.com/en-us/windows/win32/winmsg/window-features#layered-windows)。
