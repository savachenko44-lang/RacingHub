using FFBeast.Core.Models;
using FFBeast.Core.Protocol;
using FFBeast.Core.Settings;

namespace FFBeast.Core.Tests;

/// <summary>Cross-process WriteTrial marker: persistence, transitions, exclusive lock, device binding.</summary>
public sealed class WriteTrialStateTests
{
    private static string TempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "racinghub-trial-state-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void StateStore_RoundTripsAtomically()
    {
        string dir = TempDir();
        try
        {
            string snapshotPath = Path.Combine(dir, "snapshot.json");
            string statePath = WriteTrialStateStore.StatePathFor(snapshotPath);
            Assert.Null(WriteTrialStateStore.Load(statePath));

            var record = new WriteTrialStateRecord
            {
                State = WriteTrialState.Captured,
                CompatibilityId = "1/26.1.1:registered",
                DeviceSerialFingerprint = "aabbccdd",
                DeviceIdFingerprint = "11223344",
            };
            WriteTrialStateStore.SaveAtomic(statePath, record);

            WriteTrialStateRecord? loaded = WriteTrialStateStore.Load(statePath);
            Assert.NotNull(loaded);
            Assert.Equal(WriteTrialState.Captured, loaded.State);
            Assert.Equal("1/26.1.1:registered", loaded.CompatibilityId);
            Assert.Equal("aabbccdd", loaded.DeviceSerialFingerprint);
            Assert.Empty(Directory.GetFiles(dir, "*.tmp-*"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void StateStore_ExclusiveLock_RejectsParallelHolder()
    {
        string dir = TempDir();
        try
        {
            string snapshotPath = Path.Combine(dir, "snapshot.json");
            using (WriteTrialStateStore.AcquireLock(snapshotPath))
            {
                Assert.Throws<IOException>(() => WriteTrialStateStore.AcquireLock(snapshotPath));
            }
            // Released: acquire again works.
            using (WriteTrialStateStore.AcquireLock(snapshotPath))
            {
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData(WriteTrialState.Captured, WriteTrialState.WritePending, true)]
    [InlineData(WriteTrialState.WritePending, WriteTrialState.WriteVerified, true)]
    [InlineData(WriteTrialState.WriteVerified, WriteTrialState.RestorePending, true)]
    [InlineData(WriteTrialState.RestorePending, WriteTrialState.Restored, true)]
    [InlineData(WriteTrialState.Captured, WriteTrialState.Captured, true)]
    [InlineData(WriteTrialState.Captured, WriteTrialState.WriteVerified, false)] // no skipping over Pending
    [InlineData(WriteTrialState.WritePending, WriteTrialState.Restored, false)]
    [InlineData(WriteTrialState.Restored, WriteTrialState.Captured, false)] // terminal
    [InlineData(WriteTrialState.WriteVerified, WriteTrialState.Captured, false)] // no backwards / no re-capture bypass
    [InlineData(WriteTrialState.WriteVerified, WriteTrialState.SavePending, true)]
    [InlineData(WriteTrialState.SavePending, WriteTrialState.SaveSent, true)]
    [InlineData(WriteTrialState.SavePending, WriteTrialState.SavedConfirmed, false)] // verify only from Sent, never directly from Pending
    [InlineData(WriteTrialState.SaveSent, WriteTrialState.SavedConfirmed, true)]
    [InlineData(WriteTrialState.SavePending, WriteTrialState.SaveUnconfirmed, true)]
    [InlineData(WriteTrialState.SavedConfirmed, WriteTrialState.RestorePending, true)]
    [InlineData(WriteTrialState.RestorePending, WriteTrialState.RestoreWriteVerified, true)]
    [InlineData(WriteTrialState.RestoreWriteVerified, WriteTrialState.RestoreSavePending, true)]
    [InlineData(WriteTrialState.RestoreSavePending, WriteTrialState.RestoreSaveSent, true)]
    [InlineData(WriteTrialState.RestoreSaveSent, WriteTrialState.Restored, true)]
    [InlineData(WriteTrialState.RestoreSavePending, WriteTrialState.Restored, false)] // verify only from RestoreSaveSent
    [InlineData(WriteTrialState.RestoreSavePending, WriteTrialState.SaveUnconfirmed, true)]
    [InlineData(WriteTrialState.SavePending, WriteTrialState.Restored, false)] // cannot skip power-cycle verification
    [InlineData(WriteTrialState.Restored, WriteTrialState.SavePending, false)]
    [InlineData(WriteTrialState.SaveUnconfirmed, WriteTrialState.Captured, false)] // terminal
    public void Transitions_OnlyForwardPipelineAllowed(WriteTrialState from, WriteTrialState to, bool expected)
        => Assert.Equal(expected, WriteTrialStateStore.IsTransitionAllowed(from, to));

    [Fact]
    public void FixedPaths_AreSingleIndependentOfSnapshotArgument()
    {
        string expectedDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RacingHub", "WriteTrial");
        Assert.Equal(Path.Combine(expectedDir, "first-trial-state.json"), WriteTrialStateStore.DefaultStatePath);
        Assert.Equal(Path.Combine(expectedDir, "first-trial-state.lock"), WriteTrialStateStore.DefaultLockPath);
        // Distinct from any per-snapshot derived path: another --snapshot value cannot select another store.
        Assert.NotEqual(WriteTrialStateStore.DefaultStatePath, WriteTrialStateStore.StatePathFor(@"C:\somewhere-else\snap.json"));
    }

    [Fact]
    public void BindSnapshot_RecordsFullPathAndFileHash_TamperDetectedByHashMismatch()
    {
        string dir = TempDir();
        try
        {
            string snapshotPath = Path.Combine(dir, "snapshot.json");
            File.WriteAllText(snapshotPath, "{\"v\":1}");
            var record = new WriteTrialStateRecord { State = WriteTrialState.Captured };
            WriteTrialStateStore.BindSnapshot(record, snapshotPath);

            Assert.Equal(Path.GetFullPath(snapshotPath), record.SnapshotPath);
            string expectedHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(snapshotPath))).ToLowerInvariant();
            Assert.Equal(expectedHash, record.SnapshotSha256);

            File.WriteAllText(snapshotPath, "{\"v\":2}"); // replaced snapshot file
            string actualHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(snapshotPath))).ToLowerInvariant();
            Assert.NotEqual(record.SnapshotSha256, actualHash);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void SessionCapture_BindsMaskedDeviceFingerprintsOnly()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        var fw = new FirmwareVersion(1, 26, 1, 1);
        channel.EnqueueFeature(FeatureReportParser.FirmwareLicenseReportId, ProbeBuffers.License(fw));
        channel.EnqueueFeature(FeatureReportParser.HardwareSettingsReportId, ProbeBuffers.Hardware());
        channel.EnqueueFeature(FeatureReportParser.EffectSettingsReportId, ProbeBuffers.Effect());
        channel.EnqueueFeature(FeatureReportParser.GpioSettingsReportId, ProbeBuffers.Gpio());
        channel.EnqueueFeature(FeatureReportParser.AdcSettingsReportId, ProbeBuffers.Adc());
        var session = new SettingsWriteSession(channel, new FirmwareCompatibility([fw]), WriteTransitionProfile.E6Static);

        SettingsSnapshot snapshot = session.CaptureSnapshot();

        LicenseInfo license = FeatureReportParser.ParseLicense(ProbeBuffers.License(fw));
        Assert.Equal(license.SerialKeyDiagnosticFingerprint, snapshot.DeviceSerialFingerprint);
        Assert.Equal(license.DeviceIdDiagnosticFingerprint, snapshot.DeviceIdFingerprint);
        Assert.Equal(8, snapshot.DeviceSerialFingerprint!.Length);

        string json = snapshot.Serialize();
        Assert.Contains(snapshot.DeviceSerialFingerprint, json); // masked prefix only
        Assert.DoesNotContain(license.SerialKeyFingerprint, json); // never the full fingerprint
        Assert.DoesNotContain(license.DeviceIdFingerprint, json);
    }
}
