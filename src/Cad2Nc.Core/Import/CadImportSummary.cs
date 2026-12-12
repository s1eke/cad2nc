using System.Collections.Immutable;

namespace Cad2Nc.Core;

/// <summary>What was actually read. Kept separate from the geometry and task fingerprint.</summary>
public sealed record CadImportSummary(
    string Policy,
    int SourceUnitCode,
    string SourceUnits,
    double MillimetresPerUnit,
    double SheetSizeToleranceMm,
    ImmutableArray<SheetMatch> Sheets,
    ImmutableSortedDictionary<string, int> DiagnosticCounts);

public sealed record SheetMatch(string Id, string Reason);
