using System.Text;
using AsuLogsHandler.Common;

namespace AsuLogHandler.Services;

public sealed partial class LogHandlerService
{
    private const int MaxBlockSize = 50_000_000;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public async Task<LogFileResult> TextFileProcessing(string file, string tempOutputFile, MatchesResult matchesResult)
    {
        var fileName = Path.GetFileName(file);
        var summary = await MakeFileReplacement(file, fileName, tempOutputFile, matchesResult).ConfigureAwait(false);
        return new LogFileResult { FileName = fileName, ReplacementSummary = summary };
    }

    private static async Task<List<ReplacementSummary>> MakeFileReplacement(
        string file, string fileName, string outputFile, MatchesResult matchesResult)
    {
        var pairs = matchesResult.ReplacementPair.Where(pair => pair.Enabled)
            .ToDictionary(pair => (pair.ParameterIndex, pair.OldValue));
        var matches = matchesResult.MatchPositions
            .Where(position => position.FileName == fileName && pairs.ContainsKey((position.ParameterIndex, position.Value)))
            .OrderBy(position => position.Offset)
            .ThenByDescending(position => position.Length)
            .ThenBy(position => position.ParameterIndex)
            .ToArray();

        if (matches.Length == 0)
        {
            File.Copy(file, outputFile);
            return [];
        }

        await using var stream = File.OpenRead(file);
        var encoding = await GetEncoding(stream).ConfigureAwait(false)
            ?? throw new InvalidDataException("Выбранный файл не является текстовым.");
        using var reader = CreateStreamReader(stream, encoding);
        await using var writer = new StreamWriter(outputFile, append: false, encoding);
        var summary = new Dictionary<(string OldValue, string NewValue), ReplacementSummary>();
        var matchIndex = 0;
        long offset = 0;

        await foreach (var text in ReadTextBlocks(reader).ConfigureAwait(false))
        {
            var written = 0;
            while (matchIndex < matches.Length && matches[matchIndex].Offset < offset + text.Length)
            {
                var match = matches[matchIndex++];
                var start = (int)(match.Offset - offset);
                if (start < written)
                    continue;

                if (match.Length > text.Length - start ||
                    !text.AsSpan(start, match.Length).Equals(match.Value, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Содержимое файла изменилось. Обновите предпросмотр.");

                var pair = pairs[(match.ParameterIndex, match.Value)];
                await writer.WriteAsync(text.AsMemory(written, start - written)).ConfigureAwait(false);
                await writer.WriteAsync(pair.NewValue).ConfigureAwait(false);
                written = start + match.Length;

                var key = (pair.OldValue, pair.NewValue);
                if (!summary.TryGetValue(key, out var item))
                {
                    item = new ReplacementSummary(fileName, pair.OldValue, pair.NewValue);
                    summary.Add(key, item);
                }
                item.Count++;
            }

            await writer.WriteAsync(text.AsMemory(written)).ConfigureAwait(false);
            offset += text.Length;
        }

        if (matchIndex < matches.Length)
            throw new IOException("Содержимое файла изменилось. Обновите предпросмотр.");

        return summary.Values.ToList();
    }

    private static async IAsyncEnumerable<string> ReadTextBlocks(StreamReader reader)
    {
        var buffer = new char[64 * 1024];
        var block = new StringBuilder();
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false)) > 0)
        {
            var startSearch = Math.Max(0, MaxBlockSize - 1 - block.Length);
            var newline = startSearch < count ? Array.IndexOf(buffer, '\n', startSearch, count - startSearch) : -1;
            if (newline < 0)
            {
                block.Append(buffer, 0, count);
                continue;
            }

            block.Append(buffer, 0, newline + 1);
            yield return block.ToString();
            block.Clear().Append(buffer, newline + 1, count - newline - 1);
        }

        if (block.Length > 0)
            yield return block.ToString();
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

        var raw = sample.AsSpan(0, count);
        foreach (var character in raw)
        {
            if (character < 0x20 && character is not (9 or 10 or 12 or 13 or 27))
                return null;
        }

        try
        {
            using var reader = CreateStreamReader(stream, Utf8);
            var buffer = new char[32 * 1024];
            while (await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false) > 0) { }
            return Utf8;
        }
        catch (DecoderFallbackException)
        {
            return CodePagesEncodingProvider.Instance.GetEncoding(1251)!;
        }
        finally
        {
            stream.Position = 0;
        }
    }

    private static StreamReader CreateStreamReader(Stream stream, Encoding encoding) =>
        new(stream, encoding, detectEncodingFromByteOrderMarks: false, bufferSize: 64 * 1024, leaveOpen: true);
}
