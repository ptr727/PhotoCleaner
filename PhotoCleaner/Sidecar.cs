namespace PhotoCleaner;

// An XMP file beside a media file, for the date and tags that the media file itself cannot hold.
// It carries the whole media name, so an image and a video with one base name never share it.
internal static class Sidecar
{
    internal const string Extension = ".xmp";

    internal static string NameFor(string mediaFile) => mediaFile + Extension;

    // Returns the sidecar as it is named on disk, since another tool can write the extension in capitals.
    internal static string? Find(string mediaFile) =>
        new[] { NameFor(mediaFile), mediaFile + ".XMP" }.FirstOrDefault(File.Exists);

    // A sidecar belongs to its media file, so no command takes it as a file of its own.
    // One that Find() would miss, such as clip.avi.Xmp on Linux, is listed instead of ignored.
    internal static bool IsSidecar(string path)
    {
        if (!string.Equals(Path.GetExtension(path), Extension, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string mediaFile = path[..^Extension.Length];
        return (
                MediaUtilities.SupportedExtensions.Contains(Path.GetExtension(mediaFile))
                || UndoTask.IsUndoableBackup(mediaFile)
            )
            && File.Exists(mediaFile)
            && MediaUtilities.PathComparer.Equals(Find(mediaFile), path);
    }

    // A name that only a sidecar holds is taken too, since the next file there would get its values.
    internal static bool IsNameTaken(string mediaFile) =>
        MediaUtilities.ExistsIgnoringCase(mediaFile)
        || MediaUtilities.ExistsIgnoringCase(NameFor(mediaFile));

    // The sidecar goes first, and back again when its file cannot follow.
    internal static void MoveWithFile(string mediaFile, string targetFile)
    {
        string? sidecar = Find(mediaFile);
        string targetSidecar = NameFor(targetFile);
        if (sidecar is not null)
        {
            File.Move(sidecar, targetSidecar, false);
        }

        try
        {
            File.Move(mediaFile, targetFile, false);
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
