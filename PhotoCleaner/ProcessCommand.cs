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

    // Each file by the path it has now, so a file renamed before the passes keeps its source.
    private readonly Dictionary<string, FileTrace> _traces = [with(StringComparer.Ordinal)];

    internal async Task<int> ExecuteAsync() =>
        await CommandRunner
            .RunAsync("Processing", async () =>
            {
                RunReport report = new(RunReport.ProcessCommand, options);
                await report.PrepareAsync(killToken, cancellationToken).ConfigureAwait(false);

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
                                            foreach (string fileName in _fileNames)
                                            {
                                                _ = _traces.TryAdd(
                                                    fileName,
                                                    new(fileName) { Output = fileName }
                                                );
                                            }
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
                                            (fileName, trace, ct) =>
                                                ProcessTask.ExecuteAsync(
                                                    options,
                                                    new FileInfo(fileName),
                                                    database,
                                                    trashDatabase,
                                                    _runState,
                                                    trace,
                                                    killToken,
                                                    ct
                                                ),
                                            report
                                        )
                                            .ExecuteAsync(_traces, cancellationToken)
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
                await report.WriteAsync(killToken, cancellationToken).ConfigureAwait(false);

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
            FileTrace trace = _traces[file];
            if (!options.DryRun)
            {
                // An XMP file beside an unsupported type is in the list as a file of its own, so it stays.
                if (Sidecar.Find(file) is { } sidecar && _traces.ContainsKey(sidecar))
                {
                    File.Move(file, uniqueFileName, false);
                }
                else
                {
                    Sidecar.MoveWithFile(file, uniqueFileName);
                }
                _ = _traces.Remove(file);
                _traces[uniqueFileName] = trace;
            }
            trace.SetRenamed(uniqueFileName);
            _ = trace.Warnings.Add(ReportWarning.NameTaken);
        }
    }

    internal static string GetUniqueFileName(string fileName, ref int counter)
    {
        string directory = Path.GetDirectoryName(fileName) ?? string.Empty;
        string name = Path.GetFileNameWithoutExtension(fileName);
        string extension = Path.GetExtension(fileName);

        string uniqueFileName;
        do
        {
            uniqueFileName = Path.Combine(directory, $"{name}_{counter}{extension}");
            counter++;
        } while (Sidecar.IsNameTaken(uniqueFileName));
        return uniqueFileName;
    }
}
