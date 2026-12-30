using System.Runtime.InteropServices;
using System.Text;

namespace TaskBarWidgets.Media.DisplayControl;

// Win32 display configuration and DDC/CI primitives, adapted from PowerToys
// Power Display (Copyright (c) Microsoft Corporation, MIT).
internal sealed record MonitorDisplayInfo(
    string DevicePath, string GdiDeviceName, string FriendlyName, int MonitorNumber, double RefreshRate);

internal static class MonitorIdentity
{
    public static string FromDevicePath(string? devicePath)
    {
        if (string.IsNullOrEmpty(devicePath)) return "";
        var guidStart = devicePath.IndexOf("#{", StringComparison.Ordinal);
        return guidStart < 0 ? devicePath : devicePath[..guidStart];
    }

    public static string EdidIdFromMonitorId(string? monitorId)
    {
        if (string.IsNullOrEmpty(monitorId)) return "";
        var parts = monitorId.Split('#');
        return parts.Length >= 3 ? parts[1].ToUpperInvariant() : "";
    }

    public static string FromInstanceName(string? instanceName)
    {
        if (string.IsNullOrEmpty(instanceName)) return "";
        var parts = instanceName.Split('\\');
        if (parts.Length < 3 || parts[1].Length == 0 || parts[2].Length == 0) return "";
        var instance = parts[2];
        var underscore = instance.LastIndexOf('_');
        if (underscore > 0) instance = instance[..underscore];
        return $@"\\?\{parts[0]}#{parts[1]}#{instance}";
    }
}

internal static class DisplayConfigInventory
{
    private const uint QdcOnlyActivePaths = 0x00000002;
    private const int ErrorInsufficientBuffer = 122;
    private const uint GetSourceName = 1;
    private const uint GetTargetName = 2;

    public static Dictionary<string, MonitorDisplayInfo> GetAll(out bool complete)
    {
        var result = new Dictionary<string, MonitorDisplayInfo>(StringComparer.OrdinalIgnoreCase);
        complete = false;
        try
        {
            uint pathCount = 0, modeCount = 0;
            DisplayConfigPathInfo[] paths = [];
            DisplayConfigModeInfo[] modes = [];
            for (var attempt = 1; ; attempt++)
            {
                var sizeResult = GetDisplayConfigBufferSizes(QdcOnlyActivePaths, out pathCount, out modeCount);
                if (sizeResult != 0) return result;
                paths = new DisplayConfigPathInfo[pathCount];
                modes = new DisplayConfigModeInfo[modeCount];
                int queryResult;
                unsafe
                {
                    fixed (DisplayConfigPathInfo* pathPointer = paths)
                    fixed (DisplayConfigModeInfo* modePointer = modes)
                    {
                        queryResult = QueryDisplayConfig(QdcOnlyActivePaths, ref pathCount, pathPointer,
                            ref modeCount, modePointer, IntPtr.Zero);
                    }
                }
                if (queryResult == 0) break;
                if (queryResult != ErrorInsufficientBuffer || attempt >= 3) return result;
            }

            complete = true;
            for (var index = 0; index < pathCount; index++)
            {
                var path = paths[index];
                var gdi = GetSourceGdiName(path.SourceInfo.AdapterId, path.SourceInfo.Id);
                if (string.IsNullOrEmpty(gdi)) { complete = false; continue; }
                var (friendlyName, devicePath) = GetTargetInfo(path.TargetInfo.AdapterId, path.TargetInfo.Id);
                if (string.IsNullOrEmpty(devicePath)) { complete = false; continue; }
                var refreshRate = path.TargetInfo.RefreshRate.Denominator != 0
                    ? (double)path.TargetInfo.RefreshRate.Numerator / path.TargetInfo.RefreshRate.Denominator
                    : 0;
                result[devicePath] = new MonitorDisplayInfo(devicePath, gdi, friendlyName ?? "",
                    index + 1, refreshRate);
            }
        }
        catch
        {
            complete = false;
        }
        return result;
    }

    private static unsafe string? GetSourceGdiName(Luid adapterId, uint sourceId)
    {
        var name = new DisplayConfigSourceDeviceName();
        name.Header.Type = GetSourceName;
        name.Header.Size = (uint)sizeof(DisplayConfigSourceDeviceName);
        name.Header.AdapterId = adapterId;
        name.Header.Id = sourceId;
        return DisplayConfigGetDeviceInfoSource(&name) == 0 ? name.GetViewGdiDeviceName() : null;
    }

    private static unsafe (string? FriendlyName, string? DevicePath) GetTargetInfo(Luid adapterId, uint targetId)
    {
        var name = new DisplayConfigTargetDeviceName();
        name.Header.Type = GetTargetName;
        name.Header.Size = (uint)sizeof(DisplayConfigTargetDeviceName);
        name.Header.AdapterId = adapterId;
        name.Header.Id = targetId;
        return DisplayConfigGetDeviceInfoTarget(&name) == 0
            ? (name.GetMonitorFriendlyDeviceName(), name.GetMonitorDevicePath())
            : (null, null);
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Luid
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigRational
    {
        public uint Numerator;
        public uint Denominator;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigPathSourceInfo
    {
        public Luid AdapterId;
        public uint Id;
        public uint ModeInfoIdx;
        public uint StatusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigPathTargetInfo
    {
        public Luid AdapterId;
        public uint Id;
        public uint ModeInfoIdx;
        public uint OutputTechnology;
        public uint Rotation;
        public uint Scaling;
        public DisplayConfigRational RefreshRate;
        public uint ScanLineOrdering;
        [MarshalAs(UnmanagedType.Bool)] public bool TargetAvailable;
        public uint StatusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigPathInfo
    {
        public DisplayConfigPathSourceInfo SourceInfo;
        public DisplayConfigPathTargetInfo TargetInfo;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigDeviceInfoHeader
    {
        public uint Type;
        public uint Size;
        public Luid AdapterId;
        public uint Id;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct DisplayConfigModeInfo
    {
        public uint InfoType;
        public uint Id;
        public Luid AdapterId;
        public fixed byte Union[48];
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private unsafe struct DisplayConfigTargetDeviceName
    {
        public DisplayConfigDeviceInfoHeader Header;
        public uint Flags;
        public uint OutputTechnology;
        public ushort EdidManufactureId;
        public ushort EdidProductCodeId;
        public uint ConnectorInstance;
        public fixed char MonitorFriendlyDeviceName[64];
        public fixed char MonitorDevicePath[128];

        public readonly string GetMonitorFriendlyDeviceName()
        {
            fixed (char* pointer = MonitorFriendlyDeviceName) return new string(pointer);
        }

        public readonly string GetMonitorDevicePath()
        {
            fixed (char* pointer = MonitorDevicePath) return new string(pointer);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private unsafe struct DisplayConfigSourceDeviceName
    {
        public DisplayConfigDeviceInfoHeader Header;
        public fixed char ViewGdiDeviceName[32];

        public readonly string GetViewGdiDeviceName()
        {
            fixed (char* pointer = ViewGdiDeviceName) return new string(pointer);
        }
    }

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint pathCount, out uint modeCount);

    [DllImport("user32.dll")]
    private static extern unsafe int QueryDisplayConfig(uint flags, ref uint pathCount,
        DisplayConfigPathInfo* paths, ref uint modeCount, DisplayConfigModeInfo* modes, IntPtr topologyId);

    [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")]
    private static extern unsafe int DisplayConfigGetDeviceInfoTarget(DisplayConfigTargetDeviceName* name);

    [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")]
    private static extern unsafe int DisplayConfigGetDeviceInfoSource(DisplayConfigSourceDeviceName* name);
}

internal static class DisplaySettingsNative
{
    private const int EnumCurrentSettings = -1;
    private const int DmDisplayOrientation = 0x00000080;
    private const int DmPelsWidth = 0x00080000;
    private const int DmPelsHeight = 0x00100000;
    private const int DmDisplayFrequency = 0x00400000;
    private const int DmDisplayFixedOutput = 0x20000000;
    private const uint CdsTest = 0x00000002;
    private const int DispChangeSuccessful = 0;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal unsafe struct DevMode
    {
        public fixed char DmDeviceName[32];
        public short DmSpecVersion;
        public short DmDriverVersion;
        public short DmSize;
        public short DmDriverExtra;
        public int DmFields;
        public int DmPositionX;
        public int DmPositionY;
        public int DmDisplayOrientation;
        public int DmDisplayFixedOutput;
        public short DmColor;
        public short DmDuplex;
        public short DmYResolution;
        public short DmTTOption;
        public short DmCollate;
        public fixed char DmFormName[32];
        public short DmLogPixels;
        public int DmBitsPerPel;
        public int DmPelsWidth;
        public int DmPelsHeight;
        public int DmDisplayFlags;
        public int DmDisplayFrequency;
        public int DmICMMethod;
        public int DmICMIntent;
        public int DmMediaType;
        public int DmDitherType;
        public int DmReserved1;
        public int DmReserved2;
        public int DmPanningWidth;
        public int DmPanningHeight;
    }

    public static int GetCurrentOrientation(string gdiDeviceName)
    {
        if (string.IsNullOrEmpty(gdiDeviceName)) return -1;
        unsafe
        {
            var mode = default(DevMode);
            mode.DmSize = (short)sizeof(DevMode);
            return EnumDisplaySettings(gdiDeviceName, EnumCurrentSettings, &mode)
                ? mode.DmDisplayOrientation : -1;
        }
    }

    public static string? SetRotation(string gdiDeviceName, int orientation)
    {
        if (string.IsNullOrEmpty(gdiDeviceName)) return "显示器没有可用的显示设备名称。";
        if (orientation is < 0 or > 3) return "无效的旋转角度。";
        unsafe
        {
            var mode = default(DevMode);
            mode.DmSize = (short)sizeof(DevMode);
            if (!EnumDisplaySettings(gdiDeviceName, EnumCurrentSettings, &mode))
                return "无法读取当前显示设置。";
            if (mode.DmDisplayOrientation == orientation) return null;
            var currentLandscape = mode.DmDisplayOrientation is 0 or 2;
            var nextLandscape = orientation is 0 or 2;
            if (currentLandscape != nextLandscape)
                (mode.DmPelsWidth, mode.DmPelsHeight) = (mode.DmPelsHeight, mode.DmPelsWidth);
            mode.DmDisplayOrientation = orientation;
            mode.DmFields = DmDisplayOrientation | DmPelsWidth | DmPelsHeight;
            var test = ChangeDisplaySettingsEx(gdiDeviceName, &mode, IntPtr.Zero, CdsTest, IntPtr.Zero);
            if (test != DispChangeSuccessful) return $"显示设置测试失败（{Describe(test)}）。";
            var result = ChangeDisplaySettingsEx(gdiDeviceName, &mode, IntPtr.Zero, 0, IntPtr.Zero);
            return result == DispChangeSuccessful ? null : $"应用旋转失败（{Describe(result)}）。";
        }
    }

    public static int GetCurrentRefreshRate(string gdiDeviceName)
    {
        if (string.IsNullOrEmpty(gdiDeviceName)) return -1;
        unsafe
        {
            var mode = default(DevMode);
            mode.DmSize = (short)sizeof(DevMode);
            return EnumDisplaySettings(gdiDeviceName, EnumCurrentSettings, &mode)
                ? mode.DmDisplayFrequency : -1;
        }
    }

    public static List<int>? GetAvailableRefreshRates(string gdiDeviceName)
    {
        if (string.IsNullOrEmpty(gdiDeviceName)) return null;
        unsafe
        {
            var current = default(DevMode);
            current.DmSize = (short)sizeof(DevMode);
            if (!EnumDisplaySettings(gdiDeviceName, EnumCurrentSettings, &current)) return null;
            var rates = new SortedSet<int>();
            for (var index = 0; ; index++)
            {
                var mode = default(DevMode);
                mode.DmSize = (short)sizeof(DevMode);
                if (!EnumDisplaySettings(gdiDeviceName, index, &mode)) break;
                if (mode.DmPelsWidth == current.DmPelsWidth && mode.DmPelsHeight == current.DmPelsHeight &&
                    mode.DmDisplayFrequency > 1)
                    rates.Add(mode.DmDisplayFrequency);
            }
            return rates.ToList();
        }
    }

    public static string? SetRefreshRate(string gdiDeviceName, int refreshRate)
    {
        if (string.IsNullOrEmpty(gdiDeviceName)) return "显示器没有可用的显示设备名称。";
        var rates = GetAvailableRefreshRates(gdiDeviceName);
        if (rates is null || !rates.Contains(refreshRate)) return $"当前分辨率不支持 {refreshRate} Hz。";
        unsafe
        {
            var mode = default(DevMode);
            mode.DmSize = (short)sizeof(DevMode);
            if (!EnumDisplaySettings(gdiDeviceName, EnumCurrentSettings, &mode))
                return "无法读取当前显示设置。";
            if (mode.DmDisplayFrequency == refreshRate) return null;
            mode.DmDisplayFrequency = refreshRate;
            mode.DmFields = DmPelsWidth | DmPelsHeight | DmDisplayFrequency | DmDisplayOrientation;
            if (mode.DmDisplayFixedOutput != 0) mode.DmFields |= DmDisplayFixedOutput;
            var test = ChangeDisplaySettingsEx(gdiDeviceName, &mode, IntPtr.Zero, CdsTest, IntPtr.Zero);
            if (test != DispChangeSuccessful) return $"显示设置测试失败（{Describe(test)}）。";
            var result = ChangeDisplaySettingsEx(gdiDeviceName, &mode, IntPtr.Zero, 0, IntPtr.Zero);
            return result == DispChangeSuccessful ? null : $"应用刷新率失败（{Describe(result)}）。";
        }
    }

    private static string Describe(int code) => code switch
    {
        0 => "成功", 1 => "需要重启", -1 => "显示驱动拒绝了该模式", -2 => "不支持该图形模式",
        -3 => "无法写入注册表", -4 => "标志无效", -5 => "参数无效", _ => $"错误 {code}",
    };

    [DllImport("user32.dll", EntryPoint = "EnumDisplaySettingsW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool EnumDisplaySettings(string? deviceName, int modeNum, DevMode* mode);

    [DllImport("user32.dll", EntryPoint = "ChangeDisplaySettingsExW", CharSet = CharSet.Unicode)]
    private static extern unsafe int ChangeDisplaySettingsEx(string? deviceName, DevMode* mode,
        IntPtr window, uint flags, IntPtr parameter);
}

internal sealed record PhysicalMonitorHandle(IntPtr Handle, string Description);

internal static class DdcNative
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private unsafe struct PhysicalMonitor
    {
        public IntPtr Handle;
        public fixed char Description[128];
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfoEx
    {
        public uint Size;
        public Rect Monitor;
        public Rect Work;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    private delegate bool MonitorEnumProc(IntPtr monitor, IntPtr dc, IntPtr rect, IntPtr data);

    public static IntPtr FindMonitorHandle(string gdiDeviceName)
    {
        var result = IntPtr.Zero;
        if (string.IsNullOrEmpty(gdiDeviceName)) return result;
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (monitor, _, _, _) =>
        {
            var info = new MonitorInfoEx { Size = (uint)Marshal.SizeOf<MonitorInfoEx>() };
            if (GetMonitorInfoW(monitor, ref info) &&
                string.Equals(info.DeviceName, gdiDeviceName, StringComparison.OrdinalIgnoreCase))
            {
                result = monitor;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return result;
    }

    public static List<PhysicalMonitorHandle> GetPhysicalMonitors(IntPtr monitor)
    {
        var result = new List<PhysicalMonitorHandle>();
        if (monitor == IntPtr.Zero) return result;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            result.Clear();
            if (!GetNumberOfPhysicalMonitorsFromHMONITOR(monitor, out var count) || count == 0)
            {
                Thread.Sleep(200);
                continue;
            }
            var monitors = new PhysicalMonitor[count];
            if (!GetPhysicalMonitorsFromHMONITOR(monitor, count, monitors))
            {
                Thread.Sleep(200);
                continue;
            }
            var hasNull = false;
            foreach (var entry in monitors)
            {
                if (entry.Handle == IntPtr.Zero) { hasNull = true; continue; }
                string description;
                var local = entry;
                unsafe
                {
                    description = new string(local.Description);
                }
                result.Add(new PhysicalMonitorHandle(entry.Handle, description));
            }
            if (!hasNull) return result;
            Thread.Sleep(200);
        }
        return result;
    }

    public static void Destroy(IntPtr handle)
    {
        if (handle != IntPtr.Zero) DestroyPhysicalMonitor(handle);
    }

    public static string? GetCapabilitiesString(IntPtr handle)
    {
        if (handle == IntPtr.Zero) return null;
        try
        {
            if (!GetCapabilitiesStringLength(handle, out var length) || length == 0) return null;
            var buffer = Marshal.AllocHGlobal((int)length);
            try
            {
                if (!CapabilitiesRequestAndCapabilitiesReply(handle, buffer, length)) return null;
                return Marshal.PtrToStringAnsi(buffer);
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        catch { return null; }
    }

    public static bool GetVcp(IntPtr handle, byte code, out int current, out int maximum, out int error)
    {
        current = 0; maximum = 0; error = 0;
        if (handle == IntPtr.Zero) { error = 6; return false; }
        if (GetVCPFeatureAndVCPFeatureReply(handle, code, IntPtr.Zero, out var currentValue, out var maxValue))
        {
            current = (int)Math.Min(currentValue, int.MaxValue);
            maximum = (int)Math.Min(maxValue, int.MaxValue);
            return true;
        }
        error = Marshal.GetLastWin32Error();
        return false;
    }

    public static bool SetVcp(IntPtr handle, byte code, uint value, out int error)
    {
        error = 0;
        if (handle == IntPtr.Zero) { error = 6; return false; }
        if (SetVCPFeature(handle, code, value)) return true;
        error = Marshal.GetLastWin32Error();
        return false;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonitorEnumProc callback, IntPtr data);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfoW(IntPtr monitor, ref MonitorInfoEx info);

    [DllImport("Dxva2.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr monitor, out uint count);

    [DllImport("Dxva2.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr monitor, uint count,
        [Out] PhysicalMonitor[] monitors);

    [DllImport("Dxva2.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyPhysicalMonitor(IntPtr monitor);

    [DllImport("Dxva2.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCapabilitiesStringLength(IntPtr monitor, out uint length);

    [DllImport("Dxva2.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CapabilitiesRequestAndCapabilitiesReply(IntPtr monitor, IntPtr buffer, uint length);

    [DllImport("Dxva2.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVCPFeatureAndVCPFeatureReply(IntPtr monitor, byte code, IntPtr type,
        out uint current, out uint maximum);

    [DllImport("Dxva2.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetVCPFeature(IntPtr monitor, byte code, uint value);
}

// Internal laptop panels expose brightness through WMI. The late-bound COM
// path uses the inbox WbemScripting.SWbemLocator so no extra package is needed.
internal static class WmiBrightness
{
    internal sealed record Entry(string InstanceName, int Brightness);

    public static List<Entry> QueryBrightness()
    {
        var result = new List<Entry>();
        try
        {
            var locatorType = Type.GetTypeFromProgID("WbemScripting.SWbemLocator");
            if (locatorType is null) return result;
            dynamic locator = Activator.CreateInstance(locatorType)!;
            dynamic services = locator.ConnectServer(".", @"root\WMI");
            dynamic items = services.ExecQuery(
                "SELECT CurrentBrightness, InstanceName, Active FROM WmiMonitorBrightness");
            foreach (dynamic item in items)
            {
                string instanceName = "";
                var brightness = -1;
                var active = true;
                try { instanceName = (string)item.InstanceName ?? ""; } catch { }
                try { brightness = Convert.ToInt32(item.CurrentBrightness); } catch { }
                try { active = Convert.ToBoolean(item.Active); } catch { }
                if (active && instanceName.Length > 0 && brightness is >= 0 and <= 100)
                    result.Add(new Entry(instanceName, brightness));
            }
            ReleaseCom(items);
            ReleaseCom(services);
            ReleaseCom(locator);
        }
        catch { }
        return result;
    }

    public static bool SetBrightness(string instanceName, int value, out string error)
    {
        error = "";
        value = Math.Clamp(value, 0, 100);
        try
        {
            var locatorType = Type.GetTypeFromProgID("WbemScripting.SWbemLocator");
            if (locatorType is null) { error = "系统未提供 WMI 脚本组件。"; return false; }
            dynamic locator = Activator.CreateInstance(locatorType)!;
            dynamic services = locator.ConnectServer(".", @"root\WMI");
            var escaped = instanceName.Replace("\\", "\\\\").Replace("'", "\\'");
            dynamic items = services.ExecQuery(
                $"SELECT * FROM WmiMonitorBrightnessMethods WHERE InstanceName = '{escaped}'");
            var applied = false;
            foreach (dynamic item in items)
            {
                item.WmiSetBrightness(0, value);
                applied = true;
            }
            ReleaseCom(items);
            ReleaseCom(services);
            ReleaseCom(locator);
            if (!applied) { error = "未找到内置显示器的亮度接口。"; return false; }
            return true;
        }
        catch (Exception exception)
        {
            error = "WMI 亮度设置失败：" + exception.Message;
            return false;
        }
    }

    private static void ReleaseCom(object? value)
    {
        try { if (value is not null && Marshal.IsComObject(value)) Marshal.FinalReleaseComObject(value); }
        catch { }
    }
}
