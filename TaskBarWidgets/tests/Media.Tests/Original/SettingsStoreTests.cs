using System.IO;
using Xunit;

namespace TaskbarLyrics.App.Tests;

public sealed class SettingsStoreTests
{
    [Fact]
    public void QuickCardsRepairInvalidColumnsWithoutMovingExplicitAssignments()
    {
        var settings = new AppSettings
        {
            QuickCardOrder = ["update", "media", "device", "media", "aiUsage", "unknown"],
            QuickCardColumns = new() { ["update"] = 0, ["media"] = 1, ["device"] = -1, ["weather"] = 0 },
            QuickCardEnabled = new() { ["update"] = true, ["media"] = false, ["weather"] = false }
        };
        for (var pass = 0; pass < 2; pass++)
        {
            settings.NormalizeQuickCards();
            Assert.Equal(["aiUsage", "weather", "traffic", "display", "media", "device", "peripheralBattery"], settings.QuickCardOrder);
            Assert.Equal([0, 0, 0, 0, 1, 1, 1], settings.QuickCardOrder.Select(id => settings.QuickCardColumns[id]));
            Assert.Equal(settings.QuickCardOrder.Order(), settings.QuickCardColumns.Keys.Order());
            Assert.Equal(settings.QuickCardOrder.Order(), settings.QuickCardEnabled.Keys.Order());
            Assert.False(settings.QuickCardEnabled["media"]);
            Assert.False(settings.QuickCardEnabled["weather"]);
            Assert.True(settings.QuickCardEnabled["device"]);
        }
    }

    [Theory]
    [InlineData(50, 0, 50, 0)]
    [InlineData(150, 30, 150, 30)]
    [InlineData(175, 60, 175, 60)]
    [InlineData(200, 90, 200, 90)]
    [InlineData(225, 120, 225, 120)]
    [InlineData(250, 144, 250, 144)]
    [InlineData(275, 165, 275, 165)]
    [InlineData(300, 240, 300, 240)]
    [InlineData(int.MinValue, -1, 50, 0)]
    [InlineData(49, 59, 50, 0)]
    [InlineData(301, 241, 300, 0)]
    [InlineData(int.MaxValue, int.MaxValue, 300, 0)]
    public void QuickCardsRoundTripAndNormalizeUnknownValues(
        int speedPercent, int fps, int expectedSpeedPercent, int expectedFps)
    {
        var directory = Path.Combine(AppContext.BaseDirectory, $"settings-store-{Guid.NewGuid():N}");
        var filePath = Path.Combine(directory, "settings.json");
        Directory.CreateDirectory(directory);
        try
        {
            var settings = new AppSettings
            {
                QuickCardOrder = ["media", "unknown", "weather", "media"],
                QuickCardEnabled = new Dictionary<string, bool>(StringComparer.Ordinal)
                {
                    ["media"] = false,
                    ["weather"] = true,
                    ["unknown"] = true
                },
                QuickCardResourceMode = QuickCardResourceMode.OnDemand,
                QuickCardAnimationSpeedPercent = speedPercent,
                QuickCardAnimationFps = fps,
                CardFontFamily = "Segoe UI",
                CardMicaTintOpacity = 0.34,
                CardMicaLuminosityOpacity = 0.50,
                CardMicaDarkTintOpacity = 0.22,
                CardMicaDarkLuminosityOpacity = 0.40
            };
            var clone = settings.Clone();
            Assert.Equal(speedPercent, clone.QuickCardAnimationSpeedPercent);
            Assert.Equal(fps, clone.QuickCardAnimationFps);
            var store = new SettingsStore(filePath);
            Assert.True(store.Save(settings, out var failure), failure);
            Assert.Equal(expectedSpeedPercent, settings.QuickCardAnimationSpeedPercent);
            Assert.Equal(expectedFps, settings.QuickCardAnimationFps);
            var loaded = store.Load();
            Assert.Equal(expectedSpeedPercent, loaded.QuickCardAnimationSpeedPercent);
            Assert.Equal(expectedFps, loaded.QuickCardAnimationFps);
            Assert.Equal(["media", "traffic", "display", "weather", "device", "peripheralBattery", "aiUsage"], loaded.QuickCardOrder);
            Assert.True(loaded.QuickCardEnabled["display"]);
            Assert.True(loaded.QuickCardEnabled["aiUsage"]);
            Assert.All(loaded.AiUsageEnabledServices.Values, enabled => Assert.False(enabled));
            Assert.False(loaded.QuickCardEnabled["media"]);
            Assert.True(loaded.QuickCardEnabled["weather"]);
            Assert.True(loaded.QuickCardEnabled["traffic"]);
            Assert.False(loaded.QuickCardEnabled.ContainsKey("unknown"));
            Assert.Equal(QuickCardResourceMode.OnDemand, loaded.QuickCardResourceMode);
            Assert.Equal("Segoe UI", loaded.CardFontFamily);
            Assert.Equal(0.34, loaded.CardMicaTintOpacity, 6);
            Assert.Equal(0.50, loaded.CardMicaLuminosityOpacity, 6);
            Assert.Equal(0.22, loaded.CardMicaDarkTintOpacity, 6);
            Assert.Equal(0.40, loaded.CardMicaDarkLuminosityOpacity, 6);
            Assert.True(loaded.CardMicaVivid);

            // Exercise load normalization independently of Save's normalization.
            File.WriteAllText(filePath, System.Text.Json.JsonSerializer.Serialize(clone));
            loaded = store.Load();
            Assert.Equal(expectedSpeedPercent, loaded.QuickCardAnimationSpeedPercent);
            Assert.Equal(expectedFps, loaded.QuickCardAnimationFps);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(false, 0.45, 0.90, 0.30, 0.60)]
    [InlineData(true, 0.0, 0.0, 0.0, 0.0)]
    [InlineData(false, 0.0, 0.0, 0.0, 0.0)]
    [InlineData(true, 1.0, 1.0, 1.0, 1.0)]
    [InlineData(false, 1.0, 1.0, 1.0, 1.0)]
    [InlineData(true, 0.0, 1.0, 1.0, 0.0)]
    [InlineData(false, 1.0, 0.0, 0.0, 1.0)]
    public void VividMicaSwitchRoundTripsWithoutResettingTunedValues(
        bool vivid, double lightTint, double lightLuminosity, double darkTint, double darkLuminosity)
    {
        var directory = Path.Combine(AppContext.BaseDirectory, $"settings-store-{Guid.NewGuid():N}");
        var filePath = Path.Combine(directory, "settings.json");
        Directory.CreateDirectory(directory);
        try
        {
            var settings = new AppSettings
            {
                CardMicaVivid = vivid,
                CardMicaTintOpacity = lightTint,
                CardMicaLuminosityOpacity = lightLuminosity,
                CardMicaDarkTintOpacity = darkTint,
                CardMicaDarkLuminosityOpacity = darkLuminosity
            };
            Assert.True(new SettingsStore(filePath).Save(settings, out var failure), failure);
            var loaded = new SettingsStore(filePath).Load();
            Assert.Equal(vivid, loaded.CardMicaVivid);
            Assert.Equal(lightTint, loaded.CardMicaTintOpacity, 6);
            Assert.Equal(lightLuminosity, loaded.CardMicaLuminosityOpacity, 6);
            Assert.Equal(darkTint, loaded.CardMicaDarkTintOpacity, 6);
            Assert.Equal(darkLuminosity, loaded.CardMicaDarkLuminosityOpacity, 6);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FirstInstallUsesFixedLightAndDarkMicaDefaults(bool systemUsesLightTheme)
    {
        var directory = Path.Combine(AppContext.BaseDirectory, $"settings-store-{Guid.NewGuid():N}");
        var filePath = Path.Combine(directory, "settings.json");

        try
        {
            var loaded = new SettingsStore(filePath).Load(systemUsesLightTheme);
            Assert.Equal(150, loaded.QuickCardAnimationSpeedPercent);
            Assert.Equal(0, loaded.QuickCardAnimationFps);

            Assert.Equal(0.10, loaded.CardMicaTintOpacity, 6);
            Assert.Equal(0.85, loaded.CardMicaLuminosityOpacity, 6);
            Assert.Equal(0.15, loaded.CardMicaDarkTintOpacity, 6);
            Assert.Equal(0.90, loaded.CardMicaDarkLuminosityOpacity, 6);
            Assert.True(loaded.CardMicaVivid);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"ToolWindowTheme\":1}")]
    [InlineData("{\"ToolWindowTheme\":2}")]
    [InlineData("{\"CardMicaVivid\":true}")]
    [InlineData("{\"CardMicaTintOpacity\":\"invalid\",\"CardMicaLuminosityOpacity\":0.50}")]
    public void MissingOrInvalidLegacyMicaFieldsUseNewDefaults(string json)
    {
        var directory = Path.Combine(AppContext.BaseDirectory, $"settings-store-{Guid.NewGuid():N}");
        var filePath = Path.Combine(directory, "settings.json");
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(filePath, json);
            var loaded = new SettingsStore(filePath).Load();
            Assert.Equal(0.10, loaded.CardMicaTintOpacity, 6);
            Assert.Equal(0.85, loaded.CardMicaLuminosityOpacity, 6);
            Assert.Equal(0.15, loaded.CardMicaDarkTintOpacity, 6);
            Assert.Equal(0.90, loaded.CardMicaDarkLuminosityOpacity, 6);
            Assert.True(loaded.CardMicaVivid);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("\"CardMicaVivid\":true,")]
    [InlineData("\"CardMicaVivid\":false,")]
    public void ExplicitMaximumMicaValuesSurviveLegacyDarkMigration(string switchField)
    {
        var directory = Path.Combine(AppContext.BaseDirectory, $"settings-store-{Guid.NewGuid():N}");
        var filePath = Path.Combine(directory, "settings.json");
        Directory.CreateDirectory(directory);

        try
        {
            File.WriteAllText(filePath, "{" + switchField + "\"CardMicaTintOpacity\":1.0,\"CardMicaLuminosityOpacity\":1.0}");
            var loaded = new SettingsStore(filePath).Load();

            Assert.Equal(1.0, loaded.CardMicaTintOpacity, 6);
            Assert.Equal(1.0, loaded.CardMicaLuminosityOpacity, 6);
            Assert.Equal(0.98, loaded.CardMicaDarkTintOpacity, 6);
            Assert.Equal(0.98, loaded.CardMicaDarkLuminosityOpacity, 6);
            Assert.Equal(!switchField.Contains("false", StringComparison.Ordinal), loaded.CardMicaVivid);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void MissingVividSwitchPreservesExplicitOpacitiesThroughSaveAndReload()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, $"settings-store-{Guid.NewGuid():N}");
        var filePath = Path.Combine(directory, "settings.json");
        Directory.CreateDirectory(directory);

        try
        {
            const string legacy = "{\"CardMicaTintOpacity\":0.45,\"CardMicaLuminosityOpacity\":0.90,\"CardMicaDarkTintOpacity\":0.30,\"CardMicaDarkLuminosityOpacity\":0.60}";
            File.WriteAllText(filePath, legacy);
            var store = new SettingsStore(filePath);
            var loaded = store.Load();

            Assert.Equal(0.45, loaded.CardMicaTintOpacity, 6);
            Assert.Equal(0.90, loaded.CardMicaLuminosityOpacity, 6);
            Assert.Equal(0.30, loaded.CardMicaDarkTintOpacity, 6);
            Assert.Equal(0.60, loaded.CardMicaDarkLuminosityOpacity, 6);
            Assert.True(loaded.CardMicaVivid);
            Assert.Equal(legacy, File.ReadAllText(filePath));

            Assert.True(store.Save(loaded, out var failure), failure);
            var saved = File.ReadAllText(filePath);
            Assert.Contains("\"CardMicaVivid\": true", saved, StringComparison.Ordinal);
            Assert.Contains("\"CardMicaTintOpacity\": 0.45", saved, StringComparison.Ordinal);
            var reloaded = store.Load();
            Assert.True(reloaded.CardMicaVivid);
            Assert.Equal(0.45, reloaded.CardMicaTintOpacity, 6);
            Assert.Equal(0.90, reloaded.CardMicaLuminosityOpacity, 6);
            Assert.Equal(0.30, reloaded.CardMicaDarkTintOpacity, 6);
            Assert.Equal(0.60, reloaded.CardMicaDarkLuminosityOpacity, 6);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("\"CardMicaVivid\":true,")]
    public void CustomLegacyMicaValuesKeepLightColorsAndMigrateTheOldDarkOffset(string switchField)
    {
        var directory = Path.Combine(AppContext.BaseDirectory, $"settings-store-{Guid.NewGuid():N}");
        var filePath = Path.Combine(directory, "settings.json");
        Directory.CreateDirectory(directory);

        try
        {
            File.WriteAllText(filePath, "{" + switchField + "\"CardMicaTintOpacity\":0.34,\"CardMicaLuminosityOpacity\":0.50}");
            var loaded = new SettingsStore(filePath).Load();

            Assert.Equal(0.34, loaded.CardMicaTintOpacity, 6);
            Assert.Equal(0.50, loaded.CardMicaLuminosityOpacity, 6);
            Assert.Equal(0.32, loaded.CardMicaDarkTintOpacity, 6);
            Assert.Equal(0.48, loaded.CardMicaDarkLuminosityOpacity, 6);
            Assert.True(loaded.CardMicaVivid);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("{\"CardMicaTintOpacity\":0.20}", 0.20, 0.85, 0.18, 0.90)]
    [InlineData("{\"CardMicaLuminosityOpacity\":0.50}", 0.10, 0.50, 0.15, 0.48)]
    [InlineData("{\"CardMicaDarkTintOpacity\":0.0}", 0.10, 0.85, 0.0, 0.90)]
    [InlineData("{\"CardMicaDarkLuminosityOpacity\":1.0}", 0.10, 0.85, 0.15, 1.0)]
    [InlineData("{\"CardMicaTintOpacity\":0.20,\"CardMicaDarkTintOpacity\":0.70}", 0.20, 0.85, 0.70, 0.90)]
    [InlineData("{\"CardMicaLuminosityOpacity\":0.50,\"CardMicaDarkLuminosityOpacity\":0.70}", 0.10, 0.50, 0.15, 0.70)]
    [InlineData("{\"CardMicaVivid\":true,\"CardMicaTintOpacity\":1.0,\"CardMicaDarkLuminosityOpacity\":0.0}", 1.0, 0.85, 0.98, 0.0)]
    [InlineData("{\"CardMicaVivid\":true,\"CardMicaLuminosityOpacity\":0.0,\"CardMicaDarkTintOpacity\":1.0}", 0.10, 0.0, 1.0, 0.0)]
    [InlineData("{\"CardMicaTintOpacity\":1.0,\"CardMicaLuminosityOpacity\":1.0,\"CardMicaDarkTintOpacity\":1.0,\"CardMicaDarkLuminosityOpacity\":1.0}", 1.0, 1.0, 1.0, 1.0)]
    public void MissingMicaFieldsMigrateIndependentlyAndRemainStableAfterSave(
        string json, double lightTint, double lightLuminosity, double darkTint, double darkLuminosity)
    {
        var directory = Path.Combine(AppContext.BaseDirectory, $"settings-store-{Guid.NewGuid():N}");
        var filePath = Path.Combine(directory, "settings.json");
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(filePath, json);
            var store = new SettingsStore(filePath);
            var loaded = store.Load();
            Assert.True(loaded.CardMicaVivid);
            Assert.Equal(lightTint, loaded.CardMicaTintOpacity, 6);
            Assert.Equal(lightLuminosity, loaded.CardMicaLuminosityOpacity, 6);
            Assert.Equal(darkTint, loaded.CardMicaDarkTintOpacity, 6);
            Assert.Equal(darkLuminosity, loaded.CardMicaDarkLuminosityOpacity, 6);
            Assert.Equal(json, File.ReadAllText(filePath));

            Assert.True(store.Save(loaded, out var failure), failure);
            var reloaded = new SettingsStore(filePath).Load();
            Assert.True(reloaded.CardMicaVivid);
            Assert.Equal(lightTint, reloaded.CardMicaTintOpacity, 6);
            Assert.Equal(lightLuminosity, reloaded.CardMicaLuminosityOpacity, 6);
            Assert.Equal(darkTint, reloaded.CardMicaDarkTintOpacity, 6);
            Assert.Equal(darkLuminosity, reloaded.CardMicaDarkLuminosityOpacity, 6);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("{\"CardMicaVivid\":true,\"CardMicaTintOpacity\":-1,\"CardMicaLuminosityOpacity\":2}", 0.0, 1.0, 0.0, 1.0)]
    [InlineData("{\"CardMicaVivid\":true,\"CardMicaTintOpacity\":0.01,\"CardMicaLuminosityOpacity\":0.02}", 0.01, 0.02, 0.0, 0.0)]
    [InlineData("{\"CardMicaVivid\":true,\"CardMicaTintOpacity\":0.34,\"CardMicaLuminosityOpacity\":0.50,\"CardMicaDarkTintOpacity\":2,\"CardMicaDarkLuminosityOpacity\":-1}", 0.34, 0.50, 1.0, 0.0)]
    public void LegacyAndExplicitDarkMicaValuesAreClamped(
        string json,
        double lightTint,
        double lightLuminosity,
        double darkTint,
        double darkLuminosity)
    {
        var directory = Path.Combine(AppContext.BaseDirectory, $"settings-store-{Guid.NewGuid():N}");
        var filePath = Path.Combine(directory, "settings.json");
        Directory.CreateDirectory(directory);

        try
        {
            File.WriteAllText(filePath, json);
            var loaded = new SettingsStore(filePath).Load();

            Assert.Equal(lightTint, loaded.CardMicaTintOpacity, 6);
            Assert.Equal(lightLuminosity, loaded.CardMicaLuminosityOpacity, 6);
            Assert.Equal(darkTint, loaded.CardMicaDarkTintOpacity, 6);
            Assert.Equal(darkLuminosity, loaded.CardMicaDarkLuminosityOpacity, 6);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void ExplicitDarkMicaFieldsTakePrecedenceOverLegacyMigration()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, $"settings-store-{Guid.NewGuid():N}");
        var filePath = Path.Combine(directory, "settings.json");
        Directory.CreateDirectory(directory);

        try
        {
            File.WriteAllText(
                filePath,
                "{\"CardMicaVivid\":true,\"CardMicaTintOpacity\":0.34,\"CardMicaLuminosityOpacity\":0.50,\"CardMicaDarkTintOpacity\":0.22,\"CardMicaDarkLuminosityOpacity\":0.40}");
            var loaded = new SettingsStore(filePath).Load();

            Assert.Equal(0.34, loaded.CardMicaTintOpacity, 6);
            Assert.Equal(0.50, loaded.CardMicaLuminosityOpacity, 6);
            Assert.Equal(0.22, loaded.CardMicaDarkTintOpacity, 6);
            Assert.Equal(0.40, loaded.CardMicaDarkLuminosityOpacity, 6);
            Assert.True(loaded.CardMicaVivid);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void LegacyMigrationStaysInMemoryUntilTheNextSave()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, $"settings-store-{Guid.NewGuid():N}");
        var filePath = Path.Combine(directory, "settings.json");
        Directory.CreateDirectory(directory);
        const string legacy = "{\"CardMicaTintOpacity\":1.0,\"CardMicaLuminosityOpacity\":1.0}";

        try
        {
            File.WriteAllText(filePath, legacy);
            var store = new SettingsStore(filePath);
            var loaded = store.Load();

            Assert.Equal(legacy, File.ReadAllText(filePath));
            Assert.DoesNotContain("CardMicaDarkTintOpacity", File.ReadAllText(filePath), StringComparison.Ordinal);

            Assert.True(store.Save(loaded, out var failure), failure);
            var saved = File.ReadAllText(filePath);
            Assert.Contains("\"CardMicaVivid\": true", saved, StringComparison.Ordinal);
            Assert.Contains("\"CardMicaTintOpacity\": 1", saved, StringComparison.Ordinal);
            Assert.Contains("\"CardMicaLuminosityOpacity\": 1", saved, StringComparison.Ordinal);
            Assert.Contains("\"CardMicaDarkTintOpacity\": 0.98", saved, StringComparison.Ordinal);
            Assert.Contains("\"CardMicaDarkLuminosityOpacity\": 0.98", saved, StringComparison.Ordinal);
            var reloaded = store.Load();
            Assert.Equal(1.0, reloaded.CardMicaTintOpacity, 6);
            Assert.Equal(1.0, reloaded.CardMicaLuminosityOpacity, 6);
            Assert.Equal(0.98, reloaded.CardMicaDarkTintOpacity, 6);
            Assert.Equal(0.98, reloaded.CardMicaDarkLuminosityOpacity, 6);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void ExistingSettingsWithoutQuickCardsEnableWeatherCard()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, $"settings-store-{Guid.NewGuid():N}");
        var filePath = Path.Combine(directory, "settings.json");
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(filePath, "{\"EnableWordScanning\":false}");
            var loaded = new SettingsStore(filePath).Load();
            Assert.True(loaded.QuickCardEnabled["weather"]);
            Assert.True(loaded.QuickCardEnabled["traffic"]);
            Assert.True(loaded.QuickCardEnabled["device"]);
            Assert.True(loaded.QuickCardEnabled["media"]);
            Assert.Equal(["weather", "device", "display", "traffic", "media", "peripheralBattery", "aiUsage"], loaded.QuickCardOrder);
            Assert.True(loaded.QuickCardEnabled["display"]);
            Assert.True(loaded.QuickCardEnabled["aiUsage"]);
            Assert.All(loaded.AiUsageEnabledServices.Values, enabled => Assert.False(enabled));
            Assert.Equal(150, loaded.QuickCardAnimationSpeedPercent);
            Assert.Equal(0, loaded.QuickCardAnimationFps);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void SaveDropsLegacyWeatherModuleConfiguration()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, $"settings-store-{Guid.NewGuid():N}");
        var filePath = Path.Combine(directory, "settings.json");
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(filePath, "{\"WeatherCardModules\":{\"current\":false,\"unknown\":true}}");
            var store = new SettingsStore(filePath);
            var loaded = store.Load();
            Assert.True(store.Save(loaded, out var failure), failure);
            var saved = File.ReadAllText(filePath);
            Assert.DoesNotContain("WeatherCardModules", saved, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("{}", true)]
    [InlineData("{\"EnableWordScanning\":false}", false)]
    [InlineData("{\"EnableWordScanning\":true}", true)]
    public void LoadPreservesWordScanningDefaultAndExplicitValue(
        string json,
        bool expectedEnabled)
    {
        var directory = Path.Combine(AppContext.BaseDirectory, $"settings-store-{Guid.NewGuid():N}");
        var filePath = Path.Combine(directory, "settings.json");
        Directory.CreateDirectory(directory);

        try
        {
            File.WriteAllText(filePath, json);

            var loaded = new SettingsStore(filePath).Load();

            Assert.Equal(expectedEnabled, loaded.EnableWordScanning);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData("{}", true)]
    [InlineData("{\"AutoHideWhenNoPlayback\":false}", false)]
    [InlineData("{\"AutoHideWhenNoPlayback\":true}", true)]
    public void LoadPreservesAutoHideDefaultAndExplicitValue(
        string json,
        bool expectedEnabled)
    {
        var directory = Path.Combine(AppContext.BaseDirectory, $"settings-store-{Guid.NewGuid():N}");
        var filePath = Path.Combine(directory, "settings.json");
        Directory.CreateDirectory(directory);

        try
        {
            File.WriteAllText(filePath, json);

            var loaded = new SettingsStore(filePath).Load();

            Assert.Equal(expectedEnabled, loaded.AutoHideWhenNoPlayback);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData(0, ForegroundColorMode.Dark)]
    [InlineData(1, ForegroundColorMode.Light)]
    [InlineData(2, ForegroundColorMode.Custom)]
    public void LoadPreservesLegacyForegroundColorModeValues(
        int persistedValue,
        ForegroundColorMode expectedMode)
    {
        var directory = Path.Combine(AppContext.BaseDirectory, $"settings-store-{Guid.NewGuid():N}");
        var filePath = Path.Combine(directory, "settings.json");
        Directory.CreateDirectory(directory);

        try
        {
            File.WriteAllText(filePath, $"{{\"ForegroundColorMode\":{persistedValue}}}");

            var loaded = new SettingsStore(filePath).Load();

            Assert.Equal(expectedMode, loaded.ForegroundColorMode);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public void SavePersistsSystemForegroundColorModeAsTheNextEnumValue()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, $"settings-store-{Guid.NewGuid():N}");
        var filePath = Path.Combine(directory, "settings.json");
        Directory.CreateDirectory(directory);

        try
        {
            var settings = new AppSettings
            {
                ForegroundColorMode = ForegroundColorMode.System
            };

            Assert.True(new SettingsStore(filePath).Save(settings, out var failure), failure);
            Assert.Contains("\"ForegroundColorMode\": 3", File.ReadAllText(filePath), StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public void SaveReplacesTheSettingsFileWithoutLeavingTemporaryFiles()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, $"settings-store-{Guid.NewGuid():N}");
        var filePath = Path.Combine(directory, "settings.json");
        Directory.CreateDirectory(directory);

        try
        {
            var store = new SettingsStore(filePath);
            var settings = new AppSettings
            {
                FontSize = 28,
                ForegroundColor = "#FF336699",
                ShowCover = false
            };

            Assert.True(store.Save(settings, out var failure), failure);
            var loaded = store.Load();
            Assert.Equal(28, loaded.FontSize);
            Assert.Equal("#FF336699", loaded.ForegroundColor);
            Assert.False(loaded.ShowCover);
            Assert.Empty(Directory.EnumerateFiles(directory, ".settings.json.*.tmp"));
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public void LockedSettingsRetainTheirBytesAndReportWhichStepFailed()
    {
        if (!OperatingSystem.IsWindows()) return;
        var directory = Directory.CreateTempSubdirectory("tbw-save-lock-");
        try
        {
            var file = Path.Combine(directory.FullName, "settings.json");
            File.WriteAllText(file, "previous");
            var store = new SettingsStore(file);
            using (File.OpenRead(file))
            {
                Assert.False(store.Save(new AppSettings(), out var failure));
                Assert.Matches("^publish (IOException|UnauthorizedAccessException) 0x[0-9A-F]{8} .+", failure);
                Assert.Equal("previous", File.ReadAllText(file));
                Assert.Empty(directory.EnumerateFiles("*.tmp"));
            }
            Assert.True(store.Save(new AppSettings(), out var recovered), recovered);
            Assert.Null(recovered);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void SaveWhenTargetCannotBeReplacedReportsFailure()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, $"settings-store-{Guid.NewGuid():N}");
        var filePath = Path.Combine(directory, "settings.json");
        Directory.CreateDirectory(filePath);

        try
        {
            var saved = new SettingsStore(filePath).Save(new AppSettings());

            Assert.False(saved);
            Assert.Empty(Directory.EnumerateFiles(directory, ".settings.json.*.tmp"));
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public void LoadWhenSettingsJsonIsInvalidReturnsDefaultSettings()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, $"settings-store-{Guid.NewGuid():N}");
        var filePath = Path.Combine(directory, "settings.json");
        Directory.CreateDirectory(directory);

        try
        {
            File.WriteAllText(filePath, "{ invalid json }");

            var loaded = new SettingsStore(filePath).Load();

            Assert.Equal(new AppSettings().FontSize, loaded.FontSize);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public void LoadWithoutLayoutScaleUsesOneHundredPercentAndPreservesLegacyBaseValues()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, $"settings-store-{Guid.NewGuid():N}");
        var filePath = Path.Combine(directory, "settings.json");
        Directory.CreateDirectory(directory);

        try
        {
            File.WriteAllText(filePath, "{\"FontSize\":14.3,\"CoverSize\":34.3,\"UseSafeFontSizeRange\":false,\"UseSafeCoverSizeRange\":false}");

            var loaded = new SettingsStore(filePath).Load();

            Assert.Equal(14.3, loaded.FontSize);
            Assert.Equal(34.3, loaded.CoverSize);
            Assert.Equal(AppSettings.DefaultLyricsLayoutScalePercent, loaded.LyricsLayoutScalePercent);
            Assert.True(loaded.ShowCover);
            Assert.Equal(ForegroundColorMode.System, loaded.ForegroundColorMode);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public void LoadUndefinedLyricsTextAlignmentFallsBackToLeft()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, $"settings-store-{Guid.NewGuid():N}");
        var filePath = Path.Combine(directory, "settings.json");
        Directory.CreateDirectory(directory);

        try
        {
            File.WriteAllText(filePath, "{\"LyricsTextAlignment\":999}");

            var store = new SettingsStore(filePath);
            var loaded = store.Load();

            Assert.Equal(LyricsTextAlignment.Left, loaded.LyricsTextAlignment);
            Assert.True(store.Save(loaded, out var failure), failure);
            Assert.Contains("\"LyricsTextAlignment\": 0", File.ReadAllText(filePath), StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData(LyricsTextAlignment.Left)]
    [InlineData(LyricsTextAlignment.Center)]
    [InlineData(LyricsTextAlignment.Right)]
    public void SaveAndLoadRoundTripsLyricsTextAlignment(LyricsTextAlignment alignment)
    {
        var directory = Path.Combine(AppContext.BaseDirectory, $"settings-store-{Guid.NewGuid():N}");
        var filePath = Path.Combine(directory, "settings.json");
        Directory.CreateDirectory(directory);

        try
        {
            var store = new SettingsStore(filePath);
            Assert.True(store.Save(new AppSettings { LyricsTextAlignment = alignment }, out var failure), failure);

            Assert.Equal(alignment, store.Load().LyricsTextAlignment);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public void LoadClampsLayoutSettingsToExtendedHardBoundaries()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, $"settings-store-{Guid.NewGuid():N}");
        var filePath = Path.Combine(directory, "settings.json");
        Directory.CreateDirectory(directory);

        try
        {
            File.WriteAllText(filePath, "{\"FontSize\":200,\"CoverSize\":500,\"CoverGap\":500,\"CoverCornerRadius\":500,\"LyricsLayoutScalePercent\":500}");

            var loaded = new SettingsStore(filePath).Load();

            Assert.Equal(AppSettings.ExtendedFontSizeMax, loaded.FontSize);
            Assert.Equal(AppSettings.ExtendedCoverSizeMax, loaded.CoverSize);
            Assert.Equal(AppSettings.CoverGapMax, loaded.CoverGap);
            Assert.Equal(AppSettings.ExtendedCoverSizeMax / 2, loaded.CoverCornerRadius);
            Assert.Equal(AppSettings.MaximumLyricsLayoutScalePercent, loaded.LyricsLayoutScalePercent);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public void LoadMigratesLegacySpectrumSwitchAndSaveDropsLegacyFields()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, $"settings-store-{Guid.NewGuid():N}");
        var filePath = Path.Combine(directory, "settings.json");
        Directory.CreateDirectory(directory);

        try
        {
            File.WriteAllText(filePath, "{\"EnableSpectrum\":false,\"EnablePureMusicSpectrum\":true,\"ShowSpectrumWhenLyricsNotFound\":false}");
            var store = new SettingsStore(filePath);

            var loaded = store.Load();
            Assert.True(store.Save(loaded, out var failure), failure);

            Assert.Equal(SpectrumDisplayMode.Disabled, loaded.SpectrumDisplayMode);
            var saved = File.ReadAllText(filePath);
            Assert.DoesNotContain("EnableSpectrum", saved, StringComparison.Ordinal);
            Assert.DoesNotContain("EnablePureMusicSpectrum", saved, StringComparison.Ordinal);
            Assert.DoesNotContain("ShowSpectrumWhenLyricsNotFound", saved, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData("{\"SpectrumDisplayMode\":2}", SpectrumDisplayMode.Disabled, false)]
    [InlineData("{\"SpectrumDisplayMode\":2,\"SpectrumAudioAccessGranted\":true}", SpectrumDisplayMode.Always, true)]
    public void LoadMigratesSpectrumAudioAccessAndPreservesAuthorizedMode(
        string json,
        SpectrumDisplayMode expectedMode,
        bool expectedAccess)
    {
        var directory = Path.Combine(AppContext.BaseDirectory, $"settings-store-{Guid.NewGuid():N}");
        var filePath = Path.Combine(directory, "settings.json");
        Directory.CreateDirectory(directory);

        try
        {
            File.WriteAllText(filePath, json);

            var loaded = new SettingsStore(filePath).Load();

            Assert.Equal(expectedMode, loaded.SpectrumDisplayMode);
            Assert.Equal(expectedAccess, loaded.SpectrumAudioAccessGranted);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public void SaveWhenCalledConcurrentlyKeepsAValidSettingsFile()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, $"settings-store-{Guid.NewGuid():N}");
        var filePath = Path.Combine(directory, "settings.json");
        var fontSizes = Enumerable.Range(12, 16).Select(value => (double)value).ToArray();
        Directory.CreateDirectory(directory);

        try
        {
            Parallel.ForEach(fontSizes, fontSize =>
            {
                new SettingsStore(filePath).Save(new AppSettings { FontSize = fontSize });
            });

            var loaded = new SettingsStore(filePath).Load();
            Assert.Contains(loaded.FontSize, fontSizes);
            Assert.Empty(Directory.EnumerateFiles(directory, ".settings.json.*.tmp"));
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"SelectedDisplayIds\":null}")]
    public void LoadOldSettingsDefaultsToAllDisplays(string json)
    {
        var directory = Path.Combine(AppContext.BaseDirectory, $"settings-store-{Guid.NewGuid():N}");
        var filePath = Path.Combine(directory, "settings.json");
        Directory.CreateDirectory(directory);

        try
        {
            File.WriteAllText(filePath, json);

            var loaded = new SettingsStore(filePath).Load();

            Assert.Equal(LyricsDisplayMode.All, loaded.LyricsDisplayMode);
            Assert.Empty(loaded.SelectedDisplayIds);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public void SaveAndLoadRoundTripsSelectedDisplayIds()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, $"settings-store-{Guid.NewGuid():N}");
        var filePath = Path.Combine(directory, "settings.json");
        Directory.CreateDirectory(directory);

        try
        {
            var store = new SettingsStore(filePath);
            var settings = new AppSettings
            {
                LyricsDisplayMode = LyricsDisplayMode.Selected,
                SelectedDisplayIds = [" display-a ", "DISPLAY-A", "display-b"]
            };

            Assert.True(store.Save(settings, out var failure), failure);
            var loaded = store.Load();

            Assert.Equal(LyricsDisplayMode.Selected, loaded.LyricsDisplayMode);
            Assert.Equal(["display-a", "display-b"], loaded.SelectedDisplayIds);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public void LoadMigratesLegacyEmbeddedPresentationToSharedWindowLayout()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, $"settings-store-{Guid.NewGuid():N}");
        var filePath = Path.Combine(directory, "settings.json");
        Directory.CreateDirectory(directory);

        try
        {
            File.WriteAllText(
                filePath,
                "{\"TaskbarEmbeddingEnabled\":true,\"EmbeddedTaskbarWidth\":500,\"EmbeddedTaskbarHorizontalOffset\":12,\"EmbeddedTaskbarVerticalOffset\":-4,\"LyricsLayoutScalePercent\":125}");

            var store = new SettingsStore(filePath);
            var loaded = store.Load();

            Assert.False(loaded.UseFloatingWindow);
            Assert.Equal(400, loaded.WindowWidth);
            Assert.Equal(12, loaded.XOffset);
            Assert.Equal(-4, loaded.YOffset);

            Assert.True(store.Save(loaded, out var failure), failure);
            var saved = File.ReadAllText(filePath);
            Assert.Contains("\"UseFloatingWindow\": false", saved, StringComparison.Ordinal);
            Assert.Contains("\"WindowWidth\": 400", saved, StringComparison.Ordinal);
            Assert.DoesNotContain("TaskbarEmbeddingEnabled", saved, StringComparison.Ordinal);
            Assert.DoesNotContain("EmbeddedTaskbarWidth", saved, StringComparison.Ordinal);
            Assert.DoesNotContain("EmbeddedTaskbarHorizontalOffset", saved, StringComparison.Ordinal);
            Assert.DoesNotContain("EmbeddedTaskbarVerticalOffset", saved, StringComparison.Ordinal);

            var roundTripped = store.Load();
            Assert.False(roundTripped.UseFloatingWindow);
            Assert.Equal(loaded.WindowWidth, roundTripped.WindowWidth);
            Assert.Equal(loaded.XOffset, roundTripped.XOffset);
            Assert.Equal(loaded.YOffset, roundTripped.YOffset);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public void LoadMigratesLegacyFloatingPresentationAndPreservesSharedLayout()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, $"settings-store-{Guid.NewGuid():N}");
        var filePath = Path.Combine(directory, "settings.json");
        Directory.CreateDirectory(directory);

        try
        {
            File.WriteAllText(
                filePath,
                "{\"TaskbarEmbeddingEnabled\":false,\"WindowWidth\":100,\"XOffset\":-36,\"YOffset\":18}");

            var store = new SettingsStore(filePath);
            var loaded = store.Load();

            Assert.True(loaded.UseFloatingWindow);
            Assert.Equal(100, loaded.WindowWidth);
            Assert.Equal(-36, loaded.XOffset);
            Assert.Equal(18, loaded.YOffset);
            Assert.True(store.Save(loaded, out var failure), failure);
            Assert.Equal(100, store.Load().WindowWidth);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public void LoadDefaultsToEmbeddedWhenNoPresentationFieldExists()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, $"settings-store-{Guid.NewGuid():N}");
        var filePath = Path.Combine(directory, "settings.json");
        Directory.CreateDirectory(directory);

        try
        {
            File.WriteAllText(filePath, "{}");

            var loaded = new SettingsStore(filePath).Load();

            Assert.False(loaded.UseFloatingWindow);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public void NewPresentationFieldTakesPrecedenceOverLegacyPresentationFields()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, $"settings-store-{Guid.NewGuid():N}");
        var filePath = Path.Combine(directory, "settings.json");
        Directory.CreateDirectory(directory);

        try
        {
            File.WriteAllText(
                filePath,
                "{\"UseFloatingWindow\":true,\"TaskbarEmbeddingEnabled\":true,\"EmbeddedTaskbarWidth\":600}");

            var loaded = new SettingsStore(filePath).Load();

            Assert.True(loaded.UseFloatingWindow);
            Assert.Equal(AppSettings.DefaultWindowWidth, loaded.WindowWidth);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }
    [Theory]
    [InlineData(CoverPosition.Left)]
    [InlineData(CoverPosition.Right)]
    public void SaveAndLoadRoundTripsCoverPositionWithoutChangingAlignment(CoverPosition position)
    {
        var directory = Path.Combine(AppContext.BaseDirectory, $"settings-store-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = new SettingsStore(Path.Combine(directory, "settings.json"));
            Assert.True(store.Save(new AppSettings { CoverPosition = position, LyricsTextAlignment = LyricsTextAlignment.Center }, out var failure), failure);
            var loaded = store.Load();
            Assert.Equal(position, loaded.CoverPosition);
            Assert.Equal(LyricsTextAlignment.Center, loaded.LyricsTextAlignment);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"CoverPosition\":999}")]
    public void LoadMissingOrInvalidCoverPositionPreservesExistingLayout(string json)
    {
        var directory = Path.Combine(AppContext.BaseDirectory, $"settings-store-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "settings.json");
            File.WriteAllText(path, json);
            Assert.Equal(CoverPosition.Left, new SettingsStore(path).Load().CoverPosition);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

}
