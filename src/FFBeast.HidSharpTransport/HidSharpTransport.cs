using FFBeast.Core.Transport;

namespace FFBeast.HidSharpTransport;

/// <summary>
/// Read-only HidSharp transport. Enumerates strictly; opens only the exact vendor interface.
/// Opening re-validates a fresh device snapshot (never trusts a stale or caller-fabricated
/// candidate) and claims the device path process-wide until the channel confirms
/// physical completion - a new transport instance cannot bypass that claim (R2-05).
///
/// Hotplug (H-05): while a channel is open the transport subscribes to the enumerator's
/// <c>Changed</c> notification and checks presence of that channel's device path. Removal
/// raises the channel's normal terminal disconnect; no automatic reconnect is attempted.
/// The subscription is attached before the reader starts and removed exactly once on
/// physical close/release failure, so a released channel can never keep a device-list
/// subscription alive (no leak, no events into a dead channel).
/// </summary>
public sealed class HidSharpTransport : IFFBeastTransport
{
    /// <summary>Bound for the cleanup wait when an open is cancelled after the stream was opened.</summary>
    private static readonly TimeSpan CancelledOpenCleanupTimeout = TimeSpan.FromSeconds(5);

    private readonly IHidSharpEnumerator _enumerator;
    private readonly HidSharpTransportOptions _options;

    public HidSharpTransport(HidSharpTransportOptions? options = null)
        : this(new RealHidSharpEnumerator(), options)
    {
    }

    internal HidSharpTransport(IHidSharpEnumerator enumerator, HidSharpTransportOptions? options = null)
    {
        _enumerator = enumerator ?? throw new ArgumentNullException(nameof(enumerator));
        _options = options ?? new HidSharpTransportOptions();
        _options.Validate();
    }

    private void EmitDiag(string name, System.Collections.Generic.IReadOnlyDictionary<string, object?>? fields = null)
    {
        try { _options.DiagnosticSink?.Emit("HidSharpTransport", name, fields); } catch { }
    }

    public IReadOnlyList<HidDeviceCandidate> EnumerateCandidates()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        EmitDiag("enumerate.begin", null);
        var list = _enumerator.GetHidDevices()
            .Select(h => h.Snapshot)
            .Where(s => s.VendorId == VendorRules.VendorId && s.ProductId == VendorRules.ProductId)
            .Select(VendorRules.ToCandidate)
            .ToList();
        EmitDiag("enumerate.end", new System.Collections.Generic.Dictionary<string, object?> { ["count"] = list.Count, ["elapsedMs"] = sw.Elapsed.TotalMilliseconds });
        return list;
    }

    public Task<IFFBeastChannel> OpenAsync(HidDeviceCandidate candidate, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        cancellationToken.ThrowIfCancellationRequested();
        VendorRules.ValidateOpenable(candidate);

        // Open is synchronous HidSharp I/O: run it off the calling thread.
        // The token cancels only before/around the open; it cannot cancel HID I/O in flight.
        return Task.Run<IFFBeastChannel>(() => Open(candidate, cancellationToken), cancellationToken);
    }

    private IFFBeastChannel Open(HidDeviceCandidate candidate, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        IHidSharpDeviceHandle? handle = _enumerator.GetHidDevices()
            .FirstOrDefault(h => string.Equals(h.Snapshot.DevicePath, candidate.DevicePath, StringComparison.Ordinal));
        if (handle is null)
            throw new InvalidOperationException(
                $"Device '{VendorRules.Fingerprint(candidate.DevicePath)}' is no longer enumerated.");

        // Fresh snapshot is authoritative; the caller's candidate is not trusted.
        HidDeviceCandidate fresh = VendorRules.ToCandidate(handle.Snapshot);
        VendorRules.ValidateOpenable(fresh);
        if (fresh.VendorId != candidate.VendorId
            || fresh.ProductId != candidate.ProductId
            || fresh.UsagePage != candidate.UsagePage
            || fresh.Usage != candidate.Usage
            || fresh.MaxInputReportLength != candidate.MaxInputReportLength
            || fresh.MaxOutputReportLength != candidate.MaxOutputReportLength
            || fresh.MaxFeatureReportLength != candidate.MaxFeatureReportLength)
            throw new InvalidOperationException(
                "Stale candidate: device snapshot changed since enumeration (VID/PID/usage/lengths differ). Re-enumerate before opening.");

        if (!DeviceOwnershipRegistry.TryClaim(fresh.DevicePath))
            throw new InvalidOperationException(
                $"Device '{VendorRules.Fingerprint(fresh.DevicePath)}' is already open or its previous channel has not confirmed physical completion.");

        IHidSharpStreamHandle? stream = null;
        int claimReleased = 0;
        void ReleaseClaimOnce()
        {
            if (Interlocked.Exchange(ref claimReleased, 1) == 0)
                DeviceOwnershipRegistry.Release(fresh.DevicePath);
        }

        HidSharpChannel? channel = null;
        int watcherDetached = 0;
        EventHandler? watcher = null;

        void DetachWatcher()
        {
            if (Interlocked.Exchange(ref watcherDetached, 1) == 0 && watcher is not null)
                _enumerator.Changed -= watcher;
        }

        try
        {
            stream = handle.OpenStream();
            channel = new HidSharpChannel(stream, fresh, _options);
            // Subscribe to physical completion BEFORE starting the reader, so an immediate
            // disconnect cannot complete physical release unnoticed (H-05 lifecycle).
            channel.PhysicalClosed += (_, _) => { DetachWatcher(); ReleaseClaimOnce(); };
            channel.PhysicalReleaseFailure += (_, _) => DetachWatcher();

            watcher = (_, _) => OnDeviceListChanged(channel, fresh.DevicePath, DetachWatcher);
            _enumerator.Changed += watcher;

            // Close the enumeration/open -> subscription race: a removal that happened
            // before the watcher was attached fired Changed into the void. Subscribe
            // first, then re-check presence once; anything that disappears after this
            // check is guaranteed to be delivered by the already-attached handler.
            OnDeviceListChanged(channel, fresh.DevicePath, DetachWatcher);

            channel.StartReader();

            // Ownership stays with the caller: if the caller already gave up on this
            // open, close deterministically instead of leaking a live channel and claim.
            if (cancellationToken.IsCancellationRequested)
            {
                channel.Dispose();
                DetachWatcher();
                // Bounded wait: on a pathological hung Dispose the claim is retained by
                // design (R2-05) and the caller gets OperationCanceledException.
                _ = channel.PhysicalCloseCompletion.Wait(CancelledOpenCleanupTimeout);
                throw new OperationCanceledException(cancellationToken);
            }

            if (channel.PhysicalCloseCompletion.IsCompleted)
                ReleaseClaimOnce();
            return channel;
        }
        catch (OperationCanceledException)
        {
            // Cancellation observed after the stream was opened: the channel was
            // disposed above; its PhysicalClosed subscription releases the claim.
            throw;
        }
        catch
        {
            // Release the claim only when no physical stream exists or its Dispose
            // succeeded; a throwing Dispose leaves physical state unknown, so the
            // claim is intentionally retained for the process lifetime (R2-05).
            DetachWatcher();
            bool streamDisposedOrAbsent = stream is null || TryDispose(stream);
            if (streamDisposedOrAbsent)
                ReleaseClaimOnce();
            else
                // M-6: retained claim + unknown physical state latches write lockout process-wide.
                FFBeast.Core.Transport.ProcessWriteLockout.Latch(FFBeast.Core.Transport.WriteLockoutReason.FailedOpenCleanup);
            throw;
        }
    }

    /// <summary>
    /// Presence check executed on the device-list notification thread. Enumeration
    /// failures are NOT treated as removal (absence of evidence is not evidence of
    /// absence); only a successful enumeration that lacks the path disconnects.
    /// </summary>
    private void OnDeviceListChanged(HidSharpChannel channel, string devicePath, Action detachWatcher)
    {
        bool present;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        EmitDiag("device_list.changed", new System.Collections.Generic.Dictionary<string, object?> { ["pathFingerprint"] = VendorRules.Fingerprint(devicePath) });
        try
        {
            present = _enumerator.GetHidDevices()
                .Any(h => string.Equals(h.DevicePath, devicePath, StringComparison.Ordinal));
            EmitDiag("device_list.presence_check", new System.Collections.Generic.Dictionary<string, object?> { ["present"] = present, ["elapsedMs"] = sw.Elapsed.TotalMilliseconds, ["pathFingerprint"] = VendorRules.Fingerprint(devicePath) });
        }
        catch (Exception ex)
        {
            EmitDiag("device_list.presence_check_error", new System.Collections.Generic.Dictionary<string, object?>(
                FFBeast.Core.Diagnostics.ProbeDiagnosticLog.ExceptionFields(ex, watchdogExpired: false, exceptionSite: "presence_check")));
            return;
        }

        if (present)
            return;

        detachWatcher();
        try { channel.NotifyDeviceMissing(); }
        catch { /* never let a channel fault the device-list thread */ }
    }

    private static bool TryDispose(IHidSharpStreamHandle stream)
    {
        try { stream.Dispose(); return true; }
        catch { return false; }
    }
}
