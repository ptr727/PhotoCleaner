using System.Collections.Concurrent;

namespace PhotoCleaner;

internal sealed record ProcessTotals(
    int Skipped,
    int Modified,
    int Deleted,
    int Invalid,
    int Failed
);

internal sealed class ProcessDispatcher(
    int threads,
    Func<string, CancellationToken, Task<ProcessTask.ProcessOutcome>> processFile
)
{
    // A misnamed transport stream with LATM audio takes four: a rename, an MKV remux, an MP4 remux, and the final check.
    internal const int MaxPasses = 10;

    private readonly record struct QueuedFile(string Path, int Pass);

    private readonly int[] _counts = new int[Enum.GetValues<ProcessTask.ProcessResult>().Length];

    // A live video is judged against its still, so every other file of the stem settles first.
    private static readonly Comparer<string> s_groupOrder = Comparer<string>.Create(
        (left, right) =>
            IsLiveVideo(left) == IsLiveVideo(right) ? string.CompareOrdinal(left, right)
            : IsLiveVideo(left) ? 1
            : -1
    );

    internal async Task<ProcessTotals> ExecuteAsync(
        IEnumerable<string> fileNames,
        CancellationToken cancellationToken
    )
    {
        List<QueuedFile> queue = [.. fileNames.Select(fileName => new QueuedFile(fileName, 1))];
        while (queue.Count > 0)
        {
            Log.Information("Processing {FileCount} files", queue.Count);
            ConcurrentBag<QueuedFile> otherStems = [];
            await Parallel
                .ForEachAsync(
                    queue.GroupBy(file => GetGroupKey(file.Path), StringComparer.OrdinalIgnoreCase),
                    new ParallelOptions
                    {
                        MaxDegreeOfParallelism = threads,
                        CancellationToken = cancellationToken,
                    },
                    async (group, ct) =>
                        await ExecuteGroupAsync(group, otherStems, ct).ConfigureAwait(false)
                )
                .ConfigureAwait(false);

            // An output that took another stem's name waits, since that stem's own flow may still be running.
            queue = [.. otherStems];
        }

        return new(
            Skipped: Count(ProcessTask.ProcessResult.Skipped),
            Modified: Count(ProcessTask.ProcessResult.Modified)
                + Count(ProcessTask.ProcessResult.Reprocess),
            Deleted: Count(ProcessTask.ProcessResult.Deleted),
            Invalid: Count(ProcessTask.ProcessResult.Invalid),
            Failed: Count(ProcessTask.ProcessResult.Failure)
        );
    }

    // Every trailing media extension is dropped, so photo.jpg.heic is grouped under the name its rename takes.
    // Without --db a video named IMG_1234_HEVC reads the still IMG_1234, so both belong to one group.
    internal static string GetGroupKey(string fileName)
    {
        ProcessTask.GetFileMediaExtension(fileName, out string baseName, out _);
        return baseName.EndsWith(ProcessTask.HevcSuffix, StringComparison.OrdinalIgnoreCase)
            ? baseName[..^ProcessTask.HevcSuffix.Length]
            : baseName;
    }

    private static bool IsLiveVideo(string fileName) =>
        ProcessTask.s_liveVideoExtensions.Contains(Path.GetExtension(fileName));

    private async Task ExecuteGroupAsync(
        IGrouping<string, QueuedFile> group,
        ConcurrentBag<QueuedFile> otherStems,
        CancellationToken cancellationToken
    )
    {
        SortedDictionary<string, int> pending = [with(s_groupOrder)];
        foreach (QueuedFile file in group)
        {
            pending[file.Path] = file.Pass;
        }

        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            (string fileName, int pass) = pending.First();
            _ = pending.Remove(fileName);

            string? rerunPath = await ExecuteFileAsync(fileName, cancellationToken)
                .ConfigureAwait(false);
            if (rerunPath is null)
            {
                continue;
            }

            if (pass >= MaxPasses)
            {
                Log.Error(
                    "Stopped after {PassCount} passes, every one changed the file: '{FilePath}'",
                    pass,
                    rerunPath
                );
                Record(ProcessTask.ProcessResult.Failure);
            }
            else if (
                string.Equals(GetGroupKey(rerunPath), group.Key, StringComparison.OrdinalIgnoreCase)
            )
            {
                pending[rerunPath] = pass + 1;
            }
            else
            {
                otherStems.Add(new(rerunPath, pass + 1));
            }
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Per-file catch-all logs the file path and continues processing remaining files"
    )]
    private async Task<string?> ExecuteFileAsync(
        string fileName,
        CancellationToken cancellationToken
    )
    {
        Log.Information("Processing '{FilePath}'", fileName);
        try
        {
            ProcessTask.ProcessOutcome outcome = await processFile(fileName, cancellationToken)
                .ConfigureAwait(false);
            Record(outcome.Result);
            return outcome.RerunPath;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // Process is the only command that rewrites the tree it walks as it goes.
            // A missing name is usually its own earlier rename rather than a fault.
            // It could equally be an external deletion, and the two are not cheaply told apart.
            // So this neither fails the run nor claims to know which one happened.
            // Import and verify both count a missing file as failed instead.
            // Neither modifies its input, so there a vanished file can only be external.
            // Matching the exception alone keeps a permission error out of this branch.
            // Information rather than debug, so the run records why the file is gone.
            Log.Information("File no longer exists during processing: '{FilePath}'", fileName);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to process '{FilePath}'", fileName);
            Record(ProcessTask.ProcessResult.Failure);
        }

        return null;
    }

    private void Record(ProcessTask.ProcessResult result) =>
        Interlocked.Increment(ref _counts[(int)result]);

    private int Count(ProcessTask.ProcessResult result) => _counts[(int)result];
}
