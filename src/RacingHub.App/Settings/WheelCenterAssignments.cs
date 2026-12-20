namespace RacingHub.App.Settings;

/// <summary>Canonical keyboard combo: modifiers in fixed order + exactly one key.</summary>
public sealed record WheelCenterKeyboardCombo(IReadOnlyList<string> Modifiers, string Key)
{
    public string Canonical => string.Join("+", Modifiers.Concat(new[] { Key }));
}

public static class WheelCenterAssignments
{
    private static readonly string[] ModifierOrder = ["Ctrl", "Alt", "Shift"];

    private static readonly Dictionary<string, string> ModifierCanonical = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Ctrl"] = "Ctrl",
        ["Control"] = "Ctrl",
        ["Alt"] = "Alt",
        ["Shift"] = "Shift",
    };

    // E16.3 (A10): the single VK <-> canonical-token table shared by assignment
    // parsing/storage and by runtime Raw Input recognition. Only these main
    // keys are supported: A-Z, 0-9, F1-F12 and Space (modifiers are still
    // required for every combo, Space included). Anything else (punctuation,
    // Escape, Tab, Delete, navigation keys, ...) is unsupported.
    private static readonly ushort[] TrackedKeyList = BuildTrackedVirtualKeys();

    /// <summary>Every VK the Raw Input layer tracks for seeding/recognition:
    /// generic and left/right modifiers plus the supported main keys.</summary>
    public static IReadOnlyList<ushort> TrackedVirtualKeys => TrackedKeyList;

    private static ushort[] BuildTrackedVirtualKeys()
    {
        // Specific (left/right) modifier VKs only: generic 0x10/0x11/0x12 bits
        // returned by GetKeyboardState are resolved by the caller, never
        // seeded as-is (a generic entry could never be removed by the
        // specific keyup hardware sends). Escape is tracked for capture-start
        // seeding so an Esc held before capture cannot autorepeat-cancel it.
        var keys = new List<ushort> { 0xA0, 0xA1, 0xA2, 0xA3, 0xA4, 0xA5, 0x20, 0x1B };
        for (ushort vk = 0x30; vk <= 0x39; vk++) keys.Add(vk);
        for (ushort vk = 0x41; vk <= 0x5A; vk++) keys.Add(vk);
        for (ushort vk = 0x70; vk <= 0x7B; vk++) keys.Add(vk);
        return keys.ToArray();
    }

    /// <summary>Canonical main-key token for a supported VK (A-Z, 0-9, F1-F12, Space).</summary>
    public static bool TryGetKeyToken(ushort vKey, out string token)
    {
        if (vKey is >= 0x41 and <= 0x5A or >= 0x30 and <= 0x39)
        {
            token = ((char)vKey).ToString();
            return true;
        }

        if (vKey is >= 0x70 and <= 0x7B)
        {
            token = "F" + (vKey - 0x6F).ToString(System.Globalization.CultureInfo.InvariantCulture);
            return true;
        }

        if (vKey == 0x20)
        {
            token = "Space";
            return true;
        }

        token = null!;
        return false;
    }

    /// <summary>Logical modifier token (Ctrl/Alt/Shift) for a modifier VK,
    /// collapsing generic and left/right variants into one token.</summary>
    public static bool TryGetModifierToken(ushort vKey, out string token)
    {
        switch (vKey)
        {
            case 0x11:
            case 0xA2:
            case 0xA3:
                token = "Ctrl";
                return true;
            case 0x12:
            case 0xA4:
            case 0xA5:
                token = "Alt";
                return true;
            case 0x10:
            case 0xA0:
            case 0xA1:
                token = "Shift";
                return true;
            default:
                token = null!;
                return false;
        }
    }

    public static bool IsModifierVirtualKey(ushort vKey) => TryGetModifierToken(vKey, out _);

    /// <summary>Parses and validates a canonical/loadable keyboard combo.
    /// Requires at least one modifier plus one supported key; rejects lone
    /// modifiers, single keys, duplicate modifiers, unsupported keys and
    /// system-reserved combinations (E16.3 A10/A11).</summary>
    public static bool TryParseKeyboard(string? value, out WheelCenterKeyboardCombo combo)
    {
        combo = null!;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        string[] parts = value.Split('+');
        if (parts.Length < 2)
        {
            return false;
        }

        var modifiers = new List<string>();
        string? key = null;

        foreach (string part in parts)
        {
            string token = part.Trim();
            if (token.Length == 0)
            {
                return false;
            }

            if (ModifierCanonical.TryGetValue(token, out string? canonical))
            {
                if (modifiers.Contains(canonical))
                {
                    return false;
                }

                modifiers.Add(canonical);
                continue;
            }

            if (key is not null)
            {
                return false;
            }

            key = token;
        }

        if (key is null || modifiers.Count == 0)
        {
            return false;
        }

        if (modifiers.Count > ModifierOrder.Length)
        {
            return false;
        }

        string? canonicalKey = CanonicalizeKeyToken(key);
        if (canonicalKey is null || IsSystemReserved(modifiers, canonicalKey))
        {
            return false;
        }

        var ordered = ModifierOrder.Where(modifiers.Contains).ToList();
        combo = new WheelCenterKeyboardCombo(ordered, canonicalKey);
        return true;
    }

    private static string? CanonicalizeKeyToken(string token)
    {
        if (token.Length == 1)
        {
            char c = token[0];
            if (c is >= 'A' and <= 'Z' or >= 'a' and <= 'z')
            {
                return c.ToString().ToUpperInvariant();
            }

            if (c is >= '0' and <= '9')
            {
                return c.ToString();
            }

            return null;
        }

        if (token.Equals("Space", StringComparison.OrdinalIgnoreCase))
        {
            return "Space";
        }

        if (int.TryParse(token.AsSpan(1), out int fNumber)
            && fNumber is >= 1 and <= 12
            && token.Equals("F" + fNumber.ToString(System.Globalization.CultureInfo.InvariantCulture),
                StringComparison.OrdinalIgnoreCase))
        {
            return "F" + fNumber.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        return null;
    }

    // E16.3 (A11): system-reserved combinations must never be assignable.
    // Alt+F4 (close window) and Alt+Space (system menu) stay reserved with any
    // additional modifiers. The remaining classics (Ctrl+Alt+Delete,
    // Alt+Tab, Ctrl+Esc) are already unreachable: their main keys are outside
    // the supported allowlist above.
    private static bool IsSystemReserved(List<string> modifiers, string canonicalKey) =>
        modifiers.Contains("Alt")
        && (canonicalKey == "F4" || canonicalKey == "Space");

    public static string? NormalizeKeyboard(string? value) =>
        TryParseKeyboard(value, out WheelCenterKeyboardCombo combo) ? combo.Canonical : null;

    public static bool TryNormalizeController(
        string? deviceId,
        int? button,
        out string? canonicalDeviceId,
        out int? canonicalButton)
    {
        canonicalDeviceId = null;
        canonicalButton = null;

        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return false;
        }

        if (button is not { } value || value < 0 || value > 4095)
        {
            return false;
        }

        string trimmed = deviceId.Trim();
        if (trimmed.Length is 0 or > 128)
        {
            return false;
        }

        canonicalDeviceId = trimmed;
        canonicalButton = value;
        return true;
    }
}
