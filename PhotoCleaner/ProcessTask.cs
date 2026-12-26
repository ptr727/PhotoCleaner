using System.Text.Json;
using CliWrap.Buffered;

namespace PhotoCleaner;

internal sealed class ProcessTask(
    CommandLine.Options options,
    FileInfo fileInfo,
    Database? database,
    TrashDatabase? trashDatabase,
    ProcessRunState runState,
    FileTrace trace,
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

    // The rerun path is set only for a reprocess, and names the file the next pass starts from.
    // The match is the file that decided the result, such as the still of a Live Photo video.
    internal sealed record ProcessOutcome(
        ProcessResult Result,
        ReportReason Reason,
        string? RerunPath = null,
        string? Match = null
    );

    // The open database and the file's row key travel together, so a step cannot hold one without the other.
    private sealed record CatalogEntry(Database Database, string Sha256);

    // A live video named with this suffix pairs with the still that has the rest of its name.
    internal const string HevcSuffix = "_hevc";

    internal string ExifToolCommand { get; init; } = "exiftool";
    internal string MkvMergeCommand { get; init; } = "mkvmerge";

    private static readonly FrozenSet<string> s_remuxExtensions = new[]
    {
        ".m2t",
        ".m2ts",
        ".mts",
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
    internal static readonly FrozenSet<string> s_liveVideoExtensions = new[]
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

    public static async Task<ProcessOutcome> ExecuteAsync(
        CommandLine.Options options,
        FileInfo fileInfo,
        Database? database,
        TrashDatabase? trashDatabase,
        ProcessRunState runState,
        FileTrace trace,
        CancellationToken killToken,
        CancellationToken cancellationToken
    )
    {
        ProcessTask processTask = new(
            options,
            fileInfo,
            database,
            trashDatabase,
            runState,
            trace,
            killToken,
            cancellationToken
        );
        try
        {
            return await processTask.ExecuteAsync().ConfigureAwait(false);
        }
        finally
        {
            trace.Sidecar = processTask.FindOutputSidecar();
        }
    }

    // Null without a sidecar, or with one that cannot be read.
    private ExifToolJson? _sidecarMetadata;

    // A dry run names the sidecar that a run would leave beside the output.
    private string? FindOutputSidecar()
    {
        if (trace.Output is not { } output)
        {
            return null;
        }

        if (!options.DryRun)
        {
            return Sidecar.Find(output);
        }

        bool isMerged =
            trace.Change is ReportReason.Converted
            && !MediaUtilities.IsMkv(Path.GetExtension(output));
        string? sidecar = isMerged ? null : Sidecar.Find(fileInfo.FullName);
        return sidecar is null || output == fileInfo.FullName ? sidecar : Sidecar.NameFor(output);
    }

    internal async Task<ProcessOutcome> ExecuteAsync()
    {
        // Skip files that no longer exist
        if (!fileInfo.Exists)
        {
            Log.Warning("Skipping file that no longer exists: '{FilePath}'", fileInfo.FullName);
            trace.Output = null;
            return new(ProcessResult.Success, ReportReason.MissingFile);
        }

        // Skip non-media files
        if (!MediaUtilities.SupportedExtensions.Contains(fileInfo.Extension))
        {
            Log.Warning("Skipping non-media file: '{FilePath}'", fileInfo.FullName);
            runState.SkippedExtensions.Track(fileInfo.Extension);
            return new(ProcessResult.UnknownExtension, ReportReason.UnsupportedExtension);
        }

        // Hash file before any modification for DB deduplication
        CatalogEntry? catalogEntry = null;
        if (database is not null)
        {
            IndexTask indexTask = new(
                options,
                database,
                runState.SkippedExtensions,
                killToken: killToken
            );
            (IndexStatus status, string sha256, string sha1, bool wasProcessed) = await indexTask
                .IndexFileAsync(fileInfo.FullName, cancellationToken)
                .ConfigureAwait(false);
            catalogEntry = new(database, sha256);
            trace.SetHashes(sha256, sha1);
            string? imageHash =
                options.ImageHash || options.Report is not null
                    ? (
                        await database
                            .GetByPathAsync(fileInfo.FullName, cancellationToken)
                            .ConfigureAwait(false)
                    )?.ImageHash
                    : null;
            trace.SetImageHash(imageHash);
            Log.Debug(
                "File '{FilePath}' has pre-process SHA-256 '{Sha256}'",
                fileInfo.FullName,
                sha256
            );

            // Deletes files whose SHA-1 matches an asset already trashed in Immich.
            // Pruning here costs nothing, since every file is being touched anyway.
            // The deletion is persisted so re-runs are no-ops.
            if (
                trashDatabase is not null
                && await TryDeleteIfTrashedAsync(sha1, options.ImageHash ? imageHash : null)
                    .ConfigureAwait(false)
                    is { } trashResult
            )
            {
                return trashResult;
            }

            if (status == IndexStatus.Unchanged && wasProcessed && !options.Reprocess)
            {
                Log.Information(
                    "Skipping already processed '{FilePath}' with SHA-256 '{Sha256}'",
                    fileInfo.FullName,
                    sha256
                );
                return new(ProcessResult.Skipped, ReportReason.AlreadyProcessed);
            }
        }
        else if (options.Report is not null)
        {
            (string sha256, string sha1) = await Database
                .ComputeHashesAsync(fileInfo.FullName, cancellationToken)
                .ConfigureAwait(false);
            trace.SetHashes(sha256, sha1);
        }

        // Get ExifTool info
        // A database already holds the image data hash, so only a report without one reads it here.
        bool readImageHash = database is null && options.Report is not null;
        ExifToolJson metadata = await (
            readImageHash
                ? MediaUtilities.GetCatalogExifToolJsonAsync(
                    fileInfo.FullName,
                    killToken,
                    cancellationToken
                )
                : MediaUtilities.GetExifToolJsonAsync(
                    fileInfo.FullName,
                    killToken,
                    cancellationToken
                )
        ).ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                $"exiftool returned no metadata for '{fileInfo.FullName}'"
            );
        if (readImageHash)
        {
            trace.SetImageHash(FileMetadata.FromExifTool(metadata)?.ImageHash);
        }
        if (Sidecar.Find(fileInfo.FullName) is { } sidecar)
        {
            ExifToolJson? held = await MediaUtilities
                .GetExifToolJsonAsync(sidecar, killToken, cancellationToken)
                .ConfigureAwait(false);
            _sidecarMetadata = held is not null && Sidecar.IsReadable(held) ? held : null;
        }
        trace.SetDate(_sidecarMetadata?.GetDate() ?? metadata.GetDate(), ReportDateSource.Embedded);

        if (!CheckExifToolValidation(metadata))
        {
            return new(ProcessResult.Invalid, ReportReason.ValidationErrors);
        }

        // Each step returns null to pass the file on, and the first outcome ends the pass.
        ProcessOutcome? outcome = RenameMismatchedMimeExtensions(metadata)
            ?? LowercaseExtension()
            ?? await DeleteLivePhotosAsync(metadata, catalogEntry).ConfigureAwait(false)
            ?? await ConvertVideoAsync(metadata).ConfigureAwait(false);
        if (outcome is not null)
        {
            return outcome;
        }

        WarnDngVersion(metadata);

        // The preview went on past the rename, so a deletion or a conversion counts first.
        if (options.DryRun && HasCapitalInExtension())
        {
            trace.SetRenamed(PreviewName(LowercasedName(CurrentName)));
            return new(ProcessResult.Modified, ReportReason.Renamed);
        }

        // Record terminal results in DB so re-runs skip already processed files
        if (catalogEntry is not null)
        {
            Log.Debug(
                "Recording processed file in database: '{FilePath}' with SHA-256 '{Sha256}'",
                fileInfo.FullName,
                catalogEntry.Sha256
            );
            await catalogEntry
                .Database.SetProcessedAsync(fileInfo.FullName, true, cancellationToken)
                .ConfigureAwait(false);
        }

        return new(ProcessResult.Success, ReportReason.NothingToDo);
    }

    private async Task<ProcessOutcome?> TryDeleteIfTrashedAsync(string sha1, string? imageHash)
    {
        ReportReason reason;
        if (await trashDatabase!.Sha1ExistsAsync(sha1, cancellationToken).ConfigureAwait(false))
        {
            reason = ReportReason.TrashedByFileHash;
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
            reason = ReportReason.TrashedByImageHash;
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
            trace.Output = null;
            return new(ProcessResult.Deleted, reason);
        }

        if (MediaUtilities.TryDeleteFile(fileInfo.FullName) is { } failure)
        {
            Log.Error(failure, "Failed to delete trashed file: '{FilePath}'", fileInfo.FullName);
            return new(ProcessResult.Failure, ReportReason.DeleteFailed);
        }

        Sidecar.DeleteOf(fileInfo.FullName);
        trace.Output = null;

        // A later file taking this name must not read as this run's converted output.
        _ = runState.ConvertedOutputs.TryRemove(fileInfo.FullName, out _);

        // The row stays, since a Live video pairs against the cataloged ContentIdentifier of a deleted still.
        return new(ProcessResult.Deleted, reason);
    }

    // Tools can go by the name, and mkvmerge can read an .MTS file as raw H.264 and lose its sound.
    private ProcessOutcome? LowercaseExtension()
    {
        if (!HasCapitalInExtension())
        {
            return null;
        }

        Log.Information(
            "Extension case needs lowering '{Extension}': '{FilePath}'",
            fileInfo.Extension,
            fileInfo.FullName
        );
        if (options.DryRun)
        {
            return null;
        }

        // Rename using lowercase extensions
        string outputFile = RenameToFreeName(fileInfo.FullName, LowercasedName(fileInfo.FullName));

        // Queue renamed file for further processing
        return ReProcess(outputFile, ReportReason.Renamed);
    }

    private static string LowercasedName(string fileName) =>
        Path.ChangeExtension(fileName, Path.GetExtension(fileName).ToLowerInvariant());

    private bool HasCapitalInExtension() =>
        !string.Equals(
            fileInfo.Extension,
            fileInfo.Extension.ToLowerInvariant(),
            StringComparison.Ordinal
        );

    private ProcessOutcome? RenameMismatchedMimeExtensions(ExifToolJson metadata)
    {
        // Use the canonical extension reported by ExifTool for this file's actual content
        if (string.IsNullOrEmpty(metadata.FileTypeExtension))
        {
            Log.Warning(
                "No FileTypeExtension returned by exiftool for '{FilePath}'; skipping extension check",
                fileInfo.FullName
            );
            return null;
        }
        Log.Debug(
            "Exiftool MIME details for '{FilePath}': '{FileDetails}'",
            fileInfo.FullName,
            metadata.FileDetails
        );

        // Only rename if extensions is in process list
        string expectedExtension = "." + metadata.FileTypeExtension.ToLowerInvariant();
        if (!MediaUtilities.SupportedExtensions.Contains(expectedExtension))
        {
            Log.Warning(
                "Exiftool FileTypeExtension '{ExpectedExtension}' is not in process list for '{FilePath}'; skipping extension check",
                expectedExtension,
                fileInfo.FullName
            );
            return null;
        }

        // Get the normalized media extension for the file
        GetFileMediaExtension(fileInfo.FullName, out string baseName, out string mediaExtension);
        if (string.Equals(mediaExtension, expectedExtension, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        Log.Warning(
            "File extension '{Extension}' does not match exiftool expected '{Expected}': '{FilePath}'",
            mediaExtension,
            expectedExtension,
            fileInfo.FullName
        );
        if (options.DryRun)
        {
            GetFileMediaExtension(CurrentName, out string currentBaseName, out _);
            trace.SetRenamed(PreviewName(currentBaseName + expectedExtension));
            return new(ProcessResult.Modified, ReportReason.Renamed);
        }

        // Rename extension to match ExifTool's canonical extension
        // Note; no backup is taken, undo cannot restore
        string outputFile = RenameToFreeName(fileInfo.FullName, baseName + expectedExtension);

        // Queue renamed file for further processing
        return ReProcess(outputFile, ReportReason.Renamed);
    }

    private async Task<double> GetDurationAsync()
    {
        Log.Debug("ffprobe: Getting play duration for '{FilePath}'", fileInfo.FullName);
        BufferedCommandResult result = await ToolRunner
            .RunCheckedAsync(
                FfProbe
                    .Builder.Create("ffprobe")
                    .GlobalOptions(options => options.LogLevelError())
                    .InputOptions(options =>
                        options
                            .SelectStreams("v:0")
                            .ShowEntries("format=duration")
                            .OutputFormat("default=nw=1:nk=1")
                            .InputFile(fileInfo.FullName)
                    )
                    .Build(),
                killToken,
                cancellationToken
            )
            .ConfigureAwait(false);
        ReadOnlySpan<char> duration = result.StandardOutput.AsSpan().Trim();
        // A live recorded MKV states no duration, so it never counts as short.
        return MediaUtilities.IsMkv(fileInfo.Extension) && duration is "N/A"
            ? double.PositiveInfinity
            : double.Parse(duration, CultureInfo.InvariantCulture);
    }

    private async Task<IReadOnlyList<MediaStream>> ProbeStreamsAsync(string filePath)
    {
        Log.Debug("ffprobe: Reading the streams of '{FilePath}'", filePath);
        BufferedCommandResult result = await ToolRunner
            .RunCheckedAsync(
                FfProbe
                    .Builder.Create("ffprobe")
                    .GlobalOptions(options => options.LogLevelError())
                    .InputOptions(options =>
                        options
                            .ShowEntries(
                                "stream=codec_type,codec_name:stream_disposition=attached_pic"
                            )
                            .OutputFormat("json")
                            .InputFile(filePath)
                    )
                    .Build(),
                killToken,
                cancellationToken
            )
            .ConfigureAwait(false);
        return JsonSerializer
            .Deserialize(result.StandardOutput, FfProbeJsonContext.Default.FfProbeStreams)
            ?.Streams
            ?? throw new InvalidOperationException($"ffprobe listed no streams for '{filePath}'");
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
                FfProbe
                    .Builder.Create("ffprobe")
                    .GlobalOptions(options => options.LogLevelError())
                    .InputOptions(options =>
                        options
                            .CountPackets()
                            .SelectStreams("v:0")
                            .ShowEntries("stream=nb_read_packets:format=duration")
                            .OutputFormat("default=nw=1")
                            .InputFile(fileInfo.FullName)
                    )
                    .Build(),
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

    private async Task<ProcessOutcome?> DeleteLivePhotosAsync(
        ExifToolJson metadata,
        CatalogEntry? catalogEntry
    )
    {
        // Live photos are MOV or MP4 about ~3s long with a matching HEIC, HEIF, or JPEG file
        // An MKV is checked for the short clip rule alone.
        if (
            !s_liveVideoExtensions.Contains(fileInfo.Extension)
            && !MediaUtilities.IsMkv(fileInfo.Extension)
        )
        {
            return null;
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
            return DeleteVideo(ReportReason.ShortClip);
        }

        if (MediaUtilities.IsMkv(fileInfo.Extension))
        {
            return null;
        }

        // With a database the still is found by ContentIdentifier, whatever its name or folder
        if (catalogEntry is not null)
        {
            return await DeleteLiveVideoByCatalogAsync(metadata, catalogEntry, duration)
                .ConfigureAwait(false);
        }

        // No matching image candidate then skip
        string? companionPath = FindCompanionImagePath();
        if (companionPath == null)
        {
            return null;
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
            _ = trace.Warnings.Add(ReportWarning.LongLiveVideo);
            return null;
        }

        // Verify ContentIdentifier tags match to confirm this is a live photo pair
        string? videoContentId = metadata.ContentIdentifier;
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
            _ = trace.Warnings.Add(ReportWarning.UnconfirmedLivePhoto);
            return null;
        }

        if (!string.Equals(videoContentId, imageContentId, StringComparison.Ordinal))
        {
            Log.Warning(
                "ContentIdentifier mismatch, not a live photo pair: '{FilePath}'",
                fileInfo.FullName
            );
            _ = trace.Warnings.Add(ReportWarning.UnconfirmedLivePhoto);
            return null;
        }

        // Delete live video with confirmed matching image
        Log.Warning(
            "Deleting {Duration}s live photo video with matching image file: '{FilePath}'",
            duration,
            fileInfo.FullName
        );
        return DeleteVideo(ReportReason.LivePhotoVideo, companionPath);
    }

    private async Task<ProcessOutcome?> DeleteLiveVideoByCatalogAsync(
        ExifToolJson metadata,
        CatalogEntry catalogEntry,
        double duration
    )
    {
        // The row of a still whose file is gone still pairs, since the catalog outlives the file
        string? videoContentId = metadata.ContentIdentifier;
        if (string.IsNullOrEmpty(videoContentId))
        {
            Log.Debug(
                "No ContentIdentifier, not a live photo video: '{FilePath}'",
                fileInfo.FullName
            );
            return null;
        }

        FileRecord? videoRecord = await catalogEntry
            .Database.GetByPathAsync(fileInfo.FullName, cancellationToken)
            .ConfigureAwait(false);
        string? imagePath = await catalogEntry
            .Database.FindImagePathByContentIdentifierAsync(
                videoContentId,
                s_liveVideoImageExtensions,
                catalogEntry.Sha256,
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
            return null;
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
            _ = trace.Warnings.Add(ReportWarning.LongLiveVideo);
            return null;
        }

        Log.Warning(
            "Deleting {Duration}s live photo video with matching cataloged image '{ImagePath}': '{FilePath}'",
            duration,
            imagePath,
            fileInfo.FullName
        );
        return DeleteVideo(ReportReason.LivePhotoVideo, imagePath);
    }

    private ProcessOutcome DeleteVideo(ReportReason reason, string? match = null)
    {
        if (!options.DryRun)
        {
            CullFile();
        }

        trace.Output = null;
        return new(ProcessResult.Deleted, reason, Match: match);
    }

    // An output converted earlier in this run keeps its original in a backup, so it needs no backup of its own.
    private void CullFile()
    {
        if (options.SkipBackup)
        {
            File.Delete(fileInfo.FullName);
            Sidecar.DeleteOf(fileInfo.FullName);
            return;
        }

        if (runState.ConvertedOutputs.TryRemove(fileInfo.FullName, out string? marker))
        {
            Log.Information(
                "Deleting converted output '{FilePath}', its original stays in '{BackupPath}'",
                fileInfo.FullName,
                marker[..^UndoTask.MarkerExtension.Length]
            );
            File.Delete(fileInfo.FullName);
            Sidecar.DeleteOf(fileInfo.FullName);
            if (MediaUtilities.TryDeleteFile(marker) is { } failure)
            {
                Log.Warning(failure, "Failed to remove '{FilePath}'", marker);
            }
            return;
        }

        _ = BackupFile(fileInfo.FullName, false);
    }

    private async Task<ProcessOutcome?> ConvertVideoAsync(ExifToolJson metadata)
    {
        // Left null for a remux by mkvmerge.
        Action<FfMpeg.OutputOptions>? ffmpegOutputOptions = null;
        // Left null for a still image, which takes one frame alone.
        IReadOnlyList<MediaStream>? sourceStreams = null;
        Func<MediaStream, bool> isLeftOut = MediaStreams.IsLeftOut;
        string outputExtension = MediaUtilities.VideoOutputExtension;
        if (s_remuxExtensions.Contains(fileInfo.Extension))
        {
            sourceStreams = await ProbeStreamsAsync(fileInfo.FullName).ConfigureAwait(false);
            if (MediaStreams.FitsMp4(sourceStreams))
            {
                Log.Information("ffmpeg: Remuxing to MP4: '{FilePath}'", fileInfo.FullName);
                // Without a map FFmpeg keeps only one stream of each type.
                ffmpegOutputOptions = output =>
                    output.Map("0:v?").Map("0:a?").Map("0:s?").CodecCopy().FastStart().FormatMp4();
            }
            else if (MediaUtilities.IsMkv(fileInfo.Extension))
            {
                Log.Debug(
                    "MP4 cannot hold every stream, so the MKV stays: '{FilePath}'",
                    fileInfo.FullName
                );
                return null;
            }
            else
            {
                Log.Information("mkvmerge: Remuxing to MKV: '{FilePath}'", fileInfo.FullName);
                outputExtension = MediaUtilities.MkvExtension;
            }
        }
        else if (await IsStillOrShortGifAsync().ConfigureAwait(false))
        {
            Log.Information(
                "ffmpeg: Converting single-frame or short GIF to a still image: '{FilePath}'",
                fileInfo.FullName
            );
            outputExtension = MediaUtilities.StillOutputExtension;
            ffmpegOutputOptions = output =>
                output.VideoFrames("1").CodecVideo("png").Format("image2");
        }
        else if (s_reencodeExtensions.Contains(fileInfo.Extension))
        {
            // Reencode audio and video
            isLeftOut = MediaStreams.IsLeftOutOfReencode;
            Log.Information(
                "ffmpeg: Reencode audio and video by file extension: '{FilePath}'",
                fileInfo.FullName
            );
            // The libx264 encoder at yuv420p needs even dimensions, so the pad rounds each odd edge up by one.
            // The capital V leaves out cover pictures, and MP4 takes text subtitles as mov_text alone.
            ffmpegOutputOptions = output =>
                output
                    .Map("0:V?")
                    .Map("0:a?")
                    .Map("0:s?")
                    .VideoFilter("pad=ceil(iw/2)*2:ceil(ih/2)*2")
                    .CodecVideo("libx264")
                    .Crf("21")
                    .Preset("medium")
                    .PixelFormat("yuv420p")
                    .CodecAudio("aac")
                    .BitrateAudio("128k")
                    .CodecSubtitle("mov_text")
                    .FastStart()
                    .FormatMp4();
        }
        else if (s_reencodeAudioExtensions.Contains(fileInfo.Extension))
        {
            // Only if any audio is PCM
            sourceStreams = await ProbeStreamsAsync(fileInfo.FullName).ConfigureAwait(false);
            MediaStream[] audio =
            [
                .. sourceStreams.Where(stream => stream.CodecType == MediaStreams.Audio),
            ];
            if (!audio.Any(MediaStreams.IsPcm))
            {
                return null;
            }

            // Reencode audio and remux video
            Log.Information(
                "ffmpeg: Reencode PCM audio and remux video: '{FilePath}'",
                fileInfo.FullName
            );
            MediaStream[] subtitles =
            [
                .. sourceStreams.Where(stream => stream.CodecType == MediaStreams.Subtitle),
            ];
            ffmpegOutputOptions = output =>
            {
                _ = output
                    .Map("0:v?")
                    .Map("0:a?")
                    .Map("0:s?")
                    .CodecVideo("copy")
                    .CodecAudio("copy")
                    .CodecSubtitle("mov_text");
                for (int index = 0; index < audio.Length; index++)
                {
                    // MP4 takes no PCM here, and a copy of another codec it cannot hold would fail.
                    if (!MediaStreams.FitsMp4(audio[index]))
                    {
                        _ = output.CodecAudio(index, "aac").BitrateAudio(index, "128k");
                    }
                }
                for (int index = 0; index < subtitles.Length; index++)
                {
                    if (subtitles[index].CodecName == "mov_text")
                    {
                        _ = output.CodecSubtitle(index, "copy");
                    }
                }
                _ = output.FastStart().FormatMp4();
            };
        }
        else
        {
            // Nothing to do
            return null;
        }
        string? sourceSidecar = Sidecar.Find(fileInfo.FullName);
        if (sourceSidecar is not null && _sidecarMetadata is null)
        {
            Log.Error(
                "Not converting '{FilePath}', since exiftool cannot read its sidecar '{SidecarPath}'",
                fileInfo.FullName,
                sourceSidecar
            );
            return new(ProcessResult.Failure, ReportReason.MetadataWriteFailed);
        }

        string requestedFile = Path.ChangeExtension(fileInfo.FullName, outputExtension);
        // A re-encode needs no probe to be chosen, so a dry run makes one only for its report.
        if (
            outputExtension != MediaUtilities.StillOutputExtension
            && (!options.DryRun || options.Report is not null)
        )
        {
            sourceStreams ??= await ProbeStreamsAsync(fileInfo.FullName).ConfigureAwait(false);
            foreach (MediaStream stream in sourceStreams.Where(isLeftOut))
            {
                Log.Warning(
                    "Leaving out a {CodecType} stream with codec '{CodecName}': '{FilePath}'",
                    stream.CodecType,
                    stream.CodecName,
                    fileInfo.FullName
                );
                _ = trace.Warnings.Add(ReportWarning.StreamLeftOut);
            }
        }

        if (options.DryRun)
        {
            // Only a report names the date that a run would write.
            if (options.Report is not null && trace.Date is null)
            {
                _ = InferCreatedDate();
            }
            trace.SetConverted(PreviewName(Path.ChangeExtension(CurrentName, outputExtension)));
            return new(ProcessResult.Modified, ReportReason.Converted);
        }

        DateTime sourceLastWriteTimeUtc = fileInfo.LastWriteTimeUtc;

        string requestedTempFile = Path.ChangeExtension(fileInfo.FullName, ".temp");
        string tempFile = NameClaim.CreateTemporary(requestedTempFile);
        string tempSidecar = Sidecar.NameFor(tempFile);
        if (!string.Equals(tempFile, requestedTempFile, StringComparison.Ordinal))
        {
            Log.Warning(
                "Leaving '{FilePath}', which another run is writing or a stopped run left behind. "
                    + "Delete it once no other run is active",
                requestedTempFile
            );
        }

        bool isPlaced = false;
        try
        {
            if (ffmpegOutputOptions is null)
            {
                await ToolRunner
                    .RunMkvToolNixAsync(
                        MkvMerge
                            .Builder.Create(MkvMergeCommand)
                            .GlobalOptions(global => global.Quiet().NoDate())
                            .OutputOptions(output => output.OutputFile(tempFile))
                            .InputOptions(input => input.InputFile(fileInfo.FullName))
                            .Build(),
                        killToken,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }
            else
            {
                _ = await ToolRunner
                    .RunCheckedAsync(
                        FfMpeg
                            .Builder.Create("ffmpeg")
                            .GlobalOptions(global => global.NoStdIn().OverwriteOutput())
                            .InputOptions(input => input.InputFile(fileInfo.FullName))
                            .OutputOptions(output =>
                            {
                                ffmpegOutputOptions(output);
                                _ = output.OutputFile(tempFile);
                            })
                            .Build(),
                        killToken,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }

            // Either tool can leave a stream out and still report success.
            if (sourceStreams is not null)
            {
                StreamCounts source = StreamCounts.Of([
                    .. sourceStreams.Where(stream => !isLeftOut(stream)),
                ]);
                StreamCounts converted = StreamCounts.Of(
                    await ProbeStreamsAsync(tempFile).ConfigureAwait(false)
                );
                if (converted.HasFewerThan(source))
                {
                    Log.Error(
                        "The conversion lost a stream, the source has {SourceStreams} and the output {OutputStreams}: '{FilePath}'",
                        source,
                        converted,
                        fileInfo.FullName
                    );
                    return new(ProcessResult.Failure, ReportReason.StreamLost);
                }
            }

            // The output gets its final name last, so a kill during these writes leaves only the original.
            string? failure = await WriteConvertedMetadataAsync(metadata, tempFile, outputExtension)
                .ConfigureAwait(false);
            if (failure is not null)
            {
                Log.Error(
                    "exiftool: Failed to write metadata to '{DestinationPath}' converted from '{SourcePath}' ({Failure})",
                    tempFile,
                    fileInfo.FullName,
                    failure
                );
                return new(ProcessResult.Failure, ReportReason.MetadataWriteFailed);
            }

            // An MKV cannot hold everything a sidecar can, so the sidecar goes along with it.
            if (sourceSidecar is not null && outputExtension == MediaUtilities.MkvExtension)
            {
                File.Copy(sourceSidecar, tempSidecar);
                MediaUtilities.FlushToDisk(tempSidecar);
            }

            // Restore original file's modified timestamp on the converted output
            File.SetLastWriteTimeUtc(tempFile, sourceLastWriteTimeUtc);
            await MediaUtilities
                .RunBlockingAsync(() => MediaUtilities.FlushToDisk(tempFile), killToken)
                .ConfigureAwait(false);

            // The original moves aside to a backup name in both modes, so the output can take its name.
            string backupFile = BackupFile(fileInfo.FullName, false);

            // A failure before the output is in place returns the original to its own name.
            string outputFile;
            try
            {
                outputFile = MoveToFreeName(tempFile, requestedFile, Sidecar.IsNameTaken, target =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!options.SkipBackup)
                    {
                        File.WriteAllText(backupFile + UndoTask.MarkerExtension, target);
                    }
                });
                isPlaced = true;
                trace.SetConverted(outputFile);
            }
            catch
            {
                RollBackConversion(backupFile);
                throw;
            }

            if (options.SkipBackup)
            {
                Log.Information("Deleting original after conversion: '{FilePath}'", backupFile);
                File.Delete(backupFile);
                Sidecar.DeleteOf(backupFile);
            }
            else
            {
                await RecordConvertedOutputAsync(backupFile, outputFile).ConfigureAwait(false);
            }

            return ReProcess(outputFile, ReportReason.Converted);
        }
        finally
        {
            // Another process can hold the temporary names once the output has moved away.
            if (!isPlaced)
            {
                MediaUtilities.RemoveTemporaryFile(tempFile);
                MediaUtilities.RemoveTemporaryFile(tempSidecar);
            }
        }
    }

    // Roughly three quarters of healthy files carry validation warnings, so only errors fail a file.
    private bool CheckExifToolValidation(ExifToolJson metadata)
    {
        (int errors, int warnings) = ExifToolJson.ParseValidate(metadata.Validate);
        if (errors == 0)
        {
            if (warnings > 0)
            {
                Log.Debug(
                    "exiftool validation reported {WarningCount} warning(s) for '{FilePath}': {Validate}",
                    warnings,
                    fileInfo.FullName,
                    metadata.Validate
                );
            }
            return true;
        }

        Log.Error(
            "exiftool validation reported {ErrorCount} error(s) for '{FilePath}': {Validate} {Error}",
            errors,
            fileInfo.FullName,
            metadata.Validate,
            metadata.ExifToolError
        );
        return false;
    }

    private void WarnDngVersion(ExifToolJson metadata)
    {
        if (!fileInfo.Extension.Equals(".dng", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (ExifToolJson.IsDngVersionNewer(metadata.EXIFDNGVersion))
        {
            Log.Warning(
                "DNG version {DngVersion} is newer than v1.4, file may not render correctly: '{FilePath}'",
                metadata.EXIFDNGVersion,
                fileInfo.FullName
            );
            _ = trace.Warnings.Add(ReportWarning.NewDngVersion);
        }
    }

    // Returns why a write failed, or null once the metadata of the output has landed.
    private async Task<string?> WriteConvertedMetadataAsync(
        ExifToolJson metadata,
        string outputFile,
        string outputExtension
    )
    {
        string? make = metadata.CameraMake;
        string? model = metadata.CameraModel;
        string? sidecarDate = _sidecarMetadata?.GetDateString();

        // ExifTool cannot write MKV, so mkvpropedit writes what an MKV output gets.
        if (outputExtension == MediaUtilities.MkvExtension)
        {
            string? recordedDate = sidecarDate ?? metadata.GetDateString() ?? InferCreatedDate();
            string[] keywords = Sidecar.GetTags(_sidecarMetadata);
            if (
                !string.IsNullOrEmpty(recordedDate)
                || keywords.Length > 0
                || !string.IsNullOrEmpty(make)
                || !string.IsNullOrEmpty(model)
            )
            {
                await MkvMetadata
                    .WriteAsync(
                        outputFile,
                        recordedDate,
                        keywords,
                        make,
                        model,
                        sidecarDate is not null,
                        killToken,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }
            return null;
        }

        Log.Debug(
            "exiftool: Copying metadata from '{SourcePath}' to '{DestinationPath}'",
            fileInfo.FullName,
            outputFile
        );
        string? failure = await MediaUtilities
            .WriteExifToolAsync(
                ExifToolCommand,
                outputFile,
                exifTool =>
                    exifTool.TagsFromSibling(fileInfo.Extension).CopyAllTags().OverwriteOriginal(),
                false,
                killToken,
                cancellationToken
            )
            .ConfigureAwait(false);
        if (failure is not null)
        {
            return failure;
        }

        if (await MergeSidecarAsync(outputFile).ConfigureAwait(false) is { } mergeFailure)
        {
            return mergeFailure;
        }

        string? createdDate = sidecarDate ?? metadata.GetDateString() ?? InferCreatedDate();
        Action<ExifTool.Options>? setDate = string.IsNullOrEmpty(createdDate)
            ? null
            : MediaUtilities.CreateDateOptions(
                createdDate,
                outputFile,
                outputExtension,
                sidecarDate is not null
            );
        // The copy above leaves out what a camera wrote in the video stream.
        bool isVideo = outputExtension == MediaUtilities.VideoOutputExtension;
        bool setCamera = isVideo && (!string.IsNullOrEmpty(make) || !string.IsNullOrEmpty(model));
        // The remux writes MKV keywords as a tag that no other converted file holds.
        string[] subjects =
            MediaUtilities.IsMkv(fileInfo.Extension) && !Sidecar.HoldsTags(_sidecarMetadata)
                ? await MkvMetadata
                    .ReadKeywordsAsync(fileInfo.FullName, killToken, cancellationToken)
                    .ConfigureAwait(false)
                : [];
        if (setDate is null && !setCamera && subjects.Length == 0)
        {
            return null;
        }

        Log.Debug(
            "exiftool: Setting created date '{CreatedDate}', camera '{Make}' '{Model}', and subjects {Subjects} on '{DestinationPath}'",
            createdDate,
            make,
            model,
            subjects,
            outputFile
        );
        return await MediaUtilities
            .WriteExifToolAsync(
                ExifToolCommand,
                outputFile,
                exifTool =>
                {
                    if (setDate is null)
                    {
                        _ = exifTool.OverwriteOriginal();
                    }
                    else
                    {
                        setDate(exifTool);
                    }
                    if (setCamera && !string.IsNullOrEmpty(make))
                    {
                        _ = exifTool.SetTag("Keys:Make", make);
                    }
                    if (setCamera && !string.IsNullOrEmpty(model))
                    {
                        _ = exifTool.SetTag("Keys:Model", model);
                    }
                    MediaUtilities.AddSubjects(exifTool, subjects);
                },
                false,
                killToken,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    // A photo manager reads the sidecar first, so its values replace those copied from the media file.
    private async Task<string?> MergeSidecarAsync(string outputFile)
    {
        if (Sidecar.Find(fileInfo.FullName) is not { } sidecar)
        {
            return null;
        }

        Log.Information(
            "Merging the sidecar '{SidecarPath}' into the file converted from '{FilePath}'",
            sidecar,
            fileInfo.FullName
        );
        return await MediaUtilities
            .WriteExifToolAsync(
                ExifToolCommand,
                outputFile,
                exifTool =>
                {
                    _ = exifTool.OverwriteOriginal();
                    if (Sidecar.HoldsTags(_sidecarMetadata))
                    {
                        // Any of these left from the media file could hide the tags of the sidecar.
                        _ = exifTool
                            .SetTag("XMP:TagsList", string.Empty)
                            .SetTag("XMP:HierarchicalSubject", string.Empty)
                            .SetTag("XMP:Subject", string.Empty);
                    }
                    _ = exifTool
                        .TagsFromSibling(fileInfo.Extension + Path.GetExtension(sidecar))
                        .CopyAllTags();
                },
                false,
                killToken,
                cancellationToken
            )
            .ConfigureAwait(false);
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
        trace.SetDate(
            ExifToolJson.ParseDate(createdDate)?.DateTime,
            DateFromPath.FindSource(fileInfo.FullName)
        );
        return createdDate;
    }

    // A file converted again was this run's own output, so its original's marker takes the new output.
    private async Task RecordConvertedOutputAsync(string backupFile, string outputFile)
    {
        string marker = backupFile + UndoTask.MarkerExtension;
        if (runState.ConvertedOutputs.TryRemove(fileInfo.FullName, out string? originalMarker))
        {
            await File.WriteAllTextAsync(originalMarker, outputFile, cancellationToken)
                .ConfigureAwait(false);
            Log.Information("Deleting intermediate conversion: '{FilePath}'", backupFile);
            File.Delete(backupFile);
            Sidecar.DeleteOf(backupFile);
            File.Delete(marker);
            marker = originalMarker;
        }

        runState.ConvertedOutputs[outputFile] = marker;
    }

    // Puts the original back under its own name, so the next run converts it from the start.
    private void RollBackConversion(string backupFile)
    {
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

    private static ProcessOutcome ReProcess(string fileName, ReportReason reason)
    {
        Log.Information("Queuing '{FilePath}' for further processing", fileName);
        return new(ProcessResult.Reprocess, reason, fileName);
    }

    internal static string GetBackupFileName(string fileName)
    {
        // Append .bak or .bakN to make unique backup file name
        string backupFileName = fileName + ".bak";
        int counter = 1;
        while (Sidecar.IsNameTaken(backupFileName))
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

    private string RenameToFreeName(string sourceFileName, string targetFileName)
    {
        // A file already holding the target name is never displaced, the renamed file takes the next free name.
        string freeFileName = MoveToFreeName(
            sourceFileName,
            targetFileName,
            candidate => IsNameTaken(sourceFileName, candidate),
            candidate =>
            {
                if (!string.Equals(candidate, targetFileName, StringComparison.Ordinal))
                {
                    Log.Warning(
                        "Name '{TargetPath}' is taken by another file, renaming '{SourcePath}' to '{FreePath}' instead",
                        targetFileName,
                        sourceFileName,
                        candidate
                    );
                }
            }
        );
        trace.SetRenamed(freeFileName);
        return freeFileName;
    }

    // Another process can take a free name before the move.
    // A name lost that way stays reserved until the end, so the next try moves on.
    private string MoveToFreeName(
        string sourceFileName,
        string targetFileName,
        Func<string, bool> isTaken,
        Action<string> beforeMove
    )
    {
        List<string> reservedNames = [];
        try
        {
            string freeFileName;
            do
            {
                freeFileName = runState.ReserveFreeName(targetFileName, isTaken);
                reservedNames.Add(freeFileName);
                beforeMove(freeFileName);
                LogRename(sourceFileName, freeFileName);
            } while (
                !Sidecar.TryMoveToFreeName(
                    sourceFileName,
                    freeFileName,
                    Sidecar.Find(sourceFileName)
                )
            );
            WarnNameTaken(targetFileName, freeFileName);
            return freeFileName;
        }
        finally
        {
            foreach (string reservedName in reservedNames)
            {
                runState.ReleaseName(reservedName);
            }
        }
    }

    // A dry run leaves a case variant under its old name, and the trace holds the name it would have by now.
    private string CurrentName => trace.Output ?? fileInfo.FullName;

    // The name stays reserved, so a dry run gives a later file the next free name as a live run would.
    private string PreviewName(string targetFileName)
    {
        string freeFileName = runState.ReserveFreeName(targetFileName, candidate =>
            IsNameTaken(CurrentName, candidate)
        );
        WarnNameTaken(targetFileName, freeFileName);
        return freeFileName;
    }

    private void WarnNameTaken(string requestedName, string takenName)
    {
        if (!string.Equals(requestedName, takenName, StringComparison.Ordinal))
        {
            _ = trace.Warnings.Add(ReportWarning.NameTaken);
        }
    }

    private static bool IsNameTaken(string sourceFileName, string targetFileName)
    {
        // A volume that ignores case finds the source's own sidecar under the target's spelling.
        string? ownSidecar = Path.GetFileName(Sidecar.Find(sourceFileName));
        if (
            MediaUtilities.IsHeldBy(
                MediaUtilities
                    .FindFilesIgnoringCase(Sidecar.NameFor(targetFileName))
                    .Where(file =>
                        !MediaUtilities.PathComparer.Equals(Path.GetFileName(file), ownSidecar)
                    )
            )
        )
        {
            return true;
        }

        if (!string.Equals(sourceFileName, targetFileName, StringComparison.OrdinalIgnoreCase))
        {
            return MediaUtilities.IsHeldBy(MediaUtilities.FindFilesIgnoringCase(targetFileName));
        }

        // The source is itself a variant of the target, so only another variant holds the name.
        string sourceName = Path.GetFileName(sourceFileName);
        return MediaUtilities.IsHeldBy(
            MediaUtilities
                .EnumerateFilesIgnoringCase(targetFileName)
                .Where(file =>
                    !string.Equals(Path.GetFileName(file), sourceName, StringComparison.Ordinal)
                )
        );
    }

    private static void RenameFile(string sourceFileName, string targetFileName)
    {
        LogRename(sourceFileName, targetFileName);
        Sidecar.MoveWithFile(sourceFileName, targetFileName);
    }

    private static void LogRename(string sourceFileName, string targetFileName) =>
        Log.Information(
            "Renaming '{SourcePath}' to '{DestinationPath}'",
            sourceFileName,
            targetFileName
        );

    private string? FindCompanionImagePath()
    {
        // For example, IMG_1234.mov -> IMG_1234.heic / IMG_1234.HEIC
        string stem = Path.GetFileNameWithoutExtension(fileInfo.FullName);
        List<string> stems = [stem];

        // For example, IMG_1234_HEVC.mov -> IMG_1234.heic / IMG_1234.HEIC
        if (stem.EndsWith(HevcSuffix, StringComparison.OrdinalIgnoreCase))
        {
            stems.Add(stem[..^HevcSuffix.Length]);
        }

        return stems
            .SelectMany(_ => s_liveVideoImageExtensions, (name, extension) => name + extension)
            .SelectMany(name =>
                MediaUtilities.FindFilesIgnoringCase(Path.Combine(fileInfo.DirectoryName!, name))
            )
            .FirstOrDefault();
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
