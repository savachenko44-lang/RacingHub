using FFBeast.Core.Protocol;
using FFBeast.Core.Settings;
using FFBeast.Core.Transport;

namespace FFBeast.HidSharpTransport.Tests;

/// <summary>
/// E8.5.2-fix2 integration tests: the full write chain
/// WaveRunner/SettingsWriter → authorization → encoder → real HidSharpChannel →
/// fake HID stream. No hardware is touched. Covers the W3 group cycle through
/// the production channel gate (Unknown-range trial admission), refusal cases
/// and stale authorization handling.
/// </summary>
[Collection("ProcessWideState")]
public sealed class WaveChainIntegrationTests
{
    public WaveChainIntegrationTests() => ProcessWriteLockout.ResetForTests();
    private static readonly FirmwareVersion V2611 = new(1, 26, 1, 1);

    private static HidDeviceSnapshot VendorSnapshot(string path)
        => new(0x045B, 0x59D7, path, "FFBeast Wheel", [0xFF7200A1u], 65, 65, 65);

    private static async Task<(IFFBeastChannel Channel, FakeStreamHandle Stream)> OpenChannelAsync()
    {
        string path = "path-wavechain-" + Guid.NewGuid().ToString("N");
        var stream = new FakeStreamHandle();
        var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
        var transport = new HidSharpTransport(new FakeEnumerator(device), new HidSharpTransportOptions { FeatureTimeoutMs = 5000 });
        IFFBeastChannel channel = await transport.OpenAsync(
            transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);
        return (channel, stream);
    }

    private static byte[] Api(byte reportId)
    {
        var buffer = new byte[65];
        buffer[0] = reportId;
        return buffer;
    }

    private static void PutU16(byte[] buffer, int payloadOffset, long value)
    {
        buffer[1 + payloadOffset] = (byte)value;
        buffer[1 + payloadOffset + 1] = (byte)(value >> 8);
    }

    private static byte[] LicenseBuffer(bool registered = true)
    {
        byte[] b = Api(0x25);
        b[1] = 1; b[2] = 26; b[3] = 1; b[4] = 1;
        b[29] = registered ? (byte)1 : (byte)0;
        return b;
    }

    private sealed class State
    {
        public long Motion = 540;
        public long SoftRange = 10;
        public long Dynamic = 12;
        public long Static = 2;
    }

    private static void EnqueueSet(FakeStreamHandle stream, State s)
    {
        byte[] hw = Api(0x21);
        PutU16(hw, 0, 8192);
        PutU16(hw, 2, 10);
        hw[1 + 4] = 20; // PGain
        hw[1 + 5] = 1;
        hw[1 + 7] = 1;
        hw[1 + 8] = 50;
        hw[1 + 9] = 40;
        hw[1 + 10] = 80;
        hw[1 + 11] = 70;
        hw[1 + 12] = 10;
        hw[1 + 13] = 4;
        hw[1 + 14] = 0xFF;
        hw[1 + 15] = 1;
        hw[1 + 16] = 7;

        byte[] fx = Api(0x22);
        PutU16(fx, 0, s.Motion);
        PutU16(fx, 2, s.Static);
        PutU16(fx, 4, 20);
        fx[1 + 6] = 80;
        fx[1 + 7] = 5;
        fx[1 + 8] = (byte)s.SoftRange;
        fx[1 + 9] = 30;
        fx[1 + 10] = 0xFF;
        fx[1 + 11] = 1;
        fx[1 + 12] = 2;
        fx[1 + 13] = 3;
        PutU16(fx, 14, s.Dynamic);

        byte[] gpio = Api(0xA1);
        byte[] adc = Api(0xA2);

        stream.EnqueueFeature(LicenseBuffer());
        stream.EnqueueFeature(hw);
        stream.EnqueueFeature(fx);
        stream.EnqueueFeature(gpio);
        stream.EnqueueFeature(adc);
    }

    private static byte[] GenericPacket(byte wireId, byte index, long value, bool isU16)
    {
        byte[] b = new byte[65];
        b[0] = 0xA3;
        b[1] = 0x14;
        b[2] = wireId;
        b[3] = index;
        if (isU16)
        {
            b[4] = (byte)value;
            b[5] = (byte)(value >> 8);
        }
        else
        {
            b[4] = unchecked((byte)(sbyte)value);
        }

        return b;
    }

    [Fact]
    public async Task W3Group_RealChannel_SixPacketsAppliedAndRestored()
    {
        (IFFBeastChannel channel, FakeStreamHandle stream) = await OpenChannelAsync();
        try
        {
            var state = new State();
            var compat = new FirmwareCompatibility([V2611]);
            var trial = new TrialAdmission("W3", V2611, true,
            [
                new AuthorizedWriteTransition(FieldId.MotionRange, 0, 540, 720, false),
                new AuthorizedWriteTransition(FieldId.SoftStopRange, 0, 10, 20, false),
                new AuthorizedWriteTransition(FieldId.DynamicDampeningStrength, 0, 12, 50, false),
                new AuthorizedWriteTransition(FieldId.MotionRange, 0, 720, 540, true),
                new AuthorizedWriteTransition(FieldId.SoftStopRange, 0, 20, 10, true),
                new AuthorizedWriteTransition(FieldId.DynamicDampeningStrength, 0, 50, 12, true),
            ]);
            var writer = new SettingsWriter(channel, compat, trial);

            EnqueueSet(stream, state); // expected capture
            SettingsSnapshot expected = writer.CaptureSnapshot();

            // Write group through the real channel gate.
            foreach ((FieldId field, long to) in new[]
                     {
                         (FieldId.MotionRange, 720L), (FieldId.SoftStopRange, 20L), (FieldId.DynamicDampeningStrength, 50L),
                     })
            {
                EnqueueSet(stream, state); // fresh
                switch (field)
                {
                    case FieldId.MotionRange: state.Motion = to; break;
                    case FieldId.SoftStopRange: state.SoftRange = to; break;
                    case FieldId.DynamicDampeningStrength: state.Dynamic = to; break;
                }

                EnqueueSet(stream, state); // read-back
                SettingsWriteResult r = writer.WriteFieldAndVerify(expected, field, 0, to);
                Assert.Equal(SettingsWriteOutcome.AppliedVerified, r.Outcome);

                // Advance expected snapshot by the confirmed change only.
                expected = CloneWith(expected, field, to);
            }

            Assert.Equal(3, stream.SentReports.Count);

            // Restore in reverse order through the real channel.
            foreach ((FieldId field, long to) in new[]
                     {
                         (FieldId.DynamicDampeningStrength, 12L), (FieldId.SoftStopRange, 10L), (FieldId.MotionRange, 540L),
                     })
            {
                EnqueueSet(stream, state); // fresh
                switch (field)
                {
                    case FieldId.MotionRange: state.Motion = to; break;
                    case FieldId.SoftStopRange: state.SoftRange = to; break;
                    case FieldId.DynamicDampeningStrength: state.Dynamic = to; break;
                }

                EnqueueSet(stream, state); // read-back
                SettingsWriteResult r = writer.RestoreFieldAndVerify(expected, field, 0, to);
                Assert.Equal(SettingsWriteOutcome.AppliedVerified, r.Outcome);
                expected = CloneWith(expected, field, to);
            }

            Assert.Equal(6, stream.SentReports.Count);
            Assert.Equal(
                [5, 7, 10, 10, 7, 5],
                stream.SentReports.Select(p => (int)p[2]).ToArray());
        }
        finally
        {
            channel.Dispose();
            await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        }
    }

    private static SettingsSnapshot CloneWith(SettingsSnapshot source, FieldId field, long value)
    {
        var clone = new SettingsSnapshot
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
            Values =
            [
                .. source.Values.Select(v => v.Field == field && v.Index == 0
                    ? new SettingsSnapshotValue(v.Field, v.Index, value)
                    : v),
            ],
        };
        return clone;
    }

    [Fact]
    public async Task UnknownFieldWithoutTrial_RefusedBeforeStream()
    {
        (IFFBeastChannel channel, FakeStreamHandle stream) = await OpenChannelAsync();
        try
        {
            // MotionRange value 2701 is outside the catalog semantic range
            // (180-2700): the channel gate refuses before the stream even
            // though the token itself is valid for the decoded triple.
            // Nothing reaches the stream.
            byte[] packet = GenericPacket(5, 0, 2701, isU16: true);
            var token = new WriteAuthorization(channel, FieldId.MotionRange, 0, 2701, expectedBefore: 540);

            Assert.Throws<ReportRefusedException>(() => channel.SendOutputReport(packet, token));
            Assert.Empty(stream.SentReports);
        }
        finally
        {
            channel.Dispose();
            await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task UnknownFieldWithStaleGenerationToken_RefusedBeforeStream()
    {
        (IFFBeastChannel channel, FakeStreamHandle stream) = await OpenChannelAsync();
        try
        {
            byte[] packet = GenericPacket(5, 0, 720, isU16: true);
            var staleToken = new WriteAuthorization(
                channel, FieldId.MotionRange, 0, 720, expectedBefore: 540,
                generation: Guid.NewGuid(), isTrialAdmission: true);

            Assert.ThrowsAny<Exception>(() => channel.SendOutputReport(packet, staleToken));
            Assert.Empty(stream.SentReports);
        }
        finally
        {
            channel.Dispose();
            await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task KnownRangeField_TrialTokenStillSemanticallyValidated()
    {
        (IFFBeastChannel channel, FakeStreamHandle stream) = await OpenChannelAsync();
        try
        {
            // DynamicDampening has a documented 0..100 range: even a trial-flagged
            // token cannot push 150 through the channel gate.
            byte[] packet = GenericPacket(10, 0, 150, isU16: true);
            var token = new WriteAuthorization(
                channel, FieldId.DynamicDampeningStrength, 0, 150, expectedBefore: 12,
                generation: channel.SessionGeneration, isTrialAdmission: true);

            Assert.Throws<ReportRefusedException>(() => channel.SendOutputReport(packet, token));
            Assert.Empty(stream.SentReports);
        }
        finally
        {
            channel.Dispose();
            await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        }
    }
}
