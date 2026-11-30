using Cad2Nc.Application.ViewModels;

namespace Cad2Nc.Tests.ViewModels;

public sealed class UiInteractionGateTests
{
    [Fact]
    public void InitialStateIsIdleAndAllowsAllTopLevelInteractions()
    {
        var gate = new UiInteractionGate();

        Assert.Equal(UiInteractionScope.Idle, gate.CurrentScope);
        Assert.True(gate.IsIdle);
        Assert.False(gate.IsEditingBlocked);
        Assert.False(gate.IsConfigurationBlocked);
        Assert.True(gate.CanOpenFile);
        Assert.True(gate.CanStartFileWrite);
        Assert.True(gate.CanPrint);
        Assert.True(gate.CanCloseWindow);
        Assert.Null(gate.TryEnter(UiInteractionScope.Idle));
    }

    [Theory]
    [InlineData(UiInteractionScope.ModalDialog)]
    [InlineData(UiInteractionScope.FilePicker)]
    [InlineData(UiInteractionScope.FileWrite)]
    [InlineData(UiInteractionScope.Printing)]
    [InlineData(UiInteractionScope.SettingsAction)]
    [InlineData(UiInteractionScope.FileOpen)]
    [InlineData(UiInteractionScope.Closing)]
    public void EnteringScopeBlocksEditingAndDisposingRestoresIdle(UiInteractionScope scope)
    {
        var gate = new UiInteractionGate();
        var notifications = new List<string?>();
        gate.PropertyChanged += (_, args) => notifications.Add(args.PropertyName);

        using (var lease = gate.TryEnter(scope))
        {
            Assert.NotNull(lease);
            Assert.Equal(scope, gate.CurrentScope);
            Assert.True(gate.IsScopeActive(scope));
            Assert.False(gate.IsIdle);
            Assert.True(gate.IsEditingBlocked);
            Assert.True(gate.IsConfigurationBlocked);
            Assert.False(gate.CanOpenFile);
            Assert.False(gate.CanPrint);

            // Duplicate entry of the same scope is rejected.
            Assert.Null(gate.TryEnter(scope));

            // Double dispose must be safe and idempotent.
            lease.Dispose();
        }

        Assert.Equal(UiInteractionScope.Idle, gate.CurrentScope);
        Assert.True(gate.IsIdle);
        Assert.False(gate.IsEditingBlocked);
        Assert.True(gate.CanOpenFile);
        Assert.Contains(nameof(UiInteractionGate.IsEditingBlocked), notifications);
        Assert.Contains(nameof(UiInteractionGate.CurrentScope), notifications);
    }

    [Fact]
    public void FileWriteAllowsNestedPickerAndModalDialogWithoutAllowingConcurrentWrite()
    {
        var gate = new UiInteractionGate();

        using var writeLease = gate.TryEnter(UiInteractionScope.FileWrite);
        Assert.NotNull(writeLease);
        Assert.False(gate.CanCloseWindow);
        Assert.Null(gate.TryEnter(UiInteractionScope.FileWrite));

        using (var pickerLease = gate.TryEnter(UiInteractionScope.FilePicker))
        {
            Assert.NotNull(pickerLease);
            Assert.Equal(UiInteractionScope.FilePicker, gate.CurrentScope);
            Assert.Null(gate.TryEnter(UiInteractionScope.FilePicker));
        }

        Assert.Equal(UiInteractionScope.FileWrite, gate.CurrentScope);

        using (var dialogLease = gate.TryEnter(UiInteractionScope.ModalDialog))
        {
            Assert.NotNull(dialogLease);
            Assert.Equal(UiInteractionScope.ModalDialog, gate.CurrentScope);
            // FilePicker cannot open while ModalDialog is open.
            Assert.Null(gate.TryEnter(UiInteractionScope.FilePicker));
        }

        Assert.Equal(UiInteractionScope.FileWrite, gate.CurrentScope);
    }

    [Fact]
    public void ConfirmingDiscardAllowsNestedSaveInsideFileOpenAndClosingOnly()
    {
        var gate = new UiInteractionGate();
        // Cannot enter ConfirmingDiscard outside FileOpen or Closing.
        Assert.Null(gate.TryEnter(UiInteractionScope.ConfirmingDiscard));

        using (var openLease = gate.TryEnter(UiInteractionScope.FileOpen))
        {
            Assert.NotNull(openLease);
            Assert.False(gate.CanStartFileWrite);

            using var discardLease = gate.TryEnter(UiInteractionScope.ConfirmingDiscard);
            Assert.NotNull(discardLease);
            Assert.True(gate.CanStartFileWrite);

            using var writeLease = gate.TryEnter(UiInteractionScope.FileWrite);
            Assert.NotNull(writeLease);
        }

        Assert.True(gate.IsIdle);

        using (var closingLease = gate.TryEnter(UiInteractionScope.Closing))
        {
            Assert.NotNull(closingLease);
            Assert.False(gate.CanStartFileWrite);
            using var discardLease = gate.TryEnter(UiInteractionScope.ConfirmingDiscard);
            Assert.NotNull(discardLease);
            Assert.True(gate.CanStartFileWrite);
            using var writeLease = gate.TryEnter(UiInteractionScope.FileWrite);
            Assert.NotNull(writeLease);
        }

        Assert.True(gate.IsIdle);
    }

    [Fact]
    public void SettingsActionAllowsConfigurationIgnoringSettingsFlagOnly()
    {
        var gate = new UiInteractionGate();
        using var settingsLease = gate.TryEnter(UiInteractionScope.SettingsAction);
        Assert.NotNull(settingsLease);
        Assert.True(gate.IsConfigurationBlocked);
        Assert.False(gate.IsConfigurationBlockedIgnoringSettings);
    }

    [Fact]
    public void SessionBusyAndClosingApprovalGateAllMutations()
    {
        var gate = new UiInteractionGate();
        gate.IsSessionBusy = true;

        Assert.False(gate.IsIdle);
        Assert.True(gate.IsEditingBlocked);
        Assert.False(gate.CanOpenFile);
        Assert.False(gate.CanStartFileWrite);
        Assert.True(gate.CanCloseWindow);

        gate.IsSessionBusy = false;
        Assert.True(gate.IsIdle);

        gate.ApproveClosing();
        Assert.True(gate.IsClosingApproved);
        Assert.False(gate.IsIdle);
        Assert.True(gate.IsEditingBlocked);
        Assert.Null(gate.TryEnter(UiInteractionScope.ModalDialog));
        Assert.Null(gate.TryEnter(UiInteractionScope.FileOpen));
        Assert.Null(gate.TryEnter(UiInteractionScope.FileWrite));
    }
}
