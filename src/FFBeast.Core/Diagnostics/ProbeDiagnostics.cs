using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace FFBeast.Core.Diagnostics;

/// <summary>
/// Safe diagnostic sink for E5.1. Bounded, thread-safe, no file I/O on Emit.
/// Only allowlisted, typed, vocabulary-controlled fields are retained; arbitrary
/// strings (including exception messages and stack traces) are never exported.
/// First disconnect and critical events are retained independently of ring overflow.
/// </summary>
public interface IProbeDiagnosticSink
{
    void Emit(string source, string name, IReadOnlyDictionary<string, object?>? fields = null);
}

public sealed record ProbeDiagnosticEvent(
    long Seq,
    long TimestampTicks,
    DateTime Utc,
    string Source,
    string Name,
    IReadOnlyDictionary<string, object?> Fields);

public sealed class ProbeDiagnosticLog : IProbeDiagnosticSink
{
    // ---- Field schema (H-03/M-03): categories, not just key names. ----
    private static readonly HashSet<string> NumericKeys = new(StringComparer.Ordinal)
    {
        "reportId","actualReportId","expectedReportId","count","strictCount","n",
        "expectedLength","bufferAllocatedLength","timeoutMs","vendorId","productId",
        "usagePage","usage","inputLen","outputLen","featureLen",
        "enumerateTimeoutMs","openTimeoutMs","featureTimeoutMs","closeTimeoutMs","telemetryWindowMs",
        "elapsedMs","dropped","hresult","fwMajor","fwMinor","fwPatch","fwReleaseType",
        "sampleCount","windowMs","requestedLength","returnedLength",
    };

    private static readonly HashSet<string> BoolKeys = new(StringComparer.Ordinal)
    {
        "connected","poisoned","disposed","physicalReleaseFailed","watchdogExpired","first",
        "confirmed","present","isRegistered","physicalCompleted","disposeSucceeded",
        "releaseConfirmed","lengthCheckAvailable",
    };

    private static readonly HashSet<string> FingerprintKeys = new(StringComparer.Ordinal) { "pathFingerprint" };

    // Controlled vocabularies for token-valued fields. Anything else is redacted.
    private static readonly Dictionary<string, HashSet<string>> TokenVocabularies = new(StringComparer.Ordinal)
    {
        ["status"] = new(StringComparer.Ordinal)
        {
            "ok","opened","completed","canceled","still_running_at_process_boundary","still_running_after_bounded_wait",
            "Ok","Skipped","Timeout","Disconnected","Poisoned","ProtocolFault","Failed",
        },
        ["outcome"] = new(StringComparer.Ordinal)
        {
            "Completed","CompletedNoTelemetry","Incomplete","NoDevice","AmbiguousDevice","EnumerationFailed",
            "OpenFailed","TimedOut","ReleaseUnconfirmed","Disconnected","Poisoned","Cancelled",
            "EnumerateTimeout","EnumerateFailed","OpenTimeout","FeatureTimeout","FeatureFailed",
            "ReleaseNotConfirmed","BadLength","ReportIdMismatch","DecodeFailed",
        },
        ["reason"] = DisconnectReasonVocabulary(),
        ["disconnectSource"] = DisconnectReasonVocabulary(),
        ["phase"] = new(StringComparer.Ordinal) { "gate_wait","physical_wait" },
        ["op"] = new(StringComparer.Ordinal) { "enumerate","open","feature","dispose" },
        ["openState"] = new(StringComparer.Ordinal) { "NotAttempted","NotOpened","PendingLateOpen","Opened" },
        ["releaseState"] = new(StringComparer.Ordinal) { "NotApplicable","Pending","Confirmed","NotConfirmed","Failed" },
        ["exceptionSite"] = new(StringComparer.Ordinal)
        {
            "enumerate","open","feature","feature.physical","runner.feature","reader.read","presence_check","decode","dispose","write.physical",
        },
    };

    private static HashSet<string> DisconnectReasonVocabulary() => new(StringComparer.Ordinal)
    {
        "unknown","stream.closed","device_list.missing_path","reader.exception","reader.protocol_fault",
        "feature.report_id_mismatch","feature.physical_fault.io","feature.physical_fault.timeout",
        "feature.physical_fault.object_disposed","feature.physical_fault.default_poison",
        "feature.watchdog.gate_wait","feature.watchdog.physical_wait","poison",
        "write.watchdog.gate_wait","write.watchdog.physical_wait",
        "write.physical_fault.io","write.physical_fault.timeout",
        "write.physical_fault.object_disposed","write.physical_fault.default_poison",
    };

    private static readonly HashSet<string> KnownExceptionSimpleNames = new(StringComparer.Ordinal)
    {
        "Exception","SystemException","InvalidOperationException","IOException","FileNotFoundException",
        "DirectoryNotFoundException","PathTooLongException","TimeoutException","ObjectDisposedException",
        "InvalidDataException","ArgumentException","ArgumentNullException","ArgumentOutOfRangeException",
        "OperationCanceledException","TaskCanceledException","AggregateException","UnauthorizedAccessException",
        "NotSupportedException","NotImplementedException","NullReferenceException","IndexOutOfRangeException",
        "OverflowException","FormatException","EndOfStreamException","Win32Exception","DeviceException",
    };

    private static readonly HashSet<string> CriticalNames = new(StringComparer.Ordinal)
    {
        "run.start","run.end","open.begin","open.end","disconnect.mark","device_list.changed",
        "device_list.presence_check","feature.exception.classified","feature.postcheck.discarded_disconnected",
        "feature.timeout","feature.report_id_mismatch","reader.exception","reader.protocol_fault",
        "stream.closed","physical_release.begin","physical_release.end","dispose.begin","dispose.end",
        "late_completion.observed","late_fault.observed","late_completion.not_observed","late_open.completed",
        "late_open.not_observed","late_open.failed","ownership.claim","ownership.release","enumerate.ambiguous",
        "enumerate.end","feature.begin","feature.result","feature.physical.begin","feature.physical.end",
        "license.decoded","telemetry.begin","telemetry.end","channel.poison","enumerate.timeout","enumerate.error",
        "open.timeout","open.error","feature.timeout","feature.error","decode.ok","decode.error","release.evaluated",
        "feature.discarded.no_poison","reader.read_ok",
        "write.timeout","write.discarded.no_poison","write.postcheck.discarded_disconnected",
        "save.expected_disconnect",
    };

    private static readonly HashSet<string> KnownSources = new(StringComparer.Ordinal)
    {
        "HidSharpChannel","HidSharpTransport","MinimalProbe","ProbeRunner",
    };

    private readonly object _sync = new();
    private readonly ProbeDiagnosticEvent?[] _ring;
    private readonly List<ProbeDiagnosticEvent> _critical = new();
    private readonly int _criticalCapacity;
    private int _ringIndex;
    private int _count;
    private long _seq;
    private long _dropped;
    private long _criticalDropped;
    private readonly long _startTicks = Stopwatch.GetTimestamp();
    private ProbeDiagnosticEvent? _firstDisconnect;

    public ProbeDiagnosticLog(int capacity = 2048, int criticalCapacity = 256)
    {
        if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
        if (criticalCapacity <= 0) throw new ArgumentOutOfRangeException(nameof(criticalCapacity));
        _ring = new ProbeDiagnosticEvent?[capacity];
        _criticalCapacity = criticalCapacity;
    }

    public long Dropped { get { lock (_sync) return _dropped; } }
    public long CriticalDropped { get { lock (_sync) return _criticalDropped; } }

    public void Emit(string source, string name, IReadOnlyDictionary<string, object?>? fields = null)
    {
        var safe = SanitizeFields(fields);
        string safeSource = ValidateSource(source);
        string safeName = ValidateEventName(name);
        lock (_sync)
        {
            // M-02: seq and timestamps are assigned atomically under the same lock so
            // seq order and TimestampTicks order cannot disagree under concurrency.
            long seq = ++_seq;
            long tsTicks = Stopwatch.GetTimestamp();
            DateTime utc = DateTime.UtcNow;
            safe["elapsedMs"] = Math.Round(Stopwatch.GetElapsedTime(_startTicks, tsTicks).TotalMilliseconds, 3);
            safe["dropped"] = _dropped;
            var ev = new ProbeDiagnosticEvent(seq, tsTicks, utc, safeSource, safeName, safe);
            if (_count == _ring.Length) _dropped++; else _count++;
            _ring[_ringIndex] = ev;
            _ringIndex = (_ringIndex + 1) % _ring.Length;

            if (safeName == "disconnect.mark" && _firstDisconnect is null)
                _firstDisconnect = ev;

            if (CriticalNames.Contains(safeName))
            {
                if (_critical.Count >= _criticalCapacity)
                {
                    _critical.RemoveAt(0);
                    _criticalDropped++;
                }
                _critical.Add(ev);
            }
        }
    }

    public ProbeDiagnosticSnapshot Snapshot()
    {
        lock (_sync)
        {
            var ordered = new List<ProbeDiagnosticEvent>(_count);
            int start = (_ringIndex - _count + _ring.Length) % _ring.Length;
            for (int i = 0; i < _count; i++)
            {
                var ev = _ring[(start + i) % _ring.Length];
                if (ev is not null) ordered.Add(ev);
            }
            return new ProbeDiagnosticSnapshot(_seq, _dropped, _criticalDropped, ordered.ToArray(), _critical.ToArray(), _firstDisconnect);
        }
    }

    public string ToJsonLines()
    {
        var snap = Snapshot();
        var sb = new StringBuilder();
        // H-02: export ring + critical + first-disconnect merged, deduped by seq, seq-ordered.
        foreach (var ev in MergedEvents(snap))
            sb.AppendLine(Serialize(ev));
        sb.AppendLine(SerializeSummary(snap));
        return sb.ToString();
    }

    public static IReadOnlyList<ProbeDiagnosticEvent> MergedEvents(ProbeDiagnosticSnapshot snap)
    {
        var bySeq = new Dictionary<long, ProbeDiagnosticEvent>();
        foreach (var ev in snap.Events) bySeq[ev.Seq] = ev;
        foreach (var ev in snap.CriticalEvents) bySeq[ev.Seq] = ev;
        if (snap.FirstDisconnect is not null) bySeq[snap.FirstDisconnect.Seq] = snap.FirstDisconnect;
        return bySeq.Values.OrderBy(e => e.Seq).ToArray();
    }

    internal static Dictionary<string, object?> SanitizeFields(IReadOnlyDictionary<string, object?>? fields)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (fields is null) return result;
        foreach (var kv in fields)
        {
            if (TrySanitizeField(kv.Key, kv.Value, out object? sanitized, out bool keep) && keep)
                result[kv.Key] = sanitized!;
        }
        return result;
    }

    private static bool TrySanitizeField(string key, object? value, out object? sanitized, out bool keep)
    {
        sanitized = null;
        keep = false;
        if (value is null)
        {
            // Only known keys may carry null; unknown keys are dropped entirely.
            if (NumericKeys.Contains(key) || BoolKeys.Contains(key) || TokenVocabularies.ContainsKey(key) || FingerprintKeys.Contains(key) || key == "exceptionType")
            {
                sanitized = null;
                keep = true;
                return true;
            }
            return false;
        }

        if (FingerprintKeys.Contains(key))
        {
            sanitized = value is string s ? SanitizeFingerprint(s) : "<redacted>";
            keep = true;
            return true;
        }

        if (key == "exceptionType")
        {
            sanitized = value is string s ? SanitizeExceptionType(s) : "<redacted>";
            keep = true;
            return true;
        }

        if (TokenVocabularies.TryGetValue(key, out var vocab))
        {
            string? token = value switch
            {
                string str => str,
                Enum e => e.ToString(),
                _ => null,
            };
            sanitized = token is not null && vocab.Contains(token) ? token : "<redacted>";
            keep = true;
            return true;
        }

        if (NumericKeys.Contains(key))
        {
            switch (value)
            {
                case byte or sbyte or short or ushort or int or uint or long or ulong:
                    sanitized = value; keep = true; return true;
                case float f when float.IsFinite(f):
                    sanitized = (double)f; keep = true; return true;
                case double d when double.IsFinite(d):
                    sanitized = d; keep = true; return true;
                case decimal m:
                    sanitized = (double)m; keep = true; return true;
                case TimeSpan ts:
                    sanitized = Math.Round(ts.TotalMilliseconds, 3); keep = true; return true;
                default:
                    return false; // type mismatch: omit, never ToString
            }
        }

        if (BoolKeys.Contains(key))
        {
            if (value is bool b) { sanitized = b; keep = true; return true; }
            return false;
        }

        return false; // unknown key: dropped
    }

    internal static string SanitizeFingerprint(string value)
    {
        string v = value ?? string.Empty;
        if (Regex.IsMatch(v, "^[a-fA-F0-9]{8}$")) return v.ToLowerInvariant();
        return "<redacted>";
    }

    internal static string SanitizeExceptionType(string value)
    {
        string v = value ?? string.Empty;
        int dot = v.LastIndexOf('.');
        string simple = dot >= 0 ? v[(dot + 1)..] : v;
        if (!Regex.IsMatch(simple, "^[A-Za-z][A-Za-z0-9_]{0,63}$")) return "<redacted>";
        return KnownExceptionSimpleNames.Contains(simple) ? simple : "<redacted>";
    }

    internal static string ValidateSource(string? value)
    {
        string v = value ?? string.Empty;
        if (KnownSources.Contains(v)) return v;
        if (Regex.IsMatch(v, "^[A-Za-z][A-Za-z0-9_]{0,63}$") && !IsSecretLike(v)) return v;
        return "<redacted>";
    }

    internal static string ValidateEventName(string? value)
    {
        string v = value ?? string.Empty;
        // Event names are hardcoded code constants (e.g. "license.decoded" is legitimate);
        // block only blob-like shapes, not domain words.
        if (Regex.IsMatch(v, "^[a-z][a-z0-9_.\\-]{0,63}$") && !IsBlobLike(v)) return v;
        return "<redacted>";
    }

    private static bool IsSecretLike(string value)
    {
        string lower = value.ToLowerInvariant();
        if (lower.Contains("serial") || lower.Contains("sentinel") || lower.Contains("license")
            || lower.Contains("secret") || lower.Contains("password") || lower.Contains("credential"))
            return true;
        return IsBlobLike(value);
    }

    private static bool IsBlobLike(string value)
    {
        if (value.Length >= 8 && value.All(c => Uri.IsHexDigit(c))) return true;
        if (Regex.IsMatch(value, "\\d{6,}")) return true;
        return false;
    }

    // Legacy regex helper retained for direct unit tests only; production token paths
    // above do NOT rely on it for sensitive values (H-03).
    internal static string ScrubToken(string value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        var s = ScrubText(value);
        if (s.Length > 128) s = s.Substring(0, 128) + "...";
        return s;
    }

    internal static string ScrubText(string value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        string s = value;
        s = Regex.Replace(s, @"[A-Za-z]:\\[^\s""'<>|]+", "<path>");
        s = Regex.Replace(s, @"\\\\\?\\[^\s""'<>|]+", "<path>");
        s = Regex.Replace(s, @"\\\\[^\s""'<>|]+", "<path>");
        s = Regex.Replace(s, @"\b[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\b", "<guid>");
        // redact long digit sequences first (serial-like), before hex rule treats them as hex
        s = Regex.Replace(s, @"\b\d{6,}\b", "<num>");
        s = Regex.Replace(s, @"\b[0-9A-Fa-f]{16,}\b", "<hex>");
        s = Regex.Replace(s, @"\b(?:0x)?[0-9A-Fa-f]{8,}\b", m => IsAllowedShortHex(m.Value) ? m.Value : "<hex>");
        if (s.Length > 512) s = s.Substring(0, 512) + "...";
        return s;
    }

    private static bool IsAllowedShortHex(string value)
    {
        if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return value.Length <= 6; // 0xFFFF
        return value.Length <= 4;
    }

    private static string Serialize(ProbeDiagnosticEvent ev)
    {
        var sb = new StringBuilder();
        sb.Append("{\"seq\":").Append(ev.Seq)
          .Append(",\"utc\":\"").Append(ev.Utc.ToString("O", CultureInfo.InvariantCulture)).Append('"')
          .Append(",\"tsTicks\":").Append(ev.TimestampTicks)
          .Append(",\"source\":").Append(JsonString(ev.Source))
          .Append(",\"name\":").Append(JsonString(ev.Name))
          .Append(",\"fields\":{");
        bool first = true;
        foreach (var kv in ev.Fields.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            if (!first) sb.Append(',');
            first = false;
            sb.Append(JsonString(kv.Key)).Append(':').Append(JsonValue(kv.Value));
        }
        sb.Append("}}");
        return sb.ToString();
    }

    private static string SerializeSummary(ProbeDiagnosticSnapshot snap)
    {
        int mergedCount = MergedEvents(snap).Count;
        var sb = new StringBuilder();
        sb.Append("{\"type\":\"summary\",\"lastSeq\":").Append(snap.LastSeq)
          .Append(",\"dropped\":").Append(snap.Dropped)
          .Append(",\"criticalDropped\":").Append(snap.CriticalDropped)
          .Append(",\"count\":").Append(mergedCount)
          .Append(",\"ringCount\":").Append(snap.Events.Count)
          .Append(",\"criticalCount\":").Append(snap.CriticalEvents.Count)
          .Append(",\"firstDisconnectSeq\":").Append(snap.FirstDisconnect?.Seq.ToString(CultureInfo.InvariantCulture) ?? "null")
          .Append("}");
        return sb.ToString();
    }

    /// <summary>
    /// Safe exception fields only: allowlisted simple type name, HResult, watchdog flag,
    /// and a controlled site token. Message and stack trace are never included (H-03).
    /// </summary>
    public static IReadOnlyDictionary<string, object?> ExceptionFields(Exception ex, bool watchdogExpired = false, string exceptionSite = "feature")
    {
        ArgumentNullException.ThrowIfNull(ex);
        return new Dictionary<string, object?>
        {
            ["exceptionType"] = SanitizeExceptionType(ex.GetType().FullName ?? ex.GetType().Name),
            ["hresult"] = ex.HResult,
            ["watchdogExpired"] = watchdogExpired,
            ["exceptionSite"] = exceptionSite,
        };
    }

    internal static string JsonString(string s)
    {
        return "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r").Replace("\t", "\\t") + "\"";
    }

    private static string JsonValue(object? value)
    {
        return value switch
        {
            null => "null",
            bool b => b ? "true" : "false",
            string s => JsonString(s),
            float f => f.ToString("R", CultureInfo.InvariantCulture),
            double d => d.ToString("R", CultureInfo.InvariantCulture),
            decimal m => m.ToString(CultureInfo.InvariantCulture),
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => "\"<redacted>\"",
        };
    }
}

public sealed record ProbeDiagnosticSnapshot(
    long LastSeq,
    long Dropped,
    long CriticalDropped,
    IReadOnlyList<ProbeDiagnosticEvent> Events,
    IReadOnlyList<ProbeDiagnosticEvent> CriticalEvents,
    ProbeDiagnosticEvent? FirstDisconnect);
