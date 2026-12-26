namespace PhotoCleaner;

// Holds a free output name, and the name of its sidecar, until the finished files move over them.
// Creating the empty file is the final arbiter, between processes as well as threads.
internal sealed class NameClaim : IDisposable
{
    private readonly List<string> _placeholders = [];

    private NameClaim(string mediaFile) => MediaFile = mediaFile;

    internal string MediaFile { get; }

    internal string SidecarFile => Sidecar.NameFor(MediaFile);

    // Returns null when another writer holds one of the names.
    internal static NameClaim? TryTake(string mediaFile, bool withSidecar)
    {
        NameClaim claim = new(mediaFile);
        bool taken = false;
        try
        {
            taken =
                claim.TryCreate(mediaFile) && (!withSidecar || claim.TryCreate(claim.SidecarFile));
            return taken ? claim : null;
        }
        finally
        {
            if (!taken)
            {
                claim.Dispose();
            }
        }
    }

    // Creates an empty file for a caller that writes into it, and deletes it unless it moved away.
    // Another process can hold the first name, or a killed run left it, so neither is ever reused.
    // The number goes last, since ExifTool finds the source of a conversion by the name before the extension.
    internal static string CreateTemporary(string requestedFile)
    {
        string file = requestedFile;
        for (int number = 1; ; number++)
        {
            // A sidecar left under the name would follow the new file.
            string? sidecar = Sidecar.Find(file);
            if (sidecar is null)
            {
                using NameClaim? claim = TryTake(file, false);
                if (claim is not null)
                {
                    claim.Keep();
                    return file;
                }
            }
            foreach (string? holder in new[] { file, sidecar }.Where(File.Exists))
            {
                Log.Warning(
                    "Leaving '{FilePath}', which another run is writing or a stopped run left behind. "
                        + "Delete it once no other run is active",
                    holder
                );
            }
            file = $"{requestedFile}_{number}";
        }
    }

    // The finished file has to be on the volume of the name, since File.Move copies between volumes.
    internal void Place(string finishedFile, string claimedName)
    {
        File.Move(finishedFile, claimedName, true);
        _ = _placeholders.Remove(claimedName);
    }

    // Returns false when the file is on another volume, which leaves it and the claim as they were.
    internal bool TryPlaceMedia(string finishedFile)
    {
        if (!MediaUtilities.TryRename(finishedFile, MediaFile))
        {
            return false;
        }

        _ = _placeholders.Remove(MediaFile);
        return true;
    }

    // For a caller that writes into the empty files itself.
    internal void Keep() => _placeholders.Clear();

    // A rename on a network share can land and still report a failure, so only an empty file is deleted.
    public void Dispose()
    {
        foreach (string placeholder in _placeholders.Where(MediaUtilities.IsEmptyFile))
        {
            MediaUtilities.RemoveTemporaryFile(placeholder);
        }
        _placeholders.Clear();
    }

    private bool TryCreate(string path)
    {
        try
        {
            using FileStream placeholder = new(path, FileMode.CreateNew, FileAccess.Write);
        }
        catch (IOException) when (File.Exists(path))
        {
            return false;
        }

        _placeholders.Add(path);
        return true;
    }
}
