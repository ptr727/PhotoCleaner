using System.Collections.Concurrent;
using PhotoCleaner;
using Serilog;
using Serilog.Events;

namespace PhotoCleanerTests;

// Swapping the global logger is safe only while no other test class runs.
[Collection(GlobalLoggerDefinition.Name)]
public sealed class NameClaimTests(TempDirectoryFixture media)
    : IClassFixture<TempDirectoryFixture>,
        IDisposable
{
    private const string Other = "another program";

    private readonly string _dir = TempDirectoryFixture.CreateWorkDir();
    private readonly ILogger _savedLogger = Log.Logger;
    private string? _otherVolume;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        Log.Logger = _savedLogger;
        TempDirectoryFixture.DeleteWorkDir(_dir);
        if (_otherVolume is not null)
        {
            Directory.Delete(_otherVolume, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TryTake_FreeName_IsHeldUntilDisposed(bool withSidecar)
    {
        using (NameClaim? claim = NameClaim.TryTake(At("a.jpg"), withSidecar))
        {
            claim.Should().NotBeNull();
            string[] expected = withSidecar ? ["a.jpg", "a.jpg.xmp"] : ["a.jpg"];
            Names().Should().BeEquivalentTo(expected);
            NameClaim.TryTake(At("a.jpg"), false).Should().BeNull();
            Names().Should().BeEquivalentTo(expected);
        }

        Names().Should().BeEmpty();
    }

    [Theory]
    [InlineData("a.jpg")]
    [InlineData("a.jpg.xmp")]
    public void TryTake_OneNameHeld_LeavesOnlyTheHolder(string holder)
    {
        File.WriteAllBytes(At(holder), []);

        NameClaim.TryTake(At("a.jpg"), true).Should().BeNull();

        Names().Should().Equal(holder);
    }

    [Fact]
    public void TryTake_MissingFolder_Throws()
    {
        Action take = () => NameClaim.TryTake(Path.Combine(_dir, "gone", "a.jpg"), false);

        take.Should().Throw<DirectoryNotFoundException>();
    }

    [Fact]
    public void TryTake_ManyWriters_OneWins()
    {
        ConcurrentBag<NameClaim> winners = [];

        _ = Parallel.For(
            0,
            64,
            new ParallelOptions { MaxDegreeOfParallelism = 16, CancellationToken = Token },
            _ =>
            {
                if (NameClaim.TryTake(At("a.jpg"), true) is { } claim)
                {
                    winners.Add(claim);
                }
            }
        );

        winners.Should().ContainSingle().Which.Dispose();
        Names().Should().BeEmpty();
    }

    // The bytes stand for a rename that landed and still reported a failure.
    [Fact]
    public void Dispose_PlaceholderNoLongerEmpty_KeepsTheFile()
    {
        using (NameClaim? claim = NameClaim.TryTake(At("a.jpg"), true))
        {
            claim.Should().NotBeNull();
            File.WriteAllText(At("a.jpg"), "media");
        }

        Names().Should().Equal("a.jpg");
    }

    // Windows takes a path this long only with a prefix.
    [Fact]
    public void TryRename_LongPathOntoAPlaceholder_ReplacesIt()
    {
        string folder = Path.Combine(_dir, new string('d', 120), new string('e', 120));
        _ = Directory.CreateDirectory(folder);
        string source = Path.Combine(folder, "\u0444\u043e\u0442\u043e.jpg");
        string target = Path.Combine(folder, "a.jpg");
        File.WriteAllText(source, "media");
        File.WriteAllBytes(target, []);

        MediaUtilities.TryRename(source, target).Should().BeTrue();

        File.ReadAllText(target).Should().Be("media");
        File.Exists(source).Should().BeFalse();
    }

    [Fact]
    public void TryRename_MissingSource_ThrowsAndKeepsTheTarget()
    {
        File.WriteAllBytes(At("a.jpg"), []);

        Action rename = () => MediaUtilities.TryRename(At("gone.jpg"), At("a.jpg"));

        rename.Should().Throw<IOException>();
        Names().Should().Equal("a.jpg");
    }

    // Each case below lets another program take the name after the run has found it free.
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task Import_NameTakenBeforeTheMove_TakesTheNextNameAndKeepsBoth(
        bool move,
        bool otherVolume,
        bool withSidecar
    )
    {
        SkipWithoutMedia();
        string library = At("library");
        _ = Directory.CreateDirectory(library);
        string sourceDir = At("source");
        if (otherVolume)
        {
            _otherVolume = ImportCopyAndMoveTests.CreateOtherVolumeDir(_dir);
            sourceDir = _otherVolume;
        }
        (string jpg, string dest) = await ImportTaskTests.CreateTaggedSourceAsync(media, sourceDir);
        if (withSidecar)
        {
            await TempDirectoryFixture.TagAsync(jpg + ".xmp", "-XMP:Subject=Old");
        }
        string taken = Path.Combine(library, dest);
        string final = Path.Combine(library, "2024-06", "photo_1.jpg");
        TakeWhenLogged(move ? "Moving " : "Copying ", taken);

        ImportTask task = new(
            ImportTaskTests.CreateOptions(library, move: move),
            database: null,
            skipDatabase: null,
            trashDatabase: null,
            new()
        );
        (int imported, _, _, _, _, _, int failed, _) = await task.ExecuteAsync(
            [jpg],
            new DirectoryInfo(sourceDir),
            Token
        );

        (imported, failed).Should().Be((1, 0));
        string[] expected = withSidecar ? [taken, final, final + ".xmp"] : [taken, final];
        Directory
            .GetFiles(library, "*", SearchOption.AllDirectories)
            .Should()
            .BeEquivalentTo(expected);
        (await File.ReadAllTextAsync(taken, Token)).Should().Be(Other);
        MediaUtilities.IsEmptyFile(final).Should().BeFalse();
        File.Exists(jpg).Should().Be(!move);
        File.Exists(jpg + ".xmp").Should().Be(withSidecar && !move);
    }

    [Theory]
    [InlineData(TempDirectoryFixture.SmallJpegFile, "photo.png", "photo.jpg", "photo_1.jpg")]
    [InlineData(TempDirectoryFixture.AviFile, "clip.avi", "clip.mp4", "clip_1.mp4")]
    public async Task Process_NameTakenBeforeTheMove_TakesTheNextNameAndKeepsBoth(
        string sourceFile,
        string name,
        string taken,
        string final
    )
    {
        SkipWithoutMedia();
        File.Copy(media.SourceFile(sourceFile), At(name));
        TakeWhenLogged("Renaming ", At(taken));

        (await ProcessTaskTests.RunCommandAsync(_dir)).Should().Be(ExitCode.Success);

        bool isConverted = name == "clip.avi";
        string[] expected = isConverted
            ? [taken, final, "clip.avi.bak", "clip.avi.bak.out"]
            : [taken, final];
        Names().Should().BeEquivalentTo(expected);
        (await File.ReadAllTextAsync(At(taken), Token)).Should().Be(Other);
        if (isConverted)
        {
            (await File.ReadAllTextAsync(At("clip.avi.bak.out"), Token)).Should().Be(At(final));
        }
    }

    // Undo deletes the file a marker names, so a kill after a lost name must not leave one there.
    [Fact]
    public async Task Process_OutputNameLost_WritesNoMarkerForIt()
    {
        SkipWithoutMedia();
        File.Copy(media.SourceFile(TempDirectoryFixture.AviFile), At("clip.avi"));
        string marker = At("clip.avi.bak.out");
        List<bool> markerSeen = [];
        Log.Logger = new LoggerConfiguration()
            .WriteTo.Sink(
                new CallbackSink(logEvent =>
                {
                    string? target = logEvent
                        .Properties.Values.OfType<ScalarValue>()
                        .Select(value => value.Value as string)
                        .FirstOrDefault(value =>
                            value == At("clip.mp4") || value == At("clip_1.mp4")
                        );
                    if (
                        target is null
                        || !logEvent.MessageTemplate.Text.StartsWith(
                            "Renaming ",
                            StringComparison.Ordinal
                        )
                    )
                    {
                        return;
                    }

                    markerSeen.Add(File.Exists(marker));
                    if (target == At("clip.mp4"))
                    {
                        File.WriteAllText(target, Other);
                    }
                })
            )
            .CreateLogger();

        (await ProcessTaskTests.RunCommandAsync(_dir)).Should().Be(ExitCode.Success);

        markerSeen.Should().Equal(false, false);
        (await File.ReadAllTextAsync(marker, Token)).Should().Be(At("clip_1.mp4"));
    }

    [Fact]
    public async Task Process_LowercasedNameTakenBeforeTheMove_KeepsBoth()
    {
        SkipWithoutMedia();
        Assert.SkipUnless(
            TempDirectoryFixture.IsFileSystemCaseSensitive(_dir),
            "Two names that differ only in case need a case-sensitive file system"
        );
        File.Copy(media.SourceFile(TempDirectoryFixture.SmallJpegFile), At("photo.JPG"));
        TakeWhenLogged("Renaming ", At("photo.jpg"));

        (await ProcessTaskTests.RunCommandAsync(_dir)).Should().Be(ExitCode.Success);

        Names().Should().BeEquivalentTo("photo.jpg", "photo_1.jpg");
        (await File.ReadAllTextAsync(At("photo.jpg"), Token)).Should().Be(Other);
    }

    // The other file can be the output that another run is still writing.
    [Theory]
    [InlineData("clip.temp")]
    [InlineData("clip.temp.xmp")]
    public async Task Process_TemporaryNameTaken_KeepsItAndConverts(string taken)
    {
        SkipWithoutMedia();
        File.Copy(media.SourceFile(TempDirectoryFixture.AviFile), At("clip.avi"));
        await TempDirectoryFixture.TagAsync(At("clip.avi") + ".xmp", "-XMP:Subject=Kept");
        await File.WriteAllTextAsync(At(taken), Other, Token);
        CapturingSink sink = Capture();

        (await ProcessTaskTests.RunCommandAsync(_dir)).Should().Be(ExitCode.Success);

        Names()
            .Should()
            .BeEquivalentTo(
                taken,
                "clip.mp4",
                "clip.avi.bak",
                "clip.avi.bak.out",
                "clip.avi.bak.xmp"
            );
        (await File.ReadAllTextAsync(At(taken), Token)).Should().Be(Other);
        WarnedFiles(sink, "Leaving '{FilePath}', which another run").Should().Equal(At(taken));
    }

    [Fact]
    public async Task Process_TemporaryNameTakenAfterTheMove_KeepsTheOtherFile()
    {
        SkipWithoutMedia();
        File.Copy(media.SourceFile(TempDirectoryFixture.AviFile), At("clip.avi"));
        Log.Logger = new LoggerConfiguration()
            .WriteTo.Sink(
                new CallbackSink(logEvent =>
                {
                    if (
                        logEvent.MessageTemplate.Text.StartsWith(
                            "Deleting original after conversion",
                            StringComparison.Ordinal
                        )
                    )
                    {
                        File.WriteAllText(At("clip.temp"), Other);
                    }
                })
            )
            .CreateLogger();

        (await ProcessTaskTests.RunCommandAsync(_dir, skipBackup: true))
            .Should()
            .Be(ExitCode.Success);

        Names().Should().BeEquivalentTo("clip.mp4", "clip.temp");
        (await File.ReadAllTextAsync(At("clip.temp"), Token)).Should().Be(Other);
    }

    [Fact]
    public async Task Process_CaseVariantNameTakenBeforeTheMove_TakesTheNextNumber()
    {
        SkipWithoutMedia();
        Assert.SkipUnless(
            TempDirectoryFixture.IsFileSystemCaseSensitive(_dir),
            "Two names that differ only in case need a case-sensitive file system"
        );
        File.Copy(media.SourceFile(TempDirectoryFixture.SmallJpegFile), At("photo.jpg"));
        File.Copy(media.SourceFile(TempDirectoryFixture.SmallJpegFile), At("Photo.jpg"));
        TakeWhenLogged("Renaming ", At("photo_1.jpg"), At("Photo_1.jpg"));

        _ = await ProcessTaskTests.RunCommandAsync(_dir);

        Names().Should().HaveCount(3);
        Names()
            .Count(name => File.ReadAllBytes(At(name!)).AsSpan().SequenceEqual("another program"u8))
            .Should()
            .Be(1);
    }

    [Fact]
    public void Undo_NameTakenBeforeTheMove_RestoresToTheNextName()
    {
        File.WriteAllText(At("photo.jpg.bak"), "original");
        File.WriteAllText(At("photo.jpg.bak.xmp"), "sidecar");
        TakeWhenLogged("Restoring ", At("photo.jpg"));

        Undo().Should().Be((1, 0, 0));

        Names().Should().BeEquivalentTo("photo.jpg", "photo_1.jpg", "photo_1.jpg.xmp");
        File.ReadAllText(At("photo.jpg")).Should().Be(Other);
        File.ReadAllText(At("photo_1.jpg")).Should().Be("original");
    }

    // A killed run can leave its empty file under the output name.
    [Fact]
    public async Task Process_EmptyFileUnderTheOutputName_IsKeptAndNamed()
    {
        SkipWithoutMedia();
        File.Copy(media.SourceFile(TempDirectoryFixture.AviFile), At("clip.avi"));
        File.WriteAllBytes(At("clip.mp4"), []);
        CapturingSink sink = Capture();

        (await ProcessTaskTests.RunCommandAsync(_dir)).Should().Be(ExitCode.Failed);

        Names()
            .Should()
            .BeEquivalentTo("clip.mp4", "clip_1.mp4", "clip.avi.bak", "clip.avi.bak.out");
        MediaUtilities.IsEmptyFile(At("clip.mp4")).Should().BeTrue();
        EmptyFileWarnings(sink).Should().Contain(At("clip.mp4"));
    }

    // A kill between the claim and the move leaves no source that still wants the name.
    [Fact]
    public async Task Process_EmptyFileAlone_IsKeptAndNamed()
    {
        SkipWithoutMedia();
        File.WriteAllBytes(At("clip.mp4"), []);
        CapturingSink sink = Capture();

        (await ProcessTaskTests.RunCommandAsync(_dir)).Should().Be(ExitCode.Failed);

        Names().Should().Equal("clip.mp4");
        EmptyFileWarnings(sink).Should().Equal(At("clip.mp4"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IsNameTaken_FileGoneAgain_IsStillTaken(bool byCopy)
    {
        File.WriteAllText(At("source"), "media");
        File.WriteAllText(At("a.temp"), Other);
        IOException? failure = null;
        try
        {
            if (byCopy)
            {
                File.Copy(At("source"), At("a.temp"), false);
            }
            else
            {
                using FileStream created = new(At("a.temp"), FileMode.CreateNew);
            }
        }
        catch (IOException ex)
        {
            failure = ex;
        }
        File.Delete(At("a.temp"));

        failure.Should().NotBeNull();
        NameClaim.IsNameTaken(failure, At("a.temp")).Should().BeTrue();
        NameClaim.IsNameTaken(failure, _dir).Should().BeFalse();
        NameClaim.IsNameTaken(new IOException("The disk is full"), At("b")).Should().BeFalse();
    }

    [Fact]
    public async Task Import_EmptyFileUnderTheLibraryName_IsKeptAndNamed()
    {
        SkipWithoutMedia();
        (string jpg, string dest) = await ImportTaskTests.CreateTaggedSourceAsync(
            media,
            At("source")
        );
        string library = At("library");
        string empty = Path.Combine(library, dest);
        _ = Directory.CreateDirectory(Path.GetDirectoryName(empty)!);
        await File.WriteAllBytesAsync(empty, [], Token);
        CapturingSink sink = Capture();

        ImportTask task = new(
            ImportTaskTests.CreateOptions(library),
            database: null,
            skipDatabase: null,
            trashDatabase: null,
            new()
        );
        _ = await task.ExecuteAsync([jpg], new DirectoryInfo(At("source")), Token);

        MediaUtilities.IsEmptyFile(empty).Should().BeTrue();
        File.Exists(Path.Combine(library, "2024-06", "photo_1.jpg")).Should().BeTrue();
        EmptyFileWarnings(sink).Should().Equal(empty);
    }

    [Theory]
    [InlineData("clip.avi", "clip.avi")]
    [InlineData("clip.mp4", "clip_1.mp4")]
    public void Undo_MarkerNamesAnEmptyFile_KeepsItAndRestoresTheOriginal(
        string original,
        string restored
    )
    {
        File.WriteAllText(At(original + ".bak"), "original");
        File.WriteAllText(At(original + ".bak.out"), At("clip.mp4"));
        File.WriteAllBytes(At("clip.mp4"), []);
        CapturingSink sink = Capture();

        Undo().Should().Be((1, 1, 0));

        Names().Should().BeEquivalentTo("clip.mp4", restored);
        MediaUtilities.IsEmptyFile(At("clip.mp4")).Should().BeTrue();
        File.ReadAllText(At(restored)).Should().Be("original");
        EmptyFileWarnings(sink).Should().Contain(At("clip.mp4"));
    }

    private string At(string name) => Path.Combine(_dir, name);

    private string?[] Names() => [.. Directory.GetFiles(_dir).Select(Path.GetFileName)];

    private void SkipWithoutMedia()
    {
        if (!media.IsAvailable)
        {
            Assert.Skip(media.SkipReason ?? "Required tools not available");
        }
    }

    private (int Restored, int Deleted, int Failed) Undo() =>
        new UndoTask(ProcessTaskTests.CreateOptions(path: _dir)).Execute(
            FileEnumerator.Enumerate(new(_dir), 1, Token).files,
            Token
        );

    private static CapturingSink Capture()
    {
        CapturingSink sink = new();
        Log.Logger = new LoggerConfiguration().WriteTo.Sink(sink).CreateLogger();
        return sink;
    }

    private static IEnumerable<string?> EmptyFileWarnings(CapturingSink sink) =>
        WarnedFiles(sink, "Leaving the empty file ");

    private static IEnumerable<string?> WarnedFiles(CapturingSink sink, string message) =>
        sink
            .Events.Where(logEvent =>
                logEvent.Level == LogEventLevel.Warning
                && logEvent.MessageTemplate.Text.StartsWith(message, StringComparison.Ordinal)
            )
            .Select(logEvent => (logEvent.Properties["FilePath"] as ScalarValue)?.Value as string);

    // A run logs its target after it found the name free and before it moves the file there.
    private static void TakeWhenLogged(string message, params string[] targets)
    {
        int isTaken = 0;
        Log.Logger = new LoggerConfiguration()
            .WriteTo.Sink(
                new CallbackSink(logEvent =>
                {
                    string? target = logEvent
                        .Properties.Values.OfType<ScalarValue>()
                        .Select(value => value.Value as string)
                        .FirstOrDefault(value => targets.Contains(value));
                    if (
                        target is not null
                        && logEvent.MessageTemplate.Text.StartsWith(
                            message,
                            StringComparison.Ordinal
                        )
                        && Interlocked.Exchange(ref isTaken, 1) == 0
                    )
                    {
                        _ = Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                        File.WriteAllText(target, Other);
                    }
                })
            )
            .CreateLogger();
    }
}
