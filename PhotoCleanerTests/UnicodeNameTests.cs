using PhotoCleaner;

namespace PhotoCleanerTests;

// Windows changes a character outside the system code page on a command line, so these names must reach each tool whole.
// The helpers that check a file use such a command line, so they read a copy with a plain name.
public sealed class UnicodeNameTests(TempDirectoryFixture fixture)
    : IClassFixture<TempDirectoryFixture>,
        IAsyncLifetime
{
    private const string Japanese = "\u5199\u771F";
    private const string Cyrillic = "\u0416\u0438\u0437\u043D\u044C";
    private const string Emoji = "\U0001F600";

    // The composed letter is in the code page of an English Windows, where its bytes are still not UTF-8.
    private const string Accented = "\u00E9t\u00E9";

    private readonly string _srcDir = TempDirectoryFixture.CreateWorkDir();
    private readonly string _outDir = TempDirectoryFixture.CreateWorkDir();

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
        TempDirectoryFixture.DeleteWorkDir(_srcDir);
        TempDirectoryFixture.DeleteWorkDir(_outDir);
        return ValueTask.CompletedTask;
    }

    // The older keyword is copied into XMP:Subject, so it goes through the arguments as well.
    [Theory]
    [InlineData(Japanese)]
    [InlineData(Cyrillic)]
    [InlineData(Emoji)]
    [InlineData(Accented)]
    public async Task Import_Photo_KeepsNameAndTags(string text)
    {
        string source = Path.Combine(_srcDir, $"{text} 1.jpg");
        File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), source);
        string? failure = await WriteAsync(source, options =>
            options
                .OverwriteOriginal()
                .SetTag("IPTC:CodedCharacterSet", "UTF8")
                .SetTag("IPTC:Keywords", $"Old {text}")
        );
        failure.Should().BeNull();

        await ImportAsync(source, $"New {text}");

        string copy = Path.Combine(_outDir, "1995-07", $"{text} 1.jpg");
        ExifToolJson? metadata = await ReadAsync(copy);
        metadata!.GetDate().Should().Be(new DateTime(1995, 7, 14));
        metadata.XMPSubject.Should().Equal($"Old {text}", $"New {text}");
    }

    // A line break in one value changes how every value of that write is passed on.
    [Fact]
    public async Task Write_ValueWithLineBreak_KeepsTheOtherValues()
    {
        string[] values = [Japanese, "one\ntwo", "a & b &amp; &#10;"];
        string photo = Path.Combine(_srcDir, $"{Japanese} & &amp;.jpg");
        File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), photo);

        string? failure = await WriteAsync(photo, options =>
            MediaUtilities.AddSubjects(options.OverwriteOriginal(), values)
        );

        failure.Should().BeNull();
        (await ReadAsync(photo))!.XMPSubject.Should().Equal(values);
    }

    [Theory]
    [InlineData("plain", false)]
    [InlineData("plain", true)]
    [InlineData(Accented, false)]
    [InlineData(Japanese, false)]
    public async Task Import_ReadOnlyPhoto_TakesTheTagsAndStaysReadOnly(string name, bool move)
    {
        string source = Path.Combine(_srcDir, $"{name}.jpg");
        File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), source);
        File.SetAttributes(source, File.GetAttributes(source) | FileAttributes.ReadOnly);

        await ImportAsync(source, "New", move);

        string copy = Path.Combine(_outDir, "1995-07", $"{name}.jpg");
        (await ReadAsync(copy))!.XMPSubject.Should().Equal("New");
        File.GetAttributes(copy).Should().HaveFlag(FileAttributes.ReadOnly);

        // Windows deletes no read-only file, so the cleanup needs them writable.
        foreach (string file in new[] { source, copy }.Where(File.Exists))
        {
            File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
        }
    }

    [Theory]
    [InlineData(Japanese)]
    [InlineData(Emoji)]
    public async Task Import_Mkv_KeepsNameAndTags(string text)
    {
        string source = Path.Combine(_srcDir, $"{text}.mkv");
        File.Copy(fixture.SourceFile(TempDirectoryFixture.MkvFile), source);

        await ImportAsync(source, $"New {text}");

        string copy = Path.Combine(_outDir, "1995-07", $"{text}.mkv");
        (await ReadAsync(copy))!.GetDate().Should().Be(new DateTime(1995, 7, 14));
        (await MkvMetadata.ReadKeywordsAsync(copy, CancellationToken.None, Token))
            .Should()
            .Equal($"New {text}");
    }

    // The conversion copies metadata from the source, and then merges the sidecar.
    [Theory]
    [InlineData(Japanese)]
    [InlineData(Emoji)]
    public async Task Process_VideoWithSidecar_KeepsNameAndTags(string text)
    {
        string source = Path.Combine(_srcDir, $"{text}.3gp");
        File.Copy(fixture.SourceFile(TempDirectoryFixture.ThreeGpFile), source);
        (await WriteAsync(source, options => options.OverwriteOriginal().SetTag("Keys:Make", text)))
            .Should()
            .BeNull();
        (
            await WriteAsync(source + Sidecar.Extension, options =>
                options
                    .AddTagValue("XMP:Subject", $"Old {text}")
                    .SetTag("XMP:DateTimeOriginal", "1995:07:14 10:11:12")
            )
        )
            .Should()
            .BeNull();

        await ProcessAsync(source);

        string output = Path.Combine(_srcDir, $"{text}.mp4");
        ExifToolJson? metadata = await ReadAsync(output);
        metadata!.GetDate().Should().Be(new DateTime(1995, 7, 14, 10, 11, 12));
        metadata.XMPSubject.Should().Equal($"Old {text}");
        string plain = Path.Combine(_outDir, "plain.mp4");
        File.Copy(output, plain);
        (await ImportTaskTests.ReadTagAsync(plain, "Keys:Make")).Should().Be(text);
    }

    // This one goes through mkvmerge, where the others use ffmpeg.
    [Fact]
    public async Task Process_CameraStream_KeepsName()
    {
        string plain = Path.Combine(_outDir, "clip.mts");
        await ProcessTaskTests.MakeClipAsync(
            plain,
            [.. ProcessTaskTests.s_lpcmSound, .. ProcessTaskTests.s_cameraStream]
        );
        string source = Path.Combine(_srcDir, $"{Japanese}.mts");
        File.Move(plain, source);

        await ProcessAsync(source);

        File.Exists(Path.Combine(_srcDir, $"{Japanese}.mkv")).Should().BeTrue();
    }

    // Every platform checks the argument file against the real ExifTool here, although only Windows needs it.
    [Theory]
    [InlineData("  two spaces")]
    [InlineData(" one space ")]
    [InlineData("# $dollar @at %d \\n back\\slash \"quoted\" a= b")]
    [InlineData(Japanese + Emoji)]
    [InlineData("two\nlines $5 @home & &amp; \\n")]
    [InlineData(" space\r\nand line")]
    public async Task ArgumentFile_Value_ReachesExifToolWhole(string value)
    {
        string photo = Path.Combine(_srcDir, "photo.jpg");
        File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), photo);

        _ = await ToolRunner.RunCheckedAsync(
            ExifTool
                .Builder.Create("exiftool")
                .Options(options => options.OverwriteOriginal().AddTagValue("XMP:Subject", value))
                .TargetFile(photo)
                .Build(useArgumentFile: true),
            CancellationToken.None,
            Token
        );

        (await ReadAsync(photo))!.XMPSubject.Should().Equal(value);
    }

    private static Task<string?> WriteAsync(string path, Action<ExifTool.Options> options) =>
        MediaUtilities.WriteExifToolAsync(
            "exiftool",
            path,
            options,
            failUnchanged: true,
            CancellationToken.None,
            Token
        );

    private static Task<ExifToolJson?> ReadAsync(string path) =>
        MediaUtilities.GetExifToolJsonAsync(path, CancellationToken.None, Token);

    private async Task ImportAsync(string source, string tags, bool move = false)
    {
        ImportTask task = new(
            ImportTaskTests.CreateOptions(
                _outDir,
                tags: tags,
                date: new DateTime(1995, 7, 14),
                move: move
            ),
            database: null,
            skipDatabase: null,
            trashDatabase: null,
            new()
        );
        (int imported, _, _, _, _, _, int failed, _) = await task.ExecuteAsync(
            [source],
            new DirectoryInfo(_srcDir),
            Token
        );
        (imported, failed).Should().Be((1, 0));
    }

    private async Task ProcessAsync(string source)
    {
        ProcessTask.ProcessOutcome outcome = await ProcessTask.ExecuteAsync(
            ProcessTaskTests.CreateOptions(path: _srcDir),
            new FileInfo(source),
            null,
            null,
            new ProcessRunState(),
            new FileTrace(source) { Output = source },
            CancellationToken.None,
            Token
        );
        outcome.Result.Should().Be(ProcessTask.ProcessResult.Reprocess);
    }
}
