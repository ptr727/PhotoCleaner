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
    internal static string CreateTemporary(string requestedFile)
    {
        while (true)
        {
            string file = FindTemporaryName(requestedFile);
            using NameClaim? claim = TryTake(file, false);
            if (claim is not null)
            {
                claim.Keep();
                return file;
            }
        }
    }

    // For a caller that creates the file itself, and starts over when another process was first.
    // Another process can hold a name, or a killed run left it, so neither is ever reused.
    // The number goes last, since ExifTool finds the source of a conversion by the name before the extension.
    internal static string FindTemporaryName(string requestedFile)
    {
        string file = requestedFile;
        for (int number = 1; ; number++)
        {
            // A sidecar left under the name would follow the new file.
            string?[] holders = [.. new[] { file, Sidecar.Find(file) }.Where(File.Exists)];
            if (holders.Length == 0)
            {
                return file;
            }

            foreach (string? holder in holders)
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

    // Tells a name that another writer took from any other failure to create the file.
    // The file itself proves nothing, since that writer can have removed it again by now.
    // Linux and macOS report EEXIST, for a folder too, and Windows reports ERROR_FILE_EXISTS.
    internal static bool IsNameTaken(IOException failure, string path) =>
        failure.HResult == (OperatingSystem.IsWindows() ? unchecked((int)0x80070050) : 17)
        && !Directory.Exists(path);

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
        catch (IOException ex) when (IsNameTaken(ex, path))
        {
            return false;
        }

        _placeholders.Add(path);
        return true;
    }
}
