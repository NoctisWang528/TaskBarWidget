<p align="center"><img src="TaskBarWidgets/assets/app-icon.png" width="88" alt=""></p>

# TaskBarWidgets

[English](README.md) · **简体中文** · [下载最新版](https://github.com/NoctisWang528/TaskBarWidget/releases/latest) · [设备清单](TaskBarWidgets/docs/peripheral-compatibility.csv)

把系统读数、外设电量和同步歌词放进 **Windows 11 任务栏**。播放时看歌词，暂停后自动回到监测布局。单击就能查天气、切换音频设备，或看看某一天用了多少流量。

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="TaskBarWidgets/docs/images/traffic-calendar-dark.png">
    <img src="TaskBarWidgets/docs/images/traffic-calendar-light.png" width="48%" alt="展示 14 周的流量日历与选中日的上传下载量">
  </picture>
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="TaskBarWidgets/docs/images/peripheral-detailed-dark.png">
    <img src="TaskBarWidgets/docs/images/peripheral-detailed.png" width="48%" alt="设备列表显示分耳电量、充电状态和上次读数时间">
  </picture>
</p>

*示例图由程序实际绘制，使用模拟数据。本页介绍当前源码，已发布版本的功能请看[更新记录](https://github.com/NoctisWang528/TaskBarWidget/releases)。*

## 下载与运行

1. 在 [Releases](https://github.com/NoctisWang528/TaskBarWidget/releases/latest) 下载 **`TaskBarWidgets-<版本>-win-x64-portable.zip`**。不带 `-portable` 的压缩包供应用内更新使用。
2. 完整解压到可写目录，保留 `Media`、`UI`、`language` 和 `licenses` 等子目录。
3. 退出旧版，运行根目录的 **`TaskBarWidgets.exe`**。主程序要求管理员权限，Windows 可能显示用户账户控制提示。右键点任务栏组件就能进入设置。

请使用 Windows 11 x64。程序启动时会检查共享运行库，缺少组件时会提供微软官方下载入口。

| 运行环境 | 安装选择 |
| --- | --- |
| [.NET 8 桌面运行时](https://dotnet.microsoft.com/zh-cn/download/dotnet/8.0) | 选择 Windows x64 的 .NET Desktop Runtime，包含桌面框架 |
| [Windows App Runtime](https://learn.microsoft.com/windows/apps/windows-app-sdk/downloads) | 用运行本程序的 Windows 账户安装 x64 2.5.1 或兼容的更新 2.x |

任务栏、歌词和卡片均由原生层绘制，无需另装 WebView2。

## 排出自己的任务栏

把网速、CPU、内存、GPU、温度、功耗、天气和电池等模块拖到一行或两行里。双行布局按列对齐。点选一个模块，在右侧调整文字和样式。传感器读数取决于设备与驱动。

<p align="center"><img src="TaskBarWidgets/docs/images/status-ring-styles.png" width="680" alt="状态环明暗示例，依次显示系统负载、电池、耳机、无线网络、输入法和低电量"></p>

**状态环**默认关闭。在「设置 → 状态环」可以分别设置外圈、中心、底部和点击动作。双行时横跨两行，单行时自动缩小，竖排时移到监测区上方。最多保存 20 个环，支持导入 [Status Trio](https://github.com/lingyired/status-trio) 方案中可以映射的环实例。分享导出文件前，请检查设备标识和图片缩略图。

| 操作 | 效果 |
| --- | --- |
| 单击任务栏组件 | 打开或收起卡片组 |
| 右键单击 | 打开设置菜单。自定义状态环右键动作后，可用 Ctrl 加右键打开原菜单 |
| 在任务栏组件上滚动 | 临时切换系统监测和媒体模式 |
| 双击 | 可选打开任务管理器、「运行」或自定义程序 |
| 按 Esc 或点击卡片外部 | 收起卡片组 |

## 查看外设电量

在「任务栏与布局」里，每个希望单独显示的设备都可以添加一个**外设电量**模块。点选模块，在右侧选择设备和编辑标签。汇总卡的显示、排序和样式单独保存在「快捷卡片 → 外设电量」。

图标不合适时，在设备行点 **⋯ → 更换图标**，从 12 个图标中选择，也可以随时恢复「自动识别」。设置页、卡片和状态环会一起更新。配对关系和电量读取方式保持不变。

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="TaskBarWidgets/docs/images/peripheral-compact-dark.png">
    <img src="TaskBarWidgets/docs/images/peripheral-compact.png" width="52%" align="middle" alt="缩略卡片中分别显示左、右耳和充电盒的电量弧段">
  </picture>
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="TaskBarWidgets/docs/images/peripheral-icons-dark.png">
    <img src="TaskBarWidgets/docs/images/peripheral-icons-light.png" width="39%" align="middle" alt="设备图标选择器，支持自动识别和 12 种手动图标">
  </picture>
</p>

程序可以读取 Windows 电量属性、标准蓝牙电池服务、声明了电量的 HID 报告、已适配的无线接收器和手柄。多路读数需要有设备身份依据才会合并。同名或共用接收器编号的设备仍可能是不同的外设。

- **`—`** 表示没有读数，**`0%`** 是真实零值，**`≈`** 表示分档或估算。设备休眠后保留上次读数和时间。
- 支持分耳上报的耳机可以分别显示左耳、右耳和充电盒。部分 AirPods 和 Beats 在系统没有电量读数时可使用附近广播估算，同型号设备靠得很近时可能无法区分。
- HeadsetControl 与厂商扩展按需开启。程序不会代装厂商驱动。不同连接方式、固件或报告格式都会影响能否读取。

[查看 CSV 清单](TaskBarWidgets/docs/peripheral-compatibility.csv) · [下载 JSON 清单](TaskBarWidgets/docs/peripheral-compatibility.json) · [适配与验证说明](TaskBarWidgets/docs/外设电量.md) · [资料来源](TaskBarWidgets/scripts/data/README.md)

清单按协议记录统计。同一设备可能有多条记录，接收器也可能对应多个产品。附有证据的记录才代表对应场景下的实测结果。在「快捷卡片 → 外设电量 → 设备支持与诊断」点**查询兼容性**，即可在浏览器打开随程序附带的离线清单。可输入型号、协议名称，或直接粘贴 `HID\VID_3151&PID_402D` 这样的 Windows 硬件 ID。

### 整理重复设备

同一把键盘在 USB 和无线接收器之间切换后，可能留下多条记录。已断开满 7 天的设备会自动收进**历史设备**。当前列表里有同名同类设备时，旧的断开记录会提前收起。重新连接后，设备会回到主列表。离线时显示上次电量和时间，隐藏旧的充电标记。

1. 打开「快捷卡片 → 外设电量」，在要保留的设备旁点 **⋯ → 合并旧记录…**。
2. 核对连接方式、上次读数时间和标识末六位，只勾选属于同一台设备的记录。同名仅作推荐。也可以从已断开的记录点「合并至…」。
3. 确认后，旧记录的绑定迁移到目标设备，优先保留目标已有的偏好。**合并无法撤销。**

如需清除已断开的记录和专属偏好，先解除任务栏和已启用状态环中的固定选择，再点 **⋯ → 忘记…**。Windows 配对不受影响，重新连接后仍可发现设备。[查看历史设备界面](TaskBarWidgets/docs/images/peripheral-history.png)。

**找不到设备？** 先唤醒设备，确认当前使用蓝牙、接收器还是有线连接，再点「刷新设备」。仍有问题时，可在「设备支持与诊断 → 导出诊断」保存本地 JSON。报告不会自动上传。分享前请先检查内容，并附上型号和连接方式。

## 快捷卡片

七张常用卡片可以排成一列或两列，支持拖动、菜单和 Alt 加方向键排序。外观可选 Mica、液态玻璃或纯色，动画速度和目标帧率可以调整。液态玻璃的模糊度、材质强度和不透明度可以独立调节。模糊度降到 0% 后，背景保持清晰，边缘仍有折射和高光。常驻模式保留卡片资源以便快速重开，按需模式会在卡片组持续隐藏十分钟后释放窗口和绘制资源。两种模式在收起卡片后都会停止玻璃背景采集，持续隐藏 30 秒后释放采集缓存。

| 卡片 | 可以做什么 |
| --- | --- |
| 流量消耗 | 每屏看 14 周，滚轮每格移动一周。点选日期，右上角显示当天上传与下载之和。点「今天」返回 |
| 天气 | 切换逐小时和多日预报，查看来源提供的空气质量、日出日落和预警 |
| 媒体 | 同步 QQ 音乐和网易云音乐歌词，切换媒体会话、控制播放，在支持的播放器里拖动进度条 |
| 音频设备 | 分别切换输入与输出，调整音量或静音。切换时一并更新默认通信设备 |
| 外设电量 | 对比多台设备的剩余电量、充电状态和上次读数 |
| 显示器控制 | 调节亮度、联动多台显示器或切换配置方案。输入源、旋转和刷新率等选项取决于硬件支持和显示模式。 |
| AI 用量 | 按需开启 ChatGPT、DeepSeek、Gemini 或 Claude。查看额度、余额和 12 周活动，订阅、API 和手动记录分开呈现 |

浏览器和抖音会话显示曲目信息和播放控制，不发起歌词查询。音频频谱提供柔和、均衡和动感三种预设，系统音频授权在设置里管理。AI 服务默认全部关闭。歌词、天气和在线用量取决于对应服务。设置会自动保存，若出现保存失败提示，请先在窗口中查看错误并重试。

<details>
<summary>查看外设设置页</summary>

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="TaskBarWidgets/docs/images/peripheral-settings-dark.png">
    <img src="TaskBarWidgets/docs/images/peripheral-settings-light.png" width="880" alt="在设置中排列设备和选择显示的项目">
  </picture>
</p>

</details>

## 更新与迁移

「设置 → 关于」检查 GitHub 正式版。自动检查和下载默认开启。更新准备好后，下次打开卡片组时会在旁边看到提示。**安装和重启仍需确认。** 从旧版迁移时，请按[迁移说明](TaskBarWidgets/README.md#日用迁移)保留配置、流量历史和媒体数据。移动文件夹后，可以在「设置 → 常规」修复登录启动路径。

版本号采用台北时间 `yymmdd-hhmm`。发行页提供 SHA-256 校验值和 `update.json`。便携包没有数字签名。详见[更新协议](TaskBarWidgets/docs/更新协议.md)和[验收状态](TaskBarWidgets/ACCEPTANCE.md)。

## 从源码构建与验证

准备 PowerShell 7、Visual Studio 2022 Build Tools（v143、MFC、C++/CLI、Windows SDK、.NET Framework 4.7.2 targeting pack）、.NET 8 SDK 和 Python 3.10 或更新版本。参见 [.vsconfig](TaskBarWidgets/.vsconfig) 和[构建说明](TaskBarWidgets/README.md#构建)。

```powershell
git clone https://github.com/NoctisWang528/TaskBarWidget.git
Set-Location TaskBarWidget/TaskBarWidgets
./scripts/build.ps1 -Configuration Release -Component All
./scripts/verify.ps1 -Configuration Release
```

构建会创建独立输出目录，不会启动应用。所有必要源码都在 `TaskBarWidgets/` 下。在该目录执行以下命令，打开 `artifacts/peripherals/peripheral-compatibility.html` 就可以离线查询外设兼容性。

```powershell
python -B scripts/export-peripheral-browser.py
```

[架构地图](TaskBarWidgets/docs/架构地图.md) · [进程通信协议](TaskBarWidgets/IPC.md) · [界面规范](TaskBarWidgets/docs/界面统一方案.md) · [开发规范](AGENTS.md)

## 致谢与许可

本项目使用了 [TrafficMonitor](https://github.com/zhongyang219/TrafficMonitor) 的任务栏与监测代码、[TaskbarLyrics](https://github.com/ANYNC/TaskbarLyrics) 的歌词和媒体会话代码，以及 [AF-Media-Bar](https://github.com/Fervent-Tempo/AF-Media-Bar) 的音频设备切换代码。部分外设协议来自 [VigilWatt](https://github.com/evren-oct/vigil-watt)，热力图参考了 [token-monitor](https://github.com/Javis603/token-monitor)。外设图标改编自 480 Design 的 [Solar Bold](https://www.figma.com/community/file/1166831539721848736)，采用 [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/)。本项目独立维护。

NoctisWang528 有权授权的原创部分采用 [MIT + NO CLAUDE，MITNC-1.0](LICENSE)。这是对被许可方有限制的源码可用许可，第 2 条规定了排除范围及独立用户条款。TrafficMonitor 与衍生部分继续适用 [Anti 996](TaskBarWidgets/licenses/Anti-996.txt)。既有发行版本、其他贡献者和第三方材料保留各自适用的许可。完整范围见 [NOTICE](NOTICE) 和[第三方声明](TaskBarWidgets/THIRD-PARTY-NOTICES.md)。
