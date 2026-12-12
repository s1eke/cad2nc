using System.Collections.Immutable;

namespace Cad2Nc.Core;

/// <summary>One reviewed destination, including the observed state of a possible overwrite.</summary>
public sealed record BatchExportTarget(string SheetId, int RouteCount, string Path, long? Size, DateTime? LastWriteUtc)
{
    public bool Overwrites => Size.HasValue;

    internal static BatchExportTarget Inspect(string directory, BatchNcProgram program)
    {
        var name = program.SuggestedFileName;
        if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(['/', '\\', ':']) >= 0 ||
            name.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0 ||
            !System.IO.Path.GetExtension(name).Equals(".nc", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("批量输出必须使用同一目录下的 NC 文件名。", nameof(program));

        var target = NcGenerator.ValidateOutputPath(System.IO.Path.Combine(directory, name), program.Plan);
        if (Directory.Exists(target)) throw new IOException($"输出目标为目录，请更换输出位置。{target}");
        var file = new FileInfo(target);
        return new(program.SheetContourId, program.RouteCount, target, file.Exists ? file.Length : null,
            file.Exists ? file.LastWriteTimeUtc : null);
    }
}

/// <summary>Immutable review of the exact programs and paths that will be written together.</summary>
public sealed class BatchExportManifest
{
    public string DirectoryPath { get; }
    public BatchNcGenerationResult Batch { get; }
    public ImmutableArray<BatchExportTarget> Targets { get; }
    public int OverwriteCount => Targets.Count(target => target.Overwrites);

    public BatchExportManifest(string directory, BatchNcGenerationResult batch)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentNullException.ThrowIfNull(batch);
        if (!batch.Succeeded) throw new InvalidOperationException("没有可写出的有效批量 NC 程序。");
        DirectoryPath = Path.GetFullPath(directory);
        Batch = batch;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var targets = ImmutableArray.CreateBuilder<BatchExportTarget>(batch.Programs.Length);
        foreach (var program in batch.Programs)
        {
            ArgumentNullException.ThrowIfNull(program);
            var target = BatchExportTarget.Inspect(DirectoryPath, program);
            if (!seen.Add(target.Path))
                throw new InvalidOperationException($"批量输出存在重复的目标文件：{program.SuggestedFileName}。");
            targets.Add(target);
        }
        Targets = targets.MoveToImmutable();
    }

    internal void Verify(int index)
    {
        var target = Targets[index];
        if (BatchExportTarget.Inspect(DirectoryPath, Batch.Programs[index]) != target)
            throw new IOException($"导出目标已变化，请重新核对文件清单。{target.Path}");
    }
}
