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
    Func<string, FileTrace, CancellationToken, Task<ProcessTask.ProcessOutcome>> processFile,
    RunReport? report = null
)
{
    // A misnamed transport stream with LATM audio takes four: a rename, an MKV remux, an MP4 remux, and the final check.
    internal const int MaxPasses = 10;

    private readonly record struct QueuedFile(string Path, FileTrace Trace, int Pass);

    private readonly int[] _counts = new int[Enum.GetValues<ProcessTask.ProcessResult>().Length];

    // A live video is judged against its still, so every other file of the stem settles first.
    private static readonly Comparer<string> s_groupOrder = Comparer<string>.Create(
        (left, right) =>
            IsLiveVideo(left) == IsLiveVideo(right) ? string.CompareOrdinal(left, right)
            : IsLiveVideo(left) ? 1
            : -1
    );

    // Takes each file as the path to start from and its trace.
    internal async Task<ProcessTotals> ExecuteAsync(
        IEnumerable<KeyValuePair<string, FileTrace>> files,
        CancellationToken cancellationToken
    )
    {
        List<QueuedFile> queue = [.. files.Select(file => new QueuedFile(file.Key, file.Value, 1))];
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
        SortedDictionary<string, QueuedFile> pending = [with(s_groupOrder)];
        foreach (QueuedFile file in group)
        {
            pending[file.Path] = file;
        }

        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            (string fileName, QueuedFile file) = pending.First();
            _ = pending.Remove(fileName);

            ProcessTask.ProcessOutcome outcome = await ExecuteFileAsync(
                    fileName,
                    file.Trace,
                    cancellationToken
                )
                .ConfigureAwait(false);
            if (outcome.RerunPath is not { } rerunPath)
            {
                await CompleteAsync(file.Trace, outcome, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (file.Pass >= MaxPasses)
            {
                Log.Error(
                    "Stopped after {PassCount} passes, every one changed the file: '{FilePath}'",
                    file.Pass,
                    rerunPath
                );
                Record(ProcessTask.ProcessResult.Failure);
                await CompleteAsync(
                        file.Trace,
                        new(ProcessTask.ProcessResult.Failure, ReportReason.TooManyPasses),
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }
            else if (
                string.Equals(GetGroupKey(rerunPath), group.Key, StringComparison.OrdinalIgnoreCase)
            )
            {
                pending[rerunPath] = new(rerunPath, file.Trace, file.Pass + 1);
            }
            else
            {
                otherStems.Add(new(rerunPath, file.Trace, file.Pass + 1));
            }
        }
    }

    private Task CompleteAsync(
        FileTrace trace,
        ProcessTask.ProcessOutcome outcome,
        CancellationToken cancellationToken
    )
    {
        // A pass with nothing left to do ends a file that was changed before it.
        // An unsupported file can have been renamed too, since that is how case variants are told apart.
        ReportReason reason = outcome.Reason
            is ReportReason.NothingToDo
                or ReportReason.AlreadyProcessed
                or ReportReason.UnsupportedExtension
            ? trace.Change ?? outcome.Reason
            : outcome.Reason;
        ReportOutcome reported =
            reason is ReportReason.Renamed or ReportReason.Converted ? ReportOutcome.Modified
            : reason is ReportReason.MissingFile ? ReportOutcome.Skipped
            : outcome.Result switch
            {
                ProcessTask.ProcessResult.Success => ReportOutcome.Unchanged,
                ProcessTask.ProcessResult.Failure => ReportOutcome.Failed,
                ProcessTask.ProcessResult.Deleted => ReportOutcome.Deleted,
                ProcessTask.ProcessResult.Reprocess => ReportOutcome.Modified,
                ProcessTask.ProcessResult.Modified => ReportOutcome.Modified,
                ProcessTask.ProcessResult.UnknownExtension => ReportOutcome.Ignored,
                ProcessTask.ProcessResult.Skipped => ReportOutcome.Skipped,
                ProcessTask.ProcessResult.Invalid => ReportOutcome.Invalid,
                _ => throw new NotImplementedException(),
            };
        return report is null
            ? Task.CompletedTask
            : report.CompleteAsync(trace, reported, reason, outcome.Match, cancellationToken);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Per-file catch-all logs the file path and continues processing remaining files"
    )]
    private async Task<ProcessTask.ProcessOutcome> ExecuteFileAsync(
        string fileName,
        FileTrace trace,
        CancellationToken cancellationToken
    )
    {
        Log.Information("Processing '{FilePath}'", fileName);
        try
        {
            ProcessTask.ProcessOutcome outcome = await processFile(
                    fileName,
                    trace,
                    cancellationToken
                )
                .ConfigureAwait(false);
            Record(outcome.Result);
            return outcome;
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
            trace.Output = null;
            return new(ProcessTask.ProcessResult.Success, ReportReason.MissingFile);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to process '{FilePath}'", fileName);
            Record(ProcessTask.ProcessResult.Failure);
            return new(ProcessTask.ProcessResult.Failure, ReportReason.UnexpectedError);
        }
    }

    private void Record(ProcessTask.ProcessResult result) =>
        Interlocked.Increment(ref _counts[(int)result]);

    private int Count(ProcessTask.ProcessResult result) => _counts[(int)result];
}
