namespace PhotoCleaner;

internal sealed class ProcessCommand(
    CommandLine.Options options,
    CancellationToken killToken,
    CancellationToken cancellationToken
)
{
    private IReadOnlyList<string> _fileNames = [];
    private readonly ProcessRunState _runState = new();
    private ProcessTotals _totals = new(0, 0, 0, 0, 0);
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
                                            (_fileNames, _totalCount) = FileEnumerator.Enumerate(
                                                options.Path,
                                                options.Threads,
                                                cancellationToken
                                            );
                                            foundConflicts = FixCaseConflicts() && !options.DryRun;
                                        }

                                        // Phase one catalogs every file, so phase two can pair by the database.
                                        // A video is then never judged before its still has been seen.
                                        if (database is not null)
                                        {
                                            await CatalogAsync(database).ConfigureAwait(false);
                                        }

                                        // Phase two processes the files
                                        _totals = await new ProcessDispatcher(
                                            options.Threads,
                                            (fileName, ct) =>
                                                ProcessTask.ExecuteAsync(
                                                    options,
                                                    new FileInfo(fileName),
                                                    database,
                                                    trashDatabase,
                                                    _runState,
                                                    killToken,
                                                    ct
                                                )
                                        )
                                            .ExecuteAsync(_fileNames, cancellationToken)
                                            .ConfigureAwait(false);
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

                _runState.SkippedExtensions.LogWarnings();

                if (options.DeleteEmpty)
                {
                    int deletedDirs = DirectoryCleaner.DeleteEmptyDirectories(
                        options.Path,
                        options.DryRun
                    );
                    Log.Information("Deleted {DeletedDirCount} empty directories", deletedDirs);
                }

                Log.Information("Skipped {SkippedCount} already processed files", _totals.Skipped);
                Log.Information("Modified {ModifiedCount} files", _totals.Modified);
                Log.Information("Deleted {DeletedCount} files", _totals.Deleted);
                Log.Information("Invalid {InvalidCount} files", _totals.Invalid);
                Log.Information("Failed {FailedCount} files", _totals.Failed);

                return _totals.Failed > 0 || _totals.Invalid > 0
                    ? ExitCode.Failed
                    : ExitCode.Success;
            })
            .ConfigureAwait(false);

    private async Task CatalogAsync(Database database)
    {
        List<string> mediaFiles =
        [
            .. _fileNames.Where(file =>
                MediaUtilities.SupportedExtensions.Contains(Path.GetExtension(file))
            ),
        ];
        Log.Information("Cataloging {FileCount} files", mediaFiles.Count);
        IndexTask indexTask = new(
            options,
            database,
            _runState.SkippedExtensions,
            killToken: killToken
        );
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
        while (MediaUtilities.ExistsIgnoringCase(uniqueFileName))
        {
            counter++;
            uniqueFileName = Path.Combine(directory, $"{name}_{counter}{extension}");
        }
        return uniqueFileName;
    }
}
