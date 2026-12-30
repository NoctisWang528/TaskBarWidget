namespace TaskBarWidgets.Contracts;

internal static class CardMaterialRules
{
    internal const string DefaultMaterial = "Mica";
    internal const double DefaultGlassBlur = 0.35;
    internal const double DefaultGlassStrength = 0.70;
    internal const double DefaultGlassOpacity = 1.0;
    internal const bool DefaultVivid = true;

    // Custom Mica settings only. System Mica uses the runtime's own values.
    internal const double DefaultLightTintOpacity = 0.10;
    internal const double DefaultLightLuminosityOpacity = 0.85;
    internal const double DefaultDarkTintOpacity = 0.15;
    internal const double DefaultDarkLuminosityOpacity = 0.90;
    internal const double MinimumOpacity = 0;
    internal const double MaximumOpacity = 1;

    internal static string NormalizeMaterial(string? value) =>
        value is "LiquidGlass" or "Solid" ? value : DefaultMaterial;

    internal static double NormalizeGlassBlur(double value) =>
        double.IsFinite(value) ? Math.Clamp(value, 0, 1) : DefaultGlassBlur;

    internal static double ClampOpacity(double value) =>
        Math.Clamp(value, MinimumOpacity, MaximumOpacity);

    internal static double NormalizeOpacity(double value, double fallback) =>
        double.IsFinite(value) ? ClampOpacity(value) : fallback;
}
