"""Collect reviewed VigilWatt plugin conditions and exact admitted identities."""
import hashlib
import json
from pathlib import Path
import re
import xml.etree.ElementTree as ET


_VIGIL = Path("Dependencies/VigilWatt")
_CORE = "src/VigilWatt.Core/"
_PENDING = "协议已实现，待 TaskBarWidgets 实机验收。"
_RAZER_V4 = "V4 经典协议：Usage 0x000C/0x0001、MI_03、Feature 91 字节；要求回显、事务号与 XOR 校验通过，充电状态可能未知。"

# Keyed by registry class. Each rule is followed by its reviewed (VID:PID, name, limit)
# rows only. Shared IDs are intentional. Rapoo profiles belong to the host generator.
_REVIEWED = {
    "LogitechPlugin": (
        "罗技：Centurion 仅认 046D:0AF7、Usage 0xFFA0/0x0001、64 字节双向；"
        "HID++ 另认 046D 的 0xFF43/0xFF00 厂商接口，须 Ping、槽位及 0x0003 "
        "目标身份，读取 0x1004 前还须能力位 1，嵌入目录只作曲线，不扩大准入。",
        ("046D:0AF7", "Logitech PRO X 2 LIGHTSPEED",
         "Centurion 通道：Usage 0xFFA0/0x0001、64 字节双向；固定只读电量请求并严格校验 0x04 回包。"),
    ),
    "RazerPlugin": (
        "雷蛇：1532 的 00E2/00E3/00E5/00E6 须 Usage 0x000C/0x0001、MI_03、"
        "Feature 91 字节；00DF 须 Usage 0x0001/0x0002、MI_00 及 90B 专属会话，"
        "两者均要求严格回显校验。",
        ("1532:00E2", "Razer Basilisk V4 Pro", _RAZER_V4),
        ("1532:00E3", "Razer Basilisk V4 Pro（接收器）", _RAZER_V4),
        ("1532:00E5", "Razer Viper V4 Pro", _RAZER_V4),
        ("1532:00E6", "Razer Viper V4 Pro（接收器）", _RAZER_V4),
        ("1532:00DF", "Razer Viper V3 Pro SE",
         "V3 SE 专属 90B 会话：Usage 0x0001/0x0002、MI_00、Feature 91 字节；不得回落 V4 协议，要求严格回包与 XOR 校验。"),
    ),
    "RazerKrakenPlugin": (
        "雷蛇耳机：1532:056C、Usage 0xFF14/0x0001、report 0x02、输入输出 64 字节；"
        "按轮交替查询电量与充电，并严格校验回包校验和。",
        ("1532:056C", "Razer Kraken V4（接收器）",
         "Kraken V4 通道：Usage 0xFF14/0x0001、report 0x02、64 字节双向；电量与充电分命令按轮交替，严格校验校验和。"),
    ),
    "HautePlugin": (
        "Haute42：054C:0CE6 的 USB 非蓝牙 0x0001/0x0005 集合，Feature≥14；"
        "须 F8 固件帧以“Haute42 ”开头后再读取 F9 状态。",
        ("054C:0CE6", "Haute42 Adapter 4DS（DualSense 模式）",
         "USB 非蓝牙 DualSense 集合：Usage 0x0001/0x0005、Feature≥14；须 F8 固件帧以 Haute42 开头并读取 F9 状态，共享 054C:0CE6。"),
    ),
    "DualSensePlugin": (
        "索尼 DualSense：054C:0CE6 经典蓝牙路径、Usage 0x0001/0x0005、78 字节输入；"
        "report 0x31 的 CRC 与档位范围通过后被动读数。",
        ("054C:0CE6", "索尼 DualSense（蓝牙）",
         "仅经典蓝牙路径：Usage 0x0001/0x0005、78 字节输入、report 0x31；CRC 与档位范围通过后按 10% 档估算，零写入。"),
    ),
    "InzoneH9Plugin": (
        "索尼 INZONE：054C:0FA8、Usage 0xFF04、输出 64 字节；"
        "经 SET_REPORT report 0x02 查询并校验 0x14/0x04 电量应答。",
        ("054C:0FA8", "索尼 INZONE H9 II（接收器）",
         "接收器模式：Usage 0xFF04、输出 64 字节、report 0x02；须经 SET_REPORT 查询并匹配 0x14/0x04 应答与来源标志。"),
    ),
    "AjazzPlugin": (
        "黑爵：3151:4011、Usage 0xFFFF/0x0002、Feature 65 字节；"
        "仅发 F7 电量状态查询，解析前校验帧范围与在线位。",
        ("3151:4011", "黑爵 AK870",
         "仅使用 F7 电量状态查询：Usage 0xFFFF/0x0002、Feature 65 字节；校验电量范围与在线位，不复用配置命令。"),
    ),
    "AkgPlugin": (
        "AKG：0ECB:20D9、Usage 0xFF13/0x0001、MI_03&Col02、输入输出 62 字节、"
        "Feature 0、输出 report 0x06；须空闲态、ACK 与 0x5D 电量帧。",
        ("0ECB:20D9", "AKG N9 Hybrid（接收器）",
         "接收器通道：Usage 0xFF13/0x0001、MI_03&Col02、62 字节双向、Feature 0、输出 report 0x06；须 ACK 与分段电量帧，充电状态未知。"),
    ),
    "AsusPlugin": (
        "华硕：键盘侧须 0B05:1ACE、0xFF00/0x0001、64 字节双向、report 0x02、"
        "MI_02&Col02，并经同物理接收器确认 1AAE/1AAF/1AB0 配对；"
        "耳机侧须 0B05:1AFA、0xFF00/0x0001、report 0xCC、64 字节双向。",
        ("0B05:1AFA", "华硕 ROG DELTA II",
         "耳机通道：Usage 0xFF00/0x0001、report 0xCC、64 字节双向；0x07 读电量且 0xFE 视作未就绪，0x08 充电缺失时仅丢充电位。"),
        ("0B05:1ACE", "华硕 ROG Strix Scope II 96 Wireless（ROG Omni 接收器）",
         "ROG Omni 接收器：须 MI_02&Col02、0xFF00/0x0001、64 字节双向、report 0x02，并确认配对的 1AAE/1AAF/1AB0 子键盘身份。"),
    ),
    "AtkPlugin": (
        "ATK/VXE：373B、Usage 0xFF02 且可承载 17 字节帧，已登记接收器及 10C7 须"
        "精确 17/17，校验 0x08/0x04 电量应答；VIA 键盘为 373B、0xFF60、"
        "双向等长且 report 0 或缺省。",
        ("373B:101A", "ATK 1K receiver",
         "只认 FF02 接收器的 17 字节双向接口。不能从接收器型号推断配对鼠标。"),
        ("373B:101B", "ATK Mouse 8K Dongle",
         "只认 FF02 接收器的 17 字节双向接口。不能从接收器型号推断配对鼠标。"),
        ("373B:1303", "ATK Wireless mouse 8K dongle-M",
         "只认 FF02 接收器的 17 字节双向接口。不能从接收器型号推断配对鼠标。"),
        ("373B:1293", "ATK A9 Air+（有线本体）",
         "只认 FF02 可收发 17 字节帧的产品端点。不能仅按配套型号与接收器合并。"),
        ("373B:11D9", "ATK F1 Ultimate 2.0（2.4G 接收器）",
         "已登记接收器：Usage 0xFF02、接口恰 17/17；发送 0x08/0x04 查询并验证校验和、电量与充电位。"),
        ("373B:11E4", "ATK F1 Ultimate 2.0（有线本体）",
         "有线本体亦按严格 17/17 认领：Usage 0xFF02；发送 0x08/0x04 查询并校验电量应答。"),
        ("373B:1278", "ATK A9 Air 大师版+（GEM 8K 接收器）",
         "已登记接收器：Usage 0xFF02、接口恰 17/17；发送 0x08/0x04 查询并校验电量与充电位。"),
        ("373B:10C9", "VXE R1 Nearlink（2.4G 接收器）",
         "已登记接收器：Usage 0xFF02、接口恰 17/17；发送 0x08/0x04 查询并严格校验电量应答。"),
        ("373B:10C7", "VXE R1 Nearlink（有线本体）",
         "已登记本体：Usage 0xFF02、接口恰 17/17，以排除同页 20 字节干扰集合；发送 0x08/0x04 查询并严格校验电量应答。"),
    ),
    "AulaG9Plugin": (
        "狼蛛 G9：38A6:0030、Usage 0xFFAB、输入≥9；纯被动识别 "
        "AB 47 4D 0x86 状态帧并读取电量与充电位，零写入。",
        ("38A6:0030", "狼蛛 G9 耳机",
         "耳机通道：Usage 0xFFAB、输入≥9；纯被动识别 AB 47 4D 0x86 状态帧，旧固件电量位 0 可表示无读数，零写入。"),
    ),
    "AulaPlugin": (
        "狼蛛：372E:106C 须 0xFF60/0x0061、20 字节双向、report 0x09，并通过 8K "
        "分片与 UUID 校验；38A6:28FD 须 0xFFA8、输入≥11/输出≥3，以 0x81 回包读值；"
        "3554:FA09 为 20 字节 0xFF02/0x0002 会话，收到 ACK 时型号须为 0x0158。",
        ("3554:FA09", "AULA 狼蛛 F99 Pro",
         "与迈从/凌豹共用接收器号：须 0xFF02/0x0002、20 字节双向；收到 ACK 时型号须为 0x0158，否则让出，电量解析含充电位。"),
        ("38A6:28FD", "狼蛛 L9 Ultra",
         "接收器通道：Usage 0xFFA8、输出≥3、输入≥11；发送 0x81 状态查询并解析 0x0A 回包的电量与充电位。"),
        ("372E:106C", "AULA HERO 68 Air",
         "键盘通道：Usage 0xFF60/0x0061、20 字节双向、report 0x09；须 8K 分片握手与 UUID 确认，再解析 0x87 电量帧。"),
    ),
    "BetopPlugin": (
        "北通：VID 20BC/20DD，且 UsagePage 或 Usage 为 0xFF00/0x00FF；"
        "广播页先被动监听，否则发 0x15 查询并解析状态或未连接占位帧。",
    ),
    "CherryPlugin": (
        "樱桃：VID 046A、UsagePage 或 Usage 为 0xFF1C、输入输出均 64 字节；"
        "读取设备信息块 0x1D 与电量块 0x1A，并校验帧 ID 与块号。",
    ),
    "DarkrimPlugin": (
        "寸渊影弑：官方客户端未运行时，3654:6901、Usage 0xFF02，"
        "Usage 0x0002 或输入≥32；发送 0x10 查询并校验 0x11 电量/链路通知与 CRC。",
        ("3654:6901", "寸渊影弑 SHADOW",
         "耳机通道：Usage 0xFF02（0x0002 或输入≥32）；官方客户端运行时让位，否则发 0x10 查询并校验 0x11 电量/链路帧与 CRC。"),
    ),
    "DeluxPlugin": (
        "多彩：1D57:FA65、Usage 0x000A/0x0000、输入≥5、输出与 Feature 均为 0；"
        "纯被动解析 0x03/0x30 0x40 状态帧，零写入。",
        ("1D57:FA65", "DELUX M900 Pro",
         "鼠标被动通道：Usage 0x000A/0x0000、输入≥5、输出与 Feature 为 0、零写入；仅解析 0x03/0x30 0x40 状态并处理充电后稳定期。"),
    ),
    "EweadnPlugin": (
        "前行者：键盘 0C45:FEFE、0xFF60/0x0061、输出 33 字节，发 0x20 0x01 查询；"
        "鼠标 372E:1026、0xFF00/0x0001，须 Feature≥64 并以 Feature 0x03 走 "
        "0x50/0x4F/0x81 邮箱查询。",
        ("0C45:FEFE", "前行者 X87",
         "键盘通道：Usage 0xFF60/0x0061、输出 33 字节；发 0x20 0x01 查询，校验和与电量范围通过后采信，充电态由收尾规则判定。"),
        ("372E:1026", "前行者 S9 / S9 Pro",
         "鼠标通道：Usage 0xFF00/0x0001，须 Feature≥64；经 Feature 0x03 走 0x50/0x4F/0x81 邮箱查询并校验电量与充电位。"),
    ),
    "GameSirPlugin": (
        "盖世小鸡：仅按 VID 3537 与 UsagePage 0xFFF0 认领，不限定 PID；"
        "发 0x0F 0xF2 0x00 心跳后解析 0x12 状态帧的电量与充电位。",
    ),
    "GanssPlugin": (
        "高斯/狼蛛：05AC:024F、0xFF60/0x0061、输入输出恰 33 字节、report 0，"
        "且路径含 MI_03 或产品串含 GANSS/GS3104/F108；校验 0x20 0x01 电量帧。",
        ("05AC:024F", "GANSS GS3104T-Pro",
         "共享键盘通道：0xFF60/0x0061、33 字节精确双向、report 0；须路径 MI_03 或产品串命中 GANSS/GS3104，并校验 0x20 0x01 电量帧。"),
        ("05AC:024F", "狼蛛 F108 Pro",
         "与 GANSS 共用 05AC:024F 和同一通道；靠产品串含 F108 区分，接口与校验同上，不能只凭 VID/PID 判型。"),
    ),
    "HecatePlugin": (
        "漫步者电竞：35BB:D00B、Usage 0xFF1C/0x0092、输入输出≥64；"
        "可被动听 0x04 状态帧，按开关发 0x04 查询，并校验电量与充电字段。",
        ("35BB:D00B", "HECATE G5M Pro",
         "鼠标通道：Usage 0xFF1C/0x0092、64 字节双向；可被动听 0x04 状态帧，授权后发 0x04 查询，并校验电量与充电字段。"),
    ),
    "HecateWirelessPlugin": (
        "漫步者电竞：35BB:D3FB、Usage 0xFF02、17 字节双向；"
        "先 STATUS 判在线，再 POWER 读电量、充电位与电压，并严格校验帧尾。",
        ("35BB:D3FB", "HECATE G3M Pro 升级版",
         "接收器鼠标通道：Usage 0xFF02、17 字节精确双向；先 STATUS 判在线，再 POWER 取电量、充电位与电压，并严格校验帧尾。"),
    ),
    "HyperXPlugin": (
        "HyperX：03F0:0AC1、Usage 0xFF90；纯被动监听 FF90 心跳、FB 事件与 "
        "0x51 上电状态，零写入。",
        ("03F0:0AC1", "HyperX Cloud Flight 2",
         "状态流通道：Usage 0xFF90；纯被动解析 FF90 心跳、FB 事件与 0x51 上电电量帧，零写入，充电事件与电量分别处理。"),
    ),
    "InphicPlugin": (
        "英菲克：1D57:FA65、Usage 0xFF00/0x0001、输出 report 0x03、输入≥5；"
        "纯被动解析 0x03/0x76 0x41 状态帧，零写入。",
        ("1D57:FA65", "英菲克 ZHEN",
         "鼠标被动通道：Usage 0xFF00/0x0001、输出 report 0x03、输入≥5、零写入；仅解析 0x03/0x76 0x41 状态帧，与多彩同号但通道不同。"),
    ),
    "LingbaoPlugin": (
        "凌豹：M5PRO Max 须 3151:402D、0xFFFF/0x0002、Feature≥65 并读 F7 状态，排除 AJAZZ 2.4G 8K；"
        "K98 须 3554:FA09、0xFF02/0x0002、输入输出≥20，确认会话 ACK 型号 0x0212 "
        "后再收 0A 电量。",
        ("3151:402D", "凌豹 M5PRO Max",
         "与黑爵共用硬件号，排除产品串 AJAZZ 2.4G 8K。Usage 0xFFFF/0x0002、Feature≥65。F7 状态应答确认电量和充电。"),
        ("3554:FA09", "凌豹 K98",
         "与 AULA 共用接收器号：须 0xFF02/0x0002、20 字节双向；先确认 ACK 型号码 0x0212，再解析 0A 电量推送。"),
    ),
    "MchoseA5Plugin": (
        "迈从 A5：3837:100C、0xFF01/0x0001、Feature≥21；经反码 Feature 0x11 "
        "查询，回包本体 VID/PID 须为 41E4:1101 或 1102。",
        ("3837:100C", "迈从 A5 V2 Ultra（2.4G 接收器）",
         "接收器 Feature 通道：Usage 0xFF01/0x0001、Feature≥21；反码 report 0x11 查询，回包含本体 41E4:1101/1102 才采信。"),
    ),
    "MchosePlugin": (
        "迈从：V9 Pro 与 X9 分别精确匹配 VID/PID，且须 MI_00&Col05、0xFF90/1、"
        "64 字节、Feature 0、report 0x55；K7 3837:1018 与 G3 V2 3837:4245 "
        "按完整接口指纹分流；其余 3837/41E4 厂商接口按 20 或 ≥60 字节分流，"
        "共用 3554:FA09 须 ACK 命中迈从型号表。",
        ("3837:1018", "迈从 K7 V2 Ultra+（接收器）",
         "接收器命令通道：Usage 0xFF01/0x0001、输入输出≥64；0x4D/0x01 帧发 0x0900 查询并接收 0x0600 事件，校验长度与电量。"),
        ("3837:4245", "迈从 G3 V2（接收器）",
         "接收器命令通道：Usage 0xFF01/0x0010、输入输出≥65；发 55 30 A5 0B 2E 01 01 01 查询，仅采信 AA 30 与合理电量。"),
        ("291D:385D", "迈从 V9 Pro（耳机）",
         "耳机通道：MI_00&Col05、Usage 0xFF90/0x0001、64 字节双向、Feature 0、report 0x55；解析 55 65 01 应答，充电语义未知。"),
        ("3837:6045", "迈从 X9（耳机）",
         "耳机通道：MI_00&Col05、Usage 0xFF90/0x0001、64 字节双向、Feature 0、report 0x55；按状态字节映射放电/充电/满电，未知值不推断。"),
    ),
    "MojhonPlugin": (
        "墨将：VID E2B7、UsagePage 或 Usage 为 0xFFAB、输入输出 65 字节；"
        "读取寄存器 0x04 电量与可选 0xE2 型号标识，充电仅映射 0x00/0x01。",
    ),
    "PulsarPlugin": (
        "派世：VID 3554、UsagePage 或 Usage 为 0xFF02、输入输出 17 字节；"
        "先 STATUS 确认在线，再从 report 0x08 的 POWER 应答读电量、充电与电压。",
    ),
    "RapooPlugin": (
        "雷柏：须 RapooReports.Match 对 24AE、PID/旧 VT 19 字节通道、"
        "Usage 与长度返回配置；仅被动读取输入帧，零写入。",
    ),
    "ThunderobotPlugin": (
        "雷神：369B:0234、Usage 0xFFA0/0x0002、输出 report 0xA0、输入输出 64；"
        "发 0xA0 0x02 查询并校验 0xA1 与 0x0225 电量字段。",
        ("369B:0234", "雷神 ML903 NearLink Se",
         "鼠标厂商通道：Usage 0xFFA0/0x0002、输入输出 64、输出 report 0xA0；发 0xA0 0x02 查询并解析 0xA1 与 0x0225 电量字段。"),
    ),
    "VgnPlugin": (
        "VGN：F1 V5 为 391D:1A23/1026、0xFFC1/1、64 字节双向；"
        "F2 大师+ 为 3554:FB56/FB57、0xFF02/2、恰 17 字节双向；"
        "V98 Pro 为 320F:5088、0xFF1C/0x0092、输出≥17，均校验各自命令应答。",
        ("391D:1A23", "VGN 蜻蜓 F1 V5 Turbo+（2.4G 接收器）",
         "F1 V5 无线：Usage 0xFFC1/0x0001、64 字节双向；配置帧 0x06 读电量与充电位，接受驱动/0xB3/0xB5 report。"),
        ("391D:1026", "VGN 蜻蜓 F1 V5 Turbo+（有线）",
         "F1 V5 有线：同 0xFFC1/0x0001 与 64 字节判据；有线状态带充电位，同序列号时跳过无线端以防重复设备行。"),
        ("3554:FB56", "VGN 蜻蜓 F2 大师+（2.4G 接收器）",
         "F2 大师+ 接收器：Usage 0xFF02/0x0002、恰 17 字节双向；report 0x08 查询电量，校验命令回显、成功位与尾校验。"),
        ("3554:FB57", "VGN 蜻蜓 F2 大师/大师+（有线同族）",
         "同族有线 PID：严格 17/17 判据；与 FB56 同序列号时保留本端读取充电位。源码注明本机未单独复测。"),
        ("320F:5088", "VGN V98 Pro（接收器）",
         "键盘通道：Usage 0xFF1C/0x0092、输出≥17；发 7 字节 0x1A 查询并解析 report 0x04 回包的电量与充电位。"),
    ),
}


def _checked_source(path, expected):
    data = path.read_bytes()
    if hashlib.sha256(data).hexdigest() != expected:
        raise ValueError(f"VigilWatt source differs from manifest: {path}")
    return data.decode("utf-8-sig")


def _identity_pairs(sources):
    """Corroborate the reviewed pairs, never grant support from a numeric literal."""
    result, vendors, products = set(), set(), set()
    for code in sources:
        # The pinned codecs declare VID/PID constants together, compare both
        # fields in a predicate, or use a product table under one vendor.
        vendor = None
        for name, value in re.findall(r"\b(\w*(?:VID|VENDORID|PID|PRODUCTID)\w*)\s*={1,2}\s*0X([A-F0-9]{4})\b", code):
            if "PID" in name or "PRODUCTID" in name:
                products.add(value)
                if vendor:
                    result.add(f"{vendor}:{value}")
            else:
                vendor = value
                vendors.add(vendor)
        products.update(re.findall(r"\[0X([0-9A-F]{4})\]\s*=\s*NEW", code))
        products.update(re.findall(r"PRODUCTIDS\s*=\s*\[0X([0-9A-F]{4})", code))
    # Some codecs refer to a sibling's vendor constant (e.g. Hecate).
    if len(vendors) == 1:
        result.update(f"{next(iter(vendors))}:{pid}" for pid in products)
    return result


def _plugin_sources(root, inventory):
    """Mirror the host's two plugin globs, checking substitutions against the pinned inventory."""
    project = ET.parse(root / "PeripheralHost/TaskBarWidgets.PeripheralHost.csproj")
    upstream = "$(VigilRoot)/upstream/" + _CORE
    plugins = project.find(f".//Compile[@Include='{upstream}Plugins/**/*.cs']")
    adapted = project.find(".//Compile[@Include='$(VigilRoot)/Adapted/**/*.cs']")
    if plugins is None or adapted is None or adapted.get("Exclude"):
        raise ValueError("Review changed VigilWatt compile globs")

    replacements = {key: item for key, item in inventory["adapted"].items()
                    if key.startswith("Plugins/")}
    if set(plugins.get("Exclude", "").split(";")) != {upstream + key for key in replacements}:
        raise ValueError("Host plugin exclusions differ from VigilWatt adaptations")

    sources = {}
    families = {}
    for original, digest in inventory["files"].items():
        if not original.startswith(_CORE + "Plugins/") or not original.endswith(".cs"):
            continue
        relative = original.removeprefix(_CORE)
        path = _VIGIL / "upstream" / original
        if relative in replacements:
            replacement = replacements[relative]
            if replacement["source"] != original:
                raise ValueError(f"Incorrect VigilWatt adaptation: {relative}")
            path = _VIGIL / "Adapted" / relative
            digest = replacement["sha256"]
        code = _checked_source(root / path, digest)
        sources[relative] = path.as_posix()
        # A family can share constants across plugins and codecs (e.g. HecateVid).
        # Literals corroborate reviewed rows only. They never add devices.
        family = relative.rsplit("/", 1)[0]
        code = re.sub(r"//[^\n]*|/\*.*?\*/", "", code, flags=re.S)
        families.setdefault(family, []).append(code.upper())
    return sources, {key: _identity_pairs(items) for key, items in families.items()}


def collect_vigil(root):
    """Return (rules, entries) in registry order and stable device order respectively."""
    root = Path(root)
    vigil = root / _VIGIL
    manifest = json.loads((vigil / "admitted-plugins.json").read_text(encoding="utf-8-sig"))
    inventory = json.loads((vigil / "source-manifest.json").read_text(encoding="utf-8-sig"))
    if manifest["commit"] != inventory["commit"]:
        raise ValueError("VigilWatt admission and source revisions differ")
    registry = _checked_source(root / "PeripheralHost/PluginRegistry.cs", manifest["registrySha256"])
    types = re.findall(r"^\s*new (VigilWatt\.Core\.Plugins\.\w+\.\w+)\(\),", registry, re.M)
    admitted = manifest["plugins"]
    if types != [item["type"] for item in admitted]:
        raise ValueError("VigilWatt admission differs from the host registry")
    classes = [plugin.rsplit(".", 1)[1] for plugin in types]
    if len(classes) != len(_REVIEWED) or set(classes) != set(_REVIEWED):
        raise ValueError("Reviewed conditions do not match the admitted plugins")

    sources, pairs = _plugin_sources(root, inventory)
    published = {}
    rules = []
    entries = []
    seen = set()
    for item, cls in zip(admitted, classes):
        plugin = item["type"]
        relative = item["source"]
        expected = plugin.removeprefix("VigilWatt.Core.").replace(".", "/") + ".cs"
        if relative != expected or relative not in sources:
            raise ValueError(f"Unexpected admitted source for {plugin}: {relative}")
        if item["compatibility"] != "implemented" or item["hardwareAcceptance"] != "pending":
            raise ValueError(f"Review changed acceptance status for {plugin}")
        condition, *rows = _REVIEWED[cls]
        rules.append(dict(type=plugin, condition=condition, source=sources[relative]))
        family = relative.rsplit("/", 1)[0]
        evidence = pairs[family]
        for identity, name, detail in rows:
            key = (plugin, identity, name)
            if key in seen or not name or not detail or cls == "RapooPlugin":
                raise ValueError(f"Invalid or duplicate VigilWatt entry: {key}")
            if not re.fullmatch(r"[0-9A-F]{4}:[0-9A-F]{4}", identity):
                raise ValueError(f"Invalid identity: {identity}")
            if identity not in evidence:
                raise ValueError(f"Compiled source lacks {identity} for {plugin}")
            seen.add(key)
            published.setdefault(family, set()).add(identity)
            entries.append(dict(plugin=plugin, identity=identity, name=name, limit=detail + _PENDING))

    # The Razer profile also declares a separate BlackShark channel.
    # 0555 is outside Matches() of the admitted RazerPlugin.
    for family, ids in published.items():
        extra = pairs[family] - ids
        if family == "Plugins/Razer":
            extra.discard("1532:0555")
        if extra:
            raise ValueError(f"Review {family} identity constants absent from the inventory: {sorted(extra)}")
    entries.sort(key=lambda item: (item["plugin"], item["identity"], item["name"]))
    return rules, entries
