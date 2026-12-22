namespace PythonTarFile;

public sealed partial class TarFile
{
    private sealed class ExtractionState
    {
        private static readonly StringComparer Comparer =
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        internal readonly Dictionary<string, TarInfo> Directories = new(Comparer);
        internal readonly Dictionary<string, TarInfo> Files = new(Comparer);
        internal readonly Dictionary<TarInfo, string> Sources = new(ReferenceEqualityComparer.Instance);
    }

    public static TarInfo GetTarInfo(string path, string? archiveName = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        string fullPath = Path.GetFullPath(path);
        FileAttributes attributes = File.GetAttributes(fullPath);
        bool directory = attributes.HasFlag(FileAttributes.Directory);
        FileSystemInfo file = directory ? new DirectoryInfo(fullPath) : new FileInfo(fullPath);
        string? link = file.LinkTarget;
        var type = link is not null ? TarType.SymbolicLink : directory ? TarType.Directory : TarType.Regular;
        int mode = type == TarType.SymbolicLink ? 511 : directory ? 493 : 420;
        if (!OperatingSystem.IsWindows() && link is null)
            mode = (int)File.GetUnixFileMode(fullPath);

        var name = (archiveName ?? path).Replace(Path.DirectorySeparatorChar, '/');
        if (archiveName is null && Path.IsPathRooted(path))
            name = Path.GetRelativePath(Path.GetPathRoot(fullPath)!, fullPath).Replace(Path.DirectorySeparatorChar, '/');

        return new TarInfo(name.TrimStart('/'))
        {
            Type = type,
            LinkName = link?.Replace(Path.DirectorySeparatorChar, '/') ?? "",
            Size = type == TarType.Regular ? ((FileInfo)file).Length : 0,
            Mode = mode,
            ModificationTime = (file.LastWriteTimeUtc.Ticks - DateTime.UnixEpoch.Ticks) / (decimal)TimeSpan.TicksPerSecond
        };
    }

    public void Add(string path, string? archiveName = null, bool recursive = true, Func<TarInfo, TarInfo?>? filter = null)
    {
        EnsureWrite();
        string fullPath = Path.GetFullPath(path);
        if (string.Equals(fullPath, this.path, PathComparison))
            return;

        var info = GetTarInfo(path, archiveName);
        if (filter is not null)
        {
            var filtered = filter(info);
            if (filtered is null)
                return;
            info = filtered;
        }
        if (info.HasData)
        {
            using var contents = File.OpenRead(fullPath);
            AddFile(info, contents);
        }
        else
            AddFile(info);

        if (recursive && info.IsDirectory)
        {
            foreach (var child in Directory.EnumerateFileSystemEntries(fullPath).Order(StringComparer.Ordinal))
                Add(child, info.Name.TrimEnd('/') + "/" + Path.GetFileName(child), recursive, filter);
        }
    }

    public void ExtractAll(string destination, IEnumerable<TarInfo>? entries = null,
        Func<TarInfo, TarInfo?>? filter = null, bool overwrite = false,
        TarExtractionPolicy policy = TarExtractionPolicy.Data)
    {
        EnsureRead();
        if (!Enum.IsDefined(policy))
            throw new ArgumentOutOfRangeException(nameof(policy));
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        EnsureDirectory(root);
        var state = new ExtractionState();
        foreach (var entry in entries ?? this)
            ExtractOne(root, entry, filter ?? ExtractionFilter, overwrite, policy, state);

        foreach (var (path, info) in state.Directories.OrderByDescending(pair => pair.Key.Length))
        {
            RejectReparse(path);
            SetAttributes(path, info, directory: true, policy);
        }
    }

    public void Extract(string name, string destination, Func<TarInfo, TarInfo?>? filter = null,
        bool overwrite = false, TarExtractionPolicy policy = TarExtractionPolicy.Data) =>
        Extract(GetMember(name), destination, filter, overwrite, policy);

    public void Extract(TarInfo entry, string destination, Func<TarInfo, TarInfo?>? filter = null,
        bool overwrite = false, TarExtractionPolicy policy = TarExtractionPolicy.Data) =>
        ExtractAll(destination, [entry], filter, overwrite, policy);

    private void ExtractOne(string root, TarInfo entry, Func<TarInfo, TarInfo?>? filter,
        bool overwrite, TarExtractionPolicy policy, ExtractionState state)
    {
        if (!indexedMembers.Contains(entry))
            throw new ArgumentException("The member does not belong to this archive.", nameof(entry));

        var info = filter is null ? entry : filter(entry);
        if (info is null)
            return;
        if (info.IsSpecial && policy == TarExtractionPolicy.Data)
            throw new InvalidDataException($"The data extraction policy rejects TAR member type {info.Type}.");

        string target = SafePath(root, info.Name);
        if (info.IsDirectory)
        {
            EnsureDirectory(target);
            state.Directories[target] = info;
            return;
        }
        if (string.Equals(root, target, PathComparison))
            throw new InvalidDataException("A TAR file cannot replace the extraction root.");

        string parent = Path.GetDirectoryName(target)!;
        EnsureDirectory(parent);
        RejectReparse(target);

        if (info.IsSpecial)
        {
            ExtractSpecial(target, info, overwrite);
            state.Files.Remove(target);
            return;
        }

        if (info.Type == TarType.SymbolicLink)
        {
            string relativeParent = Path.GetRelativePath(root, parent).Replace(Path.DirectorySeparatorChar, '/');
            ValidateRelative(info.LinkName);
            if (info.LinkName.Length == 0)
                throw new InvalidDataException("Empty TAR link target.");
            string linkTarget = SafePath(root, relativeParent + "/" + info.LinkName);
            CheckPath(linkTarget);
            string relativeTarget = Path.GetRelativePath(parent, linkTarget);
            string temporary = TemporarySibling(parent);
            try
            {
                if (Directory.Exists(linkTarget) || GetMembers().Any(candidate =>
                    candidate.IsDirectory && NormalizeArchiveName(candidate.Name) ==
                    Path.GetRelativePath(root, linkTarget).Replace(Path.DirectorySeparatorChar, '/')))
                {
                    Directory.CreateSymbolicLink(temporary, relativeTarget);
                    Directory.Move(temporary, target);
                }
                else
                {
                    File.CreateSymbolicLink(temporary, relativeTarget);
                    File.Move(temporary, target, overwrite);
                }
            }
            finally
            {
                if (Attributes(temporary) is { } attributes)
                {
                    if (attributes.HasFlag(FileAttributes.Directory))
                        Directory.Delete(temporary);
                    else
                        File.Delete(temporary);
                }
            }
            state.Files.Remove(target);
            return;
        }

        if (info.Type == TarType.HardLink)
        {
            SafePath(root, info.LinkName);
            if (info.LinkName != entry.LinkName || entry.Type != TarType.HardLink)
                throw new InvalidDataException("A filter cannot change a hard link source.");
        }
        if (!entry.HasData && entry.Type != TarType.HardLink)
            throw new InvalidDataException("A filter cannot add file data to a member.");
        var payload = ResolveLink(entry);
        if (!payload.HasData)
            throw new InvalidDataException("TAR link target is not a regular file.");

        var temporaryFile = TemporarySibling(parent);
        bool created = false;
        try
        {
            if (info.Type == TarType.HardLink && state.Sources.TryGetValue(payload, out var sourcePath) &&
                state.Files.TryGetValue(sourcePath, out var sourceMember) && ReferenceEquals(sourceMember, payload))
            {
                CheckPath(sourcePath);
                if (HardLinks.TryCreate(sourcePath, temporaryFile))
                {
                    created = true;
                    File.Move(temporaryFile, target, overwrite);
                    state.Files[target] = payload;
                    return;
                }
            }
            using (var output = new FileStream(temporaryFile, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                using var contents = new TarMemberStream(archive, payload);
                if (payload.Sparse is null)
                    CopyBytes(contents, output, payload.Size);
                else
                {
                    foreach (var region in payload.Sparse)
                    {
                        output.Position = contents.Position = region.Offset;
                        CopyBytes(contents, output, region.Length);
                    }
                    output.SetLength(payload.Size);
                }
            }
            SetAttributes(temporaryFile, info, directory: false, policy);
            File.Move(temporaryFile, target, overwrite);
            state.Files[target] = payload;
            state.Sources[payload] = target;
        }
        finally
        {
            if (created)
                File.Delete(temporaryFile);
        }
    }

    private static void ExtractSpecial(string target, TarInfo info, bool overwrite)
    {
        if (OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Unix special files require a Unix file system.");
        var type = (System.Formats.Tar.TarEntryType)(byte)info.Type;
        var entry = new System.Formats.Tar.UstarTarEntry(type, Path.GetFileName(target))
        {
            Mode = (UnixFileMode)(info.Mode & 493)
        };
        if (info.Type != TarType.Fifo)
        {
            entry.DeviceMajor = checked((int)info.DeviceMajor);
            entry.DeviceMinor = checked((int)info.DeviceMinor);
        }
        string temporary = TemporarySibling(Path.GetDirectoryName(target)!);
        entry.ExtractToFile(temporary, overwrite: false);
        try { File.Move(temporary, target, overwrite); }
        finally { File.Delete(temporary); }
    }

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static string TemporarySibling(string directory) => Path.Combine(directory, $".tarfile-{Guid.NewGuid():N}.tmp");

    private static string SafePath(string root, string name)
    {
        ValidateRelative(name);
        string path = Path.GetFullPath(name.Length == 0 ? root : Path.Combine(root, name));
        string prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        if (!string.Equals(root, path, PathComparison) && !path.StartsWith(prefix, PathComparison))
            throw new InvalidDataException($"TAR path is outside the destination: {name}");
        return path;
    }

    private static void ValidateRelative(string name)
    {
        if (Path.IsPathRooted(name) || name.StartsWith('/') || name.IndexOfAny(['\\', '\0', ':']) >= 0)
            throw new InvalidDataException($"Invalid TAR path: {name}");
        if (!OperatingSystem.IsWindows())
            return;
        foreach (var part in name.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part is "." or "..")
                continue;
            var stem = part.Split('.')[0].TrimEnd().ToUpperInvariant();
            if (part.EndsWith(' ') || part.EndsWith('.') || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
                stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) &&
                "0123456789¹²³".Contains(stem[3]))
                throw new InvalidDataException($"Invalid Windows TAR path: {name}");
        }
    }

    private static void EnsureDirectory(string target)
    {
        CheckPath(target);
        Directory.CreateDirectory(target);
    }

    private static void CheckPath(string path)
    {
        for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
            RejectReparse(current);
    }

    private static FileAttributes? Attributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static void RejectReparse(string path)
    {
        if (Attributes(path)?.HasFlag(FileAttributes.ReparsePoint) == true)
            throw new InvalidDataException($"A TAR extraction path contains a symbolic link or reparse point: {path}");
    }

    private static void SetAttributes(string path, TarInfo info, bool directory, TarExtractionPolicy policy)
    {
        var time = DateTime.UnixEpoch.AddTicks(decimal.ToInt64(decimal.Truncate(info.ModificationTime * TimeSpan.TicksPerSecond)));
        if (directory)
            Directory.SetLastWriteTimeUtc(path, time);
        else
            File.SetLastWriteTimeUtc(path, time);
        if (!OperatingSystem.IsWindows() && (!directory || policy == TarExtractionPolicy.Tar))
        {
            int mode = info.Mode & 493;
            if (policy == TarExtractionPolicy.Data)
            {
                mode |= 384;
                if ((mode & 64) == 0)
                    mode &= ~9;
            }
            File.SetUnixFileMode(path, (UnixFileMode)mode);
        }
    }
}
