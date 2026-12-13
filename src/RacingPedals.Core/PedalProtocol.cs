using System.Globalization;

namespace RacingPedals.Core;

/// <summary>
/// Wire protocol of Racing Pedals 2.0 (proto=2.0.0), ported from the original
/// PedalsConfig without changes to formats or ranges: field parsing, strict
/// full-snapshot validation, probe classification and curve mathematics.
/// </summary>
public static class PedalProtocol
{
    public const int PointCount = 9;
    public const int AxisMax = 65535;
    public const int UserCurve = 4;
    public const string ProtocolVersion = "2.0.0";
    public const long RawLimitMirror = 8000000;
    public const int MinSpanMirror = 1000;
    public const int MaxSpanMirror = 10000000;

    public const int ApplyDelayMs = 400;
    public const int ResponseTimeoutMs = 1000;
    public const int TelemetryTimeoutMs = 2000;

    // E9.4 (original): approved 9-point built-in curve arrays (IDs 1..3).
    private static readonly int[] BrakeTrail = [0, 1602, 6086, 14094, 22422, 32031, 42281, 53172, 65535];
    private static readonly int[] BrakeProgressive = [0, 4485, 10571, 17617, 25945, 35234, 44844, 55093, 65535];
    private static readonly int[] BrakeThreshold = [0, 12813, 24344, 34594, 43562, 51250, 57015, 61500, 65535];
    private static readonly int[] GasSmooth = [0, 5766, 14735, 26906, 38437, 48687, 56375, 61500, 65535];
    private static readonly int[] GasPartial = [0, 9610, 19860, 29469, 36516, 41320, 46445, 56695, 65535];
    private static readonly int[] GasProgressive = [0, 2563, 7047, 13453, 21781, 32031, 43562, 54453, 65535];

    /// <summary>Built-in preset points for curve IDs 1..3, or null (Linear/User).</summary>
    public static int[]? PresetPoints(bool isGas, int id)
    {
        if (!isGas)
        {
            if (id == 1) return (int[])BrakeTrail.Clone();
            if (id == 2) return (int[])BrakeProgressive.Clone();
            if (id == 3) return (int[])BrakeThreshold.Clone();
        }
        else
        {
            if (id == 1) return (int[])GasSmooth.Clone();
            if (id == 2) return (int[])GasPartial.Clone();
            if (id == 3) return (int[])GasProgressive.Clone();
        }

        return null;
    }

    public static int[] LinearPoints()
    {
        var points = new int[PointCount];
        for (int i = 0; i < points.Length; ++i)
            points[i] = (i * AxisMax + (PointCount - 1) / 2) / (PointCount - 1);
        return points;
    }

    /// <summary>Original CurveShape (used by the Linear graph path).</summary>
    public static float CurveShape(float x, int type) => type switch
    {
        1 => x * x,
        2 => (float)Math.Sqrt(x),
        3 => x * x * (3f - 2f * x),
        _ => x,
    };

    public static bool SamePoints(int[]? left, int[]? right)
    {
        if (left is null || right is null || left.Length != PointCount || right.Length != PointCount)
            return false;
        for (int i = 0; i < PointCount; ++i)
            if (left[i] != right[i]) return false;
        return true;
    }

    /// <summary>Original field reader: a duplicated key is a format error (null).</summary>
    public static Dictionary<string, string>? ReadFields(string payload)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string token in payload.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = token.IndexOf('=');
            if (eq <= 0) continue;
            string key = token[..eq];
            string value = token[(eq + 1)..];
            if (fields.ContainsKey(key)) return null;
            fields[key] = value;
        }

        return fields;
    }

    public static bool TryField(Dictionary<string, string> fields, string key, int min, int max, out int value)
    {
        value = 0;
        return fields.TryGetValue(key, out string? text) &&
            int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value) &&
            value >= min && value <= max;
    }

    /// <summary>Unsigned fields (rev/q/a) over the whole uint32 range, digits only.</summary>
    public static bool TryParseUintField(Dictionary<string, string> fields, string key, out uint value)
    {
        value = 0;
        return fields.TryGetValue(key, out string? text) &&
            uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    public static bool TryPoints(string text, out int[] points)
    {
        points = [];
        string[] parts = text.Split(',');
        if (parts.Length != PointCount) return false;
        var parsed = new int[PointCount];
        for (int i = 0; i < parsed.Length; ++i)
            if (!int.TryParse(parts[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed[i]) ||
                parsed[i] < 0 || parsed[i] > AxisMax) return false;
        points = parsed;
        return true;
    }

    /// <summary>Strict version token format (original IsValidVersion).</summary>
    public static bool IsValidVersion(string? version)
    {
        if (string.IsNullOrEmpty(version)) return false;
        if (!version.Contains('.')) return false;
        if (version[0] == '.' || version[^1] == '.') return false;
        bool prevDot = false;
        foreach (char c in version)
        {
            if (c == '.')
            {
                if (prevDot) return false;
                prevDot = true;
            }
            else if (!char.IsDigit(c))
            {
                return false;
            }
            else
            {
                prevDot = false;
            }
        }

        return true;
    }

    /// <summary>One channel parsed from DATA/STREAM (original PedalState).</summary>
    public readonly struct PedalChannelData
    {
        public int Raw { get; init; }
        public int Axis { get; init; }
        public int Zero { get; init; }
        public int Span { get; init; }
        public int Deadzone { get; init; }
        public int Curve { get; init; }
        public int Valid { get; init; }
        public int[]? Points { get; init; }
    }

    public static bool TryPedal(Dictionary<string, string> fields, string suffix, bool full, out PedalChannelData pedal)
    {
        pedal = default;
        if (!TryField(fields, "raw" + suffix, -7999999, 7999999, out int raw) ||
            !TryField(fields, "ax" + suffix, 0, AxisMax, out int axis) ||
            !TryField(fields, "z" + suffix, -7999999, 7999999, out int zero) ||
            !TryField(fields, "valid" + suffix, 0, 1, out int valid) ||
            (valid == 0 && axis != 0))
            return false;
        pedal = new PedalChannelData { Raw = raw, Axis = axis, Zero = zero, Valid = valid };
        if (!full) return true;
        return TryField(fields, "s" + suffix, MinSpanMirror, MaxSpanMirror, out int span) &&
            TryField(fields, "d" + suffix, 0, 30, out int dz) &&
            TryField(fields, "c" + suffix, 0, UserCurve, out int curve) &&
            fields.TryGetValue("custom" + suffix, out string? pointsText) &&
            TryPoints(pointsText, out int[] points) &&
            ApplyFull(ref pedal, span, dz, curve, points);
    }

    private static bool ApplyFull(ref PedalChannelData pedal, int span, int dz, int curve, int[] points)
    {
        pedal = pedal with { Span = span, Deadzone = dz, Curve = curve, Points = points };
        return true;
    }

    /// <summary>
    /// Strict probe classification of a DATA line (original ProbeData):
    /// FormatError for malformed/inconsistent snapshots; Incompatible only for a
    /// well-formed snapshot with unsupported proto/axmax/calapi.
    /// </summary>
    public static PedalProbeResult ProbeData(string line)
    {
        Dictionary<string, string>? fields = ReadFields(line[5..]);
        if (fields is null) return PedalProbeResult.FormatError;
        if (!fields.TryGetValue("proto", out string? proto)) return PedalProbeResult.FormatError;
        if (!fields.ContainsKey("validB") || !fields.ContainsKey("validT") ||
            !fields.ContainsKey("zB") || !fields.ContainsKey("zT")) return PedalProbeResult.FormatError;
        if (!TryField(fields, "axmax", int.MinValue, int.MaxValue, out int ax) ||
            !TryField(fields, "calapi", int.MinValue, int.MaxValue, out int probeCalapi))
            return PedalProbeResult.FormatError;
        if (!TryField(fields, "saved", 0, 1, out int probeSaved) ||
            !TryField(fields, "known", 0, 3, out int probeKnown) ||
            !TryField(fields, "maxknown", 0, 3, out int probeMaxknown) ||
            !TryField(fields, "gen", 0, 65535, out int probeGen) ||
            !TryField(fields, "flash", 0, 1, out int probeFlash) ||
            !TryField(fields, "cs", 0, 2, out int probeCs) ||
            !TryParseUintField(fields, "rev", out _) ||
            (probeSaved == 0 && (probeKnown != 0 || probeMaxknown != 0 || probeGen != 0)) ||
            (probeCs == 1 && probeSaved != 1) ||
            !TryField(fields, "zB", -7999999, 7999999, out int pzB) ||
            !TryField(fields, "sB", MinSpanMirror, MaxSpanMirror, out int psB) ||
            !TryField(fields, "zT", -7999999, 7999999, out int pzT) ||
            !TryField(fields, "sT", MinSpanMirror, MaxSpanMirror, out int psT) ||
            !TryField(fields, "szB", -7999999, 7999999, out int pszB) ||
            !TryField(fields, "ssB", MinSpanMirror, MaxSpanMirror, out int pssB) ||
            !TryField(fields, "szT", -7999999, 7999999, out int pszT) ||
            !TryField(fields, "ssT", MinSpanMirror, MaxSpanMirror, out int pssT) ||
            !fields.ContainsKey("rawB") || !fields.ContainsKey("rawT") ||
            !fields.ContainsKey("axB") || !fields.ContainsKey("axT") ||
            !fields.ContainsKey("rejB") || !fields.ContainsKey("rejT") ||
            !fields.ContainsKey("dB") || !fields.ContainsKey("dT") ||
            !fields.ContainsKey("cB") || !fields.ContainsKey("cT") ||
            !fields.ContainsKey("customB") || !fields.ContainsKey("customT"))
            return PedalProbeResult.FormatError;
        long ptB = (long)pzB + psB, ptT = (long)pzT + psT;
        long ptSB = (long)pszB + pssB, ptST = (long)pszT + pssT;
        if (!(ptB > -RawLimitMirror && ptB < RawLimitMirror &&
              ptT > -RawLimitMirror && ptT < RawLimitMirror &&
              ptSB > -RawLimitMirror && ptSB < RawLimitMirror &&
              ptST > -RawLimitMirror && ptST < RawLimitMirror))
            return PedalProbeResult.FormatError;
        bool hasQ = fields.ContainsKey("q"), hasA = fields.ContainsKey("a");
        if (hasQ != hasA ||
            (hasQ && (!TryParseUintField(fields, "q", out _) || !TryParseUintField(fields, "a", out _))))
            return PedalProbeResult.FormatError;
        if (probeSaved == 0 && !(pszB == 0 && pssB == 1500000 && pszT == 0 && pssT == 450000))
            return PedalProbeResult.FormatError;
        if (proto != ProtocolVersion || ax != AxisMax || probeCalapi != 1)
            return PedalProbeResult.Incompatible;
        return PedalProbeResult.Ok;
    }

    // ---- curve mathematics (original formulas) ----

    public static int RawToAxis(int raw, int zero, int span)
    {
        if (span <= 0) return 0;
        double v = (double)(raw - zero) / span * 65535.0;
        if (v < 0) v = 0;
        else if (v > 65535) v = 65535;
        return (int)Math.Floor(v + 0.5);
    }

    public static int AxisPercentValue(int axis) => (axis * 100 + AxisMax / 2) / AxisMax;

    public static float DeadzoneRatio(int span, int percent)
        => span > 0 ? (span * percent / 100) / (float)span : percent / 100f;

    /// <summary>Normalized plot coordinates of curve node i (original CurveNode).</summary>
    public static (float X, float Y) CurveNodeNormalized(int index, int value, float deadzoneRatio)
    {
        float x = deadzoneRatio + (1f - deadzoneRatio) * index / (PointCount - 1);
        return (x, value / (float)AxisMax);
    }

    /// <summary>Live marker position (original CurveMarker math), clamped to the plot.</summary>
    public static (float X, float Y)? MarkerNormalized(int raw, int zero, int span, int axis)
    {
        if (span <= 0) return null;
        float x = (raw - zero) / (float)span;
        float y = axis / (float)AxisMax;
        return (Math.Max(0f, Math.Min(1f, x)), Math.Max(0f, Math.Min(1f, y)));
    }

    // ---- command builders (original string formats) ----

    public static string SetCurveCommand(bool isGas, int[] points, int curveMode)
        => "SETCURVE " + (isGas ? "T " : "B ") +
           string.Join(",", Array.ConvertAll(points, x => x.ToString(CultureInfo.InvariantCulture))) +
           " " + curveMode.ToString(CultureInfo.InvariantCulture);

    public static string ApplyCommand(int dzB, int dzT, int curveB, int curveT)
        => string.Format(CultureInfo.InvariantCulture, "SET dzB={0} dzT={1} curveB={2} curveT={3}", dzB, dzT, curveB, curveT);
}

/// <summary>Immutable per-channel view published to the UI.</summary>
public sealed record PedalChannelSnapshot
{
    public int Raw { get; init; }
    public int Axis { get; init; }
    public int Zero { get; init; }
    public int Span { get; init; }
    public int Deadzone { get; init; }
    public int Curve { get; init; }
    public bool Valid { get; init; }
    public int[] Points { get; init; } = [];
}

/// <summary>Full published snapshot (DATA/STREAM merged state).</summary>
public sealed record PedalSnapshot
{
    public required PedalChannelSnapshot Brake { get; init; }
    public required PedalChannelSnapshot Throttle { get; init; }
    public int Cs { get; init; }
    public int Saved { get; init; }
    public int KnownMask { get; init; }
    public int MaxKnownMask { get; init; }
    public int Gen { get; init; }
    public int Flash { get; init; }
    public uint Rev { get; init; }
    public int SavedZeroBrake { get; init; }
    public int SavedSpanBrake { get; init; }
    public int SavedZeroThrottle { get; init; }
    public int SavedSpanThrottle { get; init; }
    public bool CalApiSupported { get; init; }
    public bool CompatibleReceived { get; init; }
    public string? FirmwareVersion { get; init; }
    public string? Proto { get; init; }

    /// <summary>True when this snapshot came from a full DATA frame (config
    /// fields authoritative); false for STREAM merges (live fields only).
    /// Mirrors the original: STREAM never overwrites dz/curve/custom.</summary>
    public bool IsFullData { get; init; }

    public PedalChannelSnapshot For(bool isGas) => isGas ? Throttle : Brake;
}
