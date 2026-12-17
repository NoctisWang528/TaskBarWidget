using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.Windows.Storage.Pickers;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace TaskBarWidgets.UI.Settings;

// Use the same desktop pickers as the other elevated settings pages. The
// serialized icon has a fixed size and contains neither a path nor metadata.
internal static class RingImagePicker
{
    private const int Side = 32;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    private static async Task<string?> OpenAsync(Window owner, params string[] extensions)
    {
        var picker = new FileOpenPicker(owner.AppWindow.Id);
        foreach (var ext in extensions) picker.FileTypeFilter.Add(ext);
        var result = await picker.PickSingleFileAsync();
        if (result is null) return null;
        var path = Path.GetFullPath(result.Path);
        if (!extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase) ||
            path.StartsWith(@"\\", StringComparison.Ordinal) || new DriveInfo(Path.GetPathRoot(path)!).DriveType == DriveType.Network)
            throw new InvalidDataException("请选择格式受支持的本地文件。");
        return path;
    }

    internal static async Task<string?> PickAsync(Window owner)
    {
        var path = await OpenAsync(owner, ".png", ".jpg", ".jpeg", ".bmp", ".ico");
        if (path is null) return null;
        await using var file = File.OpenRead(path);
        using var stream = file.AsRandomAccessStream();
        return await DecodeAsync(stream);
    }

    internal static async Task<string?> ImportAsync(Window owner)
    {
        var path = await OpenAsync(owner, ".json");
        if (path is null) return null;
        await using var file = File.OpenRead(path);
        if (file.Length is <= 0 or > 1048576) throw new InvalidDataException("请选择不超过 1 MiB 的有效方案。");
        var bytes = new byte[(int)file.Length];
        await file.ReadExactlyAsync(bytes);
        return Utf8.GetString(bytes).TrimStart('\uFEFF');
    }

    internal static async Task ExportAsync(Window owner, string json)
    {
        var picker = new FileSavePicker(owner.AppWindow.Id)
            { SuggestedFileName = "TaskBarWidgets.tbw-rings", DefaultFileExtension = ".json" };
        picker.FileTypeChoices.Add("状态环方案", new List<string> { ".json" });
        var file = await picker.PickSaveFileAsync();
        if (file is null) return;
        var path = Path.GetFullPath(file.Path);
        if (!path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("状态环方案需要保存为 .json 文件。");
        var existed = File.Exists(path);
        var tmp = Path.Combine(Path.GetDirectoryName(path)!, $".ring-{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await stream.WriteAsync(Utf8.GetBytes(json));
            File.Move(tmp, path, overwrite: existed);
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }

    internal static async Task<string> DecodeAsync(IRandomAccessStream stream)
    {
        if (stream.Size is 0 or > 10485760) throw new InvalidDataException("图片需小于 10 MiB。");
        stream.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(stream);
        var codec = decoder.DecoderInformation.CodecId;
        if (codec != BitmapDecoder.PngDecoderId && codec != BitmapDecoder.JpegDecoderId &&
            codec != BitmapDecoder.BmpDecoderId && codec != BitmapDecoder.IcoDecoderId)
            throw new InvalidDataException("支持 PNG、JPEG、BMP 和 ICO 图片。");
        if (decoder.FrameCount is 0 or > 64) throw new InvalidDataException("图片帧数量异常。");
        BitmapFrame? best = null;
        var score = long.MaxValue;
        for (uint i = 0; i < decoder.FrameCount; i++)
        {
            var frame = await decoder.GetFrameAsync(i);
            var width = frame.PixelWidth;
            var height = frame.PixelHeight;
            if (width is 0 or > 8192 || height is 0 or > 8192 || (ulong)width * height > 16777216)
                throw new InvalidDataException("图片尺寸过大，请先缩小到 1600 万像素以内。");
            long side = Math.Max(width, height);
            var distance = side >= Side ? side - Side : 8192 + Side - side;
            if (distance >= score) continue;
            score = distance;
            best = frame;
        }
        if (best is null) throw new InvalidDataException("无法读取图片。");
        var scale = (double)Side / Math.Max(best.PixelWidth, best.PixelHeight);
        var transform = new BitmapTransform { ScaledWidth = (uint)Math.Max(1, Math.Round(best.PixelWidth * scale)),
            ScaledHeight = (uint)Math.Max(1, Math.Round(best.PixelHeight * scale)), InterpolationMode = BitmapInterpolationMode.Fant };
        using var bitmap = await best.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            transform, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage);
        int w = bitmap.PixelWidth, h = bitmap.PixelHeight;
        if (w is <= 0 or > Side || h is <= 0 or > Side) throw new InvalidDataException("无法缩放这张图片。");
        var pixels = new byte[w * h * 4];
        bitmap.CopyToBuffer(pixels.AsBuffer());
        var canvas = new byte[Side * Side * 4];
        for (int y = 0; y < h; y++)
            Array.Copy(pixels, y * w * 4, canvas, (((Side - h) / 2 + y) * Side + (Side - w) / 2) * 4, w * 4);
        return Convert.ToBase64String(canvas);
    }
}
