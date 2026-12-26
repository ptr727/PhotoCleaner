using System.Collections.Concurrent;

namespace PhotoCleaner;

internal sealed class ImportTask(
    CommandLine.Options options,
    Database? database,
    Database? skipDatabase,
    TrashDatabase? trashDatabase,
    SkippedExtensionTracker skippedExtensions,
    RunReport? report = null,
    CancellationToken killToken = default
)
{
    private const string DestinationPrefix = "dest:";
    private readonly ConcurrentDictionary<string, Claim> _claims = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Claim> _destinations = new(
        StringComparer.OrdinalIgnoreCase
    );

    internal string ExifToolCommand { get; init; } = "exiftool";

    internal sealed record Claim(string File)
    {
        internal TaskCompletionSource<bool> Imported { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private static readonly FrozenSet<string> s_exiftoolWriteExtensions = new[]
    {
        ".3gp",
        ".arw",
        ".cr2",
        ".dng",
        ".gif",
        ".heic",
        ".heif",
        ".jpeg",
        ".jpg",
        ".mov",
        ".mp4",
        ".nef",
        ".orf",
        ".png",
        ".psd",
        ".rw2",
        ".tif",
        ".tiff",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    internal enum ImportResult
    {
        Imported,
        Ignored,
        Skipped,
        SkippedBySkipDb,
        TrashedInImmich,
        Invalid,
        Failed,
    }

    // The match is the file that a copy equals.
    private sealed record ImportOutcome(
        ImportResult Result,
        ReportReason Reason,
        string? Match = null
    );

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Per-file catch-all logs the file path and continues processing remaining files"
    )]
    internal async Task<(
        int imported,
        int ignored,
        int skipped,
        int skipDbSkipped,
        int trashSkipped,
        int invalid,
        int failed,
        int deletedDirs
    )> ExecuteAsync(
        IReadOnlyCollection<string> allFiles,
        DirectoryInfo sourceDir,
        CancellationToken cancellationToken = default
    )
    {
        int imported = 0,
            ignored = 0,
            skipped = 0,
            skipDbSkipped = 0,
            trashSkipped = 0,
            invalid = 0,
            failed = 0;
        Log.Information("Importing {FileCount} files", allFiles.Count);
        await Parallel
            .ForEachAsync(
                allFiles,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = options.Threads,
                    CancellationToken = cancellationToken,
                },
                async (file, ct) =>
                {
                    FileTrace trace = new(file);
                    ImportOutcome outcome;
                    try
                    {
                        outcome = await ImportFileAsync(file, sourceDir, trace, ct)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        // Every failure counts, including a file missing since it was indexed.
                        // Import never renames its source, so a vanished file means the tree changed.
                        Log.Error(ex, "Failed to import '{FilePath}'", file);
                        outcome = new(ImportResult.Failed, ReportReason.UnexpectedError);
                    }

                    _ = outcome.Result switch
                    {
                        ImportResult.Imported => Interlocked.Increment(ref imported),
                        ImportResult.Ignored => Interlocked.Increment(ref ignored),
                        ImportResult.Skipped => Interlocked.Increment(ref skipped),
                        ImportResult.SkippedBySkipDb => Interlocked.Increment(ref skipDbSkipped),
                        ImportResult.TrashedInImmich => Interlocked.Increment(ref trashSkipped),
                        ImportResult.Invalid => Interlocked.Increment(ref invalid),
                        ImportResult.Failed => Interlocked.Increment(ref failed),
                        _ => throw new NotImplementedException(),
                    };
                    if (report is not null)
                    {
                        await report
                            .CompleteAsync(
                                trace,
                                ToReportOutcome(outcome.Result),
                                outcome.Reason,
                                outcome.Match,
                                ct
                            )
                            .ConfigureAwait(false);
                    }
                }
            )
            .ConfigureAwait(false);

        int deletedDirs = options.DeleteEmpty
            ? DirectoryCleaner.DeleteEmptyDirectories(options.OutPath!, options.DryRun)
            : 0;
        return (
            imported,
            ignored,
            skipped,
            skipDbSkipped,
            trashSkipped,
            invalid,
            failed,
            deletedDirs
        );
    }

    private static ReportOutcome ToReportOutcome(ImportResult result) =>
        result switch
        {
            ImportResult.Imported => ReportOutcome.Imported,
            ImportResult.Ignored => ReportOutcome.Ignored,
            ImportResult.Skipped or ImportResult.SkippedBySkipDb => ReportOutcome.Skipped,
            ImportResult.TrashedInImmich => ReportOutcome.TrashedInImmich,
            ImportResult.Invalid => ReportOutcome.Invalid,
            ImportResult.Failed => ReportOutcome.Failed,
            _ => throw new NotImplementedException(),
        };

    // A file that does not import releases its claims, and a file waiting on one of them tries again.
    // A file found in the library, or kept there after a failure, holds its claims instead, unless a cancel kept a moved file.
    private async Task<ImportOutcome> ImportFileAsync(
        string file,
        DirectoryInfo sourceDir,
        FileTrace trace,
        CancellationToken cancellationToken
    )
    {
        List<(string Key, Claim Claim)> claimed = [];
        ImportOutcome? outcome = null;
        try
        {
            outcome = await ImportFileAsync(file, sourceDir, claimed, trace, cancellationToken)
                .ConfigureAwait(false);
            return outcome;
        }
        finally
        {
            // Without its media file in the library a sidecar would describe nothing.
            if (trace is { Output: null, Sidecar: { } sidecar })
            {
                MediaUtilities.RemoveTemporaryFile(sidecar);
                trace.Sidecar = null;
            }

            ReleaseClaims(claimed, outcome?.Result == ImportResult.Imported);
        }
    }

    internal void ReleaseClaims(List<(string Key, Claim Claim)> claimed, bool imported)
    {
        // Every claim is freed before any waiter wakes, so a waiter retrying finds the name free too.
        if (!imported)
        {
            foreach ((string key, Claim claim) in claimed)
            {
                _ = ClaimsFor(key).TryRemove(new KeyValuePair<string, Claim>(key, claim));
            }
        }

        foreach ((_, Claim claim) in claimed)
        {
            _ = claim.Imported.TrySetResult(imported);
        }
    }

    private async Task<ImportOutcome> ImportFileAsync(
        string file,
        DirectoryInfo sourceDir,
        List<(string Key, Claim Claim)> claimed,
        FileTrace trace,
        CancellationToken cancellationToken
    )
    {
        Log.Information("Importing '{FilePath}'", file);

        // Skip non-media files
        if (!MediaUtilities.SupportedExtensions.Contains(Path.GetExtension(file)))
        {
            Log.Warning("Skipping non-media file: '{FilePath}'", file);
            skippedExtensions.Track(Path.GetExtension(file));
            return new(ImportResult.Ignored, ReportReason.UnsupportedExtension);
        }

        string? sha256 = null;
        string? sha1 = null;
        FileRecord? cached = null;
        ExifToolJson? meta = null;
        bool metaRead = false;
        string? imageHash = null;
        if (
            database is not null
            || skipDatabase is not null
            || trashDatabase is not null
            || options.Report is not null
        )
        {
            // ResolveHashesAsync returns cached hashes when size and mtime still match disk.
            // The cache is keyed by source path because import inserts source paths.
            cached = database is null
                ? null
                : await database.GetByPathAsync(file, cancellationToken).ConfigureAwait(false);
            Log.Debug("Hashing '{FilePath}'", file);
            (string resolvedSha256, string resolvedSha1) = await Database
                .ResolveHashesAsync(file, cached, options.Rehash, cancellationToken)
                .ConfigureAwait(false);
            sha256 = resolvedSha256;
            sha1 = resolvedSha1;
            trace.SetHashes(sha256, sha1);
            Log.Debug("File '{FilePath}' has SHA-256 '{Sha256}'", file, sha256);

            // Trash.db outlives Immich's 30-day trash retention.
            // Skipping here is the only thing preventing re-import after Immich purges its trash.
            if (trashDatabase is not null)
            {
                bool trashed = await trashDatabase
                    .Sha1ExistsAsync(sha1, cancellationToken)
                    .ConfigureAwait(false);
                if (trashed)
                {
                    Log.Information(
                        "Skipping file trashed in Immich '{FilePath}' with SHA-1 '{Sha1}'",
                        file,
                        sha1
                    );
                    return new(ImportResult.TrashedInImmich, ReportReason.TrashedByFileHash);
                }
            }

            // Check skip DB (read-only)
            if (skipDatabase is not null)
            {
                string? skipPath = await skipDatabase
                    .FindPathBySha256Async(sha256, file, cancellationToken)
                    .ConfigureAwait(false);
                if (skipPath is not null)
                {
                    Log.Information(
                        "Skipping file found in skip database '{FilePath}' with SHA-256 '{Sha256}' matching '{KnownPath}'",
                        file,
                        sha256,
                        skipPath
                    );
                    return new(
                        ImportResult.SkippedBySkipDb,
                        ReportReason.CopyInSkipDatabase,
                        skipPath
                    );
                }
            }

            // Dedup: skip files already imported (matched by source content hash).
            if (database is not null)
            {
                string? knownPath = await database
                    .FindPathBySha256Async(sha256, file, cancellationToken)
                    .ConfigureAwait(false);
                if (knownPath is not null)
                {
                    Log.Information(
                        "Skipping already imported '{FilePath}' with SHA-256 '{Sha256}' matching '{KnownPath}'",
                        file,
                        sha256,
                        knownPath
                    );
                    return new(ImportResult.Skipped, ReportReason.CopyByFileHash, knownPath);
                }
            }

            // Opt-in, since equal image data with different metadata is treated as one file.
            if (options.ImageHash && (trashDatabase is not null || database is not null))
            {
                meta = await GetFileMetaAsync(file, true, cancellationToken).ConfigureAwait(false);
                metaRead = true;
                imageHash = FileMetadata.FromExifTool(meta)?.ImageHash;
                ImportOutcome? imageHashOutcome = await CheckImageHashAsync(
                        file,
                        imageHash,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                if (imageHashOutcome is not null)
                {
                    return imageHashOutcome;
                }
            }

            // Parallel files that match each other both pass the checks above before either row exists.
            // The first to claim a hash goes on, and the rest wait for its outcome, so at most one of them imports.
            // Which of the matching files claims first depends on timing when more than one thread runs.
            // SHA-256 is always claimed before the image hash, and no file waits while holding an image hash.
            if (database is not null)
            {
                ReportReason reason = ReportReason.CopyByFileHash;
                string? claimedBy = await ClaimedByAsync(
                        "sha256:" + sha256,
                        file,
                        claimed,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                if (claimedBy is null && options.ImageHash && !string.IsNullOrEmpty(imageHash))
                {
                    reason = ReportReason.CopyByImageHash;
                    claimedBy = await ClaimedByAsync(
                            "image:" + imageHash,
                            file,
                            claimed,
                            cancellationToken
                        )
                        .ConfigureAwait(false);
                }
                if (claimedBy is not null)
                {
                    Log.Information(
                        "Skipping '{FilePath}' matching '{KnownPath}' earlier in this run",
                        file,
                        claimedBy
                    );
                    return new(ImportResult.Skipped, reason, claimedBy);
                }
            }
        }

        if (!metaRead)
        {
            meta = await GetFileMetaAsync(
                    file,
                    database is not null || options.Report is not null,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        trace.SetImageHash(FileMetadata.FromExifTool(meta)?.ImageHash);
        if (meta is null)
        {
            _ = trace.Warnings.Add(ReportWarning.MetadataUnreadable);
        }

        // Warnings are ignored on purpose, since most healthy files carry them.
        (int validateErrors, _) = ExifToolJson.ParseValidate(meta?.Validate);
        if (validateErrors > 0)
        {
            Log.Error(
                "Skipping import of '{FilePath}': exiftool validation reported {ErrorCount} error(s): {Validate} {Error}",
                file,
                validateErrors,
                meta!.Validate,
                meta.ExifToolError
            );
            return new(ImportResult.Invalid, ReportReason.ValidationErrors);
        }

        string? sourceSidecar = Sidecar.Find(file);
        ExifToolJson? sidecarMeta = sourceSidecar is null
            ? null
            : await ReadSidecarAsync(sourceSidecar, cancellationToken).ConfigureAwait(false);

        string newDateStr = string.Empty;
        ReportDateSource dateSource = ReportDateSource.Embedded;
        DateTime? newDate = options.Date;
        if (newDate is not null)
        {
            dateSource = ReportDateSource.Option;
            newDateStr = newDate.Value.ToString(
                DateFromPath.DateFormat,
                CultureInfo.InvariantCulture
            );
        }
        else if (options.DatePath && meta?.IsDateSet() != true && sidecarMeta?.IsDateSet() != true)
        {
            if (DateFromPath.InferCreatedDateBelow(sourceDir.FullName, file, ref newDateStr))
            {
                newDate = ExifToolJson.ParseDate(newDateStr)?.DateTime;
                dateSource = DateFromPath.FindSource(file);
                Log.Information(
                    "Inferred created date from path '{CreatedDate}': '{FilePath}'",
                    newDateStr,
                    file
                );
            }
            else
            {
                Log.Warning("Failed to infer date from path: '{FilePath}'", file);
            }
        }

        trace.SetDate(newDate ?? sidecarMeta?.GetDate() ?? meta?.GetDate(), dateSource);
        string requestedDest = BuildDestinationPath(file, trace.Date);
        string detectedExtension = "." + (meta?.FileTypeExtension ?? string.Empty);
        bool canWriteTags =
            MediaUtilities.IsMkv(detectedExtension)
            || s_exiftoolWriteExtensions.Contains(detectedExtension);
        if (options.Date is not null && canWriteTags)
        {
            if (meta?.GetRecordedDateString() is { } replaced)
            {
                Log.Information(
                    "Replacing created date '{ReplacedDate}' with '{CreatedDate}': '{FilePath}'",
                    replaced,
                    newDateStr,
                    file
                );
            }
            else
            {
                Log.Information(
                    "Setting created date '{CreatedDate}': '{FilePath}'",
                    newDateStr,
                    file
                );
            }
        }

        string[] pathTags = options.TagPath ? ComputePathTags(file, sourceDir) : [];
        string[] explicitTags = !string.IsNullOrEmpty(options.Tags)
            ? options.Tags.Split(
                ',',
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
            )
            : [];
        string[] requestedTags = [.. pathTags, .. explicitTags];
        string[] allTags = canWriteTags ? requestedTags : [];
        string dateToWrite = canWriteTags ? newDateStr : string.Empty;

        // A date or tag in a sidecar hides the one in the media file, so such a sidecar gets the new value too.
        string sidecarDate =
            !canWriteTags || Sidecar.HoldsDate(sidecarMeta) ? newDateStr : string.Empty;
        string[] sidecarTags = !canWriteTags || Sidecar.HoldsTags(sidecarMeta) ? requestedTags : [];
        bool writesSidecar = sidecarDate.Length > 0 || sidecarTags.Length > 0;
        bool writesMedia = dateToWrite.Length > 0 || allTags.Length > 0;

        bool hasSidecar = sourceSidecar is not null || writesSidecar;

        // A library file equal to a source that still needs a date or tags lacks them, so it does not count.
        if (
            database is not null
            && sha256 is not null
            && !writesMedia
            && await FindLibraryCopyAsync(
                    file,
                    requestedDest,
                    sha256,
                    hasSidecar,
                    cancellationToken
                )
                .ConfigureAwait(false)
                is { } libraryCopy
        )
        {
            Log.Information(
                "Skipping already imported '{FilePath}', its library file '{KnownPath}' had no database row",
                file,
                libraryCopy
            );

            // A match waiting in this run has passed the database check, so only the claims keep it out.
            KeepClaims(claimed);
            if (!options.DryRun)
            {
                await WriteRowAsync(
                        file,
                        sha256,
                        sha1,
                        cached,
                        new FileInfo(file),
                        meta,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }

            return new(ImportResult.Skipped, ReportReason.CopyInLibrary, libraryCopy);
        }

        string finalDest = ReserveDestination(requestedDest, file, claimed);
        if (allTags.Length > 0)
        {
            Log.Information(
                "Tags to apply [{Tags}] to '{FilePath}'",
                string.Join(", ", allTags),
                finalDest
            );
        }

        if (finalDest != requestedDest)
        {
            Log.Warning(
                "Destination '{RequestedPath}' exists or another file in this run holds it, using '{FinalPath}'",
                requestedDest,
                finalDest
            );
            _ = trace.Warnings.Add(ReportWarning.NameTaken);
        }

        Log.Information(
            options.Move
                ? "Moving '{SourcePath}' to '{DestinationPath}'"
                : "Copying '{SourcePath}' to '{DestinationPath}'",
            file,
            finalDest
        );
        if (writesMedia)
        {
            trace.SetRewritten();
        }
        string sidecarDest = Sidecar.NameFor(finalDest);
        if (writesSidecar)
        {
            Log.Information(
                "Writing {Values} for '{FilePath}' to its sidecar '{SidecarPath}'",
                DescribeValues(sidecarTags, sidecarDate),
                file,
                sidecarDest
            );
        }
        if (options.DryRun)
        {
            // ExifTool cannot write to some damaged sidecars, and only a trial shows which.
            if (
                sourceSidecar is not null
                && writesSidecar
                && await MediaUtilities
                    .TestExifToolWriteAsync(
                        ExifToolCommand,
                        sourceSidecar,
                        SidecarOptions(
                            sourceSidecar,
                            true,
                            sidecarDate,
                            sidecarTags,
                            sidecarMeta,
                            meta
                        ),
                        killToken,
                        cancellationToken
                    )
                    .ConfigureAwait(false)
                    is { } trialFailure
                && !AcceptSkippedWrites(file, sidecarTags, sidecarDate, trialFailure, trace)
            )
            {
                return new(ImportResult.Failed, ReportReason.UnwritableType);
            }

            trace.Sidecar = hasSidecar ? sidecarDest : null;
            trace.Output = finalDest;
            return new(ImportResult.Imported, ReportReason.New);
        }

        // FileInfo reads lazily, and a move leaves nothing at the source path to read.
        FileInfo sourceInfo = new(file);

        // A copy gets its library name last, so a kill at any point before leaves no unfinished file under it.
        string current = finalDest;
        bool sourceLeft = false;
        try
        {
            sourceInfo.Refresh();
            _ = Directory.CreateDirectory(Path.GetDirectoryName(finalDest)!);
            if (hasSidecar)
            {
                using (
                    NameClaim staged = ClaimFreeName(
                        MediaUtilities.StagedFileName(sidecarDest),
                        null,
                        false,
                        file,
                        claimed
                    )
                )
                {
                    trace.Sidecar = staged.MediaFile;
                    staged.Keep();
                }
                string? sidecarFailure = await StageSidecarAsync(
                        sourceSidecar,
                        trace.Sidecar,
                        sidecarDate,
                        sidecarTags,
                        sidecarMeta,
                        meta,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                if (sidecarFailure is not null)
                {
                    if (!AcceptSkippedWrites(file, sidecarTags, sidecarDate, sidecarFailure, trace))
                    {
                        return new(ImportResult.Failed, ReportReason.UnwritableType);
                    }

                    if (sourceSidecar is null)
                    {
                        MediaUtilities.RemoveTemporaryFile(trace.Sidecar);
                        trace.Sidecar = null;
                    }
                    else
                    {
                        await CopySidecarAsync(sourceSidecar, trace.Sidecar).ConfigureAwait(false);
                    }
                }
            }

            if (options.Move)
            {
                (finalDest, bool sourceDeleted) = await MoveIntoPlaceAsync(
                        file,
                        finalDest,
                        trace,
                        reserved => ClaimDestination(requestedDest, reserved, file, trace, claimed),
                        killToken
                    )
                    .ConfigureAwait(false);
                sourceLeft = !sourceDeleted;
                current = finalDest;
                trace.Output = finalDest;
                if (
                    !sourceLeft
                    && sourceSidecar is not null
                    && MediaUtilities.TryDeleteFile(sourceSidecar) is { } sidecarLeft
                )
                {
                    Log.Error(
                        sidecarLeft,
                        "Kept '{DestinationPath}', and failed to delete its source '{SourcePath}'",
                        trace.Sidecar,
                        sourceSidecar
                    );
                    sourceLeft = true;
                }
            }
            else
            {
                current = await CopyToTemporaryAsync(file, finalDest, killToken)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Error(
                ex,
                options.Move
                    ? "Failed to move '{SourcePath}' to '{DestinationPath}'"
                    : "Failed to copy '{SourcePath}' to '{DestinationPath}'",
                file,
                finalDest
            );
            return new(ImportResult.Failed, ReportReason.TransferFailed);
        }

        try
        {
            if (!options.Move && writesMedia)
            {
                current = StageForWrites(current, finalDest, detectedExtension, file, claimed);
            }

            Task<string?> WriteToAsync(string path) =>
                WriteMetadataAsync(
                    file,
                    path,
                    detectedExtension,
                    dateToWrite,
                    allTags,
                    meta,
                    trace,
                    cancellationToken
                );
            string? failedWrite =
                options.Move
                && writesMedia
                && (
                    MediaUtilities.IsMkv(detectedExtension)
                    || !MediaUtilities.IsWritableAs(current, detectedExtension)
                )
                    ? await WriteThroughCopyAsync(
                            file,
                            current,
                            detectedExtension,
                            WriteToAsync,
                            claimed
                        )
                        .ConfigureAwait(false)
                    : await WriteToAsync(current).ConfigureAwait(false);

            // A moved file can be the only copy, so it stays and keeps the source time.
            if (failedWrite is null || options.Move)
            {
                string? timeFailure = RestoreSourceTime(file, current, sourceInfo.LastWriteTimeUtc);
                failedWrite ??= timeFailure;
            }

            if (!options.Move)
            {
                if (failedWrite is not null)
                {
                    _ = RemoveCopy(file, current);
                    return new(ImportResult.Failed, ReportReason.MetadataWriteFailed);
                }

                await FlushAsync(trace.Sidecar, killToken).ConfigureAwait(false);
                await FlushAsync(current, killToken).ConfigureAwait(false);
                using NameClaim claim = ClaimDestination(
                    requestedDest,
                    finalDest,
                    file,
                    trace,
                    claimed
                );
                PlaceSidecar(claim, trace);
                claim.Place(current, claim.MediaFile);
                finalDest = claim.MediaFile;
                current = finalDest;
                trace.Output = finalDest;
            }

            // The file is whole and in the library, so a first stop request still lets its row land.
            await WriteRowAsync(file, sha256, sha1, cached, sourceInfo, meta, killToken)
                .ConfigureAwait(false);
            if (failedWrite is null && !sourceLeft)
            {
                return new(ImportResult.Imported, ReportReason.New);
            }

            // The row keeps a later copy of this content out of the library, as for an import.
            if (failedWrite is not null)
            {
                Log.Warning(
                    "Kept '{DestinationPath}' moved from '{SourcePath}' after the failed {What} write",
                    finalDest,
                    file,
                    failedWrite
                );
            }
            KeepClaims(claimed);
            return new(
                ImportResult.Failed,
                failedWrite is null
                    ? ReportReason.SourceNotDeleted
                    : ReportReason.MetadataWriteFailed
            );
        }
        catch (OperationCanceledException)
        {
            // A cancel after the copy removes it, and a moved file stays where it landed.
            if (!options.Move && RemoveCopy(file, current))
            {
                trace.Output = null;
            }

            throw;
        }
        catch (Exception ex)
        {
            // Done before the claims are freed, so a file waiting on them cannot import a second copy.
            // The moved file is in the library even without its row, so its claims stay held.
            if (options.Move)
            {
                Log.Error(
                    ex,
                    "Kept '{DestinationPath}' moved from '{SourcePath}' with no database row",
                    finalDest,
                    file
                );
                KeepClaims(claimed);
                return new(ImportResult.Failed, ReportReason.UnexpectedError);
            }

            // A copy left under its library name is in the library, so its claims keep a second one out.
            bool removed = RemoveCopy(file, current);
            if (removed)
            {
                trace.Output = null;
            }
            else if (current == finalDest)
            {
                Log.Error(
                    "Kept '{DestinationPath}' copied from '{SourcePath}' with no database row",
                    finalDest,
                    file
                );
                KeepClaims(claimed);
            }

            throw;
        }
    }

    // Returns the hidden name the whole copy holds while its metadata is written.
    // ExifTool picks the format to write by the extension, so the copy takes the one of its content.
    // The name is claimed, since a leftover copy can push two files onto the same next free one.
    private string StageForWrites(
        string copy,
        string destFile,
        string detectedExtension,
        string file,
        List<(string Key, Claim Claim)> claimed
    )
    {
        using NameClaim staged = ClaimFreeName(
            MediaUtilities.StagedFileName(Path.ChangeExtension(destFile, detectedExtension)),
            null,
            false,
            file,
            claimed
        );
        staged.Place(copy, staged.MediaFile);
        return staged.MediaFile;
    }

    // Returns what is missing when a write failed, which is every value, since they share the copy.
    // A moved file can be the only copy, so it keeps its name until the written copy replaces it.
    private async Task<string?> WriteThroughCopyAsync(
        string sourceFile,
        string destFile,
        string detectedExtension,
        Func<string, Task<string?>> writeAsync,
        List<(string Key, Claim Claim)> claimed
    )
    {
        const string What = "metadata";
        string? copy = null;
        bool isCleared = false;
        try
        {
            copy = await CopyToTemporaryAsync(destFile, destFile, killToken).ConfigureAwait(false);
            copy = StageForWrites(copy, destFile, detectedExtension, sourceFile, claimed);
            if (await writeAsync(copy).ConfigureAwait(false) is not null)
            {
                return What;
            }

            // Windows neither replaces nor flushes a read-only file, and the copy has the mark too.
            if (
                OperatingSystem.IsWindows()
                && File.GetAttributes(destFile).HasFlag(FileAttributes.ReadOnly)
            )
            {
                MediaUtilities.SetReadOnly(destFile, false);
                isCleared = true;
                MediaUtilities.SetReadOnly(copy, false);
            }
            await MediaUtilities
                .FlushAndRenameAsync(copy, destFile, killToken)
                .ConfigureAwait(false);
            // Another process can hold the name from here on.
            copy = null;
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _ = ReportWrite(ex.Message, What, sourceFile, destFile);
            return What;
        }
        finally
        {
            if (copy is not null)
            {
                MediaUtilities.RemoveTemporaryFile(copy);
            }
            if (isCleared && File.Exists(destFile))
            {
                MediaUtilities.SetReadOnly(destFile, true);
            }
        }
    }

    // Returns the temporary name, whose extension keeps other tools away from a part of a file.
    internal static async Task<string> CopyToTemporaryAsync(
        string sourceFile,
        string destFile,
        CancellationToken killToken
    )
    {
        while (true)
        {
            string tempFile = NameClaim.FindTemporaryName(destFile + ".temp");
            try
            {
                // File.Copy clones the file where the volume can, which a copy through streams never does.
                // It claims the name itself, since on macOS a copy onto a file deletes that file first.
                await MediaUtilities
                    .RunBlockingAsync(() => File.Copy(sourceFile, tempFile, false), killToken)
                    .ConfigureAwait(false);
                return tempFile;
            }
            catch (IOException ex) when (NameClaim.IsNameTaken(ex, tempFile))
            {
                // The file belongs to another writer, so the next name is tried.
            }
            catch
            {
                MediaUtilities.RemoveTemporaryFile(tempFile);
                throw;
            }
        }
    }

    // The copy replaces the claimed file in one step, so the name is never free in between.
    private async Task CopySidecarAsync(string sourceSidecar, string stagedSidecar)
    {
        string copy = await CopyToTemporaryAsync(sourceSidecar, stagedSidecar, killToken)
            .ConfigureAwait(false);
        try
        {
            // Windows replaces no read-only file, and an earlier copy keeps that mark of its source.
            if (OperatingSystem.IsWindows())
            {
                MediaUtilities.SetReadOnly(stagedSidecar, false);
            }
            File.Move(copy, stagedSidecar, true);
        }
        catch
        {
            MediaUtilities.RemoveTemporaryFile(copy);
            throw;
        }
    }

    // Returns the library name the file got, and whether its source is gone.
    // A move on one volume stays a single rename, since a temporary name could strand the only copy there.
    // Between volumes the source goes last, so a kill at any point leaves it or a whole library file.
    internal static async Task<(string DestFile, bool SourceDeleted)> MoveIntoPlaceAsync(
        string sourceFile,
        string destFile,
        FileTrace trace,
        Func<string, NameClaim> claimName,
        CancellationToken killToken
    )
    {
        string? stagedSidecar = trace.Sidecar;
        await FlushAsync(stagedSidecar, killToken).ConfigureAwait(false);
        using (NameClaim claim = claimName(destFile))
        {
            destFile = claim.MediaFile;
            PlaceSidecar(claim, trace);
            if (claim.TryPlaceMedia(sourceFile))
            {
                return (destFile, true);
            }

            // The copy can take minutes, and until then the library holds neither file.
            if (stagedSidecar is not null)
            {
                File.Move(claim.SidecarFile, stagedSidecar);
                trace.Sidecar = stagedSidecar;
            }
        }

        string tempFile = await CopyToTemporaryAsync(sourceFile, destFile, killToken)
            .ConfigureAwait(false);
        try
        {
            await FlushAsync(tempFile, killToken).ConfigureAwait(false);
            using NameClaim claim = claimName(destFile);
            PlaceSidecar(claim, trace);
            claim.Place(tempFile, claim.MediaFile);
            destFile = claim.MediaFile;
        }
        catch
        {
            MediaUtilities.RemoveTemporaryFile(tempFile);
            throw;
        }

        if (MediaUtilities.TryDeleteFile(sourceFile) is not { } failure)
        {
            return (destFile, true);
        }

        // The library file stays, since no check can prove that the source will still be there afterwards.
        Log.Error(
            failure,
            "Kept '{DestinationPath}', and failed to delete its source '{SourcePath}'",
            destFile,
            sourceFile
        );
        return (destFile, false);
    }

    // Returns null for a sidecar that cannot be read, which is still carried along as it is.
    private async Task<ExifToolJson?> ReadSidecarAsync(
        string sidecar,
        CancellationToken cancellationToken
    )
    {
        ExifToolJson? metadata = await GetFileMetaAsync(sidecar, false, cancellationToken)
            .ConfigureAwait(false);
        if (metadata is null || Sidecar.IsReadable(metadata))
        {
            return metadata;
        }

        Log.Warning(
            "Ignoring the date and tags of the sidecar '{SidecarPath}', which exiftool cannot read: {Error}",
            sidecar,
            metadata.ExifToolError ?? metadata.ExifToolWarning
        );
        return null;
    }

    // Returns why the values could not be written, or null once the staged sidecar holds them.
    private async Task<string?> StageSidecarAsync(
        string? sourceSidecar,
        string stagedSidecar,
        string createdDate,
        string[] tags,
        ExifToolJson? sidecarMetadata,
        ExifToolJson? mediaMetadata,
        CancellationToken cancellationToken
    )
    {
        if (sourceSidecar is not null)
        {
            await CopySidecarAsync(sourceSidecar, stagedSidecar).ConfigureAwait(false);
        }

        return createdDate.Length == 0 && tags.Length == 0
            ? null
            : await MediaUtilities
                .WriteExifToolAsync(
                    ExifToolCommand,
                    stagedSidecar,
                    SidecarOptions(
                        stagedSidecar,
                        sourceSidecar is not null,
                        createdDate,
                        tags,
                        sidecarMetadata,
                        mediaMetadata
                    ),
                    true,
                    killToken,
                    cancellationToken
                )
                .ConfigureAwait(false);
    }

    private static Action<ExifTool.Options> SidecarOptions(
        string sidecar,
        bool replacesDate,
        string createdDate,
        string[] tags,
        ExifToolJson? sidecarMetadata,
        ExifToolJson? mediaMetadata
    ) =>
        exifTool =>
        {
            if (createdDate.Length > 0)
            {
                MediaUtilities.CreateDateOptions(createdDate, sidecar, replace: replacesDate)(
                    exifTool
                );
            }
            if (tags.Length > 0)
            {
                // The first tags in a sidecar hide those in the media file.
                bool isFirstTags = !Sidecar.HoldsTags(sidecarMetadata);
                MediaUtilities.AddTags(
                    exifTool,
                    tags,
                    isFirstTags ? mediaMetadata : sidecarMetadata,
                    isFirstTags
                );
            }
        };

    private static Task FlushAsync(string? path, CancellationToken killToken) =>
        path is null
            ? Task.CompletedTask
            : MediaUtilities.RunBlockingAsync(() => MediaUtilities.FlushToDisk(path), killToken);

    // The sidecar goes first, since a kill in between must not leave a library file without its values.
    private static void PlaceSidecar(NameClaim claim, FileTrace trace)
    {
        if (trace.Sidecar is { } staged)
        {
            claim.Place(staged, claim.SidecarFile);
            trace.Sidecar = claim.SidecarFile;
        }
    }

    // Another process can take the reserved name while the file is copied, so the file can get a later one.
    private NameClaim ClaimDestination(
        string requestedDest,
        string reservedDest,
        string file,
        FileTrace trace,
        List<(string Key, Claim Claim)> claimed
    )
    {
        NameClaim claim = ClaimFreeName(
            requestedDest,
            reservedDest,
            trace.Sidecar is not null,
            file,
            claimed
        );
        if (claim.MediaFile != reservedDest)
        {
            Log.Warning(
                "Another program took '{TakenPath}' first, using '{FinalPath}' for '{SourcePath}'",
                reservedDest,
                claim.MediaFile,
                file
            );
            _ = trace.Warnings.Add(ReportWarning.NameTaken);
        }
        return claim;
    }

    // A name lost to another process stays reserved in this run, so the next try moves on.
    private NameClaim ClaimFreeName(
        string requestedName,
        string? reservedName,
        bool withSidecar,
        string file,
        List<(string Key, Claim Claim)> claimed
    )
    {
        while (true)
        {
            reservedName ??= ReserveDestination(requestedName, file, claimed);
            NameClaim? claim = NameClaim.TryTake(reservedName, withSidecar);
            if (claim is not null)
            {
                return claim;
            }
            reservedName = null;
        }
    }

    // The outer release then frees nothing.
    private void KeepClaims(List<(string Key, Claim Claim)> claimed)
    {
        ReleaseClaims(claimed, true);
        claimed.Clear();
    }

    // Returns the name of the write that failed, or null when every write landed.
    // The detected type picks the date tags, since a video named .heic takes image tags without an error.
    private async Task<string?> WriteMetadataAsync(
        string sourceFile,
        string destFile,
        string detectedExtension,
        string createdDate,
        string[] tags,
        ExifToolJson? metadata,
        FileTrace trace,
        CancellationToken cancellationToken
    )
    {
        if (MediaUtilities.IsMkv(detectedExtension))
        {
            return await WriteMkvMetadataAsync(
                    sourceFile,
                    destFile,
                    createdDate,
                    tags,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        // Write the date to destination before restoring mtime
        if (
            !string.IsNullOrEmpty(createdDate)
            && !ReportWrite(
                await WriteMergingXmpAsync(
                        () =>
                            MediaUtilities.TrySetCreateDateAsync(
                                createdDate,
                                destFile,
                                ExifToolCommand,
                                true,
                                killToken,
                                cancellationToken,
                                detectedExtension,
                                replace: options.Date is not null
                            ),
                        sourceFile,
                        destFile,
                        metadata,
                        trace,
                        cancellationToken
                    )
                    .ConfigureAwait(false),
                "created date",
                sourceFile,
                destFile
            )
        )
        {
            return "created date";
        }

        // Apply tags before restoring mtime so ExifTool does not clobber it
        if (
            tags.Length > 0
            && !ReportWrite(
                await WriteMergingXmpAsync(
                        () => ApplyTagsAsync(tags, metadata, destFile, cancellationToken),
                        sourceFile,
                        destFile,
                        metadata,
                        trace,
                        cancellationToken
                    )
                    .ConfigureAwait(false),
                "tags",
                sourceFile,
                destFile
            )
        )
        {
            return "tags";
        }

        // Refreshing a digest that was stale before would hide IPTC values newer than their XMP copies.
        return
            (createdDate.Length > 0 || tags.Length > 0)
            && metadata?.IsIptcDigestCurrent == true
            && !ReportWrite(
                await MediaUtilities
                    .RefreshIptcDigestAsync(ExifToolCommand, destFile, killToken, cancellationToken)
                    .ConfigureAwait(false),
                "IPTC digest",
                sourceFile,
                destFile
            )
            ? "IPTC digest"
            : null;
    }

    // ExifTool writes no XMP to a file that sets a property twice, as one with two XMP packets can.
    private async Task<string?> WriteMergingXmpAsync(
        Func<Task<string?>> write,
        string sourceFile,
        string destFile,
        ExifToolJson? metadata,
        FileTrace trace,
        CancellationToken cancellationToken
    )
    {
        string? failure = await write().ConfigureAwait(false);
        if (failure is null || !MediaUtilities.IsDuplicateXmp(failure))
        {
            return failure;
        }

        (string? mergeFailure, string[] lost) = await MediaUtilities
            .MergeXmpAsync(ExifToolCommand, destFile, metadata, killToken, cancellationToken)
            .ConfigureAwait(false);
        if (options.Date is not null)
        {
            // The date write that follows replaces these.
            lost = [.. lost.Where(name => !MediaUtilities.IsClearedDateTag(name.Split(':')[^1]))];
        }
        if (lost.Length > 0)
        {
            Log.Warning(
                "The XMP packets of '{SourcePath}' have different values for {Properties}, and the imported file keeps only one of each",
                sourceFile,
                lost
            );
            _ = trace.Warnings.Add(ReportWarning.ConflictingMetadata);
        }
        return mergeFailure ?? await write().ConfigureAwait(false);
    }

    // The date and the tags go in one write, and the failure returns as for an ExifTool write.
    // The write is made in place, so the file is always a copy.
    private async Task<string?> WriteMkvMetadataAsync(
        string sourceFile,
        string destFile,
        string createdDate,
        string[] tags,
        CancellationToken cancellationToken
    )
    {
        if (createdDate.Length == 0 && tags.Length == 0)
        {
            return null;
        }

        string what =
            tags.Length == 0 ? "created date"
            : createdDate.Length == 0 ? "tags"
            : "created date and tags";
        string? failure = null;
        try
        {
            // The edit is made in place, and a copy of a read-only source is read-only too.
            bool isReadOnly = File.GetAttributes(destFile).HasFlag(FileAttributes.ReadOnly);
            if (isReadOnly)
            {
                MediaUtilities.SetReadOnly(destFile, false);
            }

            await MkvMetadata
                .WriteAsync(
                    destFile,
                    createdDate,
                    tags,
                    null,
                    null,
                    options.Date is not null,
                    killToken,
                    cancellationToken
                )
                .ConfigureAwait(false);

            if (isReadOnly)
            {
                MediaUtilities.SetReadOnly(destFile, true);
            }
        }
        // A missing tool fails to start with a Win32Exception.
        catch (Exception ex)
            when (ex
                    is InvalidOperationException
                        or IOException
                        or UnauthorizedAccessException
                        or System.ComponentModel.Win32Exception
                        or System.Xml.XmlException
            )
        {
            failure = ex.Message;
        }

        return ReportWrite(failure, what, sourceFile, destFile) ? null : what;
    }

    // The row identifies the source file, not the destination.
    // Lookups are by source content hash.
    private async Task WriteRowAsync(
        string file,
        string? sha256,
        string? sha1,
        FileRecord? cached,
        FileInfo sourceInfo,
        ExifToolJson? meta,
        CancellationToken cancellationToken
    )
    {
        if (database is null || sha256 is null || sha1 is null)
        {
            return;
        }

        FileMetadata? metadata = FileMetadata.FromExifTool(meta);
        if (cached is null)
        {
            Log.Debug("Inserting source '{SourcePath}' with SHA-256 '{Sha256}'", file, sha256);
            await database
                .InsertAsync(
                    new FileRecord(
                        file,
                        sha256,
                        sha1,
                        sourceInfo.Length,
                        sourceInfo.LastWriteTimeUtc.Ticks,
                        false,
                        metadata?.ContentIdentifier,
                        metadata?.ImageHash,
                        metadata is not null
                    ),
                    cancellationToken
                )
                .ConfigureAwait(false);
            return;
        }

        Log.Debug("Updating source '{SourcePath}' with SHA-256 '{Sha256}'", file, sha256);
        await database
            .UpdateHashesAsync(
                file,
                sha256,
                sha1,
                sourceInfo.Length,
                sourceInfo.LastWriteTimeUtc.Ticks,
                metadata,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    internal async Task<string?> ClaimedByAsync(
        string key,
        string file,
        List<(string Key, Claim Claim)> claimed,
        CancellationToken cancellationToken
    )
    {
        while (true)
        {
            Claim mine = new(file);
            Claim owner = _claims.GetOrAdd(key, mine);
            if (ReferenceEquals(owner, mine))
            {
                claimed.Add((key, mine));
                return null;
            }

            if (await owner.Imported.Task.WaitAsync(cancellationToken).ConfigureAwait(false))
            {
                return owner.File;
            }
        }
    }

    // Parallel files with the same name and date would otherwise both choose one free name.
    // The name is a claim, so it is kept or freed with the file's other claims.
    // A dry run keeps it as well, so a later file picks the name a live run would.
    internal string ReserveDestination(
        string requestedDest,
        string file,
        List<(string Key, Claim Claim)> claimed
    ) =>
        MediaUtilities.GetUniqueFileName(requestedDest, candidate =>
            _destinations.ContainsKey(DestinationPrefix + candidate)
            || Sidecar.IsNameTaken(candidate)
            || !TryReserve(candidate, file, claimed)
        );

    // A kill between the rename and the row leaves a whole library file that no row names.
    private async Task<string?> FindLibraryCopyAsync(
        string file,
        string requestedDest,
        string sha256,
        bool needsSidecar,
        CancellationToken cancellationToken
    )
    {
        List<string> taken = [];
        _ = MediaUtilities.GetUniqueFileName(requestedDest, candidate =>
        {
            // A name this run holds belongs to a file whose row is on its way.
            if (_destinations.ContainsKey(DestinationPrefix + candidate))
            {
                return true;
            }

            List<string> existing = MediaUtilities.FindFilesIgnoringCase(candidate);
            taken.AddRange(existing);
            return existing.Count > 0
                || MediaUtilities.ExistsIgnoringCase(Sidecar.NameFor(candidate));
        });

        long length = new FileInfo(file).Length;
        foreach (string candidate in taken)
        {
            // The sidecar lands before its media file, so a copy without one never had these values.
            if (
                new FileInfo(candidate).Length != length
                || (needsSidecar && Sidecar.Find(candidate) is null)
            )
            {
                continue;
            }

            (string candidateSha256, _) = await Database
                .ComputeHashesAsync(candidate, cancellationToken)
                .ConfigureAwait(false);
            if (candidateSha256 == sha256)
            {
                return candidate;
            }
        }

        return null;
    }

    private ConcurrentDictionary<string, Claim> ClaimsFor(string key) =>
        key.StartsWith(DestinationPrefix, StringComparison.Ordinal) ? _destinations : _claims;

    private bool TryReserve(string path, string file, List<(string Key, Claim Claim)> claimed)
    {
        string key = DestinationPrefix + path;
        Claim mine = new(file);
        if (!_destinations.TryAdd(key, mine))
        {
            return false;
        }

        claimed.Add((key, mine));
        return true;
    }

    private async Task<ImportOutcome?> CheckImageHashAsync(
        string file,
        string? imageHash,
        CancellationToken cancellationToken
    )
    {
        if (string.IsNullOrEmpty(imageHash))
        {
            Log.Debug("No image data hash for '{FilePath}'", file);
            return null;
        }

        if (
            trashDatabase is not null
            && await trashDatabase
                .ImageHashExistsAsync(imageHash, cancellationToken)
                .ConfigureAwait(false)
        )
        {
            Log.Information(
                "Skipping file trashed in Immich '{FilePath}' with image data hash '{ImageHash}'",
                file,
                imageHash
            );
            return new(ImportResult.TrashedInImmich, ReportReason.TrashedByImageHash);
        }

        string? knownPath = database is null
            ? null
            : await database
                .FindPathByImageHashAsync(imageHash, cancellationToken)
                .ConfigureAwait(false);
        if (knownPath is not null)
        {
            Log.Information(
                "Skipping already imported '{FilePath}' with image data hash '{ImageHash}' matching '{KnownPath}'",
                file,
                imageHash,
                knownPath
            );
            return new(ImportResult.Skipped, ReportReason.CopyByImageHash, knownPath);
        }

        return null;
    }

    // A file without a date goes to the folder of year 1.
    private string BuildDestinationPath(string filePath, DateTime? date)
    {
        string dateDir = (date ?? DateTime.MinValue)
            .ToString(options.Format, CultureInfo.InvariantCulture)
            .Replace('/', Path.DirectorySeparatorChar);
        string fileName = Path.GetFileName(filePath);
        return Path.Combine(
            options.OutPath!.FullName,
            dateDir,
            Path.ChangeExtension(fileName, Path.GetExtension(fileName).ToLowerInvariant())
        );
    }

    // Only a run that stores, matches, or reports the image hash asks for it.
    private async Task<ExifToolJson?> GetFileMetaAsync(
        string filePath,
        bool imageHash,
        CancellationToken cancellationToken = default
    )
    {
        try
        {
            return imageHash
                ? await MediaUtilities
                    .GetCatalogExifToolJsonAsync(filePath, killToken, cancellationToken)
                    .ConfigureAwait(false)
                : await MediaUtilities
                    .GetExifToolJsonAsync(filePath, killToken, cancellationToken)
                    .ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            Log.Error(ex, "Failed to read metadata for '{FilePath}'", filePath);
            return null;
        }
    }

    // Returns the directory sub-path components of sourceFile relative to sourceDir.
    // Returns [] when the file is directly inside sourceDir (relative path is ".").
    internal static string[] ComputePathTags(string sourceFile, DirectoryInfo sourceDir)
    {
        string fileDir = Path.GetDirectoryName(sourceFile) ?? string.Empty;
        string relPath = Path.GetRelativePath(sourceDir.FullName, fileDir);
        return relPath == "."
            ? []
            : relPath.Split(
                Path.DirectorySeparatorChar,
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
            );
    }

    private Task<string?> ApplyTagsAsync(
        string[] tags,
        ExifToolJson? metadata,
        string destFile,
        CancellationToken cancellationToken
    )
    {
        Log.Information(
            "Applying path tags [{Tags}] to '{FilePath}'",
            string.Join(", ", tags),
            destFile
        );
        Log.Debug("exiftool: Setting tags on '{FilePath}'", destFile);
        return MediaUtilities.WriteExifToolAsync(
            ExifToolCommand,
            destFile,
            options => MediaUtilities.AddTags(options, tags, metadata),
            true,
            killToken,
            cancellationToken
        );
    }

    // A caller may delete the source after an import succeeds, so a failed write fails the file.
    private static bool ReportWrite(
        string? failure,
        string what,
        string sourceFile,
        string destFile
    )
    {
        if (failure is null)
        {
            return true;
        }

        Log.Error(
            "Failed to write {What} to '{DestinationPath}' imported from '{SourcePath}' ({Failure})",
            what,
            destFile,
            sourceFile,
            failure
        );
        return false;
    }

    // Restore source mtime last - after any ExifTool writes
    private static string? RestoreSourceTime(
        string sourceFile,
        string destFile,
        DateTime lastWriteTimeUtc
    )
    {
        const string What = "modified time";
        string? failure = null;
        try
        {
            File.SetLastWriteTimeUtc(destFile, lastWriteTimeUtc);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            failure = ex.Message;
        }

        return ReportWrite(failure, What, sourceFile, destFile) ? null : What;
    }

    private static string DescribeValues(string[] tags, string createdDate)
    {
        string date = $"created date '{createdDate}'";
        string tagList = $"tags [{string.Join(", ", tags)}]";
        return tags.Length == 0 ? date
            : createdDate.Length == 0 ? tagList
            : $"{tagList} and {date}";
    }

    // Returns false when --failunwritable makes the loss a failure of the file.
    private bool AcceptSkippedWrites(
        string file,
        string[] tags,
        string createdDate,
        string failure,
        FileTrace trace
    )
    {
        Log.Write(
            options.FailUnwritable ? LogEventLevel.Error : LogEventLevel.Warning,
            options.FailUnwritable
                ? "Failed to import '{FilePath}', whose sidecar cannot take {Skipped} ({Failure})"
                : "Importing '{FilePath}' without its {Skipped}, since its sidecar cannot take them ({Failure})",
            file,
            DescribeValues(tags, createdDate),
            failure
        );
        if (options.FailUnwritable)
        {
            return false;
        }

        _ = trace.Warnings.Add(ReportWarning.MetadataNotWritten);
        return true;
    }

    // A copy is removed, so the untouched source imports cleanly on the next run.
    // Returns false when the copy stays, and a copy gone with its folder counts as removed.
    private static bool RemoveCopy(string sourceFile, string destFile)
    {
        Exception? failure = MediaUtilities.TryDeleteOwnFile(destFile);
        if (failure is not null and not DirectoryNotFoundException)
        {
            Log.Error(
                failure,
                "Failed to remove '{DestinationPath}' copied from '{SourcePath}'",
                destFile,
                sourceFile
            );
            return false;
        }

        Log.Warning(
            "Removed '{DestinationPath}' so '{SourcePath}' can be imported again",
            destFile,
            sourceFile
        );
        return true;
    }
}
