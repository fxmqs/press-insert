using PressInsert.App.Infrastructure;
using PressInsert.Core.Contracts;

namespace PressInsert.App.ViewModels;

public sealed class LibraryTabViewModel : ObservableObject
{
    private string _displayName;
    private int _itemCount;
    private bool _isSelected;
    private bool _isSwapTarget;
    private bool _isDragOverTarget;
    private bool _isDropSuccessPulse;

    public LibraryTabViewModel(LibraryRecord record, string displayName, int itemCount)
    {
        Record = record;
        _displayName = displayName;
        _itemCount = itemCount;
    }

    public LibraryRecord Record { get; }

    public long Id => Record.Id;

    public bool IsClipboard => Record.LibraryType == LibraryType.Clipboard;

    public string AutomationId => IsClipboard ? "LibraryTab_Clipboard" : $"LibraryTab_{Id}";

    public string DisplayName
    {
        get => _displayName;
        set => SetProperty(ref _displayName, value);
    }

    public int ItemCount
    {
        get => _itemCount;
        set => SetProperty(ref _itemCount, value);
    }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    public bool IsSwapTarget
    {
        get => _isSwapTarget;
        set => SetProperty(ref _isSwapTarget, value);
    }

    public bool IsDragOverTarget
    {
        get => _isDragOverTarget;
        set => SetProperty(ref _isDragOverTarget, value);
    }

    public bool IsDropSuccessPulse
    {
        get => _isDropSuccessPulse;
        set => SetProperty(ref _isDropSuccessPulse, value);
    }
}
