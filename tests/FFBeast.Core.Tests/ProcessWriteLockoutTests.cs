using FFBeast.Core.Diagnostics;
using FFBeast.Core.Transport;

namespace FFBeast.Core.Tests;

/// <summary>M-6: process-wide write lockout semantics and runner integration.</summary>
[Collection("ProcessWideState")]
public sealed class ProcessWriteLockoutTests
{
    private static ProbeOptions Options(int telemetryMs = 50, int silenceMs = 20, int closeMs = 80)
        => new()
        {
            TelemetryWindow = TimeSpan.FromMilliseconds(telemetryMs),
            TelemetrySilenceTimeout = TimeSpan.FromMilliseconds(silenceMs),
            PhysicalCloseTimeout = TimeSpan.FromMilliseconds(closeMs),
            EnumerateTimeout = TimeSpan.FromSeconds(5),
            OpenTimeout = TimeSpan.FromMilliseconds(500),
            FeatureTimeout = TimeSpan.FromSeconds(5),
        };

    [Fact]
    public void EnterWriteScope_BeforeLatch_Succeeds_AfterLatch_Throws()
    {
        ProcessWriteLockout.ResetForTests();
        try
        {
            using (ProcessWriteLockout.EnterWriteScope())
            {
                Assert.False(ProcessWriteLockout.IsLatched);
            }

            ProcessWriteLockout.Latch(WriteLockoutReason.PhysicalReleaseFailed);

            Assert.True(ProcessWriteLockout.IsLatched);
            Assert.Equal(WriteLockoutReason.PhysicalReleaseFailed, ProcessWriteLockout.Reason);
            Assert.Throws<WriteLockoutException>(() => ProcessWriteLockout.EnterWriteScope());
            Assert.Throws<WriteLockoutException>(() => ProcessWriteLockout.ThrowIfLatched());
        }
        finally
        {
            ProcessWriteLockout.ResetForTests();
        }
    }

    [Fact]
    public void LatchDuringActiveScope_BlocksNextWriter_ActiveScopeCompletes()
    {
        ProcessWriteLockout.ResetForTests();
        try
        {
            using (ProcessWriteLockout.EnterWriteScope())
            {
                ProcessWriteLockout.Latch(WriteLockoutReason.PhysicalReleaseUnconfirmed);
                // Already-admitted writer is not torn down mid-scope; the next writer is refused.
                Assert.Throws<WriteLockoutException>(() => ProcessWriteLockout.EnterWriteScope());
            }

            Assert.Throws<WriteLockoutException>(() => ProcessWriteLockout.EnterWriteScope());
        }
        finally
        {
            ProcessWriteLockout.ResetForTests();
        }
    }

    // ---- E6: verified-reconnect clear ----

    [Fact]
    public void TryClearAfterVerifiedReconnect_NotLatched_ReturnsFalse()
    {
        ProcessWriteLockout.ResetForTests();
        try
        {
            Assert.False(ProcessWriteLockout.TryClearAfterVerifiedReconnect());
            Assert.False(ProcessWriteLockout.IsLatched);
        }
        finally
        {
            ProcessWriteLockout.ResetForTests();
        }
    }

    [Fact]
    public void TryClearAfterVerifiedReconnect_LatchedUnconfirmed_Clears()
    {
        ProcessWriteLockout.ResetForTests();
        try
        {
            ProcessWriteLockout.Latch(WriteLockoutReason.PhysicalReleaseUnconfirmed);

            Assert.True(ProcessWriteLockout.TryClearAfterVerifiedReconnect());
            Assert.False(ProcessWriteLockout.IsLatched);
            Assert.Null(ProcessWriteLockout.Reason);
        }
        finally
        {
            ProcessWriteLockout.ResetForTests();
        }
    }

    [Fact]
    public void TryClearAfterVerifiedReconnect_ActiveScope_BlocksUntilDisposed()
    {
        ProcessWriteLockout.ResetForTests();
        try
        {
            IDisposable scope = ProcessWriteLockout.EnterWriteScope();
            ProcessWriteLockout.Latch(WriteLockoutReason.PhysicalReleaseUnconfirmed);

            Assert.False(ProcessWriteLockout.TryClearAfterVerifiedReconnect());
            Assert.True(ProcessWriteLockout.IsLatched);

            scope.Dispose();
            Assert.True(ProcessWriteLockout.TryClearAfterVerifiedReconnect());
            Assert.False(ProcessWriteLockout.IsLatched);
        }
        finally
        {
            ProcessWriteLockout.ResetForTests();
        }
    }

    [Fact]
    public void TryClearAfterVerifiedReconnect_FailedReleaseReasons_NeverClear()
    {
        foreach (WriteLockoutReason reason in new[]
        {
            WriteLockoutReason.PhysicalReleaseFailed,
            WriteLockoutReason.FailedOpenCleanup,
        })
        {
            ProcessWriteLockout.ResetForTests();
            try
            {
                ProcessWriteLockout.Latch(reason);

                Assert.False(ProcessWriteLockout.TryClearAfterVerifiedReconnect(),
                    $"reason {reason} must stay latched in-process");
                Assert.True(ProcessWriteLockout.IsLatched);
            }
            finally
            {
                ProcessWriteLockout.ResetForTests();
            }
        }
    }

    [Fact]
    public void Latch_UnconfirmedEscalatesToTerminalFailedReason_ButNeverDowngrades()
    {
        ProcessWriteLockout.ResetForTests();
        try
        {
            ProcessWriteLockout.Latch(WriteLockoutReason.PhysicalReleaseUnconfirmed);
            ProcessWriteLockout.Latch(WriteLockoutReason.FailedOpenCleanup);
            Assert.Equal(WriteLockoutReason.FailedOpenCleanup, ProcessWriteLockout.Reason);
            Assert.False(ProcessWriteLockout.TryClearAfterVerifiedReconnect());
            Assert.True(ProcessWriteLockout.IsLatched);

            ProcessWriteLockout.Latch(WriteLockoutReason.PhysicalReleaseUnconfirmed);
            Assert.Equal(WriteLockoutReason.FailedOpenCleanup, ProcessWriteLockout.Reason); // no downgrade

            ProcessWriteLockout.ResetForTests();
            ProcessWriteLockout.Latch(WriteLockoutReason.PhysicalReleaseUnconfirmed);
            ProcessWriteLockout.Latch(WriteLockoutReason.PhysicalReleaseFailed);
            Assert.Equal(WriteLockoutReason.PhysicalReleaseFailed, ProcessWriteLockout.Reason);
            Assert.False(ProcessWriteLockout.TryClearAfterVerifiedReconnect());
            Assert.True(ProcessWriteLockout.IsLatched);
        }
        finally
        {
            ProcessWriteLockout.ResetForTests();
        }
    }

    [Fact]
    public async Task RunnerUnconfirmedRelease_LatchesProcessWriteLockout()
    {
        ProcessWriteLockout.ResetForTests();
        try
        {
            var channel = new ProbeFakeChannel(ProbeBuffers.Candidate(), FakePhysicalCloseMode.NeverCompletes);
            ProbeBuffers.EnqueueFullSnapshot(channel);
            var transport = new ProbeFakeTransport(channel, ProbeBuffers.Candidate());
            var runner = new ProbeRunner(Options());

            ProbeReport report = await runner.RunAsync(transport, live: null, TestContext.Current.CancellationToken);

            Assert.Equal(ProbeOutcome.ReleaseUnconfirmed, report.Outcome);
            Assert.True(ProcessWriteLockout.IsLatched);
            // Reason not asserted: parallel runner tests may latch first (first reason wins).
            Assert.Throws<WriteLockoutException>(() => ProcessWriteLockout.EnterWriteScope());
        }
        finally
        {
            ProcessWriteLockout.ResetForTests();
        }
    }
}
