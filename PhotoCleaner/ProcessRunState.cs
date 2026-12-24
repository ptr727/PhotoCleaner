using System.Collections.Concurrent;

namespace PhotoCleaner;

internal sealed class ProcessRunState
{
    private readonly ConcurrentDictionary<string, byte> _reservedNames = new(
        StringComparer.OrdinalIgnoreCase
    );

    internal SkippedExtensionTracker SkippedExtensions { get; } = new();

    // Outputs this run converted, each with the marker its original's backup carries.
    internal ConcurrentDictionary<string, string> ConvertedOutputs { get; } =
        new(StringComparer.Ordinal);

    // The name is reserved before it is tested, so a flow that just placed a file there is always seen.
    internal string ReserveFreeName(string requestedName, Func<string, bool> isTaken) =>
        MediaUtilities.GetUniqueFileName(requestedName, candidate =>
        {
            if (!_reservedNames.TryAdd(candidate, 0))
            {
                return true;
            }
            if (!isTaken(candidate))
            {
                return false;
            }
            ReleaseName(candidate);
            return true;
        });

    internal void ReleaseName(string name) => _ = _reservedNames.TryRemove(name, out _);
}
