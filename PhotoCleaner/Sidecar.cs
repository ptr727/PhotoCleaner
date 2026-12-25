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
    internal static bool IsSidecar(string path)
    {
        if (!string.Equals(Path.GetExtension(path), Extension, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string mediaFile = path[..^Extension.Length];
        return MediaUtilities.SupportedExtensions.Contains(Path.GetExtension(mediaFile))
            && File.Exists(mediaFile);
    }

    // ExifTool reports a sidecar cut short as a warning, and a text file under this name as another type.
    internal static bool IsReadable(ExifToolJson metadata) =>
        metadata.FileType == "XMP"
        && metadata.ExifToolWarning?.StartsWith("XMP format error", StringComparison.Ordinal)
            != true;

    // A photo manager reads a date or tag in the sidecar ahead of the one in the media file.
    internal static bool HoldsDate(ExifToolJson? metadata) =>
        metadata?.GetRecordedDateString() is not null;

    internal static bool HoldsTags(ExifToolJson? metadata) =>
        new[]
        {
            metadata?.XMPTagsList,
            metadata?.XMPHierarchicalSubject,
            metadata?.XMPSubject,
            metadata?.XMPKeywords,
        }.Any(values => MediaUtilities.HeldValues(values) is not null);
}
