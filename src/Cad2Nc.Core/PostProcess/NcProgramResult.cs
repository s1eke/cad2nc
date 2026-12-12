using System.Collections.Immutable;

namespace Cad2Nc.Core;

/// <summary>
/// A validated result for one board. Motion indices are common to both texts.
/// Playback always indexes the annotated preview. MachineLineIndices indexes the export.
/// </summary>
public sealed class NcProgramResult
{
    public ToolpathPlan Plan { get; }
    public string Code { get; }
    public string MachineCode { get; }
    public NcSourceLines Lines { get; }
    public NcPlaybackProgram Playback { get; }
    public ImmutableArray<int> MachineLineIndices { get; }
    public string Fingerprint => Plan.Fingerprint;
    public long Revision => Plan.Revision;

    internal NcProgramResult(ToolpathPlan plan, GeneratedNcProgram emitted, CancellationToken token)
    {
        Plan = plan;
        Code = emitted.Code;
        MachineCode = emitted.MachineCode;
        token.ThrowIfCancellationRequested();
        NcGenerator.StrictAscii.GetByteCount(MachineCode);
        Lines = new NcSourceLines(Code, true, NcPlaybackLimits.MaxGeneratedLines, token);
        Playback = NcPlaybackParser.ParseGenerated(Lines, plan.Config, token);

        var controller = emitted.Playback;
        if (Playback.InitialPosition != controller.InitialPosition ||
            Playback.WorkCoordinateSystem != controller.WorkCoordinateSystem ||
            Playback.Motions.Length != controller.Motions.Length)
            throw new InvalidDataException("预览和机床程序的初始位置、坐标系或运动数量不一致。");

        // Check every exported block against the strictly parsed preview, including
        // non-motion commands. LNC strips only complete comment lines and uses CRLF.
        var lnc = plan.Config.Machine.Profile == MachineProfile.LncRouter;
        ReadOnlySpan<char> remaining = MachineCode;
        var lineEnding = lnc ? "\r\n" : "\n";
        var exportLine = 0;
        var mapping = ImmutableArray.CreateBuilder<int>(controller.Motions.Length);
        for (var previewLine = 0; previewLine < Lines.Count; previewLine++)
        {
            token.ThrowIfCancellationRequested();
            var block = Lines.GetSpan(previewLine);
            if (block.IsEmpty && previewLine == Lines.Count - 1) break;
            if (lnc && block.StartsWith("(", StringComparison.Ordinal) && block.EndsWith(")", StringComparison.Ordinal)) continue;
            if (!remaining.StartsWith(block, StringComparison.Ordinal) ||
                !remaining[block.Length..].StartsWith(lineEnding, StringComparison.Ordinal))
                throw new InvalidDataException($"机床代码与预览第 {previewLine + 1} 行不一致。");
            remaining = remaining[(block.Length + lineEnding.Length)..];

            if (mapping.Count < Playback.Motions.Length && Playback.Motions[mapping.Count].LineIndex == previewLine)
            {
                var preview = Playback.Motions[mapping.Count];
                var actual = controller.Motions[mapping.Count];
                if (actual.LineIndex != exportLine || preview.Start != actual.Start || preview.End != actual.End ||
                    preview.Kind != actual.Kind || preview.FeedRate != actual.FeedRate || preview.Arc != actual.Arc ||
                    preview.PathNumber != actual.PathNumber || preview.PassNumber != actual.PassNumber ||
                    preview.PassCount != actual.PassCount || preview.OperationNumber != actual.OperationNumber)
                    throw new InvalidDataException($"预览第 {previewLine + 1} 行与机床记录的运动不一致。");
                mapping.Add(exportLine);
            }
            exportLine++;
        }
        if (!remaining.IsEmpty || mapping.Count != controller.Motions.Length)
            throw new InvalidDataException("预览与机床代码的行号映射不完整。");
        MachineLineIndices = mapping.MoveToImmutable();
    }

    public string Write(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var target = NcGenerator.ValidateOutputPath(path, Plan);
        return AtomicFile.WriteText(target, MachineCode, NcGenerator.StrictAscii);
    }
}
