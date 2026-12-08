using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PressInsert.App.Localization;
using PressInsert.App.Services;
using PressInsert.App.Themes;
using PressInsert.App.ViewModels;
using PressInsert.App.Views;
using PressInsert.App.Views.Dialogs;
using PressInsert.Core.Contracts;
using Xunit;
using AppThemeMode = PressInsert.Core.Contracts.ThemeMode;

namespace PressInsert.App.Tests;

[Collection("WpfSta")]
public sealed class InputAndPopupContrastAuditTests(WpfStaTestHost host)
{
    private const double CaptureDpi = 144.0;
    private const double ActiveMinContrast = 4.5;
    private const double DisabledMinContrast = 3.0;

    public static IEnumerable<object[]> AllSixSkinThemeCombinations()
    {
        foreach (var skin in new[] { AppSkin.Original, AppSkin.Juice1, AppSkin.Gestalt })
        {
            foreach (var theme in new[] { AppThemeMode.Light, AppThemeMode.Dark })
            {
                yield return [skin, theme];
            }
        }
    }

    [Theory]
    [MemberData(nameof(AllSixSkinThemeCombinations))]
    public async Task AllWindowsAndDialogs_InputsPopupsMenusAndInlineEditors_PassStrictWcagContrast(
        AppSkin skin,
        AppThemeMode themeMode)
    {
        await host.RunAsync(async () =>
        {
            using var services = new TestAppServices();
            var loc = new LocalizationService();
            loc.ApplyLocale("zh-CN");
            var theme = new ThemeManager(services.DwmHelper, services.Logger);
            theme.Apply(themeMode, skin);
            var sound = new SoundFeedbackService(services.Logger) { IsEnabled = false };
            var thumbs = new ThumbnailLoader();
            var memory = new TemplateSessionMemory();

            var vm = new MainViewModel(services, theme, loc, sound, thumbs, memory, services.Logger);
            vm.Initialize();

            try
            {
                var (workLibId, aliasCardId, rapidIdCardId, templateRecord, imageRecord, plainRecord) =
                    SeedAuditWorkspace(services, vm);

                vm.ReloadLibrariesAndContents(workLibId);
                vm.Toasts.Clear();

                // 1. MainWindow with SELECTED cards actively editing inline alias AND inline Rapid ID
                var aliasCard = vm.ContentList.Single(c => c.Id == aliasCardId);
                var rapidIdCard = vm.ContentList.Single(c => c.Id == rapidIdCardId);
                vm.HandleCardClick(aliasCard, isCtrl: false, isShift: false);
                vm.HandleCardClick(rapidIdCard, isCtrl: true, isShift: false);

                aliasCard.IsEditingRapidAlias = true;
                aliasCard.EditingRapidAliasText = "demo_alias";
                rapidIdCard.IsEditingRapidId = true;
                rapidIdCard.EditingRapidIdText = "108";

                var mainWindow = new MainWindow(vm)
                {
                    Width = 840,
                    Height = 960,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = -2400,
                    Top = 40,
                    ShowActivated = false,
                };

                try
                {
                    mainWindow.Show();
                    await PumpAndLayoutAsync(mainWindow);

                    var violations = new List<string>();

                    // Explicitly verify InlineAliasInput exists, renders, and survives Focus() + SelectAll()
                    var inlineAliasInputs = FindVisualDescendants<TextBox>(mainWindow)
                        .Where(tb => tb.IsVisible && AutomationProperties.GetAutomationId(tb) == "InlineAliasInput")
                        .ToList();
                    Assert.NotEmpty(inlineAliasInputs);

                    var inlineAliasBox = inlineAliasInputs[0];
                    Assert.True(inlineAliasBox.ActualWidth >= 50, $"[{skin}/{themeMode}] InlineAliasInput width too small: {inlineAliasBox.ActualWidth}");
                    Assert.True(inlineAliasBox.ActualHeight >= 16, $"[{skin}/{themeMode}] InlineAliasInput height too small: {inlineAliasBox.ActualHeight}");

                    // Focus & SelectAll exactly as OnInlineRapidAliasVisibleChanged does at runtime
                    inlineAliasBox.Focus();
                    Keyboard.Focus(inlineAliasBox);
                    inlineAliasBox.SelectAll();
                    await PumpAndLayoutAsync(mainWindow);

                    // Verify no .NET 10 Fluent white background hijack on the inner Border of InlineAliasInput
                    AuditInlineAliasTemplateSurface(inlineAliasBox, skin, themeMode, violations);

                    // Audit full MainWindow visual tree (TextBoxes, ComboBoxes, Buttons, CheckBoxes, RadioButtons)
                    AuditElementSubtree(mainWindow, $"MainWindow({skin}/{themeMode})", violations);

                    // Audit CardContextMenu + dynamic MoveToLibraryMenu + LibraryTabContextMenu + ToolTip
                    AuditResourceContextMenu(mainWindow, "CardContextMenu", $"CardContextMenu({skin}/{themeMode})", violations);
                    AuditResourceContextMenu(mainWindow, "LibraryTabContextMenu", $"LibraryTabContextMenu({skin}/{themeMode})", violations);
                    AuditThemedToolTip(skin, themeMode, violations);

                    // Audit ComboBox dropdown items (Sort & Tag combos)
                    foreach (var combo in FindVisualDescendants<ComboBox>(mainWindow).Where(c => c.IsVisible))
                    {
                        AuditComboBoxItems(combo, $"MainWindow.ComboBox({AutomationProperties.GetAutomationId(combo)})[{skin}/{themeMode}]", violations);
                    }

                    // 2. ContentEditorDialog (Text, URL, File modes)
                    foreach (var contentType in new[] { ContentType.Text, ContentType.Url, ContentType.File })
                    {
                        var editorVm = new ContentEditorViewModel(services.ExpressionParser, services.TemplateEngine);
                        editorVm.SelectedContentType = contentType;
                        editorVm.TextValue = "Hello {{customer}} from {{region=APAC|EMEA}}";
                        editorVm.UrlValue = "https://fxmqs.com/press-insert";
                        editorVm.FilePath = imageRecord.FilePath ?? string.Empty;
                        editorVm.RapidAlias = "demo_alias";
                        editorVm.NoteText = "Audit note";
                        editorVm.TagsText = "release, qa";

                        var editorDialog = new ContentEditorDialog(editorVm, "Edit Content", _ => true)
                        {
                            WindowStartupLocation = WindowStartupLocation.Manual,
                            Left = -2400,
                            Top = 40,
                            ShowActivated = false,
                        };
                        try
                        {
                            editorDialog.Show();
                            await PumpAndLayoutAsync(editorDialog);
                            AuditElementSubtree(editorDialog, $"ContentEditorDialog({contentType})[{skin}/{themeMode}]", violations);
                        }
                        finally
                        {
                            editorDialog.Close();
                        }
                    }

                    // 3. LibraryNameDialog
                    var libDialog = new LibraryNameDialog("Rename Library", "Workspace Snippets")
                    {
                        WindowStartupLocation = WindowStartupLocation.Manual,
                        Left = -2400,
                        Top = 40,
                        ShowActivated = false,
                    };
                    try
                    {
                        libDialog.Show();
                        await PumpAndLayoutAsync(libDialog);
                        AuditElementSubtree(libDialog, $"LibraryNameDialog[{skin}/{themeMode}]", violations);
                    }
                    finally
                    {
                        libDialog.Close();
                    }

                    // 4. SettingsDialog (all 3 tabs: General, Rapid Insert, Data Management)
                    var settingsSnapshot = vm.Settings;
                    var settingsVm = new SettingsViewModel(
                        services,
                        theme,
                        loc,
                        sound,
                        services.Logger,
                        settingsSnapshot,
                        _ => { },
                        () => { });
                    var settingsDialog = new SettingsDialog(settingsVm)
                    {
                        WindowStartupLocation = WindowStartupLocation.Manual,
                        Left = -2400,
                        Top = 40,
                        ShowActivated = false,
                    };
                    try
                    {
                        settingsDialog.Show();
                        for (var tabIndex = 0; tabIndex < 3; tabIndex++)
                        {
                            settingsVm.SelectedTabIndex = tabIndex;
                            await PumpAndLayoutAsync(settingsDialog);
                            AuditElementSubtree(settingsDialog, $"SettingsDialog(Tab{tabIndex})[{skin}/{themeMode}]", violations);
                            foreach (var combo in FindVisualDescendants<ComboBox>(settingsDialog).Where(c => c.IsVisible))
                            {
                                AuditComboBoxItems(combo, $"SettingsDialog.Tab{tabIndex}.Combo({AutomationProperties.GetAutomationId(combo)})[{skin}/{themeMode}]", violations);
                            }
                        }
                    }
                    finally
                    {
                        settingsDialog.Close();
                    }

                    // 5. TemplateVariablesWindow (both free-text TextBox & choice ComboBox)
                    var tplSpecs = new List<TemplateVariableSpec>
                    {
                        new("customer", "Acme Corp", []),
                        new("region", "APAC", ["APAC", "EMEA", "AMER"]),
                    };
                    var tplVm = new TemplateVariablesViewModel(tplSpecs, memory, "VS Code");
                    var tplWindow = new TemplateVariablesWindow(tplVm)
                    {
                        WindowStartupLocation = WindowStartupLocation.Manual,
                        Left = -2400,
                        Top = 40,
                        ShowActivated = false,
                    };
                    try
                    {
                        tplWindow.Show();
                        await PumpAndLayoutAsync(tplWindow);
                        AuditElementSubtree(tplWindow, $"TemplateVariablesWindow[{skin}/{themeMode}]", violations);
                        foreach (var combo in FindVisualDescendants<ComboBox>(tplWindow).Where(c => c.IsVisible))
                        {
                            AuditComboBoxItems(combo, $"TemplateVariablesWindow.Combo[{skin}/{themeMode}]", violations);
                        }
                    }
                    finally
                    {
                        tplWindow.Close();
                    }

                    // 6. QuickLookWindow (Template mode + Image/OCR mode + PlainText mode)
                    foreach (var (qlLabel, record, cachedOcr) in new (string, ContentRecord, string?)[]
                             {
                                 ("Template", templateRecord, null),
                                 ("ImageOcr", imageRecord, "Extracted OCR invoice #PI-2026-08"),
                                 ("PlainText", plainRecord, null),
                             })
                    {
                        var qlVm = new QuickLookViewModel(
                            record,
                            "Workspace Snippets",
                            services.TemplateEngine,
                            thumbs,
                            memory,
                            loc,
                            "Clipboard sample text",
                            cachedOcr,
                            null);
                        var qlWindow = new QuickLookWindow(qlVm, loc)
                        {
                            WindowStartupLocation = WindowStartupLocation.Manual,
                            Left = -2400,
                            Top = 40,
                            ShowActivated = false,
                        };
                        try
                        {
                            qlWindow.Show();
                            await PumpAndLayoutAsync(qlWindow);
                            foreach (var roBox in FindVisualDescendants<TextBox>(qlWindow).Where(t => t.IsVisible && t.IsReadOnly))
                            {
                                roBox.Focus();
                                Keyboard.Focus(roBox);
                                roBox.SelectAll();
                            }
                            await PumpAndLayoutAsync(qlWindow);
                            AuditElementSubtree(qlWindow, $"QuickLookWindow({qlLabel})[{skin}/{themeMode}]", violations);
                        }
                        finally
                        {
                            qlWindow.Close();
                        }
                    }

                    // 7. MediaPreviewDialog (ReadOnly PreviewTextBox)
                    var mediaVm = new MediaPreviewViewModel(plainRecord, thumbs);
                    var mediaDialog = new MediaPreviewDialog(mediaVm, loc)
                    {
                        WindowStartupLocation = WindowStartupLocation.Manual,
                        Left = -2400,
                        Top = 40,
                        ShowActivated = false,
                    };
                    try
                    {
                        mediaDialog.Show();
                        await PumpAndLayoutAsync(mediaDialog);
                        var previewBox = FindVisualDescendants<TextBox>(mediaDialog)
                            .FirstOrDefault(t => t.IsVisible && AutomationProperties.GetAutomationId(t) == "PreviewTextBox");
                        Assert.NotNull(previewBox);
                        previewBox.Focus();
                        Keyboard.Focus(previewBox);
                        previewBox.SelectAll();
                        await PumpAndLayoutAsync(mediaDialog);
                        AuditElementSubtree(mediaDialog, $"MediaPreviewDialog[{skin}/{themeMode}]", violations);
                    }
                    finally
                    {
                        mediaDialog.Close();
                    }

                    // 8. CaretAutocompleteWindow
                    var caretVm = new CaretAutocompleteViewModel(loc);
                    caretVm.UpdateFromTriggerBuffer(
                        "--de",
                        [templateRecord, imageRecord, plainRecord],
                        (r, q) => (r.RapidAlias ?? string.Empty).Contains(q, StringComparison.OrdinalIgnoreCase),
                        r => r.TextValue ?? r.FilePath ?? string.Empty,
                        r => r.ContentType.ToString());
                    var caretWindow = new CaretAutocompleteWindow(caretVm, services.DwmHelper)
                    {
                        WindowStartupLocation = WindowStartupLocation.Manual,
                        Left = -2400,
                        Top = 40,
                        ShowActivated = false,
                    };
                    try
                    {
                        caretWindow.Show();
                        await PumpAndLayoutAsync(caretWindow);
                        AuditElementSubtree(caretWindow, $"CaretAutocompleteWindow[{skin}/{themeMode}]", violations);
                    }
                    finally
                    {
                        caretWindow.Close();
                    }

                    Assert.True(
                        violations.Count == 0,
                        $"Contrast audit failed for {skin}/{themeMode} ({violations.Count} violations):\n" +
                        string.Join("\n", violations.Take(40)));
                }
                finally
                {
                    mainWindow.AllowFinalClose();
                    mainWindow.Close();
                }
            }
            finally
            {
                vm.Dispose();
                theme.Dispose();
                sound.Dispose();
            }
        });
    }

    [Fact]
    public async Task CaptureContrastAuditScreenshots_At144Dpi_ProducesCrispVisibleInputs()
    {
        await host.RunAsync(async () =>
        {
            var outputDir = Environment.GetEnvironmentVariable("PRESSINSERT_CONTRAST_SCREENSHOT_DIR");
            var shouldSave = !string.IsNullOrWhiteSpace(outputDir);
            if (shouldSave)
            {
                Directory.CreateDirectory(outputDir!);
            }

            using var services = new TestAppServices();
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
                var (workLibId, aliasCardId, _, templateRecord, _, _) = SeedAuditWorkspace(services, vm);
                vm.ReloadLibrariesAndContents(workLibId);
                vm.Toasts.Clear();

                var aliasCard = vm.ContentList.Single(c => c.Id == aliasCardId);
                vm.HandleCardClick(aliasCard, isCtrl: false, isShift: false);
                aliasCard.IsEditingRapidAlias = true;
                aliasCard.EditingRapidAliasText = "demo_alias";

                var mainWindow = new MainWindow(vm)
                {
                    Width = 840,
                    Height = 760,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = 40,
                    Top = 40,
                    ShowActivated = false,
                };

                try
                {
                    mainWindow.Show();
                    await PumpAndLayoutAsync(mainWindow);

                    // 1. Original Light — selected card actively editing alias
                    await RenderInlineAliasScenarioAsync(
                        theme,
                        mainWindow,
                        AppSkin.Original,
                        AppThemeMode.Light,
                        shouldSave ? Path.Combine(outputDir!, "01-original-light-edit-alias.png") : null);

                    // 2. Original Dark — selected card actively editing alias
                    await RenderInlineAliasScenarioAsync(
                        theme,
                        mainWindow,
                        AppSkin.Original,
                        AppThemeMode.Dark,
                        shouldSave ? Path.Combine(outputDir!, "02-original-dark-edit-alias.png") : null);

                    // 3. Juice1 Light — selected card actively editing alias
                    await RenderInlineAliasScenarioAsync(
                        theme,
                        mainWindow,
                        AppSkin.Juice1,
                        AppThemeMode.Light,
                        shouldSave ? Path.Combine(outputDir!, "03-juice1-light-edit-alias.png") : null);

                    // 4. Gestalt Light — selected card actively editing alias
                    await RenderInlineAliasScenarioAsync(
                        theme,
                        mainWindow,
                        AppSkin.Gestalt,
                        AppThemeMode.Light,
                        shouldSave ? Path.Combine(outputDir!, "04-gestalt-light-edit-alias.png") : null);

                    // Reset back to Original Light for dialog captures
                    theme.Apply(AppThemeMode.Light, AppSkin.Original);
                    await PumpAndLayoutAsync(mainWindow);

                    // 5. Light SettingsDialog (Rapid Insert tab showing CheckBoxes + TextBoxes + Buttons)
                    var settingsVm = new SettingsViewModel(
                        services,
                        theme,
                        loc,
                        sound,
                        services.Logger,
                        vm.Settings,
                        _ => { },
                        () => { },
                        initialTabIndex: 1);
                    var settingsDialog = new SettingsDialog(settingsVm)
                    {
                        Width = 700,
                        Height = 640,
                        WindowStartupLocation = WindowStartupLocation.Manual,
                        Left = 60,
                        Top = 60,
                        ShowActivated = false,
                    };
                    try
                    {
                        settingsDialog.Show();
                        await PumpAndLayoutAsync(settingsDialog);
                        var bmp = RenderWindowContent(settingsDialog, CaptureDpi);
                        AssertNonBlankBitmap(bmp);
                        if (shouldSave) SavePng(bmp, Path.Combine(outputDir!, "05-light-settings-dialog.png"));
                    }
                    finally
                    {
                        settingsDialog.Close();
                    }

                    // 6. Light ContentEditorDialog (Radios + TextBoxes + Template Badges + CheckBox)
                    var editorVm = new ContentEditorViewModel(services.ExpressionParser, services.TemplateEngine)
                    {
                        SelectedContentType = ContentType.Text,
                        TextValue = "你好 {{customer}}，已确认 {{region=华东|华南|海外}} 发货单号。",
                        RapidAlias = "order_reply",
                        NoteText = "发货确认标准模板",
                        TagsText = "客服, 模板",
                        IsStarred = true,
                    };
                    var editorDialog = new ContentEditorDialog(editorVm, "编辑内容", _ => true)
                    {
                        WindowStartupLocation = WindowStartupLocation.Manual,
                        Left = 60,
                        Top = 60,
                        ShowActivated = false,
                    };
                    try
                    {
                        editorDialog.Show();
                        await PumpAndLayoutAsync(editorDialog);
                        var bmp = RenderWindowContent(editorDialog, CaptureDpi);
                        AssertNonBlankBitmap(bmp);
                        if (shouldSave) SavePng(bmp, Path.Combine(outputDir!, "06-light-content-editor-dialog.png"));
                    }
                    finally
                    {
                        editorDialog.Close();
                    }

                    // 7. Light QuickLookWindow (Live Template TextBox + ComboBox)
                    var qlVm = new QuickLookViewModel(
                        templateRecord,
                        "工作常用片段",
                        services.TemplateEngine,
                        thumbs,
                        memory,
                        loc,
                        "实时剪贴板正文示例",
                        null,
                        null);
                    var qlWindow = new QuickLookWindow(qlVm, loc)
                    {
                        WindowStartupLocation = WindowStartupLocation.Manual,
                        Left = 60,
                        Top = 60,
                        ShowActivated = false,
                    };
                    try
                    {
                        qlWindow.Show();
                        await PumpAndLayoutAsync(qlWindow);
                        var bmp = RenderWindowContent(qlWindow, CaptureDpi);
                        AssertNonBlankBitmap(bmp);
                        if (shouldSave) SavePng(bmp, Path.Combine(outputDir!, "07-light-quicklook-window.png"));
                    }
                    finally
                    {
                        qlWindow.Close();
                    }
                }
                finally
                {
                    mainWindow.AllowFinalClose();
                    mainWindow.Close();
                }
            }
            finally
            {
                vm.Dispose();
                theme.Dispose();
                sound.Dispose();
            }
        });
    }

    private static async Task RenderInlineAliasScenarioAsync(
        ThemeManager theme,
        MainWindow mainWindow,
        AppSkin skin,
        AppThemeMode themeMode,
        string? savePath)
    {
        theme.Apply(themeMode, skin);
        await PumpAndLayoutAsync(mainWindow);

        var inlineAliasBox = FindVisualDescendants<TextBox>(mainWindow)
            .FirstOrDefault(tb => tb.IsVisible && AutomationProperties.GetAutomationId(tb) == "InlineAliasInput");
        Assert.NotNull(inlineAliasBox);
        inlineAliasBox.Focus();
        Keyboard.Focus(inlineAliasBox);
        inlineAliasBox.SelectAll();
        await PumpAndLayoutAsync(mainWindow);

        var bmp = RenderWindowContent(mainWindow, CaptureDpi);
        AssertNonBlankBitmap(bmp);
        AssertInlineAliasTextVisibleInRenderedBitmap(mainWindow, inlineAliasBox, bmp, CaptureDpi, $"{skin}/{themeMode}");
        if (!string.IsNullOrWhiteSpace(savePath))
        {
            SavePng(bmp, savePath);
        }
    }

    private static (long WorkLibId, long AliasCardId, long RapidIdCardId, ContentRecord TemplateRecord, ContentRecord ImageRecord, ContentRecord PlainRecord)
        SeedAuditWorkspace(TestAppServices services, MainViewModel vm)
    {
        var pngPath = WpfStaTestHost.CreateSamplePreviewPng(Path.Combine(services.TempRoot, "audit-thumb.png"), 320, 200);

        vm.CreateLibrary("工作常用片段");
        var workLibId = vm.SelectedLibrary!.Id;
        vm.CreateLibrary("AI 提示词");

        var aliasRecord = services.Database.CreateContent(new CreateContentRequest(
            LibraryId: workLibId,
            ContentType: ContentType.Text,
            TextValue: "白底与暗底内联编辑别名高对比度回归验证卡片，聚焦全选状态下文字与光标均清晰锐利。",
            RapidAlias: "demo_alias",
            NoteText: "内联别名编辑验证卡片",
            Tags: ["对比度", "回归"],
            IsStarred: true));

        var rapidIdRecord = services.Database.CreateContent(new CreateContentRequest(
            LibraryId: workLibId,
            ContentType: ContentType.Text,
            TextValue: "第二张选中卡片用于同步验证内联 Rapid ID 编辑框与未设别名按钮对比度。",
            RapidAlias: null,
            NoteText: "内联 ID 编辑验证卡片",
            Tags: ["qa"],
            IsStarred: true));

        var templateRecord = services.Database.CreateContent(new CreateContentRequest(
            LibraryId: workLibId,
            ContentType: ContentType.Text,
            TextValue: "你好 {{customer=张三}}，你的 {{region=华东|华南|海外}} 工单已处理完毕，引用内容：{{clipboard}}",
            RapidAlias: "tpl_reply",
            NoteText: "实时模板变量预览",
            Tags: ["模板"],
            IsStarred: false));

        var imageRecord = services.Database.CreateContent(new CreateContentRequest(
            LibraryId: workLibId,
            ContentType: ContentType.File,
            FilePath: pngPath,
            RapidAlias: "ocr_img",
            NoteText: "离线 OCR 图片示例",
            Tags: ["图片"],
            IsStarred: false));

        var plainRecord = services.Database.CreateContent(new CreateContentRequest(
            LibraryId: workLibId,
            ContentType: ContentType.Text,
            TextValue: "dotnet test windows-native/PressInsert.Native.sln -c Release -p:TreatWarningsAsErrors=true",
            RapidAlias: "build_cmd",
            NoteText: "纯文本只读预览",
            Tags: ["cli"],
            IsStarred: false));

        return (workLibId, aliasRecord.Id, rapidIdRecord.Id, templateRecord, imageRecord, plainRecord);
    }

    private static void AuditInlineAliasTemplateSurface(
        TextBox inlineAliasBox,
        AppSkin skin,
        AppThemeMode themeMode,
        List<string> violations)
    {
        var fgColor = ResolveBrushColor(inlineAliasBox.Foreground);
        var effectiveBg = ResolveEffectiveBackgroundColor(inlineAliasBox);
        if (fgColor is null)
        {
            violations.Add($"[{skin}/{themeMode}] InlineAliasInput Foreground is null/non-solid.");
            return;
        }

        // Check if template's inner Border painted an unexpected opaque color (e.g., Fluent #FFFFFF hijack)
        if (inlineAliasBox.Template?.FindName("Bd", inlineAliasBox) is Border bd &&
            bd.Background is SolidColorBrush bdBrush &&
            bdBrush.Color.A > 0)
        {
            var bdEffective = AlphaComposite(bdBrush.Color, effectiveBg);
            var bdRatio = ContrastRatio(fgColor.Value, bdEffective);
            if (bdRatio < ActiveMinContrast)
            {
                violations.Add(
                    $"[{skin}/{themeMode}] InlineAliasInput inner Bd background {FormatHex(bdBrush.Color)} clashes with Foreground {FormatHex(fgColor.Value)} (contrast {bdRatio:F2}:1 < {ActiveMinContrast:F1}:1).");
            }
        }

        var ratio = ContrastRatio(fgColor.Value, effectiveBg);
        if (ratio < ActiveMinContrast)
        {
            violations.Add(
                $"[{skin}/{themeMode}] InlineAliasInput Foreground {FormatHex(fgColor.Value)} on Background {FormatHex(effectiveBg)} = {ratio:F2}:1 (< {ActiveMinContrast:F1}:1).");
        }
    }

    private static void AuditResourceContextMenu(
        FrameworkElement owner,
        string resourceKey,
        string contextLabel,
        List<string> violations)
    {
        if (owner.TryFindResource(resourceKey) is not ContextMenu menu)
        {
            violations.Add($"{contextLabel}: missing ContextMenu resource '{resourceKey}'.");
            return;
        }

        // Populate a realistic child item under MoveToLibraryMenu when present
        foreach (var item in menu.Items.OfType<MenuItem>())
        {
            if (string.Equals(item.Tag as string, "MoveToLibraryMenu", StringComparison.Ordinal) && item.Items.Count == 0)
            {
                item.Items.Add(new MenuItem { Header = new TextBlock { Text = "AI 提示词" } });
            }
        }

        menu.ApplyTemplate();
        menu.Measure(new Size(320, 600));
        menu.Arrange(new Rect(0, 0, 260, 420));
        menu.UpdateLayout();

        var menuBg = ResolveBrushColor(menu.Background) ?? ResolveEffectiveBackgroundColor(owner);
        foreach (var item in menu.Items.OfType<MenuItem>())
        {
            AuditMenuItem(item, menuBg, contextLabel, violations);
            foreach (var child in item.Items.OfType<MenuItem>())
            {
                AuditMenuItem(child, menuBg, $"{contextLabel} > Submenu", violations);
            }
        }
    }

    private static void AuditMenuItem(MenuItem item, Color menuBg, string contextLabel, List<string> violations)
    {
        item.ApplyTemplate();
        var fg = ResolveBrushColor(item.Foreground);
        if (fg is null)
        {
            violations.Add($"{contextLabel} MenuItem '{item.Header}': Foreground is null/non-solid.");
            return;
        }

        var itemBg = ResolveBrushColor(item.Background) is Color bgColor && bgColor.A > 0
            ? AlphaComposite(bgColor, menuBg)
            : menuBg;
        var opacity = item.IsEnabled ? 1.0 : 0.62;
        var blendedFg = ApplyOpacityOver(fg.Value, itemBg, opacity);
        var minRatio = item.IsEnabled ? ActiveMinContrast : DisabledMinContrast;
        var ratio = ContrastRatio(blendedFg, itemBg);
        if (ratio < minRatio)
        {
            violations.Add(
                $"{contextLabel} MenuItem '{item.Header}': FG {FormatHex(blendedFg)} on BG {FormatHex(itemBg)} = {ratio:F2}:1 (< {minRatio:F1}:1).");
        }
    }

    private static void AuditThemedToolTip(AppSkin skin, AppThemeMode themeMode, List<string> violations)
    {
        var tip = new ToolTip { Content = "编辑别名 (--alias)" };
        tip.ApplyTemplate();
        tip.Measure(new Size(320, 100));
        tip.Arrange(new Rect(0, 0, 220, 40));
        tip.UpdateLayout();

        var fg = ResolveBrushColor(tip.Foreground);
        var bg = ResolveBrushColor(tip.Background);
        if (fg is null || bg is null)
        {
            violations.Add($"ToolTip[{skin}/{themeMode}]: Foreground or Background is null/non-solid.");
            return;
        }

        var opaqueBg = bg.Value.A == 255 ? bg.Value : AlphaComposite(bg.Value, themeMode == AppThemeMode.Dark ? Colors.Black : Colors.White);
        var ratio = ContrastRatio(fg.Value, opaqueBg);
        if (ratio < ActiveMinContrast)
        {
            violations.Add($"ToolTip[{skin}/{themeMode}]: FG {FormatHex(fg.Value)} on BG {FormatHex(opaqueBg)} = {ratio:F2}:1 (< {ActiveMinContrast:F1}:1).");
        }
    }

    private static void AuditComboBoxItems(ComboBox combo, string contextLabel, List<string> violations)
    {
        var popupBg = ResolveThemeBrushColor("OverlayCardBrush") ?? ResolveEffectiveBackgroundColor(combo);
        var surfaceHover = ResolveThemeBrushColor("SurfaceHoverBrush") ?? popupBg;
        var accentSoft = ResolveThemeBrushColor("AccentSoftBrush") ?? popupBg;
        var accentText = ResolveThemeBrushColor("AccentTextBrush");
        var fgBrush = ResolveThemeBrushColor("ForegroundBrush");

        if (fgBrush is not null)
        {
            var normalRatio = ContrastRatio(fgBrush.Value, popupBg);
            if (normalRatio < ActiveMinContrast)
            {
                violations.Add($"{contextLabel} ComboBoxItem normal: FG {FormatHex(fgBrush.Value)} on {FormatHex(popupBg)} = {normalRatio:F2}:1 (< {ActiveMinContrast:F1}:1).");
            }

            var hoverRatio = ContrastRatio(fgBrush.Value, surfaceHover);
            if (hoverRatio < ActiveMinContrast)
            {
                violations.Add($"{contextLabel} ComboBoxItem hover: FG {FormatHex(fgBrush.Value)} on {FormatHex(surfaceHover)} = {hoverRatio:F2}:1 (< {ActiveMinContrast:F1}:1).");
            }
        }

        if (accentText is not null)
        {
            var selectedRatio = ContrastRatio(accentText.Value, accentSoft);
            if (selectedRatio < ActiveMinContrast)
            {
                violations.Add($"{contextLabel} ComboBoxItem selected: FG {FormatHex(accentText.Value)} on {FormatHex(accentSoft)} = {selectedRatio:F2}:1 (< {ActiveMinContrast:F1}:1).");
            }
        }

        foreach (var itemObj in combo.Items)
        {
            if (itemObj is ComboBoxItem cbi)
            {
                cbi.ApplyTemplate();
                var itemFg = ResolveBrushColor(cbi.Foreground);
                if (itemFg is null)
                {
                    violations.Add($"{contextLabel} ComboBoxItem '{cbi.Content}': Foreground is null.");
                    continue;
                }

                var ratio = ContrastRatio(itemFg.Value, popupBg);
                if (ratio < ActiveMinContrast)
                {
                    violations.Add($"{contextLabel} ComboBoxItem '{cbi.Content}': FG {FormatHex(itemFg.Value)} on {FormatHex(popupBg)} = {ratio:F2}:1 (< {ActiveMinContrast:F1}:1).");
                }
            }
        }
    }

    private static void AuditElementSubtree(DependencyObject root, string contextLabel, List<string> violations)
    {
        foreach (var element in FindVisualDescendants<FrameworkElement>(root))
        {
            if (!element.IsVisible || element.ActualWidth <= 0 || element.ActualHeight <= 0)
            {
                continue;
            }

            if (element is TextBoxBase textBox)
            {
                AuditTextBoxBase(textBox, contextLabel, violations);
            }
            else if (element is ComboBox combo)
            {
                AuditControlForeground(combo, contextLabel, "ComboBox", violations);
            }
            else if (element is CheckBox checkBox)
            {
                AuditControlForeground(checkBox, contextLabel, "CheckBox", violations);
            }
            else if (element is RadioButton radioButton)
            {
                AuditControlForeground(radioButton, contextLabel, "RadioButton", violations);
            }
            else if (element is Button button && HasDirectTextContent(button))
            {
                AuditControlForeground(button, contextLabel, "Button", violations);
            }
        }
    }

    private static void AuditTextBoxBase(TextBoxBase textBox, string contextLabel, List<string> violations)
    {
        var id = AutomationProperties.GetAutomationId(textBox);
        var label = string.IsNullOrWhiteSpace(id) ? textBox.Name : id;
        if (string.IsNullOrWhiteSpace(label)) label = textBox.GetType().Name;

        var bg = ResolveEffectiveBackgroundColor(textBox);
        var opacity = ComputeEffectiveOpacity(textBox);
        var minRatio = textBox.IsEnabled ? ActiveMinContrast : DisabledMinContrast;

        var fg = ResolveBrushColor(textBox.Foreground);
        if (fg is null)
        {
            violations.Add($"{contextLabel} TextBox({label}): Foreground is null/non-solid.");
        }
        else
        {
            var effectiveFg = ApplyOpacityOver(fg.Value, bg, opacity);
            var fgRatio = ContrastRatio(effectiveFg, bg);
            if (fgRatio < minRatio)
            {
                violations.Add($"{contextLabel} TextBox({label}): FG {FormatHex(effectiveFg)} on BG {FormatHex(bg)} = {fgRatio:F2}:1 (< {minRatio:F1}:1).");
            }
        }

        // CaretBrush check
        var caret = ResolveBrushColor(textBox.CaretBrush);
        if (caret is null)
        {
            violations.Add($"{contextLabel} TextBox({label}): CaretBrush is null/non-solid.");
        }
        else if (textBox.IsEnabled)
        {
            var caretRatio = ContrastRatio(caret.Value, bg);
            if (caretRatio < ActiveMinContrast)
            {
                violations.Add($"{contextLabel} TextBox({label}): CaretBrush {FormatHex(caret.Value)} on BG {FormatHex(bg)} = {caretRatio:F2}:1 (< {ActiveMinContrast:F1}:1).");
            }
        }

        // SelectionBrush + SelectionTextBrush check (WPF paints SelectionBrush as a translucent
        // adorner over glyphs, so SelectionOpacity MUST stay <= 0.35 so selected text is never blotted out!)
        var selBg = ResolveBrushColor(textBox.SelectionBrush);
        var selFg = ResolveBrushColor(textBox.SelectionTextBrush);
        if (selBg is null)
        {
            violations.Add($"{contextLabel} TextBox({label}): SelectionBrush is null/non-solid.");
        }
        else if (selFg is null)
        {
            violations.Add($"{contextLabel} TextBox({label}): SelectionTextBrush is null/non-solid.");
        }
        else if (textBox.IsEnabled)
        {
            if (textBox.SelectionOpacity > 0.35)
            {
                violations.Add(
                    $"{contextLabel} TextBox({label}): SelectionOpacity {textBox.SelectionOpacity:F2} > 0.35 risks blotting out selected text in WPF's overlay selection adorner.");
            }
            var effectiveSelBg = ApplyOpacityOver(selBg.Value, bg, Math.Clamp(textBox.SelectionOpacity, 0.0, 1.0));
            var selRatio = ContrastRatio(selFg.Value, effectiveSelBg);
            if (selRatio < ActiveMinContrast)
            {
                violations.Add(
                    $"{contextLabel} TextBox({label}): SelectionTextBrush {FormatHex(selFg.Value)} on SelectionBrush {FormatHex(effectiveSelBg)} (opacity {textBox.SelectionOpacity:F2}) = {selRatio:F2}:1 (< {ActiveMinContrast:F1}:1).");
            }
        }
    }

    private static void AuditControlForeground(Control control, string contextLabel, string kind, List<string> violations)
    {
        // Skip internal template helper buttons (e.g., ComboBox internal ToggleButton, ScrollBar buttons)
        if (control.TemplatedParent is not null)
        {
            return;
        }

        var id = AutomationProperties.GetAutomationId(control);
        var label = !string.IsNullOrWhiteSpace(id) ? id : control.Name;
        if (string.IsNullOrWhiteSpace(label)) label = kind;

        var bg = ResolveEffectiveBackgroundColor(control);
        var opacity = ComputeEffectiveOpacity(control);
        var minRatio = control.IsEnabled ? ActiveMinContrast : DisabledMinContrast;

        var fg = ResolveBrushColor(control.Foreground);
        if (fg is null)
        {
            violations.Add($"{contextLabel} {kind}({label}): Foreground is null/non-solid.");
            return;
        }

        var effectiveFg = ApplyOpacityOver(fg.Value, bg, opacity);
        var ratio = ContrastRatio(effectiveFg, bg);
        if (ratio < minRatio)
        {
            violations.Add($"{contextLabel} {kind}({label}): FG {FormatHex(effectiveFg)} on BG {FormatHex(bg)} = {ratio:F2}:1 (< {minRatio:F1}:1).");
        }
    }

    private static bool HasDirectTextContent(Button button)
    {
        if (button.Content is string s && !string.IsNullOrWhiteSpace(s))
        {
            return true;
        }
        return false;
    }

    private static Color ResolveEffectiveBackgroundColor(DependencyObject element)
    {
        var layers = new List<Color>();
        DependencyObject? cur = element;
        while (cur is not null)
        {
            Brush? bg = cur switch
            {
                Border b => b.Background,
                Panel p => p.Background,
                Control c => c.Background,
                _ => null,
            };

            if (bg is SolidColorBrush scb && scb.Color.A > 0)
            {
                var elemOpacity = cur is UIElement uie ? Math.Clamp(uie.Opacity, 0.0, 1.0) : 1.0;
                var effectiveAlpha = (byte)Math.Round(scb.Color.A * elemOpacity);
                if (effectiveAlpha > 0)
                {
                    layers.Add(Color.FromArgb(effectiveAlpha, scb.Color.R, scb.Color.G, scb.Color.B));
                    if (effectiveAlpha == 255)
                    {
                        break;
                    }
                }
            }

            cur = VisualTreeHelper.GetParent(cur) ?? LogicalTreeHelper.GetParent(cur);
        }

        var result = ResolveThemeBrushColor("AppBackgroundBrush") ?? Colors.White;
        for (var i = layers.Count - 1; i >= 0; i--)
        {
            result = AlphaComposite(layers[i], result);
        }
        return result;
    }

    private static double ComputeEffectiveOpacity(DependencyObject element)
    {
        var opacity = 1.0;
        DependencyObject? cur = element;
        while (cur is not null)
        {
            if (cur is UIElement uie)
            {
                opacity *= Math.Clamp(uie.Opacity, 0.0, 1.0);
            }
            cur = VisualTreeHelper.GetParent(cur);
        }
        return opacity;
    }

    private static Color? ResolveThemeBrushColor(string key)
    {
        var app = Application.Current;
        if (app?.TryFindResource(key) is SolidColorBrush scb)
        {
            return scb.Color;
        }
        return null;
    }

    private static Color? ResolveBrushColor(Brush? brush) =>
        brush is SolidColorBrush scb ? scb.Color : null;

    private static Color ApplyOpacityOver(Color fg, Color bg, double opacity)
    {
        var alpha = (byte)Math.Round(fg.A * Math.Clamp(opacity, 0.0, 1.0));
        return AlphaComposite(Color.FromArgb(alpha, fg.R, fg.G, fg.B), bg);
    }

    private static Color AlphaComposite(Color top, Color bottom)
    {
        var a = top.A / 255.0;
        var inv = 1.0 - a;
        var r = (byte)Math.Round(top.R * a + bottom.R * inv);
        var g = (byte)Math.Round(top.G * a + bottom.G * inv);
        var b = (byte)Math.Round(top.B * a + bottom.B * inv);
        return Color.FromRgb(r, g, b);
    }

    private static double ContrastRatio(Color fg, Color bg)
    {
        var l1 = RelativeLuminance(fg);
        var l2 = RelativeLuminance(bg);
        var lighter = Math.Max(l1, l2);
        var darker = Math.Min(l1, l2);
        return (lighter + 0.05) / (darker + 0.05);
    }

    private static double RelativeLuminance(Color c)
    {
        static double Linear(byte channel)
        {
            var s = channel / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Linear(c.R) + 0.7152 * Linear(c.G) + 0.0722 * Linear(c.B);
    }

    private static string FormatHex(Color c) => $"#{c.A:X2}{c.R:X2}{c.G:X2}{c.B:X2}";

    private static IEnumerable<T> FindVisualDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        var queue = new Queue<DependencyObject>();
        queue.Enqueue(root);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            var count = VisualTreeHelper.GetChildrenCount(current);
            for (var i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(current, i);
                if (child is T typed)
                {
                    yield return typed;
                }
                queue.Enqueue(child);
            }
        }
    }

    private static async Task PumpAndLayoutAsync(Window window)
    {
        WpfStaTestHost.PumpDispatcher(DispatcherPriority.Loaded);
        window.UpdateLayout();
        WpfStaTestHost.PumpDispatcher(DispatcherPriority.Render);
        await Task.Delay(30);
        WpfStaTestHost.PumpDispatcher(DispatcherPriority.Background);
        window.UpdateLayout();
    }

    private static BitmapSource RenderWindowContent(Window window, double dpi)
    {
        var visual = window.Content as FrameworkElement ?? window;
        visual.UpdateLayout();
        var isFrameless = window.WindowStyle == WindowStyle.None && window.AllowsTransparency;
        var dipWidth = Math.Max(1.0, isFrameless ? window.ActualWidth : visual.ActualWidth);
        var dipHeight = Math.Max(1.0, isFrameless ? window.ActualHeight : visual.ActualHeight);

        var scale = dpi / 96.0;
        var pxWidth = (int)Math.Ceiling(dipWidth * scale);
        var pxHeight = (int)Math.Ceiling(dipHeight * scale);

        var rtb = new RenderTargetBitmap(pxWidth, pxHeight, dpi, dpi, PixelFormats.Pbgra32);
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            var bg = window.Background is SolidColorBrush scb && scb.Color.A > 0
                ? scb
                : new SolidColorBrush(Color.FromRgb(0xF7, 0xF5, 0xF1));
            dc.DrawRectangle(bg, null, new Rect(0, 0, dipWidth, dipHeight));
            var vb = new VisualBrush(isFrameless ? window : visual)
            {
                Stretch = Stretch.None,
                AlignmentX = AlignmentX.Left,
                AlignmentY = AlignmentY.Top,
            };
            dc.DrawRectangle(vb, null, new Rect(0, 0, dipWidth, dipHeight));
        }

        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }

    private static void AssertInlineAliasTextVisibleInRenderedBitmap(
        Window window,
        TextBox inlineAliasBox,
        BitmapSource bmp,
        double dpi,
        string label)
    {
        var visual = window.Content as Visual ?? window;
        var topLeft = inlineAliasBox.TransformToAncestor(visual).Transform(new Point(0, 0));
        var scale = dpi / 96.0;
        var x0 = Math.Clamp((int)Math.Floor(topLeft.X * scale), 0, bmp.PixelWidth - 1);
        var y0 = Math.Clamp((int)Math.Floor(topLeft.Y * scale), 0, bmp.PixelHeight - 1);
        var x1 = Math.Clamp((int)Math.Ceiling((topLeft.X + inlineAliasBox.ActualWidth) * scale), x0 + 1, bmp.PixelWidth);
        var y1 = Math.Clamp((int)Math.Ceiling((topLeft.Y + inlineAliasBox.ActualHeight) * scale), y0 + 1, bmp.PixelHeight);

        var stride = bmp.PixelWidth * 4;
        var pixels = new byte[stride * bmp.PixelHeight];
        bmp.CopyPixels(pixels, stride, 0);

        double minLum = 1.0;
        double maxLum = 0.0;
        for (var y = y0; y < y1; y++)
        {
            var row = y * stride;
            for (var x = x0; x < x1; x++)
            {
                var idx = row + x * 4;
                var lum = RelativeLuminance(Color.FromRgb(pixels[idx + 2], pixels[idx + 1], pixels[idx]));
                if (lum < minLum) minLum = lum;
                if (lum > maxLum) maxLum = lum;
            }
        }

        var pixelContrast = (maxLum + 0.05) / (minLum + 0.05);
        Assert.True(
            pixelContrast >= 4.5,
            $"[{label}] Rendered pixels inside InlineAliasInput box lack visible text contrast ({pixelContrast:F2}:1 < 4.5:1; minLum={minLum:F3}, maxLum={maxLum:F3}).");
    }

    private static void AssertNonBlankBitmap(BitmapSource bmp)
    {
        Assert.True(bmp.PixelWidth >= 300);
        Assert.True(bmp.PixelHeight >= 200);
        var stride = bmp.PixelWidth * 4;
        var pixels = new byte[stride * bmp.PixelHeight];
        bmp.CopyPixels(pixels, stride, 0);
        var distinct = new HashSet<int>();
        for (var i = 0; i < pixels.Length; i += 64)
        {
            distinct.Add((pixels[i] << 16) | (pixels[i + 1] << 8) | pixels[i + 2]);
            if (distinct.Count > 24) break;
        }
        Assert.True(distinct.Count > 24, "Rendered screenshot appears blank or flat single-color.");
    }

    private static void SavePng(BitmapSource bmp, string path)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        encoder.Save(fs);
    }
}
