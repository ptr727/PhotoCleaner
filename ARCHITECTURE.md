# Architecture

PhotoCleaner is a .NET 11 console application that processes media files in preparation for import into photo management systems (Lightroom, Immich, PhotoPrism). It analyzes and transforms media files through validation, modification, and verification phases.

## Project Structure

- **Docker/**: Docker configuration
  - `Dockerfile`: Two-stage build (SDK Alpine build -> runtime Alpine final) that installs `exiftool`, `ffmpeg`, and `mkvtoolnix` in the final stage
- **PhotoCleaner/**: Main console application
  - `Program.cs`: Entry point with logger setup and the one catch for a failure outside a command
  - `Lifetime.cs`: Owner of every stop, holding the signal handlers, the stop and kill tokens, the unhandled exception handler, and the exit by signal
  - `ToolRunner.cs`: The one place that starts a child tool, being exiftool, ffprobe, ffmpeg, mkvmerge, mkvextract, mkvpropedit, and docker
  - `FfMpegBuilder.cs`, `FfProbeBuilder.cs`, `ExifToolBuilder.cs`, `MkvMergeBuilder.cs`, `MkvExtractBuilder.cs`, `MkvPropEditBuilder.cs`: Fluent builders for the media tool command lines, escaping every argument
  - `MediaStreams.cs`: The `ffprobe` stream model, the table of codecs MP4 can hold, and the stream counts a conversion has to keep
  - `NameClaim.cs`: Holds an output name on disk against other processes, and creates temporary files under names no other process uses
  - `Sidecar.cs`: Names, finds, and recognizes the XMP file beside a media file, and moves or deletes it with that file
  - `MkvMetadata.cs`: Merges the date, keywords, make, and model of an MKV into its tags, with `mkvextract` and `mkvpropedit`
  - `CommandLine.cs`: System.CommandLine implementation for CLI parsing (`process`, `undo`, `import`, `index`, `trash`, and `verify` subcommands)
  - `MediaUtilities.cs`: Shared static utilities, `SupportedExtensions` (FrozenSet), `GetUniqueFileName`, `GetExifToolJsonAsync`, `TrySetCreateDateAsync`, `WriteExifToolAsync`, video/duration constants
  - `CommandRunner.cs`: Thin wrapper for command start/complete/error logging, taking `Func<Task<int>>` and returning the command's exit code
  - `ExitCode.cs`: The shared exit-code contract, being `Success` (0), `Error` (1, command could not run), and `Failed` (2, ran to completion with per-file failures). `SignalBase` (128) plus the signal number reports a signal that could not end the process
  - `DatabaseScope.cs`: Generic async DB lifecycle helper (create, init, dispose)
  - `TrashDatabaseScope.cs`: Same lifecycle helper pattern for `TrashDatabase`
  - `FileEnumerator.cs`: Parallel file enumeration returning `(IReadOnlyList<string>, int)`
  - `DirectoryCleaner.cs`: Static helper that deletes empty subdirectories under a root (deepest-first, and the root itself is never deleted), used by `import` and `process` when `--deleteempty` is set
  - `ProcessCommand.cs`: Process command orchestration, case conflict resolution, result reporting
  - `ImportCommand.cs`: Import command orchestration (formerly `OrganizeCommand`)
  - `IndexCommand.cs`: Index command orchestration
  - `TrashCommand.cs`: Trash command orchestration, fetches trashed asset checksums from Immich API, stores SHA-1 hashes in a `TrashDatabase`. With `--processdb` it also stores each asset's image data hash, looked up by SHA-1 in a read-only Process.db
  - `UndoCommand.cs`: Undo command orchestration
  - `VerifyCommand.cs`: Verify command orchestration, which enumerates, runs `VerifyTask`, and reports counts
  - `ProcessDispatcher.cs`: Runs the files of `process` in parallel by stem, reruns each changed file up to a pass limit, and returns the `ProcessTotals`
  - `ProcessRunState.cs`: State shared by every file of one `process` run, being the skipped extensions, the converted outputs, and the reserved output names
  - `RunReport.cs`: The `--report` document, its codes, and `FileTrace`, which holds what the flow of one file has learned
  - `report.schema.json`: The published schema of that document, shipped beside the executable
  - `ProcessTask.cs`: Core file processing pipeline (validation, conversion, metadata)
  - `UndoTask.cs`: Undo logic, reverses recorded conversions and restores `.bak` files
  - `ImportTask.cs`: Import logic, copies (default) or moves supported media files from source into date-based subdirectories under `--outpath`. Inserts a row keyed by SOURCE path into Import.db. Optional SQLite deduplication via `Database`. The opt-in `--imagehash` adds image data hash matching against Import.db and Trash.db. (Formerly `OrganizeTask`.)
  - `VerifyTask.cs`: Verification logic, a decode pass that runs Immich's own `MediaRepository` inside `ghcr.io/immich-app/immich-server` via `docker run`, at the `--immichtag` tag (default `release`), batching paths over stdin. Preflights the image before judging any file, so an infrastructure failure exits `Error` rather than marking files invalid
  - `ImmichVerifyScript.cs`: The Node script run inside the Immich image, as const strings. Calls Immich's own compiled `MediaRepository`, `defaults`, and `ThumbnailConfig` rather than reimplementing the preview pipeline, so behavior tracks Immich across releases. One script serves Immich 3.x and 4.x. It passes both option sets, `colorspace` and `processInvalidImages` for 3.x and `profile` and `strict` for 4.x, and each version ignores the other's names. It closes the decoded image, because a 4.x bitmap is native memory that the garbage collector cannot see. It reads embedded RAW previews with `getEmbeddedImages` where 4.x has no `extract`
  - `VerifyResult.cs`: The AOT-compatible `ImmichVerifyLine` JSON model and its `ImmichVerifyJsonContext` source-generated context, together forming the container's output protocol
  - `IndexTask.cs`: Common DB upsert logic used by `process` and `index` commands. `IndexFileAsync` (single-file) returns `(IndexStatus, sha256, sha1, wasProcessed)`. `ExecuteAsync` (batch parallel) returns `(inserted, updated, unchanged, ignored, failed)`. When `options.MarkProcessed` is true, newly inserted rows are marked `is_processed=1` (used by `index --processed` to seed Process.db).
  - `Database.cs`: SQLite wrapper with a single `files` table (`path` PRIMARY KEY, `sha256`, `sha1`, `file_size`, `mtime_ticks`, `is_processed`, `content_identifier`, `image_hash`, `metadata_read`). It indexes the hash, `content_identifier` and `image_hash` columns. Size/mtime caching via `ResolveHashesAsync` skips rehashing unchanged files. Every write computes both sha256 and sha1 in a single read pass. Both columns are non-null. A database written before the catalog columns existed is upgraded in place when a writing command opens it.
  - `TrashDatabase.cs`: Simple SQLite wrapper for Immich trash hashes with a single `trash_hashes` table (`sha1` PRIMARY KEY, `original_file_name`, `image_hash`), used by `trash`, `import`, and `process` commands. It indexes `image_hash`. A database written before that column existed gains it in place when `trash` opens it. A read-only open of such a database reports `HasImageHash = false` and matches by SHA-1 only
  - `ImmichApiModels.cs`: AOT-compatible JSON models for Immich API (`ImmichSearchRequest`, `ImmichSearchResponse`, `ImmichAssetDto`) with `ImmichJsonContext` source generation
  - `DateFromPath.cs`: Static utility class for date inference from filenames/paths
  - `ExifToolJson.cs`: JSON model for ExifTool metadata, including the `ExifTool:Validate` verdict and `ParseValidate` which splits it into error and warning counts
  - `SkippedExtensionTracker.cs`: Thread-safe tracker for unknown file extensions skipped during processing; used by all commands that filter by `MediaUtilities.SupportedExtensions` (`process`, `import`, `index`)
  - `LoggerFactory.cs`: Serilog logger factory, reusing an already-configured `Log.Logger` when one exists rather than always creating a new one
  - `Extensions.cs`: Extension methods for logging and error handling
- **PhotoCleanerTests/**: Comprehensive test project (`TempDirectoryFixture.cs` is the shared fixture, not a test class)
  - `DateInferenceTests.cs`: Core date inference functionality tests
  - `CommandLineTests.cs`: Command line parsing and validation tests
  - `ProcessTaskTests.cs`: Process task tests
  - `ProcessDispatcherTests.cs`: Grouping, order, rerun, and pass limit tests
  - `RunReportTests.cs`: The report of real `import` and `process` runs, each checked against the schema
  - `UndoTaskTests.cs`: Undo task tests
  - `NameClaimTests.cs`: Names another program takes during `import`, `process`, and `undo`, and the files a killed run leaves
  - `SidecarTests.cs`, `ProcessSidecarTests.cs`: XMP sidecars in `import`, and in `process` and `undo`
  - `ExifToolJsonTests.cs`: ExifToolJson unit tests (includes GetDate, IsDngVersionNewer)
  - `ImportTaskTests.cs`: Import task tests
  - `ImportMkvTests.cs`: The date and tags `import` writes into an MKV
  - `DatabaseTests.cs`: Database tests
  - `IndexTaskTests.cs`: IndexTask tests
  - `TrashDatabaseTests.cs`: TrashDatabase tests
  - `TrashCommandTests.cs`: TrashCommand tests with mock HTTP handler
  - `DirectoryCleanerTests.cs`: DirectoryCleaner static helper tests
  - `VerifyTaskTests.cs`: Verify protocol parsing and script-contract tests
  - `LivePhotoCatalogTests.cs`: Live Photo pairing through the catalog and the catalog columns, needs ExifTool and FFmpeg
  - `CatalogSchemaTests.cs`: In-place schema upgrade and metadata mapping tests, need no external tools
  - `LifetimeTests.cs`: Signals the built app while a stub tool runs, and as PID 1 in the locally built image
  - `StartupHook.cs`: Throws on a thread of the built app, for the unhandled exception tests in `LifetimeTests.cs`
  - `ToolRunnerTests.cs`: How a child tool's exit reads with and without a stop
  - `ToolBuilderTests.cs`: The exact argument string each tool builder yields
  - `UnicodeNameTests.cs`: File names and tags outside the Windows code page in `import` and `process`, and the ExifTool argument file
  - `ArchitectureDiagramTests.cs`: Checks that each `Type.Method()` a Command Logic diagram names exists, and that the suspect marks match the Suspect Branches list

## Core Processing Pipeline

The application uses a sequential validation pipeline. Each step returns `null` to pass the file on,
or a `ProcessOutcome` that ends the pass:

```csharp
ProcessOutcome? outcome =
    RenameMismatchedMimeExtensions(metadata)
    ?? LowercaseExtension()
    ?? await DeleteLivePhotosAsync(metadata, catalogEntry)
    ?? await ConvertVideoAsync(metadata);
```

A file that passes every step gets the DNG version warning last. A renamed or converted file carries
its new name in the outcome, and the pipeline runs again on that name from the top.

Before that chain runs, `CheckExifToolValidation` acts on the `ExifTool:Validate` verdict that
rides along with the metadata read. Only an error count fails the file (`ProcessResult.Invalid`).
Warnings are logged at debug level, because roughly three quarters of healthy files in a real
collection carry at least one.

### Two-Phase `process`

When `--db` is given, `ProcessCommand` first catalogs every media file under `--path` in parallel
through `IndexTask`, then runs the per-file pipeline above. The second phase hits the size and
mtime cache, so catalog metadata is read once. Hashes are computed once without `--rehash`. A video is therefore never judged before its still has
been seen. Without `--db` there is no catalog phase and the pipeline runs as before.
A new file costs two ExifTool runs, one in the catalog and one in the pipeline, because parsed metadata is not carried across phases.

### Catalog Metadata Columns

`IndexTask.IndexFileAsync` fills `content_identifier` and `image_hash` when it inserts a row or sees new content.
It uses one ExifTool run that returns the JSON metadata and the image data hash (`-ImageDataHash -api ImageHashType=SHA256`). `index` and `process` populate
the columns through this path, and `import` fills them from its own metadata read. `verify` indexes without reading metadata, so it needs no ExifTool and leaves its rows unread. With `--report`, `import` and `process` read the hash without a database too. Other metadata reads leave the hash flag out, since hashing the
image data costs extra I/O.

- `metadata_read` separates "not read yet" from "read, tag absent". Rows from an older database
  start at 0. The next catalog reads them if the file still exists, then sets the flag.
  A row whose file is gone stays unread.
- A null `content_identifier` or `image_hash` with `metadata_read = 1` means the tag is absent,
  which is normal for a format with no image hash.
- ExifTool 12.63 or newer is required, the release that introduced `ImageDataHash`. An older
  version fails the run with a message instead of cataloging nothing.
- Import dedup and the trash match use the image hash only with the opt-in `--imagehash`. Default runs match by whole-file hash.
- An empty image hash is stored as null and never matches, so a format ExifTool cannot hash keeps whole-file matching.
- A read-only open cannot upgrade a database in the old shape. Only the hash lookups work there.

## Command Logic

The diagrams below trace each command from the command line to the end state of every file. They describe what the code does today, including branches that look wrong, so a reader can compare code and docs branch by branch.

Conventions used in every diagram:

- A label that starts with `Type.Name()` names the method that runs that node. `ArchitectureDiagramTests` checks that each named method exists, so a rename breaks the test until the diagram follows.
- Any other label is prose, and an option name in it refers to a command-line flag.
- A rounded node is an end state: an exit code, or the result a file is counted as. A rounded node that names another diagram continues there.
- A step drawn without a fail edge still throws to the handler the prose under its diagram names.
- A node styled with a dashed red border is a suspect branch. Its `S` number points into [Suspect Branches](#suspect-branches).
- Change a diagram in the same change that moves a branch it draws.

### Run Flow

Program.Main creates the Lifetime first, then a console logger, then parses the arguments. A parse error, `--help`, or `--version` skips the options' logger and returns the System.CommandLine exit code.

```mermaid
flowchart TD
  main["Program.Main(): create the Lifetime and a console logger, then parse the arguments with System.CommandLine"]
  bypass{"CommandLine.BypassStartup(): parse error, --help or --version?"}
  scl["System.CommandLine prints help, version, or the parse errors"]
  sclEnd(["Exit 0 for help or version, exit 1 for a parse error"])
  logger["LoggerFactory.Create(): build the logger from --loglevel and --logfile"]
  dispatch{"Which subcommand?"}
  process["ProcessCommand.ExecuteAsync(): process"]
  undo["UndoCommand.ExecuteAsync(): undo"]
  import["ImportCommand.ExecuteAsync(): import"]
  index["IndexCommand.ExecuteAsync(): index"]
  trash["TrashCommand.ExecuteAsync(): trash"]
  verify["VerifyCommand.ExecuteAsync(): verify"]
  runner["CommandRunner.RunAsync(): log start and run the command work"]
  how{"How did the work end?"}
  cancelled["ExitCode.Error 1, logged as cancelled"]
  thrown(["ExitCode.Error 1, exception logged"])
  code{"Returned code?"}
  ok(["ExitCode.Success 0, logged complete"])
  failed(["ExitCode.Failed 2, logged complete with failures"])
  other(["Other code returned as is, logged as not complete"])
  mainCatch(["Exit 1 from the catch in Program.RunAsync, logged to the console"])
  signal["Lifetime.OnSignal(): the first SIGINT, SIGTERM, or SIGHUP records it, cancels the stop token, and arms the kill token"]
  kill["The kill token ends the child tools, and cleanup still runs"]
  killed(["Process ends at once by the signal's default action, no cleanup"])
  reraise["Lifetime.Exit(): after the log is flushed, re-send the recorded signal with its default action"]
  died(["Process dies by the signal, so a calling shell loop stops"])
  signalCode(["Exit 128 plus the signal number"])

  main --> bypass
  bypass -->|"yes"| scl --> sclEnd
  bypass -->|"no"| logger
  logger -->|"exception"| mainCatch
  logger --> dispatch
  dispatch -->|"process"| process
  dispatch -->|"undo"| undo
  dispatch -->|"import"| import
  dispatch -->|"index"| index
  dispatch -->|"trash"| trash
  dispatch -->|"verify"| verify
  process --> runner
  undo --> runner
  import --> runner
  index --> runner
  trash --> runner
  verify --> runner
  runner --> how
  how -->|"OperationCanceledException"| cancelled
  how -->|"any other exception"| thrown
  how -->|"returned a code"| code
  code -->|"0"| ok
  code -->|"2"| failed
  code -->|"anything else"| other
  signal -->|"the work throws OperationCanceledException"| how
  signal -->|"5 seconds later, or a second signal other than SIGHUP"| kill --> how
  signal -->|"a third signal, unless the process is PID 1"| killed
  cancelled --> reraise
  signal -->|"whatever the run returned"| reraise
  reraise --> died
  reraise -->|"PID 1, or Windows"| signalCode
  classDef suspect stroke:#c00,stroke-width:2px,stroke-dasharray:5 3
```

An exception outside CommandRunner.RunAsync, such as one while building the options, reaches the catch in Program.RunAsync, is logged, and exits 1. An exception on another thread reaches Lifetime's unhandled exception handler. That handler prints it to standard error and ends the child tools. It waits up to 3 seconds for that, also where a stop already started it, and then flushes the log. The runtime then aborts.

Lifetime handles SIGINT, SIGTERM, and SIGHUP, and Program sets ProcessTerminationTimeout to null to keep System.CommandLine's own handler off. The runtime leaves a SIGHUP ignored at start alone, as `nohup` sets it. A stop goes through these steps:

- The first signal cancels the stop token. Each child tool then gets one SIGINT, and the command's cleanup runs once the tools end.
- Five seconds later, or on a second signal, the kill token kills any tool still running. Cleanup still runs.
- A third signal takes its default action and ends the process at once.
- Outside Windows, a SIGHUP requests the stop but is not counted, so a second signal from a closing terminal does not kill the tools early.
- Lifetime.Exit re-sends the first signal, so the process dies by it and a calling shell's loop stops. Where it cannot die by it, as PID 1 or on Windows, it exits 128 plus the signal number.

As PID 1, as the container image's entrypoint runs it, the kernel drops a signal's default action. The third signal then does nothing, and only SIGKILL ends the process at once. The five seconds stay below the ten that `docker stop` waits before it sends one.

ToolRunner starts each tool in a session of its own on Linux and macOS. A terminal's Ctrl+C then reaches only the app, which passes it on once. On Linux and Windows a tool also ends when the app is killed. On Linux and macOS a forced kill is one signal to the process group of the tool, so its children end with it. The tree kill of .NET, which Windows still uses, lists every process on the system for each one it kills. On a busy host that can take longer than the exception handler waits. A tool that dies by a signal nobody asked for is a tool failure, never a cancel. Ending the docker client does not end its container. So `verify` names each container and, on a stop, removes it with `docker rm --force` under a three second bound.

### Process

#### Process Run

The trash database opens read-only and the process database opens read-write, or under `--dryrun` as an in-memory copy. Both stay open for the whole run. Any exception that escapes this diagram reaches CommandRunner.RunAsync and exits 1.

```mermaid
flowchart TD
  run["ProcessCommand.ExecuteAsync(): wrapped by CommandRunner.RunAsync"]
  prepare["RunReport.PrepareAsync(): with --report, need ExifTool 12.63 or newer and a path that can be written"]
  tscope["TrashDatabaseScope.RunAsync(): open --trashdb read-only when given"]
  dscope["DatabaseScope.RunAsync(): open --db read-write, or under --dryrun an in-memory copy"]
  hashver["MediaUtilities.EnsureImageHashSupportAsync(): with --db, need ExifTool 12.63 or newer"]
  warn["TrashDatabase.WarnIfImageHashMissing(): under --imagehash only"]
  enum["FileEnumerator.Enumerate(): list every file under --path but unfinished import copies and sidecars"]
  fixcase{"ProcessCommand.FixCaseConflicts(): two full paths equal ignoring case?"}
  dry{"--dryrun?"}
  dryloop["ProcessCommand.RenamedMixedCaseFiles(): log each conflict once, nothing moves"]
  move["ProcessCommand.RenamedMixedCaseFiles(): rename every variant to name_N"]
  hasdb{"--db given?"}
  catalog["ProcessCommand.CatalogAsync(): IndexTask.ExecuteAsync on every media file"]
  dispatch["ProcessDispatcher.ExecuteAsync(): process every file, see Process Dispatch"]
  totals["Log the totals and SkippedExtensionTracker.LogWarnings"]
  delempty{"--deleteempty?"}
  clean["DirectoryCleaner.DeleteEmptyDirectories(): deepest first, count only under --dryrun"]
  report["RunReport.WriteAsync(): with --report, write the report and rename it into place"]
  exit{"Failed or Invalid count above zero?"}
  e2(["ExitCode.Failed 2"])
  e0(["ExitCode.Success 0"])
  err(["Exception to CommandRunner.RunAsync, ExitCode.Error 1"])

  run --> prepare --> tscope --> dscope
  prepare -->|"exception"| err
  dscope -->|"--db given"| hashver
  dscope -->|"no --db"| warn
  hashver -->|"too old or unreadable"| err
  hashver --> warn
  warn --> enum
  enum -->|"exception"| err
  enum --> fixcase
  fixcase -->|"yes"| dry
  dry -->|"yes"| dryloop -->|"keep the names as found"| hasdb
  dry -->|"no"| move
  move -->|"File.Move fails"| err
  move -->|"enumerate again"| enum
  fixcase -->|"no"| hasdb
  hasdb -->|"yes"| catalog --> dispatch
  hasdb -->|"no"| dispatch
  dispatch --> totals --> delempty
  delempty -->|"yes"| clean --> report
  delempty -->|"no"| report
  report -->|"exception"| err
  report --> exit
  exit -->|"yes"| e2
  exit -->|"no"| e0
  classDef suspect stroke:#c00,stroke-width:2px,stroke-dasharray:5 3
```

The catalog phase logs a per-file index failure and does not count it. The same file normally fails again in the per-file pipeline, where it is counted. Invalid files fail the run as well as Failed files.

#### Process Dispatch

The files of one stem form a group, and the groups run in parallel. One flow walks a group, so files sharing a stem never run in parallel. The group key is the path without its trailing media extensions and without a `_hevc` suffix, compared ignoring case.

Inside a group every other file runs before a `.mov` or `.mp4`, then by ordinal path. Without `--db` a live video is judged by the still beside it, so that still first gets its final name.

```mermaid
flowchart TD
  start["ProcessDispatcher.ExecuteAsync(): start a round"]
  split["ProcessDispatcher.GetGroupKey(): group the files by folder and stem"]
  par["Parallel.ForEachAsync over the groups, --threads at a time"]
  first["ProcessDispatcher.ExecuteGroupAsync(): take the group's first pending file"]
  task["ProcessTask.ExecuteAsync(): run the per-file pipeline"]
  result{"ProcessResult?"}
  cFailed["Count Failed"]
  cInvalid["Count Invalid"]
  cDeleted["Count Deleted"]
  cModified["Count Modified"]
  cSkipped["Count Skipped"]
  cNone["Count nothing"]
  gone["Log at Information that the file no longer exists, count nothing"]
  cancel(["Rethrown, continues in Run Flow"])
  logFail["Log the exception with the path"]
  rerun{"Outcome carries a rerun path?"}
  bound{"That was pass 10?"}
  boundFail["Log an error, count Failed as well"]
  same{"Rerun path in the same group?"}
  own["Add it to the group's pending files, one pass higher"]
  other["Hold it for the next round, one pass higher"]
  pending{"Group has pending files?"}
  held{"Files held for the next round?"}
  done(["Return the ProcessTotals"])

  start --> split --> par
  par -->|"each group"| first --> task --> result
  result -->|"Failure"| cFailed --> pending
  result -->|"Invalid"| cInvalid --> pending
  result -->|"Deleted"| cDeleted --> pending
  result -->|"Modified or Reprocess"| cModified --> rerun
  result -->|"Skipped"| cSkipped --> pending
  result -->|"Success or UnknownExtension"| cNone --> pending
  task -->|"FileNotFoundException or DirectoryNotFoundException"| gone --> pending
  task -->|"OperationCanceledException"| cancel
  task -->|"any other exception"| logFail --> cFailed
  rerun -->|"no, a dry run"| pending
  rerun -->|"yes"| bound
  bound -->|"yes"| boundFail --> pending
  bound -->|"no"| same
  same -->|"yes"| own --> pending
  same -->|"no"| other --> pending
  pending -->|"yes, and no stop requested"| first
  pending -->|"yes, and a stop requested"| cancel
  pending -->|"no, in every group"| held
  held -->|"yes"| start
  held -->|"no"| done
  classDef suspect stroke:#c00,stroke-width:2px,stroke-dasharray:5 3
```

A file that a step changes on every pass would never settle, so the tenth pass that still changes it is reported as a failure. The pass count travels with the file across new names and rounds. A misnamed transport stream with LATM AAC sound takes four passes: a rename, an MKV remux, an MP4 remux, and the final check.

Modified counts each step that queued a new name, not each file. A file renamed and then converted counts twice. Only a dry run returns Modified, since outside one a changed file returns Reprocess. A dry run queues nothing, so it counts each file it would change once. That is by the first step that would change it, where a lowercase rename counts only when no later step would.

#### Process Per-File Pipeline

The steps run in the order drawn, and the first step that returns an outcome stops the chain. Every step throws to the per-file catch in ProcessDispatcher.ExecuteFileAsync.

```mermaid
flowchart TD
  start["ProcessTask.ExecuteAsync(): one file"]
  exists{"File exists?"}
  goneOk(["Success, not counted"])
  ext{"Supported media extension?"}
  track["SkippedExtensionTracker.Track(): record the extension"]
  unknown(["UnknownExtension, not counted"])
  hasdb{"--db given?"}
  index["IndexTask.IndexFileAsync(): hash, insert or update the row"]
  hastrash{"--trashdb given?"}
  trashed{"ProcessTask.TryDeleteIfTrashedAsync(): trashed?"}
  del(["Deleted, counted Deleted"])
  trashFail(["Failure, counted Failed, the next run retries the delete"])
  skip{"Row unchanged and processed, and no --reprocess?"}
  skipped(["Skipped, counted Skipped"])
  hasreport{"--report given?"}
  rephash["Database.ComputeHashesAsync(): hash the file for the report"]
  repexif["MediaUtilities.GetCatalogExifToolJsonAsync(): read the metadata, validation, and image data hash"]
  exif["MediaUtilities.GetExifToolJsonAsync(): read the metadata and validation"]
  valid{"ProcessTask.CheckExifToolValidation(): no validation errors?"}
  invalid(["Invalid, counted Invalid"])
  s1{"ProcessTask.RenameMismatchedMimeExtensions(): passes?"}
  s2{"ProcessTask.LowercaseExtension(): passes?"}
  s3{"ProcessTask.DeleteLivePhotosAsync(): passes?"}
  s4{"ProcessTask.ConvertVideoAsync(): passes?"}
  dcap{"--dryrun, and ProcessTask.HasCapitalInExtension()?"}
  s5["ProcessTask.WarnDngVersion(): warn on a DNG newer than 1.4"]
  flag{"Which outcome did the stopping step return?"}
  reproc(["Reprocess, counted Modified"])
  delStep(["Deleted, counted Deleted"])
  dryMod(["Modified, counted Modified, nothing changed, this run does not mark the row"])
  failStep(["Failure, counted Failed"])
  setdb{"--db given?"}
  mark["Database.SetProcessedAsync(): mark the row processed"]
  okEnd(["Success, not counted"])

  start --> exists
  exists -->|"no"| goneOk
  exists -->|"yes"| ext
  ext -->|"no"| track --> unknown
  ext -->|"yes"| hasdb
  hasdb -->|"no"| hasreport
  hasreport -->|"no"| exif
  hasreport -->|"yes"| rephash --> repexif --> valid
  hasdb -->|"yes"| index --> hastrash
  hastrash -->|"yes"| trashed
  hastrash -->|"no"| skip
  trashed -->|"Deleted"| del
  trashed -->|"Failure"| trashFail
  trashed -->|"not trashed"| skip
  skip -->|"yes"| skipped
  skip -->|"no"| exif
  exif --> valid
  valid -->|"no"| invalid
  valid -->|"yes"| s1
  s1 -->|"yes"| s2
  s2 -->|"yes"| s3
  s3 -->|"yes"| s4
  s4 -->|"yes"| s5
  s1 -->|"no"| flag
  s2 -->|"no"| flag
  s3 -->|"no"| flag
  s4 -->|"no"| flag
  flag -->|"Reprocess, with the new name"| reproc
  flag -->|"Deleted"| delStep
  flag -->|"Modified, only under --dryrun"| dryMod
  flag -->|"Failure"| failStep
  s5 --> dcap
  dcap -->|"yes"| dryMod
  dcap -->|"no"| setdb
  setdb -->|"yes"| mark --> okEnd
  setdb -->|"no"| okEnd
  classDef suspect stroke:#c00,stroke-width:2px,stroke-dasharray:5 3
```

The trash check runs only with `--db`, before the already-processed skip. A file is marked processed only when every step passes. So this run does not mark a deleted or renamed file, a trashed file whose delete failed, or a file a dry run would change.

#### Process Trash Check

The image hash comes from the cataloged row, and only under `--imagehash`. Without it the image hash lookup always answers no.

```mermaid
flowchart TD
  start["ProcessTask.TryDeleteIfTrashedAsync(): check the SHA-1 and image hash"]
  sha{"TrashDatabase.Sha1ExistsAsync(): SHA-1 in the trash DB?"}
  img{"TrashDatabase.ImageHashExistsAsync(): image hash in the trash DB?"}
  keep(["Returns no result, pipeline continues"])
  dry{"--dryrun?"}
  dryDel(["Returns Deleted, counted Deleted, nothing removed"])
  del["MediaUtilities.TryDeleteFile(), then Sidecar.DeleteOf(): delete with no backup, even without --skipbackup"]
  delOk(["Returns Deleted, row kept, counted Deleted"])
  delFail(["Log an error, return Failure, counted Failed, this run does not mark the row"])

  start --> sha
  sha -->|"yes"| dry
  sha -->|"no"| img
  img -->|"yes"| dry
  img -->|"no"| keep
  dry -->|"yes"| dryDel
  dry -->|"no"| del
  del -->|"deleted"| delOk
  del -->|"IOException or UnauthorizedAccessException"| delFail
  classDef suspect stroke:#c00,stroke-width:2px,stroke-dasharray:5 3
```

#### Process Renames

RenameMismatchedMimeExtensions runs first, then LowercaseExtension. Neither takes a backup, so undo cannot restore the old name. A failed rename throws to the per-file catch, and a name that another process took first gives the next one.

```mermaid
flowchart TD
  m0["ProcessTask.RenameMismatchedMimeExtensions(): compare the name to the content"]
  m1{"ExifTool returned a FileTypeExtension?"}
  m2{"Expected extension is a supported one?"}
  m3["ProcessTask.GetFileMediaExtension(): split the base name and trailing media extensions"]
  m4{"Trailing media extensions equal the expected one?"}
  m5{"--dryrun?"}
  m6["ProcessTask.RenameToFreeName(): base name plus the expected extension"]
  c0["ProcessTask.LowercaseExtension(): check the extension case"]
  c1{"ProcessTask.HasCapitalInExtension(): any capital in the extension?"}
  c2{"--dryrun?"}
  c3["ProcessTask.RenameToFreeName(): same name with a lower-case extension"]
  pass(["Step passes, next step runs"])
  dryEnd(["Return Modified, counted Modified, nothing renamed"])
  taken{"ProcessTask.IsNameTaken(): target held in any case by another file or a sidecar of another, or reserved by another flow?"}
  r1["Sidecar.TryMoveToFreeName(): claim the target name, then move there"]
  r2["ProcessRunState.ReserveFreeName(): pick name_N, then Sidecar.TryMoveToFreeName(): claim it and move there"]
  queue["ProcessTask.ReProcess(): return Reprocess with the new name"]
  reproc(["Reprocess, counted Modified"])

  m0 --> m1
  m1 -->|"no"| pass
  m1 -->|"yes"| m2
  m2 -->|"no"| pass
  m2 -->|"yes"| m3 --> m4
  m4 -->|"yes"| pass
  m4 -->|"no"| m5
  m5 -->|"yes"| dryEnd
  m5 -->|"no"| m6 --> taken
  c0 --> c1
  c1 -->|"no"| pass
  c1 -->|"yes"| c2
  c2 -->|"yes, a later step can still count the file"| pass
  c2 -->|"no"| c3 --> taken
  taken -->|"no"| r1 --> queue
  taken -->|"yes"| r2 --> queue
  queue --> reproc
  classDef suspect stroke:#c00,stroke-width:2px,stroke-dasharray:5 3
```

The old path keeps its database row and the new name gets a fresh row in its next pass.

#### Process Live Photos

Every file reaches this step, and a file that is not .mov, .mp4, or .mkv passes it unchanged. An .mkv is checked for the short clip rule alone, and one with no duration is not short. Any other GetDurationAsync output that is not a number throws to the per-file catch.

```mermaid
flowchart TD
  l0["ProcessTask.DeleteLivePhotosAsync(): live photo and short clip check"]
  l1{"Extension .mov, .mp4 or .mkv?"}
  pass(["Step passes, next step runs"])
  l2["ProcessTask.GetDurationAsync(): ffprobe format duration"]
  l3{"Duration at or below --duration, default 1s?"}
  sdry{"--dryrun?"}
  dryEnd(["Return Deleted, counted Deleted, nothing removed"])
  sskip{"--skipbackup?"}
  sdel["File.Delete the clip"]
  smark{"ProcessTask.CullFile(): this run converted the clip?"}
  sout["File.Delete the clip and its marker, the original stays in its backup"]
  sbak["ProcessTask.BackupFile(): rename the clip to name.bak"]
  delEnd(["Deleted, counted Deleted"])
  lmkv{"Extension .mkv?"}
  hasdb{"--db given?"}
  k1{"Video has a ContentIdentifier?"}
  k2["Database.GetByPathAsync(): read the video's own row"]
  k3["Database.FindImagePathByContentIdentifierAsync(): a still row, not the video's bytes"]
  k4{"Still row found, even for a file now gone?"}
  long{"Duration 4s or longer?"}
  warnLong["Log a warning that a long clip has a matching still"]
  f1["ProcessTask.FindCompanionImagePath(): same stem still in the same folder"]
  f2{"Companion found?"}
  f3{"Duration 4s or longer?"}
  f4["MediaUtilities.GetExifToolJsonAsync(): read the companion ContentIdentifier"]
  f5{"Both ContentIdentifiers present and equal?"}
  dl["ProcessTask.DeleteVideo(): remove the live video"]
  ddry{"--dryrun?"}
  dskip{"--skipbackup?"}
  ddel["File.Delete the video"]
  dmark{"ProcessTask.CullFile(): this run converted the video?"}
  dout["File.Delete the video and its marker, the original stays in its backup"]
  dbak["ProcessTask.BackupFile(): rename the video to name.bak"]

  l0 --> l1
  l1 -->|"no"| pass
  l1 -->|"yes"| l2 --> l3
  l3 -->|"yes"| sdry
  sdry -->|"yes"| dryEnd
  sdry -->|"no"| sskip
  sskip -->|"yes"| sdel --> delEnd
  sskip -->|"no"| smark
  smark -->|"yes"| sout --> delEnd
  smark -->|"no"| sbak --> delEnd
  l3 -->|"no"| lmkv
  lmkv -->|"yes"| pass
  lmkv -->|"no"| hasdb
  hasdb -->|"yes"| k1
  k1 -->|"no"| pass
  k1 -->|"yes"| k2 --> k3 --> k4
  k4 -->|"no"| pass
  k4 -->|"yes"| long
  long -->|"yes"| warnLong --> pass
  long -->|"no"| dl
  hasdb -->|"no"| f1 --> f2
  f2 -->|"no"| pass
  f2 -->|"yes"| f3
  f3 -->|"yes"| warnLong
  f3 -->|"no"| f4 --> f5
  f5 -->|"no"| pass
  f5 -->|"yes"| dl
  dl --> ddry
  ddry -->|"yes"| dryEnd
  ddry -->|"no"| dskip
  dskip -->|"yes"| ddel --> delEnd
  dskip -->|"no"| dmark
  dmark -->|"yes"| dout --> delEnd
  dmark -->|"no"| dbak --> delEnd
  classDef suspect stroke:#c00,stroke-width:2px,stroke-dasharray:5 3
```

The short clip rule needs no still and runs before any pairing. A deleted video keeps its database row.

#### Process Video Conversion

With `--report` a dry run also probes a re-encode source, so the report names the streams a live run would leave out. With `--datepath` too, it infers a missing date from the path, so the report names the date a live run would write.

The temporary output is stem.temp, the source path with its extension changed. `NameClaim.CreateTemporary()` creates it as an empty file. Where a file or a sidecar has that name, it takes stem.temp_1, and a warning names each file in the way. The stem stays, since ExifTool finds the source by it. A finally block deletes the temporary output unless it became the output. A single-frame or short GIF becomes a PNG rather than an MP4. As an MP4 it would meet the short clip rule in Process Live Photos in its next pass. A GIF that ffprobe gives no duration, such as a GIF87a still, counts as a still too.

A .mts, .m2ts, .m2t, or .mkv source is remuxed, and its codecs choose the container. MP4 is used when the table in MediaStreams takes every stream. Otherwise mkvmerge writes MKV, and a source that is already MKV stays. A data stream fits neither container, so it takes no part in the choice. Both remux tools can leave a stream out and still report success, so the output is probed again.

A re-encode maps every video, audio, and subtitle stream, since FFmpeg otherwise keeps one of each type. It maps `0:V?`, which leaves out cover pictures that libx264 would encode as a second video. A .mov or .mp4 is converted when any audio stream is PCM, and the PCM streams are encoded. So is audio in a codec that `MediaStreams.FitsMp4()` rejects, and the other audio is copied. Subtitles become `mov_text`, so a bitmap subtitle makes FFmpeg fail instead of being dropped. The output is probed again here too.

```mermaid
flowchart TD
  v0["ProcessTask.ConvertVideoAsync(): pick the job by extension"]
  v1{"Extension .mts, .m2ts, .m2t or .mkv?"}
  probe["ProcessTask.ProbeStreamsAsync(): ffprobe lists every stream"]
  fit{"MediaStreams.FitsMp4(): MP4 holds every stream?"}
  ismkv{"Extension .mkv?"}
  tomkv["Remux into MKV"]
  vg{"Extension .gif?"}
  gd["ProcessTask.IsStillOrShortGifAsync(): ffprobe frame count and format duration"]
  gq{"One frame, duration not a number, or at or below --duration, default 1s?"}
  still["Convert the first frame to a PNG still"]
  v2{"Extension .asf, .wmv, .avi or .3gp?"}
  v3{"Extension .mov or .mp4?"}
  v4{"ProcessTask.ProbeStreamsAsync(): any audio stream is PCM?"}
  pass(["Step passes, next step runs"])
  remux["Remux every video, audio and subtitle stream into MP4"]
  reenc["Re-encode every stream to H.264, AAC and mov_text in MP4"]
  aac["Re-encode PCM audio and audio MP4 cannot hold to AAC, copy the rest"]
  dry{"--dryrun?"}
  dryEnd(["Return Modified, counted Modified, nothing converted"])
  src["ProcessTask.ProbeStreamsAsync(): list the streams of a re-encode source, none for a still"]
  tmp["NameClaim.CreateTemporary(): create stem.temp, or stem.temp_N where that is taken"]
  ff["FFmpeg or mkvmerge writes stem.temp"]
  lost{"Not a still, and fewer streams of any type?"}
  lostEnd(["Failure, stem.temp removed, original untouched, counted Failed"])
  ffEnd(["Exception to the per-file catch, stem.temp removed, counted Failed"])
  meta["ProcessTask.WriteConvertedMetadataAsync(): put the metadata on stem.temp, see below"]
  metaEnd(["Failure or exception, stem.temp removed, original untouched, counted Failed"])
  flush["Set the original mtime on stem.temp, then MediaUtilities.FlushToDisk()"]
  bak["ProcessTask.BackupFile(): rename the original to name.bak"]
  outName["ProcessRunState.ReserveFreeName(): stem.mp4, stem.mkv or stem.png, or stem_N with it"]
  claim["Sidecar.TryMoveToFreeName(): claim the output name with an empty file"]
  sb{"--skipbackup?"}
  marker["Write name.bak.out holding the output name"]
  mv["Move stem.temp over the empty file"]
  left["ProcessTask.RollBackConversion(): move name.bak back, remove the marker, then rethrow"]
  leftEnd(["Exception to the per-file catch, counted Failed"])
  commit(["Output in place, continue in Process Video Commit"])

  v0 --> v1
  v1 -->|"yes"| probe --> fit
  fit -->|"yes"| remux --> dry
  fit -->|"no"| ismkv
  ismkv -->|"yes"| pass
  ismkv -->|"no"| tomkv --> dry
  v1 -->|"no"| vg
  vg -->|"yes"| gd --> gq
  gq -->|"yes"| still --> dry
  gq -->|"no"| reenc
  vg -->|"no"| v2
  v2 -->|"yes"| reenc --> dry
  v2 -->|"no"| v3
  v3 -->|"no"| pass
  v3 -->|"yes"| v4
  v4 -->|"no"| pass
  v4 -->|"yes"| aac --> dry
  dry -->|"yes"| dryEnd
  dry -->|"no"| src --> tmp --> ff
  ff -->|"failed exit or exception"| ffEnd
  ff -->|"output written"| lost
  lost -->|"yes"| lostEnd
  lost -->|"no"| meta
  meta -->|"a write fails"| metaEnd
  meta --> flush --> bak --> outName --> claim
  claim -->|"another process has the name"| outName
  claim -->|"claimed"| sb
  claim -->|"exception"| left
  flush -->|"exception"| metaEnd
  sb -->|"no"| marker --> mv
  sb -->|"yes"| mv
  marker -->|"exception"| left
  mv -->|"exception"| left
  left --> leftEnd
  mv --> commit
  classDef suspect stroke:#c00,stroke-width:2px,stroke-dasharray:5 3
```

The original stays under its own name until the output is whole, has its metadata, and is flushed. So a kill before that leaves the original for the next run, which converts again. That run keeps the old stem.temp, since another run could still be writing it. The original is then renamed aside in both modes before the output takes a name. Under `--skipbackup` no marker records the pairing. A failure between those two renames puts the original back under its own name. A kill between them leaves the original as name.bak and the finished output as stem.temp, and the next run takes neither. It can also leave the empty file of the claim, which the next run counts as invalid and names in a warning. The marker is written only while the claim holds the name, since undo deletes the file a marker names. So at that moment the marker cannot name a file of another process. Where the named file is still empty, undo leaves it.

#### Process Video Commit

The metadata goes on stem.temp before either file is renamed, so a failed write removes only that file. ExifTool cannot write MKV, so mkvpropedit writes the date, make, and model of an MKV output. An MP4 output also gets the make and model a camera wrote in the video stream. ExifTool reads the type of an MP4 or a PNG from its content, so the temporary extension does not matter to it. The original is deleted under `--skipbackup` only after the output has its final name.

`ProcessTask.MergeSidecarAsync()` copies the sidecar over what came from the original. When the sidecar holds tags, it first clears the tag fields of the output, since one left over could hide them. A sidecar date replaces every other date. For an MKV output the sidecar is copied to `stem.temp.xmp`, so it takes its final name with the output. A sidecar that ExifTool cannot read fails the conversion before it starts.

`Sidecar.TryMoveToFreeName()` does the renames in `process` and `undo`, and `Sidecar.MoveWithFile()` those to and from a backup name in `process`. Both move the sidecar first, and back again when the file cannot follow. The case variant rename is an exception for an unsupported type. `FileEnumerator` lists the XMP file of such a type, so `ProcessCommand` renames the media file alone. The XMP file keeps its name unless it has a case variant too. `Sidecar.IsNameTaken()` counts a name as taken when only a sidecar holds it. `ProcessTask.FindOutputSidecar()` sets the path for the report after each pass.

```mermaid
flowchart TD
  w0["ProcessTask.WriteConvertedMetadataAsync(): put the metadata on the output"]
  wk{"MKV output?"}
  w6{"Source or its sidecar has a created date, make, model, or tags, or --datepath infers a date?"}
  w7["MkvMetadata.WriteAsync(): merge them into the tags of the output"]
  w1["MediaUtilities.WriteExifToolAsync(): copy all tags from the original, then ProcessTask.MergeSidecarAsync(): copy all from its sidecar"]
  w2{"Copy failed?"}
  w3{"A created date from the sidecar, the source, or --datepath, or a make, model, or MKV keyword for an MP4?"}
  w4["MediaUtilities.WriteExifToolAsync(): write the created date tags, make, model, and keywords"]
  w5{"Second write failed?"}
  wxEnd(["Exception to the per-file catch, stem.temp removed, counted Failed"])
  f0["Log an error naming stem.temp and the original"]
  failEnd(["Failure, stem.temp removed, counted Failed"])
  swap["Flush stem.temp and swap the names, see Process Video Conversion"]
  sb{"--skipbackup?"}
  cxEnd(["Exception to the per-file catch, output in place, counted Failed"])
  delOrig["File.Delete name.bak, the original"]
  rec["ProcessTask.RecordConvertedOutputAsync(): record the output; when this run converted the source, point the original's marker at it and delete the intermediate and its marker"]
  rq["ProcessTask.ReProcess(): return Reprocess with the output name"]
  rqEnd(["Reprocess, counted Modified"])

  w0 --> wk
  wk -->|"yes"| w6
  w6 -->|"no"| swap
  w6 -->|"yes"| w7 --> swap
  w7 -->|"exception"| wxEnd
  wk -->|"no"| w1 --> w2
  w1 -->|"exception"| wxEnd
  w2 -->|"yes"| f0
  w2 -->|"no"| w3
  w3 -->|"no"| swap
  w3 -->|"yes"| w4 --> w5
  w4 -->|"exception"| wxEnd
  w5 -->|"yes"| f0
  w5 -->|"no"| swap
  f0 --> failEnd
  swap --> sb
  sb -->|"yes"| delOrig --> rq
  sb -->|"no"| rec --> rq
  rec -->|"exception"| cxEnd
  delOrig -->|"exception"| cxEnd
  rq --> rqEnd
  classDef suspect stroke:#c00,stroke-width:2px,stroke-dasharray:5 3
```

The output runs the whole pipeline again in its next pass. That includes the short clip rule in Process Live Photos.

### Import

#### Import Run

The command lists every file under `--path` before it opens any database. It then opens `--trashdb`, `--skipdb`, and `--db` in that order, nested, and runs the files in parallel.

```mermaid
flowchart TD
  start["ImportCommand.ExecuteAsync(): start the import"] --> runner["CommandRunner.RunAsync(): wrap the whole run"]
  runner --> prepare["RunReport.PrepareAsync(): with --report, need ExifTool 12.63 or newer and a path that can be written"]
  prepare -->|"exception"| exitError
  prepare --> enum["FileEnumerator.Enumerate(): list every file under --path but unfinished import copies and sidecars"]
  enum -->|"exception, e.g. unreadable subdirectory"| exitError(["Exit 1 Error"])
  enum --> trashQ{"--trashdb given?"}
  trashQ -->|"yes"| trashOpen["TrashDatabase.InitializeAsync(): open read-only, validate the schema"]
  trashQ -->|"no"| skipQ{"--skipdb given?"}
  trashOpen --> skipQ
  skipQ -->|"yes"| skipOpen["Database.InitializeAsync(): open the skip database read-only"]
  skipQ -->|"no"| dbQ{"--db given?"}
  skipOpen --> dbQ
  dbQ -->|"yes"| dbOpen["Database.InitializeAsync(): check that --db takes a write, create or upgrade the catalog, under --dryrun an in-memory copy with no write check"]
  dbOpen -->|"--db cannot be written"| exitError
  dbOpen --> dbVer["MediaUtilities.EnsureImageHashSupportAsync(): require ExifTool 12.63 or newer"]
  dbQ -->|"no"| ihQ{"--imagehash?"}
  dbVer --> ihQ
  ihQ -->|"yes"| warn["TrashDatabase.WarnIfImageHashMissing(): warn when trash db has no image_hash"]
  warn --> ihVer["MediaUtilities.EnsureImageHashSupportAsync(): require ExifTool 12.63 or newer"]
  ihQ -->|"no"| exec["ImportTask.ExecuteAsync(): run files in parallel, up to --threads"]
  ihVer --> exec
  exec -->|"each file"| perFile["ImportTask.ImportFileAsync(): import one file, see the stages below"]
  perFile -->|"returns a result"| release["ImportTask.ReleaseClaims(): keep claims if Imported, a moved file was kept, or a library copy was found, else free them"]
  release --> counted(["Counted under the returned result"])
  perFile -->|"exception other than cancel"| perFileCatch["ImportTask.ReleaseClaims(): free claims, then log the file"]
  perFileCatch --> countedFailed(["Counted Failed"])
  perFile -->|"cancel"| cancelled(["Rethrown, continues in Run Flow"])
  exec -->|"all files done"| deQ{"--deleteempty?"}
  deQ -->|"no"| summary["ImportCommand.ExecuteAsync(): log every counter"]
  deQ -->|"yes"| outQ{"--outpath exists?"}
  outQ -->|"no"| outMissing["DirectoryCleaner.DeleteEmptyDirectories(): nothing to clean, 0 deleted"]
  outMissing --> summary
  outQ -->|"yes"| clean["DirectoryCleaner.DeleteEmptyDirectories(): prune --outpath only, never --path, keep an unreadable directory"]
  clean --> summary
  summary --> report["RunReport.WriteAsync(): with --report, write the report and rename it into place"]
  report -->|"exception"| exitError
  report --> exitQ{"Failed or Invalid above 0?"}
  exitQ -->|"yes"| exitFailed(["Exit 2 Failed"])
  exitQ -->|"no"| exitSuccess(["Exit 0 Success"])
  classDef suspect stroke:#c00,stroke-width:2px,stroke-dasharray:5 3
```

Any exception before `ImportTask.ExecuteAsync()` starts, such as a bad schema, a `--db` that cannot be written, or an old ExifTool, reaches `CommandRunner.RunAsync()` and exits 1. Ignored, Skipped, SkippedBySkipDb, and TrashedInImmich all leave the exit code at 0.

#### Import Per-File Checks

Each file runs the checks below in this order. The first check that matches decides the result. Exceptions from every step here go to the per-file catch in `ImportTask.ExecuteAsync()`, which counts the file Failed.

```mermaid
flowchart TD
  start["ImportTask.ImportFileAsync(): start one file"] --> extQ{"Extension in the supported media list?"}
  extQ -->|"no"| track["SkippedExtensionTracker.Track(): note the extension"]
  track --> ignored(["Counted Ignored"])
  extQ -->|"yes"| anyDbQ{"Any of --db, --skipdb, --trashdb, --report given?"}
  anyDbQ -->|"no"| metaQ{"Metadata already read for --imagehash?"}
  anyDbQ -->|"yes"| cache["Database.GetByPathAsync(): read the --db row for the source path"]
  cache --> hash["Database.ResolveHashesAsync(): reuse cached hashes if size and mtime match without --rehash"]
  hash --> trashQ{"TrashDatabase.Sha1ExistsAsync(): --trashdb holds the SHA-1?"}
  trashQ -->|"yes"| trashed(["Counted TrashedInImmich"])
  trashQ -->|"no, or no --trashdb"| skipQ{"Database.FindPathBySha256Async(): --skipdb holds the SHA-256?"}
  skipQ -->|"yes"| skipDb(["Counted SkippedBySkipDb"])
  skipQ -->|"no, or no --skipdb"| dbQ{"Database.FindPathBySha256Async(): --db holds the SHA-256?"}
  dbQ -->|"yes"| skipped(["Counted Skipped"])
  dbQ -->|"no, or no --db"| ihQ{"--imagehash with --db or --trashdb?"}
  ihQ -->|"no"| claimDbQ{"--db given?"}
  ihQ -->|"yes"| ihMeta["ImportTask.GetFileMetaAsync(): catalog read with the image data hash"]
  ihMeta --> ihEmpty{"Image data hash present?"}
  ihEmpty -->|"no"| claimDbQ
  ihEmpty -->|"yes"| ihTrash{"TrashDatabase.ImageHashExistsAsync(): trash db holds the image hash?"}
  ihTrash -->|"yes"| trashed
  ihTrash -->|"no"| ihDb{"Database.FindPathByImageHashAsync(): a --db row has the image hash?"}
  ihDb -->|"yes"| skipped
  ihDb -->|"no"| claimDbQ
  claimDbQ -->|"no"| metaQ
  claimDbQ -->|"yes"| claim{"ImportTask.ClaimedByAsync(): SHA-256 or image hash held in this run?"}
  claim -->|"held, owner imported, kept its moved file, or found its library copy"| skipped
  claim -->|"held, owner freed the claim"| claim
  claim -->|"this file takes the claim"| metaQ
  metaQ -->|"yes"| validate
  metaQ -->|"no"| meta["ImportTask.GetFileMetaAsync(): read metadata, an IOException gives none"]
  meta --> validate{"ExifToolJson.ParseValidate(): validate verdict counts errors?"}
  validate -->|"yes"| invalid(["Counted Invalid"])
  validate -->|"no, warnings ignored"| next(["Continues in Import Destination"])
```

A claim waiter blocks until the owner finishes, then loops if the owner freed the claim. An owner that kept its moved file in `--outpath` holds the claim, though it counts Failed. So does an owner Skipped because the library already holds its copy. A file is Skipped by a claim only after it passed every database check.

#### Import Destination

The folder date comes from `--date`, else the inferred path date, else the parsed metadata date, else `DateTime.MinValue`. The date of a sidecar beside the source comes ahead of the one in the media file. A dry run ends here, before any file or database write. Where values go to a sidecar the source already has, `MediaUtilities.TestExifToolWriteAsync()` first tries the write with standard output as its target. ExifTool can write to some files that it cannot read as XMP, so only a trial shows which damaged sidecar fails.

```mermaid
flowchart TD
  start["ExifToolJson.GetDate(): walk the date tags in priority order"]
  start --> dateQ{"--date?"}
  dateQ -->|"yes"| given["Use the given date for the folder and the later date write"]
  given --> build
  dateQ -->|"no"| dpQ{"--datepath?"}
  dpQ -->|"no"| getDate
  dpQ -->|"yes"| setQ{"ExifToolJson.IsDateSet(): metadata has a date that parses?"}
  setQ -->|"yes"| getDate{"ExifToolJson.GetDate(): date string parses, with or without sub-seconds, a time zone offset, or a seconds part?"}
  setQ -->|"no"| infer{"DateFromPath.InferCreatedDateBelow(): date in the file name or the directories below --path?"}
  infer -->|"yes"| inferred["Use the inferred date for the folder and the later date write"]
  infer -->|"no"| inferWarn["Log a warning, no inferred date"]
  inferWarn --> getDate
  getDate -->|"yes"| build
  getDate -->|"no"| minDate["Folder date is DateTime.MinValue, so 0001/01/01"]
  minDate --> build
  inferred --> build["ImportTask.BuildDestinationPath(): --outpath, date by --format, file name"]
  build --> writeQ{"Detected file type MKV or in the ExifTool write list?"}
  writeQ -->|"no"| toSidecar["Any tags, given date, or inferred date go to the sidecar"]
  writeQ -->|"yes"| logDate["With --date, log the date the file gets and the one it replaces"]
  logDate --> tags["ImportTask.ComputePathTags(): directory names under --path, with --tagpath"]
  tags --> addTags["Add the --tags values"]
  toSidecar --> libQ{"--db given, nothing to write into the media file, and ImportTask.FindLibraryCopyAsync(): a library file under the name in any case, or its _N names up to the first free one, has the SHA-256?"}
  addTags --> libQ
  libQ -->|"yes"| libRow["ImportTask.WriteRowAsync(): keep the claims, then write the missing row, not under --dryrun"]
  libRow --> libSkipped(["Counted Skipped"])
  libQ -->|"no"| unique["ImportTask.ReserveDestination(): add _1, _2 when the name exists in any case or a file in this run holds it"]
  unique --> dryQ{"--dryrun?"}
  dryQ -->|"yes"| dryTrial{"Values go to a sidecar of the source, and MediaUtilities.TestExifToolWriteAsync() fails, with --failunwritable?"}
  dryTrial -->|"yes"| dryFailed(["Counted Failed, nothing written"])
  dryTrial -->|"no"| dryImported(["Counted Imported, nothing written"])
  dryQ -->|"no"| next(["Continues in Import Copy and Writes"])
  classDef suspect stroke:#c00,stroke-width:2px,stroke-dasharray:5 3
```

A kill between the rename to the library name and the database row leaves a whole library file with no row. `ImportTask.FindLibraryCopyAsync()` finds that file on the next run, which writes the row and skips the source. It looks at the wanted name and each `_N` name up to the first free one, in any case. A copy past a free name is missed. It compares sizes first and hashes only a file of the same size. A copy that got a date or tags no longer equals its source, so such a kill still makes the next run import a duplicate. The check does not run when the source has a date or tags to write into the media file. A library file equal to that source lacks them, as after a kill of `--move` before its writes. Where values go to a sidecar, only a copy with a sidecar counts, since the sidecar lands first.

`ImportTask.BuildDestinationPath()` lowercases the last extension and keeps the rest of the source name, which is never renamed. `MediaUtilities.FindFilesIgnoringCase()` matches a taken name in any case, and the claims of one run do the same. Existing library files are not renamed.

The destination name is one of the file's claims, so a parallel file with the same name and date takes the next `_N` name. The name is kept or freed with the file's other claims, so a dry run reports the names a live run would pick.

In a sidecar `XMP:DateTimeOriginal` comes first. `ExifToolJson.IsDateSet()` is true only when `GetDate()` parses the date, so `--datepath` is tried for a zero or malformed date too. A date with a time zone offset files under the clock time it records, the same reading a date without an offset gets. A `Z` date, as Matroska stores, is that UTC clock time. `GetDate()` takes the first date tag that parses, so a zero date in one tag does not hide a valid one in another. The Matroska date is read from `Matroska:DateTimeOriginal`, then `Matroska:CreateDate`, with `RIFF:DateTimeOriginal` after them for an AVI. `XMP:DateTimeOriginal`, `XMP:DateCreated`, and `Composite:DateTimeCreated`, which holds the IPTC date and time, and then `IPTC:DateCreated` come last. A day with no time in any of these tags reads as midnight, and only when no tag holds a date with a time.

#### Import Copy and Writes

Before the transfer, `ImportTask.StageSidecarAsync()` builds the sidecar under a `.photocleaner-` name. It copies the source's sidecar when there is one, then writes the values that the media type cannot hold. Immich reads the sidecar first, so one that already holds a date or tags gets the new ones as well as the media file. A failed write fails the file under `--failunwritable`. Otherwise it is a warning, and an existing sidecar is carried as it was.

`ImportTask.PlaceSidecar()` renames the sidecar into place just before the media file. A kill in between then leaves a sidecar beside the empty file that holds the name, never a library file that lacks its values. `ReserveDestination` treats a name as taken when only a sidecar has it, so the next run does not adopt that one. A file that does not reach the library takes its sidecar with it, on every path out of `ImportFileAsync()`. Under `--move` the source's sidecar is deleted last.

An MKV takes its date and tags in one `MkvMetadata` write. `mkvpropedit` replaces tags as a whole, so `mkvextract` reads them first and the new values are merged in. A replaced date also removes the segment date, in a second `mkvpropedit` call. One call for both can leave ExifTool unable to find the tags. `mkvpropedit` edits in place and a moved file can be the only copy, so `--move` edits a copy and renames it over the file.

For any other type, a `--date` write replaces the date the file holds. `MediaUtilities.CreateDateOptions()` first clears the tags in `s_clearDateTags`, with their offsets and sub-seconds, in every group ExifTool can write. Otherwise an XMP, IPTC, or Apple `CreationDate` tag could keep the old date, and a reader may prefer that tag. In a video, `ModifyDate`, `TrackCreateDate`, and `MediaCreateDate` are set to the new date, or cleared for a date up to 1970-01-01. The modified dates of an image, the `TrackModifyDate` and `MediaModifyDate` of a video, and the GPS times stay. Import picks the tags by the detected type, since ExifTool writes image tags to a video named `.heic` without an error. A `--datepath` write clears nothing apart from the QuickTime dates of an old video date, since it runs only where no date parses.

ExifTool writes no XMP to a file that sets an XMP property twice, as a JPEG with two XMP packets can. It exits 0 with a warning, and still writes EXIF and IPTC. Import takes that warning as a failure, calls `MediaUtilities.MergeXmpAsync()`, and repeats the write. Only `-m` merges the packets, and `-m` also lets damaged EXIF or IPTC lose data without a warning. The merge is therefore a write of its own that changes no EXIF or IPTC tag, and it never follows a write with an error. ExifTool keeps the first value of a property. So the merge also adds the tags of the later packets, and sets `DateCreated` to the value that `import` read. A read before and after finds what is lost, for the log and the `ConflictingMetadata` code of the report.

For those types the created-date write runs before the tag write, and `MediaUtilities.RefreshIptcDigestAsync()` runs after both. Either write can change the IPTC block, and a reader prefers IPTC to XMP while the stored digest does not match it. ExifTool pads the block of a TIFF or DNG after it computes a `new` digest. The refresh is therefore a write of its own, and it copies `CurrentIPTCDigest`. A digest that was stale before stays stale, as ExifTool's own MWG writes leave it. Refreshing it would hide every IPTC value that is newer than its XMP copy. `AddTags()` puts a `TagsList` in front of the hidden `XMP:Subject` there.

The mtime restore runs after every write. The database row describes the source path and its hashes, not the destination.

A copy gets its library name last, so a kill before that leaves no unfinished file under it. It is first copied to `name.ext.temp`, an extension other tools ignore. Where a date or tags are to be written, the whole copy is then renamed to `.photocleaner-name.ext`, with the extension of its content. The run reserves and claims that name, as it does a library name. ExifTool picks the format to write by the extension. It refuses a HEIC named `.jpg`, and writes a NEF named `.temp` as a plain TIFF. `FileEnumerator` skips the `.photocleaner-` names with a warning, so no command takes one for a finished file.

A move is one rename, since a temporary name could strand the only copy. `MediaUtilities.TryRename()` calls the rename of the system, which replaces the claimed name and never copies. Only its refusal shows that the names are on different volumes, since two mounts of one disk refuse a rename as well. The file is then copied, flushed, and renamed, and the source is deleted last. Where the source cannot be deleted, the library file stays like any moved file, with its writes, its row, and its claims. The file is counted Failed, and an error names the source. Removing the library file instead could delete the only copy, if the source is lost in between. The metadata writes follow the move in both cases, so a kill can leave a moved file without them. Most are made in place. An MKV, and a file whose extension stands for another format than its content, go through `ImportTask.WriteThroughCopyAsync()`. It writes to a hidden copy and renames that over the file.

`File.Copy` takes no token, so it runs on a pool thread and the kill token abandons it. It stays in use because it clones the file where the volume can. On Windows an abandoned copy holds its temporary file open, so that file can stay.

```mermaid
flowchart TD
  start["ImportTask.ImportFileAsync(): read source size and mtime, create the date folder"]
  start --> sideQ{"Source has a sidecar, or values go to one?"}
  sideQ -->|"no"| mvQ{"--move?"}
  sideQ -->|"yes"| sideW["ImportTask.StageSidecarAsync(): copy the sidecar and write its values under a staged name"]
  sideW -->|"written, or a warning"| mvQ
  sideW -->|"write failed, --failunwritable"| failed
  mvQ -->|"yes"| move["ImportTask.MoveIntoPlaceAsync(): claim, place any sidecar, and rename. Between volumes, release the claim, copy, flush, claim again, place, and delete the source"]
  mvQ -->|"no"| copy["ImportTask.CopyToTemporaryAsync(): copy to name.ext.temp"]
  move -->|"IOException or access denied"| ioCatch["Log failed to copy or move"]
  copy -->|"IOException or access denied"| ioCatch
  move -->|"kill"| killed["Temporary copy removed, source kept"]
  copy -->|"kill"| killed
  killed --> exitError
  ioCatch --> failed(["Counted Failed"])
  move --> nameQ{"A date or tags to write, to an MKV or under an extension of another format?"}
  nameQ -->|"yes"| through["ImportTask.WriteThroughCopyAsync(): make the writes below on a hidden copy, then rename it over the file"]
  through --> mkvQ{"Detected type MKV?"}
  through -->|"IOException or access denied"| writeMvQ
  nameQ -->|"no"| mkvQ
  copy --> stage["With a date or tags to write, rename to MediaUtilities.StagedFileName, with the extension of the content"]
  stage --> mkvQ
  mkvQ -->|"yes"| mkvW["ImportTask.WriteMkvMetadataAsync(): write any date and tags together"]
  mkvW --> mkvOk{"ImportTask.ReportWrite(): MKV write succeeded, or nothing to write?"}
  mkvOk -->|"yes"| mtime
  mkvOk -->|"no"| writeMvQ
  mkvQ -->|"no"| dateQ{"Given or inferred date, and writable type?"}
  dateQ -->|"yes"| dateW["MediaUtilities.TrySetCreateDateAsync(): write the created date"]
  dateW --> dateOk{"ImportTask.ReportWrite(): created-date write succeeded, not reported unchanged?"}
  dateQ -->|"no"| tagQ{"Any tags to apply?"}
  dateOk -->|"yes"| tagQ
  dateOk -->|"no"| writeMvQ{"--move?"}
  tagQ -->|"yes"| tagW["ImportTask.ApplyTagsAsync(): write the tags to each field that needs them"]
  tagW --> tagOk{"ImportTask.ReportWrite(): tag write succeeded, not reported unchanged?"}
  tagOk -->|"no"| writeMvQ
  writeMvQ -->|"no"| rollback["ImportTask.RemoveCopy(): undo the copy"]
  writeMvQ -->|"yes, keep the moved file"| mtime
  tagQ -->|"no"| digestQ{"A date or tags written, and the stored IPTC digest matched before?"}
  tagOk -->|"yes"| digestQ
  digestQ -->|"yes"| digestW["MediaUtilities.RefreshIptcDigestAsync(): match the digest to the IPTC block"]
  digestW --> digestOk{"ImportTask.ReportWrite(): digest write succeeded?"}
  digestOk -->|"no"| writeMvQ
  digestOk -->|"yes"| mtime["ImportTask.RestoreSourceTime(): restore the source mtime"]
  digestQ -->|"no"| mtime
  mtime -->|"IOException or access denied"| timeMvQ{"--move?"}
  timeMvQ -->|"no"| rollback
  timeMvQ -->|"yes, keep the moved file"| rowQ
  rollback --> delQ{"Copy removed, or still under a temporary name?"}
  delQ -->|"yes"| failed
  delQ -->|"no"| copyLeft["Log an error naming the copy, copy kept with no row, claims kept, S12"]:::suspect
  copyLeft --> failed
  mtime --> placeQ{"--move?"}
  placeQ -->|"no"| place["Flush the copy, ImportTask.ClaimDestination(): claim the library name, then place any sidecar and rename the copy"]
  placeQ -->|"yes"| rowQ
  place -->|"exception"| rollback
  place --> rowQ{"ImportTask.WriteRowAsync(): --db given?"}
  rowQ -->|"no"| keptQ
  rowQ -->|"yes"| cachedQ{"Cached row for the source path?"}
  cachedQ -->|"no"| insert["Database.InsertAsync(): insert or ignore the source row"]
  cachedQ -->|"yes"| update["Database.UpdateHashesAsync(): new hashes, metadata, reset is_processed"]
  insert --> keptQ{"Moved file kept after a failed write or source delete?"}
  update --> keptQ
  keptQ -->|"no"| imported(["Counted Imported"])
  keptQ -->|"yes"| keepMoved["Moved file kept in --outpath, row written under --db, claims kept, error names the missing write or the source left behind"]
  keepMoved --> failed
  insert -->|"other exception"| rowMvQ{"--move?"}
  update -->|"other exception"| rowMvQ
  rowMvQ -->|"no"| rollback
  rowMvQ -->|"yes"| rowFail["Log an error naming the destination, moved file kept, no row, claims kept, S16"]:::suspect
  rowFail --> failed
  insert -->|"kill"| cancelQ
  update -->|"kill"| cancelQ
  place -->|"kill"| cancelQ
  dateW -->|"cancel"| cancelQ{"--move?"}
  tagW -->|"cancel"| cancelQ
  digestW -->|"cancel"| cancelQ
  mkvW -->|"cancel"| cancelQ
  through -->|"kill"| cancelQ
  cancelQ -->|"no"| cancelDel["ImportTask.RemoveCopy(): remove the copy"]
  cancelDel --> exitError(["Rethrown, continues in Run Flow"])
  cancelQ -->|"yes"| cancelMoved["Moved file stays, no row"]
  cancelMoved --> exitError
  classDef suspect stroke:#c00,stroke-width:2px,stroke-dasharray:5 3
```

Inside this stage a stop during the metadata writes removes the copy in copy mode and rethrows. Once those writes are done, only the kill token ends the rename and the row write, so a first stop still completes the file. In copy mode any other failure after the copy also removes the copy, before the file's claims are freed. So a failed write, a failed mtime restore, or a `SqliteException` from the row write leaves the source to import cleanly on the next run. A `SqliteException` still reaches the per-file catch in `ImportTask.ExecuteAsync()`, which counts the file Failed. A copy that cannot be removed stays instead, and the error names it. Under a temporary name it is not in the library, so it gets no row and frees its claims. Only a failed row write can leave a copy under its library name. That copy keeps its claims, so a matching file is skipped in this run, and it has no row, S12.

A moved file can be the only copy, so a failed write keeps it in `--outpath`. It gets the source mtime unless the mtime restore is the write that failed. Its row is still written, keyed by source path and hash as for an import, so a later copy is skipped. The file is counted Failed, and the error names the write that failed. Its claims stay held, so a matching file later in the run is skipped too. Any other exception after a move, such as a failed row write, also keeps the file and its claims. The moved file is in the library without its row. The error names the destination, S16.

### Index

#### Index Run

The index command requires `--db` and opens it read-write. It has no `--dryrun`, and it never removes a row.

```mermaid
flowchart TD
  start["IndexCommand.ExecuteAsync(): start the index"] --> runner["CommandRunner.RunAsync(): wrap the whole run"]
  runner --> enum["FileEnumerator.Enumerate(): list every file under --path but unfinished import copies and sidecars"]
  enum -->|"exception"| exitError(["Exit 1 Error"])
  enum --> open["DatabaseScope.RunAsync(): create the --db folder, open read-write"]
  open --> init["Database.InitializeAsync(): create the table, upgrade the schema"]
  init --> ver["MediaUtilities.EnsureImageHashSupportAsync(): require ExifTool 12.63 or newer"]
  init -->|"exception"| exitError
  ver -->|"too old or not found"| exitError
  ver --> exec["IndexTask.ExecuteAsync(): run files in parallel, up to --threads"]
  exec -->|"each file"| extQ{"Extension in the supported media list?"}
  extQ -->|"no"| track["SkippedExtensionTracker.Track(): note the extension"]
  track --> ignored(["Counted Ignored"])
  extQ -->|"yes"| file["IndexTask.IndexFileAsync(): index one file, see Index Per-File"]
  file -->|"Inserted"| inserted(["Counted Inserted"])
  file -->|"Updated"| updated(["Counted Updated"])
  file -->|"Unchanged"| unchanged(["Counted Unchanged"])
  file -->|"exception other than cancel"| failed(["Counted Failed"])
  file -->|"cancel"| cancelled(["Rethrown, continues in Run Flow"])
  exec -->|"all files done"| stale["Rows for files gone from --path stay in --db"]
  stale --> summary["IndexCommand.ExecuteAsync(): log every counter"]
  summary --> exitQ{"Failed above 0?"}
  exitQ -->|"yes"| exitFailed(["Exit 2 Failed"])
  exitQ -->|"no"| exitSuccess(["Exit 0 Success"])
  classDef suspect stroke:#c00,stroke-width:2px,stroke-dasharray:5 3
```

#### Index Per-File

Metadata is read only for a new row, new content, or a row whose metadata was never read. Exceptions from every step here go to the per-file catch in `IndexTask.ExecuteAsync()`, which counts the file Failed. A cancel is rethrown instead.

```mermaid
flowchart TD
  start["IndexTask.IndexFileAsync(): index one file"] --> cache["Database.GetByPathAsync(): read the row for this path"]
  cache --> hash["Database.ResolveHashesAsync(): reuse hashes if size and mtime match without --rehash, else hash"]
  hash -->|"exception, e.g. file gone"| failed(["Counted Failed"])
  hash --> needQ{"No row, new SHA-256, or row metadata unread?"}
  needQ -->|"yes"| read["IndexTask.ReadMetadataAsync(): catalog read, an ExifTool error leaves it unread"]
  needQ -->|"no"| rowQ{"Row exists?"}
  read --> rowQ
  rowQ -->|"no"| insert["Database.InsertAsync(): size and mtime read after hashing"]
  insert --> inserted(["Counted Inserted"])
  rowQ -->|"yes"| shaQ{"SHA-256 differs from the row?"}
  shaQ -->|"yes"| update["Database.UpdateHashesAsync(): new hashes and metadata, reset is_processed"]
  update --> updated(["Counted Updated"])
  shaQ -->|"no"| metaQ{"Metadata read in this run?"}
  metaQ -->|"yes"| backfill["Database.SetMetadataAsync(): backfill the metadata columns"]
  metaQ -->|"no"| sizeQ{"Size or mtime differs from the row?"}
  backfill --> sizeQ
  sizeQ -->|"no"| unchanged(["Counted Unchanged"])
  sizeQ -->|"yes"| stat["Database.UpdateMetadataAsync(): store SHA-1, size, and mtime"]
  stat --> procQ{"Row is_processed?"}
  procQ -->|"yes"| unchanged
  procQ -->|"no"| updated
  classDef suspect stroke:#c00,stroke-width:2px,stroke-dasharray:5 3
```

`--processed` sets `is_processed` only on an inserted row. Counted Updated also covers an unprocessed row whose content is the same but whose size or mtime moved.

### Trash

#### Trash Setup and Exit

The trash command opens the trash database read-write and the process database read-only. The sync itself is drawn in the next diagram.

```mermaid
flowchart TD
  T1["CommandRunner.RunAsync(): run the trash work"] --> T2["TrashDatabaseScope.RunAsync(): open the trash database"]
  T2 --> T3{"--trashdb given?"}
  T3 -->|"no"| T4["TrashCommand.ExecuteAsync(): throw, trash database path is required"]
  T4 -->|"exception"| TE
  T3 -->|"yes"| T3a["Create the --trashdb folder"]
  T3a --> T5["TrashDatabase.InitializeAsync(): create table, add image_hash column and index"]
  T5 -->|"exception"| TE
  T5 --> T6{"--processdb given?"}
  T6 -->|"yes"| T7["Database.InitializeAsync(): open --processdb read-only, check the files table"]
  T7 -->|"exception"| TE
  T7 --> T8["TrashCommand.SyncAsync(): fetch and store hashes, see next diagram"]
  T6 -->|"no"| T8
  T8 -->|"exception"| TE
  T8 -->|"cancel"| T9["CommandRunner.RunAsync(): log Trash cancelled at Information"]
  T8 -->|"request timeout"| TT["TrashCommand.FetchTrashedAssetsAsync(): throw a TimeoutException naming the request"]
  TT --> TE
  T9 --> T10(["Continues in Run Flow"])
  T8 --> T11{"partial flag set?"}
  T11 -->|"yes"| T12(["Exit 2, Failed"])
  T11 -->|"no"| T13(["Exit 0, Success"])
  TE["CommandRunner.RunAsync(): log the exception"] --> T14(["Exit 1, Error"])
  classDef suspect stroke:#c00,stroke-width:2px,stroke-dasharray:5 3
```

Both databases are disposed in a finally block whichever way the work ends. A required --trashdb makes the missing-path branch unreachable from the command line.

#### Trash Fetch and Store

Each page is committed in its own transaction before the next page is fetched. A page that throws therefore leaves every earlier page stored and skips the image hash backfill.

```mermaid
flowchart TD
  S1["TrashCommand.SyncAsync(): warn if --processdb lacks image_hash, count rows"] --> S2["TrashCommand.CreateDefaultHttpClient(): needs --url and an API key"]
  S2 -->|"missing, throws"| SE
  S2 --> S3["TrashCommand.FetchTrashedAssetsAsync(): POST api/search/metadata, trashedAt not null, 1000 per page"]
  S3 -->|"HTTP error, timeout, or bad JSON"| SE
  S3 --> S4{"page has items?"}
  S4 -->|"no"| S12
  S4 -->|"yes"| S6{"TrashCommand.StorePageAsync(): for each asset, isTrashed?"}
  S6 -->|"no"| S7["Log warning, skip the asset"]
  S6 -->|"yes"| S8["TrashCommand.ConvertChecksum(): base64 checksum to hex SHA-1"]
  S8 -->|"empty, bad base64, or not 20 bytes"| S7
  S8 -->|"valid"| S9["Add SHA-1 and file name to the page batch"]
  S7 -->|"after the last asset"| S10{"batch has rows?"}
  S9 -->|"after the last asset"| S10
  S10 -->|"yes"| S11["TrashDatabase.InsertHashesAsync(): upsert the page, rows never removed"]
  S10 -->|"no"| S12
  S11 --> S12{"TrashCommand.NextCursorToFollow(): nextCursor value?"}
  S12 -->|"no nextCursor key"| S13
  S12 -->|"null"| S14
  S12 -->|"set, on an empty page"| S13
  S12 -->|"seen before"| S13
  S12 -->|"a new cursor"| S3
  S13["Log error, set the partial flag, stop paging"]
  S13 --> S14
  S14["TrashDatabase.GetCountAsync(): log fetched and newly inserted counts"]
  S14 --> S15{"--processdb given?"}
  S15 -->|"yes"| S16["TrashDatabase.GetSha1sWithoutImageHashAsync(): rows lacking an image hash"]
  S16 --> S17["Database.GetImageHashBySha1Async(): look up each SHA-1, null without the column"]
  S17 --> S18["TrashDatabase.InsertHashesAsync(): set image_hash where it is still null"]
  S18 --> S19
  S15 -->|"no"| S19{"partial flag set?"}
  S19 -->|"yes"| S20(["Exit 2, Failed"])
  S19 -->|"no"| S21(["Exit 0, Success"])
  SE["CommandRunner.RunAsync(): log the exception"] --> S22(["Exit 1, Error, earlier pages stay stored"])
  classDef suspect stroke:#c00,stroke-width:2px,stroke-dasharray:5 3
```

The request uses the structured search shape Immich added in v3.2.0. It sends a `filter` of `trashedAt` not null and a page size. From the second page on it also sends the `cursor` the last answer named. It sends none of the deprecated flat fields, because Immich rejects a request mixing them with `filter` or `cursor`. The structured search does not exclude trashed assets by default, so the filter alone selects the trash. An Immich server older than v3.2.0 drops the `filter` and `cursor` it does not know. It then answers a page-based search of live assets with no nextCursor key. Such an answer stops paging as a short sync rather than a complete one. So does an empty page naming a cursor, or a repeated cursor. Exceptions from every step, including the count and backfill steps, go to CommandRunner.RunAsync() and exit 1. The upsert keeps an existing file name and only fills an image hash that is still null.

### Undo

#### Undo Inputs

Undo has no database. It reverses only what process left on disk as backup files and .out markers. This diagram shows those states as ProcessTask writes them.

```mermaid
flowchart TD
  P1{"ProcessTask.ExecuteAsync(): which change?"}
  P1 -->|"short clip"| P2["ProcessTask.DeleteLivePhotosAsync(): video at or under --duration seconds"]
  P1 -->|"live photo video"| P3["ProcessTask.DeleteVideo(): video paired with a still"]
  P2 --> P4{"--skipbackup?"}
  P3 --> P4
  P4 -->|"yes"| P5(["Deleted, nothing for undo"])
  P4 -->|"no"| P4a{"ProcessTask.CullFile(): this run converted this file?"}
  P4a -->|"yes"| P4b(["Output and its marker deleted, the original's backup stays for undo"])
  P4a -->|"no"| P6["ProcessTask.BackupFile(): rename to .bak, or .bakN when taken"]
  P6 --> P7(["On disk: backup only, no .out marker"])
  P1 -->|"convert video"| P8["ProcessTask.ConvertVideoAsync(): FFmpeg or mkvmerge writes name.temp"]
  P8 -->|"the tool fails, or a stream is lost"| P9(["Original untouched, temp removed, file fails"])
  P8 --> P14["ProcessTask.WriteConvertedMetadataAsync(): copy tags and set the date and camera on the temp, or write the date and camera to an MKV"]
  P14 -->|"fails or throws"| P9
  P14 --> P10["ProcessTask.BackupFile(): rename the original to .bak or .bakN"]
  P10 --> P10a["Sidecar.TryMoveToFreeName(): claim the output name with an empty file"]
  P10a -->|"throws"| P15
  P10a --> P11{"--skipbackup?"}
  P11 -->|"no"| P12["ProcessTask.ConvertVideoAsync(): write backup.out holding the absolute output path"]
  P11 -->|"yes"| P13
  P12 --> P13["ProcessTask.ConvertVideoAsync(): rename temp to name.mp4, name.mkv, name.png for a GIF still, or name_N"]
  P12 -->|"throws"| P15["ProcessTask.RollBackConversion(): rename backup back, drop marker"]
  P13 -->|"throws"| P15
  P15 --> P17(["Original back under its name, file fails"])
  P13 --> P18{"--skipbackup?"}
  P18 -->|"yes"| P19(["Original deleted, output only, nothing for undo"])
  P18 -->|"no"| P18a{"this run converted the source too?"}
  P18a -->|"yes"| P18b["ProcessTask.RecordConvertedOutputAsync(): point the original's marker at the new output, delete the intermediate and its marker"]
  P18b --> P20
  P18a -->|"no"| P20(["On disk: backup, backup.out, output queued for reprocess"])
  P1 -->|"rename extension or case"| P21(["Renamed with no backup, undo cannot reverse it"])
  P1 -->|"trashed in Immich"| P22(["Deleted with no backup, undo cannot reverse it"])
```

A converted output is reprocessed in the same run, and the run records it. A short clip or live photo video output is then deleted with its marker, since its original already sits in a backup. A second conversion of it leaves one marker on the original. Only the run's own record decides this, never a marker found on disk, which can be stale. Deletion backups never get a marker. A later run, or an older release, backs up such an output instead, since the record lasts one run.

#### Undo Grouping

Undo acts only on what process recorded. It reads every backup of supported media and its .out marker before it changes anything. One backup's marker can name a file another backup holds.

```mermaid
flowchart TD
  U1["CommandRunner.RunAsync(): run the undo work"] --> U2["FileEnumerator.Enumerate(): list every file under --path but unfinished import copies and sidecars"]
  U2 -->|"exception"| UE
  U2 --> U3["UndoTask.IsUndoableBackup(): keep names ending .bak or .bakN whose base is supported media"]
  U3 -->|"another type"| U4(["Skipped, left as it is"])
  U3 --> U5{"any backups?"}
  U5 -->|"no"| U6(["Exit 0, Success, nothing to undo"])
  U5 -->|"yes"| U7["UndoTask.GetBackupSortKey(): order by base name, then .bak, .bak1, .bak2"]
  U7 --> U8{"backup readable and not empty?"}
  U8 -->|"empty, vanished or unreadable"| U9(["Counted Failed, backup left, the run continues"])
  U8 -->|"yes"| U10{"marker named after this backup exists?"}
  U10 -->|"no"| U13
  U10 -->|"yes"| U11["UndoTask.ResolveMarkerOutput(): take the output's file name, beside the backup"]
  U11 -->|"marker unreadable"| U9
  U11 --> U13["UndoTask.Execute(): reverse each recorded output, then restore each original, see the next two diagrams"]
  U13 -->|"cancelled"| U14(["Continues in Run Flow"])
  U13 --> U15{"failed count above zero?"}
  U15 -->|"yes"| U16(["Exit 2, Failed"])
  U15 -->|"no"| U17(["Exit 0, Success"])
  UE["CommandRunner.RunAsync(): log the exception, counters never logged"] --> U18(["Exit 1, Error"])
```

A file or marker error fails only its own backup. Under --dryrun, UndoTask.TryDelete() and UndoTask.TryRestore() change nothing on disk but record the result. A dry run so picks the same free names as a live run, where the volume's case rules match the OS default.

#### Undo Converted Outputs

Each output a marker names is reversed before any original is restored, so an original can take back a name its output held. A backup holding a gone output's name may be that output, culled by a later run or an older release. Undo restores it as an original, which leaves an extra file but never loses one.

```mermaid
flowchart TD
  C1{"output exists?"}
  C1 -->|"no"| C2(["Logged, nothing to delete, every backup holding its name is restored as an original"])
  C1 -->|"yes, but empty"| C8(["Warned, the empty file is left, every backup holding its name is restored as an original"])
  C1 -->|"yes"| C3{"one marker names it, and no backup holds its name?"}
  C3 -->|"no"| C4(["Counted Failed, warned, the output, its markers and every backup in the group are left"])
  C3 -->|"yes"| C5["UndoTask.TryDelete(): delete the converted output and any sidecar beside it"]
  C5 -->|"fails"| C6(["Counted Failed, the marker and its backup are left for a rerun"])
  C5 -->|"ok"| C7(["Counted Deleted"])
```

A backup can hold the name of an output that still exists. It may be the output culled by a later run or an older release, or an original backed up before the conversion took its name. Undo cannot tell them apart, so it leaves that group.

#### Undo Restore

Every backup in a group not left above is an original. Undo never deletes a backup, and never overwrites a current file.

```mermaid
flowchart TD
  R1{"its group was left above?"}
  R1 -->|"yes"| R2(["Warned, backup and marker left as they are"])
  R1 -->|"no"| R3["MediaUtilities.GetUniqueFileName(): the base name, or the first name_N no file, sidecar, or other original's base holds"]
  R3 -->|"name_N"| R4["UndoTask.TryRestore(): warn, naming the taken file and the free name"]
  R3 --> R5
  R4 --> R5["Sidecar.TryMoveToFreeName(): claim that name, then move the backup and its sidecar there"]
  R5 -->|"another process took the name first"| R3
  R5 -->|"IO or access error"| R6(["Counted Failed, backup kept"])
  R5 -->|"ok"| R7{"backup has a marker?"}
  R7 -->|"no"| R8(["Counted Restored"])
  R7 -->|"yes"| R9["UndoTask.TryDelete(): delete the marker"]
  R9 -->|"fails"| R10(["Counted Restored, marker Counted Failed"])
  R9 -->|"ok"| R11(["Counted Restored, marker Counted Deleted"])
```

An output from a release before the .out marker has no record, so it stays beside its restored original.

### Verify

#### Verify Screening

Batches of 1024 files run in parallel, up to --threads at once. A per-file catch turns any screening exception into a Failed count, except cancellation.

```mermaid
flowchart TD
  V1["CommandRunner.RunAsync(): run the verify work"] --> V2["FileEnumerator.Enumerate(): list every file under --path but unfinished import copies and sidecars"]
  V2 -->|"exception"| VE
  V2 --> V3["DatabaseScope.RunAsync(): open --db read-write when given, no ExifTool check"]
  V3 -->|"exception"| VE
  V3 --> V4["VerifyTask.RunAsync(): chunk into batches of 1024, run --threads at once"]
  V4 --> V5["VerifyTask.ShouldVerifyAsync(): screen each file of the batch"]
  V5 --> V6{"supported media extension?"}
  V6 -->|"no"| V7(["Counted Ignored"])
  V6 -->|"yes"| V24["Database.SetProcessedAsync(): with --db and --reprocess, set is_processed to 0"]
  V24 -->|"exception"| V9
  V24 --> V8{"file still exists?"}
  V8 -->|"no"| V9(["Counted Failed"])
  V8 -->|"yes"| V10{"--db given?"}
  V10 -->|"yes"| V11["IndexTask.IndexFileAsync(): hash or reuse cache, insert or update the row"]
  V11 -->|"exception"| V9
  V11 --> V12{"row unchanged, is_processed set?"}
  V12 -->|"yes"| V13(["Counted Skipped, flag shared with process"])
  V12 -->|"no"| V14
  V10 -->|"no"| V14["MediaUtilities.EnsureReadable(): open the file once"]
  V14 -->|"exception"| V9
  V14 --> V15["Add the file to the batch candidates"]
  V15 --> V16{"batch has candidates?"}
  V16 -->|"no"| V20
  V16 -->|"yes"| V17["VerifyTask.PreflightAsync(): once per run, load Immich modules in Docker"]
  V17 -->|"no docker, exit non-zero, or no sentinel"| VE
  V17 --> V18["VerifyTask.DecodeBatchAsync(): decode the batch, see next diagram"]
  V18 -->|"exception"| VE
  V18 --> V20{"after all batches: Invalid or Failed above zero?"}
  V20 -->|"yes"| V21(["Exit 2, Failed"])
  V20 -->|"no"| V22(["Exit 0, Success"])
  VE["CommandRunner.RunAsync(): log the exception, other batches cancelled"] --> V23(["Exit 1, Error"])
  classDef suspect stroke:#c00,stroke-width:2px,stroke-dasharray:5 3
```

The preflight runs only when some batch has a candidate. A tree of non-media or already verified files never needs Docker.

#### Verify Decode Batch

One container judges a whole batch, reading container paths on stdin. Each verdict is matched back to its host file by container path.

```mermaid
flowchart TD
  B1{"path has a line break?"}
  B1 -->|"yes"| B2(["Counted Failed"])
  B1 -->|"no"| B3{"VerifyTask.TryToContainerPath(): path stays under --path?"}
  B3 -->|"no"| B2
  B3 -->|"yes"| B4["VerifyTask.RunImmichAsync(): docker run Immich, read-only bind mount, paths on stdin"]
  B4 -->|"fails to start, not a cancel"| B5(["Every mapped file Counted Failed"])
  B4 --> B6{"Verify script: video extension?"}
  B6 -->|"yes"| B7["Verify script: probe, transcode one preview frame"]
  B6 -->|"no"| B8["Verify script: RAW preview extract best effort, decode a preview"]
  B7 --> B9["Verify script: print one JSON verdict per path"]
  B8 --> B9
  B9 --> B10{"container exit code non-zero?"}
  B10 -->|"yes"| B11["Log the exit code and stderr, keep going"]
  B10 -->|"no"| B12
  B11 --> B12["VerifyTask.ParseLine(): parse stdout lines, key verdicts by container path"]
  B12 --> B13{"verdict returned for this file?"}
  B13 -->|"no"| B2
  B13 -->|"yes"| B14{"verdict ok?"}
  B14 -->|"no"| B15{"host file still exists?"}
  B15 -->|"no"| B2
  B15 -->|"yes"| B16["Log Immich cannot render, also for a symlink leaving the mount"]
  B16 --> B17(["Counted Invalid"])
  B14 -->|"yes"| B18{"--db given?"}
  B18 -->|"yes"| B19["Database.SetProcessedAsync(): set is_processed to 1"]
  B19 -->|"exception"| B20(["Exit 1, Error, the run aborts"])
  B19 --> B21(["Counted Verified"])
  B18 -->|"no"| B21
  classDef suspect stroke:#c00,stroke-width:2px,stroke-dasharray:5 3
```

A verdict the container never printed is a tooling gap and counts Failed, never Invalid. Only Invalid and Failed make the exit code 2.

### Suspect Branches

Each entry describes a branch the diagrams mark, as the code behaves today, and links the issue that tracks its fix. Update the diagram and remove the entry when the fix lands.

- **S12.** A copy that cannot be removed after its row write fails mid-run, such as on a full disk, stays with no row. When the source needs a date or tags written, the next run imports it again as `_1`, #340.
- **S16.** A moved file whose row write fails mid-run, such as on a full disk, stays in `--outpath` with no row. The next run imports a copy of it again. It does not when the two files are identical, have the same name, and the copy needs no date or tags written, #340.

## State Management Pattern

- **Primary Constructor Parameters**: Command and task classes use C# 12 primary constructors. All task classes take `CommandLine.Options options` as their first parameter, plus any non-option runtime params (e.g., `Database`, shared collections). Command classes take `CommandLine.Options options`, then a kill token where they run child tools, then the stop token. They pass `options` directly to task constructors.
- **Command/Task Separation**: Command classes (e.g., `ProcessCommand`) handle orchestration (file enumeration, DB lifecycle, result logging), while task classes (e.g., `ProcessTask`) handle per-file business logic
- **Composable Infrastructure**: `CommandRunner`, `DatabaseScope`, and `FileEnumerator` are static helpers freely composed by command classes, no inheritance hierarchy
- **Shared Collections**: `ConcurrentDictionary<string, byte>` for unknown extensions and for reserved output names, both with case-insensitive comparison
- **Parallel Processing**: Files, or in `process` groups of files sharing a stem, processed using `Parallel.ForEachAsync` with `MaxDegreeOfParallelism`
- **External Tool Integration**: `ToolRunner` runs every external command (exiftool, ffmpeg, ffprobe, mkvmerge, mkvextract, mkvpropedit, docker) over `CliWrap`
- **FrozenSet Collections**: All static readonly extension collections use `FrozenSet<string>` with `StringComparer.OrdinalIgnoreCase` for O(1) lookups

## Key Patterns & Conventions

### External Tool Execution Pattern

```csharp
BufferedCommandResult result = await ToolRunner
    .RunAsync(
        ExifTool
            .Builder.Create("exiftool")
            .Options(options => options.GroupNames().Json().Validate().All())
            .TargetFile(filePath)
            .Build(),
        killToken,
        cancellationToken
    )
    .ConfigureAwait(false);
```

- Always start a tool through `ToolRunner`, which passes a stop on to it. `RunAsync` returns any exit code, and `RunCheckedAsync` throws on a failure. `RunMkvToolNixAsync` takes exit 1 as written with warnings.
- Always write metadata through `MediaUtilities.WriteExifToolAsync()`. After each write, a killed one included, it warns about an `_exiftool_tmp` file beside the output. It never deletes that file, which can be the only copy of a moved photo.
- Always build an exiftool, ffmpeg, ffprobe, mkvmerge, mkvextract, or mkvpropedit command line with its fluent builder. The builder escapes each argument once, so never put quotes around a value or pass a built string back through it
- On Windows, `ExifTool.Builder` sends the arguments through standard input as UTF-8, with `-charset filename=UTF8 -@ -`. A command line there reaches ExifTool in the system code page, which changes other characters. When a value holds a line break, every value of that write gets XML escapes, which `-ex` tells ExifTool to undo.
- Always use array syntax for the arguments of docker: `["-arg1", "value"]`
- JSON trimming pattern: `result.StandardOutput.AsSpan().Trim([' ', '\n', '\r', '[', ']'])`

### Media File Processing Conventions

- **FrozenSet Extensions**: Define supported extensions as `FrozenSet<string>` with `StringComparer.OrdinalIgnoreCase` (e.g., `s_remuxExtensions`, `s_jpegExtensions`)
- **Case-Insensitive Matching**: Use FrozenSet `.Contains()` directly without `.ToLower()`, comparer handles case-insensitivity
- **File Type Categorization**: Group operations by file type requirements (remux vs re-encode vs audio-only)
- **Single-Pass Optimizations**: Prefer single-loop iterations with early exit over multiple LINQ passes
- **Skipped Extension Tracking**: Commands that filter files by `MediaUtilities.SupportedExtensions` pass a shared `SkippedExtensionTracker` instance to their task classes. The tracker collects unknown extensions (thread-safe via `Track()`), and the command calls `LogWarnings()` after processing to log them sorted. Used by `process`, `import`, and `index` commands.

### EXIF/Metadata Handling

- Uses `ExifToolJson` class with `JsonPropertyName` attributes for precise metadata field mapping
- Date validation prioritizes `EXIF:DateTimeOriginal` over `QuickTime:CreateDate`
- Custom `IsDateSet()` and `GetDateString()` methods handle metadata extraction logic
- `ContentIdentifier` property maps both `QuickTime:ContentIdentifier` and `MakerNotes:ContentIdentifier`
  group names (both occur in the wild) returning whichever is set
- `ImageDataHash` maps `File:ImageDataHash`, which only a catalog read requests (see Catalog Metadata Columns)

### Date Inference System (DateFromPath.cs)

- **Static Internal Methods**: All methods are `internal static` for testability with `InternalsVisibleTo`
- **DateFromPath.InferCreatedDateBelow()**: The entry point `import` and `process` share. It passes only the path below `--path` to `InferCreatedDate()`, since a date in a folder above it says nothing about the file
- **DateFromPath.InferCreatedDate()**: Tries the file name first, then the directories in the path it is given
- **DateFromPath.ExtractDateFromFilename()**: Supports multiple filename patterns. The first plausible date in the name wins. The digits have to stand alone, so part of a longer number is not a date:
  - `YYYYMMDD_HHMMSS` format, with `_`, `-`, a space, or no separator before the time (e.g., `20210502_200152957_iOS-1747.jpg`, `Screenshot_20210502-200152.png`)
  - `YYYYMMDD` format (e.g., `EX_20030219_3378.jpg`)
  - `YYYY-MM-DD-HH-MM-SS` format (e.g., `PHOTO-2024-06-22-07-56-41.jpg`)
  - `YYYY MM DD` format with spaces (e.g., `EV 2014 07 03_0003.tif`)
  - `YYYY-MM-DD HH.MM.SS` format (e.g., `2021-05-02 20.01.52.jpg`)
- **UTC times**: The time in an `_iOS` name is UTC, so `InferCreatedDate()` returns it with a `+00:00` offset. No other name says which zone its time is in, so those dates carry no offset. No zone is ever assumed
- **DateFromPath.ExtractDateFromPath()**: Extracts from directory structures. The nearest directory that holds a full date wins. A year directory gives January 1 of that year, and only when no directory holds a full date
- **DateFromPath.IsDateValid()**: Accepts dates from 1900 to one day ahead of now
- **Old video dates**: ExifTool and FFmpeg read a QuickTime date from before 1970 as one 66 years later, and it cannot hold one before 1904. For a video date up to 1970-01-01, `MediaUtilities.CreateDateOptions()` therefore clears the QuickTime dates it sets. It writes the date to `XMP:CreateDate` and `XMP:DateTimeOriginal` instead, which Immich reads.
- **Offsets on write**: `MediaUtilities.CreateDateOptions()` writes a date's offset to `EXIF:OffsetTimeOriginal` and `EXIF:OffsetTimeDigitized`. QuickTime dates are UTC with no offset, so a date with an offset is converted to UTC for a video. `Keys:CreationDate` then keeps the local time with its offset, which Immich prefers. It is left alone for an offset of zero, since that date is known in UTC only

### Command Line Interface (CommandLine.cs)

- **System.CommandLine Integration**: Uses modern .NET command line parsing
- **Six subcommands**: `process`, `undo`, `import`, `index`, `trash`, `verify`, each with their own option set
- **Required `--path` Parameter**: Single directory path using `Option<DirectoryInfo>`. Validated with `AcceptExistingOnly()`
- **Optional `--dryrun` Flag**: Non-destructive preview mode (process, undo, import, not index)
- **Optional `--threads` Parameter**: Controls parallel processing degree with `DefaultValueFactory = _ => Math.Min(Environment.ProcessorCount, 4)`. Validated to be > 0 and <= Environment.ProcessorCount using `Validators.Add()` (process, import, index)
- **Optional `--skipbackup` Flag** (process only): Leaves no `.bak` file behind, so a converted original or a deleted video is removed rather than backed up. No file is deleted to free its name for a rename, which takes a free name instead (see "Rename Collisions" below). Logs a warning at startup. Disables undo.
- **Optional `--datepath` Flag** (import, process): Takes a missing created date from the file's name or its folders below `--path` through `DateFromPath`. `import` writes it to the copy where the type can hold it. `process` writes it only to a converted output whose source holds no date.
- **Optional `--date` Option** (import only): One creation date for every file, stored in `CommandLine.Options.Date`. Its parser takes `yyyy`, `yyyy-MM`, or `yyyy-MM-dd`, and refuses a date more than one day ahead of UTC. A date up to one day ahead passes, which a time zone ahead of UTC needs. A command validator refuses it beside `--datepath`. It is not a `required` member, so an `Options` built without it keeps each file's own date.
- **Optional `--report` Option** (process, import): Writes the run report, see [Run Report](#run-report).
- **Optional `--deleteempty` Flag** (process, import): After the command completes, deletes empty child subdirectories from the target directory, deepest first, and never the target root. For `process` the target is `--path` (operated on in-place), and for `import` it is `--outpath`. A missing target has nothing to clean, and an unreadable directory is kept. Implemented by `DirectoryCleaner.DeleteEmptyDirectories(root, dryRun)`.
- **`import` subcommand** (formerly `organize`): Copies (default) or moves supported media files from `--path` sources into `--outpath/date/filename` directory structure. Date comes from `--date`, else from an XMP sidecar, else from the embedded metadata, else from the path with `--datepath`. It falls back to `DateTime.MinValue` -> `"0001/01/01"` bucket when each is absent. `--format` (default `"yyyy/MM/dd"`) controls subdirectory naming and is validated as a date-only format (no time components). Uses `GetUniqueFileName` for collision handling (`foo_1.jpg` etc.). `ReserveDestination` holds each chosen name as a claim, so no two parallel files pick one name. Parallel via `--threads` (same as `process`). `--deleteempty` (default `false`) deletes empty child subdirectories from `--outpath` after all files are imported. `--move` (default `false`) moves files instead of copying. `--tagpath` (default `false`) splits the source sub-directory path into tokens and writes each token as an `XMP:Subject` tag on the destination file using ExifTool. ExifTool takes only `s_exiftoolWriteExtensions` (`.3gp`, `.arw`, `.cr2`, `.dng`, `.gif`, `.heic`, `.heif`, `.jpeg`, `.jpg`, `.mov`, `.mp4`, `.nef`, `.orf`, `.png`, `.psd`, `.rw2`, `.tif`, `.tiff`) by `meta.FileTypeExtension`. An MKV takes the tags and date through `MkvMetadata`. For any other type they go to an XMP sidecar beside the output. When that write fails, the file imports with a warning naming the tags or date it lacks. Under `--failunwritable` (default `false`) it is counted Failed before the copy or move instead. It uses `-XMP:Subject-= / -XMP:Subject+=` to prevent duplicates while preserving existing tags. `MediaUtilities.AddTags` also writes to the other tag fields that Immich or PhotoPrism reads, from the metadata read of the source. `--tags <string>` (optional) applies explicit comma-separated `XMP:Subject` tags to every imported file. `--datepath` (default `false`) infers the creation date from the source file path below `--path` when neither the file nor its sidecar holds a date. It applies that date to the destination file before restoring mtime. A destination write that exits non-zero, prints an `Error` line, or that ExifTool reports unchanged fails the file. The IPTC digest refresh is the one that may report unchanged, since clearing a date can remove the whole IPTC block. A moved file stays at its destination, and under `--db` it still gets its row unless the row write itself fails. **`--db <sqlite-file>` (Import.db) is the source-side dedup DB**: rows are keyed by `path = source_path` (NOT dest path) and hold the source file's hash/size/mtime. On each source file, import calls `GetByPathAsync(source_path)` for source-side hash caching, then `FindPathBySha256Async(source_hash, source_path)` to skip already-imported sources. New imports insert a row at the source path. **No command outside `import` writes to source-keyed rows**, so dedup cannot be clobbered by later runs of `process`/`index`. `--trashdb <sqlite-file>` skips files whose **source-file** SHA-1 is in Trash.db. When import rewrites the destination via `--tags`/`--tagpath`/`--datepath`/`--date`, its SHA-1 differs from the source SHA-1. Immich stored the destination SHA-1 from a prior upload, so the trash match is missed here and caught later by `process --trashdb`. `--skipdb <sqlite-file>` skips files whose SHA-256 matches a reference DB (read-only). Cross-collection dedup is typically implemented by pointing `--skipdb` at another collection's Import.db. `--rehash` forces recomputation of all hashes ignoring the size/mtime cache.
- **`index` subcommand**: Iterates all files in `--path`, upserts each into the `files` DB table via `IndexTask.ExecuteAsync` (insert new, update if hash changed, skip unchanged). `--db <sqlite-file>` is **required**. No `--dryrun` (always writes to DB). Supports `--threads` and `--rehash`. `--processed` (optional) marks newly-INSERTED rows with `is_processed = 1`, which is useful when seeding a Process.db from existing files so `process` treats them as already-done. The flag does not flip the flag on existing rows. Reports `inserted`/`updated`/`unchanged`/`ignored`/`failed` counts.
- **`trash` subcommand**: Syncs trashed asset checksums from an Immich server into a local SQLite trash database. It takes `--url` (Immich server URL, required) and `--trashdb <sqlite-file>` (trash database, required). The API key comes from exactly one of `--apikey` (inline) or `--apikey-file`, a file whose trimmed contents are the key. The two API-key options are mutually exclusive, and exactly one must be provided. `--apikey-file` must reference an existing, non-empty, readable file. An option validator enforces existence, and a command-level validator enforces non-empty and readable. Read failures are translated to validation errors, never thrown. The key is resolved at parse time by `CommandLine.ResolveApiKey`/`ReadApiKeyFile` (file contents preferred and `.Trim()`-med) and flows into `Options.ImmichApiKey`. It fetches all trashed assets through `POST /api/search/metadata` with a `trashedAt` filter, paged by `nextCursor`, which needs Immich v3.2.0 or later. It converts Base64 SHA-1 checksums to hex and inserts them, keeping an existing row. Full sync (idempotent, append-only). No `--dryrun`.
- **`--trashdb` Flag** (import, process): SQLite database file with Immich trash hashes (synced by `trash`). In `import`, files matching the trash DB are skipped, preventing re-import of photos the user trashed in Immich. The check is against the **source-file** SHA-1. Files whose destination SHA-1 `import` mutated (`--tags`/`--tagpath`/`--datepath`/`--date`) do not match here, although Immich stored the mutated SHA-1. The `process --trashdb` command catches those on the next pass. In `process`, matching files are **deleted from disk** before the per-file pipeline runs. This cleans up files trashed in Immich after upload and catches the import source-vs-dest SHA-1 drift. Their Process.db rows stay, so a Live Photo video still pairs with a trashed still. The Trash.db check is the durable safety net beyond Immich's ~30-day trash retention.
- **Optional `--imagehash` Flag** (import, process): Opt-in matching by image data hash, stored in `CommandLine.Options.ImageHash`. It is not a `required` member, so an `Options` built without it matches by whole-file hash only. `ImportCommand` checks the ExifTool version once up front. In `import`, after the whole-file checks find nothing, `ImportTask` reads the source's catalog metadata once and reuses it for the rest of the file. A hash in Trash.db returns `TrashedInImmich`. A hash in Import.db returns `Skipped`, logging the matched row from `Database.FindPathByImageHashAsync`. With `--db`, an in-run claim set lets only the first of two matching files in one run import. It is keyed by SHA-256, and also by image hash under `--imagehash`. A file that meets a claim waits for its owner's outcome. It skips when the owner imported, kept its moved file, or found its copy in the library. It tries again when the owner released the claim by not importing. The rest return `Skipped`, so at most one of the matching files imports. A dry run holds the same claims. With more than one thread, which of the files claims first depends on timing. The counts can depend on it too. One case is a killed run that left the library file of one matching source without its row. That source has no date or tags to write. When that source claims first, `ImportTask.FindLibraryCopyAsync()` finds the file and both sources are skipped. When the other source claims first, it can import as a second copy. In `process`, `ProcessTask` reads `image_hash` from the cataloged row and deletes the file when Trash.db holds it. Command validators require `--db` or `--trashdb` for `import`, and both for `process`.
- **Optional `--processdb` Flag** (trash only): A Process.db opened read-only through `DatabaseScope`. After the sync, `TrashCommand` reads every `trash_hashes` row with no `image_hash`, including assets the server has purged. It looks each up with `Database.GetImageHashBySha1Async` and stores what it finds. The insert is an upsert that fills a missing `image_hash` and keeps everything else. Without the flag `trash` stores SHA-1 hashes only.
- **Optional `--skipdb` Flag** (import only): SQLite database of files to skip (read-only SHA-256 check). Files whose SHA-256 matches a record in this DB are skipped without being recorded. Use this to skip files already present in another collection.
- **Optional `--rehash` Flag** (process, import, index, verify): Forces SHA-256 recomputation for every file, ignoring the size/mtime cache. SHA-1 is also recomputed when `--trashdb` is in use. Useful after filesystem operations that preserve mtime but change content.
- **Optional `--duration` Flag** (process only): Overrides `ShortVideoDuration` (default `1.0`s). MOV, MP4, and MKV videos whose duration is <= this value are always deleted, and a GIF at or under it becomes a PNG. Must be `> 0`. Stored in `CommandLine.Options.ShortVideoDuration` and read by `DeleteLivePhotosAsync` and `IsStillOrShortGifAsync`.
- **Optional `--reprocess` Flag** (process, verify): When set, ignores `is_processed` in the DB and forces every file to be processed again. Stored in `CommandLine.Options.Reprocess`, it disables the `IndexStatus.Unchanged && wasProcessed` early-return in `ProcessTask.ExecuteAsync`. `VerifyTask.ShouldVerifyAsync` instead clears `is_processed` before it looks at the file, so only a passing verdict sets it again.
- **Command Construction**: `CommandLine.SetAction` handlers create the appropriate command class (e.g., `ProcessCommand`, `ImportCommand`) with `CommandLine.Options` and the stop token. A command that runs child tools also takes the kill token
- **Built-in Help System**: Automatic help generation and validation

## Development Workflow

See [`CODESTYLE.md`](./CODESTYLE.md) for build requirements, formatting commands, and tooling.

### Dependencies

- **CliWrap**: External process execution
- **System.CommandLine**: Modern CLI argument parsing and validation
- **System.Text.Json**: High-performance JSON with source generation
- **Microsoft.Data.Sqlite**: SQLite database access for source file deduplication
- **Serilog**: Structured logging with console output
- **Native AOT**: Project configured for `PublishAot=true` with `InvariantGlobalization=true`
- **xUnit**: Testing framework for PhotoCleanerTests project

### Test Architecture

- **PhotoCleanerTests Project**: comprehensive test coverage across all commands, see the file list under Project Structure above rather than a count here, which drifts every time a test is added
- **InternalsVisibleTo**: Enables direct testing of internal methods without reflection
- **Coverage Areas**: Date inference (filename patterns, path structures, validation), command line interface (parsing, validation, error handling, thread configuration and boundary validation), integration scenarios, process task execution, live photo detection (ContentIdentifier matching, `_hevc` suffix naming, mismatch/missing tag scenarios), metadata preservation through conversion

## Critical Implementation Details

### Video Conversion Logic

- **Three-tier approach**: Remux (.mts, .m2ts, .m2t, .mkv) -> Re-encode (.asf, .wmv, .avi, .3gp, .gif) -> Audio-only re-encode (.mov/.mp4 with PCM audio)
- **Stream Maps**: Each conversion to MP4 names its streams with `-map`. A re-encode takes `0:V?`, `0:a?`, and `0:s?`, and the PCM conversion takes `0:v?`, so it copies a cover picture.
- **Still GIF**: A GIF with one frame, no duration at all, or one no longer than `--duration` skips the re-encode tier. Its first frame becomes a PNG. As an MP4 it would meet the short clip rule in the next pass and be deleted, the original with it under `--skipbackup`.
- **Even Dimensions**: The re-encode tier pads with `pad=ceil(iw/2)*2:ceil(ih/2)*2`, because libx264 at `yuv420p` rejects an odd width or height. Nothing is scaled. A GIF keeps every pixel and gains one edge row or column. An odd-sized subsampled source, such as a `yuv420p` AVI, loses its last odd row or column to the pad color instead.
- **Rename Collisions**: The extension case and MIME extension renames go through `RenameToFreeName`. A file already holding the target name is never deleted or backed up. The renamed file takes the next free `_N` name from `ProcessRunState.ReserveFreeName`, and a warning names both files. This holds with and without `--skipbackup`. A name is taken when a file, or the sidecar of another file, holds it in any case, as `MediaUtilities.FindFilesIgnoringCase()` finds. A case-only rename is not a collision with itself. A `_N` name belongs to another stem, whose own flow can want the same name. So `ReserveFreeName` also reserves the name inside the run until the file is in place. A `NameClaim` then holds it on disk against another process, as [Output Name Claims](#output-name-claims) describes.
- **Backup Strategy**: Original files renamed to `.bak` extension after successful conversion, and `BackupFile()` returns the backup path. A `{backup}.out` companion file (e.g. `img.gif.bak.out`) beside the backup holds the full output path, which may carry a `GetUniqueFileName` counter suffix (e.g. `img_1.mp4`). It is the only record undo has of a converted output. An output that this run converted and then culls is deleted with its marker, with no backup of its own. A second conversion of it deletes the intermediate and points the original's marker at the new output. When `options.SkipBackup` is true, the original still moves to its `.bak` name first, so a same-name output such as a PCM `.mp4` keeps its name. No `.bak.out` is written, and the `.bak` is deleted once the output has its final name.
- **Metadata Preservation**: After every conversion to MP4 or PNG, `exiftool -overwrite_original -TagsFromFile %d%f<extension> -all:all <output>` copies all source metadata to the output file. The format codes name the source beside the output, since ExifTool would misread a percent sign in its name. It runs on the `.temp` output while the source still has its own name. A failed copy or date write removes the `.temp` file and fails the file. So `--skipbackup` never deletes an original after a failed ExifTool write. Tags the MP4 cannot hold are skipped with exit 0, which counts as landed. `ffmpeg -map_metadata` is not used, it is unreliable for Apple QuickTime-specific tags (e.g. `ContentIdentifier` in the `mdta`/`keys` atom). `TagsFromFile` does not reliably set the output's create date across every format pairing. So a second ExifTool write follows it, with the date from the already-parsed `ExifToolJson`. On an MP4 it also sets `Keys:Make` and `Keys:Model` from the video stream, which the copy leaves out. Unless a sidecar holds tags, it also writes each MKV keyword as `XMP:Subject`, since the FFmpeg remux makes them `ItemList:Keyword`. `MkvMetadata.ReadKeywordsAsync()` reads them, since the JSON read shows one `KEYWORDS` tag alone. A sidecar date comes ahead of the one there. When neither holds a date, `--datepath` lets `ProcessTask.InferCreatedDate()` take one from the source's name or its folders below `--path` through `DateFromPath`. An MKV output skips both ExifTool calls, and `MkvMetadata` writes the same date as a `DATE_RECORDED` tag, with the make and model. It writes the tags that `Sidecar.GetTags()` finds as `KEYWORDS`. The segment date stays unset, since Immich would report it in UTC.
- **Re-queue Pattern**: `ProcessDispatcher` runs a converted file again from the top, for validation

### Live Photo Detection

- **Short videos** (duration <= `options.ShortVideoDuration`, default `1.0s`, overridable via `--duration`): deleted regardless of companion file. `.mov`, `.mp4`, and `.mkv` reach this rule. An `.mkv` with no duration passes it, and is checked again if it becomes an MP4. A camera `.mts` is converted first and deleted by its next pass
- **Pairing with `--db`**: the still is the catalog row of a HEIC/HEIF/JPG/JPEG file whose `content_identifier` equals the video's, whatever its file name or folder. This covers a still with a different stem, in another date folder, or no longer on disk. The video's own `ContentIdentifier` is read from its metadata. If it is missing or no image row matches, the video is kept. A row never counts as the still when its `sha256` or `image_hash` equals the video's own, since the same media data is the same video. A differently encoded video with an image extension and a shared ContentIdentifier can still pair. That residual risk is accepted, since the loss is one short clip.
- **Companion file search without `--db`** (`FindCompanionImagePath()`): looks for a HEIC/HEIF/JPG/JPEG file in the same folder by:
  1. Direct basename match (`IMG_1234.mov` -> `IMG_1234.heic`)
  2. Basename minus `_hevc` suffix (`IMG_1234_HEVC.mov` -> `IMG_1234.heic`), the newer iPhone naming
- **ContentIdentifier confirmation** (without `--db`): a candidate pair is only deleted when both files expose a `ContentIdentifier` tag that matches exactly. If either file lacks the tag, or the tags differ, the video is kept. There is no fallback to name-only deletion.
- **Long videos** (>= `LiveVideoDuration` = 4.0s): always kept even with a matching companion, and a warning is logged

### Output Name Claims

- **Two steps**: `ProcessRunState.ReserveFreeName()` and `ImportTask.ReserveDestination()` keep a name inside one run. `NameClaim.TryTake()` then holds it on disk against every other process, by creating an empty file that must not exist yet. The finished file moves over that empty file at once.
- **When**: A new file is whole and flushed before its name is claimed. A file that is only renamed is finished already. So the empty file is there for a moment, and a program that watches the folder can still see it. A move between volumes claims the name for a try at the rename, and gives it back before the copy.
- **With a sidecar**: The names of the file and its sidecar are claimed together, or neither is.
- **A lost name**: When another process holds the name, the run takes the next free one. The lost name stays reserved in the run, so each try moves on. `import` warns, and the report holds `NameTaken`.
- **A failure or a stop**: `NameClaim.Dispose()` deletes the empty files that no file moved over. It checks that they are still empty, since a rename on a network share can land and still report a failure.
- **After a kill**: The empty file stays. No later run deletes or replaces it, since nothing proves that its writer is gone. `MediaUtilities.IsHeldBy()` names it in a warning, so the user can delete it.
- **Without a claim**: A backup name belongs to its own file. A volume that ignores case finds the file itself under a new name that differs only in letter case.
- **Temporary names**: The `.temp` and `.photocleaner-` names are claimed too. `NameClaim.CreateTemporary()` creates the `.temp` file of `process` and the report, and the data is written into it. For `import` the copy itself creates the file, and it fails where the name exists. A copy onto an empty file would not do, since on macOS `File.Copy` deletes that file first. Without a claim, one process could remove or take the unfinished file of another.

### Run Report

- **One `FileTrace` per source file**: The flow of a file is its only owner. It lives across the passes of `process`, so the report holds one entry for a file that was renamed and converted. A `ProcessCommand` rename of a case conflict moves the trace to the new path.
- **One result per file**: `ProcessDispatcher` and `ImportTask` each call `RunReport.CompleteAsync()` once, when a file has its final result. That call also writes the debug log line, with or without `--report`.
- **Hashes**: A step that computes a hash records it in the trace, and a step that changes the file clears it. `CompleteAsync()` computes only what is still missing, and only with `--report`. The debug line shows `null` for a hash that was not computed.
- **The file**: `PrepareAsync()` proves the path can be written before any media file changes. `WriteAsync()` writes a temporary file beside the target, flushes it, and renames it. It runs last, so a stopped run writes nothing.
- **Schema**: `report.schema.json` is written by hand and lists every code of the enums in `RunReport.cs`. A test compares the two. A change to either follows the version rules in the README and updates `RunReport.SchemaVersion`.

### Undo Architecture (UndoTask.cs)

- **Backup naming**: `X.bak` (first), `X.bak1`, `X.bak2`, ... (subsequent runs of `process`). A name is taken when a file or its sidecar holds it in any case. The sidecar of a backup is `X.bak.xmp`.
- **`FileEnumerator.Enumerate()`** runs before `Execute()` and lists all files, `.bak*` files included. It leaves out unfinished import copies, and the sidecars of media files and of their backups, but lists a second sidecar in another case.
- **Records only** in `UndoTask.Execute()`:
  - *Read*: every `.bak` or `.bakN` whose base is supported media, in base then number order, and the `.out` marker named after each one. A marker's output is its file name resolved beside the backup, so a moved or copied tree still matches. An empty, vanished, or unreadable backup, or an unreadable marker, fails only itself. An empty marker records no output.
  - *Reverse outputs*: a marker's output is deleted when it exists, one marker names it, and no backup holds its name. An empty output is kept with a warning, since a conversion never makes one and another run can be about to replace it. When the output is gone, every backup holding its name is an original. Two markers, or a backup holding the name of an output that still exists, are ambiguous. Then the group is left as it is and counted Failed, so the record survives for a hand fix.
  - *Restore originals*: every other backup moves back to its base name. When a file or a stray sidecar holds that, it takes the next free `name_N`, with a warning. A free name never takes another original's base name. Its marker is deleted after the move. A sidecar moves back with its backup, and the one of a deleted output is deleted. Undo never deletes a backup, and never overwrites a current file.
- **Internal static helpers** (testable via `InternalsVisibleTo`):
  - `IsBackupFile(path)`: matches `.bak\d*$`
  - `GetBackupBase(path)`: strips the `.bak\d*` suffix
  - `IsUndoableBackup(path)`: a backup whose base extension is supported media
  - `ResolveMarkerOutput(backup, text)`: the marker's output file name, beside the backup
- **Dry run**: logs all intended operations and changes no file. It tracks the names it would free and take. Its free names match a live run where the volume's case rules match the OS default.
- **Known limitation**: an extension rename creates no backup and cannot be undone. A rename whose target name was taken leaves the other file untouched, so undo has nothing of it to restore

### Error Handling Strategy

- Console output uses structured prefixes: `WARNING:`, `INFORMATION:`
- `ToolRunner.RunCheckedAsync` throws `InvalidOperationException` when an external command fails. `ToolRunner.RunAsync` returns the exit code for its caller to judge
- A `ProcessTask` step returns its outcome to end a file's pass rather than throwing an exception

## File Processing Extensions

Supported: `.3gp`, `.arw`, `.asf`, `.avi`, `.cr2`, `.dng`, `.gif`, `.heic`, `.heif`, `.jpeg`, `.jpg`, `.m2t`, `.m2ts`, `.mkv`, `.mov`, `.mp4`, `.mts`, `.nef`, `.orf`, `.png`, `.psd`, `.rw2`, `.tif`, `.tiff`, `.wmv`

## JSON Source Generation

Each JSON model has a source-generated context, which keeps it AOT-compatible:

- `ExifToolJsonContext`: the `ExifToolJson` metadata
- `ReportJsonContext`: the run report
- `ImmichJsonContext`: the Immich API models
- `ImmichVerifyJsonContext`: the `ImmichVerifyLine` protocol the `verify` command reads from the containerized decoder

## Testing Strategy

- **Direct Method Testing**: Uses `InternalsVisibleTo` for compile-time safe method calls
- **Comprehensive Coverage**: Tests all filename patterns, path structures, date validation, and CLI parsing
- **Integration Testing**: Validates end-to-end date inference and command line interface logic
- **No Reflection**: All tests use direct method calls for better performance and maintainability

### Command Line Testing Patterns

- **Direct construction, no helper**: `new CommandLine([args])` parses directly, and the test reads `cli.Result.Errors` / `cli.Result.GetValue(...)` (or the equivalent per-subcommand options) rather than going through a shared builder.
- **Real Directory Testing**: Uses `Directory.GetCurrentDirectory()` as a path that is guaranteed to exist, for both success cases and `AcceptExistingOnly()` validator cases.
- **Comprehensive Scenarios**: Per-option default values, explicit values, flag parsing, validation errors (an unknown option, a missing required option, an out-of-range numeric value), and subcommand registration.
