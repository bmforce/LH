using System.Collections.ObjectModel;

namespace AsuLogsHandler.Common;

public sealed class ReplacementParameterSettings
{
    public ObservableCollection<ReplacementParameterOption> Options { get; } =
    [
        new() { Fixed = true, Name = "IP-адреса (IPv4)", Pattern = @"\b(?:[0-9]{1,3}\.){3}[0-9]{1,3}\b" },
        new() { Fixed = true, Name = "Адреса электронной почты", Pattern = @"\b[\w.%+-]+@[\w.-]+\.[a-z]{2,}\b", IgnoreCase = true },
        new()
    ];
}

public sealed class ReplacementParameterOption
{
    public string Name { get; init; } = "Произвольная замена";
    public bool Fixed { get; init; }
    public bool CanRemove { get; init; }
    public bool HideValue { get; init; }
    public string Filter { get; init; } = "";
    public bool IgnoreCase { get; init; }
    public bool Enabled { get; set; }
    public string Pattern { get; set; } = "";
    public string Value { get; set; } = "";
}

public sealed record ReplacementParameter
{
    public string Pattern { get; init; } = "";
    public string Value { get; init; } = "";
    public string Filter { get; init; } = "";
    public bool IgnoreCase { get; init; }
}

public sealed class LogHandlerRequest
{
    public List<ReplacementParameter> Parameters { get; } = [];
    public string? OutputDirectory { get; set; }
}

public sealed class MatchesResult : IDisposable
{
    private DirectoryInfo? _extraction;
    internal string? SourcePath { get; set; }
    internal void KeepExtraction(DirectoryInfo directory) => _extraction = directory;
    internal DirectoryInfo? TakeExtraction() => Interlocked.Exchange(ref _extraction, null);
    internal (string Path, long Length, DateTime Modified)[]? ArchiveFiles { get; set; }
    public void Dispose()
    {
        ArchiveFiles = null;
        var directory = TakeExtraction();
        if (directory is not null && Directory.Exists(directory.FullName))
            directory.Delete(recursive: true);
    }

    public List<ReplacementPair> ReplacementPair { get; set; } = [];
    internal Dictionary<string, FileMatches> Files { get; } = new(StringComparer.Ordinal);
    internal (long Length, DateTime Modified)? SourceVersion { get; set; }
}

internal sealed class FileMatches(System.Text.Encoding encoding)
{
    public System.Text.Encoding Encoding { get; } = encoding;
    public List<MatchPosition> Positions { get; } = [];
}

internal readonly record struct MatchPosition(long Offset, ReplacementPair Pair);

public sealed class ReplacementPair
{
    public required string OldValue { get; init; }
    public string NewValue { get; set; } = "";
    public bool Enabled { get; set; } = true;
    internal int ParameterIndex { get; init; }
}

public sealed class LogHandlerResult
{
    public List<LogFileResult> FileResults { get; } = [];
}

public sealed class LogFileResult
{
    public required string FileName { get; init; }
    public string TempFileName { get; set; } = "";
    public List<ReplacementSummary> ReplacementSummary { get; set; } = [];
}

public sealed record ReplacementSummary(string? FileName, string OldValue, string NewValue)
{
    public int Count { get; set; }
}

public sealed class UsersCache
{
    public HashSet<string> Logins { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> UserNameParts { get; } = new(StringComparer.OrdinalIgnoreCase);
}

