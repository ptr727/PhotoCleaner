using System.CommandLine;
using System.CommandLine.Parsing;

namespace PhotoCleaner;

internal sealed class CommandLine
{
    private readonly Option<LogEventLevel> _logLevelOption = CreateLogLevelOption();
    private readonly Option<FileInfo?> _logFileOption = CreateLogFileOption();
    private readonly Option<bool> _logFileClearOption = CreateLogFileClearOption();
    private readonly Option<DirectoryInfo> _pathOption = CreatePathOption();
    private readonly Option<bool> _dryRunOption = CreateDryRunOption();
    private readonly Option<int> _threadsOption = CreateThreadsOption();
    private readonly Option<bool> _datePathOption = CreateDatePathOption(
        "Set missing creation date from file path"
    );
    private readonly Option<bool> _processDatePathOption = CreateDatePathOption(
        "Set missing creation date of a converted file from its file path"
    );
    private readonly Option<DateTime?> _dateOption = CreateDateOption();
    private readonly Option<bool> _skipBackupOption = CreateSkipBackupOption();
    private readonly Option<DirectoryInfo> _outPathOption = CreateOutPathOption();
    private readonly Option<string> _formatOption = CreateFormatOption();
    private readonly Option<bool> _deleteEmptyOption = CreateDeleteEmptyOption();
    private readonly Option<bool> _moveOption = CreateMoveOption();
    private readonly Option<bool> _tagPathOption = CreateTagPathOption();
    private readonly Option<bool> _failUnwritableOption = CreateFailUnwritableOption();
    private readonly Option<string?> _tagsOption = CreateTagsOption();
    private readonly Option<FileInfo?> _dbFileOption = CreateDbFileOption();
    private readonly Option<bool> _rehashOption = CreateRehashOption();
    private readonly Option<double> _durationOption = CreateDurationOption();
    private readonly Option<bool> _reprocessOption = CreateReprocessOption();
    private readonly Option<bool> _markProcessedOption = CreateMarkProcessedOption();
    private readonly Option<FileInfo?> _trashDbFileOption = CreateTrashDbFileOption();
    private readonly Option<FileInfo?> _skipDbFileOption = CreateSkipDbFileOption();
    private readonly Option<bool> _imageHashOption = CreateImageHashOption();
    private readonly Option<FileInfo?> _processDbFileOption = CreateProcessDbFileOption();
    private readonly Option<string> _immichTagOption = CreateImmichTagOption();
    private readonly Option<FileInfo?> _reportOption = CreateReportOption();

    private static readonly FrozenSet<string> s_cliBypassList = FrozenSet.Create(
        StringComparer.OrdinalIgnoreCase,
        "--help",
        "--version"
    );

    private readonly CancellationToken _killToken;

    // The kill token ends a child tool that a stop left running, and the commands take the stop token from the invocation.
    internal CommandLine(string[] args, CancellationToken killToken = default)
    {
        _killToken = killToken;
        Root = CreateRootCommand();
        Result = Root.Parse(args);
    }

    internal RootCommand Root { get; }
    internal ParseResult Result { get; }

    internal RootCommand CreateRootCommand()
    {
        RootCommand command =
        [
            with(
                "PhotoCleaner - Utility to prepare photos and videos for import into photo managers."
            ),
            _logLevelOption,
            _logFileOption,
            _logFileClearOption,
        ];
        command.Subcommands.Add(CreateProcessCommand());
        command.Subcommands.Add(CreateUndoCommand());
        command.Subcommands.Add(CreateImportCommand());
        command.Subcommands.Add(CreateIndexCommand());
        command.Subcommands.Add(CreateTrashCommand());
        command.Subcommands.Add(CreateVerifyCommand());

        return command;
    }

    private Command CreateVerifyCommand()
    {
        Command command = new("verify", "Verify that media files can be rendered by Immich")
        {
            _pathOption,
            _threadsOption,
            _dbFileOption,
            _rehashOption,
            _reprocessOption,
            _immichTagOption,
        };
        command.SetAction(
            (parseResult, cancellationToken) =>
                new VerifyCommand(
                    CreateOptions(parseResult),
                    _killToken,
                    cancellationToken
                ).ExecuteAsync()
        );

        return command;
    }

    private Command CreateProcessCommand()
    {
        Command command = new("process", "Process media files")
        {
            _pathOption,
            _dryRunOption,
            _threadsOption,
            _skipBackupOption,
            _deleteEmptyOption,
            _dbFileOption,
            _rehashOption,
            _durationOption,
            _reprocessOption,
            _trashDbFileOption,
            _imageHashOption,
            _processDatePathOption,
            _reportOption,
        };
        command.Validators.Add(result =>
        {
            if (
                result.GetValue(_imageHashOption)
                && (
                    result.GetValue(_dbFileOption) is null
                    || result.GetValue(_trashDbFileOption) is null
                )
            )
            {
                result.AddError("--imagehash requires both --db and --trashdb.");
            }
        });
        command.SetAction(
            (parseResult, cancellationToken) =>
                new ProcessCommand(
                    CreateOptions(parseResult),
                    _killToken,
                    cancellationToken
                ).ExecuteAsync()
        );

        return command;
    }

    private Command CreateImportCommand()
    {
        Command command = new(
            "import",
            "Import media files from source into date-based subdirectories under --outpath"
        )
        {
            _pathOption,
            _dryRunOption,
            _threadsOption,
            _outPathOption,
            _formatOption,
            _deleteEmptyOption,
            _moveOption,
            _tagPathOption,
            _tagsOption,
            _datePathOption,
            _dateOption,
            _failUnwritableOption,
            _dbFileOption,
            _rehashOption,
            _trashDbFileOption,
            _skipDbFileOption,
            _imageHashOption,
            _reportOption,
        };
        command.Validators.Add(result =>
        {
            if (
                result.GetValue(_imageHashOption)
                && result.GetValue(_dbFileOption) is null
                && result.GetValue(_trashDbFileOption) is null
            )
            {
                result.AddError("--imagehash requires --db or --trashdb.");
            }

            if (result.GetResult(_dateOption) is not null && result.GetValue(_datePathOption))
            {
                result.AddError("Specify only one of --date or --datepath, not both.");
            }
        });
        command.SetAction(
            (parseResult, cancellationToken) =>
                new ImportCommand(
                    CreateOptions(parseResult),
                    _killToken,
                    cancellationToken
                ).ExecuteAsync()
        );
        return command;
    }

    private Command CreateIndexCommand()
    {
        Option<FileInfo?> requiredDbOption = CreateDbFileOption();
        requiredDbOption.Required = true;

        Command command = new("index", "Index files into the database for deduplication tracking")
        {
            _pathOption,
            _threadsOption,
            requiredDbOption,
            _rehashOption,
            _markProcessedOption,
        };
        command.SetAction(
            (parseResult, cancellationToken) =>
                new IndexCommand(
                    CreateOptions(parseResult, parseResult.GetValue(requiredDbOption)),
                    _killToken,
                    cancellationToken
                ).ExecuteAsync()
        );
        return command;
    }

    private Command CreateTrashCommand()
    {
        Option<string> requiredUrlOption = new("--url")
        {
            Description = "Immich server URL (e.g. http://immich:2283)",
            Required = true,
        };
        requiredUrlOption.Validators.Add(result =>
        {
            string? url = result.GetValue(requiredUrlOption);
            if (
                string.IsNullOrWhiteSpace(url)
                || !Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            )
            {
                result.AddError("--url must be a valid absolute http or https URL.");
            }
        });
        Option<string?> apiKeyOption = new("--apikey")
        {
            Description = "Immich API key (mutually exclusive with --apikey-file)",
        };
        Option<FileInfo?> apiKeyFileOption = CreateExistingFileOption(
            "--apikey-file",
            "File containing the Immich API key (mutually exclusive with --apikey)"
        );
        Option<FileInfo?> requiredTrashDbOption = new("--trashdb")
        {
            Description = "SQLite database to store Immich trash hashes",
            Required = true,
        };

        Command command = new("trash", "Sync trashed asset hashes from Immich")
        {
            requiredUrlOption,
            apiKeyOption,
            apiKeyFileOption,
            requiredTrashDbOption,
            _processDbFileOption,
        };
        command.Validators.Add(result =>
        {
            bool hasApiKey = !string.IsNullOrWhiteSpace(result.GetValue(apiKeyOption));
            FileInfo? apiKeyFile = result.GetValue(apiKeyFileOption);
            bool hasApiKeyFile = apiKeyFile is not null;

            if (hasApiKey && hasApiKeyFile)
            {
                result.AddError("Specify only one of --apikey or --apikey-file, not both.");
            }
            else if (!hasApiKey && !hasApiKeyFile)
            {
                result.AddError("One of --apikey or --apikey-file is required.");
            }
            else if (
                hasApiKeyFile
                && apiKeyFile!.Exists
                && string.IsNullOrWhiteSpace(ReadApiKeyFile(apiKeyFile))
            )
            {
                result.AddError(
                    $"API key file is empty or cannot be read: '{apiKeyFile.FullName}'"
                );
            }
        });
        command.SetAction(
            (parseResult, cancellationToken) =>
                new TrashCommand(
                    CreateOptions(
                        parseResult,
                        immichUrl: parseResult.GetValue(requiredUrlOption),
                        immichApiKey: ResolveApiKey(
                            parseResult.GetValue(apiKeyOption),
                            parseResult.GetValue(apiKeyFileOption)
                        ),
                        trashDbFile: parseResult.GetValue(requiredTrashDbOption)
                    ),
                    cancellationToken
                ).ExecuteAsync()
        );
        return command;
    }

    internal static string? ResolveApiKey(string? apiKey, FileInfo? apiKeyFile) =>
        apiKeyFile is not null ? ReadApiKeyFile(apiKeyFile) : apiKey;

    internal static string? ReadApiKeyFile(FileInfo apiKeyFile)
    {
        try
        {
            return apiKeyFile.Exists ? File.ReadAllText(apiKeyFile.FullName).Trim() : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Error(ex, "Failed to read API key file '{FilePath}'", apiKeyFile.FullName);
            return null;
        }
    }

    private Command CreateUndoCommand()
    {
        Command command = new("undo", "Undo media file processing") { _pathOption, _dryRunOption };
        command.SetAction(
            (parseResult, cancellationToken) =>
                new UndoCommand(CreateOptions(parseResult), cancellationToken).ExecuteAsync()
        );

        return command;
    }

    internal Options CreateOptions(
        ParseResult parseResult,
        FileInfo? dbPathOverride = null,
        DirectoryInfo? outPathOverride = null,
        string? immichUrl = null,
        string? immichApiKey = null,
        FileInfo? trashDbFile = null
    ) =>
        new()
        {
            Path = parseResult.GetValue(_pathOption)
                ?? new DirectoryInfo(Directory.GetCurrentDirectory()),
            Threads = parseResult.GetValue(_threadsOption) is int t and > 0
                ? t
                : Math.Min(Environment.ProcessorCount, 4),
            DryRun = parseResult.GetValue(_dryRunOption),
            DatePath =
                parseResult.GetValue(_datePathOption)
                || parseResult.GetValue(_processDatePathOption),
            Date = parseResult.GetValue(_dateOption),
            SkipBackup = parseResult.GetValue(_skipBackupOption),
            OutPath = outPathOverride ?? parseResult.GetValue(_outPathOption),
            Format = parseResult.GetValue(_formatOption) ?? "yyyy/MM/dd",
            DeleteEmpty = parseResult.GetValue(_deleteEmptyOption),
            Move = parseResult.GetValue(_moveOption),
            TagPath = parseResult.GetValue(_tagPathOption),
            Tags = parseResult.GetValue(_tagsOption),
            DbFile = dbPathOverride
                ?? parseResult.GetValue(_dbFileOption)
                ?? parseResult.GetValue(_processDbFileOption),
            Rehash = parseResult.GetValue(_rehashOption),
            ShortVideoDuration = parseResult.GetValue(_durationOption),
            Reprocess = parseResult.GetValue(_reprocessOption),
            MarkProcessed = parseResult.GetValue(_markProcessedOption),
            ImmichUrl = immichUrl,
            ImmichApiKey = immichApiKey,
            TrashDbFile = trashDbFile ?? parseResult.GetValue(_trashDbFileOption),
            SkipDbFile = parseResult.GetValue(_skipDbFileOption),
            ImageHash = parseResult.GetValue(_imageHashOption),
            FailUnwritable = parseResult.GetValue(_failUnwritableOption),
            ImmichTag = parseResult.GetValue(_immichTagOption) ?? VerifyTask.DefaultImmichTag,
            Report = parseResult.GetValue(_reportOption),
            LogOptions = new LoggerFactory.Options
            {
                Level = parseResult.GetValue(_logLevelOption),
                File = parseResult.GetValue(_logFileOption),
                FileClear = parseResult.GetValue(_logFileClearOption),
            },
        };

    private static Option<DirectoryInfo> CreatePathOption() =>
        new Option<DirectoryInfo>("--path")
        {
            Description = "The media directory path",
            Required = true,
        }.AcceptExistingOnly();

    private static Option<bool> CreateDryRunOption() =>
        new("--dryrun") { Description = "Perform a dry run without making changes" };

    private static Option<bool> CreateDatePathOption(string description) =>
        new("--datepath") { Description = description };

    private static Option<DateTime?> CreateDateOption() =>
        new("--date")
        {
            Description =
                "Set this creation date on every file, replacing any date it has (yyyy, yyyy-MM or yyyy-MM-dd)",
            CustomParser = result =>
            {
                string value = result.Tokens[0].Value;
                if (
                    !DateTime.TryParseExact(
                        value,
                        ["yyyy", "yyyy-MM", "yyyy-MM-dd"],
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.None,
                        out DateTime date
                    )
                )
                {
                    result.AddError($"'{value}' is not a date as yyyy, yyyy-MM or yyyy-MM-dd");
                    return null;
                }

                if (DateFromPath.IsInFuture(date))
                {
                    result.AddError($"Date '{value}' is in the future");
                    return null;
                }

                return date;
            },
        };

    private static Option<bool> CreateSkipBackupOption() =>
        new("--skipbackup") { Description = "Skip creating backup files (disables undo)" };

    private static Option<int> CreateThreadsOption()
    {
        Option<int> option = new("--threads")
        {
            Description = "Number of parallel threads",
            DefaultValueFactory = _ => Math.Min(Environment.ProcessorCount, 4),
        };

        option.Validators.Add(result =>
        {
            int value = result.GetValue(option);
            if (value <= 0)
            {
                result.AddError("Thread count must be greater than 0");
            }
            else if (value > Environment.ProcessorCount)
            {
                result.AddError(
                    $"Thread count must be less than or equal to {Environment.ProcessorCount}"
                );
            }
        });

        return option;
    }

    private static Option<bool> CreateDeleteEmptyOption() =>
        new("--deleteempty")
        {
            Description =
                "Delete empty subdirectories under the target directory after the command completes",
        };

    private static Option<bool> CreateMoveOption() =>
        new("--move") { Description = "Move files instead of copying (default: copy)" };

    private static Option<bool> CreateTagPathOption() =>
        new("--tagpath")
        {
            Description = "Apply path sub-directory components as tags to the organized file",
        };

    private static Option<bool> CreateFailUnwritableOption() =>
        new("--failunwritable")
        {
            Description =
                "Count a file as failed when neither it nor its XMP sidecar can take a requested --tags, --tagpath, --datepath or --date write (default: warn)",
        };

    private static Option<string?> CreateTagsOption() =>
        new("--tags")
        {
            Description =
                "Comma-separated tags to apply to every organized file (e.g. \"vacation,family\")",
        };

    private static Option<FileInfo?> CreateDbFileOption() =>
        new("--db") { Description = "SQLite database file for file state tracking" };

    private static Option<FileInfo?> CreateReportOption() =>
        new("--report")
        {
            Description = "Write a JSON report with one entry for each source file to this file",
        };

    private static Option<bool> CreateRehashOption() =>
        new("--rehash") { Description = "Force rehashing of all files, ignoring size/mtime cache" };

    private static Option<FileInfo?> CreateTrashDbFileOption() =>
        CreateExistingFileOption(
            "--trashdb",
            "SQLite database with Immich trash hashes (read-only)"
        );

    private static Option<FileInfo?> CreateSkipDbFileOption() =>
        CreateExistingFileOption(
            "--skipdb",
            "SQLite database with indexed files to be skipped (read-only)"
        );

    private static Option<FileInfo?> CreateProcessDbFileOption() =>
        CreateExistingFileOption(
            "--processdb",
            "Process database used to record the image data hash of each trashed asset (read-only)"
        );

    private static Option<FileInfo?> CreateExistingFileOption(string name, string description)
    {
        Option<FileInfo?> option = new(name) { Description = description };
        option.Validators.Add(result =>
        {
            FileInfo? file = result.GetValue(option);
            if (file is not null && !file.Exists)
            {
                result.AddError($"File does not exist: '{file.FullName}'");
            }
        });
        return option;
    }

    private static Option<bool> CreateImageHashOption() =>
        new("--imagehash")
        {
            Description =
                "Also match files by image data hash, so a copy differing only in metadata counts as already imported or trashed",
        };

    private static Option<bool> CreateReprocessOption() =>
        new("--reprocess") { Description = "Re-run every file even if the database marks it done" };

    private static Option<string> CreateImmichTagOption() =>
        new("--immichtag")
        {
            Description = "Immich server image tag to verify with (e.g. v3 or v4.0.1)",
            DefaultValueFactory = _ => VerifyTask.DefaultImmichTag,
        };

    private static Option<bool> CreateMarkProcessedOption() =>
        new("--processed")
        {
            Description =
                "Mark newly inserted rows as already processed (use when seeding a Process.db from existing files)",
        };

    private static Option<double> CreateDurationOption()
    {
        Option<double> option = new("--duration")
        {
            Description =
                "Duration in seconds at or below which a video is deleted as a short clip and a GIF becomes a still image",
            DefaultValueFactory = _ => MediaUtilities.ShortVideoDuration,
        };
        option.Validators.Add(result =>
        {
            double value = result.GetValue(option);
            if (value <= 0.0)
            {
                result.AddError("Duration must be greater than 0");
            }
        });
        return option;
    }

    private static Option<DirectoryInfo> CreateOutPathOption() =>
        new("--outpath") { Description = "Output directory for organized files", Required = true };

    private static Option<string> CreateFormatOption()
    {
        Option<string> option = new("--format")
        {
            Description =
                "Date format for output subdirectory names; use '/' to create nested subdirectories (e.g. yyyy/MM/dd)",
            DefaultValueFactory = _ => "yyyy/MM/dd",
        };
        option.Validators.Add(result =>
        {
            string? format = result.GetValue(option);
            if (string.IsNullOrEmpty(format))
            {
                result.AddError("Format cannot be empty");
                return;
            }
            try
            {
                DateTime morning = new(2024, 6, 15, 8, 0, 0);
                DateTime evening = new(2024, 6, 15, 20, 30, 45);
                if (
                    morning.ToString(format, CultureInfo.InvariantCulture)
                    != evening.ToString(format, CultureInfo.InvariantCulture)
                )
                {
                    result.AddError(
                        $"Format '{format}' contains time components; only date-based formats are allowed"
                    );
                }
            }
            catch (FormatException)
            {
                result.AddError($"'{format}' is not a valid date format specifier");
            }
        });
        return option;
    }

    private static Option<bool> CreateLogFileClearOption() =>
        new("--logclear") { Description = "Clear the log file before writing", Recursive = true };

    private static Option<LogEventLevel> CreateLogLevelOption() =>
        new("--loglevel")
        {
            Description = "Set the log level",
            DefaultValueFactory = _ => LogEventLevel.Information,
            Recursive = true,
        };

    private static Option<FileInfo?> CreateLogFileOption() =>
        new("--logfile") { Description = "Write logs to the specified file", Recursive = true };

    internal static bool BypassStartup(ParseResult parseResult) =>
        parseResult.Errors.Count > 0
        || parseResult.CommandResult.Children.Any(symbolResult =>
            symbolResult is OptionResult optionResult
            && s_cliBypassList.Contains(optionResult.Option.Name)
        );

    internal sealed class Options
    {
        public required DirectoryInfo Path { get; init; }
        public required int Threads { get; init; }
        public required bool DryRun { get; init; }
        public required bool DatePath { get; init; }
        public required bool SkipBackup { get; init; }
        public required DirectoryInfo? OutPath { get; init; }
        public required string Format { get; init; }
        public required bool DeleteEmpty { get; init; }
        public required bool Move { get; init; }
        public required bool TagPath { get; init; }
        public required string? Tags { get; init; }
        public required FileInfo? DbFile { get; init; }
        public required bool Rehash { get; init; }
        public required double ShortVideoDuration { get; init; }
        public required bool Reprocess { get; init; }
        public required bool MarkProcessed { get; init; }
        public required string? ImmichUrl { get; init; }
        public required string? ImmichApiKey { get; init; }
        public required FileInfo? TrashDbFile { get; init; }
        public required FileInfo? SkipDbFile { get; init; }

        // Not required, so an Options built without it keeps each file's own date.
        public DateTime? Date { get; init; }

        // Not required, so an Options built without it keeps whole-file matching only.
        public bool ImageHash { get; init; }

        // Not required, so an Options built without it keeps an unwritable type a warning.
        public bool FailUnwritable { get; init; }
        public string ImmichTag { get; init; } = VerifyTask.DefaultImmichTag;

        // Not required, so an Options built without it writes no report.
        public FileInfo? Report { get; init; }
        internal required LoggerFactory.Options LogOptions { get; init; }
    }
}
