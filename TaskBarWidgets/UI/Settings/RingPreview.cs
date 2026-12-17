using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json.Nodes;
using Microsoft.UI.Xaml.Media.Imaging;

namespace TaskBarWidgets.UI.Settings;

// In-process bridge to the shared native ring renderer. The WinUI settings page
// reuses the exact native brush and field schema without a separate process or
// live sampling. The DLL is loaded only from the application directory; a missing
// component raises a clear error and a preview is never fabricated on failure.
internal static class RingPreview
{
    private const string LibraryName = "TaskBarWidgets.RingPreview.dll";
    private const int MaxSide = 512;

    private static readonly Lazy<NativeBindings> Bindings = new(LoadBindings, System.Threading.LazyThreadSafetyMode.ExecutionAndPublication);

    static RingPreview()
    {
        AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
    }

    private static void OnProcessExit(object? sender, EventArgs e)
    {
        // Release the native GDI+ session before the runtime tears down. This runs
        // on a normal thread, never from DllMain or a static destructor.
        if (!Bindings.IsValueCreated) return;
        try { Bindings.Value.Shutdown(); }
        catch { }
    }

    internal static JsonObject Schema { get; } = ReadSchema();
    private static JsonObject ReadSchema()
    {
        int result = Bindings.Value.GetSchema(out nint pointer);
        if (result != 0 || pointer == 0) throw new InvalidOperationException("无法读取状态环配置。");
        try { return JsonNode.Parse(Marshal.PtrToStringUni(pointer)!)!.AsObject(); }
        finally { Marshal.FreeCoTaskMem(pointer); }
    }

    internal static WriteableBitmap? Paint(string config, int index, int pixels, bool light, int scenario = 0, bool highContrast = false)
    {
        if (config is null || index < 0 || pixels <= 0 || pixels > MaxSide) return null;
        var bitmap = new WriteableBitmap(pixels, pixels);
        var data = GC.AllocateUninitializedArray<byte>(pixels * pixels * 4, pinned: true);
        int result = Bindings.Value.Paint(config, config.Length, index, pixels, light ? 1 : 0, scenario, highContrast ? 1 : 0,
            Marshal.UnsafeAddrOfPinnedArrayElement(data, 0), pixels * pixels);
        if (result != 0) return null;
        using var stream = bitmap.PixelBuffer.AsStream();
        stream.Write(data);
        bitmap.Invalidate();
        return bitmap;
    }

    internal static bool IsValid(string config)
    {
        if (config is null) return false;
        return Bindings.Value.IsValid(config, config.Length) != 0;
    }

    private static NativeBindings LoadBindings()
    {
        string path = Path.Combine(AppContext.BaseDirectory, LibraryName);
        if (!File.Exists(path)) throw new InvalidOperationException("缺少状态环预览组件：" + LibraryName);
        nint library;
        try { library = NativeLibrary.Load(path); }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            throw new InvalidOperationException("无法加载状态环预览组件。", exception);
        }
        return new NativeBindings(library);
    }

    private sealed class NativeBindings
    {
        private readonly GetSchemaDelegate _getSchema;
        private readonly IsValidDelegate _isValid;
        private readonly PaintDelegate _paint;
        private readonly ShutdownDelegate _shutdown;

        public NativeBindings(nint library)
        {
            _getSchema = GetExport<GetSchemaDelegate>(library, "RingPreview_GetSchema");
            _isValid = GetExport<IsValidDelegate>(library, "RingPreview_IsValid");
            _paint = GetExport<PaintDelegate>(library, "RingPreview_Paint");
            _shutdown = GetExport<ShutdownDelegate>(library, "RingPreview_Shutdown");
        }

        public int GetSchema(out nint outJson) => _getSchema(out outJson);
        public int IsValid([MarshalAs(UnmanagedType.LPWStr)] string config, int configLength) => _isValid(config, configLength);
        public int Paint([MarshalAs(UnmanagedType.LPWStr)] string config, int configLength, int index, int pixels, int light, int scenario, int highContrast, nint outPixels, int outCount) =>
            _paint(config, configLength, index, pixels, light, scenario, highContrast, outPixels, outCount);
        public void Shutdown() => _shutdown();

        private static T GetExport<T>(nint library, string name) where T : Delegate
        {
            if (NativeLibrary.TryGetExport(library, name, out nint address) && address != 0)
                return Marshal.GetDelegateForFunctionPointer<T>(address);
            throw new EntryPointNotFoundException("状态环预览组件缺少导出函数：" + name);
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi, CharSet = CharSet.Unicode)]
    private delegate int GetSchemaDelegate(out nint outJson);

    [UnmanagedFunctionPointer(CallingConvention.Winapi, CharSet = CharSet.Unicode)]
    private delegate int IsValidDelegate([MarshalAs(UnmanagedType.LPWStr)] string config, int configLength);

    [UnmanagedFunctionPointer(CallingConvention.Winapi, CharSet = CharSet.Unicode)]
    private delegate int PaintDelegate([MarshalAs(UnmanagedType.LPWStr)] string config, int configLength, int index, int pixels, int light, int scenario, int highContrast, nint outPixels, int outCount);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void ShutdownDelegate();
}
