using System.Globalization;
using TaskBarWidgets.Contracts;

namespace TaskBarWidgets.Media.DisplayControl;

// Recursive-descent parser for DDC/CI MCCS capability strings, adapted from
// PowerToys Power Display (Copyright (c) Microsoft Corporation, MIT).
internal sealed class VcpCodeInfo
{
    public byte Code { get; init; }
    public string Name { get; init; } = "";
    public List<int> SupportedValues { get; init; } = [];
    public bool HasDiscreteValues => SupportedValues.Count > 0;
    public bool IsContinuous => !HasDiscreteValues && !DisplayControlCatalog.DiscreteVcpCodes.Contains(Code);
    public string FormattedCode => $"0x{Code:X2}";
    public string FormattedTitle => $"{Name} ({FormattedCode})";
}

internal sealed class VcpCapabilities
{
    public string Raw { get; set; } = "";
    public string Model { get; set; } = "";
    public string Type { get; set; } = "";
    public string Protocol { get; set; } = "";
    public string MccsVersion { get; set; } = "";
    public List<byte> SupportedCommands { get; } = [];
    public Dictionary<byte, VcpCodeInfo> SupportedVcpCodes { get; } = new();

    public static VcpCapabilities Empty => new();
    public bool SupportsVcpCode(byte code) => SupportedVcpCodes.ContainsKey(code);
    public VcpCodeInfo? GetVcpCodeInfo(byte code) =>
        SupportedVcpCodes.TryGetValue(code, out var info) ? info : null;
    public IReadOnlyList<int>? GetSupportedValues(byte code) =>
        GetVcpCodeInfo(code)?.SupportedValues;
    public IEnumerable<VcpCodeInfo> GetSortedVcpCodes() =>
        SupportedVcpCodes.OrderBy(pair => pair.Key).Select(pair => pair.Value);
}

internal static class MccsCapabilitiesParser
{
    public static VcpCapabilities Parse(string? capabilitiesString)
    {
        var capabilities = new VcpCapabilities { Raw = capabilitiesString ?? "" };
        if (string.IsNullOrWhiteSpace(capabilitiesString)) return capabilities;
        var input = capabilitiesString;
        var position = 0;
        if (input[0] == '(') position = 1;
        while (position < input.Length)
        {
            while (position < input.Length && char.IsWhiteSpace(input[position])) position++;
            if (position >= input.Length || input[position] == ')') break;
            var nameStart = position;
            while (position < input.Length && IsIdentifierChar(input[position])) position++;
            if (position == nameStart) { position++; continue; }
            var name = input[nameStart..position];
            while (position < input.Length && char.IsWhiteSpace(input[position])) position++;
            if (position >= input.Length || input[position] != '(') continue;
            position++;
            var contentStart = position;
            var depth = 1;
            while (position < input.Length && depth > 0)
            {
                if (input[position] == '(') depth++;
                else if (input[position] == ')' && --depth == 0) break;
                position++;
            }
            var content = input[contentStart..Math.Min(position, input.Length)];
            if (position < input.Length && input[position] == ')') position++;
            switch (name.ToLowerInvariant())
            {
                case "prot": capabilities.Protocol = content.Trim(); break;
                case "type": capabilities.Type = content.Trim(); break;
                case "model": capabilities.Model = content.Trim(); break;
                case "mccs_ver": capabilities.MccsVersion = content.Trim(); break;
                case "cmds": capabilities.SupportedCommands.AddRange(ParseHexBytes(content)); break;
                case "vcp":
                    foreach (var entry in ParseVcpEntries(content))
                        capabilities.SupportedVcpCodes[entry.Code] = entry;
                    break;
                case "vcpname":
                    foreach (var (code, customName) in ParseVcpNames(content))
                    {
                        if (capabilities.SupportedVcpCodes.TryGetValue(code, out var existing))
                            capabilities.SupportedVcpCodes[code] = new VcpCodeInfo
                            {
                                Code = code, Name = customName, SupportedValues = existing.SupportedValues,
                            };
                        else capabilities.SupportedVcpCodes[code] = new VcpCodeInfo { Code = code, Name = customName };
                    }
                    break;
            }
        }
        return capabilities;
    }

    private static List<VcpCodeInfo> ParseVcpEntries(string content)
    {
        var result = new List<VcpCodeInfo>();
        var position = 0;
        while (position < content.Length)
        {
            while (position < content.Length && char.IsWhiteSpace(content[position])) position++;
            if (!TryReadHexByte(content, ref position, out var code)) { position++; continue; }
            var values = new List<int>();
            var save = position;
            while (position < content.Length && char.IsWhiteSpace(content[position])) position++;
            if (position < content.Length && content[position] == '(')
            {
                position++;
                while (position < content.Length && content[position] != ')')
                {
                    while (position < content.Length && char.IsWhiteSpace(content[position])) position++;
                    if (position < content.Length && content[position] == ')') break;
                    if (TryReadHexByte(content, ref position, out var value)) values.Add(value);
                    else position++;
                }
                if (position < content.Length && content[position] == ')') position++;
            }
            else position = save;
            result.Add(new VcpCodeInfo
            {
                Code = code,
                Name = DisplayControlCatalog.CodeName(code),
                SupportedValues = values,
            });
        }
        return result;
    }

    private static List<(byte Code, string Name)> ParseVcpNames(string content)
    {
        var result = new List<(byte, string)>();
        var position = 0;
        while (position < content.Length)
        {
            while (position < content.Length && char.IsWhiteSpace(content[position])) position++;
            if (!TryReadHexByte(content, ref position, out var code)) { position++; continue; }
            while (position < content.Length && char.IsWhiteSpace(content[position])) position++;
            if (position >= content.Length || content[position] != '(') break;
            position++;
            var start = position;
            while (position < content.Length && content[position] != ')') position++;
            var name = content[start..position].Trim();
            if (position < content.Length) position++;
            if (name.Length > 0) result.Add((code, name));
        }
        return result;
    }

    private static List<byte> ParseHexBytes(string content)
    {
        var result = new List<byte>();
        var position = 0;
        while (position < content.Length)
        {
            if (TryReadHexByte(content, ref position, out var value)) result.Add(value);
            else position++;
        }
        return result;
    }

    private static bool TryReadHexByte(string content, ref int position, out byte value)
    {
        value = 0;
        if (position + 1 >= content.Length) return false;
        if (!IsHexDigit(content[position]) || !IsHexDigit(content[position + 1])) return false;
        if (!byte.TryParse(content.AsSpan(position, 2), NumberStyles.HexNumber,
                CultureInfo.InvariantCulture, out value)) return false;
        position += 2;
        return true;
    }

    private static bool IsIdentifierChar(char character) =>
        char.IsLetterOrDigit(character) || character == '_';
    private static bool IsHexDigit(char character) =>
        character is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F';
}
