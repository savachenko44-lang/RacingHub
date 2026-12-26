using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FFBeast.Core.Protocol;
using FFBeast.Core.Settings;
using RacingHub.App.Settings;
using RacingHub.App.ViewModels;
using RacingHub.App.Views;
using RacingHub.App.Views.Controls;
using RacingHub.App.Tests.VisualVerification;

namespace RacingHub.App.Tests;

/// <summary>E6 real WPF screenshot matrix for Profiles (Presets/Games) in
/// RU/EN, Light/PRO, connected/disconnected, empty, long names and enlarged
/// window; uses only fake HID and temporary paths.</summary>
[Collection("WpfSta")]
public sealed class E6VisualVerificationTests
{
    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
            {
                yield return match;
            }

            foreach (T nested in Descendants<T>(child))
            {
                yield return nested;
            }
        }
    }

    private static DevicePreset QuickPreset(string name, long motion, long total, long power)
        => DevicePreset.Create(Guid.NewGuid(), name,
        [
            new(FieldId.MotionRange, motion),
            new(FieldId.TotalEffectStrength, total),
            new(FieldId.IntegratedSpringStrength, 0),
            new(FieldId.StaticDampeningStrength, 2),
            new(FieldId.DynamicDampeningStrength, 12),
            new(FieldId.SoftStopRange, 10),
            new(FieldId.SoftStopStrength, 100),
            new(FieldId.SoftStopDampeningStrength, 0),
            new(FieldId.DirectXSpringStrength, 0),
            new(FieldId.DirectXConstantStrength, 100),
            new(FieldId.DirectXPeriodicStrength, 30),
            new(FieldId.DirectXConstantDirection, -1),
            new(FieldId.PowerLimit, power),
        ]);

    private sealed record Seed(
        string Language,
        DevicePreset Active,
        DevicePreset Differing,
        DevicePreset Extra,
        AppSettings SettingsWithGames,
        AppSettings EmptySettings,
        string DummyExe);

    private static Seed CreateSeed(string language, string dummyExe)
    {
        bool ru = language == "ru";
        DevicePreset active = QuickPreset(ru ? "GT3 — базовая настройка" : "GT3 — base setup", 540, 100, 50);
        DevicePreset differing = QuickPreset(
            ru ? "Нюрбургринг 24 часа — выносливость" : "Nürburgring 24 Hours — Endurance",
            900, 75, 80);
        DevicePreset extra = QuickPreset(
            ru ? "Чемпионат по выносливости — очень длинное название пресета 2026"
               : "Endurance Prototype Championship With A Very Long Preset Name 2026",
            1080, 95, 100);

        var games = new List<GameEntry>
        {
            new()
            {
                Id = Guid.NewGuid(),
                Name = ru ? "Le Mans Ultimate" : "Le Mans Ultimate",
                ExecutablePath = dummyExe,
                PresetId = active.Id,
                PowerLimitConsentPresetId = active.Id,
                PowerLimitConsentValue = 50,
            },
            new()
            {
                Id = Guid.NewGuid(),
                Name = ru ? "Assetto Corsa Competizione — гонка на выносливость 24 часа"
                          : "Assetto Corsa Competizione — 24 Hours Endurance Race",
                ExecutablePath = @"C:\Games\missing\acc.exe",
                PresetId = differing.Id,
            },
            new()
            {
                Id = Guid.NewGuid(),
                Name = ru ? "iRacing — длинное имя для проверки строки" : "iRacing — long row layout check",
                ExecutablePath = @"C:\Games\missing\iracing.exe",
                PresetId = extra.Id,
            },
        };

        return new Seed(
            language,
            active,
            differing,
            extra,
            new AppSettings { Language = language, Games = games },
            new AppSettings { Language = language, Games = [] },
            dummyExe);
    }

    private static void SeedPresets(MainViewModel vm, Seed seed)
    {
        vm.Presets.ReplacePresets([seed.Active, seed.Differing, seed.Extra], seed.Differing.Id);
    }

    private static Rect BoundsIn(FrameworkElement element, Visual ancestor)
    {
        GeneralTransform transform = element.TransformToAncestor(ancestor);
        return transform.TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
    }

    [Fact]
    public void RenderE6Matrix_ProfilesPresetsAndGames_RuEn_AllStates()
    {
        StaTestHost.Run(() =>
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "RacingHub-E6-visual-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            string dummyExe = Path.Combine(tempDir, "Dummy Racing Game.exe");
            string sourceExe = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System),
                "notepad.exe");
            Assert.True(File.Exists(sourceExe));
            File.Copy(sourceExe, dummyExe);

            try
            {
                var results = new List<VisualRenderResult>();

                void RenderScenario(
                    VisualLicense license,
                    string language,
                    string tab,
                    int width,
                    int height,
                    bool disconnected,
                    bool empty,
                    Seed seed)
                {
                    string state = disconnected ? "disconnected" : empty ? "empty" : "connected";
                    string fileName = $"e6-{(license == VisualLicense.Pro ? "pro" : "light")}-{language}-profiles-{tab}-{state}-{width}x{height}.png";
                    var scenario = new VisualScenario(
                        license,
                        language,
                        "profiles",
                        null,
                        WidthDip: width,
                        HeightDip: height,
                        Stage: "E6",
                        FileName: fileName,
                        ProfilesTab: tab,
                        Disconnected: disconnected,
                        InitialSettings: empty ? seed.EmptySettings : seed.SettingsWithGames,
                        Configure: empty ? null : vm => SeedPresets(vm, seed));

                    results.Add(WpfVisualHarness.Render(scenario, ctx =>
                    {
                        var profiles = Assert.Single(Descendants<ProfilesPage>(ctx.Window));
                        Assert.True(profiles.ActualWidth > 800 && profiles.ActualHeight > 500);
                        TabButton[] tabs = Descendants<TabButton>(profiles).ToArray();
                        Assert.Equal(2, tabs.Length);
                        Assert.All(tabs, t =>
                        {
                            Rect bounds = BoundsIn(t, ctx.Window);
                            Assert.True(bounds.Left >= 0 && bounds.Right <= ctx.Window.ActualWidth + 1);
                        });
                        Assert.Equal(tab == "presets", tabs[0].IsSelected);
                        Assert.Equal(tab == "games", tabs[1].IsSelected);

                        if (tab == "presets")
                        {
                            PresetsPage page = Assert.Single(Descendants<PresetsPage>(ctx.Window));
                            ListBox list = Descendants<ListBox>(page).Single(l => l.Name == "PresetList");
                            Assert.True(list.ActualHeight > 150 && list.ActualWidth > 200);
                            TextBox search = Descendants<TextBox>(page).Single(t => t.Name == "PresetSearchBox");
                            Assert.True(search.ActualWidth > 150 && search.ActualHeight > 25);
                            Assert.Equal(13, ctx.Vm.Presets.Rows.Count);
                            if (!empty)
                            {
                                if (!disconnected)
                                {
                                    Assert.Contains(ctx.Vm.Presets.Rows, r => r.IsDiffering);
                                }

                                Assert.NotEqual(
                                    ((SolidColorBrush)Application.Current!.FindResource("ActiveSurfaceBrush")).Color,
                                    ((SolidColorBrush)Application.Current!.FindResource("SurfaceRaisedBrush")).Color);
                            }

                            Assert.DoesNotContain(Descendants<TextBlock>(page).Where(t => t.IsVisible),
                                t => t.Text.Contains("Differing parameters", StringComparison.OrdinalIgnoreCase)
                                     || t.Text.Contains("Число различий", StringComparison.OrdinalIgnoreCase));
                            Assert.DoesNotContain(Descendants<Button>(page),
                                b => Equals(b.Content, "…") || Equals(b.Content, "⋯"));
                            if (!empty && !disconnected && width == 1280 && height == 720)
                            {
                                var compareScroll = (ScrollViewer)page.FindName("PresetCompareScroll")!;
                                Assert.True(compareScroll.ScrollableHeight <= 1.0,
                                    $"13 compare rows should fit without scrolling at 1280x720: scrollable={compareScroll.ScrollableHeight:0.0}");
                                Assert.True(ctx.Vm.PresetRowHeight >= 20.0,
                                    $"compare row spacing must be increased: {ctx.Vm.PresetRowHeight}");
                            }

                            if (disconnected && !empty)
                            {
                                Assert.All(ctx.Vm.Presets.Rows, r => Assert.Equal("—", r.BaseText));
                            }
                        }
                        else
                        {
                            GamesPage page = Assert.Single(Descendants<GamesPage>(ctx.Window));
                            Assert.NotNull(page.FindName("AutoProfilesToggle"));
                            Grid[] rows = Descendants<Grid>(page)
                                .Where(g => g.ContextMenu is not null && g.DataContext is GameListItemViewModel)
                                .ToArray();
                            Assert.Equal(ctx.Vm.Games.Items.Count, rows.Length);
                            var comboWidths = new List<double>();
                            var unlinkRights = new List<double>();
                            var checkboxLefts = new List<double>();
                            foreach (Grid row in rows)
                            {
                                ComboBox combo = Descendants<ComboBox>(row).Single(c => c.Name == "GamePresetCombo");
                                Assert.True(combo.ActualWidth >= 320 && combo.ActualHeight >= 28,
                                    $"preset selector too narrow: {combo.ActualWidth:0.0}");
                                Assert.InRange(combo.ActualWidth, ctx.Vm.GamePresetSelectorWidth - 1, ctx.Vm.GamePresetSelectorWidth + 1);
                                comboWidths.Add(combo.ActualWidth);

                                Button unlink = Descendants<Button>(row).Single(b => b.Name == "UnlinkPresetButton");
                                Assert.Equal(34, unlink.ActualWidth, 1);
                                Assert.Equal(combo.ActualHeight, unlink.ActualHeight, 1);
                                Assert.Equal(ctx.Vm.Loc["Page_Games_UnlinkPreset"], unlink.ToolTip?.ToString());
                                Assert.Equal(ctx.Vm.Loc["Page_Games_UnlinkPreset"],
                                    System.Windows.Automation.AutomationProperties.GetName(unlink));

                                CheckBox checkBox = Descendants<CheckBox>(row)
                                    .Single(c => c.Name == "PowerLimitConsentCheckBox");
                                Assert.True(checkBox.ActualWidth > 150 && checkBox.ActualHeight > 0);
                                Assert.Equal(ctx.Vm.Loc["Page_Games_AllowPowerLimit"], checkBox.Content?.ToString());
                                Assert.DoesNotContain(Descendants<TextBlock>(row).Where(t => t.IsVisible),
                                    t => t.Text is "Вкл" or "Выкл" or "On" or "Off");

                                Rect rowBounds = BoundsIn(row, ctx.Window);
                                Rect comboBounds = BoundsIn(combo, ctx.Window);
                                Rect unlinkBounds = BoundsIn(unlink, ctx.Window);
                                Rect checkBounds = BoundsIn(checkBox, ctx.Window);
                                Assert.True(comboBounds.Right <= rowBounds.Right + 1);
                                Assert.True(unlinkBounds.Right <= rowBounds.Right + 1);
                                Assert.True(checkBounds.Right <= rowBounds.Right + 1);
                                Assert.InRange(unlinkBounds.Left - comboBounds.Right, 7.5, 8.5);
                                Assert.InRange(Math.Abs((unlinkBounds.Top + unlinkBounds.Height / 2)
                                                        - (comboBounds.Top + comboBounds.Height / 2)), 0, 1);
                                Assert.InRange(Math.Abs(checkBounds.Left - comboBounds.Left), 0, 1);

                                System.Windows.Shapes.Path unlinkIcon = Descendants<System.Windows.Shapes.Path>(unlink)
                                    .Single(p => ReferenceEquals(p.Data, Application.Current!.FindResource("UnlinkGeometry")));
                                Rect iconBounds = BoundsIn(unlinkIcon, ctx.Window);
                                Assert.InRange(Math.Abs((iconBounds.Left + iconBounds.Width / 2)
                                                        - (unlinkBounds.Left + unlinkBounds.Width / 2)), 0, 1);
                                Assert.InRange(Math.Abs((iconBounds.Top + iconBounds.Height / 2)
                                                        - (unlinkBounds.Top + unlinkBounds.Height / 2)), 0, 1);

                                unlinkRights.Add(unlinkBounds.Right);
                                checkboxLefts.Add(checkBounds.Left);
                            }

                            Assert.All(comboWidths, w => Assert.Equal(comboWidths[0], w, 1));
                            if (unlinkRights.Count > 0)
                            {
                                Assert.All(unlinkRights, r => Assert.Equal(unlinkRights[0], r, 1));
                                Assert.All(checkboxLefts, l => Assert.Equal(checkboxLefts[0], l, 1));
                            }

                            if (!empty && !disconnected)
                            {
                                GameListItemViewModel iconGame = ctx.Vm.Games.Items
                                    .Single(g => g.ExecutablePath == dummyExe);
                                Assert.True(iconGame.HasIcon, "dummy EXE icon was not extracted within render pump");
                            }

                            if (empty)
                            {
                                TextBlock emptyText = Descendants<TextBlock>(page)
                                    .Single(t => t.Text == ctx.Vm.Loc["Settings_Games_Empty"]);
                                Assert.Equal(Visibility.Visible, emptyText.Visibility);
                            }
                        }
                    }));
                }

                foreach (string language in new[] { "ru", "en" })
                {
                    Seed seed = CreateSeed(language, dummyExe);
                    foreach (VisualLicense license in new[] { VisualLicense.Light, VisualLicense.Pro })
                    {
                        RenderScenario(license, language, "presets", 1280, 720, false, false, seed);
                        RenderScenario(license, language, "games", 1280, 720, false, false, seed);
                    }

                    RenderScenario(VisualLicense.Pro, language, "presets", 1600, 900, false, false, seed);
                    RenderScenario(VisualLicense.Pro, language, "games", 1600, 900, false, false, seed);
                }

                Seed ruSeed = CreateSeed("ru", dummyExe);
                RenderScenario(VisualLicense.Pro, "ru", "presets", 1280, 720, true, false, ruSeed);
                RenderScenario(VisualLicense.Pro, "ru", "games", 1280, 720, true, false, ruSeed);
                RenderScenario(VisualLicense.Pro, "ru", "presets", 1280, 720, false, true, ruSeed);
                RenderScenario(VisualLicense.Pro, "ru", "games", 1280, 720, false, true, ruSeed);

                Assert.Equal(16, results.Count);
                Assert.Equal(16, results.Select(r => r.FilePath).Distinct(StringComparer.OrdinalIgnoreCase).Count());
                Assert.All(results, r =>
                {
                    Assert.True(File.Exists(r.FilePath));
                    Assert.True(r.FileSizeBytes > 5000, $"render too small: {r.FilePath}");
                });
            }
            finally
            {
                try { Directory.Delete(tempDir, recursive: true); } catch (IOException) { }
            }
        });
    }
}
