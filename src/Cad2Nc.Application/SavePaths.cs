namespace Cad2Nc.Application;

/// <summary>Builds save destinations without creating directories or changing files.</summary>
public static class SavePaths
{
    public const string TaskExtension = ".cad2nc.json";
    public const string NcExtension = ".nc";

    private static readonly HashSet<string> ReservedWindowsNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };
    private static readonly char[] IllegalWindowsFileNameChars = ['<', '>', ':', '"', '/', '\\', '|', '?', '*'];

    public static string TaskFileName(string sourcePath) => SourceName(sourcePath) + TaskExtension;
    public static string NcFileName(string sourcePath) => SourceName(sourcePath) + NcExtension;

    public static string TaskPath(string sourcePath, string directory, string? currentTaskPath = null)
    {
        if (currentTaskPath is null)
            return Path.Combine(RequiredDirectory(directory), TaskFileName(sourcePath));
        ArgumentException.ThrowIfNullOrWhiteSpace(currentTaskPath);
        return NormalizeTaskPath(currentTaskPath);
    }

    public static string NcPath(string sourcePath, string directory) =>
        Path.Combine(RequiredDirectory(directory), NcFileName(sourcePath));

    public static string NormalizeTaskPath(string path)
    {
        path = FilePath(path);
        if (path.EndsWith(TaskExtension, StringComparison.OrdinalIgnoreCase))
        {
            RequireFileName(path[..^TaskExtension.Length]);
            return path;
        }
        if (path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) path = path[..^5];
        if (path.EndsWith(".cad2nc", StringComparison.OrdinalIgnoreCase)) path = path[..^7];
        RequireFileName(path);
        return path + TaskExtension;
    }

    public static string NormalizeNcPath(string path)
    {
        path = FilePath(path);
        if (path.EndsWith(NcExtension, StringComparison.OrdinalIgnoreCase))
        {
            RequireFileName(path[..^NcExtension.Length]);
            return path;
        }
        return path + NcExtension;
    }

    internal static string? NormalizeDirectory(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return null;
        if (!Path.IsPathFullyQualified(directory)) throw new ArgumentException("保存目录须为完整路径。", nameof(directory));
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
    }

    private static string RequiredDirectory(string directory) =>
        NormalizeDirectory(directory) ?? throw new ArgumentException("请选择保存目录。", nameof(directory));

    private static string SourceName(string sourcePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        var name = Path.GetFileNameWithoutExtension(sourcePath);
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("图纸文件名不能为空。", nameof(sourcePath));
        return name;
    }

    private static string FilePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var rawName = RawLeafSegment(path);
        ValidateFileName(rawName, nameof(path));
        var fullPath = Path.GetFullPath(path);
        RequireFileName(fullPath);
        return fullPath;
    }

    internal static string RawLeafSegment(string path)
    {
        var separatorIndex = path.LastIndexOfAny(['\\', '/']);
        return separatorIndex >= 0 ? path[(separatorIndex + 1)..] : path;
    }

    internal static void ValidateFileName(string fileName, string paramName = "path")
    {
        if (string.IsNullOrWhiteSpace(fileName) || fileName is "." or "..")
            throw new ArgumentException("保存文件名不能为空。", paramName);
        if (fileName[^1] is ' ' or '.')
            throw new ArgumentException("保存文件名不能以空格或句点结尾。", paramName);
        foreach (var ch in fileName)
        {
            if (ch < 0x20 || Array.IndexOf(IllegalWindowsFileNameChars, ch) >= 0)
                throw new ArgumentException($"保存文件名包含非法字符：{ch}", paramName);
        }
        var dotIndex = fileName.IndexOf('.');
        var baseName = (dotIndex >= 0 ? fileName[..dotIndex] : fileName).TrimEnd(' ');
        if (ReservedWindowsNames.Contains(baseName))
            throw new ArgumentException($"保存文件名不能使用系统保留名称：{baseName}", paramName);
    }

    private static void RequireFileName(string path)
    {
        var fileName = Path.GetFileName(path);
        ValidateFileName(fileName, nameof(path));
    }
}
