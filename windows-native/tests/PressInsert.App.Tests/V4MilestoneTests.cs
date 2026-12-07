using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using PressInsert.App.Localization;
using PressInsert.App.Services;
using PressInsert.App.Themes;
using PressInsert.App.ViewModels;
using PressInsert.App.Views;
using PressInsert.Core.Contracts;
using Xunit;
using AppThemeMode = PressInsert.Core.Contracts.ThemeMode;

namespace PressInsert.App.Tests;

[Collection("WpfSta")]
public sealed class V4MilestoneTests(WpfStaTestHost host)
{
    private static (MainViewModel Vm, ThemeManager Theme, LocalizationService Loc, SoundFeedbackService Sound, ThumbnailLoader Thumbs, TemplateSessionMemory Memory)
        CreateVmStack(TestAppServices services)
    {
        var loc = new LocalizationService();
        loc.ApplyLocale("zh-CN");
        var theme = new ThemeManager(services.DwmHelper, services.Logger);
        theme.Apply(AppThemeMode.Light, AppSkin.Original);
        var sound = new SoundFeedbackService(services.Logger) { IsEnabled = false };
        var thumbs = new ThumbnailLoader();
        var memory = new TemplateSessionMemory();
        var vm = new MainViewModel(services, theme, loc, sound, thumbs, memory, services.Logger);
        vm.Initialize();
        return (vm, theme, loc, sound, thumbs, memory);
    }

    [Fact]
    public void StartupOptions_CliArgs_ManualLaunchAlwaysShows_OnlyAutostartOrMinimizedHide()
    {
        // Manual launch (empty args) MUST ALWAYS show MainWindow even when StartMinimized == true!
        Assert.False(StartupOptions.ShouldStartMinimized([], startMinimizedSetting: true));
        Assert.False(StartupOptions.ShouldStartMinimized([], startMinimizedSetting: false));

        // --autostart respects StartMinimized setting
        Assert.True(StartupOptions.ShouldStartMinimized(["--autostart"], startMinimizedSetting: true));
        Assert.False(StartupOptions.ShouldStartMinimized(["--autostart"], startMinimizedSetting: false));

        // --minimized always starts minimized
        Assert.True(StartupOptions.ShouldStartMinimized(["--minimized"], startMinimizedSetting: false));
        Assert.True(StartupOptions.ShouldStartMinimized(["--minimized"], startMinimizedSetting: true));

        // End-to-end AppController check: manual start with StartMinimized=true MUST show window!
        host.Run(() =>
        {
            using var services = new TestAppServices();
            var settings = services.Database.LoadSettingsSnapshot() with { StartMinimized = true };
            services.Database.SaveSettingsSnapshot(settings);

            var controller = new AppController(services.Logger, services);
            try
            {
                controller.Start(startupArgs: []);
                WpfStaTestHost.PumpDispatcher();
                Assert.NotNull(controller.MainWindow);
                Assert.True(controller.MainWindow!.IsVisible, "Manual launch must ALWAYS show MainWindow.");
            }
            finally
            {
                controller.Dispose();
            }

            using var servicesAuto = new TestAppServices();
            var settingsAuto = servicesAuto.Database.LoadSettingsSnapshot() with { StartMinimized = true };
            servicesAuto.Database.SaveSettingsSnapshot(settingsAuto);
            var controllerAuto = new AppController(servicesAuto.Logger, servicesAuto);
            try
            {
                controllerAuto.Start(startupArgs: ["--autostart"]);
                WpfStaTestHost.PumpDispatcher();
                Assert.NotNull(controllerAuto.MainWindow);
                Assert.False(controllerAuto.MainWindow!.IsVisible, "--autostart with StartMinimized=true must start hidden in tray.");
            }
            finally
            {
                controllerAuto.Dispose();
            }
        });
    }

    [Fact]
    public void V4OriginalTheme_WcagAaContrast_AndNoSub11PxTypography()
    {
        host.Run(() =>
        {
            using var services = new TestAppServices();
            var (vm, theme, _, sound, _, _) = CreateVmStack(services);
            try
            {
                // Verify exact v4 Optical Frameless Focal Plane palette & WCAG 2.1 AA contrast ratios
                theme.Apply(AppThemeMode.Light, AppSkin.Original);
                var lightBg = ((SolidColorBrush)Application.Current.FindResource("AppBackgroundBrush")).Color;
                var lightCtaBg = ((SolidColorBrush)Application.Current.FindResource("AccentPrimaryBrush")).Color;
                var lightCtaFg = ((SolidColorBrush)Application.Current.FindResource("AccentForegroundBrush")).Color;
                Assert.Equal(Color.FromRgb(0xF7, 0xF5, 0xF1), lightBg);
                Assert.Equal(Color.FromRgb(0xB8, 0x3D, 0x1D), lightCtaBg);
                Assert.Equal(Color.FromRgb(0xFF, 0xFF, 0xFF), lightCtaFg);
                Assert.True(ComputeWcagContrast(lightCtaFg, lightCtaBg) >= 5.3, "Light primary CTA must exceed 5.3:1.");

                theme.Apply(AppThemeMode.Dark, AppSkin.Original);
                var darkBg = ((SolidColorBrush)Application.Current.FindResource("AppBackgroundBrush")).Color;
                var darkCtaBg = ((SolidColorBrush)Application.Current.FindResource("AccentPrimaryBrush")).Color;
                var darkCtaFg = ((SolidColorBrush)Application.Current.FindResource("AccentForegroundBrush")).Color;
                Assert.Equal(Color.FromRgb(0x0F, 0x11, 0x15), darkBg);
                Assert.Equal(Color.FromRgb(0xEC, 0x7B, 0x60), darkCtaBg);
                Assert.Equal(Color.FromRgb(0x10, 0x13, 0x19), darkCtaFg);
                Assert.True(ComputeWcagContrast(darkCtaFg, darkCtaBg) >= 6.5, "Dark primary CTA must exceed 6.5:1.");

                // Seed diverse smart cards and verify ZERO visible TextBlocks in Original Light & Dark have FontSize < 11!
                vm.CreateLibrary("v4 Audit");
                var libId = vm.SelectedLibrary!.Id;
                var pngPath = WpfStaTestHost.CreateSamplePreviewPng(Path.Combine(services.TempRoot, "audit.png"), 180, 120);
                var pdfPath = Path.Combine(services.TempRoot, "spec.pdf");
                File.WriteAllBytes(pdfPath, [0x25, 0x50, 0x44, 0x46]);
                services.OcrIndexStore.SetText(pngPath, "发票号码 20260001");

                services.Database.CreateContent(new CreateContentRequest(libId, ContentType.Text, TextValue: "#C23B22", RapidAlias: "brand_red"));
                services.Database.CreateContent(new CreateContentRequest(libId, ContentType.File, FilePath: pngPath, RapidAlias: "invoice_img"));
                services.Database.CreateContent(new CreateContentRequest(libId, ContentType.File, FilePath: pdfPath, RapidAlias: "spec_pdf"));
                services.Database.CreateContent(new CreateContentRequest(libId, ContentType.Text, TextValue: "Hello {{user=Alice}}", RapidAlias: "greet"));
                vm.ReloadLibrariesAndContents(libId);

                var window = new MainWindow(vm)
                {
                    Width = 800,
                    Height = 960,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = 40,
                    Top = 20,
                    ShowActivated = false,
                };

                try
                {
                    window.Show();
                    foreach (var mode in new[] { AppThemeMode.Light, AppThemeMode.Dark })
                    {
                        theme.Apply(mode, AppSkin.Original);
                        window.UpdateLayout();
                        WpfStaTestHost.PumpDispatcher();

                        var tinyTexts = FindAllVisualChildren<TextBlock>(window)
                            .Where(tb => tb.IsVisible && tb.ActualWidth > 0 && tb.ActualHeight > 0 && !string.IsNullOrEmpty(tb.Text) && tb.FontSize < 11.0)
                            .Select(tb => $"'{tb.Text}' ({tb.FontSize:F1}px)")
                            .ToList();
                        Assert.True(
                            tinyTexts.Count == 0,
                            $"v4 Original/{mode} must have ZERO visible text < 11px, found: {string.Join(", ", tinyTexts)}");
                    }
                }
                finally
                {
                    window.AllowFinalClose();
                    window.Close();
                }
            }
            finally
            {
                vm.Dispose();
                sound.Dispose();
                theme.Dispose();
            }
        });
    }

    [Fact]
    public void OpticalFramelessFocalPlane_SmartCardFaces_AndNarrowSplitAutoLock()
    {
        host.Run(() =>
        {
            using var services = new TestAppServices();
            var (vm, theme, _, sound, _, _) = CreateVmStack(services);
            try
            {
                vm.CreateLibrary("Optical");
                var libId = vm.SelectedLibrary!.Id;
                var pdfPath = Path.Combine(services.TempRoot, "contract.pdf");
                File.WriteAllBytes(pdfPath, [1, 2, 3, 4]);

                var cColor = services.Database.CreateContent(new CreateContentRequest(libId, ContentType.Text, TextValue: "#C23B22", RapidAlias: "swatch"));
                var cPdf = services.Database.CreateContent(new CreateContentRequest(libId, ContentType.File, FilePath: pdfPath, RapidAlias: "contract"));
                var cText = services.Database.CreateContent(new CreateContentRequest(libId, ContentType.Text, TextValue: "Plain resting snippet", RapidAlias: "plain"));
                vm.ReloadLibrariesAndContents(libId);

                var cardColor = vm.ContentList.Single(c => c.Id == cColor.Id);
                var cardPdf = vm.ContentList.Single(c => c.Id == cPdf.Id);
                var cardText = vm.ContentList.Single(c => c.Id == cText.Id);
                Assert.True(cardColor.HasColorSwatch);
                Assert.Equal("#C23B22", cardColor.ColorSwatch!.CanonicalHex);
                Assert.Equal("PDF", cardPdf.FileExtensionBadge);

                // Select only cardColor so cardText is unfocused resting
                vm.HandleCardClick(cardColor, isCtrl: false, isShift: false);
                Assert.True(cardColor.IsFocalCardActive);
                Assert.False(cardText.IsFocalCardActive);

                var window = new MainWindow(vm)
                {
                    Width = 800,
                    Height = 960,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = 40,
                    Top = 20,
                    ShowActivated = false,
                };

                try
                {
                    window.Show();
                    window.UpdateLayout();
                    WpfStaTestHost.PumpDispatcher();

                    var focusedContainer = (ListBoxItem)window.ContentListBox.ItemContainerGenerator.ContainerFromItem(cardColor);
                    var restingContainer = (ListBoxItem)window.ContentListBox.ItemContainerGenerator.ContainerFromItem(cardText);
                    Assert.NotNull(focusedContainer);
                    Assert.NotNull(restingContainer);

                    // Focused card: 12px radius + visible optical reticle + visible action bar + 0px square color swatch
                    var focusedRoot = FindVisualChildByName<Border>(focusedContainer, "CardRoot")!;
                    var focusedReticle = FindVisualChildByName<Grid>(focusedContainer, "OpticalReticle")!;
                    var focusedActionBar = FindVisualChildByName<Border>(focusedContainer, "FocalActionBar")!;
                    var swatchBorder = FindVisualChildByAutomationId<Border>(focusedContainer, "CardColorSwatch")!;
                    Assert.Equal(new CornerRadius(12), focusedRoot.CornerRadius);
                    Assert.Equal(Visibility.Visible, focusedReticle.Visibility);
                    Assert.Equal(Visibility.Visible, focusedActionBar.Visibility);
                    Assert.Equal(new CornerRadius(0), swatchBorder.CornerRadius);
                    Assert.Null(FindVisualChildByName<Border>(focusedContainer, "SelectionRail"));

                    // Unfocused resting card: frameless transparent background, 0 radius, hidden reticle & action bar
                    var restingRoot = FindVisualChildByName<Border>(restingContainer, "CardRoot")!;
                    var restingReticle = FindVisualChildByName<Grid>(restingContainer, "OpticalReticle")!;
                    var restingActionBar = FindVisualChildByName<Border>(restingContainer, "FocalActionBar")!;
                    Assert.Equal(Brushes.Transparent, restingRoot.Background);
                    Assert.Equal(new CornerRadius(0), restingRoot.CornerRadius);
                    Assert.Equal(Visibility.Collapsed, restingReticle.Visibility);
                    Assert.Equal(Visibility.Collapsed, restingActionBar.Visibility);

                    // Narrow <= 760 DIP auto-locks TwoPaneSplit back to single column
                    vm.LayoutMode = AppLayoutMode.TwoPaneSplit;
                    vm.UpdateWindowWidth(820);
                    Assert.True(vm.IsSplitLayoutAllowed);
                    Assert.True(vm.IsSplitSidebarActive);

                    vm.UpdateWindowWidth(720);
                    Assert.False(vm.IsSplitLayoutAllowed);
                    Assert.False(vm.IsSplitSidebarActive);
                    Assert.True(vm.IsSingleColumnMode);

                    vm.UpdateWindowWidth(840);
                    Assert.True(vm.IsSplitLayoutAllowed);
                    Assert.True(vm.IsSplitSidebarActive);
                }
                finally
                {
                    window.AllowFinalClose();
                    window.Close();
                }
            }
            finally
            {
                vm.Dispose();
                sound.Dispose();
                theme.Dispose();
            }
        });
    }

    [Fact]
    public void K1SinglePrimaryCtaArbitration_StrictlyOneSolidTerracottaButtonInEveryState()
    {
        host.Run(() =>
        {
            using var services = new TestAppServices();
            var (vm, theme, _, sound, _, _) = CreateVmStack(services);
            try
            {
                vm.CreateLibrary("K1");
                var libId = vm.SelectedLibrary!.Id;
                var c1 = services.Database.CreateContent(new CreateContentRequest(libId, ContentType.Text, TextValue: "First item", RapidAlias: "first"));
                var c2 = services.Database.CreateContent(new CreateContentRequest(libId, ContentType.Text, TextValue: "Second item", RapidAlias: "second"));
                vm.ReloadLibrariesAndContents(libId);

                var card1 = vm.ContentList.Single(c => c.Id == c1.Id);
                var card2 = vm.ContentList.Single(c => c.Id == c2.Id);
                vm.HandleCardClick(card1, isCtrl: false, isShift: false);

                var window = new MainWindow(vm)
                {
                    Width = 800,
                    Height = 960,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = 40,
                    Top = 20,
                    ShowActivated = false,
                };

                try
                {
                    window.Show();
                    foreach (var mode in new[] { AppThemeMode.Light, AppThemeMode.Dark })
                    {
                        theme.Apply(mode, AppSkin.Original);
                        var accentColor = ((SolidColorBrush)Application.Current.FindResource("AccentPrimaryBrush")).Color;

                        // State 1: Single focused card owns primary CTA
                        vm.ClearChordRail();
                        vm.ClearPasteStack();
                        vm.HandleCardClick(card1, isCtrl: false, isShift: false);
                        window.UpdateLayout();
                        WpfStaTestHost.PumpDispatcher();
                        Assert.Equal(PrimaryCtaOwner.FocusedCard, vm.PrimaryCtaOwner);
                        AssertSingleTerracottaButton(window, accentColor, "CardInsertButton");

                        // State 2: Chord Rail expanded -> ChordFireButton owns primary CTA, card demotes!
                        vm.AddCardToChord(card1);
                        vm.AddCardToChord(card2);
                        window.UpdateLayout();
                        WpfStaTestHost.PumpDispatcher();
                        Assert.Equal(PrimaryCtaOwner.ChordRail, vm.PrimaryCtaOwner);
                        Assert.False(card1.IsCardPrimaryCta);
                        AssertSingleTerracottaButton(window, accentColor, "ChordFireButton");

                        // State 3: Enqueue to Paste Stack & clear Chord Rail -> PasteStackPopButton owns primary CTA!
                        vm.EnqueueChordToPasteStack();
                        vm.ClearChordRail();
                        window.UpdateLayout();
                        WpfStaTestHost.PumpDispatcher();
                        Assert.Equal(PrimaryCtaOwner.PasteStack, vm.PrimaryCtaOwner);
                        Assert.False(card1.IsCardPrimaryCta);
                        AssertSingleTerracottaButton(window, accentColor, "PasteStackPopButton");

                        // State 4: Exhaust Paste Stack -> FocusedCard regains sole primary CTA!
                        services.PasteStack.TryPopNext(out _, out _);
                        services.PasteStack.TryPopNext(out _, out _);
                        window.UpdateLayout();
                        WpfStaTestHost.PumpDispatcher();
                        Assert.Equal(PasteStackPhase.Exhausted, vm.PasteStackPhase);
                        Assert.Equal(PrimaryCtaOwner.FocusedCard, vm.PrimaryCtaOwner);
                        AssertSingleTerracottaButton(window, accentColor, "CardInsertButton");
                    }
                }
                finally
                {
                    window.AllowFinalClose();
                    window.Close();
                }
            }
            finally
            {
                vm.Dispose();
                sound.Dispose();
                theme.Dispose();
            }
        });
    }

    [Fact]
    public async Task ChordAssemblyRail_ReorderModeValidationAndRedHardBlock()
    {
        await host.RunAsync(async () =>
        {
            using var services = new TestAppServices();
            var (vm, theme, _, sound, _, _) = CreateVmStack(services);
            try
            {
                vm.CreateLibrary("Chords");
                var libId = vm.SelectedLibrary!.Id;
                var c1 = services.Database.CreateContent(new CreateContentRequest(libId, ContentType.Text, TextValue: "Alpha", RapidAlias: "a"));
                var c2 = services.Database.CreateContent(new CreateContentRequest(libId, ContentType.Text, TextValue: "Beta", RapidAlias: "b"));
                vm.ReloadLibrariesAndContents(libId);

                Assert.False(vm.IsChordRailExpanded);

                // Multi-select expands chord rail automatically
                var card1 = vm.ContentList.Single(c => c.Id == c1.Id);
                var card2 = vm.ContentList.Single(c => c.Id == c2.Id);
                vm.HandleCardClick(card1, isCtrl: false, isShift: false);
                vm.HandleCardClick(card2, isCtrl: true, isShift: false);
                Assert.True(vm.IsChordRailExpanded);
                Assert.Equal(2, vm.ChordNodes.Count);
                Assert.Equal(["a", "b"], vm.ChordNodes.Select(n => n.TokenText).ToArray());

                // Reorder swaps order cleanly
                vm.MoveChordNode(0, 1);
                Assert.Equal(["b", "a"], vm.ChordNodes.Select(n => n.TokenText).ToArray());

                // Hover resonance highlights card cleanly
                vm.SetResonantCard(c2.Id);
                Assert.True(card2.IsChordResonant);
                Assert.False(card1.IsChordResonant);
                vm.SetResonantCard(null);
                Assert.False(card2.IsChordResonant);

                // Syntax error expressions MUST trigger red hard block & 0 executions!
                foreach (var badExpr in new[] { "--a++b", "--+a", "--a+", "--", "--a+missing_alias" })
                {
                    vm.SearchQuery = badExpr;
                    Assert.True(vm.IsChordRailExpanded, $"Expected chord rail expanded for '{badExpr}'.");
                    Assert.True(vm.HasChordValidationError, $"Expected validation error for '{badExpr}'.");
                    Assert.False(vm.CanLaunchChord, $"Expected launch blocked for '{badExpr}'.");
                    var launched = await vm.LaunchChordAsync();
                    Assert.False(launched);
                }
                Assert.Empty(services.PasteExecutorSpy.OrderedInserts);

                // Valid plain-text expression =-b+a launches in exact order with TriggerMode.PlainText!
                vm.SearchQuery = "=-b+a";
                Assert.False(vm.HasChordValidationError);
                Assert.True(vm.CanLaunchChord);
                Assert.Equal(TriggerMode.PlainText, vm.ChordMode);
                Assert.True(await vm.LaunchChordAsync());

                Assert.Single(services.PasteExecutorSpy.OrderedInserts);
                var executed = services.PasteExecutorSpy.OrderedInserts[0];
                Assert.Equal(TriggerMode.PlainText, executed.Mode);
                Assert.Equal([c2.Id, c1.Id], executed.Contents.Select(c => c.Id).ToArray());
            }
            finally
            {
                vm.Dispose();
                sound.Dispose();
                theme.Dispose();
            }
        });
    }

    [Fact]
    public async Task PinyinAndOfflineOcrSearch_MatchesChinesePinyinAndImageOcrWithoutTouchingPiDb()
    {
        await host.RunAsync(async () =>
        {
            using var services = new TestAppServices();
            var (vm, theme, _, sound, _, _) = CreateVmStack(services);
            try
            {
                vm.CreateLibrary("SearchV4");
                var libId = vm.SelectedLibrary!.Id;
                var pngPath = WpfStaTestHost.CreateSamplePreviewPng(Path.Combine(services.TempRoot, "invoice.png"), 200, 120);
                services.OcrServiceSpy.SetResult(pngPath, "增值税电子发票 金额 8800元");

                var cCn = services.Database.CreateContent(new CreateContentRequest(libId, ContentType.Text, TextValue: "发布会开场白与核心亮点", RapidAlias: "launch"));
                var cImg = services.Database.CreateContent(new CreateContentRequest(libId, ContentType.File, FilePath: pngPath, RapidAlias: "fp_img"));
                vm.ReloadLibrariesAndContents(libId);

                // Wait for background OCR indexing to populate pi-ocr-cache.json
                for (var i = 0; i < 40 && services.OcrIndexStore.GetValidTextOrNull(pngPath) is null; i++)
                {
                    await Task.Delay(25);
                    WpfStaTestHost.PumpDispatcher();
                }

                Assert.Equal("增值税电子发票 金额 8800元", services.OcrIndexStore.GetValidTextOrNull(pngPath));
                Assert.True(File.Exists(services.OcrIndexStore.CacheFilePath));

                // Pinyin initials search "fb" matches "发布会开场白与核心亮点"
                vm.SearchQuery = "fb";
                Assert.Contains(vm.SearchResultsList, c => c.Id == cCn.Id);

                // Chinese OCR text search "发票" matches PNG image card and flags IsOcrSearchHit
                vm.SearchQuery = "发票";
                var imgHit = Assert.Single(vm.SearchResultsList, c => c.Id == cImg.Id);
                Assert.True(imgHit.IsOcrSearchHit);

                // Pinyin search on OCR text "fp" also matches the PNG image card!
                vm.SearchQuery = "fp";
                Assert.Contains(vm.SearchResultsList, c => c.Id == cImg.Id);
            }
            finally
            {
                vm.Dispose();
                sound.Dispose();
                theme.Dispose();
            }
        });
    }

    [Fact]
    public void SpaceQuickLook_FocusGuards_NoBounceClose_LiveTemplateAndOcrCopy()
    {
        host.Run(() =>
        {
            using var services = new TestAppServices();
            var (vm, theme, loc, sound, thumbs, memory) = CreateVmStack(services);
            try
            {
                vm.CreateLibrary("QL");
                var libId = vm.SelectedLibrary!.Id;
                var pngPath = WpfStaTestHost.CreateSamplePreviewPng(Path.Combine(services.TempRoot, "ql.png"), 200, 120);
                services.OcrIndexStore.SetText(pngPath, "OCR提取测试文本 2026");

                var cTpl = services.Database.CreateContent(new CreateContentRequest(
                    libId,
                    ContentType.Text,
                    TextValue: "风格={{tone=犀利直接}} 语言={{lang=中文|英文}} 剪贴板={{clipboard}} 落点={{cursor}}完毕",
                    RapidAlias: "tpl_v4"));
                var cImg = services.Database.CreateContent(new CreateContentRequest(libId, ContentType.File, FilePath: pngPath, RapidAlias: "ql_img"));
                vm.ReloadLibrariesAndContents(libId);

                var cardTpl = vm.ContentList.Single(c => c.Id == cTpl.Id);
                vm.HandleCardClick(cardTpl, isCtrl: false, isShift: false);

                var window = new MainWindow(vm)
                {
                    Width = 800,
                    Height = 960,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = 40,
                    Top = 20,
                    ShowActivated = false,
                };

                var openedIds = new List<long>();
                window.OpenQuickLookOverrideForTest = card => openedIds.Add(card.Id);
                try
                {
                    window.Show();
                    window.UpdateLayout();
                    WpfStaTestHost.PumpDispatcher();

                    // Space MUST NOT hijack TextBox, Button, or ComboBox!
                    Assert.False(window.TryHandleSpaceQuickLook(window.SearchInputBox));
                    Assert.False(window.TryHandleSpaceQuickLook(new Button()));
                    Assert.False(window.TryHandleSpaceQuickLook(new ComboBox()));
                    Assert.Empty(openedIds);

                    // Space on active list opens Quick Look for focused card!
                    Assert.True(window.TryHandleSpaceQuickLook(window.ContentListBox));
                    Assert.Equal([cTpl.Id], openedIds);
                }
                finally
                {
                    window.AllowFinalClose();
                    window.Close();
                }

                // Live interactive QuickLookViewModel + QuickLookWindow no-bounce-close verification
                var qlVm = new QuickLookViewModel(
                    cTpl,
                    "QL",
                    services.TemplateEngine,
                    thumbs,
                    memory,
                    loc,
                    liveClipboardText: "原始剪贴板",
                    cachedOcrText: null,
                    colorSwatch: null);

                Assert.True(qlVm.HasTemplateMode);
                Assert.True(qlVm.HasCursorAnchor);
                Assert.Equal(2, qlVm.TemplateFields.Count);
                Assert.Equal("犀利直接", qlVm.TemplateFields[0].Value);
                Assert.Equal("中文", qlVm.TemplateFields[1].Value);
                Assert.Contains("原始剪贴板", qlVm.EvaluatedBeforeCursor);
                Assert.Equal("完毕", qlVm.EvaluatedAfterCursor);

                // Updating template field live updates preview immediately
                qlVm.TemplateFields[0].Value = "温和专业";
                Assert.Contains("温和专业", qlVm.EvaluatedBeforeCursor);

                var qlWin = new QuickLookWindow(qlVm, loc) { ShowActivated = false };
                try
                {
                    qlWin.Show();
                    // Before deferred dispatcher turn arms _spaceReadyForClose, Space MUST NOT bounce-close!
                    Assert.True(qlWin.HandlePreviewKeyDownForTest(Key.Space));
                    Assert.True(qlWin.IsVisible);

                    // After dispatcher turn, Space inside TextBox MUST NOT close Quick Look!
                    WpfStaTestHost.PumpDispatcher();
                    Assert.False(qlWin.HandlePreviewKeyDownForTest(Key.Space, new TextBox()));
                    Assert.True(qlWin.IsVisible);

                    // Space on non-input root closes cleanly!
                    Assert.True(qlWin.HandlePreviewKeyDownForTest(Key.Space, qlWin));
                    Assert.False(qlWin.IsVisible);
                }
                finally
                {
                    if (qlWin.IsVisible) qlWin.Close();
                }

                // Image QuickLook exposes OCR text and one-click copy writes to clipboard
                var imgQlVm = new QuickLookViewModel(
                    cImg,
                    "QL",
                    services.TemplateEngine,
                    thumbs,
                    memory,
                    loc,
                    liveClipboardText: null,
                    cachedOcrText: services.OcrIndexStore.GetValidTextOrNull(pngPath),
                    colorSwatch: null);
                Assert.True(imgQlVm.IsImageMode);
                Assert.True(imgQlVm.HasOcrText);
                Assert.Equal("OCR提取测试文本 2026", imgQlVm.OcrText);
                Assert.True(vm.CopyTextToClipboardWithFeedback(imgQlVm.OcrText));
                Assert.Equal("OCR提取测试文本 2026", services.ClipboardEngineSpy.LastText);
            }
            finally
            {
                vm.Dispose();
                sound.Dispose();
                theme.Dispose();
            }
        });
    }

    [Fact]
    public async Task PasteStackFifo_PreservesPlainTextMode_AndStopsCleanlyOnExhausted()
    {
        await host.RunAsync(async () =>
        {
            using var services = new TestAppServices();
            var (vm, theme, _, sound, _, _) = CreateVmStack(services);
            try
            {
                vm.CreateLibrary("Queue");
                var libId = vm.SelectedLibrary!.Id;
                var c1 = services.Database.CreateContent(new CreateContentRequest(libId, ContentType.Text, TextValue: "Step 1", RapidAlias: "s1"));
                var c2 = services.Database.CreateContent(new CreateContentRequest(libId, ContentType.Text, TextValue: "Step 2", RapidAlias: "s2"));
                vm.ReloadLibrariesAndContents(libId);

                vm.SearchQuery = "=-s1+s2";
                vm.EnqueueChordToPasteStack();
                vm.ClearChordRail();

                Assert.True(vm.IsPasteStackBarVisible);
                Assert.Equal(PasteStackPhase.Armed, vm.PasteStackPhase);
                Assert.Equal(2, vm.PasteStackSlots.Count);
                Assert.All(vm.PasteStackSlots, s => Assert.True(s.IsPlainTextMode));
                Assert.True(vm.PasteStackSlots[0].IsNext);

                // Pop #1 -> executes Step 1 in PlainText mode
                Assert.True(await vm.PopPasteStackNextAsync());
                Assert.Equal(PasteStackPhase.Armed, vm.PasteStackPhase);
                Assert.True(vm.PasteStackSlots[0].IsDone);
                Assert.True(vm.PasteStackSlots[1].IsNext);

                // Pop #2 -> executes Step 2 in PlainText mode & transitions cleanly to Exhausted
                Assert.True(await vm.PopPasteStackNextAsync());
                Assert.Equal(PasteStackPhase.Exhausted, vm.PasteStackPhase);
                Assert.False(vm.CanPopPasteStack);
                Assert.True(vm.IsPasteStackExhausted);

                // Pop #3 -> MUST stop cleanly without looping back to Step 1!
                Assert.False(await vm.PopPasteStackNextAsync());
                Assert.Equal(2, services.PasteExecutorSpy.OrderedInserts.Count);
                Assert.Equal(c1.Id, services.PasteExecutorSpy.OrderedInserts[0].Contents[0].Id);
                Assert.Equal(TriggerMode.PlainText, services.PasteExecutorSpy.OrderedInserts[0].Mode);
                Assert.Equal(c2.Id, services.PasteExecutorSpy.OrderedInserts[1].Contents[0].Id);
                Assert.Equal(TriggerMode.PlainText, services.PasteExecutorSpy.OrderedInserts[1].Mode);

                // Reset reloads cleanly back to Armed at #1
                vm.ResetPasteStack();
                Assert.Equal(PasteStackPhase.Armed, vm.PasteStackPhase);
                Assert.True(vm.PasteStackSlots[0].IsNext);
            }
            finally
            {
                vm.Dispose();
                sound.Dispose();
                theme.Dispose();
            }
        });
    }

    [Fact]
    public void K8StatusBar_FourDimensionsAreStrictlyDecoupled()
    {
        host.Run(() =>
        {
            using var services = new TestAppServices();
            services.ClipboardMonitorSpy.Start();
            var (vm, theme, _, sound, _, _) = CreateVmStack(services);
            try
            {
                Assert.Equal(K8CaptureState.Listening, vm.CaptureState);
                Assert.Equal(K8PrivacyState.Ready, vm.PrivacyState);
                Assert.Equal(PasteStackPhase.Empty, vm.PasteStackPhase);
                Assert.Equal(K8InsertionState.Idle, vm.InsertionFeedbackState);

                // Dim 2 privacy block MUST NOT pause Dim 1 capture!
                services.ClipboardMonitorSpy.RaiseSensitiveClipboardBlocked("PasswordManager", "KeePassXC.exe");
                WpfStaTestHost.PumpDispatcher();
                Assert.Equal(K8PrivacyState.Blocked, vm.PrivacyState);
                Assert.Equal(1, vm.PrivacyBlockedCount);
                Assert.Equal(K8CaptureState.Listening, vm.CaptureState);

                // Pausing Dim 1 capture MUST NOT touch Dim 2 privacy count or Dim 3 queue!
                vm.ToggleClipboardMonitoringCommand.Execute(null);
                Assert.Equal(K8CaptureState.Paused, vm.CaptureState);
                Assert.Equal(1, vm.PrivacyBlockedCount);

                // Reporting Dim 1 fault sets Faulted independently
                vm.ReportCaptureFault();
                Assert.Equal(K8CaptureState.Faulted, vm.CaptureState);

                // Dim 4 insertion feedback updates independently
                vm.HandleInsertResult(InsertResult.Ok(), TriggerMode.PlainText);
                Assert.Equal(K8InsertionState.Degraded, vm.InsertionFeedbackState);
                Assert.Equal(K8CaptureState.Faulted, vm.CaptureState);
            }
            finally
            {
                vm.Dispose();
                sound.Dispose();
                theme.Dispose();
            }
        });
    }

    [Fact]
    public void CaretAutocompleteWindow_NonActivating_Max5PinyinCandidates_AndExplicitConfirmation()
    {
        host.Run(() =>
        {
            using var services = new TestAppServices();
            var loc = new LocalizationService();
            loc.ApplyLocale("zh-CN");
            var theme = new ThemeManager(services.DwmHelper, services.Logger);
            theme.Apply(AppThemeMode.Light, AppSkin.Original);

            var caretVm = new CaretAutocompleteViewModel(loc);
            var caretWin = new CaretAutocompleteWindow(caretVm, services.DwmHelper);
            try
            {
                Assert.False(caretWin.ShowActivated);
                Assert.Equal((nint)3, CaretAutocompleteWindow.MaNoActivate);

                // Create 7 Pinyin-matching items; caret popup MUST cap at 5!
                var records = Enumerable.Range(1, 7)
                    .Select(i => new ContentRecord(i, i, 1, ContentType.Text, $"发布会条目 {i}", null, null, [], null, false, i, 0, 0, null, null, null, $"fb_{i}"))
                    .ToList();

                var opened = caretVm.UpdateFromTriggerBuffer(
                    "--fb",
                    records,
                    (rec, q) => PressInsert.Core.Search.PinyinMatcher.Matches(rec.TextValue, q) ||
                                (rec.RapidAlias?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false),
                    rec => rec.TextValue ?? string.Empty,
                    _ => "TXT");
                Assert.True(opened);
                Assert.True(caretVm.IsOpen);
                Assert.Equal(5, caretVm.Candidates.Count);

                // Default selection is strictly Auto-Suggested, NOT user-confirmed!
                Assert.NotNull(caretVm.ActiveCandidate);
                Assert.True(caretVm.ActiveCandidate!.IsAutoSuggested);
                Assert.False(caretVm.ActiveCandidate.IsUserConfirmed);
                Assert.False(caretVm.IsUserConfirmed);

                // Explicit navigation confirms user selection!
                caretVm.MoveSelection(1);
                Assert.Equal(1, caretVm.ActiveIndex);
                Assert.True(caretVm.IsUserConfirmed);
                Assert.True(caretVm.ActiveCandidate.IsUserConfirmed);
                Assert.False(caretVm.ActiveCandidate.IsAutoSuggested);

                // Empty buffer hides popup cleanly
                caretVm.UpdateFromTriggerBuffer(string.Empty, records, (_, _) => true, _ => string.Empty, _ => "TXT");
                Assert.False(caretVm.IsOpen);
                Assert.Empty(caretVm.Candidates);
            }
            finally
            {
                caretWin.Close();
                theme.Dispose();
            }
        });
    }

    [Fact]
    public void ChordAssemblyRail_ThreePlusNodes_WrapCleanlyWithoutHorizontalClippingAt800And560()
    {
        host.Run(() =>
        {
            using var services = new TestAppServices();
            var (vm, theme, _, sound, _, _) = CreateVmStack(services);
            try
            {
                vm.CreateLibrary("WrapTest");
                var libId = vm.SelectedLibrary!.Id;
                var c1 = services.Database.CreateContent(new CreateContentRequest(libId, ContentType.Text, TextValue: "Intro snippet", RapidAlias: "intro"));
                var c2 = services.Database.CreateContent(new CreateContentRequest(libId, ContentType.Text, TextValue: "#C23B22", RapidAlias: "terracotta"));
                var c3 = services.Database.CreateContent(new CreateContentRequest(libId, ContentType.Text, TextValue: "Invoice body", RapidAlias: "invoice"));
                var c4 = services.Database.CreateContent(new CreateContentRequest(libId, ContentType.Text, TextValue: "Closing note", RapidAlias: "closing"));
                vm.ReloadLibrariesAndContents(libId);

                foreach (var id in new[] { c1.Id, c2.Id, c3.Id, c4.Id })
                {
                    vm.AddCardToChord(vm.ContentList.Single(c => c.Id == id));
                }

                var window = new MainWindow(vm)
                {
                    Width = 800,
                    Height = 960,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = 40,
                    Top = 20,
                    ShowActivated = false,
                };

                try
                {
                    window.Show();
                    foreach (var (w, h) in new[] { (800.0, 960.0), (560.0, 560.0) })
                    {
                        window.Width = w;
                        window.Height = h;
                        vm.UpdateWindowWidth(w);
                        window.UpdateLayout();
                        WpfStaTestHost.PumpDispatcher();

                        var rail = FindVisualChildByAutomationId<FrameworkElement>(window, "ChordAssemblyRail")!;
                        var track = FindVisualChildByAutomationId<ItemsControl>(window, "ChordTrack")!;
                        var fireBtn = FindVisualChildByAutomationId<Button>(window, "ChordFireButton")!;
                        Assert.NotNull(rail);
                        Assert.NotNull(track);
                        Assert.NotNull(fireBtn);

                        var railBounds = rail.TransformToAncestor(window).TransformBounds(new Rect(0, 0, rail.ActualWidth, rail.ActualHeight));
                        var fireBounds = fireBtn.TransformToAncestor(window).TransformBounds(new Rect(0, 0, fireBtn.ActualWidth, fireBtn.ActualHeight));
                        Assert.True(fireBounds.Right <= railBounds.Right + 1.0, $"ChordFireButton clipped at {w}x{h}: {fireBounds.Right} > {railBounds.Right}");

                        // Every micro button (<, >, x) inside all 4 chord chips must fit completely inside the ChordTrack viewport (zero horizontal clipping!)
                        var trackBounds = track.TransformToAncestor(window).TransformBounds(new Rect(0, 0, track.ActualWidth, track.ActualHeight));
                        var microButtons = FindAllVisualChildren<Button>(track).Where(b => b.IsVisible).ToList();
                        Assert.Equal(12, microButtons.Count); // 4 nodes x 3 (<, >, x)
                        foreach (var btn in microButtons)
                        {
                            var bRect = btn.TransformToAncestor(window).TransformBounds(new Rect(0, 0, btn.ActualWidth, btn.ActualHeight));
                            Assert.True(bRect.Width >= 14.0, $"Micro button collapsed at {w}x{h}");
                            Assert.True(bRect.Right <= trackBounds.Right + 1.5, $"Micro button '{btn.Content}' clipped on right at {w}x{h}: {bRect.Right} > {trackBounds.Right}");
                            Assert.True(bRect.Right <= railBounds.Right + 1.0, $"Micro button '{btn.Content}' overflowed rail at {w}x{h}");
                        }
                    }
                }
                finally
                {
                    window.AllowFinalClose();
                    window.Close();
                }
            }
            finally
            {
                vm.Dispose();
                sound.Dispose();
                theme.Dispose();
            }
        });
    }

    [Fact]
    public async Task PopPasteStackNext_WhenInsertFails_PreservesK8BlockedFeedbackAndReturnsFalse()
    {
        await host.RunAsync(async () =>
        {
            using var services = new TestAppServices();
            var (vm, theme, _, sound, _, _) = CreateVmStack(services);
            try
            {
                vm.CreateLibrary("HonestK8");
                var libId = vm.SelectedLibrary!.Id;
                services.Database.CreateContent(new CreateContentRequest(libId, ContentType.Text, TextValue: "Payload 1", RapidAlias: "p1"));
                vm.ReloadLibrariesAndContents(libId);

                vm.SearchQuery = "--p1";
                vm.EnqueueChordToPasteStack();
                vm.ClearChordRail();

                // Simulate TargetUnavailable failure during Paste Stack pop
                services.PasteExecutorSpy.NextOrderedResultOverride = () =>
                    InsertResult.Fail(InsertErrorKind.TargetUnavailable, "No target window");

                var poppedOk = await vm.PopPasteStackNextAsync();
                Assert.False(poppedOk);
                Assert.Equal(K8InsertionState.Blocked, vm.InsertionFeedbackState);
            }
            finally
            {
                vm.Dispose();
                sound.Dispose();
                theme.Dispose();
            }
        });
    }

    [Fact]
    public void SearchQuery_SwitchFromNormalSearchToExpression_RepopulatesContentList_AndAddCardToChordPreservesErrors()
    {
        host.Run(() =>
        {
            using var services = new TestAppServices();
            var (vm, theme, _, sound, _, _) = CreateVmStack(services);
            try
            {
                vm.CreateLibrary("ExprSwitch");
                var libId = vm.SelectedLibrary!.Id;
                var c1 = services.Database.CreateContent(new CreateContentRequest(libId, ContentType.Text, TextValue: "Alpha greeting", RapidAlias: "alpha"));
                var c2 = services.Database.CreateContent(new CreateContentRequest(libId, ContentType.Text, TextValue: "Beta note", RapidAlias: "beta"));
                vm.ReloadLibrariesAndContents(libId);

                // Step 1: Normal search clears ContentList and populates SearchResultsList
                vm.SearchQuery = "Alpha";
                Assert.True(vm.IsSearchOrFilterActive);
                Assert.Empty(vm.ContentList);
                Assert.Single(vm.SearchResultsList);

                // Step 2: Switching directly to "--alpha" flips IsSearchOrFilterActive=false AND MUST repopulate ContentList!
                vm.SearchQuery = "--alpha";
                Assert.False(vm.IsSearchOrFilterActive);
                Assert.Equal(2, vm.ContentList.Count);
                Assert.Equal("#1", vm.ContentList.Single(c => c.Id == c1.Id).ChordOrderLabel);

                // Step 3: AddCardToChord on a chord containing an unknown alias MUST preserve HasChordValidationError!
                vm.SearchQuery = "--alpha+nonexistent_xyz";
                Assert.True(vm.HasChordValidationError);
                Assert.False(vm.CanLaunchChord);

                var betaCard = vm.ContentList.Single(c => c.Id == c2.Id);
                vm.AddCardToChord(betaCard);
                Assert.True(vm.HasChordValidationError);
                Assert.False(vm.CanLaunchChord);
                Assert.Equal(3, vm.ChordNodes.Count);
            }
            finally
            {
                vm.Dispose();
                sound.Dispose();
                theme.Dispose();
            }
        });
    }

    [Fact]
    public void Localization_AddToChordTooltipAndAllKeys_HaveFullZhCnEnParity()
    {
        host.Run(() =>
        {
            var zhDict = new ResourceDictionary { Source = new Uri("pack://application:,,,/PressInsert;component/Localization/Strings.zh-CN.xaml", UriKind.Absolute) };
            var enDict = new ResourceDictionary { Source = new Uri("pack://application:,,,/PressInsert;component/Localization/Strings.en.xaml", UriKind.Absolute) };

            var zhKeys = zhDict.Keys.Cast<string>().OrderBy(k => k, StringComparer.Ordinal).ToList();
            var enKeys = enDict.Keys.Cast<string>().OrderBy(k => k, StringComparer.Ordinal).ToList();
            Assert.Equal(zhKeys, enKeys);

            Assert.True(zhDict.Contains("Str.Card.AddToChordTooltip"));
            Assert.True(enDict.Contains("Str.Card.AddToChordTooltip"));
            Assert.False(string.IsNullOrWhiteSpace(zhDict["Str.Card.AddToChordTooltip"] as string));
            Assert.False(string.IsNullOrWhiteSpace(enDict["Str.Card.AddToChordTooltip"] as string));
        });
    }

    [Fact]
    public async Task CaretAndDirectTrigger_CommaSplit_ExactNumericRapidId_AndWithSpecsPassthrough()
    {
        await host.RunAsync(async () =>
        {
            using var services = new TestAppServices();
            var loc = new LocalizationService();
            loc.ApplyLocale("zh-CN");
            var caretVm = new CaretAutocompleteViewModel(loc);

            var unaliased = new ContentRecord(1, 7, 1, ContentType.Text, "Numeric seven", null, null, [], null, false, 1, 0, 0, null, null, null, null);
            var aliased = new ContentRecord(2, 8, 1, ContentType.Text, "Alpha item", null, null, [], null, false, 2, 0, 0, null, null, null, "alpha");
            var all = new[] { unaliased, aliased };

            // Exact numeric RapidId without alias MUST NOT trigger UnknownWarn!
            Assert.True(caretVm.UpdateFromTriggerBuffer("--7", all, (_, _) => false, r => r.TextValue ?? "", _ => "TXT"));
            Assert.False(caretVm.HasError, $"Exact numeric RapidId '--7' should not show error, got: {caretVm.ErrorMessage}");

            // Comma-separated chain '--alpha,al' resolves prior 'alpha' cleanly without error
            Assert.True(caretVm.UpdateFromTriggerBuffer(
                "--alpha,al",
                all,
                (r, q) => r.RapidAlias?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false,
                r => r.TextValue ?? "",
                _ => "TXT"));
            Assert.Single(caretVm.Candidates);
            Assert.Equal("--alpha", caretVm.Candidates[0].AliasDisplay);

            // DirectTrigger via AppController MUST call ExecuteDirectInsertWithSpecsAsync preserving defaults & choices!
            var lib = services.Database.CreateLibrary(new CreateLibraryRequest("SpecsLib"));
            services.Database.CreateContent(new CreateContentRequest(
                lib.Id,
                ContentType.Text,
                TextValue: "Tone={{tone=犀利}} Lang={{lang=中文|英文}}",
                RapidAlias: "spec_tpl"));

            var controller = new AppController(services.Logger, services);
            try
            {
                controller.Start(startupArgs: ["--minimized"]);
                var completion = new TaskCompletionSource<InsertResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                services.PasteExecutorSpy.NextDirectCompletion = completion;

                // Trigger a non-template alias via DirectTriggerDetected to assert ExecuteDirectInsertWithSpecsAsync routing without blocking on modal dialog
                services.Database.CreateContent(new CreateContentRequest(
                    lib.Id,
                    ContentType.Text,
                    TextValue: "Plain direct payload",
                    RapidAlias: "plain_dir"));
                var parsed = new ParsedTriggerExpression("--", [RapidToken.FromAlias("plain_dir")], "--plain_dir".Length);
                services.KeyboardHookSpy.RaiseDirectTrigger(parsed, new nint(0x1001));

                var finished = await Task.WhenAny(completion.Task, Task.Delay(2000));
                Assert.Same(completion.Task, finished);
                Assert.True(services.PasteExecutorSpy.UsedDirectWithSpecsOverload, "AppController must route DirectTrigger through ExecuteDirectInsertWithSpecsAsync.");
            }
            finally
            {
                controller.Dispose();
            }
        });
    }

    [Fact]
    public void QuickLook_SinglePassCursorSplit_HandlesSpacedCursorCrossHalfDefaultsCrlfAndEmoji()
    {
        host.Run(() =>
        {
            using var services = new TestAppServices();
            var (_, theme, loc, sound, thumbs, memory) = CreateVmStack(services);
            try
            {
                var rec = new ContentRecord(
                    10, 10, 1, ContentType.Text,
                    "前段={{a=默认值}}\r\n{{ cursor }}\r\n后段={{a}} 🚀",
                    null, null, [], null, false, 1, 0, 0, null, null, null, "cur_test");

                var qlVm = new QuickLookViewModel(
                    rec,
                    "Test",
                    services.TemplateEngine,
                    thumbs,
                    memory,
                    loc,
                    liveClipboardText: null,
                    cachedOcrText: null,
                    colorSwatch: null);

                Assert.True(qlVm.HasTemplateMode);
                Assert.True(qlVm.HasCursorAnchor);
                Assert.Equal("前段=默认值\r\n", qlVm.EvaluatedBeforeCursor);
                Assert.Equal("\r\n后段=默认值 🚀", qlVm.EvaluatedAfterCursor);
            }
            finally
            {
                sound.Dispose();
                theme.Dispose();
            }
        });
    }

    private static void AssertSingleTerracottaButton(MainWindow window, Color accentColor, string expectedAutomationId)
    {
        var terracottaButtons = FindAllVisualChildren<Button>(window)
            .Where(b => b.IsVisible && b.ActualWidth > 0 && b.ActualHeight > 0 &&
                        b.Background is SolidColorBrush scb && scb.Color == accentColor)
            .ToList();

        Assert.Single(terracottaButtons);
        Assert.Equal(expectedAutomationId, AutomationProperties.GetAutomationId(terracottaButtons[0]));
    }

    private static T? FindVisualChildByName<T>(DependencyObject root, string name) where T : FrameworkElement
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T typed && string.Equals(typed.Name, name, StringComparison.Ordinal))
            {
                return typed;
            }
            var found = FindVisualChildByName<T>(child, name);
            if (found is not null) return found;
        }
        return null;
    }

    private static T? FindVisualChildByAutomationId<T>(DependencyObject root, string automationId) where T : FrameworkElement
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T typed && string.Equals(AutomationProperties.GetAutomationId(typed), automationId, StringComparison.Ordinal))
            {
                return typed;
            }
            var found = FindVisualChildByAutomationId<T>(child, automationId);
            if (found is not null) return found;
        }
        return null;
    }

    private static List<T> FindAllVisualChildren<T>(DependencyObject root) where T : DependencyObject
    {
        var results = new List<T>();
        CollectVisualChildren(root, results);
        return results;
    }

    private static void CollectVisualChildren<T>(DependencyObject root, List<T> results) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T typed) results.Add(typed);
            CollectVisualChildren(child, results);
        }
    }

    private static double ComputeWcagContrast(Color fg, Color bg)
    {
        static double Linearize(byte c)
        {
            var s = c / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }

        static double Luminance(Color c) =>
            0.2126 * Linearize(c.R) + 0.7152 * Linearize(c.G) + 0.7220 * Linearize(c.B);

        var l1 = Luminance(fg);
        var l2 = Luminance(bg);
        return (Math.Max(l1, l2) + 0.05) / (Math.Min(l1, l2) + 0.05);
    }
}
