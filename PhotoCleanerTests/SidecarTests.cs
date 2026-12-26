using PhotoCleaner;
using Serilog;
using Serilog.Events;

namespace PhotoCleanerTests;

// ExifTool cannot write an AVI, so its date and tags go to an XMP file beside it.
[Collection(GlobalLoggerDefinition.Name)]
public sealed class SidecarTests(TempDirectoryFixture fixture)
    : IClassFixture<TempDirectoryFixture>,
        IAsyncLifetime
{
    private static readonly DateTime s_date = new(1995, 7, 14);

    private readonly string _srcDir = TempDirectoryFixture.CreateWorkDir();
    private readonly string _outDir = TempDirectoryFixture.CreateWorkDir();
    private readonly string _toolDir = TempDirectoryFixture.CreateWorkDir();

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
        TempDirectoryFixture.DeleteWorkDir(_toolDir);
        return ValueTask.CompletedTask;
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Import_TypeThatHoldsNoTags_WritesThemToASidecar(
        bool move,
        bool failUnwritable
    )
    {
        string source = Add(TempDirectoryFixture.AviFile, "clip.AVI");
        byte[] before = await File.ReadAllBytesAsync(source, Token);

        (await ImportAsync("New,A/B", s_date, move, failUnwritable)).Should().Be((1, 0));

        string output = Path.Combine(_outDir, "1995-07", "clip.avi");
        LibraryFiles().Should().Equal(output, output + ".xmp");
        (await File.ReadAllBytesAsync(output, Token)).Should().Equal(before);
        (await ImportTaskTests.GetShownTagsAsync(output + ".xmp")).Should().Equal("New", "A/B");
        (await ReadDateAsync(output + ".xmp")).Should().Be(s_date);
        File.Exists(source).Should().Be(!move);
        File.Exists(source + ".xmp").Should().BeFalse();
    }

    [Fact]
    public async Task Import_InferredDate_GoesToTheSidecar()
    {
        _ = Add(TempDirectoryFixture.AviFile, "20210502_101112.avi");

        (await ImportAsync(datePath: true)).Should().Be((1, 0));

        string output = Path.Combine(_outDir, "2021-05", "20210502_101112.avi");
        (await ReadDateAsync(output + ".xmp")).Should().Be(new DateTime(2021, 5, 2, 10, 11, 12));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Import_SourceWithASidecar_CarriesItUnderTheNewName(bool move)
    {
        string source = Add(TempDirectoryFixture.AviFile, "clip.avi");
        await TempDirectoryFixture.TagAsync(
            source + ".xmp",
            "-XMP:Subject=Old",
            "-XMP:Title=Kept",
            "-XMP:DateTimeOriginal=1995:07:14 10:11:12"
        );
        string taken = Path.Combine(_outDir, "1995-07", "clip.avi");
        _ = Directory.CreateDirectory(Path.GetDirectoryName(taken)!);
        await File.WriteAllTextAsync(taken, "another file", Token);

        (await ImportAsync("New", move: move)).Should().Be((1, 0));

        string output = Path.Combine(_outDir, "1995-07", "clip_1.avi");
        LibraryFiles().Should().Equal(taken, output, output + ".xmp");
        (await ImportTaskTests.GetShownTagsAsync(output + ".xmp")).Should().Equal("Old", "New");
        (await ImportTaskTests.ReadTagAsync(output + ".xmp", "Title")).Should().Be("Kept");
        File.Exists(source + ".xmp").Should().Be(!move);
    }

    // A photo manager reads the sidecar ahead of the photo, so a new value in the photo alone stays hidden.
    [Fact]
    public async Task Import_PhotoWithASidecar_WritesToBoth()
    {
        string source = Add(TempDirectoryFixture.SmallJpegFile, "photo.jpg");
        await TempDirectoryFixture.TagAsync(
            source + ".xmp",
            "-XMP:TagsList=Old",
            "-XMP:DateTimeOriginal=2001:02:03 04:05:06"
        );

        (await ImportAsync("New", s_date)).Should().Be((1, 0));

        string output = Path.Combine(_outDir, "1995-07", "photo.jpg");
        (await ImportTaskTests.GetShownTagsAsync(output)).Should().Equal("New");
        (await ReadDateAsync(output)).Should().Be(s_date);
        (await ImportTaskTests.GetShownTagsAsync(output + ".xmp")).Should().Equal("Old", "New");
        (await ReadDateAsync(output + ".xmp")).Should().Be(s_date);
    }

    [Fact]
    public async Task Import_PhotoWithASidecarThatHoldsOther_LeavesTheSidecarAsItIs()
    {
        string source = Add(TempDirectoryFixture.SmallJpegFile, "photo.jpg");
        await TempDirectoryFixture.TagAsync(source + ".xmp", "-XMP:Title=Kept");
        byte[] before = await File.ReadAllBytesAsync(source + ".xmp", Token);

        (await ImportAsync("New", s_date)).Should().Be((1, 0));

        string output = Path.Combine(_outDir, "1995-07", "photo.jpg");
        (await File.ReadAllBytesAsync(output + ".xmp", Token)).Should().Equal(before);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Import_SidecarWriteFails_FollowsFailUnwritable(
        bool failUnwritable,
        bool hasSidecar
    )
    {
        string source = Add(TempDirectoryFixture.AviFile, "clip.avi");
        if (hasSidecar)
        {
            await TempDirectoryFixture.TagAsync(source + ".xmp", "-XMP:Subject=Old");
        }
        string stub = TempDirectoryFixture.WriteExifToolStub(
            _toolDir,
            "for last in \"$@\"; do :; done\necho partial > \"$last\"\necho 'Error: stub' >&2\nexit 1\n"
        );

        (int, int) result = await ImportAsync(
            "New",
            s_date,
            failUnwritable: failUnwritable,
            exifTool: stub
        );

        result.Should().Be(failUnwritable ? (0, 1) : (1, 0));
        string output = Path.Combine(_outDir, "1995-07", "clip.avi");
        string[] expected =
            failUnwritable ? []
            : hasSidecar ? [output, output + ".xmp"]
            : [output];
        LibraryFiles().Should().Equal(expected);
        if (!failUnwritable && hasSidecar)
        {
            (await ImportTaskTests.GetShownTagsAsync(output + ".xmp")).Should().Equal("Old");
        }
        File.Exists(source).Should().BeTrue();
        File.Exists(source + ".xmp").Should().Be(hasSidecar);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Import_TransferFails_LeavesNoSidecarAndKeepsTheSource(bool move)
    {
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess)
        {
            Assert.Skip("Unix file modes do not hold back Windows or a privileged process");
            return;
        }

        string source = Add(TempDirectoryFixture.AviFile, "clip.avi");
        await TempDirectoryFixture.TagAsync(source + ".xmp", "-XMP:Subject=Old");
        // The stub writes the sidecar and then closes the folder of the source or the source itself.
        string blocked = move ? _srcDir : source;
        UnixFileMode mode = File.GetUnixFileMode(blocked);
        string stub = TempDirectoryFixture.WriteExifToolStub(
            _toolDir,
            $"exiftool \"$@\"; status=$?\nchmod {(move ? "500" : "000")} '{blocked}'\nexit $status\n"
        );
        try
        {
            (await ImportAsync("New", s_date, move, exifTool: stub)).Should().Be((0, 1));
        }
        finally
        {
            File.SetUnixFileMode(blocked, mode);
        }

        LibraryFiles().Should().BeEmpty();
        File.Exists(source).Should().BeTrue();
        (await ImportTaskTests.GetShownTagsAsync(source + ".xmp")).Should().Equal("Old");
    }

    // A kill after the library name and before the row leaves the copy and its sidecar with no row.
    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    public async Task Import_CopyWithoutARow_CountsOnlyWithItsSidecar(bool keep, int expected)
    {
        _ = Add(TempDirectoryFixture.AviFile, "clip.avi");
        (await ImportAsync("New", s_date)).Should().Be((1, 0));
        string output = Path.Combine(_outDir, "1995-07", "clip.avi");
        if (!keep)
        {
            File.Delete(output + ".xmp");
        }

        await using Database database = new(Path.Combine(_toolDir, "import.db"));
        await database.InitializeAsync(Token);
        (await ImportAsync("New", s_date, database: database)).Should().Be((expected, 0));

        LibraryFiles().Should().HaveCount(keep ? 2 : 3);
    }

    // In a scan the first date is the photo's own, and the second is the day of the scan.
    [Fact]
    public async Task Import_SidecarWithTwoDates_FilesByTheOriginalOne()
    {
        string source = Add(TempDirectoryFixture.SmallJpegFile, "photo.jpg");
        string[] dates = ["DateTimeOriginal=1995:07:14 00:00:00", "CreateDate=2020:01:02 00:00:00"];
        await TempDirectoryFixture.TagAsync(source, [.. dates.Select(date => "-EXIF:" + date)]);
        await TempDirectoryFixture.TagAsync(
            source + ".xmp",
            [.. dates.Select(date => "-XMP:" + date)]
        );

        (await ImportAsync()).Should().Be((1, 0));

        LibraryFiles()[0].Should().Be(Path.Combine(_outDir, "1995-07", "photo.jpg"));
    }

    [Theory]
    [InlineData("<x:xmpmeta xmlns:x='adobe:ns:meta/'>")]
    [InlineData("not XMP")]
    [InlineData("")]
    public async Task Import_DamagedSidecar_IsCarriedAsItIsWithAWarning(string content)
    {
        string source = Add(TempDirectoryFixture.AviFile, "clip.avi");
        await File.WriteAllTextAsync(source + ".xmp", content, Token);
        CapturingSink sink = new();
        ILogger savedLogger = Log.Logger;
        try
        {
            Log.Logger = new LoggerConfiguration().WriteTo.Sink(sink).CreateLogger();
            (await ImportAsync()).Should().Be((1, 0));
        }
        finally
        {
            Log.Logger = savedLogger;
        }

        string sidecar = LibraryFiles().Should().ContainSingle(file => file.EndsWith(".xmp")).Which;
        (await File.ReadAllTextAsync(sidecar, Token)).Should().Be(content);
        sink.Events.Should()
            .Contain(e =>
                e.Level == LogEventLevel.Warning && e.Properties.ContainsKey("SidecarPath")
            );
    }

    // ExifTool drops the invalid month, so the write changes nothing.
    [Fact]
    public async Task TestExifToolWriteAsync_WriteThatChangesNothing_KeepsTheSidecar()
    {
        string sidecar = Path.Combine(_srcDir, "clip.avi.xmp");
        await TempDirectoryFixture.TagAsync(sidecar, "-XMP:Subject=Old");
        string before = await File.ReadAllTextAsync(sidecar, Token);

        _ = await MediaUtilities.TestExifToolWriteAsync(
            "exiftool",
            sidecar,
            MediaUtilities.CreateDateOptions("2023:13:01 00:00:00", sidecar),
            CancellationToken.None,
            Token
        );

        (await File.ReadAllTextAsync(sidecar, Token)).Should().Be(before);
    }

    [Fact]
    public async Task Import_LibrarySidecarWithoutItsFile_IsNeverTakenOver()
    {
        _ = Add(TempDirectoryFixture.AviFile, "clip.avi");
        string stray = Path.Combine(_outDir, "1995-07", "clip.avi.xmp");
        _ = Directory.CreateDirectory(Path.GetDirectoryName(stray)!);
        await TempDirectoryFixture.TagAsync(stray, "-XMP:Subject=Other");

        (await ImportAsync(date: s_date)).Should().Be((1, 0));

        string output = Path.Combine(_outDir, "1995-07", "clip_1.avi");
        LibraryFiles().Should().Equal(stray, output, output + ".xmp");
        (await ImportTaskTests.GetShownTagsAsync(stray)).Should().Equal("Other");
    }

    [Fact]
    public async Task Enumerate_ListsASidecarOnlyWithoutItsFile()
    {
        string photo = Add(TempDirectoryFixture.SmallJpegFile, "photo.jpg");
        string stray = Path.Combine(_srcDir, "gone.jpg.xmp");
        string other = Path.Combine(_srcDir, "photo.xmp");
        foreach (string file in new[] { photo + ".xmp", stray, other })
        {
            await File.WriteAllTextAsync(file, string.Empty, Token);
        }

        (IReadOnlyList<string> files, int total) = FileEnumerator.Enumerate(
            new DirectoryInfo(_srcDir),
            1,
            Token
        );

        files.Should().BeEquivalentTo(photo, stray, other);
        total.Should().Be(3);
    }

    // ExifTool reports an empty list as one empty value.
    [Fact]
    public void AddTags_EmptyTagField_CountsAsMissing()
    {
        string arguments = TagArguments(
            new()
            {
                XMPSubject = ["Old"],
                XMPTagsList = [""],
                XMPHierarchicalSubject = [""],
            }
        );

        arguments.Should().Contain("Subject+=New");
        arguments.Should().NotContain("TagsList").And.NotContain("HierarchicalSubject");
    }

    [Fact]
    public void AddTags_EmptyKeywordField_DoesNotHideTheNextOne() =>
        TagArguments(new() { IPTCKeywords = [""], QuickTimeKeywords = ["Old"] })
            .Should()
            .Contain("Subject+=Old");

    [Fact]
    public void AddTags_StaleDigestOfEmptyKeywords_KeepsTheSubjects() =>
        TagArguments(
                new()
                {
                    XMPSubject = ["SubjectOld"],
                    IPTCKeywords = [""],
                    IPTCDigest = "a",
                    CurrentIPTCDigest = "b",
                }
            )
            .Should()
            .Contain("TagsList+=SubjectOld")
            .And.NotContain("IPTC:Keywords");

    [Fact]
    public void AddTags_StaleDigestOfACutKeyword_KeepsTheWholeTag()
    {
        string cut = new('a', 64);

        TagArguments(
                new()
                {
                    XMPSubject = [cut + "bcd"],
                    IPTCKeywords = [cut],
                    IPTCDigest = "a",
                    CurrentIPTCDigest = "b",
                }
            )
            .Should()
            .Contain($"TagsList+={cut}bcd")
            .And.NotContain($"TagsList+={cut} ");
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("a", false)]
    [InlineData("b", true)]
    public void AddTags_StoredDigest_IsStaleOnlyBesideADifferentOne(
        string? current,
        bool needsTagsList
    ) =>
        TagArguments(
                new()
                {
                    XMPSubject = ["SubjectOld"],
                    IPTCKeywords = ["IptcOld"],
                    IPTCDigest = "a",
                    CurrentIPTCDigest = current,
                }
            )
            .Contains("TagsList+=IptcOld", StringComparison.Ordinal)
            .Should()
            .Be(needsTagsList);

    [Fact]
    public void AddTags_NewSidecar_GetsNoIptc() =>
        TagArguments(new() { IPTCKeywords = ["Old"] }, isNewSidecar: true)
            .Should()
            .Contain("Subject+=Old")
            .And.NotContain("IPTC");

    [Fact]
    public void AddTags_NewSidecar_TakesTheOlderTagsAlong()
    {
        string arguments = TagArguments(
            new() { XMPSubject = ["Old"], XMPHierarchicalSubject = ["P|Old"] },
            isNewSidecar: true
        );

        arguments.Should().Contain("Subject+=Old").And.Contain("HierarchicalSubject+=P|Old");
    }

    [Fact]
    public void AddTags_NewSidecarOfAnAvi_TakesItsKeywordsAlong() =>
        TagArguments(new() { RIFFKeywords = ["Old"] }, isNewSidecar: true)
            .Should()
            .Contain("Subject+=Old");

    private static string TagArguments(ExifToolJson metadata, bool isNewSidecar = false) =>
        ExifTool
            .Builder.Create("exiftool")
            .Options(options => MediaUtilities.AddTags(options, ["New"], metadata, isNewSidecar))
            .TargetFile("photo.jpg")
            .Build(useArgumentFile: false)
            .Arguments;

    private string Add(string sourceFile, string name)
    {
        string path = Path.Combine(_srcDir, name);
        File.Copy(fixture.SourceFile(sourceFile), path);
        return path;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Enumerate_CapitalSidecar_IsListedOnlyBesideAnother(bool hasOther)
    {
        string source = Add(TempDirectoryFixture.AviFile, "clip.avi");
        string capital = source + ".XMP";
        await File.WriteAllTextAsync(capital, "capital", Token);
        if (hasOther)
        {
            Assert.SkipUnless(
                TempDirectoryFixture.IsFileSystemCaseSensitive(_srcDir),
                "The volume ignores case, so it holds one of the two at most"
            );
            await File.WriteAllTextAsync(source + ".xmp", "lowercase", Token);
        }

        (IReadOnlyList<string> files, _) = FileEnumerator.Enumerate(new(_srcDir), 1, Token);

        files.Should().BeEquivalentTo(hasOther ? [source, capital] : [source]);
    }

    [Fact]
    public async Task Enumerate_FilesThatDifferOnlyInCase_KeepTheirOwnSidecars()
    {
        Assert.SkipUnless(
            TempDirectoryFixture.IsFileSystemCaseSensitive(_srcDir),
            "The volume ignores case, so it holds one of the two at most"
        );
        string lower = Add(TempDirectoryFixture.AviFile, "clip.avi");
        string upper = Add(TempDirectoryFixture.AviFile, "CLIP.avi");
        await File.WriteAllTextAsync(lower + ".xmp", "lowercase", Token);
        await File.WriteAllTextAsync(upper + ".XMP", "capital", Token);

        (IReadOnlyList<string> files, _) = FileEnumerator.Enumerate(new(_srcDir), 1, Token);

        files.Should().BeEquivalentTo(lower, upper);
    }

    private string[] LibraryFiles() =>
        [
            .. Directory
                .GetFiles(_outDir, "*", SearchOption.AllDirectories)
                .Order(StringComparer.Ordinal),
        ];

    private static async Task<DateTime?> ReadDateAsync(string path) =>
        (
            await MediaUtilities.GetExifToolJsonAsync(
                path,
                killToken: CancellationToken.None,
                cancellationToken: Token
            )
        )?.GetDate();

    private async Task<(int Imported, int Failed)> ImportAsync(
        string? tags = null,
        DateTime? date = null,
        bool move = false,
        bool failUnwritable = false,
        bool datePath = false,
        string exifTool = "exiftool",
        Database? database = null
    )
    {
        ImportTask task = new(
            ImportTaskTests.CreateOptions(
                _outDir,
                tags: tags,
                date: date,
                move: move,
                failUnwritable: failUnwritable,
                datePath: datePath
            ),
            database,
            skipDatabase: null,
            trashDatabase: null,
            new()
        )
        {
            ExifToolCommand = exifTool,
        };
        DirectoryInfo source = new(_srcDir);
        (IReadOnlyList<string> files, _) = FileEnumerator.Enumerate(source, 1, Token);
        (int imported, _, _, _, _, _, int failed, _) = await task.ExecuteAsync(
            files,
            source,
            Token
        );
        return (imported, failed);
    }
}
