using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media.Imaging;
using TaskBarWidgets.UI.Settings;

namespace TaskBarWidgets.UI;

public sealed partial class SettingsWindow
{
    internal async Task<object> ProbeStatusRingAsync(int width, string outputDirectory)
    {
        T Find<T>(string id) where T : FrameworkElement => VisualTree.Walk(_root).OfType<T>()
            .Single(element => AutomationProperties.GetAutomationId(element) == id);
        async Task Settle()
        {
            await Task.Delay(145);
            _root.UpdateLayout();
        }
        async Task Invoke(string key)
        {
            var peer = new ButtonAutomationPeer(Find<Button>("ring-" + key));
            ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();
            await Settle();
        }
        byte[] Pixels(string key)
        {
            var image = Find<Image>("ring-" + key);
            if (image.Source is not WriteableBitmap bitmap || image.ActualWidth <= 0 || image.ActualHeight <= 0)
                throw new InvalidOperationException("Status ring preview was not realized.");
            var data = bitmap.PixelBuffer.ToArray();
            if (!data.Any(b => b != 0)) throw new InvalidOperationException("Status ring preview is blank.");
            return data;
        }
        RingDocument Draft() => new(_native.Text(RingDocument.Key));
        void Tab(int index) => Find<ToggleButton>("ring-tab-" + index).IsChecked = true;
        _ringIndex = _ringSegment = _ringScenario = 0;
        ShowPage("statusRing");
        await Settle();
        _pageScroll?.ChangeView(null, 0, null, true);
        await Settle();
        var before = Pixels("dark");
        if (before.SequenceEqual(Pixels("light"))) throw new InvalidOperationException("Adaptive preview lost its light palette.");
        if (_native.Pending.ContainsKey(RingDocument.Key)) throw new InvalidOperationException("Opening the page migrated an untouched draft.");
        var screenshot = Path.Combine(outputDirectory, $"status-ring-{width}.png");
        await UiLayoutProbe.CaptureAsync(_root, screenshot);
        Find<ToggleSwitch>("setting-" + RingDocument.Master).IsOn = true;
        Find<ComboBox>("ring-shape").SelectedIndex = 1;
        Find<Slider>("ring-size").Value = 90;
        Find<TextBox>("ring-name").Text = "工作";
        await Settle();
        if (Draft().Name(0) != "工作" || before.SequenceEqual(Pixels("dark")))
            throw new InvalidOperationException("Ring shape, size or name edit did not reach the draft and live preview.");
        await Invoke("duplicate");
        if (Draft().Count != 2) throw new InvalidOperationException("Did not duplicate the ring.");
        Tab(1);
        Find<ComboBox>("ring-outer").SelectedIndex = 1;
        await Settle();
        Find<ComboBox>("ring-onCharge").SelectedIndex = 3;
        Find<ComboBox>("ring-scenario").SelectedIndex = 1;
        await Settle();
        if (width == 1920) await UiLayoutProbe.CaptureAsync(_root, Path.Combine(outputDirectory, "status-ring-battery.png"));
        Find<ComboBox>("ring-outer").SelectedIndex = 2;
        await Settle();
        if (Find<ComboBox>("ring-device").Items.Count == 0 || Find<ComboBox>("ring-deviceRight").Items.Count == 0)
            throw new InvalidOperationException("Automatic device selectors unavailable.");
        Tab(2);
        Find<ComboBox>("ring-center").SelectedIndex = 1;
        Find<ComboBox>("ring-scenario").SelectedIndex = 5;
        await Settle();
        var ethernet = Pixels("dark");
        if (width == 1920) await UiLayoutProbe.CaptureAsync(_root, Path.Combine(outputDirectory, "status-ring-wired.png"));
        Find<ToggleSwitch>("ring-wiredWifi").IsOn = true;
        await Settle();
        if (ethernet.SequenceEqual(Pixels("dark")))
            throw new InvalidOperationException("Wired preview ignored the Wi-Fi icon override.");
        Find<ToggleSwitch>("ring-wiredWifi").IsOn = false;
        await Settle();
        if (!ethernet.SequenceEqual(Pixels("dark")))
            throw new InvalidOperationException("Ethernet icon was not restored.");
        Find<ComboBox>("ring-center").SelectedIndex = 8;
        await Settle();
        Find<TextBox>("ring-symbol").Text = "★";
        await Settle();
        Tab(3);
        Find<ComboBox>("ring-footer").SelectedIndex = 4;
        await Settle();
        Find<ComboBox>("ring-footerMetric").SelectedIndex = 1;
        Find<ComboBox>("ring-metricStyle").SelectedIndex = 0;
        Find<ComboBox>("ring-footer").SelectedIndex = 1;
        Find<ComboBox>("ring-volumeStyle").SelectedIndex = 1;
        Find<ComboBox>("ring-footer").SelectedIndex = 4;
        if (Find<ComboBox>("ring-metricStyle").SelectedIndex != 0)
            throw new InvalidOperationException("Footer styles leaked across sources.");
        Tab(4);
        Find<ComboBox>("ring-click").SelectedIndex = 2;
        await Invoke("earlier");
        var draft = Draft();
        if (draft.Count != 2 || draft.Name(1) != "工作" || draft[0]["symbol"]?.ToString() != "★" ||
            draft[0]["click"]?.ToString() != "2" || draft[0]["footerMetric"]?.ToString() != "1" ||
            draft[0]["onCharge"]?.ToString() != "3" || draft[0]["outer"]?.ToString() != "2")
            throw new InvalidOperationException("An edit or a hidden setting did not survive reordering.");
        if (!JsonNode.DeepEquals(RingPresets.Import(draft.Encode()), JsonNode.Parse(draft.Encode())))
            throw new InvalidOperationException("Ring export/import did not round-trip.");
        if (width == 1920) await CheckRingImportAndIconAsync();
        foreach (var preset in RingPresets.All)
            if (!RingPreview.IsValid(RingDocument.Single(preset.Design)))
                throw new InvalidOperationException("Invalid ring preset " + preset.Name);
        ShowPage("taskbar");
        await Settle();
        if (VisualTree.Walk(_root).OfType<Image>().Count(image => Equals(image.Tag, "TaskbarStatusRing")) != 2)
            throw new InvalidOperationException("The layout and ring previews disagree.");
        _ringIndex = _ringSegment = _ringScenario = 0;
        return new { kind = "statusRingDesigner", width, instances = draft.Count, presets = RingPresets.All.Count, png = screenshot };
    }

    private static async Task CheckRingImportAndIconAsync()
    {
        const string sample = """
            {"instances":[{"content":{"lines":{}}},{"name":"Network","nameOverride":"网速","isEnabled":false,
              "content":{"ring":{"outerRingContent":"hardwareMonitor","batteryStatusColors":{"charging":"preset:mint"},
              "hardwareRingConfiguration":{"overrides":["downloadSpeed",{"displayMinimum":0,"displayMaximum":1000,"warningThreshold":0,"criticalThreshold":0},
              "fan",{"displayMinimum":0,"displayMaximum":0,"warningThreshold":3000,"criticalThreshold":5000}]},
              "centerCustomIcon":{"source":{"sfSymbol":{"_0":"fanblades"}}}}}}]}
            """;
        var import = RingPresets.Import(sample)["items"]!.AsArray();
        var ring = import.Single()!.AsObject();
        if (ring["name"]?.ToString() != "网速" || ring["chargingColor"] is null || ring["symbol"] is null ||
            ring["ranges"]?["8"]?[1]?.ToString() != "122070" || ring["ranges"]?["17"]?[1]?.ToString() != "6000")
            throw new InvalidOperationException("Status Trio names, palette, symbols or ranges did not transfer.");
        using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8, Windows.Graphics.Imaging.BitmapAlphaMode.Straight,
            2, 1, 96, 96, [24, 48, 90, 255, 24, 48, 90, 255]);
        await encoder.FlushAsync();
        var icon = await RingImagePicker.DecodeAsync(stream);
        var raw = Convert.FromBase64String(icon);
        if (raw.Length != 4096 || raw[3] != 0 || raw[(16 * 32 + 16) * 4 + 3] == 0)
            throw new InvalidOperationException("Custom icon lost its aspect ratio or alpha.");
        var icons = new RingDocument("");
        icons.Items.Clear();
        for (int i = 0; i < 20; i++)
            icons.Items.Add(new JsonObject { ["bitmap"] = icon, ["center"] = 8, ["tint"] = false });
        if (!RingPreview.IsValid(icons.Encode()) || RingPreview.Paint(icons.Encode(), 19, 48, false) is null)
            throw new InvalidOperationException("A full set of custom icons was not accepted.");
        icons.Items.Add(new JsonObject());
        if (RingPreview.IsValid(icons.Encode())) throw new InvalidOperationException("The 20-ring limit was not enforced.");
    }
}
