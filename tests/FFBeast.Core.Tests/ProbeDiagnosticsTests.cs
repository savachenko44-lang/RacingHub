using System.Text.RegularExpressions;
using FFBeast.Core.Diagnostics;

namespace FFBeast.Core.Tests;

public sealed class ProbeDiagnosticsTests
{
    private sealed class SecretObject
    {
        public override string ToString() => "SERIAL-SENTINEL-SECRET-OBJECT";
    }

    private static List<long> ExportedSeqs(ProbeDiagnosticLog log)
    {
        return log.ToJsonLines()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(l => l.Contains("\"seq\":"))
            .Select(l => long.Parse(Regex.Match(l, "\"seq\":(\\d+)").Groups[1].Value))
            .ToList();
    }

    [Fact]
    public void Emit_NeverExportsMessageStackOrFreeText_EvenWhenCallerPassesThem()
    {
        var log = new ProbeDiagnosticLog(capacity: 16, criticalCapacity: 8);
        log.Emit("HidSharpChannel", "feature.exception.classified", new Dictionary<string, object?>
        {
            ["reportId"] = 0x25,
            ["exceptionType"] = "System.InvalidOperationException",
            ["exceptionMessage"] = "fail C:\\Users\\John Smith\\secret file.txt \\\\?\\hid#vid_045b&pid_59d7 SERIAL-SENTINEL 00112233445566778899",
            ["exceptionStack"] = "at X in C:\\Users\\example\\repo\\File.cs:line 12 SERIAL-SENTINEL",
            ["note"] = "free text SERIAL-SENTINEL C:\\Users\\example\\x",
            ["pathFingerprint"] = "3ccbe66b",
            ["connected"] = false,
            ["poisoned"] = true,
            ["rawPayload"] = "0011223344556677",
            ["devicePath"] = "C:\\Users\\example\\hid",
            ["serial"] = "ABCDEF1234567890",
            ["hresult"] = -2146233079,
            ["exceptionSite"] = "feature.physical",
        });

        ProbeDiagnosticEvent ev = log.Snapshot().Events.Single();
        Assert.Equal("feature.exception.classified", ev.Name);
        Assert.Equal(0x25, Convert.ToInt32(ev.Fields["reportId"]));
        Assert.Equal("InvalidOperationException", ev.Fields["exceptionType"]);
        Assert.Equal("feature.physical", ev.Fields["exceptionSite"]);
        Assert.Equal("3ccbe66b", ev.Fields["pathFingerprint"]);
        Assert.False((bool)ev.Fields["connected"]!);
        Assert.True((bool)ev.Fields["poisoned"]!);
        Assert.False(ev.Fields.ContainsKey("exceptionMessage"));
        Assert.False(ev.Fields.ContainsKey("exceptionStack"));
        Assert.False(ev.Fields.ContainsKey("note"));
        Assert.False(ev.Fields.ContainsKey("rawPayload"));
        Assert.False(ev.Fields.ContainsKey("devicePath"));
        Assert.False(ev.Fields.ContainsKey("serial"));

        string json = log.ToJsonLines();
        Assert.DoesNotContain("example", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("John Smith", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SERIAL-SENTINEL", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("00112233445566778899", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret file", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Emit_RedactsAdversarialTokenValues()
    {
        var log = new ProbeDiagnosticLog();
        log.Emit("HidSharpChannel", "disconnect.mark", new Dictionary<string, object?> { ["reason"] = "SERIAL-SENTINEL" });
        log.Emit("HidSharpChannel", "disconnect.mark", new Dictionary<string, object?> { ["disconnectSource"] = "AbC123XyZ789Qw" });
        log.Emit("HidSharpChannel", "feature.result", new Dictionary<string, object?> { ["status"] = "DEADBEEF" });
        log.Emit("HidSharpChannel", "feature.result", new Dictionary<string, object?> { ["status"] = "123456789" });
        log.Emit("MinimalProbe", "open.end", new Dictionary<string, object?> { ["pathFingerprint"] = "C:\\Users\\John Smith\\secret" });
        log.Emit("MinimalProbe", "feature.error", new Dictionary<string, object?> { ["exceptionType"] = "SENTINELSECRETException" });
        log.Emit("MinimalProbe", "feature.error", new Dictionary<string, object?> { ["exceptionType"] = "System.InvalidOperationException" });

        var events = log.Snapshot().Events;
        Assert.Equal("<redacted>", events[0].Fields["reason"]);
        Assert.Equal("<redacted>", events[1].Fields["disconnectSource"]);
        Assert.Equal("<redacted>", events[2].Fields["status"]);
        Assert.Equal("<redacted>", events[3].Fields["status"]);
        Assert.Equal("<redacted>", events[4].Fields["pathFingerprint"]);
        Assert.Equal("<redacted>", events[5].Fields["exceptionType"]);
        Assert.Equal("InvalidOperationException", events[6].Fields["exceptionType"]);

        string json = log.ToJsonLines();
        Assert.DoesNotContain("SERIAL-SENTINEL", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("AbC123XyZ789Qw", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("DEADBEEF", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("123456789", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("John Smith", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SENTINELSECRET", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Emit_DropsUnknownTypesAndMismatchedTypes_NeverCallsToString()
    {
        var log = new ProbeDiagnosticLog();
        log.Emit("MinimalProbe", "feature.result", new Dictionary<string, object?>
        {
            ["reportId"] = "0x25 SECRETSTRING",
            ["connected"] = "yes please SERIAL-SENTINEL",
            ["fwMajor"] = new SecretObject(),
            ["count"] = Guid.NewGuid(),
            ["sampleCount"] = new byte[] { 0xDE, 0xAD, 0xBE, 0xEF },
            ["status"] = new SecretObject(),
            ["outcome"] = 123456789,
        });

        ProbeDiagnosticEvent ev = log.Snapshot().Events.Single();
        Assert.False(ev.Fields.ContainsKey("reportId"));
        Assert.False(ev.Fields.ContainsKey("connected"));
        Assert.False(ev.Fields.ContainsKey("fwMajor"));
        Assert.False(ev.Fields.ContainsKey("count"));
        Assert.False(ev.Fields.ContainsKey("sampleCount"));
        Assert.Equal("<redacted>", ev.Fields["status"]);
        Assert.Equal("<redacted>", ev.Fields["outcome"]);

        string json = log.ToJsonLines();
        Assert.DoesNotContain("SERIAL-SENTINEL", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SECRETSTRING", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("DEADBEEF", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Emit_RetainsValidSchemaFields_IncludingFirmwareAndDisconnectSource()
    {
        var log = new ProbeDiagnosticLog();
        log.Emit("MinimalProbe", "decode.ok", new Dictionary<string, object?>
        {
            ["reportId"] = 0x25,
            ["isRegistered"] = true,
            ["fwReleaseType"] = 1,
            ["fwMajor"] = 26,
            ["fwMinor"] = 1,
            ["fwPatch"] = 1,
        });
        log.Emit("HidSharpChannel", "feature.postcheck.discarded_disconnected", new Dictionary<string, object?>
        {
            ["reportId"] = 0x25,
            ["disconnectSource"] = "stream.closed",
            ["connected"] = false,
        });

        var snap = log.Snapshot();
        ProbeDiagnosticEvent decode = snap.Events.Single(e => e.Name == "decode.ok");
        Assert.Equal(0x25, Convert.ToInt32(decode.Fields["reportId"]));
        Assert.True((bool)decode.Fields["isRegistered"]!);
        Assert.Equal(1, Convert.ToInt32(decode.Fields["fwReleaseType"]));
        Assert.Equal(26, Convert.ToInt32(decode.Fields["fwMajor"]));
        Assert.Equal(1, Convert.ToInt32(decode.Fields["fwMinor"]));
        Assert.Equal(1, Convert.ToInt32(decode.Fields["fwPatch"]));

        ProbeDiagnosticEvent post = snap.Events.Single(e => e.Name == "feature.postcheck.discarded_disconnected");
        Assert.Equal("stream.closed", post.Fields["disconnectSource"]);

        string json = log.ToJsonLines();
        Assert.Contains("\"fwMajor\":26", json);
        Assert.Contains("\"isRegistered\":true", json);
        Assert.Contains("\"disconnectSource\":\"stream.closed\"", json);
    }

    [Fact]
    public void RingOverflow_ExportPreservesFirstDisconnectAndCritical_WithoutDuplicates()
    {
        var log = new ProbeDiagnosticLog(capacity: 4, criticalCapacity: 8);
        log.Emit("s", "disconnect.mark", new Dictionary<string, object?> { ["reason"] = "stream.closed", ["first"] = true });
        for (int i = 0; i < 10; i++)
            log.Emit("s", "reader.read", new Dictionary<string, object?> { ["n"] = i });
        log.Emit("s", "run.end", new Dictionary<string, object?> { ["outcome"] = "Disconnected" });

        ProbeDiagnosticSnapshot snap = log.Snapshot();
        Assert.True(snap.Dropped > 0);
        Assert.NotNull(snap.FirstDisconnect);
        Assert.Equal("disconnect.mark", snap.FirstDisconnect!.Name);
        Assert.Equal("stream.closed", snap.FirstDisconnect.Fields["reason"]);

        List<long> seqs = ExportedSeqs(log);
        Assert.Equal(seqs.Distinct().Count(), seqs.Count); // no duplicates
        Assert.Equal(seqs.OrderBy(s => s).ToArray(), seqs.ToArray()); // seq-ordered
        Assert.Contains(snap.FirstDisconnect.Seq, seqs); // preserved despite ring eviction
        Assert.Contains(snap.CriticalEvents.Single(e => e.Name == "run.end").Seq, seqs);
        Assert.Equal(4, snap.Events.Count); // bounded ring itself
    }

    [Fact]
    public void CriticalOverflow_CountsCriticalDroppedSeparately()
    {
        var log = new ProbeDiagnosticLog(capacity: 64, criticalCapacity: 2);
        log.Emit("s", "disconnect.mark", new Dictionary<string, object?> { ["reason"] = "stream.closed" });
        log.Emit("s", "run.end", new Dictionary<string, object?> { ["outcome"] = "Disconnected" });
        log.Emit("s", "open.end", new Dictionary<string, object?> { ["status"] = "ok" });
        log.Emit("s", "feature.timeout", new Dictionary<string, object?> { ["reportId"] = 0x25 });

        ProbeDiagnosticSnapshot snap = log.Snapshot();
        Assert.Equal(2L, snap.CriticalDropped);
        Assert.Equal(2, snap.CriticalEvents.Count);

        string json = log.ToJsonLines();
        Assert.Contains("\"criticalDropped\":2", json);
        List<long> seqs = ExportedSeqs(log);
        // Ring (capacity 64) still holds all events, so merged export contains every seq exactly once.
        Assert.Equal(new long[] { 1, 2, 3, 4 }, seqs.ToArray());
    }

    [Fact]
    public async Task Emit_Concurrent_SequenceAndTimestampsConsistent()
    {
        var log = new ProbeDiagnosticLog(capacity: 256, criticalCapacity: 32);
        Task[] tasks = Enumerable.Range(0, 8).Select(t => Task.Run(() =>
        {
            for (int i = 0; i < 250; i++)
                log.Emit("ProbeRunner", "reader.read", new Dictionary<string, object?> { ["n"] = i, ["count"] = t });
        })).ToArray();
        await Task.WhenAll(tasks);

        ProbeDiagnosticSnapshot snap = log.Snapshot();
        Assert.Equal(2000L, snap.LastSeq);

        // Retained ring events are in seq order with non-decreasing ticks (M-02).
        long prevSeq = 0;
        long prevTicks = long.MinValue;
        foreach (ProbeDiagnosticEvent ev in snap.Events)
        {
            Assert.True(ev.Seq > prevSeq);
            Assert.True(ev.TimestampTicks >= prevTicks);
            prevSeq = ev.Seq;
            prevTicks = ev.TimestampTicks;
        }
        Assert.Equal(snap.Events.Select(e => e.Seq).Distinct().Count(), snap.Events.Count);

        List<long> exported = ExportedSeqs(log);
        Assert.Equal(exported.Distinct().Count(), exported.Count);
        Assert.Equal(exported.OrderBy(s => s).ToArray(), exported.ToArray());
        Assert.True(exported[^1] <= snap.LastSeq);
    }

    [Fact]
    public void ExceptionFields_NeverContainsMessageOrStack()
    {
        Exception ex;
        try
        {
            throw new InvalidOperationException("secret C:\\Users\\example\\SERIAL-SENTINEL.txt");
        }
        catch (Exception caught)
        {
            ex = caught;
        }

        var fields = ProbeDiagnosticLog.ExceptionFields(ex, watchdogExpired: true, exceptionSite: "feature.physical");
        Assert.Equal(new[] { "exceptionType", "exceptionSite", "hresult", "watchdogExpired" }.OrderBy(s => s, StringComparer.Ordinal).ToArray(),
            fields.Keys.OrderBy(s => s, StringComparer.Ordinal).ToArray());
        Assert.Equal("InvalidOperationException", fields["exceptionType"]);
        Assert.Equal("feature.physical", fields["exceptionSite"]);
        Assert.True((bool)fields["watchdogExpired"]!);
        foreach (var v in fields.Values)
            Assert.DoesNotContain("SERIAL-SENTINEL", v?.ToString() ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.False(fields.ContainsKey("exceptionMessage"));
        Assert.False(fields.ContainsKey("exceptionStack"));
    }

    [Fact]
    public void ScrubText_RedactsPathsGuidsHexAndLongNumbers()
    {
        string scrubbed = ProbeDiagnosticLog.ScrubText(
            @"err C:\Users\example\secret 123456789 0011223344556677 9f2d8f9e-7d4e-4e6a-8b2d-5c2d2f4b1a2c");
        Assert.DoesNotContain("example", scrubbed);
        Assert.DoesNotContain("123456789", scrubbed);
        Assert.DoesNotContain("0011223344556677", scrubbed);
        Assert.DoesNotContain("9f2d8f9e", scrubbed);
        Assert.Contains("<path>", scrubbed);
        Assert.Contains("<num>", scrubbed);
        Assert.True(scrubbed.Contains("<hex>") || scrubbed.Contains("<num>")); // long numeric blob redacted
        Assert.Contains("<guid>", scrubbed);
    }

    [Fact]
    public void TryParse_DiagLog_AcceptedAndMissingValueRejected()
    {
        bool ok = ProbeCommandLine.TryParse(
            ["--diag-log", "session/diag.jsonl"],
            TimeSpan.FromSeconds(2),
            out ProbeOptions options,
            out string? error);
        Assert.True(ok, error);
        Assert.Equal("session/diag.jsonl", options.DiagnosticLogPath);

        Assert.False(ProbeCommandLine.TryParse(
            ["--diag-log"],
            TimeSpan.FromSeconds(2),
            out _,
            out string? missingError));
        Assert.Contains("Missing value", missingError);
    }
}
