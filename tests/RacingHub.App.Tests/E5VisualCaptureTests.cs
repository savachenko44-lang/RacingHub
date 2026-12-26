using System.IO;
using FFBeast.Core.Protocol;
using RacingHub.App.Tests.VisualVerification;

namespace RacingHub.App.Tests;

/// <summary>E5: real WPF screenshot matrix for Periphery (Light/PRO, RU/EN,
/// every tab, enlarged and disconnected) and Pedals (0/intermediate/100%
/// pressure, RU/EN, minimum and enlarged windows). Rendering uses only the
/// test-only fake HID and fake pedal links with temporary paths.</summary>
[Collection("WpfSta")]
public sealed class E5VisualCaptureTests
{
    private static void EnablePeripheryTabs(FakeHidChannel channel)
    {
        channel.Visible[(FieldId.PinMode, 0)] = 1; // Generic button
        channel.Visible[(FieldId.PinMode, 1)] = 2; // Analog
        channel.Visible[(FieldId.ExtensionMode, 0)] = 1; // Custom shift registers
    }

    [Fact]
    public void RenderE5Matrix_PeripheryAndPedals_RuEn_AllStates()
    {
        StaTestHost.Run(() =>
        {
            var results = new List<VisualRenderResult>();

            foreach (string language in new[] { "ru", "en" })
            {
                // Light: only the Z0 surface (no tabs).
                results.Add(WpfVisualHarness.Render(new VisualScenario(
                    VisualLicense.Light, language, "periphery", null,
                    Stage: "E5", PeripheryTab: "z0")));

                // PRO: every periphery tab, connected.
                foreach (string tab in new[] { "gpio", "spi", "buttons", "axes" })
                {
                    results.Add(WpfVisualHarness.Render(new VisualScenario(
                        VisualLicense.Pro, language, "periphery", null,
                        Stage: "E5",
                        PeripheryTab: tab,
                        ConfigureChannel: tab is "buttons" or "axes" ? EnablePeripheryTabs : null)));
                }

                // Disconnected PRO: page stays readable, tabs remain visible/disabled per rules.
                results.Add(WpfVisualHarness.Render(new VisualScenario(
                    VisualLicense.Pro, language, "periphery", null,
                    Stage: "E5", PeripheryTab: "gpio", Disconnected: true)));

                // Disconnected Light: page stays readable with a visible selected tab.
                results.Add(WpfVisualHarness.Render(new VisualScenario(
                    VisualLicense.Light, language, "periphery", null,
                    Stage: "E5", PeripheryTab: "gpio", Disconnected: true)));

                // Pedals: 0%, intermediate and 100%.
                foreach ((int brake, int gas) in new[] { (0, 0), (37, 64), (100, 100) })
                {
                    results.Add(WpfVisualHarness.Render(new VisualScenario(
                        VisualLicense.Pro, language, "pedals", null,
                        Stage: "E5",
                        WithPedals: true,
                        PedalBrakePercent: brake,
                        PedalGasPercent: gas)));
                }
            }

            // Enlarged window: adaptive periphery typography and pedal graph stretch.
            results.Add(WpfVisualHarness.Render(new VisualScenario(
                VisualLicense.Pro, "ru", "periphery", null,
                WidthDip: 1600, HeightDip: 900,
                Stage: "E5", PeripheryTab: "gpio",
                ConfigureChannel: EnablePeripheryTabs)));
            results.Add(WpfVisualHarness.Render(new VisualScenario(
                VisualLicense.Pro, "ru", "periphery", null,
                WidthDip: 1600, HeightDip: 900,
                Stage: "E5", PeripheryTab: "buttons",
                ConfigureChannel: EnablePeripheryTabs)));
            results.Add(WpfVisualHarness.Render(new VisualScenario(
                VisualLicense.Pro, "ru", "pedals", null,
                WidthDip: 1600, HeightDip: 900,
                Stage: "E5",
                WithPedals: true, PedalBrakePercent: 37, PedalGasPercent: 64)));

            Assert.Equal(23, results.Count);
            Assert.Equal(23, results.Select(r => Path.GetFileName(r.FilePath))
                .Distinct(StringComparer.OrdinalIgnoreCase).Count());
            Assert.All(results, r =>
            {
                Assert.True(File.Exists(r.FilePath));
                Assert.True(r.FileSizeBytes > 5000, $"render too small: {r.FilePath}");
            });
        });
    }
}
