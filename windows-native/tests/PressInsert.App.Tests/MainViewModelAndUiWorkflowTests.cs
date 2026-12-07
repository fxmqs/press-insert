using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using PressInsert.App.Infrastructure;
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
public sealed class MainViewModelAndUiWorkflowTests(WpfStaTestHost host)
{
    private static (MainViewModel Vm, ThemeManager Theme, LocalizationService Loc, SoundFeedbackService Sound, ThumbnailLoader Thumbs, TemplateSessionMemory Memory) CreateVmStack(TestAppServices services)
    {
        var loc = new LocalizationService();
        loc.ApplyLocale("en");
        var theme = new ThemeManager(services.DwmHelper, services.Logger);
        theme.ApplyTheme(AppThemeMode.Light);
        var sound = new SoundFeedbackService(services.Logger) { IsEnabled = false };
        var thumbs = new ThumbnailLoader();
        var memory = new TemplateSessionMemory();

        var vm = new MainViewModel(services, theme, loc, sound, thumbs, memory, services.Logger);
        vm.Initialize();
        return (vm, theme, loc, sound, thumbs, memory);
    }

    [Fact]
    public void LibraryCrud_KeepsClipboardHistoryPinnedFirst_AndSupportsCreateRenameClearDelete()
    {
        host.Run(() =>
        {
            using var services = new TestAppServices();
            var (vm, theme, _, sound, _, _) = CreateVmStack(services);
            try
            {
                Assert.Single(vm.Libraries);
                Assert.True(vm.Libraries[0].IsClipboard);
                Assert.False(vm.CanRenameOrDeleteSelectedLibrary);

                vm.CreateLibrary("Work Snippets");
                Assert.Equal(2, vm.Libraries.Count);
                Assert.True(vm.Libraries[0].IsClipboard);
                Assert.Equal("Work Snippets", vm.SelectedLibrary!.DisplayName);
                Assert.True(vm.CanRenameOrDeleteSelectedLibrary);

                // Add content, rename, clear, delete
                var editor = new ContentEditorViewModel(services.ExpressionParser, services.TemplateEngine)
                {
                    SelectedContentType = ContentType.Text,
                    TextValue = "Quick snippet",
                };
                Assert.NotNull(vm.SaveContentFromEditor(editor));
                Assert.Single(vm.ContentList);

                vm.RenameSelectedLibrary("Engineering Prompts");
                Assert.Equal("Engineering Prompts", vm.SelectedLibrary!.DisplayName);

                vm.ClearSelectedLibrary();
                Assert.Empty(vm.ContentList);

                vm.DeleteSelectedLibrary();
                Assert.Single(vm.Libraries);
                Assert.True(vm.Libraries[0].IsClipboard);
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
    public void ContentCrud_SupportsTextUrlFileSubtypesAndTemplates_WithEditorValidation()
    {
        host.Run(() =>
        {
            using var services = new TestAppServices();
            var (vm, theme, _, sound, _, _) = CreateVmStack(services);
            try
            {
                vm.CreateLibrary("Assets");

                // Real temp files for Image, Audio, Video, Generic
                var pngPath = WpfStaTestHost.CreateSamplePreviewPng(Path.Combine(services.TempRoot, "sample.png"));
                var mp3Path = Path.Combine(services.TempRoot, "cue.mp3");
                var mp4Path = Path.Combine(services.TempRoot, "demo.mp4");
                var pdfPath = Path.Combine(services.TempRoot, "spec.pdf");
                File.WriteAllBytes(mp3Path, [0x49, 0x44, 0x33, 0x03]);
                File.WriteAllBytes(mp4Path, [0x00, 0x00, 0x00, 0x18]);
                File.WriteAllText(pdfPath, "%PDF-1.7");

                // Validate invalid alias rejected
                var badEditor = new ContentEditorViewModel(services.ExpressionParser, services.TemplateEngine)
                {
                    SelectedContentType = ContentType.Text,
                    TextValue = "Alpha intro",
                    RapidAlias = "12345", // numeric-only alias invalid
                };
                Assert.False(badEditor.ValidateAll());
                Assert.True(badEditor.HasAliasValidationError);

                // Create Text + Template
                var tplEditor = new ContentEditorViewModel(services.ExpressionParser, services.TemplateEngine)
                {
                    SelectedContentType = ContentType.Text,
                    TextValue = "Hello {{user}} in {{city}}!",
                    RapidAlias = "tpl_greet",
                    NoteText = "Greeting template",
                    TagsText = "greeting, template",
                    IsStarred = true,
                };
                Assert.True(tplEditor.ValidateAll());
                Assert.Equal(["user", "city"], tplEditor.DetectedVariables);
                Assert.NotNull(vm.SaveContentFromEditor(tplEditor));

                // Create URL
                var urlEditor = new ContentEditorViewModel(services.ExpressionParser, services.TemplateEngine)
                {
                    SelectedContentType = ContentType.Url,
                    UrlValue = "https://github.com/ThreeArisesAll/press-insert",
                    RapidAlias = "site_u",
                    TagsText = "docs",
                };
                Assert.True(urlEditor.ValidateAll());
                Assert.NotNull(vm.SaveContentFromEditor(urlEditor));

                // Create File items (Image, Audio, Video, Generic)
                foreach (var (path, alias) in new[] { (pngPath, "pic_f"), (mp3Path, "aud_f"), (mp4Path, "vid_f"), (pdfPath, "doc_f") })
                {
                    var fEditor = new ContentEditorViewModel(services.ExpressionParser, services.TemplateEngine)
                    {
                        SelectedContentType = ContentType.File,
                        FilePath = path,
                        RapidAlias = alias,
                    };
                    Assert.True(fEditor.ValidateAll());
                    Assert.NotNull(vm.SaveContentFromEditor(fEditor));
                }

                Assert.Equal(6, vm.ContentList.Count);
                Assert.Equal(FileSubtype.Image, vm.ContentList.Single(c => c.RapidAlias == "pic_f").FileSubtype);
                Assert.Equal(FileSubtype.Audio, vm.ContentList.Single(c => c.RapidAlias == "aud_f").FileSubtype);
                Assert.Equal(FileSubtype.Video, vm.ContentList.Single(c => c.RapidAlias == "vid_f").FileSubtype);
                Assert.Equal(FileSubtype.Generic, vm.ContentList.Single(c => c.RapidAlias == "doc_f").FileSubtype);
                Assert.True(vm.ContentList.Single(c => c.RapidAlias == "tpl_greet").HasTemplateVariables);

                // Verify real ContentEditorDialog & SettingsDialog instantiate cleanly on STA thread
                var editorDialog = new ContentEditorDialog(tplEditor, "Edit", _ => true);
                Assert.Equal("Edit", editorDialog.Title);
                editorDialog.Close();

                var settingsVm = new SettingsViewModel(services, theme, vm.Localization, sound, services.Logger, vm.Settings, vm.ApplySettingsSnapshot, () => { });
                var settingsDialog = new SettingsDialog(settingsVm);
                Assert.NotNull(settingsDialog);
                settingsDialog.Close();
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
    public async Task OrderedMultiSelection_ShiftRange_AndCtrlAToggle_InsertInExactClickOrder()
    {
        await host.RunAsync(async () =>
        {
            using var services = new TestAppServices();
            var (vm, theme, _, sound, _, _) = CreateVmStack(services);
            try
            {
                vm.CreateLibrary("SelectionLib");
                var libId = vm.SelectedLibrary!.Id;
                services.Database.CreateContent(new CreateContentRequest(libId, ContentType.Text, TextValue: "First", RapidAlias: "one"));
                services.Database.CreateContent(new CreateContentRequest(libId, ContentType.Text, TextValue: "Second", RapidAlias: "two"));
                services.Database.CreateContent(new CreateContentRequest(libId, ContentType.Text, TextValue: "Third", RapidAlias: "three"));
                vm.ReloadLibrariesAndContents(libId);

                var c0 = vm.ContentList[0];
                var c1 = vm.ContentList[1];
                var c2 = vm.ContentList[2];

                // Click card at index 2, then Ctrl+Click card at index 0 -> exact click order [c2 (#1), c0 (#2)]
                vm.HandleCardClick(c2, isCtrl: false, isShift: false);
                Assert.Equal("selected", c2.SelectionOrderStatus);
                vm.HandleCardClick(c0, isCtrl: true, isShift: false);
                Assert.Equal(1, c2.SelectionOrder);
                Assert.Equal(2, c0.SelectionOrder);
                Assert.Equal("#1", c2.SelectionOrderStatus);
                Assert.Equal("#2", c0.SelectionOrderStatus);
                Assert.Equal(string.Empty, c1.SelectionOrderStatus);
                Assert.False(c1.IsSelected);

                await vm.InsertSelectedAsync();
                Assert.Single(services.PasteExecutorSpy.OrderedInserts);
                var inserted = services.PasteExecutorSpy.OrderedInserts[0];
                Assert.Equal([c2.Record.TextValue, c0.Record.TextValue], inserted.Contents.Select(c => c.TextValue).ToList());
                Assert.Equal($"{c2.Record.TextValue} {c0.Record.TextValue}", inserted.Plan.Steps[0].Part.Value);

                // Shift+Click range from First to Third selects all 3
                vm.HandleCardClick(c0, isCtrl: false, isShift: false);
                vm.HandleCardClick(c2, isCtrl: false, isShift: true);
                Assert.Equal(3, vm.SelectedCount);

                // Ctrl+A toggles all off then all on
                vm.ToggleSelectAll();
                Assert.Equal(0, vm.SelectedCount);
                vm.ToggleSelectAll();
                Assert.Equal(3, vm.SelectedCount);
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
    public void StarPartitionAlwaysAboveUnstarred_AcrossAll5SortModes_AndSearchFilters()
    {
        host.Run(() =>
        {
            using var services = new TestAppServices();
            var (vm, theme, _, sound, _, _) = CreateVmStack(services);
            try
            {
                vm.CreateLibrary("LibA");
                var libA = vm.SelectedLibrary!.Id;
                vm.CreateLibrary("LibB");
                var libB = vm.SelectedLibrary!.Id;

                services.Database.CreateContent(new CreateContentRequest(libA, ContentType.Text, TextValue: "Unstarred zebra", NoteText: "zeta", RapidAlias: "z_item", Tags: ["alpha"], IsStarred: false));
                services.Database.CreateContent(new CreateContentRequest(libA, ContentType.Url, UrlValue: "https://example.org", NoteText: "alpha", RapidAlias: "a_star", Tags: ["web"], IsStarred: true));
                services.Database.CreateContent(new CreateContentRequest(libA, ContentType.Text, TextValue: "Starred beta", NoteText: "beta", RapidAlias: "b_star", Tags: ["alpha"], IsStarred: true));
                services.Database.CreateContent(new CreateContentRequest(libB, ContentType.Text, TextValue: "Global match item", RapidAlias: "g_item", Tags: ["globaltag"], IsStarred: false));

                vm.ReloadLibrariesAndContents(libA);

                foreach (var mode in Enum.GetValues<SortMode>())
                {
                    foreach (var dir in Enum.GetValues<SortDirection>())
                    {
                        vm.SortMode = mode;
                        vm.SortDirection = dir;

                        Assert.Equal(3, vm.ContentList.Count);
                        Assert.True(vm.ContentList[0].IsStarred, $"Expected index 0 starred for {mode}/{dir}");
                        Assert.True(vm.ContentList[0].IsFirstStarred, $"Expected pinned header on first starred card for {mode}/{dir}");
                        Assert.True(vm.ContentList[1].IsStarred, $"Expected index 1 starred for {mode}/{dir}");
                        Assert.False(vm.ContentList[1].IsFirstStarred, $"Expected pinned header only on first starred card for {mode}/{dir}");
                        Assert.False(vm.ContentList[2].IsStarred, $"Expected index 2 unstarred for {mode}/{dir}");
                        Assert.True(vm.ContentList[2].IsFirstUnstarred, $"Expected divider on first unstarred card for {mode}/{dir}");
                    }
                }

                // Search Current with Type chip URL
                vm.FilterUrl = true;
                Assert.True(vm.IsSearchOrFilterActive);
                Assert.Empty(vm.ContentList);
                Assert.Single(vm.SearchResultsList);
                Assert.Equal(ContentType.Url, vm.SearchResultsList[0].ContentType);

                // Tag filter
                vm.ClearSearch();
                vm.SelectedTagFilter = "alpha";
                Assert.Equal(2, vm.SearchResultsList.Count);

                // Global search reaches LibB
                vm.ClearSearch();
                vm.SearchScope = SearchScope.Global;
                vm.SearchQuery = "Global match";
                Assert.Single(vm.SearchResultsList);
                Assert.Equal("g_item", vm.SearchResultsList[0].RapidAlias);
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
    public void SwapMode_SupportsManualIntraLibraryReorder_BlocksCrossStar_AndTransfersCrossLibrary()
    {
        host.Run(() =>
        {
            using var services = new TestAppServices();
            var (vm, theme, _, sound, _, _) = CreateVmStack(services);
            try
            {
                vm.CreateLibrary("SourceLib");
                var sourceLibId = vm.SelectedLibrary!.Id;
                vm.CreateLibrary("DestLib");
                var destLibId = vm.SelectedLibrary!.Id;

                var s1 = services.Database.CreateContent(new CreateContentRequest(sourceLibId, ContentType.Text, TextValue: "Starred 1", IsStarred: true));
                var u1 = services.Database.CreateContent(new CreateContentRequest(sourceLibId, ContentType.Text, TextValue: "Unstarred 1", IsStarred: false));
                var u2 = services.Database.CreateContent(new CreateContentRequest(sourceLibId, ContentType.Text, TextValue: "Unstarred 2", IsStarred: false));
                var u3 = services.Database.CreateContent(new CreateContentRequest(sourceLibId, ContentType.Text, TextValue: "Unstarred 3", IsStarred: false));

                vm.ReloadLibrariesAndContents(sourceLibId);
                vm.SortMode = SortMode.Manual;
                vm.SortDirection = SortDirection.Asc;

                // CreateContent prepends newest items at the top of the unstarred partition: [s1, u3, u2, u1]
                var initialOrder = vm.ContentList.Select(c => c.Id).ToList();
                Assert.Equal([s1.Id, u3.Id, u2.Id, u1.Id], initialOrder);

                // Select top unstarred card (u3) and enter Swap Mode
                var cardU3 = vm.ContentList.Single(c => c.Id == u3.Id);
                var cardU1 = vm.ContentList.Single(c => c.Id == u1.Id);
                var cardS1 = vm.ContentList.Single(c => c.Id == s1.Id);

                vm.HandleCardClick(cardU3, isCtrl: false, isShift: false);
                vm.ToggleSwapMode();
                Assert.True(vm.IsSwapMode);

                // Attempting cross-star swap (unstarred onto starred) must be blocked (stay in swap mode, order unchanged)
                vm.HandleCardClick(cardS1, isCtrl: false, isShift: false);
                Assert.True(vm.IsSwapMode);
                Assert.Equal([s1.Id, u3.Id, u2.Id, u1.Id], vm.ContentList.Select(c => c.Id).ToList());

                // Clicking u1 moves u3 right below u1 -> [s1, u2, u1, u3]
                vm.HandleCardClick(cardU1, isCtrl: false, isShift: false);
                Assert.False(vm.IsSwapMode);
                Assert.Equal([s1.Id, u2.Id, u1.Id, u3.Id], vm.ContentList.Select(c => c.Id).ToList());

                // Cross-library transfer: select u2, enter Swap Mode, click DestLib tab
                var cardU2 = vm.ContentList.Single(c => c.Id == u2.Id);
                vm.HandleCardClick(cardU2, isCtrl: false, isShift: false);
                vm.ToggleSwapMode();
                var destTab = vm.Libraries.Single(l => l.Id == destLibId);
                Assert.True(destTab.IsSwapTarget);

                vm.OnLibraryTabClicked(destTab);
                Assert.False(vm.IsSwapMode);
                Assert.Equal(3, services.Database.GetContents(sourceLibId).Count);
                Assert.Single(services.Database.GetContents(destLibId));
                Assert.Equal(u2.Id, services.Database.GetContents(destLibId)[0].Id);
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
    public async Task QuickInsert_InputIndicator_CombinesTextAndFile_HandlesBackspaceCancelAndUnknownToken()
    {
        await host.RunAsync(async () =>
        {
            using var services = new TestAppServices();
            var (vm, theme, _, sound, _, _) = CreateVmStack(services);
            try
            {
                vm.CreateLibrary("QuickLib");
                var libId = vm.SelectedLibrary!.Id;
                var pngPath = WpfStaTestHost.CreateSamplePreviewPng(Path.Combine(services.TempRoot, "quick.png"));

                services.Database.CreateContent(new CreateContentRequest(libId, ContentType.Text, TextValue: "Intro paragraph", RapidAlias: "intro_a"));
                services.Database.CreateContent(new CreateContentRequest(libId, ContentType.File, FilePath: pngPath, RapidAlias: "pic_f"));
                vm.ReloadLibrariesAndContents(libId);

                // Type "intro_a" + '+' + "pic_f"
                foreach (var ch in "intro_a") vm.QuickInsert.AppendChar(ch);
                Assert.True(vm.QuickInsert.IsOpen);
                Assert.Contains("Intro paragraph", vm.QuickInsert.PreviewText);

                Assert.True(vm.QuickInsert.ConfirmCurrentTokenSeparator());
                Assert.Single(vm.QuickInsert.ConfirmedTokens);
                Assert.Equal(string.Empty, vm.QuickInsert.CurrentBuffer);

                foreach (var ch in "pic_f") vm.QuickInsert.AppendChar(ch);
                Assert.Contains("Intro paragraph", vm.QuickInsert.PreviewText);
                Assert.Contains("1 file", vm.QuickInsert.PreviewText);
                Assert.DoesNotContain("file(s)", vm.QuickInsert.PreviewText);

                // Backspace all of "pic_f", then one more Backspace pops "intro_a" back into CurrentBuffer
                for (var i = 0; i < "pic_f".Length; i++) vm.QuickInsert.Backspace();
                Assert.Equal(string.Empty, vm.QuickInsert.CurrentBuffer);
                Assert.Single(vm.QuickInsert.ConfirmedTokens);

                vm.QuickInsert.Backspace();
                Assert.Empty(vm.QuickInsert.ConfirmedTokens);
                Assert.Equal("intro_a", vm.QuickInsert.CurrentBuffer);

                // Unknown token yields advisory error and does not insert
                vm.QuickInsert.Reset();
                foreach (var ch in "nope_999") vm.QuickInsert.AppendChar(ch);
                Assert.Null(vm.QuickInsert.TryResolveForInsert());
                Assert.True(vm.QuickInsert.HasError);

                // Esc / Reset closes overlay cleanly
                vm.QuickInsert.Reset();
                Assert.False(vm.QuickInsert.IsOpen);

                // Valid combo intro_a+pic_f executes ordered insert cleanly
                foreach (var ch in "intro_a") vm.QuickInsert.AppendChar(ch);
                Assert.True(vm.QuickInsert.ConfirmCurrentTokenSeparator());
                foreach (var ch in "pic_f") vm.QuickInsert.AppendChar(ch);

                await vm.ExecuteQuickInsertAsync();
                Assert.False(vm.QuickInsert.IsOpen);
                Assert.Single(services.PasteExecutorSpy.OrderedInserts);
                var plan = services.PasteExecutorSpy.OrderedInserts[0].Plan;
                Assert.Equal(2, plan.Steps.Count);
                Assert.Equal("Intro paragraph", plan.Steps[0].Part.Value);
                Assert.True(plan.Steps[1].Part.IsFile);
                Assert.Equal(pngPath, plan.Steps[1].Part.Value);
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
    public async Task DirectInsert_TemplateVariablesWindow_PreservesWhitespace_RemembersSession_AndReleasesSuspendCapture()
    {
        await host.RunAsync(async () =>
        {
            using var services = new TestAppServices();
            var lib = services.Database.CreateLibrary(new CreateLibraryRequest("Templates"));
            services.Database.CreateContent(new CreateContentRequest(
                lib.Id,
                ContentType.Text,
                TextValue: "Hello {{user}} in {{city}}!",
                RapidAlias: "tpl_greet"));

            using var controller = new AppController(services.Logger, services);
            controller.Start();
            try
            {
                var trigger = services.ExpressionParser.ExtractDirectTrigger("--tpl_greet")!;
                Assert.NotNull(trigger);

                // Phase 1 -> Phase 2 (Confirm with leading/trailing spaces preserved verbatim!)
                var completion1 = new TaskCompletionSource<InsertResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                services.PasteExecutorSpy.NextDirectCompletion = completion1;

                var sawSuspendActiveDuringModal = false;
                var timer1 = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(35) };
                timer1.Tick += (_, _) =>
                {
                    var tplWin = Application.Current.Windows.OfType<TemplateVariablesWindow>().FirstOrDefault();
                    if (tplWin is null) return;
                    timer1.Stop();

                    sawSuspendActiveDuringModal = services.KeyboardHookSpy.ActiveSuspendCount == 1;
                    var vm = (TemplateVariablesViewModel)tplWin.DataContext;
                    vm.Fields[0].Value = "  Alice  ";
                    vm.Fields[1].Value = " Tokyo ";

                    var confirmBtn = FindVisualChildByAutomationId<System.Windows.Controls.Button>(tplWin, "TemplateConfirmButton");
                    Assert.NotNull(confirmBtn);
                    confirmBtn!.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                };
                timer1.Start();

                services.KeyboardHookSpy.RaiseDirectTrigger(trigger, new nint(0x1001));
                var result1 = await completion1.Task.WaitAsync(TimeSpan.FromSeconds(5));
                WpfStaTestHost.PumpDispatcher();

                Assert.True(result1.Success);
                Assert.True(sawSuspendActiveDuringModal);
                Assert.Equal(0, services.KeyboardHookSpy.ActiveSuspendCount);
                Assert.Single(services.PasteExecutorSpy.DirectInserts);
                Assert.Equal("Hello   Alice   in  Tokyo !", services.PasteExecutorSpy.DirectInserts[0].Plan.Steps[0].Part.Value);

                // Second trigger: verify session memory pre-fills "  Alice  " / " Tokyo " AND cancel cleanly releases SuspendCapture!
                var completion2 = new TaskCompletionSource<InsertResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                services.PasteExecutorSpy.NextDirectCompletion = completion2;

                string? prefilledUser = null;
                string? prefilledCity = null;
                var timer2 = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(35) };
                timer2.Tick += (_, _) =>
                {
                    var tplWin = Application.Current.Windows.OfType<TemplateVariablesWindow>().FirstOrDefault();
                    if (tplWin is null) return;
                    timer2.Stop();

                    var vm = (TemplateVariablesViewModel)tplWin.DataContext;
                    prefilledUser = vm.Fields[0].Value;
                    prefilledCity = vm.Fields[1].Value;

                    var cancelBtn = FindVisualChildByAutomationId<System.Windows.Controls.Button>(tplWin, "TemplateCancelButton");
                    Assert.NotNull(cancelBtn);
                    cancelBtn!.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                };
                timer2.Start();

                services.KeyboardHookSpy.RaiseDirectTrigger(trigger, new nint(0x1001));
                var result2 = await completion2.Task.WaitAsync(TimeSpan.FromSeconds(5));
                WpfStaTestHost.PumpDispatcher();

                Assert.False(result2.Success);
                Assert.Equal(InsertErrorKind.TemplateCancelled, result2.ErrorKind);
                Assert.Equal("  Alice  ", prefilledUser);
                Assert.Equal(" Tokyo ", prefilledCity);
                Assert.Equal(0, services.KeyboardHookSpy.ActiveSuspendCount);
                Assert.Equal(services.KeyboardHookSpy.TotalSuspendAcquires, services.KeyboardHookSpy.TotalSuspendReleases);
            }
            finally
            {
                controller.MainWindow.AllowFinalClose();
                controller.MainWindow.Close();
            }
        });
    }

    [Fact]
    public void ThemeSwitching_AndLiveLocalizationSwitching_UpdateBrushesDwmAndUiStrings()
    {
        host.Run(() =>
        {
            using var services = new TestAppServices();
            var (vm, theme, loc, sound, _, _) = CreateVmStack(services);
            try
            {
                var window = new MainWindow(vm);
                try
                {
                    window.Measure(new Size(800, 960));
                    window.Arrange(new Rect(0, 0, 800, 960));
                    window.UpdateLayout();

                    // Live hot-swap across Original (v4 Optical Frameless Focal Plane) -> Juice-1 -> Gestalt in Light and Dark modes
                    theme.Apply(AppThemeMode.Light, AppSkin.Original);
                    Assert.Equal(Color.FromRgb(0xF7, 0xF5, 0xF1), ((SolidColorBrush)Application.Current.FindResource("AppBackgroundBrush")).Color);
                    theme.Apply(AppThemeMode.Dark, AppSkin.Original);
                    Assert.Equal(Color.FromRgb(0x0F, 0x11, 0x15), ((SolidColorBrush)Application.Current.FindResource("AppBackgroundBrush")).Color);

                    theme.Apply(AppThemeMode.Light, AppSkin.Juice1);
                    Assert.Equal(Color.FromRgb(0xFA, 0xFA, 0xFA), ((SolidColorBrush)Application.Current.FindResource("AppBackgroundBrush")).Color);
                    theme.Apply(AppThemeMode.Dark, AppSkin.Juice1);
                    Assert.Equal(Color.FromRgb(0x0E, 0x10, 0x13), ((SolidColorBrush)Application.Current.FindResource("AppBackgroundBrush")).Color);

                    theme.Apply(AppThemeMode.Light, AppSkin.Gestalt);
                    Assert.Equal(Color.FromRgb(0xF4, 0xF6, 0xFA), ((SolidColorBrush)Application.Current.FindResource("AppBackgroundBrush")).Color);
                    theme.Apply(AppThemeMode.Dark, AppSkin.Gestalt);
                    Assert.Equal(Color.FromRgb(0x0B, 0x0F, 0x17), ((SolidColorBrush)Application.Current.FindResource("AppBackgroundBrush")).Color);
                    Assert.True(theme.IsDarkEffective);

                    // CycleSkin persists ui_skin setting and updates localized labels
                    theme.ApplySkin(AppSkin.Original);
                    vm.CycleSkinCommand.Execute(null);
                    Assert.Equal(AppSkin.Juice1, vm.CurrentSkin);
                    Assert.Equal("juice1", services.Database.GetSetting(AppSkinExtensions.SettingKey));
                    vm.CycleSkinCommand.Execute(null);
                    Assert.Equal(AppSkin.Gestalt, vm.CurrentSkin);
                    Assert.Equal("gestalt", services.Database.GetSetting(AppSkinExtensions.SettingKey));

                    // Localization en <-> zh-CN live switch
                    loc.ApplyLocale("en");
                    Assert.Equal("Clipboard History", vm.Libraries[0].DisplayName);
                    Assert.Equal("EN", vm.LanguageButtonText);
                    Assert.Equal("Skin: Gestalt", vm.SkinButtonText);

                    loc.ApplyLocale("zh-CN");
                    Assert.Equal("剪贴板历史", vm.Libraries[0].DisplayName);
                    Assert.Equal("中文", vm.LanguageButtonText);
                    Assert.Equal("皮肤：Gestalt", vm.SkinButtonText);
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
    public async Task QuickInsert_DuplicateToken_IntroAPlusIntroA_ResolvesPreviewsAndInsertsTwice()
    {
        await host.RunAsync(async () =>
        {
            using var services = new TestAppServices();
            var (vm, theme, _, sound, _, _) = CreateVmStack(services);
            try
            {
                vm.CreateLibrary("DupLib");
                var libId = vm.SelectedLibrary!.Id;
                services.Database.CreateContent(new CreateContentRequest(libId, ContentType.Text, TextValue: "RepeatMe", RapidAlias: "intro_a"));
                vm.ReloadLibrariesAndContents(libId);

                foreach (var ch in "intro_a") vm.QuickInsert.AppendChar(ch);
                Assert.True(vm.QuickInsert.ConfirmCurrentTokenSeparator());
                foreach (var ch in "intro_a") vm.QuickInsert.AppendChar(ch);

                Assert.Equal("RepeatMe RepeatMe", vm.QuickInsert.PreviewText);
                Assert.False(vm.QuickInsert.HasError);

                var resolved = vm.QuickInsert.TryResolveForInsert();
                Assert.NotNull(resolved);
                Assert.Equal(2, resolved!.Value.Tokens.Count);
                Assert.Equal(2, resolved.Value.Contents.Count);

                await vm.ExecuteQuickInsertAsync();
                Assert.Single(services.PasteExecutorSpy.OrderedInserts);
                Assert.Equal(2, services.PasteExecutorSpy.OrderedInserts[0].Contents.Count);
                Assert.Equal("RepeatMe RepeatMe", services.PasteExecutorSpy.OrderedInserts[0].Plan.Steps[0].Part.Value);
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
    public void StartMinimized_RegisterWakeMessage_EnsuresHandleAndShowsHiddenWindowOnWakeMessage()
    {
        host.Run(() =>
        {
            using var services = new TestAppServices();
            var (vm, theme, _, sound, _, _) = CreateVmStack(services);
            var window = new MainWindow(vm) { ShowActivated = false };
            try
            {
                // Simulate StartMinimized cold start: MainWindow has NEVER been Show()'d yet
                Assert.False(window.IsVisible);
                const uint testWakeMsg = 0x8000 + 0x55; // WM_APP + 0x55
                window.RegisterWakeMessage(testWakeMsg);

                var hwnd = new System.Windows.Interop.WindowInteropHelper(window).Handle;
                Assert.NotEqual(nint.Zero, hwnd);

                // Dispatch native wake message to the hidden HWND and verify MainWindow wakes up
                _ = SendMessageW(hwnd, testWakeMsg, 0, 0);
                Assert.True(window.IsVisible);
            }
            finally
            {
                window.AllowFinalClose();
                window.Close();
                vm.Dispose();
                sound.Dispose();
                theme.Dispose();
            }
        });
    }

    [Fact]
    public void WindowGeometryHelper_ClampsWithinCompact1280x672WorkArea()
    {
        var compactWorkArea = new Rect(0, 0, 1280, 672); // 1920x1080 @ 150% DPI minus taskbar

        var defaultBounds = WindowGeometryHelper.ComputeClampedBounds(null, compactWorkArea);
        Assert.InRange(defaultBounds.Width, WindowGeometryHelper.MinMainWidth, compactWorkArea.Width);
        Assert.InRange(defaultBounds.Height, WindowGeometryHelper.MinMainHeight, compactWorkArea.Height);
        Assert.True(defaultBounds.Top >= compactWorkArea.Top && defaultBounds.Bottom <= compactWorkArea.Bottom);
        Assert.True(defaultBounds.Left >= compactWorkArea.Left && defaultBounds.Right <= compactWorkArea.Right);

        var oversizedPersisted = new WindowGeometry(400, 300, 900, 960);
        var clamped = WindowGeometryHelper.ComputeClampedBounds(oversizedPersisted, compactWorkArea);
        Assert.True(clamped.Width <= compactWorkArea.Width);
        Assert.True(clamped.Height <= compactWorkArea.Height);
        Assert.True(clamped.Top >= compactWorkArea.Top && clamped.Bottom <= compactWorkArea.Bottom);
        Assert.True(clamped.Left >= compactWorkArea.Left && clamped.Right <= compactWorkArea.Right);
    }

    [Fact]
    public async Task HotkeyTargetCapture_IgnoresStaleAsyncExternalTargetChangedWithinGuardWindow()
    {
        await host.RunAsync(async () =>
        {
            using var services = new TestAppServices();
            var (vm, theme, _, sound, _, _) = CreateVmStack(services);
            try
            {
                vm.CreateLibrary("HkLib");
                var libId = vm.SelectedLibrary!.Id;
                var rec = services.Database.CreateContent(new CreateContentRequest(libId, ContentType.Text, TextValue: "Payload", RapidAlias: "p1"));
                vm.ReloadLibrariesAndContents(libId);

                var targetA = new TargetWindowSnapshot(new nint(0xA001), 0, 100, "a.exe", "Target A", false, FocusTargetKind.WindowHandle);
                var targetB = new TargetWindowSnapshot(new nint(0xB002), 0, 200, "b.exe", "Target B", false, FocusTargetKind.WindowHandle);

                // Hotkey synchronously captured Target B at t=10_000
                services.ForegroundTrackerSpy.CurrentTarget = targetA; // Background tracker still lagging behind on Target A
                vm.RecordHotkeyTarget(targetB, nowTicks: 10_000);

                // Stale async ExternalTargetChanged(Target A) arrives 120ms later -> must NOT overwrite Target B!
                Assert.False(vm.TryClearHotkeyTargetOnExternalChange(targetA, nowTicks: 10_120));

                await vm.ExecuteOrderedInsertWorkflowAsync([rec]);
                Assert.Single(services.PasteExecutorSpy.OrderedInserts);
                Assert.Equal(targetB.WindowHandle, services.PasteExecutorSpy.OrderedInserts[0].Target.WindowHandle);

                // Later, outside the guard window (t=11_000), a genuine switch to Target A DOES clear the hotkey target
                Assert.True(vm.TryClearHotkeyTargetOnExternalChange(targetA, nowTicks: 11_000));
                await vm.ExecuteOrderedInsertWorkflowAsync([rec]);
                Assert.Equal(2, services.PasteExecutorSpy.OrderedInserts.Count);
                Assert.Equal(targetA.WindowHandle, services.PasteExecutorSpy.OrderedInserts[1].Target.WindowHandle);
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
    public async Task HotkeyTargetCapture_GenerationGuardPreventsToctouRaceDuringForegroundCheck()
    {
        await host.RunAsync(async () =>
        {
            using var services = new TestAppServices();
            var (vm, theme, _, sound, _, _) = CreateVmStack(services);
            try
            {
                vm.CreateLibrary("ToctouLib");
                var libId = vm.SelectedLibrary!.Id;
                var rec = services.Database.CreateContent(new CreateContentRequest(libId, ContentType.Text, TextValue: "Payload", RapidAlias: "p2"));
                vm.ReloadLibrariesAndContents(libId);

                var targetA = new TargetWindowSnapshot(new nint(0xA101), 0, 101, "a.exe", "Target A", false, FocusTargetKind.WindowHandle);
                var targetB = new TargetWindowSnapshot(new nint(0xB202), 0, 202, "b.exe", "Target B", false, FocusTargetKind.WindowHandle);
                var targetC = new TargetWindowSnapshot(new nint(0xC303), 0, 303, "c.exe", "Target C", false, FocusTargetKind.WindowHandle);

                // Initial hotkey capture recorded Target B at t=10_000
                vm.RecordHotkeyTarget(targetB, nowTicks: 10_000);

                // Simulate TOCTOU race: right inside CaptureForegroundWindow() during TryClearHotkeyTargetOnExternalChange(targetA),
                // a concurrent hotkey press records Target C on another thread!
                services.ForegroundTrackerSpy.CaptureForegroundOverride = () =>
                {
                    vm.RecordHotkeyTarget(targetC, nowTicks: 11_050);
                    return targetA;
                };

                // Generation mismatch must prevent stale callback from wiping out Target C!
                Assert.False(vm.TryClearHotkeyTargetOnExternalChange(targetA, nowTicks: 11_000));

                services.ForegroundTrackerSpy.CaptureForegroundOverride = null;
                services.ForegroundTrackerSpy.CurrentTarget = targetA;
                await vm.ExecuteOrderedInsertWorkflowAsync([rec]);

                Assert.Single(services.PasteExecutorSpy.OrderedInserts);
                Assert.Equal(targetC.WindowHandle, services.PasteExecutorSpy.OrderedInserts[0].Target.WindowHandle);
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
    public void AppLogger_IsolatesUnderPressInsertDataDir_AndSanitizesExceptionPayloads()
    {
        var prev = Environment.GetEnvironmentVariable("PRESSINSERT_DATA_DIR");
        var tempData = Path.Combine(Path.GetTempPath(), "pi-log-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            Environment.SetEnvironmentVariable("PRESSINSERT_DATA_DIR", tempData);
            var resolved = AppLogger.ResolveLogsDirectory();
            Assert.Equal(Path.Combine(tempData, "Logs"), resolved);

            using (var logger = new AppLogger())
            {
                logger.Error("Archive", "Import failed", new InvalidOperationException("SECRET_CLIPBOARD_PAYLOAD_XYZ"));
            }

            var logText = File.ReadAllText(Path.Combine(tempData, "Logs", "pi-native.log"));
            Assert.Contains("InvalidOperationException", logText);
            Assert.DoesNotContain("SECRET_CLIPBOARD_PAYLOAD_XYZ", logText);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PRESSINSERT_DATA_DIR", prev);
            if (Directory.Exists(tempData)) Directory.Delete(tempData, recursive: true);
        }
    }

    [Fact]
    public void TemplateVariablesWindow_ShiftEnter_ReplacesActiveSelectionWithNewline()
    {
        host.Run(() =>
        {
            var tb = new System.Windows.Controls.TextBox { Text = "Hello World" };
            tb.SelectionStart = 6;
            tb.SelectionLength = 5;

            TemplateVariablesWindow.InsertNewlineReplacingSelection(tb);

            Assert.Equal("Hello \n", tb.Text);
            Assert.Equal(7, tb.CaretIndex);
            Assert.Equal(0, tb.SelectionLength);
        });
    }

    [Fact]
    public void MainWindow_DisablesImeAndTextSearchOutsideTextInputs_WhileKeepingSearchInputImeEnabled()
    {
        host.Run(() =>
        {
            using var services = new TestAppServices();
            var (vm, theme, _, sound, _, _) = CreateVmStack(services);
            vm.CreateLibrary("ImeLib");
            var libId = vm.SelectedLibrary!.Id;
            services.Database.CreateContent(new CreateContentRequest(libId, ContentType.Text, TextValue: "Alpha intro", RapidAlias: "intro_a"));
            vm.ReloadLibrariesAndContents(libId);

            var window = new MainWindow(vm) { ShowActivated = false };
            try
            {
                window.Show();
                WpfStaTestHost.PumpDispatcher();
                var hwnd = new WindowInteropHelper(window).Handle;
                Assert.NotEqual(nint.Zero, hwnd);

                var contentList = FindVisualChildByAutomationId<ListBox>(window, "ContentList");
                var searchResultsList = FindVisualChildByAutomationId<ListBox>(window, "SearchResultsList");
                var searchBox = FindVisualChildByAutomationId<TextBox>(window, "SearchInput");
                var createBtn = FindVisualChildByAutomationId<Button>(window, "CreateContentButton");

                Assert.NotNull(contentList);
                Assert.NotNull(searchResultsList);
                Assert.NotNull(searchBox);
                Assert.NotNull(createBtn);

                // ListBoxes must disable WPF TextSearch & IME so Quick Insert receives raw ASCII keystrokes
                Assert.False(contentList!.IsTextSearchEnabled);
                Assert.False(searchResultsList!.IsTextSearchEnabled);
                Assert.False(InputMethod.GetIsInputMethodEnabled(window));
                Assert.False(InputMethod.GetIsInputMethodEnabled(contentList));
                Assert.Equal(InputMethodState.Off, InputMethod.GetPreferredImeState(contentList));
                Assert.False(InputMethod.GetIsInputMethodEnabled(searchResultsList));
                Assert.Equal(InputMethodState.Off, InputMethod.GetPreferredImeState(searchResultsList));

                // Realized ListBoxItem container must also disable IME (attached property is non-inherited)
                var cardItem = contentList.ItemContainerGenerator.ContainerFromIndex(0) as ListBoxItem;
                Assert.NotNull(cardItem);
                Assert.False(InputMethod.GetIsInputMethodEnabled(cardItem!));
                Assert.Equal(InputMethodState.Off, InputMethod.GetPreferredImeState(cardItem!));

                // Focusing ContentListBox must detach Win32 IMM context (himc == 0)
                contentList.Focus();
                Keyboard.Focus(contentList);
                WpfStaTestHost.PumpDispatcher();
                AssertImmDetached(hwnd);

                // Focusing a non-text Button must dynamically disable IME via PreviewGotKeyboardFocus
                createBtn!.Focus();
                Keyboard.Focus(createBtn);
                WpfStaTestHost.PumpDispatcher();
                Assert.False(InputMethod.GetIsInputMethodEnabled(createBtn));
                Assert.Equal(InputMethodState.Off, InputMethod.GetPreferredImeState(createBtn));
                AssertImmDetached(hwnd);

                // SearchInputBox must keep IME enabled so users can search in Chinese/Japanese/Korean
                Assert.True(InputMethod.GetIsInputMethodEnabled(searchBox!));
                searchBox!.Focus();
                Keyboard.Focus(searchBox);
                WpfStaTestHost.PumpDispatcher();
                Assert.True(InputMethod.GetIsInputMethodEnabled(searchBox));

                // Returning focus to ContentListBox detaches IMM again
                contentList.Focus();
                Keyboard.Focus(contentList);
                WpfStaTestHost.PumpDispatcher();
                AssertImmDetached(hwnd);
            }
            finally
            {
                window.AllowFinalClose();
                window.Close();
                vm.Dispose();
                sound.Dispose();
                theme.Dispose();
            }
        });
    }

    [Fact]
    public async Task QuickInsert_InputIndicatorExpression_ExposesFullExpressionInZhCn_AndMissingFileResetsCleanly()
    {
        await host.RunAsync(async () =>
        {
            using var services = new TestAppServices();
            var (vm, theme, loc, sound, _, _) = CreateVmStack(services);
            loc.ApplyLocale("zh-CN");
            vm.CreateLibrary("QiZhLib");
            var libId = vm.SelectedLibrary!.Id;
            var pngPath = WpfStaTestHost.CreateSamplePreviewPng(Path.Combine(services.TempRoot, "zh-quick.png"));
            services.Database.CreateContent(new CreateContentRequest(libId, ContentType.Text, TextValue: "Alpha intro text", RapidAlias: "intro_a"));
            services.Database.CreateContent(new CreateContentRequest(libId, ContentType.File, FilePath: pngPath, RapidAlias: "pic_f"));
            vm.ReloadLibrariesAndContents(libId);

            var window = new MainWindow(vm) { ShowActivated = false };
            try
            {
                window.Show();
                WpfStaTestHost.PumpDispatcher();

                var exprContainer = FindVisualChildByAutomationId<AutomationGroupControl>(window, "InputIndicatorExpression");
                var previewBlock = FindVisualChildByAutomationId<TextBlock>(window, "InputIndicatorPreview");
                Assert.NotNull(exprContainer);
                Assert.NotNull(previewBlock);

                foreach (var ch in "intro_a") vm.QuickInsert.AppendChar(ch);
                WpfStaTestHost.PumpDispatcher();
                Assert.Equal("intro_a", AutomationProperties.GetName(exprContainer!));
                Assert.Equal("Alpha intro text", previewBlock!.Text);

                Assert.True(vm.QuickInsert.ConfirmCurrentTokenSeparator());
                WpfStaTestHost.PumpDispatcher();
                Assert.Equal("intro_a +", AutomationProperties.GetName(exprContainer!));

                foreach (var ch in "pic_f") vm.QuickInsert.AppendChar(ch);
                WpfStaTestHost.PumpDispatcher();
                Assert.Equal("intro_a + pic_f", AutomationProperties.GetName(exprContainer!));
                Assert.Contains("Alpha intro text", previewBlock.Text);
                Assert.Contains("1 个文件", previewBlock.Text);
                Assert.DoesNotContain("输入快插", previewBlock.Text);

                // Delete temp PNG on disk and execute missing-file-only Quick Insert -> must reset cleanly without throwing
                vm.QuickInsert.Reset();
                File.Delete(pngPath);
                foreach (var ch in "pic_f") vm.QuickInsert.AppendChar(ch);
                await vm.ExecuteQuickInsertAsync();
                Assert.False(vm.QuickInsert.IsOpen);
            }
            finally
            {
                window.AllowFinalClose();
                window.Close();
                vm.Dispose();
                sound.Dispose();
                theme.Dispose();
            }
        });
    }

    [Fact]
    public void AllThreeSkins_ResolveAllBrushesAndStyles_AndMeetWcag21AaContrastInLightAndDark()
    {
        host.Run(() =>
        {
            using var services = new TestAppServices();
            var theme = new ThemeManager(services.DwmHelper, services.Logger);
            try
            {
                string[] requiredBrushes =
                [
                    "AccentPrimaryBrush", "AccentPrimaryHoverBrush", "AccentPrimaryPressedBrush",
                    "AccentSecondaryBrush", "AccentTertiaryBrush", "AccentTextBrush",
                    "AccentSoftBrush", "AccentBorderBrush", "AccentForegroundBrush",
                    "UrlAccentTextBrush", "UrlAccentSoftBrush", "UrlAccentBorderBrush",
                    "MediaTypeBgBrush", "MediaTypeBorderBrush", "MediaTypeFgBrush",
                    "TemplateVarBgBrush", "TemplateVarBorderBrush", "TemplateVarFgBrush",
                    "AppBackgroundBrush", "SurfaceBrush", "SurfaceHoverBrush", "SurfaceVariantBrush",
                    "InputBackgroundBrush", "CardBackgroundBrush", "CardHoverBackgroundBrush",
                    "CardSelectedBackgroundBrush", "CardSelectedBorderBrush",
                    "ForegroundBrush", "ForegroundSecondaryBrush", "ForegroundVariantBrush",
                    "BorderSubtleBrush", "BorderStrongBrush",
                    "DestructiveBrush", "DestructiveSoftBrush", "DestructiveBorderBrush",
                    "SuccessBrush", "SuccessSoftBrush", "WarningBrush", "WarningSoftBrush", "StarActiveBrush",
                    "BackdropBrush", "OverlayCardBrush", "OverlaySurfaceBrush", "OverlayFooterBrush",
                    "OverlayInputBufferBrush", "OverlayForegroundBrush", "OverlayMutedBrush",
                    "ToastBackgroundBrush", "ToastForegroundBrush",
                    "KeycapBackgroundBrush", "KeycapBorderBrush", "KeycapForegroundBrush",
                    "QuickBarBackgroundBrush", "QuickBarBorderBrush",
                    "LibraryBarBackgroundBrush", "LibraryBarBorderBrush",
                    "LibraryDockBackgroundBrush", "LibraryDockBorderBrush",
                    "SearchBarBackgroundBrush", "SearchBarBorderBrush",
                    "FilterDockBackgroundBrush", "SectionHeaderPillBgBrush",
                    "TabUnselectedBackgroundBrush", "TabUnselectedBorderBrush", "TabUnselectedForegroundBrush",
                    "TabUnselectedCountBgBrush", "TabUnselectedCountFgBrush",
                    "TabSelectedBackgroundBrush", "TabSelectedBorderBrush", "TabSelectedForegroundBrush",
                    "TabSelectedCountBgBrush", "TabSelectedCountFgBrush", "TabActiveIndicatorBrush",
                    "CardLipBrush", "SignalLipBrush",
                    "OledBackgroundBrush", "OledBorderBrush", "OledForegroundBrush",
                    "OledMutedBrush", "OledMintLedBrush", "OledAmberLedBrush",
                ];

                string[] requiredStyles =
                [
                    "QuickPillButtonStyle", "FilterChipToggleStyle", "FabButtonStyle",
                    "LibraryActionButtonStyle", "LibraryDeleteButtonStyle",
                ];

                (string Fg, string Bg, double MinRatio)[] contrastPairs =
                [
                    ("ForegroundBrush", "AppBackgroundBrush", 4.5),
                    ("ForegroundBrush", "CardBackgroundBrush", 4.5),
                    ("ForegroundBrush", "CardSelectedBackgroundBrush", 4.5),
                    ("ForegroundBrush", "InputBackgroundBrush", 4.5),
                    ("ForegroundSecondaryBrush", "SurfaceBrush", 4.5),
                    ("ForegroundSecondaryBrush", "CardBackgroundBrush", 4.5),
                    ("ForegroundVariantBrush", "CardBackgroundBrush", 4.5),
                    ("ForegroundVariantBrush", "SurfaceBrush", 4.5),
                    ("ForegroundVariantBrush", "SurfaceVariantBrush", 4.5),
                    ("ForegroundVariantBrush", "CardSelectedBackgroundBrush", 4.5),
                    ("AccentForegroundBrush", "AccentPrimaryBrush", 4.5),
                    ("AccentForegroundBrush", "AccentPrimaryHoverBrush", 4.5),
                    ("AccentForegroundBrush", "AccentPrimaryPressedBrush", 4.5),
                    ("AccentTextBrush", "CardBackgroundBrush", 4.5),
                    ("AccentTextBrush", "SurfaceBrush", 4.5),
                    ("AccentTextBrush", "AccentSoftBrush", 4.5),
                    ("AccentTextBrush", "CardSelectedBackgroundBrush", 4.5),
                    ("UrlAccentTextBrush", "UrlAccentSoftBrush", 4.5),
                    ("UrlAccentTextBrush", "CardBackgroundBrush", 4.5),
                    ("MediaTypeFgBrush", "MediaTypeBgBrush", 4.5),
                    ("TemplateVarFgBrush", "TemplateVarBgBrush", 4.5),
                    ("TabUnselectedCountFgBrush", "TabUnselectedCountBgBrush", 4.5),
                    ("TabSelectedCountFgBrush", "TabSelectedCountBgBrush", 4.5),
                    ("DestructiveBrush", "DestructiveSoftBrush", 4.5),
                    ("DestructiveBrush", "CardBackgroundBrush", 4.5),
                    ("SuccessBrush", "SuccessSoftBrush", 4.5),
                    ("WarningBrush", "WarningSoftBrush", 4.5),
                    ("StarActiveBrush", "CardBackgroundBrush", 3.0),
                    ("StarActiveBrush", "CardSelectedBackgroundBrush", 3.0),
                    ("KeycapForegroundBrush", "KeycapBackgroundBrush", 4.5),
                    ("OverlayForegroundBrush", "OverlayCardBrush", 4.5),
                    ("OverlayForegroundBrush", "OverlaySurfaceBrush", 4.5),
                    ("OverlayForegroundBrush", "OverlayInputBufferBrush", 4.5),
                    ("OverlayMutedBrush", "OverlayCardBrush", 4.5),
                    ("OledForegroundBrush", "OledBackgroundBrush", 4.5),
                    ("OledMutedBrush", "OledBackgroundBrush", 4.5),
                    ("OledMintLedBrush", "OledBackgroundBrush", 4.5),
                    ("ToastForegroundBrush", "ToastBackgroundBrush", 4.5),
                ];

                foreach (var skin in new[] { AppSkin.Original, AppSkin.Juice1, AppSkin.Gestalt })
                {
                    foreach (var mode in new[] { AppThemeMode.Light, AppThemeMode.Dark })
                    {
                        theme.Apply(mode, skin);

                        foreach (var key in requiredBrushes)
                        {
                            var brush = Application.Current.TryFindResource(key) as SolidColorBrush;
                            Assert.True(brush is not null, $"Missing SolidColorBrush '{key}' in {skin}/{mode}.");
                        }

                        foreach (var key in requiredStyles)
                        {
                            var style = Application.Current.TryFindResource(key) as Style;
                            Assert.True(style is not null, $"Missing Style '{key}' in {skin}/{mode}.");
                        }

                        foreach (var (fgKey, bgKey, minRatio) in contrastPairs)
                        {
                            var fg = ((SolidColorBrush)Application.Current.FindResource(fgKey)).Color;
                            var bg = ((SolidColorBrush)Application.Current.FindResource(bgKey)).Color;
                            var ratio = ComputeWcagContrast(fg, bg);
                            Assert.True(
                                ratio >= minRatio,
                                $"WCAG AA contrast failed in {skin}/{mode} for {fgKey} ({fg}) on {bgKey} ({bg}): {ratio:F2}:1 < {minRatio:F1}:1");
                        }
                    }
                }
            }
            finally
            {
                theme.Apply(AppThemeMode.Light, AppSkin.Original);
                theme.Dispose();
            }
        });
    }

    private static double ComputeWcagContrast(Color fg, Color bg)
    {
        var l1 = RelativeLuminance(fg);
        var l2 = RelativeLuminance(bg);
        var lighter = Math.Max(l1, l2);
        var darker = Math.Min(l1, l2);
        return (lighter + 0.05) / (darker + 0.05);
    }

    private static double RelativeLuminance(Color c)
    {
        static double Channel(byte v)
        {
            var s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }

        return (0.2126 * Channel(c.R)) + (0.7152 * Channel(c.G)) + (0.0722 * Channel(c.B));
    }

    private static void AssertImmDetached(nint hwnd)
    {
        var himc = ImmGetContext(hwnd);
        if (himc != nint.Zero)
        {
            _ = ImmReleaseContext(hwnd, himc);
        }
        Assert.Equal(nint.Zero, himc);
    }

    [System.Runtime.InteropServices.DllImport("imm32.dll")]
    private static extern nint ImmGetContext(nint hWnd);

    [System.Runtime.InteropServices.DllImport("imm32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool ImmReleaseContext(nint hWnd, nint hIMC);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint SendMessageW(nint hWnd, uint msg, nint wParam, nint lParam);

    [Fact]
    public void UeUpgrades_SelectionCommandDock_CopyTrigger_DropFiles_ClipboardToggle_AndFirstCardSelect()
    {
        host.Run(() =>
        {
            using var services = new TestAppServices();
            var (vm, theme, _, sound, _, _) = CreateVmStack(services);
            try
            {
                vm.CreateLibrary("UeLib");
                var libId = vm.SelectedLibrary!.Id;
                var rec1 = services.Database.CreateContent(new CreateContentRequest(libId, ContentType.Text, TextValue: "First snippet", RapidAlias: "intro_a"));
                var rec2 = services.Database.CreateContent(new CreateContentRequest(libId, ContentType.Text, TextValue: "Second snippet"));
                vm.ReloadLibrariesAndContents(libId);

                var card1 = vm.ContentList.Single(c => c.Id == rec1.Id);
                var card2 = vm.ContentList.Single(c => c.Id == rec2.Id);

                // UE #6: Direct-insert trigger pill syntax + click-to-copy
                Assert.Equal("--intro_a", card1.DirectTriggerSyntax);
                Assert.Equal($"--{rec2.RapidId}", card2.DirectTriggerSyntax);
                Assert.Contains("--intro_a", card1.DirectTriggerTooltip);

                vm.CopyDirectTrigger(card1);
                Assert.Equal("--intro_a", services.ClipboardEngineSpy.LastText);
                Assert.Contains(vm.Toasts, t => t.Message.Contains("--intro_a", StringComparison.Ordinal));

                // UE #3: Floating Selection Command Dock visibility, summary, Copy Selected, Clear, Swap suppression
                Assert.False(vm.IsSelectionDockVisible);
                vm.HandleCardClick(card1, isCtrl: false, isShift: false);
                Assert.True(vm.IsSelectionDockVisible);
                Assert.Contains("1", vm.SelectionDockSummaryText);
                Assert.Contains("Enter", vm.DockInsertButtonText);

                vm.HandleCardClick(card2, isCtrl: true, isShift: false);
                Assert.True(vm.IsSelectionDockVisible);
                Assert.Contains("#1 → #2", vm.SelectionDockSummaryText);

                vm.CopySelectedCommand.Execute(null);
                Assert.Equal("First snippet Second snippet", services.ClipboardEngineSpy.LastText);

                // Swap Mode suppresses Selection Command Dock so banners never conflict
                vm.ToggleSwapMode();
                Assert.True(vm.IsSwapMode);
                Assert.False(vm.IsSelectionDockVisible);
                vm.CancelSwapMode();
                Assert.True(vm.IsSelectionDockVisible);

                vm.ClearSelectionCommand.Execute(null);
                Assert.Equal(0, vm.SelectedCount);
                Assert.False(vm.IsSelectionDockVisible);

                // UE #5: Raycast Ctrl+F -> Down selects first visible card
                Assert.True(vm.SelectFirstVisibleCard());
                Assert.Equal(1, vm.SelectedCount);
                Assert.True(vm.ContentList[0].IsSelected);

                // UE #4: Drag & Drop real local files straight onto MainWindow (skips folders)
                var dropFile = Path.Combine(services.TempRoot, "dropped-note.txt");
                var dropDir = Path.Combine(services.TempRoot, "ignored-folder");
                File.WriteAllText(dropFile, "drag drop payload");
                Directory.CreateDirectory(dropDir);

                var imported = vm.ImportDroppedFiles([dropFile, dropDir]);
                Assert.Equal(1, imported);
                Assert.Contains(vm.ContentList, c => c.ContentType == ContentType.File && string.Equals(c.Record.FilePath, dropFile, StringComparison.OrdinalIgnoreCase));

                // UE #7: Clipboard Monitor status toggle persists cleanly
                var initialMonitor = vm.IsClipboardMonitoringEnabled;
                vm.ToggleClipboardMonitoringCommand.Execute(null);
                Assert.Equal(!initialMonitor, vm.IsClipboardMonitoringEnabled);
                Assert.False(string.IsNullOrWhiteSpace(vm.ClipboardMonitorStatusText));
                Assert.False(string.IsNullOrWhiteSpace(vm.ActiveItemCountText));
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
    public void ThreeSkinLayouts_RenderAt800x960And560x560_WithZeroDuplicateAutomationIds()
    {
        host.Run(() =>
        {
            using var services = new TestAppServices();
            var (vm, theme, _, sound, _, _) = CreateVmStack(services);
            vm.CreateLibrary("LayoutLib");
            var libId = vm.SelectedLibrary!.Id;
            services.Database.CreateContent(new CreateContentRequest(libId, ContentType.Text, TextValue: "Pinned card", RapidAlias: "pin_a", IsStarred: true));
            services.Database.CreateContent(new CreateContentRequest(libId, ContentType.Url, UrlValue: "https://example.org", RapidAlias: "web_u", IsStarred: false));
            vm.ReloadLibrariesAndContents(libId);
            vm.SelectFirstVisibleCard();

            var window = new MainWindow(vm) { ShowActivated = false };
            try
            {
                window.Show();

                string[] uniqueAutomationIds =
                [
                    "QuickSettingsBar",
                    "LibraryManagementBar",
                    "SearchBar",
                    "ContentList",
                    "SearchResultsList",
                    "SelectionCommandDock",
                    "DockInsertSelectedButton",
                    "BottomStatusBar",
                    "ClipboardMonitorStatusButton",
                    "FileDropOverlay",
                    "CreateLibraryButton",
                    "CreateContentButton",
                    "ThemeCycleButton",
                    "SkinCycleButton",
                    "SearchInput",
                ];

                foreach (var skin in new[] { AppSkin.Original, AppSkin.Juice1, AppSkin.Gestalt })
                {
                    theme.Apply(AppThemeMode.Light, skin);

                    foreach (var (w, h) in new[] { (800.0, 960.0), (560.0, 560.0) })
                    {
                        window.Width = w;
                        window.Height = h;
                        window.Measure(new Size(w, h));
                        window.Arrange(new Rect(0, 0, w, h));
                        window.UpdateLayout();
                        WpfStaTestHost.PumpDispatcher();

                        foreach (var aid in uniqueAutomationIds)
                        {
                            var matches = FindAllVisualChildrenByAutomationId(window, aid);
                            Assert.True(
                                matches.Count == 1,
                                $"Expected exactly 1 element with AutomationId '{aid}' in skin={skin} at {w}x{h}, found {matches.Count}.");
                        }
                    }
                }
            }
            finally
            {
                window.AllowFinalClose();
                window.Close();
                vm.Dispose();
                sound.Dispose();
                theme.Dispose();
            }
        });
    }

    [Fact]
    public void InlineRapidAlias_AddEditClear_RejectsInvalidAndDuplicate_AndKeepsImeDisabledOnTextBox()
    {
        host.Run(() =>
        {
            using var services = new TestAppServices();
            var (vm, theme, _, sound, _, _) = CreateVmStack(services);
            vm.CreateLibrary("AliasLib");
            var libId = vm.SelectedLibrary!.Id;
            var recAliased = services.Database.CreateContent(new CreateContentRequest(libId, ContentType.Text, TextValue: "Existing aliased", RapidAlias: "intro_a"));
            var recPlain = services.Database.CreateContent(new CreateContentRequest(libId, ContentType.Text, TextValue: "No alias yet"));
            vm.ReloadLibrariesAndContents(libId);

            var window = new MainWindow(vm) { ShowActivated = false };
            try
            {
                window.Show();
                WpfStaTestHost.PumpDispatcher();

                var plainCard = vm.ContentList.Single(c => c.Id == recPlain.Id);
                Assert.True(plainCard.HasNoRapidAlias);
                Assert.True(plainCard.ShowAddAliasButton);
                Assert.False(plainCard.ShowExistingAliasPill);

                // 1. Begin inline edit on unaliased card (+ Alias) and verify realized TextBox keeps IME OFF
                plainCard.BeginEditRapidAliasCommand!.Execute(null);
                Assert.True(plainCard.IsEditingRapidAlias);
                Assert.False(plainCard.ShowAddAliasButton);
                window.UpdateLayout();
                WpfStaTestHost.PumpDispatcher();

                var contentList = FindVisualChildByAutomationId<ListBox>(window, "ContentList")!;
                var plainContainer = (ListBoxItem)contentList.ItemContainerGenerator.ContainerFromItem(plainCard);
                Assert.NotNull(plainContainer);
                var aliasBox = FindVisualChildByAutomationId<TextBox>(plainContainer, "InlineAliasInput");
                Assert.NotNull(aliasBox);
                Assert.False(InputMethod.GetIsInputMethodEnabled(aliasBox!));
                Assert.Equal(InputMethodState.Off, InputMethod.GetPreferredImeState(aliasBox));

                // 2. Commit new alias inline and verify persisted in pi.db
                Assert.True(vm.CommitInlineRapidAliasEdit(plainCard, "cli_qa"));
                var updatedFromDb = services.Database.GetContent(recPlain.Id)!;
                Assert.Equal("cli_qa", updatedFromDb.RapidAlias);
                var refreshedPlain = vm.ContentList.Single(c => c.Id == recPlain.Id);
                Assert.True(refreshedPlain.HasRapidAlias);
                Assert.Equal("--cli_qa", refreshedPlain.DirectTriggerSyntax);

                // 3. Reject numeric-only invalid alias (123) and preserve prior alias
                vm.Toasts.Clear();
                Assert.False(vm.CommitInlineRapidAliasEdit(refreshedPlain, "123"));
                Assert.Equal("cli_qa", services.Database.GetContent(recPlain.Id)!.RapidAlias);
                Assert.Contains(vm.Toasts, t => t.IsError);

                // 4. Reject case-insensitive duplicate alias (INTRO_A) and preserve prior alias
                vm.Toasts.Clear();
                Assert.False(vm.CommitInlineRapidAliasEdit(refreshedPlain, "INTRO_A"));
                Assert.Equal("cli_qa", services.Database.GetContent(recPlain.Id)!.RapidAlias);
                Assert.Contains(vm.Toasts, t => t.IsError);

                // 5. Edit existing alias inline -> updates pi.db
                Assert.True(vm.CommitInlineRapidAliasEdit(refreshedPlain, "qa_gate"));
                Assert.Equal("qa_gate", services.Database.GetContent(recPlain.Id)!.RapidAlias);

                // 6. Clear alias inline (empty string -> null)
                var editedCard = vm.ContentList.Single(c => c.Id == recPlain.Id);
                Assert.True(vm.CommitInlineRapidAliasEdit(editedCard, "   "));
                Assert.Null(services.Database.GetContent(recPlain.Id)!.RapidAlias);
                var clearedCard = vm.ContentList.Single(c => c.Id == recPlain.Id);
                Assert.True(clearedCard.HasNoRapidAlias);
                Assert.True(clearedCard.ShowAddAliasButton);
                _ = recAliased;
            }
            finally
            {
                window.AllowFinalClose();
                window.Close();
                vm.Dispose();
                sound.Dispose();
                theme.Dispose();
            }
        });
    }

    [Fact]
    public void LayoutModeToggle_PersistsSetting_KeepsUniqueAutomationIds_AndPreservesHiddenUiaPreview()
    {
        host.Run(() =>
        {
            using var services = new TestAppServices();
            var (vm, theme, _, sound, _, _) = CreateVmStack(services);
            vm.CreateLibrary("LayoutModeLib");
            var libId = vm.SelectedLibrary!.Id;
            services.Database.CreateContent(new CreateContentRequest(libId, ContentType.Text, TextValue: "Alpha payload", RapidAlias: "intro_a", IsStarred: true));
            services.Database.CreateContent(new CreateContentRequest(libId, ContentType.Url, UrlValue: "https://example.org"));
            vm.ReloadLibrariesAndContents(libId);
            vm.SelectFirstVisibleCard();

            var window = new MainWindow(vm) { ShowActivated = false };
            try
            {
                window.Show();
                WpfStaTestHost.PumpDispatcher();

                // Default layout mode = SingleColumn
                Assert.Equal(AppLayoutMode.SingleColumn, vm.LayoutMode);
                Assert.True(vm.IsSingleColumnMode);
                Assert.False(vm.IsSplitSidebarActive);

                // Toggle via real LayoutModeToggleButton -> persists "split" in SQLite settings
                var toggleBtn = FindVisualChildByAutomationId<Button>(window, "LayoutModeToggleButton");
                Assert.NotNull(toggleBtn);
                toggleBtn!.Command!.Execute(null);
                Assert.Equal(AppLayoutMode.TwoPaneSplit, vm.LayoutMode);
                Assert.Equal("split", services.Database.GetSetting(AppLayoutModeExtensions.SettingKey));

                // Toggle back -> persists "single"
                toggleBtn.Command.Execute(null);
                Assert.Equal(AppLayoutMode.SingleColumn, vm.LayoutMode);
                Assert.Equal("single", services.Database.GetSetting(AppLayoutModeExtensions.SettingKey));

                // Verify unique AutomationIds across both layout modes at 800x960 and 560x560
                string[] coreIds =
                [
                    "QuickSettingsBar", "LayoutModeToggleButton", "ThemeCycleButton", "SoundToggleButton",
                    "QuickInsertTriggerButton", "SettingsButton", "SkinCycleButton", "LibraryManagementBar",
                    "SearchBar", "ContentList", "SearchResultsList", "SelectionCommandDock",
                    "DockInsertSelectedButton", "BottomStatusBar", "ClipboardMonitorStatusButton",
                    "FileDropOverlay", "CreateLibraryButton", "CreateContentButton", "SearchInput",
                ];

                foreach (var mode in new[] { AppLayoutMode.SingleColumn, AppLayoutMode.TwoPaneSplit })
                {
                    vm.LayoutMode = mode;
                    foreach (var (w, h) in new[] { (800.0, 960.0), (560.0, 560.0) })
                    {
                        window.Width = w;
                        window.Height = h;
                        window.Measure(new Size(w, h));
                        window.Arrange(new Rect(0, 0, w, h));
                        window.UpdateLayout();
                        WpfStaTestHost.PumpDispatcher();

                        foreach (var aid in coreIds)
                        {
                            var matches = FindAllVisualChildrenByAutomationId(window, aid);
                            Assert.True(matches.Count == 1, $"Expected 1 '{aid}' in LayoutMode={mode} at {w}x{h}, found {matches.Count}.");
                        }
                    }
                }

                // Verify InputIndicatorPreview is 0-height hidden visually while still exposing exact PreviewText for UIA E2E
                foreach (var ch in "intro_a") vm.QuickInsert.AppendChar(ch);
                window.UpdateLayout();
                WpfStaTestHost.PumpDispatcher();
                var previewTb = FindVisualChildByAutomationId<TextBlock>(window, "InputIndicatorPreview");
                Assert.NotNull(previewTb);
                Assert.Equal(Visibility.Visible, previewTb!.Visibility);
                Assert.Equal(0.0, previewTb.Height);
                Assert.Equal(0.0, previewTb.Opacity);
                Assert.Equal("Alpha payload", previewTb.Text);
                vm.QuickInsert.Reset();
            }
            finally
            {
                window.AllowFinalClose();
                window.Close();
                vm.Dispose();
                sound.Dispose();
                theme.Dispose();
            }
        });
    }

    [Fact]
    public void QaRegression_560x560SixStates_OledSyncCardHeadersLongAliasDock_AndOpacityWcagAa_AndZhToast()
    {
        host.Run(() =>
        {
            using var services = new TestAppServices();
            var (vm, theme, loc, sound, _, _) = CreateVmStack(services);
            try
            {
                // QA-05: Chinese invalid alias toast must be 100% localized (zero English validation phrases)
                loc.ApplyLocale("zh-CN");
                vm.CreateLibrary("QaProbeLib");
                var libId = vm.SelectedLibrary!.Id;

                var longRec1 = services.Database.CreateContent(new CreateContentRequest(
                    libId, ContentType.Text, TextValue: "First pinned long alias item",
                    RapidAlias: "long_alias_alpha_segment_0001", IsStarred: true));
                var longRec2 = services.Database.CreateContent(new CreateContentRequest(
                    libId, ContentType.Text, TextValue: "Second long alias item for dock check",
                    RapidAlias: "long_alias_beta_segment_0002", IsStarred: false));
                services.Database.CreateContent(new CreateContentRequest(
                    libId, ContentType.Url, UrlValue: "https://github.com/ThreeArisesAll/press-insert",
                    RapidAlias: "repo_url_check"));
                services.Database.CreateContent(new CreateContentRequest(
                    libId, ContentType.Text, TextValue: "Unaliased item for + 设别名 check",
                    RapidAlias: null));
                for (var i = 0; i < 6; i++)
                {
                    services.Database.CreateContent(new CreateContentRequest(
                        libId, ContentType.Text, TextValue: $"Scroll filler card #{i + 1} to verify bottom dock clearance",
                        RapidAlias: $"fill_item_{i + 1}"));
                }

                vm.ReloadLibrariesAndContents(libId);

                var plainCard = vm.ContentList.First(c => c.HasNoRapidAlias);
                foreach (var badAlias in new[] { "123", "bad alias!", new string('a', 65) })
                {
                    vm.Toasts.Clear();
                    Assert.False(vm.CommitInlineRapidAliasEdit(plainCard, badAlias));
                    var errToast = Assert.Single(vm.Toasts, t => t.IsError).Message;
                    Assert.DoesNotContain("Rapid", errToast, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain("alias", errToast, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain("numeric", errToast, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain("character", errToast, StringComparison.OrdinalIgnoreCase);
                }

                // Select the two long-alias cards so SelectionCommandDock displays both long pins
                var c1 = vm.ContentList.Single(c => c.Id == longRec1.Id);
                var c2 = vm.ContentList.Single(c => c.Id == longRec2.Id);
                vm.HandleCardClick(c1, isCtrl: false, isShift: false);
                vm.HandleCardClick(c2, isCtrl: true, isShift: false);

                var window = new MainWindow(vm)
                {
                    Width = 560,
                    Height = 560,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = 40,
                    Top = 40,
                    ShowActivated = false,
                };

                try
                {
                    window.Show();
                    WpfStaTestHost.PumpDispatcher();

                    // QA-01, QA-02, QA-03: Probe all 6 (Skin x LayoutMode) combinations at 560x560 DIP client size
                    foreach (var skin in new[] { AppSkin.Original, AppSkin.Juice1, AppSkin.Gestalt })
                    {
                        foreach (var layout in new[] { AppLayoutMode.SingleColumn, AppLayoutMode.TwoPaneSplit })
                        {
                            theme.Apply(AppThemeMode.Light, skin);
                            vm.LayoutMode = layout;

                            if (window.Content is FrameworkElement rootFe && rootFe.ActualWidth > 0 && rootFe.ActualHeight > 0)
                            {
                                window.Width += 560.0 - rootFe.ActualWidth;
                                window.Height += 560.0 - rootFe.ActualHeight;
                            }
                            vm.UpdateWindowWidth(560.0);
                            window.UpdateLayout();
                            WpfStaTestHost.PumpDispatcher();

                            var rootContent = (FrameworkElement)window.Content;
                            var rootW = rootContent.ActualWidth;

                            // QA-01: Top OLED SYNC:ON button must sit fully inside window without clipping
                            var syncBtn = FindVisualChildByAutomationId<Button>(window, "ClipboardMonitorStatusButton");
                            Assert.NotNull(syncBtn);
                            var syncRect = syncBtn!.TransformToAncestor(rootContent)
                                .TransformBounds(new Rect(0, 0, syncBtn.ActualWidth, syncBtn.ActualHeight));
                            Assert.True(syncBtn.ActualWidth >= 50, $"SYNC:ON button too narrow ({syncBtn.ActualWidth:F1}) in {skin}/{layout}");
                            Assert.True(syncRect.Right <= rootW + 1.0, $"SYNC:ON clipped right ({syncRect.Right:F1} > {rootW:F1}) in {skin}/{layout}");

                            // QA-02: Realized card headers (Alias / + Alias & QuickInsertBtn & StarBtn) must have zero right-edge clipping
                            var contentList = FindVisualChildByAutomationId<ListBox>(window, "ContentList")!;
                            contentList.UpdateLayout();
                            WpfStaTestHost.PumpDispatcher();

                            var firstItem = contentList.ItemContainerGenerator.ContainerFromIndex(0) as ListBoxItem;
                            Assert.NotNull(firstItem);
                            var itemW = firstItem!.ActualWidth;
                            foreach (var namedChild in new[] { "QuickInsertBtn", "StarBtn" })
                            {
                                var el = FindVisualChildByName<FrameworkElement>(firstItem, namedChild);
                                Assert.NotNull(el);
                                var rel = el!.TransformToAncestor(firstItem)
                                    .TransformBounds(new Rect(0, 0, el.ActualWidth, el.ActualHeight));
                                Assert.True(
                                    rel.Right <= itemW + 1.5,
                                    $"Card child '{namedChild}' clipped ({rel.Right:F1} > {itemW:F1}) in {skin}/{layout} at 560x560");
                            }

                            // QA-04: Verify realized card action opacities meet WCAG AA thresholds
                            var qiBtn = FindVisualChildByName<FrameworkElement>(firstItem, "QuickInsertBtn")!;
                            var secActions = FindVisualChildByName<FrameworkElement>(firstItem, "SecondaryActions")!;
                            var starBtn = FindVisualChildByName<FrameworkElement>(firstItem, "StarBtn")!;
                            Assert.Equal(1.0, qiBtn.Opacity, precision: 2);
                            Assert.True(secActions.Opacity >= 0.90, $"SecondaryActions Opacity {secActions.Opacity} < 0.90 in {skin}/{layout}");
                            Assert.True(starBtn.Opacity >= 0.90, $"StarBtn Opacity {starBtn.Opacity} < 0.90 in {skin}/{layout}");

                            // QA-03: Scroll to very bottom -> last card bottom must stay strictly above SelectionCommandDock (>= +8 DIP)
                            var sv = FindVisualChildByType<ScrollViewer>(contentList);
                            Assert.NotNull(sv);
                            sv!.ScrollToEnd();
                            window.UpdateLayout();
                            WpfStaTestHost.PumpDispatcher();
                            sv.ScrollToEnd();
                            window.UpdateLayout();
                            WpfStaTestHost.PumpDispatcher();

                            var dock = FindVisualChildByAutomationId<FrameworkElement>(window, "SelectionCommandDock")!;
                            var dockRect = dock.TransformToAncestor(rootContent)
                                .TransformBounds(new Rect(0, 0, dock.ActualWidth, dock.ActualHeight));
                            var lastIdx = vm.ContentList.Count - 1;
                            var lastItem = contentList.ItemContainerGenerator.ContainerFromIndex(lastIdx) as ListBoxItem;
                            Assert.NotNull(lastItem);
                            var lastRect = lastItem!.TransformToAncestor(rootContent)
                                .TransformBounds(new Rect(0, 0, lastItem.ActualWidth, lastItem.ActualHeight));

                            var clearance = dockRect.Top - lastRect.Bottom;
                            Assert.True(
                                clearance >= 8.0,
                                $"Last card overlaps or crowds SelectionCommandDock ({clearance:F1} DIP < 8.0) in {skin}/{layout} at 560x560");
                        }
                    }

                    // QA-04: Alpha-composited WCAG AA check for resting unselected card actions across all 6 Skin x Theme states
                    foreach (var skin in new[] { AppSkin.Original, AppSkin.Juice1, AppSkin.Gestalt })
                    {
                        foreach (var mode in new[] { AppThemeMode.Light, AppThemeMode.Dark })
                        {
                            theme.Apply(mode, skin);
                            var cardBg = ((SolidColorBrush)Application.Current.FindResource("CardBackgroundBrush")).Color;
                            var accentSoft = ((SolidColorBrush)Application.Current.FindResource("AccentSoftBrush")).Color;
                            var accentText = ((SolidColorBrush)Application.Current.FindResource("AccentTextBrush")).Color;
                            var fgSec = ((SolidColorBrush)Application.Current.FindResource("ForegroundSecondaryBrush")).Color;
                            var fgVar = ((SolidColorBrush)Application.Current.FindResource("ForegroundVariantBrush")).Color;

                            var qiRatio = ComputeWcagContrast(CompositeOver(accentText, accentSoft, 1.0), CompositeOver(accentSoft, cardBg, 1.0));
                            Assert.True(qiRatio >= 4.5, $"QuickInsertBtn Opacity=1.0 contrast {qiRatio:F2}:1 < 4.5 in {skin}/{mode}");

                            var secIconRatio = ComputeWcagContrast(CompositeOver(fgSec, cardBg, 0.92), cardBg);
                            Assert.True(secIconRatio >= 3.0, $"SecondaryActions Opacity=0.92 contrast {secIconRatio:F2}:1 < 3.0 in {skin}/{mode}");

                            var starRatio = ComputeWcagContrast(CompositeOver(fgVar, cardBg, 0.92), cardBg);
                            Assert.True(starRatio >= 3.0, $"StarBtn Opacity=0.92 contrast {starRatio:F2}:1 < 3.0 in {skin}/{mode}");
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
    public void TactileDeckCards_E2EClickTargetHitTest_ClearsAllInteractiveControlsAndDock_AndCtrlClickOrdersCorrectly()
    {
        host.Run(() =>
        {
            using var services = new TestAppServices();
            var (vm, theme, _, sound, _, _) = CreateVmStack(services);
            try
            {
                vm.CreateLibrary("E2E Native Library");
                var libId = vm.SelectedLibrary!.Id;
                var pngPath = WpfStaTestHost.CreateSamplePreviewPng(Path.Combine(services.TempRoot, "sample-e2e.png"));

                // Exact E2E Step 2 creation order: Card_1 (intro_a), Card_2 (site_u), Card_3 (pic_f), Card_4 (tpl_greet)
                // plus an unaliased Card_5 (+ Alias) to verify neither EditAliasButton nor AddAliasButton intercepts clicks.
                var r1 = services.Database.CreateContent(new CreateContentRequest(libId, ContentType.Text, TextValue: "Alpha intro text", RapidAlias: "intro_a", NoteText: "E2E intro text", Tags: ["e2e", "text"]));
                var r2 = services.Database.CreateContent(new CreateContentRequest(libId, ContentType.Url, UrlValue: "https://pressinsert.example.test/docs", RapidAlias: "site_u", NoteText: "E2E docs url", Tags: ["e2e", "url"]));
                var r3 = services.Database.CreateContent(new CreateContentRequest(libId, ContentType.File, FilePath: pngPath, RapidAlias: "pic_f", NoteText: "E2E sample png", Tags: ["e2e", "image"]));
                var r4 = services.Database.CreateContent(new CreateContentRequest(libId, ContentType.Text, TextValue: "Hello {{user}} in {{city}}!", RapidAlias: "tpl_greet", NoteText: "E2E template greeting", Tags: ["e2e", "template"]));
                var r5 = services.Database.CreateContent(new CreateContentRequest(libId, ContentType.Text, TextValue: "Unaliased snippet with + Alias pill", RapidAlias: null, Tags: ["e2e"]));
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
                    WpfStaTestHost.PumpDispatcher();

                    foreach (var (targetW, targetH) in new[] { (800.0, 960.0), (800.0, 672.0) })
                    {
                        vm.ClearSelection();
                        if (window.Content is FrameworkElement fe && fe.ActualWidth > 0 && fe.ActualHeight > 0)
                        {
                            window.Width += targetW - fe.ActualWidth;
                            window.Height += targetH - fe.ActualHeight;
                        }
                        vm.UpdateWindowWidth(targetW);
                        window.UpdateLayout();
                        WpfStaTestHost.PumpDispatcher();

                        var rootContent = (FrameworkElement)window.Content;
                        var contentList = FindVisualChildByAutomationId<ListBox>(window, "ContentList")!;

                        static void AssertSafeCardHitPoint(FrameworkElement root, ListBox list, long rapidId, string stage)
                        {
                            var item = FindVisualChildByAutomationId<ListBoxItem>(list, $"ContentCard_{rapidId}");
                            Assert.NotNull(item);
                            item!.BringIntoView();
                            root.UpdateLayout();
                            WpfStaTestHost.PumpDispatcher();

                            var rect = item.TransformToAncestor(root)
                                .TransformBounds(new Rect(0, 0, item.ActualWidth, item.ActualHeight));
                            foreach (var yRatio in new[] { 0.60, 0.65 })
                            {
                                var clickPt = new Point(rect.Left + (rect.Width * 0.45), rect.Top + (rect.Height * yRatio));
                                var hit = root.InputHitTest(clickPt) as DependencyObject;
                                Assert.NotNull(hit);

                                // Walk up from hit visual: must NOT land inside any ButtonBase, TextBoxBase, or SelectionCommandDock,
                                // and MUST land inside the target CardRoot!
                                var hitInsideCardRoot = false;
                                var chain = new List<string>();
                                DependencyObject? cur = hit;
                                while (cur is not null)
                                {
                                    var feCur = cur as FrameworkElement;
                                    chain.Add($"{cur.GetType().Name}({feCur?.Name ?? ""}/{AutomationProperties.GetAutomationId(cur)})");
                                    Assert.False(
                                        cur is System.Windows.Controls.Primitives.ButtonBase or System.Windows.Controls.Primitives.TextBoxBase,
                                        $"InputHitTest at (0.45w,{yRatio:F2}h) on ContentCard_{rapidId} ({stage}) landed inside interactive control {cur.GetType().Name} ('{AutomationProperties.GetAutomationId(cur)}').");
                                    Assert.False(
                                        string.Equals(AutomationProperties.GetAutomationId(cur), "SelectionCommandDock", StringComparison.Ordinal),
                                        $"InputHitTest at (0.45w,{yRatio:F2}h) on ContentCard_{rapidId} ({stage}) was intercepted by SelectionCommandDock!");
                                    if (cur is Border { Name: "CardRoot" })
                                    {
                                        hitInsideCardRoot = true;
                                    }
                                    if (ReferenceEquals(cur, item))
                                    {
                                        break;
                                    }
                                    cur = VisualTreeHelper.GetParent(cur);
                                }

                                Assert.True(
                                    hitInsideCardRoot,
                                    $"InputHitTest at ({clickPt.X:F1},{clickPt.Y:F1}) in rect=({rect.Left:F1},{rect.Top:F1},{rect.Width:F1}x{rect.Height:F1}) on ContentCard_{rapidId} ({stage}) missed CardRoot; chain=[{string.Join(" -> ", chain)}]");
                            }
                        }

                        // Verify all 5 cards (4 E2E + 1 unaliased) have clean hit targets before selection
                        foreach (var rec in new[] { r5, r4, r3, r2, r1 })
                        {
                            AssertSafeCardHitPoint(rootContent, contentList, rec.RapidId, $"{targetW}x{targetH}-initial");
                        }

                        // Verify EditAliasButton AutomationPeer preserves underscores verbatim ("--intro_a", never stripped to "--introa")
                        var card1Item = FindVisualChildByAutomationId<ListBoxItem>(contentList, $"ContentCard_{r1.RapidId}")!;
                        var editAliasBtn = FindVisualChildByAutomationId<Button>(card1Item, "EditAliasButton");
                        Assert.NotNull(editAliasBtn);
                        var aliasPeer = System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(editAliasBtn!);
                        Assert.Equal("--intro_a", aliasPeer.GetName());

                        // Step 3 simulation: Click Card_2 (WithCtrl=False) -> SelectionCommandDock appears!
                        var card2 = vm.ContentList.Single(c => c.Id == r2.Id);
                        var card1 = vm.ContentList.Single(c => c.Id == r1.Id);
                        var card3 = vm.ContentList.Single(c => c.Id == r3.Id);
                        var card4 = vm.ContentList.Single(c => c.Id == r4.Id);

                        vm.HandleCardClick(card2, isCtrl: false, isShift: false);
                        window.UpdateLayout();
                        WpfStaTestHost.PumpDispatcher();
                        Assert.True(vm.IsSelectionDockVisible);
                        Assert.Equal("selected", card2.SelectionOrderStatus);

                        // While SelectionCommandDock is visible, ContentCard_1's (0.45w, 0.60h) hit point must STILL clear Dock!
                        AssertSafeCardHitPoint(rootContent, contentList, r1.RapidId, $"{targetW}x{targetH}-dock-visible");

                        // Ctrl+Click Card_1 -> Card_2 becomes #1, Card_1 becomes #2!
                        vm.HandleCardClick(card1, isCtrl: true, isShift: false);
                        window.UpdateLayout();
                        WpfStaTestHost.PumpDispatcher();
                        Assert.Equal("#1", card2.SelectionOrderStatus);
                        Assert.Equal("#2", card1.SelectionOrderStatus);
                        Assert.Equal(string.Empty, card3.SelectionOrderStatus);
                        Assert.Equal(string.Empty, card4.SelectionOrderStatus);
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

    private static Color CompositeOver(Color fg, Color bg, double opacity)
    {
        var a = Math.Clamp((fg.A / 255.0) * opacity, 0.0, 1.0);
        static byte Blend(byte f, byte b, double alpha) => (byte)Math.Round((f * alpha) + (b * (1.0 - alpha)));
        return Color.FromRgb(Blend(fg.R, bg.R, a), Blend(fg.G, bg.G, a), Blend(fg.B, bg.B, a));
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

    private static T? FindVisualChildByType<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T typed) return typed;
            var found = FindVisualChildByType<T>(child);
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
            if (child is T typed &&
                string.Equals(System.Windows.Automation.AutomationProperties.GetAutomationId(typed), automationId, StringComparison.Ordinal))
            {
                return typed;
            }
            var found = FindVisualChildByAutomationId<T>(child, automationId);
            if (found is not null) return found;
        }
        return null;
    }

    private static List<FrameworkElement> FindAllVisualChildrenByAutomationId(DependencyObject root, string automationId)
    {
        var results = new List<FrameworkElement>();
        CollectVisualChildrenByAutomationId(root, automationId, results);
        return results;
    }

    private static void CollectVisualChildrenByAutomationId(DependencyObject root, string automationId, List<FrameworkElement> results)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is FrameworkElement fe &&
                string.Equals(AutomationProperties.GetAutomationId(fe), automationId, StringComparison.Ordinal))
            {
                results.Add(fe);
            }
            CollectVisualChildrenByAutomationId(child, automationId, results);
        }
    }
}
