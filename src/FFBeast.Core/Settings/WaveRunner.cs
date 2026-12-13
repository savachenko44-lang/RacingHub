using System.Security.Cryptography;
using System.Text;
using FFBeast.Core.Models;
using FFBeast.Core.Protocol;
using FFBeast.Core.Transport;

namespace FFBeast.Core.Settings;

/// <summary>One planned transition of a wave manifest (exact from→to taken from the preview baseline).</summary>
public sealed record WavePlannedTransition(FieldId Field, int Index, long From, long To);

/// <summary>A wave item deliberately not included in an approved preview (deferred), with its reason.</summary>
public sealed record WaveDeferredItem(FieldId Field, int Index, string Reason);

/// <summary>A transition that was already at its target in the preview baseline (listed, never silently dropped).</summary>
public sealed record WaveNoOpItem(FieldId Field, int Index, long Value);

/// <summary>Preview options. Defaults are conservative: nothing deferred is silently
/// included, and no power-stage-dependent field is planned without explicit attestation.</summary>
public sealed record WavePreviewOptions
{
    /// <summary>Operator attestation (procedural, not a technical proof) that a safe hardware
    /// power-stage disable with controller link preserved is established for W5 direction fields.</summary>
    public bool SafePowerStageDisableConfirmed { get; init; }

    /// <summary>Optional justified BrakingLimit target for W2; without a justification the field is Deferred.</summary>
    public long? BrakingLimitTarget { get; init; }

    /// <summary>Written justification for the BrakingLimit direction/value (required with BrakingLimitTarget).</summary>
    public string? BrakingLimitJustification { get; init; }

    /// <summary>Operator-attested safety condition codes for this wave (see WaveCatalog.RequiredSafetyConditions).</summary>
    public IReadOnlyList<string> OperatorAttestations { get; init; } = [];
}

/// <summary>
/// Explicit owner confirmation of one concrete preview (E8.5.2-fix2 A-1/A-2): the
/// approval hash confirmed by the owner plus the confirmation flag. The hash alone
/// is integrity only; authorization additionally requires catalog conformance
/// regenerated from the manifest baseline, device/baseline revalidation and a
/// live session binding to the previewed connection generation.
/// </summary>
public sealed record WaveApproval(string ApprovedHash, bool OwnerConfirmed);

/// <summary>
/// Receipt of one physically sent Center command (E8.5.2-fix2 A-6), created by
/// the runner only after the send completed and the settings snapshot was
/// verified unchanged. Bound to the manifest hash, the device fingerprints and
/// the connection generation at send time. Construction is internal to Core:
/// callers cannot forge a receipt for a command that was never sent.
/// </summary>
public sealed class CenterSendReceipt
{
    internal CenterSendReceipt(
        string manifestHash, string? deviceSerialFingerprint, string? deviceIdFingerprint,
        Guid generationAtSend, FirmwareVersion tuple)
    {
        ManifestHash = manifestHash;
        DeviceSerialFingerprint = deviceSerialFingerprint;
        DeviceIdFingerprint = deviceIdFingerprint;
        GenerationAtSend = generationAtSend;
        Tuple = tuple;
    }

    public string ManifestHash { get; }
    public string? DeviceSerialFingerprint { get; }
    public string? DeviceIdFingerprint { get; }
    public Guid GenerationAtSend { get; }
    public FirmwareVersion Tuple { get; }
}

/// <summary>
/// Immutable wave manifest (E8.5.2): the full transition list (with write/restore
/// order) derived from one preview baseline snapshot, baseline values, masked
/// device fingerprints, the preview connection generation, safety attestations
/// and deferred/no-op items. Execution is session-bound (fix2 A-2): a manifest
/// loaded from file without a matching live preview on this runner/connection
/// is refused. The approval hash covers all contents (integrity).
/// </summary>
public sealed class WaveManifest
{
    internal WaveManifest(
        string waveId,
        bool isCenter,
        FirmwareVersion tuple,
        bool isRegistered,
        string? deviceSerialFingerprint,
        string? deviceIdFingerprint,
        Guid previewGeneration,
        bool safePowerStageAttested,
        string? brakingJustification,
        IReadOnlyList<string> safetyAttestations,
        IReadOnlyList<SettingsSnapshotValue> baselineValues,
        IReadOnlyList<WavePlannedTransition> groupTransitions,
        IReadOnlyList<WavePlannedTransition> singleTransitions,
        IReadOnlyList<WaveDeferredItem> deferred,
        IReadOnlyList<WaveNoOpItem> noOps,
        string approvalHash)
    {
        WaveId = waveId;
        IsCenter = isCenter;
        Tuple = tuple;
        IsRegistered = isRegistered;
        DeviceSerialFingerprint = deviceSerialFingerprint;
        DeviceIdFingerprint = deviceIdFingerprint;
        PreviewGeneration = previewGeneration;
        SafePowerStageAttested = safePowerStageAttested;
        BrakingJustification = brakingJustification;
        SafetyAttestations = safetyAttestations;
        BaselineValues = baselineValues;
        GroupTransitions = groupTransitions;
        SingleTransitions = singleTransitions;
        Deferred = deferred;
        NoOps = noOps;
        ApprovalHash = approvalHash;
    }

    public string WaveId { get; }
    public bool IsCenter { get; }
    public FirmwareVersion Tuple { get; }
    public bool IsRegistered { get; }
    /// <summary>Masked device fingerprints from the preview capture (never raw SerialKey/DeviceId).</summary>
    public string? DeviceSerialFingerprint { get; }
    public string? DeviceIdFingerprint { get; }
    /// <summary>Connection generation at preview time. Execution requires the live preview session to still be on it.</summary>
    public Guid PreviewGeneration { get; }
    public bool SafePowerStageAttested { get; }
    public string? BrakingJustification { get; }
    /// <summary>Operator-attested safety condition codes recorded at preview (procedural attestations, not technical proofs).</summary>
    public IReadOnlyList<string> SafetyAttestations { get; }
    public IReadOnlyList<SettingsSnapshotValue> BaselineValues { get; }
    public IReadOnlyList<WavePlannedTransition> GroupTransitions { get; }
    public IReadOnlyList<WavePlannedTransition> SingleTransitions { get; }
    public IReadOnlyList<WaveDeferredItem> Deferred { get; }
    public IReadOnlyList<WaveNoOpItem> NoOps { get; }
    public string ApprovalHash { get; }

    internal string ComputeHash() => ComputeHash(
        WaveId, IsCenter, Tuple, IsRegistered, DeviceSerialFingerprint, DeviceIdFingerprint, PreviewGeneration,
        SafePowerStageAttested, BrakingJustification, SafetyAttestations, BaselineValues, GroupTransitions, SingleTransitions, Deferred, NoOps);

    internal static string ComputeHash(
        string waveId, bool isCenter, FirmwareVersion tuple, bool isRegistered,
        string? deviceSerialFingerprint, string? deviceIdFingerprint, Guid previewGeneration,
        bool safePowerStageAttested, string? brakingJustification,
        IEnumerable<string> safetyAttestations,
        IEnumerable<SettingsSnapshotValue> baselineValues,
        IEnumerable<WavePlannedTransition> groupTransitions,
        IEnumerable<WavePlannedTransition> singleTransitions,
        IEnumerable<WaveDeferredItem> deferred,
        IEnumerable<WaveNoOpItem> noOps)
    {
        var sb = new StringBuilder();
        sb.Append(waveId).Append('|').Append(isCenter ? "center" : "fields").Append('|')
            .Append(tuple).Append('|').Append(isRegistered ? "PRO" : "Light").Append('|')
            .Append(deviceSerialFingerprint ?? "-").Append('|').Append(deviceIdFingerprint ?? "-").Append('|')
            .Append(previewGeneration).Append('|')
            .Append(safePowerStageAttested ? "safe-attested" : "safe-unattested").Append('|')
            .Append(brakingJustification ?? "-").Append('\n');
        foreach (string a in safetyAttestations.Distinct(StringComparer.Ordinal).OrderBy(a => a, StringComparer.Ordinal))
        {
            sb.Append("A:").Append(a).Append('\n');
        }

        foreach (SettingsSnapshotValue v in baselineValues.OrderBy(v => (byte)v.Field).ThenBy(v => v.Index))
        {
            sb.Append("B:").Append((byte)v.Field).Append(':').Append(v.Index).Append('=').Append(v.Value?.ToString() ?? "null").Append('\n');
        }

        foreach (WavePlannedTransition t in groupTransitions)
        {
            sb.Append("G:").Append((byte)t.Field).Append(':').Append(t.Index).Append(':').Append(t.From).Append("->").Append(t.To).Append('\n');
        }

        foreach (WavePlannedTransition t in singleTransitions)
        {
            sb.Append("S:").Append((byte)t.Field).Append(':').Append(t.Index).Append(':').Append(t.From).Append("->").Append(t.To).Append('\n');
        }

        foreach (WaveDeferredItem d in deferred)
        {
            sb.Append("D:").Append((byte)d.Field).Append(':').Append(d.Index).Append(':').Append(d.Reason).Append('\n');
        }

        foreach (WaveNoOpItem n in noOps)
        {
            sb.Append("N:").Append((byte)n.Field).Append(':').Append(n.Index).Append('=').Append(n.Value).Append('\n');
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()))).ToLowerInvariant();
    }

    /// <summary>Serializes this manifest (including baseline values and approval hash) to JSON for owner approval handoff.
    /// Serialized manifests are for viewing/reporting only; execution requires a live session preview (fix2 A-2).</summary>
    public string ToJson() => System.Text.Json.JsonSerializer.Serialize(new ManifestDto(
        WaveId, IsCenter, Tuple, IsRegistered, DeviceSerialFingerprint, DeviceIdFingerprint, PreviewGeneration,
        SafePowerStageAttested, BrakingJustification, [.. SafetyAttestations],
        [.. BaselineValues.Select(v => new BaselineValueDto((byte)v.Field, v.Index, v.Value))],
        [.. GroupTransitions.Select(t => new TransitionDto((byte)t.Field, t.Index, t.From, t.To))],
        [.. SingleTransitions.Select(t => new TransitionDto((byte)t.Field, t.Index, t.From, t.To))],
        [.. Deferred.Select(d => new DeferredDto((byte)d.Field, d.Index, d.Reason))],
        [.. NoOps.Select(n => new NoOpDto((byte)n.Field, n.Index, n.Value))],
        ApprovalHash));

    /// <summary>Deserializes a manifest previously produced by <see cref="ToJson"/> (viewing/reporting; execution still requires session binding).</summary>
    public static WaveManifest FromJson(string json)
    {
        ManifestDto dto = System.Text.Json.JsonSerializer.Deserialize<ManifestDto>(json)
            ?? throw new InvalidOperationException("Manifest JSON is empty.");
        return new WaveManifest(
            dto.WaveId, dto.IsCenter, dto.Tuple, dto.IsRegistered,
            dto.DeviceSerialFingerprint, dto.DeviceIdFingerprint, dto.PreviewGeneration,
            dto.SafePowerStageAttested, dto.BrakingJustification, dto.SafetyAttestations ?? [],
            [.. dto.BaselineValues.Select(v => new SettingsSnapshotValue((FieldId)v.Field, v.Index, v.Value))],
            [.. dto.GroupTransitions.Select(t => new WavePlannedTransition((FieldId)t.Field, t.Index, t.From, t.To))],
            [.. dto.SingleTransitions.Select(t => new WavePlannedTransition((FieldId)t.Field, t.Index, t.From, t.To))],
            [.. dto.Deferred.Select(d => new WaveDeferredItem((FieldId)d.Field, d.Index, d.Reason))],
            [.. dto.NoOps.Select(n => new WaveNoOpItem((FieldId)n.Field, n.Index, n.Value))],
            dto.ApprovalHash);
    }

    private sealed record ManifestDto(
        string WaveId, bool IsCenter, FirmwareVersion Tuple, bool IsRegistered,
        string? DeviceSerialFingerprint, string? DeviceIdFingerprint, Guid PreviewGeneration,
        bool SafePowerStageAttested, string? BrakingJustification, IReadOnlyList<string>? SafetyAttestations,
        IReadOnlyList<BaselineValueDto> BaselineValues,
        IReadOnlyList<TransitionDto> GroupTransitions,
        IReadOnlyList<TransitionDto> SingleTransitions,
        IReadOnlyList<DeferredDto> Deferred,
        IReadOnlyList<NoOpDto> NoOps,
        string ApprovalHash);

    private sealed record BaselineValueDto(byte Field, int Index, long? Value);

    private sealed record TransitionDto(byte Field, int Index, long From, long To);

    private sealed record DeferredDto(byte Field, int Index, string Reason);

    private sealed record NoOpDto(byte Field, int Index, long Value);

    /// <summary>Reconstructs the preview baseline snapshot object from the manifest values.</summary>
    public SettingsSnapshot ToBaselineSnapshot()
        => new()
        {
            FirmwareReleaseType = Tuple.ReleaseType,
            FirmwareMajor = Tuple.Major,
            FirmwareMinor = Tuple.Minor,
            FirmwarePatch = Tuple.Patch,
            IsRegistered = IsRegistered,
            DeviceSerialFingerprint = DeviceSerialFingerprint,
            DeviceIdFingerprint = DeviceIdFingerprint,
            Values = [.. BaselineValues],
        };
}

/// <summary>Wave templates W1–W7 (E8.5.2 plan v2 + fix1/fix2 corrections). Preview generation
/// is read-only with respect to the device: it only reads an already-captured baseline.</summary>
public static class WaveCatalog
{
    /// <summary>Operator-attestation codes required before execution of the given manifest's included operations.</summary>
    public static IReadOnlyList<string> RequiredSafetyConditions(WaveManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var required = new List<string>();
        void Require(string code)
        {
            if (!required.Contains(code))
            {
                required.Add(code);
            }
        }

        if (manifest.IsCenter)
        {
            Require("position-readings-sequence");
            return required;
        }

        bool hasGroup = manifest.GroupTransitions.Count > 0;
        bool HasSingle(FieldId f) => manifest.SingleTransitions.Any(t => t.Field == f);

        if (hasGroup || manifest.SingleTransitions.Count > 0)
        {
            Require("wheel-stationary");
            Require("hands-off");
        }

        if (HasSingle(FieldId.IntegratedSpringStrength))
        {
            Require("integrated-spring-separate-cycle-acknowledged");
        }

        if (manifest.WaveId == "W2-A" && hasGroup)
        {
            Require("power-reduction-order-acknowledged");
        }

        if (HasSingle(FieldId.BrakingLimit))
        {
            Require("braking-justification-acknowledged");
        }

        if (manifest.WaveId == "W4-A")
        {
            Require("no-calibration-launch");
        }

        if (manifest.WaveId == "W4-B")
        {
            Require("no-hand-force-check");
            if (HasSingle(FieldId.ForceEnabled))
            {
                Require("forceenabled-readback-not-proof-acknowledged");
            }
        }

        if (manifest.WaveId == "W4-C")
        {
            Require("no-hand-force-check");
        }

        if (manifest.WaveId is "W5-B" or "W5-C" or "W5-D" or "W5-E"
            && manifest.SingleTransitions.Any(t => t.Field is FieldId.EncoderDirection or FieldId.ForceDirection or FieldId.PolePairs or FieldId.EncoderCPR))
        {
            Require("power-stage-disable-confirmed");
        }

        return required;
    }

    public static WaveManifest Generate(
        string waveId, SettingsSnapshot baseline, WavePreviewOptions? options = null, Guid previewGeneration = default)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        options ??= new WavePreviewOptions();

        if (waveId == "W7")
        {
            return Create(waveId, isCenter: true, baseline, options, previewGeneration, [], [], [], []);
        }

        var group = new List<WavePlannedTransition>();
        var singles = new List<WavePlannedTransition>();
        var deferred = new List<WaveDeferredItem>();
        var noOps = new List<WaveNoOpItem>();

        long V(FieldId field, int index = 0)
            => baseline.GetValue(field, index)
               ?? throw new InvalidOperationException($"Baseline has no value for {field}[{index}]; preview refused.");

        void Add(List<WavePlannedTransition> list, FieldId field, int index, long to)
        {
            long from = V(field, index);
            if (from == to)
            {
                noOps.Add(new WaveNoOpItem(field, index, from));
            }
            else
            {
                list.Add(new WavePlannedTransition(field, index, from, to));
            }
        }

        void Defer(FieldId field, int index, string reason) => deferred.Add(new WaveDeferredItem(field, index, reason));

        // W5-B..E engineering singles: included only with confirmed safe hardware
        // power-stage disable (link preserved) and, at execution, D06 owner
        // confirmation; an attestation code alone never substitutes isolation.
        void AddEngineeringSingle(FieldId field, Func<long> target, string separateWave)
        {
            if (options.SafePowerStageDisableConfirmed)
            {
                Add(singles, field, 0, target());
            }
            else
            {
                Defer(field, 0,
                    $"Deferred: separate D06 trial {separateWave} requires confirmed safe hardware power-stage disable with controller link preserved");
            }
        }

        switch (waveId)
        {
            case "W1-A":
                // Owner decision 2026-12-11: W1 is split - W1-A is the four-parameter
                // group alone; IntegratedSpring runs only as separate W1-B.
                Add(group, FieldId.StaticDampeningStrength, 0, 3);
                Add(group, FieldId.DirectXSpringStrength, 0, 50);
                Add(group, FieldId.DirectXConstantStrength, 0, 50);
                Add(group, FieldId.DirectXPeriodicStrength, 0, 60);
                break;
            case "W1-B":
                // Owner decision 2026-12-11: minimal step 0->5 to prove write/read-back/restore
                // correctness only; centering-force strength is deliberately not tested.
                Add(singles, FieldId.IntegratedSpringStrength, 0, 5);
                break;
            case "W2-A":
                // Owner decision 2026-12-11: power-reduction group alone (PowerLimit first,
                // restored last); SoftStopDampening and DirectXConstantDirection run only as
                // separate W2-B/W2-C trials; BrakingLimit stays Deferred until a separate decision.
                Add(group, FieldId.PowerLimit, 0, 30);
                Add(group, FieldId.TotalEffectStrength, 0, 50);
                Add(group, FieldId.SoftStopStrength, 0, 50);
                Defer(FieldId.SoftStopDampeningStrength, 0,
                    "Deferred: separate trial W2-B by separate owner permission");
                Defer(FieldId.DirectXConstantDirection, 0,
                    "Deferred: separate trial W2-C by separate owner permission");
                Defer(FieldId.BrakingLimit, 0,
                    "Deferred: BrakingLimit remains Deferred until a separate owner decision (no automatic step)");
                break;
            case "W2-B":
                // Owner decision 2026-12-11: minimal step 0->5 only (write/read-back/restore
                // correctness), no soft-stop force strength is being characterized.
                Add(singles, FieldId.SoftStopDampeningStrength, 0, 5);
                break;
            case "W2-C":
                Add(singles, FieldId.DirectXConstantDirection, 0, V(FieldId.DirectXConstantDirection) == 1 ? -1 : 1);
                break;
            case "W3":
            {
                long motionTo = V(FieldId.MotionRange) + 180;
                if (motionTo > 1080)
                {
                    throw new InvalidOperationException(
                        $"MotionRange target {motionTo} exceeds the Racing Hub 1080 cap from baseline {V(FieldId.MotionRange)}; preview refused.");
                }

                Add(group, FieldId.MotionRange, 0, motionTo);
                Add(group, FieldId.SoftStopRange, 0, Math.Min(255, V(FieldId.SoftStopRange) + 10));
                Add(group, FieldId.DynamicDampeningStrength, 0, 50);
                break;
            }
            case "W4-A":
                // Owner decision 2026-12-11: W4 is split - W4-A is the calibration
                // parameter group alone; ForceEnabled and DebugTorque run only as
                // separate W4-B/W4-C trials with independent approvals. Calibration
                // itself is never launched by this wave.
                Add(group, FieldId.CalibrationMagnitude, 0, 10);
                Add(group, FieldId.CalibrationSpeed, 0, 50);
                Defer(FieldId.ForceEnabled, 0,
                    "Deferred: separate trial W4-B by separate owner permission");
                Defer(FieldId.DebugTorque, 0,
                    "Deferred: separate trial W4-C by separate owner permission");
                break;
            case "W4-B":
                if (V(FieldId.ForceEnabled) == 1)
                {
                    Add(singles, FieldId.ForceEnabled, 0, 0);
                }
                else
                {
                    Defer(FieldId.ForceEnabled, 0,
                        "Deferred: ForceEnabled baseline is Off; this wave never enables forces automatically");
                }
                break;
            case "W4-C":
                Add(singles, FieldId.DebugTorque, 0, V(FieldId.DebugTorque) == 1 ? 0 : 1);
                break;
            case "W5-A":
                // Owner decision 2026-12-11: W5 is split - W5-A is the compatible
                // group alone; EncoderDirection/ForceDirection/PolePairs/EncoderCPR
                // run only as separate W5-B..W5-E D06 trials.
                if (V(FieldId.PGain) == 10)
                {
                    Add(group, FieldId.PGain, 0, 11);
                }
                else if (V(FieldId.PGain) == 11)
                {
                    Add(group, FieldId.PGain, 0, 10);
                }
                else
                {
                    Defer(FieldId.PGain, 0,
                        "Deferred: PGain baseline outside the proven 10<->11 pair; no automatic step is generated (H-01)");
                }

                Add(group, FieldId.IGain, 0, Math.Min(500, V(FieldId.IGain) + 10));
                Add(group, FieldId.PositionSmoothing, 0, 10);
                Add(group, FieldId.SpeedBufferSize, 0, 4);
                Defer(FieldId.EncoderDirection, 0,
                    "Deferred: separate D06 trial W5-B requires confirmed safe hardware power-stage disable");
                Defer(FieldId.ForceDirection, 0,
                    "Deferred: separate D06 trial W5-C requires confirmed safe hardware power-stage disable");
                Defer(FieldId.PolePairs, 0,
                    "Deferred: separate D06 trial W5-D requires confirmed safe hardware power-stage disable");
                Defer(FieldId.EncoderCPR, 0,
                    "Deferred: separate D06 trial W5-E requires confirmed safe hardware power-stage disable");
                break;
            case "W5-B":
                AddEngineeringSingle(FieldId.EncoderDirection,
                    () => V(FieldId.EncoderDirection) == 1 ? -1 : 1, "W5-B");
                break;
            case "W5-C":
                AddEngineeringSingle(FieldId.ForceDirection,
                    () => V(FieldId.ForceDirection) == 1 ? -1 : 1, "W5-C");
                break;
            case "W5-D":
                AddEngineeringSingle(FieldId.PolePairs, () => V(FieldId.PolePairs) + 1, "W5-D");
                break;
            case "W5-E":
                AddEngineeringSingle(FieldId.EncoderCPR, () => Math.Max(1, V(FieldId.EncoderCPR) - 1), "W5-E");
                break;
            case "W6-A":
                // Owner decision 2026-12-11: W6 is split into independent grouped
                // trials. W6-A is the ADC index-1 group alone (exact transitions;
                // AdcMaxDeadZone target stays within the catalog semantic maximum).
                // Index 1 is a middle channel; neighbors must remain unchanged
                // (full-diff isolation), and idx1 <-> Rx/Ry/Rz is NOT proven.
                Add(group, FieldId.AdcMinDeadZone, 1, 100);
                Add(group, FieldId.AdcMaxDeadZone, 1, 32700);
                Add(group, FieldId.AdcSmoothing, 1, 60);
                Add(group, FieldId.AdcToButtonLow, 1, 20);
                Add(group, FieldId.AdcToButtonHigh, 1, 90);
                Add(group, FieldId.AdcInvert, 1, 1);
                Defer(FieldId.PinMode, 2, "Deferred: separate grouped trial W6-B");
                Defer(FieldId.ButtonMode, 4, "Deferred: separate grouped trial W6-C");
                Defer(FieldId.ExtensionMode, 0, "Deferred: separate grouped trial W6-D");
                break;
            case "W6-B":
                // PinMode read-back mismatch stops the wave like ForceEnabled
                // (no weakened read-back); PinMode application timing may be
                // deferred (Save), read-back proves RAM value only.
                Add(group, FieldId.PinMode, 2, 1);
                Add(group, FieldId.PinMode, 8, 3);
                Defer(FieldId.AdcMinDeadZone, 1, "Deferred: separate grouped trial W6-A");
                Defer(FieldId.ButtonMode, 4, "Deferred: separate grouped trial W6-C");
                Defer(FieldId.ExtensionMode, 0, "Deferred: separate grouped trial W6-D");
                break;
            case "W6-C":
                Add(group, FieldId.ButtonMode, 4, 2);
                Add(group, FieldId.ButtonMode, 31, 2);
                Defer(FieldId.AdcMinDeadZone, 1, "Deferred: separate grouped trial W6-A");
                Defer(FieldId.PinMode, 2, "Deferred: separate grouped trial W6-B");
                Defer(FieldId.ExtensionMode, 0, "Deferred: separate grouped trial W6-D");
                break;
            case "W6-D1":
                // Owner decision 2026-12-11: W6-D is split - W6-D1 covers only the
                // four SPI parameter fields while ExtensionMode stays Disabled
                // (all fields are shown/editable in the original Setup at Disabled;
                // the core has no dependency gate between them). ExtensionMode
                // itself is the separate Deferred W6-D2 trial below; the combined
                // five-parameter scenario is excluded from execution.
                Add(group, FieldId.SpiMode, 0, 1);
                Add(group, FieldId.SpiLatchMode, 0, 1);
                Add(group, FieldId.SpiLatchDelay, 0, 20);
                Add(group, FieldId.SpiClkPulseLength, 0, 5);
                Defer(FieldId.ExtensionMode, 0,
                    "Deferred: separate trial W6-D2 until ExtensionMode Custom safety (incl. MT6701 encoder conflict) is confirmed");
                Defer(FieldId.AdcMinDeadZone, 1, "Deferred: separate grouped trial W6-A");
                Defer(FieldId.PinMode, 2, "Deferred: separate grouped trial W6-B");
                Defer(FieldId.ButtonMode, 4, "Deferred: separate grouped trial W6-C");
                break;
            case "W6-D2":
                Defer(FieldId.ExtensionMode, 0,
                    "Deferred: ExtensionMode Custom trial W6-D2 until safety confirmation (incl. MT6701 encoder conflict assessment)");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(waveId), waveId,
                    "Unknown wave id (expected W1-A, W1-B, W2-A, W2-B, W2-C, W3, W4-A, W4-B, W4-C, W5-A, W5-B, W5-C, W5-D, W5-E, W6-A, W6-B, W6-C, W6-D1, W6-D2, W7; combined W1/W2/W4/W5/W6/W6-D were retired by owner decisions 2026-12-11).");
        }

        if (group.Count == 0 && singles.Count == 0)
        {
            throw new InvalidOperationException($"Wave {waveId} preview has no effective transitions from this baseline; refused.");
        }

        return Create(waveId, isCenter: false, baseline, options, previewGeneration, group, singles, deferred, noOps);
    }

    private static WaveManifest Create(
        string waveId, bool isCenter, SettingsSnapshot baseline, WavePreviewOptions options, Guid previewGeneration,
        IReadOnlyList<WavePlannedTransition> group,
        IReadOnlyList<WavePlannedTransition> singles,
        IReadOnlyList<WaveDeferredItem> deferred,
        IReadOnlyList<WaveNoOpItem> noOps)
    {
        var values = baseline.Values.OrderBy(v => (byte)v.Field).ThenBy(v => v.Index).ToList();
        var attestations = options.OperatorAttestations
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .Select(a => a.Trim())
            .Distinct(StringComparer.Ordinal)
            .OrderBy(a => a, StringComparer.Ordinal)
            .ToList();
        string hash = WaveManifest.ComputeHash(
            waveId, isCenter, baseline.Firmware, baseline.IsRegistered,
            baseline.DeviceSerialFingerprint, baseline.DeviceIdFingerprint, previewGeneration,
            options.SafePowerStageDisableConfirmed, options.BrakingLimitJustification,
            attestations, values, group, singles, deferred, noOps);
        return new WaveManifest(
            waveId, isCenter, baseline.Firmware, baseline.IsRegistered,
            baseline.DeviceSerialFingerprint, baseline.DeviceIdFingerprint, previewGeneration,
            options.SafePowerStageDisableConfirmed, options.BrakingLimitJustification,
            attestations, values, group, singles, deferred, noOps, hash);
    }
}

/// <summary>Result of one wave execution, with evidence separated by kind (E8.5.2).</summary>
public sealed record WaveExecutionResult(
    bool Completed,
    string Stage,
    IReadOnlyList<SettingsWriteResult> Results,
    IReadOnlyList<GenericCommandResult> GenericResults,
    IReadOnlyList<WaveDeferredItem> Deferred,
    string ReportText,
    CenterSendReceipt? CenterReceipt = null);

/// <summary>
/// Executes one approved wave manifest through the single generalized writer
/// pipeline (E8.5.2 + fix2). Authorization is layered: owner approval of the
/// exact preview hash, hash integrity, catalog conformance regenerated from the
/// manifest baseline, safety-attestation completeness, live session binding
/// (this runner previewed the manifest on this channel and connection
/// generation), and live baseline/device revalidation. The shared channel gate
/// is held as an exclusive lease for the whole execution; inner writer calls
/// use cycle entry points without re-acquiring (same-thread external calls,
/// including D06 callbacks, receive Busy). On any failure the wave stops
/// immediately: no further sends and no automatic rollback. Center (W7,
/// simplified by owner decision 2026-12-11) sends exactly one command and
/// completes only via verification bound to the receipt of that actual send,
/// with operator before/after readings at the same physical position in the
/// same session — no power-cycle and no second Center command.
/// </summary>
public sealed class WaveRunner
{
    private readonly IFFBeastChannel _channel;
    private readonly FirmwareCompatibility _compatibility;
    private readonly ISettingsConfirmation? _confirmation;
    private readonly ISettingsOperationJournal? _journal;
    private string? _sessionPreviewHash;
    private Guid _sessionGeneration;
    private bool _sessionPreviewLive;
    private bool _centerSent;

    public WaveRunner(
        IFFBeastChannel channel,
        FirmwareCompatibility compatibility,
        ISettingsConfirmation? confirmation = null,
        ISettingsOperationJournal? journal = null)
    {
        _channel = channel ?? throw new ArgumentNullException(nameof(channel));
        _compatibility = compatibility ?? throw new ArgumentNullException(nameof(compatibility));
        _confirmation = confirmation;
        _journal = journal;
    }

    /// <summary>Read-only preview on this runner's live connection: captures the baseline,
    /// binds the session to the current connection generation and builds the immutable manifest. Sends nothing.</summary>
    public WaveManifest Preview(string waveId, WavePreviewOptions? options = null)
    {
        Guid generation = _channel.SessionGeneration;
        SettingsSnapshot baseline = SettingsSnapshot.CaptureFromChannel(_channel);
        if (_channel.SessionGeneration != generation)
        {
            throw new InvalidOperationException("Connection generation changed during preview capture; preview refused.");
        }

        WaveManifest manifest = WaveCatalog.Generate(waveId, baseline, options, generation);
        _sessionPreviewHash = manifest.ApprovalHash;
        _sessionGeneration = generation;
        _sessionPreviewLive = true;
        return manifest;
    }

    public WaveExecutionResult Execute(WaveManifest manifest, WaveApproval approval)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(approval);
        var results = new List<SettingsWriteResult>();
        var generic = new List<GenericCommandResult>();

        WaveExecutionResult Stop(string stage, string detail)
        {
            string report = BuildReport(manifest, completed: false, stage, detail, results, generic, centerEvidence: null);
            return new WaveExecutionResult(false, stage, results, generic, manifest.Deferred, report);
        }

        if (!approval.OwnerConfirmed
            || !string.Equals(approval.ApprovedHash?.Trim(), manifest.ApprovalHash, StringComparison.OrdinalIgnoreCase))
        {
            return Stop("owner-approval", "explicit owner approval of this exact preview hash is required; execution refused");
        }

        if (!string.Equals(manifest.ComputeHash(), manifest.ApprovalHash, StringComparison.OrdinalIgnoreCase))
        {
            return Stop("manifest-hash", "manifest content does not match its approved hash; execution refused");
        }

        WaveManifest expected;
        try
        {
            expected = WaveCatalog.Generate(manifest.WaveId, manifest.ToBaselineSnapshot(),
                new WavePreviewOptions
                {
                    SafePowerStageDisableConfirmed = manifest.SafePowerStageAttested,
                    BrakingLimitTarget = manifest.SingleTransitions.FirstOrDefault(t => t.Field == FieldId.BrakingLimit)?.To,
                    BrakingLimitJustification = manifest.BrakingJustification,
                    OperatorAttestations = manifest.SafetyAttestations,
                }, manifest.PreviewGeneration);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentOutOfRangeException)
        {
            return Stop("catalog-conformance", $"manifest cannot be regenerated from its baseline ({ex.GetType().Name}); execution refused");
        }

        if (!SameManifest(expected, manifest))
        {
            return Stop("catalog-conformance",
                "manifest transitions/deferred/no-ops do not match the approved wave catalog for this baseline; execution refused");
        }

        IReadOnlyList<string> requiredSafety = WaveCatalog.RequiredSafetyConditions(manifest);
        string[] missingSafety = [.. requiredSafety.Where(c => !manifest.SafetyAttestations.Contains(c, StringComparer.Ordinal))];
        if (missingSafety.Length > 0)
        {
            return Stop("safety-attestation",
                $"missing required safety attestations: {string.Join(", ", missingSafety)}; execution refused");
        }

        if (!_sessionPreviewLive
            || !string.Equals(_sessionPreviewHash, manifest.ApprovalHash, StringComparison.Ordinal)
            || manifest.PreviewGeneration == Guid.Empty
            || _sessionGeneration != manifest.PreviewGeneration
            || _channel.SessionGeneration != _sessionGeneration)
        {
            return Stop("session-binding",
                "manifest was not previewed in this live session/connection generation; new preview and owner approval required");
        }

        if (_centerSent)
        {
            return Stop("center-already-sent", "Center was already sent in this session; no further modifying commands are permitted");
        }

        var writer = new SettingsWriter(_channel, _compatibility, BuildTrial(manifest), _confirmation, _journal);
        using IDisposable? lease = writer.TryAcquireExclusiveScope();
        if (lease is null)
        {
            return Stop("busy", "another modifying operation holds the channel gate; wave refused as Busy");
        }

        Guid generation = _channel.SessionGeneration;
        if (generation != _sessionGeneration)
        {
            return Stop("session-binding", "connection generation changed before execution; new preview required");
        }

        SettingsSnapshot fresh;
        try
        {
            fresh = SettingsSnapshot.CaptureFromChannel(_channel);
        }
        catch (Exception ex)
        {
            return Stop("preview-revalidation", $"baseline capture failed ({ex.GetType().Name}); nothing sent");
        }

        SettingsSnapshot baseline = manifest.ToBaselineSnapshot();
        bool deviceMatches = string.Equals(fresh.DeviceSerialFingerprint, manifest.DeviceSerialFingerprint, StringComparison.Ordinal)
            && string.Equals(fresh.DeviceIdFingerprint, manifest.DeviceIdFingerprint, StringComparison.Ordinal);
        bool baselineMatches;
        try
        {
            baselineMatches = fresh.CompatibilityId == baseline.CompatibilityId
                && SettingsDiffer.Diff(baseline, fresh).Count == 0;
        }
        catch (InvalidOperationException)
        {
            baselineMatches = false;
        }

        if (!deviceMatches)
        {
            return Stop("device-binding", "live device fingerprints do not match the preview device; execution refused");
        }

        if (!baselineMatches || generation != _channel.SessionGeneration)
        {
            return Stop("preview-revalidation", "live state or connection generation differs from the approved preview; new preview required, nothing sent");
        }

        if (manifest.IsCenter)
        {
            GenericCommandResult center = writer.SendGenericForCycle(0x04);
            generic.Add(center);
            if (center.Outcome != GenericCommandOutcome.Sent)
            {
                return Stop("center-send", $"Center command outcome {center.Outcome}: {center.Detail}");
            }

            _centerSent = true;
            SettingsSnapshot after;
            try
            {
                after = SettingsSnapshot.CaptureFromChannel(_channel);
            }
            catch (Exception ex)
            {
                return Stop("center-verify", $"post-Center capture failed ({ex.GetType().Name})");
            }

            if (!DiffIsZero(fresh, after))
            {
                return Stop("center-verify", "settings changed around Center; expected zero diff");
            }

            var receipt = new CenterSendReceipt(
                manifest.ApprovalHash, manifest.DeviceSerialFingerprint, manifest.DeviceIdFingerprint,
                generation, manifest.Tuple);
            string report = BuildReport(manifest, completed: false, "center-sent-awaiting-readings",
                "Center sent once and settings snapshot unchanged; completion requires VerifyCenterAfterReadings with the receipt from this send and operator before/after readings at the same physical position (no power-cycle, no second Center)",
                results, generic, centerEvidence: "before/after position readings are recorded by the operator at verification time, never in advance");
            return new WaveExecutionResult(false, "center-sent-awaiting-readings", results, generic, manifest.Deferred, report, receipt);
        }

        SettingsSnapshot working = fresh;

        if (manifest.GroupTransitions.Count > 0)
        {
            GroupWriteResult group = writer.ExecuteGroupForCycle(working,
                [.. manifest.GroupTransitions.Select(t => new GroupWriteOperation(t.Field, t.Index, t.From, t.To))]);
            results.AddRange(group.Results);
            if (!group.Completed)
            {
                return Stop("write-group", $"group stopped at operation {group.FailedIndex}; no restore attempted");
            }

            SettingsSnapshot expectedAfterGroup = ApplyAll(working, manifest.GroupTransitions);
            SettingsSnapshot? capturedAfterGroup = CaptureOrNull();
            if (capturedAfterGroup is null || !DiffIsZero(expectedAfterGroup, capturedAfterGroup))
            {
                return Stop("verify-group", "post-group snapshot does not equal baseline + expected group changes; no restore attempted");
            }

            working = capturedAfterGroup;

            GroupWriteResult restore = writer.ExecuteGroupForCycle(working,
                [.. manifest.GroupTransitions.Reverse().Select(t => new GroupWriteOperation(t.Field, t.Index, t.To, t.From))],
                isRestore: true);
            results.AddRange(restore.Results);
            if (!restore.Completed)
            {
                return Stop("restore-group", $"restore stopped at operation {restore.FailedIndex}; manual recovery decision required");
            }

            if (!VerifyZeroDiff(baseline))
            {
                return Stop("restore-verify", "final snapshot differs from baseline after restore");
            }

            working = baseline;
        }

        foreach (WavePlannedTransition single in manifest.SingleTransitions)
        {
            SettingsWriteResult write = writer.WriteForCycle(working, single.Field, single.Index, single.To, isRestore: false);
            results.Add(write);
            if (write.Outcome != SettingsWriteOutcome.AppliedVerified)
            {
                return Stop("write-single", $"single {single.Field}[{single.Index}] failed with {write.Outcome}; wave stopped, no further sends");
            }

            SettingsSnapshot afterWrite;
            try
            {
                afterWrite = SettingsSnapshot.CaptureFromChannel(_channel);
            }
            catch (Exception ex)
            {
                return Stop("verify-single", $"post-write capture failed ({ex.GetType().Name}); no restore attempted");
            }

            if (!DiffIsZero(ApplyAll(working, [single]), afterWrite))
            {
                return Stop("verify-single", $"post-write snapshot for {single.Field}[{single.Index}] has unexpected changes; no restore attempted");
            }

            SettingsWriteResult restore = writer.RestoreForCycle(afterWrite, single.Field, single.Index, single.From);
            results.Add(restore);
            if (restore.Outcome != SettingsWriteOutcome.AppliedVerified)
            {
                return Stop("restore-single", $"restore of {single.Field}[{single.Index}] failed with {restore.Outcome}");
            }
        }

        if (!VerifyZeroDiff(baseline))
        {
            return Stop("restore-verify", "final snapshot differs from baseline");
        }

        string finalReport = BuildReport(manifest, completed: true, "completed",
            "group and singles applied, verified and restored", results, generic, centerEvidence: null);
        return new WaveExecutionResult(true, "completed", results, generic, manifest.Deferred, finalReport);

        bool VerifyZeroDiff(SettingsSnapshot expectedBaseline)
        {
            SettingsSnapshot? final = CaptureOrNull();
            return final is not null && DiffIsZero(expectedBaseline, final);
        }

        bool DiffIsZero(SettingsSnapshot expected, SettingsSnapshot actual)
        {
            try
            {
                return SettingsDiffer.Diff(expected, actual).Count == 0;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }

        SettingsSnapshot? CaptureOrNull()
        {
            try
            {
                return SettingsSnapshot.CaptureFromChannel(_channel);
            }
            catch (Exception)
            {
                return null;
            }
        }
    }

    /// <summary>
    /// W7 completion (fix2 A-6, simplified by owner decision 2026-12-11):
    /// exactly one Center send in this live session, verified against the
    /// in-memory receipt of that actual send (same session lineage and
    /// connection generation), the same device fingerprints, unchanged
    /// settings, and both operator position readings (before/after) recorded
    /// at the same physical position. No power-cycle and no second Center
    /// command are involved. Without a valid receipt W7 can never complete.
    /// A successful Center send is not itself proof of the physical result —
    /// the readings are the operator's evidence.
    /// </summary>
    public WaveExecutionResult VerifyCenterAfterReadings(
        WaveManifest manifest, WaveApproval approval, CenterSendReceipt? receipt,
        string? beforeReading, string? afterReading)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(approval);
        var results = new List<SettingsWriteResult>();
        var generic = new List<GenericCommandResult>();

        WaveExecutionResult Stop(string stage, string detail)
        {
            string report = BuildReport(manifest, false, stage, detail, results, generic,
                centerEvidence: $"before=[{beforeReading}] after=[{afterReading}]");
            return new WaveExecutionResult(false, stage, results, generic, manifest.Deferred, report);
        }

        if (!manifest.IsCenter)
        {
            return Stop("center-verify", "manifest is not a Center (W7) wave");
        }

        if (!approval.OwnerConfirmed
            || !string.Equals(approval.ApprovedHash?.Trim(), manifest.ApprovalHash, StringComparison.OrdinalIgnoreCase))
        {
            return Stop("owner-approval", "explicit owner approval of this exact preview hash is required");
        }

        if (!string.Equals(manifest.ComputeHash(), manifest.ApprovalHash, StringComparison.OrdinalIgnoreCase))
        {
            return Stop("manifest-hash", "manifest content does not match its approved hash");
        }

        if (receipt is null
            || !string.Equals(receipt.ManifestHash, manifest.ApprovalHash, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(receipt.DeviceSerialFingerprint, manifest.DeviceSerialFingerprint, StringComparison.Ordinal)
            || !string.Equals(receipt.DeviceIdFingerprint, manifest.DeviceIdFingerprint, StringComparison.Ordinal)
            || !receipt.Tuple.Equals(manifest.Tuple))
        {
            return Stop("center-receipt", "no valid Center send receipt bound to this manifest/device; W7 cannot complete");
        }

        if (!_sessionPreviewLive
            || !string.Equals(_sessionPreviewHash, manifest.ApprovalHash, StringComparison.Ordinal)
            || receipt.GenerationAtSend != _sessionGeneration
            || receipt.GenerationAtSend != _channel.SessionGeneration)
        {
            return Stop("center-receipt", "receipt is not from this live session/connection generation; W7 cannot complete");
        }

        if (string.IsNullOrWhiteSpace(beforeReading) || string.IsNullOrWhiteSpace(afterReading))
        {
            return Stop("center-awaiting-readings", "both operator position readings (before and after Center at the same physical position) are required");
        }

        SettingsSnapshot fresh;
        try
        {
            fresh = SettingsSnapshot.CaptureFromChannel(_channel);
        }
        catch (Exception ex)
        {
            return Stop("center-verify", $"post-Center capture failed ({ex.GetType().Name})");
        }

        SettingsSnapshot baseline = manifest.ToBaselineSnapshot();
        bool deviceMatches = string.Equals(fresh.DeviceSerialFingerprint, manifest.DeviceSerialFingerprint, StringComparison.Ordinal)
            && string.Equals(fresh.DeviceIdFingerprint, manifest.DeviceIdFingerprint, StringComparison.Ordinal);
        bool settingsMatch;
        try
        {
            settingsMatch = fresh.CompatibilityId == baseline.CompatibilityId
                && SettingsDiffer.Diff(baseline, fresh).Count == 0;
        }
        catch (InvalidOperationException)
        {
            settingsMatch = false;
        }

        if (!deviceMatches)
        {
            return Stop("device-binding", "device fingerprints do not match the preview device");
        }

        if (!settingsMatch)
        {
            return Stop("center-verify", "settings differ from the preview baseline");
        }

        string report = BuildReport(manifest, true, "completed",
            "Center verified: settings unchanged vs baseline; operator before/after readings recorded (no power-cycle, single Center command)",
            results, generic,
            centerEvidence: $"before=[{beforeReading}] after=[{afterReading}]");
        return new WaveExecutionResult(true, "completed", results, generic, manifest.Deferred, report);
    }

    internal static bool SameManifest(WaveManifest a, WaveManifest b)
        => a.WaveId == b.WaveId
           && a.IsCenter == b.IsCenter
           && a.Tuple.Equals(b.Tuple)
           && a.IsRegistered == b.IsRegistered
           && string.Equals(a.DeviceSerialFingerprint, b.DeviceSerialFingerprint, StringComparison.Ordinal)
           && string.Equals(a.DeviceIdFingerprint, b.DeviceIdFingerprint, StringComparison.Ordinal)
           && a.PreviewGeneration == b.PreviewGeneration
           && a.SafePowerStageAttested == b.SafePowerStageAttested
           && string.Equals(a.BrakingJustification, b.BrakingJustification, StringComparison.Ordinal)
           && a.SafetyAttestations.SequenceEqual(b.SafetyAttestations, StringComparer.Ordinal)
           && a.GroupTransitions.SequenceEqual(b.GroupTransitions)
           && a.SingleTransitions.SequenceEqual(b.SingleTransitions)
           && a.Deferred.SequenceEqual(b.Deferred)
           && a.NoOps.SequenceEqual(b.NoOps);

    private static SettingsSnapshot ApplyAll(SettingsSnapshot source, IEnumerable<WavePlannedTransition> transitions)
    {
        var result = new SettingsSnapshot
        {
            SchemaVersion = source.SchemaVersion,
            FirmwareReleaseType = source.FirmwareReleaseType,
            FirmwareMajor = source.FirmwareMajor,
            FirmwareMinor = source.FirmwareMinor,
            FirmwarePatch = source.FirmwarePatch,
            IsRegistered = source.IsRegistered,
            DeviceSerialFingerprint = source.DeviceSerialFingerprint,
            DeviceIdFingerprint = source.DeviceIdFingerprint,
            RawDiagnostics = new Dictionary<string, string>(source.RawDiagnostics, StringComparer.Ordinal),
            Values = [.. source.Values],
        };
        foreach (WavePlannedTransition t in transitions)
        {
            PatchValue(result, t.Field, t.Index, t.To);
        }

        return result;
    }

    private static void PatchValue(SettingsSnapshot snapshot, FieldId field, int index, long value)
    {
        for (int i = 0; i < snapshot.Values.Count; i++)
        {
            if (snapshot.Values[i].Field == field && snapshot.Values[i].Index == index)
            {
                snapshot.Values[i] = new SettingsSnapshotValue(field, index, value);
            }
        }
    }

    private static TrialAdmission BuildTrial(WaveManifest manifest)
    {
        var transitions = new List<AuthorizedWriteTransition>();
        foreach (WavePlannedTransition t in manifest.GroupTransitions.Concat(manifest.SingleTransitions))
        {
            transitions.Add(new AuthorizedWriteTransition(t.Field, t.Index, t.From, t.To, false));
            transitions.Add(new AuthorizedWriteTransition(t.Field, t.Index, t.To, t.From, true));
        }

        return new TrialAdmission(manifest.WaveId, manifest.Tuple, manifest.IsRegistered, transitions);
    }

    private static string BuildReport(
        WaveManifest manifest, bool completed, string stage, string detail,
        IReadOnlyList<SettingsWriteResult> results, IReadOnlyList<GenericCommandResult> generic,
        string? centerEvidence)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Wave: {manifest.WaveId}");
        sb.AppendLine($"Firmware tuple: {manifest.Tuple}; License: {(manifest.IsRegistered ? "PRO" : "Light")}");
        sb.AppendLine($"Approval hash: {manifest.ApprovalHash}");
        sb.AppendLine($"Stage: {stage}; Completed: {completed}");
        sb.AppendLine($"Detail: {detail}");
        foreach (SettingsWriteResult r in results)
        {
            sb.AppendLine($"  write {r.Field}[{r.Index}] {r.ExpectedBefore}->{r.TargetValue}: {r.Outcome} (readback {r.ReadbackValue})");
        }

        foreach (GenericCommandResult g in generic)
        {
            sb.AppendLine($"  generic command 0x{g.Command:X2}: {g.Outcome}");
        }

        foreach (WaveDeferredItem d in manifest.Deferred)
        {
            sb.AppendLine($"  deferred {d.Field}[{d.Index}]: {d.Reason}");
        }

        foreach (WaveNoOpItem n in manifest.NoOps)
        {
            sb.AppendLine($"  no-op (already at target) {n.Field}[{n.Index}] = {n.Value}");
        }

        sb.AppendLine("Evidence split:");
        sb.AppendLine($"  Write+read-back in RAM: {(completed ? "verified for executed operations" : "incomplete (see stage/outcomes)")}");
        sb.AppendLine("  Actual application: not assessed by runner (wave protocol observation where defined)");
        if (centerEvidence is not null)
        {
            sb.AppendLine($"  Center position evidence: {centerEvidence}");
        }

        sb.AppendLine("  Flash persistence: not tested in E8.5.2 waves (E8.5.3)");
        return sb.ToString();
    }
}
