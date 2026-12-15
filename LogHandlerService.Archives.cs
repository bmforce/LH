using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using AsuLogsHandler.Common;

namespace AsuLogHandler.Services;

public sealed partial class LogHandlerService
{
    private static readonly string[] ArchiveExtensions = [".tar.gz", ".tar.xz", ".tar.bz2", ".tgz", ".zip", ".tar"];

    public async Task<LogFileResult> ArchiveFileProcessing(string file, string extractDirectory, MatchesResult matchesResult)
    {
        var result = new LogFileResult { FileName = Path.GetFileName(file) };
        var enabled = matchesResult.ReplacementPair.Where(pair => pair.Enabled)
            .Select(pair => (pair.ParameterIndex, pair.OldValue)).ToHashSet();
        var positionsByFile = matchesResult.MatchPositions
            .Where(position => enabled.Contains((position.ParameterIndex, position.Value)))
            .ToLookup(position => position.FileName, StringComparer.Ordinal);

        foreach (var extractedFile in GetArchiveFiles(extractDirectory))
        {
            var innerPath = Path.GetRelativePath(extractDirectory, extractedFile).Replace(Path.DirectorySeparatorChar, '/');
            if (!positionsByFile.Contains(innerPath))
                continue;

            var output = Path.Combine(Path.GetDirectoryName(extractedFile)!, $".asu-{Guid.NewGuid():N}.tmp");
            try
            {
                var memberMatches = new MatchesResult
                {
                    ReplacementPair = matchesResult.ReplacementPair,
                    MatchPositions = positionsByFile[innerPath].ToList()
                };
                var summary = await MakeFileReplacement(extractedFile, innerPath, output, memberMatches).ConfigureAwait(false);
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

    private static IEnumerable<string> GetArchiveFiles(string directory) =>
        Directory.EnumerateFiles(directory, "*", new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false
        }).Order(StringComparer.Ordinal);

    private static async Task ArchiveExtract(string file, string directory)
    {
        var extension = GetArchiveExtension(file);
        switch (extension)
        {
            case ".zip":
                ZipFile.ExtractToDirectory(file, directory);
                break;
            case ".tar":
                await TarFile.ExtractToDirectoryAsync(file, directory, overwriteFiles: false).ConfigureAwait(false);
                break;
            case ".tar.gz":
            case ".tgz":
                await using (var input = File.OpenRead(file))
                await using (var gzip = new GZipStream(input, CompressionMode.Decompress))
                    await TarFile.ExtractToDirectoryAsync(gzip, directory, overwriteFiles: false).ConfigureAwait(false);
                break;
            case ".tar.xz":
            case ".tar.bz2":
                await RunTar("-xf", Path.GetFullPath(file), "-C", Path.GetFullPath(directory),
                    "--no-same-owner", "--no-same-permissions").ConfigureAwait(false);
                break;
        }
    }

    private static async Task ArchiveCreate(string file, string directory)
    {
        var extension = GetArchiveExtension(file);
        switch (extension)
        {
            case ".zip":
                ZipFile.CreateFromDirectory(directory, file, CompressionLevel.Optimal, includeBaseDirectory: false);
                break;
            case ".tar":
                await TarFile.CreateFromDirectoryAsync(directory, file, includeBaseDirectory: false).ConfigureAwait(false);
                break;
            case ".tar.gz":
            case ".tgz":
                await using (var output = File.Create(file))
                await using (var gzip = new GZipStream(output, CompressionLevel.Optimal))
                    await TarFile.CreateFromDirectoryAsync(directory, gzip, includeBaseDirectory: false).ConfigureAwait(false);
                break;
            case ".tar.xz":
            case ".tar.bz2":
                await RunTar(extension == ".tar.xz" ? "-cJf" : "-cjf", Path.GetFullPath(file),
                    "-C", Path.GetFullPath(directory), ".").ConfigureAwait(false);
                break;
        }
    }

    private static async Task RunTar(params string[] arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = OperatingSystem.IsWindows() ? Path.Combine(Environment.SystemDirectory, "tar.exe") : "tar",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        Process? process;
        try
        {
            process = Process.Start(startInfo);
        }
        catch (System.ComponentModel.Win32Exception exception)
        {
            throw new IOException("Для архивов TAR.XZ и TAR.BZ2 нужна системная утилита tar.", exception);
        }

        using (process)
        {
            if (process is null)
                throw new IOException("Не удалось запустить системную утилиту tar.");

            var error = await process.StandardError.ReadToEndAsync().ConfigureAwait(false);
            await process.WaitForExitAsync().ConfigureAwait(false);
            if (process.ExitCode != 0)
                throw new InvalidDataException(error.Trim());
        }
    }
}
