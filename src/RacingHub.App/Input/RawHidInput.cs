using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Interop;
using RacingHub.App.Settings;
using RacingHub.App.ViewModels;

namespace RacingHub.App.Input;

/// <summary>One matcher decision for a decoded HID button snapshot.</summary>
public enum RawHidActionKind
{
    None,
    FeedCapture,
    BeginHold,
    ReleaseHold,
}

/// <summary>Matcher decision. DeviceId/Button are set for FeedCapture and for
/// the hold transitions that carry the assigned button.</summary>
public readonly record struct RawHidAction(RawHidActionKind Kind, string? DeviceId, int? Button)
{
    public static RawHidAction None => new(RawHidActionKind.None, null, null);
}

/// <summary>Plain-data view of one HIDP button cap (test seam for expansion).</summary>
public readonly record struct HidButtonCapInfo(
    ushort UsagePage, bool IsRange, int DataIndexMin, int DataIndexMax, byte ReportId);

/// <summary>
/// Pure decoding helpers for HID button caps and device identity. No OS calls:
/// the service maps HIDP structures onto these inputs so tests can drive the
/// exact production mapping (range expansion, per-report merging, stable id).
/// </summary>
public static class RawHidButtonMap
{
    public const ushort ButtonUsagePage = 0x09;
    public const int MaxDeviceIdLength = 128;

    /// <summary>Expands button caps to canonical DataIndex values (the stored
    /// 0-based button number). Only Usage Page 0x09 (Button) caps count;
    /// ranges contribute every DataIndex in [Min..Max], single caps their one
    /// DataIndex (which sits at the union's DataIndexMin offset).</summary>
    public static HashSet<int> ExpandButtonDataIndices(IEnumerable<HidButtonCapInfo> caps)
    {
        var result = new HashSet<int>();
        foreach (HidButtonCapInfo cap in caps)
        {
            if (cap.UsagePage != ButtonUsagePage)
            {
                continue;
            }

            if (cap.IsRange)
            {
                if (cap.DataIndexMax < cap.DataIndexMin || cap.DataIndexMax - cap.DataIndexMin > 4096)
                {
                    continue;
                }

                for (int index = cap.DataIndexMin; index <= cap.DataIndexMax; index++)
                {
                    result.Add(index);
                }
            }
            else
            {
                result.Add(cap.DataIndexMin);
            }
        }

        return result;
    }

    /// <summary>Merges one decoded report into the device's complete down-set.
    /// HidP_GetData reports only the buttons carried by this report, so only
    /// DataIndices belonging to this ReportID are refreshed (present = down,
    /// absent = up); buttons of other ReportIDs keep their last known state.</summary>
    public static HashSet<int> MergeReportDownButtons(
        IReadOnlySet<int> currentDown,
        IReadOnlyDictionary<int, byte> reportIdByIndex,
        IReadOnlySet<int> onForThisReport,
        byte reportId)
    {
        var result = new HashSet<int>(currentDown);
        foreach ((int index, byte id) in reportIdByIndex)
        {
            if (id != reportId)
            {
                continue;
            }

            if (onForThisReport.Contains(index))
            {
                result.Add(index);
            }
            else
            {
                result.Remove(index);
            }
        }

        return result;
    }

    /// <summary>Builds the stable stored controller id from the Raw Input
    /// device info plus the device interface path instance segment (the
    /// serial when the device exposes one; a location-based instance id
    /// otherwise, which at least fails closed after a port change). Returns
    /// false when no usable instance segment exists (ambiguous/unidentifiable
    /// device: never assigned, never triggered).</summary>
    public static bool TryBuildDeviceId(
        uint vendorId,
        uint productId,
        ushort usagePage,
        ushort usage,
        string? devicePath,
        out string deviceId)
    {
        deviceId = null!;
        if (string.IsNullOrWhiteSpace(devicePath))
        {
            return false;
        }

        string[] parts = devicePath.Split('#');
        if (parts.Length < 3)
        {
            return false;
        }

        string instance = parts[2].Trim();
        if (instance.Length == 0)
        {
            return false;
        }

        string prefix = $"hid:{vendorId:X4}:{productId:X4}:{usagePage:X4}:{usage:X4}:";
        string candidate = prefix + instance.ToUpperInvariant();
        if (candidate.Length > MaxDeviceIdLength)
        {
            string hash = Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(instance.ToUpperInvariant()))).ToLowerInvariant();
            int take = Math.Min(hash.Length, Math.Max(0, MaxDeviceIdLength - prefix.Length));
            candidate = prefix + hash[..take];
        }

        if (candidate.Length is 0 or > MaxDeviceIdLength)
        {
            return false;
        }

        deviceId = candidate;
        return true;
    }
}

/// <summary>
/// Pure E16.4 button state machine (no OS calls, fed decoded snapshots by the
/// service and directly by tests). Per Raw Input handle it tracks the complete
/// known down-set; fronts are only accepted from a previously all-up state
/// (observed in a successful snapshot), so a button already held at
/// connect/reconnect, after a parse error, or while another button is held
/// can never start a hold or a capture. The assigned button produces exactly
/// one BeginHold per clean press and one ReleaseHold when it goes up, the
/// device is removed, decoding fails, or the assignment/capture context stops
/// matching. Controller capture accepts exactly one button from all-up.
/// </summary>
public sealed class WheelHidButtonMatcher
{
    private sealed class DeviceState
    {
        public string? DeviceId;
        public HashSet<int> Down = new();
        public bool RequireAllUp = true;
    }

    private readonly Dictionary<IntPtr, DeviceState> _byHandle = new();
    private (IntPtr Handle, string? DeviceId, int Button)? _holding;

    public WheelCenterCaptureKind CaptureKind { get; set; }

    public string? AssignmentDeviceId { get; set; }

    public int? AssignmentButton { get; set; }

    /// <summary>Processes one complete decoded down-set snapshot for a device.
    /// Ineligible devices (unresolved/ambiguous identity, no buttons) only ever
    /// cancel a hold; they never feed capture or begin a hold.</summary>
    public RawHidAction ProcessSnapshot(
        IntPtr handle, string? deviceId, bool eligible, IReadOnlySet<int> downButtons)
    {
        DeviceState state = StateFor(handle, deviceId);
        HashSet<int> oldDown = state.Down;
        state.Down = new HashSet<int>(downButtons);
        if (state.Down.Count == 0)
        {
            state.RequireAllUp = false;
        }

        if (_holding is { } hold && hold.Handle == handle)
        {
            bool stillValid = eligible
                && CaptureKind == WheelCenterCaptureKind.None
                && AssignmentMatches(deviceId)
                && AssignmentButton == hold.Button
                && state.Down.Contains(hold.Button);
            if (!stillValid)
            {
                _holding = null;
                return new RawHidAction(RawHidActionKind.ReleaseHold, hold.DeviceId, hold.Button);
            }

            return RawHidAction.None;
        }

        if (!eligible || deviceId is null || state.RequireAllUp)
        {
            return RawHidAction.None;
        }

        bool frontFromAllUp = oldDown.Count == 0 && state.Down.Count > 0;
        if (!frontFromAllUp)
        {
            return RawHidAction.None;
        }

        if (CaptureKind == WheelCenterCaptureKind.Controller)
        {
            if (state.Down.Count == 1)
            {
                int sole = SoleButton(state.Down);
                return new RawHidAction(RawHidActionKind.FeedCapture, deviceId, sole);
            }

            return RawHidAction.None;
        }

        if (CaptureKind != WheelCenterCaptureKind.None || _holding is not null)
        {
            return RawHidAction.None;
        }

        if (AssignmentMatches(deviceId) && AssignmentButton is { } assigned
            && state.Down.Count == 1 && state.Down.Contains(assigned))
        {
            _holding = (handle, deviceId, assigned);
            return new RawHidAction(RawHidActionKind.BeginHold, deviceId, assigned);
        }

        return RawHidAction.None;
    }

    /// <summary>Decode/identity failure for a device: cancel its hold (if any)
    /// and require a confirmed all-up snapshot before any new front.</summary>
    public RawHidAction ProcessError(IntPtr handle)
    {
        if (_byHandle.TryGetValue(handle, out DeviceState? state))
        {
            state.RequireAllUp = true;
        }

        if (_holding is { } hold && hold.Handle == handle)
        {
            _holding = null;
            return new RawHidAction(RawHidActionKind.ReleaseHold, hold.DeviceId, hold.Button);
        }

        return RawHidAction.None;
    }

    /// <summary>Forgets one disconnected device by its Raw Input handle;
    /// releases the hold when the removed device was holding.</summary>
    public RawHidAction RemoveDevice(IntPtr handle)
    {
        _byHandle.Remove(handle);
        if (_holding is { } hold && hold.Handle == handle)
        {
            _holding = null;
            return new RawHidAction(RawHidActionKind.ReleaseHold, hold.DeviceId, hold.Button);
        }

        return RawHidAction.None;
    }

    /// <summary>Re-evaluates the active hold against the current assignment /
    /// capture context (called by the service on every Sync). Returns
    /// ReleaseHold when the hold no longer matches, otherwise None.</summary>
    public RawHidAction RefreshContext()
    {
        if (_holding is { } hold)
        {
            bool valid = CaptureKind == WheelCenterCaptureKind.None
                && AssignmentMatches(hold.DeviceId)
                && AssignmentButton == hold.Button;
            if (!valid)
            {
                _holding = null;
                if (_byHandle.TryGetValue(hold.Handle, out DeviceState? state))
                {
                    state.RequireAllUp = true;
                }

                return new RawHidAction(RawHidActionKind.ReleaseHold, hold.DeviceId, hold.Button);
            }
        }

        return RawHidAction.None;
    }

    /// <summary>Drops all tracked state (used when observation is unregistered).</summary>
    public void ResetAll()
    {
        _byHandle.Clear();
        _holding = null;
    }

    private bool AssignmentMatches(string? deviceId) =>
        AssignmentDeviceId is not null
        && string.Equals(AssignmentDeviceId, deviceId, StringComparison.Ordinal);

    private DeviceState StateFor(IntPtr handle, string? deviceId)
    {
        if (!_byHandle.TryGetValue(handle, out DeviceState? state))
        {
            state = new DeviceState();
            _byHandle[handle] = state;
        }

        if (deviceId is not null)
        {
            state.DeviceId = deviceId;
        }

        return state;
    }

    private static int SoleButton(HashSet<int> buttons)
    {
        foreach (int button in buttons)
        {
            return button;
        }

        return -1;
    }
}

/// <summary>
/// E16.4 Raw Input HID sink on the existing main-window HWND. Registers the
/// Generic Desktop joystick/gamepad usages (0x04/0x05) with
/// RIDEV_INPUTSINK | RIDEV_DEVNOTIFY only while a controller assignment
/// exists or controller capture is active; never suppresses input (the hook
/// always leaves the message unhandled). Decodes reports passively through
/// the HID Parser API over cached preparsed data — no CreateFile, no HidSharp,
/// no per-report enumeration or allocation beyond the report itself. Button
/// fronts feed capture or the existing E16.1 hold path through the matcher.
/// </summary>
public sealed class RawHidService : IDisposable
{
    private const int WM_INPUT = 0x00FF;
    private const int WM_INPUT_DEVICE_CHANGE = 0x00FE;
    private const int GIDC_REMOVAL = 2;

    private const uint RID_INPUT = 0x10000003;
    private const uint RIM_TYPEHID = 2;

    private const uint RIDEV_REMOVE = 0x00000001;
    private const uint RIDEV_DEVNOTIFY = 0x00002000;
    private const uint RIDEV_INPUTSINK = 0x00000100;

    private const uint RIDI_PREPARSEDDATA = 0x20000005;
    private const uint RIDI_DEVICENAME = 0x20000007;
    private const uint RIDI_DEVICEINFO = 0x2000000B;

    private const ushort GenericDesktopPage = 0x01;
    private const ushort UsageJoystick = 0x04;
    private const ushort UsageGamepad = 0x05;

    private const int HIDP_STATUS_SUCCESS = 0x00110000;
    private const int HidP_Input = 0;

    private const uint DigcfPresent = 0x00000002;
    private const uint DigcfDeviceInterface = 0x00000010;
    private const uint SpdrpDevicedesc = 0x00000000;
    private const uint SpdrpFriendlyName = 0x0000000C;

    // DEVPKEY_Device_BusReportedDeviceDesc (E16.4-Fix2): the product string
    // reported by the bus driver; for USB HID devices it lives on the parent
    // node, not on the HID collection node itself.
    private static readonly Guid BusReportedDeviceDescFmtId =
        new("{540b947e-8b40-45bc-a8a2-6a0b894cbda2}");
    private const uint BusReportedDeviceDescPid = 4;
    private const uint DevpropTypeString = 0x00000012;
    private const int ErrorInsufficientBuffer = 122;

    private static readonly Guid HidInterfaceGuid = new("{4d1e55b2-f16f-11cf-88cb-001111000030}");
    private static readonly IntPtr InvalidHandleValue = new(-1);

    private readonly IntPtr _hwnd;
    private readonly SettingsViewModel _settings;
    private readonly Action _onHoldBegin;
    private readonly Action _onHoldRelease;
    private readonly Action<string>? _onRegistrationFailed;
    private readonly Func<bool, bool>? _registerOverride;

    private readonly Dictionary<IntPtr, HidDeviceRegistration> _devices = new();
    private readonly Dictionary<string, int> _deviceIdCounts = new(StringComparer.Ordinal);

    private HwndSource? _source;
    private bool _registered;
    private bool _disposed;

    public RawHidService(
        IntPtr hwnd,
        SettingsViewModel settings,
        Action onHoldBegin,
        Action onHoldRelease,
        Action<string>? onRegistrationFailed = null)
        : this(hwnd, settings, onHoldBegin, onHoldRelease, onRegistrationFailed, null)
    {
    }

    internal RawHidService(
        IntPtr hwnd,
        SettingsViewModel settings,
        Action onHoldBegin,
        Action onHoldRelease,
        Action<string>? onRegistrationFailed,
        Func<bool, bool>? registerOverride)
    {
        _hwnd = hwnd;
        _settings = settings;
        _onHoldBegin = onHoldBegin;
        _onHoldRelease = onHoldRelease;
        _onRegistrationFailed = onRegistrationFailed;
        _registerOverride = registerOverride;
    }

    public WheelHidButtonMatcher Matcher { get; } = new();

    internal bool IsRegistered => _registered;

    public bool Attach()
    {
        if (_disposed || _source is not null)
        {
            return _source is not null;
        }

        _source = HwndSource.FromHwnd(_hwnd);
        if (_source is null)
        {
            return false;
        }

        _source.AddHook(Hook);
        Sync();
        return true;
    }

    /// <summary>Reconciles registration with the assignment/capture state.
    /// Idempotent; safe to call on every relevant settings change.</summary>
    public void Sync()
    {
        if (_disposed)
        {
            return;
        }

        RefreshContext();
        bool need = _settings.HasControllerAssignment || _settings.IsCapturingController;
        if (need)
        {
            if (!_registered && RegisterDevices())
            {
                _registered = true;
            }
        }
        else if (_registered)
        {
            UnregisterDevices();
            _registered = false;
            ClearRegistrations();
            Matcher.ResetAll();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            _source?.RemoveHook(Hook);
        }
        catch
        {
            // Best effort: process is exiting.
        }

        _source = null;
        if (_registered)
        {
            UnregisterDevices();
            _registered = false;
        }

        ClearRegistrations();
        Matcher.ResetAll();
    }

    private void RefreshContext()
    {
        Matcher.CaptureKind = _settings.WheelCenterCaptureKind;
        Matcher.AssignmentDeviceId = _settings.WheelCenterControllerDeviceId;
        Matcher.AssignmentButton = _settings.WheelCenterControllerButton;
        Dispatch(Matcher.RefreshContext());
        UpdateAssignedDeviceName();
    }

    private void UpdateAssignedDeviceName()
    {
        if (!_settings.HasControllerAssignment)
        {
            return;
        }

        foreach (HidDeviceRegistration registration in _devices.Values)
        {
            if (registration.DeviceId is not null
                && string.Equals(registration.DeviceId, _settings.WheelCenterControllerDeviceId, StringComparison.Ordinal)
                && registration.FriendlyName is not null)
            {
                _settings.SetWheelCenterControllerDeviceName(registration.DeviceId, registration.FriendlyName);
                return;
            }
        }
    }

    private bool RegisterDevices()
    {
        if (_registerOverride is not null)
        {
            bool ok = _registerOverride(false);
            if (!ok)
            {
                ReportFailure("registration failed");
            }

            return ok;
        }

        var devices = new[]
        {
            new RawInputDevice
            {
                UsagePage = GenericDesktopPage,
                Usage = UsageJoystick,
                Flags = RIDEV_INPUTSINK | RIDEV_DEVNOTIFY,
                Target = _hwnd,
            },
            new RawInputDevice
            {
                UsagePage = GenericDesktopPage,
                Usage = UsageGamepad,
                Flags = RIDEV_INPUTSINK | RIDEV_DEVNOTIFY,
                Target = _hwnd,
            },
        };
        if (RegisterRawInputDevices(devices, (uint)devices.Length, (uint)Marshal.SizeOf<RawInputDevice>()))
        {
            return true;
        }

        ReportFailure($"registration failed (Win32 {Marshal.GetLastWin32Error()})");
        return false;
    }

    private void UnregisterDevices()
    {
        if (_registerOverride is not null)
        {
            _registerOverride(true);
            return;
        }

        var devices = new[]
        {
            new RawInputDevice
            {
                UsagePage = GenericDesktopPage,
                Usage = UsageJoystick,
                Flags = RIDEV_REMOVE,
                Target = IntPtr.Zero,
            },
            new RawInputDevice
            {
                UsagePage = GenericDesktopPage,
                Usage = UsageGamepad,
                Flags = RIDEV_REMOVE,
                Target = IntPtr.Zero,
            },
        };
        RegisterRawInputDevices(devices, (uint)devices.Length, (uint)Marshal.SizeOf<RawInputDevice>());
    }

    private void ReportFailure(string detail)
    {
        try
        {
            _onRegistrationFailed?.Invoke(detail);
        }
        catch
        {
            // Journal reporting must never break input handling.
        }
    }

    private IntPtr Hook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // Never handled: DefWindowProc still processes WM_INPUT and the
        // foreground application receives its input unsuppressed.
        handled = false;
        if (_disposed)
        {
            return IntPtr.Zero;
        }

        try
        {
            if (msg == WM_INPUT && _registered)
            {
                ProcessRawInput(lParam);
            }
            else if (msg == WM_INPUT_DEVICE_CHANGE)
            {
                HandleInputDeviceChange(wParam, lParam);
            }
        }
        catch
        {
            // Fail closed: a parsing/dispatch error drops this event only.
        }

        return IntPtr.Zero;
    }

    /// <summary>E16.4: removal drops the device by its Raw Input handle (the
    /// same handle domain as RAWINPUTHEADER.Device): matcher state and cached
    /// preparsed data are freed, an active hold is released, a duplicate-id
    /// survivor requires a fresh all-up snapshot, and the displayed friendly
    /// name is cleared when the assigned device disappears.</summary>
    internal void HandleInputDeviceChange(IntPtr wParam, IntPtr lParam)
    {
        if (wParam.ToInt32() != GIDC_REMOVAL)
        {
            return;
        }

        Dispatch(Matcher.RemoveDevice(lParam));
        if (!_devices.TryGetValue(lParam, out HidDeviceRegistration? registration))
        {
            return;
        }

        _devices.Remove(lParam);
        string? removedId = registration.DeviceId;
        registration.ReleaseBuffer();
        if (removedId is not null)
        {
            DecrementIdCount(removedId);
            if (string.Equals(removedId, _settings.WheelCenterControllerDeviceId, StringComparison.Ordinal))
            {
                _settings.SetWheelCenterControllerDeviceName(removedId, null);
            }

            if (_deviceIdCounts.TryGetValue(removedId, out int remaining) && remaining == 1)
            {
                foreach (HidDeviceRegistration survivor in _devices.Values)
                {
                    if (string.Equals(survivor.DeviceId, removedId, StringComparison.Ordinal))
                    {
                        Dispatch(Matcher.ProcessError(survivor.Handle));
                    }
                }
            }
        }
    }

    private void ProcessRawInput(IntPtr lParam)
    {
        uint headerSize = (uint)Marshal.SizeOf<RawInputHeader>();
        uint size = 0;
        if (GetRawInputData(lParam, RID_INPUT, IntPtr.Zero, ref size, headerSize) == 0xFFFFFFFF
            || size == 0)
        {
            return;
        }

        IntPtr buffer = Marshal.AllocHGlobal((int)size);
        try
        {
            if (GetRawInputData(lParam, RID_INPUT, buffer, ref size, headerSize) == 0xFFFFFFFF)
            {
                return;
            }

            var header = Marshal.PtrToStructure<RawInputHeader>(buffer);
            if (header.Type != RIM_TYPEHID)
            {
                return;
            }

            int payloadOffset = checked((int)headerSize + Marshal.SizeOf<RawHidHeader>());
            if (size < (uint)payloadOffset)
            {
                Dispatch(Matcher.ProcessError(header.Device));
                return;
            }

            var rawHid = Marshal.PtrToStructure<RawHidHeader>(
                new IntPtr(buffer.ToInt64() + headerSize));
            long payloadLength = (long)rawHid.SizeHid * rawHid.Count;
            if (rawHid.SizeHid == 0 || rawHid.Count == 0
                || payloadLength > size - (uint)payloadOffset)
            {
                Dispatch(Matcher.ProcessError(header.Device));
                return;
            }

            HidDeviceRegistration registration = GetOrCreateRegistration(header.Device);
            if (!registration.Decoded)
            {
                // Unresolved identity or no buttons: nothing can be fed or
                // triggered from this device; a bundle of reports stays cheap.
                return;
            }

            for (uint reportIndex = 0; reportIndex < rawHid.Count; reportIndex++)
            {
                byte[] report = new byte[rawHid.SizeHid];
                Marshal.Copy(
                    new IntPtr(buffer.ToInt64() + payloadOffset + (long)reportIndex * rawHid.SizeHid),
                    report, 0, report.Length);
                if (!TryDecodeReport(registration, report, out HashSet<int> onButtons, out byte reportId))
                {
                    Dispatch(Matcher.ProcessError(header.Device));
                    return;
                }

                registration.DownButtons = RawHidButtonMap.MergeReportDownButtons(
                    registration.DownButtons, registration.ReportIdByIndex, onButtons, reportId);
                RawHidAction action = Matcher.ProcessSnapshot(
                    header.Device, registration.DeviceId, IsEligible(registration), registration.DownButtons);
                Dispatch(action);
                if (action.Kind == RawHidActionKind.FeedCapture)
                {
                    return;
                }
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private bool TryDecodeReport(
        HidDeviceRegistration registration, byte[] report,
        out HashSet<int> onButtons, out byte reportId)
    {
        onButtons = new HashSet<int>();
        reportId = 0;
        if (registration.DataList is null || registration.PreparsedBuffer == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            uint dataLength = (uint)registration.DataList.Length;
            int status = HidP_GetData(
                HidP_Input, registration.DataList, ref dataLength,
                registration.PreparsedBuffer, report, (uint)report.Length);
            if (status != HIDP_STATUS_SUCCESS || dataLength > registration.DataList.Length)
            {
                return false;
            }

            if (registration.HasReportId && report.Length > 0)
            {
                reportId = report[0];
            }

            for (int i = 0; i < dataLength; i++)
            {
                HidPData entry = registration.DataList[i];
                if (entry.RawValue != 0 && registration.ButtonDataIndices.Contains(entry.DataIndex))
                {
                    onButtons.Add(entry.DataIndex);
                }
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private void Dispatch(RawHidAction action)
    {
        switch (action.Kind)
        {
            case RawHidActionKind.FeedCapture:
                if (action.DeviceId is not null && action.Button is { } button
                    && _settings.TryFeedControllerCapture(
                        WheelCenterInputKind.HidGamepadButton, action.DeviceId, button))
                {
                    Sync();
                }

                break;
            case RawHidActionKind.BeginHold:
                try
                {
                    _onHoldBegin();
                }
                catch
                {
                    // The admitted path reports its own failures to the journal.
                }

                break;
            case RawHidActionKind.ReleaseHold:
                try
                {
                    _onHoldRelease();
                }
                catch
                {
                    // Releasing must never break input handling.
                }

                break;
        }
    }

    // ---- Device registration / identity (runs once per handle) ----

    private HidDeviceRegistration GetOrCreateRegistration(IntPtr handle)
    {
        if (_devices.TryGetValue(handle, out HidDeviceRegistration? existing))
        {
            return existing;
        }

        var registration = new HidDeviceRegistration(handle);
        _devices[handle] = registration;
        try
        {
            if (!TryQueryDeviceInfo(handle, out uint vendorId, out uint productId,
                    out ushort usagePage, out ushort usage))
            {
                return registration;
            }

            if (usagePage != GenericDesktopPage || (usage != UsageJoystick && usage != UsageGamepad))
            {
                return registration;
            }

            if (!TryQueryDeviceName(handle, out string? devicePath))
            {
                return registration;
            }

            if (!RawHidButtonMap.TryBuildDeviceId(vendorId, productId, usagePage, usage, devicePath, out string deviceId))
            {
                return registration;
            }

            registration.DeviceId = deviceId;
            registration.VendorId = vendorId;
            registration.ProductId = productId;
            registration.UsagePage = usagePage;
            registration.Usage = usage;
            registration.FriendlyName =
                TryGetFriendlyName(devicePath!) ?? $"VID_{vendorId:X4} PID_{productId:X4}";

            IncrementIdCount(registration);
            UpdateAssignedDeviceName();

            if (!TryLoadPreparsed(registration))
            {
                registration.ReleaseBuffer();
                return registration;
            }

            registration.Decoded = registration.ButtonDataIndices.Count > 0;
        }
        catch
        {
            // Fail closed: an unresolvable device is simply never decoded.
            registration.Decoded = false;
            registration.ReleaseBuffer();
        }

        return registration;
    }

    private bool IsEligible(HidDeviceRegistration registration) =>
        registration.Decoded
        && registration.DeviceId is not null
        && _deviceIdCounts.TryGetValue(registration.DeviceId, out int count)
        && count == 1;

    private void IncrementIdCount(HidDeviceRegistration registration)
    {
        string id = registration.DeviceId!;
        _deviceIdCounts.TryGetValue(id, out int count);
        count++;
        _deviceIdCounts[id] = count;
        if (count == 2)
        {
            // Ambiguous identity: neither twin may feed capture or trigger.
            foreach (HidDeviceRegistration twin in _devices.Values)
            {
                if (string.Equals(twin.DeviceId, id, StringComparison.Ordinal))
                {
                    Dispatch(Matcher.ProcessError(twin.Handle));
                }
            }
        }
    }

    private void DecrementIdCount(string deviceId)
    {
        if (_deviceIdCounts.TryGetValue(deviceId, out int count))
        {
            if (count <= 1)
            {
                _deviceIdCounts.Remove(deviceId);
            }
            else
            {
                _deviceIdCounts[deviceId] = count - 1;
            }
        }
    }

    private void ClearRegistrations()
    {
        foreach (HidDeviceRegistration registration in _devices.Values)
        {
            registration.ReleaseBuffer();
        }

        _devices.Clear();
        _deviceIdCounts.Clear();
    }

    private bool TryLoadPreparsed(HidDeviceRegistration registration)
    {
        uint size = 0;
        if (GetRawInputDeviceInfoW(registration.Handle, RIDI_PREPARSEDDATA, IntPtr.Zero, ref size) == 0xFFFFFFFF
            || size == 0 || size > 1 << 20)
        {
            return false;
        }

        IntPtr buffer = Marshal.AllocHGlobal((int)size);
        uint copied = GetRawInputDeviceInfoW(registration.Handle, RIDI_PREPARSEDDATA, buffer, ref size);
        if (copied == 0xFFFFFFFF)
        {
            Marshal.FreeHGlobal(buffer);
            return false;
        }

        registration.PreparsedBuffer = buffer;
        int capsStatus = HidP_GetCaps(buffer, out HidPCaps caps);
        if (capsStatus != HIDP_STATUS_SUCCESS)
        {
            return false;
        }

        if (caps.UsagePage != GenericDesktopPage
            || (caps.Usage != UsageJoystick && caps.Usage != UsageGamepad))
        {
            return false;
        }

        if (caps.NumberInputButtonCaps == 0)
        {
            // Valid joystick/gamepad collection without buttons (axes only).
            return true;
        }

        if (caps.NumberInputButtonCaps > 4096)
        {
            return false;
        }

        var buttonCaps = new HidPButtonCaps[caps.NumberInputButtonCaps];
        ushort buttonCount = caps.NumberInputButtonCaps;
        int buttonStatus = HidP_GetButtonCaps(HidP_Input, buttonCaps, ref buttonCount, buffer);
        if (buttonStatus != HIDP_STATUS_SUCCESS)
        {
            return false;
        }

        var infos = new List<HidButtonCapInfo>(buttonCount);
        var reportIdByIndex = new Dictionary<int, byte>();
        for (int i = 0; i < buttonCount; i++)
        {
            HidPButtonCaps cap = buttonCaps[i];
            infos.Add(new HidButtonCapInfo(
                cap.UsagePage, cap.IsRange != 0, cap.DataIndexMin, cap.DataIndexMax, cap.ReportID));
        }

        registration.ButtonDataIndices = RawHidButtonMap.ExpandButtonDataIndices(infos);
        foreach (HidButtonCapInfo info in infos)
        {
            if (info.UsagePage != RawHidButtonMap.ButtonUsagePage)
            {
                continue;
            }

            registration.HasReportId |= info.ReportId != 0;
            if (info.IsRange)
            {
                for (int index = info.DataIndexMin; index <= info.DataIndexMax; index++)
                {
                    reportIdByIndex.TryAdd(index, info.ReportId);
                }
            }
            else
            {
                reportIdByIndex.TryAdd(info.DataIndexMin, info.ReportId);
            }
        }

        registration.ReportIdByIndex = reportIdByIndex;
        if (registration.ButtonDataIndices.Count == 0)
        {
            return true;
        }

        if (caps.NumberInputDataIndices == 0 || caps.NumberInputDataIndices > 8192)
        {
            return false;
        }

        registration.DataList = new HidPData[caps.NumberInputDataIndices];
        return true;
    }

    private static bool TryQueryDeviceInfo(
        IntPtr handle, out uint vendorId, out uint productId, out ushort usagePage, out ushort usage)
    {
        vendorId = 0;
        productId = 0;
        usagePage = 0;
        usage = 0;
        var info = new RidDeviceInfo { CbSize = (uint)Marshal.SizeOf<RidDeviceInfo>() };
        int size = Marshal.SizeOf<RidDeviceInfo>();
        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(info, buffer, false);
            uint pSize = (uint)size;
            if (GetRawInputDeviceInfoW(handle, RIDI_DEVICEINFO, buffer, ref pSize) == 0xFFFFFFFF
                || pSize < (uint)size)
            {
                return false;
            }

            info = Marshal.PtrToStructure<RidDeviceInfo>(buffer);
            if (info.Type != RIM_TYPEHID)
            {
                return false;
            }

            vendorId = info.VendorId;
            productId = info.ProductId;
            usagePage = info.UsagePage;
            usage = info.Usage;
            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static bool TryQueryDeviceName(IntPtr handle, out string? deviceName)
    {
        deviceName = null;
        uint chars = 0;
        // For RIDI_DEVICENAME pcbSize counts characters, not bytes.
        if (GetRawInputDeviceInfoW(handle, RIDI_DEVICENAME, IntPtr.Zero, ref chars) == 0xFFFFFFFF
            || chars == 0 || chars > 4096)
        {
            return false;
        }

        IntPtr buffer = Marshal.AllocHGlobal((int)chars * 2 + 2);
        try
        {
            uint pSize = chars;
            if (GetRawInputDeviceInfoW(handle, RIDI_DEVICENAME, buffer, ref pSize) == 0xFFFFFFFF)
            {
                return false;
            }

            deviceName = Marshal.PtrToStringUni(buffer);
            return !string.IsNullOrWhiteSpace(deviceName);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>Best-effort friendly name via SetupAPI (display only; any
    /// failure falls back to VID/PID). Never opens the HID device itself.</summary>
    private static string? TryGetFriendlyName(string devicePath)
    {
        IntPtr deviceList = IntPtr.Zero;
        try
        {
            Guid interfaceGuid = HidInterfaceGuid;
            deviceList = SetupDiGetClassDevsW(ref interfaceGuid, null, IntPtr.Zero,
                DigcfPresent | DigcfDeviceInterface);
            if (deviceList == IntPtr.Zero || deviceList == InvalidHandleValue)
            {
                return null;
            }

            for (uint index = 0; ; index++)
            {
                var interfaceData = new SpDeviceInterfaceData
                {
                    CbSize = (uint)Marshal.SizeOf<SpDeviceInterfaceData>(),
                };
                if (!SetupDiEnumDeviceInterfaces(deviceList, 0, ref interfaceGuid, index, ref interfaceData))
                {
                    break;
                }

                (string? interfacePath, SpDevInfoData? devInfoData) =
                    TryGetInterfacePath(deviceList, ref interfaceData);
                if (interfacePath is null || devInfoData is null
                    || !string.Equals(interfacePath.TrimEnd('\0'), devicePath, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                SpDevInfoData devInfo = devInfoData.Value;
                // E16.4-Fix2 priority: explicit friendly name, then the
                // bus-reported product description (parent node first), then
                // the generic device description. The caller falls back to
                // VID/PID when every source is unavailable.
                string? friendly = PickDisplayName(
                    TryGetRegistryProperty(deviceList, ref devInfo, SpdrpFriendlyName),
                    TryGetBusReportedDeviceDesc(devInfo.DevInst),
                    TryGetRegistryProperty(deviceList, ref devInfo, SpdrpDevicedesc));
                if (!string.IsNullOrWhiteSpace(friendly))
                {
                    return friendly;
                }
            }

            return null;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (deviceList != IntPtr.Zero && deviceList != InvalidHandleValue)
            {
                SetupDiDestroyDeviceInfoList(deviceList);
            }
        }
    }

    private static (string? Path, SpDevInfoData? DevInfoData) TryGetInterfacePath(
        IntPtr deviceList, ref SpDeviceInterfaceData interfaceData)
    {
        uint required = 0;
        SetupDiGetDeviceInterfaceDetailW(deviceList, ref interfaceData, IntPtr.Zero, 0, out required, IntPtr.Zero);
        if (required == 0)
        {
            return (null, null);
        }

        IntPtr detail = Marshal.AllocHGlobal((int)required);
        try
        {
            // SP_DEVICE_INTERFACE_DETAIL_DATAW header is 8 bytes on this
            // platform (cbSize + padding); DevicePath starts right after cbSize.
            Marshal.WriteInt32(detail, 0, 8);
            var devInfoData = new SpDevInfoData
            {
                CbSize = (uint)Marshal.SizeOf<SpDevInfoData>(),
            };
            if (!SetupDiGetDeviceInterfaceDetailWithDevInfoW(
                    deviceList, ref interfaceData, detail, required, out _, ref devInfoData))
            {
                return (null, null);
            }

            return (Marshal.PtrToStringUni(new IntPtr(detail.ToInt64() + 4)), devInfoData);
        }
        finally
        {
            Marshal.FreeHGlobal(detail);
        }
    }

    /// <summary>E16.4-Fix2: first non-blank candidate wins (trimmed). Pure
    /// selection seam so the name-source priority is unit-testable.</summary>
    internal static string? PickDisplayName(params string?[] candidates)
    {
        foreach (string? candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                return candidate.Trim();
            }
        }

        return null;
    }

    private static string? TryGetRegistryProperty(
        IntPtr deviceList, ref SpDevInfoData devInfoData, uint property)
    {
        // Real-buffer query with one growth retry: a NULL+0 size probe is not
        // reliable for this API (fails instead of reporting the size).
        uint capacity = 4096;
        IntPtr buffer = Marshal.AllocHGlobal((int)capacity);
        try
        {
            uint required = 0;
            bool ok = SetupDiGetDeviceRegistryPropertyW(
                deviceList, ref devInfoData, property, out _,
                buffer, capacity, out required, IntPtr.Zero);
            if (!ok && Marshal.GetLastWin32Error() == ErrorInsufficientBuffer && required > capacity)
            {
                Marshal.FreeHGlobal(buffer);
                buffer = Marshal.AllocHGlobal((int)required);
                capacity = required;
                ok = SetupDiGetDeviceRegistryPropertyW(
                    deviceList, ref devInfoData, property, out _,
                    buffer, capacity, out required, IntPtr.Zero);
            }

            if (!ok)
            {
                return null;
            }

            return Marshal.PtrToStringUni(buffer);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>E16.4-Fix2: bus-reported product description, parent node
    /// first (USB HID product strings live there), then the device itself.
    /// Best-effort: any CM failure yields null.</summary>
    private static string? TryGetBusReportedDeviceDesc(uint devNode)
    {
        if (CM_Get_Parent(out uint parent, devNode, 0) == 0)
        {
            string? parentName = TryGetCmStringProperty(parent);
            if (!string.IsNullOrWhiteSpace(parentName))
            {
                return parentName;
            }
        }

        return TryGetCmStringProperty(devNode);
    }

    private static string? TryGetCmStringProperty(uint devNode)
    {
        var key = new DevpropKey
        {
            FmtId = BusReportedDeviceDescFmtId,
            Pid = BusReportedDeviceDescPid,
        };
        uint size = 0;
        uint type = 0;
        // Size query: CONFIGRET reports CR_BUFFER_SMALL and sets the size.
        CM_Get_DevNode_PropertyW(devNode, ref key, out type, IntPtr.Zero, ref size, 0);
        if (size == 0 || size > 65536)
        {
            return null;
        }

        IntPtr buffer = Marshal.AllocHGlobal((int)size);
        try
        {
            uint bufferSize = size;
            int result = CM_Get_DevNode_PropertyW(
                devNode, ref key, out type, buffer, ref bufferSize, 0);
            if (result != 0 || type != DevpropTypeString)
            {
                return null;
            }

            return Marshal.PtrToStringUni(buffer);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private sealed class HidDeviceRegistration(IntPtr handle)
    {
        public IntPtr Handle { get; } = handle;
        public string? DeviceId { get; set; }
        public string? FriendlyName { get; set; }
        public uint VendorId { get; set; }
        public uint ProductId { get; set; }
        public ushort UsagePage { get; set; }
        public ushort Usage { get; set; }
        public IntPtr PreparsedBuffer { get; set; }
        public HashSet<int> ButtonDataIndices { get; set; } = new();
        public Dictionary<int, byte> ReportIdByIndex { get; set; } = new();
        public HashSet<int> DownButtons { get; set; } = new();
        public HidPData[]? DataList { get; set; }
        public bool HasReportId { get; set; }
        public bool Decoded { get; set; }

        public void ReleaseBuffer()
        {
            if (PreparsedBuffer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(PreparsedBuffer);
                PreparsedBuffer = IntPtr.Zero;
            }

            DataList = null;
            Decoded = false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawInputDevice
    {
        public ushort UsagePage;
        public ushort Usage;
        public uint Flags;
        public IntPtr Target;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawInputHeader
    {
        public uint Type;
        public uint Size;
        public IntPtr Device;
        public IntPtr WParam;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawHidHeader
    {
        public uint SizeHid;
        public uint Count;
    }

    // RID_DEVICE_INFO is 32 bytes: header (8) + the largest union member
    // (keyboard, 24). The HID member occupies the first 16 bytes of the
    // union; the trailing reserved words pad the buffer to the size
    // GetRawInputDeviceInfo requires (a 24-byte buffer fails with
    // ERROR_INSUFFICIENT_BUFFER — verified on real hardware, E16.4-Fix1).
    [StructLayout(LayoutKind.Sequential)]
    private struct RidDeviceInfo
    {
        public uint CbSize;
        public uint Type;
        public uint VendorId;
        public uint ProductId;
        public uint VersionNumber;
        public ushort UsagePage;
        public ushort Usage;
        public uint Reserved0;
        public uint Reserved1;
    }

    /// <summary>Size of the RID_DEVICE_INFO buffer handed to
    /// GetRawInputDeviceInfo (regression seam for E16.4-Fix1).</summary>
    internal static int RidDeviceInfoSize => Marshal.SizeOf<RidDeviceInfo>();

    [StructLayout(LayoutKind.Sequential)]
    private struct HidPCaps
    {
        public ushort Usage;
        public ushort UsagePage;
        public ushort InputReportByteLength;
        public ushort OutputReportByteLength;
        public ushort FeatureReportByteLength;
        public ushort Reserved0;
        public ushort Reserved1;
        public ushort Reserved2;
        public ushort Reserved3;
        public ushort Reserved4;
        public ushort Reserved5;
        public ushort Reserved6;
        public ushort Reserved7;
        public ushort Reserved8;
        public ushort Reserved9;
        public ushort Reserved10;
        public ushort Reserved11;
        public ushort Reserved12;
        public ushort Reserved13;
        public ushort Reserved14;
        public ushort Reserved15;
        public ushort Reserved16;
        public ushort NumberLinkCollectionNodes;
        public ushort NumberInputButtonCaps;
        public ushort NumberInputValueCaps;
        public ushort NumberInputDataIndices;
        public ushort NumberOutputButtonCaps;
        public ushort NumberOutputValueCaps;
        public ushort NumberOutputDataIndices;
        public ushort NumberFeatureButtonCaps;
        public ushort NumberFeatureValueCaps;
        public ushort NumberFeatureDataIndices;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HidPButtonCaps
    {
        public ushort UsagePage;
        public byte ReportID;
        public byte IsAlias;
        public ushort BitField;
        public ushort LinkCollection;
        public ushort LinkUsage;
        public ushort LinkUsagePage;
        public byte IsRange;
        public byte IsStringRange;
        public byte IsDesignatorRange;
        public byte IsAbsolute;
        public uint Reserved0;
        public uint Reserved1;
        public uint Reserved2;
        public uint Reserved3;
        public uint Reserved4;
        public uint Reserved5;
        public uint Reserved6;
        public uint Reserved7;
        public uint Reserved8;
        public uint Reserved9;
        // Union (16 bytes): Range fields; a NotRange cap keeps its single
        // Usage/DataIndex at the UsageMin/DataIndexMin offsets.
        public ushort UsageMin;
        public ushort UsageMax;
        public ushort StringMin;
        public ushort StringMax;
        public ushort DesignatorMin;
        public ushort DesignatorMax;
        public ushort DataIndexMin;
        public ushort DataIndexMax;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HidPData
    {
        public ushort DataIndex;
        public ushort Reserved;
        public uint RawValue;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SpDeviceInterfaceData
    {
        public uint CbSize;
        public Guid InterfaceClassGuid;
        public uint Flags;
        public UIntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SpDevInfoData
    {
        public uint CbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public UIntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DevpropKey
    {
        public Guid FmtId;
        public uint Pid;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterRawInputDevices(RawInputDevice[] devices, uint count, uint size);

    [DllImport("user32.dll")]
    private static extern uint GetRawInputData(
        IntPtr rawInput, uint mode, IntPtr data, ref uint size, uint headerSize);

    [DllImport("user32.dll", EntryPoint = "GetRawInputDeviceInfoW", SetLastError = true)]
    private static extern uint GetRawInputDeviceInfoW(
        IntPtr device, uint command, IntPtr data, ref uint size);

    [DllImport("hid.dll")]
    private static extern int HidP_GetCaps(IntPtr preparsedData, out HidPCaps capabilities);

    [DllImport("hid.dll")]
    private static extern int HidP_GetButtonCaps(
        int reportType, [In, Out] HidPButtonCaps[] buttonCaps,
        ref ushort buttonCapsLength, IntPtr preparsedData);

    [DllImport("hid.dll")]
    private static extern int HidP_GetData(
        int reportType, [In, Out] HidPData[] dataList, ref uint dataLength,
        IntPtr preparsedData, byte[] report, uint reportLength);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevsW(
        ref Guid classGuid, string? enumerator, IntPtr hwndParent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiEnumDeviceInterfaces(
        IntPtr deviceInfoSet, uint memberIndex, ref Guid interfaceClassGuid,
        uint flags, ref SpDeviceInterfaceData deviceInterfaceData);

    [DllImport("setupapi.dll", EntryPoint = "SetupDiGetDeviceInterfaceDetailW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDeviceInterfaceDetailW(
        IntPtr deviceInfoSet, ref SpDeviceInterfaceData deviceInterfaceData,
        IntPtr deviceInterfaceDetailData, uint deviceInterfaceDetailDataSize,
        out uint requiredSize, IntPtr deviceInfoData);

    [DllImport("setupapi.dll", EntryPoint = "SetupDiGetDeviceInterfaceDetailW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDeviceInterfaceDetailWithDevInfoW(
        IntPtr deviceInfoSet, ref SpDeviceInterfaceData deviceInterfaceData,
        IntPtr deviceInterfaceDetailData, uint deviceInterfaceDetailDataSize,
        out uint requiredSize, ref SpDevInfoData deviceInfoData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDeviceRegistryPropertyW(
        IntPtr deviceInfoSet, ref SpDevInfoData deviceInfoData,
        uint property, out uint propertyRegDataType,
        IntPtr propertyBuffer, uint propertyBufferSize,
        out uint requiredSize, IntPtr reserved);

    [DllImport("cfgmgr32.dll")]
    private static extern int CM_Get_Parent(
        out uint parentDevNode, uint devNode, uint flags);

    [DllImport("cfgmgr32.dll", EntryPoint = "CM_Get_DevNode_PropertyW")]
    private static extern int CM_Get_DevNode_PropertyW(
        uint devNode, ref DevpropKey propertyKey, out uint propertyType,
        IntPtr propertyBuffer, ref uint propertyBufferSize, uint flags);
}
