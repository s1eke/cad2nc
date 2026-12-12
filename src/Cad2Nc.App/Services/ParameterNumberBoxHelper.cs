using Cad2Nc.Application;
using Cad2Nc.Application.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Globalization.NumberFormatting;

namespace Cad2Nc.App.Services;

/// <summary>
/// Shared helper connecting WinUI 3 <see cref="NumberBox"/> editors cleanly to <see cref="WorkbenchViewModel"/>
/// without duplicating state dictionaries across Simple Mode and Advanced Mode.
/// </summary>
internal static class ParameterNumberBoxHelper
{
    // NumberBox may validate before LostFocus. Its parser must enforce the same
    // grammar as paste, keyboard commands and explicit commits.
    private sealed class ParameterFormatter(bool tenths) : INumberFormatter2, INumberParser
    {
        public string FormatDouble(double value) => value.ToString(tenths ? "0.0" : "G", System.Globalization.CultureInfo.CurrentCulture);
        public string FormatInt(long value) => value.ToString(System.Globalization.CultureInfo.CurrentCulture);
        public string FormatUInt(ulong value) => value.ToString(System.Globalization.CultureInfo.CurrentCulture);
        public double? ParseDouble(string text)
        {
            var number = NumberInputNormalizer.ParseText(text);
            return double.IsFinite(number) ? number : null;
        }
        public long? ParseInt(string text) => long.TryParse(text, out var n) ? n : null;
        public ulong? ParseUInt(string text) => ulong.TryParse(text, out var n) ? n : null;
    }

    public static void Configure(IEnumerable<NumberBox> boxes, Action<NumberBox> commit)
    {
        foreach (var box in boxes)
        {
            box.NumberFormatter = new ParameterFormatter(box.Tag is "LeaveSkin");
            box.LosingFocus += (_, e) =>
            {
                // Capture uncommitted text before NumberBox validates or restores its last value.
                for (var next = e.NewFocusedElement as DependencyObject; next is not null; next = VisualTreeHelper.GetParent(next))
                    if (ReferenceEquals(next, box)) return;
                commit(box);
            };
            box.PreviewKeyDown += (_, e) =>
            {
                if (e.Key == Windows.System.VirtualKey.Enter) commit(box);
            };
        }
    }

    // NumberBox.Text can retain the last committed value when validation is disabled.
    // Read the visible template editor before a shortcut, pointer click, or focus change.
    private static TextBox? FindEditor(DependencyObject root)
    {
        if (root is TextBox text) return text;
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
            if (FindEditor(VisualTreeHelper.GetChild(root, i)) is { } editor) return editor;
        return null;
    }

    public static bool IsEditing(NumberBox box) =>
        box.FocusState != FocusState.Unfocused || FindEditor(box) is { FocusState: not FocusState.Unfocused };

    public static void SyncFromViewModel(NumberBox box, WorkbenchViewModel vm, ref bool syncing)
    {
        if (box.Tag is not string field) return;
        var target = vm.GetParameterNumber(field);
        var error = vm.GetFieldError(field);
        box.Description = error;
        ToolTipService.SetToolTip(box, error);
        if (vm.HasPendingDraft(field))
        {
            var draft = vm.FormatParameterText(field);
            if (!IsEditing(box) && (FindEditor(box)?.Text ?? box.Text) != draft)
                box.Text = draft;
        }
        else if (!box.Value.Equals(target))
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
        if (vm.TryCommitParameterText(field, FindEditor(box)?.Text ?? box.Text))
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
