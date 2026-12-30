using TaskBarWidgets.Contracts;

namespace TaskBarWidgets.UI.Cards;

internal readonly record struct CardMicaTuning(
    double LightTintOpacity,
    double LightLuminosityOpacity,
    double DarkTintOpacity,
    double DarkLuminosityOpacity)
{
    internal static CardMicaTuning Default => new(
        CardMaterialRules.DefaultLightTintOpacity,
        CardMaterialRules.DefaultLightLuminosityOpacity,
        CardMaterialRules.DefaultDarkTintOpacity,
        CardMaterialRules.DefaultDarkLuminosityOpacity);

    internal double TintOpacityFor(bool dark) => dark ? DarkTintOpacity : LightTintOpacity;

    internal double LuminosityOpacityFor(bool dark) => dark ? DarkLuminosityOpacity : LightLuminosityOpacity;

    internal CardMicaTuning Normalized() => new(
        CardMaterialRules.NormalizeOpacity(LightTintOpacity, CardMaterialRules.DefaultLightTintOpacity),
        CardMaterialRules.NormalizeOpacity(LightLuminosityOpacity, CardMaterialRules.DefaultLightLuminosityOpacity),
        CardMaterialRules.NormalizeOpacity(DarkTintOpacity, CardMaterialRules.DefaultDarkTintOpacity),
        CardMaterialRules.NormalizeOpacity(DarkLuminosityOpacity, CardMaterialRules.DefaultDarkLuminosityOpacity));

    internal bool Matches(CardMicaTuning other) =>
        Math.Abs(LightTintOpacity - other.LightTintOpacity) < 0.0005 &&
        Math.Abs(LightLuminosityOpacity - other.LightLuminosityOpacity) < 0.0005 &&
        Math.Abs(DarkTintOpacity - other.DarkTintOpacity) < 0.0005 &&
        Math.Abs(DarkLuminosityOpacity - other.DarkLuminosityOpacity) < 0.0005;
}

internal readonly record struct CardMicaAppearance(
    bool Vivid,
    CardMicaTuning Tuning,
    string Material = CardMaterialRules.DefaultMaterial,
    double GlassBlur = CardMaterialRules.DefaultGlassBlur,
    double GlassStrength = CardMaterialRules.DefaultGlassStrength,
    double GlassOpacity = CardMaterialRules.DefaultGlassOpacity)
{
    internal static CardMicaAppearance Default => new(CardMaterialRules.DefaultVivid, CardMicaTuning.Default);
}

internal readonly record struct CardMicaPreviewState(
    CardMicaAppearance Committed,
    CardMicaAppearance? Preview);
