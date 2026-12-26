# PhotoCleaner

Utility to prepare photos and videos for import into photo managers.

## Release History

**Version: 1.1**:

- Added `verify` command to detect possibly corrupt media:
  - Media can pass the entire pipeline undetected and still be [corrupt](https://github.com/ptr727/PhotoCleaner/issues/25), which shows up later as images Immich fails to create thumbnails for.
  - Runs the Immich decoder inside the Immich docker image to confirm that the file is usable, which makes that decoder the only judge of a file's health.
  - Carries no container parser of its own, deliberately, because such a parser condemns whatever it fails to understand, and an unfamiliar but valid format looks the same as a damaged one from the inside. Docker is therefore required.
  - Works with Immich 3.4.2 or later, 4.x included. Before, it stopped at its preflight on Immich 4.0.
  - `--immichtag` names the Immich image tag to verify with, so it can match the version your server runs. The default is the latest release.
  - A file that does not pass under `--reprocess` loses its verified state in `--db`. Before, the next run skipped it as already verified.
- The ExifTool metadata read now always passes `-validate`:
  - Files ExifTool reports errors on are marked invalid by `process` and skipped by `import`.
  - Validation warnings are logged at debug level only, because many healthy files do produce warnings.
- `import --datepath` reads more names, and reads them more strictly:
  - The time in an `_iOS` file name is written as UTC, with its offset.
  - A time after a hyphen, after a space, or with no separator is kept, where the photo was dated midnight before.
  - The first plausible date in the name wins, whichever form it takes.
  - A date has to stand alone in the name, so part of a longer number is not a date.
  - The nearest directory that holds a full date gives the date, where the outermost one did before. A year directory counts only when no directory holds a full date.
  - Only the directories below `--path` are read. Before, a date in `--path` itself or in a directory above it could date the file.
- `process` and `import` lowercase media extensions, and keep the case of the rest of a name:
  - `process` renames the file, so `IMG_0001.JPG` becomes `IMG_0001.jpg`. Before, only a mixed-case extension was lowercased.
  - An unchanged file that `--db` records as processed keeps its name until `--reprocess`.
  - `import` lowercases the extension of the library name. It never renames the source, and it does not rename existing library files.
  - Both treat a name as taken when a file holds it in any case. So a converted `clip.mts` becomes `clip_1.mp4` beside a `clip.MP4`.
- `import --report` and `process --report` write a JSON report with one entry for each file, for use in scripts:
  - The report follows a published schema, `report.schema.json`, which ships with each release.
  - It names the outcome of each file, the reason, the matched file, the output with its hashes, and the date.
  - The debug log now holds the same result for each file, and a skip message names the file it matched.
- `import --date` sets one creation date on every file, for photos of old prints. It replaces any date a file has.
  - The tags a photo has stay visible in Immich when the photo stores an IPTC digest. Before, clearing its IPTC date could hide them.
- A date before 1970 stays right in an MP4, MOV, or 3GP file. Before, `import --datepath` and `process` wrote one that read 66 years late.
- `import --tags` and `import --tagpath` write tags where Immich shows them:
  - A file with `TagsList` or `HierarchicalSubject` gets the new tags there too. Before, Immich showed only the old ones.
  - A file with its tags only in `IPTC:Keywords`, or in the `Keywords` of a video, keeps them in Immich. Before, it showed only the new ones.
  - A file with `IPTC:Keywords` gets the new tags there too, for apps that read IPTC alone.
  - A tag given twice is written once.
- `import` writes a date or tags that a type cannot hold into an XMP sidecar, such as `clip.avi.xmp`:
  - Before, an AVI, WMV, or MTS file was imported without them, with a warning.
  - A sidecar beside a source file is carried along, and its date and tags count as those of the file.
  - A second sidecar in another case, such as `clip.avi.XMP`, is left in place with a warning.
  - `--failunwritable` now fails a file only when its sidecar cannot be written either.
  - `--dryrun` reports a file whose damaged sidecar cannot take the date or tags, as the real import does.
  - `process` merges the sidecar into the MP4 or PNG it converts the file to. A converted MKV keeps it beside it.
  - `process` renames, backs up, and deletes a sidecar with its file, and `undo` brings it back.
  - The report names the sidecar in a new `sidecar` field, and its schema version is now 1.1.
- `import` writes dates and tags into MKV files, where it imported them without either before:
  - It now needs MKVToolNix for such a write, and `--failunwritable` accepts an MKV.
  - A `DATE_DIGITIZED` tag now dates an MKV that has no other date.
  - A year alone in an MKV date tag, or in an EXIF, IPTC, or AVI one, no longer fails the read of the file.
  - Reading them back needs a newer ExifTool than 12.76. 13.25 is the oldest version checked that does.
- `process` chooses the container of a remuxed video from its codecs:
  - Camera MTS and M2TS videos are converted, where they were kept before.
  - MP4 is used when it can hold every stream. Otherwise a transport stream becomes MKV, and an MKV stays as it is.
  - The MP4 remux keeps every video, audio, and subtitle stream. Before, it kept one of each type, so an MKV lost its other audio tracks and its SRT subtitles.
  - A remux whose output has fewer streams fails, and the source stays.
  - A converted MKV gets the creation date and the camera make and model, and no other tag of its source.
  - A converted MP4 from a transport stream now gets the camera make and model too.
  - The keywords of an MKV become `XMP:Subject` tags in its MP4.
  - An MTS or M2TS clip at or under `--duration` is now deleted too, once it is converted. A `.bak` file keeps it unless `--skipbackup` is set.
- On Windows, `import`, `process`, and `index` handle a file name with characters outside the system code page, such as Japanese letters or an emoji:
  - Before, ExifTool did not find the file. `import` and `process` failed it, and `index` stored it without its metadata.
  - Tags with such characters are now written right too, accented letters included.
  - A read-only photo takes a date and tags, whatever its name, and its copy stays read-only.
- `process` copies the metadata to a converted file whose name holds a percent sign, such as `Trip%20day.avi`. Before, it silently copied none.
- A conversion that re-encodes keeps every video, audio, and subtitle stream. Before, it kept one of each type:
  - PCM audio in any stream of a MOV or MP4 starts its conversion. The PCM streams become AAC, and so does audio that MP4 cannot hold.
  - Subtitles become `mov_text`. A file with a bitmap subtitle fails, and the source stays.
  - A re-encode leaves out a cover picture. The metadata copy puts the one of a 3GP back.
  - An output with fewer streams fails the file.
- A camera date with a daylight saving flag is now read.
- `process --datepath` gives a converted video the date in its name or folder when the source holds none, where the output was left undated before.
- A date held only in `XMP:DateTimeOriginal`, `XMP:DateCreated`, or the IPTC date counts as an embedded date. A day with no time counts too, and reads as midnight.
- An XMP date that holds a year alone no longer fails the import.
- A file whose only tag is `true` or `false` no longer fails the import. The same goes for a Live Photo identifier that is only a number, `true`, or `false`.
- A converted video keeps the right moment and the local time when its source date has a time zone offset.
- Ctrl+C and SIGTERM stop a run cleanly, and closing the terminal now runs the same cleanup:
  - Each running tool is asked to stop once, and is killed if it has not ended after five seconds. Before, a tool could get the signal twice, or keep running after PhotoCleaner ended.
  - The processes a tool started end with it, also when PhotoCleaner crashes on a busy computer.
  - A stopped `verify` removes its Immich container.
  - When something else kills a tool that is working on a file, the run goes on, and logs a warning or fails that file.
  - `import` gives a copied file its library name only once it is whole and has its date and tags. Before, a kill could leave a truncated file, or one without them, under that name.
  - `import --db` no longer adds a photo twice when a kill left its copy out of the database. The next run adds the missing row and skips the source. A photo that needs a date or tags written is still added twice.
  - `import --move` between two volumes does the same for a whole file, and then deletes the source. When the source cannot be deleted, both files stay, the file is counted as failed, and the log names the source. The date and the tags still follow the move.
  - `process` gives a converted file its name only once its metadata is written. Before, a kill could leave one without a date, which the next run accepted.
  - A long copy in `import` no longer holds up a stop. The run stops waiting for it after five seconds, or at the second Ctrl+C, and the source stays.
  - The log names a file that a killed `exiftool` left and that blocks later writes, and says what to do with it. PhotoCleaner never deletes that file.
  - An error before the log is set up is printed. Before, the run exited `1` with no message.
- `process` handles the files that share a name one after another, stills before `.mov` and `.mp4`:
  - Without `--db`, a Live Photo video is deleted in the first run even when its still has the wrong extension. Before, that depended on the order the files were found in.
  - Two files converted or renamed at the same time no longer pick the same `_N` name, where one of them failed before.
  - A file that keeps changing is reported as failed after 10 passes. Before, nothing stopped such a loop.
- Two runs that write to one folder at the same time no longer take the same name:
  - `import`, `process`, and `undo` claim a name with an empty file just before the finished file replaces it. When another program took the name first, the file gets the next free `_N` name. Before, it failed, or on Linux and macOS it could replace the other file.
  - A kill in that moment can leave the empty file. Later runs keep it, and a warning names it. Delete it if it is still empty once no other run is active.
  - `process` no longer deletes a `.temp` file it finds beside a video, since another run could still be writing it. A warning names the file. Before, two runs on one folder could mix up their conversions, and with `--skipbackup` that could destroy a video.
- Moved to .NET 11. The released executables now need the .NET 11 runtime, and the Docker image already holds it.
- **Breaking**:
  - A native run needs MKVToolNix 82 or newer, the oldest version tested.
  - Commands now exit `2` when they complete with per-file failures, where `process` previously exited `0`. `0` still means success and `1` still means the command could not run.
  - `trash` exits `2` when pagination stops early and the trash database ends up short of the server, where it previously reported success.

**Version: 1.0**:

- First published release, carrying the multi-arch Docker image and the GitHub release with the Linux and Windows executables attached.
