namespace PhotoCleaner;

// An XMP file beside a media file, for the date and tags that the media file itself cannot hold.
// It carries the whole media name, so an image and a video with one base name never share it.
internal static class Sidecar
{
    internal const string Extension = ".xmp";

    internal static string NameFor(string mediaFile) => mediaFile + Extension;

    // Another tool can write the extension in capitals.
    private static readonly string[] s_spellings = [Extension, ".XMP"];

    // Returns the sidecar as it is named on disk.
    internal static string? Find(string mediaFile) =>
        s_spellings.Select(spelling => mediaFile + spelling).FirstOrDefault(File.Exists);

    // A sidecar belongs to its media file, so no command takes it as a file of its own.
    // One that Find() passes over is listed instead of ignored, such as clip.avi.Xmp on Linux.
    // So is clip.avi.XMP beside a clip.avi.xmp.
    internal static bool IsSidecar(string path)
    {
        if (!s_spellings.Contains(Path.GetExtension(path), MediaUtilities.PathComparer))
        {
            return false;
        }

        string mediaFile = path[..^Extension.Length];
        return (
                MediaUtilities.SupportedExtensions.Contains(Path.GetExtension(mediaFile))
                || UndoTask.IsUndoableBackup(mediaFile)
            )
            && File.Exists(mediaFile)
            && !IsSecond(path, NameFor(mediaFile));
    }

    // The folder lists the names on disk, since a volume that ignores case finds one file under both.
    private static bool IsSecond(string path, string first) =>
        !string.Equals(path, first, StringComparison.Ordinal)
        && File.Exists(first)
        && MediaUtilities
            .EnumerateFilesIgnoringCase(first)
            .Any(file =>
                string.Equals(
                    Path.GetFileName(file),
                    Path.GetFileName(first),
                    StringComparison.Ordinal
                )
            );

    // A name that only a sidecar holds is taken too, since the next file there would get its values.
    internal static bool IsNameTaken(string mediaFile) =>
        MediaUtilities.IsHeldBy(MediaUtilities.FindFilesIgnoringCase(mediaFile))
        || MediaUtilities.IsHeldBy(MediaUtilities.FindFilesIgnoringCase(NameFor(mediaFile)));

    // For a target name that belongs to the file itself, as its backup name does.
    internal static void MoveWithFile(string mediaFile, string targetFile) =>
        Move(mediaFile, targetFile, Find(mediaFile), false);

    // Returns false when another writer took the target name first.
    // The action runs once the name belongs to this file, and a failure in it leaves the file where it is.
    internal static bool TryMoveToFreeName(
        string mediaFile,
        string targetFile,
        string? sidecar,
        Action? onClaimed = null
    )
    {
        if (IsOwnName(mediaFile, targetFile))
        {
            onClaimed?.Invoke();
            Move(mediaFile, targetFile, sidecar, false);
            return true;
        }

        using NameClaim? claim = NameClaim.TryTake(targetFile, sidecar is not null);
        if (claim is null)
        {
            return false;
        }

        onClaimed?.Invoke();
        Move(mediaFile, targetFile, sidecar, true);
        claim.Keep();
        return true;
    }

    // A volume that ignores case finds the file itself under a new spelling, so nothing can be claimed.
    // The folder lists the spelling on disk, so the volume shows this and not the system.
    private static bool IsOwnName(string mediaFile, string targetFile) =>
        string.Equals(mediaFile, targetFile, StringComparison.OrdinalIgnoreCase)
        && File.Exists(targetFile)
        && !MediaUtilities
            .EnumerateFilesIgnoringCase(targetFile)
            .Any(file =>
                string.Equals(
                    Path.GetFileName(file),
                    Path.GetFileName(targetFile),
                    StringComparison.Ordinal
                )
            );

    // The sidecar goes first, and back again when its file cannot follow.
    private static void Move(
        string mediaFile,
        string targetFile,
        string? sidecar,
        bool replacesPlaceholder
    )
    {
        string targetSidecar = NameFor(targetFile);
        if (sidecar is not null)
        {
            File.Move(sidecar, targetSidecar, replacesPlaceholder);
        }

        try
        {
            File.Move(mediaFile, targetFile, replacesPlaceholder);
        }
        catch when (sidecar is not null)
        {
            File.Move(targetSidecar, sidecar, false);
            throw;
        }
    }

    // For a media file that is gone, so a sidecar that stays is only worth a warning.
    internal static void DeleteOf(string mediaFile)
    {
        if (Find(mediaFile) is { } sidecar && MediaUtilities.TryDeleteFile(sidecar) is { } failure)
        {
            Log.Warning(failure, "Failed to remove the sidecar '{SidecarPath}'", sidecar);
        }
    }

    // ExifTool reports a sidecar cut short as a warning, and a text file under this name as another type.
    internal static bool IsReadable(ExifToolJson metadata) =>
        metadata.FileType == "XMP"
        && metadata.ExifToolWarning?.StartsWith("XMP format error", StringComparison.Ordinal)
            != true;

    // A photo manager reads a date or tag in the sidecar ahead of the one in the media file.
    internal static bool HoldsDate(ExifToolJson? metadata) =>
        metadata?.GetRecordedDateString() is not null;

    internal static bool HoldsTags(ExifToolJson? metadata) => GetTags(metadata).Length > 0;

    // Takes the first field that holds tags, in the order Immich reads them.
    internal static string[] GetTags(ExifToolJson? metadata) =>
        MediaUtilities.HeldValues(metadata?.XMPTagsList)
        ?? MediaUtilities
            .HeldValues(metadata?.XMPHierarchicalSubject)
            ?.Select(MediaUtilities.SwapLevelSeparator)
            .ToArray()
        ?? MediaUtilities.HeldValues(metadata?.XMPSubject)
        ?? MediaUtilities.HeldValues(metadata?.XMPKeywords)
        ?? [];
}
