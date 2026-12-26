using System.Text.Json;
using NJsonSchema;
using PhotoCleaner;

namespace PhotoCleanerTests;

// Every report read here is checked against the schema that ships with the release.
public sealed class RunReportTests(TempDirectoryFixture fixture)
    : IClassFixture<TempDirectoryFixture>,
        IAsyncLifetime
{
    private static readonly string s_schemaPath = Path.Combine(
        AppContext.BaseDirectory,
        "report.schema.json"
    );

    private readonly string _workDir = TempDirectoryFixture.CreateWorkDir();

    private string Media => Path.Combine(_workDir, "media");
    private string Library => Path.Combine(_workDir, "library");
    private string ReportPath => Path.Combine(_workDir, "reports", "report.json");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync()
    {
        if (!fixture.IsAvailable)
        {
            Assert.Skip(fixture.SkipReason ?? "Required tools not available");
        }
        _ = Directory.CreateDirectory(Media);
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        TempDirectoryFixture.DeleteWorkDir(_workDir);
        return ValueTask.CompletedTask;
    }

    // -- Schema ----------------------------------------------------------------

    [Fact]
    public async Task Schema_EnumLists_EqualTheNamesInTheCode()
    {
        using JsonDocument schema = JsonDocument.Parse(
            await File.ReadAllTextAsync(s_schemaPath, Token)
        );
        JsonElement root = schema.RootElement;
        JsonElement file = root.GetProperty("definitions").GetProperty("file");
        JsonElement properties = file.GetProperty("properties");

        Values(properties.GetProperty("outcome")).Should().Equal(Enum.GetNames<ReportOutcome>());
        Values(properties.GetProperty("reason")).Should().Equal(Enum.GetNames<ReportReason>());
        Values(properties.GetProperty("date_source"))
            .Should()
            .Equal([.. Enum.GetNames<ReportDateSource>(), null]);
        Values(properties.GetProperty("warnings").GetProperty("items"))
            .Should()
            .Equal(Enum.GetNames<ReportWarning>());
        Values(root.GetProperty("properties").GetProperty("schema_version"))
            .Should()
            .Equal(RunReport.SchemaVersion);

        static IEnumerable<string?> Values(JsonElement element) =>
            element.GetProperty("enum").EnumerateArray().Select(value => value.GetString());
    }

    [Theory]
    [InlineData("\"files\": []", "\"files\": [{}]")]
    [InlineData("\"schema_version\": \"1.2\"", "\"schema_version\": \"9.0\"")]
    [InlineData("\"command\": \"import\"", "\"command\": \"import\", \"extra\": 1")]
    public async Task Schema_ChangedReport_IsRefused(string text, string replacement)
    {
        _ = await ImportAsync();
        string json = await File.ReadAllTextAsync(ReportPath, Token);
        json.Should().Contain(text);

        JsonSchema schema = await JsonSchema.FromFileAsync(s_schemaPath, Token);

        schema
            .Validate(json.Replace(text, replacement, StringComparison.Ordinal))
            .Should()
            .NotBeEmpty();
    }

    // -- Import ----------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Import_MixedFolder_ReportsEachFileOnce(bool dryRun)
    {
        string dated = await AddPhotoAsync("dated.jpg", "2021:05:02 10:11:12");
        string copy = Path.Combine(Media, "more", "dated copy.jpg");
        _ = Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
        File.Copy(dated, copy);
        string undated = Add(TempDirectoryFixture.SmallPngFile, "undated.png");
        string byName = Add(TempDirectoryFixture.SmallJpegFile, "IMG_20190304_050607.jpg");
        string byFolder = Add(
            TempDirectoryFixture.SmallJpegFile,
            Path.Combine("2018-07-08", "scan.jpg")
        );
        await AppendAsync(byFolder, "different content");
        await File.WriteAllTextAsync(Path.Combine(Media, "notes.txt"), "notes", Token);
        await File.WriteAllBytesAsync(
            Path.Combine(Media, "broken.jpg"),
            [.. Enumerable.Range(0, 500).Select(i => (byte)(i % 251))],
            Token
        );
        int found = Directory.GetFiles(Media, "*", SearchOption.AllDirectories).Length;
        List<string> options = ["--datepath", "--db", InWork("Import.db"), "--threads", "1"];
        if (dryRun)
        {
            options.Add("--dryrun");
        }

        (int exitCode, JsonElement report) = await ImportAsync([.. options]);

        exitCode.Should().Be(ExitCode.Failed);
        Text(report, "command").Should().Be("import");
        report.GetProperty("options").GetProperty("dryrun").GetBoolean().Should().Be(dryRun);
        string[] sources = [.. Files(report).Select(file => Text(file, "source")!)];
        sources.Should().HaveCount(found);
        sources.Should().OnlyHaveUniqueItems();
        sources.Should().BeInAscendingOrder(StringComparer.Ordinal);

        JsonElement datedFile = Entry(report, "dated.jpg");
        JsonElement copyFile = Entry(report, "more/dated copy.jpg");
        // Which of the two is the copy depends on the order the folder lists them in.
        (JsonElement first, JsonElement second) =
            Text(datedFile, "outcome") == "Imported"
                ? (datedFile, copyFile)
                : (copyFile, datedFile);
        Verdict(first).Should().Be("Imported New");
        Text(first, "date").Should().Be("2021-05-02T10:11:12");
        Text(first, "date_source").Should().Be("Embedded");
        Verdict(second).Should().Be("Skipped CopyByFileHash");
        Text(second, "match")
            .Should()
            .Be(
                Path.Combine(
                    Media,
                    Text(first, "source")!.Replace('/', Path.DirectorySeparatorChar)
                )
            );
        Text(second, "output").Should().BeNull();
        Text(second, "sha1").Should().BeNull();
        Text(second, "sha256").Should().Be(await Sha256Async(copy));

        JsonElement nameFile = Entry(report, "IMG_20190304_050607.jpg");
        Text(nameFile, "date").Should().Be("2019-03-04T05:06:07");
        Text(nameFile, "date_source").Should().Be("FileName");
        Text(nameFile, "sha256").Should().Be(await Sha256Async(byName));
        JsonElement folderFile = Entry(report, "2018-07-08/scan.jpg");
        Text(folderFile, "date").Should().Be("2018-07-08T00:00:00");
        Text(folderFile, "date_source").Should().Be("Folder");

        JsonElement undatedFile = Entry(report, "undated.png");
        Verdict(undatedFile).Should().Be("Imported New");
        Text(undatedFile, "date").Should().BeNull();
        Text(undatedFile, "date_source").Should().BeNull();
        Warnings(undatedFile).Should().Equal("Undated");
        Text(undatedFile, "output")
            .Should()
            .Be(Path.Combine(Library, "0001", "01", "01", "undated.png"));
        Text(undatedFile, "sha1").Should().Be(await Sha1Async(undated));
        Text(undatedFile, "image_hash").Should().NotBeNull();

        Verdict(Entry(report, "notes.txt")).Should().Be("Ignored UnsupportedExtension");
        Text(Entry(report, "notes.txt"), "sha256").Should().NotBeNull();
        Verdict(Entry(report, "broken.jpg")).Should().Be("Invalid ValidationErrors");

        // A dry run cannot know the hash of a file it would still write a date to.
        if (dryRun)
        {
            Text(nameFile, "sha1").Should().BeNull();
            Directory.Exists(Library).Should().BeFalse();
            return;
        }
        foreach (JsonElement file in Files(report).Where(file => Text(file, "output") is not null))
        {
            Text(file, "sha1").Should().Be(await Sha1Async(Text(file, "output")!));
        }
        Text(nameFile, "sha1").Should().NotBe(await Sha1Async(byName));
    }

    [Fact]
    public async Task Import_KnownFiles_ReportsWhatEachOneMatched()
    {
        string known = await AddPhotoAsync("known.jpg", "2021:05:02 10:11:12");
        string importDb = InWork("Import.db");
        string skipDb = InWork("Skip.db");
        string trashDb = InWork("Trash.db");
        string skipped = await AddPhotoAsync("skipped.jpg", "2021:05:03 10:11:12");
        string trashed = await AddPhotoAsync("trashed.jpg", "2021:05:04 10:11:12");
        string other = Add(TempDirectoryFixture.SmallPngFile, "trashed.png");
        await using (Database database = new(skipDb))
        {
            await database.InitializeAsync(Token);
            await database.InsertAsync(
                new("/other/one.jpg", await Sha256Async(skipped), "", 0, 0, false),
                Token
            );
        }
        ExifToolJson? png = await MediaUtilities.GetCatalogExifToolJsonAsync(
            other,
            CancellationToken.None,
            Token
        );
        await using (TrashDatabase database = new(trashDb))
        {
            await database.InitializeAsync(Token);
            await database.InsertHashAsync(await Sha1Async(trashed), cancellationToken: Token);
            await database.InsertHashAsync(
                "constructed",
                imageHash: png!.ImageDataHash,
                cancellationToken: Token
            );
        }
        string[] options = ["--db", importDb, "--skipdb", skipDb, "--trashdb", trashDb];
        _ = await ImportAsync([.. options, "--imagehash"]);
        // The image data is the same, and the date is not.
        _ = await AddPhotoAsync("retagged.jpg", "2022:06:07 08:09:10");

        (int exitCode, JsonElement report) = await ImportAsync([.. options, "--imagehash"]);

        exitCode.Should().Be(ExitCode.Success);
        Verdict(Entry(report, "known.jpg")).Should().Be("Skipped CopyByFileHash");
        Text(Entry(report, "known.jpg"), "match").Should().Be(known);
        Verdict(Entry(report, "retagged.jpg")).Should().Be("Skipped CopyByImageHash");
        Text(Entry(report, "retagged.jpg"), "match").Should().Be(known);
        Verdict(Entry(report, "skipped.jpg")).Should().Be("Skipped CopyInSkipDatabase");
        Text(Entry(report, "skipped.jpg"), "match").Should().Be("/other/one.jpg");
        Verdict(Entry(report, "trashed.jpg")).Should().Be("TrashedInImmich TrashedByFileHash");
        Verdict(Entry(report, "trashed.png")).Should().Be("TrashedInImmich TrashedByImageHash");
    }

    [Fact]
    public async Task Import_SameImageInOneRun_ReportsTheCopyByImageHash()
    {
        _ = await AddPhotoAsync("a.jpg", "2021:05:02 10:11:12");
        _ = await AddPhotoAsync("b.jpg", "2022:06:07 08:09:10");

        (_, JsonElement report) = await ImportAsync("--db", InWork("Import.db"), "--imagehash");

        Files(report)
            .Select(Verdict)
            .Should()
            .BeEquivalentTo("Imported New", "Skipped CopyByImageHash");
    }

    [Fact]
    public async Task Import_LibraryCopyWithoutRow_ReportsTheLibraryFile()
    {
        _ = await AddPhotoAsync("photo.jpg", "2021:05:02 10:11:12");
        (_, JsonElement first) = await ImportAsync();

        (_, JsonElement second) = await ImportAsync("--db", InWork("Import.db"));

        JsonElement entry = Entry(second, "photo.jpg");
        Verdict(entry).Should().Be("Skipped CopyInLibrary");
        Text(entry, "match").Should().Be(Text(Entry(first, "photo.jpg"), "output"));
    }

    [Fact]
    public async Task Import_NameTakenAndDateOption_AreReported()
    {
        _ = Add(TempDirectoryFixture.SmallJpegFile, "photo.jpg");
        (_, JsonElement first) = await ImportAsync("--date", "1995");

        (_, JsonElement second) = await ImportAsync("--date", "1995");

        JsonElement entry = Entry(second, "photo.jpg");
        Text(entry, "date").Should().Be("1995-01-01T00:00:00");
        Text(entry, "date_source").Should().Be("Option");
        Warnings(entry).Should().Equal("NameTaken");
        Text(entry, "output")
            .Should()
            .EndWith("photo_1.jpg")
            .And.NotBe(Text(Entry(first, "photo.jpg"), "output"));
        second.GetProperty("options").GetProperty("date").GetString().Should().Be("1995-01-01");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Import_TypeThatTakesNoTags_ReportsTheSidecar(bool dryRun)
    {
        string source = Add(TempDirectoryFixture.AviFile, "clip.avi");
        string[] options = dryRun ? ["--tags", "trip", "--dryrun"] : ["--tags", "trip"];

        (_, JsonElement report) = await ImportAsync(options);

        JsonElement entry = Entry(report, "clip.avi");
        Verdict(entry).Should().Be("Imported New");
        Warnings(entry).Should().NotContain("MetadataNotWritten");
        string sidecar = Text(entry, "sidecar")!;
        sidecar.Should().Be(Text(entry, "output") + ".xmp");
        File.Exists(sidecar).Should().Be(!dryRun);
        // The AVI itself is not written, so its hash is known in a dry run too.
        Text(entry, "sha1").Should().Be(await Sha1Async(source));
    }

    // ExifTool reads neither of the last two as XMP, but can still write to them.
    [Theory]
    [InlineData("<broken", false, "Imported New", "MetadataNotWritten")]
    [InlineData("<broken", true, "Failed UnwritableType", null)]
    [InlineData("", true, "Imported New", null)]
    [InlineData("<?xml version='1.0'?><a><b/></a>", true, "Imported New", null)]
    public async Task Import_DamagedSidecar_DryRunReportsWhatTheImportDoes(
        string content,
        bool failUnwritable,
        string verdict,
        string? warning
    )
    {
        string source = Add(TempDirectoryFixture.AviFile, "clip.avi");
        await File.WriteAllTextAsync(source + ".xmp", content, Token);
        string[] options = ["--date=1995", "--tags", "trip"];
        if (failUnwritable)
        {
            options = [.. options, "--failunwritable"];
        }

        (int dryExitCode, JsonElement dryReport) = await ImportAsync([.. options, "--dryrun"]);

        JsonElement dry = Entry(dryReport, "clip.avi");
        Verdict(dry).Should().Be(verdict);
        Warnings(dry).Should().Equal(warning is null ? [] : [warning]);
        Directory.GetFiles(Media).Should().BeEquivalentTo([source, source + ".xmp"]);
        (await File.ReadAllTextAsync(source + ".xmp", Token)).Should().Be(content);
        Directory.Exists(Library).Should().BeFalse();

        (int exitCode, JsonElement report) = await ImportAsync(options);

        JsonElement real = Entry(report, "clip.avi");
        dryExitCode.Should().Be(exitCode);
        Verdict(dry).Should().Be(Verdict(real));
        Warnings(dry).Should().Equal(Warnings(real));
        Text(dry, "output").Should().Be(Text(real, "output"));
        Text(dry, "sidecar").Should().Be(Text(real, "sidecar"));
    }

    [Fact]
    public async Task Import_BlockedLibraryFolder_ReportsTheFailedTransfer()
    {
        _ = Add(TempDirectoryFixture.SmallJpegFile, "photo.jpg");
        _ = Directory.CreateDirectory(Library);
        await File.WriteAllTextAsync(Path.Combine(Library, "0001"), "in the way", Token);

        (int exitCode, JsonElement report) = await ImportAsync();

        exitCode.Should().Be(ExitCode.Failed);
        JsonElement entry = Entry(report, "photo.jpg");
        Verdict(entry).Should().Be("Failed TransferFailed");
        Text(entry, "output").Should().BeNull();
    }

    [Fact]
    public async Task Import_UnreadableFile_ReportsAnUnexpectedError()
    {
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess)
        {
            Assert.Skip("Requires a file this user cannot read");
            return;
        }
        string photo = Add(TempDirectoryFixture.SmallJpegFile, "photo.jpg");
        File.SetUnixFileMode(photo, UnixFileMode.None);

        (int exitCode, JsonElement report) = await ImportAsync();

        exitCode.Should().Be(ExitCode.Failed);
        JsonElement entry = Entry(report, "photo.jpg");
        Verdict(entry).Should().Be("Failed UnexpectedError");
        Text(entry, "sha256").Should().BeNull();
    }

    // A moved file can be the only copy, so it stays in the library and the report names it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Import_MetadataWriteFails_ReportsWhereTheFileIs(bool move)
    {
        string photo = Add(TempDirectoryFixture.SmallJpegFile, "photo.jpg");
        CommandLine.Options options = ParseOptions([
            .. ImportArguments,
            "--date",
            "1995",
            .. move ? (string[])["--move"] : [],
        ]);
        RunReport report = new(RunReport.ImportCommand, options);
        ImportTask task = new(options, null, null, null, new(), report)
        {
            ExifToolCommand = TempDirectoryFixture.WriteExifToolStub(
                InWork("stub"),
                "echo 'Error: constructed' >&2\nexit 1\n"
            ),
        };

        _ = await task.ExecuteAsync([photo], options.Path, Token);
        await report.WriteAsync(CancellationToken.None, Token);

        JsonElement entry = Entry(await ReadAsync(), "photo.jpg");
        Verdict(entry).Should().Be("Failed MetadataWriteFailed");
        Text(entry, "date").Should().Be("1995-01-01T00:00:00");
        Text(entry, "output")
            .Should()
            .Be(move ? Path.Combine(Library, "1995", "01", "01", "photo.jpg") : null);
    }

    [Fact]
    public async Task Import_MoveCannotDeleteTheSource_ReportsBothFiles()
    {
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess)
        {
            Assert.Skip("Requires a folder this user cannot delete from");
            return;
        }
        string otherVolume = ImportCopyAndMoveTests.CreateOtherVolumeDir(_workDir);
        try
        {
            string photo = Path.Combine(otherVolume, "photo.jpg");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), photo);
            File.SetUnixFileMode(otherVolume, UnixFileMode.UserRead | UnixFileMode.UserExecute);

            (_, JsonElement report) = await RunAsync(
                "import",
                "--path",
                otherVolume,
                "--outpath",
                Library,
                "--move"
            );

            JsonElement entry = Entry(report, "photo.jpg");
            Verdict(entry).Should().Be("Failed SourceNotDeleted");
            Text(entry, "sha1").Should().Be(await Sha1Async(Text(entry, "output")!));
        }
        finally
        {
            File.SetUnixFileMode(
                otherVolume,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            );
            Directory.Delete(otherVolume, recursive: true);
        }
    }

    // -- Process ---------------------------------------------------------------

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Process_MixedFolder_ReportsEachFileOnce(bool dryRun, bool useDatabase)
    {
        _ = await AddPhotoAsync("keep.jpg", "2021:05:02 10:11:12");
        string upper = await AddPhotoAsync("upper.JPG", "2021:05:03 10:11:12");
        string misnamed = Add(TempDirectoryFixture.SmallJpegFile, "misnamed.png");
        string clip = Add(TempDirectoryFixture.AviFile, Path.Combine("2018-07-08", "clip.avi"));
        string clipHash = await Sha256Async(clip);
        _ = Add(TempDirectoryFixture.ShortVideoFile, "short.mp4");
        // The upper case extension makes the run rename the clip before it deletes it.
        _ = Add(TempDirectoryFixture.ShortVideoFile, "short too.MP4");
        _ = Add(TempDirectoryFixture.LongVideoFile, "long.mp4");
        await File.WriteAllTextAsync(Path.Combine(Media, "notes.txt"), "notes", Token);
        await File.WriteAllBytesAsync(
            Path.Combine(Media, "broken.jpg"),
            [.. Enumerable.Range(0, 500).Select(i => (byte)(i % 251))],
            Token
        );
        int found = Directory.GetFiles(Media, "*", SearchOption.AllDirectories).Length;
        List<string> options = ["--datepath"];
        if (dryRun)
        {
            options.Add("--dryrun");
        }
        if (useDatabase)
        {
            options.AddRange(["--db", InWork("Process.db")]);
        }

        (int exitCode, JsonElement report) = await ProcessAsync([.. options]);

        exitCode.Should().Be(ExitCode.Failed);
        Files(report).Should().HaveCount(found);
        Files(report).Select(file => Text(file, "source")).Should().OnlyHaveUniqueItems();
        Verdict(Entry(report, "keep.jpg")).Should().Be("Unchanged NothingToDo");
        Text(Entry(report, "keep.jpg"), "output").Should().Be(Path.Combine(Media, "keep.jpg"));
        Text(Entry(report, "keep.jpg"), "image_hash").Should().NotBeNull();
        JsonElement upperFile = Entry(report, "upper.JPG");
        Verdict(upperFile).Should().Be("Modified Renamed");
        Text(upperFile, "output").Should().Be(Path.ChangeExtension(upper, ".jpg"));
        JsonElement misnamedFile = Entry(report, "misnamed.png");
        Verdict(misnamedFile).Should().Be("Modified Renamed");
        Text(misnamedFile, "output").Should().Be(Path.ChangeExtension(misnamed, ".jpg"));
        JsonElement clipFile = Entry(report, "2018-07-08/clip.avi");
        Verdict(clipFile).Should().Be("Modified Converted");
        Text(clipFile, "output").Should().Be(Path.ChangeExtension(clip, ".mp4"));
        Text(clipFile, "sha256").Should().Be(clipHash);
        Text(clipFile, "date").Should().Be("2018-07-08T00:00:00");
        Text(clipFile, "date_source").Should().Be("Folder");
        foreach (string source in new[] { "short.mp4", "short too.MP4" })
        {
            Verdict(Entry(report, source)).Should().Be("Deleted ShortClip");
            Text(Entry(report, source), "output").Should().BeNull();
            Text(Entry(report, source), "sha1").Should().BeNull();
        }
        Verdict(Entry(report, "long.mp4")).Should().Be("Unchanged NothingToDo");
        Warnings(Entry(report, "long.mp4")).Should().Equal("Undated");
        Verdict(Entry(report, "notes.txt")).Should().Be("Ignored UnsupportedExtension");
        Verdict(Entry(report, "broken.jpg")).Should().Be("Invalid ValidationErrors");
        if (dryRun)
        {
            File.Exists(clip).Should().BeTrue();
            Text(clipFile, "sha1").Should().BeNull();
            return;
        }
        foreach (JsonElement file in Files(report).Where(file => Text(file, "output") is not null))
        {
            Text(file, "sha1").Should().Be(await Sha1Async(Text(file, "output")!));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Process_LivePhotoVideo_ReportsItsStill(bool useDatabase)
    {
        // The still loses its capital extension first, and the catalog keeps the row of the old name.
        _ = await AddStillAsync("IMG_1.HEIC", "pair");
        string video = Add(TempDirectoryFixture.LiveVideoFile, "IMG_1.mp4");
        await TempDirectoryFixture.TagAsync(video, "-Keys:ContentIdentifier=pair");
        _ = await AddStillAsync("IMG_2.heic", "other");
        _ = Add(TempDirectoryFixture.LiveVideoFile, "IMG_2.mp4");
        string[] options = useDatabase ? ["--db", InWork("Process.db")] : [];

        (_, JsonElement report) = await ProcessAsync(options);

        JsonElement entry = Entry(report, "IMG_1.mp4");
        Verdict(entry).Should().Be("Deleted LivePhotoVideo");
        // A volume that ignores case can answer for either name.
        string? match = Text(entry, "match");
        match.Should().BeEquivalentTo(Path.Combine(Media, "IMG_1.heic"));
        File.Exists(match).Should().BeTrue();
        JsonElement other = Entry(report, "IMG_2.mp4");
        Verdict(other).Should().Be("Unchanged NothingToDo");
        // With a database the video pairs by its identifier alone, and this one has none.
        Warnings(other).Contains("UnconfirmedLivePhoto").Should().Be(!useDatabase);
    }

    [Fact]
    public async Task Process_KnownAndTrashedFiles_AreReported()
    {
        string trashed = await AddPhotoAsync("trashed.jpg", "2021:05:04 10:11:12");
        string byImage = Add(TempDirectoryFixture.SmallPngFile, "trashed.png");
        // An MP4 has image data of its own, so neither trash row matches it.
        _ = Add(TempDirectoryFixture.LongVideoFile, "known.mp4");
        ExifToolJson? png = await MediaUtilities.GetCatalogExifToolJsonAsync(
            byImage,
            CancellationToken.None,
            Token
        );
        string trashDb = InWork("Trash.db");
        await using (TrashDatabase database = new(trashDb))
        {
            await database.InitializeAsync(Token);
            await database.InsertHashAsync(await Sha1Async(trashed), cancellationToken: Token);
            await database.InsertHashAsync(
                "constructed",
                imageHash: png!.ImageDataHash,
                cancellationToken: Token
            );
        }
        string[] options = ["--db", InWork("Process.db"), "--trashdb", trashDb, "--imagehash"];

        (_, JsonElement first) = await ProcessAsync(options);
        (_, JsonElement second) = await ProcessAsync(options);

        Verdict(Entry(first, "trashed.jpg")).Should().Be("Deleted TrashedByFileHash");
        Verdict(Entry(first, "trashed.png")).Should().Be("Deleted TrashedByImageHash");
        Verdict(Entry(first, "known.mp4")).Should().Be("Unchanged NothingToDo");
        JsonElement known = Files(second).Should().ContainSingle().Which;
        Verdict(known).Should().Be("Skipped AlreadyProcessed");
        Text(known, "sha1").Should().Be(Text(Entry(first, "known.mp4"), "sha1"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Process_NamesThatDifferOnlyInCase_KeepTheirSource(bool dryRun)
    {
        Assert.SkipUnless(
            TempDirectoryFixture.IsFileSystemCaseSensitive(Media),
            "Requires a case-sensitive file system"
        );
        _ = await AddPhotoAsync("photo.jpg", "2021:05:02 10:11:12");
        _ = await AddPhotoAsync("photo.JPG", "2021:05:03 10:11:12");
        _ = Add(TempDirectoryFixture.AviFile, "clip.avi");
        _ = Add(TempDirectoryFixture.AviFile, "clip.AVI");
        _ = Add(TempDirectoryFixture.SmallJpegFile, "wrong.png");
        _ = Add(TempDirectoryFixture.SmallJpegFile, "Wrong.png");
        await File.WriteAllTextAsync(Path.Combine(Media, "notes.txt"), "small", Token);
        await File.WriteAllTextAsync(Path.Combine(Media, "Notes.txt"), "capital", Token);
        string notesHash = await Sha256Async(Path.Combine(Media, "Notes.txt"));
        string[] options = ["--threads", "1", "--skipbackup"];

        (_, JsonElement report) = await ProcessAsync(dryRun ? [.. options, "--dryrun"] : options);

        Files(report)
            .Select(file => Text(file, "source"))
            .Should()
            .Equal(
                "Notes.txt",
                "Wrong.png",
                "clip.AVI",
                "clip.avi",
                "notes.txt",
                "photo.JPG",
                "photo.jpg",
                "wrong.png"
            );
        Files(report).Should().OnlyContain(file => Text(file, "outcome") == "Modified");
        Files(report).Should().OnlyContain(file => Warnings(file).Contains("NameTaken"));
        Verdict(Entry(report, "clip.AVI")).Should().Be("Modified Converted");
        Verdict(Entry(report, "notes.txt")).Should().Be("Modified Renamed");
        Text(Entry(report, "Notes.txt"), "sha256").Should().Be(notesHash);
        // Which of two variants gets which number depends on the order the folder lists them in.
        Files(report)
            .Select(file => Path.GetFileName(Text(file, "output")!).ToUpperInvariant())
            .Should()
            .BeEquivalentTo(
                "CLIP_1.MP4",
                "CLIP_2.MP4",
                "NOTES_1.TXT",
                "NOTES_2.TXT",
                "PHOTO_1.JPG",
                "PHOTO_2.JPG",
                "WRONG_1.JPG",
                "WRONG_2.JPG"
            );
        Files(report)
            .Select(file => Path.GetExtension(Text(file, "output")!))
            .Distinct()
            .Should()
            .BeEquivalentTo(".jpg", ".mp4", ".txt");
        if (!dryRun)
        {
            Directory
                .GetFiles(Media)
                .Should()
                .BeEquivalentTo(Files(report).Select(file => Text(file, "output")!));
        }
    }

    // Undo gives the clip back, and the next run makes the same output that its database already marks done.
    [Fact]
    public async Task Process_ConvertedAgainAfterUndo_KeepsTheInferredDate()
    {
        _ = Add(TempDirectoryFixture.AviFile, Path.Combine("2018-07-08", "clip.avi"));
        string[] options = ["--datepath", "--db", InWork("Process.db")];
        (_, JsonElement first) = await ProcessAsync(options);
        (await InvokeAsync(["undo", "--path", Media])).Should().Be(ExitCode.Success);

        (_, JsonElement second) = await ProcessAsync(options);

        foreach (JsonElement report in new[] { first, second })
        {
            JsonElement entry = Entry(report, "2018-07-08/clip.avi");
            Verdict(entry).Should().Be("Modified Converted");
            Text(entry, "date").Should().Be("2018-07-08T00:00:00");
            Text(entry, "date_source").Should().Be("Folder");
            Warnings(entry).Should().BeEmpty();
        }
    }

    [Fact]
    public async Task Process_WarningsOfOneFile_AreReported()
    {
        _ = Add(TempDirectoryFixture.DngV15File, "new.dng");
        _ = Add(TempDirectoryFixture.SmallJpegFile, "taken.png");
        _ = Add(TempDirectoryFixture.SmallJpegFile, "taken.jpg");
        _ = Add(TempDirectoryFixture.LongVideoFile, "IMG_1.mp4");
        _ = await AddStillAsync("IMG_1.heic", "other");

        (_, JsonElement report) = await ProcessAsync();

        Warnings(Entry(report, "new.dng")).Should().Contain("NewDngVersion");
        Warnings(Entry(report, "taken.png")).Should().Contain("NameTaken");
        Text(Entry(report, "taken.png"), "output").Should().Be(Path.Combine(Media, "taken_1.jpg"));
        Warnings(Entry(report, "taken.jpg")).Should().NotContain("NameTaken");
        Warnings(Entry(report, "IMG_1.mp4")).Should().Contain("LongLiveVideo");
    }

    // The passes that end a file without a result of its own come from a stand-in for the process task.
    [Fact]
    public async Task Process_FilesThatEndInTheDispatcher_AreReported()
    {
        CommandLine.Options options = ParseOptions([.. ProcessArguments]);
        RunReport report = new(RunReport.ProcessCommand, options);
        ProcessDispatcher dispatcher = new(
            2,
            (path, trace, _) =>
                Path.GetFileName(path) switch
                {
                    "gone.jpg" => throw new FileNotFoundException("constructed absence"),
                    "error.jpg" => throw new IOException("constructed failure"),
                    _ => Task.FromResult(
                        new ProcessTask.ProcessOutcome(
                            ProcessTask.ProcessResult.Reprocess,
                            ReportReason.Renamed,
                            path
                        )
                    ),
                },
            report
        );
        string error = Add(TempDirectoryFixture.SmallJpegFile, "error.jpg");
        string loop = Add(TempDirectoryFixture.SmallJpegFile, "loop.jpg");
        string gone = Path.Combine(Media, "gone.jpg");

        _ = await dispatcher.ExecuteAsync(
            new[] { error, loop, gone }.Select(path => new KeyValuePair<string, FileTrace>(
                path,
                new(path) { Output = path }
            )),
            Token
        );
        await report.WriteAsync(CancellationToken.None, Token);

        JsonElement document = await ReadAsync();
        Files(document).Should().HaveCount(3);
        Verdict(Entry(document, "error.jpg")).Should().Be("Failed UnexpectedError");
        Text(Entry(document, "error.jpg"), "output").Should().Be(error);
        Verdict(Entry(document, "loop.jpg")).Should().Be("Failed TooManyPasses");
        Verdict(Entry(document, "gone.jpg")).Should().Be("Skipped MissingFile");
        Text(Entry(document, "gone.jpg"), "output").Should().BeNull();
    }

    // -- Report file -----------------------------------------------------------

    [Fact]
    public async Task WriteAsync_Cancelled_KeepsTheEarlierReportAndLeavesNothingElse()
    {
        _ = await ImportAsync();
        string earlier = await File.ReadAllTextAsync(ReportPath, Token);
        RunReport report = new(RunReport.ImportCommand, ParseOptions([.. ImportArguments]));

        Func<Task> act = () =>
            report.WriteAsync(CancellationToken.None, new CancellationToken(canceled: true));

        await act.Should().ThrowAsync<OperationCanceledException>();
        (await File.ReadAllTextAsync(ReportPath, Token)).Should().Be(earlier);
        Directory.GetFiles(Path.GetDirectoryName(ReportPath)!).Should().Equal(ReportPath);
    }

    [Theory]
    [InlineData("import", "a folder")]
    [InlineData("import", "a file as its folder")]
    [InlineData("import", "a trailing slash")]
    [InlineData("process", "a folder")]
    [InlineData("process", "a file as its folder")]
    [InlineData("process", "a trailing slash")]
    public async Task Run_ReportPathCannotBeWritten_StopsBeforeAnyFile(string command, string path)
    {
        string photo = Add(TempDirectoryFixture.SmallJpegFile, "photo.JPG");
        string reports = Path.GetDirectoryName(ReportPath)!;
        string[] arguments = command == "import" ? ImportArguments : ProcessArguments;
        switch (path)
        {
            case "a folder":
                _ = Directory.CreateDirectory(ReportPath);
                break;
            case "a file as its folder":
                await File.WriteAllTextAsync(reports, "a file in place of the folder", Token);
                break;
            default:
                arguments[^1] = reports + Path.DirectorySeparatorChar;
                break;
        }

        int exitCode = await InvokeAsync(arguments);

        exitCode.Should().Be(ExitCode.Error);
        Directory.Exists(Library).Should().BeFalse();
        // A process run would lowercase the extension.
        Directory.GetFiles(Media).Should().Equal(photo);
    }

    // -- Helpers ---------------------------------------------------------------

    private string InWork(string name) => Path.Combine(_workDir, name);

    private string[] ImportArguments =>
        ["import", "--path", Media, "--outpath", Library, "--report", ReportPath];
    private string[] ProcessArguments => ["process", "--path", Media, "--report", ReportPath];

    private static CommandLine.Options ParseOptions(string[] args)
    {
        CommandLine commandLine = new(args);
        commandLine.Result.Errors.Should().BeEmpty();
        return commandLine.CreateOptions(commandLine.Result);
    }

    private static Task<int> InvokeAsync(string[] args)
    {
        CommandLine commandLine = new(args);
        commandLine.Result.Errors.Should().BeEmpty();
        return commandLine.Result.InvokeAsync(cancellationToken: Token);
    }

    private Task<(int ExitCode, JsonElement Report)> ImportAsync(params string[] options) =>
        RunAsync(["import", "--path", Media, "--outpath", Library, .. options]);

    private Task<(int ExitCode, JsonElement Report)> ProcessAsync(params string[] options) =>
        RunAsync(["process", "--path", Media, .. options]);

    private async Task<(int ExitCode, JsonElement Report)> RunAsync(params string[] args)
    {
        int exitCode = await InvokeAsync([.. args, "--report", ReportPath]);
        return (exitCode, await ReadAsync());
    }

    private async Task<JsonElement> ReadAsync()
    {
        string json = await File.ReadAllTextAsync(ReportPath, Token);
        JsonSchema schema = await JsonSchema.FromFileAsync(s_schemaPath, Token);
        schema.Validate(json).Should().BeEmpty();
        using JsonDocument document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static JsonElement[] Files(JsonElement report) =>
        [.. report.GetProperty("files").EnumerateArray()];

    private static JsonElement Entry(JsonElement report, string source) =>
        Files(report).Should().ContainSingle(file => Text(file, "source") == source).Which;

    private static string? Text(JsonElement element, string name) =>
        element.GetProperty(name).GetString();

    private static string Verdict(JsonElement file) =>
        $"{Text(file, "outcome")} {Text(file, "reason")}";

    private static string?[] Warnings(JsonElement file) =>
        [.. file.GetProperty("warnings").EnumerateArray().Select(value => value.GetString())];

    private static async Task<string> Sha256Async(string path) =>
        (await Database.ComputeHashesAsync(path, Token)).sha256;

    private static async Task<string> Sha1Async(string path) =>
        (await Database.ComputeHashesAsync(path, Token)).sha1;

    private string Add(string sourceFile, string name)
    {
        string path = Path.Combine(Media, name);
        _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.Copy(fixture.SourceFile(sourceFile), path);
        return path;
    }

    private async Task<string> AddStillAsync(string name, string contentId)
    {
        string path = Add(TempDirectoryFixture.LongVideoFile, name);
        await TempDirectoryFixture.TagAsync(path, $"-Keys:ContentIdentifier={contentId}");
        await TempDirectoryFixture.SetHeicBrandAsync(path);
        return path;
    }

    private async Task<string> AddPhotoAsync(string name, string date)
    {
        string path = Add(TempDirectoryFixture.SmallJpegFile, name);
        await TempDirectoryFixture.TagAsync(path, $"-EXIF:DateTimeOriginal={date}");
        return path;
    }

    private static Task AppendAsync(string path, string text) =>
        File.AppendAllTextAsync(path, text, Token);
}
