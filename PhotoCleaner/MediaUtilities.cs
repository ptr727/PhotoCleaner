using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using CliWrap.Buffered;

namespace PhotoCleaner;

internal static partial class MediaUtilities
{
    internal static FrozenSet<string> SupportedExtensions { get; } =
        new[]
        {
            ".3gp",
            ".arw",
            ".asf",
            ".avi",
            ".cr2",
            ".dng",
            ".gif",
            ".heic",
            ".heif",
            ".jpeg",
            ".jpg",
            ".m2t",
            ".m2ts",
            ".mkv",
            ".mov",
            ".mp4",
            ".mts",
            ".nef",
            ".orf",
            ".png",
            ".psd",
            ".rw2",
            ".tif",
            ".tiff",
            ".wmv",
        }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    internal const string VideoOutputExtension = ".mp4";
    internal const string MkvExtension = ".mkv";
    internal const string StillOutputExtension = ".png";

    internal const double LiveVideoDuration = 4.0;
    internal const double ShortVideoDuration = 1.0;

    // A QuickTime container takes no EXIF, and ExifTool reports such a file unchanged with exit 0.
    private static readonly FrozenSet<string> s_quicktimeExtensions = new[]
    {
        ".3gp",
        ".mov",
        ".mp4",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    // The limit of the IPTC standard for one keyword, which the README states too.
    private const int MaximumIptcKeywordBytes = 64;

    // A name without a group clears the tag in every group ExifTool can write.
    private static readonly string[] s_clearDateTags =
    [
        "DateTimeOriginal",
        "OffsetTimeOriginal",
        "SubSecTimeOriginal",
        "CreateDate",
        "OffsetTimeDigitized",
        "SubSecTimeDigitized",
        "DateTimeDigitized",
        "CreationDate",
        "CreationTime",
        "ContentCreateDate",
        "DateCreated",
        "TimeCreated",
        "DigitalCreationDate",
        "DigitalCreationTime",
    ];

    internal static bool IsMkv(string extension) =>
        string.Equals(extension, MkvExtension, StringComparison.OrdinalIgnoreCase);

    internal static bool IsClearedDateTag(string name) =>
        s_clearDateTags.Contains(name, StringComparer.OrdinalIgnoreCase);

    // ExifTool refuses a file named for another format, or writes a RAW type as the wrong one.
    // The QuickTime types, HEIC included, share one, and only a different format costs a copy under --move.
    internal static bool IsWritableAs(string filePath, string contentExtension) =>
        string.Equals(
            WrittenFormat(Path.GetExtension(filePath)),
            WrittenFormat(contentExtension),
            StringComparison.OrdinalIgnoreCase
        );

    private static string WrittenFormat(string extension) =>
        extension.ToLowerInvariant() switch
        {
            ".jpeg" => ".jpg",
            ".tiff" => ".tif",
            ".heic" or ".heif" => ".mov",
            _ when s_quicktimeExtensions.Contains(extension) => ".mov",
            _ => extension,
        };

    // Follows each platform's default file system, where Windows and macOS ignore case.
    internal static StringComparer PathComparer { get; } =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

    internal static bool ExistsIgnoringCase(string path) => FindFilesIgnoringCase(path).Count > 0;

    internal static bool IsEmptyFile(string path) =>
        new FileInfo(path) is { Exists: true, Length: 0 };

    // Returns whether any of the files holds a wanted name.
    // A killed run can leave an empty one, and nothing proves that its writer is gone, so the user decides.
    internal static bool IsHeldBy(IEnumerable<string> holders)
    {
        bool isHeld = false;
        foreach (string holder in holders)
        {
            isHeld = true;
            if (IsEmptyFile(holder))
            {
                WarnEmptyFile(holder);
            }
        }
        return isHeld;
    }

    // Another run can still move a finished photo onto the name, so the advice holds for an empty file alone.
    internal static void WarnEmptyFile(string path) =>
        Log.Warning(
            "Leaving the empty file '{FilePath}', which a stopped run can leave behind. "
                + "Delete it if it is still empty once no other run is active",
            path
        );

    // A case-sensitive volume can hold variants of one name, which an exact check would miss.
    internal static List<string> FindFilesIgnoringCase(string path) =>
        PathComparer.Equals("a", "A")
            ? File.Exists(path)
                ? [path]
                : []
            : [.. EnumerateFilesIgnoringCase(path)];

    // Compares names itself, since a name can hold the wildcards of a search pattern.
    internal static IEnumerable<string> EnumerateFilesIgnoringCase(string path)
    {
        string directory = Path.GetDirectoryName(path)!;
        string name = Path.GetFileName(path);
        return Directory.Exists(directory)
            ? Directory
                .EnumerateFiles(directory)
                .Where(file =>
                    string.Equals(Path.GetFileName(file), name, StringComparison.OrdinalIgnoreCase)
                )
            : [];
    }

    internal static string GetUniqueFileName(string filePath, Func<string, bool> isTaken)
    {
        if (!isTaken(filePath))
        {
            return filePath;
        }

        string directory = Path.GetDirectoryName(filePath)!;
        string nameWithoutExt = Path.GetFileNameWithoutExtension(filePath);
        string ext = Path.GetExtension(filePath);
        int counter = 1;
        string candidate;
        do
        {
            candidate = Path.Combine(directory, $"{nameWithoutExt}_{counter}{ext}");
            counter++;
        } while (isTaken(candidate));
        return candidate;
    }

    // Names the tool, so a file of the user's own does not match it by chance.
    private const string StagedPrefix = ".photocleaner-";

    // The name a whole copy holds while its metadata is written, which every command skips.
    internal static string StagedFileName(string filePath) =>
        Path.Combine(Path.GetDirectoryName(filePath)!, StagedPrefix + Path.GetFileName(filePath));

    internal static bool IsStagedFileName(string fileName) =>
        fileName.StartsWith(StagedPrefix, StringComparison.Ordinal);

    // Replaces the target, and returns false when the names are on different volumes.
    // File.Move would copy to the final name there, and Directory.Move replaces nothing.
    // Only the rename itself can tell, since two mounts of one disk refuse it as well.
    internal static bool TryRename(string sourceFile, string destFile)
    {
        // EXDEV on Linux and macOS, and ERROR_NOT_SAME_DEVICE on Windows.
        const int crossDevice = 18;
        const int notSameDevice = 17;
        const int replaceExisting = 1;

        if (
            OperatingSystem.IsWindows()
                ? MoveFileEx(ExtendedPath(sourceFile), ExtendedPath(destFile), replaceExisting)
                : Rename(sourceFile, destFile) == 0
        )
        {
            return true;
        }

        int error = Marshal.GetLastPInvokeError();
        return error == (OperatingSystem.IsWindows() ? notSameDevice : crossDevice)
            ? false
            : throw new IOException(
                $"Failed to rename '{sourceFile}' to '{destFile}': {Marshal.GetPInvokeErrorMessage(error)}"
            );
    }

    // Windows refuses a path over 260 characters without this prefix, which .NET adds to its own calls.
    private static string ExtendedPath(string path)
    {
        const string prefix = @"\\?\";
        string fullPath = Path.GetFullPath(path);
        return fullPath.StartsWith(prefix, StringComparison.Ordinal) ? fullPath
            : fullPath.StartsWith(@"\\", StringComparison.Ordinal)
                ? $@"{prefix}UNC\{fullPath.AsSpan(2)}"
            : prefix + fullPath;
    }

    [LibraryImport(
        "libc",
        EntryPoint = "rename",
        SetLastError = true,
        StringMarshalling = StringMarshalling.Utf8
    )]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial int Rename(string sourceFile, string destFile);

    [LibraryImport(
        "kernel32",
        EntryPoint = "MoveFileExW",
        SetLastError = true,
        StringMarshalling = StringMarshalling.Utf16
    )]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool MoveFileEx(string sourceFile, string destFile, int flags);

    // For a file operation that takes no token, so a kill abandons it and the caller cleans up.
    internal static Task RunBlockingAsync(Action action, CancellationToken killToken) =>
        Task.Run(action, killToken).WaitAsync(killToken);

    // ImageDataHash and the ImageHashType option arrived together in ExifTool 12.63 (2023-06-08).
    // Source: the ExifTool version history, which lists both under 12.63.
    internal const double MinimumImageHashExifToolVersion = 12.63;

    // Null until the first probe finishes, then empty for a usable ExifTool or the reason it is not one.
    private static string? s_imageHashFailure;
    private static readonly SemaphoreSlim s_imageHashProbe = new(1, 1);

    // Fails with a clear message instead of cataloguing every file as having no image hash.
    internal static async Task EnsureImageHashSupportAsync(
        CancellationToken killToken,
        CancellationToken cancellationToken
    )
    {
        await s_imageHashProbe.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            s_imageHashFailure ??= await ProbeImageHashSupportAsync(killToken, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _ = s_imageHashProbe.Release();
        }
        if (s_imageHashFailure.Length > 0)
        {
            throw new NotSupportedException(s_imageHashFailure);
        }
    }

    private static async Task<string> ProbeImageHashSupportAsync(
        CancellationToken killToken,
        CancellationToken cancellationToken
    )
    {
        BufferedCommandResult result = await ToolRunner
            .RunAsync(ExifTool.Builder.Version("exiftool"), killToken, cancellationToken)
            .ConfigureAwait(false);
        string minimum = MinimumImageHashExifToolVersion.ToString(CultureInfo.InvariantCulture);
        return !double.TryParse(
                result.StandardOutput.Trim(),
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out double version
            )
                ? $"Cannot determine the exiftool version from '{result.StandardOutput.Trim()}', version {minimum} or newer is required for ImageDataHash."
            : version < MinimumImageHashExifToolVersion
                ? $"exiftool {version.ToString(CultureInfo.InvariantCulture)} is too old, version {minimum} or newer is required for ImageDataHash."
            : string.Empty;
    }

    // A catalog read adds the image data hash to the same ExifTool run.
    // Other reads leave it out, because hashing the image data costs extra I/O.
    internal static async Task<ExifToolJson?> GetCatalogExifToolJsonAsync(
        string filePath,
        CancellationToken killToken,
        CancellationToken cancellationToken
    )
    {
        await EnsureImageHashSupportAsync(killToken, cancellationToken).ConfigureAwait(false);
        return await ReadExifToolJsonAsync(filePath, true, killToken, cancellationToken)
            .ConfigureAwait(false);
    }

    internal static Task<ExifToolJson?> GetExifToolJsonAsync(
        string filePath,
        CancellationToken killToken,
        CancellationToken cancellationToken
    ) => ReadExifToolJsonAsync(filePath, false, killToken, cancellationToken);

    private static async Task<ExifToolJson?> ReadExifToolJsonAsync(
        string filePath,
        bool imageHash,
        CancellationToken killToken,
        CancellationToken cancellationToken
    )
    {
        Log.Debug("exiftool: Getting metadata for '{FilePath}'", filePath);

        // Separates a file this tool cannot open from one it reads but ExifTool cannot parse.
        // Both come back from ExifTool as an error alongside well formed JSON.
        // Without this they are indistinguishable, so a permission problem reads as damaged media.
        EnsureReadable(filePath);

        // -all is required because -validate alone narrows the output to just that one tag.
        // Measured at no cost over the plain call, so validation rides along instead of a second run.
        // A file whose verdict reports an error also makes ExifTool exit non-zero, JSON and all.
        // The parsed output decides, not the exit code.
        BufferedCommandResult result = await ToolRunner
            .RunAsync(
                ExifTool
                    .Builder.Create("exiftool")
                    .Options(options =>
                    {
                        _ = options.GroupNames().Json().Validate().All();
                        if (imageHash)
                        {
                            _ = options.ImageDataHash().Api("ImageHashType=SHA256");
                        }
                    })
                    .TargetFile(filePath)
                    .Build(),
                killToken,
                cancellationToken
            )
            .ConfigureAwait(false);

        ReadOnlySpan<char> json = result.StandardOutput.AsSpan().Trim([' ', '\n', '\r', '[', ']']);
        if (json.IsEmpty)
        {
            throw new InvalidOperationException(
                $"exiftool returned no metadata for '{filePath}' (exit {result.ExitCode}): "
                    + result.StandardError.Trim()
            );
        }

        ExifToolJson? exifToolJson = JsonSerializer.Deserialize(
            json,
            ExifToolJsonContext.Default.ExifToolJson
        );
        ArgumentNullException.ThrowIfNull(exifToolJson);
        return exifToolJson;
    }

    // Reading attributes needs no read permission on the content.
    // Nothing about a file's metadata therefore proves its bytes can be reached.
    // A command that hands the file to another process sees its own lack of access nowhere else.
    internal static void EnsureReadable(string filePath)
    {
        using FileStream probe = File.OpenRead(filePath);
    }

    internal static Task<string?> TrySetCreateDateAsync(
        string createdDate,
        string outputFile,
        string exifTool,
        bool failUnchanged,
        CancellationToken killToken,
        CancellationToken cancellationToken,
        string? extension = null,
        bool replace = false
    )
    {
        Log.Debug(
            "exiftool: Setting created date '{CreatedDate}' on '{DestinationPath}'",
            createdDate,
            outputFile
        );
        return WriteExifToolAsync(
            exifTool,
            outputFile,
            CreateDateOptions(createdDate, outputFile, extension, replace),
            failUnchanged,
            killToken,
            cancellationToken
        );
    }

    // Returns ExifTool's exit code and output for a failed write, or null for a successful one.
    // Only import passes failUnchanged, so process keeps an unchanged write as a success.
    // It also fails a write that left the XMP out, which ExifTool reports as updated when EXIF or IPTC changed.
    // OverwriteOriginal skips the _original backup of ExifTool, and no caller adds it.
    internal static async Task<string?> WriteExifToolAsync(
        string exifTool,
        string filePath,
        Action<ExifTool.Options> options,
        bool failUnchanged,
        CancellationToken killToken,
        CancellationToken cancellationToken
    )
    {
        // ExifTool replaces the file, and Windows replaces no read-only file.
        bool isCleared = false;
        try
        {
            if (
                OperatingSystem.IsWindows()
                && File.Exists(filePath)
                && File.GetAttributes(filePath).HasFlag(FileAttributes.ReadOnly)
            )
            {
                SetReadOnly(filePath, false);
                isCleared = true;
            }

            BufferedCommandResult result = await ToolRunner
                .RunAsync(
                    ExifTool
                        .Builder.Create(exifTool)
                        .Options(exifToolOptions =>
                        {
                            _ = exifToolOptions.OverwriteOriginal();
                            if (failUnchanged)
                            {
                                // A write names only its first warning otherwise.
                                _ = exifToolOptions.Duplicates();
                            }
                            options(exifToolOptions);
                        })
                        .TargetFile(filePath)
                        .Build(),
                    killToken,
                    cancellationToken
                )
                .ConfigureAwait(false);
            return
                IsWriteFailure(result.ExitCode, result.StandardOutput, result.StandardError)
                || (
                    failUnchanged
                    && (
                        IsWriteUnchanged(result.StandardOutput)
                        || IsDuplicateXmp(result.StandardError)
                    )
                )
                ? $"exit {result.ExitCode}: {(result.StandardError + result.StandardOutput).Trim()}"
                : null;
        }
        // Another user can own the file.
        catch (UnauthorizedAccessException ex)
        {
            return ex.Message;
        }
        finally
        {
            if (isCleared && File.Exists(filePath))
            {
                SetReadOnly(filePath, true);
            }
            WarnExifToolLeftover(filePath);
        }
    }

    // A write with an error is left alone, since -m would let that error pass too.
    internal static bool IsDuplicateXmp(string output) =>
        output.Contains("Duplicate XMP property", StringComparison.Ordinal)
        && !output.Contains("Error:", StringComparison.Ordinal);

    // Makes one XMP packet of all that the file holds, and returns the failure as for any ExifTool write.
    // Only -m merges them, and it also lets damaged EXIF or IPTC lose data without a warning.
    // So the merge is a write of its own that changes no EXIF or IPTC tag, and the caller's write runs without it.
    // Returns the names of the properties that lost a value too.
    // The metadata was read before, so it gets the merged tag lists, which decide where a new tag goes.
    internal static async Task<(string? Failure, string[] Lost)> MergeXmpAsync(
        string exifTool,
        string filePath,
        ExifToolJson? metadata,
        CancellationToken killToken,
        CancellationToken cancellationToken
    )
    {
        Log.Information("Merging the XMP packets of '{FilePath}'", filePath);
        Dictionary<string, string[][]> before = await ReadXmpCopiesAsync(
                exifTool,
                filePath,
                killToken,
                cancellationToken
            )
            .ConfigureAwait(false);
        string? failure = await WriteExifToolAsync(
                exifTool,
                filePath,
                options =>
                {
                    _ = options.IgnoreMinorErrors().ForceXmpWrite();
                    foreach ((string tag, string[][] copies) in before)
                    {
                        // The merge keeps the first list alone, and each tag in the others is one somebody gave.
                        if (
                            tag
                            is "XMP-dc:Subject"
                                or "XMP-lr:HierarchicalSubject"
                                or "XMP-digiKam:TagsList"
                        )
                        {
                            AddListValues(options, tag, copies.SelectMany(copy => copy));
                        }
                        // The merge keeps the first value, and of the dates a reader sees only this one from the last.
                        // The read of the run can show another one, and the photo is filed by that.
                        else if (
                            tag == "XMP-photoshop:DateCreated"
                            && (HeldValues([metadata?.XMPDateCreated ?? ""]) ?? copies[^1])
                                is [{ Length: > 0 } shown]
                        )
                        {
                            _ = options.SetTag(tag, shown);
                        }
                    }
                },
                true,
                killToken,
                cancellationToken
            )
            .ConfigureAwait(false);
        if (failure is not null)
        {
            return (failure, []);
        }

        // ExifTool names no value it leaves out, so only a second read shows them.
        Dictionary<string, string[][]> after = await ReadXmpCopiesAsync(
                exifTool,
                filePath,
                killToken,
                cancellationToken
            )
            .ConfigureAwait(false);
        if (metadata is not null)
        {
            metadata.XMPSubject = after.GetValueOrDefault("XMP-dc:Subject")?[^1];
            metadata.XMPHierarchicalSubject = after
                .GetValueOrDefault("XMP-lr:HierarchicalSubject")
                ?[^1];
            metadata.XMPTagsList = after.GetValueOrDefault("XMP-digiKam:TagsList")?[^1];
        }

        return (
            null,
            [
                .. before
                    .Where(property =>
                        property
                            .Value.SelectMany(copy => copy)
                            .Where(value => value.Length > 0)
                            .Except(
                                after.GetValueOrDefault(property.Key, []).SelectMany(copy => copy),
                                StringComparer.Ordinal
                            )
                            .Any()
                    )
                    .Select(property => property.Key),
            ]
        );
    }

    // Returns the values of each copy of a tag, and those a reader sees come last.
    // A structure is one value, since a merge can mix the fields of two.
    private static async Task<Dictionary<string, string[][]>> ReadXmpCopiesAsync(
        string exifTool,
        string filePath,
        CancellationToken killToken,
        CancellationToken cancellationToken
    )
    {
        BufferedCommandResult result = await ToolRunner
            .RunAsync(
                ExifTool
                    .Builder.Create(exifTool)
                    .Options(options =>
                        options
                            .GroupNamesWithCopies()
                            .Duplicates()
                            .Structures()
                            .Json()
                            .Tag("XMP:all")
                    )
                    .TargetFile(filePath)
                    .Build(),
                killToken,
                cancellationToken
            )
            .ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(result.StandardOutput))
        {
            throw new InvalidOperationException(
                $"exiftool returned no XMP for '{filePath}' (exit {result.ExitCode}): "
                    + result.StandardError.Trim()
            );
        }

        using JsonDocument document = JsonDocument.Parse(result.StandardOutput);
        return document
            .RootElement[0]
            .EnumerateObject()
            .Select(property => (Parts: property.Name.Split(':'), property.Value))
            // These name the program that wrote the packet, and its hash of a packet split for its size.
            .Where(property =>
                property.Parts.Length > 1 && property.Parts[0] is not ("XMP-x" or "XMP-xmpNote")
            )
            .GroupBy(
                property => $"{property.Parts[0]}:{property.Parts[^1]}",
                StringComparer.Ordinal
            )
            .ToDictionary(
                copies => copies.Key,
                copies =>
                    copies
                        .OrderBy(copy => copy.Parts.Length == 2)
                        .Select(copy => ReadValues(copy.Value))
                        .ToArray(),
                StringComparer.Ordinal
            );
    }

    private static string[] ReadValues(JsonElement value) =>
        value.ValueKind == JsonValueKind.Array
            ? [.. value.EnumerateArray().SelectMany(ReadValues)]
            : [value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()];

    // Returns why ExifTool cannot write to the file, or null when it can, and changes nothing on disk.
    // The options never hold -overwrite_original, since ExifTool then deletes a file that no option changes.
    internal static async Task<string?> TestExifToolWriteAsync(
        string exifTool,
        string filePath,
        Action<ExifTool.Options> options,
        CancellationToken killToken,
        CancellationToken cancellationToken
    )
    {
        BufferedCommandResult result = await ToolRunner
            .RunAsync(
                ExifTool
                    .Builder.Create(exifTool)
                    .Options(exifToolOptions => options(exifToolOptions.WriteToStandardOutput()))
                    .TargetFile(filePath)
                    .Build(),
                killToken,
                cancellationToken
            )
            .ConfigureAwait(false);

        // Standard output holds the written file here, so only standard error can name a failure.
        return IsWriteFailure(result.ExitCode, string.Empty, result.StandardError)
            ? $"exit {result.ExitCode}: {result.StandardError.Trim()}"
            : null;
    }

    internal static void SetReadOnly(string path, bool readOnly)
    {
        FileAttributes attributes = File.GetAttributes(path);
        // A dot name reads as Hidden on macOS, and writing that back would keep a renamed copy hidden.
        if (
            !OperatingSystem.IsWindows()
            && Path.GetFileName(path).StartsWith('.', StringComparison.Ordinal)
        )
        {
            attributes &= ~FileAttributes.Hidden;
        }
        File.SetAttributes(
            path,
            readOnly ? attributes | FileAttributes.ReadOnly : attributes & ~FileAttributes.ReadOnly
        );
    }

    // While a file has this name, ExifTool refuses every write to the photo, since it writes there first.
    // Never deleted here, since after a move it can be the only copy of its photo.
    private static void WarnExifToolLeftover(string filePath)
    {
        string leftover = filePath + "_exiftool_tmp";
        if (File.Exists(leftover))
        {
            Log.Warning(
                "The leftover exiftool file '{LeftoverPath}' blocks every write to '{FilePath}' while it is there. "
                    + "Move it out of the folder, and delete it only once the same photo opens from another file",
                leftover,
                filePath
            );
        }
    }

    // Returns why a delete failed, or null once the file is gone, so each caller picks its log level.
    internal static Exception? TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ex;
        }
    }

    // A copy keeps the read-only mark of its source, and Windows deletes no read-only file.
    // Only for a file this app made, since the mark on any other file is there on purpose.
    internal static Exception? TryDeleteOwnFile(string path)
    {
        try
        {
            if (OperatingSystem.IsWindows() && File.Exists(path))
            {
                SetReadOnly(path, false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ex;
        }
        return TryDeleteFile(path);
    }

    internal static void RemoveTemporaryFile(string path)
    {
        if (TryDeleteOwnFile(path) is { } failure and not DirectoryNotFoundException)
        {
            Log.Warning(failure, "Failed to clean up temp file: '{FilePath}'", path);
        }
    }

    internal static void AddSubjects(ExifTool.Options options, IEnumerable<string> subjects) =>
        AddListValues(options, "XMP:Subject", subjects);

    // Immich shows one tag field alone, so each field that can hide XMP:Subject gets the tags too.
    // The order it uses is TagsList, HierarchicalSubject, then the keywords by the MWG rules.
    // A new sidecar holds none of the older tags yet, so it takes a copy of them.
    internal static void AddTags(
        ExifTool.Options options,
        string[] tags,
        ExifToolJson? metadata,
        bool isNewSidecar = false
    )
    {
        string[]? subject = HeldValues(metadata?.XMPSubject);
        string[]? hierarchy = HeldValues(metadata?.XMPHierarchicalSubject);
        string[]? tagsList = HeldValues(metadata?.XMPTagsList);
        bool readsIptcFirst = metadata?.IsIptcDigestStale == true;
        string[]? iptcKeywords = HeldValues(metadata?.IPTCKeywords);
        string[] keywords = iptcKeywords
            ?? HeldValues(metadata?.QuickTimeKeywords)
            ?? HeldValues(metadata?.RIFFKeywords)
            ?? HeldValues(metadata?.XMPKeywords)
            ?? [];
        string[] olderTags =
            readsIptcFirst && iptcKeywords is not null
                ? [.. iptcKeywords.Select(keyword => RecoverCutKeyword(keyword, subject))]
                : subject ?? keywords;

        // A first XMP:Subject hides the keywords stored elsewhere, so it takes them along.
        AddSubjects(options, subject is null || isNewSidecar ? [.. olderTags, .. tags] : tags);

        if (hierarchy is not null)
        {
            IEnumerable<string> added = tags.Select(SwapLevelSeparator);
            AddListValues(
                options,
                "XMP:HierarchicalSubject",
                isNewSidecar ? hierarchy.Concat(added) : added
            );
        }
        if (tagsList is not null)
        {
            AddListValues(options, "XMP:TagsList", isNewSidecar ? [.. tagsList, .. tags] : tags);
        }
        else if (readsIptcFirst && hierarchy is null)
        {
            // The stale digest stays, since the other IPTC fields can be newer than their XMP copies too.
            // It hides XMP:Subject, and IPTC cannot hold every tag, so TagsList goes in front of both.
            AddListValues(options, "XMP:TagsList", [.. olderTags, .. tags]);
        }
        // PhotoPrism reads its keywords from IPTC alone, and a sidecar holds no IPTC.
        if (iptcKeywords is not null && !isNewSidecar)
        {
            bool isUtf8 = metadata!.IPTCCodedCharacterSet == "UTF8";
            AddListValues(options, "IPTC:Keywords", tags.Where(tag => FitsIptc(tag, isUtf8)));
        }
    }

    // ExifTool cuts a longer keyword, and writes a question mark for a character IPTC cannot hold.
    // Either one would be a tag nobody gave.
    private static bool FitsIptc(string tag, bool isUtf8) =>
        (isUtf8 || Ascii.IsValid(tag))
        && Encoding.UTF8.GetByteCount(tag) <= MaximumIptcKeywordBytes;

    // A keyword cut to the limit still has its whole text in XMP:Subject.
    private static string RecoverCutKeyword(string keyword, string[]? subjects) =>
        Encoding.UTF8.GetByteCount(keyword) == MaximumIptcKeywordBytes
            ? subjects?.FirstOrDefault(subject =>
                subject.StartsWith(keyword, StringComparison.Ordinal)
            )
                ?? keyword
            : keyword;

    // Any IPTC change makes a stored digest stale, and a reader then prefers IPTC to XMP.
    // ExifTool's own "new" value does not match in a TIFF or DNG, where it pads the block afterwards.
    // So this is a write of its own, and it changes nothing once the file holds no IPTC.
    internal static Task<string?> RefreshIptcDigestAsync(
        string exifTool,
        string filePath,
        CancellationToken killToken,
        CancellationToken cancellationToken
    )
    {
        Log.Debug("exiftool: Refreshing the IPTC digest of '{FilePath}'", filePath);
        return WriteExifToolAsync(
            exifTool,
            filePath,
            options => options.CopyTag("CurrentIPTCDigest", "IPTCDigest"),
            false,
            killToken,
            cancellationToken
        );
    }

    // ExifTool reports an empty list as one empty value, and a reader passes over it.
    internal static string[]? HeldValues(string[]? values) =>
        values?.Any(value => value.Length > 0) == true ? values : null;

    // HierarchicalSubject separates levels with a bar, and the other fields use a slash.
    internal static string SwapLevelSeparator(string tag) =>
        string.Join('/', tag.Split('|').Select(part => part.Replace('/', '|')));

    // Remove-then-add per value replaces an existing copy instead of doubling it.
    // A value given twice would still be added twice.
    private static void AddListValues(
        ExifTool.Options options,
        string tag,
        IEnumerable<string> values
    )
    {
        foreach (string value in values.Distinct(StringComparer.Ordinal))
        {
            _ = options.RemoveTagValue(tag, value).AddTagValue(tag, value);
        }
    }

    // A power loss after a rename or a delete then cannot leave an empty file as the only one.
    // Windows flushes only through a writable handle, so a read-only file there is left to the system.
    internal static void FlushToDisk(string path)
    {
        if (
            OperatingSystem.IsWindows() && File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly)
        )
        {
            return;
        }
        using Microsoft.Win32.SafeHandles.SafeFileHandle handle = File.OpenHandle(
            path,
            access: OperatingSystem.IsWindows() ? FileAccess.ReadWrite : FileAccess.Read
        );
        RandomAccess.FlushToDisk(handle);
    }

    internal static async Task FlushAndRenameAsync(
        string tempFile,
        string destFile,
        CancellationToken killToken
    )
    {
        await RunBlockingAsync(() => FlushToDisk(tempFile), killToken).ConfigureAwait(false);
        File.Move(tempFile, destFile, true);
    }

    // An ExifTool write failure prints an "Error:" line, normally with a non-zero exit.
    internal static bool IsWriteFailure(
        int exitCode,
        string standardOutput,
        string standardError
    ) =>
        exitCode != 0
        || $"{standardError}\n{standardOutput}"
            .Split('\n')
            .Any(line => line.TrimStart().StartsWith("Error", StringComparison.Ordinal));

    // A write ExifTool could not apply exits 0 and reports the file as unchanged.
    internal static bool IsWriteUnchanged(string standardOutput) =>
        standardOutput
            .Split('\n')
            .Select(line =>
                line.Split(
                    ' ',
                    StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
                )
            )
            .Any(words =>
                words.Length > 1
                && string.Equals(words[^1], "unchanged", StringComparison.Ordinal)
                && int.TryParse(words[0], CultureInfo.InvariantCulture, out int count)
                && count > 0
            );

    // QuickTime dates are UTC with no offset, so a date that records an offset is converted.
    // EXIF keeps the offset in tags of its own.
    // A file under a temporary name passes the extension it will have.
    // A replaced date can sit in tags the new one does not overwrite, and a reader may prefer those.
    internal static Action<ExifTool.Options> CreateDateOptions(
        string createdDate,
        string outputFile,
        string? extension = null,
        bool replace = false
    )
    {
        string[] clearTags = replace ? s_clearDateTags : [];
        string dateWithOffset = createdDate;
        extension ??= Path.GetExtension(outputFile);
        DateTimeOffset? zoned = ExifToolJson.HasOffset(createdDate)
            ? ExifToolJson.ParseDate(createdDate)
            : null;
        bool isQuickTime = s_quicktimeExtensions.Contains(extension);
        if (isQuickTime)
        {
            createdDate = zoned?.UtcDateTime.ToString(
                DateFromPath.DateFormat,
                CultureInfo.InvariantCulture
            ) ?? createdDate;
        }
        // ExifTool and FFmpeg read a QuickTime date from before 1970 as one 66 years later.
        bool isTooOld =
            isQuickTime && ExifToolJson.ParseDate(createdDate) <= DateTimeOffset.UnixEpoch;
        string quickTimeDate = isTooOld ? "0000:00:00 00:00:00" : createdDate;
        bool takesNoExif =
            string.Equals(extension, ".gif", StringComparison.OrdinalIgnoreCase)
            || string.Equals(extension, Sidecar.Extension, StringComparison.OrdinalIgnoreCase);
        string group = takesNoExif ? "XMP" : "EXIF";
        string? offset = takesNoExif ? null : zoned?.ToString("zzz", CultureInfo.InvariantCulture);
        // An offset of zero says no more than the UTC dates, and could replace a real local time.
        string? localDate =
            zoned is { } local && local.Offset != TimeSpan.Zero
                ? local.ToString("yyyy:MM:dd HH:mm:sszzz", CultureInfo.InvariantCulture)
                : null;

        return options =>
        {
            foreach (string tag in clearTags)
            {
                _ = options.SetTag(tag, string.Empty);
            }

            if (isQuickTime)
            {
                _ = options
                    .SetTag("QuickTime:CreateDate", quickTimeDate)
                    .SetTag("QuickTime:ModifyDate", quickTimeDate);
                if (isTooOld)
                {
                    _ = options
                        .SetTag("XMP:CreateDate", dateWithOffset)
                        .SetTag("XMP:DateTimeOriginal", dateWithOffset);
                }
                // The two dates above are UTC, so this one keeps the local time a reader shows.
                if (localDate is not null)
                {
                    _ = options.SetTag("Keys:CreationDate", localDate);
                }
                if (replace)
                {
                    _ = options
                        .SetTag("QuickTime:TrackCreateDate", quickTimeDate)
                        .SetTag("QuickTime:MediaCreateDate", quickTimeDate);
                }
                return;
            }

            _ = options
                .SetTag($"{group}:CreateDate", createdDate)
                .SetTag($"{group}:DateTimeOriginal", createdDate);
            if (offset is not null)
            {
                _ = options
                    .SetTag("EXIF:OffsetTimeDigitized", offset)
                    .SetTag("EXIF:OffsetTimeOriginal", offset);
            }
        };
    }
}
