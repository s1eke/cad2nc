using System.Collections.Immutable;

namespace Cad2Nc.Application;

public enum InspectionKind { Automatic, Manual, Guidance }
public enum InspectionScope { Document, Generation }
public enum InspectionStatus { Pending, Passed, NeedsReview, Blocked, Confirmed, Information }

/// <summary>Read-only guidance and diagnostics.</summary>
public sealed record InspectionItem(string Id, string Title, string Summary, string Details,
    InspectionKind Kind, InspectionScope Scope, InspectionStatus Status,
    bool RequiresConfirmation, bool IsConfirmed, bool CanConfirm,
    string? RelatedField, ImmutableArray<string> ContourIds, string ActionLabel,
    long GenerationId, string? DocumentId)
{
    public string? GroupId => Kind is not (InspectionKind.Manual or InspectionKind.Guidance) ? null
        : Scope == InspectionScope.Document ? ParameterCatalog.ReviewDrawingGroup
        : Id.StartsWith("review.", StringComparison.Ordinal) ? Id
        : ParameterCatalog.GetInspectionGroupId(RelatedField);

    public string StatusText => Status switch
    {
        InspectionStatus.Passed => "已通过",
        InspectionStatus.NeedsReview => "请您核对",
        InspectionStatus.Blocked => "需要处理",
        InspectionStatus.Confirmed => "已核对",
        InspectionStatus.Information => "提示",
        _ => "暂无结果"
    };
}

public sealed partial class WorkbenchSession
{
    private long generationId;

    public int PendingInspectionCount => 0;

    public IReadOnlyList<InspectionItem> InspectionItems =>
        InspectionService.BuildItems(new InspectionContext(
            Document,
            NcDocument,
            FileName,
            Config,
            Contours,
            ValidationErrors,
            Diagnostics,
            taskDiagnostics,
            Plan,
            nc is not null,
            batchResult,
            batchResultCurrent,
            selectedBatchProgram,
            HasStalePlan,
            IsBusy,
            PlaybackError,
            generationId));

    public void SetInspectionConfirmed(string id, bool confirmed)
    { }

    /// <summary>Compatibility no-op; guidance no longer stores an acknowledgement.</summary>
    public void SetInspectionConfirmed(InspectionItem item, bool confirmed)
    { }
}
