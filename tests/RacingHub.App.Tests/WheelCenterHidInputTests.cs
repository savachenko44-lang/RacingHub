using RacingHub.App.Input;
using RacingHub.App.Settings;
using RacingHub.App.ViewModels;

namespace RacingHub.App.Tests;

/// <summary>
/// E16.4: Raw Input HID button layer — pure cap expansion / report merging /
/// stable device-id building, the button state machine (clean fronts only,
/// one-shot hold, capture gating, parse-error and removal recovery), the
/// registration lifecycle seam and the view-model display mapping. No OS
/// input injection, no hardware access.
/// </summary>
public sealed class WheelCenterHidInputTests
{
    private const string WheelId = "hid:0483:5757:0001:0004:0A1B2C";

    private static readonly IntPtr Dev1 = new(0x10062);
    private static readonly IntPtr Dev2 = new(0x10069);

    private static HashSet<int> Down(params int[] buttons) => new(buttons);

    private static WheelHidButtonMatcher Matcher(
        string? assignmentId = null,
        int? assignmentButton = null,
        WheelCenterCaptureKind capture = WheelCenterCaptureKind.None)
    {
        return new WheelHidButtonMatcher
        {
            CaptureKind = capture,
            AssignmentDeviceId = assignmentId,
            AssignmentButton = assignmentButton,
        };
    }

    // ---- Cap expansion / report merging / identity ----

    [Fact]
    public void ExpandButtonDataIndices_RangesSinglesAndPageFilter()
    {
        var caps = new[]
        {
            new HidButtonCapInfo(0x09, true, 0, 30, 1),    // 720S-style range
            new HidButtonCapInfo(0x09, false, 40, 40, 1),  // single button
            new HidButtonCapInfo(0x01, true, 100, 102, 1), // axes page: ignored
            new HidButtonCapInfo(0x09, true, 50, 49, 1),   // invalid range: ignored
        };

        HashSet<int> indices = RawHidButtonMap.ExpandButtonDataIndices(caps);

        Assert.Contains(0, indices);
        Assert.Contains(30, indices);
        Assert.Contains(40, indices);
        Assert.DoesNotContain(31, indices);
        Assert.DoesNotContain(100, indices);
        Assert.DoesNotContain(50, indices);
        Assert.Equal(32, indices.Count);
    }

    [Fact]
    public void MergeReportDownButtons_RefreshesOnlyThatReportId()
    {
        var byIndex = new Dictionary<int, byte> { [0] = 1, [1] = 1, [5] = 2, [6] = 2 };

        HashSet<int> afterFirst = RawHidButtonMap.MergeReportDownButtons(
            Down(0, 5), byIndex, Down(1), reportId: 1);
        Assert.Equal(new HashSet<int> { 1, 5 }, afterFirst);

        HashSet<int> afterSecond = RawHidButtonMap.MergeReportDownButtons(
            afterFirst, byIndex, Down(), reportId: 2);
        Assert.Equal(new HashSet<int> { 1 }, afterSecond);
    }

    [Fact]
    public void TryBuildDeviceId_PathWithSerial_AndFailClosedCases()
    {
        const string path = @"\\?\HID#VID_0483&PID_5757&MI_00#0a1b2c#{4d1e55b2-f16f-11cf-88cb-001111000030}";

        Assert.True(RawHidButtonMap.TryBuildDeviceId(0x0483, 0x5757, 0x01, 0x04, path, out string id));
        Assert.Equal("hid:0483:5757:0001:0004:0A1B2C", id);

        Assert.False(RawHidButtonMap.TryBuildDeviceId(0x0483, 0x5757, 0x01, 0x04, null, out _));
        Assert.False(RawHidButtonMap.TryBuildDeviceId(0x0483, 0x5757, 0x01, 0x04, "no-separators", out _));
        Assert.False(RawHidButtonMap.TryBuildDeviceId(0x0483, 0x5757, 0x01, 0x04, @"\\?\HID#VID_0483#", out _));
    }

    [Fact]
    public void TryBuildDeviceId_LongInstance_HashedWithinLimitAndDeterministic()
    {
        string path = @"\\?\HID#VID_0483&PID_5757#"
            + new string('a', 200)
            + @"#{4d1e55b2-f16f-11cf-88cb-001111000030}";

        Assert.True(RawHidButtonMap.TryBuildDeviceId(0x0483, 0x5757, 0x01, 0x04, path, out string first));
        Assert.True(RawHidButtonMap.TryBuildDeviceId(0x0483, 0x5757, 0x01, 0x04, path, out string second));

        Assert.True(first.Length <= 128);
        Assert.Equal(first, second);
    }

    // E16.4-Fix1 regression: RID_DEVICE_INFO is 32 bytes (header + largest
    // union member). A 24-byte buffer (HID member only) made
    // GetRawInputDeviceInfo fail with ERROR_INSUFFICIENT_BUFFER on real
    // hardware, so no device could ever be identified or decoded.
    [Fact]
    public void RidDeviceInfoBuffer_MatchesWindowsRequiredSize()
    {
        Assert.Equal(32, RawHidService.RidDeviceInfoSize);
    }

    // E16.4-Fix2: display-name source priority — friendly name, then the
    // bus-reported product description, then the generic device description;
    // all blank/absent yields null so the caller keeps the VID/PID fallback.
    [Fact]
    public void PickDisplayName_FirstNonBlankWins_AndNullWhenAllAbsent()
    {
        Assert.Equal("720S GT3", RawHidService.PickDisplayName(null, " 720S GT3 ", "HID-compliant game controller"));
        Assert.Equal("Friendly", RawHidService.PickDisplayName(" Friendly ", "720S GT3"));
        Assert.Equal("Generic", RawHidService.PickDisplayName(" ", null, "Generic"));
        Assert.Null(RawHidService.PickDisplayName(null, " ", ""));
        Assert.Null(RawHidService.PickDisplayName());
    }

    // ---- Capture gating ----

    [Fact]
    public void Capture_CleanFront_FeedsOncePerPress()
    {
        WheelHidButtonMatcher m = Matcher(capture: WheelCenterCaptureKind.Controller);

        Assert.Equal(RawHidActionKind.None, m.ProcessSnapshot(Dev1, WheelId, true, Down()).Kind);
        RawHidAction feed = m.ProcessSnapshot(Dev1, WheelId, true, Down(3));
        Assert.Equal(RawHidActionKind.FeedCapture, feed.Kind);
        Assert.Equal(WheelId, feed.DeviceId);
        Assert.Equal(3, feed.Button);
        Assert.Equal(RawHidActionKind.None, m.ProcessSnapshot(Dev1, WheelId, true, Down(3)).Kind);

        m.ProcessSnapshot(Dev1, WheelId, true, Down());
        Assert.Equal(RawHidActionKind.FeedCapture, m.ProcessSnapshot(Dev1, WheelId, true, Down(4)).Kind);
    }

    [Fact]
    public void Capture_MultipleButtons_NoFeed()
    {
        WheelHidButtonMatcher m = Matcher(capture: WheelCenterCaptureKind.Controller);

        m.ProcessSnapshot(Dev1, WheelId, true, Down());
        Assert.Equal(RawHidActionKind.None, m.ProcessSnapshot(Dev1, WheelId, true, Down(1, 2)).Kind);
        Assert.Equal(RawHidActionKind.None, m.ProcessSnapshot(Dev1, WheelId, true, Down(1)).Kind);

        m.ProcessSnapshot(Dev1, WheelId, true, Down());
        Assert.Equal(RawHidActionKind.FeedCapture, m.ProcessSnapshot(Dev1, WheelId, true, Down(2)).Kind);
    }

    [Fact]
    public void Capture_ButtonHeldBeforeCapture_NoFeedUntilReleaseAndRepress()
    {
        WheelHidButtonMatcher m = Matcher();
        m.ProcessSnapshot(Dev1, WheelId, true, Down());
        m.ProcessSnapshot(Dev1, WheelId, true, Down(7));

        m.CaptureKind = WheelCenterCaptureKind.Controller;
        Assert.Equal(RawHidActionKind.None, m.ProcessSnapshot(Dev1, WheelId, true, Down(7)).Kind);

        m.ProcessSnapshot(Dev1, WheelId, true, Down());
        Assert.Equal(RawHidActionKind.FeedCapture, m.ProcessSnapshot(Dev1, WheelId, true, Down(7)).Kind);
    }

    // ---- Trigger hold ----

    [Fact]
    public void Trigger_CleanFront_BeginsOnce_ReleasesOnUp()
    {
        WheelHidButtonMatcher m = Matcher(WheelId, 0);

        Assert.Equal(RawHidActionKind.None, m.ProcessSnapshot(Dev1, WheelId, true, Down()).Kind);
        Assert.Equal(RawHidActionKind.BeginHold, m.ProcessSnapshot(Dev1, WheelId, true, Down(0)).Kind);
        Assert.Equal(RawHidActionKind.None, m.ProcessSnapshot(Dev1, WheelId, true, Down(0)).Kind);
        Assert.Equal(RawHidActionKind.ReleaseHold, m.ProcessSnapshot(Dev1, WheelId, true, Down()).Kind);
        Assert.Equal(RawHidActionKind.BeginHold, m.ProcessSnapshot(Dev1, WheelId, true, Down(0)).Kind);
    }

    [Fact]
    public void Trigger_OtherButtonFirst_NoBeginWhenAssignedPressedSecond()
    {
        WheelHidButtonMatcher m = Matcher(WheelId, 0);

        m.ProcessSnapshot(Dev1, WheelId, true, Down());
        Assert.Equal(RawHidActionKind.None, m.ProcessSnapshot(Dev1, WheelId, true, Down(2)).Kind);
        Assert.Equal(RawHidActionKind.None, m.ProcessSnapshot(Dev1, WheelId, true, Down(0, 2)).Kind);
        Assert.Equal(RawHidActionKind.None, m.ProcessSnapshot(Dev1, WheelId, true, Down(2)).Kind);

        m.ProcessSnapshot(Dev1, WheelId, true, Down());
        Assert.Equal(RawHidActionKind.BeginHold, m.ProcessSnapshot(Dev1, WheelId, true, Down(0)).Kind);
    }

    [Fact]
    public void Trigger_HeldAtFirstSnapshot_NoBeginUntilAllUpThenRepress()
    {
        WheelHidButtonMatcher m = Matcher(WheelId, 0);

        Assert.Equal(RawHidActionKind.None, m.ProcessSnapshot(Dev1, WheelId, true, Down(0)).Kind);
        Assert.Equal(RawHidActionKind.None, m.ProcessSnapshot(Dev1, WheelId, true, Down(0)).Kind);

        m.ProcessSnapshot(Dev1, WheelId, true, Down());
        Assert.Equal(RawHidActionKind.BeginHold, m.ProcessSnapshot(Dev1, WheelId, true, Down(0)).Kind);
    }

    [Fact]
    public void Trigger_IneligibleOrKeyboardCapture_NoBegin()
    {
        WheelHidButtonMatcher ambiguous = Matcher(WheelId, 0);
        ambiguous.ProcessSnapshot(Dev1, WheelId, false, Down());
        Assert.Equal(RawHidActionKind.None, ambiguous.ProcessSnapshot(Dev1, WheelId, false, Down(0)).Kind);

        WheelHidButtonMatcher keyboardCapture = Matcher(WheelId, 0, WheelCenterCaptureKind.Keyboard);
        keyboardCapture.ProcessSnapshot(Dev1, WheelId, true, Down());
        Assert.Equal(RawHidActionKind.None, keyboardCapture.ProcessSnapshot(Dev1, WheelId, true, Down(0)).Kind);

        WheelHidButtonMatcher otherDevice = Matcher(WheelId, 0);
        otherDevice.ProcessSnapshot(Dev2, "hid:OTHER", true, Down());
        Assert.Equal(RawHidActionKind.None, otherDevice.ProcessSnapshot(Dev2, "hid:OTHER", true, Down(0)).Kind);
    }

    [Fact]
    public void ParseError_ReleasesHold_AndRequiresConfirmedRelease()
    {
        WheelHidButtonMatcher m = Matcher(WheelId, 0);
        m.ProcessSnapshot(Dev1, WheelId, true, Down());
        m.ProcessSnapshot(Dev1, WheelId, true, Down(0));

        Assert.Equal(RawHidActionKind.ReleaseHold, m.ProcessError(Dev1).Kind);
        Assert.Equal(RawHidActionKind.None, m.ProcessSnapshot(Dev1, WheelId, true, Down(0)).Kind);

        m.ProcessSnapshot(Dev1, WheelId, true, Down());
        Assert.Equal(RawHidActionKind.BeginHold, m.ProcessSnapshot(Dev1, WheelId, true, Down(0)).Kind);
    }

    [Fact]
    public void Removal_ReleasesHold_ReconnectWithButtonHeldWaitsForRelease()
    {
        WheelHidButtonMatcher m = Matcher(WheelId, 0);
        m.ProcessSnapshot(Dev1, WheelId, true, Down());
        m.ProcessSnapshot(Dev1, WheelId, true, Down(0));

        Assert.Equal(RawHidActionKind.ReleaseHold, m.RemoveDevice(Dev1).Kind);
        Assert.Equal(RawHidActionKind.None, m.ProcessSnapshot(Dev1, WheelId, true, Down(0)).Kind);

        m.ProcessSnapshot(Dev1, WheelId, true, Down());
        Assert.Equal(RawHidActionKind.BeginHold, m.ProcessSnapshot(Dev1, WheelId, true, Down(0)).Kind);
    }

    [Fact]
    public void RefreshContext_CaptureStartOrAssignmentClear_ReleasesHold()
    {
        WheelHidButtonMatcher captureStart = Matcher(WheelId, 0);
        captureStart.ProcessSnapshot(Dev1, WheelId, true, Down());
        captureStart.ProcessSnapshot(Dev1, WheelId, true, Down(0));
        captureStart.CaptureKind = WheelCenterCaptureKind.Controller;
        Assert.Equal(RawHidActionKind.ReleaseHold, captureStart.RefreshContext().Kind);

        WheelHidButtonMatcher cleared = Matcher(WheelId, 0);
        cleared.ProcessSnapshot(Dev1, WheelId, true, Down());
        cleared.ProcessSnapshot(Dev1, WheelId, true, Down(0));
        cleared.AssignmentButton = null;
        cleared.AssignmentDeviceId = null;
        Assert.Equal(RawHidActionKind.ReleaseHold, cleared.RefreshContext().Kind);
    }

    // ---- Service registration lifecycle (override seam, no OS calls) ----

    [Fact]
    public void Service_SyncRegistersOnlyWhileAssignedOrCapturing()
    {
        var calls = new List<bool>();
        var vm = new SettingsViewModel(new AppSettings
        {
            Language = "en",
            WheelCenterControllerDeviceId = "hid:1",
            WheelCenterControllerButton = 2,
        }, null, (_, _, _) => true);
        using var service = new RawHidService(
            IntPtr.Zero, vm, () => { }, () => { }, null,
            unregister =>
            {
                calls.Add(unregister);
                return true;
            });

        service.Sync();
        Assert.True(service.IsRegistered);
        service.Sync();
        Assert.Equal(new[] { false }, calls);

        Assert.True(vm.CanClearControllerAssignment);
        vm.ClearControllerAssignmentCommand.Execute(null);
        service.Sync();

        Assert.False(service.IsRegistered);
        Assert.Equal(new[] { false, true }, calls);
    }

    // ---- View-model display mapping ----

    [Fact]
    public void ViewModel_ButtonDisplayIsOneBased_NameSuffixFollowsAssignment()
    {
        var vm = new SettingsViewModel(new AppSettings
        {
            Language = "en",
            WheelCenterControllerDeviceId = "device-1",
            WheelCenterControllerButton = 5,
        }, null, (_, _, _) => true);

        Assert.Equal(6, vm.WheelCenterControllerButtonDisplay);
        Assert.Null(vm.WheelCenterControllerNameSuffix);

        vm.SetWheelCenterControllerDeviceName("other-device", "Other Wheel");
        Assert.Null(vm.WheelCenterControllerDeviceName);

        vm.SetWheelCenterControllerDeviceName("device-1", "Fanatec Wheel");
        Assert.Equal("Fanatec Wheel", vm.WheelCenterControllerDeviceName);
        Assert.Equal(" — Fanatec Wheel", vm.WheelCenterControllerNameSuffix);

        vm.ClearControllerAssignmentCommand.Execute(null);
        Assert.Null(vm.WheelCenterControllerButtonDisplay);
        Assert.Null(vm.WheelCenterControllerNameSuffix);
    }
}
