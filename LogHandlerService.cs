using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using AsuLogsHandler.Common;

namespace AsuLogHandler.Services;

public sealed partial class LogHandlerService(UsersCache? usersCache = null)
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(5);
    private static readonly Regex CounterPattern = new(@"\$\[(\d+)\]", RegexOptions.CultureInvariant, RegexTimeout);

    public async Task<MatchesResult> FileProcessingPreview(string file, LogHandlerRequest request)
    {
        var sourceVersion = GetSourceVersion(file);
        MatchesResult result;
        if (GetArchiveExtension(file) is null)
        {
            result = await GetTextFilePreview(file, request).ConfigureAwait(false);
        }
        else
        {
            var extraction = Directory.CreateTempSubdirectory("AsuLogHandler-");
            try
            {
                await ArchiveExtract(file, extraction.FullName).ConfigureAwait(false);
                result = await GetArchiveFilePreview(extraction.FullName, request).ConfigureAwait(false);
            }
            finally
            {
                extraction.Delete(recursive: true);
            }
        }

        CheckSourceVersion(file, sourceVersion);
        result.SourceVersion = sourceVersion;
        return result;
    }

    public Task<LogFileResult> FileProcessing(string file, LogHandlerRequest request) =>
        FileProcessing(file, request, null);

    public async Task<LogFileResult> FileProcessing(string file, LogHandlerRequest request, MatchesResult? matchesResult)
    {
        var directory = request.OutputDirectory ?? throw new InvalidOperationException("Выберите папку для сохранения.");
        var sourceVersion = GetSourceVersion(file);
        if (matchesResult?.SourceVersion is { } previewVersion)
            CheckSourceVersion(file, previewVersion);

        var stage = Directory.CreateDirectory(Path.Combine(directory, $".asu-{Guid.NewGuid():N}"));
        var extension = GetArchiveExtension(file);
        var output = Path.Combine(stage.FullName, "output" + extension);
        try
        {
            LogFileResult result;
            if (extension is null)
            {
                matchesResult ??= await GetTextFilePreview(file, request).ConfigureAwait(false);
                result = await TextFileProcessing(file, output, matchesResult).ConfigureAwait(false);
            }
            else
            {
                var extraction = Directory.CreateTempSubdirectory("AsuLogHandler-");
                try
                {
                    await ArchiveExtract(file, extraction.FullName).ConfigureAwait(false);
                    matchesResult ??= await GetArchiveFilePreview(extraction.FullName, request).ConfigureAwait(false);
                    result = await ArchiveFileProcessing(file, extraction.FullName, matchesResult).ConfigureAwait(false);
                    if (result.ReplacementSummary.Count == 0)
                        File.Copy(file, output);
                    else
                        await ArchiveCreate(output, extraction.FullName).ConfigureAwait(false);
                }
                finally
                {
                    extraction.Delete(recursive: true);
                }
            }

            CheckSourceVersion(file, sourceVersion);
            result.TempFileName = SaveOutput(file, output, directory);
            return result;
        }
        finally
        {
            stage.Delete(recursive: true);
        }
    }

    public async Task<MatchesResult> GetTextFilePreview(string file, LogHandlerRequest request)
    {
        var rules = CreateRules(request);
        await using var stream = File.OpenRead(file);
        var encoding = await GetEncoding(stream).ConfigureAwait(false)
            ?? throw new InvalidDataException("Выбранный файл не является текстовым.");
        var positions = new List<MatchPosition>();
        await SearchReplacingValues(stream, encoding, Path.GetFileName(file), rules, positions).ConfigureAwait(false);
        return GetReplacementPairs(rules, positions);
    }

    public async Task<MatchesResult> GetArchiveFilePreview(string extractDirectory, LogHandlerRequest request)
    {
        var rules = CreateRules(request);
        var positions = new List<MatchPosition>();
        foreach (var file in GetArchiveFiles(extractDirectory))
        {
            await using var stream = File.OpenRead(file);
            if (await GetEncoding(stream).ConfigureAwait(false) is { } encoding)
            {
                var innerPath = Path.GetRelativePath(extractDirectory, file).Replace(Path.DirectorySeparatorChar, '/');
                await SearchReplacingValues(stream, encoding, innerPath, rules, positions).ConfigureAwait(false);
            }
        }

        return GetReplacementPairs(rules, positions);
    }

    private static Rule[] CreateRules(LogHandlerRequest request) => request.Parameters
        .Select(parameter =>
        {
            if (string.IsNullOrEmpty(parameter.Pattern))
                throw new ArgumentException("Введите регулярное выражение для каждого включённого правила.");

            var options = parameter.IgnoreCase ? RegexOptions.IgnoreCase : RegexOptions.None;
            var regex = new Regex(parameter.Pattern, options | RegexOptions.CultureInvariant, RegexTimeout);
            return new Rule(parameter, regex);
        })
        .ToArray();

    private static async Task SearchReplacingValues(
        Stream stream, Encoding encoding, string fileName, Rule[] rules, List<MatchPosition> positions)
    {
        using var reader = CreateStreamReader(stream, encoding);
        long offset = 0;
        await foreach (var text in ReadTextBlocks(reader).ConfigureAwait(false))
        {
            for (var index = 0; index < rules.Length; index++)
            {
                var rule = rules[index];
                for (var match = rule.Regex.Match(text); match.Success; match = match.NextMatch())
                {
                    var valueGroup = rule.UsesValueGroup ? match.Groups["val"] : match;
                    if (!valueGroup.Success || valueGroup.Length == 0)
                        continue;

                    var value = valueGroup.Value.ToLowerInvariant();
                    if (!rule.Values.ContainsKey(value))
                        rule.Values.Add(value, new FoundValue(match, rule));

                    positions.Add(new MatchPosition(fileName, offset + valueGroup.Index, valueGroup.Length, value)
                    {
                        ParameterIndex = index
                    });
                }
            }
            offset += text.Length;
        }
    }

    private MatchesResult GetReplacementPairs(Rule[] rules, List<MatchPosition> positions)
    {
        var pairs = new List<ReplacementPair>();
        for (var index = 0; index < rules.Length; index++)
        {
            var rule = rules[index];
            var values = rule.Values.Select(entry => (entry.Key, entry.Value, Enabled: ApplyFilter(entry.Key, rule.Parameter.Filter)))
                .OrderByDescending(entry => entry.Enabled)
                .ToArray();
            var counters = rule.Counters.Select(counter => new Counter(counter)).ToArray();

            for (var valueIndex = 0; valueIndex < values.Length; valueIndex++)
            {
                var (oldValue, found, enabled) = values[valueIndex];
                var newValue = counters.Length > 0
                    ? GenerateNewValueWithCounter(rule.Parameter.Value, found, counters)
                    : GenerateNewValue(rule.Parameter.Value, found, values.Length, valueIndex);
                pairs.Add(new ReplacementPair
                {
                    OldValue = oldValue,
                    NewValue = newValue,
                    Enabled = enabled,
                    ParameterIndex = index
                });
            }
        }

        return new MatchesResult
        {
            ReplacementPair = pairs.OrderByDescending(pair => pair.Enabled)
                .ThenBy(pair => pair.OldValue, Comparer<string>.Create((left, right) =>
                    CultureInfo.InvariantCulture.CompareInfo.Compare(left, right, CompareOptions.NumericOrdering)))
                .ToList(),
            MatchPositions = positions
        };
    }

    private bool ApplyFilter(string value, string filter) => filter switch
    {
        "loginExist" => GetUsersCache().Logins.Contains(value),
        "userNameExist" => value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Any(GetUsersCache().UserNameParts.Contains),
        _ => true
    };

    private UsersCache GetUsersCache() => usersCache
        ?? throw new InvalidOperationException("Для фильтра Active Directory нужен кэш пользователей.");

    private static string GenerateNewValue(string template, FoundValue found, int valueCount, int index)
    {
        if (valueCount == 1)
            return template;

        return template.Contains("$1", StringComparison.Ordinal)
            ? found.Replacement!
            : $"{template}_{index + 1}";
    }

    private static string GenerateNewValueWithCounter(string template, FoundValue found, Counter[] counters)
    {
        var index = 0;
        return CounterPattern.Replace(template, _ =>
        {
            var value = counters[index].GetNumber(found.CounterValues[index]);
            index++;
            return value.ToString(CultureInfo.InvariantCulture);
        });
    }

    private static (long Length, DateTime Modified) GetSourceVersion(string file)
    {
        var info = new FileInfo(file);
        return (info.Length, info.LastWriteTimeUtc);
    }

    private static void CheckSourceVersion(string file, (long Length, DateTime Modified) expected)
    {
        if (GetSourceVersion(file) != expected)
            throw new IOException("Исходный файл изменился. Обновите предпросмотр.");
    }

    private static string SaveOutput(string file, string stagedFile, string directory)
    {
        var name = Path.GetFileName(file);
        var archiveExtension = GetArchiveExtension(file);
        var extension = archiveExtension is null ? Path.GetExtension(name) : name[^archiveExtension.Length..];
        var stem = name[..(name.Length - extension.Length)];
        for (var index = 1; ; index++)
        {
            var suffix = index == 1 ? "_new" : $"_new_{index}";
            var outputName = stem + suffix + extension;
            var output = Path.Combine(directory, outputName);
            try
            {
                File.Move(stagedFile, output);
                return outputName;
            }
            catch (IOException) when (File.Exists(output) || Directory.Exists(output))
            {
                // Try the next name while preserving existing files.
            }
        }
    }

    private sealed class Rule(ReplacementParameter parameter, Regex regex)
    {
        public ReplacementParameter Parameter { get; } = parameter;
        public Regex Regex { get; } = regex;
        public bool UsesValueGroup { get; } = regex.GetGroupNames().Contains("val");
        public int[] Counters { get; } = CounterPattern.Matches(parameter.Value)
            .Select(match => int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)).ToArray();
        public Dictionary<string, FoundValue> Values { get; } = new(StringComparer.Ordinal);
    }

    private sealed class FoundValue(Match match, Rule rule)
    {
        public string[] CounterValues { get; } = Enumerable.Range(1, rule.Counters.Length)
            .Select(index => match.Groups[$"c{index}"].Value).ToArray();
        public string? Replacement { get; } = rule.Counters.Length == 0 && rule.Parameter.Value.Contains("$1", StringComparison.Ordinal)
            ? match.Result(rule.Parameter.Value)
            : null;
    }

    private sealed class Counter(int start)
    {
        private readonly Dictionary<string, long> _numbers = new(StringComparer.OrdinalIgnoreCase);

        public long GetNumber(string group)
        {
            if (!_numbers.TryGetValue(group, out var number))
            {
                number = (long)start + _numbers.Count;
                _numbers.Add(group, number);
            }
            return number;
        }
    }
}
