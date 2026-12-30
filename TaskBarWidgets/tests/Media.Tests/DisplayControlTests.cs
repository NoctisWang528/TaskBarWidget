using System.IO;
using System.Text.Json;
using TaskbarLyrics.App;
using TaskBarWidgets.Media.DisplayControl;
using Xunit;

namespace TaskBarWidgets.Media.Tests;

public sealed class DisplayControlTests
{
    [Fact]
    public async Task DisplayCommandsPersistTypedValuesAndReturnUpdatedSettings()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var store = new SettingsStore(Path.Combine(directory.FullName, "settings.json"));
            var settings = new AppSettings();
            DisplayControlService? current = null;
            using var service = new DisplayControlService(() => settings, updated =>
            {
                if (!store.Save(updated, out _)) return false;
                settings = store.Load();
                current!.ApplyConfiguration(settings.DisplayControl);
                return true;
            }, () => { }, action => { action(); return Task.CompletedTask; },
                Path.Combine(directory.FullName, "state.json"), directory.FullName);
            current = service;
            // No Start(), monitor discovery or hardware writes in this fixture.
            Task<object> Send(object command) =>
                service.ExecuteUiCommandAsync(JsonSerializer.SerializeToElement(command), CancellationToken.None);
            foreach (var value in new[] { true, false })
            {
                await Send(new { action = "setMonitorOption", monitorId = "fixture", option = "enableRefreshRate", value });
                var monitor = Assert.Single(settings.DisplayControl.Monitors);
                Assert.Equal(value, monitor.EnableRefreshRate);
                await Send(new { action = "setMonitorOption", monitorId = "fixture", option = "enableContrast", value });
                Assert.Equal(value, Assert.Single(settings.DisplayControl.Monitors).EnableContrast);
                var reply = await Send(new { action = "setOption", option = "showIdentifyMonitorsButton", value = !value });
                Assert.Equal(!value, JsonSerializer.SerializeToElement(reply).GetProperty("options")
                    .GetProperty("showIdentifyMonitorsButton").GetBoolean());
            }
            await Send(new { action = "setOption", option = "monitorRefreshDelaySeconds", value = 12 });
            Assert.Equal(12, settings.DisplayControl.MonitorRefreshDelaySeconds);
            await service.ExecuteCardCommandAsync(JsonSerializer.SerializeToElement(new
                { action = "setOption", option = "linkedLevelsActive", value = true }), CancellationToken.None);
            Assert.True(settings.DisplayControl.LinkedLevelsActive);
            Assert.Same(service.BuildCardSnapshot(), service.BuildCardSnapshot());
            var before = service.BuildCardSnapshot();
            await Send(new { action = "saveProfile", name = "Offline",
                monitorSettings = new[] { new { monitorId = "offline", brightness = 55 } } });
            Assert.NotSame(before, service.BuildCardSnapshot());
            var profileId = Assert.Single(settings.DisplayControl.Profiles).Id;
            await Assert.ThrowsAsync<InvalidOperationException>(() => Send(new { action = "applyProfile", profileId }));
            Assert.True(settings.DisplayControl.LinkedLevelsActive);
            var response = await service.ExecuteCardCommandAsync(JsonSerializer.SerializeToElement(
                new { action = "applyProfile", profileId }), CancellationToken.None);
            Assert.Contains("未应用", JsonSerializer.SerializeToElement(response).GetProperty("status").GetString());
            Assert.True(settings.DisplayControl.LinkedLevelsActive);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void MonitorCapabilitiesKeepInputChoicesWhenVendorSuppliesAName()
    {
        var caps = MccsCapabilitiesParser.Parse(
            "(model(Test) vcp(10 12 60(0F 11 12) D6(01 04)) vcpname(60(Source)) mccs_ver(2.2))");
        Assert.True(caps.GetVcpCodeInfo(0x10)!.IsContinuous);
        Assert.Equal("Source", caps.GetVcpCodeInfo(0x60)!.Name);
        Assert.Equal(new[] { 0x0F, 0x11, 0x12 }, caps.GetSupportedValues(0x60));
        Assert.Equal(new[] { 1, 4 }, caps.GetSupportedValues(0xD6));
        Assert.False(caps.SupportsVcpCode(0x14));
        var missingValues = MccsCapabilitiesParser.Parse("(vcp(10 14 60 D6))");
        foreach (byte code in new byte[] { 0x14, 0x60, 0xD6 })
        {
            Assert.False(missingValues.GetVcpCodeInfo(code)!.IsContinuous);
            Assert.Empty(missingValues.GetSupportedValues(code)!);
        }
    }

    [Fact]
    public void DisplayPreferencesSurviveNormalizationWithoutEnablingStartupWrites()
    {
        var settings = new AppSettings
        {
            QuickCardEnabled = new() { ["display"] = false },
            QuickCardColumns = new() { ["display"] = 1 },
            DisplayControl = new() { ExcludedFromSyncMonitorIds = [" A ", "a", "", "B"] }
        };
        settings.NormalizeQuickCards();
        Assert.False(settings.QuickCardEnabled["display"]);
        Assert.Equal(1, settings.QuickCardColumns["display"]);
        Assert.False(settings.DisplayControl.RestoreSettingsOnStartup);
        settings.Clone().DisplayControl.ExcludedFromSyncMonitorIds.Clear();
        Assert.Equal(new[] { "A", "B" }, settings.DisplayControl.ExcludedFromSyncMonitorIds);
    }
}
