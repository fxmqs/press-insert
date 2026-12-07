using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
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
public sealed class ScreenshotCaptureTests(WpfStaTestHost host)
{
    private const double CaptureDpi = 144.0; // Crisp 1.5x HiDPI capture

    [Fact]
    public async Task RenderFullWindowVisuals_ProducesNonBlankHiDpiBitmaps_AndSavesWhenEnvConfigured()
    {
        await host.RunAsync(async () =>
        {
            var outputDir = Environment.GetEnvironmentVariable("PRESSINSERT_CAPTURE_SCREENSHOT_DIR");
            var threeSkinsDir = Environment.GetEnvironmentVariable("PRESSINSERT_CAPTURE_THREE_SKINS_DIR");
            var tactileFinalDir = Environment.GetEnvironmentVariable("PRESSINSERT_CAPTURE_TACTILE_FINAL_DIR");
            var shouldSave = !string.IsNullOrWhiteSpace(outputDir);
            var shouldSaveThreeSkins = !string.IsNullOrWhiteSpace(threeSkinsDir);
            var shouldSaveTactileFinal = !string.IsNullOrWhiteSpace(tactileFinalDir);
            if (shouldSave)
            {
                Directory.CreateDirectory(outputDir!);
            }
            if (shouldSaveThreeSkins)
            {
                Directory.CreateDirectory(threeSkinsDir!);
            }
            if (shouldSaveTactileFinal)
            {
                Directory.CreateDirectory(tactileFinalDir!);
            }

            using var services = new TestAppServices();
            var loc = new LocalizationService();
            loc.ApplyLocale(shouldSaveTactileFinal ? "zh-CN" : "en");
            var theme = new ThemeManager(services.DwmHelper, services.Logger);
            theme.ApplyTheme(AppThemeMode.Light);
            var sound = new SoundFeedbackService(services.Logger) { IsEnabled = false };
            var thumbs = new ThumbnailLoader();
            var memory = new TemplateSessionMemory();

            var vm = new MainViewModel(services, theme, loc, sound, thumbs, memory, services.Logger);
            vm.Initialize();

            try
            {
                // Seed rich, realistic bilingual PressInsert demo libraries & items
                var pngPath = WpfStaTestHost.CreateSamplePreviewPng(Path.Combine(services.TempRoot, "sunset-banner.png"), 360, 240);
                var demoVideoPath = Path.Combine(services.TempRoot, "release-walkthrough.mp4");
                File.WriteAllBytes(demoVideoPath, new byte[4096]);

                vm.CreateLibrary("Workspace Snippets");
                var workLibId = vm.SelectedLibrary!.Id;
                vm.CreateLibrary("AI Prompts");
                var promptLibId = vm.SelectedLibrary!.Id;
                vm.CreateLibrary("Team Links");
                var linksLibId = vm.SelectedLibrary!.Id;

                services.Database.CreateContent(new CreateContentRequest(
                    LibraryId: promptLibId,
                    ContentType: ContentType.Text,
                    TextValue: "Summarize the git diff into concise release notes focusing on user-visible behavior.",
                    RapidAlias: "diff_notes",
                    NoteText: "Release summary prompt",
                    Tags: ["ai", "git"]));

                services.Database.CreateContent(new CreateContentRequest(
                    LibraryId: linksLibId,
                    ContentType: ContentType.Url,
                    UrlValue: "https://learn.microsoft.com/en-us/dotnet/desktop/wpf/",
                    RapidAlias: "wpf_docs",
                    NoteText: ".NET 10 WPF Reference",
                    Tags: ["dotnet", "docs"]));

                var c1 = services.Database.CreateContent(new CreateContentRequest(
                    LibraryId: workLibId,
                    ContentType: ContentType.Text,
                    TextValue: "Hi team — PressInsert Windows Native (.NET 10 WPF + Win32) is ready for review with instant inline triggers (*-, --, =-).",
                    RapidAlias: "intro_a",
                    Tags: ["release", "team", "windows"],
                    IsStarred: true));

                var c2 = services.Database.CreateContent(new CreateContentRequest(
                    LibraryId: workLibId,
                    ContentType: ContentType.Text,
                    TextValue: "Hello {{user}} in {{city}}! Welcome to PressInsert — your snippet arrived with zero clipboard loss.",
                    RapidAlias: "tpl_greet",
                    Tags: ["template", "onboarding"],
                    IsStarred: true));

                services.Database.CreateContent(new CreateContentRequest(
                    LibraryId: workLibId,
                    ContentType: ContentType.File,
                    FilePath: demoVideoPath,
                    RapidAlias: "demo_vid",
                    Tags: ["media", "demo"],
                    IsStarred: false));

                var c4 = services.Database.CreateContent(new CreateContentRequest(
                    LibraryId: workLibId,
                    ContentType: ContentType.Url,
                    UrlValue: "https://github.com/ThreeArisesAll/press-insert",
                    RapidAlias: "repo_url",
                    Tags: ["github", "docs"],
                    IsStarred: false));

                // Unaliased card so the inline "+ Alias" / "+ 设别名" button is prominently showcased!
                services.Database.CreateContent(new CreateContentRequest(
                    LibraryId: workLibId,
                    ContentType: ContentType.Text,
                    TextValue: "dotnet test windows-native/PressInsert.Native.sln -c Release -p:TreatWarningsAsErrors=true",
                    RapidAlias: null,
                    Tags: ["cli", "qa"],
                    IsStarred: false));

                // Create image card last so it sits at the top of "Items" with its crisp thumbnail fully visible
                var c3 = services.Database.CreateContent(new CreateContentRequest(
                    LibraryId: workLibId,
                    ContentType: ContentType.File,
                    FilePath: pngPath,
                    RapidAlias: "pic_f",
                    Tags: ["design", "image"],
                    IsStarred: false));

                vm.ReloadLibrariesAndContents(workLibId);
                vm.Toasts.Clear();

                // Select intro_a (#1) and pic_f (#2) so the obsidian Launch Dock shows #1 intro_a -> #2 pic_f!
                var cardIntro = vm.ContentList.Single(c => c.Id == c1.Id);
                var cardPic = vm.ContentList.Single(c => c.Id == c3.Id);
                vm.HandleCardClick(cardIntro, isCtrl: false, isShift: false);
                vm.HandleCardClick(cardPic, isCtrl: true, isShift: false);
                _ = c2;

                // Wait for async non-locking image thumbnail load to complete
                for (var i = 0; i < 40 && !cardPic.HasThumbnail; i++)
                {
                    await Task.Delay(25);
                    WpfStaTestHost.PumpDispatcher();
                }
                Assert.True(cardPic.HasThumbnail, "Sample PNG card thumbnail should finish loading before screenshot capture.");

                var mainWindow = new MainWindow(vm)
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
                    // 1. Light Theme MainWindow (Juice-1 default showcase, 800x960 DIPs -> 1200x1440 px at 144 DPI)
                    theme.Apply(AppThemeMode.Light, AppSkin.Juice1);
                    mainWindow.Show();
                    await PumpAndLayoutAsync(mainWindow);
                    EnsureExactClientSize(mainWindow, 800, 960);
                    await PumpAndLayoutAsync(mainWindow);
                    var bmpLight = RenderWindowContent(mainWindow, CaptureDpi);
                    AssertNonBlankBitmap(bmpLight);
                    if (shouldSave) SavePng(bmpLight, Path.Combine(outputDir!, "01-mainwindow-light.png"));
                    if (shouldSaveThreeSkins) SavePng(bmpLight, Path.Combine(threeSkinsDir!, "03-juice1-light.png"));

                    // 2. Dark Theme MainWindow (Juice-1)
                    theme.Apply(AppThemeMode.Dark, AppSkin.Juice1);
                    await PumpAndLayoutAsync(mainWindow);
                    var bmpDark = RenderWindowContent(mainWindow, CaptureDpi);
                    AssertNonBlankBitmap(bmpDark);
                    if (shouldSave) SavePng(bmpDark, Path.Combine(outputDir!, "02-mainwindow-dark.png"));
                    if (shouldSaveThreeSkins) SavePng(bmpDark, Path.Combine(threeSkinsDir!, "04-juice1-dark.png"));

                    // 3. Dark Theme MainWindow with centered Quick Insert InputIndicatorOverlay active (Juice-1)
                    foreach (var ch in "intro_a") vm.QuickInsert.AppendChar(ch);
                    Assert.True(vm.QuickInsert.ConfirmCurrentTokenSeparator());
                    foreach (var ch in "pic_f") vm.QuickInsert.AppendChar(ch);
                    Assert.True(vm.QuickInsert.IsOpen);
                    await PumpAndLayoutAsync(mainWindow);
                    var bmpOverlay = RenderWindowContent(mainWindow, CaptureDpi);
                    AssertNonBlankBitmap(bmpOverlay);
                    if (shouldSave) SavePng(bmpOverlay, Path.Combine(outputDir!, "03-quick-insert-overlay.png"));
                    if (shouldSaveThreeSkins) SavePng(bmpOverlay, Path.Combine(threeSkinsDir!, "07-juice1-quick-insert.png"));
                    vm.QuickInsert.Reset();

                    // When three-skin comparison capture is requested, also render Original (Light/Dark) and Gestalt (Light/Dark + Quick Insert)
                    if (shouldSaveThreeSkins)
                    {
                        theme.Apply(AppThemeMode.Light, AppSkin.Original);
                        await PumpAndLayoutAsync(mainWindow);
                        var bmpOrigLight = RenderWindowContent(mainWindow, CaptureDpi);
                        AssertNonBlankBitmap(bmpOrigLight);
                        SavePng(bmpOrigLight, Path.Combine(threeSkinsDir!, "01-original-light.png"));

                        theme.Apply(AppThemeMode.Dark, AppSkin.Original);
                        await PumpAndLayoutAsync(mainWindow);
                        var bmpOrigDark = RenderWindowContent(mainWindow, CaptureDpi);
                        AssertNonBlankBitmap(bmpOrigDark);
                        SavePng(bmpOrigDark, Path.Combine(threeSkinsDir!, "02-original-dark.png"));

                        theme.Apply(AppThemeMode.Light, AppSkin.Gestalt);
                        await PumpAndLayoutAsync(mainWindow);
                        var bmpGestaltLight = RenderWindowContent(mainWindow, CaptureDpi);
                        AssertNonBlankBitmap(bmpGestaltLight);
                        SavePng(bmpGestaltLight, Path.Combine(threeSkinsDir!, "05-gestalt-light.png"));

                        theme.Apply(AppThemeMode.Dark, AppSkin.Gestalt);
                        await PumpAndLayoutAsync(mainWindow);
                        var bmpGestaltDark = RenderWindowContent(mainWindow, CaptureDpi);
                        AssertNonBlankBitmap(bmpGestaltDark);
                        SavePng(bmpGestaltDark, Path.Combine(threeSkinsDir!, "06-gestalt-dark.png"));

                        foreach (var ch in "intro_a") vm.QuickInsert.AppendChar(ch);
                        Assert.True(vm.QuickInsert.ConfirmCurrentTokenSeparator());
                        foreach (var ch in "pic_f") vm.QuickInsert.AppendChar(ch);
                        await PumpAndLayoutAsync(mainWindow);
                        var bmpGestaltOverlay = RenderWindowContent(mainWindow, CaptureDpi);
                        AssertNonBlankBitmap(bmpGestaltOverlay);
                        SavePng(bmpGestaltOverlay, Path.Combine(threeSkinsDir!, "09-gestalt-quick-insert.png"));
                        vm.QuickInsert.Reset();
                    }
                    // Tactile Deck Final 5-PNG showcase (Light Single, Dark Single, Light Split, Oscilloscope Quick Insert)
                    if (shouldSaveTactileFinal)
                    {
                        vm.LayoutMode = AppLayoutMode.SingleColumn;
                        theme.Apply(AppThemeMode.Light, AppSkin.Original);
                        await PumpAndLayoutAsync(mainWindow);
                        var bmpTactileLight = RenderWindowContent(mainWindow, CaptureDpi);
                        AssertNonBlankBitmap(bmpTactileLight);
                        SavePng(bmpTactileLight, Path.Combine(tactileFinalDir!, "01-tactile-light-single.png"));

                        theme.Apply(AppThemeMode.Dark, AppSkin.Original);
                        await PumpAndLayoutAsync(mainWindow);
                        var bmpTactileDark = RenderWindowContent(mainWindow, CaptureDpi);
                        AssertNonBlankBitmap(bmpTactileDark);
                        SavePng(bmpTactileDark, Path.Combine(tactileFinalDir!, "02-tactile-dark-single.png"));

                        theme.Apply(AppThemeMode.Light, AppSkin.Original);
                        vm.LayoutMode = AppLayoutMode.TwoPaneSplit;
                        await PumpAndLayoutAsync(mainWindow);
                        var bmpTactileSplit = RenderWindowContent(mainWindow, CaptureDpi);
                        AssertNonBlankBitmap(bmpTactileSplit);
                        SavePng(bmpTactileSplit, Path.Combine(tactileFinalDir!, "03-tactile-light-split.png"));

                        vm.LayoutMode = AppLayoutMode.SingleColumn;
                        foreach (var ch in "intro_a") vm.QuickInsert.AppendChar(ch);
                        Assert.True(vm.QuickInsert.ConfirmCurrentTokenSeparator());
                        foreach (var ch in "pic_f") vm.QuickInsert.AppendChar(ch);
                        await PumpAndLayoutAsync(mainWindow);
                        var bmpTactileQi = RenderWindowContent(mainWindow, CaptureDpi);
                        AssertNonBlankBitmap(bmpTactileQi);
                        SavePng(bmpTactileQi, Path.Combine(tactileFinalDir!, "04-tactile-quick-insert.png"));
                        vm.QuickInsert.Reset();

                        // 06: Active multi-card drag animation (Two-Pane Split + ×2 stacked ghost + dimmed source cards + highlighted AI Prompts tab)
                        theme.Apply(AppThemeMode.Light, AppSkin.Original);
                        vm.LayoutMode = AppLayoutMode.TwoPaneSplit;
                        await PumpAndLayoutAsync(mainWindow);

                        var dragCard1 = vm.ContentList.First(c => c.Id == c1.Id);
                        var dragCard2 = vm.ContentList.First(c => c.Id == c2.Id);
                        var aiPromptsTab = vm.Libraries.First(l => l.Id == promptLibId);
                        vm.HandleCardClick(dragCard1, isCtrl: false, isShift: false);
                        vm.HandleCardClick(dragCard2, isCtrl: true, isShift: false);
                        mainWindow.BeginCardDragSessionVisual([dragCard1.Id, dragCard2.Id], new Point(190, 178));
                        vm.SetLibraryDropHighlight(aiPromptsTab);
                        await Task.Delay(180);
                        await PumpAndLayoutAsync(mainWindow);
                        var bmpDragGhost = RenderWindowContent(mainWindow, CaptureDpi);
                        AssertNonBlankBitmap(bmpDragGhost);
                        SavePng(bmpDragGhost, Path.Combine(tactileFinalDir!, "06-drag-ghost-animation.png"));
                        mainWindow.EndCardDragSessionVisual();
                    }
                }
                finally
                {
                    mainWindow.AllowFinalClose();
                    mainWindow.Close();
                }

                // 4. Detached TemplateVariablesWindow (Dark Theme, pre-filled with verbatim whitespace)
                memory.Remember(new Dictionary<string, string>
                {
                    ["user"] = "  Alice  ",
                    ["city"] = " Tokyo ",
                });
                var tplVm = new TemplateVariablesViewModel(["user", "city"], memory, "Target A");
                var tplWindow = new TemplateVariablesWindow(tplVm, new ScreenRect(0, 0, 1920, 1040))
                {
                    ShowActivated = false,
                };

                try
                {
                    theme.Apply(AppThemeMode.Dark, AppSkin.Juice1);
                    tplWindow.Show();
                    await PumpAndLayoutAsync(tplWindow);
                    var w = Math.Max(460, tplWindow.ActualWidth);
                    var h = Math.Max(300, tplWindow.ActualHeight);
                    var bmpTpl = RenderDetachedCardOnCanvas(tplWindow, w, h, CaptureDpi, Color.FromRgb(0x0E, 0x10, 0x13));
                    AssertNonBlankBitmap(bmpTpl);
                    if (shouldSave) SavePng(bmpTpl, Path.Combine(outputDir!, "04-template-variables-window.png"));
                    if (shouldSaveThreeSkins) SavePng(bmpTpl, Path.Combine(threeSkinsDir!, "08-juice1-template.png"));

                    if (shouldSaveThreeSkins)
                    {
                        theme.Apply(AppThemeMode.Dark, AppSkin.Gestalt);
                        await PumpAndLayoutAsync(tplWindow);
                        var wg = Math.Max(460, tplWindow.ActualWidth);
                        var hg = Math.Max(300, tplWindow.ActualHeight);
                        var bmpTplGestalt = RenderDetachedCardOnCanvas(tplWindow, wg, hg, CaptureDpi, Color.FromRgb(0x0B, 0x0F, 0x17));
                        AssertNonBlankBitmap(bmpTplGestalt);
                        SavePng(bmpTplGestalt, Path.Combine(threeSkinsDir!, "10-gestalt-template.png"));
                    }
                    if (shouldSaveTactileFinal)
                    {
                        theme.Apply(AppThemeMode.Light, AppSkin.Original);
                        await PumpAndLayoutAsync(tplWindow);
                        var wt = Math.Max(460, tplWindow.ActualWidth);
                        var ht = Math.Max(260, tplWindow.ActualHeight);
                        var bmpTplTactile = RenderDetachedCardOnCanvas(tplWindow, wt, ht, CaptureDpi, Color.FromRgb(0xE4, 0xDF, 0xD4));
                        AssertNonBlankBitmap(bmpTplTactile);
                        SavePng(bmpTplTactile, Path.Combine(tactileFinalDir!, "05-tactile-template.png"));
                    }
                }
                finally
                {
                    tplWindow.Close();
                    theme.Apply(AppThemeMode.Light, AppSkin.Original);
                }

                _ = c4;
            }
            finally
            {
                vm.Dispose();
                sound.Dispose();
                theme.Dispose();
            }
        });
    }

    private static async Task PumpAndLayoutAsync(Window window)
    {
        window.InvalidateVisual();
        window.UpdateLayout();
        WpfStaTestHost.PumpDispatcher(DispatcherPriority.Render);
        await Task.Delay(60);
        window.UpdateLayout();
        WpfStaTestHost.PumpDispatcher(DispatcherPriority.Background);
    }

    private static void EnsureExactClientSize(Window window, double targetClientW, double targetClientH)
    {
        if (window.Content is not FrameworkElement fe) return;
        if (fe.ActualWidth > 0 && fe.ActualHeight > 0)
        {
            window.Width += targetClientW - fe.ActualWidth;
            window.Height += targetClientH - fe.ActualHeight;
        }
    }

    private static RenderTargetBitmap RenderWindowContent(Window window, double dpi)
    {
        var content = (FrameworkElement)window.Content;
        var dipWidth = Math.Max(1, content.ActualWidth);
        var dipHeight = Math.Max(1, content.ActualHeight);
        var scale = dpi / 96.0;
        var pxW = (int)Math.Ceiling(dipWidth * scale);
        var pxH = (int)Math.Ceiling(dipHeight * scale);

        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            var bg = window.Background ?? Brushes.White;
            dc.DrawRectangle(bg, null, new Rect(0, 0, dipWidth, dipHeight));
            var vb = new VisualBrush(content) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top };
            dc.DrawRectangle(vb, null, new Rect(0, 0, dipWidth, dipHeight));
        }

        var rtb = new RenderTargetBitmap(pxW, pxH, dpi, dpi, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }

    private static RenderTargetBitmap RenderDetachedCardOnCanvas(Window window, double dipWidth, double dipHeight, double dpi, Color backdropColor)
    {
        const double pad = 16;
        var totalW = dipWidth + pad * 2;
        var totalH = dipHeight + pad * 2;
        var scale = dpi / 96.0;
        var pxW = (int)Math.Ceiling(totalW * scale);
        var pxH = (int)Math.Ceiling(totalH * scale);

        var content = (UIElement)window.Content;
        content.Measure(new Size(dipWidth, dipHeight));
        content.Arrange(new Rect(0, 0, dipWidth, dipHeight));
        content.UpdateLayout();

        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            // Skin-matched dark backdrop so the frameless rounded card & ambient shadow inspect cleanly
            dc.DrawRectangle(new SolidColorBrush(backdropColor), null, new Rect(0, 0, totalW, totalH));
            var vb = new VisualBrush(content) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top };
            dc.DrawRectangle(vb, null, new Rect(pad, pad, dipWidth, dipHeight));
        }

        var rtb = new RenderTargetBitmap(pxW, pxH, dpi, dpi, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }

    private static void AssertNonBlankBitmap(BitmapSource bitmap)
    {
        Assert.True(bitmap.PixelWidth > 100 && bitmap.PixelHeight > 100);
        var stride = bitmap.PixelWidth * 4;
        var pixels = new byte[stride * bitmap.PixelHeight];
        bitmap.CopyPixels(pixels, stride, 0);

        // Verify meaningful visual variance (not a solid uniform rectangle)
        var firstR = pixels[2];
        var firstG = pixels[1];
        var firstB = pixels[0];
        var diffCount = 0;
        for (var i = 0; i < pixels.Length; i += 64)
        {
            if (Math.Abs(pixels[i + 2] - firstR) > 12 ||
                Math.Abs(pixels[i + 1] - firstG) > 12 ||
                Math.Abs(pixels[i] - firstB) > 12)
            {
                diffCount++;
            }
        }
        Assert.True(diffCount > 100, $"Expected rich rendered UI pixels, found only {diffCount} varying samples.");
    }

    private static void SavePng(BitmapSource bitmap, string filePath)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var fs = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None);
        encoder.Save(fs);
    }

    [Fact]
    public async Task RenderV4Visuals_ProducesNonBlankHiDpiBitmaps_AndSavesWhenEnvConfigured()
    {
        await host.RunAsync(async () =>
        {
            var v4Dir = Environment.GetEnvironmentVariable("PRESSINSERT_CAPTURE_V4_DIR");
            var shouldSave = !string.IsNullOrWhiteSpace(v4Dir);
            if (shouldSave)
            {
                Directory.CreateDirectory(v4Dir!);
            }

            using var services = new TestAppServices();
            services.ClipboardMonitorSpy.Start();
            var loc = new LocalizationService();
            loc.ApplyLocale("zh-CN");
            var theme = new ThemeManager(services.DwmHelper, services.Logger);
            theme.Apply(AppThemeMode.Light, AppSkin.Original);
            var sound = new SoundFeedbackService(services.Logger) { IsEnabled = false };
            var thumbs = new ThumbnailLoader();
            var memory = new TemplateSessionMemory();

            var vm = new MainViewModel(services, theme, loc, sound, thumbs, memory, services.Logger);
            vm.Initialize();

            try
            {
                var pngPath = WpfStaTestHost.CreateSamplePreviewPng(Path.Combine(services.TempRoot, "invoice-receipt.png"), 360, 220);
                var pdfPath = Path.Combine(services.TempRoot, "press-insert-v4-spec.pdf");
                File.WriteAllBytes(pdfPath, new byte[24576]);
                services.OcrIndexStore.SetText(pngPath, "增值税电子发票 金额 ¥8,800.00 项目：企业软件授权");

                vm.CreateLibrary("发布工作台");
                var libId = vm.SelectedLibrary!.Id;
                vm.CreateLibrary("设计色板");
                vm.CreateLibrary("常用模板");

                var cIntro = services.Database.CreateContent(new CreateContentRequest(
                    LibraryId: libId,
                    ContentType: ContentType.Text,
                    TextValue: "欢迎体验 PressInsert v4 光学无框焦点面：聚焦即亮起四角十字准星与唯一主 CTA，零噪点高效直达。",
                    RapidAlias: "intro",
                    NoteText: "发布会开场白",
                    Tags: ["v4", "发布"],
                    IsStarred: true));

                var cTpl = services.Database.CreateContent(new CreateContentRequest(
                    LibraryId: libId,
                    ContentType: ContentType.Text,
                    TextValue: "请以{{tone=犀利直接}}的风格用{{lang=中文|英文}}润色以下内容：{{clipboard}}\n补充意见：{{cursor}}",
                    RapidAlias: "rewrite",
                    NoteText: "实时模板变量",
                    Tags: ["AI", "模板"],
                    IsStarred: true));

                var cColor = services.Database.CreateContent(new CreateContentRequest(
                    LibraryId: libId,
                    ContentType: ContentType.Text,
                    TextValue: "#C23B22",
                    RapidAlias: "terracotta",
                    NoteText: "主焦赤陶强调色",
                    Tags: ["色板"]));

                var cImg = services.Database.CreateContent(new CreateContentRequest(
                    LibraryId: libId,
                    ContentType: ContentType.File,
                    FilePath: pngPath,
                    RapidAlias: "invoice",
                    Tags: ["发票", "OCR"]));

                services.Database.CreateContent(new CreateContentRequest(
                    LibraryId: libId,
                    ContentType: ContentType.File,
                    FilePath: pdfPath,
                    RapidAlias: "spec_pdf",
                    Tags: ["文档"]));

                vm.ReloadLibrariesAndContents(libId);
                vm.Toasts.Clear();

                var cardIntro = vm.ContentList.Single(c => c.Id == cIntro.Id);
                var cardColor = vm.ContentList.Single(c => c.Id == cColor.Id);
                var cardImg = vm.ContentList.Single(c => c.Id == cImg.Id);
                vm.HandleCardClick(cardIntro, isCtrl: false, isShift: false);

                for (var i = 0; i < 40 && !cardImg.HasThumbnail; i++)
                {
                    await Task.Delay(25);
                    WpfStaTestHost.PumpDispatcher();
                }

                var mainWindow = new MainWindow(vm)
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
                    // 01: v4 Light Focal Plane (Single Focused Card + Reticle + Smart Cards + K8 Status Bar)
                    theme.Apply(AppThemeMode.Light, AppSkin.Original);
                    mainWindow.Show();
                    await PumpAndLayoutAsync(mainWindow);
                    EnsureExactClientSize(mainWindow, 800, 960);
                    await PumpAndLayoutAsync(mainWindow);
                    var bmpLight = RenderWindowContent(mainWindow, CaptureDpi);
                    AssertNonBlankBitmap(bmpLight);
                    if (shouldSave) SavePng(bmpLight, Path.Combine(v4Dir!, "01-v4-light-focal.png"));

                    // 02: v4 Dark Focal Plane
                    theme.Apply(AppThemeMode.Dark, AppSkin.Original);
                    await PumpAndLayoutAsync(mainWindow);
                    var bmpDark = RenderWindowContent(mainWindow, CaptureDpi);
                    AssertNonBlankBitmap(bmpDark);
                    if (shouldSave) SavePng(bmpDark, Path.Combine(v4Dir!, "02-v4-dark-focal.png"));

                    // 03: Expanded Magnetic Chord Assembly Rail (Light, K1 ChordFireButton sole terracotta CTA!)
                    theme.Apply(AppThemeMode.Light, AppSkin.Original);
                    vm.AddCardToChord(cardIntro);
                    vm.AddCardToChord(cardColor);
                    vm.AddCardToChord(cardImg);
                    await PumpAndLayoutAsync(mainWindow);
                    var bmpChord = RenderWindowContent(mainWindow, CaptureDpi);
                    AssertNonBlankBitmap(bmpChord);
                    if (shouldSave) SavePng(bmpChord, Path.Combine(v4Dir!, "03-v4-chord-rail-active.png"));

                    // 04: Red Hard Validation Block in Chord Rail
                    vm.SearchQuery = "--intro+unknown_xyz";
                    await PumpAndLayoutAsync(mainWindow);
                    var bmpError = RenderWindowContent(mainWindow, CaptureDpi);
                    AssertNonBlankBitmap(bmpError);
                    if (shouldSave) SavePng(bmpError, Path.Combine(v4Dir!, "04-v4-chord-rail-error.png"));

                    // 05: Armed Paste Stack FIFO Bar + K8 Privacy Shield Blocked Dim 2
                    vm.SearchQuery = "=-intro+terracotta";
                    vm.EnqueueChordToPasteStack();
                    vm.ClearChordRail();
                    services.ClipboardMonitorSpy.RaiseSensitiveClipboardBlocked("PasswordManager", "KeePassXC");
                    vm.Toasts.Clear();
                    await PumpAndLayoutAsync(mainWindow);
                    var bmpStack = RenderWindowContent(mainWindow, CaptureDpi);
                    AssertNonBlankBitmap(bmpStack);
                    if (shouldSave) SavePng(bmpStack, Path.Combine(v4Dir!, "05-v4-paste-stack-k8.png"));

                    // 07: Narrow 560x560 Auto-Locked Single Column
                    vm.ClearPasteStack();
                    vm.Toasts.Clear();
                    vm.LayoutMode = AppLayoutMode.TwoPaneSplit;
                    EnsureExactClientSize(mainWindow, 560, 560);
                    vm.UpdateWindowWidth(560);
                    await PumpAndLayoutAsync(mainWindow);
                    var bmpNarrow = RenderWindowContent(mainWindow, CaptureDpi);
                    AssertNonBlankBitmap(bmpNarrow);
                    if (shouldSave) SavePng(bmpNarrow, Path.Combine(v4Dir!, "07-v4-narrow-560.png"));
                }
                finally
                {
                    mainWindow.AllowFinalClose();
                    mainWindow.Close();
                }

                // 06: Space Quick Look Live Interactive Template Modal
                theme.Apply(AppThemeMode.Light, AppSkin.Original);
                var qlVm = new QuickLookViewModel(
                    cTpl,
                    "发布工作台",
                    services.TemplateEngine,
                    thumbs,
                    memory,
                    loc,
                    liveClipboardText: "PressInsert 原生架构性能对比数据",
                    cachedOcrText: null,
                    colorSwatch: null);
                var qlWin = new QuickLookWindow(qlVm, loc)
                {
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = 80,
                    Top = 80,
                    ShowActivated = false,
                };
                try
                {
                    qlWin.Show();
                    await PumpAndLayoutAsync(qlWin);
                    var bmpQl = RenderDetachedCardOnCanvas(qlWin, 560, 460, CaptureDpi, Color.FromRgb(0xF7, 0xF5, 0xF1));
                    AssertNonBlankBitmap(bmpQl);
                    if (shouldSave) SavePng(bmpQl, Path.Combine(v4Dir!, "06-v4-quicklook-template.png"));
                }
                finally
                {
                    qlWin.Close();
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
}
