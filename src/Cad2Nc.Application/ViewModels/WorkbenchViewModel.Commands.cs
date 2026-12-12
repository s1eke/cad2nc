using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using Cad2Nc.Core;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Cad2Nc.Application.ViewModels;

public sealed partial class WorkbenchViewModel
{
    [RelayCommand]
    private void DismissNotice() => CurrentNotice = null;

    // Navigation & layout commands
    [RelayCommand]
    private void Navigate(AppPage page)
    {
        ActivePage = page;
    }

    [RelayCommand(CanExecute = nameof(CanToggleMode))]
    private void ToggleMode() => SetAdvancedMode(!IsAdvancedMode);

    [RelayCommand(CanExecute = nameof(CanToggleMode))]
    private void SetAdvancedMode(bool advanced)
    {
        if (Gate.IsConfigurationBlocked) return;
        var changed = Store.AdvancedMode != advanced;
        Store.AdvancedMode = advanced;
        if (changed)
            TryPersistStore("模式偏好未保存");
        NarrowActivePanel = null;
        OnPropertyChanged(nameof(IsAdvancedMode));
        OnPropertyChanged(nameof(IsSimpleMode));
        OnPropertyChanged(nameof(WorkModeIndex));
        OnPropertyChanged(nameof(ModeSwitchLabel));
        OnPropertyChanged(nameof(ModeIndicatorText));
        OnPropertyChanged(nameof(OpenFileLabel));
        NotifyAllCommandsCanExecuteChanged();
    }

    private bool CanToggleMode() => !Gate.IsConfigurationBlocked;

    [RelayCommand]
    private void ToggleResultsDrawer()
    {
        if (IsResultsDrawerOpen)
        {
            CloseResultsDrawer();
        }
        else
        {
            IsResultsDrawerOpen = true;
            if (Session.IsNcDocument || Session.NcLines.Count > 0)
                ActiveResultRoute = WorkbenchResultRoute.Code;
            else
                ActiveResultRoute = UiState.ResultRoute;
        }
    }

    [RelayCommand]
    private void OpenResultsRoute(WorkbenchResultRoute route)
    {
        IsResultsDrawerOpen = true;
        ActiveResultRoute = route;
        ActivePage = AppPage.Workbench;
    }

    [RelayCommand]
    private void CloseResultsDrawer()
    {
        IsResultsDrawerOpen = false;
        IsResultsExpanded = false;
        if (NarrowActivePanel == "results") NarrowActivePanel = null;
    }

    // Undo / Redo commands
    private bool CanExecuteUndo() => Session.CanUndo && !Gate.IsConfigurationBlocked;
    private bool CanExecuteRedo() => Session.CanRedo && !Gate.IsConfigurationBlocked;

    [RelayCommand(CanExecute = nameof(CanExecuteUndo))]
    private void Undo()
    {
        ClearPendingDrafts();
        Session.Undo();
    }

    [RelayCommand(CanExecute = nameof(CanExecuteRedo))]
    private void Redo()
    {
        ClearPendingDrafts();
        Session.Redo();
    }

    // Contour selection & action commands
    private bool CanModifySelectedContours() => CanEditContours && SelectedContourIds.Count > 0;
    private bool CanModifyVisibleContours() => CanEditContours && FilteredContours.Count > 0;

    [RelayCommand(CanExecute = nameof(CanModifyVisibleContours))]
    private void IncludeVisibleContours() =>
        Session.SetIncluded(FilteredContours.Select(c => c.Id).ToArray(), true);

    [RelayCommand(CanExecute = nameof(CanModifyVisibleContours))]
    private void ExcludeVisibleContours() =>
        Session.SetIncluded(FilteredContours.Select(c => c.Id).ToArray(), false);

    [RelayCommand(CanExecute = nameof(CanModifyVisibleContours))]
    private void IncludeVisiblePartsOnly() =>
        Session.IncludePartsOnly(FilteredContours.Select(c => c.Id));

    [RelayCommand]
    private void ClearContourFilters()
    {
        resettingFilters = true;
        try
        {
            ContourSearchText = "";
            SelectedLayerFilter = AllLayersLabel;
            ShowToolpathOrder = false;
        }
        finally { resettingFilters = false; }
        ApplyContourFilter();
    }

    [RelayCommand(CanExecute = nameof(CanModifySelectedContours))]
    private void IncludeSelectedContours()
    {
        Session.SetIncluded(SelectedContourIds.ToArray(), true);
    }

    [RelayCommand(CanExecute = nameof(CanModifySelectedContours))]
    private void ExcludeSelectedContours()
    {
        Session.SetIncluded(SelectedContourIds.ToArray(), false);
    }

    [RelayCommand(CanExecute = nameof(CanModifySelectedContours))]
    private void ToggleIncludeSelectedContours()
    {
        var rows = ContourList.SelectedRows;
        if (rows.Length == 0) return;
        var target = !rows.All(c => c.IsIncluded);
        Session.SetIncluded(rows.Select(c => c.Id), target);
    }

    [RelayCommand(CanExecute = nameof(CanModifySelectedContours))]
    private void SetSelectedCutSide(CutSide side)
    {
        Session.SetCutSide(SelectedContourIds.ToArray(), side);
    }

    [RelayCommand(CanExecute = nameof(CanEditContours))]
    private void SelectAllContours()
    {
        SetSelectedContours(FilteredContours.Select(c => c.Id));
    }

    [RelayCommand]
    private void ClearContourSelection()
    {
        SetSelectedContours(Array.Empty<string>());
    }

    // Machine profile & preset commands (guaranteed clean draft reset)
    private bool CanSwitchMachineOrApplyPreset() => !Gate.IsConfigurationBlocked && !Session.IsNcDocument;

    [RelayCommand(CanExecute = nameof(CanSwitchMachineOrApplyPreset))]
    private void SwitchMachineProfile(MachineProfile profile)
    {
        if (profile == Session.Config.Machine.Profile && !Parameters.HasDrafts && Session.ValidationErrors.Count == 0)
            return;
        var profileConfig = ConfigurationDefaults.ForProfile(profile);
        ApplyNamedConfiguration(new ParameterPreset(ConfigurationDefaults.Name(profile), profileConfig));
        ShowNotice("机床内置参数已应用", "当前任务需重新生成刀路；可使用撤销恢复之前的参数。", NoticeSeverity.Success);
    }

    [RelayCommand(CanExecute = nameof(CanSwitchMachineOrApplyPreset))]
    private void ApplyPreset(ParameterPreset? preset)
    {
        if (preset is null) return;
        ApplyNamedConfiguration(preset);
    }

    [RelayCommand(CanExecute = nameof(CanSwitchMachineOrApplyPreset))]
    private void RestoreDefaults()
    {
        var profile = Session.Config.Machine.Profile;
        var defaults = ConfigurationDefaults.ForProfile(profile);
        ApplyNamedConfiguration(new ParameterPreset(ConfigurationDefaults.Name(profile), defaults));
        ShowNotice("已恢复内置默认参数", "当前任务需重新生成刀路；可使用撤销恢复之前的参数。", NoticeSeverity.Success);
    }

    private void ApplyNamedConfiguration(ParameterPreset preset)
    {
        ClearPendingDrafts();
        configurationBaseline = preset.Config;
        ConfigurationName = preset.Name;
        FollowToolOffset = preset.Config.Tool.ToolNumber == preset.Config.Tool.LengthOffset;
        Session.ApplyPreset(preset.Config);
        OnPropertyChanged(nameof(IsConfigurationCustomized));
        OnPropertyChanged(nameof(MachineConfigurationSummary));
    }

    // Generation & batch selection commands
    private bool CanExecuteGenerate() => Session.CanGenerate && !Gate.IsConfigurationBlocked;

    [RelayCommand(CanExecute = nameof(CanExecuteGenerate))]
    private async Task GenerateAsync()
    {
        try
        {
            await Session.GenerateAsync();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception error)
        {
            ShowNotice("生成失败", error.Message, NoticeSeverity.Error);
        }
    }

    private bool CanExecuteCancel() => Session.IsBusy;

    [RelayCommand(CanExecute = nameof(CanExecuteCancel))]
    private void CancelOperation() => Session.Cancel();

    [RelayCommand]
    private void SelectBatchProgram(string? sheetContourId)
    {
        if (!Session.IsBatchMode) return;
        Session.SelectBatchProgram(sheetContourId);
    }

    // Playback commands
    private bool CanExecutePlayback() => Session.CanPlay;

    [RelayCommand(CanExecute = nameof(CanExecutePlayback))]
    private void TogglePlayback()
    {
        if (Playback.IsPlaying) Playback.Pause();
        else Playback.Play();
    }

    [RelayCommand(CanExecute = nameof(CanExecutePlayback))]
    private void ResetPlayback() => Playback.Reset();

    [RelayCommand]
    private void SetPlaybackSpeed(double speed)
    {
        if (double.IsFinite(speed) && speed is >= 0.25 and <= 10)
            Playback.SetSpeed(speed);
    }

    // Settings commands
    [RelayCommand(CanExecute = nameof(CanSaveStartupConfig))]
    private void SaveStartupConfig()
    {
        try
        {
            Store.SaveStartupConfig(Session.Config);
            OnPropertyChanged(nameof(StartupConfigSummary));
            ShowNotice("启动默认已保存", "后续新建会话将使用当前加工参数。", NoticeSeverity.Success);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ShowNotice("启动默认未保存", error.Message, NoticeSeverity.Error);
        }
    }

    [RelayCommand(CanExecute = nameof(CanToggleMode))]
    private void UpdateTaskDirectory(string? directory)
    {
        try
        {
            Store.UpdateTaskDirectory(directory);
            OnPropertyChanged(nameof(TaskDirectory));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ShowNotice("任务目录未保存", error.Message, NoticeSeverity.Error);
        }
    }

    [RelayCommand(CanExecute = nameof(CanToggleMode))]
    private void UpdateNcDirectory(string? directory)
    {
        try
        {
            Store.UpdateNcDirectory(directory);
            OnPropertyChanged(nameof(NcDirectory));
            OnPropertyChanged(nameof(OutputPathText));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ShowNotice("NC 目录未保存", error.Message, NoticeSeverity.Error);
        }
    }
}
