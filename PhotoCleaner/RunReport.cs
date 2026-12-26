using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace PhotoCleaner;

// Every name in the four enums below is a value in the report, so report.schema.json lists the same names.
internal enum ReportOutcome
{
    Imported,
    Unchanged,
    Modified,
    Deleted,
    Skipped,
    TrashedInImmich,
    Ignored,
    Invalid,
    Failed,
}

internal enum ReportReason
{
    New,
    NothingToDo,
    Renamed,
    Converted,
    ShortClip,
    LivePhotoVideo,
    TrashedByFileHash,
    TrashedByImageHash,
    CopyByFileHash,
    CopyByImageHash,
    CopyInLibrary,
    CopyInSkipDatabase,
    AlreadyProcessed,
    MissingFile,
    UnsupportedExtension,
    ValidationErrors,
    TransferFailed,
    UnwritableType,
    MetadataWriteFailed,
    SourceNotDeleted,
    StreamLost,
    DeleteFailed,
    TooManyPasses,
    UnexpectedError,
}

internal enum ReportWarning
{
    Undated,
    NameTaken,
    MetadataUnreadable,
    MetadataNotWritten,
    ConflictingMetadata,
    StreamLeftOut,
    UnconfirmedLivePhoto,
    LongLiveVideo,
    NewDngVersion,
}

internal enum ReportDateSource
{
    Embedded,
    FileName,
    Folder,
    Option,
}

// What the flow of one source file has learned so far, kept across every pass of that file.
internal sealed class FileTrace(string sourcePath)
{
    internal string SourcePath { get; } = sourcePath;

    // The content the run started from, so the first value stays.
    internal string? Sha256 { get; set; }

    // Where the file is now, and null while it has no output or once it is deleted.
    internal string? Output { get; set; }

    // The XMP file beside the output, under its temporary name until it is in place.
    internal string? Sidecar { get; set; }
    internal string? Sha1 { get; private set; }
    internal string? ImageHash { get; private set; }

    // The largest change made so far, since a later pass can end with nothing left to do.
    internal ReportReason? Change { get; private set; }
    internal bool DateChecked { get; private set; }
    internal DateTime? Date { get; private set; }
    internal ReportDateSource? DateSource { get; private set; }
    internal SortedSet<ReportWarning> Warnings { get; } = [];

    internal void SetHashes(string sha256, string sha1)
    {
        Sha256 ??= sha256;
        Sha1 = sha1;
    }

    internal void SetImageHash(string? imageHash) => ImageHash = imageHash;

    // The first date stays, since an MP4 holds it in UTC and the next pass reads that back.
    internal void SetDate(DateTime? date, ReportDateSource source)
    {
        DateChecked = true;
        if (Date is null && date is not null)
        {
            Date = date;
            DateSource = source;
        }
    }

    internal void SetRenamed(string output)
    {
        Output = output;
        Change ??= ReportReason.Renamed;
    }

    internal void SetConverted(string output)
    {
        Output = output;
        Change = ReportReason.Converted;
        Sha1 = null;
        ImageHash = null;
    }

    // A metadata write changes the file and not its image data.
    internal void SetRewritten() => Sha1 = null;
}

internal sealed record FileReport(
    string Source,
    ReportOutcome Outcome,
    ReportReason Reason,
    string? Match,
    string? Output,
    string? Sidecar,
    string? Sha256,
    string? Sha1,
    string? ImageHash,
    string? Date,
    ReportDateSource? DateSource,
    IReadOnlyList<ReportWarning> Warnings
);

internal sealed record ReportDocument(
    string SchemaVersion,
    string ToolVersion,
    string Command,
    JsonObject Options,
    IReadOnlyList<FileReport> Files
);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    UseStringEnumConverter = true,
    WriteIndented = true,
    NewLine = "\n"
)]
[JsonSerializable(typeof(ReportDocument))]
internal sealed partial class ReportJsonContext : JsonSerializerContext;

// Collects one entry for each source file, and writes them all once the run is complete.
internal sealed class RunReport(string command, CommandLine.Options options)
{
    internal const string ImportCommand = "import";
    internal const string ProcessCommand = "process";

    // The README says which changes raise the first number and which raise the second.
    internal const string SchemaVersion = "1.2";

    // Keeps a name in any script readable, and the report is never placed in a web page.
    private static readonly ReportJsonContext s_jsonContext = new(
        new JsonSerializerOptions(ReportJsonContext.Default.Options)
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }
    );

    private readonly ConcurrentBag<FileReport> _files = [];

    // Proves that the report can be written before any media file changes.
    internal async Task PrepareAsync(
        CancellationToken killToken,
        CancellationToken cancellationToken
    )
    {
        if (options.Report is null)
        {
            return;
        }

        await MediaUtilities
            .EnsureImageHashSupportAsync(killToken, cancellationToken)
            .ConfigureAwait(false);
        // Creating the folder of a path that ends in a separator would create the path itself.
        if (
            Path.EndsInDirectorySeparator(options.Report.FullName)
            || Directory.Exists(options.Report.FullName)
        )
        {
            throw new InvalidOperationException(
                $"The report path '{options.Report.FullName}' is a directory."
            );
        }

        (FileStream stream, string tempFile) = CreateTemporary(options.Report);
        await stream.DisposeAsync().ConfigureAwait(false);
        MediaUtilities.RemoveTemporaryFile(tempFile);
    }

    internal async Task CompleteAsync(
        FileTrace trace,
        ReportOutcome outcome,
        ReportReason reason,
        string? match,
        CancellationToken cancellationToken
    )
    {
        if (options.Report is not null)
        {
            await HashAsync(trace, cancellationToken).ConfigureAwait(false);
        }

        if (trace is { Output: not null, DateChecked: true, Date: null })
        {
            _ = trace.Warnings.Add(ReportWarning.Undated);
        }

        bool hasOutput = trace.Output is not null;
        FileReport file = new(
            Path.GetRelativePath(options.Path.FullName, trace.SourcePath)
                .Replace(Path.DirectorySeparatorChar, '/'),
            outcome,
            reason,
            match,
            trace.Output,
            hasOutput ? trace.Sidecar : null,
            trace.Sha256,
            hasOutput ? trace.Sha1 : null,
            hasOutput ? trace.ImageHash : null,
            trace.Date?.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture),
            trace.DateSource,
            [.. trace.Warnings]
        );
        Log.Debug(
            "Result for '{FilePath}' is {Outcome} ({Reason}), matching '{MatchPath}', with output '{OutputPath}', sidecar '{SidecarPath}', SHA-1 '{Sha1}', and image data hash '{ImageHash}'",
            trace.SourcePath,
            file.Outcome,
            file.Reason,
            file.Match,
            file.Output,
            file.Sidecar,
            file.Sha1,
            file.ImageHash
        );
        if (options.Report is not null)
        {
            _files.Add(file);
        }
    }

    // The report gets its name last, so an interrupted run leaves whatever was there before.
    internal async Task WriteAsync(CancellationToken killToken, CancellationToken cancellationToken)
    {
        if (options.Report is null)
        {
            return;
        }

        ReportDocument document = new(
            SchemaVersion,
            typeof(RunReport)
                .Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!
                .InformationalVersion,
            command,
            DescribeOptions(),
            [.. _files.OrderBy(file => file.Source, StringComparer.Ordinal)]
        );
        (FileStream stream, string tempFile) = CreateTemporary(options.Report);
        try
        {
            await using (stream.ConfigureAwait(false))
            {
                await JsonSerializer
                    .SerializeAsync(
                        stream,
                        document,
                        s_jsonContext.ReportDocument,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                stream.WriteByte((byte)'\n');
            }

            await MediaUtilities
                .FlushAndRenameAsync(tempFile, options.Report.FullName, killToken)
                .ConfigureAwait(false);
        }
        catch
        {
            MediaUtilities.RemoveTemporaryFile(tempFile);
            throw;
        }
        Log.Information(
            "Wrote the report of {FileCount} files to '{FilePath}'",
            document.Files.Count,
            options.Report.FullName
        );
    }

    private static (FileStream Stream, string Path) CreateTemporary(FileInfo report)
    {
        _ = Directory.CreateDirectory(report.DirectoryName!);
        string tempFile = NameClaim.CreateTemporary(report.FullName + ".temp");
        return (new FileStream(tempFile, FileMode.Open, FileAccess.Write), tempFile);
    }

    // Fills in what the run itself had no need to compute.
    private async Task HashAsync(FileTrace trace, CancellationToken cancellationToken)
    {
        // Without a first hash the content is unchanged, and only a rename can have moved the file.
        string? path = trace.Sha256 is null
            ? File.Exists(trace.Output)
                ? trace.Output
                : trace.SourcePath
            : trace.Sha1 is null && !options.DryRun
                ? trace.Output
                : null;
        if (path is null || !File.Exists(path))
        {
            return;
        }

        try
        {
            (string sha256, string sha1) = await Database
                .ComputeHashesAsync(path, cancellationToken)
                .ConfigureAwait(false);
            trace.SetHashes(sha256, sha1);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning(ex, "Failed to hash '{FilePath}' for the report", path);
        }
    }

    // Each option goes by its command line name.
    // The log options and the report path say nothing about a file.
    private JsonObject DescribeOptions()
    {
        JsonObject described = new()
        {
            ["path"] = options.Path.FullName,
            ["dryrun"] = options.DryRun,
            ["threads"] = options.Threads,
            ["deleteempty"] = options.DeleteEmpty,
            ["datepath"] = options.DatePath,
            ["db"] = options.DbFile?.FullName,
            ["rehash"] = options.Rehash,
            ["trashdb"] = options.TrashDbFile?.FullName,
            ["imagehash"] = options.ImageHash,
        };
        if (command == ImportCommand)
        {
            described["outpath"] = options.OutPath!.FullName;
            described["format"] = options.Format;
            described["move"] = options.Move;
            described["tagpath"] = options.TagPath;
            described["tags"] = options.Tags;
            described["date"] = options.Date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            described["failunwritable"] = options.FailUnwritable;
            described["skipdb"] = options.SkipDbFile?.FullName;
        }
        else
        {
            described["skipbackup"] = options.SkipBackup;
            described["duration"] = options.ShortVideoDuration;
            described["reprocess"] = options.Reprocess;
        }
        return described;
    }
}
