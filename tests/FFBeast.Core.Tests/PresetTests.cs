using FFBeast.Core.Protocol;
using FFBeast.Core.Session;
using FFBeast.Core.Settings;
using FFBeast.Core.Transport;

namespace FFBeast.Core.Tests;

/// <summary>
/// E9 stage 1 (Core): preset model, capture/merge, preflight semantics
/// (partial subsets, license skips, MotionRange clamp, blocked changes) and
/// session application through the existing grouped writer on a stateful fake
/// channel. No real HID anywhere.
/// </summary>
[Collection("ProcessWideState")]
public sealed class PresetTests
{
    private static readonly FirmwareVersion Tuple2611 = new(1, 26, 1, 1);
    private static readonly Guid FixedId = Guid.Parse("11111111-1111-1111-1111-111111111111");

    public PresetTests() => ProcessWriteLockout.ResetForTests();

    private static FirmwareCompatibility Compat(FirmwareVersion? known = null)
        => new();

    private static Dictionary<FieldId, long?> Defaults() => new()
    {
        [FieldId.MotionRange] = 540,
        [FieldId.TotalEffectStrength] = 70,
        [FieldId.IntegratedSpringStrength] = 0,
        [FieldId.StaticDampeningStrength] = 2,
        [FieldId.DynamicDampeningStrength] = 12,
        [FieldId.SoftStopRange] = 10,
        [FieldId.SoftStopStrength] = 100,
        [FieldId.SoftStopDampeningStrength] = 0,
        [FieldId.DirectXSpringStrength] = 0,
        [FieldId.DirectXConstantStrength] = 100,
        [FieldId.DirectXPeriodicStrength] = 30,
        [FieldId.DirectXConstantDirection] = -1,
        [FieldId.PowerLimit] = 50,
    };

    private static SettingsSnapshot Snapshot(
        bool registered = true,
        FirmwareVersion? tuple = null,
        Dictionary<FieldId, long?>? overrides = null)
    {
        FirmwareVersion fw = tuple ?? Tuple2611;
        Dictionary<FieldId, long?> values = Defaults();
        if (overrides is not null)
        {
            foreach ((FieldId field, long? value) in overrides)
            {
                values[field] = value;
            }
        }

        return new SettingsSnapshot
        {
            FirmwareReleaseType = fw.ReleaseType,
            FirmwareMajor = fw.Major,
            FirmwareMinor = fw.Minor,
            FirmwarePatch = fw.Patch,
            IsRegistered = registered,
            Values = [.. values.Select(kv => new SettingsSnapshotValue(kv.Key, 0, kv.Value))],
        };
    }

    private static DevicePreset Preset(params (FieldId Field, long Value)[] values)
        => DevicePreset.Create(FixedId, "Test", values.Select(v => new PresetFieldValue(v.Field, v.Value)));

    private static PresetFieldDecision Decision(PresetPreflightResult result, FieldId field)
        => result.Fields.Single(d => d.Field == field);

    // ---------- Model ----------

    [Fact]
    public void Create_RejectsEmptySet() =>
        Assert.Throws<ArgumentException>(() => DevicePreset.Create(FixedId, "x", []));

    [Fact]
    public void Create_RejectsFieldOutsideUniverse() =>
        Assert.Throws<ArgumentException>(() => Preset((FieldId.PGain, 10)));

    [Fact]
    public void Create_RejectsDuplicateField() =>
        Assert.Throws<ArgumentException>(() => Preset((FieldId.TotalEffectStrength, 60), (FieldId.TotalEffectStrength, 61)));

    [Theory]
    [InlineData(FieldId.TotalEffectStrength, 101)]
    [InlineData(FieldId.TotalEffectStrength, -1)]
    [InlineData(FieldId.MotionRange, 179)]
    [InlineData(FieldId.MotionRange, 2701)]
    [InlineData(FieldId.SoftStopRange, 0)]
    [InlineData(FieldId.SoftStopRange, 46)]
    [InlineData(FieldId.DirectXConstantDirection, 0)]
    [InlineData(FieldId.DirectXConstantDirection, 2)]
    public void Create_RejectsOutOfCatalogValues(FieldId field, long value) =>
        Assert.Throws<ArgumentException>(() => Preset((field, value)));

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("a\nb")]
    public void Create_RejectsInvalidNames(string name) =>
        Assert.Throws<ArgumentException>(() => DevicePreset.Create(FixedId, name, [new PresetFieldValue(FieldId.TotalEffectStrength, 60)]));

    [Fact]
    public void Create_RejectsTooLongName() =>
        Assert.Throws<ArgumentException>(() => DevicePreset.Create(
            FixedId, new string('a', 81), [new PresetFieldValue(FieldId.TotalEffectStrength, 60)]));

    [Fact]
    public void Create_OrdersValuesByFieldSet_AndAbsentGetValueIsNull()
    {
        DevicePreset preset = Preset((FieldId.PowerLimit, 40), (FieldId.TotalEffectStrength, 60));
        Assert.Equal(
            [FieldId.TotalEffectStrength, FieldId.PowerLimit],
            preset.Values.Select(v => v.Field).ToArray());
        Assert.Equal(60, preset.GetValue(FieldId.TotalEffectStrength));
        Assert.Null(preset.GetValue(FieldId.MotionRange));
        Assert.Null(preset.GetValue(FieldId.DirectXConstantDirection));
    }

    // ---------- Capture ----------

    [Fact]
    public void Capture_Pro_CapturesAll13()
    {
        Assert.True(PresetCapture.TryCapture(Snapshot(registered: true), Compat(), "P", FixedId, out DevicePreset? preset, out _));
        Assert.Equal(13, preset!.Values.Length);
        Assert.Equal(540, preset.GetValue(FieldId.MotionRange));
        Assert.Equal(-1, preset.GetValue(FieldId.DirectXConstantDirection));
    }

    [Fact]
    public void Capture_Light_CapturesExactlyThe5AdmittedFields()
    {
        Assert.True(PresetCapture.TryCapture(Snapshot(registered: false), Compat(), "L", FixedId, out DevicePreset? preset, out _));
        Assert.Equal(
            [
                FieldId.MotionRange, FieldId.TotalEffectStrength, FieldId.StaticDampeningStrength,
                FieldId.DirectXConstantDirection, FieldId.PowerLimit,
            ],
            preset!.Values.Select(v => v.Field).ToArray());
    }

    [Fact]
    public void Capture_Light_MotionAboveCap_CapturedAsStored()
    {
        SettingsSnapshot snapshot = Snapshot(registered: false, overrides: new() { [FieldId.MotionRange] = 2700 });
        Assert.True(PresetCapture.TryCapture(snapshot, Compat(), "L", FixedId, out DevicePreset? preset, out _));
        Assert.Equal(2700, preset!.GetValue(FieldId.MotionRange));
    }

    [Fact]
    public void Capture_AvailableCatalogInvalidValue_FailsWithProblemField()
    {
        // Owner clarification 2026-12-12: an available field with a catalog-invalid
        // device value cancels the capture as a whole — no silent omission,
        // no substituted default, no widened range.
        SettingsSnapshot snapshot = Snapshot(overrides: new() { [FieldId.DirectXConstantDirection] = 0 });
        Assert.False(PresetCapture.TryCapture(snapshot, Compat(), "P", FixedId, out DevicePreset? preset, out FieldId? problem));
        Assert.Null(preset);
        Assert.Equal(FieldId.DirectXConstantDirection, problem);
    }

    [Fact]
    public void Capture_AvailableUnknownValue_FailsWithProblemField()
    {
        SettingsSnapshot snapshot = Snapshot(overrides: new() { [FieldId.StaticDampeningStrength] = null });
        Assert.False(PresetCapture.TryCapture(snapshot, Compat(), "P", FixedId, out DevicePreset? preset, out FieldId? problem));
        Assert.Null(preset);
        Assert.Equal(FieldId.StaticDampeningStrength, problem);
    }

    [Fact]
    public void Capture_AvailableBelowCatalogMinimum_FailsWithProblemField()
    {
        SettingsSnapshot snapshot = Snapshot(overrides: new() { [FieldId.MotionRange] = 90 });
        Assert.False(PresetCapture.TryCapture(snapshot, Compat(), "P", FixedId, out DevicePreset? preset, out FieldId? problem));
        Assert.Equal(FieldId.MotionRange, problem);
    }

    [Fact]
    public void Capture_LightUnknownDynamic_IsNormalSkipNotFailure()
    {
        // Real Light snapshots carry DynamicDampening as unknown (null): the field
        // is unavailable on Light, so capture succeeds with the other 5 fields.
        SettingsSnapshot snapshot = Snapshot(registered: false, overrides: new() { [FieldId.DynamicDampeningStrength] = null });
        Assert.True(PresetCapture.TryCapture(snapshot, Compat(), "L", FixedId, out DevicePreset? preset, out FieldId? problem));
        Assert.Equal(5, preset!.Values.Length);
        Assert.Null(problem);
    }

    [Fact]
    public void Capture_UnknownTuple_Succeeds()
    {
        // E12.3 (D6): capture works on any firmware version; all 13 PRO fields
        // of the snapshot are available by license.
        SettingsSnapshot snapshot = Snapshot(tuple: new FirmwareVersion(9, 9, 9, 9));
        Assert.True(PresetCapture.TryCapture(snapshot, Compat(), "P", FixedId, out DevicePreset? preset, out _));
        Assert.Equal(13, preset!.Values.Length);
    }

    // ---------- Merge (update semantics) ----------

    private static DevicePreset CaptureFrom(bool registered, Dictionary<FieldId, long?> overrides)
    {
        Assert.True(PresetCapture.TryCapture(
            Snapshot(registered: registered, overrides: overrides), Compat(), "capture", Guid.NewGuid(), out DevicePreset? captured, out _));
        return captured!;
    }

    [Fact]
    public void Merge_13Preset_ProCapture_UpdatesAll13()
    {
        DevicePreset original = PresetCapture.TryCapture(Snapshot(), Compat(), "Orig", FixedId, out DevicePreset? o, out _) && o is not null ? o : throw new InvalidOperationException();
        DevicePreset captured = CaptureFrom(true, new() { [FieldId.TotalEffectStrength] = 61, [FieldId.PowerLimit] = 41 });
        DevicePreset merged = original.MergedWith(captured);
        Assert.Equal(13, merged.Values.Length);
        Assert.Equal(61, merged.GetValue(FieldId.TotalEffectStrength));
        Assert.Equal(41, merged.GetValue(FieldId.PowerLimit));
    }

    [Fact]
    public void Merge_13Preset_LightCapture_PreservesUnavailable8()
    {
        DevicePreset original = PresetCapture.TryCapture(Snapshot(), Compat(), "Orig", FixedId, out DevicePreset? o, out _) && o is not null ? o : throw new InvalidOperationException();
        DevicePreset captured = CaptureFrom(false, new() { [FieldId.TotalEffectStrength] = 62, [FieldId.MotionRange] = 720 });
        DevicePreset merged = original.MergedWith(captured);
        Assert.Equal(FixedId, merged.Id);
        Assert.Equal("Orig", merged.Name);
        Assert.Equal(13, merged.Values.Length);
        Assert.Equal(62, merged.GetValue(FieldId.TotalEffectStrength));
        Assert.Equal(720, merged.GetValue(FieldId.MotionRange));
        Assert.Equal(12, merged.GetValue(FieldId.DynamicDampeningStrength)); // preserved, not in Light capture
        Assert.Equal(10, merged.GetValue(FieldId.SoftStopRange)); // preserved
    }

    [Fact]
    public void Merge_5Preset_ProCapture_AddsRemaining8()
    {
        DevicePreset five = PresetCapture.TryCapture(Snapshot(registered: false), Compat(), "Five", FixedId, out DevicePreset? f, out _) && f is not null ? f : throw new InvalidOperationException();
        Assert.Equal(5, five.Values.Length);
        DevicePreset captured = CaptureFrom(true, new() { [FieldId.DynamicDampeningStrength] = 33 });
        DevicePreset merged = five.MergedWith(captured);
        Assert.Equal(13, merged.Values.Length);
        Assert.Equal(33, merged.GetValue(FieldId.DynamicDampeningStrength));
        Assert.Equal(10, merged.GetValue(FieldId.SoftStopRange));
    }

    [Fact]
    public void Merge_5Preset_LightCapture_Updates5()
    {
        DevicePreset five = PresetCapture.TryCapture(Snapshot(registered: false), Compat(), "Five", FixedId, out DevicePreset? f, out _) && f is not null ? f : throw new InvalidOperationException();
        DevicePreset captured = CaptureFrom(false, new() { [FieldId.StaticDampeningStrength] = 9 });
        DevicePreset merged = five.MergedWith(captured);
        Assert.Equal(5, merged.Values.Length);
        Assert.Equal(9, merged.GetValue(FieldId.StaticDampeningStrength));
    }

    // ---------- Preflight ----------

    [Fact]
    public void Preflight_ProSubset_WritesOnlyPresentDiffering_InFieldSetOrder()
    {
        DevicePreset preset = Preset(
            (FieldId.PowerLimit, 40), (FieldId.StaticDampeningStrength, 5),
            (FieldId.TotalEffectStrength, 60), (FieldId.MotionRange, 540));
        PresetPreflightResult result = PresetPreflight.Evaluate(Snapshot(), preset, Compat());

        Assert.True(result.CanApply);
        Assert.False(result.IsMatch);
        Assert.Equal(
            [FieldId.TotalEffectStrength, FieldId.StaticDampeningStrength, FieldId.PowerLimit],
            result.WriteOperations.Select(o => o.Field).ToArray());
        Assert.Equal(PresetFieldKind.NoChange, Decision(result, FieldId.MotionRange).Kind);
        Assert.Equal(PresetFieldKind.Absent, Decision(result, FieldId.DynamicDampeningStrength).Kind);
        Assert.Equal(70, result.WriteOperations[0].From);
        Assert.Equal(60, result.WriteOperations[0].To);
    }

    [Fact]
    public void Preflight_LightFull13_SkipsUnavailable_AndClampsMotion()
    {
        DevicePreset preset = Preset(
            (FieldId.MotionRange, 1440), (FieldId.TotalEffectStrength, 60),
            (FieldId.IntegratedSpringStrength, 10), (FieldId.StaticDampeningStrength, 5),
            (FieldId.DynamicDampeningStrength, 80), (FieldId.SoftStopRange, 20),
            (FieldId.SoftStopStrength, 90), (FieldId.SoftStopDampeningStrength, 5),
            (FieldId.DirectXSpringStrength, 10), (FieldId.DirectXConstantStrength, 90),
            (FieldId.DirectXPeriodicStrength, 31), (FieldId.DirectXConstantDirection, 1),
            (FieldId.PowerLimit, 45));
        PresetPreflightResult result = PresetPreflight.Evaluate(Snapshot(registered: false), preset, Compat());

        Assert.True(result.CanApply);
        Assert.True(result.MotionRangeClamped);
        Assert.Equal(1080, Decision(result, FieldId.MotionRange).EffectiveTarget);
        Assert.Equal(1440, Decision(result, FieldId.MotionRange).StoredTarget);
        Assert.Equal(
            [FieldId.MotionRange, FieldId.TotalEffectStrength, FieldId.StaticDampeningStrength, FieldId.DirectXConstantDirection, FieldId.PowerLimit],
            result.WriteOperations.Select(o => o.Field).ToArray());
        foreach (FieldId skipped in new[]
        {
            FieldId.IntegratedSpringStrength, FieldId.DynamicDampeningStrength, FieldId.SoftStopRange,
            FieldId.SoftStopStrength, FieldId.SoftStopDampeningStrength, FieldId.DirectXSpringStrength,
            FieldId.DirectXConstantStrength, FieldId.DirectXPeriodicStrength,
        })
        {
            Assert.Equal(PresetFieldKind.SkipUnavailable, Decision(result, skipped).Kind);
        }
    }

    [Fact]
    public void Preflight_MotionClampEqualEffective_IsNoChangeAndMatch()
    {
        SettingsSnapshot snapshot = Snapshot(registered: false, overrides: new() { [FieldId.MotionRange] = 1080 });
        DevicePreset preset = Preset((FieldId.MotionRange, 1440), (FieldId.TotalEffectStrength, 70));
        PresetPreflightResult result = PresetPreflight.Evaluate(snapshot, preset, Compat());

        Assert.Equal(PresetFieldKind.NoChange, Decision(result, FieldId.MotionRange).Kind);
        Assert.True(result.MotionRangeClamped);
        Assert.Empty(result.WriteOperations);
        Assert.True(result.IsMatch);
    }

    [Fact]
    public void Preflight_OnlyUnavailableField_CanApplyButNotMatch()
    {
        DevicePreset preset = Preset((FieldId.DynamicDampeningStrength, 80));
        PresetPreflightResult result = PresetPreflight.Evaluate(Snapshot(registered: false), preset, Compat());

        Assert.Equal(PresetFieldKind.SkipUnavailable, Decision(result, FieldId.DynamicDampeningStrength).Kind);
        Assert.True(result.CanApply);
        Assert.False(result.IsMatch);
        Assert.Empty(result.WriteOperations);
    }

    [Fact]
    public void Preflight_UnknownTupleChange_IsWriteAttempt()
    {
        // E12.3 (D6): an arbitrary firmware version no longer blocks a preset;
        // the field is written as an attempt and judged by read-back.
        SettingsSnapshot snapshot = Snapshot(tuple: new FirmwareVersion(1, 27, 0, 0));
        PresetPreflightResult result = PresetPreflight.Evaluate(snapshot, Preset((FieldId.TotalEffectStrength, 60)), Compat());

        Assert.Equal(PresetFieldKind.Write, Decision(result, FieldId.TotalEffectStrength).Kind);
        Assert.Null(Decision(result, FieldId.TotalEffectStrength).DenyReason);
        Assert.True(result.CanApply);
        Assert.Single(result.WriteOperations);
    }

    [Fact]
    public void Preflight_CandidateOnlyProof_IsBlocked()
    {
        // No proof basis at all for the field: candidate-only, blocks preflight.
        ProofRegistry registry = new([]);
        var compat = new FirmwareCompatibility(registry);
        PresetPreflightResult result = PresetPreflight.Evaluate(
            Snapshot(), Preset((FieldId.StaticDampeningStrength, 50)), compat);

        PresetFieldDecision decision = Decision(result, FieldId.StaticDampeningStrength);
        Assert.Equal(PresetFieldKind.Blocked, decision.Kind);
        Assert.Equal("candidate-not-admitted", decision.Detail);
        Assert.False(result.CanApply);
    }

    [Fact]
    public void Preflight_ApplicableFieldUnknownCurrent_IsBlocked()
    {
        SettingsSnapshot snapshot = Snapshot(overrides: new() { [FieldId.StaticDampeningStrength] = null });
        PresetPreflightResult result = PresetPreflight.Evaluate(snapshot, Preset((FieldId.StaticDampeningStrength, 5)), Compat());

        PresetFieldDecision decision = Decision(result, FieldId.StaticDampeningStrength);
        Assert.Equal(PresetFieldKind.Blocked, decision.Kind);
        Assert.Equal("unknown-current", decision.Detail);
        Assert.False(result.CanApply);
    }

    [Fact]
    public void Preflight_ManualChangeBreaksMatch()
    {
        DevicePreset preset = Preset((FieldId.TotalEffectStrength, 70), (FieldId.StaticDampeningStrength, 2));
        Assert.True(PresetPreflight.Evaluate(Snapshot(), preset, Compat()).IsMatch);

        SettingsSnapshot changed = Snapshot(overrides: new() { [FieldId.TotalEffectStrength] = 71 });
        Assert.False(PresetPreflight.Evaluate(changed, preset, Compat()).IsMatch);
    }

    // ---------- Session on a stateful fake ----------

    private static (FFBeastSession Session, PresetFakeChannel Channel) ConnectedSession(
        bool registered, FirmwareVersion? tuple = null)
    {
        var channel = new PresetFakeChannel(registered, tuple);
        var session = new FFBeastSession(new PresetFakeTransport(channel));
        Assert.True(session.Connect());
        return (session, channel);
    }

    [Fact]
    public void SessionApply_Pro_SendsOnlyDifferingInOrder_AndUpdatesSnapshot()
    {
        (FFBeastSession session, PresetFakeChannel channel) = ConnectedSession(registered: true);
        using (session)
        {
            DevicePreset preset = Preset(
                (FieldId.MotionRange, 720), (FieldId.TotalEffectStrength, 60),
                (FieldId.StaticDampeningStrength, 2), (FieldId.DirectXConstantDirection, -1),
                (FieldId.PowerLimit, 40));

            PresetApplyResult result = session.TryApplyPreset(preset, session.CurrentGeneration);

            Assert.Equal(PresetApplyOutcome.Applied, result.Outcome);
            Assert.Equal(
                [(FieldId.MotionRange, 720), (FieldId.TotalEffectStrength, 60), (FieldId.PowerLimit, 40)],
                channel.SentWrites.Select(w => (w.Field, w.Value)).ToArray());
            Assert.All(result.Results, r => Assert.Equal(SettingsWriteOutcome.AppliedVerified, r.Outcome));
            Assert.Equal(720, session.Snapshot!.GetValue(FieldId.MotionRange));
            Assert.Equal(60, session.Snapshot.GetValue(FieldId.TotalEffectStrength));
            Assert.Equal(40, session.Snapshot.GetValue(FieldId.PowerLimit));
        }
    }

    [Fact]
    public void SessionApply_Partial_StopsAtMismatch_WithoutRollback()
    {
        (FFBeastSession session, PresetFakeChannel channel) = ConnectedSession(registered: true);
        using (session)
        {
            try
            {
                channel.IgnoreWritesForField = FieldId.StaticDampeningStrength;
                DevicePreset preset = Preset(
                    (FieldId.TotalEffectStrength, 60), (FieldId.StaticDampeningStrength, 5), (FieldId.PowerLimit, 40));

                PresetApplyResult result = session.TryApplyPreset(preset, session.CurrentGeneration);

                Assert.Equal(PresetApplyOutcome.PartiallyApplied, result.Outcome);
                Assert.Equal(
                    [FieldId.TotalEffectStrength, FieldId.StaticDampeningStrength],
                    channel.SentWrites.Select(w => w.Field).ToArray());
                Assert.Equal(SettingsWriteOutcome.ReadbackMismatch, result.Results[1].Outcome);
                Assert.Equal(60, session.Snapshot!.GetValue(FieldId.TotalEffectStrength));
                Assert.Equal(2, session.Snapshot.GetValue(FieldId.StaticDampeningStrength));
                Assert.Equal(50, session.Snapshot.GetValue(FieldId.PowerLimit));
            }
            finally
            {
                ProcessWriteLockout.ResetForTests();
            }
        }
    }

    [Fact]
    public void SessionApply_Light13Preset_AppliesAvailableOnly_AndClampsMotionPacket()
    {
        (FFBeastSession session, PresetFakeChannel channel) = ConnectedSession(registered: false);
        using (session)
        {
            DevicePreset preset = Preset(
                (FieldId.MotionRange, 1440), (FieldId.TotalEffectStrength, 70),
                (FieldId.DynamicDampeningStrength, 80), (FieldId.DirectXSpringStrength, 10),
                (FieldId.PowerLimit, 40));

            PresetApplyResult result = session.TryApplyPreset(preset, session.CurrentGeneration);

            Assert.Equal(PresetApplyOutcome.Applied, result.Outcome);
            Assert.Equal(
                [(FieldId.MotionRange, 1080), (FieldId.PowerLimit, 40)],
                channel.SentWrites.Select(w => (w.Field, w.Value)).ToArray());
            Assert.Equal(1080, session.Snapshot!.GetValue(FieldId.MotionRange));
            Assert.Equal(0, session.Snapshot.GetValue(FieldId.DirectXSpringStrength));
            // E12.3 (R2): DynamicDampening is readable in Light snapshots too;
            // the write stayed license-denied (skip), the actual value shows.
            Assert.Equal(12, session.Snapshot.GetValue(FieldId.DynamicDampeningStrength));
            Assert.Equal(1440, preset.GetValue(FieldId.MotionRange)); // stored value untouched
            Assert.True(result.Preflight!.MotionRangeClamped);
            Assert.Equal(PresetFieldKind.SkipUnavailable, Decision(result.Preflight, FieldId.DirectXSpringStrength).Kind);
        }
    }

    [Fact]
    public void SessionApply_NoChanges_SendsNothing()
    {
        (FFBeastSession session, PresetFakeChannel channel) = ConnectedSession(registered: true);
        using (session)
        {
            PresetApplyResult result = session.TryApplyPreset(
                Preset((FieldId.TotalEffectStrength, 70), (FieldId.PowerLimit, 50)), session.CurrentGeneration);

            Assert.Equal(PresetApplyOutcome.NoChanges, result.Outcome);
            Assert.Empty(channel.SentWrites);
        }
    }

    [Fact]
    public void SessionApply_UnknownTuple_AttemptsAndApplies()
    {
        // E12.3 (D6): an arbitrary version no longer blocks preset application;
        // the write is attempted and verified by read-back.
        (FFBeastSession session, PresetFakeChannel channel) = ConnectedSession(
            registered: true, tuple: new FirmwareVersion(1, 27, 0, 0));
        using (session)
        {
            PresetPreflightResult? evaluated = session.EvaluatePreset(Preset((FieldId.TotalEffectStrength, 60)));
            Assert.NotNull(evaluated);
            Assert.True(evaluated!.CanApply);

            PresetApplyResult result = session.TryApplyPreset(Preset((FieldId.TotalEffectStrength, 60)), session.CurrentGeneration);

            Assert.Equal(PresetApplyOutcome.Applied, result.Outcome);
            Assert.Equal([(FieldId.TotalEffectStrength, 60)],
                channel.SentWrites.Select(w => (w.Field, w.Value)).ToArray());
            Assert.Equal(60, session.Snapshot!.GetValue(FieldId.TotalEffectStrength));
        }
    }

    [Fact]
    public void SessionApply_UnknownTuple_IgnoredWrite_StopsGroupShowsActual()
    {
        // E12.3 (R4/R6): on an arbitrary version the controller may ignore a
        // value. The group stops at the first not-applied write, the reason is
        // reported, the snapshot shows the actual value, nothing is rolled back
        // and no retry is sent for the remaining operations.
        (FFBeastSession session, PresetFakeChannel channel) = ConnectedSession(
            registered: true, tuple: new FirmwareVersion(2, 30, 0, 0));
        using (session)
        {
            channel.IgnoreWritesForField = FieldId.TotalEffectStrength;

            PresetApplyResult result = session.TryApplyPreset(
                Preset((FieldId.TotalEffectStrength, 60), (FieldId.PowerLimit, 40)), session.CurrentGeneration);

            Assert.Equal(PresetApplyOutcome.Failed, result.Outcome);
            Assert.Equal(SettingsWriteOutcome.NotAppliedByController, Assert.Single(result.Results).Outcome);
            Assert.Equal([(FieldId.TotalEffectStrength, 60)],
                channel.SentWrites.Select(w => (w.Field, w.Value)).ToArray()); // PowerLimit never sent
            Assert.Equal(70, session.Snapshot!.GetValue(FieldId.TotalEffectStrength)); // actual value
            Assert.Equal(50, session.Snapshot.GetValue(FieldId.PowerLimit));
        }
    }

    [Fact]
    public void SessionApply_StaleGeneration_AndDisconnected_SendNothing()
    {
        (FFBeastSession session, PresetFakeChannel channel) = ConnectedSession(registered: true);
        using (session)
        {
            PresetApplyResult stale = session.TryApplyPreset(
                Preset((FieldId.TotalEffectStrength, 60)), Guid.NewGuid());
            Assert.Equal(PresetApplyOutcome.DeviceChanged, stale.Outcome);
            Assert.Empty(channel.SentWrites);
        }

        var disconnectedChannel = new PresetFakeChannel(registered: true);
        using var disconnected = new FFBeastSession(new PresetFakeTransport(disconnectedChannel));
        Assert.Null(disconnected.EvaluatePreset(Preset((FieldId.TotalEffectStrength, 60))));
        Assert.False(disconnected.TryCapturePreset("x", Guid.NewGuid(), out _, out _));
        Assert.Equal(
            PresetApplyOutcome.Disconnected,
            disconnected.TryApplyPreset(Preset((FieldId.TotalEffectStrength, 60))).Outcome);
        Assert.Empty(disconnectedChannel.SentWrites);
    }

    // ---------- E4: PowerLimit exclusion (keep-current) ----------

    /// <summary>E4: excluding PowerLimit reclassifies a differing PowerLimit
    /// as ExcludedByUser (never a write, never a match) while an equal
    /// PowerLimit stays a plain NoChange. Default evaluation is unchanged.</summary>
    [Fact]
    public void Preflight_ExcludePowerLimit_MarksExcludedByUser_EqualStaysNoChange()
    {
        DevicePreset preset = Preset((FieldId.TotalEffectStrength, 70), (FieldId.PowerLimit, 40));
        SettingsSnapshot snapshot = Snapshot();

        PresetPreflightResult included = PresetPreflight.Evaluate(snapshot, preset, Compat());
        Assert.Equal(PresetFieldKind.Write, Decision(included, FieldId.PowerLimit).Kind);
        Assert.False(included.IsMatch);

        PresetPreflightResult excluded = PresetPreflight.Evaluate(snapshot, preset, Compat(), includePowerLimit: false);
        Assert.Equal(PresetFieldKind.ExcludedByUser, Decision(excluded, FieldId.PowerLimit).Kind);
        Assert.Empty(excluded.WriteOperations); // Total is NoChange, PL excluded
        Assert.Equal(1, excluded.ExcludedByUserCount);
        Assert.False(excluded.IsMatch); // differing PL excluded: preset as stored is not matched

        DevicePreset equalPower = Preset((FieldId.TotalEffectStrength, 60), (FieldId.PowerLimit, 50));
        PresetPreflightResult equalExcluded = PresetPreflight.Evaluate(snapshot, equalPower, Compat(), includePowerLimit: false);
        Assert.Equal(PresetFieldKind.NoChange, Decision(equalExcluded, FieldId.PowerLimit).Kind);
        Assert.Equal(0, equalExcluded.ExcludedByUserCount);
        Assert.Single(equalExcluded.WriteOperations);
    }

    /// <summary>E4 review Minor-2 pin: exclusion applies regardless of the
    /// unknown-current/admission classification — a differing PowerLimit with
    /// unknown current becomes ExcludedByUser (not Blocked) and never blocks
    /// the rest of the application.</summary>
    [Fact]
    public void Preflight_ExcludePowerLimit_UnknownCurrent_ExcludedNotBlocked()
    {
        DevicePreset preset = Preset((FieldId.TotalEffectStrength, 60), (FieldId.PowerLimit, 40));
        SettingsSnapshot snapshot = Snapshot(overrides: new() { [FieldId.PowerLimit] = null });

        PresetPreflightResult included = PresetPreflight.Evaluate(snapshot, preset, Compat());
        Assert.Equal(PresetFieldKind.Blocked, Decision(included, FieldId.PowerLimit).Kind);
        Assert.False(included.CanApply);

        PresetPreflightResult excluded = PresetPreflight.Evaluate(snapshot, preset, Compat(), includePowerLimit: false);
        Assert.Equal(PresetFieldKind.ExcludedByUser, Decision(excluded, FieldId.PowerLimit).Kind);
        Assert.True(excluded.CanApply);
        Assert.Single(excluded.WriteOperations);
    }

    /// <summary>E4 regression: with every field differing, the group writes
    /// all 13 fields in field-set order — PowerLimit strictly last.</summary>
    [Fact]
    public void SessionApply_All13Differing_PowerLimitLast()
    {
        (FFBeastSession session, PresetFakeChannel channel) = ConnectedSession(registered: true);
        using (session)
        {
            DevicePreset preset = Preset(
                (FieldId.MotionRange, 720), (FieldId.TotalEffectStrength, 60),
                (FieldId.IntegratedSpringStrength, 10), (FieldId.StaticDampeningStrength, 5),
                (FieldId.DynamicDampeningStrength, 20), (FieldId.SoftStopRange, 20),
                (FieldId.SoftStopStrength, 50), (FieldId.SoftStopDampeningStrength, 10),
                (FieldId.DirectXSpringStrength, 10), (FieldId.DirectXConstantStrength, 50),
                (FieldId.DirectXPeriodicStrength, 10), (FieldId.DirectXConstantDirection, 1),
                (FieldId.PowerLimit, 40));

            PresetApplyResult result = session.TryApplyPreset(preset, session.CurrentGeneration);

            Assert.Equal(PresetApplyOutcome.Applied, result.Outcome);
            Assert.Equal(13, channel.SentWrites.Count);
            Assert.Equal(PresetFieldSet.All.ToArray(), channel.SentWrites.Select(w => w.Field).ToArray());
            Assert.Equal((FieldId.PowerLimit, 40), (channel.SentWrites[^1].Field, channel.SentWrites[^1].Value));
        }
    }

    /// <summary>E4: keep-current at session level — only the rest is sent,
    /// the device PowerLimit is untouched, and the execution preflight
    /// reports the exclusion honestly.</summary>
    [Fact]
    public void SessionApply_ExcludePowerLimit_SendsRestOnly_PlUnchanged()
    {
        (FFBeastSession session, PresetFakeChannel channel) = ConnectedSession(registered: true);
        using (session)
        {
            DevicePreset preset = Preset((FieldId.TotalEffectStrength, 60), (FieldId.PowerLimit, 40));

            PresetApplyResult result = session.TryApplyPreset(
                preset, session.CurrentGeneration, includePowerLimit: false);

            Assert.Equal(PresetApplyOutcome.Applied, result.Outcome);
            Assert.Equal([(FieldId.TotalEffectStrength, 60)],
                channel.SentWrites.Select(w => (w.Field, w.Value)).ToArray());
            Assert.Equal(50, session.Snapshot!.GetValue(FieldId.PowerLimit));
            Assert.Equal(PresetFieldKind.ExcludedByUser, Decision(result.Preflight!, FieldId.PowerLimit).Kind);
            Assert.Single(result.Preflight!.WriteOperations);
            Assert.Equal(40, preset.GetValue(FieldId.PowerLimit)); // stored preset untouched
        }
    }

    /// <summary>E4 edge: a PowerLimit-only preset kept current writes nothing
    /// and reports NoChanges (zero packets) — the UI maps this to its
    /// dedicated kept-only status, never to a failure.</summary>
    [Fact]
    public void SessionApply_PowerLimitOnly_Exclude_NoChangesZeroPackets()
    {
        (FFBeastSession session, PresetFakeChannel channel) = ConnectedSession(registered: true);
        using (session)
        {
            PresetApplyResult result = session.TryApplyPreset(
                Preset((FieldId.PowerLimit, 40)), session.CurrentGeneration, includePowerLimit: false);

            Assert.Equal(PresetApplyOutcome.NoChanges, result.Outcome);
            Assert.Empty(channel.SentWrites);
            Assert.Equal(PresetFieldKind.ExcludedByUser, Decision(result.Preflight!, FieldId.PowerLimit).Kind);
        }
    }

    /// <summary>E4: the PowerLimit packet itself failing (read-back mismatch
    /// on the last write) is an honest partial application — earlier fields
    /// stay applied, the limit stays unchanged, no rollback.</summary>
    [Fact]
    public void SessionApply_PowerLimitMismatch_PartiallyApplied_LimitUnchanged()
    {
        (FFBeastSession session, PresetFakeChannel channel) = ConnectedSession(registered: true);
        using (session)
        {
            try
            {
                channel.IgnoreWritesForField = FieldId.PowerLimit;
                PresetApplyResult result = session.TryApplyPreset(
                    Preset((FieldId.TotalEffectStrength, 60), (FieldId.StaticDampeningStrength, 5), (FieldId.PowerLimit, 40)),
                    session.CurrentGeneration);

                Assert.Equal(PresetApplyOutcome.PartiallyApplied, result.Outcome);
                Assert.Equal(
                    [(FieldId.TotalEffectStrength, 60), (FieldId.StaticDampeningStrength, 5), (FieldId.PowerLimit, 40)],
                    channel.SentWrites.Select(w => (w.Field, w.Value)).ToArray());
                Assert.Equal(SettingsWriteOutcome.ReadbackMismatch, result.Results[^1].Outcome);
                Assert.Equal(60, session.Snapshot!.GetValue(FieldId.TotalEffectStrength));
                Assert.Equal(50, session.Snapshot!.GetValue(FieldId.PowerLimit));
            }
            finally
            {
                ProcessWriteLockout.ResetForTests();
            }
        }
    }

    /// <summary>E4: a disconnect after the second group write stops the group
    /// honestly — verified writes stay, PowerLimit is never sent.</summary>
    [Fact]
    public void SessionApply_DisconnectAfterSecondWrite_PowerLimitNeverSent()
    {
        (FFBeastSession session, PresetFakeChannel channel) = ConnectedSession(registered: true);
        using (session)
        {
            try
            {
                int writes = 0;
                channel.AfterWrite = () =>
                {
                    if (++writes == 2)
                    {
                        channel.Disconnect();
                    }
                };

                PresetApplyResult result = session.TryApplyPreset(
                    Preset((FieldId.TotalEffectStrength, 60), (FieldId.StaticDampeningStrength, 5), (FieldId.PowerLimit, 40)),
                    session.CurrentGeneration);

                Assert.Equal(PresetApplyOutcome.PartiallyApplied, result.Outcome);
                Assert.Equal(
                    [FieldId.TotalEffectStrength, FieldId.StaticDampeningStrength],
                    channel.SentWrites.Select(w => w.Field).ToArray());
                Assert.DoesNotContain(channel.SentWrites, w => w.Field == FieldId.PowerLimit);
                Assert.Equal(SettingsWriteOutcome.Disconnected, result.Results[^1].Outcome);
            }
            finally
            {
                ProcessWriteLockout.ResetForTests();
            }
        }
    }

    [Fact]
    public void SessionCapture_Light_CapturesFiveFromLiveSnapshot()
    {
        (FFBeastSession session, PresetFakeChannel channel) = ConnectedSession(registered: false);
        using (session)
        {
            Assert.True(session.TryCapturePreset("LiveLight", FixedId, out DevicePreset? preset, out _));
            Assert.Equal(5, preset!.Values.Length);
            Assert.Equal(540, preset.GetValue(FieldId.MotionRange));
            Assert.Equal(50, preset.GetValue(FieldId.PowerLimit));
            Assert.Null(preset.GetValue(FieldId.DynamicDampeningStrength));
        }
    }

    // ---------- Stateful fake channel (test-only) ----------

    private sealed class PresetFakeTransport(PresetFakeChannel channel) : IFFBeastTransport
    {
        public IReadOnlyList<HidDeviceCandidate> EnumerateCandidates() => [channel.Candidate];

        public Task<IFFBeastChannel> OpenAsync(HidDeviceCandidate candidate, CancellationToken cancellationToken = default)
            => Task.FromResult<IFFBeastChannel>(channel);
    }

    private sealed class PresetFakeChannel(bool registered, FirmwareVersion? tuple = null) : IFFBeastChannel
    {
        private bool _terminal;
        private EventHandler? _disconnected;

        public Dictionary<(FieldId Field, int Index), long> Visible { get; } = SeedVisible();

        public List<(FieldId Field, int Index, long Value)> SentWrites { get; } = [];

        /// <summary>When set, writes to this field are recorded but not applied
        /// (read-back mismatch modeling).</summary>
        public FieldId? IgnoreWritesForField { get; set; }

        /// <summary>E4: optional hook invoked after each applied write
        /// (mid-group disconnect modeling).</summary>
        public Action? AfterWrite { get; set; }

        public bool IsConnected { get; private set; } = true;
        public bool IsPoisoned => false;
        public bool PhysicalReleaseFailed => false;
        public bool HasTerminalDisconnect => _terminal;
        public Guid SessionGeneration { get; } = Guid.NewGuid();
        public Task PhysicalCloseCompletion => Task.CompletedTask;
        public HidDeviceCandidate Candidate => ProbeBuffers.Candidate();
        public FirmwareVersion Tuple { get; } = tuple ?? new FirmwareVersion(1, 26, 1, 1);

        public event EventHandler<HidInputReportEventArgs>? InputReceived
        {
            add { }
            remove { }
        }

        public event EventHandler? Disconnected
        {
            add => _disconnected += value;
            remove => _disconnected -= value;
        }

        private static Dictionary<(FieldId, int), long> SeedVisible()
        {
            var visible = new Dictionary<(FieldId, int), long>();
            foreach (FieldDescriptor field in FieldCatalog.All)
            {
                int first = field.IndexMin ?? 0;
                int last = field.IndexMax ?? first;
                for (int i = first; i <= last; i++)
                {
                    visible[(field.Id, i)] = field.Id switch
                    {
                        FieldId.EncoderDirection => 1,
                        FieldId.ForceDirection => 1,
                        FieldId.DirectXConstantDirection => -1,
                        FieldId.ButtonMode => 1,
                        _ => 0,
                    };
                }
            }

            visible[(FieldId.MotionRange, 0)] = 540;
            visible[(FieldId.TotalEffectStrength, 0)] = 70;
            visible[(FieldId.StaticDampeningStrength, 0)] = 2;
            visible[(FieldId.DynamicDampeningStrength, 0)] = 12;
            visible[(FieldId.SoftStopRange, 0)] = 10;
            visible[(FieldId.SoftStopStrength, 0)] = 100;
            visible[(FieldId.DirectXConstantStrength, 0)] = 100;
            visible[(FieldId.DirectXPeriodicStrength, 0)] = 30;
            visible[(FieldId.PowerLimit, 0)] = 50;
            visible[(FieldId.ForceEnabled, 0)] = 1;
            visible[(FieldId.EncoderCPR, 0)] = 4096;
            visible[(FieldId.PolePairs, 0)] = 15;
            visible[(FieldId.PGain, 0)] = 10;
            visible[(FieldId.IGain, 0)] = 100;
            visible[(FieldId.CalibrationMagnitude, 0)] = 5;
            visible[(FieldId.CalibrationSpeed, 0)] = 100;
            visible[(FieldId.BrakingLimit, 0)] = 30;
            visible[(FieldId.SpeedBufferSize, 0)] = 2;
            return visible;
        }

        public byte[] GetFeatureReport(byte reportId)
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Preset fake channel: feature read while disconnected.");
            }

            return reportId switch
            {
                FeatureReportParser.FirmwareLicenseReportId => ProbeBuffers.License(Tuple, registered: registered),
                FeatureReportParser.HardwareSettingsReportId => GroupBuffer(StructGroup.Hardware),
                FeatureReportParser.EffectSettingsReportId => GroupBuffer(StructGroup.Effect),
                FeatureReportParser.GpioSettingsReportId => GroupBuffer(StructGroup.Gpio),
                FeatureReportParser.AdcSettingsReportId => GroupBuffer(StructGroup.Adc),
                _ => throw new ArgumentException($"Unknown report 0x{reportId:X2}."),
            };
        }

        private byte[] GroupBuffer(StructGroup group)
        {
            var buffer = new byte[HidTransportConstants.ApiBufferLength];
            buffer[0] = group switch
            {
                StructGroup.Hardware => FeatureReportParser.HardwareSettingsReportId,
                StructGroup.Effect => FeatureReportParser.EffectSettingsReportId,
                StructGroup.Gpio => FeatureReportParser.GpioSettingsReportId,
                _ => FeatureReportParser.AdcSettingsReportId,
            };
            foreach (FieldDescriptor descriptor in FieldCatalog.All)
            {
                if (descriptor.Group != group || descriptor.StructOffset is null)
                {
                    continue;
                }

                int wireSize = descriptor.WireType == WireType.UInt16 ? 2 : 1;
                int maxIndex = descriptor.IndexMax ?? 0;
                for (int index = descriptor.IndexMin ?? 0; index <= maxIndex; index++)
                {
                    long value = Visible.TryGetValue((descriptor.Id, index), out long v) ? v : 0;
                    int at = 1 + descriptor.StructOffset.Value + index * wireSize;
                    if (descriptor.WireType == WireType.UInt16)
                    {
                        buffer[at] = (byte)value;
                        buffer[at + 1] = (byte)(value >> 8);
                    }
                    else
                    {
                        buffer[at] = (byte)value;
                    }
                }
            }

            return buffer;
        }

        public void SendOutputReport(ReadOnlySpan<byte> apiBuffer, WriteAuthorization? authorization = null)
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Preset fake channel: send while disconnected.");
            }

            if (!FieldCatalog.TryGetByWireId(apiBuffer[2], out FieldDescriptor? descriptor) || descriptor is null)
            {
                throw new ArgumentException("Unknown wire field.");
            }

            FieldId field = descriptor.Id;
            int index = apiBuffer[3];
            long value = descriptor.WireType switch
            {
                WireType.UInt8 => apiBuffer[4],
                WireType.Int8 => (sbyte)apiBuffer[4],
                _ => apiBuffer[4] | (apiBuffer[5] << 8),
            };
            if (authorization is null || !authorization.TryConsumeFor(this, field, index, value))
            {
                throw new InvalidOperationException("Preset fake channel: valid one-time write authorization required.");
            }

            SentWrites.Add((field, index, value));
            if (IgnoreWritesForField == field)
            {
                return;
            }

            Visible[(field, index)] = value;
            AfterWrite?.Invoke();
        }

        public void Disconnect()
        {
            IsConnected = false;
            _terminal = true;
            _disconnected?.Invoke(this, EventArgs.Empty);
        }

        public void Dispose() => IsConnected = false;
    }
}
