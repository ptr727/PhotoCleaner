using PhotoCleaner;

namespace PhotoCleanerTests;

// A sidecar follows its file through every change that process makes, and undo brings it back.
public sealed class ProcessSidecarTests(TempDirectoryFixture fixture)
    : IClassFixture<TempDirectoryFixture>,
        IAsyncLifetime
{
    private static readonly string[] s_values =
    [
        "-XMP:Subject=Old",
        "-XMP:Subject=New",
        "-XMP:Title=Kept",
        "-XMP:DateTimeOriginal=1995:07:14 10:11:12",
    ];

    private readonly string _dir = TempDirectoryFixture.CreateWorkDir();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync()
    {
        if (!fixture.IsAvailable)
        {
            Assert.Skip(fixture.SkipReason ?? "Required tools not available");
        }
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        TempDirectoryFixture.DeleteWorkDir(_dir);
        return ValueTask.CompletedTask;
    }

    [Theory]
    [InlineData(TempDirectoryFixture.AviFile, "clip.avi", "clip.mp4", false)]
    [InlineData(TempDirectoryFixture.AviFile, "clip.avi", "clip.mp4", true)]
    [InlineData(TempDirectoryFixture.PcmMp4File, "clip.mp4", "clip.mp4", false)]
    [InlineData(TempDirectoryFixture.GifFile, "clip.gif", "clip.png", false)]
    [InlineData(TempDirectoryFixture.AviFile, "100%fun%20d.b.avi", "100%fun%20d.b.mp4", true)]
    public async Task Process_ConvertedFile_TakesTheValuesOfItsSidecar(
        string media,
        string name,
        string outputName,
        bool skipBackup
    )
    {
        string source = await AddAsync(media, name);

        // A longer limit turns the test GIF into a still, and would delete the MP4.
        double limit = name == "clip.gif" ? 60 : MediaUtilities.ShortVideoDuration;
        FileTrace trace = await ProcessAsync(source, skipBackup, shortVideoDuration: limit);

        string output = Path.Combine(_dir, outputName);
        trace.Output.Should().Be(output);
        trace.Sidecar.Should().BeNull();
        trace.Date.Should().Be(new DateTime(1995, 7, 14, 10, 11, 12));
        (await ImportTaskTests.GetShownTagsAsync(output)).Should().Equal("Old", "New");
        (await ImportTaskTests.ReadTagAsync(output, "XMP:Title")).Should().Be("Kept");
        (await ReadDateAsync(output)).Should().Be(new DateTime(1995, 7, 14, 10, 11, 12));
        string[] expected = skipBackup
            ? [outputName]
            : [outputName, $"{name}.bak", $"{name}.bak.out", $"{name}.bak.xmp"];
        Names().Should().BeEquivalentTo(expected);
    }

    // A QuickTime date from before 1970 would read back 66 years late.
    [Theory]
    [InlineData(1965)]
    [InlineData(1890)]
    public async Task Process_SidecarDateBefore1970_KeepsTheDate(int year)
    {
        string source = Path.Combine(_dir, "clip.avi");
        File.Copy(fixture.SourceFile(TempDirectoryFixture.AviFile), source);
        await TempDirectoryFixture.TagAsync(
            source + ".xmp",
            $"-XMP:DateTimeOriginal={year}:07:14 10:11:12"
        );

        _ = await ProcessAsync(source);

        string output = Path.Combine(_dir, "clip.mp4");
        (await ReadDateAsync(output)).Should().Be(new DateTime(year, 7, 14, 10, 11, 12));
        (await ImportTaskTests.ReadTagAsync(output, "XMP:DateTimeOriginal"))
            .Should()
            .Be($"{year}:07:14 10:11:12");
    }

    // An unsupported type has no sidecar, so the XMP file is one of the listed files.
    [Fact]
    public async Task ProcessCommand_CaseVariantsOfAnUnsupportedType_LeaveTheXmpFile()
    {
        Assert.SkipWhen(
            MediaUtilities.PathComparer.Equals("a", "A"),
            "Needs a case sensitive volume"
        );
        foreach (string name in new[] { "raw.CR3", "Raw.CR3", "raw.CR3.xmp" })
        {
            await File.WriteAllTextAsync(Path.Combine(_dir, name), name, Token);
        }

        int exitCode = await ProcessTaskTests.RunCommandAsync(_dir);

        exitCode.Should().Be(ExitCode.Success);
        Names().Should().HaveCount(3).And.Contain("raw.CR3.xmp");
    }

    // Immich reads the first of the tag fields, so an older one from the video would hide the sidecar's.
    [Fact]
    public async Task Process_VideoWithTagsOfItsOwn_ShowsThoseOfTheSidecar()
    {
        string source = await AddAsync(TempDirectoryFixture.PcmMovFile, "clip.mov");
        await TempDirectoryFixture.TagAsync(
            source,
            "-XMP:TagsList=Video",
            "-XMP:HierarchicalSubject=Video",
            "-XMP:Creator=Camera"
        );

        _ = await ProcessAsync(source, shortVideoDuration: 0);

        string output = Path.Combine(_dir, "clip.mp4");
        (await ImportTaskTests.GetShownTagsAsync(output)).Should().Equal("Old", "New");
        (await ImportTaskTests.ReadTagAsync(output, "XMP:Creator")).Should().Be("Camera");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Process_RemuxToMkv_KeepsTheSidecarBesideIt(bool skipBackup)
    {
        string source = Path.Combine(_dir, "clip.mts");
        await ProcessTaskTests.MakeClipAsync(
            source,
            [.. ProcessTaskTests.s_lpcmSound, .. ProcessTaskTests.s_cameraStream]
        );
        await TempDirectoryFixture.TagAsync(source + ".xmp", s_values);
        byte[] sidecar = await File.ReadAllBytesAsync(source + ".xmp", Token);

        FileTrace trace = await ProcessAsync(source, skipBackup);

        string output = Path.Combine(_dir, "clip.mkv");
        trace.Output.Should().Be(output);
        trace.Sidecar.Should().Be(output + ".xmp");
        (await File.ReadAllBytesAsync(output + ".xmp", Token)).Should().Equal(sidecar);
        (await MkvMetadata.ReadKeywordsAsync(output, CancellationToken.None, Token))
            .Should()
            .Equal("Old", "New");
        string[] backups = skipBackup
            ? []
            : ["clip.mts.bak", "clip.mts.bak.out", "clip.mts.bak.xmp"];
        Names().Should().BeEquivalentTo([.. backups, "clip.mkv", "clip.mkv.xmp"]);
    }

    // Another tool can fill a field other than Subject alone.
    [Theory]
    [InlineData("-XMP:TagsList=Trip/Beach", "-XMP:Subject=Beach")]
    [InlineData("-XMP:HierarchicalSubject=Trip|Beach", "-XMP:Subject=Beach")]
    [InlineData("-XMP:Subject=Trip/Beach", "-XMP:Title=Kept")]
    [InlineData("-XMP-pdf:Keywords=Trip/Beach", "-XMP:Title=Kept")]
    public async Task Process_RemuxToMkv_TakesTheTagsImmichWouldShow(string field, string other)
    {
        string source = Path.Combine(_dir, "clip.mts");
        await ProcessTaskTests.MakeClipAsync(
            source,
            [.. ProcessTaskTests.s_lpcmSound, .. ProcessTaskTests.s_cameraStream]
        );
        await TempDirectoryFixture.TagAsync(source + ".xmp", field, other);

        FileTrace trace = await ProcessAsync(source);

        (await MkvMetadata.ReadKeywordsAsync(trace.Output!, CancellationToken.None, Token))
            .Should()
            .Equal("Trip/Beach");
    }

    [Theory]
    [InlineData("clip.avi")]
    [InlineData("clip.mts")]
    public async Task Undo_ConvertedFile_BringsTheSidecarBack(string name)
    {
        string source = Path.Combine(_dir, name);
        if (name == "clip.avi")
        {
            File.Copy(fixture.SourceFile(TempDirectoryFixture.AviFile), source);
        }
        else
        {
            await ProcessTaskTests.MakeClipAsync(
                source,
                [.. ProcessTaskTests.s_lpcmSound, .. ProcessTaskTests.s_cameraStream]
            );
        }
        await TempDirectoryFixture.TagAsync(source + ".xmp", s_values);
        byte[] sidecar = await File.ReadAllBytesAsync(source + ".xmp", Token);
        _ = await ProcessAsync(source);

        Undo(dryRun: true).Should().Be((1, 2, 0));
        Undo().Should().Be((1, 2, 0));

        Names().Should().BeEquivalentTo([name, name + ".xmp"]);
        (await File.ReadAllBytesAsync(source + ".xmp", Token)).Should().Equal(sidecar);
    }

    // The restored original would otherwise take the values of a file that is gone.
    [Fact]
    public async Task Undo_NameHeldByAStraySidecar_TakesAFreeName()
    {
        string source = await AddAsync(TempDirectoryFixture.AviFile, "clip.avi");
        _ = await ProcessAsync(source);
        await File.WriteAllTextAsync(source + ".xmp", "stray", Token);

        Undo().Should().Be((1, 2, 0));

        Names().Should().BeEquivalentTo("clip.avi.xmp", "clip_1.avi", "clip_1.avi.xmp");
        (await File.ReadAllTextAsync(source + ".xmp", Token)).Should().Be("stray");
    }

    [Theory]
    [InlineData("photo.JPG", "photo.jpg")]
    [InlineData("photo.png", "photo.jpg")]
    public async Task Process_RenamedFile_TakesItsSidecarAlong(string name, string outputName)
    {
        string source = await AddAsync(TempDirectoryFixture.SmallJpegFile, name);

        FileTrace planned = await ProcessAsync(source, dryRun: true);
        FileTrace trace = await ProcessAsync(source);

        string output = Path.Combine(_dir, outputName);
        planned.Sidecar.Should().Be(output + ".xmp");
        trace.Sidecar.Should().Be(output + ".xmp");
        Names().Should().BeEquivalentTo([outputName, outputName + ".xmp"]);
    }

    [Theory]
    [InlineData("photo.png", "photo.jpg.xmp", "photo_1.jpg", TempDirectoryFixture.SmallJpegFile)]
    [InlineData("clip.avi", "clip.mp4.xmp", "clip_1.mp4", TempDirectoryFixture.AviFile)]
    public async Task Process_NameHeldByAStraySidecar_TakesAFreeName(
        string name,
        string stray,
        string outputName,
        string media
    )
    {
        string source = Path.Combine(_dir, name);
        File.Copy(fixture.SourceFile(media), source);
        await File.WriteAllTextAsync(Path.Combine(_dir, stray), "stray", Token);

        FileTrace trace = await ProcessAsync(source);

        trace.Output.Should().Be(Path.Combine(_dir, outputName));
        trace.Sidecar.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Process_DeletedClip_TakesItsSidecarAlong(bool skipBackup)
    {
        string source = await AddAsync(TempDirectoryFixture.ShortVideoFile, "clip.mp4");

        FileTrace trace = await ProcessAsync(source, skipBackup);

        trace.Output.Should().BeNull();
        trace.Sidecar.Should().BeNull();
        string[] expected = skipBackup ? [] : ["clip.mp4.bak", "clip.mp4.bak.xmp"];
        Names().Should().BeEquivalentTo(expected);
    }

    [Fact]
    public async Task Process_TrashedFile_TakesItsSidecarAlong()
    {
        string source = await AddAsync(TempDirectoryFixture.SmallJpegFile, "photo.jpg");
        (string _, string sha1) = await Database.ComputeHashesAsync(
            source,
            cancellationToken: Token
        );
        string trashPath = Path.Combine(_dir, "Trash.db");
        await using (Database database = new(Path.Combine(_dir, "Process.db")))
        await using (TrashDatabase trash = new(trashPath))
        {
            await database.InitializeAsync(Token);
            await trash.InitializeAsync(Token);
            await trash.InsertHashAsync(sha1, cancellationToken: Token);

            ProcessTask.ProcessOutcome outcome = await RunAsync(
                source,
                new(source),
                database: database,
                trashDatabase: trash
            );

            outcome.Result.Should().Be(ProcessTask.ProcessResult.Deleted);
        }

        Directory.GetFiles(_dir, "photo*").Should().BeEmpty();
    }

    [Fact]
    public async Task ProcessCommand_CaseVariants_KeepTheirOwnSidecars()
    {
        Assert.SkipWhen(
            MediaUtilities.PathComparer.Equals("a", "A"),
            "Needs a case sensitive volume"
        );
        foreach (string name in new[] { "photo.jpg", "Photo.jpg", "PHOTO.jpg" })
        {
            string path = Path.Combine(_dir, name);
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), path);
            await TempDirectoryFixture.TagAsync(path, $"-XMP:Title={name}");
            await TempDirectoryFixture.TagAsync(path + ".xmp", $"-XMP:Title={name}");
        }

        int exitCode = await ProcessTaskTests.RunCommandAsync(_dir);

        exitCode.Should().Be(ExitCode.Success);
        string[] images = Directory.GetFiles(_dir, "*.jpg");
        images.Should().HaveCount(3);
        images.Should().OnlyHaveUniqueItems(path => path.ToUpperInvariant());
        foreach (string image in images)
        {
            string? title = await ImportTaskTests.ReadTagAsync(image, "XMP:Title");
            (await ImportTaskTests.ReadTagAsync(image + ".xmp", "XMP:Title")).Should().Be(title);
        }
    }

    [Fact]
    public async Task Process_DamagedSidecar_FailsTheConversionAndKeepsBoth()
    {
        string source = Path.Combine(_dir, "clip.avi");
        File.Copy(fixture.SourceFile(TempDirectoryFixture.AviFile), source);
        await File.WriteAllTextAsync(source + ".xmp", "not XMP", Token);

        ProcessTask.ProcessOutcome outcome = await RunAsync(source, new(source));

        outcome.Result.Should().Be(ProcessTask.ProcessResult.Failure);
        outcome.Reason.Should().Be(ReportReason.MetadataWriteFailed);
        Names().Should().BeEquivalentTo("clip.avi", "clip.avi.xmp");
    }

    // The sidecar moves first, so a failed move of the file has to bring it back.
    [Fact]
    public async Task MoveWithFile_FileThatCannotMove_LeavesTheSidecarWhereItWas()
    {
        string source = await AddAsync(TempDirectoryFixture.SmallJpegFile, "a.jpg");
        string target = Path.Combine(_dir, "b.jpg");
        await File.WriteAllTextAsync(target, "another file", Token);

        Action move = () => Sidecar.MoveWithFile(source, target);

        move.Should().Throw<IOException>();
        Names().Should().BeEquivalentTo("a.jpg", "a.jpg.xmp", "b.jpg");
    }

    [Fact]
    public async Task Enumerate_SidecarOfABackup_IsNotListed()
    {
        _ = await AddAsync(TempDirectoryFixture.SmallJpegFile, "a.jpg.bak");

        FileEnumerator
            .Enumerate(new(_dir), 1, Token)
            .files.Select(Path.GetFileName)
            .Should()
            .Equal("a.jpg.bak");
    }

    // Only .xmp and .XMP are looked up, so any other spelling must not vanish from the list.
    [Theory]
    [InlineData(".XMP", false)]
    [InlineData(".Xmp", true)]
    public async Task Enumerate_SidecarSpelling_IsListedWhenNoLookupFindsIt(
        string extension,
        bool isListed
    )
    {
        Assert.SkipWhen(
            MediaUtilities.PathComparer.Equals("a", "A"),
            "Needs a case sensitive volume"
        );
        File.Copy(
            fixture.SourceFile(TempDirectoryFixture.SmallJpegFile),
            Path.Combine(_dir, "a.jpg")
        );
        await File.WriteAllTextAsync(Path.Combine(_dir, "a.jpg" + extension), "xmp", Token);

        FileEnumerator.Enumerate(new(_dir), 1, Token).files.Should().HaveCount(isListed ? 2 : 1);
    }

    private async Task<string> AddAsync(string media, string name)
    {
        string path = Path.Combine(_dir, name);
        File.Copy(fixture.SourceFile(media), path);
        await TempDirectoryFixture.TagAsync(path + ".xmp", s_values);
        return path;
    }

    private string?[] Names() => [.. Directory.GetFiles(_dir).Select(Path.GetFileName)];

    private static async Task<DateTime?> ReadDateAsync(string path) =>
        (await MediaUtilities.GetExifToolJsonAsync(path, CancellationToken.None, Token))?.GetDate();

    private Task<ProcessTask.ProcessOutcome> RunAsync(
        string path,
        FileTrace trace,
        bool skipBackup = false,
        bool dryRun = false,
        double shortVideoDuration = MediaUtilities.ShortVideoDuration,
        Database? database = null,
        TrashDatabase? trashDatabase = null
    ) =>
        ProcessTask.ExecuteAsync(
            ProcessTaskTests.CreateOptions(
                dryRun: dryRun,
                skipBackup: skipBackup,
                shortVideoDuration: shortVideoDuration,
                path: _dir
            ),
            new FileInfo(path),
            database,
            trashDatabase,
            new ProcessRunState(),
            trace,
            CancellationToken.None,
            Token
        );

    // Runs a single pass, as the later ones would cull or convert the short test clips again.
    private async Task<FileTrace> ProcessAsync(
        string path,
        bool skipBackup = false,
        bool dryRun = false,
        double shortVideoDuration = MediaUtilities.ShortVideoDuration
    )
    {
        FileTrace trace = new(path) { Output = path };
        _ = await RunAsync(path, trace, skipBackup, dryRun, shortVideoDuration);
        return trace;
    }

    private (int Restored, int Deleted, int Failed) Undo(bool dryRun = false) =>
        new UndoTask(ProcessTaskTests.CreateOptions(dryRun: dryRun, path: _dir)).Execute(
            FileEnumerator.Enumerate(new(_dir), 1, Token).files,
            Token
        );
}
