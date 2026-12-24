using System.Collections.Concurrent;
using CliWrap;
using CliWrap.Buffered;

namespace PhotoCleaner;

internal sealed class ProcessTask(
    CommandLine.Options options,
    FileInfo fileInfo,
    Database? database,
    TrashDatabase? trashDatabase,
    ConcurrentBag<string> reProcessNames,
    SkippedExtensionTracker skippedExtensions,
    ConcurrentDictionary<string, string> convertedOutputs,
    CancellationToken killToken,
    CancellationToken cancellationToken
)
{
    public enum ProcessResult
    {
        Success,
        Failure,
        Deleted,
        Reprocess,
        Modified,
        UnknownExtension,
        Skipped,
        Invalid,
    }

    internal string ExifToolCommand { get; init; } = "exiftool";

    private ExifToolJson? _exifToolJson;
    private string? _preProcessSha256;
    private bool _modified;
    private bool _reprocess;
    private bool _deleted;
    private bool _wouldModify;

    private static readonly FrozenSet<string> s_remuxExtensions = new[]
    {
        ".m2t",
        ".mkv",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
    private static readonly FrozenSet<string> s_reencodeExtensions = new[]
    {
        ".asf",
        ".wmv",
        ".avi",
        ".3gp",
        ".gif",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
    private static readonly FrozenSet<string> s_reencodeAudioExtensions = new[]
    {
        ".mov",
        ".mp4",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
    private static readonly FrozenSet<string> s_liveVideoExtensions = new[]
    {
        ".mp4",
        ".mov",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
    private static readonly FrozenSet<string> s_liveVideoImageExtensions = new[]
    {
        ".heic",
        ".heif",
        ".jpg",
        ".jpeg", // Non-canonical version required, matching file may not yet have been normalized
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static Task<ProcessResult> ExecuteAsync(
        CommandLine.Options options,
        FileInfo fileInfo,
        Database? database,
        TrashDatabase? trashDatabase,
        ConcurrentBag<string> reProcessNames,
        SkippedExtensionTracker skippedExtensions,
        CancellationToken cancellationToken = default
    ) =>
        ExecuteAsync(
            options,
            fileInfo,
            database,
            trashDatabase,
            reProcessNames,
            skippedExtensions,
            new ConcurrentDictionary<string, string>(),
            CancellationToken.None,
            cancellationToken
        );

    // The converted outputs are this run's record, which lets a cull delete its own output without a backup.
    public static Task<ProcessResult> ExecuteAsync(
        CommandLine.Options options,
        FileInfo fileInfo,
        Database? database,
        TrashDatabase? trashDatabase,
        ConcurrentBag<string> reProcessNames,
        SkippedExtensionTracker skippedExtensions,
        ConcurrentDictionary<string, string> convertedOutputs,
        CancellationToken killToken,
        CancellationToken cancellationToken
    )
    {
        ProcessTask processTask = new(
            options,
            fileInfo,
            database,
            trashDatabase,
            reProcessNames,
            skippedExtensions,
            convertedOutputs,
            killToken,
            cancellationToken
        );
        return processTask.ExecuteAsync();
    }

    internal async Task<ProcessResult> ExecuteAsync()
    {
        // Skip files that no longer exist
        if (!fileInfo.Exists)
        {
            Log.Warning("Skipping file that no longer exists: '{FilePath}'", fileInfo.FullName);
            return ProcessResult.Success;
        }

        // Skip non-media files
        if (!MediaUtilities.SupportedExtensions.Contains(fileInfo.Extension))
        {
            Log.Warning("Skipping non-media file: '{FilePath}'", fileInfo.FullName);
            skippedExtensions.Track(fileInfo.Extension);
            return ProcessResult.UnknownExtension;
        }

        // Hash file before any modification for DB deduplication
        string? preProcessHash = null;
        if (database is not null)
        {
            IndexTask indexTask = new(options, database, skippedExtensions, killToken: killToken);
            (IndexStatus status, string sha256, string sha1, bool wasProcessed) = await indexTask
                .IndexFileAsync(fileInfo.FullName, cancellationToken)
                .ConfigureAwait(false);
            preProcessHash = sha256;
            _preProcessSha256 = sha256;
            Log.Debug(
                "File '{FilePath}' has pre-process SHA-256 '{Sha256}'",
                fileInfo.FullName,
                preProcessHash
            );

            // Deletes files whose SHA-1 matches an asset already trashed in Immich.
            // Pruning here costs nothing, since every file is being touched anyway.
            // The deletion is persisted so re-runs are no-ops.
            if (trashDatabase is not null)
            {
                string? imageHash = options.ImageHash
                    ? (
                        await database
                            .GetByPathAsync(fileInfo.FullName, cancellationToken)
                            .ConfigureAwait(false)
                    )?.ImageHash
                    : null;
                if (
                    await TryDeleteIfTrashedAsync(sha1, imageHash).ConfigureAwait(false) is
                    { } trashResult
                )
                {
                    return trashResult;
                }
            }

            if (status == IndexStatus.Unchanged && wasProcessed && !options.Reprocess)
            {
                Log.Information(
                    "Skipping already processed '{FilePath}' with SHA-256 '{Sha256}'",
                    fileInfo.FullName,
                    preProcessHash
                );
                return ProcessResult.Skipped;
            }
        }

        // Get exiftool info
        _exifToolJson = await MediaUtilities
            .GetExifToolJsonAsync(fileInfo.FullName, killToken, cancellationToken)
            .ConfigureAwait(false);

        if (!CheckExifToolValidation())
        {
            return ProcessResult.Invalid;
        }

        // Process files
        bool completed =
            RenameMismatchedMimeExtensions()
            && RenameMixedCaseExtensions()
            && await DeleteLivePhotosAsync().ConfigureAwait(false)
            && await ConvertVideoAsync().ConfigureAwait(false)
            && WarnDngVersion();
        ProcessResult result = completed
            ? _modified
                ? ProcessResult.Modified
                : ProcessResult.Success
            : _reprocess
                ? ProcessResult.Reprocess
                : _deleted
                    ? ProcessResult.Deleted
                    : _wouldModify
                        ? ProcessResult.Modified
                        : ProcessResult.Failure;

        // Record terminal results in DB so re-runs skip already processed files
        if (preProcessHash is not null && completed)
        {
            Log.Debug(
                "Recording processed file in database: '{FilePath}' with SHA-256 '{Sha256}'",
                fileInfo.FullName,
                preProcessHash
            );
            await database!
                .SetProcessedAsync(fileInfo.FullName, true, cancellationToken)
                .ConfigureAwait(false);
        }

        return result;
    }

    private async Task<ProcessResult?> TryDeleteIfTrashedAsync(string sha1, string? imageHash)
    {
        if (await trashDatabase!.Sha1ExistsAsync(sha1, cancellationToken).ConfigureAwait(false))
        {
            Log.Information(
                "Deleting file trashed in Immich '{FilePath}' with SHA-1 '{Sha1}'",
                fileInfo.FullName,
                sha1
            );
        }
        else if (
            await trashDatabase
                .ImageHashExistsAsync(imageHash, cancellationToken)
                .ConfigureAwait(false)
        )
        {
            Log.Information(
                "Deleting file trashed in Immich '{FilePath}' with image data hash '{ImageHash}'",
                fileInfo.FullName,
                imageHash
            );
        }
        else
        {
            return null;
        }

        if (options.DryRun)
        {
            return ProcessResult.Deleted;
        }

        if (MediaUtilities.TryDeleteFile(fileInfo.FullName) is { } failure)
        {
            Log.Error(failure, "Failed to delete trashed file: '{FilePath}'", fileInfo.FullName);
            return ProcessResult.Failure;
        }

        // A later file taking this name must not read as this run's converted output.
        _ = convertedOutputs.TryRemove(fileInfo.FullName, out _);

        // The row stays, since a Live video pairs against the cataloged ContentIdentifier of a deleted still.
        return ProcessResult.Deleted;
    }

    private bool RenameMixedCaseExtensions()
    {
        if (!IsMixedCaseExtension(fileInfo.Extension.AsSpan()))
        {
            return true;
        }

        Log.Warning(
            "Mixed case extension detected '{Extension}': '{FilePath}'",
            fileInfo.Extension,
            fileInfo.FullName
        );
        if (options.DryRun)
        {
            _wouldModify = true;
            return false;
        }

        // Rename using lowercase extensions
        _modified = true;
        string outputFile = Path.ChangeExtension(
            fileInfo.FullName,
            fileInfo.Extension.ToLowerInvariant()
        );
        outputFile = RenameToFreeName(fileInfo.FullName, outputFile);

        // Queue renamed file for further processing
        return ReProcess(outputFile);
    }

    private bool RenameMismatchedMimeExtensions()
    {
        // Use the canonical extension reported by exiftool for this file's actual content
        if (string.IsNullOrEmpty(_exifToolJson!.FileTypeExtension))
        {
            Log.Warning(
                "No FileTypeExtension returned by exiftool for '{FilePath}'; skipping extension check",
                fileInfo.FullName
            );
            return true;
        }
        Log.Debug(
            "Exiftool MIME details for '{FilePath}': '{FileDetails}'",
            fileInfo.FullName,
            _exifToolJson.FileDetails
        );

        // Only rename if extensions is in process list
        string expectedExtension = "." + _exifToolJson!.FileTypeExtension.ToLowerInvariant();
        if (!MediaUtilities.SupportedExtensions.Contains(expectedExtension))
        {
            Log.Warning(
                "Exiftool FileTypeExtension '{ExpectedExtension}' is not in process list for '{FilePath}'; skipping extension check",
                expectedExtension,
                fileInfo.FullName
            );
            return true;
        }

        // Get the normalized media extension for the file
        GetFileMediaExtension(fileInfo.FullName, out string baseName, out string mediaExtension);
        if (string.Equals(mediaExtension, expectedExtension, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        Log.Warning(
            "File extension '{Extension}' does not match exiftool expected '{Expected}': '{FilePath}'",
            mediaExtension,
            expectedExtension,
            fileInfo.FullName
        );
        if (options.DryRun)
        {
            _wouldModify = true;
            return false;
        }

        // Rename extension to match exiftool's canonical extension
        // Note; no backup is taken, undo cannot restore
        _modified = true;
        string outputFile = RenameToFreeName(fileInfo.FullName, baseName + expectedExtension);

        // Queue renamed file for further processing
        return ReProcess(outputFile);
    }

    private async Task<bool> IsPcmAudioAsync()
    {
        Log.Debug("ffprobe: Checking for PCM audio stream in '{FilePath}'", fileInfo.FullName);
        BufferedCommandResult result = await ToolRunner
            .RunCheckedAsync(
                Cli.Wrap("ffprobe")
                    .WithArguments([
                        "-loglevel",
                        "error",
                        "-select_streams",
                        "a:0",
                        "-show_entries",
                        "stream=codec_name",
                        "-of",
                        "default=nw=1:nk=1",
                        fileInfo.FullName,
                    ]),
                killToken,
                cancellationToken
            )
            .ConfigureAwait(false);
        return result
            .StandardOutput.AsSpan()
            .Trim()
            .StartsWith("pcm", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<double> GetDurationAsync()
    {
        Log.Debug("ffprobe: Getting play duration for '{FilePath}'", fileInfo.FullName);
        BufferedCommandResult result = await ToolRunner
            .RunCheckedAsync(
                Cli.Wrap("ffprobe")
                    .WithArguments([
                        "-loglevel",
                        "error",
                        "-select_streams",
                        "v:0",
                        "-show_entries",
                        "format=duration",
                        "-of",
                        "default=nw=1:nk=1",
                        fileInfo.FullName,
                    ]),
                killToken,
                cancellationToken
            )
            .ConfigureAwait(false);
        return double.Parse(result.StandardOutput.AsSpan().Trim(), CultureInfo.InvariantCulture);
    }

    private async Task<bool> IsStillOrShortGifAsync()
    {
        if (!fileInfo.Extension.Equals(".gif", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        Log.Debug("ffprobe: Counting frames and duration for '{FilePath}'", fileInfo.FullName);
        BufferedCommandResult result = await ToolRunner
            .RunCheckedAsync(
                Cli.Wrap("ffprobe")
                    .WithArguments([
                        "-loglevel",
                        "error",
                        "-count_packets",
                        "-select_streams",
                        "v:0",
                        "-show_entries",
                        "stream=nb_read_packets:format=duration",
                        "-of",
                        "default=nw=1",
                        fileInfo.FullName,
                    ]),
                killToken,
                cancellationToken
            )
            .ConfigureAwait(false);
        Dictionary<string, string> values = result
            .StandardOutput.Split(
                '\n',
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
            )
            .Select(line => line.Split('=', 2))
            .Where(pair => pair.Length == 2)
            .ToDictionary(pair => pair[0], pair => pair[1], StringComparer.Ordinal);
        return values.GetValueOrDefault("nb_read_packets") == "1"
            || !double.TryParse(
                values.GetValueOrDefault("duration"),
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out double duration
            )
            || duration <= options.ShortVideoDuration;
    }

    private async Task<bool> DeleteLivePhotosAsync()
    {
        // Live photos are MOV or MP4 about ~3s long with a matching HEIC, HEIF, or JPEG file
        if (!s_liveVideoExtensions.Contains(fileInfo.Extension))
        {
            return true;
        }

        // Short videos, always delete
        double duration = await GetDurationAsync().ConfigureAwait(false);
        if (duration <= options.ShortVideoDuration)
        {
            Log.Warning(
                "Deleting {Duration}s short video clip: '{FilePath}'",
                duration,
                fileInfo.FullName
            );
            if (options.DryRun)
            {
                _deleted = true;
                return false;
            }

            _modified = true;
            _deleted = true;
            CullFile();
            return false;
        }

        // With a database the still is found by ContentIdentifier, whatever its name or folder
        if (database is not null)
        {
            return await DeleteLiveVideoByCatalogAsync(duration).ConfigureAwait(false);
        }

        // No matching image candidate then skip
        string? companionPath = FindCompanionImagePath();
        if (companionPath == null)
        {
            return true;
        }

        // Long videos
        if (duration >= MediaUtilities.LiveVideoDuration)
        {
            // Warn in case the video length threshold needs adjustment
            Log.Warning(
                "Long {Duration}s video clip has matching image file: '{FilePath}'",
                duration,
                fileInfo.FullName
            );
            return true;
        }

        // Verify ContentIdentifier tags match to confirm this is a live photo pair
        string? videoContentId = _exifToolJson?.ContentIdentifier;
        string? imageContentId = (
            await MediaUtilities
                .GetExifToolJsonAsync(companionPath, killToken, cancellationToken)
                .ConfigureAwait(false)
        )?.ContentIdentifier;
        Log.Debug(
            "ContentIdentifier tag for video: '{FilePath}' = '{ContentIdentifier}'",
            fileInfo.FullName,
            videoContentId
        );
        Log.Debug(
            "ContentIdentifier tag for image: '{FilePath}' = '{ContentIdentifier}'",
            companionPath,
            imageContentId
        );

        if (string.IsNullOrEmpty(videoContentId) || string.IsNullOrEmpty(imageContentId))
        {
            Log.Warning(
                "Cannot confirm live photo pair, ContentIdentifier missing: '{FilePath}'",
                fileInfo.FullName
            );
            return true;
        }

        if (!string.Equals(videoContentId, imageContentId, StringComparison.Ordinal))
        {
            Log.Warning(
                "ContentIdentifier mismatch, not a live photo pair: '{FilePath}'",
                fileInfo.FullName
            );
            return true;
        }

        // Delete live video with confirmed matching image
        Log.Warning(
            "Deleting {Duration}s live photo video with matching image file: '{FilePath}'",
            duration,
            fileInfo.FullName
        );
        return DeleteLiveVideo();
    }

    private async Task<bool> DeleteLiveVideoByCatalogAsync(double duration)
    {
        // The row of a still whose file is gone still pairs, since the catalog outlives the file
        string? videoContentId = _exifToolJson?.ContentIdentifier;
        if (string.IsNullOrEmpty(videoContentId))
        {
            Log.Debug(
                "No ContentIdentifier, not a live photo video: '{FilePath}'",
                fileInfo.FullName
            );
            return true;
        }

        FileRecord? videoRecord = await database!
            .GetByPathAsync(fileInfo.FullName, cancellationToken)
            .ConfigureAwait(false);
        string? imagePath = await database
            .FindImagePathByContentIdentifierAsync(
                videoContentId,
                s_liveVideoImageExtensions,
                _preProcessSha256,
                videoRecord?.ImageHash,
                cancellationToken
            )
            .ConfigureAwait(false);
        if (imagePath is null)
        {
            Log.Debug(
                "No cataloged image has ContentIdentifier '{ContentIdentifier}': '{FilePath}'",
                videoContentId,
                fileInfo.FullName
            );
            return true;
        }

        if (duration >= MediaUtilities.LiveVideoDuration)
        {
            // Warn in case the video length threshold needs adjustment
            Log.Warning(
                "Long {Duration}s video clip has matching image '{ImagePath}': '{FilePath}'",
                duration,
                imagePath,
                fileInfo.FullName
            );
            return true;
        }

        Log.Warning(
            "Deleting {Duration}s live photo video with matching cataloged image '{ImagePath}': '{FilePath}'",
            duration,
            imagePath,
            fileInfo.FullName
        );
        return DeleteLiveVideo();
    }

    private bool DeleteLiveVideo()
    {
        if (options.DryRun)
        {
            _deleted = true;
            return false;
        }

        _modified = true;
        _deleted = true;
        CullFile();
        return false;
    }

    // An output converted earlier in this run keeps its original in a backup, so it needs no backup of its own.
    private void CullFile()
    {
        if (options.SkipBackup)
        {
            File.Delete(fileInfo.FullName);
            return;
        }

        if (convertedOutputs.TryRemove(fileInfo.FullName, out string? marker))
        {
            Log.Information(
                "Deleting converted output '{FilePath}', its original stays in '{BackupPath}'",
                fileInfo.FullName,
                marker[..^UndoTask.MarkerExtension.Length]
            );
            File.Delete(fileInfo.FullName);
            if (MediaUtilities.TryDeleteFile(marker) is { } failure)
            {
                Log.Warning(failure, "Failed to remove '{FilePath}'", marker);
            }
            return;
        }

        _ = BackupFile(fileInfo.FullName, false);
    }

    private async Task<bool> ConvertVideoAsync()
    {
        // Output to temp file
        string tempFile = Path.ChangeExtension(fileInfo.FullName, ".temp");
        string[] ffmpegArguments;
        string outputExtension = MediaUtilities.VideoOutputExtension;
        if (s_remuxExtensions.Contains(fileInfo.Extension))
        {
            // Remux audio and video
            Log.Information(
                "ffmpeg: Remuxing audio and video by file extension: '{FilePath}'",
                fileInfo.FullName
            );
            ffmpegArguments =
            [
                "-nostdin",
                "-y",
                "-i",
                fileInfo.FullName,
                "-c",
                "copy",
                "-movflags",
                "+faststart",
                "-f",
                "mp4",
                tempFile,
            ];
        }
        else if (await IsStillOrShortGifAsync().ConfigureAwait(false))
        {
            Log.Information(
                "ffmpeg: Converting single-frame or short GIF to a still image: '{FilePath}'",
                fileInfo.FullName
            );
            outputExtension = MediaUtilities.StillOutputExtension;
            ffmpegArguments =
            [
                "-nostdin",
                "-y",
                "-i",
                fileInfo.FullName,
                "-frames:v",
                "1",
                "-c:v",
                "png",
                "-f",
                "image2",
                tempFile,
            ];
        }
        else if (s_reencodeExtensions.Contains(fileInfo.Extension))
        {
            // Reencode audio and video
            Log.Information(
                "ffmpeg: Reencode audio and video by file extension: '{FilePath}'",
                fileInfo.FullName
            );
            ffmpegArguments =
            [
                "-nostdin",
                "-y",
                "-i",
                fileInfo.FullName,
                // The libx264 encoder at yuv420p needs even dimensions, so the pad rounds each odd edge up by one.
                "-vf",
                "pad=ceil(iw/2)*2:ceil(ih/2)*2",
                "-c:v",
                "libx264",
                "-crf",
                "21",
                "-preset",
                "medium",
                "-pix_fmt",
                "yuv420p",
                "-c:a",
                "aac",
                "-b:a",
                "128k",
                "-movflags",
                "+faststart",
                "-f",
                "mp4",
                tempFile,
            ];
        }
        else if (s_reencodeAudioExtensions.Contains(fileInfo.Extension))
        {
            // Only if audio is PCM
            if (!await IsPcmAudioAsync().ConfigureAwait(false))
            {
                return true;
            }

            // Reencode audio and remux video
            Log.Information(
                "ffmpeg: Reencode PCM audio and remux video: '{FilePath}'",
                fileInfo.FullName
            );
            ffmpegArguments =
            [
                "-nostdin",
                "-y",
                "-i",
                fileInfo.FullName,
                "-c:v",
                "copy",
                "-c:a",
                "aac",
                "-b:a",
                "128k",
                "-movflags",
                "+faststart",
                "-f",
                "mp4",
                tempFile,
            ];
        }
        else
        {
            // Nothing to do
            return true;
        }
        if (options.DryRun)
        {
            _wouldModify = true;
            return false;
        }

        DateTime sourceLastWriteTimeUtc = fileInfo.LastWriteTimeUtc;

        // Delete temp output if it exists
        if (File.Exists(tempFile))
        {
            File.Delete(tempFile);
        }

        try
        {
            // Run ffmpeg
            _ = await ToolRunner
                .RunCheckedAsync(
                    Cli.Wrap("ffmpeg").WithArguments(ffmpegArguments),
                    killToken,
                    cancellationToken
                )
                .ConfigureAwait(false);

            // The original moves aside to a backup name in both modes, so the output can take its name.
            _modified = true;
            string sourceForMetadata = BackupFile(fileInfo.FullName, false);

            // A failure before the metadata writes land returns the original to its own name.
            // An output that cannot be removed keeps both files, and the error names them.
            // The original is deleted only after every metadata write to the output has landed.
            string? placedOutput = null;
            string? failure;
            try
            {
                string target = MediaUtilities.GetUniqueFileName(
                    Path.ChangeExtension(fileInfo.FullName, outputExtension)
                );
                if (!options.SkipBackup)
                {
                    await File.WriteAllTextAsync(
                            sourceForMetadata + UndoTask.MarkerExtension,
                            target,
                            cancellationToken
                        )
                        .ConfigureAwait(false);
                }
                RenameFile(tempFile, target);
                placedOutput = target;

                failure = await WriteConvertedMetadataAsync(sourceForMetadata, placedOutput)
                    .ConfigureAwait(false);
                if (failure is null && options.SkipBackup)
                {
                    MediaUtilities.FlushToDisk(placedOutput);
                }
            }
            catch
            {
                RollBackConversion(sourceForMetadata, placedOutput);
                throw;
            }
            string outputFile = placedOutput;
            if (failure is not null)
            {
                Log.Error(
                    "exiftool: Failed to write metadata to '{DestinationPath}' converted from '{SourcePath}' ({Failure})",
                    outputFile,
                    sourceForMetadata,
                    failure
                );
                RollBackConversion(sourceForMetadata, outputFile);
                return false;
            }

            if (options.SkipBackup)
            {
                Log.Information(
                    "Deleting original after conversion: '{FilePath}'",
                    sourceForMetadata
                );
                File.Delete(sourceForMetadata);
            }
            else
            {
                await RecordConvertedOutputAsync(sourceForMetadata, outputFile)
                    .ConfigureAwait(false);
            }

            // Restore original file's modified timestamp on the converted output
            File.SetLastWriteTimeUtc(outputFile, sourceLastWriteTimeUtc);

            return ReProcess(outputFile);
        }
        finally
        {
            // Clean up temp file if conversion did not complete (rename did not happen)
            if (File.Exists(tempFile) && MediaUtilities.TryDeleteFile(tempFile) is { } failure)
            {
                Log.Warning(failure, "Failed to clean up temp file: '{FilePath}'", tempFile);
            }
        }
    }

    // Roughly three quarters of healthy files carry validation warnings, so only errors fail a file.
    private bool CheckExifToolValidation()
    {
        (int errors, int warnings) = ExifToolJson.ParseValidate(_exifToolJson!.Validate);
        if (errors == 0)
        {
            if (warnings > 0)
            {
                Log.Debug(
                    "exiftool validation reported {WarningCount} warning(s) for '{FilePath}': {Validate}",
                    warnings,
                    fileInfo.FullName,
                    _exifToolJson.Validate
                );
            }
            return true;
        }

        Log.Error(
            "exiftool validation reported {ErrorCount} error(s) for '{FilePath}': {Validate} {Error}",
            errors,
            fileInfo.FullName,
            _exifToolJson.Validate,
            _exifToolJson.ExifToolError
        );
        return false;
    }

    private bool WarnDngVersion()
    {
        if (!fileInfo.Extension.Equals(".dng", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (ExifToolJson.IsDngVersionNewer(_exifToolJson!.EXIFDNGVersion))
        {
            Log.Warning(
                "DNG version {DngVersion} is newer than v1.4, file may not render correctly: '{FilePath}'",
                _exifToolJson!.EXIFDNGVersion,
                fileInfo.FullName
            );
        }

        return true;
    }

    // Returns why a write failed, or null once the metadata copy and the created date have landed.
    private async Task<string?> WriteConvertedMetadataAsync(string sourceFile, string outputFile)
    {
        Log.Debug(
            "exiftool: Copying metadata from '{SourcePath}' to '{DestinationPath}'",
            sourceFile,
            outputFile
        );
        string? failure = await MediaUtilities
            .WriteExifToolAsync(
                ExifToolCommand,
                ["-TagsFromFile", sourceFile, "-all:all", "-overwrite_original", outputFile],
                false,
                killToken,
                cancellationToken
            )
            .ConfigureAwait(false);
        string? createdDate = _exifToolJson!.GetDateString() ?? InferCreatedDate();
        if (failure is null && !string.IsNullOrEmpty(createdDate))
        {
            failure = await MediaUtilities
                .TrySetCreateDateAsync(
                    createdDate,
                    outputFile,
                    ExifToolCommand,
                    false,
                    killToken,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        return failure;
    }

    private string? InferCreatedDate()
    {
        if (!options.DatePath)
        {
            return null;
        }

        string createdDate = string.Empty;
        if (
            !DateFromPath.InferCreatedDateBelow(
                options.Path.FullName,
                fileInfo.FullName,
                ref createdDate
            )
        )
        {
            Log.Warning("Failed to infer date from path: '{FilePath}'", fileInfo.FullName);
            return null;
        }

        Log.Information(
            "Inferred created date from path '{CreatedDate}': '{FilePath}'",
            createdDate,
            fileInfo.FullName
        );
        return createdDate;
    }

    // A file converted again was this run's own output, so its original's marker takes the new output.
    private async Task RecordConvertedOutputAsync(string backupFile, string outputFile)
    {
        string marker = backupFile + UndoTask.MarkerExtension;
        if (convertedOutputs.TryRemove(fileInfo.FullName, out string? originalMarker))
        {
            await File.WriteAllTextAsync(originalMarker, outputFile, cancellationToken)
                .ConfigureAwait(false);
            Log.Information("Deleting intermediate conversion: '{FilePath}'", backupFile);
            File.Delete(backupFile);
            File.Delete(marker);
            marker = originalMarker;
        }

        convertedOutputs[outputFile] = marker;
    }

    // Puts the original back under its own name, so the next run converts it from the start.
    private void RollBackConversion(string backupFile, string? outputFile)
    {
        if (outputFile is not null && MediaUtilities.TryDeleteFile(outputFile) is { } failure)
        {
            Log.Error(
                failure,
                "Failed to remove '{FilePath}', the original stays at '{BackupPath}'",
                outputFile,
                backupFile
            );
            return;
        }
        RenameFile(backupFile, fileInfo.FullName);
        if (
            MediaUtilities.TryDeleteFile(backupFile + UndoTask.MarkerExtension) is { } markerFailure
        )
        {
            Log.Warning(
                markerFailure,
                "Failed to remove '{FilePath}'",
                backupFile + UndoTask.MarkerExtension
            );
        }
    }

    private bool ReProcess(string fileName)
    {
        // Queue file for further processing
        Log.Information("Queuing '{FilePath}' for further processing", fileName);
        reProcessNames.Add(fileName);
        _reprocess = true;
        return false;
    }

    internal static string GetBackupFileName(string fileName)
    {
        // Append .bak or .bakN to make unique backup file name
        string backupFileName = fileName + ".bak";
        int counter = 1;
        while (File.Exists(backupFileName))
        {
            backupFileName = fileName + $".bak{counter}";
            counter++;
        }
        return backupFileName;
    }

    private static string BackupFile(string fileName, bool copy)
    {
        string backupFileName = GetBackupFileName(fileName);
        if (copy)
        {
            Log.Information(
                "Copying '{SourcePath}' to '{DestinationPath}'",
                fileName,
                backupFileName
            );
            File.Copy(fileName, backupFileName, false);
        }
        else
        {
            RenameFile(fileName, backupFileName);
        }

        return backupFileName;
    }

    private static string RenameToFreeName(string sourceFileName, string targetFileName)
    {
        // A file already holding the target name is never displaced, the renamed file takes the next free name.
        if (!IsNameTaken(sourceFileName, targetFileName))
        {
            RenameFile(sourceFileName, targetFileName);
            return targetFileName;
        }

        string freeFileName = MediaUtilities.GetUniqueFileName(targetFileName);
        Log.Warning(
            "Name '{TargetPath}' is taken by another file, renaming '{SourcePath}' to '{FreePath}' instead",
            targetFileName,
            sourceFileName,
            freeFileName
        );
        RenameFile(sourceFileName, freeFileName);
        return freeFileName;
    }

    private static bool IsNameTaken(string sourceFileName, string targetFileName)
    {
        if (!File.Exists(targetFileName))
        {
            return false;
        }
        if (!string.Equals(sourceFileName, targetFileName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // A case-insensitive filesystem reports the source itself under a case-only variant of its name.
        string targetName = Path.GetFileName(targetFileName);
        return Directory
            .EnumerateFiles(Path.GetDirectoryName(targetFileName)!)
            .Any(file =>
                string.Equals(Path.GetFileName(file), targetName, StringComparison.Ordinal)
            );
    }

    private static void RenameFile(string sourceFileName, string targetFileName)
    {
        Log.Information(
            "Renaming '{SourcePath}' to '{DestinationPath}'",
            sourceFileName,
            targetFileName
        );
        File.Move(sourceFileName, targetFileName, false);
    }

    private string? FindCompanionImagePath()
    {
        // For example, IMG_1234.mov -> IMG_1234.heic / IMG_1234.HEIC
        foreach (string extension in s_liveVideoImageExtensions)
        {
            string candidate = Path.ChangeExtension(fileInfo.FullName, extension);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            string candidateUpper = Path.ChangeExtension(
                fileInfo.FullName,
                extension.ToUpperInvariant()
            );
            if (File.Exists(candidateUpper))
            {
                return candidateUpper;
            }
        }

        // For example, IMG_1234_HEVC.mov -> IMG_1234.heic / IMG_1234.HEIC
        string nameNoExt = Path.GetFileNameWithoutExtension(fileInfo.FullName);
        if (nameNoExt.EndsWith("_hevc", StringComparison.OrdinalIgnoreCase))
        {
            string dir = fileInfo.DirectoryName!;
            string stripped = nameNoExt[..^"_hevc".Length];
            foreach (string extension in s_liveVideoImageExtensions)
            {
                string candidate = Path.Combine(dir, stripped + extension);
                if (File.Exists(candidate))
                {
                    return candidate;
                }

                string candidateUpper = Path.Combine(dir, stripped + extension.ToUpperInvariant());
                if (File.Exists(candidateUpper))
                {
                    return candidateUpper;
                }
            }
        }

        return null;
    }

    internal static bool IsMixedCaseExtension(ReadOnlySpan<char> extension)
    {
        bool hasLower = false,
            hasUpper = false;
        foreach (char c in extension)
        {
            if (char.IsLower(c))
            {
                hasLower = true;
            }
            else if (char.IsUpper(c))
            {
                hasUpper = true;
            }
            if (hasLower && hasUpper)
            {
                return true;
            }
        }
        return false;
    }

    internal static void GetFileMediaExtension(
        string filePath,
        out string baseName,
        out string mediaExtension
    )
    {
        // Get the base name and all media extensions as one extension
        // E.g.:
        // /path/to/file.ext.heic.jpg -> "/path/to/file.ext", ".heic.jpg"
        // /path/to/file.heic.jpg.ext -> "/path/to/file.heic.jpg.ext", ""
        // /file -> "/file", ""
        // /file.ext -> "/file.ext", ""
        // /path/file.jpeg.ext -> "/path/file.jpeg.ext", ""

        string fileName = Path.GetFileName(filePath);
        string directory = Path.GetDirectoryName(filePath) ?? string.Empty;

        // Split filename by dots
        ReadOnlySpan<char> fileNameSpan = fileName.AsSpan();
        List<Range> parts = [.. fileNameSpan.Split('.')];

        // If no dots, return original path as base with empty extension
        if (parts.Count <= 1)
        {
            baseName = filePath;
            mediaExtension = string.Empty;
            return;
        }

        // Work backwards from the end, collecting consecutive media extensions
        List<string> mediaExtensions = [];
        for (int i = parts.Count - 1; i >= 1; i--)
        {
            // If this is a known media extension, add it to our collection
            ReadOnlySpan<char> partSpan = fileNameSpan[parts[i]];
            string candidateExtension = "." + new string(partSpan);
            if (MediaUtilities.SupportedExtensions.Contains(candidateExtension))
            {
                mediaExtensions.Insert(0, candidateExtension);
            }
            else
            {
                // Stop at first non-media extension
                break;
            }
        }

        // Build the results
        if (mediaExtensions.Count == 0)
        {
            // No media extensions found
            baseName = filePath;
            mediaExtension = string.Empty;
            return;
        }

        // Reconstruct base name by removing media extensions from the end
        int basePartsCount = parts.Count - mediaExtensions.Count;
        string baseFileName = string.Join(".", parts.Take(basePartsCount).Select(r => fileName[r]));
        baseName = string.IsNullOrEmpty(directory)
            ? baseFileName
            : Path.Combine(directory, baseFileName);
        mediaExtension = string.Join("", mediaExtensions);
    }
}
