<p align="center"><img src="TaskBarWidgets/assets/app-icon.png" width="112" alt="TaskBarWidgets 图标"></p>

# TaskBarWidgets

把系统监测、AI 用量、外设电量、歌词和音频控制放进 Windows 11 任务栏。

音乐播放时显示歌词，暂停后回到系统状态；单击打开天气、流量、音频设备、媒体、外设电量和 AI 用量卡片。通过拖动模块自定义任务栏显示内容和单／双行布局，快捷卡片可独立启停、排序。

[下载最新版本](https://github.com/NoctisWang528/TaskBarWidget/releases/latest) · [使用与构建说明](TaskBarWidgets/README.md) · [验证与已知限制](TaskBarWidgets/ACCEPTANCE.md)

## 功能

- **任务栏监测**支持网速、CPU、内存、GPU、温度、电池、功耗和天气。「设置 → 状态环」可添加多个左侧跨行图标，自选外圈、中心、底部、配色与鼠标动作，支持[预设和方案导入导出](TaskBarWidgets/README.md#任务栏布局和状态环)。
- **外设电量**可在任务栏重复添加。点击模块，在右侧选择设备和编辑标签。汇总卡支持逐台选择、排序、详细与缩略样式、品牌标志和手动翻页。
- **AI 用量**：支持 ChatGPT、DeepSeek、Gemini、Claude 四项服务，均设独立开关且默认关闭。开启后展示额度、余额与 12 周活动热力图；订阅、API 与手动记录分开呈现，关闭后停止采集并妥善保留已有凭据。
- **歌词与媒体**：QQ 音乐、网易云音乐播放时显示歌词，媒体卡片同步显示当前歌词；浏览器媒体显示曲目信息与控制。来源切换支持应用图标，滚轮可临时切换显示模式。
- **可拖动布局**：模块池、单／双行组合、右侧属性抽屉和预览；双行上下共用列宽，保留对齐。
- **音频设备**：切换输入／输出设备，分别调整音量和静音；切换时同时设置默认通信设备。
- **流量日历**每屏显示 14 周，滚轮逐周前后浏览，点选日期即可在右上角查看当天上传与下载之和。点「今天」回到当前日期。空框表示未记录，灰格表示已记录的零流量。
- **WinUI 3 界面**：支持深浅主题的 Mica 设置与独立快捷卡片；“快捷卡片”页可启停、排序并配置天气卡，歌词相关设置归入一个分类。没有桌面主窗口、皮肤、外部插件管理或全局快捷键。
- **任务栏双击**：可打开任务管理器、运行（Win+R）或自定义程序；启用后单击最多等待 250 毫秒，关闭后即时响应。
- **设置自动同步**：更改后自动保存，窗口激活或重连时自动读取；只更新变化的控件，保留页面、滚动位置和正在编辑的内容。
- **音频频谱**：提供柔和、均衡、动感三个效果预设，保留显示策略和系统音频授权入口。
- **应用更新**：默认自动检查并下载正式版；下载准备好后在卡片组右侧显示可选的窄提示卡，安装前确认并正常重启。

## 效果展示

任务栏与卡片组的桌面实机截图。Mica 色彩随壁纸和主题变化，点击图片可查看原图。

<table>
  <tr>
    <th align="center">快捷卡片与系统监测</th>
    <th align="center">媒体播放与任务栏歌词</th>
  </tr>
  <tr>
    <td align="center" valign="middle">
      <a href="TaskBarWidgets/docs/images/cards-live-20261021.png"><img src="TaskBarWidgets/docs/images/cards-live-20261021.png" width="360" alt="流量、音频设备、媒体和天气卡片，以及任务栏系统监测"></a>
    </td>
    <td align="center" valign="middle">
      <a href="TaskBarWidgets/docs/images/media-live-20261021.png"><img src="TaskBarWidgets/docs/images/media-live-20261021.png" width="300" alt="QQ 音乐播放控制卡片与任务栏歌词"></a>
    </td>
  </tr>
  <tr>
    <td align="center">普通卡片按需启停、分列排列，任务栏展示监测信息。</td>
    <td align="center">查看播放来源与进度，控制音乐，跟随任务栏歌词。</td>
  </tr>
</table>

### 流量日历

<table>
  <tr><th>浅色</th><th>深色</th></tr>
  <tr>
    <td><img src="TaskBarWidgets/docs/images/traffic-calendar-light.png" width="384" alt="浅色流量日历，选中 9 月 23 日的上传加下载为 1.61 GB"></td>
    <td><img src="TaskBarWidgets/docs/images/traffic-calendar-dark.png" width="384" alt="深色流量日历，描边为选中日，圆点标记今天"></td>
  </tr>
</table>

两图使用示例数据和原生卡片画笔。将鼠标放在日历上，向上滚动看更早的一周，向下滚动回到较近的一周。左右按钮一次移动四周。点击格子后，翻页也会保留当天读数，点「今天」恢复跟随当前日期。

### 任务栏布局与设置

<p align="center">
  <a href="TaskBarWidgets/docs/images/settings-layout-20261021.png"><img src="TaskBarWidgets/docs/images/settings-layout-20261021.png" width="640" alt="Mica 设置窗口中的任务栏双行预览、显示组合与可用模块"></a>
</p>

<p align="center">拖动模块调整单行／双行布局；设置页预览使用示例数值。</p>

### 外设电量

<table>
  <tr><th align="center">缩略模式 · 浅色</th><th align="center">详细模式 · 深色</th></tr>
  <tr>
    <td align="center" valign="top"><img src="TaskBarWidgets/docs/images/peripheral-compact.png" width="384" alt="缩略电量卡片：设备图标、电量环、品牌名称和读取时间"></td>
    <td align="center" valign="top"><img src="TaskBarWidgets/docs/images/peripheral-detailed.png" width="384" alt="详细电量卡片：四台设备、电量条、充电状态和读取时间"></td>
  </tr>
</table>

两图为原生卡片渲染示例，使用示例数据，不展示桌面 Mica 背景。

- 在 **设置 → 快捷卡片 → 外设电量** 选择设备、排序、切换样式，并设置断连时是否隐藏。
- 在任务栏模块池中单独加入设备电量，可调整位置、标签和颜色；不会自动占用任务栏。
- 鼠标、键盘、耳机等设备统一显示连接方式与最近更新时间；刷新失败时保留上次读数，多电池设备按左右耳、充电盒分别呈现。卡片隐藏时停用动画，无显示需求时停止后台主动轮询。
- 详细模式将左右耳与充电盒电量置于右侧；较长设备名称支持横向往返滚动，品牌标志保持固定，并遵循系统的“减弱动态效果”设置。

AirPods 支持免驱广播电量估算（约 10% 为一档并标注 `≈`），可在外设电量设置中关闭。因广播基于邻近型号匹配，周围存在同款设备时可能无法准确定位所属；充电盒未获取到有效数据时显示“—”，打开盒盖有助于读取。

经实机验证的设备包括 Logitech G502 X LIGHTSPEED、Razer Dock V2 Pro 与 Basilisk、Razer BlackShark V2 HS、ROG 夜魔、ROG Omni 配对设备、小米耳夹式耳机以及 AirPods Pro 2 USB-C。以 BlackShark V2 HS 为例，关机后即便接收器仍保持连接，也能按设置从卡片中自动隐藏，并在开机后自动恢复。具体兼容表现取决于型号、固件与连接方式，详见[外设电量说明与兼容状态](TaskBarWidgets/docs/外设电量.md)。

### AI 用量

<table>
  <tr><th align="center">浅色主题</th><th align="center">深色主题</th></tr>
  <tr>
    <td align="center" valign="top"><img src="TaskBarWidgets/docs/images/ai-usage-light.png" width="384" alt="浅色 AI 用量卡片：额度条、余额和 12 周活动热力图"></td>
    <td align="center" valign="top"><img src="TaskBarWidgets/docs/images/ai-usage-dark.png" width="384" alt="深色 AI 用量卡片：额度条、余额和 12 周活动热力图"></td>
  </tr>
</table>

两图为原生卡片渲染示例，使用示例数据，不展示桌面玻璃折射背景。

- 在 **设置 → 快捷卡片 → AI 用量** 中启用服务、选择订阅／API 来源、配置凭证或录入手动记录。
- 四项服务默认全部关闭；全部关闭时不会显示卡片、不发起后台轮询，也不会启动 Codex 子进程，设置页仍可正常访问。
- 关闭单项服务会立即取消正在进行的读取并暂停后续采集，同时完整保留已存凭据与手动记录，重新开启后即可直接使用。
- ChatGPT 订阅视图读取本机已登录官方 Codex 客户端的额度与每日 Token 用量，仅代表 Codex 限制，并不涵盖 ChatGPT 的全部功能用量。
- DeepSeek、Gemini 与 Claude 的 API 模式均直接调用各自官方接口；网络请求仅发往固定的官方域名，凭证验证通过后方予保存，并使用当前 Windows 用户凭据加密存储。
- 额度、金额与活动计数分开呈现；对于缺乏官方历史查询接口的订阅服务，界面会明确提示局限性，同时支持手动补录真实活动（手动值始终标注来源）。
- 热力图接入逐格液态玻璃效果：无记录日期使用淡色，确认零值保持透明并带边框，未来日期保持留空；在高对比度模式或液态玻璃不可用时平滑回退为普通渲染。

## 下载与运行

1. 手动安装从 [Releases](https://github.com/NoctisWang528/TaskBarWidget/releases) 下载 **`TaskBarWidgets-<版本>-win-x64-portable.zip`**。
2. 完整解压到一个可写目录，保留 `Media/`、`UI/`、`language/` 和 `licenses/` 等子目录。
3. 先退出旧版或其他占用同一任务栏区域的监测工具，再运行根目录的 `TaskBarWidgets.exe`。完整硬件监测会请求管理员权限。

不带 `-portable` 的 ZIP 供应用内更新和本地推包使用，保留对旧更新器的兼容。手动安装请选择 portable 包；两种包安装后的程序功能相同。

较早版本需要先手动升级到包含更新器的完整发行包，并按[数据迁移说明](TaskBarWidgets/README.md#日用迁移)保留原配置与历史。此后可在“设置 → 关于”检查、下载及安装更新；“自动检查并下载更新”默认开启，修改后立即保存。下载本身不会退出程序；点击“更新并重启”并确认后才会备份、替换当前安装目录中的程序并重启。有保存失败的更改、待验证凭据或尚未完成的天气操作时，先回到设置处理。

准备好的更新仅在原卡片组打开时，于普通卡片右侧增加一张窄提示卡；不会自动打开卡片或发送系统通知。依赖缺失时提供官方下载入口，不自动安装共享运行库。更新失败及恢复入口见[产品更新说明](TaskBarWidgets/README.md#应用更新)。

系统要求：**Windows 11 x64**，并安装以下运行环境：

| 运行环境 | 版本与官方下载 |
| --- | --- |
| .NET Desktop Runtime | **8.0 x64**，建议安装最新安全补丁；[微软下载页](https://dotnet.microsoft.com/zh-cn/download/dotnet/8.0)中选择 **.NET Desktop Runtime → Windows → x64**。普通 .NET Runtime 不包含桌面框架，无需安装开发 SDK。 |
| Windows App Runtime（WinUI 3） | **2.5.1 x64 或兼容的更新 2.x**；[微软下载页](https://learn.microsoft.com/windows/apps/windows-app-sdk/downloads)中选择稳定版 **Installer (x64)**。安装器通常名为 WindowsAppRuntimeInstall-x64.exe。1.x 或旧 2.x 不能代替当前版本。 |
| Microsoft Edge WebView2 Runtime | 通常随 Windows 11 安装；缺失时从[微软下载页](https://developer.microsoft.com/microsoft-edge/webview2/#download)安装 Evergreen Runtime x64。 |

**261018-1408 轻量版 ZIP 约 28.8 MiB**，相对 261018-1213 的约 208.2 MiB 减少约 86.2%。界面语言资源仅保留简体中文和英文。

轻量包使用系统安装的共享 .NET 和 Windows App Runtime，不包含 `Runtime/`。Windows 自带的 .NET Framework 4.x 不能代替 .NET 8 Desktop Runtime。运行库按兼容版本共享，不必每次更新程序都重新安装。

启动前会实际检查 .NET 框架解析和 WinUI 引导；缺失、版本不匹配或加载失败时显示原因、错误代码和下载入口。只在用户点击时打开官方页面，不自动安装或改变系统设置。安装 Windows App Runtime 时请使用运行本程序的同一 Windows 账户，安装完成后重试。仍保留所需 VC/MFC 文件。不要单独运行辅助程序，也不要直接从压缩包启动。

升级到轻量版时，请按[数据迁移说明](TaskBarWidgets/README.md#日用迁移)保留配置、流量历史和媒体数据。程序移到新目录后，可在“设置 → 常规”点击“修复并启用登录启动”，更新计划任务的启动路径。

版本号采用构建时间 **`yymmdd-hhmm`**，时区为 Asia/Taipei。例如 `261016-1705` 表示 2026 年 10 月 16 日 17:05 的构建。Release 提供 ZIP、SHA-256 校验文件和应用更新元数据 `update.json`；不包含开发者配置、流量历史、日志或凭据。

| 操作 | 行为 |
| --- | --- |
| 单击任务栏窗口 | 打开／收起卡片 |
| 右键任务栏窗口 | 打开设置菜单 |
| 鼠标滚轮 | 临时切换监测／媒体模式，下次播放状态或来源变化恢复自动模式 |
| 点击卡片外部、按 Esc | 收起卡片；单纯焦点变化不会收起 |

硬件读数取决于设备和驱动；歌词与在线天气取决于外部服务。发行格式为 x64 ZIP，包内含独立原生更新器，不提供系统级安装程序或数字签名。应用内更新及桌面重启链路仍有[待验收项目](TaskBarWidgets/ACCEPTANCE.md)，配置迁移说明见[产品文档](TaskBarWidgets/README.md)。

## 从源码构建

需要 Visual Studio 2022 C++ Build Tools（MFC、C++/CLI、Windows SDK 和 .NET Framework 4.7.2 targeting pack）及 .NET 8 SDK。构建组件参照 `TaskBarWidgets/.vsconfig`。

```powershell
git clone https://github.com/NoctisWang528/TaskBarWidget.git
cd TaskBarWidget
.\TaskBarWidgets\scripts\build.ps1
```

所有产品代码与依赖声明都在 `TaskBarWidgets/`。仓库不再包含三个完整上游项目，构建不需要它们。本地输出、配置、依赖缓存和只读参考副本均不跟踪。脚本默认不启动应用。

- [界面规范](TaskBarWidgets/docs/界面统一方案.md)
- [进程通信协议](TaskBarWidgets/IPC.md)
- [本地推包更新：入口、命令与排错](TaskBarWidgets/docs/更新协议.md#本地调试包推送默认关闭)
- [开发规范](AGENTS.md)

## 许可证

NoctisWang528 有权授权的原创部分采用 [MITNC-1.0](LICENSE)，许可范围见 [NOTICE](NOTICE)。TrafficMonitor 及其衍生部分继续适用 [Anti 996](TaskBarWidgets/licenses/Anti-996.txt)。第三方组件继续适用各自许可证，不因整合而变更；完整来源与授权文本见 [THIRD-PARTY-NOTICES.md](TaskBarWidgets/THIRD-PARTY-NOTICES.md)。图标通过 ChatGPT 图像生成工具制作，提示词与资产说明见 [assets/README.md](TaskBarWidgets/assets/README.md)。

## 致谢与代码来源

**本项目使用了 TrafficMonitor、TaskbarLyrics、AF-Media-Bar 这三个项目的部分代码。**

- [TrafficMonitor](https://github.com/zhongyang219/TrafficMonitor)：任务栏窗口、系统／硬件监测及可定制布局。
- [TaskbarLyrics](https://github.com/ANYNC/TaskbarLyrics)：歌词获取、解析与呈现，以及媒体会话功能。
- [AF-Media-Bar](https://github.com/Fervent-Tempo/AF-Media-Bar)：音频设备切换相关实现。

同时感谢内置电池、功耗、天气模块及其他依赖的作者；流量热力图的视觉与相对峰值分级参考了 [token-monitor](https://github.com/Javis603/token-monitor)。保留原作者署名与许可证。本项目是独立整合项目，不代表上游作者提供维护或背书。
