using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using AsuLogsHandler.Common;
using BuiltInTarFile = System.Formats.Tar.TarFile;
using CompressedTarFile = PythonTarFile.TarFile;

namespace AsuLogHandler.Services;

public sealed class LogHandlerService(UsersCache? usersCache = null)
{
    private const int BlockSize = 1024 * 1024;
    private const int MaxEncodingCheckBytes = 10 * 1024 * 1024;
    private static readonly Encoding Windows1251 = CodePagesEncodingProvider.Instance.GetEncoding(1251)!;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly string[] ArchiveExtensions = [".tar.gz", ".tar.xz", ".tar.bz2", ".tar.zst", ".tgz", ".zip", ".tar"];
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(5);
    private static readonly Regex CounterPattern = new(@"\$\[(\d+)\]", RegexOptions.CultureInvariant, RegexTimeout);
    private readonly UsersCache _usersCache = usersCache ?? new UsersCache();

    public async Task<MatchesResult> FileProcessingPreview(string file, LogHandlerRequest request)
    {
        var sourceVersion = GetSourceVersion(file);
        MatchesResult result;
        if (GetArchiveExtension(file) is null)
        {
            result = await GetTextFilePreview(file, request).ConfigureAwait(false);
            CheckSourceVersion(file, sourceVersion);
        }
        else
        {
            var extraction = CreateArchiveExtractionDirectory();
            try
            {
                await ArchiveExtract(file, extraction.FullName).ConfigureAwait(false);
                result = await GetArchiveFilePreview(extraction.FullName, request).ConfigureAwait(false);
                CheckSourceVersion(file, sourceVersion);
                if (result.Files.Count > 0)
                {
                    result.ArchiveFiles = SnapshotFiles(extraction).ToArray();
                    result.KeepExtraction(extraction);
                }
                else
                    extraction.Delete(recursive: true);
            }
            catch
            {
                if (Directory.Exists(extraction.FullName)) extraction.Delete(recursive: true);
                throw;
            }
        }

        result.SourcePath = Path.GetFullPath(file);
        result.SourceVersion = sourceVersion;
        return result;
    }

    public Task<LogFileResult> FileProcessing(string file, LogHandlerRequest request) =>
        FileProcessing(file, request, null);

    public async Task<LogFileResult> FileProcessing(string file, LogHandlerRequest request, MatchesResult? matchesResult)
    {
        using var preview = matchesResult;
        if (preview?.SourcePath is { } path && path != Path.GetFullPath(file))
            throw new IOException("Предпросмотр относится к другому файлу.");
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
            else if (matchesResult is not null && !matchesResult.ReplacementPair.Exists(static pair => pair.Enabled))
            {
                File.Copy(file, output);
                result = new LogFileResult { FileName = Path.GetFileName(file) };
            }
            else
            {
                var cached = matchesResult?.TakeExtraction();
                if (cached is not null && !Directory.Exists(cached.FullName)) cached = null;
                var extraction = cached ?? CreateArchiveExtractionDirectory();
                try
                {
                    if (cached is null)
                        await ArchiveExtract(file, extraction.FullName).ConfigureAwait(false);
                    else if (!SnapshotFiles(cached).SequenceEqual(matchesResult!.ArchiveFiles!))
                        throw new IOException("Временные файлы архива изменились. Обновите предпросмотр.");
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
        var positions = new MatchesResult();
        await SearchReplacingValues(stream, encoding, Path.GetFileName(file), rules, positions).ConfigureAwait(false);
        return GetReplacementPairs(rules, positions);
    }

    public async Task<MatchesResult> GetArchiveFilePreview(string extractDirectory, LogHandlerRequest request)
    {
        var rules = CreateRules(request);
        var positions = new MatchesResult();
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
        .Select((parameter, index) =>
        {
            if (string.IsNullOrEmpty(parameter.Pattern))
                throw new ArgumentException("Введите регулярное выражение для каждого включённого правила.");

            var options = parameter.IgnoreCase ? RegexOptions.IgnoreCase : RegexOptions.None;
            var regex = new Regex(parameter.Pattern, options | RegexOptions.CultureInvariant | RegexOptions.Compiled, RegexTimeout);
            return new Rule(parameter, regex, index);
        })
        .ToArray();

    private static async Task SearchReplacingValues(
        Stream stream, Encoding encoding, string fileName, Rule[] rules, MatchesResult positions)
    {
        var file = new FileMatches(encoding);
        // Only the unmarked UTF-8 probe can be tentative. BOMs are authoritative.
        var checkpoint = ReferenceEquals(encoding, Utf8) && stream.Length > MaxEncodingCheckBytes
            ? rules.Select(rule => rule.Values.Count).ToArray()
            : null;
        try
        {
            using var reader = CreateStreamReader(stream, encoding);
            await SearchLineBlocks(reader, rules, file.Positions).ConfigureAwait(false);
        }
        catch (DecoderFallbackException) when (checkpoint is not null)
        {
            for (int i = 0; i < rules.Length; i++)
                rules[i].Rollback(checkpoint[i]);

            stream.Position = 0;
            file = new FileMatches(Windows1251);
            using var reader = CreateStreamReader(stream, Windows1251);
            await SearchLineBlocks(reader, rules, file.Positions).ConfigureAwait(false);
        }

        var list = file.Positions;
        if (list.Count == 0) return;
        for (int i = 1; i < list.Count; i++)
        {
            if (ComparePositions(list[i - 1], list[i]) <= 0) continue;
            list.Sort(ComparePositions);
            break;
        }
        positions.Files.Add(fileName, file);
    }

    private static int ComparePositions(MatchPosition a, MatchPosition b)
    {
        int order = a.Offset.CompareTo(b.Offset);
        if (order == 0) order = b.Pair.OldValue.Length.CompareTo(a.Pair.OldValue.Length);
        return order != 0 ? order : a.Pair.ParameterIndex.CompareTo(b.Pair.ParameterIndex);
    }

    private MatchesResult GetReplacementPairs(Rule[] rules, MatchesResult positions)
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
                found.Pair.NewValue = newValue;
                found.Pair.Enabled = enabled;
                pairs.Add(found.Pair);
            }
        }

        positions.ReplacementPair = pairs.OrderByDescending(pair => pair.Enabled)
            .ThenBy(pair => pair.OldValue, Comparer<string>.Create(CompareNatural)).ToList();
        return positions;
    }

    private static int CompareNatural(string left, string right)
    {
        int i = 0, j = 0;
        while (i < left.Length && j < right.Length)
        {
            if (char.IsAsciiDigit(left[i]) && char.IsAsciiDigit(right[j]))
            {
                int a = i, b = j;
                while (i < left.Length && char.IsAsciiDigit(left[i])) i++;
                while (j < right.Length && char.IsAsciiDigit(right[j])) j++;
                var x = left.AsSpan(a, i - a).TrimStart('0');
                var y = right.AsSpan(b, j - b).TrimStart('0');
                int cmp = x.Length.CompareTo(y.Length);
                if (cmp == 0) cmp = x.SequenceCompareTo(y);
                if (cmp != 0) return cmp;
            }
            else if (left[i++] != right[j++])
                return string.Compare(left, i - 1, right, j - 1, int.MaxValue, StringComparison.InvariantCulture);
        }
        return (left.Length - i).CompareTo(right.Length - j);
    }

    private bool ApplyFilter(string value, string filter) => filter switch
    {
        "loginExist" => _usersCache.Logins.Contains(value),
        "userNameExist" => value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Any(_usersCache.UserNameParts.Contains),
        _ => true
    };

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

    public async Task<LogFileResult> TextFileProcessing(string file, string tempOutputFile, MatchesResult matchesResult)
    {
        var fileName = Path.GetFileName(file);
        var summary = await MakeFileReplacement(file, fileName, tempOutputFile, matchesResult).ConfigureAwait(false);
        return new LogFileResult { FileName = fileName, ReplacementSummary = summary };
    }

    private static async Task<List<ReplacementSummary>> MakeFileReplacement(
        string file, string fileName, string outputFile, MatchesResult matchesResult)
    {
        if (!matchesResult.Files.TryGetValue(fileName, out var data) ||
            !data.Positions.Exists(static p => p.Pair.Enabled))
        {
            File.Copy(file, outputFile);
            return [];
        }

        await using var stream = File.OpenRead(file);
        using var reader = CreateStreamReader(stream, data.Encoding);
        await using var writer = new StreamWriter(outputFile, false, data.Encoding, 32768);
        var summary = new Dictionary<(string, string), ReplacementSummary>();
        int cursor = 0, available = 0;
        var buffer = new char[32768];
        long offset = 0;
        foreach (var position in data.Positions)
        {
            var pair = position.Pair;
            if (!pair.Enabled || position.Offset < offset) continue;

            while (offset < position.Offset)
            {
                if (cursor == available)
                {
                    available = reader.Read(buffer, 0, buffer.Length);
                    if (available == 0) throw SourceChanged();
                    cursor = 0;
                }
                int count = (int)Math.Min(available - cursor, position.Offset - offset);
                writer.Write(buffer, cursor, count);
                cursor += count;
                offset += count;
            }

            int length = pair.OldValue.Length;
            if (available - cursor < length)
            {
                int remaining = available - cursor;
                Array.Copy(buffer, cursor, buffer, 0, remaining);
                if (length > buffer.Length) Array.Resize(ref buffer, length);
                cursor = 0;
                available = remaining + reader.ReadBlock(buffer, remaining, buffer.Length - remaining);
            }
            if (available - cursor < length ||
                !MemoryExtensions.Equals(buffer.AsSpan(cursor, length), pair.OldValue.AsSpan(), StringComparison.OrdinalIgnoreCase))
                throw SourceChanged();

            cursor += length;
            writer.Write(pair.NewValue);
            offset += length;
            var key = (pair.OldValue, pair.NewValue);
            if (!summary.TryGetValue(key, out var item))
            {
                item = new ReplacementSummary(fileName, pair.OldValue, pair.NewValue);
                summary.Add(key, item);
            }
            item.Count++;
        }

        writer.Write(buffer, cursor, available - cursor);
        int tail;
        while ((tail = reader.Read(buffer, 0, buffer.Length)) > 0)
            writer.Write(buffer, 0, tail);
        return summary.Values.ToList();

        static IOException SourceChanged() => new("Содержимое файла изменилось. Обновите предпросмотр.");
    }

    // Prefer whole lines. On long lines retain context on both sides of the cut.
    private static async Task SearchLineBlocks(StreamReader reader, Rule[] rules, List<MatchPosition> positions)
    {
        const int overlap = 64 * 1024;
        var pool = System.Buffers.ArrayPool<char>.Shared;
        var buffer = pool.Rent(BlockSize + 1);
        var resume = new long[rules.Length];
        var runs = rules.Select(_ => new List<MatchPosition>()).ToArray();
        int first = 0, pending = 0;
        long offset = 0;
        try
        {
            while (true)
            {
                int requested = BlockSize - pending;
                int read = await reader.ReadBlockAsync(buffer.AsMemory(pending, requested)).ConfigureAwait(false);
                int total = pending + read;
                if (total == first) break;
                bool last = read < requested || reader.Peek() == -1;
                int end = total;
                int inputLength = total;
                int history = 0;
                int limit = total;
                if (!last)
                {
                    int newline = Array.LastIndexOf(buffer, '\n', total - 1, total - first);
                    if (newline >= 0)
                    {
                        end = newline + 1;
                        history = 1;
                        // A guard prevents file-end anchors matching an internal LF.
                        limit = end;
                        if (end == total) buffer[end] = (char)reader.Peek();
                        inputLength = end + 1;
                    }
                    else
                    {
                        end = total - overlap;
                        history = overlap;
                    }
                }

                var input = buffer.AsMemory(0, inputLength);
                string? text = null;
                for (int i = 0; i < rules.Length; i++)
                {
                    runs[i].Clear();
                    rules[i].Search(input, ref text, offset, first, end, limit, ref resume[i],
                        rules.Length == 1 ? positions : runs[i]);
                }
                if (rules.Length > 1) MergeRuns(runs, positions);
                if (last) break;


                int consumed = end - history;
                pending = total - consumed;
                Array.Copy(buffer, consumed, buffer, 0, pending);
                offset += consumed;
                first = history;
            }
        }
        finally
        {
            pool.Return(buffer);
        }
    }

    // Regex yields matches in order. The final check in SearchReplacingValues
    // handles captures whose offsets differ from the order of the full matches.
    private static void MergeRuns(List<MatchPosition>[] runs, List<MatchPosition> output)
    {
        if (runs.Length == 2)
        {
            var left = runs[0];
            var right = runs[1];
            int i = 0, j = 0;
            while (i < left.Count && j < right.Count)
                output.Add(ComparePositions(left[i], right[j]) <= 0 ? left[i++] : right[j++]);
            while (i < left.Count) output.Add(left[i++]);
            while (j < right.Count) output.Add(right[j++]);
            return;
        }

        var queue = new PriorityQueue<(int Rule, int Index), MatchPosition>(
            Comparer<MatchPosition>.Create(ComparePositions));
        for (int i = 0; i < runs.Length; i++)
            if (runs[i].Count > 0) queue.Enqueue((i, 0), runs[i][0]);
        while (queue.TryDequeue(out var current, out var position))
        {
            output.Add(position);
            int next = current.Index + 1;
            var run = runs[current.Rule];
            if (next < run.Count) queue.Enqueue((current.Rule, next), run[next]);
        }
    }

    private static async Task<Encoding?> GetEncoding(Stream stream)
    {
        var sample = new byte[8 * 1024];
        var count = await stream.ReadAtLeastAsync(sample, sample.Length, false).ConfigureAwait(false);
        stream.Position = 0;

        Encoding? markedEncoding = sample.AsSpan(0, count) switch
        {
            [0xff, 0xfe, 0x00, 0x00, ..] => new UTF32Encoding(false, true, true),
            [0x00, 0x00, 0xfe, 0xff, ..] => new UTF32Encoding(true, true, true),
            [0xef, 0xbb, 0xbf, ..] => new UTF8Encoding(true, true),
            [0xff, 0xfe, ..] => new UnicodeEncoding(false, true, true),
            [0xfe, 0xff, ..] => new UnicodeEncoding(true, true, true),
            _ => null
        };
        if (markedEncoding is not null)
            return markedEncoding;

        for (int i = 0; i < count; i++)
        {
            var character = sample[i];
            if (character < 0x20 && character is not (9 or 10 or 12 or 13 or 27))
                return null;
        }

        try
        {
            var decoder = Utf8.GetDecoder();
            var bytes = new byte[32 * 1024];
            var chars = new char[Utf8.GetMaxCharCount(bytes.Length)];
            // Reuse the initial sample. Flush only at EOF, never at a sample boundary.
            stream.Position = count;
            decoder.GetChars(sample, 0, count, chars, 0, flush: false);
            int remaining = MaxEncodingCheckBytes - count;
            while (remaining > 0 && stream.Position < stream.Length)
            {
                int read = await stream.ReadAsync(bytes.AsMemory(0, Math.Min(bytes.Length, remaining)))
                    .ConfigureAwait(false);
                if (read == 0) break;
                decoder.GetChars(bytes, 0, read, chars, 0, flush: false);
                remaining -= read;
            }
            if (stream.Position == stream.Length)
                decoder.GetChars(bytes, 0, 0, chars, 0, flush: true);
            return Utf8;
        }
        catch (DecoderFallbackException)
        {
            return Windows1251;
        }
        finally
        {
            stream.Position = 0;
        }
    }

    private static StreamReader CreateStreamReader(Stream stream, Encoding encoding) =>
        new(stream, encoding, detectEncodingFromByteOrderMarks: false, bufferSize: 64 * 1024, leaveOpen: true);

    public async Task<LogFileResult> ArchiveFileProcessing(string file, string extractDirectory, MatchesResult matchesResult)
    {
        var result = new LogFileResult { FileName = Path.GetFileName(file) };
        foreach (var extractedFile in GetArchiveFiles(extractDirectory))
        {
            var innerPath = Path.GetRelativePath(extractDirectory, extractedFile).Replace(Path.DirectorySeparatorChar, '/');
            if (!matchesResult.Files.TryGetValue(innerPath, out var data) ||
                !data.Positions.Exists(static p => p.Pair.Enabled)) continue;
            var output = Path.Combine(Path.GetDirectoryName(extractedFile)!, $".asu-{Guid.NewGuid():N}.tmp");
            try
            {
                var summary = await MakeFileReplacement(extractedFile, innerPath, output, matchesResult).ConfigureAwait(false);
                var attributes = File.GetAttributes(extractedFile);
                if (attributes.HasFlag(FileAttributes.ReadOnly))
                    File.SetAttributes(extractedFile, attributes & ~FileAttributes.ReadOnly);

                File.Move(output, extractedFile, overwrite: true);
                result.ReplacementSummary.AddRange(summary);
            }
            finally
            {
                File.Delete(output);
            }
        }

        return result;
    }

    private static string? GetArchiveExtension(string file) =>
        ArchiveExtensions.FirstOrDefault(extension => file.EndsWith(extension, StringComparison.OrdinalIgnoreCase));

    private static DirectoryInfo CreateArchiveExtractionDirectory() =>
        Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "Temp", $"AsuLogHandler-{Guid.NewGuid():N}"));

    private static IEnumerable<(string Path, long Length, DateTime Modified)> SnapshotFiles(DirectoryInfo directory)
    {
        foreach (var path in GetArchiveFiles(directory.FullName))
        {
            var info = new FileInfo(path);
            yield return (path, info.Length, info.LastWriteTimeUtc);
        }
    }

    private static IEnumerable<string> GetArchiveFiles(string directory) =>
        Directory.EnumerateFiles(directory, "*", new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false
        }).Order(StringComparer.Ordinal);

    private static Task ArchiveExtract(string file, string directory) => GetArchiveExtension(file) switch
    {
        ".tar" => BuiltInTarFile.ExtractToDirectoryAsync(file, directory, overwriteFiles: false),
        ".zip" => Task.Run(() => ZipFile.ExtractToDirectory(file, directory)),
        ".tar.gz" or ".tgz" or ".tar.xz" or ".tar.bz2" or ".tar.zst" => Task.Run(() =>
        {
            using var archive = CompressedTarFile.Open(file);
            archive.ExtractAll(directory);
        }),
        _ => Task.CompletedTask
    };

    private static Task ArchiveCreate(string file, string directory)
    {
        string? extension = GetArchiveExtension(file);
        if (extension == ".tar")
            return BuiltInTarFile.CreateFromDirectoryAsync(directory, file, includeBaseDirectory: false);
        if (extension == ".zip")
            return Task.Run(() => ZipFile.CreateFromDirectory(directory, file,
                CompressionLevel.Optimal, includeBaseDirectory: false));

        var mode = extension switch
        {
            ".tar.gz" or ".tgz" => "w:gz",
            ".tar.xz" => "w:xz",
            ".tar.bz2" => "w:bz2",
            ".tar.zst" => "w:zst",
            _ => throw new NotSupportedException($"Неподдерживаемый формат архива: {extension}")
        };
        return Task.Run(() =>
        {
            using var archive = CompressedTarFile.Open(file, mode);
            foreach (var path in Directory.EnumerateFileSystemEntries(directory).Order(StringComparer.Ordinal))
                archive.Add(path, Path.GetFileName(path));
        });
    }

    private sealed class Rule(ReplacementParameter parameter, Regex regex, int index)
    {
        public ReplacementParameter Parameter { get; } = parameter;
        public Regex Regex { get; } = regex;
        public bool UsesValueGroup { get; } = regex.GetGroupNames().Contains("val");
        public int[] Counters { get; } = CounterPattern.Matches(parameter.Value)
            .Select(match => int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)).ToArray();
        public Dictionary<string, FoundValue> Values { get; } = new(StringComparer.Ordinal);

        // A bounded cache lets repeated matches avoid substring allocations on .NET 8.
        private readonly ReplacementPair?[] _cache = new ReplacementPair[2048];

        public void Rollback(int count)
        {
            Array.Clear(_cache);
            if (Values.Count == count) return;
            // Values are append-only. Rebuild the prefix to preserve numbering
            // when the retry inserts different keys in a different order.
            var previous = Values.Take(count).ToArray();
            Values.Clear();
            foreach (var entry in previous)
                Values.Add(entry.Key, entry.Value);
        }

        public void Search(ReadOnlyMemory<char> input, ref string? text, long offset, int first,
            int end, int limit, ref long resume, List<MatchPosition> positions)
        {
            // The window containing the start owns the entire match, including any
            // suffix in the lookahead. Resume after that suffix for this rule only.
            int start = (int)Math.Max(first, resume - offset);
            if (start >= end) return;
            if (!UsesValueGroup && Counters.Length == 0 && !Parameter.Value.Contains("$1", StringComparison.Ordinal))
            {
                foreach (var hit in Regex.EnumerateMatches(input.Span, start))
                {
                    if (hit.Index >= end) break;
                    if (hit.Length == 0 || hit.Index + hit.Length > limit) continue;
                    Add(input.Span.Slice(hit.Index, hit.Length), offset + hit.Index, Match.Empty, positions);
                    if (hit.Index + hit.Length > end) resume = offset + hit.Index + hit.Length;
                }
                return;
            }

            text ??= input.ToString();
            for (var match = Regex.Match(text, start); match.Success && match.Index < end; match = match.NextMatch())
            {
                if (match.Index + match.Length > limit) break;
                if (match.Index + match.Length > end) resume = offset + match.Index + match.Length;
                var group = UsesValueGroup ? match.Groups["val"] : match;
                if (group.Length > 0 && group.Index + group.Length <= limit) Add(group.ValueSpan, offset + group.Index, match, positions);
            }
        }

        private void Add(ReadOnlySpan<char> raw, long offset, Match match, List<MatchPosition> positions)
        {
            Span<char> scratch = stackalloc char[128];
            scoped ReadOnlySpan<char> key = raw;
            if (raw.Length <= scratch.Length)
            {
                int length = raw.ToLowerInvariant(scratch);
                key = scratch[..length];
            }
            else
                key = raw.ToString().ToLowerInvariant();

            ref var pair = ref _cache[string.GetHashCode(key) & (_cache.Length - 1)];
            if (pair is null || !key.SequenceEqual(pair.OldValue))
            {
                string value = key.ToString();
                if (!Values.TryGetValue(value, out var found))
                {
                    var created = new ReplacementPair { OldValue = value, ParameterIndex = index };
                    found = new FoundValue(match, this, created);
                    Values.Add(value, found);
                }
                pair = found.Pair;
            }
            positions.Add(new MatchPosition(offset, pair));
        }
    }

    private sealed class FoundValue(Match match, Rule rule, ReplacementPair pair)
    {
        public ReplacementPair Pair { get; } = pair;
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
