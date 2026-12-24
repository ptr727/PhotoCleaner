using System.Collections.Concurrent;

namespace PhotoCleaner;

internal sealed class ProcessCommand(
    CommandLine.Options options,
    CancellationToken killToken,
    CancellationToken cancellationToken
)
{
    private ConcurrentBag<string> _fileNames = [];
    private readonly SkippedExtensionTracker _skippedExtensions = new();

    // Outputs this run converted, each with the marker its original's backup carries.
    private readonly ConcurrentDictionary<string, string> _convertedOutputs = new(
        StringComparer.Ordinal
    );
    private int _failedCount;
    private int _invalidCount;
    private int _deletedCount;
    private int _modifiedCount;
    private int _skippedCount;
    private int _totalCount;

    internal async Task<int> ExecuteAsync() =>
        await CommandRunner
            .RunAsync("Processing", async () =>
            {
                await TrashDatabaseScope
                    .RunAsync(
                        options.TrashDbFile,
                        async trashDatabase =>
                            await DatabaseScope
                                .RunAsync(
                                    options.DbFile,
                                    async database =>
                                    {
                                        if (options.ImageHash)
                                        {
                                            trashDatabase?.WarnIfImageHashMissing();
                                        }

                                        // Rename duplicate mixed case files
                                        bool foundConflicts = true;
                                        while (foundConflicts)
                                        {
                                            (IReadOnlyList<string> files, _totalCount) =
                                                FileEnumerator.Enumerate(
                                                    options.Path,
                                                    options.Threads,
                                                    cancellationToken
                                                );
                                            _fileNames = [.. files];
                                            foundConflicts = FixCaseConflicts() && !options.DryRun;
                                        }

                                        // Phase one catalogs every file, so phase two can pair by the database.
                                        // A video is then never judged before its still has been seen.
                                        if (database is not null)
                                        {
                                            await CatalogAsync(database).ConfigureAwait(false);
                                        }

                                        // Phase two processes the files
                                        while (!_fileNames.IsEmpty)
                                        {
                                            await ExecuteProcessAsync(database, trashDatabase)
                                                .ConfigureAwait(false);
                                        }
                                    },
                                    dryRun: options.DryRun,
                                    killToken: killToken,
                                    cancellationToken: cancellationToken
                                )
                                .ConfigureAwait(false),
                        readOnly: true,
                        cancellationToken: cancellationToken
                    )
                    .ConfigureAwait(false);

                Log.Information("Total {TotalCount} files", _totalCount);

                _skippedExtensions.LogWarnings();

                if (options.DeleteEmpty)
                {
                    int deletedDirs = DirectoryCleaner.DeleteEmptyDirectories(
                        options.Path,
                        options.DryRun
                    );
                    Log.Information("Deleted {DeletedDirCount} empty directories", deletedDirs);
                }

                Log.Information("Skipped {SkippedCount} already processed files", _skippedCount);
                Log.Information("Modified {ModifiedCount} files", _modifiedCount);
                Log.Information("Deleted {DeletedCount} files", _deletedCount);
                Log.Information("Invalid {InvalidCount} files", _invalidCount);
                Log.Information("Failed {FailedCount} files", _failedCount);

                return _failedCount > 0 || _invalidCount > 0 ? ExitCode.Failed : ExitCode.Success;
            })
            .ConfigureAwait(false);

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Per-file catch-all logs the file path and continues processing remaining files"
    )]
    private async Task ExecuteProcessAsync(Database? database, TrashDatabase? trashDatabase)
    {
        // Files sharing a stem are never processed in parallel.
        // Otherwise one thread could delete or rename a file another thread is reading.
        ConcurrentBag<string> deferred = FixExtensionConflicts();

        ConcurrentBag<string> reProcessNames = [];
        Log.Information("Processing {FileCount} files", _fileNames.Count);
        await Parallel
            .ForEachAsync(
                _fileNames,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = options.Threads,
                    CancellationToken = cancellationToken,
                },
                async (fileName, ct) =>
                {
                    Log.Information("Processing '{FilePath}'", fileName);
                    try
                    {
                        switch (
                            await ProcessTask
                                .ExecuteAsync(
                                    options,
                                    new FileInfo(fileName),
                                    database,
                                    trashDatabase,
                                    reProcessNames,
                                    _skippedExtensions,
                                    _convertedOutputs,
                                    killToken,
                                    ct
                                )
                                .ConfigureAwait(false)
                        )
                        {
                            case ProcessTask.ProcessResult.Failure:
                                _ = Interlocked.Increment(ref _failedCount);
                                break;
                            case ProcessTask.ProcessResult.Invalid:
                                _ = Interlocked.Increment(ref _invalidCount);
                                break;
                            case ProcessTask.ProcessResult.Deleted:
                                _ = Interlocked.Increment(ref _deletedCount);
                                break;
                            case ProcessTask.ProcessResult.Modified:
                            case ProcessTask.ProcessResult.Reprocess:
                                _ = Interlocked.Increment(ref _modifiedCount);
                                break;
                            case ProcessTask.ProcessResult.Skipped:
                                _ = Interlocked.Increment(ref _skippedCount);
                                break;
                            case ProcessTask.ProcessResult.UnknownExtension:
                            case ProcessTask.ProcessResult.Success:
                            default:
                                break;
                        }
                    }
                    catch (Exception ex)
                        when (ex is FileNotFoundException or DirectoryNotFoundException)
                    {
                        // Process is the only command that rewrites the tree it walks as it goes.
                        // A missing name is usually its own earlier rename rather than a fault.
                        // It could equally be an external deletion, and the two are not cheaply told apart.
                        // So this neither fails the run nor claims to know which one happened.
                        // Import and verify both count a missing file as failed instead.
                        // Neither modifies its input, so there a vanished file can only be external.
                        // Matching the exception alone keeps a permission error out of this branch.
                        // Information rather than debug, so the run records why the file is gone.
                        Log.Information(
                            "File no longer exists during processing: '{FilePath}'",
                            fileName
                        );
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        Log.Error(ex, "Failed to process '{FilePath}'", fileName);
                        _ = Interlocked.Increment(ref _failedCount);
                    }
                }
            )
            .ConfigureAwait(false);

        // Merge deferred extension-conflict files for the next iteration
        foreach (string deferredFile in deferred)
        {
            reProcessNames.Add(deferredFile);
        }

        if (reProcessNames.IsEmpty)
        {
            _fileNames.Clear();
        }
        else
        {
            Log.Information("Adding {ReprocessCount} files for reprocessing", reProcessNames.Count);
            _fileNames = reProcessNames;
        }
    }

    private async Task CatalogAsync(Database database)
    {
        List<string> mediaFiles =
        [
            .. _fileNames.Where(file =>
                MediaUtilities.SupportedExtensions.Contains(Path.GetExtension(file))
            ),
        ];
        Log.Information("Cataloging {FileCount} files", mediaFiles.Count);
        IndexTask indexTask = new(options, database, _skippedExtensions, killToken: killToken);
        (int inserted, int updated, int unchanged, _, int failed) = await indexTask
            .ExecuteAsync(mediaFiles, cancellationToken)
            .ConfigureAwait(false);
        Log.Information(
            "Cataloged {InsertedCount} new, {UpdatedCount} updated, {UnchangedCount} unchanged, {FailedCount} failed",
            inserted,
            updated,
            unchanged,
            failed
        );
    }

    private bool FixCaseConflicts()
    {
        Dictionary<string, List<string>> fileNameMap = new(
            _fileNames.Count,
            StringComparer.OrdinalIgnoreCase
        );
        foreach (string fileName in _fileNames)
        {
            if (!fileNameMap.TryGetValue(fileName, out List<string>? value))
            {
                fileNameMap[fileName] = [fileName];
            }
            else
            {
                value.Add(fileName);
            }
        }

        bool foundConflicts = false;
        foreach (List<string> files in fileNameMap.Values.Where(values => values.Count > 1))
        {
            foundConflicts = true;
            RenamedMixedCaseFiles(files);
        }

        return foundConflicts;
    }

    private ConcurrentBag<string> FixExtensionConflicts()
    {
        (ConcurrentBag<string> filtered, ConcurrentBag<string> deferred) = SplitExtensionConflicts(
            _fileNames
        );
        _fileNames = filtered;
        return deferred;
    }

    internal static (
        ConcurrentBag<string> kept,
        ConcurrentBag<string> deferred
    ) SplitExtensionConflicts(ConcurrentBag<string> fileNames)
    {
        // Media files are grouped by directory and stem, keeping one per group and deferring the rest.
        // Non-media files bypass conflict detection, since ProcessTask skips them and they cannot race.
        ConcurrentBag<string> filtered = [];
        ConcurrentBag<string> deferred = [];
        Dictionary<string, List<string>> stemMap = new(
            fileNames.Count,
            StringComparer.OrdinalIgnoreCase
        );
        foreach (string fileName in fileNames)
        {
            if (!MediaUtilities.SupportedExtensions.Contains(Path.GetExtension(fileName)))
            {
                filtered.Add(fileName);
                continue;
            }
            string stem = Path.Combine(
                Path.GetDirectoryName(fileName) ?? string.Empty,
                Path.GetFileNameWithoutExtension(fileName)
            );
            if (!stemMap.TryGetValue(stem, out List<string>? group))
            {
                stemMap[stem] = [fileName];
            }
            else
            {
                group.Add(fileName);
            }
        }

        foreach (KeyValuePair<string, List<string>> entry in stemMap)
        {
            filtered.Add(entry.Value[0]);
            if (entry.Value.Count > 1)
            {
                Log.Information(
                    "Deferring {DeferCount} extension conflict(s) for stem '{Stem}'",
                    entry.Value.Count - 1,
                    entry.Key
                );
                for (int i = 1; i < entry.Value.Count; i++)
                {
                    deferred.Add(entry.Value[i]);
                }
            }
        }

        return (filtered, deferred);
    }

    private void RenamedMixedCaseFiles(List<string> files)
    {
        Log.Warning("Found {FileCount} case variants of file: '{FilePath}'", files.Count, files[0]);
        int counter = 1;
        foreach (string file in files)
        {
            string uniqueFileName = GetUniqueFileName(file, ref counter);
            Log.Warning("Renaming '{SourcePath}' to '{DestinationPath}'", file, uniqueFileName);
            if (!options.DryRun)
            {
                File.Move(file, uniqueFileName, false);
            }
        }
    }

    internal static string GetUniqueFileName(string fileName, ref int counter)
    {
        string directory = Path.GetDirectoryName(fileName) ?? string.Empty;
        string name = Path.GetFileNameWithoutExtension(fileName);
        string extension = Path.GetExtension(fileName);

        string uniqueFileName = Path.Combine(directory, $"{name}_{counter}{extension}");
        counter++;
        while (File.Exists(uniqueFileName))
        {
            counter++;
            uniqueFileName = Path.Combine(directory, $"{name}_{counter}{extension}");
        }
        return uniqueFileName;
    }
}
