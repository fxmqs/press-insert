using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using PressInsert.App.Infrastructure;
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
public sealed class InteractionPackTests(WpfStaTestHost host)
{
    private static (MainViewModel Vm, ThemeManager Theme, LocalizationService Loc, SoundFeedbackService Sound) CreateVmStack(
        TestAppServices services,
        string locale = "en")
    {
        var loc = new LocalizationService();
        loc.ApplyLocale(locale);
        var theme = new ThemeManager(services.DwmHelper, services.Logger);
        theme.ApplyTheme(AppThemeMode.Light);
        var sound = new SoundFeedbackService(services.Logger) { IsEnabled = false };
        var thumbs = new ThumbnailLoader();
        var memory = new TemplateSessionMemory();

        var vm = new MainViewModel(services, theme, loc, sound, thumbs, memory, services.Logger);
        vm.Initialize();
        return (vm, theme, loc, sound);
    }

    [Fact]
    public void CardDragToLibrary_SingleAndMultiSelect_SameLibGuard_AndFileDropNonInterference()
    {
        host.Run(() =>
        {
            using var services = new TestAppServices();
            var (vm, theme, loc, sound) = CreateVmStack(services, "en");
            try
            {
                vm.CreateLibrary("SourceLib");
                var sourceLibId = vm.SelectedLibrary!.Id;
                vm.CreateLibrary("DestLib");
                var destLibId = vm.SelectedLibrary!.Id;

                var c1 = services.Database.CreateContent(new CreateContentRequest(sourceLibId, ContentType.Text, TextValue: "Item One", RapidAlias: "item_1"));
                var c2 = services.Database.CreateContent(new CreateContentRequest(sourceLibId, ContentType.Text, TextValue: "Item Two", RapidAlias: "item_2"));
                var c3 = services.Database.CreateContent(new CreateContentRequest(sourceLibId, ContentType.Text, TextValue: "Item Three", RapidAlias: "item_3"));
                vm.ReloadLibrariesAndContents(sourceLibId);

                var window = new MainWindow(vm)
                {
                    Width = 800,
                    Height = 760,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = 40,
                    Top = 40,
                    ShowActivated = false,
                };

                try
                {
                    window.Show();
                    WpfStaTestHost.PumpDispatcher();

                    var sourceTab = vm.Libraries.Single(l => l.Id == sourceLibId);
                    var destTab = vm.Libraries.Single(l => l.Id == destLibId);

                    // 1. CRITICAL PreviewDragOver guard: internal card format MUST NOT be hijacked or trigger FileDrop overlay
                    var internalData = new DataObject();
                    internalData.SetData(MainViewModel.CardDragDataFormat, new long[] { c1.Id });

                    var intercepted = window.EvaluateWindowPreviewDrag(internalData, out var previewEffects, out var previewHandled);
                    Assert.False(intercepted);
                    Assert.False(previewHandled);
                    Assert.Equal(DragDropEffects.Move, previewEffects);
                    Assert.False(vm.IsFileDragOver);

                    // External Explorer FileDrop MUST continue working 100%
                    var tempFile = Path.Combine(services.TempRoot, "external.txt");
                    File.WriteAllText(tempFile, "hello");
                    var externalData = new DataObject(DataFormats.FileDrop, new[] { tempFile });
                    var externalIntercepted = window.EvaluateWindowPreviewDrag(externalData, out var extEffects, out var extHandled);
                    Assert.True(externalIntercepted);
                    Assert.True(extHandled);
                    Assert.Equal(DragDropEffects.Copy, extEffects);
                    Assert.True(vm.IsFileDragOver);
                    vm.IsFileDragOver = false;

                    // 2. Verify BOTH SingleColumn and TwoPaneSplit library tabs accept drop and guard same-source library
                    foreach (var layout in new[] { AppLayoutMode.SingleColumn, AppLayoutMode.TwoPaneSplit })
                    {
                        vm.LayoutMode = layout;
                        window.UpdateLayout();
                        WpfStaTestHost.PumpDispatcher();

                        // Same library -> None & no highlight
                        Assert.True(window.EvaluateLibraryTabDragOver(sourceTab, internalData, out var sameEffects));
                        Assert.Equal(DragDropEffects.None, sameEffects);
                        Assert.False(sourceTab.IsDragOverTarget);

                        // Different library -> Move & highlight ONLY on target tab
                        Assert.True(window.EvaluateLibraryTabDragOver(destTab, internalData, out var diffEffects));
                        Assert.Equal(DragDropEffects.Move, diffEffects);
                        Assert.True(destTab.IsDragOverTarget);
                        Assert.False(sourceTab.IsDragOverTarget);

                        vm.ClearAllDragVisualStates();
                        Assert.False(destTab.IsDragOverTarget);
                    }

                    // 3. Multi-select drag rule: select [c1 (#1), c3 (#2)], dragging c1 drags BOTH in order; dragging unselected c2 drags ONLY c2
                    var card1 = vm.ContentList.Single(c => c.Id == c1.Id);
                    var card2 = vm.ContentList.Single(c => c.Id == c2.Id);
                    var card3 = vm.ContentList.Single(c => c.Id == c3.Id);
                    vm.HandleCardClick(card1, isCtrl: false, isShift: false);
                    vm.HandleCardClick(card3, isCtrl: true, isShift: false);

                    Assert.Equal([c1.Id, c3.Id], vm.GetCardIdsForDrag(card1));
                    Assert.Equal([c2.Id], vm.GetCardIdsForDrag(card2));

                    // Drop multi-selected [c1, c3] onto DestLib
                    var multiData = new DataObject();
                    multiData.SetData(MainViewModel.CardDragDataFormat, vm.GetCardIdsForDrag(card1));
                    vm.BeginCardDrag([c1.Id, c3.Id]);
                    Assert.True(card1.IsDragging);
                    Assert.True(card3.IsDragging);

                    var moved = window.ExecuteLibraryTabDrop(destTab, multiData);
                    Assert.Equal(2, moved);
                    Assert.Single(services.Database.GetContents(sourceLibId));
                    var destContents = services.Database.GetContents(destLibId);
                    Assert.Equal(2, destContents.Count);
                    Assert.Equal([c1.Id, c3.Id], destContents.OrderBy(x => x.Position).Select(x => x.Id).ToList());
                    Assert.Contains("Moved 2 item(s) to \"DestLib\"", vm.LatestToastMessage);
                    Assert.All(vm.Libraries, t => Assert.False(t.IsDragOverTarget));
                    Assert.All(vm.ContentList, c => Assert.False(c.IsDragging));

                    // 4. Single-card drop in zh-CN shows localized Chinese Toast
                    loc.ApplyLocale("zh-CN");
                    var remainingCard = vm.ContentList.Single(c => c.Id == c2.Id);
                    var singleData = new DataObject();
                    singleData.SetData(MainViewModel.CardDragDataFormat, new long[] { remainingCard.Id });
                    var updatedDestTab = vm.Libraries.Single(l => l.Id == destLibId);
                    Assert.Equal(1, window.ExecuteLibraryTabDrop(updatedDestTab, singleData));
                    Assert.Empty(services.Database.GetContents(sourceLibId));
                    Assert.Equal(3, services.Database.GetContents(destLibId).Count);
                    Assert.Contains("已将 1 条内容移动到「DestLib」", vm.LatestToastMessage);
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
    public void IntraLibraryCardDragReorder_BeforeAndAfter_BlocksCrossStarAndNonManual_AndRespectsDesc()
    {
        host.Run(() =>
        {
            using var services = new TestAppServices();
            var (vm, theme, _, sound) = CreateVmStack(services);
            try
            {
                vm.CreateLibrary("ReorderLib");
                var libId = vm.SelectedLibrary!.Id;

                var s1 = services.Database.CreateContent(new CreateContentRequest(libId, ContentType.Text, TextValue: "Starred 1", IsStarred: true));
                var u1 = services.Database.CreateContent(new CreateContentRequest(libId, ContentType.Text, TextValue: "Unstarred 1", IsStarred: false));
                var u2 = services.Database.CreateContent(new CreateContentRequest(libId, ContentType.Text, TextValue: "Unstarred 2", IsStarred: false));
                var u3 = services.Database.CreateContent(new CreateContentRequest(libId, ContentType.Text, TextValue: "Unstarred 3", IsStarred: false));

                vm.ReloadLibrariesAndContents(libId);
                vm.SortMode = SortMode.Manual;
                vm.SortDirection = SortDirection.Asc;

                // Initial visual order (newest prepended at top of unstarred): [s1, u3, u2, u1]
                Assert.Equal([s1.Id, u3.Id, u2.Id, u1.Id], vm.ContentList.Select(c => c.Id).ToList());

                var window = new MainWindow(vm) { Width = 800, Height = 760, ShowActivated = false };
                try
                {
                    var cardS1 = vm.ContentList.Single(c => c.Id == s1.Id);
                    var cardU3 = vm.ContentList.Single(c => c.Id == u3.Id);
                    var cardU2 = vm.ContentList.Single(c => c.Id == u2.Id);
                    var cardU1 = vm.ContentList.Single(c => c.Id == u1.Id);

                    var dragU1 = new DataObject();
                    dragU1.SetData(MainViewModel.CardDragDataFormat, new long[] { u1.Id });

                    // Guard 1: Self drop blocked
                    Assert.True(window.EvaluateCardDragOver(cardU1, dragU1, pointerY: 10, cardHeight: 80, out var selfEff));
                    Assert.Equal(DragDropEffects.None, selfEff);

                    // Guard 2: Cross-star drop blocked
                    Assert.True(window.EvaluateCardDragOver(cardS1, dragU1, pointerY: 10, cardHeight: 80, out var crossStarEff));
                    Assert.Equal(DragDropEffects.None, crossStarEff);
                    Assert.False(cardS1.IsDropInsertBefore);
                    Assert.False(cardS1.IsDropInsertAfter);

                    // Guard 3: Non-Manual sort blocked
                    vm.SortMode = SortMode.RapidId;
                    var u3UnderRapidId = vm.ContentList.Single(c => c.Id == u3.Id);
                    Assert.True(window.EvaluateCardDragOver(u3UnderRapidId, dragU1, pointerY: 10, cardHeight: 80, out var nonManualEff));
                    Assert.Equal(DragDropEffects.None, nonManualEff);
                    vm.SortMode = SortMode.Manual;

                    cardU3 = vm.ContentList.Single(c => c.Id == u3.Id);
                    cardU2 = vm.ContentList.Single(c => c.Id == u2.Id);

                    // Upper half of u3 -> IsDropInsertBefore == true
                    Assert.True(window.EvaluateCardDragOver(cardU3, dragU1, pointerY: 12, cardHeight: 80, out var beforeEff));
                    Assert.Equal(DragDropEffects.Move, beforeEff);
                    Assert.True(cardU3.IsDropInsertBefore);
                    Assert.False(cardU3.IsDropInsertAfter);

                    // Lower half of u2 -> switches indicator cleanly to u2.IsDropInsertAfter == true
                    Assert.True(window.EvaluateCardDragOver(cardU2, dragU1, pointerY: 60, cardHeight: 80, out var afterEff));
                    Assert.Equal(DragDropEffects.Move, afterEff);
                    Assert.False(cardU3.IsDropInsertBefore);
                    Assert.False(cardU2.IsDropInsertBefore);
                    Assert.True(cardU2.IsDropInsertAfter);

                    // Drop u1 BEFORE u3 -> [s1, u1, u3, u2]
                    Assert.True(window.ExecuteCardDrop(cardU3, dragU1, pointerY: 10, cardHeight: 80));
                    Assert.Equal([s1.Id, u1.Id, u3.Id, u2.Id], vm.ContentList.Select(c => c.Id).ToList());
                    Assert.All(vm.ContentList, c => Assert.False(c.IsDropInsertBefore || c.IsDropInsertAfter));

                    // Drop u1 AFTER u2 -> [s1, u3, u2, u1]
                    cardU2 = vm.ContentList.Single(c => c.Id == u2.Id);
                    Assert.True(window.ExecuteCardDrop(cardU2, dragU1, pointerY: 70, cardHeight: 80));
                    Assert.Equal([s1.Id, u3.Id, u2.Id, u1.Id], vm.ContentList.Select(c => c.Id).ToList());

                    // Even when SortDirection is Desc, SortMode.Manual orders by Position ASC; dropping [u1, u2] BEFORE u3 must preserve exact order [s1, u1, u2, u3]
                    vm.SortDirection = SortDirection.Desc;
                    Assert.Equal([s1.Id, u3.Id, u2.Id, u1.Id], vm.ContentList.Select(c => c.Id).ToList());
                    var dragMulti = new DataObject();
                    dragMulti.SetData(MainViewModel.CardDragDataFormat, new long[] { u1.Id, u2.Id });
                    cardU3 = vm.ContentList.Single(c => c.Id == u3.Id);
                    Assert.True(window.ExecuteCardDrop(cardU3, dragMulti, pointerY: 10, cardHeight: 80));
                    Assert.Equal([s1.Id, u1.Id, u2.Id, u3.Id], vm.ContentList.Select(c => c.Id).ToList());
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
    public void CardContextMenu_MoveToLibrarySubmenu_AndDuplicate_RespectsSelectionAndUnderscores()
    {
        host.Run(() =>
        {
            using var services = new TestAppServices();
            var (vm, theme, _, sound) = CreateVmStack(services);
            try
            {
                vm.CreateLibrary("LibOne");
                var libOneId = vm.SelectedLibrary!.Id;
                vm.CreateLibrary("dev_prompts");
                var libTwoId = vm.SelectedLibrary!.Id;

                var c1 = services.Database.CreateContent(new CreateContentRequest(libOneId, ContentType.Text, TextValue: "Alpha", RapidAlias: "alpha_a", Tags: ["t1"]));
                var c2 = services.Database.CreateContent(new CreateContentRequest(libOneId, ContentType.Text, TextValue: "Beta", RapidAlias: "beta_b"));
                vm.ReloadLibrariesAndContents(libOneId);

                var window = new MainWindow(vm) { Width = 800, Height = 760, ShowActivated = false };
                try
                {
                    window.Show();
                    WpfStaTestHost.PumpDispatcher();

                    var card1 = vm.ContentList.Single(c => c.Id == c1.Id);
                    var card2 = vm.ContentList.Single(c => c.Id == c2.Id);

                    // Find CardRoot ContextMenu in visual tree
                    var cardItem = FindVisualChildByAutomationId<ListBoxItem>(window, $"ContentCard_{c1.RapidId}")!;
                    var cardRoot = FindVisualChildByName<Border>(cardItem, "CardRoot")!;
                    var menu = cardRoot.ContextMenu;
                    Assert.NotNull(menu);

                    // Select both cards, populate menu for card1 -> submenu lists Clipboard History + dev_prompts (NOT LibOne!)
                    vm.HandleCardClick(card1, isCtrl: false, isShift: false);
                    vm.HandleCardClick(card2, isCtrl: true, isShift: false);

                    window.PopulateCardContextMenu(menu!, card1);
                    var moveItem = menu!.Items.OfType<MenuItem>().Single(m => Equals(m.Tag, "MoveToLibraryMenu"));
                    Assert.True(moveItem.IsEnabled);

                    var subItems = moveItem.Items.OfType<MenuItem>().ToList();
                    Assert.Equal(2, subItems.Count);
                    Assert.DoesNotContain(subItems, m => m.Tag is LibraryTabViewModel t && t.Id == libOneId);

                    var devPromptsItem = subItems.Single(m => m.Tag is LibraryTabViewModel t && t.Id == libTwoId);
                    Assert.Equal("dev_prompts", AutomationProperties.GetName(devPromptsItem));
                    Assert.IsType<TextBlock>(devPromptsItem.Header);
                    Assert.Equal("dev_prompts", ((TextBlock)devPromptsItem.Header).Text);

                    // Duplicate via menu duplicates BOTH selected cards (aliases cleared on copies)
                    var dupItem = menu.Items.OfType<MenuItem>().Single(m => AutomationProperties.GetAutomationId(m) == "CardMenuDuplicate");
                    dupItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    Assert.Equal(4, services.Database.GetContents(libOneId).Count);

                    // Click dev_prompts submenu item -> moves the 2 selected original cards into dev_prompts!
                    devPromptsItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    Assert.Equal(2, services.Database.GetContents(libOneId).Count);
                    Assert.Equal(2, services.Database.GetContents(libTwoId).Count);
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
    public void LibraryTabContextMenu_EnablementAndDirectActions_WorkAcrossSingleAndSplitLayouts()
    {
        host.Run(() =>
        {
            using var services = new TestAppServices();
            var (vm, theme, _, sound) = CreateVmStack(services);
            try
            {
                vm.CreateLibrary("LibA");
                var libAId = vm.SelectedLibrary!.Id;
                vm.CreateLibrary("LibB");
                var libBId = vm.SelectedLibrary!.Id;
                vm.CreateLibrary("LibC");
                var libCId = vm.SelectedLibrary!.Id;

                services.Database.CreateContent(new CreateContentRequest(libBId, ContentType.Text, TextValue: "Inside B"));
                vm.ReloadLibrariesAndContents(libAId);

                var window = new MainWindow(vm) { Width = 800, Height = 760, ShowActivated = false };
                try
                {
                    window.Show();
                    WpfStaTestHost.PumpDispatcher();

                    foreach (var layout in new[] { AppLayoutMode.SingleColumn, AppLayoutMode.TwoPaneSplit })
                    {
                        vm.LayoutMode = layout;
                        window.UpdateLayout();
                        WpfStaTestHost.PumpDispatcher();

                        var clipTabEl = FindVisualChildByAutomationId<FrameworkElement>(window, "LibraryTab_Clipboard")!;
                        var clipGrid = FindVisualChildWithContextMenu(clipTabEl);
                        Assert.NotNull(clipGrid);

                        var clipTab = vm.Libraries.Single(l => l.IsClipboard);
                        var libATab = vm.Libraries.Single(l => l.Id == libAId);
                        var libBTab = vm.Libraries.Single(l => l.Id == libBId);
                        var libCTab = vm.Libraries.Single(l => l.Id == libCId);

                        var menu = clipGrid!.ContextMenu!;

                        // Clipboard History: only Clear enabled
                        window.PopulateLibraryTabContextMenu(menu, clipTab);
                        Assert.False(GetMenuItemByTag(menu, "LibRename").IsEnabled);
                        Assert.True(GetMenuItemByTag(menu, "LibClear").IsEnabled);
                        Assert.False(GetMenuItemByTag(menu, "LibDelete").IsEnabled);
                        Assert.False(GetMenuItemByTag(menu, "LibMoveEarlier").IsEnabled);
                        Assert.False(GetMenuItemByTag(menu, "LibMoveLater").IsEnabled);

                        // First custom lib: MoveEarlier disabled, MoveLater enabled
                        window.PopulateLibraryTabContextMenu(menu, libATab);
                        Assert.True(GetMenuItemByTag(menu, "LibRename").IsEnabled);
                        Assert.True(GetMenuItemByTag(menu, "LibDelete").IsEnabled);
                        Assert.False(GetMenuItemByTag(menu, "LibMoveEarlier").IsEnabled);
                        Assert.True(GetMenuItemByTag(menu, "LibMoveLater").IsEnabled);

                        // Middle custom lib: both MoveEarlier & MoveLater enabled
                        window.PopulateLibraryTabContextMenu(menu, libBTab);
                        Assert.True(GetMenuItemByTag(menu, "LibMoveEarlier").IsEnabled);
                        Assert.True(GetMenuItemByTag(menu, "LibMoveLater").IsEnabled);

                        // Last custom lib: MoveEarlier enabled, MoveLater disabled
                        window.PopulateLibraryTabContextMenu(menu, libCTab);
                        Assert.True(GetMenuItemByTag(menu, "LibMoveEarlier").IsEnabled);
                        Assert.False(GetMenuItemByTag(menu, "LibMoveLater").IsEnabled);
                    }

                    // Direct actions on non-selected LibB while LibA remains selected
                    Assert.Equal(libAId, vm.SelectedLibrary!.Id);
                    var targetB = vm.Libraries.Single(l => l.Id == libBId);
                    vm.RenameLibrary(targetB, "LibB_Renamed");
                    Assert.Equal("LibB_Renamed", vm.Libraries.Single(l => l.Id == libBId).DisplayName);
                    Assert.Equal(libAId, vm.SelectedLibrary!.Id);

                    // Move LibC earlier -> order becomes [Clipboard, LibA, LibC, LibB_Renamed]
                    Assert.True(vm.ReorderCustomLibrary(vm.Libraries.Single(l => l.Id == libCId), -1));
                    Assert.Equal([libAId, libCId, libBId], vm.Libraries.Where(l => !l.IsClipboard).Select(l => l.Id).ToList());

                    // Clear non-selected LibB directly
                    vm.ClearLibrary(vm.Libraries.Single(l => l.Id == libBId));
                    Assert.Empty(services.Database.GetContents(libBId));

                    // Delete non-selected LibB directly -> LibA stays selected
                    vm.DeleteLibrary(vm.Libraries.Single(l => l.Id == libBId));
                    Assert.DoesNotContain(vm.Libraries, l => l.Id == libBId);
                    Assert.Equal(libAId, vm.SelectedLibrary!.Id);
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
    public void WindowsShortcuts_Delete_CtrlC_F2_WorkAndDoNotHijackQuickInsertOrSearchInput()
    {
        host.Run(() =>
        {
            using var services = new TestAppServices();
            var (vm, theme, _, sound) = CreateVmStack(services);
            try
            {
                vm.CreateLibrary("ShortcutLib");
                var libId = vm.SelectedLibrary!.Id;
                var c1 = services.Database.CreateContent(new CreateContentRequest(libId, ContentType.Text, TextValue: "Copy Alpha"));
                var c2 = services.Database.CreateContent(new CreateContentRequest(libId, ContentType.Text, TextValue: "Copy Beta"));
                vm.ReloadLibrariesAndContents(libId);

                var window = new MainWindow(vm) { Width = 800, Height = 760, ShowActivated = false };
                var deletePrompts = new List<int>();
                var editedIds = new List<long>();
                var confirmNextDelete = false;

                window.ConfirmDeleteCardsOverrideForTest = targets =>
                {
                    deletePrompts.Add(targets.Count);
                    return confirmNextDelete;
                };
                window.OpenEditContentOverrideForTest = rec => editedIds.Add(rec.Id);

                try
                {
                    window.Show();
                    WpfStaTestHost.PumpDispatcher();

                    var card1 = vm.ContentList.Single(c => c.Id == c1.Id);
                    var card2 = vm.ContentList.Single(c => c.Id == c2.Id);
                    vm.HandleCardClick(card1, isCtrl: false, isShift: false);

                    // F2 opens Edit for focused/selected card
                    var f2Args = CreateKeyEventArgs(window, Key.F2);
                    window.RaiseEvent(f2Args);
                    Assert.True(f2Args.Handled);
                    Assert.Equal([c1.Id], editedIds);

                    // Delete triggers confirm dialog; cancel preserves cards, confirm deletes
                    confirmNextDelete = false;
                    var delCancelArgs = CreateKeyEventArgs(window, Key.Delete);
                    window.RaiseEvent(delCancelArgs);
                    Assert.True(delCancelArgs.Handled);
                    Assert.Equal([1], deletePrompts);
                    Assert.Equal(2, vm.ContentList.Count);

                    // CopySelectedToClipboard (Ctrl+C backing workflow) copies single and multi-select with Toast
                    vm.CopySelectedToClipboard();
                    Assert.Equal("Copy Alpha", services.ClipboardEngineSpy.LastText);

                    vm.HandleCardClick(card2, isCtrl: true, isShift: false);
                    vm.CopySelectedToClipboard();
                    Assert.Equal("Copy Alpha Copy Beta", services.ClipboardEngineSpy.LastText);

                    // Guard: When QuickInsert overlay is open, Delete & F2 MUST NOT fire on main list!
                    vm.QuickInsert.OpenEmpty();
                    var delDuringQi = CreateKeyEventArgs(window, Key.Delete);
                    window.RaiseEvent(delDuringQi);
                    Assert.False(delDuringQi.Handled);
                    Assert.Single(deletePrompts);

                    var f2DuringQi = CreateKeyEventArgs(window, Key.F2);
                    window.RaiseEvent(f2DuringQi);
                    Assert.False(f2DuringQi.Handled);
                    Assert.Single(editedIds);
                    vm.QuickInsert.Reset();

                    // Guard: When SearchInputBox has keyboard focus, Delete & F2 MUST NOT hijack text editing!
                    window.SearchInputBox.Focus();
                    Keyboard.Focus(window.SearchInputBox);
                    if (Keyboard.FocusedElement == window.SearchInputBox)
                    {
                        var delInSearch = CreateKeyEventArgs(window.SearchInputBox, Key.Delete);
                        window.SearchInputBox.RaiseEvent(delInSearch);
                        Assert.False(delInSearch.Handled);
                        Assert.Single(deletePrompts);

                        var f2InSearch = CreateKeyEventArgs(window.SearchInputBox, Key.F2);
                        window.SearchInputBox.RaiseEvent(f2InSearch);
                        Assert.False(f2InSearch.Handled);
                        Assert.Single(editedIds);
                    }

                    // Restore focus to list before confirming Delete
                    window.ContentListBox.Focus();
                    Keyboard.Focus(window.ContentListBox);

                    // Confirm Delete removes both selected cards
                    confirmNextDelete = true;
                    var delConfirmArgs = CreateKeyEventArgs(window, Key.Delete);
                    window.RaiseEvent(delConfirmArgs);
                    Assert.True(delConfirmArgs.Handled);
                    Assert.Equal([1, 2], deletePrompts);
                    Assert.Empty(vm.ContentList);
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
    public void ClickableTagChips_ToggleFilterAndHighlight_AcrossAll3Skins_WithWcagAAContrast()
    {
        host.Run(() =>
        {
            using var services = new TestAppServices();
            var (vm, theme, _, sound) = CreateVmStack(services);
            try
            {
                vm.CreateLibrary("TagsLib");
                var libId = vm.SelectedLibrary!.Id;
                services.Database.CreateContent(new CreateContentRequest(libId, ContentType.Text, TextValue: "Dev snippet", Tags: ["dev_ops", "shared"]));
                services.Database.CreateContent(new CreateContentRequest(libId, ContentType.Text, TextValue: "Design note", Tags: ["design", "shared"]));
                vm.ReloadLibrariesAndContents(libId);

                var window = new MainWindow(vm) { Width = 800, Height = 760, ShowActivated = false };
                try
                {
                    window.Show();
                    WpfStaTestHost.PumpDispatcher();

                    foreach (var skin in new[] { AppSkin.Original, AppSkin.Juice1, AppSkin.Gestalt })
                    {
                        theme.Apply(AppThemeMode.Light, skin);
                        window.UpdateLayout();
                        WpfStaTestHost.PumpDispatcher();

                        // Locate clickable LiteralTextButton for "dev_ops" and verify underscore preserved in UIA Name
                        var devTagBtn = FindAllVisualChildrenByType<LiteralTextButton>(window)
                            .FirstOrDefault(b => Equals(b.CommandParameter, "dev_ops"));
                        Assert.NotNull(devTagBtn);
                        var peer = UIElementAutomationPeer.CreatePeerForElement(devTagBtn!);
                        Assert.Equal("dev_ops", peer.GetName());

                        // Click tag chip -> filters SearchResultsList to 1 item and marks chip active
                        devTagBtn!.Command!.Execute(devTagBtn.CommandParameter);
                        window.UpdateLayout();
                        WpfStaTestHost.PumpDispatcher();

                        Assert.True(vm.IsSearchOrFilterActive);
                        Assert.Equal("dev_ops", vm.SelectedTagFilter);
                        Assert.Single(vm.SearchResultsList);
                        Assert.True(vm.SearchResultsList[0].TagChips.Single(t => t.Name == "dev_ops").IsActive);
                        Assert.False(vm.SearchResultsList[0].TagChips.Single(t => t.Name == "shared").IsActive);

                        // Click same active tag chip again -> clears filter back to All Tags
                        vm.ToggleTagFilterCommand.Execute("dev_ops");
                        window.UpdateLayout();
                        WpfStaTestHost.PumpDispatcher();

                        Assert.False(vm.IsSearchOrFilterActive);
                        Assert.Equal(vm.AllTagsOptionLabel, vm.SelectedTagFilter);
                        Assert.Equal(2, vm.ContentList.Count);
                    }

                    // Verify WCAG 2.1 AA contrast (>= 4.5:1) for resting & active Tag chips and Drag-Over Library tab across all 6 Skin x Theme states
                    foreach (var skin in new[] { AppSkin.Original, AppSkin.Juice1, AppSkin.Gestalt })
                    {
                        foreach (var mode in new[] { AppThemeMode.Light, AppThemeMode.Dark })
                        {
                            theme.Apply(mode, skin);
                            var surface = ((SolidColorBrush)Application.Current.FindResource("SurfaceBrush")).Color;
                            var fgVar = ((SolidColorBrush)Application.Current.FindResource("ForegroundVariantBrush")).Color;
                            var accentSoft = ((SolidColorBrush)Application.Current.FindResource("AccentSoftBrush")).Color;
                            var accentText = ((SolidColorBrush)Application.Current.FindResource("AccentTextBrush")).Color;
                            var accentPrimary = ((SolidColorBrush)Application.Current.FindResource("AccentPrimaryBrush")).Color;
                            var accentFg = ((SolidColorBrush)Application.Current.FindResource("AccentForegroundBrush")).Color;
                            var libBarBg = ((SolidColorBrush)Application.Current.FindResource("LibraryBarBackgroundBrush")).Color;

                            Assert.True(ComputeWcagContrast(fgVar, surface) >= 4.5, $"Resting tag chip contrast < 4.5 in {skin}/{mode}");
                            Assert.True(ComputeWcagContrast(accentText, accentSoft) >= 4.5, $"Active tag / DragOver tab text contrast < 4.5 in {skin}/{mode}");
                            Assert.True(ComputeWcagContrast(accentFg, accentPrimary) >= 4.5, $"DragOver tab count badge contrast < 4.5 in {skin}/{mode}");
                            Assert.True(ComputeWcagContrast(accentText, libBarBg) >= 3.0, $"DragOver tab border vs LibraryBar contrast < 3.0 in {skin}/{mode}");
                            Assert.True(ComputeWcagContrast(accentText, accentSoft) >= 3.0, $"DragOver tab border vs AccentSoft contrast < 3.0 in {skin}/{mode}");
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
    public void CtrlV_PasteToCreate_SupportsTextUrlFileMultiFileImage_AndGuardsClipboardHistoryAndSentinel()
    {
        host.Run(() =>
        {
            using var services = new TestAppServices();
            var (vm, theme, _, sound) = CreateVmStack(services, "en");
            try
            {
                // 1. Active library = Clipboard History -> gentle Toast, 0 cards created
                Assert.True(vm.SelectedLibrary!.IsClipboard);
                services.ClipboardEngineSpy.NextCapturedItem = new ClipboardCapturedItem(ClipboardCapturedKind.Text, TextValue: "Should not paste");
                Assert.Equal(0, vm.PasteClipboardToCurrentLibrary());
                Assert.Contains("Clipboard History captures clipboard automatically", vm.LatestToastMessage);
                Assert.Empty(vm.ContentList);

                // Switch to custom library
                vm.CreateLibrary("PasteLib");
                var libId = vm.SelectedLibrary!.Id;

                // 2. Test sentinel "__pi_test__" ignored silently
                services.ClipboardEngineSpy.SetText(PressInsertConstants.ClipboardTestSentinel + "_123");
                services.ClipboardEngineSpy.NextCapturedItem = new ClipboardCapturedItem(ClipboardCapturedKind.Text, TextValue: PressInsertConstants.ClipboardTestSentinel);
                Assert.Equal(0, vm.PasteClipboardToCurrentLibrary());
                Assert.Empty(vm.ContentList);

                // 3. Text
                services.ClipboardEngineSpy.SetText("Pasted hello world");
                services.ClipboardEngineSpy.NextCapturedItem = new ClipboardCapturedItem(ClipboardCapturedKind.Text, TextValue: "Pasted hello world");
                Assert.Equal(1, vm.PasteClipboardToCurrentLibrary());
                Assert.Contains(vm.ContentList, c => c.ContentType == ContentType.Text && c.Record.TextValue == "Pasted hello world");

                // 4. URL
                services.ClipboardEngineSpy.SetText("https://fxmqs.com/docs");
                services.ClipboardEngineSpy.NextCapturedItem = new ClipboardCapturedItem(ClipboardCapturedKind.Url, UrlValue: "https://fxmqs.com/docs");
                Assert.Equal(1, vm.PasteClipboardToCurrentLibrary());
                Assert.Contains(vm.ContentList, c => c.ContentType == ContentType.Url && c.Record.UrlValue == "https://fxmqs.com/docs");

                // 5. ImageBytes -> saved to clipboard_media_files/*.png
                var samplePngPath = WpfStaTestHost.CreateSamplePreviewPng(Path.Combine(services.TempRoot, "src-img.png"));
                var pngBytes = File.ReadAllBytes(samplePngPath);
                services.ClipboardEngineSpy.SetText(string.Empty);
                services.ClipboardEngineSpy.NextCapturedItem = new ClipboardCapturedItem(
                    ClipboardCapturedKind.ImageBytes,
                    BinaryData: pngBytes,
                    Extension: "png");
                Assert.Equal(1, vm.PasteClipboardToCurrentLibrary());
                var pastedImgCard = vm.ContentList.First(c => c.ContentType == ContentType.File && c.FileSubtype == FileSubtype.Image);
                Assert.True(File.Exists(pastedImgCard.Record.FilePath));
                Assert.Contains(PressInsertConstants.ClipboardMediaFilesDirName, pastedImgCard.Record.FilePath!);

                // 6. Single FilePath via ReadCurrentItem
                var docFile = Path.Combine(services.TempRoot, "note.txt");
                File.WriteAllText(docFile, "doc");
                services.ClipboardEngineSpy.NextCapturedItem = new ClipboardCapturedItem(ClipboardCapturedKind.FilePath, FilePath: docFile);
                Assert.Equal(1, vm.PasteClipboardToCurrentLibrary());
                Assert.Contains(vm.ContentList, c => c.ContentType == ContentType.File && c.Record.FilePath == docFile);

                // 7. Multi-file CF_HDROP via ClipboardFileListProvider (skips missing path, creates 2 cards)
                var fA = Path.Combine(services.TempRoot, "multi-a.txt");
                var fB = Path.Combine(services.TempRoot, "multi-b.txt");
                var fMissing = Path.Combine(services.TempRoot, "does-not-exist.txt");
                File.WriteAllText(fA, "a");
                File.WriteAllText(fB, "b");
                vm.ClipboardFileListProvider = () => [fA, fMissing, fB];
                Assert.Equal(2, vm.PasteClipboardToCurrentLibrary());
                Assert.Contains(vm.ContentList, c => c.Record.FilePath == fA);
                Assert.Contains(vm.ContentList, c => c.Record.FilePath == fB);
                Assert.DoesNotContain(vm.ContentList, c => c.Record.FilePath == fMissing);
                Assert.Equal(6, services.Database.GetContents(libId).Count);
                vm.ClipboardFileListProvider = null;

                // 8. Empty clipboard -> gentle Toast
                services.ClipboardEngineSpy.NextCapturedItem = null;
                Assert.Equal(0, vm.PasteClipboardToCurrentLibrary());
                Assert.Contains("Clipboard is empty", vm.LatestToastMessage);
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
    public void SingleColumnLibraryStrip_MouseWheelScrollsHorizontally_AndIgnoresSplitMode()
    {
        host.Run(() =>
        {
            using var services = new TestAppServices();
            var (vm, theme, _, sound) = CreateVmStack(services);
            try
            {
                for (var i = 1; i <= 10; i++)
                {
                    vm.CreateLibrary($"Library Group Number {i:D2}");
                }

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
                    vm.LayoutMode = AppLayoutMode.SingleColumn;
                    window.UpdateLayout();
                    WpfStaTestHost.PumpDispatcher();

                    var sv = FindVisualChildByName<ScrollViewer>(window, "LibraryTabsScrollViewer");
                    Assert.NotNull(sv);
                    Assert.True(sv!.ScrollableWidth > 0, $"Expected overflowing single-column library strip (ScrollableWidth={sv.ScrollableWidth})");

                    Assert.Equal(0.0, sv.HorizontalOffset);
                    Assert.True(window.HandleLibraryStripMouseWheel(sv, delta: -120));
                    sv.UpdateLayout();
                    Assert.True(sv.HorizontalOffset > 0, $"Expected HorizontalOffset > 0 after wheel down, got {sv.HorizontalOffset}");

                    Assert.True(window.HandleLibraryStripMouseWheel(sv, delta: +120));
                    sv.UpdateLayout();
                    Assert.Equal(0.0, sv.HorizontalOffset);

                    // Two-Pane Split mode (on wide >760 DIP window where split is unlocked): must NOT hijack vertical wheel scroll
                    window.Width = 840;
                    vm.UpdateWindowWidth(840);
                    vm.LayoutMode = AppLayoutMode.TwoPaneSplit;
                    window.UpdateLayout();
                    WpfStaTestHost.PumpDispatcher();
                    Assert.False(window.HandleLibraryStripMouseWheel(sv, delta: -120));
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
    public void ListNavigation_HomeEndPageUpPageDown_SupportsShiftRangeSelection()
    {
        host.Run(() =>
        {
            using var services = new TestAppServices();
            var (vm, theme, _, sound) = CreateVmStack(services);
            try
            {
                vm.CreateLibrary("NavLib");
                var libId = vm.SelectedLibrary!.Id;
                for (var i = 1; i <= 12; i++)
                {
                    services.Database.CreateContent(new CreateContentRequest(libId, ContentType.Text, TextValue: $"Nav Card {i:D2}"));
                }
                vm.ReloadLibrariesAndContents(libId);
                Assert.Equal(12, vm.ContentList.Count);

                // Home -> index 0
                vm.NavigateSelectionHome(extendRange: false);
                Assert.Equal(vm.ContentList[0].Id, vm.FocusedCard!.Id);
                Assert.Equal(1, vm.SelectedCount);

                // PageDown (+5) -> index 5
                vm.NavigateSelection(5, extendRange: false);
                Assert.Equal(vm.ContentList[5].Id, vm.FocusedCard!.Id);
                Assert.Equal(1, vm.SelectedCount);

                // PageDown (+5) -> index 10
                vm.NavigateSelection(5, extendRange: false);
                Assert.Equal(vm.ContentList[10].Id, vm.FocusedCard!.Id);

                // PageDown (+5) -> clamps at index 11
                vm.NavigateSelection(5, extendRange: false);
                Assert.Equal(vm.ContentList[11].Id, vm.FocusedCard!.Id);

                // PageUp (-5) -> index 6
                vm.NavigateSelection(-5, extendRange: false);
                Assert.Equal(vm.ContentList[6].Id, vm.FocusedCard!.Id);

                // Shift+Home -> range selects [0..6] (7 cards) keeping anchor at 6
                vm.NavigateSelectionHome(extendRange: true);
                Assert.Equal(vm.ContentList[0].Id, vm.FocusedCard!.Id);
                Assert.Equal(7, vm.SelectedCount);
                Assert.Equal(
                    vm.ContentList.Take(7).Select(c => c.Id).ToList(),
                    vm.GetSelectedCards().Select(c => c.Id).ToList());

                // Shift+End -> range selects [6..11] (6 cards) from preserved anchor 6
                vm.NavigateSelectionEnd(extendRange: true);
                Assert.Equal(vm.ContentList[11].Id, vm.FocusedCard!.Id);
                Assert.Equal(6, vm.SelectedCount);
                Assert.Equal(
                    vm.ContentList.Skip(6).Take(6).Select(c => c.Id).ToList(),
                    vm.GetSelectedCards().Select(c => c.Id).ToList());

                // End (no shift) -> single selects index 11, then Shift+PageUp selects [6..11]
                vm.NavigateSelectionEnd(extendRange: false);
                Assert.Equal(1, vm.SelectedCount);
                vm.NavigateSelection(-5, extendRange: true);
                Assert.Equal(vm.ContentList[6].Id, vm.FocusedCard!.Id);
                Assert.Equal(6, vm.SelectedCount);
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
    public void TransferToFullLibrary_PreChecksCapacity_PreventsSilentEviction_AndShowsLocalizedError()
    {
        host.Run(() =>
        {
            using var services = new TestAppServices();
            var (vm, theme, loc, sound) = CreateVmStack(services, "en");
            try
            {
                vm.CreateLibrary("SourceLib");
                var sourceLibId = vm.SelectedLibrary!.Id;
                vm.CreateLibrary("FullDestLib");
                var destLibId = vm.SelectedLibrary!.Id;

                // Create source items FIRST (older id/created_at so EnforceLibraryItemLimit would have evicted them!)
                var s1 = services.Database.CreateContent(new CreateContentRequest(sourceLibId, ContentType.Text, TextValue: "Old Important 1"));
                var s2 = services.Database.CreateContent(new CreateContentRequest(sourceLibId, ContentType.Text, TextValue: "Old Important 2"));

                // Fill DestLib to 999 items (1 slot left before MaxLibraryContentItems = 1000)
                for (var i = 0; i < PressInsertConstants.MaxLibraryContentItems - 1; i++)
                {
                    services.Database.CreateContent(new CreateContentRequest(destLibId, ContentType.Text, TextValue: $"Filler {i}"));
                }

                vm.ReloadLibrariesAndContents(sourceLibId);
                var destTab = vm.Libraries.Single(l => l.Id == destLibId);

                // Attempting to transfer 2 items into 999-item library (999 + 2 > 1000) must be rejected on hover AND on drop
                Assert.False(vm.CanDropCardsOnLibrary([s1.Id, s2.Id], destTab));
                Assert.True(vm.CanDropCardsOnLibrary([s1.Id], destTab));

                vm.Toasts.Clear();
                Assert.Equal(0, vm.TransferCardsToLibrary([s1.Id, s2.Id], destTab));
                Assert.Equal(2, services.Database.GetContents(sourceLibId).Count);
                Assert.Equal(PressInsertConstants.MaxLibraryContentItems - 1, services.Database.GetContents(destLibId).Count);
                Assert.Contains(vm.Toasts, t => t.IsError && t.Message.Contains("FullDestLib", StringComparison.Ordinal));

                // Transferring 1 item (999 + 1 == 1000) succeeds and item remains in DestLib
                destTab = vm.Libraries.Single(l => l.Id == destLibId);
                Assert.Equal(1, vm.TransferCardsToLibrary([s1.Id], destTab));
                Assert.Single(services.Database.GetContents(sourceLibId));
                Assert.Equal(PressInsertConstants.MaxLibraryContentItems, services.Database.GetContents(destLibId).Count);
                Assert.Contains(services.Database.GetContents(destLibId), c => c.Id == s1.Id);

                // Now DestLib is full (1000/1000): live drag hover MUST yield DragDropEffects.None + neutral Ghost hint (M05)
                destTab = vm.Libraries.Single(l => l.Id == destLibId);
                Assert.False(vm.CanDropCardsOnLibrary([s2.Id], destTab));
                var hoverWindow = new MainWindow(vm) { Width = 800, Height = 760, ShowActivated = false };
                try
                {
                    vm.BeginCardDragVisual([s2.Id]);
                    var fullDragData = new DataObject();
                    fullDragData.SetData(MainViewModel.CardDragDataFormat, new long[] { s2.Id });
                    Assert.True(hoverWindow.EvaluateLibraryTabDragOver(destTab, fullDragData, out var fullHoverEffects));
                    Assert.Equal(DragDropEffects.None, fullHoverEffects);
                    Assert.False(destTab.IsDragOverTarget);
                    Assert.False(vm.DragGhostHasValidTarget);
                    Assert.DoesNotContain("FullDestLib", vm.DragGhostActionHint, StringComparison.Ordinal);
                    vm.EndCardDragVisual();
                }
                finally
                {
                    hoverWindow.AllowFinalClose();
                    hoverWindow.Close();
                }

                // Transferring s2 in zh-CN must also reject without silent eviction
                loc.ApplyLocale("zh-CN");
                vm.Toasts.Clear();
                destTab = vm.Libraries.Single(l => l.Id == destLibId);
                Assert.Equal(0, vm.TransferCardsToLibrary([s2.Id], destTab));
                Assert.Single(services.Database.GetContents(sourceLibId));
                Assert.Equal(s2.Id, services.Database.GetContents(sourceLibId)[0].Id);
                Assert.Equal(PressInsertConstants.MaxLibraryContentItems, services.Database.GetContents(destLibId).Count);
                Assert.Contains(vm.Toasts, t => t.IsError && t.Message.Contains("容量已达上限", StringComparison.Ordinal));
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
    public void F2Shortcut_ConsecutiveEditsUseFreshRecord_AndRenamesFocusedOrSelectedCustomLibrary()
    {
        host.Run(() =>
        {
            using var services = new TestAppServices();
            var (vm, theme, _, sound) = CreateVmStack(services);
            try
            {
                vm.CreateLibrary("CustomF2Lib");
                var libId = vm.SelectedLibrary!.Id;
                var rec = services.Database.CreateContent(new CreateContentRequest(libId, ContentType.Text, TextValue: "Version 1"));
                vm.ReloadLibrariesAndContents(libId);

                var window = new MainWindow(vm) { Width = 800, Height = 760, ShowActivated = false };
                var editedTexts = new List<string?>();
                var renamedLibIds = new List<long>();
                window.OpenEditContentOverrideForTest = r => editedTexts.Add(r.TextValue);
                window.OpenRenameLibraryOverrideForTest = tab => renamedLibIds.Add(tab.Id);

                try
                {
                    window.Show();
                    WpfStaTestHost.PumpDispatcher();

                    // Select card and press F2 -> opens Version 1
                    var cardV1 = vm.ContentList.Single(c => c.Id == rec.Id);
                    vm.HandleCardClick(cardV1, isCtrl: false, isShift: false);
                    var f2First = CreateKeyEventArgs(window, Key.F2);
                    window.RaiseEvent(f2First);
                    Assert.True(f2First.Handled);
                    Assert.Equal(["Version 1"], editedTexts);

                    // Save edit -> ReloadLibrariesAndContents rebuilds cards & library tabs; pump layout and verify fresh VM!
                    var editorVm = new ContentEditorViewModel(services.ExpressionParser, services.TemplateEngine, rec)
                    {
                        TextValue = "Version 2",
                    };
                    Assert.NotNull(vm.SaveContentFromEditor(editorVm));
                    window.UpdateLayout();
                    WpfStaTestHost.PumpDispatcher();

                    // Consecutive F2 without re-clicking card MUST open Version 2 (never stale Version 1!)
                    var f2Second = CreateKeyEventArgs(window, Key.F2);
                    window.RaiseEvent(f2Second);
                    Assert.True(f2Second.Handled);
                    Assert.Equal(["Version 1", "Version 2"], editedTexts);

                    // Tab-focusable library tab container + F2 renames that focused custom library even while a card is selected!
                    var customTabHost = FindVisualChildByAutomationId<FrameworkElement>(window, $"LibraryTab_{libId}");
                    Assert.NotNull(customTabHost);
                    var tabContainer = FindVisualChildByName<Grid>(customTabHost!, "TabContainer");
                    Assert.NotNull(tabContainer);
                    Assert.True(tabContainer!.Focusable);
                    tabContainer.Focus();
                    Keyboard.Focus(tabContainer);
                    var f2OnTab = CreateKeyEventArgs(tabContainer, Key.F2);
                    tabContainer.RaiseEvent(f2OnTab);
                    Assert.True(f2OnTab.Handled);
                    Assert.Equal([libId], renamedLibIds);

                    // With no card selected/focused, F2 falls back to renaming current selected custom library
                    renamedLibIds.Clear();
                    window.ContentListBox.Focus();
                    Keyboard.Focus(window.ContentListBox);
                    vm.ClearSelection();
                    var f2Fallback = CreateKeyEventArgs(window, Key.F2);
                    window.RaiseEvent(f2Fallback);
                    Assert.True(f2Fallback.Handled);
                    Assert.Equal([libId], renamedLibIds);

                    // On Clipboard History with no card selected, F2 must NOT attempt to rename Clipboard History
                    renamedLibIds.Clear();
                    vm.SelectLibrary(vm.Libraries.Single(l => l.IsClipboard));
                    var f2OnClipboard = CreateKeyEventArgs(window, Key.F2);
                    window.RaiseEvent(f2OnClipboard);
                    Assert.False(f2OnClipboard.Handled);
                    Assert.Empty(renamedLibIds);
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
    public void CtrlVPaste_UnderActiveFilter_SyncsSelectionAndClearsStaleDockWhenNewCardHidden()
    {
        host.Run(() =>
        {
            using var services = new TestAppServices();
            var (vm, theme, _, sound) = CreateVmStack(services);
            try
            {
                vm.CreateLibrary("FilteredLib");
                var libId = vm.SelectedLibrary!.Id;
                services.Database.CreateContent(new CreateContentRequest(libId, ContentType.Text, TextValue: "Tagged Item", Tags: ["work"]));
                vm.ReloadLibrariesAndContents(libId);

                vm.ToggleTagFilter("work");
                Assert.True(vm.IsSearchOrFilterActive);
                Assert.Single(vm.SearchResultsList);

                // Select the visible filtered card -> Dock becomes visible
                vm.HandleCardClick(vm.SearchResultsList[0], isCtrl: false, isShift: false);
                Assert.Equal(1, vm.SelectedCount);
                Assert.True(vm.IsSelectionDockVisible);
                Assert.True(vm.SearchResultsList[0].IsSelected);

                // Paste an untagged text item -> created in DB, hidden under "work" filter -> selection & Dock MUST clear cleanly!
                services.ClipboardEngineSpy.SetText("Untagged pasted card");
                services.ClipboardEngineSpy.NextCapturedItem = new ClipboardCapturedItem(ClipboardCapturedKind.Text, TextValue: "Untagged pasted card");
                Assert.Equal(1, vm.PasteClipboardToCurrentLibrary());

                Assert.Equal(0, vm.SelectedCount);
                Assert.False(vm.IsSelectionDockVisible);
                Assert.Null(vm.FocusedCard);
                Assert.All(vm.SearchResultsList, c => Assert.False(c.IsSelected));
                Assert.Equal(2, services.Database.GetContents(libId).Count);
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
    public void Juice1LongTags_WrapCleanlyAt560x560_WithoutCompressingPreviewOrClipping()
    {
        host.Run(() =>
        {
            using var services = new TestAppServices();
            var (vm, theme, _, sound) = CreateVmStack(services);
            try
            {
                vm.CreateLibrary("JuiceTagsLib");
                var libId = vm.SelectedLibrary!.Id;
                var longTags = new[]
                {
                    "very_long_production_tag_identifier_alpha_001",
                    "very_long_production_tag_identifier_beta_002",
                    "very_long_production_tag_identifier_gamma_003",
                    "very_long_production_tag_identifier_delta_004",
                };
                services.Database.CreateContent(new CreateContentRequest(
                    libId,
                    ContentType.Text,
                    TextValue: "Primary preview line must remain wide and legible in Juice1 at 560x560.",
                    Tags: longTags));
                vm.ReloadLibrariesAndContents(libId);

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

                    foreach (var layout in new[] { AppLayoutMode.SingleColumn, AppLayoutMode.TwoPaneSplit })
                    {
                        theme.Apply(AppThemeMode.Light, AppSkin.Juice1);
                        vm.LayoutMode = layout;
                        if (window.Content is FrameworkElement fe && fe.ActualWidth > 0 && fe.ActualHeight > 0)
                        {
                            window.Width += 560.0 - fe.ActualWidth;
                            window.Height += 560.0 - fe.ActualHeight;
                        }
                        vm.UpdateWindowWidth(560.0);
                        window.UpdateLayout();
                        WpfStaTestHost.PumpDispatcher();

                        var list = FindVisualChildByAutomationId<ListBox>(window, "ContentList")!;
                        var item = list.ItemContainerGenerator.ContainerFromIndex(0) as ListBoxItem;
                        Assert.NotNull(item);

                        var preview = FindVisualChildByName<TextBlock>(item!, "PreviewText");
                        Assert.NotNull(preview);
                        Assert.True(preview!.ActualWidth >= 180.0, $"Juice1 PreviewText compressed ({preview.ActualWidth:F1}) in {layout} at 560x560");

                        var tagBtns = FindAllVisualChildrenByType<LiteralTextButton>(item!)
                            .Where(b => b.CommandParameter is string s && longTags.Contains(s))
                            .ToList();
                        Assert.Equal(longTags.Length, tagBtns.Count);

                        foreach (var btn in tagBtns)
                        {
                            var rel = btn.TransformToAncestor(item!)
                                .TransformBounds(new Rect(0, 0, btn.ActualWidth, btn.ActualHeight));
                            Assert.True(rel.Right <= item!.ActualWidth + 1.5, $"Juice1 tag clipped right ({rel.Right:F1} > {item.ActualWidth:F1}) in {layout}");
                            Assert.True(btn.ActualWidth <= 165.0, $"Long tag chip exceeded ellipsis max width ({btn.ActualWidth:F1})");
                            var tip = btn.ToolTip as string;
                            Assert.NotNull(tip);
                            Assert.Contains((string)btn.CommandParameter!, tip!, StringComparison.Ordinal);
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
    public void DropInsertionBars_MeetWcagContrastAcrossAll6States_AndCauseZeroHeightJitter()
    {
        host.Run(() =>
        {
            using var services = new TestAppServices();
            var (vm, theme, _, sound) = CreateVmStack(services);
            try
            {
                vm.CreateLibrary("DropVisualLib");
                var libId = vm.SelectedLibrary!.Id;
                services.Database.CreateContent(new CreateContentRequest(libId, ContentType.Text, TextValue: "Drop indicator test card"));
                vm.ReloadLibrariesAndContents(libId);

                // 1. WCAG >= 3:1 non-text contrast for DropInsertBeforeBar/AfterBar (AccentTextBrush) across all 6 Skin x Theme states
                foreach (var skin in new[] { AppSkin.Original, AppSkin.Juice1, AppSkin.Gestalt })
                {
                    foreach (var mode in new[] { AppThemeMode.Light, AppThemeMode.Dark })
                    {
                        theme.Apply(mode, skin);
                        var barColor = ((SolidColorBrush)Application.Current.FindResource("AccentTextBrush")).Color;
                        var appBg = ((SolidColorBrush)Application.Current.FindResource("AppBackgroundBrush")).Color;
                        var cardBg = ((SolidColorBrush)Application.Current.FindResource("CardBackgroundBrush")).Color;

                        var overApp = ComputeWcagContrast(barColor, appBg);
                        var overCard = ComputeWcagContrast(barColor, cardBg);
                        Assert.True(overApp >= 3.0, $"Drop bar contrast over AppBackground {overApp:F2}:1 < 3.0 in {skin}/{mode}");
                        Assert.True(overCard >= 3.0, $"Drop bar contrast over CardBackground {overCard:F2}:1 < 3.0 in {skin}/{mode}");
                    }
                }

                // 2. Zero layout height jitter when toggling IsDropInsertBefore / IsDropInsertAfter across all 3 skins
                var window = new MainWindow(vm) { Width = 800, Height = 760, ShowActivated = false };
                try
                {
                    window.Show();
                    WpfStaTestHost.PumpDispatcher();

                    var card = vm.ContentList[0];
                    foreach (var skin in new[] { AppSkin.Original, AppSkin.Juice1, AppSkin.Gestalt })
                    {
                        theme.Apply(AppThemeMode.Dark, skin);
                        window.UpdateLayout();
                        WpfStaTestHost.PumpDispatcher();

                        var list = FindVisualChildByAutomationId<ListBox>(window, "ContentList")!;
                        var item = list.ItemContainerGenerator.ContainerFromIndex(0) as ListBoxItem;
                        Assert.NotNull(item);

                        var dropContainer = FindVisualChildByName<Grid>(item!, "CardDropContainer")!;
                        var cardRoot = FindVisualChildByName<Border>(item!, "CardRoot")!;
                        var beforeBar = FindVisualChildByName<Border>(item!, "DropInsertBeforeBar")!;
                        var afterBar = FindVisualChildByName<Border>(item!, "DropInsertAfterBar")!;
                        Assert.True(dropContainer.AllowDrop, $"Stationary CardDropContainer must own AllowDrop in {skin}");
                        Assert.Equal(DependencyProperty.UnsetValue, cardRoot.ReadLocalValue(UIElement.AllowDropProperty));

                        var baselineHeight = item!.ActualHeight;
                        Assert.Equal(0.0, beforeBar.Opacity, precision: 3);
                        Assert.Equal(0.0, afterBar.Opacity, precision: 3);

                        // M02: Verify 0.00 DIP height jitter AND stationary top/bottom 1 DIP hit-test stability under +3/-3 DIP visual nudge
                        card.IsDropInsertBefore = true;
                        PumpWithDelay(window, 150);
                        Assert.Equal(baselineHeight, item.ActualHeight, precision: 2);
                        Assert.Equal(1.0, beforeBar.Opacity, precision: 2);
                        Assert.Equal(0.0, afterBar.Opacity, precision: 2);
                        AssertHitsInsideDropContainer(dropContainer, new Point(dropContainer.ActualWidth / 2.0, 1.0), $"{skin}/InsertBefore/Top1Dip");
                        AssertHitsInsideDropContainer(dropContainer, new Point(dropContainer.ActualWidth / 2.0, dropContainer.ActualHeight - 1.0), $"{skin}/InsertBefore/Bottom1Dip");

                        card.IsDropInsertBefore = false;
                        card.IsDropInsertAfter = true;
                        PumpWithDelay(window, 150);
                        Assert.Equal(baselineHeight, item.ActualHeight, precision: 2);
                        Assert.Equal(0.0, beforeBar.Opacity, precision: 2);
                        Assert.Equal(1.0, afterBar.Opacity, precision: 2);
                        AssertHitsInsideDropContainer(dropContainer, new Point(dropContainer.ActualWidth / 2.0, 1.0), $"{skin}/InsertAfter/Top1Dip");
                        AssertHitsInsideDropContainer(dropContainer, new Point(dropContainer.ActualWidth / 2.0, dropContainer.ActualHeight - 1.0), $"{skin}/InsertAfter/Bottom1Dip");

                        card.IsDropInsertAfter = false;
                        PumpWithDelay(window, 150);
                        Assert.Equal(baselineHeight, item.ActualHeight, precision: 2);
                        Assert.Equal(0.0, afterBar.Opacity, precision: 2);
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
    public void LiteralTagNamedAllTags_FiltersDistinctly_AndCopyFailedToastIsLocalized()
    {
        host.Run(() =>
        {
            using var services = new TestAppServices();
            var (vm, theme, loc, sound) = CreateVmStack(services, "en");
            try
            {
                vm.CreateLibrary("TagCollisionLib");
                var libId = vm.SelectedLibrary!.Id;
                var taggedAll = services.Database.CreateContent(new CreateContentRequest(
                    libId,
                    ContentType.Text,
                    TextValue: "Tagged literally All Tags",
                    Tags: ["All Tags", "全部标签"]));
                services.Database.CreateContent(new CreateContentRequest(
                    libId,
                    ContentType.Text,
                    TextValue: "Other card",
                    Tags: ["other"]));
                vm.ReloadLibrariesAndContents(libId);

                // In English: toggling literal tag "All Tags" MUST activate tag filter (NOT collide with IsAll sentinel!)
                Assert.False(vm.IsTagFilterActive);
                Assert.True(vm.SelectedTagFilterOption!.IsAll);

                vm.ToggleTagFilter("All Tags");
                Assert.True(vm.IsTagFilterActive);
                Assert.True(vm.IsSearchOrFilterActive);
                Assert.Equal("All Tags", vm.ActiveTagFilter);
                Assert.False(vm.SelectedTagFilterOption!.IsAll);
                Assert.Single(vm.SearchResultsList);
                Assert.Equal(taggedAll.Id, vm.SearchResultsList[0].Id);

                // Toggle again -> clears cleanly back to All Tags sentinel
                vm.ToggleTagFilter("All Tags");
                Assert.False(vm.IsTagFilterActive);
                Assert.False(vm.IsSearchOrFilterActive);
                Assert.True(vm.SelectedTagFilterOption!.IsAll);
                Assert.Equal(2, vm.ContentList.Count);

                // In zh-CN: toggling literal tag "全部标签" MUST also filter strictly to that card!
                loc.ApplyLocale("zh-CN");
                vm.ToggleTagFilter("全部标签");
                Assert.True(vm.IsTagFilterActive);
                Assert.False(vm.SelectedTagFilterOption!.IsAll);
                Assert.Single(vm.SearchResultsList);
                Assert.Equal(taggedAll.Id, vm.SearchResultsList[0].Id);
                vm.ClearSearch();

                // Localized CopyFailed Toast in zh-CN and en (zero hardcoded English in zh-CN!)
                services.ClipboardEngineSpy.FailWrites = true;
                var c0 = vm.ContentList[0];
                var c1 = vm.ContentList[1];

                vm.Toasts.Clear();
                vm.CopyCardToClipboard(c0);
                Assert.Equal("复制到剪贴板失败。", vm.LatestToastMessage);

                vm.HandleCardClick(c0, isCtrl: false, isShift: false);
                vm.HandleCardClick(c1, isCtrl: true, isShift: false);
                vm.CopySelectedToClipboard();
                Assert.Equal("复制到剪贴板失败。", vm.LatestToastMessage);

                vm.CopyDirectTrigger(c0);
                Assert.Equal("复制到剪贴板失败。", vm.LatestToastMessage);

                loc.ApplyLocale("en");
                vm.CopyCardToClipboard(c0);
                Assert.Equal("Failed to copy to clipboard.", vm.LatestToastMessage);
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
    public void TransferToClipboardHistory_SerializesWithBackgroundClipboardWrite_ZeroSilentEviction()
    {
        host.Run(() =>
        {
            using var services = new TestAppServices();
            var (vm, theme, _, sound) = CreateVmStack(services, "en");
            try
            {
                var clipTab = vm.Libraries.Single(l => l.IsClipboard);
                var clipLibId = clipTab.Id;
                vm.CreateLibrary("SourceForClip");
                var sourceLibId = vm.SelectedLibrary!.Id;

                // Create source item FIRST (older id/created_at so FIFO would evict it if race occurred!)
                var srcItem = services.Database.CreateContent(new CreateContentRequest(sourceLibId, ContentType.Text, TextValue: "Older source payload"));

                // Fill Clipboard History to 999 items (1 slot left)
                for (var i = 0; i < PressInsertConstants.MaxLibraryContentItems - 1; i++)
                {
                    services.Database.CreateContent(new CreateContentRequest(clipLibId, ContentType.Text, TextValue: $"Clip filler {i}"));
                }

                vm.ReloadLibrariesAndContents(sourceLibId);
                clipTab = vm.Libraries.Single(l => l.IsClipboard);

                // Simulate background ClipboardMonitor thread acquiring ClipboardWriteGate and inserting the 1000th item
                // right as TransferCardsToLibrary begins: TransferCardsToLibrary MUST wait on ClipboardWriteGate, pause monitoring,
                // observe 1000/1000, reject cleanly (0 moved), show Error Toast, and preserve srcItem in SourceForClip!
                using var bgEnteredGate = new ManualResetEventSlim(false);
                using var allowBgFinish = new ManualResetEventSlim(false);
                var bgTask = Task.Run(() =>
                {
                    lock (vm.ClipboardWriteGate)
                    {
                        bgEnteredGate.Set();
                        allowBgFinish.Wait(TimeSpan.FromSeconds(5));
                        services.Database.UpsertClipboardContent(new ClipboardCapturedItem(
                            ClipboardCapturedKind.Text,
                            TextValue: "1000th background clipboard item"));
                    }
                });

                Assert.True(bgEnteredGate.Wait(TimeSpan.FromSeconds(5)));

                // Release background writer shortly after TransferCardsToLibrary blocks on ClipboardWriteGate
                _ = Task.Run(async () =>
                {
                    await Task.Delay(60);
                    allowBgFinish.Set();
                });

                var pausesBefore = services.ClipboardMonitorSpy.TotalPauseAcquires;
                vm.Toasts.Clear();
                var moved = vm.TransferCardsToLibrary([srcItem.Id], clipTab);
                Assert.True(bgTask.Wait(TimeSpan.FromSeconds(5)));

                Assert.True(services.ClipboardMonitorSpy.TotalPauseAcquires > pausesBefore, "TransferCardsToLibrary must pause ClipboardMonitor during transfer.");
                Assert.Equal(0, services.ClipboardMonitorSpy.PauseCount);
                Assert.Equal(0, moved);
                Assert.Single(services.Database.GetContents(sourceLibId));
                Assert.Equal(srcItem.Id, services.Database.GetContents(sourceLibId)[0].Id);
                Assert.Equal(PressInsertConstants.MaxLibraryContentItems, services.Database.GetContents(clipLibId).Count);
                Assert.Contains(vm.Toasts, t => t.IsError && t.Message.Contains("limit", StringComparison.OrdinalIgnoreCase));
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
    public void CardDragGhost_SingleAndMultiStack_LiveTargetHints_HitTestSafe_AndLandingPulses()
    {
        host.Run(() =>
        {
            using var services = new TestAppServices();
            var (vm, theme, loc, sound) = CreateVmStack(services, "zh-CN");
            try
            {
                vm.CreateLibrary("Workspace Snippets");
                var workLibId = vm.SelectedLibrary!.Id;
                vm.CreateLibrary("AI Prompts");
                var promptLibId = vm.SelectedLibrary!.Id;

                var c1 = services.Database.CreateContent(new CreateContentRequest(workLibId, ContentType.Text, TextValue: "First tactile snippet\nline two", RapidAlias: "intro_a"));
                var c2 = services.Database.CreateContent(new CreateContentRequest(workLibId, ContentType.Text, TextValue: "Second tactile snippet", RapidAlias: "tpl_greet"));
                var c3 = services.Database.CreateContent(new CreateContentRequest(workLibId, ContentType.Text, TextValue: "Third reorder target", RapidAlias: "target_c"));
                vm.ReloadLibrariesAndContents(workLibId);

                var window = new MainWindow(vm)
                {
                    Width = 800,
                    Height = 760,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = 40,
                    Top = 40,
                    ShowActivated = false,
                };

                try
                {
                    window.Show();
                    WpfStaTestHost.PumpDispatcher();

                    // 1. Hit-test safety: DragGhostCanvas and CardDragGhost MUST NEVER intercept mouse/drop hit-testing
                    Assert.False(window.DragGhostCanvas.IsHitTestVisible);
                    Assert.False(window.CardDragGhost.IsHitTestVisible);
                    Assert.Equal(Visibility.Collapsed, window.CardDragGhost.Visibility);

                    // 2. External FileDrop MUST NEVER display CardDragGhost
                    var tempFile = Path.Combine(services.TempRoot, "ext-check.txt");
                    File.WriteAllText(tempFile, "ok");
                    var extDrop = new DataObject(DataFormats.FileDrop, new[] { tempFile });
                    Assert.True(window.EvaluateWindowPreviewDrag(extDrop, out _, out _));
                    Assert.False(vm.IsCardDragGhostVisible);
                    Assert.Equal(Visibility.Collapsed, window.CardDragGhost.Visibility);
                    vm.IsFileDragOver = false;

                    // 3. Single-card drag visual: sets IsDraggingSource, hides stacked back card & count badge
                    var card1 = vm.ContentList.Single(c => c.Id == c1.Id);
                    var card2 = vm.ContentList.Single(c => c.Id == c2.Id);
                    var card3 = vm.ContentList.Single(c => c.Id == c3.Id);

                    window.BeginCardDragSessionVisual([c1.Id], new Point(120, 180));
                    PumpWithDelay(window, 150);

                    Assert.True(vm.IsCardDragGhostVisible);
                    Assert.Equal(Visibility.Visible, window.CardDragGhost.Visibility);
                    Assert.True(card1.IsDraggingSource);
                    Assert.False(card2.IsDraggingSource);
                    Assert.Equal(1, vm.DraggedCardCount);
                    Assert.False(vm.HasMultipleDraggedCards);
                    Assert.Equal(Visibility.Collapsed, window.DragGhostStackBackCard.Visibility);
                    Assert.Equal("--intro_a", vm.DragGhostPrimaryBadge);
                    Assert.DoesNotContain('\n', vm.DragGhostPreviewText);
                    Assert.False(vm.DragGhostHasValidTarget);
                    Assert.Equal("拖到目标分组或卡片间", vm.DragGhostActionHint);
                    Assert.Equal(134.0, window.DragGhostTransform.X, precision: 1);
                    Assert.Equal(194.0, window.DragGhostTransform.Y, precision: 1);

                    // 4. Multi-card drag visual (×2 stacked ghost) + 560x560 first-frame auto re-clamp on CardDragGhost.SizeChanged (M04)
                    window.Width = 560;
                    window.Height = 560;
                    window.UpdateLayout();
                    WpfStaTestHost.PumpDispatcher();
                    window.BeginCardDragSessionVisual([c1.Id, c2.Id], new Point(555, 555));
                    PumpWithDelay(window, 150);

                    Assert.True(card1.IsDraggingSource);
                    Assert.True(card2.IsDraggingSource);
                    Assert.False(card3.IsDraggingSource);
                    Assert.Equal(2, vm.DraggedCardCount);
                    Assert.True(vm.HasMultipleDraggedCards);
                    Assert.Equal("×2", vm.DraggedCardCountBadgeText);
                    Assert.Equal(Visibility.Visible, window.DragGhostStackBackCard.Visibility);
                    Assert.Equal(Visibility.Visible, window.DragGhostCountBadge.Visibility);
                    Assert.True(window.CardDragGhost.ActualWidth >= 196.0);
                    Assert.True(
                        window.DragGhostTransform.X + window.CardDragGhost.ActualWidth + 14.0 <= window.DragGhostCanvas.ActualWidth + 0.5,
                        $"560x560 auto re-clamp right overflow: X={window.DragGhostTransform.X:F1}, W={window.CardDragGhost.ActualWidth:F1}, CanvasW={window.DragGhostCanvas.ActualWidth:F1}");
                    Assert.True(
                        window.DragGhostTransform.Y + window.CardDragGhost.ActualHeight + 12.0 <= window.DragGhostCanvas.ActualHeight + 0.5,
                        $"560x560 auto re-clamp bottom overflow: Y={window.DragGhostTransform.Y:F1}, H={window.CardDragGhost.ActualHeight:F1}, CanvasH={window.DragGhostCanvas.ActualHeight:F1}");
                    window.Width = 800;
                    window.Height = 760;
                    window.UpdateLayout();
                    WpfStaTestHost.PumpDispatcher();

                    // 4B. Leaving window hides Ghost without losing drag state; re-entering restores Ghost smoothly (M03)
                    var activeDragData = new DataObject();
                    activeDragData.SetData(MainViewModel.CardDragDataFormat, new long[] { c1.Id, c2.Id });
                    var promptTab = vm.Libraries.Single(l => l.Id == promptLibId);
                    vm.SetLibraryDropHighlight(promptTab);
                    window.HandleWindowDragLeaveAt(new Point(0, 120), activeDragData);
                    Assert.False(vm.IsCardDragGhostVisible);
                    Assert.Equal(Visibility.Collapsed, window.CardDragGhost.Visibility);
                    Assert.False(promptTab.IsDragOverTarget);
                    Assert.Equal(2, vm.DraggedCardCount);
                    Assert.True(card1.IsDraggingSource);

                    window.HandleInternalDragCursorMove(new Point(220, 260));
                    Assert.True(vm.IsCardDragGhostVisible);
                    Assert.Equal(Visibility.Visible, window.CardDragGhost.Visibility);
                    Assert.Equal(234.0, window.DragGhostTransform.X, precision: 1);
                    Assert.Equal(274.0, window.DragGhostTransform.Y, precision: 1);

                    // 5. Live target action hint: Library Tab hover (zh-CN & en) and Reorder slot hover
                    vm.SetLibraryDropHighlight(promptTab);
                    Assert.True(promptTab.IsDragOverTarget);
                    Assert.True(vm.DragGhostHasValidTarget);
                    Assert.Equal("➜ 移入「AI Prompts」", vm.DragGhostActionHint);

                    vm.SetCardDropIndicator(card3, insertBefore: true);
                    Assert.False(promptTab.IsDragOverTarget);
                    Assert.True(card3.IsDropInsertBefore);
                    Assert.True(vm.DragGhostHasValidTarget);
                    Assert.Equal("⇅ 插入此处", vm.DragGhostActionHint);

                    loc.ApplyLocale("en");
                    vm.SetLibraryDropHighlight(promptTab);
                    Assert.Equal("➜ Move to \"AI Prompts\"", vm.DragGhostActionHint);
                    vm.SetCardDropIndicator(card3, insertBefore: false);
                    Assert.Equal("⇅ Insert here", vm.DragGhostActionHint);

                    vm.ClearDragTargetVisualStates();
                    Assert.False(vm.DragGhostHasValidTarget);
                    Assert.Equal("Drop on a library or between cards", vm.DragGhostActionHint);

                    // 6. EndCardDragSessionVisual resets ALL flags cleanly
                    window.EndCardDragSessionVisual();
                    PumpWithDelay(window, 150);
                    Assert.False(vm.IsCardDragGhostVisible);
                    Assert.Equal(Visibility.Collapsed, window.CardDragGhost.Visibility);
                    Assert.Equal(0, vm.DraggedCardCount);
                    Assert.All(vm.ContentList, c => Assert.False(c.IsDraggingSource || c.IsDropInsertBefore || c.IsDropInsertAfter));
                    Assert.All(vm.Libraries, t => Assert.False(t.IsDragOverTarget));

                    // 7. Reorder drop triggers IsDropLandingHighlight on moved card and auto-clears after ~360ms
                    var reorderData = new DataObject();
                    reorderData.SetData(MainViewModel.CardDragDataFormat, new long[] { c1.Id });
                    card3 = vm.ContentList.Single(c => c.Id == c3.Id);
                    Assert.True(window.ExecuteCardDrop(card3, reorderData, pointerY: 10, cardHeight: 80));
                    var movedCard1 = vm.ContentList.Single(c => c.Id == c1.Id);
                    Assert.True(movedCard1.IsDropLandingHighlight);
                    PumpWithDelay(window, 460);
                    Assert.False(movedCard1.IsDropLandingHighlight);

                    // 8. Library drop triggers IsDropSuccessPulse on destination tab and auto-clears after ~320ms
                    var moveData = new DataObject();
                    moveData.SetData(MainViewModel.CardDragDataFormat, new long[] { c1.Id, c2.Id });
                    promptTab = vm.Libraries.Single(l => l.Id == promptLibId);
                    Assert.Equal(2, window.ExecuteLibraryTabDrop(promptTab, moveData));
                    var refreshedPromptTab = vm.Libraries.Single(l => l.Id == promptLibId);
                    Assert.True(refreshedPromptTab.IsDropSuccessPulse);
                    PumpWithDelay(window, 420);
                    Assert.False(refreshedPromptTab.IsDropSuccessPulse);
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
    public void CardDragGhost_MeetsWcagAAContrastAcrossAll6SkinThemeStates()
    {
        host.Run(() =>
        {
            using var services = new TestAppServices();
            var (vm, theme, _, sound) = CreateVmStack(services, "en");
            try
            {
                foreach (var skin in new[] { AppSkin.Original, AppSkin.Juice1, AppSkin.Gestalt })
                {
                    foreach (var mode in new[] { AppThemeMode.Light, AppThemeMode.Dark })
                    {
                        theme.Apply(mode, skin);
                        var appBg = ((SolidColorBrush)Application.Current.FindResource("AppBackgroundBrush")).Color;
                        var cardBg = ((SolidColorBrush)Application.Current.FindResource("CardBackgroundBrush")).Color;
                        var surface = ((SolidColorBrush)Application.Current.FindResource("SurfaceBrush")).Color;
                        var fg = ((SolidColorBrush)Application.Current.FindResource("ForegroundBrush")).Color;
                        var fgSec = ((SolidColorBrush)Application.Current.FindResource("ForegroundSecondaryBrush")).Color;
                        var fgVar = ((SolidColorBrush)Application.Current.FindResource("ForegroundVariantBrush")).Color;
                        var accentPrimary = ((SolidColorBrush)Application.Current.FindResource("AccentPrimaryBrush")).Color;
                        var accentFg = ((SolidColorBrush)Application.Current.FindResource("AccentForegroundBrush")).Color;
                        var accentSoft = ((SolidColorBrush)Application.Current.FindResource("AccentSoftBrush")).Color;
                        var accentText = ((SolidColorBrush)Application.Current.FindResource("AccentTextBrush")).Color;

                        // M01: Exhaustive 96/96 WCAG AA text contrast matrix:
                        // 2 states (Valid=0.97, Neutral=0.94) × 4 text slots (Preview, PrimaryBadge, CountBadge ×2, ActionPill) × 6 Skin×Theme × 2 backdrops
                        foreach (var backdrop in new[] { appBg, cardBg })
                        {
                            // State A: Valid-target ghost (Group Opacity = 0.97)
                            var validCardBg = CompositeOver(cardBg, backdrop, 0.97);
                            var validPreviewFg = CompositeOver(fg, backdrop, 0.97);
                            var validBadgeBg = CompositeOver(accentSoft, backdrop, 0.97);
                            var validBadgeFg = CompositeOver(accentText, backdrop, 0.97);
                            var validCountBg = CompositeOver(accentPrimary, backdrop, 0.97);
                            var validCountFg = CompositeOver(accentFg, backdrop, 0.97);
                            var validPillBg = CompositeOver(accentPrimary, backdrop, 0.97);
                            var validPillFg = CompositeOver(accentFg, backdrop, 0.97);
                            var validBorder = CompositeOver(accentText, backdrop, 0.97);

                            Assert.True(ComputeWcagContrast(validPreviewFg, validCardBg) >= 4.5, $"Valid ghost preview contrast < 4.5 in {skin}/{mode}");
                            Assert.True(ComputeWcagContrast(validBadgeFg, validBadgeBg) >= 4.5, $"Valid ghost badge contrast < 4.5 in {skin}/{mode}");
                            Assert.True(ComputeWcagContrast(validCountFg, validCountBg) >= 4.5, $"Valid ghost count badge contrast < 4.5 in {skin}/{mode}");
                            Assert.True(ComputeWcagContrast(validPillFg, validPillBg) >= 4.5, $"Valid ghost action pill contrast < 4.5 in {skin}/{mode}");
                            Assert.True(ComputeWcagContrast(validBorder, backdrop) >= 3.0, $"Valid ghost border contrast < 3.0 in {skin}/{mode}");

                            // State B: Neutral floating ghost (Group Opacity = 0.94)
                            var neutralCardBg = CompositeOver(cardBg, backdrop, 0.94);
                            var neutralPreviewFg = CompositeOver(fg, backdrop, 0.94);
                            var neutralBadgeBg = CompositeOver(accentSoft, backdrop, 0.94);
                            var neutralBadgeFg = CompositeOver(accentText, backdrop, 0.94);
                            var neutralCountBg = CompositeOver(accentPrimary, backdrop, 0.94);
                            var neutralCountFg = CompositeOver(accentFg, backdrop, 0.94);
                            var neutralPillBg = CompositeOver(surface, backdrop, 0.94);
                            var neutralPillFg = CompositeOver(fgSec, backdrop, 0.94);
                            var neutralBorder = CompositeOver(fgVar, backdrop, 0.94);

                            Assert.True(ComputeWcagContrast(neutralPreviewFg, neutralCardBg) >= 4.5, $"Neutral ghost preview contrast < 4.5 in {skin}/{mode}");
                            Assert.True(ComputeWcagContrast(neutralBadgeFg, neutralBadgeBg) >= 4.5, $"Neutral ghost badge contrast < 4.5 in {skin}/{mode}");
                            Assert.True(ComputeWcagContrast(neutralCountFg, neutralCountBg) >= 4.5, $"Neutral ghost count badge contrast < 4.5 in {skin}/{mode}");
                            Assert.True(ComputeWcagContrast(neutralPillFg, neutralPillBg) >= 4.5, $"Neutral ghost action pill contrast < 4.5 in {skin}/{mode}");
                            Assert.True(ComputeWcagContrast(neutralBorder, backdrop) >= 3.0, $"Neutral ghost border contrast < 3.0 in {skin}/{mode}");
                        }
                    }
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
    public void DragHoverHotPath_UsesPreCachedMetadata_ZeroDatabaseQueries()
    {
        host.Run(() =>
        {
            using var innerServices = new TestAppServices();
            var countingDb = new CountingDatabaseProxy(innerServices.Database);
            var services = new CountingDatabaseAppServices(innerServices, countingDb);
            var loc = new LocalizationService();
            loc.ApplyLocale("en");
            var theme = new ThemeManager(services.DwmHelper, innerServices.Logger);
            theme.ApplyTheme(AppThemeMode.Light);
            var sound = new SoundFeedbackService(innerServices.Logger) { IsEnabled = false };
            var vm = new MainViewModel(services, theme, loc, sound, new ThumbnailLoader(), new TemplateSessionMemory(), innerServices.Logger);
            vm.Initialize();

            try
            {
                vm.CreateLibrary("HotSource");
                var srcLibId = vm.SelectedLibrary!.Id;
                vm.CreateLibrary("HotDest");
                var destLibId = vm.SelectedLibrary!.Id;

                var c1 = countingDb.CreateContent(new CreateContentRequest(srcLibId, ContentType.Text, TextValue: "Drag 1"));
                var c2 = countingDb.CreateContent(new CreateContentRequest(srcLibId, ContentType.Text, TextValue: "Drag 2"));
                var c3 = countingDb.CreateContent(new CreateContentRequest(srcLibId, ContentType.Text, TextValue: "Target 3"));
                vm.ReloadLibrariesAndContents(srcLibId);

                var srcTab = vm.Libraries.Single(l => l.Id == srcLibId);
                var destTab = vm.Libraries.Single(l => l.Id == destLibId);
                var card3 = vm.ContentList.Single(c => c.Id == c3.Id);

                // Include a card ID cached from DB (outside current ActiveVisibleList when temporarily hidden/re-entered)
                // so any loss of _activeDragCardMeta would immediately trigger GetContentCalls > 0!
                var cOtherLib = countingDb.CreateContent(new CreateContentRequest(destLibId, ContentType.Text, TextValue: "Other Lib Item"));

                vm.BeginCardDragVisual([c1.Id, c2.Id, cOtherLib.Id]);
                countingDb.ResetReadCounters();

                // Simulate 25 high-frequency 60fps DragOver frames across library tabs & cards: MUST perform 0 DB queries!
                for (var frame = 0; frame < 25; frame++)
                {
                    Assert.True(vm.CanDropCardsOnLibrary([c1.Id, c2.Id, cOtherLib.Id], srcTab));
                    Assert.True(vm.CanDropCardsOnLibrary([c1.Id, c2.Id, cOtherLib.Id], destTab));
                    Assert.False(vm.CanDropCardsOnCard([c1.Id, c2.Id, cOtherLib.Id], card3));
                }

                Assert.Equal(0, countingDb.GetContentCalls);
                Assert.Equal(0, countingDb.GetContentsCalls);
                Assert.Equal(0, countingDb.GetAllContentsCalls);

                // Temporary window leave & re-enter MUST preserve _activeDragCardMeta (0 DB queries over 25 more frames!)
                vm.SetCardDragGhostTemporarilyHidden(true);
                Assert.False(vm.IsCardDragGhostVisible);
                vm.SetCardDragGhostTemporarilyHidden(false);
                Assert.True(vm.IsCardDragGhostVisible);

                for (var frame = 0; frame < 25; frame++)
                {
                    Assert.True(vm.CanDropCardsOnLibrary([c1.Id, c2.Id, cOtherLib.Id], srcTab));
                    Assert.True(vm.CanDropCardsOnLibrary([c1.Id, c2.Id, cOtherLib.Id], destTab));
                    Assert.False(vm.CanDropCardsOnCard([c1.Id, c2.Id, cOtherLib.Id], card3));
                }

                Assert.Equal(0, countingDb.GetContentCalls);
                Assert.Equal(0, countingDb.GetContentsCalls);
                Assert.Equal(0, countingDb.GetAllContentsCalls);

                vm.EndCardDragVisual();
            }
            finally
            {
                vm.Dispose();
                sound.Dispose();
                theme.Dispose();
            }
        });
    }

    private sealed class CountingDatabaseAppServices(TestAppServices inner, IPressInsertDatabase db) : PressInsert.App.Bootstrap.IAppServices
    {
        public IPressInsertDatabase Database => db;
        public IRapidExpressionParser ExpressionParser => inner.ExpressionParser;
        public ITemplateEngine TemplateEngine => inner.TemplateEngine;
        public IInsertSequencePlanner InsertPlanner => inner.InsertPlanner;
        public IArchiveService ArchiveService => inner.ArchiveService;
        public IFindLostFilesService FindLostFilesService => inner.FindLostFilesService;
        public PressInsert.Core.Ocr.OcrIndexStore OcrIndexStore => inner.OcrIndexStore;
        public PressInsert.Core.Insertion.PasteStackState PasteStack => inner.PasteStack;
        public IClipboardEngine ClipboardEngine => inner.ClipboardEngine;
        public IClipboardMonitorService ClipboardMonitor => inner.ClipboardMonitor;
        public IForegroundTracker ForegroundTracker => inner.ForegroundTracker;
        public IKeyboardHookService KeyboardHook => inner.KeyboardHook;
        public IGlobalHotkeyService GlobalHotkey => inner.GlobalHotkey;
        public IPasteExecutor PasteExecutor => inner.PasteExecutor;
        public ISystemTrayService SystemTray => inner.SystemTray;
        public IAutoStartService AutoStart => inner.AutoStart;
        public IDwmHelper DwmHelper => inner.DwmHelper;
        public IOcrService OcrService => inner.OcrService;
        public bool IsProductionWired => inner.IsProductionWired;
        public void Dispose() { }
    }

    private sealed class CountingDatabaseProxy(IPressInsertDatabase inner) : IPressInsertDatabase
    {
        public int GetContentCalls { get; private set; }
        public int GetContentsCalls { get; private set; }
        public int GetAllContentsCalls { get; private set; }

        public void ResetReadCounters()
        {
            GetContentCalls = 0;
            GetContentsCalls = 0;
            GetAllContentsCalls = 0;
        }

        public string DatabasePath => inner.DatabasePath;
        public string AppDataDirectory => inner.AppDataDirectory;
        public void Initialize() => inner.Initialize();
        public string? CreateBackupIfNeeded() => inner.CreateBackupIfNeeded();
        public IReadOnlyList<LibraryRecord> GetLibraries() => inner.GetLibraries();
        public LibraryRecord? GetLibrary(long id) => inner.GetLibrary(id);
        public LibraryRecord GetOrCreateClipboardLibrary() => inner.GetOrCreateClipboardLibrary();
        public LibraryRecord CreateLibrary(CreateLibraryRequest request) => inner.CreateLibrary(request);
        public LibraryRecord RenameLibrary(long id, string newName) => inner.RenameLibrary(id, newName);
        public void UpdateLibraryPosition(long id, long newPosition) => inner.UpdateLibraryPosition(id, newPosition);
        public void DeleteLibrary(long id) => inner.DeleteLibrary(id);
        public int ClearLibraryContents(long libraryId) => inner.ClearLibraryContents(libraryId);
        public IReadOnlyList<ContentRecord> GetContents(long libraryId) { GetContentsCalls++; return inner.GetContents(libraryId); }
        public IReadOnlyList<ContentRecord> GetAllContents() { GetAllContentsCalls++; return inner.GetAllContents(); }
        public ContentRecord? GetContent(long id) { GetContentCalls++; return inner.GetContent(id); }
        public IReadOnlyList<ContentRecord> GetContentsByTokens(IReadOnlyList<RapidToken> tokens) => inner.GetContentsByTokens(tokens);
        public ContentRecord CreateContent(CreateContentRequest request) => inner.CreateContent(request);
        public ContentRecord UpdateContent(UpdateContentRequest request) => inner.UpdateContent(request);
        public ContentRecord UpdateContentTags(long id, IReadOnlyList<string> tags) => inner.UpdateContentTags(id, tags);
        public ContentRecord UpdateContentStarred(long id, bool isStarred) => inner.UpdateContentStarred(id, isStarred);
        public ContentRecord UpdateContentRapidId(long id, long newRapidId) => inner.UpdateContentRapidId(id, newRapidId);
        public ContentRecord UpdateContentRapidAlias(long id, string? newRapidAlias) => inner.UpdateContentRapidAlias(id, newRapidAlias);
        public ContentRecord UpdateContentThumbnail(long id, string? thumbnailPath, string? thumbnailFingerprint = null) => inner.UpdateContentThumbnail(id, thumbnailPath, thumbnailFingerprint);
        public void UpdateContentPositions(long libraryId, IReadOnlyList<ContentPositionUpdate> updates) => inner.UpdateContentPositions(libraryId, updates);
        public ContentRecord TransferContentToLibrary(long contentId, long targetLibraryId) => inner.TransferContentToLibrary(contentId, targetLibraryId);
        public void DeleteContent(long id) => inner.DeleteContent(id);
        public ContentRecord UpsertClipboardContent(ClipboardCapturedItem item) => inner.UpsertClipboardContent(item);
        public IReadOnlyList<ContentRecord> SearchContents(SearchFilterOptions options, SortMode sortMode = SortMode.Manual, SortDirection sortDirection = SortDirection.Asc) => inner.SearchContents(options, sortMode, sortDirection);
        public string? GetSetting(string key) => inner.GetSetting(key);
        public void SetSetting(string key, string value) => inner.SetSetting(key, value);
        public AppSettingsSnapshot LoadSettingsSnapshot() => inner.LoadSettingsSnapshot();
        public void SaveSettingsSnapshot(AppSettingsSnapshot snapshot) => inner.SaveSettingsSnapshot(snapshot);
        public void Dispose() { }
    }

    private static void AssertHitsInsideDropContainer(Grid dropContainer, Point pointInContainer, string context)
    {
        var result = VisualTreeHelper.HitTest(dropContainer, pointInContainer);
        Assert.NotNull(result);
        DependencyObject? cur = result!.VisualHit;
        var inside = false;
        while (cur is not null)
        {
            if (ReferenceEquals(cur, dropContainer))
            {
                inside = true;
                break;
            }
            cur = VisualTreeHelper.GetParent(cur);
        }
        Assert.True(inside, $"HitTest at ({pointInContainer.X:F1},{pointInContainer.Y:F1}) escaped stationary CardDropContainer ({context}).");
    }

    private static void PumpWithDelay(Window window, int delayMs)
    {
        var deadline = Environment.TickCount64 + delayMs;
        while (Environment.TickCount64 < deadline)
        {
            WpfStaTestHost.PumpDispatcher(System.Windows.Threading.DispatcherPriority.Render);
            Thread.Sleep(15);
        }
        window.UpdateLayout();
        WpfStaTestHost.PumpDispatcher(System.Windows.Threading.DispatcherPriority.Background);
    }

    private static Color CompositeOver(Color fg, Color bg, double opacity)
    {
        var a = Math.Clamp((fg.A / 255.0) * opacity, 0.0, 1.0);
        static byte Blend(byte f, byte b, double alpha) => (byte)Math.Round((f * alpha) + (b * (1.0 - alpha)));
        return Color.FromRgb(Blend(fg.R, bg.R, a), Blend(fg.G, bg.G, a), Blend(fg.B, bg.B, a));
    }

    private static KeyEventArgs CreateKeyEventArgs(UIElement target, Key key)
    {
        var source = PresentationSource.FromVisual(target);
        return new KeyEventArgs(Keyboard.PrimaryDevice, source!, Environment.TickCount, key)
        {
            RoutedEvent = Keyboard.PreviewKeyDownEvent,
        };
    }

    private static MenuItem GetMenuItemByTag(ContextMenu menu, string tag) =>
        menu.Items.OfType<MenuItem>().Single(m => Equals(m.Tag, tag));

    private static FrameworkElement? FindVisualChildWithContextMenu(DependencyObject root)
    {
        if (root is FrameworkElement fe && fe.ContextMenu is not null)
        {
            return fe;
        }
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var found = FindVisualChildWithContextMenu(VisualTreeHelper.GetChild(root, i));
            if (found is not null) return found;
        }
        return null;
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
            if (child is T typed &&
                string.Equals(AutomationProperties.GetAutomationId(typed), automationId, StringComparison.Ordinal))
            {
                return typed;
            }
            var found = FindVisualChildByAutomationId<T>(child, automationId);
            if (found is not null) return found;
        }
        return null;
    }

    private static List<T> FindAllVisualChildrenByType<T>(DependencyObject root) where T : DependencyObject
    {
        var list = new List<T>();
        CollectVisualChildrenByType(root, list);
        return list;
    }

    private static void CollectVisualChildrenByType<T>(DependencyObject root, List<T> results) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T typed) results.Add(typed);
            CollectVisualChildrenByType(child, results);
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
            0.2126 * Linearize(c.R) + 0.7152 * Linearize(c.G) + 0.0722 * Linearize(c.B);

        var l1 = Luminance(fg);
        var l2 = Luminance(bg);
        var lighter = Math.Max(l1, l2);
        var darker = Math.Min(l1, l2);
        return (lighter + 0.05) / (darker + 0.05);
    }
}
