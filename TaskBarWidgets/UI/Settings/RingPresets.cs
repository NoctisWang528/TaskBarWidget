using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TaskBarWidgets.UI.Settings;

// TaskBarWidgets presets and the Status Trio import adapter. Field names
// and ordinals follow Native/TrafficMonitor/TaskbarRingFields.inc and the Metric
// enum in Native/TrafficMonitor/TaskbarRingDesign.h. Colors use "" for adaptive
// and "#RRGGBB" otherwise; a custom bitmap stays the 4096-byte premultiplied
// BGRA base64 produced by RingImagePicker. Import is a pure function of the
// supplied text and never mutates an already loaded draft.
internal static class RingPresets
{
    private const int MaxInputChars = 1024 * 1024;
    private const int MaxDepth = 20;
    private const int MaxNameChars = 32;
    private const int MaxSymbolChars = 8;

    // Metric ordinals shared with TaskbarStatusRing::Metric.
    private const int Cpu = 0, Memory = 1, Gpu = 2, CpuTemp = 3, GpuTemp = 4,
        Disk = 5, DiskTemp = 6, BoardTemp = 7, Download = 8, Upload = 9,
        Traffic = 10, Volume = 11, Wifi = 12, Battery = 13, Frequency = 14,
        Power = 15, Pressure = 16, Fan = 17, BatteryTemp = 18, Peripheral = 19;

    private const string CpuColor = "#3BA55D";
    private const string MemoryColor = "#8B5CF6";
    private const string GpuColor = "#3B82F6";
    private const string TempColor = "#14B8A6";
    private const string DownloadColor = "#22C55E";
    private const string UploadColor = "#F59E0B";
    private const string VolumeColor = "#6366F1";
    private const string WifiColor = "#10B981";
    private const string DeviceColor = "#60A5FA";
    private const string FanColor = "#94A3B8";

    internal static IReadOnlyList<(string Name, JsonObject Design)> All { get; } =
        new (string Name, JsonObject Design)[]
        {
            ("双弧方案", Item("双弧方案", design =>
            {
                SetInt(design, "layout", 1);
                SetInt(design, "left", Cpu);
                SetInt(design, "right", Memory);
                SetText(design, "leftColor", CpuColor);
                SetText(design, "rightColor", MemoryColor);
            })),
            ("CPU", Item("CPU", design =>
            {
                SetInt(design, "layout", 0);
                SetInt(design, "left", Cpu);
                SetText(design, "leftColor", CpuColor);
                SetInt(design, "center", 0);
                SetInt(design, "centerMetric", Cpu);
                SetInt(design, "footer", 4);
                SetInt(design, "footerMetric", CpuTemp);
                SetText(design, "footerColor", TempColor);
            })),
            ("内存", Item("内存", design =>
            {
                SetInt(design, "layout", 0);
                SetInt(design, "left", Memory);
                SetText(design, "leftColor", MemoryColor);
                SetInt(design, "center", 0);
                SetInt(design, "centerMetric", Memory);
                SetInt(design, "footer", 0);
            })),
            ("GPU", Item("GPU", design =>
            {
                SetInt(design, "layout", 0);
                SetInt(design, "left", Gpu);
                SetText(design, "leftColor", GpuColor);
                SetInt(design, "center", 0);
                SetInt(design, "centerMetric", Gpu);
                SetInt(design, "footer", 4);
                SetInt(design, "footerMetric", GpuTemp);
                SetText(design, "footerColor", TempColor);
            })),
            ("电池", Item("电池", design =>
            {
                SetInt(design, "outer", 1);
                SetInt(design, "center", 4);
                SetInt(design, "footer", 3);
            })),
            ("外设耳机", Item("外设耳机", design =>
            {
                SetInt(design, "outer", 2);
                SetInt(design, "deviceLayout", 1);
                SetInt(design, "deviceFallback", 0);
                SetFlag(design, "deviceTop", true);
                SetInt(design, "center", 2);
                SetText(design, "deviceLeftColor", DeviceColor);
                SetText(design, "deviceRightColor", DeviceColor);
            })),
            ("无线与音量", Item("无线与音量", design =>
            {
                SetInt(design, "layout", 1);
                SetInt(design, "left", Wifi);
                SetInt(design, "right", Volume);
                SetText(design, "leftColor", WifiColor);
                SetText(design, "rightColor", VolumeColor);
                SetInt(design, "center", 1);
                SetInt(design, "footer", 1);
            })),
            ("网速", Item("网速", design =>
            {
                SetInt(design, "layout", 1);
                SetInt(design, "left", Download);
                SetInt(design, "right", Upload);
                SetText(design, "leftColor", DownloadColor);
                SetText(design, "rightColor", UploadColor);
                SetInt(design, "center", 1);
                SetInt(design, "footer", 0);
            })),
            ("温度", Item("温度", design =>
            {
                SetInt(design, "layout", 0);
                SetInt(design, "left", CpuTemp);
                SetText(design, "leftColor", TempColor);
                SetInt(design, "center", 0);
                SetInt(design, "centerMetric", CpuTemp);
                SetInt(design, "tempUnit", 1);
                AddRange(design, CpuTemp, 30, 100, 75, 90);
                SetInt(design, "footer", 4);
                SetInt(design, "footerMetric", Fan);
                SetText(design, "footerColor", FanColor);
            })),
            ("输入法", Item("输入法", design =>
            {
                SetInt(design, "outer", 3);
                SetInt(design, "center", 3);
                SetInt(design, "footer", 5);
            })),
        };

    internal static JsonObject Import(string text)
    {
        if (string.IsNullOrEmpty(text))
            throw new InvalidDataException("没有可导入的状态环方案。");
        if (text.Length > MaxInputChars)
            throw new InvalidDataException("状态环方案过大，最大支持 1 MiB。");

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(text, null, new JsonDocumentOptions { MaxDepth = MaxDepth });
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("状态环方案不是有效的 JSON 文本，或嵌套层级过深。", exception);
        }

        var document = root switch
        {
            JsonObject own when own["items"] is JsonArray => own,
            JsonObject many when many["instances"] is JsonArray => ImportInstances(many["instances"]!.AsArray()),
            JsonObject single when single["instance"] is JsonObject => ImportInstances(new JsonArray(single["instance"]!.DeepClone())),
            JsonObject bare when bare["content"] is JsonObject => ImportInstances(new JsonArray(bare)),
            JsonArray list => ImportInstances(list),
            _ => throw new InvalidDataException("不是可识别的状态环方案。"),
        };

        if (document["items"] is not JsonArray { Count: > 0 })
            throw new InvalidDataException("方案中没有可用的状态环。");

        string json = RingDocument.Encode(document);
        if (!RingPreview.IsValid(json))
            throw new InvalidDataException("状态环方案校验未通过。");

        return document;
    }

    private static JsonObject ImportInstances(JsonArray instances)
    {
        var items = new JsonArray();
        foreach (var node in instances)
            if (node is JsonObject instance && TryMapRing(instance, out var item) && item is not null)
                items.Add(item);

        if (items.Count > 0 && items.All(node => node?["enabled"]?.GetValue<bool>() == false))
            items[0]!.AsObject().Remove("enabled");
        return new JsonObject
        {
            ["v"] = JsonValue.Create(1),
            ["spacing"] = JsonValue.Create(2),
            ["items"] = items,
        };
    }

    private static bool TryMapRing(JsonObject instance, out JsonObject? item)
    {
        item = null;
        if (instance["content"] is not JsonObject content) return false;
        if (content["ring"] is not JsonObject ring) return false;

        var result = new JsonObject
        {
            ["name"] = JsonValue.Create(Truncate(NameOf(instance), MaxNameChars)),
        };
        if (TryBool(instance, "isEnabled", out var enabled)) result["enabled"] = JsonValue.Create(enabled);
        if (instance["clickAction"] is JsonObject click && MapClick(click) is int clickOrdinal)
            result["click"] = JsonValue.Create(clickOrdinal);
        if (instance["rightClick"] is JsonObject rightClick && MapRightClick(rightClick) is int rightOrdinal)
            result["rightClick"] = JsonValue.Create(rightOrdinal);

        MapRing(ring, result);
        item = result;
        return true;
    }

    private static void MapRing(JsonObject ring, JsonObject item)
    {
        string outerContent = Text(ring, "outerRingContent") ?? "";

        if (ring["appearance"] is JsonObject appearance)
        {
            SetChoice(item, "shape", appearance, "ringShape", ShapeOrdinal);
            if (TryNumber(appearance, "iconSize", out var points))
                item["size"] = Math.Clamp((int)Math.Round(points * 100 / 24), 50, 100);
            if (TryNumber(appearance, "batterySymbolScale", out var scale))
                item["topScale"] = Math.Clamp((int)Math.Round(scale * 100), 60, 160);
            SetChoice(item, "stroke", appearance, "ringStrokeStyle", StrokeOrdinal);
            if (TryNumber(appearance, "wifiSymbolScale", out var wifiScale))
                item["wifiScale"] = JsonValue.Create(Math.Clamp((int)Math.Round(wifiScale * 100), 60, 160));
        }

        SetChoice(item, "outer", ring, "outerRingContent", OuterOrdinal);
        SetChoice(item, "deviceFallback", ring, "airPodsRingFallback", FallbackOrdinal);
        if (TryBool(ring, "showsAirPodsTopSymbolInRing", out var deviceTop))
            item["deviceTop"] = JsonValue.Create(deviceTop);
        MapBluetoothColor(item, "deviceLeftColor", Text(ring, "airPodsLeftArcColor"));
        MapBluetoothColor(item, "deviceRightColor", Text(ring, "airPodsRightArcColor"));
        MapBluetoothColor(item, "deviceSingleColor", Text(ring, "airPodsSingleArcColor"));

        if (outerContent == "hardwareMonitor" || Text(ring, "airPodsRingFallback") == "hardwareMonitor")
            if (ring["hardwareRingConfiguration"] is JsonObject hardware)
                MapHardware(hardware, item);

        if (outerContent == "airPodsBattery" && TryBool(ring, "airPodsRingUsesDualRing", out var dual))
            item["deviceLayout"] = JsonValue.Create(dual ? 1 : 0);

        SetChoice(item, "onBattery", ring, "batteryOnBatteryMarker", MarkerOrdinal);
        SetChoice(item, "onCharge", ring, "batteryChargingMarker", MarkerOrdinal);
        SetChoice(item, "onAC", ring, "batteryConnectedMarker", MarkerOrdinal);
        SetChoice(item, "noBattery", ring, "batteryNoBatteryMarker", MarkerOrdinal);
        if (TryBool(ring, "batterySplitGapProgress", out var split)) item["split"] = JsonValue.Create(split);
        if (TryBool(ring, "usesBatteryStatusColors", out var batteryColors)) item["batteryColors"] = JsonValue.Create(batteryColors);
        if (TryBool(ring, "monochromeChargingRing", out var chargeMono)) item["chargeMono"] = JsonValue.Create(chargeMono);
        if (TryNumber(ring, "batteryCriticalThreshold", out var low)) item["low"] = JsonValue.Create(Math.Clamp((int)Math.Round(low), 1, 99));
        if (TryNumber(ring, "batteryFullThreshold", out var full)) item["full"] = JsonValue.Create(Math.Clamp((int)Math.Round(full), 2, 100));
        if (ring["batteryStatusColors"] is JsonObject statusColors) MapBatteryStatusColors(statusColors, item);

        SetChoice(item, "center", ring, "connectionCenterSource", CenterOrdinal);
        if (ring["centerMetric"] is JsonValue centerMetric && centerMetric.TryGetValue<string>(out var centerMetricName))
            item["centerMetric"] = JsonValue.Create(ClampMetric(MetricOrdinal(centerMetricName)));
        if (ring["centerCustomIcon"] is JsonObject customIcon) MapCenterIcon(customIcon, item);
        MapFlag(item, "wiredWifi", ring, "showsWiFiIconForEthernet");
        MapFlag(item, "hotspotWifi", ring, "showsWiFiIconForHotspot");
        MapFlag(item, "adhocWifi", ring, "showsWiFiIconForTemporaryConnection");
        MapFlag(item, "sharingWifi", ring, "showsWiFiIconForInternetSharing");
        MapFlag(item, "networkPriority", ring, "prioritizesNetworkErrors");
        SetChoice(item, "audioIcon", ring, "bluetoothAudioIconChoice", AudioIconOrdinal);
        SetChoice(item, "inputStyle", ring, "inputSourceMarkerStyle", InputStyleOrdinal);
        SetChoice(item, "inputCase", ring, "inputSourceCaseDisplay", InputCaseOrdinal);

        SetChoice(item, "footer", ring, "bottomIndicatorSource", FooterOrdinal);
        if (ring["bottomIndicatorMetric"] is JsonValue footerMetric && footerMetric.TryGetValue<string>(out var footerMetricName))
            item["footerMetric"] = JsonValue.Create(ClampMetric(MetricOrdinal(footerMetricName)));

        SetChoice(item, "volumeStyle", ring, "volumeDisplayStyle", StyleOrdinal);
        SetChoice(item, "wifiStyle", ring, "wifiBottomIndicatorStyle", StyleOrdinal);
        SetChoice(item, "batteryStyle", ring, "batteryBottomIndicatorStyle", StyleOrdinal);
        SetChoice(item, "metricStyle", ring, "metricBottomIndicatorStyle", StyleOrdinal);
        MapVolumeColor(item, Text(ring, "bluetoothVolumeColor"));
    }

    private static void MapHardware(JsonObject hardware, JsonObject item)
    {
        if (Text(hardware, "layout") is { } layout && LayoutOrdinal(layout) >= 0)
            item["layout"] = JsonValue.Create(LayoutOrdinal(layout));
        if (Text(hardware, "primaryMetric") is { } primary)
            item["left"] = JsonValue.Create(ClampMetric(MetricOrdinal(primary)));
        if (Text(hardware, "secondaryMetric") is { } secondary)
            item["right"] = JsonValue.Create(ClampMetric(MetricOrdinal(secondary)));

        if (hardware["topContent"] is JsonObject topContent)
        {
            int top = TopOrdinal(Text(topContent, "kind") ?? "");
            if (top >= 0) item["top"] = JsonValue.Create(top);
            if (Text(topContent, "metric") is { } topMetric)
                item["topMetric"] = JsonValue.Create(ClampMetric(MetricOrdinal(topMetric)));
        }
        if (TryNumber(hardware, "topMarkerScale", out var topScale))
            item["topScale"] = JsonValue.Create(Math.Clamp((int)Math.Round(topScale * 100), 60, 160));
        if (Text(hardware, "temperatureUnitStyle") is { } unit && TempUnitOrdinal(unit) >= 0)
            item["tempUnit"] = JsonValue.Create(TempUnitOrdinal(unit));

        if (hardware["color"] is JsonObject color)
        {
            bool monochrome = Bool(color, "monochrome");
            bool threshold = Bool(color, "thresholdColors");
            item["colorMode"] = JsonValue.Create(monochrome ? 2 : threshold ? 1 : 0);
            MapRgba(item, "normalPressure", color["memoryPressureNormalColor"]);
            MapRgba(item, "warnPressure", color["memoryPressureWarningColor"]);
            MapRgba(item, "highPressure", color["memoryPressureCriticalColor"]);
        }

        if (hardware["overrides"] is JsonArray overrides)
        {
            for (int index = 0; index + 1 < overrides.Count; index += 2)
            {
                if (overrides[index] is JsonValue key && key.TryGetValue<string>(out var metricName) &&
                    overrides[index + 1] is JsonObject options)
                {
                    int ordinal = MetricOrdinal(metricName);
                    if (ordinal < 0) continue;
                    // Status Trio stores link speed in decimal megabits per second.
                    var factor = ordinal is Download or Upload ? 1_000_000d / 8192d : 1d;
                    int Read(string key, double fallback) =>
                        (int)Math.Clamp(Math.Round(Number(options, key, fallback) * factor), 0, 10_000_000);
                    int min = Read("displayMinimum", 0), max = Read("displayMaximum", 100);
                    if (ordinal == Fan && max == 0) max = 6000; // automatic range
                    if (min >= max) continue;
                    int warning = Math.Clamp(Read("warningThreshold", 75), min, max);
                    int critical = Math.Clamp(Read("criticalThreshold", 90), warning, max);
                    if (ordinal is Download or Upload && critical == 0) warning = critical = max;
                    AddRange(item, ordinal, min, max, warning, critical);
                }
            }
        }
    }

    private static void MapBluetoothColor(JsonObject item, string key, string? value)
    {
        if (string.IsNullOrEmpty(value) || value == "primary") return;
        if (value == "blue") { item[key] = JsonValue.Create("#007AFF"); return; }
        if (value.StartsWith("custom:", StringComparison.Ordinal) && TryParseHsb(value["custom:".Length..], out var hex))
            item[key] = JsonValue.Create(hex);
    }

    private static void MapVolumeColor(JsonObject item, string? value)
    {
        if (string.IsNullOrEmpty(value) || value == "automatic") return;
        if (!value.StartsWith("custom:", StringComparison.Ordinal)) return;
        var parts = value["custom:".Length..].Split(',');
        if (parts.Length == 4 &&
            double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var red) &&
            double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var green) &&
            double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var blue) &&
            double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var alpha) &&
            alpha > 0)
            item["footerColor"] = JsonValue.Create(Hex(red, green, blue));
    }

    private static void MapBatteryStatusColors(JsonObject colors, JsonObject item)
    {
        MapBatteryColor(item, "dischargeColor", Text(colors, "discharging"));
        MapBatteryColor(item, "chargingColor", Text(colors, "charging"));
        MapBatteryColor(item, "plugColor", Text(colors, "connected"));
        MapBatteryColor(item, "saverColor", Text(colors, "lowPower"));
        MapBatteryColor(item, "performanceColor", Text(colors, "highPower"));
        MapBatteryColor(item, "lowColor", Text(colors, "critical"));
    }

    internal static readonly (string Id, string Name, string Hex)[] Palette =
    [
        ("mint", "薄荷", "#32b68b"), ("sky", "天蓝", "#3394ec"), ("lavender", "薰衣草", "#9981ea"),
        ("amber", "琥珀", "#eba139"), ("rose", "玫瑰", "#ec5d77"), ("slate", "石板灰", "#778599"), ("white", "白色", "#ffffff")
    ];

    private static void MapBatteryColor(JsonObject item, string key, string? value)
    {
        if (string.IsNullOrEmpty(value) || value is "system" or "primary") return;
        if (value.StartsWith("preset:", StringComparison.Ordinal))
        {
            var color = Palette.FirstOrDefault(entry => entry.Id == value[7..]).Hex;
            if (color is not null) item[key] = color;
            return;
        }
        if (value.StartsWith("custom:", StringComparison.Ordinal) && TryParseHsb(value["custom:".Length..], out var hex))
            item[key] = JsonValue.Create(hex);
    }

    private static void MapRgba(JsonObject item, string key, JsonNode? node)
    {
        if (node is not JsonObject rgba) return;
        if (TryNumber(rgba, "alpha", out var alpha) && alpha <= 0) return;
        if (TryNumber(rgba, "red", out var red) &&
            TryNumber(rgba, "green", out var green) &&
            TryNumber(rgba, "blue", out var blue))
            item[key] = JsonValue.Create(Hex(red, green, blue));
    }

    private static void MapCenterIcon(JsonObject customIcon, JsonObject item)
    {
        if (TryBool(customIcon, "tint", out var tint)) item["tint"] = JsonValue.Create(tint);
        if (customIcon["source"] is not JsonObject source) return;

        string? symbol = null;
        if (source["character"] is JsonObject character && character["_0"] is JsonValue characterValue &&
            characterValue.TryGetValue<string>(out var characters)) symbol = characters;
        else if (source["emoji"] is JsonObject emoji && emoji["_0"] is JsonValue emojiValue &&
            emojiValue.TryGetValue<string>(out var emojis)) symbol = emojis;

        if (source["sfSymbol"] is JsonObject sf && Text(sf, "_0") is { } name)
            symbol = name.Replace(".fill", "", StringComparison.Ordinal) switch
            {
                "cpu" => "\uEEA1", "memorychip" => "\uEC49", "fanblades" => "\uE9F5",
                "wifi" => "\uE701", "bolt" => "\uE945", "headphones" => "\uE7F6",
                "airpods" => "\uF4C0", "speaker.wave.2" => "\uE995", _ => null
            };
        if (!string.IsNullOrEmpty(symbol))
            item["symbol"] = JsonValue.Create(Truncate(symbol, MaxSymbolChars));
    }

    private static int? MapClick(JsonObject action)
    {
        if (action.ContainsKey("sameAsMainIcon")) return 0;
        if (action.ContainsKey("panel")) return 1;
        if (action.ContainsKey("openAppSettings")) return 2;
        if (action.ContainsKey("openActivityMonitor")) return 3;
        if (action["openSystemSettings"] is JsonObject system)
        {
            return Text(system, "_0") switch
            {
                "sound" => 4,
                "network" => 5,
                "wifi" => 8,
                "battery" => 9,
                "bluetooth" => 6,
                _ => 2,
            };
        }
        if (action.ContainsKey("none")) return 7;
        return null;
    }

    private static int? MapRightClick(JsonObject action)
    {
        if (action.ContainsKey("sameAsMainIcon")) return 0;
        if (action.ContainsKey("quickAction")) return 1;
        return null;
    }

    private static int MetricOrdinal(string name) => name switch
    {
        "cpuUsage" => Cpu,
        "memoryUsage" => Memory,
        "gpuUsage" => Gpu,
        "cpuTemperature" => CpuTemp,
        "gpuTemperature" => GpuTemp,
        "downloadSpeed" => Download,
        "uploadSpeed" => Upload,
        "volume" => Volume,
        "wifiSignal" => Wifi,
        "batteryLevel" => Battery,
        "cpuFrequency" => Frequency,
        "memoryPressure" => Pressure,
        "fan" => Fan,
        "batteryTemperature" => BatteryTemp,
        _ => -1,
    };

    private static int ClampMetric(int ordinal) => ordinal < 0 ? Cpu : ordinal;

    private static int ShapeOrdinal(string value) => value switch
    {
        "circle" => 0,
        "roundedSquare" => 1,
        "square" => 2,
        _ => -1,
    };

    private static int StrokeOrdinal(string value) => value switch
    {
        "light" => 0,
        "regular" => 1,
        "bold" => 2,
        _ => -1,
    };

    private static int OuterOrdinal(string value) => value switch
    {
        "hardwareMonitor" => 0,
        "systemBattery" => 1,
        "airPodsBattery" => 2,
        _ => -1,
    };

    private static int FallbackOrdinal(string value) => value switch
    {
        "battery" => 0,
        "hardwareMonitor" => 1,
        _ => -1,
    };

    private static int MarkerOrdinal(string value) => value switch
    {
        "hidden" => 0,
        "percentage" => 1,
        "bolt" => 2,
        "plug" => 3,
        _ => -1,
    };

    private static int CenterOrdinal(string value) => value switch
    {
        "hardwareMetric" => 0,
        "network" => 1,
        "bluetoothDevice" => 2,
        "inputSource" => 3,
        "batteryPercentage" => 4,
        "chargingStatus" => 5,
        "power" => 6,
        "customIcon" => 8,
        _ => -1,
    };

    private static int AudioIconOrdinal(string value) => value switch
    {
        "automatic" => 0,
        "earbuds" or "earpods" or "airpods" or "airpods.gen3" or "airpods.gen4"
            or "airpods.pro" or "airpods.pro.gen1" or "airpods.pro.gen3"
            or "beats.solobuds" or "beats.studiobuds" or "beats.studiobuds.plus"
            or "beats.fit.pro" or "beats.powerbeats" or "beats.powerbeats3"
            or "beats.powerbeatspro" or "beats.powerbeats.pro.2" or "beats.earphones" => 1,
        "headphones" or "headphones.over.ear" or "airpodsmax" or "beats.headphones" => 2,
        "headset" => 3,
        "homepod" or "homepod.mini" or "homepod.2" or "homepodmini.2"
            or "hifispeaker" or "hifispeaker.2" or "speaker.wave.2" or "beats.pill" => 4,
        _ => -1,
    };

    private static int InputStyleOrdinal(string value) => value switch
    {
        "systemIcon" => 0,
        "script" => 1,
        "zhong" => 2,
        _ => -1,
    };

    private static int InputCaseOrdinal(string value) => value switch
    {
        "follow" => 0,
        "uppercase" => 1,
        "lowercase" => 2,
        _ => -1,
    };

    private static int FooterOrdinal(string value) => value switch
    {
        "volume" => 1,
        "wifi" => 2,
        "battery" => 3,
        "metric" => 4,
        "hidden" => 5,
        _ => -1,
    };

    private static int StyleOrdinal(string value) => value switch
    {
        "dots" => 0,
        "arc" => 1,
        _ => -1,
    };

    private static int TempUnitOrdinal(string value) => value switch
    {
        "compact" => 0,
        "full" => 1,
        _ => -1,
    };

    private static int LayoutOrdinal(string value) => value switch
    {
        "single" => 0,
        "dual" => 1,
        _ => -1,
    };

    private static int TopOrdinal(string value) => value switch
    {
        "hidden" => 0,
        "automatic" => 1,
        "symbol" => 2,
        "value" => 3,
        "batteryPercentage" => 4,
        "chargingIndicator" => 5,
        "memoryPressure" => 6,
        _ => -1,
    };

    private static void SetChoice(JsonObject item, string key, JsonObject source, string sourceKey, Func<string, int> map)
    {
        var raw = Text(source, sourceKey);
        if (raw is null) return;
        int ordinal = map(raw);
        if (ordinal >= 0) item[key] = JsonValue.Create(ordinal);
    }

    private static void MapFlag(JsonObject item, string key, JsonObject source, string sourceKey)
    {
        if (TryBool(source, sourceKey, out var value)) item[key] = JsonValue.Create(value);
    }

    private static string? Text(JsonObject source, string key) =>
        source[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static bool Bool(JsonObject source, string key) =>
        source[key] is JsonValue value && value.TryGetValue<bool>(out var result) && result;

    private static bool TryBool(JsonObject source, string key, out bool value)
    {
        if (source[key] is JsonValue node && node.TryGetValue<bool>(out value)) return true;
        value = false;
        return false;
    }

    private static bool TryNumber(JsonObject source, string key, out double value)
    {
        if (source[key] is JsonValue node)
        {
            if (node.TryGetValue<double>(out var number)) { value = number; return true; }
            if (node.TryGetValue<long>(out var integer)) { value = integer; return true; }
            if (node.TryGetValue<int>(out var small)) { value = small; return true; }
        }
        value = 0;
        return false;
    }

    private static double Number(JsonObject source, string key, double fallback) =>
        TryNumber(source, key, out var value) ? value : fallback;

    private static bool TryParseHsb(string parts, out string hex)
    {
        hex = "";
        var split = parts.Split(',');
        if (split.Length != 3 ||
            !double.TryParse(split[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var hue) ||
            !double.TryParse(split[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var saturation) ||
            !double.TryParse(split[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var brightness))
            return false;

        HsbToRgb(hue, saturation, brightness, out var red, out var green, out var blue);
        hex = Hex(red, green, blue);
        return true;
    }

    private static string Hex(double red, double green, double blue) =>
        $"#{Byte(red):X2}{Byte(green):X2}{Byte(blue):X2}";

    private static int Byte(double channel) => Math.Clamp((int)Math.Round(channel * 255), 0, 255);

    private static void HsbToRgb(double hue, double saturation, double brightness, out double red, out double green, out double blue)
    {
        hue = ((hue % 1.0) + 1.0) % 1.0;
        if (saturation <= 0)
        {
            red = green = blue = brightness;
            return;
        }
        double scaled = hue * 6.0;
        int sector = (int)Math.Floor(scaled);
        double fraction = scaled - sector;
        double p = brightness * (1.0 - saturation);
        double q = brightness * (1.0 - saturation * fraction);
        double t = brightness * (1.0 - saturation * (1.0 - fraction));
        switch (sector % 6)
        {
            case 0: red = brightness; green = t; blue = p; break;
            case 1: red = q; green = brightness; blue = p; break;
            case 2: red = p; green = brightness; blue = t; break;
            case 3: red = p; green = q; blue = brightness; break;
            case 4: red = t; green = p; blue = brightness; break;
            default: red = brightness; green = p; blue = q; break;
        }
    }

    private static JsonObject Item(string name, Action<JsonObject> configure)
    {
        var design = new JsonObject { ["name"] = JsonValue.Create(name) };
        configure(design);
        return design;
    }

    private static void AddRange(JsonObject item, int metric, int min, int max, int warning, int critical)
    {
        var ranges = item["ranges"] as JsonObject;
        if (ranges is null)
        {
            ranges = new JsonObject();
            item["ranges"] = ranges;
        }
        ranges[metric.ToString(CultureInfo.InvariantCulture)] = new JsonArray(
            JsonValue.Create(min), JsonValue.Create(max), JsonValue.Create(warning), JsonValue.Create(critical));
    }

    private static void SetInt(JsonObject design, string key, int value) => design[key] = JsonValue.Create(value);
    private static void SetFlag(JsonObject design, string key, bool value) => design[key] = JsonValue.Create(value);
    private static void SetText(JsonObject design, string key, string value) => design[key] = JsonValue.Create(value);

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..(char.IsHighSurrogate(value[max - 1]) ? max - 1 : max)];

    private static string NameOf(JsonObject instance)
    {
        var name = Text(instance, "nameOverride") ?? Text(instance, "name");
        return string.IsNullOrWhiteSpace(name) ? "状态环" : name;
    }
}
