using CommunityToolkit.Mvvm.ComponentModel;

namespace Cad2Nc.Application.ViewModels;

/// <summary>Explicit UI interaction scopes replacing scattered boolean flags in the shell.</summary>
public enum UiInteractionScope
{
    Idle = 0,
    ModalDialog = 1,
    FilePicker = 2,
    FileWrite = 3,
    Printing = 4,
    SettingsAction = 5,
    FileOpen = 6,
    ConfirmingDiscard = 7,
    Closing = 8
}

/// <summary>
/// Single explicit interaction state machine governing modal dialogs, pickers, file I/O,
/// printing, settings actions, window closing, and session busy synchronization.
/// </summary>
public sealed class UiInteractionGate : ObservableObject
{
    private readonly int[] scopeCounts = new int[9];
    private bool isSessionBusy;
    private bool isClosingApproved;

    public bool IsSessionBusy
    {
        get => isSessionBusy;
        set
        {
            if (SetProperty(ref isSessionBusy, value))
                NotifyDerivedProperties();
        }
    }

    public bool IsClosingApproved => isClosingApproved;

    public bool IsModalDialogOpen => scopeCounts[(int)UiInteractionScope.ModalDialog] > 0;
    public bool IsFilePickerOpen => scopeCounts[(int)UiInteractionScope.FilePicker] > 0;
    public bool IsFileWriteActive => scopeCounts[(int)UiInteractionScope.FileWrite] > 0;
    public bool IsPrinting => scopeCounts[(int)UiInteractionScope.Printing] > 0;
    public bool IsSettingsActionActive => scopeCounts[(int)UiInteractionScope.SettingsAction] > 0;
    public bool IsFileOpenActive => scopeCounts[(int)UiInteractionScope.FileOpen] > 0;
    public bool IsConfirmingDiscard => scopeCounts[(int)UiInteractionScope.ConfirmingDiscard] > 0;
    public bool IsClosing => scopeCounts[(int)UiInteractionScope.Closing] > 0;

    public UiInteractionScope CurrentScope
    {
        get
        {
            if (IsClosing) return UiInteractionScope.Closing;
            if (IsModalDialogOpen) return UiInteractionScope.ModalDialog;
            if (IsFilePickerOpen) return UiInteractionScope.FilePicker;
            if (IsPrinting) return UiInteractionScope.Printing;
            if (IsFileWriteActive) return UiInteractionScope.FileWrite;
            if (IsConfirmingDiscard) return UiInteractionScope.ConfirmingDiscard;
            if (IsFileOpenActive) return UiInteractionScope.FileOpen;
            if (IsSettingsActionActive) return UiInteractionScope.SettingsAction;
            return UiInteractionScope.Idle;
        }
    }

    public bool IsIdle => CurrentScope == UiInteractionScope.Idle && !IsSessionBusy && !IsClosingApproved;

    public bool IsEditingBlocked =>
        IsClosingApproved || IsClosing || IsModalDialogOpen || IsFilePickerOpen ||
        IsFileWriteActive || IsPrinting || IsSettingsActionActive || IsFileOpenActive || IsSessionBusy;

    public bool IsConfigurationBlocked => IsEditingBlocked;

    public bool IsConfigurationBlockedIgnoringSettings =>
        IsClosingApproved || IsClosing || IsModalDialogOpen || IsFilePickerOpen ||
        IsFileWriteActive || IsPrinting || IsFileOpenActive || IsSessionBusy;

    public bool CanOpenFile =>
        !IsClosingApproved && !IsClosing && !IsModalDialogOpen && !IsFilePickerOpen &&
        !IsFileWriteActive && !IsPrinting && !IsSettingsActionActive && !IsFileOpenActive && !IsSessionBusy;

    public bool CanStartFileWrite =>
        !IsClosingApproved && !IsFileWriteActive && !IsModalDialogOpen && !IsFilePickerOpen &&
        !IsPrinting && !IsSettingsActionActive && !IsSessionBusy &&
        (!IsFileOpenActive || IsConfirmingDiscard) &&
        (!IsClosing || IsConfirmingDiscard);

    public bool CanPrint => !IsEditingBlocked;

    public bool CanCloseWindow =>
        !IsClosing && !IsModalDialogOpen && !IsFilePickerOpen && !IsFileWriteActive && !IsPrinting;

    public bool IsScopeActive(UiInteractionScope scope) =>
        scope == UiInteractionScope.Idle ? CurrentScope == UiInteractionScope.Idle : scopeCounts[(int)scope] > 0;

    public bool CanEnter(UiInteractionScope scope)
    {
        if (scope == UiInteractionScope.Idle) return false;
        if (IsClosingApproved) return false;

        return scope switch
        {
            UiInteractionScope.ModalDialog => !IsModalDialogOpen,
            UiInteractionScope.FilePicker => !IsFilePickerOpen && !IsModalDialogOpen,
            UiInteractionScope.FileWrite => CanStartFileWrite,
            UiInteractionScope.Printing => CanPrint,
            UiInteractionScope.SettingsAction => !IsEditingBlocked,
            UiInteractionScope.FileOpen => CanOpenFile,
            UiInteractionScope.ConfirmingDiscard => !IsConfirmingDiscard && (IsFileOpenActive || IsClosing),
            UiInteractionScope.Closing => CanCloseWindow,
            _ => false
        };
    }

    public IDisposable? TryEnter(UiInteractionScope scope)
    {
        if (!CanEnter(scope)) return null;
        scopeCounts[(int)scope]++;
        NotifyAll();
        return new ScopeLease(this, scope);
    }

    public void ApproveClosing()
    {
        if (isClosingApproved) return;
        isClosingApproved = true;
        NotifyAll();
    }

    private void Exit(UiInteractionScope scope)
    {
        var index = (int)scope;
        if (scopeCounts[index] <= 0) return;
        scopeCounts[index]--;
        NotifyAll();
    }

    private void NotifyAll()
    {
        OnPropertyChanged(nameof(CurrentScope));
        OnPropertyChanged(nameof(IsClosingApproved));
        OnPropertyChanged(nameof(IsModalDialogOpen));
        OnPropertyChanged(nameof(IsFilePickerOpen));
        OnPropertyChanged(nameof(IsFileWriteActive));
        OnPropertyChanged(nameof(IsPrinting));
        OnPropertyChanged(nameof(IsSettingsActionActive));
        OnPropertyChanged(nameof(IsFileOpenActive));
        OnPropertyChanged(nameof(IsConfirmingDiscard));
        OnPropertyChanged(nameof(IsClosing));
        NotifyDerivedProperties();
    }

    private void NotifyDerivedProperties()
    {
        OnPropertyChanged(nameof(IsIdle));
        OnPropertyChanged(nameof(IsEditingBlocked));
        OnPropertyChanged(nameof(IsConfigurationBlocked));
        OnPropertyChanged(nameof(IsConfigurationBlockedIgnoringSettings));
        OnPropertyChanged(nameof(CanOpenFile));
        OnPropertyChanged(nameof(CanStartFileWrite));
        OnPropertyChanged(nameof(CanPrint));
        OnPropertyChanged(nameof(CanCloseWindow));
    }

    private sealed class ScopeLease(UiInteractionGate gate, UiInteractionScope scope) : IDisposable
    {
        private int disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
                gate.Exit(scope);
        }
    }
}
