namespace TaskBarWidgets.Contracts;

internal static class PeripheralBatteryRole
{
    // BLE BAS and standard HID use distinct keys on the wire and in saved
    // layouts. Interpret their ordinals without rewriting either identifier.
    internal static int Number(string role) =>
        (role.Length == 8 && role.StartsWith("battery", StringComparison.Ordinal) ||
         role.Length == 9 && role.StartsWith("battery ", StringComparison.Ordinal)) && role[^1] is >= '1' and <= '8'
            ? role[^1] - '0' : 0;
}
