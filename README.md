# PhotoCleaner <!-- omit from toc -->

Utility to prepare photos and videos for import into photo managers.

## Build and Distribution <!-- omit from toc -->

- **Source Code**: [GitHub][github-link] for source, issues, and the CI/CD pipelines.
- **Versioned Releases**: [GitHub Releases][releases-link] for pre-compiled executables for Windows, Linux, and macOS.
- **Docker Images**: [Docker Hub][docker-hub-link] for container images with all tools pre-installed.

### Build Status <!-- omit from toc -->

[![Release Status][release-status-shield]][actions-link]\
[![Docker Status][docker-status-shield]][actions-link]\
[![Coverage][coverage-shield]][coverage-link]\
[![Last Commit][last-commit-shield]][commits-link]

### Releases <!-- omit from toc -->

A release is published weekly on Monday, or on demand.

[![GitHub Release][release-version-shield]][releases-link]\
[![GitHub Pre-Release][pre-release-version-shield]][releases-link]\
[![Docker Latest][docker-latest-version-shield]][docker-hub-link]\
[![Docker Develop][docker-develop-version-shield]][docker-hub-link]

### Release Notes <!-- omit from toc -->

**Version 1.1**:

**Summary**:

- Added `verify` command to detect possibly corrupt images, e.g. Immich fails to generate a preview image.
- Added `-validate` to ExifTool to report metadata warnings and errors.
- Added `--report` to `import` and `process`, which writes a JSON report of what happened to each file.
- `process` now converts camera MTS and M2TS videos, to MP4 or MKV by their codecs. A native run needs MKVToolNix 82 or newer.

> **Breaking**: commands now exit `2` when they complete with per-file failures.

See [Release History][history] for complete release notes and older versions.

## Table of Contents <!-- omit from toc -->

- [Overview](#overview)
- [Usage](#usage)
  - [Command Line Syntax](#command-line-syntax)
  - [Exit Codes](#exit-codes)
  - [Run Report](#run-report)
  - [Examples](#examples)
- [Processing Flow](#processing-flow)
  - [Video Containers](#video-containers)
  - [Tag Fields](#tag-fields)
  - [XMP Sidecars](#xmp-sidecars)
  - [MKV Dates and Tags](#mkv-dates-and-tags)
- [Undo Flow](#undo-flow)
- [Import Flow](#import-flow)
- [Trash Flow](#trash-flow)
- [Verify Flow](#verify-flow)
- [Supported File Types](#supported-file-types)
- [Docker](#docker)
- [Workflow Example](#workflow-example)
- [Questions or Issues](#questions-or-issues)
- [Development Environment Setup](#development-environment-setup)
  - [Install](#install)
  - [Update](#update)
- [3rd Party Tools](#3rd-party-tools)
- [License](#license)

## Overview

PhotoCleaner analyzes and transforms media files through a validation pipeline that:

- **Renames mismatched extensions**: Corrects an extension that does not match the file content
  (MIME type) and normalizes to the preferred extension (e.g. `.jpeg` -> `.jpg`). It also
  strips compound extensions (e.g. `photo.heic.jpg` -> `photo.jpg`). When another file already holds
  the corrected name, the renamed file takes the next free name (e.g. `photo_1.jpg`).
- **Lowercases extensions**: Renames a media file whose extension holds a capital, such as `.JPG`
  to `.jpg`. The rest of the name keeps its case. A file that `--db` records as processed is skipped
  while unchanged, so it keeps its name until `--reprocess`. `import` gives the library file a
  lowercase extension too. It never renames the source, and it does not rename existing library files.
- **Handles Live Photos**: Removes Apple Live Photo video components. MOV, MP4, and MKV
  videos <= 1s are removed. An MKV that records no duration is checked only once it becomes an MP4. MOV and MP4 videos <= 4s with a companion image are removed when both files share the same
  `ContentIdentifier` EXIF tag. With `--db` the image is found by that tag in the database,
  whatever its name or folder. Without `--db` it is the same-folder file with the same basename,
  or the basename with the `_hevc` suffix stripped.
  Longer videos with a matching image trigger a warning but are kept.
- **Converts video formats**: Remuxes MTS, M2TS, M2T, and MKV to MP4 when MP4 can hold the file.
  That means every video, audio, and subtitle stream, with no attachment. Otherwise an MTS, M2TS, or M2T
  is remuxed to MKV. An MKV stays as it is. See [Video Containers][video-containers].
  It re-encodes WMV, ASF, AVI, 3GP, and GIF to MP4 (H.264/AAC). In a MOV or MP4
  with PCM audio, it re-encodes to AAC the PCM and any audio that MP4 cannot hold, and copies the rest. A GIF with one frame, no duration, or one no longer than
  `--duration` becomes a PNG instead. Source metadata (including `ContentIdentifier` and other
  QuickTime tags) is copied to a converted MP4 or PNG using `exiftool -TagsFromFile`. A converted
  MKV gets only the creation date and the camera make and model. An MP4 from a transport stream gets
  the make and model too. The keywords of an MKV become `XMP:Subject` tags in an MP4. An
  [XMP sidecar][xmp-sidecars] adds its date and tags to any of them.
- **Imports into date folders** (via `import` command): Copies (default) or moves supported
  media files from source directories into `outpath/date/filename` using EXIF date metadata.
  Falls back to a deterministic `0001/01` bucket when no date is found. Supports a custom
  `--format` string (default `yyyy/MM/dd`) validated as a date-only pattern. SQLite
  deduplication via `--db` (Import.db) tracks source file hashes keyed by source path so
  re-runs skip already-imported files. `--tagpath` writes the source sub-directory path
  components as `XMP:Subject` tags on the destination file, or as `KEYWORDS` in an MKV. `--tags`
  applies explicit comma-separated tags to every imported file the same way. `--datepath` infers
  creation dates from filenames or directory path structures when metadata is absent. It writes EXIF
  (XMP for a GIF) or QuickTime dates (XMP up to 1970-01-01), or a `DATE_RECORDED` tag in an MKV. It is opt-in, and
  it applies before the file is moved to a date-based directory so the source path is still available.
  `--date` sets one creation date on every file instead, replacing any date a file has.
  A failed `--tagpath`, `--tags`, `--datepath`, or `--date` write, including one ExifTool reports as
  unchanged, counts the file as failed, so `import` exits non-zero. So does a failed mtime
  restore or database write. A copy is removed after any
  such failure, so the next run imports it again. A copy that cannot be removed stays with no
  `--db` row, and the log names it.
  A moved file stays at its destination without
  the failed write. An MKV takes both the date and the tags or neither. So does a file
  that ExifTool cannot write under its name, such as a HEIC named `.jpg`. After a failed date, tag, or mtime write it still gets its `--db` row, so a
  later copy of the same file is skipped. A `--db` that cannot be written stops the run before
  any file is copied or moved.
  The opt-in `--imagehash` also skips a file whose image data hash is already in the database.
- **Syncs Immich trash hashes** (via `trash` command): Connects to an Immich server via its
  REST API, fetches all trashed asset checksums (SHA-1), and stores them in a local SQLite
  database. This trash DB can then be used with `import --trashdb` to skip files that were
  already imported and trashed in Immich, and with `process --trashdb` to delete files trashed
  in Immich after upload, preventing re-import of known duplicates.
  With `--processdb`, `trash` also records each trashed asset's image data hash, which
  `--imagehash` then matches.
- **Verifies files render in Immich** (via `verify` command): Answers whether a file will survive
  Immich's preview generation, which metadata checks cannot predict. Immich's own thumbnail
  pipeline is run inside the `immich-server` image, so the verdict is the one Immich will reach
  rather than an approximation of it. That decoder is the sole authority: PhotoCleaner does not
  parse container formats itself, because a format it did not recognize would be indistinguishable
  from a damaged one. Docker is required. Nothing is modified, and `verify` only ever reads.
- **Warns on DNG version**: Flags DNG files with a format version newer than v1.4 that may not
  render correctly in older applications.

Files that are renamed or converted are re-queued through the pipeline so every transformation
is validated. Original files are preserved with a `.bak` extension before any modification
(unless `--skipbackup` is used). The application processes files in parallel and provides
detailed logging of all operations.

## Usage

A native `process` run needs ExifTool, FFmpeg with `ffprobe`, and MKVToolNix on the `PATH`. MKVToolNix 82 is the oldest version tested, and older versions are not supported. The Docker image holds all of them.
An `import` that writes a date or tags to an MKV needs MKVToolNix too, `mkvextract` included.

### Command Line Syntax

```text
$> PhotoCleaner --help
Description:
  PhotoCleaner - Utility to prepare photos and videos for import into photo managers.

Usage:
  PhotoCleaner [command] [options]

Commands:
  process     Process media files
  undo        Undo media file processing
  import      Import media files into date-based subdirectories
  index       Index files into the database for deduplication tracking
  trash       Sync trashed asset hashes from Immich
  verify      Verify that media files can be rendered by Immich

Options:
  --loglevel <Debug|Error|Fatal|Information|Verbose|Warning>  Set the log level [default: Information]
  --logfile <logfile>                                         Write logs to the specified file
  --logclear                                                  Clear the log file before writing
  -?, -h, --help                                              Show help and usage information
  --version                                                   Show version information
```

```text
$> PhotoCleaner process --help
Description:
  Process media files

Options:
  --path <path> (REQUIRED)      The media directory path
  --dryrun                      Perform a dry run without making changes
  --threads <threads>           Number of parallel threads [default: 4]
  --skipbackup                  Skip creating backup files (disables undo)
  --deleteempty                 Delete empty subdirectories under the target directory after the command completes
  --db <db>                     SQLite database file for file state tracking
  --rehash                      Force rehashing of all files, ignoring size/mtime cache
  --duration <duration>         Duration in seconds at or below which a video is deleted as a short clip and a GIF becomes a still image [default: 1]
  --reprocess                   Re-run every file even if the database marks it done
  --trashdb <trashdb>           SQLite database with Immich trash hashes (read-only)
  --imagehash                   Also match files by image data hash, so a copy differing only in metadata counts as already imported or trashed
  --datepath                    Set missing creation date of a converted file from its file path
  --report <report>             Write a JSON report with one entry for each source file to this file
```

```text
$> PhotoCleaner undo --help
Description:
  Undo media file processing

Options:
  --path <path> (REQUIRED)      The media directory path
  --dryrun                      Perform a dry run without making changes
```

```text
$> PhotoCleaner import --help
Description:
  Import media files into date-based subdirectories

Options:
  --path <path> (REQUIRED)       The media directory path
  --dryrun                       Perform a dry run without making changes
  --threads <threads>            Number of parallel threads [default: 4]
  --outpath <outpath> (REQUIRED) Output directory for organized files
  --format <format>              Date format for output subdirectory names; use '/' to create nested subdirectories (e.g. yyyy/MM/dd) [default: yyyy/MM/dd]
  --deleteempty                  Delete empty subdirectories under the target directory after the command completes
  --move                         Move files instead of copying (default: copy)
  --tagpath                      Apply path sub-directory components as tags to the organized file
  --tags <tags>                  Comma-separated tags to apply to every organized file (e.g. "vacation,family")
  --datepath                     Set missing creation date from file path
  --date <date>                  Set this creation date on every file, replacing any date it has (yyyy, yyyy-MM or yyyy-MM-dd)
  --failunwritable               Count a file as failed when neither it nor its XMP sidecar can take a requested --tags, --tagpath, --datepath or --date write (default: warn)
  --db <db>                      SQLite database file for file state tracking
  --rehash                       Force rehashing of all files, ignoring size/mtime cache
  --trashdb <trashdb>            SQLite database with Immich trash hashes (read-only)
  --skipdb <skipdb>              SQLite database with indexed files to be skipped (read-only)
  --imagehash                    Also match files by image data hash, so a copy differing only in metadata counts as already imported or trashed
  --report <report>              Write a JSON report with one entry for each source file to this file
```

```text
$> PhotoCleaner index --help
Description:
  Index files into the database for deduplication tracking

Options:
  --path <path> (REQUIRED)      The media directory path
  --threads <threads>           Number of parallel threads [default: 4]
  --db <db> (REQUIRED)          SQLite database file for file state tracking
  --rehash                      Force rehashing of all files, ignoring size/mtime cache
  --processed                   Mark newly inserted rows as already processed (use when seeding a Process.db from existing files)
```

```text
$> PhotoCleaner trash --help
Description:
  Sync trashed asset hashes from Immich

Options:
  --url <url> (REQUIRED)         Immich server URL (e.g. http://immich:2283)
  --apikey <apikey>              Immich API key (mutually exclusive with --apikey-file)
  --apikey-file <apikey-file>    File containing the Immich API key (mutually exclusive with --apikey)
  --trashdb <trashdb> (REQUIRED) SQLite database to store Immich trash hashes
  --processdb <processdb>        Process database used to record the image data hash of each trashed asset (read-only)
```

```text
$> PhotoCleaner verify --help
Description:
  Verify that media files can be rendered by Immich

Options:
  --path <path> (REQUIRED)      The media directory path
  --threads <threads>           Number of parallel threads [default: 4]
  --db <db>                     SQLite database file for file state tracking
  --rehash                      Force rehashing of all files, ignoring size/mtime cache
  --reprocess                   Re-run every file even if the database marks it done
  --immichtag <immichtag>       Immich server image tag to verify with (e.g. v3 or v4.0.1) [default: release]
```

**Option notes:**

- `--path`: must point to an existing directory. Accepts exactly one directory per command
  invocation.
- `--threads`: defaults to `min(CPU count, 4)`. Must be `> 0` and `<= CPU count`.
- `--skipbackup`: opt-in (`process` only). Leaves no `.bak` file behind once a change completes.
  A failed rollback can still leave one, with no `.out` marker. The `undo` command cannot reverse
  a run made with this flag.
- `--outpath`: required for `import`. Target directory (created on demand).
- `--format`: optional (`import` only). A C# date format string used to name date
  subdirectories (default `"yyyy/MM/dd"`). Must be date-only, so time components are rejected.
  Files with no date in themselves or their [sidecar][xmp-sidecars] land in a `"0001/01/01"`
  fallback bucket, unless `--datepath` or `--date` gives them one.
- `--deleteempty`: optional (`import`, `process`). After the command completes, deletes
  empty child subdirectories from the target directory (deepest first). For `import` the
  target is `--outpath`, and for `process` it is `--path` (which is operated on in-place). The
  target root itself is never deleted. Useful for cleaning up directory trees left behind
  after `process` deletes files (live photos, originals when `--skipbackup`) or after
  pruning organized output.
- `--move`: optional (`import` only). Moves files instead of copying. Default behavior is
  to copy, which preserves the source files. Use `--move` when the source directory is
  temporary.
- `--tagpath`: optional (`import` only). Splits the source sub-directory path relative to
  `--path` into tokens and writes each token as an `XMP:Subject` tag on the destination file
  using ExifTool. Files at the root of `--path` receive no tags. Tags are applied with a
  remove-then-add pattern (`-XMP:Subject-= / -XMP:Subject+=`) so existing tags are preserved
  and duplicates are not created. Other tag fields of the file can get them too, see
  [Tag Fields][tag-fields]. An MKV takes the tags as keywords instead, see
  [MKV Dates and Tags][mkv-dates-and-tags]. Only MKV and the detected types in `import`'s ExifTool
  write list are tagged. For any other type the tags go into an [XMP sidecar][xmp-sidecars].
- `--tags`: optional (`import` only). A comma-separated list of tags applied to
  every organized file (e.g. `--tags "vacation,family trip,2018"`). Tags are applied using the
  same remove-then-add pattern as `--tagpath`. Can be combined with `--tagpath`, and both sets of
  tags are merged. The same types are tagged as with `--tagpath`.
- `--datepath`: optional (`import`, `process`). When neither a file nor its
  [sidecar][xmp-sidecars] has a creation date, infers one from the filename or the directories below `--path` (via `DateFromPath`). It writes the
  inferred date to the destination file before restoring mtime. A date in `--path` itself or in a
  directory above it is ignored. The time in an iPhone name such as
  `20210502_200152957_iOS.jpg` is UTC, so it is written with a `+00:00` offset. Any other time is
  written with no offset, since its zone is unknown. A year directory gives
  January 1, and only when no directory in the path holds a full date. Opt-in because writing to
  files is destructive. Use it on `import`, since the source path can hold a date that the
  organized path does not. For a type that is neither MKV nor in that write list, the date goes into
  an [XMP sidecar][xmp-sidecars].
  - For `process`, only a converted file is dated, and only when neither its source nor the
    source's [sidecar][xmp-sidecars] has a date. The date comes from the source's file name, or else from its folders below `--path`:
    - A folder named `2009-01-02`, `2009_01_02`, or `20090102` gives that day, and so do nested
      folders such as `2009/01/02`. The dated folder nearest the file wins.
    - A year folder, as in `2009/01`, gives January 1, but only when no folder holds a full date.
    - When neither the name nor any of these folders gives a date, the output stays undated, with
      a warning.

    So an `.avi` that `import --datepath` filed under its default folder format gets that day in
    the `.mp4`. A video date is read as UTC, so a time with no known zone is stored as it stands.
    When the source date has an offset other than UTC, the `.mp4` also gets a `Keys:CreationDate` tag.
    That tag keeps the offset, so Immich shows the local time.
    An MKV output stores the date as a `DATE_RECORDED` tag, with its offset only when the source date has one.
- `--date <date>`: optional (`import` only). Sets one creation date on every file in the run. Use it
  for photos of old prints, where the file holds the day it was photographed or sent.
  - It takes `yyyy`, `yyyy-MM`, or `yyyy-MM-dd`. A missing month or day becomes 1, so `1995` is
    1995-01-01. Any other value, or a date more than one day ahead of UTC, is refused before a file
    is touched. A date up to one day ahead passes, which a time zone ahead of UTC needs.
  - It wins over the date in the file name and over any date the file holds. The log names the date
    it replaces. A creation date held in another tag, such as an XMP or IPTC one, is cleared.
  - In an MP4, MOV, or 3GP file it also sets the modified date and the creation date of each track.
    A date up to 1970-01-01 is an exception, see below.
    The modified dates of an image, the modified dates of a video's tracks, and all GPS times stay.
  - In an MKV it also removes the older dates, see [MKV Dates and Tags][mkv-dates-and-tags].
  - The output directory uses the given date.
  - It cannot be combined with `--datepath`.
  - For a type that is neither MKV nor in that write list, the date goes into an
    [XMP sidecar][xmp-sidecars], as with `--datepath`.
  - With `--db`, a file imported before is skipped, so its date does not change.
  - An MP4, MOV, or 3GP file gets a date up to 1970-01-01 in XMP. The QuickTime UTC dates
    that a later date would set are cleared. The same holds for one that `--datepath` or `process` dates. ExifTool and FFmpeg read an
    older QuickTime date wrongly. One from 1965 reads as 2031.
- `--failunwritable`: optional (`import` only). A file fails when its
  [XMP sidecar][xmp-sidecars] cannot take a `--tagpath`, `--tags`, `--datepath`, or `--date` write
  that belongs there. It is not copied or moved, where by default it imports with a warning.
- `--db <path>`: optional for `import` and `process`, **required** for `index`. Path to a
  SQLite database file. Uses a single `files` table (`path` PRIMARY KEY, `sha256`, `sha1`,
  `file_size`, `mtime_ticks`, `is_processed`, `content_identifier`, `image_hash`,
  `metadata_read`). An older database gains the new columns in place when a writing command opens it.
  The next `index` or `process` run that finds a file backfills its row. The catalog reads metadata with one ExifTool
  run, which needs ExifTool 12.63 or newer. The schema is the same for every command.
  The **meaning of the `path` column depends on which command writes the row**, so each
  pipeline stage gets its own DB file:
  - **Import.db** (`import --db Import.db`): rows are keyed by SOURCE path. `sha256` is the
    source content hash. Dedup query: skip a source whose `sha256` is already in this DB.
    With `--imagehash`, a source whose `image_hash` is in this DB is skipped too.
  - **Process.db** (`process --db Process.db`): rows are keyed by DEST path. `sha256` is the
    current dest content hash. `is_processed = 1` means the dest file's pipeline ran to completion.
    `--reprocess` ignores the flag.

  The DB file is created automatically on first use. **The two stages MUST use separate DB files**:
  if `import` and `process` shared one DB, `process` would overwrite the source-content hashes
  that `import` wrote (because `import` mutates the dest file via XMP tag injection, so the dest
  hash diverges from the source hash, and `process` then re-hashes the dest and clobbers the row).
  This was a real bug, and the per-stage layout is the fix.
- `--trashdb <path>`: **required** for `trash`, optional for `import` and `process`. Path
  to a SQLite database with Immich trash hashes.
  - For `trash`: hashes are fetched from the Immich API and written to the database.
  - For `import`: files matching a trash hash are skipped (read-only). This is the durable
    "do not re-import" record beyond Immich's own ~30-day trash retention. Without it, a file
    the user trashed > 30 days ago can come back the next time the downloader re-fetches it, because
    Immich no longer has the hash to deduplicate against on re-upload.
    Limitation: `import` compares the **source-file** SHA-1 against the trash DB. When
    `import` rewrites the destination via `--tags`, `--tagpath`, `--datepath`, or `--date`, the dest file's
    SHA-1 differs from the source SHA-1. The hash Immich stored on a prior upload (and therefore
    the hash that ends up in the trash DB) is the rewritten dest SHA-1, so the source-side trash
    check will not match. Those files are caught by `process --trashdb` instead, which hashes the
    dest file directly. With `--imagehash` and a trash DB synced with `--processdb`, `import`
    matches them by image data hash instead.
  - For `process`: files matching a trash hash are deleted from disk. This cleans up files
    trashed in Immich after upload, before the next `immich-cli` upload would re-upload them.
    It also acts as the safety net for files that `import --trashdb` could not match because
    of the source-vs-dest SHA-1 drift described above. Their Process.db rows stay, so a Live
    Photo video still pairs with a trashed still.
    This check runs only when `--db` is also given.
- `--skipdb <path>`: optional for `import`. Path to a SQLite database with indexed files
  to be skipped (read-only). Files matching a record in this DB are skipped without being
  recorded. Use to skip files already present in another collection.
- `--imagehash`: optional (`import`, `process`). Also matches files by the image data hash, which
  ExifTool computes from the image data alone and stores in `image_hash`. Two files with equal
  image data and different metadata then count as one file. This match is deliberately weaker
  than a byte match, so it is opt-in and default runs match by whole-file hash only.
  - For `import`, a source whose image data hash is in `--trashdb` is skipped as trashed in Immich.
    A source whose image data hash is in `--db` is skipped as already imported, and the log names
    the row it matched. Requires `--db` or `--trashdb`.
  - For `process`, a file whose cataloged image data hash is in `--trashdb` is deleted like a
    SHA-1 match. Requires both `--db` and `--trashdb`.
  - The whole-file checks run first. A format ExifTool cannot hash has no image data hash, so it
    keeps whole-file matching only. An empty hash never matches.
  - A trash DB holds image data hashes only when `trash` ran with `--processdb`.
  - A trashed copy's image data hash also matches a kept copy that differs only in metadata.
    After a duplicate cull in Immich, `process --imagehash` deletes the kept copy's processed file,
    and `import --imagehash` skips its source.
- `--report <path>`: optional (`import`, `process`). Writes one JSON document that says what happened to
  each file, see [Run Report][run-report]. A missing directory is created. A path that cannot be
  written stops the run before any file changes. It needs ExifTool 12.63 or newer, and takes extra
  time to hash the files the run had no need to hash.
- `--processdb <path>`: optional (`trash` only). Path to the Process.db of the files that were
  uploaded, opened read-only. For each trashed asset, `trash` looks up the row with the asset's
  SHA-1 and records that row's `image_hash` in the trash DB. An asset with no such row, or a row
  with no image hash, is recorded by SHA-1 alone. Each run with this option looks up every row
  that has no image hash yet, including assets the server has since purged. Without this option
  `trash` records SHA-1 hashes only.
- `--url <url>`: **required** for `trash`. The Immich server URL (e.g. `http://immich:2283`).
- `--apikey <key>` / `--apikey-file <path>`: the Immich API key for `trash`. Supply it via
  exactly one of these two mutually exclusive options (one is required). Create the key in Immich
  under Account Settings > API Keys. `--apikey` passes the key inline, while `--apikey-file` points to a
  file whose trimmed contents are the key, keeping the secret out of shell history and process
  arguments. The file must exist and be non-empty.
- `--rehash`: optional (`process`, `import`, `index`, `verify`). Forces SHA-256 recomputation for
  every file, bypassing the size/mtime cache. SHA-1 is also recomputed when `--trashdb` is
  in use. Use when file content may have changed without the modification timestamp being
  updated.
- `--duration`: optional (`process` only). Overrides the short-video deletion threshold
  (default `1.0` seconds). MOV, MP4, and MKV videos whose duration is <= this
  value are deleted, and so is a camera clip once it is converted. A GIF at or under it becomes a PNG of its first frame, so raising it
  also turns longer animated GIFs into stills. Must be `> 0`.
- `--reprocess`: optional (`process`, `verify`). When set, ignores the `is_processed` flag in
  the database and processes every file regardless of prior run history. Useful after changing
  pipeline settings (e.g. `--duration`) without wiping the database.
- `--immichtag`: optional (`verify` only). The tag of the `immich-server` image to verify with
  (default `release`, the latest Immich release). Set it to the version your server runs, such as
  `v3` or `v4.0.1`, so the verdict is the one your server will reach.
- `--processed`: optional (`index` only). Marks newly inserted rows with `is_processed = 1`.
  Use this when seeding a Process.db from existing files so a subsequent `process` run treats
  them as already processed and only touches new arrivals. The flag does not flip the bit on
  rows that already exist in the DB.

### Exit Codes

Every command uses the same codes, so a pipeline can branch on the result without parsing
logs:

| Code | Meaning |
| ---- | ------- |
| `0` | Success. The command completed and every file succeeded. |
| `1` | Error. The command could not complete: unhandled exception, fatal configuration error, or a failed `verify` preflight. |
| `2` | Completed with failures. The command ran to completion, but one or more files failed or failed verification, or `trash` synced only part of the server. |
| `129`, `130`, `143` | Ended by a signal, `129` for SIGHUP, `130` for SIGINT, and `143` for SIGTERM. After its cleanup the process dies by the signal, which a shell reports as 128 plus the signal number. So a Ctrl+C also stops a calling shell loop. Where the signal cannot end the process, as PID 1 or on Windows, it exits with that code instead. |

The first Ctrl+C asks the running tools to stop, and any still running after five seconds is killed.
A second Ctrl+C kills them at once, and a third ends PhotoCleaner without cleanup. In the Docker
image the third does nothing, so use `docker kill` there. A stopped `import` first finishes copying
the current file, unless that takes longer than five seconds. It then removes that copy if the date
or the tags are still to be written, and the next run imports the file again. With `--move` a file
that has reached the library stays there, and what was still to be written stays missing.

When PhotoCleaner itself is killed, no cleanup runs. A copied or converted file gets its final name
only once it is whole and has its date and tags. So the next run starts again from the original.
Only a kill between the two renames that end a conversion leaves that original as a `.bak` file.
A kill in the moment before a file gets its name can leave an empty file under that name. Later runs
keep the empty file, give their own file the next free name, and name the empty file in a warning.
`process` also counts it as an invalid file on each run. Delete it if it is still empty once no
other run is active. Another run can have moved a finished photo there by then.
A kill of `import --db` right after a copy got its name can leave the copy out of the database. When
the source needs no date or tags written, the next run compares it with the library files that hold
its name. It skips the source when one is an exact copy. A source that needs them is added again
with a `_1` suffix.
`import` and `process` can leave an unfinished file whose name ends in `.temp`, or in `.temp_` and a
number. A sidecar can stay beside it, with `.xmp` after that name. `import` can also leave a file
whose name starts with `.photocleaner-`. Every command skips these files and none deletes them,
since another run could still be writing one. Delete them once no other run is active. With `--move`
the date and the tags are written after the move, so a kill can leave the file without them. A
source on another volume is deleted only once its whole copy has its final name. When that source
cannot be deleted, both files stay, the file is counted as failed, and the log names the source.
Delete that source by hand before the next run. Otherwise a run with `--db` skips it without an
error, and a run without `--db` adds it to the library again.

A killed `exiftool` can leave a file ending in `_exiftool_tmp` beside the photo. Every later write to
that photo name then fails while that file is there. The log names the file at each write it blocks.
It also names it when it is left, unless PhotoCleaner was killed as well. Move that file out of the
library, and do not delete it yet. It is usually cut off, but after `import --move` it can be the
only copy of its photo. To open it, rename it to the name its photo or video should have. Delete it
only once you have opened the same photo somewhere else. The same name is not enough, since another
photo can have it.

The distinction between `1` and `2` matters most for `verify`. A `1` means the check itself could
not run at all, because Docker was unreachable or the Immich image could not be prepared, and it
says nothing about any file. A `2` means the run completed and one or more files were invalid **or could
not be verified**, the latter covering a file that could not be read or that no verdict came back
for. A script must never treat an infrastructure failure as a verdict on the collection, and should
read the `Invalid` and `Failed` counts to tell a bad file from a gap in coverage.

`trash` exits `2` when pagination stops early, which leaves the trash database holding fewer
hashes than the server. That database is used by `import --trashdb` and `process --trashdb` to skip
files, so a short one silently re-imports assets that were trashed, and a pipeline gating on the
exit code should not go on to upload against it.

### Run Report

`import --report <path>` and `process --report <path>` write one JSON document at the end of the run.
Use it in a script rather than the log, whose text can change in any version.
The document follows [`report.schema.json`][report-schema], which ships beside
the executable in each release and in the Docker image.

A run that finishes writes the report, whether it exits `0` or `2`. An exit of `2` means that at least
one entry is `Failed` or `Invalid`. The report gets its name only once it is whole. A run that is
stopped, or that exits `1`, writes no report and leaves an earlier one in place. So check the exit code
before reading the file.

```json
{
  "schema_version": "1.2",
  "tool_version": "1.1.0",
  "command": "import",
  "options": { "path": "/photos/camera", "dryrun": false, "outpath": "/photos/library" },
  "files": [
    {
      "source": "trip/IMG_0001.JPG",
      "outcome": "Imported",
      "reason": "New",
      "match": null,
      "output": "/photos/library/2021/05/02/IMG_0001.jpg",
      "sidecar": null,
      "sha256": "9f2c...",
      "sha1": "41ab...",
      "image_hash": "c07d...",
      "date": "2021-05-02T10:11:12",
      "date_source": "Embedded",
      "warnings": []
    }
  ]
}
```

The example shortens the hashes and leaves out most options. In a report, `options` holds every option
of the command but `--report` and the log options. Each goes by its command line name. One that was not
given holds its default, or `null` where it has none.

`files` holds one entry for each file found below `--path` at the start, sorted by `source`. A name
that starts with `.photocleaner-` is not listed, since an unfinished import left it. Nor is the
[sidecar][xmp-sidecars] of a file. `process` can run
a file more than once, and its one entry holds the final result.

| Field | Meaning |
| ----- | ------- |
| `source` | The file as the run found it, relative to `--path`, with `/` between folders. |
| `outcome` | What happened to the file, see below. |
| `reason` | Why, as one of the codes below. |
| `match` | The full path of the file this one matched. A match in `--db` or `--skipdb` is the path recorded there. For Import.db that is a source, and on a second run it can be the file itself. For a Live Photo video it is the still, which can be gone when only `--db` still lists it. A trash match has none. |
| `output` | The full path of the file the run leaves, or `null` when it leaves none. A failed file can have one, such as a moved file whose date was not written. |
| `sidecar` | The full path of the [XMP sidecar][xmp-sidecars] that the run leaves beside `output`, or `null` without one. |
| `sha256` | The SHA-256 of the source as the run found it. It is `null` only for a file that could not be read. |
| `sha1` | The SHA-1 of `output`, which Immich uses as its checksum. |
| `image_hash` | The hash of the image data of `output`. It is `null` when ExifTool gives none, as for a type it cannot hash or an invalid file. It is also `null` when ExifTool never read the file, as for an ignored one. |
| `date` | The creation date the run found or was given, with no time zone. `import` files the output under it. The output itself can lack it, as with `MetadataNotWritten` or a failed file. It is `null` when there is none, or when the result was known before the date was read. |
| `date_source` | Where `date` came from: `Embedded` for the file or its sidecar, `FileName`, `Folder`, or `Option` for `--date`. |
| `warnings` | Codes for what the run warned about, see below. |

| `outcome` | `reason` |
| --------- | -------- |
| `Imported` | `New` |
| `Unchanged` | `NothingToDo` |
| `Modified` | `Converted`, or `Renamed` for a file that was only renamed |
| `Deleted` | `ShortClip`, `LivePhotoVideo`, `TrashedByFileHash`, `TrashedByImageHash` |
| `Skipped` | `CopyByFileHash`, `CopyByImageHash`, `CopyInLibrary`, `CopyInSkipDatabase`, `AlreadyProcessed`, `MissingFile` |
| `TrashedInImmich` | `TrashedByFileHash`, `TrashedByImageHash` |
| `Ignored` | `UnsupportedExtension` |
| `Invalid` | `ValidationErrors` |
| `Failed` | `TransferFailed`, `UnwritableType`, `MetadataWriteFailed`, `SourceNotDeleted`, `StreamLost`, `DeleteFailed`, `TooManyPasses`, `UnexpectedError` |

| Warning | Meaning |
| ------- | ------- |
| `Undated` | No creation date was found or given. |
| `NameTaken` | Another file, or a sidecar without its file, held the name, so the output has a `_N` name. |
| `MetadataUnreadable` | The metadata could not be read. |
| `MetadataNotWritten` | The sidecar could not take the requested date or tags, so they are missing. |
| `ConflictingMetadata` | The XMP packets of the file had different values for a property, and merging them keeps only one. |
| `StreamLeftOut` | A conversion left out a stream, such as camera data. |
| `UnconfirmedLivePhoto` | A still has the video's name, and no shared `ContentIdentifier` confirms the pair. |
| `LongLiveVideo` | The video is paired with a still, and is too long to be a Live Photo. |
| `NewDngVersion` | The DNG version is newer than 1.4. |

A `--dryrun` writes the same report for what a run would do. A hash is `null` where the run would change
the content. `process --dryrun` looks past a rename for letter case and stops at the next change to
each file, so a real run can end differently. `import --dryrun` never reports `ConflictingMetadata`,
since only the merge itself shows what it loses.

`schema_version` has two numbers:

- The first rises on a breaking change: a field or code is removed or renamed, or its meaning, type, or
  format changes.
- The second rises on an addition: a new field, option, command, or code. So a script
  should ignore a field it does not know, and treat an unknown code as one to look at.

Check a report against the schema of the same release, since each schema accepts only its own version.

### Examples

```bash
# Preview what changes would be made without modifying files
PhotoCleaner process --path "${HOME}/Photos" --dryrun

# Process with 8 parallel threads and log to file
PhotoCleaner process --path "${HOME}/Photos" --threads 8 --logfile /tmp/photocleaner.log

# Process without creating backup files (faster, but undo is not possible)
PhotoCleaner process --path "${HOME}/Photos" --skipbackup

# Undo all processing changes in a directory (restores .bak files)
PhotoCleaner undo --path "${HOME}/Photos"

# Preview what undo would do without modifying files
PhotoCleaner undo --path "${HOME}/Photos" --dryrun

# Import (copy) media into date-based subdirectories - source files are kept
PhotoCleaner import --path "${HOME}/Photos" --outpath "${HOME}/Organized"

# Import with a custom date format (creates e.g. 2024/06/2024-06-15/ subdirectories)
PhotoCleaner import --path "${HOME}/Photos" --outpath "${HOME}/Organized" --format "yyyy/MM/yyyy-MM-dd"

# Preview what import would do without changing anything
PhotoCleaner import --path "${HOME}/Photos" --outpath "${HOME}/Organized" --dryrun

# Move instead of copy (source files are removed)
PhotoCleaner import --path "${HOME}/Photos" --outpath "${HOME}/Organized" --move

# Import and remove empty subdirectories from the target afterward
PhotoCleaner import --path "${HOME}/Photos" --outpath "${HOME}/Organized" --deleteempty

# Import with path-based XMP:Subject tagging (sub-directory names become tags)
PhotoCleaner import --path "${HOME}/Photos" --outpath "${HOME}/Organized" --tagpath

# Import inferring missing creation dates from the source path
PhotoCleaner import --path "${HOME}/Photos" --outpath "${HOME}/Organized" --datepath

# Import photos of old prints with one creation date for all of them
PhotoCleaner import --path "${HOME}/Prints" --outpath "${HOME}/Organized" --date 1995

# Import with explicit XMP:Subject tags applied to every file
PhotoCleaner import --path "${HOME}/Photos" --outpath "${HOME}/Organized" --tags "vacation,family trip"

# Import with both path tagging, explicit tags, and date inference
PhotoCleaner import --path "${HOME}/Photos" --outpath "${HOME}/Organized" --tagpath --tags "2018" --datepath

# Import with deduplication: only copy files not already in the database
PhotoCleaner import --path "${HOME}/Photos" --outpath "${HOME}/Intermediate" --db /data/photos.db

# Index a directory into the database (stand-alone, no other processing)
PhotoCleaner index --path "${HOME}/Source" --db /data/dedup.db

# Re-index forcing hash recomputation (useful after file content changes without mtime update)
PhotoCleaner index --path "${HOME}/Source" --db /data/dedup.db --rehash

# Sync Immich trash hashes into a local database
PhotoCleaner trash --url http://immich:2283 --apikey YOUR_API_KEY --trashdb /data/trash.db

# Sync using an API key read from a file (keeps the secret out of shell history/process args)
PhotoCleaner trash --url http://immich:2283 --apikey-file /secrets/immich_api_key.txt --trashdb /data/trash.db

# Import and skip files that were trashed in Immich (prevents re-import)
PhotoCleaner import --path "${HOME}/Photos" --outpath "${HOME}/Organized" --db /data/photos.db --trashdb /data/trash.db

# Sync Immich trash hashes, also recording each asset's image data hash from the process database
PhotoCleaner trash --url http://immich:2283 --apikey-file /secrets/immich_api_key.txt --trashdb /data/trash.db --processdb /data/process.db

# Import and also skip files whose image data matches an imported or trashed file (opt-in)
PhotoCleaner import --path "${HOME}/Photos" --outpath "${HOME}/Organized" --db /data/photos.db --trashdb /data/trash.db --imagehash

# Import and skip files already in another collection (read-only reference)
PhotoCleaner import --path "${HOME}/Photos" --outpath "${HOME}/Organized" --skipdb /data/existing-collection.db

# Verify that Immich can render every file, before uploading
PhotoCleaner verify --path "${HOME}/Intermediate" --db /data/verify.db

# Full workflow with Immich trash integration
PhotoCleaner trash --url http://immich:2283 --apikey $IMMICH_KEY --trashdb /data/trash.db
PhotoCleaner import --path "${HOME}/iCloud" --outpath "${HOME}/Intermediate" --db /data/photos.db --trashdb /data/trash.db
PhotoCleaner process --path "${HOME}/Intermediate" --db /data/process.db
PhotoCleaner verify --path "${HOME}/Intermediate" --db /data/verify.db
```

## Processing Flow

1. **File enumeration**: Recursively scans all specified directories.
2. **Case conflict detection**: Identifies files with the same name but different casing that
   would collide on case-insensitive file systems, then renames them before processing.
3. **Catalog** (with `--db` only): Reads every media file once, in parallel, and records its
   hashes, `ContentIdentifier` and image data hash in the database. The next step then reuses
   the cache, so a video is never judged before its still has been seen.
4. **Per-file validation pipeline** (stops on the first action per file). Files run in parallel, except
   that files sharing a name run one after another, stills before `.mov` and `.mp4`. The steps are:
   0. Act on the ExifTool `-validate` verdict, which rides along with the metadata read that
      `process` already performs and so costs nothing extra. A file ExifTool reports **errors**
      on is marked invalid and no further step touches it. **Warnings are logged at debug level
      and nothing more**: measured across a real collection, roughly three quarters of perfectly
      healthy files carry at least one (odd IFD offsets, non-standard maker note tags, short
      IPTC fields), so failing on warnings would condemn most of a library. This is a cheap net
      for a rare case, not a substitute for the `verify` command.
   1. Rename to canonical MIME extension, correcting mismatches and stripping compound extensions.
   2. Rename an extension holding a capital to lowercase.
   3. Delete short or Live Photo video clips. MOV, MP4, and MKV videos <= 1s are deleted.
      An MKV that records no duration is checked only once it becomes an MP4. MOV and MP4 videos <= 4s are deleted when a companion image shares a matching `ContentIdentifier` tag. With `--db`
      the image is found in the database by that tag. Without it, a direct name match or
      `_hevc`-suffix match in the same folder is used.
   4. Convert legacy or incompatible video formats:
      - Remux: MTS, M2TS, M2T, MKV, to MP4 or MKV by their codecs (no re-encoding), see
        [Video Containers][video-containers]
      - Re-encode: WMV, ASF, AVI, 3GP, GIF (H.264 CRF 21 / AAC 128k, padded to even dimensions)
      - Still image: a GIF with one frame, no duration, or no longer than `--duration` takes its
        first frame to PNG. As an MP4 the short clip rule would delete it
      - Re-encode PCM audio: MOV, MP4 with any PCM audio stream (PCM and audio that MP4 cannot hold to AAC 128k, the rest copied)
      - A short clip converted from MTS, M2TS, M2T, WMV, ASF, AVI, or 3GP is deleted by its next
        pass. Under `--skipbackup` nothing of it is kept
      - After a conversion to MP4 or PNG, source metadata is copied to the output via
        `exiftool -TagsFromFile`. An MKV output gets only the creation date and the camera make
        and model. An MP4 from a transport stream gets the make and model too. The keywords of an
        MKV become `XMP:Subject` tags in an MP4. With `--datepath`, a source with no date takes
        one from its name or folder. A sidecar comes ahead of all of these, see
        [XMP Sidecars][xmp-sidecars]
   5. Warn on DNG version > v1.4.
5. **Reprocess loop**: Any file that was renamed or converted runs through the steps again until stable.
   A file still changing after 10 passes is reported as failed.
6. **Results summary**: Reports counts of failed, invalid, modified, and successfully processed
   files, and lists any unrecognized file extensions. Exits `2` if anything failed or was invalid.

The `import` command applies the same ExifTool validation, skipping any file that reports errors
rather than pulling it into the collection.

### Video Containers

`process` reads every stream of an MTS, M2TS, M2T, or MKV file with `ffprobe`. MP4 is preferred. It can hold these codecs:

- Video: H.264, HEVC, AV1, VP9, MPEG-4, and MPEG-2, plus MJPEG and PNG for cover art.
- Audio: AAC, AC-3, E-AC-3, MP3, MP2, ALAC, DTS, FLAC, and Opus.
- Subtitles: `mov_text` only.

Any other codec, such as PCM, Vorbis, or SRT subtitles, keeps a file out of MP4, and so does an attachment. A transport stream that MP4 cannot hold is remuxed to MKV with `mkvmerge`. When that MKV holds only codecs from the list, as with LATM AAC sound, the next pass remuxes it to MP4.

A re-encode keeps every video, audio, and subtitle stream too:

- WMV, ASF, AVI, 3GP, and a GIF that becomes an MP4 get H.264 video and AAC audio. The log names a cover picture as left out. The metadata copy puts the one of a 3GP back.
- A MOV or MP4 with PCM audio gets AAC for each PCM stream, and for audio in a codec outside the list above. The video and the other audio streams are copied.
- Subtitles become `mov_text`. A bitmap subtitle cannot become text, so that file fails.

A conversion to MP4 or MKV takes no data stream from its source, and the log names each one. An MP4 can still hold the chapters or timecode of the source, which `ffprobe` lists as data streams. A conversion whose output lost a video, audio, or subtitle stream fails, apart from the cover picture above. A failed conversion leaves the source in place.

Of the source's metadata, PhotoCleaner writes only the creation date and the camera make and model to a converted MKV. The original keeps every tag in its backup, so `--skipbackup` loses them.

A camera can record its make and model in the video stream of a transport stream. A converted MP4 or MKV gets what ExifTool reads there, which for some cameras is the make alone.

An [XMP sidecar][xmp-sidecars] beside the source gives an MKV its date and tags, and stays beside it.

A camera clip at or under `--duration` is converted first, and the next pass deletes it. Its original stays in a `.bak` file unless `--skipbackup` is set.

### Tag Fields

A photo or video can hold its tags in several fields, and Immich shows only one of them. `import` therefore writes the `--tags` and `--tagpath` values so that Immich shows them beside the tags the file has:

- `XMP:Subject` always gets them.
- `XMP:TagsList` and `XMP:HierarchicalSubject` get them when the file has that field.
- `IPTC:Keywords` gets them when the file has that field, for apps that read IPTC alone, such as PhotoPrism. A tag that it cannot hold is left out there. That is one over 64 bytes, or one with characters beyond ASCII in a file whose IPTC is not marked as UTF-8.
- A file without `XMP:Subject` also gets its older keywords copied there, from `IPTC:Keywords`, the QuickTime `Keywords` of a video, `RIFF:Keywords`, or `XMP-pdf:Keywords`. A new `XMP:Subject` would hide them otherwise.

A file can store an IPTC digest, a checksum of its IPTC fields. It decides which tags Immich shows for a file with neither `XMP:TagsList` nor `XMP:HierarchicalSubject`, since Immich reads those two first. Where the digest matches, XMP and IPTC are in step, and Immich prefers `XMP:Subject`. Where it does not, another program changed IPTC last, and Immich prefers `IPTC:Keywords`. `import` follows the rule ExifTool has for this:

- A digest that matched before still matches after a date or tag write. `--date` clears an IPTC date, which would make the digest stale otherwise. Where the date was the only IPTC field, no IPTC is left to match, and Immich reads `XMP:Subject`.
- A digest that was stale before stays as it is, so a caption that is newer in IPTC keeps showing. When `import` adds tags to such a file, it also creates an `XMP:TagsList`, unless the file has one of the two fields above. The list holds the new tags beside the file's `IPTC:Keywords`, or beside its `XMP:Subject` where it has no `IPTC:Keywords`.

A slash in a tag, as in `--tags "Trips/Beach"`, makes a tag below another one in Immich. `HierarchicalSubject` uses a bar for that, so the tag is written there as `Trips|Beach`.

A JPEG can hold two XMP packets that set the same properties, as some phones and photo libraries write. ExifTool changes no XMP in such a file, so `import` merges the packets before it writes a date or tags. The tags of every packet in `XMP:Subject`, `XMP:HierarchicalSubject`, and `XMP:TagsList` stay. Where another property has different values, only one stays, and a warning names the property.

A tag that is exactly `True` or `False` needs ExifTool 13.00 or newer to keep its case when `import` copies or merges it. An older version makes it lowercase, or adds a lowercase copy.

### XMP Sidecars

Some types cannot hold a date or tags that `import` can write, such as AVI, WMV, and MTS. `import` then writes them into an XMP file beside the output and leaves the media file as it is. Lightroom does the same for the types it cannot write.

- The sidecar has the whole name of its file, so `clip.avi` gets `clip.avi.xmp`. A file named `clip.xmp` is not taken as a sidecar.
- A sidecar beside a source file is carried along, under the new name of its file. `--move` deletes it from the source once both are in the library.
- Its date files the output, ahead of the date in the media file. So a second `import` keeps what the first one was given.
- New values join the ones a sidecar holds, and its other fields stay. Immich prefers the sidecar, so one that already holds a date or tags gets the new value even when the media file takes it.
- A damaged sidecar is carried along as it is, with a warning, and its date and tags are not used.
- A file that `import` skips leaves its sidecar where it is.
- A name in the library is also taken when only a sidecar has it, so a new file never takes over the sidecar of another.
- No command lists or counts a sidecar as a file of its own. One without its media file is listed as an unsupported type. So is a `clip.avi.XMP` beside a `clip.avi.xmp`, which is the one used.

`process` keeps a sidecar with its file:

- A conversion to MP4 or PNG merges the sidecar into the output. Its date and tags replace those of the source. Its other fields are added where ExifTool can write them. The backup keeps the rest, so `--skipbackup` loses them.
- A conversion to MKV writes the date and tags into the output. The sidecar also goes along as `clip.mkv.xmp`, since an MKV cannot hold the other fields.
- A conversion fails when the sidecar is damaged, and both files stay as they are.
- A file of a [supported type][supported-file-types] that is renamed or deleted takes its sidecar along. The sidecar of a backup is `clip.avi.bak.xmp`, and `undo` brings it back.
- An output never takes a name that only a sidecar holds. It gets the next free name instead.
- A sidecar beside a file that needs no conversion stays as it is.

### MKV Dates and Tags

ExifTool cannot write MKV, so PhotoCleaner writes it with `mkvpropedit`, after `mkvextract` reads the tags the file holds. The other tags of the file stay.

- A date goes into a `DATE_RECORDED` tag, with its offset when the date has one.
- `import --date` also removes the segment date. It removes every older creation date tag, such as `DATE_DIGITIZED`, from the file and its tracks. Other dates, such as `DATE_RELEASED`, stay.
- `import --datepath` dates only a file that has no date.
- The `--tags` and `--tagpath` values join the keywords the file has, in one `KEYWORDS` tag separated by commas. A comma in a folder name therefore splits it into two keywords.
- Under `--move`, `import` edits a copy beside the library file and renames it over that file, so it needs room for both.

Reading the date or tags of an MKV back, as an `import` of one that `process` made does, needs a newer ExifTool than 12.76. 13.25 is the oldest version checked that does. With an older one, `import` files that MKV under the no-date folder, unless `--date` or `--datepath` gives a date. ExifTool can also miss tags in an MKV that another tool has edited.

## Undo Flow

Every file modification or deletion made by `process` creates a `.bak` backup alongside the
original, with these exceptions. A file deleted because it matches the Immich trash database has no backup.
Neither does a rename, such as the extension renames described below, and `--skipbackup` keeps none once a change completes.
A converted output culled in the same run is deleted with no backup, since its original already has one.
So is a converted output converted again in the same run, such as an MKV remuxed again to MP4.
The first backup is `X.bak`. When that already exists from a prior run, the next is
`X.bak1`, then `X.bak2`, and so on. The `undo` command reverses each change that left a backup.
It scans the given directories for backup files of supported media types and reverses only what
`process` recorded:

1. **Remove converted outputs** - a conversion writes an `X.bak.out` marker naming its output.
   Undo deletes that output, found by file name beside the backup, so a moved tree still works.
   `process` can cull an output it converted in the same run, as a short clip or a live photo
   video. It then deletes the output and the marker rather than backing them up. When undo
   cannot tell which file is the output, it changes nothing in that group and counts it as failed.
   An [XMP sidecar][xmp-sidecars] beside the output is deleted with it.
2. **Restore originals** - every other backup is an original and moves back to its own name, with its sidecar.
   Another file can hold that name, such as the original from `X.bak` when `X.bak1` restores.
   A sidecar left without its file holds it too.
   The backup then takes the next free name (e.g. `clip_1.mov`) and undo logs a warning. Undo
   never deletes an original's backup and never overwrites a file it has no record of. An empty file
   under the name of a converted output stays, with a warning. A stopped run left it, or another run
   is about to replace it. An empty or unreadable backup is left in place and counted as failed, and
   the run carries on.

A backup of another file type, such as `notes.txt.bak` from another tool, is left alone. A
conversion from a release that predates the `.out` marker has no record, so its `.mp4` output
stays beside the restored original.

**Known limitation**: extension renames (e.g. `photo.JPEG` -> `photo.jpg`) create no backup and
cannot be undone by this command. When another file already holds the target name, the renamed
file takes the next free name (e.g. `photo_1.jpg`) and the other file is left untouched. A name
is taken in any case, so `photo.jpg` is not free beside another file named `photo.JPG`.

## Import Flow

The `import` command copies (default) or moves every supported media file in the source
directories to `outpath/date/filename`:

1. **Date inference** (opt-in via `--datepath`): infers a creation date when neither the file nor its
   [sidecar][xmp-sidecars] has one. It reads the source file path below `--path` using `DateFromPath`. It reads filename
   patterns like `20210502_200152.jpg` and directory structures like `2021/05/02/`. The inferred date is
   written to the destination file, or to its [sidecar][xmp-sidecars], and used for subdirectory placement.
   Applied before the file is moved so the original path is still available. `--date` skips the
   inference and gives every file the same date, whether or not it holds one.
2. **Skip checks** (opt-in): before any file operation, the source file is hashed (SHA-256;
   SHA-1 is also computed when `--trashdb` is provided) and checked against up to three
   databases in order:
   - `--trashdb`: if the file matches a hash in the Immich trash DB, the file is skipped
     (counted as "trashed in Immich").
   - `--skipdb`: if the file matches a record in the reference DB, the file is skipped
     (counted as "skipped by reference"). This is a read-only check, so no records are written.
   - `--db` (Import.db): if the source SHA-256 is already present (from a previous import
     run), the file is skipped (counted as "skipped"). Otherwise, the file is copied/moved and
     a record is inserted **keyed by the SOURCE path** (not the dest path) with the source
     hash, size, and mtime. This is the load-bearing detail: rows in Import.db identify
     sources, not destinations, so subsequent runs of `process`/`index` against a separate
     Process.db cannot clobber the dedup key. The DB file is created automatically on first use.
   - `--imagehash` (opt-in): when the whole-file checks find no match, the source's image data
     hash is read with ExifTool. A match in the trash DB counts as trashed in Immich. A match in
     Import.db counts as skipped, and the log names the matched row.
3. **Date resolution**: reads the date of a [sidecar][xmp-sidecars] first, and then the embedded
   metadata, via `exiftool`. In the file it uses the first date tag that parses. The order starts with `EXIF:DateTimeOriginal`, then the other EXIF, XMP, and video creation
   date tags, and the IPTC date last. A modification date is not used. A date from `--date` replaces
   that one, and `--datepath` can fill in a missing one. Falls back to `DateTime.MinValue` when no
   date is found.
   Those files land in a `"0001/01/01"` bucket (with the default `yyyy/MM/dd` format),
   making undated files easy to locate and handle manually.
4. **Subdirectory naming**: the date is formatted using `--format` (default `"yyyy/MM/dd"`).
   The format is validated at startup, and time components are rejected.
5. **Copy or move**: by default files are copied and the source is preserved. Pass `--move`
   to remove the source file after a successful copy. The library name has a lowercase extension,
   so `IMG_0001.JPG` lands as `IMG_0001.jpg`. The rest of the source name is kept, and only the
   last extension changes. Existing library files are not renamed. An extension that does not match
   the content stays, and the file still takes its date and tags. `process` corrects the extension.
6. **Tagging**: `--tagpath` splits the source sub-directory path relative to `--path` into
   tokens and writes each as an `XMP:Subject` tag. Other [tag fields][tag-fields] can get it too. An MKV takes keywords instead. `--tags` applies explicit comma-separated
   tags to every file. A type that holds no tags gets them in an [XMP sidecar][xmp-sidecars]. Both can be combined, and tags are merged and deduplicated. Applied after
   copy/move, before mtime restore. Files at the root of `--path` receive no path tags.
7. **Collision handling**: a taken name gets a `_1`, `_2`, ... suffix (e.g. `photo_1.jpg`),
   and a warning is logged. A name is taken when a file in the destination already has it,
   or when another file in the same run took it first. Both checks ignore case. Each name is claimed
   with an empty file just before the photo or video replaces it. So two runs at once never take the
   same name. A program that watches the folder, such as a photo manager, can see that empty file for
   a moment. With `--db`, a source is skipped when the taken
   name holds an exact copy of it. It must need no date or tags written into the file itself. When a sidecar goes with the source, that copy must have one too. The run
   then adds the missing row for that source.
8. **Unsupported files**: non-media files are counted as ignored and left in place.
9. **Empty directory cleanup** (opt-in via `--deleteempty`): after all files are imported,
   iterates `--outpath` and deletes empty child subdirectories deepest-first. The target
   root itself is never deleted.

Run with `--dryrun` to preview the planned operations without touching the file system. It tries each write
to an existing sidecar without saving it, so a damaged one is reported as the real import reports it.

## Trash Flow

The `trash` command syncs trashed asset checksums from an Immich server into a local SQLite
database. This enables the `import` and `process` commands to skip or delete files that
were already imported and trashed in Immich.

1. **Connect**: authenticates to the Immich server using the `--url` and the API key from either
   `--apikey` or `--apikey-file`.
2. **Fetch**: paginates through `POST /api/search/metadata` with a `trashedAt` filter to
   retrieve all trashed assets, following the `nextCursor` each answer names. Each page returns up
   to 1000 assets. This needs Immich v3.2.0 or later. An older server's answer, an empty page
   naming a cursor, or a repeated cursor stops the sync short with exit code 2. An HTTP error or
   an answer it cannot parse ends the command with exit code 1.
3. **Store**: converts each asset's Base64-encoded SHA-1 checksum to lowercase hex and inserts
   it into the `trash_hashes` table, keeping a row that already exists. The operation is
   idempotent, so running `trash` again safely adds any newly trashed assets.
   With `--processdb`, the row also gets the `image_hash` of the processed file with that SHA-1.
   A row recorded without one gains it on a later run with `--processdb`.
4. **Report**: logs the total number of fetched assets, newly inserted hashes, and total
   hash count in the database.

The `trash_hashes` table holds `sha1` (the primary key), `original_file_name`, and `image_hash`.
An older trash database gains the `image_hash` column in place when `trash` opens it. `import` and
`process` open it read-only, so until then `--imagehash` logs a warning and matches by SHA-1 only.

The trash database is append-only. If an asset is restored (un-trashed) in Immich, its hash
remains in the database. Delete its row to un-block it. Deleting the database file and re-running `trash` also drops the hashes of purged assets.
With `--imagehash`, another trashed asset with the same image data still matches the restored file. Leave `--imagehash` off while that asset stays trashed.

## Verify Flow

The `verify` command answers one question: will Immich be able to generate a preview for this
file? It exists because a file can be byte-complete, pass every other check, upload successfully,
and then fail thumbnail generation forever. Metadata inspection cannot see this, because the file
reports as a perfectly clean HEIC or DNG, so the only reliable answer comes from running the decoder
Immich runs.

`verify` is a standalone pipeline step rather than an option on `process`, so the calling script
chooses where to run it and whether a failure should stop the pipeline or merely be recorded.

1. **Partition**: non-media files are ignored. With `--db`, files already verified and unchanged
   since are skipped, so a repeat run over a large collection is cheap.

   **Give `verify` its own database file.** It records the verified state in the same
   `is_processed` column that `process` writes, so pointing `--db` at a `Process.db` makes
   `verify` skip every file as "already verified" when they were only processed. Nothing detects
   this, so use a separate `Verify.db`, as the examples below do.
2. **Decode pass** (requires Docker). Every file is handed to
   Immich's own `MediaRepository` running inside the `immich-server` image, using the same
   `generateThumbnail`, the same libvips build, the same libheif and libraw versions, and for RAW
   the same embedded-preview extraction. Paths are streamed in batches over stdin so container
   startup is paid once per batch rather than once per file. The media directory is mounted
   read-only at the fixed container path `/photocleaner`, and every path is translated onto it
   before being sent in, so a host path that is not a valid container path still works.

   The decoder is the only judge of a file's health. PhotoCleaner deliberately carries no
   container parser of its own, because such a parser condemns whatever it fails to understand,
   and an unfamiliar but valid format is indistinguishable from a damaged one from the inside.
   A file that cannot be read, or that vanishes mid-run, counts as failed rather than invalid,
   since neither is evidence of damage.
3. **Report**: logs each rejection with the decoder's own message, then a summary. Exits `2` if
   any file is invalid or any file failed.

Nothing is modified, moved, or deleted. `verify` only ever reads.

Because the decode pass calls Immich's own compiled code rather than reimplementing its pipeline,
it tracks Immich's behavior across releases automatically. It runs `docker` directly, so it must
be run somewhere Docker is available, and is not supported from inside PhotoCleaner's own
container. There is no offline mode, because the decoder is the whole check.

Before any file is judged, the command runs a preflight against the image. If Docker is
unreachable or the image cannot be prepared, it exits `1` without marking a single file invalid.
The preflight runs the image and video checks on a generated JPEG and MP4. So an Immich update
that changes the decode or transcode calls also exits `1`, rather than reporting every file invalid.

`verify` works with Immich 3.4.2 or later, 4.x included. It uses the latest Immich release unless
`--immichtag` names another image tag. Docker keeps using its local copy of a tag, so run
`docker pull` on the image to pick up a newer one. A file already verified in `--db` is not checked
again when the tag changes, so add `--reprocess` after moving to a new Immich version. A file
that does not pass then loses its verified state, so later runs check it again.

## Supported File Types

- **Images**: ARW, CR2, DNG, HEIC, HEIF, JPEG, JPG, NEF, ORF, PNG, PSD, RW2, TIF, TIFF
- **Videos**: 3GP, ASF, AVI, GIF, M2T, M2TS, MKV, MOV, MP4, MTS, WMV

## Docker

Get the published image from [Docker Hub][docker-hub-link], which lists the tags and their platforms:

```bash
docker pull ptr727/photocleaner:latest
```

To run your own build instead, build the image from the project root, and use `photocleaner:local` as the image name in the commands below:

```bash
docker build -f Docker/Dockerfile -t photocleaner:local .
```

Mount host directories as volumes so the container can access media files.
All `--path`, `--outpath`, `--db`, `--trashdb`, and `--skipdb` arguments refer to paths inside the container:

```bash
# Show help (default when no arguments are passed)
docker run --rm ptr727/photocleaner:latest

# Process media files
docker run --rm -v /host/photos:/data \
    ptr727/photocleaner:latest process --path /data

# Dry run - preview without modifying files
docker run --rm -v /host/photos:/data \
    ptr727/photocleaner:latest process --path /data --dryrun

# Undo processing
docker run --rm -v /host/photos:/data \
    ptr727/photocleaner:latest undo --path /data

# Import into date-based subdirectories (copy, source preserved)
docker run --rm \
    -v /host/photos:/source \
    -v /host/organized:/organized \
    ptr727/photocleaner:latest import --path /source --outpath /organized

# Import with deduplication DB (mount a persistent directory for the DB file)
docker run --rm \
    -v /host/photos:/source \
    -v /host/organized:/organized \
    -v /host/db:/db \
    ptr727/photocleaner:latest import --path /source --outpath /organized --db /db/photos.db

# Index a directory into the database
docker run --rm \
    -v /host/source:/source \
    -v /host/db:/db \
    ptr727/photocleaner:latest index --path /source --db /db/dedup.db

# Sync Immich trash hashes
docker run --rm \
    -v /host/db:/db \
    ptr727/photocleaner:latest trash --url http://immich:2283 --apikey YOUR_API_KEY --trashdb /db/trash.db

# Import with trash skip (prevents re-importing files trashed in Immich)
docker run --rm \
    -v /host/photos:/source \
    -v /host/organized:/organized \
    -v /host/db:/db \
    ptr727/photocleaner:latest import --path /source --outpath /organized --db /db/photos.db --trashdb /db/trash.db
```

## Workflow Example

A common source is a sync mirror of a cloud photo library, kept current by a sync tool. A sync
removes a file from the mirror when the photo is deleted at the source, so the mirror is not an
archive. The workflow below treats the mirror as a read-only source. It copies the mirror, unmodified
and without tags, into an Originals archive organized by date. It then prepares a tagged copy for
[Immich][immich-link]. Any sync tool that produces a directory of media files can fill the mirror.

The paths are `/photos/mirror` (the sync mirror), `/photos/originals` (the archive), and
`/photos/processed` (the working copy that `process` changes and Immich imports).

**Example source: mirror iCloud Photos with rclone**:

<!-- cspell:ignore iclouddrive -->

[rclone][rclone-link] can mirror iCloud Photos with its `iclouddrive` backend. Configure a remote
once with `rclone config`, named `icloud` here, then sync with the Photos service and the library's
All Photos listing. The mirror is one flat directory, without date folders or albums:

```shell
#!/bin/bash

set -Eeuo pipefail

rclone sync "icloud:PrimarySync/All Photos" /photos/mirror --iclouddrive-service photos
```

rclone has no option for date layout, Live Photo handling, or rendition choice, and it provides no
hashes. PhotoCleaner dates, deduplicates, and pairs files itself, and keeps every rendition.
This is what the rclone iCloud Photos backend produces:

- Each photo's original.
- For an edited photo, the edited rendition too, named with `-edited` before the extension, such as
  `IMG_1234-edited.HEIC` beside `IMG_1234.HEIC`.
- Each Live Photo's motion video, as a `.MOV`.
- For a file whose name collides with another, `_<asset id>` inserted before the extension, such as
  `IMG_1234_AbCdEf.MOV`. The id can contain `+` and a full-width slash.
- A file modification time equal to the capture time. PhotoCleaner does not use it to date a file,
  as the import step explains.

**Run PhotoCleaner to sync [Immich][immich-link] trash hashes** (keeps trashed photos out):

This command creates the `--trashdb` file. The `import` and `process` commands below read it and need it to exist. Skip this step and drop `--trashdb` from them when Immich is not in use.

```shell
#!/bin/bash

set -Eeuo pipefail

docker run --rm \
    -v /photos:/photos \
    ptr727/photocleaner:latest \
    trash \
    --url http://immich:2283 \
    --apikey $IMMICH_API_KEY \
    --trashdb /photos/db/trash.db
```

**Run PhotoCleaner to import the mirror into Originals**:

Copy the mirror, unmodified and without tags, into an Originals directory organized by date. The
mirror is only ever read:

```shell
#!/bin/bash

set -Eeuo pipefail

docker run --rm \
    -v /photos:/photos \
    ptr727/photocleaner:latest \
    import \
    --path /photos/mirror \
    --outpath /photos/originals \
    --format yyyy/MM/yyyy-MM-dd \
    --db /photos/db/originals.db \
    --threads 4
```

`import` organizes each file by its embedded date. It skips a file whose whole-file SHA-256 is already in
the database, so the flat layout and later renames at the source do not matter. A file with no
embedded date goes to the no-date folder, `0001/01/0001-01-01` with this format, and stays there.
File times are deliberately not used as a fallback. Rerun the command after every sync to add new
files.

**Run PhotoCleaner to import Originals for processing**:

A second `import` copies from Originals into the processing directory and adds tags. It skips files
whose hash is in the Immich trash database:

```shell
#!/bin/bash

set -Eeuo pipefail

docker run --rm \
    -v /photos:/photos \
    ptr727/photocleaner:latest \
    import \
    --path /photos/originals \
    --outpath /photos/processed \
    --format yyyy/MM/yyyy-MM-dd \
    --tags mirror \
    --db /photos/db/import.db \
    --trashdb /photos/db/trash.db \
    --threads 4
```

**Run PhotoCleaner to process the imported photos**:

```shell
#!/bin/bash

set -Eeuo pipefail

docker run --rm \
    -v /photos:/photos \
    ptr727/photocleaner:latest \
    process \
    --path /photos/processed \
    --db /photos/db/process.db \
    --trashdb /photos/db/trash.db \
    --threads 4
```

`process` removes a Live Photo video when all of these hold. The video is a `.mov` or `.mp4`. The
process database knows a HEIC, HEIF, JPG, or JPEG still with the same Apple `ContentIdentifier`. The video
is under the Live Photo length bound. File names and date folders do not matter. It also removes a
video at or under the `--duration` threshold. That covers a clip in any supported video format
except GIF, which becomes a PNG. An MKV that records no duration is checked only once it becomes an MP4. A clip that needs conversion is deleted after `process` converts
it. `import` keeps the original and the
edited rendition. The `-edited` name tells them apart.

The Immich trash database keeps removed photos out at import and at process.
`import` skips a source file whose hash is in it. `process` deletes a processed file whose hash is
in it. These checks match the whole-file hash, so a file whose bytes differ from the trashed one is
not matched. A tag written by `import` changes the bytes too, so `process` is the check that sees
the files Immich holds. To also match by image data hash, pass `--processdb` to `trash` and
`--imagehash` to `import` and `process`. A trashed photo then stays out when only its metadata
differs, including the untagged source of a tagged upload.

**Adopting a new source for an existing library**:

Files already imported under different bytes look new to the import database. One approach is below.
Run `index` on the new source and on the photo server's stored originals, each into its own
database, and match the two by `image_hash`. Then record the mirror with `index` in the
database of the import into the processing directory, `import.db` above. Finally delete the rows of the files that should still be
imported. This is guidance rather than a supported command sequence, so review the matches before
deleting any rows. The [Operations Guide][guide] covers building an Originals archive and removing duplicates
against a photo server.

Where the new bytes differ only in metadata, `import --imagehash` skips them without this step.
The import database records the `image_hash` of each source it imports. A row written before that
column existed holds none, so it matches nothing by image data. A re-encoded copy still looks new.

**Run PhotoCleaner to verify Immich can render the photos**:

Run this on the host rather than inside the PhotoCleaner container: the decode pass invokes
`docker` to run Immich's own decoder, and Docker-in-Docker is not supported. Capture the exit
code instead of letting `set -e` abort, so the upload can be skipped while the run still reports
cleanly:

```shell
#!/bin/bash

set -Eeuo pipefail

rc=0
PhotoCleaner verify \
    --path /photos/processed \
    --db /photos/db/verify.db \
    --threads 4 || rc=$?

case $rc in
    0) echo "All files verified" ;;
    2) echo "Invalid files found - skipping upload, review the log" >&2; exit 2 ;;
    *) echo "Verification could not run (exit $rc) - this says nothing about the files" >&2; exit "$rc" ;;
esac
```

**Run [Immich CLI][immich-cli-link] to import photos into Immich**:

```shell
#!/bin/bash

set -Eeuo pipefail

docker run -it --rm --name immichcli \
    -v /photos/processed:/upload:ro \
    -e IMMICH_INSTANCE_URL=https://your.immich.server/api \
    -e IMMICH_API_KEY=yourapikey \
    -e TZ=Etc/UTC \
    ghcr.io/immich-app/immich-cli:latest \
    upload \
        --recursive \
        --concurrency 4 \
        --ignore "**/*.bak*" \
        --ignore "**/*.xmp" \
        --ignore "**/*.tmp" \
        --ignore "**/.DS_Store" \
        --ignore "**/Thumbs.db" \
        --ignore "**/@eaDir/**" \
        --ignore "**/._*" \
        /upload
```

**Run [immich-go][immich-go-link] to import photos into Immich**:

```shell
#!/bin/bash

set -Eeuo pipefail

immich-go upload from-folder --server=https://your.immich.server \
    --api-key=yourapikey \
    --manage-raw-jpeg=StackCoverJPG \
    --manage-heic-jpeg=StackCoverJPG \
    --manage-burst=NoStack \
    --recursive \
    --concurrent-tasks=4 \
    --client-timeout=60m \
    --on-errors=continue \
    --include-extensions=.mp4,.mov,.tif,.jpg,.png,.dng,.heif,.heic \
    /photos/processed
```

## Questions or Issues

Report a bug in [GitHub Issues][issues-link]. This repository takes bug reports only. See [`CONTRIBUTING.md`][contributing] for what a report needs.

## Development Environment Setup

### Install

#### Windows

```shell
winget install Microsoft.DotNet.SDK.11
winget install Microsoft.VisualStudioCode
winget install Gyan.FFmpeg
winget install OliverBetz.ExifTool
winget install MoritzBunkus.MKVToolNix
winget install Python.Python.3.13
winget install astral-sh.uv
```

Check that the MKVToolNix folder is on the `PATH`, and add it when it is not.

#### Linux

```shell
apt install dotnet-sdk-11.0
apt install ffmpeg
apt install exiftool
apt install mkvtoolnix
apt install python3
curl -LsSf https://astral.sh/uv/install.sh | sh
```

#### .NET Tools

```shell
dotnet tool restore
dotnet husky install
```

The pre-commit hook needs Python 3, `uv`, and network access to GitHub. It fetches the shared prose and EOL gates fresh from the template repository on every commit.

### Update

#### Update Windows

```shell
winget upgrade --all --accept-package-agreements --include-unknown
```

#### Update Linux

```shell
apt update
apt upgrade
```

#### Update .NET Tools

```shell
dotnet tool restore
dotnet tool update --all
dotnet outdated --upgrade:prompt
```

## 3rd Party Tools

The third-party tools, libraries, and actions this project depends on.

- [actionlint][actionlint-link]: GitHub Actions workflow linter.
- [AwesomeAssertions][awesomeassertions-link]: Assertion library for .NET tests.
- [BenchmarkDotNet][benchmarkdotnet-link]: Benchmarking library for .NET.
- [CliWrap][cliwrap-link]: Process execution library for .NET.
- [Codecov][codecov-link]: Coverage reporting service.
- [CodeRabbit][coderabbit-link]: AI code review service.
- [CSharpier][csharpier-link]: C# code formatter.
- [cspell][cspell-link]: Spell checker.
- [Docker][docker-link]: Container build and runtime platform.
- [dotnet-outdated][dotnet-outdated-link]: Outdated NuGet dependency reporter.
- [editorconfig-checker][editorconfig-checker-link]: Line-ending and whitespace linter.
- [ExifTool][exiftool-link]: Media metadata reader and writer.
- [FFmpeg][ffmpeg-link]: Media transcoder.
- [GitHub Actions][github-actions-link]: CI and automation runner.
- [GitHub Copilot][copilot-link]: AI coding assistant and code reviewer.
- [GitHub Dependabot][dependabot-link]: Dependency update bot.
- [Husky.Net][husky-link]: Git hook manager for .NET.
- [Immich][immich-link]: Self-hosted photo and video management platform.
- [markdownlint-cli2][markdownlint-link]: Markdown linter.
- [Microsoft.Testing.Platform][mtp-link]: Test runner and extension host for .NET.
- [MKVToolNix][mkvtoolnix-link]: Matroska container toolset.
- [Nerdbank.GitVersioning][nbgv-link]: Version computation from git height.
- [NJsonSchema][njsonschema-link]: JSON Schema validator for .NET tests.
- [Paths Filter][paths-filter-link]: GitHub action that filters jobs by changed paths.
- [Qodo][qodo-link]: AI code review service.
- [Serilog][serilog-link]: Structured logging library for .NET.
- [ShellCheck][shellcheck-link]: Shell script linter.
- [shfmt][shfmt-link]: Shell script formatter.
- [SQLite][sqlite-link]: Embedded relational database engine.
- [System.CommandLine][system-commandline-link]: Command-line parsing library for .NET.
- [uv][uv-link]: Python package and project manager.
- [xUnit.Net][xunit-link]: Test framework for .NET.

## License

Licensed under the [MIT License][license]\
![GitHub License][license-shield]

<!-- Sections -->

[mkv-dates-and-tags]: #mkv-dates-and-tags
[run-report]: #run-report
[supported-file-types]: #supported-file-types
[tag-fields]: #tag-fields
[video-containers]: #video-containers
[xmp-sidecars]: #xmp-sidecars

<!-- Shields -->

[coverage-shield]: https://img.shields.io/codecov/c/github/ptr727/PhotoCleaner/main?logo=codecov&label=Coverage
[docker-develop-version-shield]: https://img.shields.io/docker/v/ptr727/photocleaner/develop?label=Docker%20Develop&logo=docker&color=orange
[docker-latest-version-shield]: https://img.shields.io/docker/v/ptr727/photocleaner/latest?label=Docker%20Latest&logo=docker
[docker-status-shield]: https://img.shields.io/github/actions/workflow/status/ptr727/PhotoCleaner/publish-release.yml?event=schedule&logo=github&label=Docker%20Build
[last-commit-shield]: https://img.shields.io/github/last-commit/ptr727/PhotoCleaner?logo=github&label=Last%20Commit
[license-shield]: https://img.shields.io/github/license/ptr727/PhotoCleaner?label=License
[pre-release-version-shield]: https://img.shields.io/github/v/release/ptr727/PhotoCleaner?include_prereleases&filter=*-g*&label=GitHub%20Pre-Release&logo=github
[release-status-shield]: https://img.shields.io/github/actions/workflow/status/ptr727/PhotoCleaner/publish-release.yml?event=schedule&logo=github&label=Releases%20Build
[release-version-shield]: https://img.shields.io/github/v/release/ptr727/PhotoCleaner?logo=github&label=GitHub%20Release

<!-- Distribution -->

[actions-link]: https://github.com/ptr727/PhotoCleaner/actions
[commits-link]: https://github.com/ptr727/PhotoCleaner/commits/main
[docker-hub-link]: https://hub.docker.com/r/ptr727/photocleaner
[github-link]: https://github.com/ptr727/PhotoCleaner
[issues-link]: https://github.com/ptr727/PhotoCleaner/issues
[releases-link]: https://github.com/ptr727/PhotoCleaner/releases

<!-- Repo -->

[contributing]: ./CONTRIBUTING.md
[guide]: ./GUIDE.md
[history]: ./HISTORY.md
[license]: ./LICENSE
[report-schema]: ./PhotoCleaner/report.schema.json

<!-- External -->

[actionlint-link]: https://github.com/rhysd/actionlint
[awesomeassertions-link]: https://awesomeassertions.org/
[benchmarkdotnet-link]: https://benchmarkdotnet.org/
[cliwrap-link]: https://github.com/Tyrrrz/CliWrap
[codecov-link]: https://about.codecov.io/
[coderabbit-link]: https://www.coderabbit.ai/
[copilot-link]: https://github.com/features/copilot
[coverage-link]: https://app.codecov.io/gh/ptr727/PhotoCleaner/tree/main
[csharpier-link]: https://csharpier.com/
[cspell-link]: https://cspell.org
[dependabot-link]: https://github.com/dependabot
[docker-link]: https://www.docker.com/
[dotnet-outdated-link]: https://github.com/dotnet-outdated/dotnet-outdated
[editorconfig-checker-link]: https://github.com/editorconfig-checker/editorconfig-checker
[exiftool-link]: https://exiftool.org/
[ffmpeg-link]: https://www.ffmpeg.org/
[github-actions-link]: https://github.com/actions
[husky-link]: https://alirezanet.github.io/Husky.Net/
[immich-cli-link]: https://docs.immich.app/features/command-line-interface
[immich-go-link]: https://github.com/simulot/immich-go
[immich-link]: https://immich.app
[markdownlint-link]: https://github.com/DavidAnson/markdownlint-cli2
[mkvtoolnix-link]: https://mkvtoolnix.download/
[mtp-link]: https://learn.microsoft.com/dotnet/core/testing/microsoft-testing-platform-intro
[nbgv-link]: https://github.com/dotnet/Nerdbank.GitVersioning
[njsonschema-link]: https://github.com/RicoSuter/NJsonSchema
[paths-filter-link]: https://github.com/dorny/paths-filter
[qodo-link]: https://www.qodo.ai/
[rclone-link]: https://rclone.org
[serilog-link]: https://serilog.net/
[shellcheck-link]: https://www.shellcheck.net/
[shfmt-link]: https://github.com/mvdan/sh
[sqlite-link]: https://www.sqlite.org/
[system-commandline-link]: https://github.com/dotnet/command-line-api
[uv-link]: https://docs.astral.sh/uv/
[xunit-link]: https://xunit.net/
