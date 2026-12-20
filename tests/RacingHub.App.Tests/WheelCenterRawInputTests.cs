using System.IO;
using System.Text.Json;
using RacingHub.App.Input;
using RacingHub.App.Settings;
using RacingHub.App.ViewModels;

namespace RacingHub.App.Tests;

/// <summary>
/// E16.3: Raw Input keyboard layer — combo policy (A10/A11), the pure
/// press-matching state machine (one-shot fronts, autorepeat, left/right and
/// generic modifier resolution, registration seeding, AltGr-pair guard,
/// capture routing) and the registration lifecycle. All events are fed to the
/// matcher directly; no OS input injection and no focus manipulation.
/// </summary>
[Collection("WpfSta")]
public sealed class WheelCenterRawInputTests
{
    private const ushort VK_LSHIFT = 0xA0;
    private const ushort VK_RSHIFT = 0xA1;
    private const ushort VK_LCONTROL = 0xA2;
    private const ushort VK_RCONTROL = 0xA3;
    private const ushort VK_LMENU = 0xA4;
    private const ushort VK_RMENU = 0xA5;
    private const ushort VK_SHIFT = 0x10;
    private const ushort VK_CONTROL = 0x11;
    private const ushort VK_MENU = 0x12;
    private const ushort VK_ESCAPE = 0x1B;
    private const ushort VK_SPACE = 0x20;
    private const ushort VK_F4 = 0x73;
    private const ushort VK_F5 = 0x74;
    private const ushort VK_F8 = 0x77;
    private const ushort VK_K = 0x4B;
    private const ushort VK_PAUSE = 0x13;

    private const ushort E0 = 0x0002;
    private const ushort E1 = 0x0004;
    private const ushort BREAK = 0x0001;

    private static readonly IntPtr Kb1 = new(1);
    private static readonly IntPtr Kb2 = new(2);

    private static RawKeyEvent D(ushort vk, ushort flags = 0, ushort make = 0, IntPtr? device = null) =>
        new(vk, flags, make, device ?? Kb1, true);

    private static RawKeyEvent U(ushort vk, ushort flags = BREAK, ushort make = 0, IntPtr? device = null) =>
        new(vk, flags, make, device ?? Kb1, false);

    private static WheelKeyMatcher Matcher(string? assignment = null,
        WheelCenterCaptureKind capture = WheelCenterCaptureKind.None)
    {
        var matcher = new WheelKeyMatcher { CaptureKind = capture };
        if (assignment is not null)
        {
            Assert.True(WheelCenterAssignments.TryParseKeyboard(assignment, out WheelCenterKeyboardCombo combo));
            matcher.Assignment = combo;
        }

        return matcher;
    }

    private static void SyncMatcher(WheelKeyMatcher matcher, SettingsViewModel vm)
    {
        matcher.CaptureKind = vm.WheelCenterCaptureKind;
        matcher.Assignment = WheelCenterAssignments.TryParseKeyboard(
            vm.WheelCenterKeyboardHotkey, out WheelCenterKeyboardCombo combo)
            ? combo
            : null;
    }

    private sealed class FakePersisted
    {
        public string? Keyboard;
        public int SaveCalls;

        public bool Save(string? keyboard, string? deviceId, int? button)
        {
            SaveCalls++;
            Keyboard = keyboard;
            return true;
        }

        public SettingsViewModel CreateVm() => new(new AppSettings
        {
            Language = "en",
            WheelCenterKeyboardHotkey = Keyboard,
        }, null, Save);
    }

    // ---- Combo policy: supported allowlist + system-reserved denylist (A10/A11) ----

    [Theory]
    [InlineData("Ctrl+Foo", false)]        // unsupported token
    [InlineData("Ctrl+;", false)]          // unsupported punctuation
    [InlineData("Ctrl+PageUp", false)]     // unsupported navigation key
    [InlineData("Ctrl+F13", false)]        // outside F1-F12
    [InlineData("Ctrl+Tab", false)]        // unsupported (Alt+Tab reserved)
    [InlineData("Ctrl+Escape", false)]     // unsupported (Ctrl+Esc reserved)
    [InlineData("Ctrl+Alt+Delete", false)] // unsupported (SAS reserved)
    [InlineData("Alt+F4", false)]          // system-reserved
    [InlineData("Ctrl+Alt+F4", false)]     // reserved with extra modifier
    [InlineData("Alt+Space", false)]       // system menu, reserved
    [InlineData("Shift+Alt+Space", false)] // reserved with extra modifier
    [InlineData("Ctrl+Space", true)]       // Space with mandatory modifier
    [InlineData("Alt+5", true)]            // digit with modifier
    [InlineData("ctrl+shift+f12", true)]
    [InlineData("Control+K", true)]        // legacy long modifier name
    public void KeyboardCombo_SupportedAndReservedPolicy(string value, bool expected)
        => Assert.Equal(expected, WheelCenterAssignments.TryParseKeyboard(value, out _));

    [Fact]
    public void KeyboardCombo_CanonicalForms()
    {
        Assert.Equal("Ctrl+Alt+K", WheelCenterAssignments.NormalizeKeyboard("ctrl+alt+k"));
        Assert.Equal("Ctrl+F1", WheelCenterAssignments.NormalizeKeyboard("Ctrl+f1"));
        Assert.Equal("Shift+Space", WheelCenterAssignments.NormalizeKeyboard("Shift+space"));
        Assert.Equal("Ctrl+5", WheelCenterAssignments.NormalizeKeyboard("ctrl+5"));
    }

    [Fact]
    public void SettingsLoad_ReservedOrUnsupportedCombo_UnassignedWithWarning()
    {
        foreach (string stored in new[] { "Alt+F4", "Ctrl+Foo" })
        {
            string directory = Path.Combine(Path.GetTempPath(), "RacingHub-E163", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                string path = Path.Combine(directory, "settings.json");
                var settings = new AppSettings { Language = "en", WheelCenterKeyboardHotkey = stored };
                File.WriteAllText(path, JsonSerializer.Serialize(settings));

                AppSettingsLoadResult loaded = AppSettingsStore.LoadWithRecovery(path);

                Assert.Equal(AppSettingsLoadStatus.Ok, loaded.Status);
                Assert.Null(loaded.Settings.WheelCenterKeyboardHotkey);
                Assert.Contains(loaded.Warnings, w => w.Contains("WheelCenterKeyboardHotkey", StringComparison.Ordinal));
            }
            finally
            {
                try { Directory.Delete(directory, recursive: true); } catch { }
            }
        }
    }

    // ---- Matcher: one-shot fronts and exact modifier matching ----

    [Fact]
    public void Trigger_OncePerPress_AutorepeatSuppressed_RepressAfterReleaseTriggers()
    {
        WheelKeyMatcher m = Matcher("Ctrl+K");

        Assert.Equal(RawKeyActionKind.None, m.Process(D(VK_LCONTROL)).Kind);
        Assert.Equal(RawKeyActionKind.TriggerCenter, m.Process(D(VK_K)).Kind);
        Assert.Equal(RawKeyActionKind.None, m.Process(D(VK_K)).Kind); // autorepeat
        Assert.Equal(RawKeyActionKind.None, m.Process(D(VK_K)).Kind); // autorepeat
        Assert.Equal(RawKeyActionKind.None, m.Process(U(VK_K)).Kind);
        Assert.Equal(RawKeyActionKind.TriggerCenter, m.Process(D(VK_K)).Kind);
    }

    [Fact]
    public void Trigger_RequiresExactModifierSet()
    {
        WheelKeyMatcher m = Matcher("Ctrl+K");

        Assert.Equal(RawKeyActionKind.None, m.Process(D(VK_K)).Kind); // lone key
        m.Process(U(VK_K));
        m.Process(D(VK_LSHIFT));
        m.Process(D(VK_LCONTROL));
        Assert.Equal(RawKeyActionKind.None, m.Process(D(VK_K)).Kind); // extra Shift
        m.Process(U(VK_K));
        m.Process(U(VK_LSHIFT));
        m.Process(D(VK_LMENU));
        Assert.Equal(RawKeyActionKind.None, m.Process(D(VK_K)).Kind); // Ctrl+Alt instead of Ctrl
    }

    [Fact]
    public void SeededHeldKeys_NoFalseFrontUntilReleaseAndRepress()
    {
        WheelKeyMatcher m = Matcher("Ctrl+K");
        m.SeedPressed(new ushort[] { VK_LCONTROL, VK_K });

        Assert.Equal(RawKeyActionKind.None, m.Process(D(VK_K)).Kind); // repeat of pre-held key
        Assert.Equal(RawKeyActionKind.None, m.Process(D(VK_K)).Kind);
        m.Process(U(VK_K));
        Assert.Equal(RawKeyActionKind.TriggerCenter, m.Process(D(VK_K)).Kind);
    }

    // E16.3-fix defect 1: seeded generic+specific duplicates must collapse to
    // one removable entry; releasing the physical modifier leaves no ghost.
    [Fact]
    public void SeededGeneric_NoStaleModifierAfterSpecificRelease()
    {
        WheelKeyMatcher m = Matcher("Ctrl+K");
        m.SeedPressed(new ushort[] { VK_CONTROL, VK_LCONTROL, VK_K });
        m.Process(U(VK_K));
        m.Process(U(VK_LCONTROL));
        Assert.Equal(RawKeyActionKind.None, m.Process(D(VK_K)).Kind); // no ghost Ctrl

        WheelKeyMatcher genericOnly = Matcher("Ctrl+K");
        genericOnly.SeedPressed(new ushort[] { VK_CONTROL });
        genericOnly.Process(U(VK_LCONTROL));
        Assert.Equal(RawKeyActionKind.None, genericOnly.Process(D(VK_K)).Kind);
    }

    // E16.3-fix defect 5: a device change suspends fronts (fail-closed) until
    // every tracked key is released; no unconditional reset of all keyboards.
    [Fact]
    public void DeviceChangeSuspend_SuppressesFrontsUntilAllReleased()
    {
        WheelKeyMatcher m = Matcher("Ctrl+K");
        m.Process(D(VK_LCONTROL));
        Assert.Equal(RawKeyActionKind.TriggerCenter, m.Process(D(VK_K)).Kind);
        m.Process(U(VK_K));

        m.SuspendFrontsUntilAllReleased();
        Assert.Equal(RawKeyActionKind.None, m.Process(D(VK_K)).Kind); // suspended front

        m.Process(U(VK_K));
        m.Process(U(VK_LCONTROL)); // all released: suspension clears
        m.Process(D(VK_LCONTROL));
        Assert.Equal(RawKeyActionKind.TriggerCenter, m.Process(D(VK_K)).Kind);
    }

    // E16.3-fix2 defect 1: a generic seed entry next to a held RIGHT modifier
    // must never become a left-side ghost after the right key is released;
    // lone main-key presses afterwards must not center (Ctrl, Alt and Shift).
    [Fact]
    public void SeededGenericWithRightModifier_NoGhostAfterRelease()
    {
        WheelKeyMatcher ctrl = Matcher("Ctrl+K");
        ctrl.SeedPressed(new ushort[] { VK_CONTROL, VK_RCONTROL });
        ctrl.Process(U(VK_RCONTROL));
        Assert.Equal(RawKeyActionKind.None, ctrl.Process(D(VK_K)).Kind);
        ctrl.Process(U(VK_K));
        ctrl.Process(D(VK_RCONTROL));
        Assert.Equal(RawKeyActionKind.TriggerCenter, ctrl.Process(D(VK_K)).Kind);

        WheelKeyMatcher alt = Matcher("Alt+K");
        alt.SeedPressed(new ushort[] { VK_MENU, VK_RMENU });
        alt.Process(U(VK_RMENU));
        Assert.Equal(RawKeyActionKind.None, alt.Process(D(VK_K)).Kind);

        WheelKeyMatcher shift = Matcher("Shift+K");
        shift.SeedPressed(new ushort[] { VK_SHIFT, VK_RSHIFT });
        shift.Process(U(VK_RSHIFT));
        Assert.Equal(RawKeyActionKind.None, shift.Process(D(VK_K)).Kind);
    }

    // E16.3-fix2 defect 1: an indeterminate generic-only seed suspends fronts
    // fail-closed until a confirmed release cycle, then fresh presses work.
    [Fact]
    public void SeededGenericOnly_SuspendsFrontsUntilReleaseCycle()
    {
        WheelKeyMatcher m = Matcher("Ctrl+K");
        m.SeedPressed(new ushort[] { VK_CONTROL });

        Assert.Equal(RawKeyActionKind.None, m.Process(D(VK_K)).Kind);
        m.Process(U(VK_K));
        m.Process(D(VK_LCONTROL));
        Assert.Equal(RawKeyActionKind.TriggerCenter, m.Process(D(VK_K)).Kind);
    }

    // E16.3-fix2 defect 2: the only keyboard is disconnected while keys are
    // held (its keyups will never arrive); removing its state by device
    // handle leaves no eternal suspend — a reconnected keyboard works at once.
    [Fact]
    public void DeviceRemoved_SingleKeyboardHeldCombo_RecoveryAfterReconnect()
    {
        WheelKeyMatcher m = Matcher("Ctrl+K");
        m.Process(D(VK_LCONTROL, device: Kb1));
        Assert.Equal(RawKeyActionKind.TriggerCenter, m.Process(D(VK_K, device: Kb1)).Kind);

        m.SuspendFrontsUntilAllReleased();
        m.RemoveDevice(Kb1);

        m.Process(D(VK_LCONTROL, device: Kb2));
        Assert.Equal(RawKeyActionKind.TriggerCenter, m.Process(D(VK_K, device: Kb2)).Kind);
    }

    // E16.3-fix2 defect 2: one of two keyboards is disconnected while the
    // combo is held on the remaining one; no autorepeat retrigger there, and
    // fronts recover after a full release cycle.
    [Fact]
    public void DeviceRemoved_OneOfTwo_NoRetriggerOnRemainingKeyboard()
    {
        WheelKeyMatcher m = Matcher("Ctrl+K");
        m.Process(D(VK_LCONTROL, device: Kb1));
        Assert.Equal(RawKeyActionKind.TriggerCenter, m.Process(D(VK_K, device: Kb1)).Kind);
        m.Process(D(VK_LCONTROL, device: Kb2));

        m.SuspendFrontsUntilAllReleased();
        m.RemoveDevice(Kb2);

        Assert.Equal(RawKeyActionKind.None, m.Process(D(VK_K, device: Kb1)).Kind); // autorepeat
        m.Process(U(VK_K, device: Kb1));
        Assert.Equal(RawKeyActionKind.None, m.Process(D(VK_K, device: Kb1)).Kind); // suspended front
        m.Process(U(VK_K, device: Kb1));
        m.Process(U(VK_LCONTROL, device: Kb1)); // all released: suspension clears
        m.Process(D(VK_LCONTROL, device: Kb1));
        Assert.Equal(RawKeyActionKind.TriggerCenter, m.Process(D(VK_K, device: Kb1)).Kind);
    }

    // E16.3-fix defect 4: per-device fronts; one keyboard's keyup cannot
    // manufacture a new front on another, and a modifier held on a second
    // keyboard survives release on the first.
    [Fact]
    public void TwoKeyboards_PerDeviceFronts_AndHeldModifierSurvivesRelease()
    {
        WheelKeyMatcher m = Matcher("Ctrl+K");
        m.Process(D(VK_LCONTROL, device: Kb1));
        Assert.Equal(RawKeyActionKind.TriggerCenter, m.Process(D(VK_K, device: Kb1)).Kind);
        Assert.Equal(RawKeyActionKind.TriggerCenter, m.Process(D(VK_K, device: Kb2)).Kind); // new press on kb2
        m.Process(U(VK_K, device: Kb1));
        Assert.Equal(RawKeyActionKind.None, m.Process(D(VK_K, device: Kb2)).Kind); // kb2 autorepeat, no false front
        m.Process(U(VK_K, device: Kb2));
        m.Process(U(VK_LCONTROL, device: Kb1));

        WheelKeyMatcher held = Matcher("Ctrl+K");
        held.Process(D(VK_LCONTROL, device: Kb1));
        held.Process(D(VK_LCONTROL, device: Kb2));
        held.Process(U(VK_LCONTROL, device: Kb1)); // kb2 Ctrl still physically held
        Assert.Equal(RawKeyActionKind.TriggerCenter, held.Process(D(VK_K, device: Kb1)).Kind);
    }

    // E16.3-fix defect 3: Esc held before capture began (seeded) must not
    // autorepeat-cancel; a fresh Esc press still cancels.
    [Fact]
    public void SeededEsc_AutorepeatDoesNotCancel_FreshEscDoes()
    {
        WheelKeyMatcher m = Matcher(null, WheelCenterCaptureKind.Keyboard);
        m.SeedPressed(new ushort[] { VK_ESCAPE });

        Assert.Equal(RawKeyActionKind.None, m.Process(D(VK_ESCAPE)).Kind);
        m.Process(U(VK_ESCAPE));
        Assert.Equal(RawKeyActionKind.CancelCapture, m.Process(D(VK_ESCAPE)).Kind);
    }

    // E16.3-fix: right Shift is resolved by scan code 0x36, not by E0.
    [Fact]
    public void GenericShift_MakeCode36ResolvesToRightShift()
    {
        const ushort RightShiftMake = 0x36;
        WheelKeyMatcher m = Matcher("Shift+K");

        m.Process(D(VK_SHIFT, make: RightShiftMake)); // generic -> right Shift
        m.Process(D(VK_LSHIFT));
        m.Process(U(VK_SHIFT, BREAK, RightShiftMake)); // release right only
        Assert.Equal(RawKeyActionKind.TriggerCenter, m.Process(D(VK_K)).Kind);

        WheelKeyMatcher released = Matcher("Shift+K");
        released.Process(D(VK_SHIFT, make: RightShiftMake));
        released.Process(U(VK_SHIFT, BREAK, RightShiftMake));
        Assert.Equal(RawKeyActionKind.None, released.Process(D(VK_K)).Kind);
    }

    [Fact]
    public void StrayKeyups_AndE1Sequences_AreIgnored()
    {
        WheelKeyMatcher m = Matcher("Ctrl+K");

        Assert.Equal(RawKeyActionKind.None, m.Process(U(VK_K)).Kind); // stray up
        m.Process(D(VK_LCONTROL));
        Assert.Equal(RawKeyActionKind.None, m.Process(U(VK_ESCAPE)).Kind); // up without down
        Assert.Equal(RawKeyActionKind.None, m.Process(D(VK_PAUSE, E1)).Kind);
        Assert.Equal(RawKeyActionKind.TriggerCenter, m.Process(D(VK_K)).Kind);
    }

    // ---- Matcher: left/right and generic modifier resolution ----

    [Fact]
    public void BothCtrlsPartialRelease_KeepsLogicalCtrl()
    {
        WheelKeyMatcher m = Matcher("Ctrl+K");

        m.Process(D(VK_LCONTROL));
        m.Process(D(VK_RCONTROL));
        Assert.Equal(RawKeyActionKind.TriggerCenter, m.Process(D(VK_K)).Kind);
        m.Process(U(VK_K));
        m.Process(U(VK_RCONTROL)); // left Ctrl still held
        Assert.Equal(RawKeyActionKind.TriggerCenter, m.Process(D(VK_K)).Kind);
        m.Process(U(VK_K));
        m.Process(U(VK_LCONTROL));
        Assert.Equal(RawKeyActionKind.None, m.Process(D(VK_K)).Kind);
    }

    [Fact]
    public void GenericModifier_E0ResolvesToRightSide()
    {
        WheelKeyMatcher m = Matcher("Ctrl+K");

        m.Process(D(VK_CONTROL, E0)); // generic + E0 = right Ctrl
        m.Process(D(VK_LCONTROL));
        m.Process(U(VK_CONTROL, E0 | BREAK)); // release right only
        Assert.Equal(RawKeyActionKind.TriggerCenter, m.Process(D(VK_K)).Kind);
    }

    [Fact]
    public void GenericPairSuspect_Suppressed_SpecificLeftPairAllowed()
    {
        WheelKeyMatcher m = Matcher("Ctrl+Alt+K");

        m.Process(D(VK_CONTROL));
        m.Process(D(VK_MENU));
        Assert.Equal(RawKeyActionKind.None, m.Process(D(VK_K)).Kind); // AltGr-synthesis shape
        Assert.Equal(RawKeyActionKind.None, m.Process(D(VK_K)).Kind); // latched while held
        m.Process(U(VK_K));
        m.Process(U(VK_MENU));
        m.Process(U(VK_CONTROL));

        m.Process(D(VK_LCONTROL));
        m.Process(D(VK_LMENU));
        Assert.Equal(RawKeyActionKind.TriggerCenter, m.Process(D(VK_K)).Kind);
    }

    // E16.3-fix defect 2: a specific Shift must not confirm a generic
    // Ctrl+Alt pair as genuine (AltGr synthesis); a specific Ctrl+Alt+samely
    // Shift combination remains allowed.
    [Fact]
    public void GenericPairPlusSpecificShift_StillSuspect_SpecificTripleAllowed()
    {
        WheelKeyMatcher suspect = Matcher("Ctrl+Alt+Shift+K");
        suspect.Process(D(VK_CONTROL));
        suspect.Process(D(VK_MENU));
        suspect.Process(D(VK_LSHIFT));
        Assert.Equal(RawKeyActionKind.None, suspect.Process(D(VK_K)).Kind);

        WheelKeyMatcher genuine = Matcher("Ctrl+Alt+Shift+K");
        genuine.Process(D(VK_LCONTROL));
        genuine.Process(D(VK_LMENU));
        genuine.Process(D(VK_LSHIFT));
        Assert.Equal(RawKeyActionKind.TriggerCenter, genuine.Process(D(VK_K)).Kind);
    }

    // E16.3-fix4 (physical acceptance FAIL): genuine left Ctrl+Alt sends
    // generic legacy VKey codes WITH scan codes (0x1D/0x38, no E0) on real
    // hardware and must assign/trigger; the scan-code-less synthetic pair in
    // GenericPairSuspect_* stays blocked.
    [Fact]
    public void GenuineGenericPair_WithScanCodes_TriggersAndFeeds()
    {
        WheelKeyMatcher trigger = Matcher("Ctrl+Alt+K");
        trigger.Process(D(VK_CONTROL, make: 0x1D));
        trigger.Process(D(VK_MENU, make: 0x38));
        Assert.Equal(RawKeyActionKind.TriggerCenter, trigger.Process(D(VK_K)).Kind);

        WheelKeyMatcher capture = Matcher(null, WheelCenterCaptureKind.Keyboard);
        capture.Process(D(VK_CONTROL, make: 0x1D));
        capture.Process(D(VK_MENU, make: 0x38));
        RawKeyAction feed = capture.Process(D(VK_F8));
        Assert.Equal(RawKeyActionKind.FeedCapture, feed.Kind);
        Assert.Equal(new[] { "Ctrl", "Alt" }, feed.Modifiers);
        Assert.Equal("F8", feed.Key);

        // Right-side genuine pair: generic VKeys with E0 and real scan codes.
        WheelKeyMatcher right = Matcher("Ctrl+Alt+K");
        right.Process(D(VK_CONTROL, E0, 0x1D));
        right.Process(D(VK_MENU, E0, 0x38));
        Assert.Equal(RawKeyActionKind.TriggerCenter, right.Process(D(VK_K)).Kind);
    }

    [Fact]
    public void RightAlt_NotBanned_CollapsesToAlt()
    {
        WheelKeyMatcher m = Matcher("Alt+K");

        m.Process(D(VK_RMENU));
        Assert.Equal(RawKeyActionKind.TriggerCenter, m.Process(D(VK_K)).Kind);
    }

    // ---- Matcher: capture routing ----

    [Fact]
    public void CaptureKeyboard_FeedsOnce_AutorepeatIgnored()
    {
        WheelKeyMatcher m = Matcher(null, WheelCenterCaptureKind.Keyboard);

        Assert.Equal(RawKeyActionKind.None, m.Process(D(VK_LCONTROL)).Kind);
        RawKeyAction action = m.Process(D(VK_K));
        Assert.Equal(RawKeyActionKind.FeedCapture, action.Kind);
        Assert.Equal(new[] { "Ctrl" }, action.Modifiers);
        Assert.Equal("K", action.Key);
        Assert.Equal(RawKeyActionKind.None, m.Process(D(VK_K)).Kind); // autorepeat
    }

    [Fact]
    public void CaptureEsc_CancelsEitherCaptureKind()
    {
        foreach (WheelCenterCaptureKind kind in new[]
        {
            WheelCenterCaptureKind.Keyboard,
            WheelCenterCaptureKind.Controller,
        })
        {
            WheelKeyMatcher m = Matcher("Ctrl+K", kind);
            Assert.Equal(RawKeyActionKind.CancelCapture, m.Process(D(VK_ESCAPE)).Kind);
        }
    }

    [Fact]
    public void ControllerCapture_AssignedCombo_NeitherFeedsNorTriggers()
    {
        WheelKeyMatcher m = Matcher("Ctrl+K", WheelCenterCaptureKind.Controller);

        m.Process(D(VK_LCONTROL));
        Assert.Equal(RawKeyActionKind.None, m.Process(D(VK_K)).Kind);
    }

    [Fact]
    public void SpaceCombo_FeedsAndTriggers()
    {
        WheelKeyMatcher capture = Matcher(null, WheelCenterCaptureKind.Keyboard);
        capture.Process(D(VK_LCONTROL));
        RawKeyAction feed = capture.Process(D(VK_SPACE));
        Assert.Equal(RawKeyActionKind.FeedCapture, feed.Kind);
        Assert.Equal("Space", feed.Key);

        WheelKeyMatcher trigger = Matcher("Ctrl+Space");
        trigger.Process(D(VK_LCONTROL));
        Assert.Equal(RawKeyActionKind.TriggerCenter, trigger.Process(D(VK_SPACE)).Kind);
    }

    // ---- Integration with the real SettingsViewModel capture seam ----

    [Fact]
    public void CaptureFlow_CompletingPressDoesNotTrigger_RepressAfterReleaseDoes()
    {
        var fake = new FakePersisted();
        SettingsViewModel vm = fake.CreateVm();
        WheelKeyMatcher m = Matcher();
        int triggers = 0;
        void Apply()
        {
            SyncMatcher(m, vm);
        }

        vm.BeginAssignKeyboardCommand.Execute(null);
        Apply();

        Assert.Equal(RawKeyActionKind.None, m.Process(D(VK_LCONTROL)).Kind);
        RawKeyAction feed = m.Process(D(VK_K));
        Assert.Equal(RawKeyActionKind.FeedCapture, feed.Kind);
        Assert.True(vm.TryFeedKeyboardCapture(feed.Modifiers, feed.Key));
        Assert.Equal("Ctrl+K", fake.Keyboard);
        Assert.Equal(WheelCenterCaptureKind.None, vm.WheelCenterCaptureKind);
        Apply();

        // The completing press is still held: autorepeat must not center.
        Assert.Equal(RawKeyActionKind.None, m.Process(D(VK_K)).Kind);
        m.Process(U(VK_K));
        m.Process(U(VK_LCONTROL));

        // Fresh press of the now-assigned combination centers exactly once.
        m.Process(D(VK_LCONTROL));
        RawKeyAction trigger = m.Process(D(VK_K));
        if (trigger.Kind == RawKeyActionKind.TriggerCenter) triggers++;
        Assert.Equal(1, triggers);
    }

    [Fact]
    public void CaptureFlow_ReservedFeedRejected_CaptureAndPreviousKept()
    {
        var fake = new FakePersisted { Keyboard = "Ctrl+K" };
        SettingsViewModel vm = fake.CreateVm();
        WheelKeyMatcher m = Matcher();
        SyncMatcher(m, vm);

        vm.BeginAssignKeyboardCommand.Execute(null);
        SyncMatcher(m, vm);

        m.Process(D(VK_LMENU));
        RawKeyAction feed = m.Process(D(VK_F4));
        Assert.Equal(RawKeyActionKind.FeedCapture, feed.Kind);
        Assert.False(vm.TryFeedKeyboardCapture(feed.Modifiers, feed.Key));

        Assert.Equal(WheelCenterCaptureKind.Keyboard, vm.WheelCenterCaptureKind);
        Assert.Equal("Ctrl+K", vm.WheelCenterKeyboardHotkey);
        Assert.Equal("Ctrl+K", fake.Keyboard);
        Assert.Equal(0, fake.SaveCalls);
    }

    [Fact]
    public void CaptureFlow_EscCancels_PreservesPreviousWithoutSave()
    {
        var fake = new FakePersisted { Keyboard = "Ctrl+K" };
        SettingsViewModel vm = fake.CreateVm();
        WheelKeyMatcher m = Matcher();
        SyncMatcher(m, vm);

        vm.BeginAssignKeyboardCommand.Execute(null);
        SyncMatcher(m, vm);

        Assert.Equal(RawKeyActionKind.CancelCapture, m.Process(D(VK_ESCAPE)).Kind);
        vm.CancelWheelCenterCapture();

        Assert.Equal(WheelCenterCaptureKind.None, vm.WheelCenterCaptureKind);
        Assert.Equal("Ctrl+K", vm.WheelCenterKeyboardHotkey);
        Assert.Equal(0, fake.SaveCalls);
    }

    // ---- Registration lifecycle (fake registrar, no OS calls) ----

    [Fact]
    public void Sync_RegistrationFollowsAssignmentAndCapture_Idempotent()
    {
        var fake = new FakePersisted();
        SettingsViewModel vm = fake.CreateVm();
        int registers = 0;
        int unregisters = 0;
        using var service = new RawKeyboardService(
            IntPtr.Zero, vm, static () => { }, static _ => { },
            remove =>
            {
                if (remove) unregisters++; else registers++;
                return true;
            },
            static () => Array.Empty<ushort>());

        service.Sync();
        Assert.Equal(0, registers);
        Assert.False(service.IsRegistered);

        vm.BeginAssignKeyboardCommand.Execute(null);
        service.Sync();
        Assert.Equal(1, registers);
        Assert.True(service.IsRegistered);

        service.Sync(); // idempotent
        Assert.Equal(1, registers);

        vm.CancelWheelCenterCapture();
        service.Sync();
        Assert.Equal(1, unregisters);
        Assert.False(service.IsRegistered);

        vm.BeginAssignKeyboardCommand.Execute(null);
        Assert.True(vm.TryFeedKeyboardCapture(new[] { "Ctrl" }, "K"));
        service.Sync();
        Assert.Equal(2, registers);
        Assert.True(service.IsRegistered);

        vm.ClearKeyboardAssignmentCommand.Execute(null);
        service.Sync();
        Assert.Equal(2, unregisters);
        Assert.False(service.IsRegistered);
    }

    // ---- E16.3-fix3: production device-change path (Hook handler) ----

    private static RawKeyboardService CreateService(
        SettingsViewModel vm,
        Func<IEnumerable<ushort>> seed,
        Func<IntPtr, bool>? keyboardDevice = null)
        => new(IntPtr.Zero, vm, static () => { }, static _ => { }, static _ => true, seed, keyboardDevice);

    // Clarification scenario: Kb2 holds the combo partly in seed state, Kb1 is
    // disconnected. Seed entries must survive via physical reseed (not blind
    // purge), fronts stay fail-closed, and Kb2 autorepeat must not center.
    [Fact]
    public void ProductionPath_RemovalWithSeedPartialOnRemainingKeyboard_NoAutorepeatTrigger()
    {
        var fake = new FakePersisted { Keyboard = "Ctrl+K" };
        SettingsViewModel vm = fake.CreateVm();
        ushort[] snapshot = { VK_LCONTROL }; // Kb2 physically holds Ctrl (seeded)
        using var service = CreateService(vm, () => snapshot);
        service.Sync();

        Assert.Equal(RawKeyActionKind.None, service.Matcher.Process(D(VK_F5, device: Kb1)).Kind);
        service.HandleInputDeviceChange((IntPtr)2, Kb1); // GIDC_REMOVAL, direct handle

        Assert.Equal(RawKeyActionKind.None, service.Matcher.Process(D(VK_LCONTROL, device: Kb2)).Kind);
        Assert.Equal(RawKeyActionKind.None, service.Matcher.Process(D(VK_K, device: Kb2)).Kind);
        service.Matcher.Process(U(VK_K, device: Kb2));
        service.Matcher.Process(U(VK_LCONTROL, device: Kb2));
        service.Matcher.Process(D(VK_LCONTROL, device: Kb2));
        Assert.Equal(RawKeyActionKind.TriggerCenter, service.Matcher.Process(D(VK_K, device: Kb2)).Kind);
    }

    // Audit defect 2 scenario: sole keyboard unplugged while LCtrl is migrated
    // to its bucket and F5 remains only in seed; recovery must be immediate.
    [Fact]
    public void ProductionPath_RemovalOfSoleKeyboardWithSeedResidue_RecoversImmediately()
    {
        var fake = new FakePersisted { Keyboard = "Ctrl+K" };
        SettingsViewModel vm = fake.CreateVm();
        ushort[] snapshot = { VK_LCONTROL, VK_F5 };
        using var service = CreateService(vm, () => snapshot);
        service.Sync();

        Assert.Equal(RawKeyActionKind.None, service.Matcher.Process(D(VK_LCONTROL, device: Kb1)).Kind);
        snapshot = Array.Empty<ushort>(); // Kb1 gone, nothing held anywhere
        service.HandleInputDeviceChange((IntPtr)2, Kb1);

        service.Matcher.Process(D(VK_LCONTROL, device: Kb2));
        Assert.Equal(RawKeyActionKind.TriggerCenter, service.Matcher.Process(D(VK_K, device: Kb2)).Kind);
    }

    // Audit defect 1 scenario at matcher level is covered by DeviceRemoved_*;
    // here the removal arrives through the production handler with the combo
    // still held on the surviving keyboard.
    [Fact]
    public void ProductionPath_RemovalOnRemainingKeyboardHeld_NoRetrigger()
    {
        var fake = new FakePersisted { Keyboard = "Ctrl+K" };
        SettingsViewModel vm = fake.CreateVm();
        using var service = CreateService(vm, static () => Array.Empty<ushort>());
        service.Sync();

        service.Matcher.Process(D(VK_LCONTROL, device: Kb1));
        Assert.Equal(RawKeyActionKind.TriggerCenter, service.Matcher.Process(D(VK_K, device: Kb1)).Kind);
        service.Matcher.Process(D(VK_LCONTROL, device: Kb2));

        service.HandleInputDeviceChange((IntPtr)2, Kb1);

        Assert.Equal(RawKeyActionKind.None, service.Matcher.Process(D(VK_K, device: Kb2)).Kind);
        Assert.Equal(RawKeyActionKind.None, service.Matcher.Process(D(VK_K, device: Kb2)).Kind);
        service.Matcher.Process(U(VK_K, device: Kb2));
        service.Matcher.Process(U(VK_LCONTROL, device: Kb2));
        service.Matcher.Process(D(VK_LCONTROL, device: Kb2));
        Assert.Equal(RawKeyActionKind.TriggerCenter, service.Matcher.Process(D(VK_K, device: Kb2)).Kind);
    }

    [Fact]
    public void ProductionPath_DeviceChangeIgnoredWhileNotRegistered()
    {
        SettingsViewModel vm = new FakePersisted().CreateVm();
        using var service = CreateService(vm, static () => Array.Empty<ushort>());
        service.Sync();
        Assert.False(service.IsRegistered);

        Assert.True(WheelCenterAssignments.TryParseKeyboard("Ctrl+K", out WheelCenterKeyboardCombo combo));
        service.Matcher.Assignment = combo;
        Assert.Equal(RawKeyActionKind.None, service.Matcher.Process(D(VK_LCONTROL, device: Kb1)).Kind);
        Assert.Equal(RawKeyActionKind.TriggerCenter, service.Matcher.Process(D(VK_K, device: Kb1)).Kind);
        Assert.Contains(Kb1, service.Matcher.TrackedDevices());

        service.HandleInputDeviceChange((IntPtr)2, Kb1);
        Assert.Contains(Kb1, service.Matcher.TrackedDevices());
    }

    [Fact]
    public void ProductionPath_ForeignHidRemoval_DoesNotSuppressKeyboardMatcher()
    {
        var fake = new FakePersisted { Keyboard = "Ctrl+K" };
        SettingsViewModel vm = fake.CreateVm();
        ushort[] snapshot = { VK_LCONTROL };
        IntPtr hid = new(100);
        using var service = CreateService(vm, () => snapshot,
            handle => handle == Kb1 || handle == Kb2);
        service.Sync();
        Assert.True(service.IsRegistered);

        service.HandleInputDeviceChange((IntPtr)2, hid);

        Assert.Equal(RawKeyActionKind.None, service.Matcher.Process(D(VK_LCONTROL, device: Kb2)).Kind);
        Assert.Equal(RawKeyActionKind.TriggerCenter, service.Matcher.Process(D(VK_K, device: Kb2)).Kind);
    }

    [Fact]
    public void ProductionPath_ForeignHidRemoval_DoesNotClearFailClosedSuspension()
    {
        var fake = new FakePersisted { Keyboard = "Ctrl+K" };
        SettingsViewModel vm = fake.CreateVm();
        IntPtr hid = new(100);
        using var service = CreateService(vm, static () => Array.Empty<ushort>(),
            handle => handle == Kb1 || handle == Kb2);
        service.Sync();
        Assert.True(service.IsRegistered);
        service.Matcher.SuspendFrontsUntilAllReleased(force: true);

        service.HandleInputDeviceChange((IntPtr)2, IntPtr.Zero);
        service.HandleInputDeviceChange((IntPtr)2, hid);

        Assert.Equal(RawKeyActionKind.None, service.Matcher.Process(D(VK_LCONTROL, device: Kb1)).Kind);
        Assert.Equal(RawKeyActionKind.None, service.Matcher.Process(D(VK_K, device: Kb1)).Kind);
    }

    [Fact]
    public void ProductionPath_UntrackedKeyboardRemoval_ReseedsAndSuspendsUntilRelease()
    {
        var fake = new FakePersisted { Keyboard = "Ctrl+K" };
        SettingsViewModel vm = fake.CreateVm();
        ushort[] snapshot = { VK_LCONTROL };
        IntPtr untracked = new(200);
        using var service = CreateService(vm, () => snapshot, handle => handle == untracked);
        service.Sync();
        Assert.True(service.IsRegistered);
        Assert.False(service.Matcher.TracksDevice(untracked));

        service.HandleInputDeviceChange((IntPtr)2, untracked);

        Assert.Equal(RawKeyActionKind.None, service.Matcher.Process(D(VK_K, device: Kb1)).Kind);
        service.Matcher.Process(U(VK_K, device: Kb1));
        service.Matcher.Process(U(VK_LCONTROL, device: Kb1));
        Assert.Equal(RawKeyActionKind.None, service.Matcher.Process(D(VK_LCONTROL, device: Kb1)).Kind);
        Assert.Equal(RawKeyActionKind.TriggerCenter, service.Matcher.Process(D(VK_K, device: Kb1)).Kind);
    }

    [Fact]
    public void ProductionPath_ArrivalIgnored_AndRegistrationFailureFailsClosed()
    {
        var fake = new FakePersisted { Keyboard = "Ctrl+K" };
        SettingsViewModel vm = fake.CreateVm();
        using var service = CreateService(vm, static () => Array.Empty<ushort>());
        service.Sync();

        service.Matcher.Process(D(VK_LCONTROL, device: Kb1));
        service.HandleInputDeviceChange((IntPtr)1, Kb2); // GIDC_ARRIVAL: no-op
        Assert.Equal(RawKeyActionKind.TriggerCenter, service.Matcher.Process(D(VK_K, device: Kb1)).Kind);

        string? failureDetail = null;
        using var failing = new RawKeyboardService(
            IntPtr.Zero, vm, static () => { }, detail => failureDetail = detail,
            static _ => false, static () => Array.Empty<ushort>());
        failing.Sync();
        Assert.False(failing.IsRegistered);
        Assert.Contains("registration failed", failureDetail);
    }
}
