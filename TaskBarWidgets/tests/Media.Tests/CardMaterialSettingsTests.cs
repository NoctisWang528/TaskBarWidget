using System.IO;
using System.Text.Json;
using TaskbarLyrics.App;
using Xunit;

namespace TaskBarWidgets.Media.Tests;

public sealed class CardMaterialSettingsTests
{
    [Theory]
    [InlineData(null, "Mica")]
    [InlineData("", "Mica")]
    [InlineData("FutureMaterial", "Mica")]
    [InlineData("liquidglass", "Mica")]
    [InlineData("Solid ", "Mica")]
    [InlineData("Mica", "Mica")]
    [InlineData("LiquidGlass", "LiquidGlass")]
    [InlineData("Solid", "Solid")]
    public void MaterialIdsNormalizeAndClone(string? input, string expected)
    {
        var settings = new AppSettings { CardMaterial = input!, CardGlassBlur = 0.73 };
        settings.NormalizeQuickCards();
        Assert.Equal(expected, settings.CardMaterial);
        var clone = settings.Clone();
        Assert.Equal(expected, clone.CardMaterial);
        Assert.Equal(0.73, clone.CardGlassBlur);
        clone.CardMaterial = "Solid";
        Assert.Equal(expected, settings.CardMaterial);
    }

    [Theory]
    [InlineData(-1, 0, 0, 0)]
    [InlineData(2, 1, 1, 1)]
    [InlineData(0.731, 0.731, 0.731, 0.731)]
    [InlineData(double.NaN, 0.35, 0.70, 1.0)]
    [InlineData(double.PositiveInfinity, 0.35, 0.70, 1.0)]
    [InlineData(double.NegativeInfinity, 0.35, 0.70, 1.0)]
    public void GlassValuesNormalizeBeforeSave(double input, double blur, double strength, double opacity)
    {
        var settings = new AppSettings { CardGlassBlur = input, CardGlassStrength = input, CardGlassOpacity = input };
        settings.NormalizeQuickCards();
        Assert.Equal(blur, settings.CardGlassBlur);
        Assert.Equal(strength, settings.CardGlassStrength);
        Assert.Equal(opacity, settings.CardGlassOpacity);
    }

    [Theory]
    [InlineData("cardGlassBlur", 0, 0, 0.432, 0.876)]
    [InlineData("cardGlassStrength", 2, 0.123, 1, 0.876)]
    [InlineData("cardGlassOpacity", -1, 0.123, 0.432, 0)]
    public void SingleGlassPatchPreservesOtherDraftValues(string key, double input,
        double blur, double strength, double opacity)
    {
        using var service = MediaSettingsServiceTestFactory.Create(
            getDisplays: () => [], getPrimaryDpiScale: () => 1, getWorkAreaWidth: () => 1920);
        var current = new AppSettings
        {
            CardMaterial = "LiquidGlass", CardGlassBlur = 0.123, CardGlassStrength = 0.432, CardGlassOpacity = 0.876
        };
        var patch = JsonSerializer.SerializeToElement(new Dictionary<string, double> { [key] = input });
        var result = service.PreviewServiceSettings(current, patch);
        Assert.Equal(blur, result.GetProperty("cardGlassBlur").GetDouble());
        Assert.Equal(strength, result.GetProperty("cardGlassStrength").GetDouble());
        Assert.Equal(opacity, result.GetProperty("cardGlassOpacity").GetDouble());
        Assert.Equal(0.123, current.CardGlassBlur);
        Assert.Equal(0.432, current.CardGlassStrength);
        Assert.Equal(0.876, current.CardGlassOpacity);
    }

    [Fact]
    public void NonFiniteOpacitiesUseChannelDefaults()
    {
        var settings = new AppSettings
        {
            CardMicaTintOpacity = double.NaN,
            CardMicaLuminosityOpacity = double.PositiveInfinity,
            CardMicaDarkTintOpacity = double.NegativeInfinity,
            CardMicaDarkLuminosityOpacity = double.NaN
        };
        settings.NormalizeQuickCards();
        Assert.Equal(0.10, settings.CardMicaTintOpacity);
        Assert.Equal(0.85, settings.CardMicaLuminosityOpacity);
        Assert.Equal(0.15, settings.CardMicaDarkTintOpacity);
        Assert.Equal(0.90, settings.CardMicaDarkLuminosityOpacity);
    }

    [Fact]
    public void InvalidPreviewValuesKeepCurrentMicaSettingsButResetMaterialAndGlass()
    {
        using var service = MediaSettingsServiceTestFactory.Create(
            getDisplays: () => [], getPrimaryDpiScale: () => 1, getWorkAreaWidth: () => 1920);
        var current = new AppSettings
        {
            CardMaterial = "Solid",
            CardGlassBlur = 0.72,
            CardGlassStrength = 0.23,
            CardGlassOpacity = 0.34,
            CardMicaVivid = false,
            CardMicaTintOpacity = 0.2345,
            CardMicaDarkLuminosityOpacity = 0.6789
        };
        var patch = JsonSerializer.SerializeToElement(new
        {
            cardMaterial = "FutureMaterial",
            cardGlassBlur = "NaN",
            cardGlassStrength = "Infinity",
            cardGlassOpacity = false,
            cardMicaVivid = "invalid",
            cardMicaTintOpacity = "Infinity",
            cardMicaLuminosityOpacity = "-0.1",
            cardMicaDarkTintOpacity = 1.2,
            cardMicaDarkLuminosityOpacity = "invalid"
        });
        var result = service.PreviewServiceSettings(current, patch);
        Assert.Equal("Mica", result.GetProperty("cardMaterial").GetString());
        Assert.Equal(0.35, result.GetProperty("cardGlassBlur").GetDouble());
        Assert.Equal(0.70, result.GetProperty("cardGlassStrength").GetDouble());
        Assert.Equal(1.0, result.GetProperty("cardGlassOpacity").GetDouble());
        Assert.False(result.GetProperty("cardMicaVivid").GetBoolean());
        Assert.Equal(0.2345, result.GetProperty("cardMicaTintOpacity").GetDouble());
        Assert.Equal(0.0, result.GetProperty("cardMicaLuminosityOpacity").GetDouble());
        Assert.Equal(1.0, result.GetProperty("cardMicaDarkTintOpacity").GetDouble());
        Assert.Equal(0.6789, result.GetProperty("cardMicaDarkLuminosityOpacity").GetDouble());
    }

    [Theory]
    [InlineData(0.24, 0.24, 0.22)]
    [InlineData(1.01, 1.0, 0.99)]
    public void LegacyLoadDoesNotRewriteFileAndMaterialRoundTrips(
        double savedTint, double lightTint, double darkTint)
    {
        var directory = Path.Combine(Path.GetTempPath(), "tbw-material-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "settings.json");
            var legacy = JsonSerializer.Serialize(new { CardMicaVivid = false, CardMicaTintOpacity = savedTint });
            File.WriteAllText(path, legacy);
            var store = new SettingsStore(path);
            var settings = store.Load();
            Assert.Equal("Mica", settings.CardMaterial);
            Assert.Equal(0.35, settings.CardGlassBlur);
            Assert.Equal(legacy, File.ReadAllText(path));

            var blurOnly = JsonSerializer.Serialize(new
            {
                CardMaterial = "LiquidGlass", CardGlassBlur = 0.67,
                CardMicaVivid = false, CardMicaTintOpacity = savedTint
            });
            File.WriteAllText(path, blurOnly);
            settings = store.Load();
            Assert.Equal("LiquidGlass", settings.CardMaterial);
            Assert.Equal(0.67, settings.CardGlassBlur);
            Assert.Equal(0.70, settings.CardGlassStrength);
            Assert.Equal(1.0, settings.CardGlassOpacity);
            Assert.Equal(blurOnly, File.ReadAllText(path));
            settings.CardGlassStrength = 0.421;
            settings.CardGlassOpacity = 0.783;
            Assert.True(store.Save(settings));
            var loaded = store.Load();
            Assert.Equal("LiquidGlass", loaded.CardMaterial);
            Assert.Equal(0.67, loaded.CardGlassBlur);
            Assert.Equal(0.421, loaded.CardGlassStrength);
            Assert.Equal(0.783, loaded.CardGlassOpacity);
            Assert.False(loaded.CardMicaVivid);
            Assert.Equal(lightTint, loaded.CardMicaTintOpacity);
            Assert.Equal(darkTint, loaded.CardMicaDarkTintOpacity, 6);
            Assert.Equal(0.90, loaded.CardMicaDarkLuminosityOpacity);
            settings.CardMaterial = "Unknown";
            settings.CardGlassBlur = double.NaN;
            Assert.True(store.Save(settings));
            loaded = store.Load();
            Assert.Equal("Mica", loaded.CardMaterial);
            Assert.Equal(0.35, loaded.CardGlassBlur);
        }
        finally { Directory.Delete(directory, true); }
    }
}
