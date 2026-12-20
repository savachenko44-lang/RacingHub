using System.Runtime.InteropServices;
using System.Windows.Interop;
using RacingHub.App.Settings;
using RacingHub.App.ViewModels;

namespace RacingHub.App.Input;

/// <summary>One physical key transition as reported by Raw Input.</summary>
public readonly record struct RawKeyEvent(ushort VirtualKey, ushort Flags, ushort MakeCode, IntPtr Device, bool IsDown);

public enum RawKeyActionKind
{
    None,
    FeedCapture,
    CancelCapture,
    TriggerCenter,
}

/// <summary>Matcher decision. Modifiers/Key are set only for FeedCapture.</summary>
public readonly record struct RawKeyAction(RawKeyActionKind Kind, IReadOnlyList<string>? Modifiers, string? Key)
{
    public static RawKeyAction None => new(RawKeyActionKind.None, null, null);
}

/// <summary>
/// Pure E16.3 key-combination state machine (no OS calls, fed directly by tests).
/// E16.3-fix: held keys are tracked per Raw Input device handle, so interleaved
/// keyboards cannot steal each other's fronts or lose logically held modifiers;
/// seeding (which has no device attribution) uses a dedicated unknown-device
/// bucket whose entries migrate to the real device on their next transition.
/// Collapses physical keys to the logical Ctrl/Alt/Shift tokens of
/// <see cref="WheelCenterAssignments"/>, fires exactly once per physical press
/// on a device (front only), and routes by capture context: keyboard capture
/// feeds the assignment, any other capture mode suppresses centering entirely,
/// otherwise an exact assigned-combination match triggers. Esc during capture
/// cancels it when the sink is registered (assignment or keyboard capture);
/// controller-only capture without a keyboard assignment is cancelled locally
/// by the Settings page (E16.3-fix decision, see checklist item 6).
/// </summary>
public sealed class WheelKeyMatcher
{
    private const ushort VK_SHIFT = 0x10;
    private const ushort VK_CONTROL = 0x11;
    private const ushort VK_MENU = 0x12;
    private const ushort VK_ESCAPE = 0x1B;
    private const ushort VK_LSHIFT = 0xA0;
    private const ushort VK_RSHIFT = 0xA1;
    private const ushort VK_LCONTROL = 0xA2;
    private const ushort VK_RCONTROL = 0xA3;
    private const ushort VK_LMENU = 0xA4;
    private const ushort VK_RMENU = 0xA5;

    // Right Shift scan code (no E0 prefix): generic VK_SHIFT with this make
    // code is the right Shift; E0 must not be relied on for Shift.
    private const ushort MAKECODE_RSHIFT = 0x36;

    private const ushort RI_KEY_E0 = 0x0002;
    private const ushort RI_KEY_E1 = 0x0004;

    private static readonly string[] ModifierOrder = ["Ctrl", "Alt", "Shift"];
    private static readonly IntPtr SeedDevice = IntPtr.Zero;

    private readonly Dictionary<IntPtr, HashSet<ushort>> _downByDevice = new();

    // Resolved VKs whose current press arrived as a generic
    // VK_CONTROL/VK_MENU/VK_SHIFT event WITHOUT a scan code on that device
    // (synthetic/virtual drivers; observed MakeCode==0). Needed to recognize
    // the AltGr-synthesis shape after L/R resolution. E16.3-fix4: a generic
    // VKey WITH a scan code is the normal shape of real hardware modifier
    // events (VKey carries legacy codes; side is in MakeCode+E0) and is not
    // treated as synthetic — scan-code presence is only this discriminator,
    // not proof of physical origin. Seeding never stores unresolved generics.
    private readonly Dictionary<IntPtr, HashSet<ushort>> _downFromGenericByDevice = new();

    private (IntPtr Device, ushort Vk)? _latched;
    private bool _frontsSuspended;

    public WheelCenterCaptureKind CaptureKind { get; set; }

    public WheelCenterKeyboardCombo? Assignment { get; set; }

    /// <summary>Replaces the pressed state with the physically observed snapshot
    /// (used on (re)registration so keys already held cannot produce a false
    /// front from their next autorepeat). E16.3-fix2: an indeterminate generic
    /// modifier entry is never guessed into a left/right side and never stored
    /// (it could never be removed by the specific keyup hardware sends, which
    /// left a ghost modifier); instead fronts suspend fail-closed until a
    /// confirmed release of everything tracked. The latch survives only while
    /// its key is still physically down.</summary>
    public void SeedPressed(IEnumerable<ushort> physicallyDown)
    {
        _downByDevice.Clear();
        _downFromGenericByDevice.Clear();
        HashSet<ushort> set = SetFor(_downByDevice, SeedDevice);
        bool uncertain = false;
        foreach (ushort vk in physicallyDown)
        {
            if (vk is VK_CONTROL or VK_MENU or VK_SHIFT)
            {
                uncertain = true;
                continue;
            }

            set.Add(vk);
        }

        if (_latched is { } latch && !UnionContains(latch.Vk))
        {
            _latched = null;
        }

        if (uncertain)
        {
            _frontsSuspended = true;
        }
        else if (UnionIsEmpty())
        {
            _frontsSuspended = false;
        }
    }

    /// <summary>Fail-closed after a device change (E16.3-fix): frontend actions
    /// stay suppressed until every tracked key has been released, without
    /// forgetting which device holds what. Esc-cancel remains available.
    /// With force (indeterminate generic state at seeding) the suspension is
    /// latched even when nothing is tracked yet.</summary>
    public void SuspendFrontsUntilAllReleased(bool force = false)
    {
        if (force || !UnionIsEmpty())
        {
            _frontsSuspended = true;
        }
    }

    /// <summary>Devices with currently tracked held keys (seed bucket excluded).</summary>
    public IReadOnlyList<IntPtr> TrackedDevices() =>
        _downByDevice
            .Where(pair => pair.Key != SeedDevice && pair.Value.Count > 0)
            .Select(pair => pair.Key)
            .ToList();

    /// <summary>True while unattributed seed state exists (keys seeded from a
    /// physical snapshot that no real device event has migrated yet).</summary>
    public bool HasSeedEntries =>
        _downByDevice.TryGetValue(SeedDevice, out HashSet<ushort>? seed) && seed.Count > 0;

    /// <summary>Read-only check for a tracked device bucket, used before
    /// RemoveDevice to ignore unrelated Raw Input devices without mutation.</summary>
    public bool TracksDevice(IntPtr device)
        => _downByDevice.ContainsKey(device) || _downFromGenericByDevice.ContainsKey(device);

    /// <summary>E16.3-fix2: forgets one disconnected device's state by its Raw
    /// Input handle. Remaining devices keep their state; fronts stay suspended
    /// while anything remains held, and clear once everything is released.
    /// Returns true when the device had tracked state.</summary>
    public bool RemoveDevice(IntPtr device)
    {
        bool removed = _downByDevice.Remove(device);
        _downFromGenericByDevice.Remove(device);
        if (_latched is { } latch && latch.Device == device)
        {
            _latched = null;
        }

        if (UnionIsEmpty())
        {
            _frontsSuspended = false;
        }

        return removed;
    }

    public RawKeyAction Process(RawKeyEvent e)
    {
        // E1-prefixed sequences are Pause/Break make-code constructs; Pause is
        // not a supported main key, so the whole event is ignored.
        if ((e.Flags & RI_KEY_E1) != 0)
        {
            return RawKeyAction.None;
        }

        ushort vk = ResolvePhysicalKey(e.VirtualKey, e.Flags, e.MakeCode);
        IntPtr device = e.Device;
        HashSet<ushort> set = SetFor(_downByDevice, device);
        HashSet<ushort> genericSet = SetFor(_downFromGenericByDevice, device);

        if (!e.IsDown)
        {
            set.Remove(vk);
            genericSet.Remove(vk);
            if (e.VirtualKey is VK_CONTROL or VK_MENU or VK_SHIFT)
            {
                set.Remove(e.VirtualKey);
                genericSet.Remove(e.VirtualKey);
            }

            if (device != SeedDevice)
            {
                HashSet<ushort>? seedSet = GetSet(_downByDevice, SeedDevice);
                HashSet<ushort>? seedGeneric = GetSet(_downFromGenericByDevice, SeedDevice);
                seedSet?.Remove(vk);
                seedGeneric?.Remove(vk);
                if (e.VirtualKey is VK_CONTROL or VK_MENU or VK_SHIFT)
                {
                    seedSet?.Remove(e.VirtualKey);
                    seedGeneric?.Remove(e.VirtualKey);
                }
            }

            if (_latched is { } latch && latch.Vk == vk
                && (latch.Device == device || latch.Device == SeedDevice))
            {
                _latched = null;
            }

            if (UnionIsEmpty())
            {
                _frontsSuspended = false;
            }

            return RawKeyAction.None;
        }

        // Autorepeat on the same device, or a seeded-held key repeating on its
        // real device (entry migrates out of the seed bucket): no new front.
        // This check precedes the Esc branch so an Esc held since before the
        // capture started cannot autorepeat-cancel the capture (E16.3-fix).
        if (set.Contains(vk)
            || (_latched is { } held && held.Vk == vk && held.Device == device))
        {
            return RawKeyAction.None;
        }

        if (device != SeedDevice
            && GetSet(_downByDevice, SeedDevice) is { } seedAll
            && seedAll.Contains(vk))
        {
            seedAll.Remove(vk);
            GetSet(_downFromGenericByDevice, SeedDevice)?.Remove(vk);
            set.Add(vk);
            if ((e.VirtualKey is VK_CONTROL or VK_MENU or VK_SHIFT) && e.MakeCode == 0)
            {
                genericSet.Add(vk);
            }

            return RawKeyAction.None;
        }

        set.Add(vk);
        if ((e.VirtualKey is VK_CONTROL or VK_MENU or VK_SHIFT) && e.MakeCode == 0)
        {
            genericSet.Add(vk);
        }

        if (CaptureKind != WheelCenterCaptureKind.None && vk == VK_ESCAPE)
        {
            _latched = (device, vk);
            return new RawKeyAction(RawKeyActionKind.CancelCapture, null, null);
        }

        if (WheelCenterAssignments.IsModifierVirtualKey(vk))
        {
            return RawKeyAction.None;
        }

        if (!WheelCenterAssignments.TryGetKeyToken(vk, out string keyToken))
        {
            return RawKeyAction.None;
        }

        if (_frontsSuspended)
        {
            _latched = (device, vk);
            return RawKeyAction.None;
        }

        IReadOnlyList<string> modifiers = LogicalModifiers();
        if (IsGenericPairSuspect())
        {
            // AltGr-synthesis shape: Ctrl and Alt both present only through
            // scan-code-less generic events (E16.3-fix4: genuine hardware
            // modifier events also carry generic legacy VKey codes, but WITH
            // scan codes, and are never blocked; a specific Shift does NOT
            // confirm the pair). Right Alt alone still counts.
            _latched = (device, vk);
            return RawKeyAction.None;
        }

        if (CaptureKind == WheelCenterCaptureKind.Keyboard)
        {
            if (modifiers.Count == 0)
            {
                return RawKeyAction.None;
            }

            _latched = (device, vk);
            return new RawKeyAction(RawKeyActionKind.FeedCapture, modifiers, keyToken);
        }

        if (CaptureKind == WheelCenterCaptureKind.Controller)
        {
            // No centering during any assignment mode (owner decision E16.3).
            return RawKeyAction.None;
        }

        if (Assignment is { } assigned
            && modifiers.SequenceEqual(assigned.Modifiers)
            && string.Equals(keyToken, assigned.Key, StringComparison.Ordinal))
        {
            _latched = (device, vk);
            return new RawKeyAction(RawKeyActionKind.TriggerCenter, null, null);
        }

        return RawKeyAction.None;
    }

    /// <summary>Resolves generic modifier VKs to left/right. Ctrl/Alt use the
    /// E0 flag (extended = right side); Shift must not rely on E0, so the
    /// right Shift scan code (0x36) decides instead. Specific VKs pass through.</summary>
    private static ushort ResolvePhysicalKey(ushort vKey, ushort flags, ushort makeCode) => vKey switch
    {
        VK_CONTROL => (flags & RI_KEY_E0) != 0 ? VK_RCONTROL : VK_LCONTROL,
        VK_MENU => (flags & RI_KEY_E0) != 0 ? VK_RMENU : VK_LMENU,
        VK_SHIFT => makeCode == MAKECODE_RSHIFT ? VK_RSHIFT : VK_LSHIFT,
        _ => vKey,
    };

    private IReadOnlyList<string> LogicalModifiers()
    {
        var present = new HashSet<string>(StringComparer.Ordinal);
        foreach (HashSet<ushort> set in _downByDevice.Values)
        {
            foreach (ushort vk in set)
            {
                if (WheelCenterAssignments.TryGetModifierToken(vk, out string token))
                {
                    present.Add(token);
                }
            }
        }

        return ModifierOrder.Where(present.Contains).ToList();
    }

    private bool IsGenericPairSuspect()
    {
        bool genericCtrl = false;
        bool genericAlt = false;
        bool specificCtrl = false;
        bool specificAlt = false;
        foreach ((IntPtr device, HashSet<ushort> set) in _downByDevice)
        {
            HashSet<ushort>? genericSet = GetSet(_downFromGenericByDevice, device);
            foreach (ushort vk in set)
            {
                if (!WheelCenterAssignments.TryGetModifierToken(vk, out string token)
                    || (token != "Ctrl" && token != "Alt"))
                {
                    continue;
                }

                bool genericOrigin = genericSet?.Contains(vk) == true;
                if (token == "Ctrl")
                {
                    genericCtrl |= genericOrigin;
                    specificCtrl |= !genericOrigin;
                }
                else
                {
                    genericAlt |= genericOrigin;
                    specificAlt |= !genericOrigin;
                }
            }
        }

        return genericCtrl && genericAlt && !specificCtrl && !specificAlt;
    }

    private bool UnionContains(ushort vk)
    {
        foreach (HashSet<ushort> set in _downByDevice.Values)
        {
            if (set.Contains(vk))
            {
                return true;
            }
        }

        return false;
    }

    private bool UnionIsEmpty()
    {
        foreach (HashSet<ushort> set in _downByDevice.Values)
        {
            if (set.Count > 0)
            {
                return false;
            }
        }

        return true;
    }

    private static HashSet<ushort> SetFor(Dictionary<IntPtr, HashSet<ushort>> map, IntPtr device)
    {
        if (!map.TryGetValue(device, out HashSet<ushort>? set))
        {
            set = new HashSet<ushort>();
            map[device] = set;
        }

        return set;
    }

    private static HashSet<ushort>? GetSet(Dictionary<IntPtr, HashSet<ushort>> map, IntPtr device) =>
        map.TryGetValue(device, out HashSet<ushort>? set) ? set : null;
}

/// <summary>
/// E16.3 Raw Input keyboard sink on the existing main-window HWND.
/// Registers the keyboard device with RIDEV_INPUTSINK only while a keyboard
/// assignment exists or keyboard capture is active, never suppresses input
/// (the hook always leaves the message unhandled for DefWindowProc), feeds
/// capture through the existing E16.2 seam and triggers centering through the
/// existing E16.1 admitted path. No keystrokes are logged anywhere.
/// Controller-only capture without a keyboard assignment is intentionally not
/// registered here; its Esc cancel is the Settings page's local handler.
/// </summary>
public sealed class RawKeyboardService : IDisposable
{
    private const int WM_INPUT = 0x00FF;
    private const int WM_INPUT_DEVICE_CHANGE = 0x00FE;
    private const int GIDC_REMOVAL = 2;

    private const uint RID_INPUT = 0x10000003;
    private const uint RIM_TYPEKEYBOARD = 1;

    private const uint RIDEV_REMOVE = 0x00000001;
    private const uint RIDEV_DEVNOTIFY = 0x00002000;
    private const uint RIDEV_INPUTSINK = 0x00000100;
    private const uint RIDI_DEVICEINFO = 0x2000000B;

    private const ushort RI_KEY_BREAK = 0x0001;

    private readonly IntPtr _hwnd;
    private readonly SettingsViewModel _settings;
    private readonly Action _onCenterRequested;
    private readonly Action<string>? _onRegistrationFailed;
    private readonly Func<bool, bool>? _registerOverride;
    private readonly Func<IEnumerable<ushort>>? _seedOverride;
    private readonly Func<IntPtr, bool>? _keyboardDeviceOverride;

    private HwndSource? _source;
    private bool _registered;
    private bool _disposed;

    public RawKeyboardService(
        IntPtr hwnd,
        SettingsViewModel settings,
        Action onCenterRequested,
        Action<string>? onRegistrationFailed = null)
        : this(hwnd, settings, onCenterRequested, onRegistrationFailed, null, null, null)
    {
    }

    internal RawKeyboardService(
        IntPtr hwnd,
        SettingsViewModel settings,
        Action onCenterRequested,
        Action<string>? onRegistrationFailed,
        Func<bool, bool>? registerOverride,
        Func<IEnumerable<ushort>>? seedOverride,
        Func<IntPtr, bool>? keyboardDeviceOverride = null)
    {
        _hwnd = hwnd;
        _settings = settings;
        _onCenterRequested = onCenterRequested;
        _onRegistrationFailed = onRegistrationFailed;
        _registerOverride = registerOverride;
        _seedOverride = seedOverride;
        _keyboardDeviceOverride = keyboardDeviceOverride;
    }

    public WheelKeyMatcher Matcher { get; } = new();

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

    /// <summary>Reconciles registration with the current assignment/capture
    /// state and reseeds the held-key set from the physical keyboard state.
    /// Idempotent; safe to call on every relevant settings change.</summary>
    public void Sync()
    {
        if (_disposed)
        {
            return;
        }

        RefreshContext();
        bool need = _settings.HasKeyboardAssignment || _settings.IsCapturingKeyboard;
        if (need)
        {
            if (!_registered && RegisterDevices())
            {
                _registered = true;
            }

            if (_registered)
            {
                SeedPressedKeys();
            }
        }
        else if (_registered)
        {
            UnregisterDevices();
            _registered = false;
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
    }

    private void RefreshContext()
    {
        Matcher.CaptureKind = _settings.WheelCenterCaptureKind;
        Matcher.Assignment = WheelCenterAssignments.TryParseKeyboard(
            _settings.WheelCenterKeyboardHotkey, out WheelCenterKeyboardCombo combo)
            ? combo
            : null;
    }

    private void SeedPressedKeys()
    {
        if (_seedOverride is not null)
        {
            Matcher.SeedPressed(_seedOverride());
            return;
        }

        (ushort[] keys, bool uncertain) = QueryPressedKeys();
        Matcher.SeedPressed(keys);
        if (uncertain)
        {
            Matcher.SuspendFrontsUntilAllReleased(force: true);
        }
    }

    /// <summary>Physical held-key snapshot: tracked specific VKs from
    /// GetKeyboardState bits, cross-checked with GetAsyncKeyState (its low
    /// "pressed since last call" bit is ignored). E16.3-fix2: a generic bit
    /// reporting down without any specific side is reported as uncertain —
    /// never guessed into a left/right side (that left a ghost modifier the
    /// real keyup could not remove); the caller fails closed instead.</summary>
    private static (ushort[] Keys, bool Uncertain) QueryPressedKeys()
    {
        var result = new List<ushort>();
        byte[] state = new byte[256];
        bool haveState = GetKeyboardState(state);
        foreach (ushort vk in WheelCenterAssignments.TrackedVirtualKeys)
        {
            bool down = haveState && (state[vk] & 0x80) != 0;
            if (!down)
            {
                short asyncState = GetAsyncKeyState(vk);
                down = (asyncState & unchecked((short)0x8000)) != 0;
            }

            if (down)
            {
                result.Add(vk);
            }
        }

        bool uncertain = false;
        foreach ((ushort generic, ushort left, ushort right) in new[]
        {
            ((ushort)0x11, (ushort)0xA2, (ushort)0xA3),
            ((ushort)0x12, (ushort)0xA4, (ushort)0xA5),
            ((ushort)0x10, (ushort)0xA0, (ushort)0xA1),
        })
        {
            bool genericDown = (haveState && (state[generic] & 0x80) != 0)
                || (GetAsyncKeyState(generic) & unchecked((short)0x8000)) != 0;
            if (genericDown && !result.Contains(left) && !result.Contains(right))
            {
                uncertain = true;
            }
        }

        return (result.ToArray(), uncertain);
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

        // E16.3-fix3: single mechanism. Registration always requests
        // RIDEV_DEVNOTIFY (0x2000) so arrival/removal notifications carry the
        // device handle directly; there is no plain fallback — without
        // notifications a disconnect would be undetectable and could leave
        // ghost state, so failure to register fails closed (no observation).
        var device = new RawInputDevice
        {
            UsagePage = 0x01,
            Usage = 0x06,
            Flags = RIDEV_INPUTSINK | RIDEV_DEVNOTIFY,
            Target = _hwnd,
        };
        if (RegisterRawInputDevices(new[] { device }, 1, (uint)Marshal.SizeOf<RawInputDevice>()))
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

        var device = new RawInputDevice
        {
            UsagePage = 0x01,
            Usage = 0x06,
            Flags = RIDEV_REMOVE,
            Target = IntPtr.Zero,
        };
        RegisterRawInputDevices(new[] { device }, 1, (uint)Marshal.SizeOf<RawInputDevice>());
    }

    /// <summary>E16.3-fix3: production handler for WM_INPUT_DEVICE_CHANGE
    /// (extracted from the hook so tests drive this exact path). GIDC_REMOVAL
    /// carries the removed device's Raw Input handle directly in lParam — the
    /// same handle domain as RAWINPUTHEADER.Device — so no name matching is
    /// involved. E21.3 D-20: only processed while registered and only for a
    /// tracked keyboard handle or a device confirmed as RIM_TYPEKEYBOARD
    /// (foreign HID removals are ignored without touching matcher state).
    /// Seed state is never purged blindly (it may belong to a surviving
    /// keyboard), so whenever keyboard seed entries exist the physical
    /// snapshot is reseeded instead. Fronts stay suspended until every tracked
    /// key is released. GIDC_ARRIVAL is ignored: buckets are created lazily
    /// and removal already cleared any recycled handle.</summary>
    internal void HandleInputDeviceChange(IntPtr wParam, IntPtr lParam)
    {
        if (!_registered || wParam.ToInt32() != GIDC_REMOVAL || lParam == IntPtr.Zero)
        {
            return;
        }

        bool tracked = Matcher.TracksDevice(lParam);
        if (!tracked && !IsKeyboardDevice(lParam))
        {
            return;
        }

        bool matched = Matcher.RemoveDevice(lParam);
        if (matched && !Matcher.HasSeedEntries)
        {
            Matcher.SuspendFrontsUntilAllReleased();
            return;
        }

        if (_seedOverride is not null)
        {
            Matcher.SeedPressed(_seedOverride());
            Matcher.SuspendFrontsUntilAllReleased();
            return;
        }

        (ushort[] keys, bool uncertain) = QueryPressedKeys();
        Matcher.SeedPressed(keys);
        if (uncertain)
        {
            Matcher.SuspendFrontsUntilAllReleased(force: true);
        }
        else
        {
            Matcher.SuspendFrontsUntilAllReleased();
        }
    }

    private bool IsKeyboardDevice(IntPtr handle)
    {
        if (_keyboardDeviceOverride is not null)
        {
            return _keyboardDeviceOverride(handle);
        }

        try
        {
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
                return info.Type == RIM_TYPEKEYBOARD;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch
        {
            return false;
        }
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
            else if (msg == WM_INPUT_DEVICE_CHANGE && _registered)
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
            if (header.Type != RIM_TYPEKEYBOARD)
            {
                return;
            }

            var keyboard = Marshal.PtrToStructure<RawKeyboard>(
                new IntPtr(buffer.ToInt64() + headerSize));
            bool isDown = (keyboard.Flags & RI_KEY_BREAK) == 0;
            RawKeyAction action = Matcher.Process(new RawKeyEvent(
                keyboard.VirtualKey, keyboard.Flags, keyboard.MakeCode, header.Device, isDown));
            Dispatch(action);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private void Dispatch(RawKeyAction action)
    {
        switch (action.Kind)
        {
            case RawKeyActionKind.FeedCapture:
                _settings.TryFeedKeyboardCapture(action.Modifiers, action.Key);
                Sync();
                break;
            case RawKeyActionKind.CancelCapture:
                _settings.CancelWheelCenterCapture();
                Sync();
                break;
            case RawKeyActionKind.TriggerCenter:
                try
                {
                    _onCenterRequested();
                }
                catch
                {
                    // The admitted path reports its own failures to the journal.
                }

                break;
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

    // Same 32-byte RID_DEVICE_INFO layout used by the HID sink (header 8 +
    // largest union member 24); the device type is in the header.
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

    [StructLayout(LayoutKind.Sequential)]
    private struct RawInputHeader
    {
        public uint Type;
        public uint Size;
        public IntPtr Device;
        public IntPtr WParam;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawKeyboard
    {
        public ushort MakeCode;
        public ushort Flags;
        public ushort Reserved;
        public ushort VirtualKey;
        public uint Message;
        public uint ExtraInformation;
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

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetKeyboardState(byte[] state);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);
}
