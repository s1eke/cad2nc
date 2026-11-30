using System.Collections.Immutable;
using System.Collections.ObjectModel;
using Cad2Nc.Core;

namespace Cad2Nc.Application;

/// <summary>
/// Manages draft input validation errors, rejected numeric entries, and memoized session projections
/// (validation errors, sheet candidates, and machine-formatted NC code).
/// </summary>
public sealed class InputValidationTracker
{
    private static readonly string[] ManualOriginFields = ["ManualOriginX", "ManualOriginY"];

    private readonly Dictionary<string, string> inputErrors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, double> rejectedNumbers = new(StringComparer.Ordinal);

    private CadDocument? sheetCandidatesDocument;
    private IReadOnlyList<Contour> cachedSheetCandidates = Array.Empty<Contour>();

    private bool validationCacheValid;
    private IReadOnlyDictionary<string, string> cachedValidationErrors =
        new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(StringComparer.Ordinal));

    private bool ncCodeCacheValid;
    private string cachedNcCode = "";

    public IReadOnlyList<Contour> GetSheetCandidates(CadDocument? document)
    {
        if (document is null) return Array.Empty<Contour>();
        if (!ReferenceEquals(sheetCandidatesDocument, document))
        {
            cachedSheetCandidates = ToolpathPlanner.FindSheetCandidates(document);
            sheetCandidatesDocument = document;
        }
        return cachedSheetCandidates;
    }

    public IReadOnlyDictionary<string, string> GetValidationErrors(
        CadDocument? document,
        ConversionConfig config,
        WorkpieceSetup workpiece)
    {
        if (validationCacheValid)
            return cachedValidationErrors;

        var errors = new Dictionary<string, string>(config.GetValidationErrors(), StringComparer.Ordinal);
        if (document is not null)
        {
            var multipleSheets = GetSheetCandidates(document).Count > 1;
            if (!multipleSheets && config.OriginMode == OriginMode.Manual &&
                (workpiece.ManualOrigin is not { } point || !double.IsFinite(point.X) || !double.IsFinite(point.Y)))
            {
                errors[nameof(WorkpieceSetup.ManualOrigin)] = "请指定有限的 CAD 原点 X、Y 坐标";
            }

            if (config.OriginMode == OriginMode.SheetLowerLeft && !multipleSheets)
            {
                try { ToolpathPlanner.ResolveSheetContour(document, workpiece); }
                catch (Exception e) when (e is ArgumentException or ToolpathGenerationException)
                { errors[nameof(WorkpieceSetup.SheetContourId)] = e.Message; }
            }
        }

        foreach (var pair in inputErrors)
            errors[pair.Key] = pair.Value;

        cachedValidationErrors = new ReadOnlyDictionary<string, string>(errors);
        validationCacheValid = true;
        return cachedValidationErrors;
    }

    public string GetFormattedNcCode(
        NcDocument? ncDocument,
        BatchNcProgram? selectedBatchProgram,
        string? rawNc,
        ConversionConfig config)
    {
        if (ncCodeCacheValid)
            return cachedNcCode;

        cachedNcCode = ncDocument?.Code ?? (selectedBatchProgram is { } batch
            ? NcGenerator.FormatForMachine(batch.Code, config, windowsLineEndings: true)
            : rawNc is { } generated
                ? NcGenerator.FormatForMachine(generated, config, windowsLineEndings: true)
                : "");
        ncCodeCacheValid = true;
        return cachedNcCode;
    }

    public void InvalidateValidationCache() => validationCacheValid = false;

    public void InvalidateNcCodeCache() => ncCodeCacheValid = false;

    public void InvalidateDocumentCaches()
    {
        sheetCandidatesDocument = null;
        cachedSheetCandidates = Array.Empty<Contour>();
        validationCacheValid = false;
        ncCodeCacheValid = false;
    }

    public bool TryGetRejectedNumber(string field, out double value) =>
        rejectedNumbers.TryGetValue(field, out value);

    public bool HasManualOriginDraftErrors =>
        inputErrors.ContainsKey("ManualOriginX") || inputErrors.ContainsKey("ManualOriginY") ||
        rejectedNumbers.ContainsKey("ManualOriginX") || rejectedNumbers.ContainsKey("ManualOriginY");

    public void ClearManualOriginDrafts()
    {
        foreach (var key in ManualOriginFields)
        {
            inputErrors.Remove(key);
            rejectedNumbers.Remove(key);
        }
        validationCacheValid = false;
    }

    public bool SetInputError(string field, string? error, double? rejectedValue = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(field);
        bool errorChanged;
        if (error is null)
            errorChanged = inputErrors.Remove(field);
        else
        {
            errorChanged = inputErrors.GetValueOrDefault(field) != error;
            inputErrors[field] = error;
        }

        bool numberChanged;
        if (error is not null && rejectedValue is { } number)
        {
            numberChanged = !rejectedNumbers.TryGetValue(field, out var previous) || !previous.Equals(number);
            rejectedNumbers[field] = number;
        }
        else
        {
            numberChanged = rejectedNumbers.Remove(field);
        }

        if (errorChanged || numberChanged)
            validationCacheValid = false;

        return errorChanged || numberChanged;
    }

    public bool UpdateManualOriginCoordinate(string field, double value, ref WorkpieceSetup workpiece)
    {
        if (field is not ("ManualOriginX" or "ManualOriginY"))
            throw new ArgumentException("手动原点字段无效", nameof(field));

        if (!double.IsFinite(value))
            return SetInputError(field, "请输入有限的 CAD 原点坐标", value);

        rejectedNumbers[field] = value;
        double Read(string key, double? saved) =>
            rejectedNumbers.TryGetValue(key, out var pending) ? pending : saved ?? double.NaN;

        var x = Read("ManualOriginX", workpiece.ManualOrigin?.X);
        var y = Read("ManualOriginY", workpiece.ManualOrigin?.Y);
        if (double.IsFinite(x) && double.IsFinite(y))
        {
            workpiece = workpiece with { ManualOrigin = new(x, y) };
            ClearManualOriginDrafts();
        }
        else
        {
            inputErrors[field] = "请同时填写原点 X、Y";
            var other = field == "ManualOriginX" ? "ManualOriginY" : "ManualOriginX";
            inputErrors[other] = "请输入有限的 CAD 原点坐标";
            validationCacheValid = false;
        }

        return true;
    }

    public void ClearAll()
    {
        inputErrors.Clear();
        rejectedNumbers.Clear();
        validationCacheValid = false;
    }

    public void Restore(
        ImmutableDictionary<string, string> errors,
        ImmutableDictionary<string, double> rejected)
    {
        inputErrors.Clear();
        rejectedNumbers.Clear();
        foreach (var error in errors) inputErrors[error.Key] = error.Value;
        foreach (var item in rejected) rejectedNumbers[item.Key] = item.Value;
        validationCacheValid = false;
    }

    public ImmutableDictionary<string, string> SnapshotErrors() =>
        inputErrors.ToImmutableDictionary(StringComparer.Ordinal);

    public ImmutableDictionary<string, double> SnapshotRejectedNumbers() =>
        rejectedNumbers.ToImmutableDictionary(StringComparer.Ordinal);

    public static bool HasReusableConfigurationErrors(
        ConversionConfig config,
        IReadOnlyDictionary<string, string> validationErrors) =>
        config.GetValidationErrors().Count > 0 ||
        validationErrors.Keys.Any(key => !ParameterCatalog.IsTaskLocalField(key));
}
