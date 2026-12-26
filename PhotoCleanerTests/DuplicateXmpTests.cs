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
            .Contain("XMP-xmp:CreatorTool")
            .And.Contain("XMP-exif:DateTimeOriginal")
            .And.NotContain("Subject");
    }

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
        bool move = false
    )
    {
        Log.Logger = new LoggerConfiguration().WriteTo.Sink(_sink).CreateLogger();
        ImportTask task = new(
            ImportTaskTests.CreateOptions(_outDir, tags: tags, date: date, move: move),
            database: null,
            skipDatabase: null,
            trashDatabase: null,
            new()
        );
        _ = await task.ExecuteAsync(
            [source],
            new DirectoryInfo(_srcDir),
            TestContext.Current.CancellationToken
        );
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
