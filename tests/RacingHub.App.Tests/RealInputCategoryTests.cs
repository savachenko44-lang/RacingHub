using System.Reflection;

namespace RacingHub.App.Tests;

/// <summary>
/// Guards the mandatory real-OS/real-input test category. GitHub-hosted CI
/// excludes Category=RealInput (it has no interactive desktop of the required
/// size); full local regression still runs them, and a mis-tagged or untagged
/// real-input test would silently drop out of CI coverage reporting.
/// </summary>
public sealed class RealInputCategoryTests
{
    private static readonly string[] ExpectedRealInputTests =
    [
        "E3MainPageTests.MainPage_MotionRangeBox_FreeCardClick_CommitsOnce_AndClearsFocus",
        "E3MainPageTests.MainPage_MotionRangeBox_RealMouseHitAndKeyboardEntry_UpdatesSliderAndDevice",
        "E6GamesTests.InlineControls_BindToggleRevokeReplaceAndUnlink_UseExistingGuardedFlows",
        "E6GamesTests.PowerLimitCheckBox_RealMouseAndKeyboard_GrantRevoke_NoStuckCaptureOrPressedState",
        "E6GamesTests.RealComboBox_Assignment_PersistsToAppSettingsStore_AndRestoresAfterRestart",
        "E6GamesTests.RealComboBox_MouseDownHold_SelectionCommitsToBinding",
        "E6GamesTests.RealComboBoxUserSelection_AssignsReplacesAndReassignsAfterUnlink",
        "E6GamesTests.UnboundGame_ComboPlaceholder_HidesDuringDialog_AndRestoresOnCancel_ReassignReplaceUnlink",
    ];

    [Fact]
    public void RealInputTrait_CoversExactlyTheMandatoryRealOsTests()
    {
        string[] actual = typeof(E3MainPageTests).Assembly
            .GetTypes()
            .SelectMany(type => type.GetMethods(
                BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            .Where(method => method.GetCustomAttributes<TraitAttribute>(inherit: true)
                .Any(attr => attr.Name == "Category" && attr.Value == "RealInput"))
            .Select(method => $"{method.DeclaringType!.Name}.{method.Name}")
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(
            ExpectedRealInputTests.OrderBy(name => name, StringComparer.Ordinal).ToArray(),
            actual);
    }
}
