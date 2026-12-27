"""Build the battery inventory from the product's admitted adapters and historical DB179 labels."""
import argparse
import csv
import io
import json
import re
from collections import Counter, defaultdict
from pathlib import Path

from peripheral_compatibility_vigil import collect_vigil

ROOT = Path(__file__).resolve().parents[1]
NATIVE = ROOT / "Native/PeripheralProbe"
LABELS = ROOT / "scripts/data/peripheral-db179.csv"
SOURCE_SECTIONS = ("wireless_receivers", "wireless_usb")
COMMON = "同时匹配接口、Usage、报告格式及适用的子设备身份；协议已实现，待实机验证。"


def text(path):
    return path.read_text(encoding="utf-8-sig")


def usb(vid, pid):
    return f"{int(vid, 16):04X}:{int(pid, 16):04X}"


def labels(database=None):
    # These columns are historical labels only. They cannot admit a device.
    with LABELS.open(encoding="utf-8-sig", newline="") as stream:
        result = list(csv.DictReader(stream))
    if Counter(r["section"] for r in result) != {"wireless_receivers": 262, "wireless_usb": 4}:
        raise ValueError("Review changed DB179 inventory size.")
    if database:
        source = json.loads(text(database))
        if source["database_version"] != 179:
            raise ValueError("Review admission mappings before using another database version.")
        provided = [dict(section=section, sourceProtocol=item["protocol"],
                         identity=usb(item["vendor"], item["product"]), name=item.get("name", ""))
                    for section in SOURCE_SECTIONS for item in source[section]]
        if provided != result:
            raise ValueError("The external DB179 labels differ from the checked-in snapshot.")
    return result


def table(path):
    for line in text(path).splitlines():
        if not line.strip() or line.lstrip().startswith("//"):
            continue
        match = re.fullmatch(r'\s*\{\s*(0x[\da-f]+),\s*(0x[\da-f]+)(.*?)\},\s*(?://.*)?', line, re.I)
        if not match:
            raise ValueError(f"Unparsed {path.name} row: {line[:90]}")
        yield usb(match[1], match[2]), match[3]


def native_routes():
    # A device may own several collections. Coalesce the same route, never
    # coalesce two protocols simply because they share a receiver PID.
    routes = defaultdict(set)
    for module in ("ExtraKeyboard", "HeadsetController", "ExtraMouse"):
        for identity, tail in table(NATIVE / (module + "Targets.inc")):
            protocol, *names = re.findall(r'"([^"]*)"', tail)
            products = routes[module, protocol, identity]
            products.update(n.removeprefix("~") for n in names if n)

    source = text(NATIVE / "Protocol.cpp")
    identifiers = dict(re.findall(r'case Protocol::(\w+): return "([^"]+)";', source))
    for identity, tail in table(NATIVE / "Catalog.inc"):
        enum = re.search(r'Protocol::(\w+)', tail)[1]
        name = re.search(r'"([^"]+)"$', tail)[1]
        routes["Protocol::" + enum, identifiers[enum], identity].add(name)
    return routes


ADVANCED = {
    "keycool_k19": "3151:5026", "valkyrie_vk99_ry": "374A:A263 374A:A278 374A:A281",
    "dareu_a98": "260D:0037 260D:0051", "dareu_flex87": "260D:0211",
    "mchose_k99v3": "3837:3033", "pmo_wave75": "36B0:3002", "ipi_aurora": "372E:106C",
    "titan_t87": "056D:C077", "rog_omni_keyboard": "0B05:1ACE 0B05:1AD0",
    "lofree": "388D:0025 388D:0024",
}

CORE_NAMES = {
    "x23_standard": "X23", "x23_pro_input": "X23Passive",
    "aula_f87pro_input": "F87Passive", "blackshark_v3_passive": "Blackshark",
    "delux_pro_input": "DeluxPassive", "irok_royuan": "Irok", "langtu_t75": "Langtu",
    "pulsar_sonix": "Sonix", "rainy75_receiver": "Rainy75", "rainy75_wired": "Rainy75",
    "rog_delta2": "Pelta", "rog_pelta": "Pelta", "xiberia_t10": "Xiberia",
}

LIMITS = {
    "x23_freq": "共享VID/PID还须核对完整USB产品名及明确的协议变体；未知型号保持仅识别。",
    "vgn_zhou": "仅已定义的64字节报告；已观察到的32/32/16布局保持仅识别。",
    "vgn_neon75_air": "须MI1、明确col01及匹配的Feature报告。",
    "mchose_qhw": "核对产品名及配对板号；G98与K87 V3板号不可互换。",
    "rog_omni_keyboard": "须同一物理接收器的report1/report2配对接口及子键盘身份。",
    "aula_f87pro_input": "仅被动读取已定义报告；共享FA09身份须通过报告确认。",
    "delux_pro_input": "仅被动读取；共享FA60/FA65接口不发送主动探测。",
    "blackshark_v3_passive": "仅被动读取已定义报告。",
    "razer-dock": "仅确认单只 Basilisk V4 Pro 的配对和前后序列号后读取。底座没有独立电量，多台或未知型号不读。",
    "hidpp20": "须识别已配对单元并验证电池特性。接收器没有独立电量，实测结果不适用于所有配对型号。",
    "misiom": "须用户启用厂商扩展，且对应厂商驱动已安装；不安装或启动厂商软件。",
    "sony_h5": "须启用随包提供的HeadsetControl 4.1.0；默认关闭。",
    "ilovbee-b98-status": "仅接受匹配集合的被动输入。共享接收器号不能确认具体键盘。",
    "langtu-t98-status": "只接收已定义的状态帧，静默时不显示新读数。",
    "sony_b0": "只读 B0 输入报告。接收器可能只在状态变化时上报，充电包不含百分比。",
    "vgn-v3-status": "只接收指定产品串、接口和校验通过的被动状态报告。",
    "xenta-r1-status": "只接受明确型号与重复确认的 10% 档位，不套用多彩的直接百分比。",
    "aula-8k-status": "只接收匹配产品串、接口和长度的被动状态报告。",
    "hhl_sinput": "只读已发送的 SInput 报告，未切换手柄模式或发送初始化命令。",
    "eightbitdo_input": "只处理有电量字段的输入，12 字节旧版报告无电量。",
    "xbox_bt": "仅经典蓝牙手柄的 04 电量报告。需要独立 8 位电量字段，按 10%、40%、70%、100% 四档估算。USB 供电或静默时没有新读数。",
    "amazon_luna": "仅蓝牙。需要系统声明并上报 04 电量报告，按 0–255 换算为估算值，不使用 USB 游戏输入。",
    "nintendo_bt": "蓝牙的 21 或 30 输入报告，按档位估算。Windows 蓝牙服务路径仅被动监听，不切换模式。",
    "hori_steam": "按对应型号校验输入长度与报告编号，按十档估算，未上报时电量未知。",
    "sony_ds4": "只接收匹配传输类型的输入。蓝牙需 78 字节的 11 报告，未切换模式。",
    "sony_dualsense": "只接收匹配传输类型的输入。蓝牙需 78 字节的 31 报告，未切换模式。",
}

HARDWARE_EVIDENCE = {
    ("blackshark_v2_hs", "1532:0565"): "2026-11-10/11 BlackShark V2 HS 2.4：MI3 FF14:1，实读76%→74%；0020明确区分耳机关机/开机，接收器保留；充电状态未知。",
    ("rog_azoth_x", "0B05:1A85"): "2026-11-10 ROG AZOTH接收器：实际100%、正在充电；稳定USB父设备序列号通过重复发现验证。",
}

HARDWARE_CHECKS = [
    dict(name="Razer Basilisk V4 Pro via Mouse Dock V2 Pro", identity="1532:00F1", source="razer-dock",
         hardwareValidated=True, evidence="曾在单鼠标配对场景读到 58% 和 57%。未验证其他型号、多设备配对或充电状态。"),
    dict(name="AirPods Pro 2 USB-C", identity="Bluetooth 004C:2024", source="apple-ble-proximity", hardwareValidated=True,
         evidence="2026-11-11：已配对经典蓝牙身份及型号匹配，单一邻近广播候选；左右耳约80%，盒未知。免驱估算按10%档位，不能验证广播归属；双耳非对称、充电及其他型号尚未实机验证。"),
    dict(name="ROG AZOTH wired + receiver", identity="0B05:1A83 / 0B05:1A85", source="rog_azoth_x", hardwareValidated=True,
         evidence="2026-11-10：用户切到有线模式并保留接收器；唯一USB父序列号相同，仅呈现一把键盘，保留相同稳定ID；有线100%、正在充电。"),
    dict(name="Logitech G502 X", identity="046D:C547", source="hidpp20", hardwareValidated=True,
         evidence="2026-11-10：HID++4.2、1004电量特性，实际27%、未充电；首个唤醒探测等待2500ms。"),
    dict(name="Xiaomi 耳夹式耳机", source="windows-pnp", hardwareValidated=True,
         evidence="2026-11-10：连接后实际100→97→96→94→89%，不是固定值或未知转零。"),
    dict(name="FlyDigi BS2", source="bluetooth-bas", hardwareValidated=True,
         evidence="2026-11-10：标准180F/2A19首次读取94%，通知订阅成功。"),
]

ADDITIONAL_PROVIDERS = [
    dict(name="AirPods / Beats proximity advertisement (driver-free estimate)", status="implemented",
         limit="型号白名单及已连接的配对设备；8秒被动窗口、至少两包，多个同型号候选暂停更新。约10%档位；随机地址按邻近和型号关联，存在误归属限制，可在设置关闭。"),
    dict(name="Windows properties / BLE BAS / declared standard HID / Windows gamepad battery",
         status="implemented", limit="仅系统或协议明确的电量字段；档位、估算和多电池分量分别保留。"),
    dict(name="HID++ / COMPX / Nordic / Razer / ROG / M HUB / Sonix", status="implemented",
         limit="有限的已定义接口；HID++配对单元使用协议身份，不使用接收器槽位作为稳定ID。"),
    dict(name="Beyerdynamic MMX 230 GAIA RFCOMM", status="identityOnly",
         limit="现有资料无法证明不可伪装的型号/服务身份；仅显示识别信息，不发送RFCOMM请求。"),
]

SPECIAL = {
    "atk_n9pro_serial": ("Special::N9Serial", "373B:11CB 373B:1204"),
    "sony_h9_serial": ("Special::SonyH9", "054C:0E53"),
    "misiom": ("Special::OHub", "39A5:3D21 3A95:3EE3 39A5:3FF1 3206:7015"),
}

# Display names for reviewed exceptions when the protocol table only has a
# shared route or a USB product string. Never used to authorize a query.
NAMES = {
    ("razer-dock", "1532:00F1"): "Razer Mouse Dock V2 Pro + Basilisk V4 Pro",
    ("rog_azoth_x", "0B05:1A83"): "ROG AZOTH (USB)",
    ("feature83", "258A:2022"): "Glorious Model O Wireless",
    ("vgn-v3-status", "258A:027B"): "VGN V87 V2 / VXE V87 V2 2.4G Dongle",
    ("ilovbee-b98-status", "258A:01BB"): "iLovBee B98",
    ("langtu-t98-status", "1A2C:8FFF"): "LANGTU 狼途 T98",
    ("hidpp20", "046D:C547"): "Logitech LIGHTSPEED receiver (including G502 X)",
}

DEVICE_LIMITS = {
    ("royuan_mouse", "3151:402D"): "与凌豹共用硬件号。必须匹配 AJAZZ 2.4G 8K 产品串和 FFFF:0002 Feature 通道。",
    ("rog-report3", "0B05:1AD0"): "仅在 8K 专用通道不匹配时核对 64 字节 report 3。不能仅凭接收器判断鼠标。",
    ("rog_8k", "0B05:1AD0"): "只认 MI02、FF01:0001 且输入与输出都只含 report 3 的 8K 接口。",
    ("nordic54", "373B:1216"): "仅 ATK NK 接收器的 FF05:0001、MI02/Col04 状态接口。",
    ("razer-feature", "1532:00E6"): "仅 Viper V4 Pro 接收器对应的 Feature 接口。未完成完整唤醒验证。",
    ("feature83", "258A:2022"): "要求明确的无编号 64 字节 Feature 报告，唤醒中不推断百分比。",
}


def source_aliases(module, protocol):
    yield protocol
    if protocol.startswith("x23_freq_"):
        yield "x23_freq"
    if protocol == "royuan_mouse":
        yield "valkyrie_m5"
    for alias, enum in CORE_NAMES.items():
        if module == "Protocol::" + enum:
            yield alias


def advanced_routes():
    code = text(NATIVE / "KeyboardAdvanced.cpp")
    section = code.split("bool KnownIdentity(", 1)[1].split("bool Admit(", 1)[0]
    found = set()
    for group in section.split("vid == ")[1:]:
        vid = group.split()[0]
        found.update(usb(vid, pid) for pid in re.findall(r'pid == (0x[\da-f]+)', group, re.I))
    if found != {x for ids in ADVANCED.values() for x in ids.split()}:
        raise ValueError("Update the mapping for KeyboardAdvanced.KnownIdentity.")
    for protocol, ids in ADVANCED.items():
        if f'"{protocol}"' not in code:
            raise ValueError(f"Missing advanced keyboard protocol {protocol}")
        for identity in ids.split():
            yield protocol, identity, "KeyboardAdvanced"
    special = text(NATIVE / "Special.cpp").lower()
    for protocol, (target, pairs) in SPECIAL.items():
        for identity in pairs.split():
            if not all(re.search(fr'\b0x0*{v.lstrip("0").lower()}\b', special) for v in identity.split(":")):
                raise ValueError(f"Missing special route {identity}")
            yield protocol, identity, target


def row(section, protocol, identity, name, adapter, status="implemented", limit="", evidence=""):
    # A check applies to one named setup on the corresponding route. A receiver
    # used with another child, another adapter or a similar name is not tested.
    if not evidence:
        evidence = next((r["evidence"] for r in HARDWARE_CHECKS if r["source"] == protocol and
                         identity in r.get("identity", "").split(" / ")), "")
    if evidence and not limit and protocol not in LIMITS:
        limit = "实测仅限记录中的设备和连接方式，不能外推到同号产品。"
    return dict(section=section, sourceProtocol=protocol, identity=identity, name=name,
                nativeAdapter=adapter, status=status, hardwareValidated=bool(evidence),
                hardwareEvidence=evidence, limit=limit or LIMITS.get(protocol, COMMON))


def model_hints():
    # Names are for lookup only. They never alter the set of admitted routes.
    result = {}
    with (LABELS.parent / "peripheral-model-hints.csv").open(encoding="utf-8-sig", newline="") as stream:
        for hint in csv.DictReader(stream):
            key = hint["sourceProtocol"], hint["identity"]
            if (key in result or not hint["names"].strip() or not re.fullmatch(
                    r"https://github\.com/[\w.-]+/[\w.-]+/blob/[a-f0-9]{40}/[^#\s]+#L\d+(?:-L\d+)?", hint["source"])):
                raise ValueError(f"Duplicate label or unpinned reference: {key}")
            result[key] = hint["names"]
    return result


def native_rows(db, headsets):
    routes = native_routes()
    admitted = {(alias, identity): module for module, protocol, identity in routes
                for alias in source_aliases(module, protocol)}
    for protocol, identity, module in advanced_routes():
        admitted[protocol, identity] = module
    hints = model_hints()
    keys = {(r["sourceProtocol"], r["identity"]) for r in db}
    for item in db:
        key = protocol, identity = item["sourceProtocol"], item["identity"]
        adapter = admitted.get(key)
        if protocol == "sony_h5" and identity in headsets:
            yield row(item["section"], protocol, identity, item["name"], "HeadsetControl 4.1.0", "extension")
        elif adapter:
            status = "extension" if adapter == "Special::OHub" else "implemented"
            yield row(item["section"], protocol, identity, item["name"], adapter, status,
                      evidence=HARDWARE_EVIDENCE.get(key, ""))
        else:
            yield row(item["section"], protocol, identity, item["name"], "", "identityOnly",
                      "仅识别，未发现相应的已实现协议。")

    for (module, protocol, identity), names in sorted(routes.items()):
        if any((alias, identity) in keys for alias in source_aliases(module, protocol)):
            continue
        catalog = module.startswith("Protocol::")
        key = protocol, identity
        hint = hints.pop(key, "")
        label = hint or NAMES.get(key) or " / ".join(sorted(names)) or protocol.replace("_", " ")
        detail = ""
        if hint:
            detail = "型号是检索提示，仍须核对接口、目标和有效回复。"
        if key in DEVICE_LIMITS:
            detail = DEVICE_LIMITS[key]
        yield row("native_catalog" if catalog else "native_targets", protocol, identity, label, module,
                  limit=detail, evidence=HARDWARE_EVIDENCE.get(key, ""))
    if hints:
        raise ValueError(f"Model labels have no corresponding native route: {sorted(hints)}")


def headset_profiles():
    scales = {"Percent": "百分比", "Estimated": "估算", "FourSteps": "四档", "EightSteps": "八档"}
    result = {}
    for line in text(ROOT / "Media/Peripherals/HeadsetControlDevices.cs").splitlines():
        if line.strip().startswith('Add('):
            match = re.fullmatch(r'\s*Add\("([^"]+)", Scale\.(\w+), "([^"]+)"\);', line)
            if not match:
                raise ValueError(f"Check HeadsetControl profile: {line[:55]}")
            for pair in match[3].upper().split():
                if pair in result:
                    raise ValueError(f"Ambiguous headset profile {pair}")
                result[pair] = (match[1], scales[match[2]])
    return result


def apple_profiles():
    code = text(ROOT / "Media/Peripherals/AirPodsAdvertisement.cs").split("Profile? ProfileFor(", 1)[1].split("_ => null", 1)[0]
    profiles = re.findall(r'0x([0-9A-F]{4}) => new\("([^"]+)", "(\w+)", "(\w+)", (true|false)\),', code)
    if not profiles or len(profiles) != code.count("=> new(\""):
        raise ValueError("Check Apple proximity models")
    for pid, name, brand, kind, single in profiles:
        layout = "单电池" if single == "true" else "左右耳与充电盒分别显示"
        yield row("apple_proximity", "apple-ble-proximity", "Bluetooth 004C:" + pid, name,
                  "AirPodsAdvertisement", limit=layout + "。仅已配对、已连接且缺系统电量时被动估算，同型号多台则暂停。")


def rapoo_profiles():
    # Pair(receiver, cable) and Single use the same registration mechanism as the host.
    seen = set()
    for line in text(ROOT / "PeripheralHost/RapooReports.cs").splitlines():
        if not line.strip().startswith(("Single(", "Pair(")):
            continue
        products = re.findall(r'0x([0-9a-fA-F]{4})', line)
        frames = re.findall(r'Frame\.(\w+)', line)
        model = re.search(r'"([^"]+)"', line)[1]
        if len(products) != len(frames) or len(products) != (2 if "Pair(" in line else 1):
            raise ValueError(f"Check Rapoo profile {model}")
        for index, (pid, frame) in enumerate(zip(products, frames)):
            identity = "24AE:" + pid.upper()
            if identity in seen:
                raise ValueError(f"Duplicate Rapoo registration: {identity}")
            seen.add(identity)
            link = ("有线" if index else "接收器") if len(products) == 2 else "单独登记"
            yield row("vigil_watt", "vigil-rapoo-" + frame.lower(), identity, "Rapoo 雷柏 " + model,
                      "PeripheralHost", limit=f"{link}。仅接收符合 {frame} 布局的被动报告。硬件号不能证明下游型号。")


def plugin_rows(entries):
    for item in entries:
        plugin = item["plugin"].split(".")[-1].removesuffix("Plugin")
        identity = item["identity"]
        protocol = "vigil-" + plugin.lower()
        if plugin == "Razer":
            protocol = "vigil-razer-90b" if identity == "1532:00DF" else "vigil-razer-hid"
        yield row("vigil_watt", protocol, identity, item["name"], "PeripheralHost", limit=item["limit"])


def families(rows):
    groups = defaultdict(list)
    for entry in rows:
        groups[entry["sourceProtocol"]].append(entry)
    for protocol, group in sorted(groups.items()):
        statuses = {r["status"] for r in group}
        limits = {r["limit"] for r in group}
        yield dict(sourceProtocol=protocol, status=next(iter(statuses)) if len(statuses) == 1 else "partial",
                   sourceIdentities=sorted({r["identity"] for r in group}),
                   admittedIdentities=sorted({r["identity"] for r in group if r["status"] != "identityOnly"}),
                   nativeAdapters=sorted({r["nativeAdapter"] for r in group if r["nativeAdapter"]}),
                   hardwareValidated=all(r["hardwareValidated"] for r in group),
                   hardwareValidatedIdentities=sorted({r["identity"] for r in group if r["hardwareValidated"]}),
                   limit=next(iter(limits)) if len(limits) == 1 else "限制因型号或接口而异，详见设备记录。")


def inventory(database=None):
    db = labels(database)
    headsets = headset_profiles()
    rules, entries = collect_vigil(ROOT)
    manifest = json.loads(text(ROOT / "Dependencies/VigilWatt/source-manifest.json"))
    rows = list(native_rows(db, headsets))
    receiver_rows = [r for r in rows if r["section"] == "wireless_receivers"]
    rows.extend(plugin_rows(entries))
    rows.extend(rapoo_profiles())
    rows.extend(apple_profiles())
    legacy_extensions = {r["identity"] for r in rows if r["nativeAdapter"] == "HeadsetControl 4.1.0"}
    for identity, (name, scale) in sorted(headsets.items()):
        if identity not in legacy_extensions:
            rows.append(row("headset_control", "headsetcontrol", identity, name, "HeadsetControl 4.1.0",
                            "extension", "需开启耳机扩展，默认关闭。读数精度为" + scale + "。"))
    identified = {r["identity"] for r in rows}
    for identity, _ in table(NATIVE / "IdentityOnly.inc"):
        if identity not in identified:
            rows.append(row("identity_only", "pnp", identity, "PnP", "", "identityOnly",
                            "仅有识别依据，不会因此发起厂商查询。"))
    seen = set()
    for r in rows:
        key = r["section"], r["sourceProtocol"], r["identity"], r["name"]
        if key in seen or not all(key) or not re.fullmatch(r'(Bluetooth )?[0-9A-F]{4}:[0-9A-F]{4}', key[2]):
            raise ValueError(f"Invalid or duplicate inventory record: {key}")
        seen.add(key)
    return dict(schemaVersion=2, sourceDatabaseVersion=179, hardwareValidated=False,
                sourceReceiverRecords=len(receiver_rows),
                sourceReceiverProtocols=len({x["sourceProtocol"] for x in receiver_rows}),
                receiverStatusCounts=dict(Counter(r["status"] for r in receiver_rows)),
                families=list(families(rows)), devices=rows,
                hardwareChecks=HARDWARE_CHECKS, additionalProviders=ADDITIONAL_PROVIDERS,
                vigilWatt=dict(source=manifest["repository"], commit=manifest["commit"], license="MIT",
                               synchronization="development-time pinned import; shipped with application",
                               plugins=[r["type"].removeprefix("VigilWatt.Core.Plugins.") for r in rules],
                               hardwareValidated=False, rules=rules,
                               note="Registry and precise profiles are not hardware verification. Interface and response checks still apply."))


def render(data):
    csv_text = io.StringIO(newline="")
    writer = csv.DictWriter(csv_text, fieldnames=list(data["devices"][0]))
    writer.writeheader()
    writer.writerows(data["devices"])
    return {"peripheral-compatibility.json": (json.dumps(data, ensure_ascii=False, indent=2) + "\n").encode(),
            "peripheral-compatibility.csv": csv_text.getvalue().encode("utf-8-sig")}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("database", nargs="?", type=Path, help="Optional original DB179 devices.json for comparison")
    parser.add_argument("--check", action="store_true", help="Fail on drift without writing any files")
    args = parser.parse_args()
    data = inventory(args.database)
    for name, payload in render(data).items():
        path = ROOT / "docs" / name
        if args.check:
            if not path.is_file() or path.read_bytes() != payload:
                raise SystemExit(f"Stale {name}. Run python -B scripts/generate-peripheral-compatibility.py")
        else:
            path.write_bytes(payload)
    print(f"{len(data['devices'])} records, {len(data['families'])} families, "
          f"{len(data['vigilWatt']['rules'])} registered plugins. Counts are not tested hardware totals.")


if __name__ == "__main__":
    main()
