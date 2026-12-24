using System.Buffers;

sealed record FileEntry(string Name, long Size, DateTime ModifiedUtc, string Url);

sealed class UploadRejectedException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

sealed class ShareStore
{
    private const int BufferSize = 128 * 1024;
    private const int MaxNameLength = 255; // NTFS limit, in UTF-16 units
    private const int MaxExtensionLength = 32;
    private const long SpaceCheckInterval = 64L * 1024 * 1024;

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    private readonly string _uploadFolder;
    private readonly long _minFreeBytes;
    private readonly HashSet<string> _blockedExtensions;

    public ShareStore(string rootFolder, long minFreeBytes, IEnumerable<string> blockedExtensions)
    {
        RootFolder = Path.GetFullPath(rootFolder);
        _minFreeBytes = minFreeBytes;
        _blockedExtensions = new HashSet<string>(blockedExtensions, StringComparer.OrdinalIgnoreCase);

        // Inside the share so the final rename stays on one volume, which is what makes it atomic.
        _uploadFolder = Path.Combine(RootFolder, ".uploading");
        Directory.CreateDirectory(_uploadFolder);
        DeleteAbandonedUploads();
    }

    public string RootFolder { get; }

    public IReadOnlyCollection<string> BlockedExtensions => _blockedExtensions;

    public IReadOnlyList<FileEntry> List() =>
        new DirectoryInfo(RootFolder).EnumerateFiles()
            .OrderByDescending(info => info.LastWriteTimeUtc)
            .Select(info => new FileEntry(info.Name, info.Length, info.LastWriteTimeUtc, UrlFor(info.Name)))
            .ToList();

    public static string UrlFor(string fileName) => $"/download/{Uri.EscapeDataString(fileName)}";

    /// <summary>Bytes that can still be uploaded, or null when the drive can't report it (network shares).</summary>
    public long? AvailableBytes()
    {
        var root = Path.GetPathRoot(RootFolder);
        if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\"))
        {
            return null;
        }

        return Math.Max(0, new DriveInfo(root).AvailableFreeSpace - _minFreeBytes);
    }

    public void EnsureSpaceFor(long bytes)
    {
        if (AvailableBytes() is { } available && bytes > available)
        {
            throw new UploadRejectedException(
                StatusCodes.Status507InsufficientStorage, "Not enough free disk space on the host for this upload.");
        }
    }

    public async Task<FileEntry> SaveAsync(string requestedName, Stream content, CancellationToken cancellationToken)
    {
        var name = SafeName(requestedName);
        var extension = Path.GetExtension(name);
        if (_blockedExtensions.Contains(extension))
        {
            throw new UploadRejectedException(
                StatusCodes.Status415UnsupportedMediaType, $"{extension} files can't be uploaded to this share.");
        }

        var partialPath = Path.Combine(_uploadFolder, $"{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var partial = new FileStream(partialPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferSize, useAsync: true))
            {
                await CopyCheckingSpaceAsync(content, partial, cancellationToken);
            }

            var info = new FileInfo(MoveIntoShare(partialPath, name));
            return new FileEntry(info.Name, info.Length, info.LastWriteTimeUtc, UrlFor(info.Name));
        }
        finally
        {
            File.Delete(partialPath);
        }
    }

    /// <summary>Finds a file by its exact name: the host may have put names in the folder that uploads never get.</summary>
    public string? ResolveForDownload(string fileName)
    {
        var name = Path.GetFileName(fileName);
        if (name.AsSpan().ContainsAny(Path.GetInvalidFileNameChars()) || IsReserved(name))
        {
            return null;
        }

        var path = Path.Combine(RootFolder, name);
        if (name.EndsWith('.') || name.EndsWith(' '))
        {
            // Windows would drop the ending and open a different file, unless the path has this prefix.
            path = path.StartsWith(@"\\") ? $@"\\?\UNC\{path[2..]}" : $@"\\?\{path}";
        }

        return File.Exists(path) ? path : null;
    }

    public bool Delete(string fileName)
    {
        if (ResolveForDownload(fileName) is not { } path)
        {
            return false;
        }

        File.Delete(path);
        return true;
    }

    private async Task CopyCheckingSpaceAsync(Stream source, Stream destination, CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            long untilNextCheck = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
            {
                if (untilNextCheck <= 0)
                {
                    EnsureSpaceFor(read);
                    untilNextCheck = SpaceCheckInterval;
                }

                await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                untilNextCheck -= read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private string MoveIntoShare(string partialPath, string fileName)
    {
        for (var i = 0; ; i++)
        {
            var candidate = Path.Combine(RootFolder, i == 0 ? fileName : FitName(fileName, $" ({i})"));
            if (Path.Exists(candidate))
            {
                continue;
            }

            try
            {
                File.Move(partialPath, candidate, overwrite: false);
                return candidate;
            }
            catch (IOException) when (Path.Exists(candidate))
            {
                // Another upload took this name between the check and the move; try the next one.
            }
        }
    }

    private void DeleteAbandonedUploads()
    {
        foreach (var path in Directory.EnumerateFiles(_uploadFolder, "*.tmp"))
        {
            try
            {
                File.Delete(path);
            }
            catch (IOException)
            {
                // Still being written by another running instance.
            }
        }
    }

    private static string SafeName(string fileName)
    {
        var name = Path.GetFileName(fileName);
        foreach (var invalid in Path.GetInvalidFileNameChars())
        {
            name = name.Replace(invalid, '_');
        }

        // Windows drops trailing dots and spaces, so "setup.exe." would otherwise dodge the extension check.
        name = name.TrimEnd('.', ' ');

        // Shortening can leave a new ending to trim, and even a reserved name: "NUL", 300 spaces, "x".
        name = FitName(name).TrimEnd('.', ' ');
        if (IsReserved(name))
        {
            name = FitName($"_{name}").TrimEnd('.', ' ');
        }

        return string.IsNullOrWhiteSpace(name) ? Guid.NewGuid().ToString("N") : name;
    }

    private static bool IsReserved(string name) => ReservedNames.Contains(name.Split('.')[0].TrimEnd(' '));

    /// <summary>Puts the suffix before the extension and shortens the rest until the whole name fits.</summary>
    private static string FitName(string name, string suffix = "")
    {
        var extension = Path.GetExtension(name);
        if (extension.Length > MaxExtensionLength)
        {
            extension = ""; // Just a long name with a dot in it.
        }

        var baseName = name[..^extension.Length];
        var room = MaxNameLength - suffix.Length - extension.Length;
        if (baseName.Length > room)
        {
            baseName = baseName[..(char.IsHighSurrogate(baseName[room - 1]) ? room - 1 : room)];
        }

        return $"{baseName}{suffix}{extension}";
    }
}
