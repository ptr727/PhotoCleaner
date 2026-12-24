using System.Xml.Linq;
using CliWrap;
using CliWrap.Buffered;
using PhotoCleaner;

namespace PhotoCleanerTests;

// ExifTool cannot write MKV, so these check what import writes into one through MKVToolNix.
public sealed class ImportMkvTests(TempDirectoryFixture fixture)
    : IClassFixture<TempDirectoryFixture>,
        IAsyncLifetime
{
    private const string SegmentDate = "2003:04:05 06:07:08Z";

    private readonly string _srcDir = TempDirectoryFixture.CreateWorkDir();
    private readonly string _outDir = TempDirectoryFixture.CreateWorkDir();
    private readonly string _toolDir = TempDirectoryFixture.CreateWorkDir();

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
        TempDirectoryFixture.DeleteWorkDir(_toolDir);
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task ExecuteAsync_DateAndTags_MergesThemWithTheTagsOfTheFile()
    {
        string source = await MakeMkvAsync("clip.mkv", segmentDate: true);
        await SetTagsAsync(
            source,
            "global",
            ("ARTIST", "Someone"),
            ("KEYWORDS", "old,trip"),
            ("DATE_DIGITIZED", "2001-02-03 04:05:06"),
            ("DATE_CREATED", "2002-02-03 04:05:06")
        );
        await SetTagsAsync(
            source,
            "track:v1",
            ("COMMENT", "On the track"),
            ("DATE_RECORDED", "2000-01-01 00:00:00")
        );

        (int imported, int failed) = await ImportAsync(
            source,
            ImportTaskTests.CreateOptions(
                _outDir,
                tags: "trip,beach",
                date: new DateTime(1995, 7, 14)
            )
        );

        (imported, failed).Should().Be((1, 0));
        string copy = Path.Combine(_outDir, "1995-07", "clip.mkv");
        (await ReadTagAsync(copy, "Matroska:DateTimeOriginal")).Should().Be("1995:07:14 00:00:00");
        (await ReadTagAsync(copy, "Matroska:CreateDate")).Should().BeEmpty();
        (await ReadTagAsync(copy, "Matroska:DateCreated")).Should().BeEmpty();
        (await ReadTagAsync(copy, "Matroska:Artist")).Should().Be("Someone");
        (await ReadTagAsync(copy, "Matroska:Keywords")).Should().Be("old, trip, beach");

        List<(bool Track, string Name, string Value)> tags = await ReadTagsAsync(copy);
        tags.Where(tag => tag.Name == "KEYWORDS")
            .Should()
            .Equal((false, "KEYWORDS", "old,trip,beach"));
        tags.Should().Contain((true, "COMMENT", "On the track"));
        tags.Where(tag => tag.Name == "DATE_RECORDED")
            .Should()
            .Equal((false, "DATE_RECORDED", "1995-07-14 00:00:00"));
    }

    [Fact]
    public async Task ExecuteAsync_TagsAlone_KeepsTheSegmentDate()
    {
        string source = await MakeMkvAsync("clip.mkv", segmentDate: true);

        (int imported, int failed) = await ImportAsync(
            source,
            ImportTaskTests.CreateOptions(_outDir, tags: "trip")
        );

        (imported, failed).Should().Be((1, 0));
        string copy = Path.Combine(_outDir, "2003-04", "clip.mkv");
        (await ReadTagAsync(copy, "Matroska:DateTimeOriginal")).Should().Be(SegmentDate);
        (await ReadTagAsync(copy, "Matroska:Keywords")).Should().Be("trip");
    }

    [Fact]
    public async Task ExecuteAsync_MkvWithNoTags_TakesTheDateAndTags()
    {
        string source = await MakeMkvAsync("clip.mkv");
        await RunAsync("mkvpropedit", source, "--tags", "all:");
        (await ReadTagsAsync(source)).Should().BeEmpty();

        (int imported, int failed) = await ImportAsync(
            source,
            ImportTaskTests.CreateOptions(_outDir, tags: "trip", date: new DateTime(1995, 7, 14))
        );

        (imported, failed).Should().Be((1, 0));
        string copy = Path.Combine(_outDir, "1995-07", "clip.mkv");
        (await ReadTagAsync(copy, "Matroska:DateTimeOriginal")).Should().Be("1995:07:14 00:00:00");
        (await ReadTagAsync(copy, "Matroska:Keywords")).Should().Be("trip");
    }

    [Theory]
    [InlineData(false, "2024:08:07 10:11:12")]
    [InlineData(true, SegmentDate)]
    public async Task ExecuteAsync_DatePath_DatesOnlyAnMkvWithoutADate(
        bool segmentDate,
        string expected
    )
    {
        string source = await MakeMkvAsync("20240807_101112.mkv", segmentDate);

        (int imported, int failed) = await ImportAsync(
            source,
            ImportTaskTests.CreateOptions(_outDir, datePath: true)
        );

        (imported, failed).Should().Be((1, 0));
        string copy = Directory
            .GetFiles(_outDir, "*.mkv", SearchOption.AllDirectories)
            .Should()
            .ContainSingle()
            .Which;
        (await ReadTagAsync(copy, "Matroska:DateTimeOriginal")).Should().Be(expected);
    }

    // An ExifTool that misses the tag lets import infer a date for a file that holds one.
    [Theory]
    [InlineData("2001-02-03 04:05:06+02:00", "2001-02-03 04:05:06+02:00")]
    [InlineData("2019-05-06", "2019-05-06")]
    [InlineData("2019-05", "2024-08-07 10:11:12")]
    public async Task WriteAsync_DateThatDoesNotReplace_KeepsADateThatParses(
        string recorded,
        string expected
    )
    {
        string source = await MakeMkvAsync("clip.mkv");
        await SetTagsAsync(source, "global", ("DATE_RECORDED", recorded));

        await MkvMetadata.WriteAsync(
            source,
            "2024:08:07 10:11:12",
            [],
            null,
            null,
            false,
            CancellationToken.None,
            TestContext.Current.CancellationToken
        );

        (await ReadTagsAsync(source))
            .Where(tag => tag.Name == "DATE_RECORDED")
            .Should()
            .Equal((false, "DATE_RECORDED", expected));
    }

    [Fact]
    public async Task ExecuteAsync_TagPath_WritesTheFolderNamesAsKeywords()
    {
        string folder = Path.Combine(_srcDir, "2024", "Beach");
        _ = Directory.CreateDirectory(folder);
        string source = await MakeMkvAsync(Path.Combine("2024", "Beach", "clip.mkv"));

        (int imported, int failed) = await ImportAsync(
            source,
            ImportTaskTests.CreateOptions(_outDir, tagPath: true)
        );

        (imported, failed).Should().Be((1, 0));
        string copy = Path.Combine(_outDir, "0001-01", "clip.mkv");
        (await ReadTagAsync(copy, "Matroska:Keywords")).Should().Be("2024, Beach");
    }

    [Fact]
    public async Task ExecuteAsync_Move_WritesTheMovedFile()
    {
        string source = await MakeMkvAsync("clip.mkv");

        (int imported, int failed) = await ImportAsync(
            source,
            ImportTaskTests.CreateOptions(_outDir, move: true, date: new DateTime(1995, 7, 14))
        );

        (imported, failed).Should().Be((1, 0));
        File.Exists(source).Should().BeFalse();
        string moved = Directory
            .GetFiles(_outDir, "*", SearchOption.AllDirectories)
            .Should()
            .ContainSingle()
            .Which;
        moved.Should().Be(Path.Combine(_outDir, "1995-07", "clip.mkv"));
        (await ReadTagAsync(moved, "Matroska:DateTimeOriginal")).Should().Be("1995:07:14 00:00:00");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_FailedWrite_KeepsOnlyAMovedFile(bool move)
    {
        string source = await MakeUnwritableMkvAsync();
        byte[] before = await File.ReadAllBytesAsync(source, TestContext.Current.CancellationToken);

        (int imported, int failed) = await ImportAsync(
            source,
            ImportTaskTests.CreateOptions(_outDir, move: move, date: new DateTime(1995, 7, 14))
        );

        (imported, failed).Should().Be((0, 1));
        File.Exists(source).Should().Be(!move);
        string[] files = Directory.GetFiles(_outDir, "*", SearchOption.AllDirectories);
        if (!move)
        {
            files.Should().BeEmpty();
            return;
        }
        files.Should().Equal(Path.Combine(_outDir, "1995-07", "clip.mkv"));
        (await File.ReadAllBytesAsync(files[0], TestContext.Current.CancellationToken))
            .Should()
            .Equal(before);
    }

    [Theory]
    [InlineData(TempDirectoryFixture.MkvFile, 1)]
    [InlineData(TempDirectoryFixture.AviFile, 0)]
    public async Task ExecuteAsync_FailUnwritable_AcceptsAnMkv(string name, int expected)
    {
        string source = Path.Combine(_srcDir, name);
        File.Copy(fixture.SourceFile(name), source);

        (int imported, int failed) = await ImportAsync(
            source,
            ImportTaskTests.CreateOptions(
                _outDir,
                tags: "trip",
                date: new DateTime(1995, 7, 14),
                failUnwritable: true
            )
        );

        (imported, failed).Should().Be((expected, 1 - expected));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_ReadOnlySource_TakesTheTagsAndStaysReadOnly(bool move)
    {
        string source = await MakeMkvAsync("clip.mkv", segmentDate: true);
        File.SetAttributes(source, File.GetAttributes(source) | FileAttributes.ReadOnly);

        (int imported, int failed) = await ImportAsync(
            source,
            ImportTaskTests.CreateOptions(_outDir, tags: "trip", move: move)
        );

        (imported, failed).Should().Be((1, 0));
        string copy = Path.Combine(_outDir, "2003-04", "clip.mkv");
        (await ReadTagAsync(copy, "Matroska:Keywords")).Should().Be("trip");
        File.GetAttributes(copy).Should().HaveFlag(FileAttributes.ReadOnly);

        // Windows deletes no read-only file, so the cleanup needs them writable.
        foreach (string file in new[] { source, copy }.Where(File.Exists))
        {
            File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
        }
    }

    [Fact]
    public async Task ExecuteAsync_DryRun_WritesNothing()
    {
        string source = await MakeMkvAsync("clip.mkv");
        byte[] before = await File.ReadAllBytesAsync(source, TestContext.Current.CancellationToken);

        (int imported, int failed) = await ImportAsync(
            source,
            ImportTaskTests.CreateOptions(
                _outDir,
                dryRun: true,
                move: true,
                tags: "trip",
                date: new DateTime(1995, 7, 14)
            )
        );

        (imported, failed).Should().Be((1, 0));
        Directory.GetFiles(_outDir, "*", SearchOption.AllDirectories).Should().BeEmpty();
        (await File.ReadAllBytesAsync(source, TestContext.Current.CancellationToken))
            .Should()
            .Equal(before);
    }

    [Fact]
    public async Task ExecuteAsync_DatePathOnADigitizedDate_KeepsItAndFilesByIt()
    {
        Directory.CreateDirectory(Path.Combine(_srcDir, "2024-08-07"));
        string source = await MakeMkvAsync(Path.Combine("2024-08-07", "clip.mkv"));
        await SetTagsAsync(source, "global", ("DATE_DIGITIZED", "2001-02-03 04:05:06"));

        (int imported, int failed) = await ImportAsync(
            source,
            ImportTaskTests.CreateOptions(_outDir, datePath: true)
        );

        (imported, failed).Should().Be((1, 0));
        string copy = Path.Combine(_outDir, "2001-02", "clip.mkv");
        (await ReadTagsAsync(copy)).Should().NotContain(tag => tag.Name == "DATE_RECORDED");
    }

    [Theory]
    [InlineData("DATE_DIGITIZED")]
    [InlineData("DATE_RECORDED")]
    public async Task ExecuteAsync_DateThatIsAYearAlone_ImportsAsUndated(string tag)
    {
        string source = await MakeMkvAsync("clip.mkv");
        await SetTagsAsync(source, "global", (tag, "2020"));

        (int imported, int failed) = await ImportAsync(
            source,
            ImportTaskTests.CreateOptions(_outDir)
        );

        (imported, failed).Should().Be((1, 0));
        File.Exists(Path.Combine(_outDir, "0001-01", "clip.mkv")).Should().BeTrue();
    }

    [Fact]
    public async Task ExecuteAsync_MatroskaNamedMp4_WritesItAsAnMkv()
    {
        string source = Path.Combine(_srcDir, "clip.mp4");
        File.Copy(fixture.SourceFile(TempDirectoryFixture.MkvFile), source);

        (int imported, int failed) = await ImportAsync(
            source,
            ImportTaskTests.CreateOptions(_outDir, tags: "trip", date: new DateTime(1995, 7, 14))
        );

        (imported, failed).Should().Be((1, 0));
        string copy = Path.Combine(_outDir, "1995-07", "clip.mp4");
        (await ReadTagAsync(copy, "File:FileType")).Should().Be("MKV");
        (await ReadTagAsync(copy, "Matroska:DateTimeOriginal")).Should().Be("1995:07:14 00:00:00");
        (await ReadTagAsync(copy, "Matroska:Keywords")).Should().Be("trip");
    }

    private async Task<(int Imported, int Failed)> ImportAsync(
        string source,
        CommandLine.Options options
    )
    {
        ImportTask task = new(
            options,
            database: null,
            skipDatabase: null,
            trashDatabase: null,
            new()
        );
        (int imported, _, _, _, _, _, int failed, _) = await task.ExecuteAsync(
            [source],
            new DirectoryInfo(_srcDir),
            TestContext.Current.CancellationToken
        );
        return (imported, failed);
    }

    private async Task<string> MakeMkvAsync(string name, bool segmentDate = false)
    {
        string path = Path.Combine(_srcDir, name);
        await RunAsync(
            "mkvmerge",
            "--quiet",
            "--no-date",
            "--output",
            path,
            fixture.SourceFile(TempDirectoryFixture.MkvFile)
        );
        if (segmentDate)
        {
            await RunAsync(
                "mkvpropedit",
                path,
                "--edit",
                "info",
                "--set",
                "date=2003-04-05T06:07:08Z"
            );
        }
        return path;
    }

    // A header with no segment reads as MKV to ExifTool, and MKVToolNix cannot open it.
    private async Task<string> MakeUnwritableMkvAsync()
    {
        byte[] whole = await File.ReadAllBytesAsync(
            fixture.SourceFile(TempDirectoryFixture.MkvFile),
            TestContext.Current.CancellationToken
        );
        int segment = whole.AsSpan().IndexOf<byte>([0x18, 0x53, 0x80, 0x67]);
        string path = Path.Combine(_srcDir, "clip.mkv");
        await File.WriteAllBytesAsync(
            path,
            whole[..segment],
            TestContext.Current.CancellationToken
        );
        return path;
    }

    private async Task SetTagsAsync(
        string path,
        string selector,
        params (string Name, string Value)[] values
    )
    {
        string xml = Path.Combine(_toolDir, "set.xml");
        new XDocument(
            new XElement(
                "Tags",
                new XElement(
                    "Tag",
                    values.Select(value => new XElement(
                        "Simple",
                        new XElement("Name", value.Name),
                        new XElement("String", value.Value)
                    ))
                )
            )
        ).Save(xml);
        await RunAsync("mkvpropedit", path, "--tags", $"{selector}:{xml}");
    }

    private async Task<List<(bool Track, string Name, string Value)>> ReadTagsAsync(string path)
    {
        string xml = Path.Combine(_toolDir, $"{Path.GetRandomFileName()}.xml");
        await RunAsync("mkvextract", path, "tags", xml);
        return !File.Exists(xml)
            ? []
            :
            [
                .. XDocument
                    .Load(xml)
                    .Descendants("Simple")
                    .Select(simple =>
                        (
                            simple.Parent!.Element("Targets")?.Element("TrackUID") is not null,
                            (string)simple.Element("Name")!,
                            (string)simple.Element("String")!
                        )
                    ),
            ];
    }

    private static async Task<string> ReadTagAsync(string path, string tag)
    {
        BufferedCommandResult result = await Cli.Wrap("exiftool")
            .WithArguments(["-ee", "-s3", "-" + tag, path])
            .ExecuteBufferedAsync(TestContext.Current.CancellationToken);
        return result.StandardOutput.Trim();
    }

    private static async Task RunAsync(string tool, params string[] arguments) =>
        await Cli.Wrap(tool)
            .WithArguments(arguments)
            .ExecuteAsync(TestContext.Current.CancellationToken);
}
