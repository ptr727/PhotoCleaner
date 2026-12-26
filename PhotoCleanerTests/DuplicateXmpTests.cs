using System.Buffers.Binary;
using System.Text;
using CliWrap;
using CliWrap.Buffered;
using PhotoCleaner;
using Serilog;
using Serilog.Events;

namespace PhotoCleanerTests;

// Some phones and photo libraries write a JPEG with two XMP packets, and ExifTool then changes no XMP.
[Collection(GlobalLoggerDefinition.Name)]
public sealed class DuplicateXmpTests(TempDirectoryFixture fixture)
    : IClassFixture<TempDirectoryFixture>,
        IDisposable
{
    private const string Separator = " ; ";
    private const string App = "<xmp:CreatorTool>App</xmp:CreatorTool>";
    private const string Rating = "<xmp:Rating>3</xmp:Rating>";

    private readonly string _srcDir = TempDirectoryFixture.CreateWorkDir();
    private readonly string _outDir = TempDirectoryFixture.CreateWorkDir();
    private readonly ILogger _savedLogger = Log.Logger;
    private readonly CapturingSink _sink = new();

    public void Dispose()
    {
        Log.Logger = _savedLogger;
        TempDirectoryFixture.DeleteWorkDir(_srcDir);
        TempDirectoryFixture.DeleteWorkDir(_outDir);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Import_PacketsWithTheSameValues_KeepsThemAndAddsTheTag(bool move)
    {
        string source = await CreateAsync(App + Rating, Rating + App);

        string dest = await ImportAsync(source, "New", move: move);

        (await ReadAsync(dest, "XMP:Subject")).Should().Equal("New");
        (await ReadAsync(dest, "XMP:CreatorTool")).Should().Equal("App");
        (await ReadAsync(dest, "XMP:Rating")).Should().Equal("3");
        (await ReadAsync(dest, "EXIF:Make")).Should().Equal("Maker");
        Warnings().Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Import_PacketsInAMisnamedJpeg_KeepsTheNameAndAddsTheTag(bool move)
    {
        string source = Path.Combine(_srcDir, "photo.png");
        File.Move(await CreateAsync(App, App), source);

        string dest = Path.ChangeExtension(await ImportAsync(source, "New", move: move), ".png");

        (await ReadAsync(dest, "XMP:Subject")).Should().Equal("New");
        (await ReadAsync(dest, "XMP:CreatorTool")).Should().Equal("App");
        Warnings().Should().BeEmpty();
    }

    // A reader sees the last DateCreated and the first of every other date.
    [Fact]
    public async Task Import_PacketsWithDifferentValues_WarnsAndKeepsTheDatesAReaderSees()
    {
        string source = await CreateAsync(
            App + Dates("2020-01-02T03:04:05"),
            "<xmp:CreatorTool>Other</xmp:CreatorTool>" + Dates("2021-06-07T08:09:10")
        );
        string[] tags = ["XMP:DateTimeOriginal", "XMP:CreateDate", "XMP-photoshop:DateCreated"];
        string[] before = await ReadAsync(source, tags);

        string dest = await ImportAsync(source, "New");

        (await ReadAsync(dest, "XMP:Subject")).Should().Equal("New");
        (await ReadAsync(dest, tags)).Should().Equal(before);
        Warnings()
            .Should()
            .ContainSingle()
            .Which.Should()
            .Contain(source)
            .And.Contain("XMP-xmp:CreatorTool")
            .And.Contain("XMP-exif:DateTimeOriginal")
            .And.NotContain("Subject");
    }

    // IPTC after the packets numbers both XMP copies, and the metadata read then shows the first.
    [Fact]
    public async Task Import_PacketsBeforeAnIptcDate_KeepsTheDateTheRunRead()
    {
        string source = await CreateAsync(
            App + "<photoshop:DateCreated>2020-01-02</photoshop:DateCreated>",
            App + "<photoshop:DateCreated>2021-01-02</photoshop:DateCreated>"
        );
        await TempDirectoryFixture.TagAsync(source, "-IPTC:DateCreated=2019:01:02");
        ExifToolJson? read = await MediaUtilities.GetExifToolJsonAsync(
            source,
            CancellationToken.None,
            TestContext.Current.CancellationToken
        );
        read!.XMPDateCreated.Should().Be("2020:01:02");

        string dest = await ImportAsync(source, "New");

        (await ReadAsync(dest, "XMP-photoshop:DateCreated")).Should().Equal("2020:01:02");
    }

    // The user asked for one date, so no older one is lost.
    [Fact]
    public async Task Import_DateForPacketsWithDifferentDates_DoesNotWarn()
    {
        string source = await CreateAsync(
            App + Dates("2020-01-02T03:04:05"),
            App + Dates("2021-06-07T08:09:10")
        );

        _ = await ImportAsync(source, null, new DateTime(2024, 6, 1));

        Warnings().Should().BeEmpty();
    }

    // The first two merges lose a value under a name that no packet repeats, and the third mixes two structures.
    [Theory]
    [InlineData(
        "<dc:title><rdf:Alt><rdf:li xml:lang='x-default'>One</rdf:li></rdf:Alt></dc:title>",
        "<dc:title><rdf:Alt><rdf:li xml:lang='de'>Eins</rdf:li></rdf:Alt></dc:title>",
        "XMP-dc:Title-de"
    )]
    [InlineData(
        "<dc:creator><rdf:Seq><rdf:li>One</rdf:li></rdf:Seq></dc:creator>",
        "<dc:creator><rdf:Seq><rdf:li>Two</rdf:li></rdf:Seq></dc:creator>",
        "XMP-dc:Creator"
    )]
    [InlineData(
        "<xmp:Thumbnails><rdf:Alt><rdf:li rdf:parseType='Resource'><xmpGImg:width>1</xmpGImg:width>"
            + "</rdf:li></rdf:Alt></xmp:Thumbnails>",
        "<xmp:Thumbnails><rdf:Alt><rdf:li rdf:parseType='Resource'><xmpGImg:height>2</xmpGImg:height>"
            + "</rdf:li></rdf:Alt></xmp:Thumbnails>",
        "XMP-xmp:Thumbnails"
    )]
    public async Task Import_MergeLosesAValue_NamesItInTheLogAndTheReport(
        string first,
        string second,
        string property
    )
    {
        string source = await CreateAsync(App + first, App + second);
        string report = Path.Combine(_outDir, "report.json");

        string dest = await ImportAsync(source, "New", report: report);

        (await ReadAsync(dest, "XMP:Subject")).Should().Equal("New");
        Warnings().Should().ContainSingle().Which.Should().Contain(property);
        (await File.ReadAllTextAsync(report, TestContext.Current.CancellationToken))
            .Should()
            .Contain(nameof(ReportWarning.ConflictingMetadata));
    }

    [Fact]
    public async Task Import_EmptyDateInTheLastPacket_KeepsTheOther()
    {
        const string Date = "<photoshop:DateCreated>2020-01-02</photoshop:DateCreated>";
        string source = await CreateAsync(
            App + Date,
            App + "<photoshop:DateCreated></photoshop:DateCreated>"
        );

        string dest = await ImportAsync(source, "New");

        (await ReadAsync(dest, "XMP-photoshop:DateCreated")).Should().Equal("2020:01:02");
    }

    // Immich shows the hierarchy ahead of the subjects, so a tag missing there would stay hidden.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Import_EmptyHierarchyInTheLastPacket_AddsTheTagToTheOther(bool hasDate)
    {
        string source = await CreateAsync(
            App
                + "<lr:hierarchicalSubject><rdf:Bag><rdf:li>One</rdf:li></rdf:Bag></lr:hierarchicalSubject>",
            App + "<lr:hierarchicalSubject><rdf:Bag/></lr:hierarchicalSubject>"
        );

        string dest = await ImportAsync(source, "New", hasDate ? new DateTime(2024, 6, 1) : null);

        (await ReadAsync(dest, "XMP:HierarchicalSubject")).Should().Equal("One", "New");
    }

    // Both packets together leave more for the part beyond the first segment, so its hash changes.
    [Fact]
    public async Task Import_PacketSplitForItsSize_MergesWithoutAWarning()
    {
        string half = new('y', 40_000);
        string source = await CreateAsync(App + $"<photoshop:History>{half}</photoshop:History>");
        string text = Path.Combine(_srcDir, "description.txt");
        await File.WriteAllTextAsync(
            text,
            new string('x', 70_000),
            TestContext.Current.CancellationToken
        );
        await TempDirectoryFixture.TagAsync(source, $"-XMP-dc:Description<={text}");
        byte[] jpeg = await File.ReadAllBytesAsync(source, TestContext.Current.CancellationToken);
        await File.WriteAllBytesAsync(
            source,
            [
                .. jpeg[..2],
                .. Segment(App + $"<photoshop:Instructions>{half}</photoshop:Instructions>"),
                .. jpeg[2..],
            ],
            TestContext.Current.CancellationToken
        );
        const string Hash = "XMP-xmpNote:HasExtendedXMP";
        string hash = (await ReadAsync(source, Hash)).Should().ContainSingle().Which;

        string dest = await ImportAsync(source, "New");

        (await ReadAsync(dest, "XMP:Subject")).Should().Equal("New");
        (await ReadAsync(dest, Hash)).Should().ContainSingle().Which.Should().NotBe(hash);
        Warnings().Should().BeEmpty();
    }

    // ExifTool alone names the first warning of a write, and the duplicate is the second one here.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Import_PacketsWithAnotherWarning_StillTakeTheTag(bool hasKeywords)
    {
        string source = await CreateAsync("<dc:subject><rdf:Bag/></dc:subject>" + App, App);
        if (hasKeywords)
        {
            await TempDirectoryFixture.TagAsync(source, "-IPTC:Keywords=Old");
        }

        string dest = await ImportAsync(source, "New");

        (await ReadAsync(dest, "XMP:Subject")).Should().Contain("New");
        Warnings().Should().BeEmpty();
    }

    [Theory]
    [InlineData("exit 0: Warning: [Minor] Duplicate XMP property: xmp:Rating - a.jpg", true)]
    [InlineData("exit 1: Error: [minor] Duplicate XMP property: xmp:Rating - a.xmp", false)]
    [InlineData(
        "exit 1: Warning: [Minor] Duplicate XMP property: xmp:Rating - a.tif\nError: Bad IFD0",
        false
    )]
    [InlineData("exit 0: 1 image files unchanged", false)]
    public void IsDuplicateXmp_OnlyWithoutAnError(string output, bool expected) =>
        MediaUtilities.IsDuplicateXmp(output).Should().Be(expected);

    [Theory]
    [InlineData("New", false)]
    [InlineData(null, true)]
    public async Task Import_PacketsWithDifferentTags_KeepsEveryTag(string? tags, bool replacesDate)
    {
        string source = await CreateAsync(
            Dates("2020-01-02T03:04:05") + Tags("one", "2024.10"),
            Dates("2020-01-02T03:04:05") + Tags("two", "2024.10"),
            Tags("three")
        );

        string dest = await ImportAsync(
            source,
            tags,
            date: replacesDate ? new DateTime(2024, 6, 15) : null
        );

        List<string> expected = ["one", "two", "three", "2024.10"];
        if (tags is not null)
        {
            expected.Add(tags);
        }
        foreach (string tag in (string[])["XMP:Subject", "XMP:HierarchicalSubject"])
        {
            (await ReadAsync(dest, tag)).Should().BeEquivalentTo(expected);
        }
        string[] dates = await ReadAsync(dest, "XMP:DateTimeOriginal", "XMP:CreateDate");
        dates.Should().HaveCount(replacesDate ? 0 : 2);
        Warnings().Should().BeEmpty();
    }

    // ExifTool prints these values in lowercase unless it is told to quote them.
    [Theory]
    [InlineData("True", "one")]
    [InlineData("one", "True")]
    [InlineData("FALSE", "False")]
    public async Task Import_PacketsWithBooleanTags_KeepsEachTagAsItIs(string first, string second)
    {
        string source = await CreateAsync(App + Tags(first), App + Tags(second));

        string dest = await ImportAsync(source, "New");

        foreach (string tag in (string[])["XMP:Subject", "XMP:HierarchicalSubject"])
        {
            (await ReadAsync(dest, tag)).Should().BeEquivalentTo(first, second, "New");
        }
        Warnings().Should().BeEmpty();
    }

    // The first subject takes the keywords along, and those come from the metadata read of the run.
    [Fact]
    public async Task Import_BooleanKeyword_KeepsItAsItIsInTheSubject()
    {
        string source = await CreateAsync();
        await TempDirectoryFixture.TagAsync(
            source,
            "-IPTC:Keywords=True",
            "-IPTC:Keywords=2024.10"
        );

        string dest = await ImportAsync(source, "New");

        (await ReadAsync(dest, "XMP:Subject")).Should().Equal("True", "2024.10", "New");
    }

    // ExifTool reports this write as updated, since the IPTC changed, and only warns that the XMP did not.
    [Fact]
    public async Task Import_PacketsBesideIptcKeywords_WritesTheTagToBoth()
    {
        string source = await CreateAsync(App, App);
        await TempDirectoryFixture.TagAsync(source, "-IPTC:Keywords=Old");

        string dest = await ImportAsync(source, "New");

        (await ReadAsync(dest, "XMP:Subject")).Should().Equal("Old", "New");
        (await ReadAsync(dest, "IPTC:Keywords")).Should().Equal("Old", "New");
    }

    private static string Dates(string date) =>
        $"<exif:DateTimeOriginal>{date}</exif:DateTimeOriginal><xmp:CreateDate>{date}</xmp:CreateDate>"
        + $"<photoshop:DateCreated>{date}</photoshop:DateCreated>";

    private static string Tags(params string[] tags)
    {
        string items = string.Concat(tags.Select(tag => $"<rdf:li>{tag}</rdf:li>"));
        return $"<dc:subject><rdf:Bag>{items}</rdf:Bag></dc:subject>"
            + $"<lr:hierarchicalSubject><rdf:Bag>{items}</rdf:Bag></lr:hierarchicalSubject>";
    }

    // ExifTool never writes a second packet, so each one goes in as a JPEG segment of its own.
    private async Task<string> CreateAsync(params string[] packets)
    {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason ?? "Media not available");
        string source = Path.Combine(_srcDir, "photo.jpg");
        File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), source);
        await TempDirectoryFixture.TagAsync(
            source,
            "-EXIF:DateTimeOriginal=2024:06:15 10:00:00",
            "-EXIF:Make=Maker"
        );
        byte[] jpeg = await File.ReadAllBytesAsync(source, TestContext.Current.CancellationToken);
        await File.WriteAllBytesAsync(
            source,
            [.. jpeg[..2], .. packets.SelectMany(Segment), .. jpeg[2..]],
            TestContext.Current.CancellationToken
        );
        return source;
    }

    private static byte[] Segment(string properties)
    {
        byte[] content = Encoding.UTF8.GetBytes(
            "http://ns.adobe.com/xap/1.0/\0"
                + "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\">"
                + "<rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">"
                + "<rdf:Description rdf:about=\"\" xmlns:xmp=\"http://ns.adobe.com/xap/1.0/\""
                + " xmlns:dc=\"http://purl.org/dc/elements/1.1/\""
                + " xmlns:exif=\"http://ns.adobe.com/exif/1.0/\""
                + " xmlns:lr=\"http://ns.adobe.com/lightroom/1.0/\""
                + " xmlns:xmpGImg=\"http://ns.adobe.com/xap/1.0/g/img/\""
                + " xmlns:photoshop=\"http://ns.adobe.com/photoshop/1.0/\">"
                + $"{properties}</rdf:Description></rdf:RDF></x:xmpmeta>"
        );
        byte[] header = [0xFF, 0xE1, 0, 0];
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(2), (ushort)(content.Length + 2));
        return [.. header, .. content];
    }

    private async Task<string> ImportAsync(
        string source,
        string? tags,
        DateTime? date = null,
        bool move = false,
        string? report = null
    )
    {
        Log.Logger = new LoggerConfiguration().WriteTo.Sink(_sink).CreateLogger();
        CommandLine.Options options = ImportTaskTests.CreateOptions(
            _outDir,
            tags: tags,
            date: date,
            move: move,
            path: _srcDir,
            report: report is null ? null : new FileInfo(report)
        );
        RunReport runReport = new(RunReport.ImportCommand, options);
        ImportTask task = new(
            options,
            database: null,
            skipDatabase: null,
            trashDatabase: null,
            new(),
            runReport
        );
        _ = await task.ExecuteAsync(
            [source],
            new DirectoryInfo(_srcDir),
            TestContext.Current.CancellationToken
        );
        await runReport.WriteAsync(CancellationToken.None, TestContext.Current.CancellationToken);
        return Path.Combine(_outDir, "2024-06", "photo.jpg");
    }

    private string[] Warnings() =>
        [
            .. _sink
                .Events.Where(logEvent => logEvent.Level >= LogEventLevel.Warning)
                .Select(logEvent => logEvent.RenderMessage()),
        ];

    private static async Task<string[]> ReadAsync(string path, params string[] tags)
    {
        BufferedCommandResult result = await Cli.Wrap("exiftool")
            .WithArguments(["-s3", "-sep", Separator, .. tags.Select(tag => "-" + tag), path])
            .ExecuteBufferedAsync(TestContext.Current.CancellationToken);
        return result.StandardOutput.Split(
            [Separator, "\n"],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
        );
    }
}
