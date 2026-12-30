<p align="center"><img src="TaskBarWidgets/assets/app-icon.png" width="88" alt=""></p>

# TaskBarWidgets

**English** · [简体中文](README.zh-CN.md) · [Latest release](https://github.com/NoctisWang528/TaskBarWidget/releases/latest) · [Device list](TaskBarWidgets/docs/peripheral-compatibility.csv)

TaskBarWidgets puts live system stats, battery levels and synced lyrics on the **Windows 11 taskbar**. Click the widget to check a forecast, switch audio devices or see how much data you used on a particular day. When playback stops, the taskbar returns to your monitoring layout.

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="TaskBarWidgets/docs/images/traffic-calendar-dark.png">
    <img src="TaskBarWidgets/docs/images/traffic-calendar-light.png" width="48%" alt="Fourteen weeks of traffic with one day selected">
  </picture>
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="TaskBarWidgets/docs/images/peripheral-detailed-dark.png">
    <img src="TaskBarWidgets/docs/images/peripheral-detailed.png" width="48%" alt="Device list with earbud levels, charging and the time of the last reading">
  </picture>
</p>

*The examples use synthetic readings rendered by the app. This page describes the source tree. Check the [release notes](https://github.com/NoctisWang528/TaskBarWidget/releases) for the features in a particular download.*

<a name="下载与运行"></a>

## Get started

1. Download **`TaskBarWidgets-<version>-win-x64-portable.zip`** from [Releases](https://github.com/NoctisWang528/TaskBarWidget/releases/latest). The ZIP without `-portable` is for the built-in updater.
2. Extract the entire archive into a writable folder. Keep `Media`, `UI`, `language` and `licenses` alongside the executable.
3. Close any previous copy, then run **`TaskBarWidgets.exe`**. The main executable requires administrator access. Windows may show a User Account Control prompt. Right-click the widget to open Settings (设置).

Use 64-bit Windows 11. The app checks shared runtimes at startup and offers Microsoft download links when needed.

| Component | What to install |
| --- | --- |
| [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/en-us/download/dotnet/8.0) | Windows x64, including the desktop framework |
| [Windows App Runtime](https://learn.microsoft.com/windows/apps/windows-app-sdk/downloads) | x64 version 2.5.1 or a compatible newer 2.x version for the same Windows account |

Taskbar graphics, lyrics and cards render natively. No separate WebView2 installation is required.

## Make the taskbar yours

Drag network speeds, CPU, memory, GPU, temperature, power, weather and battery modules into one or two rows. Select a module to edit its label and appearance. Two-row layouts line up by column. Sensor availability depends on your hardware and drivers.

<p align="center"><img src="TaskBarWidgets/docs/images/status-ring-styles.png" width="680" alt="Status rings in light and dark themes showing system load, battery, headphones, Wi-Fi and input language"></p>

**Status rings** are optional. In Settings (设置) → Status rings (状态环), configure the outer arcs, center, bottom indicator and click actions separately. A ring spans both rows, shrinks for a single row and moves above the metrics on a vertical taskbar. Save up to 20 rings. You can import compatible ring layouts from [Status Trio](https://github.com/lingyired/status-trio). Check for device identifiers and image thumbnails before sharing an exported layout.

| Gesture | Action |
| --- | --- |
| Click the widget | Show or hide the card group |
| Right-click | Open the settings menu. Ctrl + right-click keeps the menu available on a customized ring |
| Scroll on the taskbar | Temporarily switch between system stats and media |
| Double-click | Optionally open Task Manager, Run or an app you choose |
| Esc or a click outside the cards | Dismiss the group |

## Check a battery

Add **Peripheral battery (外设电量)** to the taskbar once for each source you want to see. Choose the device and label in the side panel. In Quick cards (快捷卡片) → Peripheral battery (外设电量), select which devices appear on the card, reorder them and switch between compact and detailed views.

If the detected icon looks wrong, open the device’s **⋯ → 更换图标** menu. Choose a different icon or return to **自动识别**. This changes how the device looks in settings, cards and the status ring. Pairing and battery detection stay the same.

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="TaskBarWidgets/docs/images/peripheral-compact-dark.png">
    <img src="TaskBarWidgets/docs/images/peripheral-compact.png" width="52%" align="middle" alt="Compact battery card showing separate arcs for earbuds and the case">
  </picture>
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="TaskBarWidgets/docs/images/peripheral-icons-dark.png">
    <img src="TaskBarWidgets/docs/images/peripheral-icons-light.png" width="39%" align="middle" alt="The device menu offers automatic detection and twelve icon choices">
  </picture>
</p>

The app uses Windows battery properties, Bluetooth LE Battery Service, standard HID reports, supported receivers and game controllers. Windows and vendor reports are matched by device evidence. A shared name or receiver ID alone cannot prove that two readings belong together.

- **`—`** means no reading. **`0%`** is a reported zero. **`≈`** marks a coarse or estimated value. Sleeping devices retain their last reading and time.
- Earbuds can report left, right and case levels separately. Supported AirPods and Beats can use optional proximity estimates when the system has no battery reading. Nearby devices of the same model can make the estimate ambiguous.
- HeadsetControl and vendor integrations are opt-in. The app does not install a vendor driver. A device may need a particular connection, firmware or report layout.

[Search the CSV](TaskBarWidgets/docs/peripheral-compatibility.csv) · [JSON inventory](TaskBarWidgets/docs/peripheral-compatibility.json) · [How support is verified](TaskBarWidgets/docs/外设电量.md) · [Source references](TaskBarWidgets/scripts/data/README.md)

The inventory counts protocol records. One product may have several records, and a receiver can serve multiple products. Only entries with evidence describe hardware observations. Select **查询兼容性** in the peripheral settings to open the bundled offline index in your browser. It accepts model names, protocol names and Windows identifiers such as `HID\VID_3151&PID_402D`.

### Clean up duplicate devices

A keyboard can appear under different IDs after switching between USB and a wireless receiver. **Device history (历史设备)** collects records after seven days offline, or sooner when a current device has the same name and type. Reconnecting brings a device back to the main list. Offline rows show the last battery level and time, with the old charging indicator hidden.

1. Open **Quick cards → Peripheral battery**. On the device you want to keep, choose **⋯ → 合并旧记录…** (Merge old records).
2. Check the connection, date and short ID. Select only the old records that belong to this device. A matching name is a suggestion. You can also start from a disconnected row with **合并至…** (Merge into).
3. Confirm the merge to move the old bindings to the retained device. Its existing preferences take priority. **A merge cannot be undone.**

To clear a disconnected record and its preferences, use **⋯ → 忘记…** (Forget). Unpin it from the taskbar and any active status ring first. Windows pairing stays intact, so the device can be discovered again. [View the history section](TaskBarWidgets/docs/images/peripheral-history.png).

**Missing a device?** Wake it, check whether it is using Bluetooth, a receiver or a cable, then choose **刷新设备**. If it is still missing, **设备支持与诊断 → 导出诊断** saves a local JSON report. Review it before sharing and include the model and connection type. The app does not upload the report.

## Quick cards

Arrange seven cards in one or two columns. Drag a card, use its menu or press Alt + arrow keys to reorder it. In Settings, choose Mica, Liquid Glass or a solid background, then adjust animation speed and frame rate. Liquid Glass has separate controls for blur, material strength and opacity. Set blur to zero to keep the background sharp while retaining refraction and corner highlights. Resident mode keeps the cards ready. On-demand mode releases hidden card windows and graphics resources after ten minutes. Both modes stop desktop capture as soon as the cards close and release the glass capture buffers after 30 seconds.

| Card | What you can do |
| --- | --- |
| Traffic | See 14 weeks at once and scroll one week per wheel notch. Pick a date to see that day's upload and download total. Use Today to jump back |
| Weather | Switch between hourly and daily forecasts, check air quality, sunrise, sunset and alerts when available |
| Media | Follow lyrics from QQ Music and NetEase Cloud Music, choose a media session, control playback and seek where supported |
| Audio devices | Switch input and output, adjust each volume and mute independently. Switching also sets the default communications device |
| Peripheral battery | Compare devices, see charging state and distinguish current readings from history |
| Display control | Adjust brightness, link multiple monitors and switch profiles. Available options such as input source, rotation and refresh rate depend on your hardware and display configuration. |
| AI usage | Opt into ChatGPT, DeepSeek, Gemini or Claude. View quotas, balances and 12 weeks of activity. Subscription, API and manual records stay separate |

Browser and Douyin sessions show track information and controls without looking up lyrics. For audio visualization, choose a spectrum preset and review the system audio permission in Settings. AI services are off by default. Lyrics, forecasts and online usage reports depend on their providers. Settings save automatically. If the app cannot save a change, keep the window open and review the error.

<details>
<summary>Preview the device settings</summary>

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="TaskBarWidgets/docs/images/peripheral-settings-dark.png">
    <img src="TaskBarWidgets/docs/images/peripheral-settings-light.png" width="880" alt="Reordering and showing devices in Settings">
  </picture>
</p>

</details>

## Updates and existing installations

Settings (设置) → About (关于) checks stable GitHub releases. Automatic checks and downloads are on by default. A ready update appears beside the cards when you open them. **Installation and restart require confirmation.** For an older installation, preserve your configuration, network history and media data using the [migration guide](TaskBarWidgets/README.md#日用迁移). If you move the folder, repair sign-in startup in Settings (设置) → General (常规).

Build numbers use `yymmdd-hhmm` in Asia/Taipei. Releases include SHA-256 checksums and `update.json`. The portable download is unsigned. See the [update protocol](TaskBarWidgets/docs/更新协议.md) and [acceptance notes](TaskBarWidgets/ACCEPTANCE.md).

## Build and verify

Use PowerShell 7, Visual Studio 2022 Build Tools with v143, MFC, C++/CLI, the Windows SDK and .NET Framework 4.7.2 targeting pack, plus the .NET 8 SDK and Python 3.10 or newer. See [.vsconfig](TaskBarWidgets/.vsconfig) and the [developer guide](TaskBarWidgets/README.md#构建).

```powershell
git clone https://github.com/NoctisWang528/TaskBarWidget.git
Set-Location TaskBarWidget/TaskBarWidgets
./scripts/build.ps1 -Configuration Release -Component All
./scripts/verify.ps1 -Configuration Release
```

The build creates a new output directory without launching the application. All required project sources are in `TaskBarWidgets/`. For an offline device lookup, run the following command from that directory and open `artifacts/peripherals/peripheral-compatibility.html`.

```powershell
python -B scripts/export-peripheral-browser.py
```

[Architecture map](TaskBarWidgets/docs/架构地图.md) · [IPC contracts](TaskBarWidgets/IPC.md) · [UI guidelines](TaskBarWidgets/docs/界面统一方案.md) · [Development guidelines](AGENTS.md)

## Credits and licensing

TaskBarWidgets incorporates parts of [TrafficMonitor](https://github.com/zhongyang219/TrafficMonitor) for taskbar layout and monitoring, [TaskbarLyrics](https://github.com/ANYNC/TaskbarLyrics) for lyrics and media sessions, and [AF-Media-Bar](https://github.com/Fervent-Tempo/AF-Media-Bar) for audio device switching. [VigilWatt](https://github.com/evren-oct/vigil-watt) contributes peripheral protocols. The heatmap draws on [token-monitor](https://github.com/Javis603/token-monitor). Device symbols include adapted [Solar Bold artwork by 480 Design](https://www.figma.com/community/file/1166831539721848736) under [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/). This project is independently maintained.

Original material that NoctisWang528 can license is available under [MIT + NO CLAUDE, MITNC-1.0](LICENSE). This is a source-available license with a recipient restriction. Section 2 defines the exclusion and the provision for independent users. TrafficMonitor and its derivatives retain the [Anti 996 License](TaskBarWidgets/licenses/Anti-996.txt). Earlier releases and other contributors' and third parties' rights remain governed by their applicable licenses. Read the [scope notice](NOTICE) and [third-party notices](TaskBarWidgets/THIRD-PARTY-NOTICES.md).
