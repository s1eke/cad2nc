using Cad2Nc.Application;
using Cad2Nc.Application.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Globalization.NumberFormatting;

namespace Cad2Nc.App.Services;

/// <summary>
/// Shared helper connecting WinUI 3 <see cref="NumberBox"/> editors cleanly to <see cref="WorkbenchViewModel"/>
/// without duplicating state dictionaries across Simple Mode and Advanced Mode.
/// </summary>
internal static class ParameterNumberBoxHelper
{
    public static DecimalFormatter CreateTenthsFormatter() => new()
    {
        IntegerDigits = 1,
        FractionDigits = 1,
        IsGrouped = false,
        IsDecimalPointAlwaysDisplayed = true,
        NumberRounder = new IncrementNumberRounder
        {
            Increment = 0.1,
            RoundingAlgorithm = RoundingAlgorithm.RoundHalfAwayFromZero
        }
    };

    public static void SyncFromViewModel(NumberBox box, WorkbenchViewModel vm, ref bool syncing)
    {
        if (box.Tag is not string field) return;
        var target = vm.GetParameterNumber(field);
        var error = vm.GetFieldError(field);
        box.Description = error;
        ToolTipService.SetToolTip(box, error);
        if (!vm.HasPendingDraft(field) && !box.Value.Equals(target))
        {
            var prev = syncing;
            syncing = true;
            try { box.Value = target; }
            finally { syncing = prev; }
        }
    }

    public static void CommitNumberChanged(NumberBox box, double newValue, WorkbenchViewModel vm, ref bool syncing)
    {
        if (syncing || box.Tag is not string field || !box.IsEnabled) return;
        vm.CommitParameterNumber(field, newValue);
        var normalized = vm.GetParameterNumber(field);
        if (!box.Value.Equals(normalized) && double.IsFinite(normalized))
        {
            var prev = syncing;
            syncing = true;
            try { box.Value = normalized; }
            finally { syncing = prev; }
        }
    }

    public static void CommitFromText(NumberBox box, WorkbenchViewModel vm, ref bool syncing)
    {
        if (syncing || box.Tag is not string field || !box.IsEnabled) return;
        if (vm.TryCommitParameterText(field, box.Text))
        {
            var normalized = vm.GetParameterNumber(field);
            if (!box.Value.Equals(normalized) && double.IsFinite(normalized))
            {
                var prev = syncing;
                syncing = true;
                try { box.Value = normalized; }
                finally { syncing = prev; }
            }
        }
    }
}
