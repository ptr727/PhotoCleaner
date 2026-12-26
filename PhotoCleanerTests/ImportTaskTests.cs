using System.Collections.Concurrent;
using System.Text.Json;
using CliWrap;
using CliWrap.Buffered;
using Microsoft.Data.Sqlite;
using PhotoCleaner;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace PhotoCleanerTests;

public sealed class ImportTaskTests(TempDirectoryFixture fixture)
    : IClassFixture<TempDirectoryFixture>,
        IAsyncLifetime
{
    public ValueTask InitializeAsync()
    {
        if (!fixture.IsAvailable)
        {
            Assert.Skip(fixture.SkipReason ?? "Required tools not available");
        }
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    internal static CommandLine.Options CreateOptions(
        string outPath,
        bool dryRun = false,
        string format = "yyyy-MM",
        bool deleteEmpty = false,
        bool move = false,
        bool rehash = false,
        bool tagPath = false,
        bool datePath = false,
        bool imageHash = false,
        string? tags = null,
        int threads = 1,
        string? path = null,
        FileInfo? dbFile = null,
        bool failUnwritable = false,
        DateTime? date = null,
        FileInfo? report = null
    ) =>
        new()
        {
            Report = report,
            Path = new DirectoryInfo(path ?? Path.GetTempPath()),
            Threads = threads,
            DryRun = dryRun,
            DatePath = datePath,
            SkipBackup = false,
            OutPath = new DirectoryInfo(outPath),
            Format = format,
            DeleteEmpty = deleteEmpty,
            Move = move,
            TagPath = tagPath,
            Tags = tags,
            DbFile = dbFile,
            Rehash = rehash,
            ShortVideoDuration = MediaUtilities.ShortVideoDuration,
            Reprocess = false,
            MarkProcessed = false,
            ImmichUrl = null,
            ImmichApiKey = null,
            TrashDbFile = null,
            SkipDbFile = null,
            ImageHash = imageHash,
            FailUnwritable = failUnwritable,
            Date = date,
            LogOptions = new LoggerFactory.Options
            {
                Level = LogEventLevel.Information,
                File = null,
                FileClear = false,
            },
        };

    internal static string TempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"ImportTaskTest_{Path.GetRandomFileName()}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    internal static string TempDb() =>
        Path.Combine(Path.GetTempPath(), $"ImportTaskTest_{Path.GetRandomFileName()}.db");

    private static void Touch(string path) => File.WriteAllBytes(path, []);

    private static Task SetExifDateAsync(string filePath, string date) =>
        TempDirectoryFixture.TagAsync(filePath, $"-EXIF:DateTimeOriginal={date}");

    // -- Extension case ------------------------------------------------------

    [Theory]
    [InlineData("Photo.JPG", "Photo.jpg", false)]
    [InlineData("Photo.Jpg", "Photo.jpg", false)]
    [InlineData("Photo.jpg", "Photo.jpg", false)]
    [InlineData("Photo.HEIC.JPG", "Photo.HEIC.jpg", false)]
    [InlineData("Photo.JPG", "Photo.jpg", true)]
    public async Task ExecuteAsync_ExtensionCase_LowersOnlyTheDestinationExtension(
        string sourceName,
        string destName,
        bool move
    )
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        try
        {
            string source = Path.Combine(srcDir, sourceName);
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), source);

            ImportTask task = new(
                CreateOptions(outDir, move: move),
                database: null,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );
            (int imported, _, _, _, _, _, int failed, _) = await task.ExecuteAsync(
                [source],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            imported.Should().Be(1);
            failed.Should().Be(0);
            Directory
                .GetFiles(outDir, "*", SearchOption.AllDirectories)
                .Select(Path.GetFileName)
                .Should()
                .Equal(destName);
            Directory
                .GetFiles(srcDir)
                .Select(Path.GetFileName)
                .Should()
                .Equal(move ? [] : [sourceName]);
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_LibraryHoldsCaseVariants_TakesTheNextFreeName()
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        try
        {
            if (!TempDirectoryFixture.IsFileSystemCaseSensitive(outDir))
            {
                Assert.Skip(
                    "Filesystem is case-insensitive; a case-variant name cannot hold a second file"
                );
            }

            string source = Path.Combine(srcDir, "a.jpg");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), source);
            string libraryDir = Path.Combine(outDir, "0001-01");
            _ = Directory.CreateDirectory(libraryDir);
            Touch(Path.Combine(libraryDir, "a.JPG"));
            Touch(Path.Combine(libraryDir, "A_1.Jpg"));

            ImportTask task = new(
                CreateOptions(outDir),
                database: null,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );
            (int imported, _, _, _, _, _, int failed, _) = await task.ExecuteAsync(
                [source],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            imported.Should().Be(1);
            failed.Should().Be(0);
            Directory
                .GetFiles(libraryDir)
                .Select(Path.GetFileName)
                .Should()
                .BeEquivalentTo("a.JPG", "A_1.Jpg", "a_2.jpg");
            new FileInfo(Path.Combine(libraryDir, "a.JPG")).Length.Should().Be(0);
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_ParallelSourcesDifferingInExtensionCase_KeepBoth()
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        try
        {
            List<string> sources = [];
            foreach ((string folder, string name) in new[] { ("x", "a.JPG"), ("y", "a.jpg") })
            {
                string dir = Path.Combine(srcDir, folder);
                _ = Directory.CreateDirectory(dir);
                string source = Path.Combine(dir, name);
                File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), source);
                sources.Add(source);
            }

            ImportTask task = new(
                CreateOptions(outDir, threads: 2),
                database: null,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );
            (int imported, _, _, _, _, _, int failed, _) = await task.ExecuteAsync(
                sources,
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            imported.Should().Be(2);
            failed.Should().Be(0);
            Directory
                .GetFiles(outDir, "*", SearchOption.AllDirectories)
                .Select(Path.GetFileName)
                .Should()
                .BeEquivalentTo("a.jpg", "a_1.jpg");
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_LibraryCopyWithUppercaseExtensionAndNoRow_IsNotImportedAgain()
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        string dbPath = TempDb();
        try
        {
            string source = Path.Combine(srcDir, "a.JPG");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), source);
            string libraryDir = Path.Combine(outDir, "0001-01");
            _ = Directory.CreateDirectory(libraryDir);
            File.Copy(source, Path.Combine(libraryDir, "a.JPG"));
            await using Database db = new(dbPath);
            await db.InitializeAsync(TestContext.Current.CancellationToken);

            ImportTask task = new(
                CreateOptions(outDir),
                database: db,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );
            (int imported, _, int skipped, _, _, _, int failed, _) = await task.ExecuteAsync(
                [source],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            imported.Should().Be(0);
            skipped.Should().Be(1);
            failed.Should().Be(0);
            Directory.GetFiles(libraryDir).Select(Path.GetFileName).Should().Equal("a.JPG");
            (await db.GetByPathAsync(source, TestContext.Current.CancellationToken))
                .Should()
                .NotBeNull();
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
            File.Delete(dbPath);
        }
    }

    [Fact]
    public async Task ExecuteAsync_NameHoldingWildcards_MatchesOnlyItself()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Requires a name holding * and ?");
        string srcDir = TempDir();
        string outDir = TempDir();
        try
        {
            string source = Path.Combine(srcDir, "a*?.JPG");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), source);
            string libraryDir = Path.Combine(outDir, "0001-01");
            _ = Directory.CreateDirectory(libraryDir);
            Touch(Path.Combine(libraryDir, "abc.jpg"));

            ImportTask task = new(
                CreateOptions(outDir),
                database: null,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );
            (int imported, _, _, _, _, _, int failed, _) = await task.ExecuteAsync(
                [source],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            imported.Should().Be(1);
            failed.Should().Be(0);
            Directory
                .GetFiles(libraryDir)
                .Select(Path.GetFileName)
                .Should()
                .BeEquivalentTo("abc.jpg", "a*?.jpg");
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
        }
    }

    // -- Invalid: ExifTool reports an error, file is skipped -----------------

    [Fact]
    public async Task ExecuteAsync_ExifToolErrorFile_IsInvalidAndNotImported()
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        try
        {
            // A file whose bytes are not a real image makes ExifTool report a format error.
            string bad = Path.Combine(srcDir, "garbage.jpg");
            await File.WriteAllBytesAsync(
                bad,
                [.. Enumerable.Range(0, 500).Select(i => (byte)(i % 251))],
                TestContext.Current.CancellationToken
            );

            ImportTask task = new(
                CreateOptions(outDir),
                database: null,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );
            (
                int organized,
                int ignored,
                int skipped,
                int skipDbSkipped,
                int trashSkipped,
                int invalid,
                int failed,
                int deletedDirs
            ) = await task.ExecuteAsync(
                [bad],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            // Invalid is its own outcome, distinct from failed, and nothing is copied out.
            invalid.Should().Be(1);
            failed.Should().Be(0);
            organized.Should().Be(0);
            ignored.Should().Be(0);
            skipped.Should().Be(0);
            skipDbSkipped.Should().Be(0);
            trashSkipped.Should().Be(0);
            deletedDirs.Should().Be(0);
            Directory.GetFiles(outDir, "*", SearchOption.AllDirectories).Should().BeEmpty();
            File.Exists(bad).Should().BeTrue();
        }
        finally
        {
            Directory.Delete(srcDir, true);
            Directory.Delete(outDir, true);
        }
    }

    // -- UnsupportedFile: ignored, count incremented -------------------------

    [Fact]
    public async Task ExecuteAsync_UnsupportedFile_Ignored()
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        try
        {
            string txt = Path.Combine(srcDir, "notes.txt");
            Touch(txt);

            ImportTask task = new(
                CreateOptions(outDir),
                database: null,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );
            (
                int organized,
                int ignored,
                int skipped,
                int skipDbSkipped,
                int trashSkipped,
                int invalid,
                int failed,
                int deletedDirs
            ) = await task.ExecuteAsync(
                [txt],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            organized.Should().Be(0);
            ignored.Should().Be(1);
            skipped.Should().Be(0);
            failed.Should().Be(0);
            deletedDirs.Should().Be(0);
            File.Exists(txt).Should().BeTrue(); // not moved
            Directory.GetFiles(outDir, "*", SearchOption.AllDirectories).Should().BeEmpty();
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
        }
    }

    // -- DryRun: count incremented, source file stays -------------------------

    [Fact]
    public async Task ExecuteAsync_DryRun_ReportsCountButLeavesFiles()
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        try
        {
            string jpg = Path.Combine(srcDir, "photo.jpg");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), jpg);

            ImportTask task = new(
                CreateOptions(outDir, dryRun: true),
                database: null,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );
            (
                int organized,
                int ignored,
                int skipped,
                int skipDbSkipped,
                int trashSkipped,
                int invalid,
                int failed,
                int deletedDirs
            ) = await task.ExecuteAsync(
                [jpg],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            organized.Should().Be(1);
            ignored.Should().Be(0);
            skipped.Should().Be(0);
            failed.Should().Be(0);
            deletedDirs.Should().Be(0);
            File.Exists(jpg).Should().BeTrue(); // not moved in dry-run
            Directory.GetFiles(outDir, "*", SearchOption.AllDirectories).Should().BeEmpty();
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
        }
    }

    // -- Supported file with EXIF date: copied to correct date subdir (default copy) --

    [Fact]
    public async Task ExecuteAsync_SupportedFile_CopiedToDateSubdir()
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        try
        {
            string jpg = Path.Combine(srcDir, "photo.jpg");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), jpg);
            await SetExifDateAsync(jpg, "2024:06:15 10:00:00");

            ImportTask task = new(
                CreateOptions(outDir),
                database: null,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );
            (
                int organized,
                int ignored,
                int skipped,
                int skipDbSkipped,
                int trashSkipped,
                int invalid,
                int failed,
                int deletedDirs
            ) = await task.ExecuteAsync(
                [jpg],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            organized.Should().Be(1);
            ignored.Should().Be(0);
            skipped.Should().Be(0);
            failed.Should().Be(0);
            deletedDirs.Should().Be(0);
            File.Exists(jpg).Should().BeTrue(); // source retained (copy default)
            File.Exists(Path.Combine(outDir, "2024-06", "photo.jpg")).Should().BeTrue();
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
        }
    }

    // -- No EXIF date: file lands in DateTime.MinValue bucket -----------------

    [Fact]
    public async Task ExecuteAsync_NoExifDate_FallsBackToMinValue()
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        try
        {
            string jpg = Path.Combine(srcDir, "photo.jpg");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), jpg);
            // No EXIF date set -> falls back to DateTime.MinValue

            ImportTask task = new(
                CreateOptions(outDir),
                database: null,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );
            (
                int organized,
                int ignored,
                int skipped,
                int skipDbSkipped,
                int trashSkipped,
                int invalid,
                int failed,
                int deletedDirs
            ) = await task.ExecuteAsync(
                [jpg],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            organized.Should().Be(1);
            ignored.Should().Be(0);
            skipped.Should().Be(0);
            failed.Should().Be(0);
            deletedDirs.Should().Be(0);
            File.Exists(jpg).Should().BeTrue(); // source retained (copy default)
            File.Exists(Path.Combine(outDir, "0001-01", "photo.jpg")).Should().BeTrue();
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
        }
    }

    // -- Same-name collision: second file gets a unique name ------------------

    [Fact]
    public async Task ExecuteAsync_SameNameFilesInSameMonth_SecondGetsUniqueName()
    {
        string srcDir1 = TempDir();
        string srcDir2 = TempDir();
        string outDir = TempDir();
        try
        {
            // Two files named photo.jpg, both without EXIF date -> same destination bucket
            string jpg1 = Path.Combine(srcDir1, "photo.jpg");
            string jpg2 = Path.Combine(srcDir2, "photo.jpg");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), jpg1);
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), jpg2);
            // Make jpg2 distinguishable by size
            await File.AppendAllTextAsync(jpg2, "extra", TestContext.Current.CancellationToken);
            long jpg2Size = new FileInfo(jpg2).Length;

            ImportTask task = new(
                CreateOptions(outDir),
                database: null,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );
            (
                int organized,
                int ignored,
                int skipped,
                int skipDbSkipped,
                int trashSkipped,
                int invalid,
                int failed,
                int deletedDirs
            ) = await task.ExecuteAsync(
                [jpg1, jpg2],
                new DirectoryInfo(srcDir1),
                TestContext.Current.CancellationToken
            );

            organized.Should().Be(2);
            ignored.Should().Be(0);
            skipped.Should().Be(0);
            failed.Should().Be(0);
            deletedDirs.Should().Be(0);
            // Both files exist: first at photo.jpg, second renamed to photo_1.jpg
            File.Exists(Path.Combine(outDir, "0001-01", "photo.jpg")).Should().BeTrue();
            string renamed = Path.Combine(outDir, "0001-01", "photo_1.jpg");
            File.Exists(renamed).Should().BeTrue();
            new FileInfo(renamed).Length.Should().Be(jpg2Size);
        }
        finally
        {
            Directory.Delete(srcDir1, recursive: true);
            Directory.Delete(srcDir2, recursive: true);
            Directory.Delete(outDir, recursive: true);
        }
    }

    // -- Timestamp: organized file retains original LastWriteTime ---------------

    [Fact]
    public async Task ExecuteAsync_OrganizedFile_PreservesLastWriteTime()
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        try
        {
            string jpg = Path.Combine(srcDir, "photo.jpg");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), jpg);
            DateTime originalMtime = new(2020, 6, 15, 12, 0, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(jpg, originalMtime);

            ImportTask task = new(
                CreateOptions(outDir),
                database: null,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );
            (
                int organized,
                int ignored,
                int skipped,
                int skipDbSkipped,
                int trashSkipped,
                int invalid,
                int failed,
                int deletedDirs
            ) = await task.ExecuteAsync(
                [jpg],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            organized.Should().Be(1);
            string dest = Path.Combine(outDir, "0001-01", "photo.jpg");
            File.Exists(dest).Should().BeTrue();
            File.GetLastWriteTimeUtc(dest)
                .Should()
                .BeCloseTo(originalMtime, TimeSpan.FromSeconds(1));
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
        }
    }

    // -- MoveFlag: source file removed when --move is set ----------------------

    [Fact]
    public async Task ExecuteAsync_MoveFlag_SourceFileRemoved()
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        try
        {
            string jpg = Path.Combine(srcDir, "photo.jpg");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), jpg);
            await SetExifDateAsync(jpg, "2024:03:10 08:00:00");
            DateTime sourceTime = new(2020, 3, 4, 5, 6, 7, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(jpg, sourceTime);

            ImportTask task = new(
                CreateOptions(outDir, move: true),
                database: null,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );
            (
                int organized,
                int ignored,
                int skipped,
                int skipDbSkipped,
                int trashSkipped,
                int invalid,
                int failed,
                int deletedDirs
            ) = await task.ExecuteAsync(
                [jpg],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            organized.Should().Be(1);
            ignored.Should().Be(0);
            skipped.Should().Be(0);
            failed.Should().Be(0);
            File.Exists(jpg).Should().BeFalse(); // source removed (move)
            string dest = Path.Combine(outDir, "2024-03", "photo.jpg");
            File.Exists(dest).Should().BeTrue();
            File.GetLastWriteTimeUtc(dest).Should().Be(sourceTime);
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_MoveWithDatabase_RecordsSource()
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        string dbPath = TempDb();
        try
        {
            string jpg = Path.Combine(srcDir, "photo.jpg");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), jpg);
            await SetExifDateAsync(jpg, "2024:03:10 08:00:00");
            long length = new FileInfo(jpg).Length;

            await using Database db = new(dbPath);
            await db.InitializeAsync(TestContext.Current.CancellationToken);
            ImportTask task = new(
                CreateOptions(outDir, move: true),
                database: db,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );
            (int organized, _, _, _, _, _, int failed, _) = await task.ExecuteAsync(
                [jpg],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            organized.Should().Be(1);
            failed.Should().Be(0);
            FileRecord? row = await db.GetByPathAsync(jpg, TestContext.Current.CancellationToken);
            row.Should().NotBeNull();
            row.FileSize.Should().Be(length);
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
            File.Delete(dbPath);
        }
    }

    // -- CopyDefault: source file retained when --move is not set --------------

    [Fact]
    public async Task ExecuteAsync_CopyDefault_SourceFileRetained()
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        try
        {
            string jpg = Path.Combine(srcDir, "photo.jpg");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), jpg);
            await SetExifDateAsync(jpg, "2024:03:10 08:00:00");

            ImportTask task = new(
                CreateOptions(outDir),
                database: null,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );
            (
                int organized,
                int ignored,
                int skipped,
                int skipDbSkipped,
                int trashSkipped,
                int invalid,
                int failed,
                int deletedDirs
            ) = await task.ExecuteAsync(
                [jpg],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            organized.Should().Be(1);
            File.Exists(jpg).Should().BeTrue(); // source retained (copy)
            File.Exists(Path.Combine(outDir, "2024-03", "photo.jpg")).Should().BeTrue();
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
        }
    }

    // -- DeleteEmpty: empty target subdirectories are removed -----------------

    [Fact]
    public async Task ExecuteAsync_DeleteEmpty_RemovesEmptyTargetSubdirectories()
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        try
        {
            // Pre-create empty subdirectories in the target so we can confirm they get cleaned.
            string emptyA = Path.Combine(outDir, "empty-a");
            string emptyNested = Path.Combine(outDir, "empty-b", "nested");
            Directory.CreateDirectory(emptyA);
            Directory.CreateDirectory(emptyNested);

            string jpg = Path.Combine(srcDir, "photo.jpg");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), jpg);

            ImportTask task = new(
                CreateOptions(outDir, deleteEmpty: true, move: true),
                database: null,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );
            (
                int organized,
                int ignored,
                int skipped,
                int skipDbSkipped,
                int trashSkipped,
                int invalid,
                int failed,
                int deletedDirs
            ) = await task.ExecuteAsync(
                [jpg],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            organized.Should().Be(1);
            failed.Should().Be(0);
            deletedDirs.Should().Be(3); // empty-a, empty-b/nested, empty-b
            Directory.Exists(emptyA).Should().BeFalse();
            Directory.Exists(emptyNested).Should().BeFalse();
            Directory.Exists(Path.Combine(outDir, "empty-b")).Should().BeFalse();
            Directory.Exists(outDir).Should().BeTrue(); // target root itself is not deleted
            Directory.Exists(srcDir).Should().BeTrue(); // source root is not touched
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
        }
    }

    // -- Database: duplicate hash skipped -------------------------------------

    [Fact]
    public async Task ExecuteAsync_WithDatabase_DuplicateHash_Skipped()
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        string dbPath = TempDb();
        try
        {
            string jpg = Path.Combine(srcDir, "photo.jpg");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), jpg);

            // Pre-record the file's hash so it appears already organized
            (string sha256, string sha1) = await Database.ComputeHashesAsync(
                jpg,
                cancellationToken: TestContext.Current.CancellationToken
            );
            await using Database db = new(dbPath);
            await db.InitializeAsync(TestContext.Current.CancellationToken);
            FileInfo info = new(jpg);
            await db.InsertAsync(
                new FileRecord(
                    "/already/organized/photo.jpg",
                    sha256,
                    sha1,
                    info.Length,
                    info.LastWriteTimeUtc.Ticks,
                    false
                ),
                cancellationToken: TestContext.Current.CancellationToken
            );

            ImportTask task = new(
                CreateOptions(outDir),
                database: db,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );
            (
                int organized,
                int ignored,
                int skipped,
                int skipDbSkipped,
                int trashSkipped,
                int invalid,
                int failed,
                int deletedDirs
            ) = await task.ExecuteAsync(
                [jpg],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            organized.Should().Be(0);
            ignored.Should().Be(0);
            skipped.Should().Be(1);
            failed.Should().Be(0);
            Directory.GetFiles(outDir, "*", SearchOption.AllDirectories).Should().BeEmpty();
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
            File.Delete(dbPath);
        }
    }

    // -- SubdirectoryFormat: nested directories created from custom format ---

    [Fact]
    public async Task ExecuteAsync_SubdirectoryFormat_CreatesNestedDirs()
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        try
        {
            string jpg = Path.Combine(srcDir, "photo.jpg");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), jpg);
            await SetExifDateAsync(jpg, "2024:06:15 10:00:00");

            ImportTask task = new(
                CreateOptions(outDir, format: "yyyy/MM"),
                database: null,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );
            (
                int organized,
                int ignored,
                int skipped,
                int skipDbSkipped,
                int trashSkipped,
                int invalid,
                int failed,
                int deletedDirs
            ) = await task.ExecuteAsync(
                [jpg],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            organized.Should().Be(1);
            ignored.Should().Be(0);
            skipped.Should().Be(0);
            failed.Should().Be(0);
            File.Exists(Path.Combine(outDir, "2024", "06", "photo.jpg")).Should().BeTrue();
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
        }
    }

    // -- Database: new file organized and recorded ----------------------------

    [Fact]
    public async Task ExecuteAsync_WithDatabase_NewFile_RecordedInDb()
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        string dbPath = TempDb();
        try
        {
            string jpg = Path.Combine(srcDir, "photo.jpg");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), jpg);
            await SetExifDateAsync(jpg, "2024:06:15 10:00:00");

            (string sha256, string _) = await Database.ComputeHashesAsync(
                jpg,
                cancellationToken: TestContext.Current.CancellationToken
            );
            await using Database db = new(dbPath);
            await db.InitializeAsync(TestContext.Current.CancellationToken);

            ImportTask task = new(
                CreateOptions(outDir),
                database: db,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );
            (
                int organized,
                int ignored,
                int skipped,
                int skipDbSkipped,
                int trashSkipped,
                int invalid,
                int failed,
                int deletedDirs
            ) = await task.ExecuteAsync(
                [jpg],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            organized.Should().Be(1);
            ignored.Should().Be(0);
            skipped.Should().Be(0);
            failed.Should().Be(0);
            File.Exists(Path.Combine(outDir, "2024-06", "photo.jpg")).Should().BeTrue();
            string? recorded = await db.FindPathBySha256Async(
                sha256,
                "",
                TestContext.Current.CancellationToken
            );
            recorded.Should().Be(jpg);

            // The row identifies the source file, not the destination.
            // Dedup therefore survives later mutation of the destination.
            FileRecord? row = await db.GetByPathAsync(
                jpg,
                cancellationToken: TestContext.Current.CancellationToken
            );
            row.Should().NotBeNull();
            row.Sha256.Should().Be(sha256);
            row.FileSize.Should().Be(new FileInfo(jpg).Length);
            row.MtimeTicks.Should().Be(new FileInfo(jpg).LastWriteTimeUtc.Ticks);
            FileRecord? destRow = await db.GetByPathAsync(
                Path.Combine(outDir, "2024-06", "photo.jpg"),
                cancellationToken: TestContext.Current.CancellationToken
            );
            destRow.Should().BeNull();
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
            File.Delete(dbPath);
        }
    }

    // -- Database: tag-mutated dest does not affect the source-keyed row ------

    [Fact]
    public async Task ExecuteAsync_TagPathMutatesDest_SourceRowIsUntouched()
    {
        // Import keys its row by source path even though tag injection mutates the destination.
        // No command writes that row in normal use, so dedup stays stable.
        string srcDir = TempDir();
        // The file needs a sub-directory for --tagpath to have any tokens to apply.
        // ComputePathTags returns nothing for files at the root of --path.
        string srcSubDir = Path.Combine(srcDir, "vacation");
        Directory.CreateDirectory(srcSubDir);
        string outDir = TempDir();
        string dbPath = TempDb();
        try
        {
            string jpg = Path.Combine(srcSubDir, "photo.jpg");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), jpg);
            await SetExifDateAsync(jpg, "2024:06:15 10:00:00");
            (string srcSha256, string _) = await Database.ComputeHashesAsync(
                jpg,
                cancellationToken: TestContext.Current.CancellationToken
            );

            await using Database db = new(dbPath);
            await db.InitializeAsync(TestContext.Current.CancellationToken);

            ImportTask task = new(
                CreateOptions(outDir, tagPath: true),
                database: db,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );
            (int organized, _, _, _, _, _, _, _) = await task.ExecuteAsync(
                [jpg],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );
            organized.Should().Be(1);

            // Writing XMP tags changed the destination, so it no longer hashes to the source.
            string dest = Path.Combine(outDir, "2024-06", "photo.jpg");
            File.Exists(dest).Should().BeTrue();
            (string destSha256, _) = await Database.ComputeHashesAsync(
                dest,
                cancellationToken: TestContext.Current.CancellationToken
            );
            destSha256.Should().NotBe(srcSha256);

            // The DB row is keyed by the SOURCE path and stores the SOURCE hash.
            FileRecord? srcRow = await db.GetByPathAsync(
                jpg,
                cancellationToken: TestContext.Current.CancellationToken
            );
            srcRow.Should().NotBeNull();
            srcRow.Sha256.Should().Be(srcSha256);

            // No row is inserted for the destination path.
            // A separate Process.db tracks destination state, and import never writes there.
            FileRecord? destRow = await db.GetByPathAsync(
                dest,
                cancellationToken: TestContext.Current.CancellationToken
            );
            destRow.Should().BeNull();
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
            File.Delete(dbPath);
        }
    }

    // -- Database: import twice with same source -> no duplicate --------------

    [Fact]
    public async Task ExecuteAsync_ImportTwice_SecondRunSkipsAndCreatesNoDuplicate()
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        string dbPath = TempDb();
        try
        {
            string jpg = Path.Combine(srcDir, "photo.jpg");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), jpg);
            await SetExifDateAsync(jpg, "2024:06:15 10:00:00");

            await using Database db = new(dbPath);
            await db.InitializeAsync(TestContext.Current.CancellationToken);

            ImportTask first = new(
                CreateOptions(outDir),
                database: db,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );
            (int organized1, _, int skipped1, _, _, _, int failed1, _) = await first.ExecuteAsync(
                [jpg],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );
            organized1.Should().Be(1);
            skipped1.Should().Be(0);
            failed1.Should().Be(0);

            ImportTask second = new(
                CreateOptions(outDir),
                database: db,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );
            (int organized2, _, int skipped2, _, _, _, int failed2, _) = await second.ExecuteAsync(
                [jpg],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            organized2.Should().Be(0);
            skipped2.Should().Be(1);
            failed2.Should().Be(0);
            File.Exists(Path.Combine(outDir, "2024-06", "photo_1.jpg")).Should().BeFalse();
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
            File.Delete(dbPath);
        }
    }

    [Fact]
    public async Task ExecuteAsync_ReplacedSource_UpdatesRecordAndNextRunSkips()
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        string dbPath = TempDb();
        try
        {
            string jpg = Path.Combine(srcDir, "photo.jpg");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), jpg);
            await SetExifDateAsync(jpg, "2024:06:15 10:00:00");

            await using Database db = new(dbPath);
            await db.InitializeAsync(TestContext.Current.CancellationToken);
            ImportTask task = new(
                CreateOptions(outDir),
                database: db,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );

            (int organized1, _, int skipped1, _, _, _, int failed1, _) = await task.ExecuteAsync(
                [jpg],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );
            organized1.Should().Be(1);
            skipped1.Should().Be(0);
            failed1.Should().Be(0);

            DateTime firstMtime = File.GetLastWriteTimeUtc(jpg);
            await SetExifDateAsync(jpg, "2024:07:15 10:00:00");
            File.SetLastWriteTimeUtc(jpg, firstMtime.AddSeconds(2));
            FileInfo replacedInfo = new(jpg);
            (string replacedSha256, string replacedSha1) = await Database.ComputeHashesAsync(
                jpg,
                cancellationToken: TestContext.Current.CancellationToken
            );

            (int organized2, _, int skipped2, _, _, _, int failed2, _) = await task.ExecuteAsync(
                [jpg],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );
            organized2.Should().Be(1);
            skipped2.Should().Be(0);
            failed2.Should().Be(0);

            FileRecord? row = await db.GetByPathAsync(
                jpg,
                cancellationToken: TestContext.Current.CancellationToken
            );
            row.Should().NotBeNull();
            row.Sha256.Should().Be(replacedSha256);
            row.Sha1.Should().Be(replacedSha1);
            row.FileSize.Should().Be(replacedInfo.Length);
            row.MtimeTicks.Should().Be(replacedInfo.LastWriteTimeUtc.Ticks);

            (int organized3, _, int skipped3, _, _, _, int failed3, _) = await task.ExecuteAsync(
                [jpg],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );
            organized3.Should().Be(0);
            skipped3.Should().Be(1);
            failed3.Should().Be(0);
            File.Exists(Path.Combine(outDir, "2024-07", "photo_1.jpg")).Should().BeFalse();
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
            File.Delete(dbPath);
        }
    }

    // -- Helpers --------------------------------------------------------------

    private static async Task<string[]> GetXmpSubjectAsync(string filePath)
    {
        BufferedCommandResult result = await Cli.Wrap("exiftool")
            .WithArguments(["-groupNames", "-json", filePath])
            .WithValidation(CommandResultValidation.None)
            .ExecuteBufferedAsync();
        ExifToolJson? meta = JsonSerializer.Deserialize(
            result.StandardOutput.AsSpan().Trim([' ', '\n', '\r', '[', ']']),
            ExifToolJsonContext.Default.ExifToolJson
        );
        return meta?.XMPSubject ?? [];
    }

    private static Task SetXmpSubjectAsync(string filePath, string tag) =>
        TempDirectoryFixture.TagAsync(filePath, $"-XMP:Subject={tag}");

    // -- tagPath: sub-path tokens applied as XMP:Subject ----------------------

    [Fact]
    public async Task ExecuteAsync_TagPath_SubPath_AddsXmpSubjectTags()
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        try
        {
            string subDir = Path.Combine(srcDir, "vacation", "beach");
            Directory.CreateDirectory(subDir);
            string jpg = Path.Combine(subDir, "photo.jpg");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), jpg);
            await SetExifDateAsync(jpg, "2024:06:15 10:00:00");

            ImportTask task = new(
                CreateOptions(outDir, tagPath: true),
                database: null,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );
            await task.ExecuteAsync(
                [jpg],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            string dest = Path.Combine(outDir, "2024-06", "photo.jpg");
            File.Exists(dest).Should().BeTrue();
            string[] tags = await GetXmpSubjectAsync(dest);
            tags.Should().Contain("vacation");
            tags.Should().Contain("beach");
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_TagPath_RootLevelFile_NoTagsAdded()
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        try
        {
            string jpg = Path.Combine(srcDir, "photo.jpg");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), jpg);
            await SetExifDateAsync(jpg, "2024:06:15 10:00:00");

            ImportTask task = new(
                CreateOptions(outDir, tagPath: true),
                database: null,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );
            await task.ExecuteAsync(
                [jpg],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            string dest = Path.Combine(outDir, "2024-06", "photo.jpg");
            File.Exists(dest).Should().BeTrue();
            string[] tags = await GetXmpSubjectAsync(dest);
            tags.Should().BeEmpty();
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_TagPath_NoDuplicateTags()
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        try
        {
            string subDir = Path.Combine(srcDir, "trip");
            Directory.CreateDirectory(subDir);
            string jpg = Path.Combine(subDir, "photo.jpg");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), jpg);
            await SetXmpSubjectAsync(jpg, "trip");
            await SetExifDateAsync(jpg, "2024:06:15 10:00:00");

            ImportTask task = new(
                CreateOptions(outDir, tagPath: true),
                database: null,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );
            await task.ExecuteAsync(
                [jpg],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            string dest = Path.Combine(outDir, "2024-06", "photo.jpg");
            string[] tags = await GetXmpSubjectAsync(dest);
            tags.Where(t => t == "trip").Should().HaveCount(1);
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
        }
    }

    [Theory]
    [InlineData("true")]
    [InlineData("False")]
    public async Task ExecuteAsync_OnlyTagIsABoolean_ImportsTheFile(string tag)
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        try
        {
            string jpg = Path.Combine(srcDir, "photo.jpg");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), jpg);
            await SetXmpSubjectAsync(jpg, tag);
            await SetExifDateAsync(jpg, "2024:06:15 10:00:00");

            ImportTask task = new(
                CreateOptions(outDir),
                database: null,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );
            await task.ExecuteAsync(
                [jpg],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            File.Exists(Path.Combine(outDir, "2024-06", "photo.jpg")).Should().BeTrue();
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_TagPath_PreservesExistingTags()
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        try
        {
            string subDir = Path.Combine(srcDir, "newdir");
            Directory.CreateDirectory(subDir);
            string jpg = Path.Combine(subDir, "photo.jpg");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), jpg);
            await SetXmpSubjectAsync(jpg, "existingtag");
            await SetExifDateAsync(jpg, "2024:06:15 10:00:00");

            ImportTask task = new(
                CreateOptions(outDir, tagPath: true),
                database: null,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );
            await task.ExecuteAsync(
                [jpg],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            string dest = Path.Combine(outDir, "2024-06", "photo.jpg");
            string[] tags = await GetXmpSubjectAsync(dest);
            tags.Should().Contain("existingtag");
            tags.Should().Contain("newdir");
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_TagPath_False_DoesNotAddTags()
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        try
        {
            string subDir = Path.Combine(srcDir, "vacation");
            Directory.CreateDirectory(subDir);
            string jpg = Path.Combine(subDir, "photo.jpg");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), jpg);
            await SetExifDateAsync(jpg, "2024:06:15 10:00:00");

            ImportTask task = new(
                CreateOptions(outDir),
                database: null,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );
            await task.ExecuteAsync(
                [jpg],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            string dest = Path.Combine(outDir, "2024-06", "photo.jpg");
            string[] tags = await GetXmpSubjectAsync(dest);
            tags.Should().NotContain("vacation");
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_TagPath_DryRun_NoTagsApplied()
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        try
        {
            string subDir = Path.Combine(srcDir, "vacation");
            Directory.CreateDirectory(subDir);
            string jpg = Path.Combine(subDir, "photo.jpg");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), jpg);
            await SetExifDateAsync(jpg, "2024:06:15 10:00:00");

            ImportTask task = new(
                CreateOptions(outDir, dryRun: true, tagPath: true),
                database: null,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );
            (
                int organized,
                int ignored,
                int skipped,
                int skipDbSkipped,
                int trashSkipped,
                int invalid,
                int failed,
                int deletedDirs
            ) = await task.ExecuteAsync(
                [jpg],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            organized.Should().Be(1);
            Directory.GetFiles(outDir, "*", SearchOption.AllDirectories).Should().BeEmpty();
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
        }
    }

    internal static async Task<string> ReadTagAsync(string filePath, string tag)
    {
        BufferedCommandResult result = await Cli.Wrap("exiftool")
            .WithArguments(["-use", "MWG", "-s3", "-sep", ",", $"-{tag}", filePath])
            .WithValidation(CommandResultValidation.None)
            .ExecuteBufferedAsync(TestContext.Current.CancellationToken);
        return result.StandardOutput.Trim();
    }

    // Reads the fields in the order Immich does, with the keyword rules it turns on.
    internal static async Task<string[]> GetShownTagsAsync(string filePath)
    {
        foreach (string field in (string[])["TagsList", "HierarchicalSubject", "Keywords"])
        {
            string[] values = (await ReadTagAsync(filePath, field)).Split(
                ',',
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
            );
            if (values.Length > 0)
            {
                return values;
            }
        }
        return [];
    }

    [Theory]
    [InlineData("Old,New,A/B", "-XMP:Subject=Old")]
    [InlineData("Old,New,A|B", "-XMP:HierarchicalSubject=Old", "-XMP:Subject=Old")]
    [InlineData("P|Old,New,A|B", "-XMP:HierarchicalSubject=P|Old")]
    [InlineData("P/Old,New,A/B", "-XMP:TagsList=P/Old", "-XMP:HierarchicalSubject=P|Old")]
    [InlineData("Old,New,A/B", "-IPTC:Keywords=Old")]
    [InlineData("2024,New,A/B", "-IPTC:Keywords=2024", "-IPTCDigest=new")]
    [InlineData(
        "Old,New,A/B",
        "-IPTC:Keywords=Old",
        "-IPTCDigest=00000000000000000000000000000000"
    )]
    [InlineData(
        "Old,New,A/B",
        "-IPTC:Keywords=Old",
        "-XMP:Subject=Stale",
        "-IPTCDigest=00000000000000000000000000000000"
    )]
    [InlineData(
        "Old,New,A/B",
        "-IPTC:City=Somewhere",
        "-XMP:Subject=Old",
        "-IPTCDigest=00000000000000000000000000000000"
    )]
    [InlineData(
        "Old,New,A/B",
        "-IPTC:City=Somewhere",
        "-XMP-pdf:Keywords=Old",
        "-IPTCDigest=00000000000000000000000000000000"
    )]
    [InlineData("Old,New,A/B", "-XMP-pdf:Keywords=Old")]
    [InlineData("New,A/B", "-Artist=Someone")]
    public async Task ExecuteAsync_Tags_ShowBesideTheExistingOnes(
        string expected,
        params string[] existing
    )
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        try
        {
            string jpg = Path.Combine(srcDir, "photo.jpg");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), jpg);
            await SetExifDateAsync(jpg, "2024:06:15 10:00:00");
            await TempDirectoryFixture.TagAsync(jpg, existing);

            string dest = await ImportWithTagsAsync(jpg, srcDir, outDir, "New,A/B,New");

            (await GetShownTagsAsync(dest)).Should().Equal(expected.Split(','));
            string[] subjects = await GetXmpSubjectAsync(dest);
            subjects.Should().Contain(["New", "A/B"]).And.OnlyHaveUniqueItems();
            const string Stale = "00000000000000000000000000000000";
            bool wasStale = existing.Contains($"-IPTCDigest={Stale}");
            bool hadTagsList = existing.Any(tag =>
                tag.StartsWith("-XMP:TagsList", StringComparison.Ordinal)
            );
            ((await ReadTagAsync(dest, "XMP:TagsList")).Length > 0)
                .Should()
                .Be(hadTagsList || wasStale);
            (await ReadTagAsync(dest, "IPTCDigest"))
                .Should()
                .Be(
                    wasStale ? Stale
                    : existing.Contains("-IPTCDigest=new")
                        ? await ReadTagAsync(dest, "CurrentIPTCDigest")
                    : string.Empty
                );
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
        }
    }

    [Theory]
    [InlineData(TempDirectoryFixture.SmallJpegFile, "-IPTC:Keywords=Stale")]
    [InlineData(TempDirectoryFixture.SmallJpegFile, "-IPTC:City=Somewhere")]
    [InlineData(TempDirectoryFixture.DngV14File, "-IPTC:Keywords=Stale")]
    public async Task ExecuteAsync_TagsWithADate_ShowBesideTheExistingOnes(string name, string iptc)
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        try
        {
            string photo = Path.Combine(srcDir, name);
            File.Copy(fixture.SourceFile(name), photo);
            await TempDirectoryFixture.TagAsync(
                photo,
                iptc,
                "-IPTC:DateCreated=2001:02:03",
                "-XMP:Subject=Old"
            );
            // ExifTool's own "new" value does not match in a TIFF, where it pads the block afterwards.
            string digest = await ReadTagAsync(photo, "CurrentIPTCDigest");
            await TempDirectoryFixture.TagAsync(photo, $"-IPTCDigest={digest}");
            (await GetShownTagsAsync(photo)).Should().Equal("Old");

            string dest = await ImportWithTagsAsync(
                photo,
                srcDir,
                outDir,
                "New",
                new DateTime(2024, 6, 15)
            );

            (await GetShownTagsAsync(dest)).Should().Equal("Old", "New");
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
        }
    }

    // Clearing the only IPTC field removes the IPTC block, and its stored digest then says nothing.
    [Theory]
    [InlineData(TempDirectoryFixture.SmallJpegFile, "-IPTC:City=Somewhere")]
    [InlineData(TempDirectoryFixture.SmallJpegFile, "-IPTC:TimeCreated=10:11:12+02:00")]
    [InlineData(TempDirectoryFixture.TiffFile, "-IPTC:City=Somewhere")]
    [InlineData(TempDirectoryFixture.DngV14File, "-IPTC:City=Somewhere")]
    [InlineData(TempDirectoryFixture.DngV14File, "-IPTC:TimeCreated=10:11:12+02:00")]
    public async Task ExecuteAsync_DateAlone_KeepsTheShownTags(string name, string iptc)
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        try
        {
            string photo = Path.Combine(srcDir, name);
            File.Copy(fixture.SourceFile(name), photo);
            await TempDirectoryFixture.TagAsync(
                photo,
                iptc,
                "-IPTC:DateCreated=2001:02:03",
                "-XMP:Subject=Old"
            );
            await TempDirectoryFixture.TagAsync(photo, "-IPTCDigest<CurrentIPTCDigest");
            (await GetShownTagsAsync(photo)).Should().Equal("Old");

            string dest = await ImportWithTagsAsync(
                photo,
                srcDir,
                outDir,
                null,
                new DateTime(2024, 6, 15)
            );

            (await ReadTagAsync(dest, "IPTC:DateCreated")).Should().BeEmpty();
            (await GetShownTagsAsync(dest)).Should().Equal("Old");
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
        }
    }

    // A refreshed digest would hide the newer IPTC values.
    [Theory]
    [InlineData(null, "Newer")]
    [InlineData("New", "Newer,New")]
    public async Task ExecuteAsync_StaleDigest_KeepsTheNewerIptcValues(
        string? tags,
        string expected
    )
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        try
        {
            string jpg = Path.Combine(srcDir, "photo.jpg");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), jpg);
            await TempDirectoryFixture.TagAsync(
                jpg,
                "-IPTC:Keywords=Newer",
                "-IPTC:Caption-Abstract=Newer caption",
                "-IPTC:DateCreated=2001:02:03",
                "-XMP:Description=Old caption",
                "-XMP:Subject=Old",
                "-IPTCDigest=00000000000000000000000000000000"
            );
            (await GetShownTagsAsync(jpg)).Should().Equal("Newer");

            string dest = await ImportWithTagsAsync(
                jpg,
                srcDir,
                outDir,
                tags,
                new DateTime(2024, 6, 15)
            );

            (await GetShownTagsAsync(dest)).Should().Equal(expected.Split(','));
            (await ReadTagAsync(dest, "MWG:Description")).Should().Be("Newer caption");
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
        }
    }

    [Theory]
    [InlineData(TempDirectoryFixture.SmallJpegFile, "Caf\u00e9", "Old,Caf\u00e9", true)]
    [InlineData(TempDirectoryFixture.TiffFile, "Caf\u00e9", "Old,Caf\u00e9", true)]
    [InlineData(TempDirectoryFixture.DngV14File, "Caf\u00e9", "Old,Caf\u00e9", true)]
    [InlineData(TempDirectoryFixture.SmallJpegFile, "Caf\u00e9,New", "Old,New", false)]
    [InlineData(
        TempDirectoryFixture.SmallJpegFile,
        "a123456789b123456789c123456789d123456789e123456789f123456789g123,Longer a123456789b123456789c123456789d123456789e123456789f123456789",
        "Old,a123456789b123456789c123456789d123456789e123456789f123456789g123",
        true
    )]
    public async Task ExecuteAsync_Tags_JoinTheIptcKeywordsThatCanHoldThem(
        string name,
        string tags,
        string expected,
        bool isUtf8
    )
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        try
        {
            string photo = Path.Combine(srcDir, name);
            File.Copy(fixture.SourceFile(name), photo);
            await SetExifDateAsync(photo, "2024:06:15 10:00:00");
            await TempDirectoryFixture.TagAsync(
                photo,
                $"-IPTC:CodedCharacterSet={(isUtf8 ? "UTF8" : string.Empty)}",
                "-IPTC:Keywords=Old",
                "-XMP:Subject=Old"
            );
            await TempDirectoryFixture.TagAsync(photo, "-IPTCDigest<CurrentIPTCDigest");

            string dest = await ImportWithTagsAsync(photo, srcDir, outDir, tags);

            (await ReadTagAsync(dest, "IPTC:Keywords")).Should().Be(expected);
            (await GetShownTagsAsync(dest)).Should().Equal(["Old", .. tags.Split(',')]);
            (await ReadTagAsync(dest, "IPTCDigest"))
                .Should()
                .NotBeEmpty()
                .And.Be(await ReadTagAsync(dest, "CurrentIPTCDigest"));
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_Tags_KeepTheKeywordsOfAVideo()
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        try
        {
            string mp4 = Path.Combine(srcDir, "clip.mp4");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.LiveVideoFile), mp4);
            await TempDirectoryFixture.TagAsync(
                mp4,
                "-Keys:Keywords=Old",
                "-CreateDate=2024:06:15 10:00:00"
            );

            string dest = await ImportWithTagsAsync(mp4, srcDir, outDir, "New");

            (await GetShownTagsAsync(dest)).Should().Equal("Old", "New");
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
        }
    }

    private static async Task<string> ImportWithTagsAsync(
        string source,
        string srcDir,
        string outDir,
        string? tags,
        DateTime? date = null
    )
    {
        ImportTask task = new(
            CreateOptions(outDir, tags: tags, date: date),
            database: null,
            skipDatabase: null,
            trashDatabase: null,
            new()
        );
        _ = await task.ExecuteAsync(
            [source],
            new DirectoryInfo(srcDir),
            TestContext.Current.CancellationToken
        );
        return Path.Combine(outDir, "2024-06", Path.GetFileName(source));
    }

    private static string ExifToolStub(string dir, string output, int exitCode) =>
        TempDirectoryFixture.WriteExifToolStub(
            dir,
            $"for last in \"$@\"; do :; done\ntouch \"$last\"\necho '{output}' >&2\nexit {exitCode}\n"
        );

    internal static async Task<(string jpg, string dest)> CreateTaggedSourceAsync(
        TempDirectoryFixture media,
        string srcDir
    )
    {
        string subDir = Path.Combine(srcDir, "album");
        Directory.CreateDirectory(subDir);
        string jpg = Path.Combine(subDir, "photo.jpg");
        File.Copy(media.SourceFile(TempDirectoryFixture.SmallJpegFile), jpg);
        await SetExifDateAsync(jpg, "2024:06:15 10:00:00");
        return (jpg, Path.Combine("2024-06", "photo.jpg"));
    }

    [Theory]
    [InlineData(1, "Error: stub write failure")]
    [InlineData(0, "Error: stub write failure")]
    public async Task ExecuteAsync_TagWriteFails_CountsFailedAndRemovesCopy(
        int exitCode,
        string output
    )
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        string dbPath = TempDb();
        try
        {
            string stub = ExifToolStub(srcDir, output, exitCode);
            (string jpg, string dest) = await CreateTaggedSourceAsync(fixture, srcDir);

            await using Database db = new(dbPath);
            await db.InitializeAsync(TestContext.Current.CancellationToken);
            ImportTask task = new(
                CreateOptions(outDir, tagPath: true, tags: "extra"),
                database: db,
                skipDatabase: null,
                trashDatabase: null,
                new()
            )
            {
                ExifToolCommand = stub,
            };
            (int organized, _, _, _, _, _, int failed, _) = await task.ExecuteAsync(
                [jpg],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            organized.Should().Be(0);
            failed.Should().Be(1);
            File.Exists(jpg).Should().BeTrue();
            File.Exists(Path.Combine(outDir, dest)).Should().BeFalse();
            (await db.GetByPathAsync(jpg, TestContext.Current.CancellationToken)).Should().BeNull();
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
            File.Delete(dbPath);
        }
    }

    // A write ExifTool could not apply exits 0 and reports the file as unchanged.
    private static string UnchangedWriteStub(string dir) =>
        TempDirectoryFixture.WriteExifToolStub(
            dir,
            "echo '    0 image files updated'\necho '    1 image files unchanged'\nexit 0\n"
        );

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_TagWriteUnchanged_CountsFailed(bool move)
    {
        string srcDir = TempDir();
        string stubDir = TempDir();
        string outDir = TempDir();
        string dbPath = TempDb();
        try
        {
            string stub = UnchangedWriteStub(stubDir);
            (string jpg, string dest) = await CreateTaggedSourceAsync(fixture, srcDir);

            await using Database db = new(dbPath);
            await db.InitializeAsync(TestContext.Current.CancellationToken);
            ImportTask task = new(
                CreateOptions(outDir, move: move, tags: "extra"),
                database: db,
                skipDatabase: null,
                trashDatabase: null,
                new()
            )
            {
                ExifToolCommand = stub,
            };
            (int organized, _, _, _, _, _, int failed, _) = await task.ExecuteAsync(
                [jpg],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            // A copy is removed with no row, and a moved file stays with its row.
            organized.Should().Be(0);
            failed.Should().Be(1);
            File.Exists(jpg).Should().Be(!move);
            File.Exists(Path.Combine(outDir, dest)).Should().Be(move);
            FileRecord? row = await db.GetByPathAsync(jpg, TestContext.Current.CancellationToken);
            (row is not null).Should().Be(move);
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(stubDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
            File.Delete(dbPath);
        }
    }

    [Fact]
    public async Task ExecuteAsync_DateWriteUnchanged_CountsFailedAndRemovesCopy()
    {
        string srcDir = TempDir();
        string stubDir = TempDir();
        string outDir = TempDir();
        try
        {
            string stub = UnchangedWriteStub(stubDir);
            string datedDir = Path.Combine(srcDir, "2021", "05", "02");
            Directory.CreateDirectory(datedDir);
            string jpg = Path.Combine(datedDir, "photo.jpg");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), jpg);

            ImportTask task = new(
                CreateOptions(outDir, datePath: true),
                database: null,
                skipDatabase: null,
                trashDatabase: null,
                new()
            )
            {
                ExifToolCommand = stub,
            };
            (int organized, _, _, _, _, _, int failed, _) = await task.ExecuteAsync(
                [jpg],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            organized.Should().Be(0);
            failed.Should().Be(1);
            File.Exists(jpg).Should().BeTrue();
            File.Exists(Path.Combine(outDir, "2021-05", "photo.jpg")).Should().BeFalse();
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(stubDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_TagWriteSucceeds_CountsImported()
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        try
        {
            (string jpg, string dest) = await CreateTaggedSourceAsync(fixture, srcDir);

            ImportTask task = new(
                CreateOptions(outDir, tagPath: true, tags: "extra"),
                database: null,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );
            (int organized, _, _, _, _, _, int failed, _) = await task.ExecuteAsync(
                [jpg],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            organized.Should().Be(1);
            failed.Should().Be(0);
            string[] tags = await GetXmpSubjectAsync(Path.Combine(outDir, dest));
            tags.Should().BeEquivalentTo(["album", "extra"]);
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_TagWriteFailsOnMove_KeepsMovedFileWithSourceTime()
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        try
        {
            string stub = ExifToolStub(srcDir, "Error: stub write failure", 1);
            (string jpg, string dest) = await CreateTaggedSourceAsync(fixture, srcDir);
            DateTime sourceTime = new(2020, 3, 4, 5, 6, 7, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(jpg, sourceTime);

            ImportTask task = new(
                CreateOptions(outDir, move: true, tagPath: true),
                database: null,
                skipDatabase: null,
                trashDatabase: null,
                new()
            )
            {
                ExifToolCommand = stub,
            };
            (int organized, _, _, _, _, _, int failed, _) = await task.ExecuteAsync(
                [jpg],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            organized.Should().Be(0);
            failed.Should().Be(1);
            File.Exists(jpg).Should().BeFalse();
            File.GetLastWriteTimeUtc(Path.Combine(outDir, dest)).Should().Be(sourceTime);
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_TagWriteFailsOnMoveWithDatabase_RecordsKeptFileSoACopySkips()
    {
        string srcDir = TempDir();
        string otherDir = TempDir();
        string outDir = TempDir();
        string dbPath = TempDb();
        try
        {
            string stub = ExifToolStub(otherDir, "Error: stub write failure", 1);
            (string jpg, string dest) = await CreateTaggedSourceAsync(fixture, srcDir);
            string copy = Path.Combine(otherDir, "photo.jpg");
            File.Copy(jpg, copy);
            (string sha256, _) = await Database.ComputeHashesAsync(
                jpg,
                TestContext.Current.CancellationToken
            );

            await using Database db = new(dbPath);
            await db.InitializeAsync(TestContext.Current.CancellationToken);
            ImportTask moveTask = new(
                CreateOptions(outDir, move: true, tags: "extra"),
                database: db,
                skipDatabase: null,
                trashDatabase: null,
                new()
            )
            {
                ExifToolCommand = stub,
            };
            (int moved, _, _, _, _, _, int moveFailed, _) = await moveTask.ExecuteAsync(
                [jpg],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            moved.Should().Be(0);
            moveFailed.Should().Be(1);
            File.Exists(Path.Combine(outDir, dest)).Should().BeTrue();
            FileRecord? row = await db.GetByPathAsync(jpg, TestContext.Current.CancellationToken);
            row.Should().NotBeNull();
            row.Sha256.Should().Be(sha256);

            ImportTask copyTask = new(
                CreateOptions(outDir),
                database: db,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );
            (int copied, _, int skipped, _, _, _, int copyFailed, _) = await copyTask.ExecuteAsync(
                [copy],
                new DirectoryInfo(otherDir),
                TestContext.Current.CancellationToken
            );

            copied.Should().Be(0);
            skipped.Should().Be(1);
            copyFailed.Should().Be(0);
            Directory.GetFiles(outDir, "*", SearchOption.AllDirectories).Should().HaveCount(1);
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(otherDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
            File.Delete(dbPath);
        }
    }

    [Fact]
    public async Task ExecuteAsync_TagWriteFailsOnMoveWithDatabase_SkipsAMatchWaitingInTheRun()
    {
        string srcDir = TempDir();
        string otherDir = TempDir();
        string outDir = TempDir();
        string dbPath = TempDb();
        try
        {
            // The slow failing write keeps the claim held while the matching file waits on it
            string stub = TempDirectoryFixture.WriteExifToolStub(
                otherDir,
                "sleep 2\necho 'Error: stub write failure' >&2\nexit 1\n"
            );
            (string jpg, _) = await CreateTaggedSourceAsync(fixture, srcDir);
            string copy = Path.Combine(otherDir, "photo.jpg");
            File.Copy(jpg, copy);

            await using Database db = new(dbPath);
            await db.InitializeAsync(TestContext.Current.CancellationToken);
            ImportTask task = new(
                CreateOptions(outDir, move: true, tags: "extra", threads: 2),
                database: db,
                skipDatabase: null,
                trashDatabase: null,
                new()
            )
            {
                ExifToolCommand = stub,
            };
            (int organized, _, int skipped, _, _, _, int failed, _) = await task.ExecuteAsync(
                [jpg, copy],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            organized.Should().Be(0);
            failed.Should().Be(1);
            skipped.Should().Be(1);
            Directory.GetFiles(outDir, "*", SearchOption.AllDirectories).Should().HaveCount(1);
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(otherDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
            File.Delete(dbPath);
        }
    }

    [Fact]
    public async Task ExecuteAsync_RowWriteFailsOnMove_SkipsAMatchWaitingInTheRun()
    {
        string srcDir = TempDir();
        string otherDir = TempDir();
        string outDir = TempDir();
        string dbPath = TempDb();
        try
        {
            string stub = TempDirectoryFixture.WriteExifToolStub(otherDir, "sleep 2\nexit 0\n");
            (string jpg, _) = await CreateTaggedSourceAsync(fixture, srcDir);
            string copy = Path.Combine(otherDir, "photo.jpg");
            File.Copy(jpg, copy);
            await using (Database writable = new(dbPath))
            {
                await writable.InitializeAsync(TestContext.Current.CancellationToken);
            }

            await using Database db = new(dbPath, readOnly: true);
            await db.InitializeAsync(TestContext.Current.CancellationToken);
            ImportTask task = new(
                CreateOptions(outDir, move: true, tags: "extra", threads: 2),
                database: db,
                skipDatabase: null,
                trashDatabase: null,
                new()
            )
            {
                ExifToolCommand = stub,
            };
            (int organized, _, int skipped, _, _, _, int failed, _) = await task.ExecuteAsync(
                [jpg, copy],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            organized.Should().Be(0);
            failed.Should().Be(1);
            skipped.Should().Be(1);
            Directory.GetFiles(outDir, "*", SearchOption.AllDirectories).Should().HaveCount(1);
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(otherDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
            File.Delete(dbPath);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_RowWriteFailsOnCopy_RemovesCopy(bool cachedRow)
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        string dbPath = TempDb();
        try
        {
            (string jpg, string dest) = await CreateTaggedSourceAsync(fixture, srcDir);
            await using (Database writable = new(dbPath))
            {
                await writable.InitializeAsync(TestContext.Current.CancellationToken);
                if (cachedRow)
                {
                    await writable.InsertAsync(
                        new FileRecord(jpg, "stale", "stale", 1, 1, false),
                        TestContext.Current.CancellationToken
                    );
                }
            }

            // A read-only open makes the row write throw a SqliteException, not an IOException
            await using Database db = new(dbPath, readOnly: true);
            await db.InitializeAsync(TestContext.Current.CancellationToken);
            ImportTask task = new(
                CreateOptions(outDir),
                database: db,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );
            (int organized, _, _, _, _, _, int failed, _) = await task.ExecuteAsync(
                [jpg],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            organized.Should().Be(0);
            failed.Should().Be(1);
            File.Exists(jpg).Should().BeTrue();
            File.Exists(Path.Combine(outDir, dest)).Should().BeFalse();
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
            File.Delete(dbPath);
        }
    }

    [Theory]
    [InlineData(0, "    1 image files updated", "", false)]
    [InlineData(0, "    1 image files updated", "Warning: [minor] Ignored empty value", false)]
    [InlineData(1, "    0 image files updated", "", true)]
    [InlineData(0, "", "Error: File not found - photo.jpg", true)]
    [InlineData(0, "Error: Not a valid JPEG", "", true)]
    public void IsWriteFailure_ReadsExitCodeAndErrorLines(
        int exitCode,
        string standardOutput,
        string standardError,
        bool expected
    ) =>
        MediaUtilities
            .IsWriteFailure(exitCode, standardOutput, standardError)
            .Should()
            .Be(expected);

    [Theory]
    [InlineData("    1 image files updated", false)]
    [InlineData("    0 image files updated\n    1 image files unchanged", true)]
    [InlineData("    0 image files updated\r\n    1 image files unchanged\r\n", true)]
    [InlineData("    1 image files updated\n    0 image files unchanged", false)]
    [InlineData("", false)]
    public void IsWriteUnchanged_ReadsUnchangedCount(string standardOutput, bool expected) =>
        MediaUtilities.IsWriteUnchanged(standardOutput).Should().Be(expected);

    [Fact]
    public async Task WriteExifToolAsync_UnchangedWrite_FailsOnlyWhenAsked()
    {
        string stubDir = TempDir();
        try
        {
            string stub = UnchangedWriteStub(stubDir);
            string file = Path.Combine(stubDir, "photo.jpg");
            CancellationToken ct = TestContext.Current.CancellationToken;

            // Process leaves the flag off, so an unchanged write succeeds there.
            (
                await MediaUtilities.WriteExifToolAsync(
                    stub,
                    file,
                    _ => { },
                    false,
                    CancellationToken.None,
                    ct
                )
            )
                .Should()
                .BeNull();
            (
                await MediaUtilities.TrySetCreateDateAsync(
                    "2021:05:02 00:00:00",
                    file,
                    stub,
                    false,
                    CancellationToken.None,
                    ct
                )
            )
                .Should()
                .BeNull();
            (
                await MediaUtilities.WriteExifToolAsync(
                    stub,
                    file,
                    _ => { },
                    true,
                    CancellationToken.None,
                    ct
                )
            )
                .Should()
                .Contain("1 image files unchanged");
            (
                await MediaUtilities.TrySetCreateDateAsync(
                    "2021:05:02 00:00:00",
                    file,
                    stub,
                    true,
                    CancellationToken.None,
                    ct
                )
            )
                .Should()
                .Contain("1 image files unchanged");
        }
        finally
        {
            Directory.Delete(stubDir, recursive: true);
        }
    }

    [Fact]
    public void RemoveTemporaryFile_ReadOnlyCopy_IsRemoved()
    {
        string dir = TempDir();
        try
        {
            string copy = Path.Combine(dir, "copy.jpg");
            Touch(copy);
            File.SetAttributes(copy, File.GetAttributes(copy) | FileAttributes.ReadOnly);

            MediaUtilities.RemoveTemporaryFile(copy);

            File.Exists(copy).Should().BeFalse();
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(dir);
        }
    }

    [Theory]
    [InlineData("a.mp4", "2021:05:02 20:01:52+02:00", "-QuickTime:CreateDate=2021:05:02 18:01:52")]
    [InlineData("a.mov", "2021:05:02 23:01:52-08:00", "-QuickTime:CreateDate=2021:05:03 07:01:52")]
    [InlineData("a.mp4", "2021:05:02 20:01:52.5Z", "-QuickTime:CreateDate=2021:05:02 20:01:52")]
    [InlineData("a.mp4", "2021:05:02 20:01:52", "-QuickTime:CreateDate=2021:05:02 20:01:52")]
    [InlineData(
        "a.mov",
        "2021:05:02 23:01:52-08:00",
        "-Keys:CreationDate=2021:05:02 23:01:52-08:00"
    )]
    [InlineData("a.jpg", "2021:05:02 20:01:52+00:00", "-EXIF:OffsetTimeOriginal=+00:00")]
    [InlineData("a.jpg", "2021:05:02 20:01:52Z", "-EXIF:OffsetTimeDigitized=+00:00")]
    [InlineData("a.jpg", "2021:05:02 20:01:52-03:30", "-EXIF:OffsetTimeOriginal=-03:30")]
    [InlineData("a.gif", "2021:05:02 20:01:52+00:00", "-XMP:CreateDate=2021:05:02 20:01:52+00:00")]
    [InlineData("a.mp4", "1965:07:14 00:00:00", "-QuickTime:CreateDate=0000:00:00 00:00:00")]
    [InlineData("a.mp4", "1965:07:14 00:00:00", "-XMP:DateTimeOriginal=1965:07:14 00:00:00")]
    [InlineData("a.mov", "1890:07:14 10:00:00+02:00", "-XMP:CreateDate=1890:07:14 10:00:00+02:00")]
    [InlineData("a.mp4", "1965:07:14 10:00:00Z", "-XMP:CreateDate=1965:07:14 10:00:00Z")]
    [InlineData("a.mp4", "1970:01:01 00:00:00", "-XMP:CreateDate=1970:01:01 00:00:00")]
    [InlineData("a.mp4", "1970:01:01 00:00:01", "-QuickTime:CreateDate=1970:01:01 00:00:01")]
    public void CreateDateOptions_KeepsTheInstant(string file, string date, string expected) =>
        CreateDateCommandLine(file, date)
            .Should()
            .Contain($" {Cli.Wrap("exiftool").WithArguments([expected]).Arguments} ");

    [Theory]
    [InlineData("a.jpg", "2021:05:02 20:01:52")]
    [InlineData("a.gif", "2021:05:02 20:01:52+00:00")]
    [InlineData("a.mp4", "2021:05:02 20:01:52+02:00")]
    public void CreateDateOptions_WithoutAnExifOffset_WritesNone(string file, string date) =>
        CreateDateCommandLine(file, date).Should().NotContain("OffsetTime");

    [Theory]
    [InlineData("a.mp4", "2021:05:02 20:01:52")]
    [InlineData("a.mp4", "2021:05:02 20:01:52Z")]
    [InlineData("a.mov", "2021:05:02 20:01:52+00:00")]
    [InlineData("a.jpg", "2021:05:02 20:01:52+02:00")]
    public void CreateDateOptions_WithoutALocalVideoDate_WritesNoCreationDate(
        string file,
        string date
    ) => CreateDateCommandLine(file, date).Should().NotContain("CreationDate");

    // A date left in any of these would read back 66 years late.
    [Fact]
    public void CreateDateOptions_ReplacedOldVideoDate_ClearsEveryQuickTimeDate()
    {
        string commandLine = CreateDateCommandLine("a.mp4", "1965:07:14 00:00:00", replace: true);

        foreach (
            string tag in new[] { "CreateDate", "ModifyDate", "TrackCreateDate", "MediaCreateDate" }
        )
        {
            commandLine.Should().Contain($"\"-QuickTime:{tag}=0000:00:00 00:00:00\"");
        }
        commandLine.Should().NotContain("-QuickTime:CreateDate=1965");
    }

    // Padded with spaces, so an assertion can match one whole argument.
    private static string CreateDateCommandLine(string file, string date, bool replace = false)
    {
        Command command = ExifTool
            .Builder.Create("exiftool")
            .Options(MediaUtilities.CreateDateOptions(date, file, replace: replace))
            .TargetFile(file)
            .Build(useArgumentFile: false);
        return $" {command.Arguments} ";
    }

    // -- datePath: missing EXIF date inferred from path -----------------------

    [Theory]
    [InlineData("20210502_030000000_iOS.jpg", "2021:05:02 03:00:00", "+00:00")]
    [InlineData("20210502_030000.jpg", "2021:05:02 03:00:00", "")]
    public async Task ExecuteAsync_DatePath_WritesTheOffsetOnlyForAnIosName(
        string name,
        string expectedDate,
        string expectedOffset
    )
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        try
        {
            string jpg = Path.Combine(srcDir, name);
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), jpg);

            ImportTask task = new(
                CreateOptions(outDir, datePath: true),
                database: null,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );
            (int organized, _, _, _, _, _, int failed, _) = await task.ExecuteAsync(
                [jpg],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            organized.Should().Be(1);
            failed.Should().Be(0);
            string dest = Path.Combine(outDir, "2021-05", name);
            BufferedCommandResult tags = await Cli.Wrap("exiftool")
                .WithArguments([
                    "-s3",
                    "-f",
                    "-EXIF:DateTimeOriginal",
                    "-EXIF:CreateDate",
                    "-EXIF:OffsetTimeOriginal",
                    "-EXIF:OffsetTimeDigitized",
                    dest,
                ])
                .ExecuteBufferedAsync(TestContext.Current.CancellationToken);
            string offset = expectedOffset.Length == 0 ? "-" : expectedOffset;
            tags.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Trim())
                .Should()
                .Equal(expectedDate, expectedDate, offset, offset);
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_DateWriteFails_CountsFailedAndRemovesCopy()
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        try
        {
            string stub = ExifToolStub(srcDir, "Error: stub write failure", 1);
            string datedDir = Path.Combine(srcDir, "2021", "05", "02");
            Directory.CreateDirectory(datedDir);
            string jpg = Path.Combine(datedDir, "photo.jpg");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), jpg);

            ImportTask task = new(
                CreateOptions(outDir, datePath: true),
                database: null,
                skipDatabase: null,
                trashDatabase: null,
                new()
            )
            {
                ExifToolCommand = stub,
            };
            (int organized, _, _, _, _, _, int failed, _) = await task.ExecuteAsync(
                [jpg],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            organized.Should().Be(0);
            failed.Should().Be(1);
            File.Exists(jpg).Should().BeTrue();
            File.Exists(Path.Combine(outDir, "2021-05", "photo.jpg")).Should().BeFalse();
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_DatePath_DateInferredFromPath_SetsExifDateAndOrganizesCorrectly()
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        try
        {
            string datedDir = Path.Combine(srcDir, "2021", "05", "02");
            Directory.CreateDirectory(datedDir);
            string jpg = Path.Combine(datedDir, "photo.jpg");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), jpg);

            ImportTask task = new(
                CreateOptions(outDir, datePath: true),
                database: null,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );
            (
                int organized,
                int ignored,
                int skipped,
                int skipDbSkipped,
                int trashSkipped,
                int invalid,
                int failed,
                int deletedDirs
            ) = await task.ExecuteAsync(
                [jpg],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            organized.Should().Be(1);
            failed.Should().Be(0);
            string dest = Path.Combine(outDir, "2021-05", "photo.jpg");
            File.Exists(dest).Should().BeTrue();
            ExifToolJson? meta = await MediaUtilities.GetExifToolJsonAsync(
                dest,
                killToken: CancellationToken.None,
                cancellationToken: TestContext.Current.CancellationToken
            );
            meta!.IsDateSet().Should().BeTrue();
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
        }
    }

    [Theory]
    [InlineData("2001/in", "", "0001-01", "-")]
    [InlineData("2009-01-02/in", "", "0001-01", "-")]
    [InlineData("2009/01/02/in", "", "0001-01", "-")]
    [InlineData("2001", "", "0001-01", "-")]
    [InlineData("2009-01-02", "sub", "0001-01", "-")]
    [InlineData("2009-01-02/in", "2021", "2021-01", "2021:01:01 00:00:00")]
    [InlineData("2001/in", "2021-05-02", "2021-05", "2021:05:02 00:00:00")]
    public async Task ExecuteAsync_DatePath_ReadsOnlyFoldersBelowThePath(
        string pathFolder,
        string subFolder,
        string expectedFolder,
        string expectedDate
    )
    {
        string workDir = TempDir();
        string outDir = TempDir();
        try
        {
            string srcDir = Path.Combine(workDir, pathFolder);
            string dir = Directory.CreateDirectory(Path.Combine(srcDir, subFolder)).FullName;
            string jpg = Path.Combine(dir, "photo.jpg");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), jpg);

            ImportTask task = new(
                CreateOptions(outDir, datePath: true),
                database: null,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );
            (int organized, _, _, _, _, _, int failed, _) = await task.ExecuteAsync(
                [jpg],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            organized.Should().Be(1);
            failed.Should().Be(0);
            string dest = Path.Combine(outDir, expectedFolder, "photo.jpg");
            BufferedCommandResult tags = await Cli.Wrap("exiftool")
                .WithArguments(["-s3", "-f", "-EXIF:DateTimeOriginal", dest])
                .ExecuteBufferedAsync(TestContext.Current.CancellationToken);
            tags.StandardOutput.Trim().Should().Be(expectedDate);
        }
        finally
        {
            Directory.Delete(workDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_DatePath_ThreeGp_SetsQuickTimeDate()
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        try
        {
            string datedDir = Path.Combine(srcDir, "2021", "05", "02");
            Directory.CreateDirectory(datedDir);
            string clip = Path.Combine(datedDir, "clip.3gp");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.ThreeGpFile), clip);
            ExifToolJson? source = await MediaUtilities.GetExifToolJsonAsync(
                clip,
                killToken: CancellationToken.None,
                cancellationToken: TestContext.Current.CancellationToken
            );
            source!.IsDateSet().Should().BeFalse();

            ImportTask task = new(
                CreateOptions(outDir, datePath: true),
                database: null,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );
            (int organized, _, _, _, _, _, int failed, _) = await task.ExecuteAsync(
                [clip],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            organized.Should().Be(1);
            failed.Should().Be(0);
            string dest = Path.Combine(outDir, "2021-05", "clip.3gp");
            ExifToolJson? meta = await MediaUtilities.GetExifToolJsonAsync(
                dest,
                killToken: CancellationToken.None,
                cancellationToken: TestContext.Current.CancellationToken
            );
            meta!.QuickTimeCreateDate.Should().Be("2021:05:02 00:00:00");
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
        }
    }

    [Theory]
    [InlineData("2020:01:02 03:04:05+02:00", false)]
    [InlineData("2020:01:02 03:04:05.25-08:00", false)]
    [InlineData("2020:01:02 03:04:05+02:00", true)]
    public async Task ExecuteAsync_DateWithOffsetOrSubSeconds_FilesUnderRecordedDate(
        string xmpDate,
        bool datePath
    )
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        try
        {
            string datedDir = Path.Combine(srcDir, "2021", "05", "02");
            Directory.CreateDirectory(datedDir);
            string jpg = Path.Combine(datedDir, "photo.jpg");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), jpg);
            _ = await Cli.Wrap("exiftool")
                .WithArguments(["-overwrite_original", $"-XMP:CreateDate={xmpDate}", jpg])
                .ExecuteBufferedAsync(TestContext.Current.CancellationToken);

            ImportTask task = new(
                CreateOptions(outDir, datePath: datePath),
                database: null,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );
            (int organized, _, _, _, _, _, int failed, _) = await task.ExecuteAsync(
                [jpg],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            organized.Should().Be(1);
            failed.Should().Be(0);
            File.Exists(Path.Combine(outDir, "2020-01", "photo.jpg")).Should().BeTrue();
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_DatePath_Gif_SetsXmpDate()
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        try
        {
            string datedDir = Path.Combine(srcDir, "2021", "05", "02");
            Directory.CreateDirectory(datedDir);
            string gif = Path.Combine(datedDir, "anim.gif");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.GifFile), gif);
            ExifToolJson? source = await MediaUtilities.GetExifToolJsonAsync(
                gif,
                killToken: CancellationToken.None,
                cancellationToken: TestContext.Current.CancellationToken
            );
            source!.IsDateSet().Should().BeFalse();

            ImportTask task = new(
                CreateOptions(outDir, datePath: true),
                database: null,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );
            (int organized, _, _, _, _, _, int failed, _) = await task.ExecuteAsync(
                [gif],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            organized.Should().Be(1);
            failed.Should().Be(0);
            string dest = Path.Combine(outDir, "2021-05", "anim.gif");
            ExifToolJson? meta = await MediaUtilities.GetExifToolJsonAsync(
                dest,
                killToken: CancellationToken.None,
                cancellationToken: TestContext.Current.CancellationToken
            );
            meta!.XMPCreateDate.Should().Be("2021:05:02 00:00:00");
            BufferedCommandResult original = await Cli.Wrap("exiftool")
                .WithArguments(["-s3", "-XMP:DateTimeOriginal", dest])
                .ExecuteBufferedAsync(TestContext.Current.CancellationToken);
            original.StandardOutput.Trim().Should().Be("2021:05:02 00:00:00");
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_DatePath_FileAlreadyHasDate_DateNotOverwritten()
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        try
        {
            string datedDir = Path.Combine(srcDir, "2021", "05", "02");
            Directory.CreateDirectory(datedDir);
            string jpg = Path.Combine(datedDir, "photo.jpg");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), jpg);
            await SetExifDateAsync(jpg, "2024:06:15 10:00:00");

            ImportTask task = new(
                CreateOptions(outDir, datePath: true),
                database: null,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );
            await task.ExecuteAsync(
                [jpg],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            // EXIF date wins: file organized to 2024-06, not 2021-05
            string dest = Path.Combine(outDir, "2024-06", "photo.jpg");
            File.Exists(dest).Should().BeTrue();
            File.Exists(Path.Combine(outDir, "2021-05", "photo.jpg")).Should().BeFalse();
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_DatePath_False_DateNotSetFromPath()
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        try
        {
            string datedDir = Path.Combine(srcDir, "2021", "05", "02");
            Directory.CreateDirectory(datedDir);
            string jpg = Path.Combine(datedDir, "photo.jpg");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), jpg);

            ImportTask task = new(
                CreateOptions(outDir),
                database: null,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );
            await task.ExecuteAsync(
                [jpg],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            // No date inference: falls back to DateTime.MinValue bucket
            File.Exists(Path.Combine(outDir, "0001-01", "photo.jpg")).Should().BeTrue();
            File.Exists(Path.Combine(outDir, "2021-05", "photo.jpg")).Should().BeFalse();
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_DatePath_DryRun_NoDateWritten()
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        try
        {
            string datedDir = Path.Combine(srcDir, "2021", "05", "02");
            Directory.CreateDirectory(datedDir);
            string jpg = Path.Combine(datedDir, "photo.jpg");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), jpg);

            ImportTask task = new(
                CreateOptions(outDir, dryRun: true, datePath: true),
                database: null,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );
            (
                int organized,
                int ignored,
                int skipped,
                int skipDbSkipped,
                int trashSkipped,
                int invalid,
                int failed,
                int deletedDirs
            ) = await task.ExecuteAsync(
                [jpg],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            organized.Should().Be(1);
            Directory.GetFiles(outDir, "*", SearchOption.AllDirectories).Should().BeEmpty();
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
        }
    }

    [Theory]
    [InlineData("""{"XMP:DateTimeOriginal":1987}""", "1987")]
    [InlineData("""{"PNG:CreationTime":"2026:03:04 10:11:12"}""", "2026:03:04 10:11:12")]
    [InlineData("""{"PNG:CreateDate":"2026:03:04 10:11:12"}""", "2026:03:04 10:11:12")]
    [InlineData("""{"XMP:DateTimeDigitized":1987}""", "1987")]
    [InlineData("""{"XMP:CreationDate":1987}""", "1987")]
    [InlineData("""{"QuickTime:CreationTime":"2026:03:04 10:11:12Z"}""", "2026:03:04 10:11:12Z")]
    [InlineData("""{"IPTC:DigitalCreationDate":"2026:03:04"}""", "2026:03:04")]
    [InlineData("""{"QuickTime:CreationDate":"2026:03:04 10:11:12Z"}""", "2026:03:04 10:11:12Z")]
    [InlineData("""{"QuickTime:ContentCreateDate":2026}""", "2026")]
    [InlineData("""{"QuickTime:DateTimeOriginal":"2026:03:04"}""", "2026:03:04")]
    [InlineData("""{"QuickTime:TrackCreateDate":"2026:03:04 10:11:12"}""", "2026:03:04 10:11:12")]
    [InlineData(
        """{"QuickTime:CreateDate":"0000:00:00 00:00:00","QuickTime:MediaCreateDate":"2026:03:04 10:11:12"}""",
        "2026:03:04 10:11:12"
    )]
    [InlineData(
        """{"EXIF:DateTimeOriginal":"0000:00:00 00:00:00","QuickTime:MediaCreateDate":"0000:00:00 00:00:00"}""",
        null
    )]
    [InlineData("{}", null)]
    public void GetRecordedDateString_FindsADateImportDoesNotUse(string json, string? expected)
    {
        ExifToolJson meta = JsonSerializer.Deserialize(
            json,
            ExifToolJsonContext.Default.ExifToolJson
        )!;

        meta.GetDateString().Should().BeNull();
        meta.GetRecordedDateString().Should().Be(expected);
    }

    // -- date: one creation date for every file -------------------------------

    // Every tag a reader could take a creation date from, in each group that can hold it.
    private static readonly string[] s_otherDates =
    [
        "-EXIF:DateTimeOriginal=2026:03:04 10:11:12",
        "-EXIF:CreateDate=2026:03:04 10:11:12",
        "-EXIF:OffsetTimeOriginal=+02:00",
        "-EXIF:OffsetTimeDigitized=+02:00",
        "-EXIF:SubSecTimeOriginal=55",
        "-EXIF:SubSecTimeDigitized=55",
        "-XMP:DateTimeOriginal=2026:03:04 10:11:12",
        "-XMP:CreateDate=2026:03:04 10:11:12",
        "-XMP:DateCreated=2026:03:04 10:11:12",
        "-XMP-exif:DateTimeDigitized=2026:03:04 10:11:12",
    ];

    private static readonly string[] s_otherIptcDates =
    [
        "-IPTC:DateCreated=2026:03:04",
        "-IPTC:TimeCreated=10:11:12+02:00",
        "-IPTC:DigitalCreationDate=2026:03:04",
        "-IPTC:DigitalCreationTime=10:11:12+02:00",
    ];

    private static readonly string[] s_otherVideoDates =
    [
        "-QuickTime:CreateDate=2026:03:04 10:11:12",
        "-QuickTime:TrackCreateDate=2026:03:04 10:11:12",
        "-QuickTime:MediaCreateDate=2026:03:04 10:11:12",
        "-Keys:CreationDate=2026:03:04 10:11:12+02:00",
        "-ItemList:ContentCreateDate=2026:03:04 10:11:12+02:00",
        "-UserData:DateTimeOriginal=2026:03:04 10:11:12+02:00",
        "-XMP:DateTimeOriginal=2026:03:04 10:11:12",
        "-XMP:CreateDate=2026:03:04 10:11:12",
    ];

    [Theory]
    [InlineData(TempDirectoryFixture.SmallJpegFile, false, "EXIF")]
    [InlineData(TempDirectoryFixture.SmallJpegFile, true, "EXIF")]
    [InlineData(TempDirectoryFixture.SmallPngFile, false, "EXIF")]
    [InlineData(TempDirectoryFixture.SmallPngFile, true, "EXIF")]
    [InlineData(TempDirectoryFixture.DngV14File, true, "EXIF")]
    [InlineData(TempDirectoryFixture.GifFile, false, "XMP")]
    [InlineData(TempDirectoryFixture.GifFile, true, "XMP")]
    [InlineData(TempDirectoryFixture.AacMovFile, false, "QuickTime")]
    [InlineData(TempDirectoryFixture.AacMovFile, true, "QuickTime")]
    [InlineData(TempDirectoryFixture.AacMp4File, true, "QuickTime")]
    public async Task ExecuteAsync_Date_IsTheOnlyCreationDateLeft(
        string sourceName,
        bool dated,
        string group
    )
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        try
        {
            // The name and the folder hold other dates, and neither may be used.
            string name = "WhatsApp Image 2026-03-04 at 10.11.12" + Path.GetExtension(sourceName);
            string file = Path.Combine(
                Directory.CreateDirectory(Path.Combine(srcDir, "2025-02-03")).FullName,
                name
            );
            File.Copy(fixture.SourceFile(sourceName), file);
            if (dated)
            {
                string[] dates =
                    group == "QuickTime" ? s_otherVideoDates
                    : sourceName == TempDirectoryFixture.SmallJpegFile
                        ? [.. s_otherDates, .. s_otherIptcDates]
                    : group == "XMP"
                        ?
                        [
                            .. s_otherDates.Where(tag =>
                                tag.StartsWith("-XMP", StringComparison.Ordinal)
                            ),
                        ]
                    : [.. s_otherDates, "-PNG:CreationTime=2026:03:04 10:11:12"];
                BufferedCommandResult written = await Cli.Wrap("exiftool")
                    .WithArguments(["-overwrite_original", .. dates, file])
                    .ExecuteBufferedAsync(TestContext.Current.CancellationToken);
                written.StandardError.Should().BeEmpty();
            }

            ImportTask task = new(
                CreateOptions(outDir, date: new DateTime(1995, 7, 14), tags: "album"),
                database: null,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );
            (int organized, _, _, _, _, _, int failed, _) = await task.ExecuteAsync(
                [file],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            organized.Should().Be(1);
            failed.Should().Be(0);
            string dest = Path.Combine(outDir, "1995-07", name);
            BufferedCommandResult read = await Cli.Wrap("exiftool")
                .WithArguments([
                    "-G0",
                    "-a",
                    "-s",
                    "-e",
                    "-DateTimeOriginal",
                    "-CreateDate",
                    "-DateTimeDigitized",
                    "-CreationDate",
                    "-CreationTime",
                    "-TrackCreateDate",
                    "-MediaCreateDate",
                    "-ContentCreateDate",
                    "-DateCreated",
                    "-TimeCreated",
                    "-DigitalCreationDate",
                    "-DigitalCreationTime",
                    "-OffsetTime*",
                    "-SubSecTime*",
                    dest,
                ])
                .ExecuteBufferedAsync(TestContext.Current.CancellationToken);
            string[] expected =
                group == "QuickTime"
                    ? ["CreateDate", "TrackCreateDate", "MediaCreateDate"]
                    : ["DateTimeOriginal", "CreateDate"];
            read.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line =>
                    string.Join(' ', line.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Trim()
                )
                // A video holds the track dates once for each track.
                .Distinct()
                .Should()
                .BeEquivalentTo(expected.Select(tag => $"[{group}] {tag} : 1995:07:14 00:00:00"));

            // The source keeps its own dates.
            ExifToolJson? source = await MediaUtilities.GetExifToolJsonAsync(
                file,
                killToken: CancellationToken.None,
                cancellationToken: TestContext.Current.CancellationToken
            );
            source!.GetDate().Should().NotBe(new DateTime(1995, 7, 14));
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
        }
    }

    // ExifTool refuses most misnamed files, but it writes image tags to a video named .heic and exits 0.
    [Fact]
    public async Task ExecuteAsync_DateForAVideoNamedHeic_WritesTheVideoDates()
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        try
        {
            string file = Path.Combine(srcDir, "clip.heic");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.ShortVideoFile), file);

            ImportTask task = new(
                CreateOptions(outDir, date: new DateTime(1995, 7, 14)),
                database: null,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );
            (int organized, _, _, _, _, _, int failed, _) = await task.ExecuteAsync(
                [file],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            organized.Should().Be(1);
            failed.Should().Be(0);
            ExifToolJson? copy = await MediaUtilities.GetExifToolJsonAsync(
                Path.Combine(outDir, "1995-07", "clip.heic"),
                killToken: CancellationToken.None,
                cancellationToken: TestContext.Current.CancellationToken
            );
            copy!.QuickTimeCreateDate.Should().Be("1995:07:14 00:00:00");
            copy.QuickTimeMediaCreateDate.Should().Be("1995:07:14 00:00:00");
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
        }
    }

    // ExifTool picks the format to write by the extension, and process corrects the name only later.
    [Theory]
    [InlineData("photo.jpg", null, false)]
    [InlineData("photo.jpg", null, true)]
    [InlineData("photo.heic.jpeg", null, false)]
    [InlineData("photo.heic.jpeg", null, true)]
    [InlineData("photo.heic", TempDirectoryFixture.SmallJpegFile, false)]
    [InlineData("photo.heic", TempDirectoryFixture.SmallJpegFile, true)]
    [InlineData("photo.jpg", TempDirectoryFixture.SmallPngFile, true)]
    [InlineData("photo.jpeg", TempDirectoryFixture.SmallJpegFile, true)]
    public async Task ExecuteAsync_TagsForAMisnamedFile_KeepTheName(
        string name,
        string? content,
        bool move
    )
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        try
        {
            string file = Path.Combine(srcDir, name);
            await File.WriteAllBytesAsync(
                file,
                content is null
                    ? TempDirectoryFixture.HeicImage
                    : await File.ReadAllBytesAsync(
                        fixture.SourceFile(content),
                        TestContext.Current.CancellationToken
                    ),
                TestContext.Current.CancellationToken
            );
            DateTime sourceTime = new(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(file, sourceTime);
            File.SetAttributes(file, FileAttributes.ReadOnly);

            ImportTask task = new(
                CreateOptions(outDir, tags: "New", date: new DateTime(2024, 6, 15), move: move),
                database: null,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );
            (int organized, _, _, _, _, _, int failed, _) = await task.ExecuteAsync(
                [file],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            organized.Should().Be(1);
            failed.Should().Be(0);
            string dest = Path.Combine(outDir, "2024-06", name);
            Directory.GetFiles(outDir, "*", SearchOption.AllDirectories).Should().Equal(dest);
            (await GetXmpSubjectAsync(dest)).Should().Equal("New");
            File.GetLastWriteTimeUtc(dest).Should().Be(sourceTime);
            File.GetAttributes(dest).Should().HaveFlag(FileAttributes.ReadOnly);
            File.Exists(file).Should().Be(!move);
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(srcDir);
            TempDirectoryFixture.DeleteWorkDir(outDir);
        }
    }

    // The date lands on the copy, which is dropped with it when the tags then fail.
    [Fact]
    public async Task ExecuteAsync_TagWriteFailsAfterTheDateOnMove_NamesAllMetadata()
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        CapturingSink sink = new();
        ILogger savedLogger = Log.Logger;
        try
        {
            string file = Path.Combine(srcDir, "photo.jpg");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallPngFile), file);
            string stub = TempDirectoryFixture.WriteExifToolStub(
                srcDir,
                "case \"$*\" in *Subject*) echo 'Error: stub write failure' >&2; exit 1;; esac\n"
                    + "exec exiftool \"$@\"\n"
            );
            Log.Logger = new LoggerConfiguration().WriteTo.Sink(sink).CreateLogger();

            ImportTask task = new(
                CreateOptions(outDir, tags: "New", date: new DateTime(2024, 6, 15), move: true),
                database: null,
                skipDatabase: null,
                trashDatabase: null,
                new()
            )
            {
                ExifToolCommand = stub,
            };
            (_, _, _, _, _, _, int failed, _) = await task.ExecuteAsync(
                [file],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            failed.Should().Be(1);
            sink.Events.Select(logEvent => logEvent.RenderMessage())
                .Should()
                .ContainSingle(message => message.Contains("after the failed"))
                .Which.Should()
                .Contain("failed \"metadata\" write");
            ExifToolJson? kept = await MediaUtilities.GetExifToolJsonAsync(
                Path.Combine(outDir, "2024-06", "photo.jpg"),
                CancellationToken.None,
                TestContext.Current.CancellationToken
            );
            kept!.GetDate().Should().NotBe(new DateTime(2024, 6, 15));
        }
        finally
        {
            Log.Logger = savedLogger;
            TempDirectoryFixture.DeleteWorkDir(srcDir);
            TempDirectoryFixture.DeleteWorkDir(outDir);
        }
    }

    // The moved file can be the only copy, so it stays as it was.
    [Fact]
    public async Task ExecuteAsync_TagWriteFailsForAMisnamedFileOnMove_KeepsTheMovedFile()
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        try
        {
            string file = Path.Combine(srcDir, "photo.jpg");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallPngFile), file);
            byte[] content = await File.ReadAllBytesAsync(
                file,
                TestContext.Current.CancellationToken
            );

            ImportTask task = new(
                CreateOptions(outDir, tags: "New", format: "'all'", move: true),
                database: null,
                skipDatabase: null,
                trashDatabase: null,
                new()
            )
            {
                // Damages its target first, as a write that is cut off can.
                ExifToolCommand = TempDirectoryFixture.WriteExifToolStub(
                    srcDir,
                    "for last in \"$@\"; do :; done\necho damaged >> \"$last\"\n"
                        + "echo 'Error: stub write failure' >&2\nexit 1\n"
                ),
            };
            (int organized, _, _, _, _, _, int failed, _) = await task.ExecuteAsync(
                [file],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            organized.Should().Be(0);
            failed.Should().Be(1);
            string dest = Directory
                .GetFiles(outDir, "*", SearchOption.AllDirectories)
                .Should()
                .ContainSingle()
                .Which;
            Path.GetFileName(dest).Should().Be("photo.jpg");
            (await File.ReadAllBytesAsync(dest, TestContext.Current.CancellationToken))
                .Should()
                .Equal(content);
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(srcDir);
            TempDirectoryFixture.DeleteWorkDir(outDir);
        }
    }

    // -- UnknownExtension: non-media extensions tracked in returned dictionary --

    [Fact]
    public async Task ExecuteAsync_NonMediaFile_TracksExtension()
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        try
        {
            string txt = Path.Combine(srcDir, "notes.txt");
            string jpg = Path.Combine(srcDir, "photo.jpg");
            Touch(txt);
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), jpg);

            SkippedExtensionTracker skippedExtensions = new();
            ImportTask task = new(
                CreateOptions(outDir),
                database: null,
                skipDatabase: null,
                trashDatabase: null,
                skippedExtensions
            );
            (
                int organized,
                int ignored,
                int skipped,
                int skipDbSkipped,
                int trashSkipped,
                int invalid,
                int failed,
                int deletedDirs
            ) = await task.ExecuteAsync(
                [txt, jpg],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            organized.Should().Be(1);
            ignored.Should().Be(1);
            skipped.Should().Be(0);
            failed.Should().Be(0);
            skippedExtensions.Extensions.Should().Contain(".txt");
            skippedExtensions.Extensions.Should().HaveCount(1);
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
        }
    }

    // -- TrashDb: file whose SHA-1 is in trash DB is skipped -------------------

    [Fact]
    public async Task ExecuteAsync_TrashDb_MatchingFileSkipped()
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        string trashDbPath = TempDb();
        try
        {
            string jpg = Path.Combine(srcDir, "photo.jpg");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), jpg);

            // Compute SHA-1 and seed the trash DB
            (string _, string sha1) = await Database.ComputeHashesAsync(
                jpg,
                cancellationToken: TestContext.Current.CancellationToken
            );
            await using TrashDatabase trashDb = new(trashDbPath);
            await trashDb.InitializeAsync(TestContext.Current.CancellationToken);
            await trashDb.InsertHashAsync(
                sha1,
                cancellationToken: TestContext.Current.CancellationToken
            );

            ImportTask task = new(
                CreateOptions(outDir),
                database: null,
                skipDatabase: null,
                trashDatabase: trashDb,
                new()
            );
            (
                int organized,
                int ignored,
                int skipped,
                int skipDbSkipped,
                int trashSkipped,
                int invalid,
                int failed,
                int deletedDirs
            ) = await task.ExecuteAsync(
                [jpg],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            organized.Should().Be(0);
            trashSkipped.Should().Be(1);
            skipDbSkipped.Should().Be(0);
            skipped.Should().Be(0);
            failed.Should().Be(0);
            Directory.GetFiles(outDir, "*", SearchOption.AllDirectories).Should().BeEmpty();
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
            File.Delete(trashDbPath);
        }
    }

    // -- TrashDb: file NOT in trash DB is organized normally --------------------

    [Fact]
    public async Task ExecuteAsync_TrashDb_NonMatchingFileOrganized()
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        string trashDbPath = TempDb();
        try
        {
            string jpg = Path.Combine(srcDir, "photo.jpg");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), jpg);

            // Seed trash DB with a different hash
            await using TrashDatabase trashDb = new(trashDbPath);
            await trashDb.InitializeAsync(TestContext.Current.CancellationToken);
            await trashDb.InsertHashAsync(
                "0000000000000000000000000000000000000000",
                cancellationToken: TestContext.Current.CancellationToken
            );

            ImportTask task = new(
                CreateOptions(outDir),
                database: null,
                skipDatabase: null,
                trashDatabase: trashDb,
                new()
            );
            (
                int organized,
                int ignored,
                int skipped,
                int skipDbSkipped,
                int trashSkipped,
                int invalid,
                int failed,
                int deletedDirs
            ) = await task.ExecuteAsync(
                [jpg],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            organized.Should().Be(1);
            trashSkipped.Should().Be(0);
            failed.Should().Be(0);
            Directory.GetFiles(outDir, "*.jpg", SearchOption.AllDirectories).Should().HaveCount(1);
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
            File.Delete(trashDbPath);
        }
    }

    // -- SkipDb: file whose SHA-256 is in skip DB is skipped -------------------

    [Fact]
    public async Task ExecuteAsync_SkipDb_MatchingFileSkipped()
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        string skipDbPath = TempDb();
        try
        {
            string jpg = Path.Combine(srcDir, "photo.jpg");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), jpg);

            // Compute SHA-256 and seed the skip DB
            (string sha256, string sha1) = await Database.ComputeHashesAsync(
                jpg,
                cancellationToken: TestContext.Current.CancellationToken
            );
            await using Database skipDb = new(skipDbPath);
            await skipDb.InitializeAsync(TestContext.Current.CancellationToken);
            FileInfo info = new(jpg);
            await skipDb.InsertAsync(
                new FileRecord(
                    "/dummy/path.jpg",
                    sha256,
                    sha1,
                    info.Length,
                    info.LastWriteTimeUtc.Ticks,
                    false
                ),
                cancellationToken: TestContext.Current.CancellationToken
            );

            ImportTask task = new(
                CreateOptions(outDir),
                database: null,
                skipDatabase: skipDb,
                trashDatabase: null,
                new()
            );
            (
                int organized,
                int ignored,
                int skipped,
                int skipDbSkipped,
                int trashSkipped,
                int invalid,
                int failed,
                int deletedDirs
            ) = await task.ExecuteAsync(
                [jpg],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            organized.Should().Be(0);
            skipDbSkipped.Should().Be(1);
            trashSkipped.Should().Be(0);
            skipped.Should().Be(0);
            failed.Should().Be(0);
            Directory.GetFiles(outDir, "*", SearchOption.AllDirectories).Should().BeEmpty();
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
            File.Delete(skipDbPath);
        }
    }

    // -- SkipDb without Db: organize works with only skipdb --------------------

    [Fact]
    public async Task ExecuteAsync_SkipDbWithoutDb_NonMatchingFileOrganized()
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        string skipDbPath = TempDb();
        try
        {
            string jpg = Path.Combine(srcDir, "photo.jpg");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), jpg);

            // Seed skip DB with a different hash so the file is not skipped
            await using Database skipDb = new(skipDbPath);
            await skipDb.InitializeAsync(TestContext.Current.CancellationToken);
            FileInfo info = new(jpg);
            await skipDb.InsertAsync(
                new FileRecord(
                    "/dummy/other.jpg",
                    "0000000000000000000000000000000000000000000000000000000000000000",
                    "0000000000000000000000000000000000000000",
                    1,
                    0,
                    false
                ),
                cancellationToken: TestContext.Current.CancellationToken
            );

            ImportTask task = new(
                CreateOptions(outDir),
                database: null,
                skipDatabase: skipDb,
                trashDatabase: null,
                new()
            );
            (
                int organized,
                int ignored,
                int skipped,
                int skipDbSkipped,
                int trashSkipped,
                int invalid,
                int failed,
                int deletedDirs
            ) = await task.ExecuteAsync(
                [jpg],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            organized.Should().Be(1);
            skipDbSkipped.Should().Be(0);
            failed.Should().Be(0);
            Directory.GetFiles(outDir, "*.jpg", SearchOption.AllDirectories).Should().HaveCount(1);
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
            File.Delete(skipDbPath);
        }
    }

    // -- ImageHash: a metadata-only copy matches by image data hash, opt-in only --

    private static async Task<string?> GetImageHashAsync(string filePath) =>
        (
            await MediaUtilities.GetCatalogExifToolJsonAsync(
                filePath,
                CancellationToken.None,
                TestContext.Current.CancellationToken
            )
        )?.ImageDataHash;

    private async Task<(string original, string copy)> CreateMetadataOnlyCopyAsync(string srcDir)
    {
        string original = Path.Combine(srcDir, "original", "IMG_1234.jpg");
        _ = Directory.CreateDirectory(Path.GetDirectoryName(original)!);
        File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), original);
        string copy = Path.Combine(srcDir, "IMG_1234.jpg");
        File.Copy(original, copy);
        await SetXmpSubjectAsync(copy, "extra");
        return (original, copy);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_ImageHash_MetadataOnlyCopyOfImportedFile_SkippedOnlyWhenEnabled(
        bool imageHash
    )
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        string dbPath = TempDb();
        try
        {
            (string original, string copy) = await CreateMetadataOnlyCopyAsync(srcDir);
            (string sha256, string sha1) = await Database.ComputeHashesAsync(
                original,
                TestContext.Current.CancellationToken
            );
            (string copySha256, _) = await Database.ComputeHashesAsync(
                copy,
                TestContext.Current.CancellationToken
            );
            copySha256.Should().NotBe(sha256);
            string? originalImageHash = await GetImageHashAsync(original);
            originalImageHash.Should().NotBeNullOrEmpty();
            (await GetImageHashAsync(copy)).Should().Be(originalImageHash);

            await using Database db = new(dbPath);
            await db.InitializeAsync(TestContext.Current.CancellationToken);
            await db.InsertAsync(
                new FileRecord(
                    "/already/imported/IMG_1234.jpg",
                    sha256,
                    sha1,
                    1L,
                    0L,
                    false,
                    ImageHash: originalImageHash,
                    MetadataRead: true
                ),
                TestContext.Current.CancellationToken
            );

            ImportTask task = new(
                CreateOptions(outDir, imageHash: imageHash),
                database: db,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );
            (int organized, _, int skipped, _, int trashSkipped, _, int failed, _) =
                await task.ExecuteAsync(
                    [copy],
                    new DirectoryInfo(srcDir),
                    TestContext.Current.CancellationToken
                );

            organized.Should().Be(imageHash ? 0 : 1);
            skipped.Should().Be(imageHash ? 1 : 0);
            trashSkipped.Should().Be(0);
            failed.Should().Be(0);
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
            File.Delete(dbPath);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_ImageHash_MetadataOnlyCopyOfTrashedFile_SkippedOnlyWhenEnabled(
        bool imageHash
    )
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        string trashDbPath = TempDb();
        try
        {
            (string original, string copy) = await CreateMetadataOnlyCopyAsync(srcDir);
            (_, string sha1) = await Database.ComputeHashesAsync(
                original,
                TestContext.Current.CancellationToken
            );
            string? originalImageHash = await GetImageHashAsync(original);
            originalImageHash.Should().NotBeNullOrEmpty();

            await using TrashDatabase trashDb = new(trashDbPath);
            await trashDb.InitializeAsync(TestContext.Current.CancellationToken);
            await trashDb.InsertHashAsync(
                sha1,
                "IMG_1234.jpg",
                originalImageHash,
                TestContext.Current.CancellationToken
            );

            ImportTask task = new(
                CreateOptions(outDir, imageHash: imageHash),
                database: null,
                skipDatabase: null,
                trashDatabase: trashDb,
                new()
            );
            (int organized, _, int skipped, _, int trashSkipped, _, int failed, _) =
                await task.ExecuteAsync(
                    [copy],
                    new DirectoryInfo(srcDir),
                    TestContext.Current.CancellationToken
                );

            organized.Should().Be(imageHash ? 0 : 1);
            trashSkipped.Should().Be(imageHash ? 1 : 0);
            skipped.Should().Be(0);
            failed.Should().Be(0);
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
            File.Delete(trashDbPath);
        }
    }

    [Fact]
    public async Task ExecuteAsync_ImageHash_FileWithoutImageHash_NeverMatchesRowsWithoutOne()
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        string dbPath = TempDb();
        string trashDbPath = TempDb();
        try
        {
            string gif = Path.Combine(srcDir, "clip.gif");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.GifFile), gif);
            (await GetImageHashAsync(gif)).Should().BeNull();

            // Rows without an image hash, as a format ExifTool cannot hash leaves them
            await using Database db = new(dbPath);
            await db.InitializeAsync(TestContext.Current.CancellationToken);
            await db.InsertAsync(
                new FileRecord(
                    "/already/imported/other.gif",
                    "sha256-other",
                    "sha1-other",
                    1L,
                    0L,
                    false,
                    MetadataRead: true
                ),
                TestContext.Current.CancellationToken
            );
            await using TrashDatabase trashDb = new(trashDbPath);
            await trashDb.InitializeAsync(TestContext.Current.CancellationToken);
            await trashDb.InsertHashAsync(
                "0000000000000000000000000000000000000000",
                "other.gif",
                cancellationToken: TestContext.Current.CancellationToken
            );

            ImportTask task = new(
                CreateOptions(outDir, imageHash: true),
                database: db,
                skipDatabase: null,
                trashDatabase: trashDb,
                new()
            );
            (int organized, _, int skipped, _, int trashSkipped, _, int failed, _) =
                await task.ExecuteAsync(
                    [gif],
                    new DirectoryInfo(srcDir),
                    TestContext.Current.CancellationToken
                );

            organized.Should().Be(1);
            skipped.Should().Be(0);
            trashSkipped.Should().Be(0);
            failed.Should().Be(0);
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
            File.Delete(dbPath);
            File.Delete(trashDbPath);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ImportCommand_DryRunWithDatabase_LeavesTheDatabaseUntouched(bool dbExists)
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        string dbDir = TempDir();
        try
        {
            File.Copy(
                fixture.SourceFile(TempDirectoryFixture.SmallJpegFile),
                Path.Combine(srcDir, "photo.jpg")
            );
            string dbPath = Path.Combine(dbDir, "new", "Import.db");
            byte[]? before = null;
            if (dbExists)
            {
                _ = Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
                await using (
                    SqliteConnection connection = new($"Data Source={dbPath};Pooling=False")
                )
                {
                    await connection.OpenAsync(TestContext.Current.CancellationToken);
                    using SqliteCommand command = connection.CreateCommand();
                    command.CommandText = """
                        CREATE TABLE files (
                            path         TEXT NOT NULL PRIMARY KEY,
                            sha256       TEXT NOT NULL,
                            sha1         TEXT NOT NULL,
                            file_size    INTEGER NOT NULL,
                            mtime_ticks  INTEGER NOT NULL,
                            is_processed INTEGER NOT NULL DEFAULT 0
                        )
                        """;
                    _ = await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
                }
                before = await File.ReadAllBytesAsync(
                    dbPath,
                    TestContext.Current.CancellationToken
                );
            }

            int exitCode = await new ImportCommand(
                CreateOptions(outDir, dryRun: true, path: srcDir, dbFile: new FileInfo(dbPath)),
                CancellationToken.None,
                TestContext.Current.CancellationToken
            ).ExecuteAsync();

            exitCode.Should().Be(ExitCode.Success);
            Directory.GetFiles(outDir, "*", SearchOption.AllDirectories).Should().BeEmpty();
            if (before is null)
            {
                Directory.Exists(Path.GetDirectoryName(dbPath)).Should().BeFalse();
            }
            else
            {
                Directory
                    .GetFiles(Path.GetDirectoryName(dbPath)!)
                    .Select(Path.GetFileName)
                    .Should()
                    .Equal("Import.db");
                (await File.ReadAllBytesAsync(dbPath, TestContext.Current.CancellationToken))
                    .Should()
                    .Equal(before);
            }
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
            Directory.Delete(dbDir, recursive: true);
        }
    }

    // -- Library file without a row: left by a kill between the rename and the row --

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ExecuteAsync_LibraryFileWithoutRow_WritesTheRowAndSkips(
        bool otherPhotoHoldsTheName,
        bool dryRun
    )
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        string dbPath = TempDb();
        try
        {
            string jpg = Path.Combine(srcDir, "photo.jpg");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), jpg);
            await SetExifDateAsync(jpg, "2024:06:15 10:00:00");
            string copyDir = Path.Combine(srcDir, "copy");
            _ = Directory.CreateDirectory(copyDir);
            string renamedCopy = Path.Combine(copyDir, "other.jpg");
            File.Copy(jpg, renamedCopy);

            string libraryDir = Path.Combine(outDir, "2024-06");
            _ = Directory.CreateDirectory(libraryDir);
            string libraryFile = Path.Combine(
                libraryDir,
                otherPhotoHoldsTheName ? "photo_1.jpg" : "photo.jpg"
            );
            File.Copy(jpg, libraryFile);
            if (otherPhotoHoldsTheName)
            {
                // The same size, so only the hash tells the two apart
                byte[] other = await File.ReadAllBytesAsync(
                    jpg,
                    TestContext.Current.CancellationToken
                );
                other[^1] ^= 0xFF;
                await File.WriteAllBytesAsync(
                    Path.Combine(libraryDir, "photo.jpg"),
                    other,
                    TestContext.Current.CancellationToken
                );
            }
            string[] before = Directory.GetFiles(outDir, "*", SearchOption.AllDirectories);

            await using Database db = new(dbPath);
            await db.InitializeAsync(TestContext.Current.CancellationToken);

            ImportTask task = new(
                CreateOptions(outDir, dryRun: dryRun),
                database: db,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );
            (int imported, _, int skipped, _, _, _, int failed, _) = await task.ExecuteAsync(
                [jpg, renamedCopy],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            imported.Should().Be(0);
            skipped.Should().Be(2);
            failed.Should().Be(0);
            Directory
                .GetFiles(outDir, "*", SearchOption.AllDirectories)
                .Should()
                .BeEquivalentTo(before);
            FileRecord? row = await db.GetByPathAsync(jpg, TestContext.Current.CancellationToken);
            if (dryRun)
            {
                row.Should().BeNull();
            }
            else
            {
                (string sha256, _) = await Database.ComputeHashesAsync(
                    jpg,
                    TestContext.Current.CancellationToken
                );
                row!.Sha256.Should().Be(sha256);
            }
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
            File.Delete(dbPath);
        }
    }

    [Fact]
    public async Task ExecuteAsync_LibraryFileWithoutRowAndRowWriteFails_SkipsAMatchInTheRun()
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        string dbPath = TempDb();
        try
        {
            string jpg = Path.Combine(srcDir, "photo.jpg");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), jpg);
            await SetExifDateAsync(jpg, "2024:06:15 10:00:00");
            string renamedCopy = Path.Combine(srcDir, "other.jpg");
            File.Copy(jpg, renamedCopy);
            string libraryDir = Path.Combine(outDir, "2024-06");
            _ = Directory.CreateDirectory(libraryDir);
            File.Copy(jpg, Path.Combine(libraryDir, "photo.jpg"));
            await using (Database writable = new(dbPath))
            {
                await writable.InitializeAsync(TestContext.Current.CancellationToken);
            }

            await using Database db = new(dbPath, readOnly: true);
            await db.InitializeAsync(TestContext.Current.CancellationToken);
            ImportTask task = new(
                CreateOptions(outDir),
                database: db,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );
            (int imported, _, int skipped, _, _, _, int failed, _) = await task.ExecuteAsync(
                [jpg, renamedCopy],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            imported.Should().Be(0);
            failed.Should().Be(1);
            skipped.Should().Be(1);
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
            File.Delete(dbPath);
        }
    }

    [Fact]
    public async Task ExecuteAsync_LibraryFileWithoutRowAndTagsToWrite_ImportsTheTaggedCopy()
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        string dbPath = TempDb();
        try
        {
            string jpg = Path.Combine(srcDir, "photo.jpg");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), jpg);
            await SetExifDateAsync(jpg, "2024:06:15 10:00:00");

            // A move killed before its tag write leaves the library file equal to its source
            string libraryDir = Path.Combine(outDir, "2024-06");
            _ = Directory.CreateDirectory(libraryDir);
            File.Copy(jpg, Path.Combine(libraryDir, "photo.jpg"));

            await using Database db = new(dbPath);
            await db.InitializeAsync(TestContext.Current.CancellationToken);

            ImportTask task = new(
                CreateOptions(outDir, tags: "Family"),
                database: db,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );
            (int imported, _, int skipped, _, _, _, int failed, _) = await task.ExecuteAsync(
                [jpg],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            imported.Should().Be(1);
            skipped.Should().Be(0);
            failed.Should().Be(0);
            File.Exists(Path.Combine(libraryDir, "photo_1.jpg")).Should().BeTrue();
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
            File.Delete(dbPath);
        }
    }

    // -- Claims: files of one run that match each other import once ------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_DryRunWithDatabase_MatchingFilesInOneRun_ImportOnce(
        bool imageHash
    )
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        string dbPath = TempDb();
        try
        {
            // A dry run inserts no rows, so only the in-run claim can catch the second file
            (string original, string copy) = await CreateMetadataOnlyCopyAsync(srcDir);
            string second = imageHash ? copy : Path.Combine(srcDir, "IMG_1234 (1).jpg");
            if (!imageHash)
            {
                File.Copy(original, second);
            }

            await using Database db = new(dbPath);
            await db.InitializeAsync(TestContext.Current.CancellationToken);

            ImportTask task = new(
                CreateOptions(outDir, dryRun: true, imageHash: imageHash),
                database: db,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );
            (int organized, _, int skipped, _, _, _, int failed, _) = await task.ExecuteAsync(
                [original, second],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            organized.Should().Be(1);
            skipped.Should().Be(1);
            failed.Should().Be(0);
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
            File.Delete(dbPath);
        }
    }

    [Fact]
    public async Task ExecuteAsync_ClaimingFileFailsToImport_LaterMatchStillImports()
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        string dbPath = TempDb();
        try
        {
            // Two metadata variants with different dates, so each lands in its own folder
            (string original, string copy) = await CreateMetadataOnlyCopyAsync(srcDir);
            await SetExifDateAsync(original, "2020:01:15 10:00:00");
            await SetExifDateAsync(copy, "2021:01:15 10:00:00");
            string? originalImageHash = await GetImageHashAsync(original);
            originalImageHash.Should().NotBeNullOrEmpty();
            (await GetImageHashAsync(copy)).Should().Be(originalImageHash);

            // A directory at the first file's destination makes its copy fail
            _ = Directory.CreateDirectory(Path.Combine(outDir, "2020-01", "IMG_1234.jpg"));

            await using Database db = new(dbPath);
            await db.InitializeAsync(TestContext.Current.CancellationToken);

            ImportTask task = new(
                CreateOptions(outDir, imageHash: true),
                database: db,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );
            (int organized, _, int skipped, _, _, _, int failed, _) = await task.ExecuteAsync(
                [original, copy],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            failed.Should().Be(1);
            organized.Should().Be(1);
            skipped.Should().Be(0);
            File.Exists(Path.Combine(outDir, "2021-01", "IMG_1234.jpg")).Should().BeTrue();
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
            File.Delete(dbPath);
        }
    }

    [Fact]
    public async Task ClaimedByAsync_WaiterOnRunningOwner_ClaimsWhenReleasedAndSkipsWhenImported()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ImportTask task = new(CreateOptions(Path.GetTempPath()), null, null, null, new());

        List<(string Key, ImportTask.Claim Claim)> ownerClaims = [];
        (await task.ClaimedByAsync("sha256:a", "/src/IMG_1234.HEIC", ownerClaims, ct))
            .Should()
            .BeNull();

        // The owner is still running, so the second file waits rather than skipping
        List<(string Key, ImportTask.Claim Claim)> secondClaims = [];
        Task<string?> second = task.ClaimedByAsync(
            "sha256:a",
            "/src/IMG_1234 (1).HEIC",
            secondClaims,
            ct
        );
        second.IsCompleted.Should().BeFalse();

        // The owner does not import, so the waiting file takes the claim
        task.ReleaseClaims(ownerClaims, imported: false);
        (await second).Should().BeNull();
        secondClaims.Should().ContainSingle();

        // A third file waits on the new owner, which imports, so the third skips
        Task<string?> third = task.ClaimedByAsync("sha256:a", "/src/IMG_1234 (2).HEIC", [], ct);
        third.IsCompleted.Should().BeFalse();
        task.ReleaseClaims(secondClaims, imported: true);
        (await third).Should().Be("/src/IMG_1234 (1).HEIC");
    }

    [Fact]
    public async Task ClaimedByAsync_WaiterCancelled_ThrowsWithoutClaiming()
    {
        ImportTask task = new(CreateOptions(Path.GetTempPath()), null, null, null, new());
        List<(string Key, ImportTask.Claim Claim)> ownerClaims = [];
        (
            await task.ClaimedByAsync(
                "image:a",
                "/src/IMG_1234.HEIC",
                ownerClaims,
                TestContext.Current.CancellationToken
            )
        )
            .Should()
            .BeNull();

        using CancellationTokenSource cts = new();
        List<(string Key, ImportTask.Claim Claim)> waiterClaims = [];
        Task<string?> waiter = task.ClaimedByAsync(
            "image:a",
            "/src/IMG_1234 (1).HEIC",
            waiterClaims,
            cts.Token
        );
        await cts.CancelAsync();

        Func<Task> act = () => waiter;
        await act.Should().ThrowAsync<OperationCanceledException>();
        waiterClaims.Should().BeEmpty();
    }

    [Fact]
    public void ReserveDestination_SameNameBeforeEitherLands_TakesNextNameUntilFreed()
    {
        string dateDir = Path.Combine(
            Path.GetTempPath(),
            $"ImportTaskTest_{Path.GetRandomFileName()}",
            "0001-01"
        );
        string requested = Path.Combine(dateDir, "IMG_0001.jpg");
        ImportTask task = new(CreateOptions(Path.GetTempPath()), null, null, null, new());

        List<(string Key, ImportTask.Claim Claim)> first = [];
        task.ReserveDestination(requested, "/src/a/IMG_0001.jpg", first).Should().Be(requested);
        List<(string Key, ImportTask.Claim Claim)> second = [];
        task.ReserveDestination(requested, "/src/b/IMG_0001.jpg", second)
            .Should()
            .Be(Path.Combine(dateDir, "IMG_0001_1.jpg"));

        task.ReleaseClaims(first, imported: false);
        task.ReserveDestination(requested, "/src/c/IMG_0001.jpg", []).Should().Be(requested);

        task.ReleaseClaims(second, imported: true);
        task.ReserveDestination(requested, "/src/d/IMG_0001.jpg", [])
            .Should()
            .Be(Path.Combine(dateDir, "IMG_0001_2.jpg"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_DeleteEmptyIntoMissingOutPath_DoesNothingAndReturnsCounters(
        bool dryRun
    )
    {
        string srcDir = TempDir();
        string outDir = Path.Combine(
            Path.GetTempPath(),
            $"ImportTaskTest_{Path.GetRandomFileName()}"
        );
        try
        {
            string file = Path.Combine(srcDir, dryRun ? "photo.jpg" : "notes.txt");
            if (dryRun)
            {
                File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), file);
            }
            else
            {
                Touch(file);
            }

            ImportTask task = new(
                CreateOptions(outDir, dryRun: dryRun, deleteEmpty: true),
                database: null,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );
            (int organized, int ignored, _, _, _, _, int failed, int deletedDirs) =
                await task.ExecuteAsync(
                    [file],
                    new DirectoryInfo(srcDir),
                    TestContext.Current.CancellationToken
                );

            organized.Should().Be(dryRun ? 1 : 0);
            ignored.Should().Be(dryRun ? 0 : 1);
            failed.Should().Be(0);
            deletedDirs.Should().Be(0);
            Directory.Exists(outDir).Should().BeFalse();
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_DeleteEmptyWithUnreadableSubdirectory_KeepsItAndReturnsCounters()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Windows has no Unix file modes");
            return;
        }

        string srcDir = TempDir();
        string outDir = TempDir();
        string locked = Path.Combine(outDir, "locked");
        string empty = Path.Combine(outDir, "empty");
        try
        {
            Directory.CreateDirectory(Path.Combine(locked, "inner"));
            Directory.CreateDirectory(empty);
            File.SetUnixFileMode(locked, UnixFileMode.None);
            try
            {
                _ = Directory.EnumerateFileSystemEntries(locked).Any();
                Assert.Skip(
                    "Running with permission to read anything, so no directory is unreadable"
                );
            }
            catch (UnauthorizedAccessException) { }

            string jpg = Path.Combine(srcDir, "photo.jpg");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), jpg);
            ImportTask task = new(
                CreateOptions(outDir, deleteEmpty: true),
                database: null,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );
            (int organized, _, _, _, _, _, int failed, int deletedDirs) = await task.ExecuteAsync(
                [jpg],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            organized.Should().Be(1);
            failed.Should().Be(0);
            deletedDirs.Should().Be(1);
            Directory.Exists(empty).Should().BeFalse();
            Directory.Exists(locked).Should().BeTrue();
        }
        finally
        {
            if (Directory.Exists(locked))
            {
                File.SetUnixFileMode(
                    locked,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                );
            }

            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
        }
    }

    // A privileged user removes a file from a read-only folder, so no copy would stay.
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    internal static void SkipUnlessReadOnlyFolderKeepsFiles()
    {
        string dir = TempDir();
        try
        {
            string probe = Path.Combine(dir, "probe");
            File.WriteAllText(probe, string.Empty);
            File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            try
            {
                File.Delete(probe);
                Assert.Skip("Running with permission to remove any file, so no copy stays");
            }
            catch (UnauthorizedAccessException) { }
        }
        finally
        {
            File.SetUnixFileMode(
                dir,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            );
            Directory.Delete(dir, recursive: true);
        }
    }

    // The stub makes the date folder read-only, so the copy in it cannot be removed.
    internal static string ReadOnlyFolderStub(string dir, string tail) =>
        TempDirectoryFixture.WriteExifToolStub(
            dir,
            $"for last in \"$@\"; do :; done\nchmod 555 \"$(dirname \"$last\")\"\n{tail}"
        );

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    internal static void RestoreFolder(string dir)
    {
        if (Directory.Exists(dir))
        {
            File.SetUnixFileMode(
                dir,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            );
        }
    }

    [Fact]
    public async Task ExecuteAsync_MetadataWrites_RunBeforeTheCopyGetsItsLibraryName()
    {
        string srcDir = TempDir();
        string outDir = TempDir();
        try
        {
            (string jpg, string dest) = await CreateTaggedSourceAsync(fixture, srcDir);
            string listing = Path.Combine(srcDir, "listing");
            ImportTask task = new(
                CreateOptions(outDir, tags: "extra"),
                database: null,
                skipDatabase: null,
                trashDatabase: null,
                new()
            )
            {
                ExifToolCommand = TempDirectoryFixture.WriteListingExifToolStub(srcDir, listing),
            };

            (int organized, _, _, _, _, _, _, _) = await task.ExecuteAsync(
                [jpg],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            organized.Should().Be(1);
            // The name keeps the extension, which ExifTool needs to write a RAW file as its own type.
            (await File.ReadAllLinesAsync(listing, TestContext.Current.CancellationToken))
                .Should()
                .Equal(".photocleaner-photo.jpg");
            Directory
                .GetFiles(outDir, "*", SearchOption.AllDirectories)
                .Should()
                .Equal(Path.Combine(outDir, dest));

            // The name was reserved, so a file staged at the same moment could not have taken it.
            string staged = MediaUtilities.StagedFileName(Path.Combine(outDir, dest));
            task.ReserveDestination(staged, "/src/b/photo.jpg", []).Should().NotBe(staged);
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
        }
    }

    [Fact]
    public void Enumerate_UnfinishedImportCopy_IsSkipped()
    {
        string dir = TempDir();
        try
        {
            string photo = Path.Combine(dir, "photo.jpg");
            File.WriteAllText(photo, string.Empty);
            File.WriteAllText(MediaUtilities.StagedFileName(photo), string.Empty);

            (IReadOnlyList<string> files, int total) = FileEnumerator.Enumerate(
                new DirectoryInfo(dir),
                1,
                TestContext.Current.CancellationToken
            );

            files.Should().Equal(photo);
            total.Should().Be(1);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_TagWriteFailsAndCopyStays_LeavesNoRowAndNoLibraryFile()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Windows has no Unix file modes");
            return;
        }

        SkipUnlessReadOnlyFolderKeepsFiles();
        string srcDir = TempDir();
        string otherDir = TempDir();
        string outDir = TempDir();
        string dbPath = TempDb();
        try
        {
            string stub = ReadOnlyFolderStub(
                srcDir,
                "touch \"$last\"\necho 'Error: stub write failure' >&2\nexit 1\n"
            );
            (string jpg, string dest) = await CreateTaggedSourceAsync(fixture, srcDir);
            string copy = Path.Combine(otherDir, "photo.jpg");
            File.Copy(jpg, copy);

            await using Database db = new(dbPath);
            await db.InitializeAsync(TestContext.Current.CancellationToken);
            ImportTask task = new(
                CreateOptions(outDir, tags: "extra"),
                database: db,
                skipDatabase: null,
                trashDatabase: null,
                new()
            )
            {
                ExifToolCommand = stub,
            };
            (int organized, _, int skipped, _, _, _, int failed, _) = await task.ExecuteAsync(
                [jpg, copy],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            // The match gets its own try, which the folder then refuses.
            organized.Should().Be(0);
            skipped.Should().Be(0);
            failed.Should().Be(2);
            File.Exists(Path.Combine(outDir, dest)).Should().BeFalse();
            (await db.GetByPathAsync(jpg, TestContext.Current.CancellationToken)).Should().BeNull();
        }
        finally
        {
            RestoreFolder(Path.Combine(outDir, "2024-06"));
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(otherDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
            File.Delete(dbPath);
        }
    }

    [Fact]
    public async Task ExecuteAsync_CancelAndCopyStays_LeavesNoRowAndNoLibraryFile()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Windows has no Unix file modes");
            return;
        }

        SkipUnlessReadOnlyFolderKeepsFiles();
        string srcDir = TempDir();
        string outDir = TempDir();
        string dbPath = TempDb();
        using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken
        );
        try
        {
            string marker = Path.Combine(srcDir, "write-started");
            string stub = ReadOnlyFolderStub(srcDir, $"touch '{marker}'\nexec sleep 30\n");
            (string jpg, string dest) = await CreateTaggedSourceAsync(fixture, srcDir);

            await using Database db = new(dbPath);
            await db.InitializeAsync(TestContext.Current.CancellationToken);
            ImportTask task = new(
                CreateOptions(outDir, tags: "extra"),
                database: db,
                skipDatabase: null,
                trashDatabase: null,
                new()
            )
            {
                ExifToolCommand = stub,
            };
            Task run = task.ExecuteAsync([jpg], new DirectoryInfo(srcDir), cts.Token);
            using (CancellationTokenSource bound = new(TimeSpan.FromSeconds(30)))
            {
                while (!File.Exists(marker))
                {
                    await Task.Delay(50, bound.Token);
                }
            }

            await cts.CancelAsync();
            Func<Task> act = () => run;
            _ = await act.Should().ThrowAsync<OperationCanceledException>();

            File.Exists(Path.Combine(outDir, dest)).Should().BeFalse();
            (await db.GetByPathAsync(jpg, TestContext.Current.CancellationToken)).Should().BeNull();
        }
        finally
        {
            await cts.CancelAsync();
            RestoreFolder(Path.Combine(outDir, "2024-06"));
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
            File.Delete(dbPath);
        }
    }
}

// Swapping the global logger is safe only while no other test class runs.
[Collection(GlobalLoggerDefinition.Name)]
public sealed class ImportTaskLogTests(TempDirectoryFixture media)
    : IClassFixture<TempDirectoryFixture>,
        IAsyncLifetime
{
    public ValueTask InitializeAsync()
    {
        if (!media.IsAvailable)
        {
            Assert.Skip(media.SkipReason ?? "Required tools not available");
        }
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task ExecuteAsync_SourceTimeRestoreFailsOnCopy_TakesTheCopyRollback()
    {
        string srcDir = ImportTaskTests.TempDir();
        string outDir = ImportTaskTests.TempDir();
        CapturingSink sink = new();
        ILogger savedLogger = Log.Logger;
        try
        {
            Log.Logger = new LoggerConfiguration()
                .MinimumLevel.Warning()
                .WriteTo.Sink(sink)
                .CreateLogger();

            // .NET sets the time on a link itself, so only a missing destination makes the restore throw
            string stub = TempDirectoryFixture.WriteExifToolStub(
                srcDir,
                "for last in \"$@\"; do :; done\nrm \"$last\"\nexit 0\n"
            );
            (string jpg, string dest) = await ImportTaskTests.CreateTaggedSourceAsync(
                media,
                srcDir
            );
            string staged = MediaUtilities.StagedFileName(Path.Combine(outDir, dest));

            ImportTask task = new(
                ImportTaskTests.CreateOptions(outDir, tags: "extra"),
                database: null,
                skipDatabase: null,
                trashDatabase: null,
                new()
            )
            {
                ExifToolCommand = stub,
            };
            (int organized, _, _, _, _, _, int failed, _) = await task.ExecuteAsync(
                [jpg],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            organized.Should().Be(0);
            failed.Should().Be(1);
            File.Exists(jpg).Should().BeTrue();
            sink.Events.Should()
                .Contain(e =>
                    e.Level == LogEventLevel.Error
                    && e.RenderMessage().Contains("modified time", StringComparison.Ordinal)
                    && e.RenderMessage().Contains(staged, StringComparison.Ordinal)
                );
            sink.Events.Should()
                .Contain(e =>
                    e.Level == LogEventLevel.Warning
                    && e.RenderMessage().Contains("Removed", StringComparison.Ordinal)
                    && e.RenderMessage().Contains(staged, StringComparison.Ordinal)
                );
        }
        finally
        {
            Log.Logger = savedLogger;
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_ExifToolLeftoverOfAnEarlierRun_IsNamedAndKept()
    {
        string srcDir = ImportTaskTests.TempDir();
        string outDir = ImportTaskTests.TempDir();
        CapturingSink sink = new();
        ILogger savedLogger = Log.Logger;
        try
        {
            Log.Logger = new LoggerConfiguration()
                .MinimumLevel.Warning()
                .WriteTo.Sink(sink)
                .CreateLogger();
            (string jpg, string dest) = await ImportTaskTests.CreateTaggedSourceAsync(
                media,
                srcDir
            );
            string destFile = Path.Combine(outDir, dest);
            string leftover = MediaUtilities.StagedFileName(destFile) + "_exiftool_tmp";
            _ = Directory.CreateDirectory(Path.GetDirectoryName(destFile)!);
            await File.WriteAllTextAsync(
                leftover,
                "partial",
                TestContext.Current.CancellationToken
            );

            ImportTask task = new(
                ImportTaskTests.CreateOptions(outDir, tags: "extra"),
                database: null,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );
            (int organized, _, _, _, _, _, int failed, _) = await task.ExecuteAsync(
                [jpg],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            organized.Should().Be(0);
            failed.Should().Be(1);
            File.Exists(jpg).Should().BeTrue();
            File.Exists(destFile).Should().BeFalse();
            (await File.ReadAllTextAsync(leftover, TestContext.Current.CancellationToken))
                .Should()
                .Be("partial");
            LeftoverWarnings(sink, leftover).Should().ContainSingle();
        }
        finally
        {
            Log.Logger = savedLogger;
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WriteExifToolAsync_WarnsOnlyWhenAKilledWriteLeavesAFile(bool kill)
    {
        string workDir = ImportTaskTests.TempDir();
        CapturingSink sink = new();
        ILogger savedLogger = Log.Logger;
        using CancellationTokenSource killSource = new();
        try
        {
            Log.Logger = new LoggerConfiguration()
                .MinimumLevel.Warning()
                .WriteTo.Sink(sink)
                .CreateLogger();
            string file = Path.Combine(workDir, "clip.temp");
            string leftover = file + "_exiftool_tmp";
            string stub = TempDirectoryFixture.WriteExifToolStub(
                workDir,
                kill
                    ? $"echo partial > '{leftover}'\nexec sleep 30\n"
                    : $"echo whole > '{leftover}'\nmv '{leftover}' '{file}'\n"
            );

            Task<string?> write = MediaUtilities.WriteExifToolAsync(
                stub,
                file,
                _ => { },
                false,
                killSource.Token,
                TestContext.Current.CancellationToken
            );
            if (kill)
            {
                using CancellationTokenSource bound = new(TimeSpan.FromSeconds(30));
                while (!File.Exists(leftover))
                {
                    await Task.Delay(20, bound.Token);
                }
                await killSource.CancelAsync();
                Func<Task> act = () => write;
                _ = await act.Should().ThrowAsync<OperationCanceledException>();
            }
            else
            {
                (await write).Should().BeNull();
            }

            File.Exists(leftover).Should().Be(kill);
            LeftoverWarnings(sink, leftover).Should().HaveCount(kill ? 1 : 0);
        }
        finally
        {
            await killSource.CancelAsync();
            Log.Logger = savedLogger;
            Directory.Delete(workDir, recursive: true);
        }
    }

    // The lock goes on after the file is hashed and off before it is copied, so only its metadata cannot be read.
    [Fact]
    public async Task ExecuteAsync_FileLockedForItsMetadataRead_ReportsTheUnreadableMetadata()
    {
        string workDir = ImportTaskTests.TempDir();
        FileStream? held = null;
        ILogger savedLogger = Log.Logger;
        try
        {
            string srcDir = Path.Combine(workDir, "source");
            (string jpg, _) = await ImportTaskTests.CreateTaggedSourceAsync(media, srcDir);
            string reportPath = Path.Combine(workDir, "report.json");
            CommandLine commandLine = new([
                "import",
                "--path",
                srcDir,
                "--outpath",
                Path.Combine(workDir, "library"),
                "--report",
                reportPath,
            ]);
            CommandLine.Options options = commandLine.CreateOptions(commandLine.Result);
            RunReport report = new(RunReport.ImportCommand, options);
            Log.Logger = new LoggerConfiguration()
                .MinimumLevel.Debug()
                .WriteTo.Sink(
                    new CallbackSink(logEvent =>
                    {
                        string text = logEvent.MessageTemplate.Text;
                        if (text.StartsWith("exiftool: Getting metadata", StringComparison.Ordinal))
                        {
                            held = new(jpg, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                        }
                        else if (
                            text.StartsWith("Failed to read metadata", StringComparison.Ordinal)
                        )
                        {
                            held!.Dispose();
                        }
                    })
                )
                .CreateLogger();

            _ = await new ImportTask(options, null, null, null, new(), report).ExecuteAsync(
                [jpg],
                options.Path,
                TestContext.Current.CancellationToken
            );
            await report.WriteAsync(CancellationToken.None, TestContext.Current.CancellationToken);

            using JsonDocument document = JsonDocument.Parse(
                await File.ReadAllTextAsync(reportPath, TestContext.Current.CancellationToken)
            );
            JsonElement file = document.RootElement.GetProperty("files")[0];
            file.GetProperty("outcome").GetString().Should().Be("Imported");
            file.GetProperty("warnings")
                .EnumerateArray()
                .Select(warning => warning.GetString())
                .Should()
                .Equal("Undated", "MetadataUnreadable");
        }
        finally
        {
            Log.Logger = savedLogger;
            if (held is not null)
            {
                await held.DisposeAsync();
            }
            Directory.Delete(workDir, recursive: true);
        }
    }

    private static IEnumerable<LogEvent> LeftoverWarnings(CapturingSink sink, string leftover) =>
        sink.Events.Where(e =>
            e.Level == LogEventLevel.Warning
            && e.Properties.TryGetValue("LeftoverPath", out LogEventPropertyValue? path)
            && path is ScalarValue { Value: string name }
            && name == leftover
        );

    [Fact]
    public async Task ExecuteAsync_MoveBetweenVolumesLosesTheSourceFolder_CountsFailedAndKeepsRowAndClaims()
    {
        string outDir = ImportTaskTests.TempDir();
        string dbPath = ImportTaskTests.TempDb();
        string? srcDir = null;
        ILogger savedLogger = Log.Logger;
        try
        {
            srcDir = ImportCopyAndMoveTests.CreateOtherVolumeDir(outDir);
            (string jpg, string dest) = await ImportTaskTests.CreateTaggedSourceAsync(
                media,
                srcDir
            );
            string destPath = Path.Combine(outDir, dest);
            await using Database db = new(dbPath);
            await db.InitializeAsync(TestContext.Current.CancellationToken);

            // The import logs the move once its checks are done, so the pipe then holds the copy open.
            using ManualResetEventSlim reached = new();
            using ManualResetEventSlim piped = new();
            Log.Logger = new LoggerConfiguration()
                .WriteTo.Sink(
                    new CallbackSink(logEvent =>
                    {
                        if (
                            logEvent.MessageTemplate.Text.StartsWith(
                                "Moving ",
                                StringComparison.Ordinal
                            )
                        )
                        {
                            reached.Set();
                            _ = piped.Wait(TimeSpan.FromSeconds(60));
                        }
                    })
                )
                .CreateLogger();
            ImportTask task = new(
                ImportTaskTests.CreateOptions(outDir, move: true),
                database: db,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );
            Task<(int, int, int, int, int, int, int, int)> run = Task.Run(() =>
                task.ExecuteAsync(
                    [jpg],
                    new DirectoryInfo(srcDir),
                    TestContext.Current.CancellationToken
                )
            );
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(60));
            while (!reached.IsSet)
            {
                await Task.Delay(20, timeout.Token);
            }
            File.Delete(jpg);
            await ImportCopyAndMoveTests.MakePipeAsync(jpg);
            piped.Set();
            await using (await ImportCopyAndMoveTests.WriteToPipeAsync(jpg))
            {
                while (!File.Exists(destPath + ".temp"))
                {
                    await Task.Delay(20, timeout.Token);
                }
                Directory.Delete(srcDir, recursive: true);
            }

            (int organized, _, _, _, _, _, int failed, _) = await run.WaitAsync(timeout.Token);

            organized.Should().Be(0);
            failed.Should().Be(1);
            Directory.GetFiles(outDir, "*", SearchOption.AllDirectories).Should().Equal([destPath]);
            (await db.GetByPathAsync(jpg, TestContext.Current.CancellationToken))
                .Should()
                .NotBeNull();

            // A claim still held gives the next file another name even once the library file is gone.
            File.Delete(destPath);
            task.ReserveDestination(destPath, "/src/b/photo.jpg", []).Should().NotBe(destPath);
        }
        finally
        {
            Log.Logger = savedLogger;
            Directory.Delete(outDir, recursive: true);
            File.Delete(dbPath);
            if (srcDir is not null && Directory.Exists(srcDir))
            {
                Directory.Delete(srcDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ExecuteAsync_RowWriteFailsOnMove_KeepsFileAndLogsDestination()
    {
        string srcDir = ImportTaskTests.TempDir();
        string outDir = ImportTaskTests.TempDir();
        string dbPath = ImportTaskTests.TempDb();
        CapturingSink sink = new();
        ILogger savedLogger = Log.Logger;
        try
        {
            Log.Logger = new LoggerConfiguration()
                .MinimumLevel.Warning()
                .WriteTo.Sink(sink)
                .CreateLogger();
            (string jpg, string dest) = await ImportTaskTests.CreateTaggedSourceAsync(
                media,
                srcDir
            );
            string destPath = Path.Combine(outDir, dest);
            await using (Database writable = new(dbPath))
            {
                await writable.InitializeAsync(TestContext.Current.CancellationToken);
            }

            await using Database db = new(dbPath, readOnly: true);
            await db.InitializeAsync(TestContext.Current.CancellationToken);
            ImportTask task = new(
                ImportTaskTests.CreateOptions(outDir, move: true),
                database: db,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );
            (int organized, _, _, _, _, _, int failed, _) = await task.ExecuteAsync(
                [jpg],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            organized.Should().Be(0);
            failed.Should().Be(1);
            File.Exists(jpg).Should().BeFalse();
            File.Exists(destPath).Should().BeTrue();
            sink.Events.Should()
                .ContainSingle(e => e.Level == LogEventLevel.Error)
                .Which.RenderMessage()
                .Should()
                .Contain(destPath);
        }
        finally
        {
            Log.Logger = savedLogger;
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
            File.Delete(dbPath);
        }
    }

    [Fact]
    public async Task ExecuteAsync_DateFolderRemovedAfterCopy_CountsCopyRemovedAndLeavesNoRow()
    {
        string srcDir = ImportTaskTests.TempDir();
        string outDir = ImportTaskTests.TempDir();
        string dbPath = ImportTaskTests.TempDb();
        CapturingSink sink = new();
        ILogger savedLogger = Log.Logger;
        try
        {
            Log.Logger = new LoggerConfiguration()
                .MinimumLevel.Warning()
                .WriteTo.Sink(sink)
                .CreateLogger();

            // A removed date folder fails the mtime restore and takes the copy with it
            string stub = TempDirectoryFixture.WriteExifToolStub(
                srcDir,
                "for last in \"$@\"; do :; done\nrm -r \"$(dirname \"$last\")\"\nexit 0\n"
            );
            (string jpg, _) = await ImportTaskTests.CreateTaggedSourceAsync(media, srcDir);

            await using Database db = new(dbPath);
            await db.InitializeAsync(TestContext.Current.CancellationToken);
            ImportTask task = new(
                ImportTaskTests.CreateOptions(outDir, tags: "extra"),
                database: db,
                skipDatabase: null,
                trashDatabase: null,
                new()
            )
            {
                ExifToolCommand = stub,
            };
            (int organized, _, _, _, _, _, int failed, _) = await task.ExecuteAsync(
                [jpg],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            organized.Should().Be(0);
            failed.Should().Be(1);
            (await db.GetByPathAsync(jpg, TestContext.Current.CancellationToken)).Should().BeNull();
            sink.Events.Should()
                .NotContain(e =>
                    e.RenderMessage().Contains("Failed to remove", StringComparison.Ordinal)
                );
        }
        finally
        {
            Log.Logger = savedLogger;
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
            File.Delete(dbPath);
        }
    }

    [Fact]
    public async Task ExecuteAsync_RowWriteFailsAndCopyStays_KeepsClaimsAndLogsDestination()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Windows has no Unix file modes");
            return;
        }

        ImportTaskTests.SkipUnlessReadOnlyFolderKeepsFiles();
        string srcDir = ImportTaskTests.TempDir();
        string otherDir = ImportTaskTests.TempDir();
        string outDir = ImportTaskTests.TempDir();
        string dbPath = ImportTaskTests.TempDb();
        CapturingSink sink = new();
        ILogger savedLogger = Log.Logger;
        try
        {
            Log.Logger = new LoggerConfiguration()
                .MinimumLevel.Warning()
                .WriteTo.Sink(sink)
                .CreateLogger();
            (string jpg, string dest) = await ImportTaskTests.CreateTaggedSourceAsync(
                media,
                srcDir
            );
            string destPath = Path.Combine(outDir, dest);
            string copy = Path.Combine(otherDir, "photo.jpg");
            File.Copy(jpg, copy);

            await using Database db = new(dbPath);
            await db.InitializeAsync(TestContext.Current.CancellationToken);
            ImportTask task = new(
                ImportTaskTests.CreateOptions(outDir),
                database: db,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );

            // The lock holds the row write until the folder is read-only, and the trigger then fails it.
            await using SqliteConnection writer = new($"Data Source={dbPath};Pooling=False");
            await writer.OpenAsync(TestContext.Current.CancellationToken);
            await using SqliteCommand command = writer.CreateCommand();
            command.CommandText = "BEGIN IMMEDIATE";
            _ = await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            Task<(int, int, int, int, int, int, int, int)> run = Task.Run(
                () =>
                    task.ExecuteAsync(
                        [jpg, copy],
                        new DirectoryInfo(srcDir),
                        TestContext.Current.CancellationToken
                    ),
                TestContext.Current.CancellationToken
            );
            using (CancellationTokenSource bound = new(TimeSpan.FromSeconds(20)))
            {
                while (!File.Exists(destPath))
                {
                    await Task.Delay(20, bound.Token);
                }
            }
            File.SetUnixFileMode(
                Path.GetDirectoryName(destPath)!,
                UnixFileMode.UserRead | UnixFileMode.UserExecute
            );
            command.CommandText =
                "CREATE TRIGGER fail_rows BEFORE INSERT ON files BEGIN SELECT RAISE(ABORT, 'stub'); END; COMMIT";
            _ = await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            (int organized, _, int skipped, _, _, _, int failed, _) = await run;

            organized.Should().Be(0);
            skipped.Should().Be(1);
            failed.Should().Be(1);
            File.Exists(destPath).Should().BeTrue();
            sink.Events.Should()
                .Contain(e =>
                    e.Level == LogEventLevel.Error
                    && e.RenderMessage().Contains("no database row", StringComparison.Ordinal)
                    && e.RenderMessage().Contains(destPath, StringComparison.Ordinal)
                );
        }
        finally
        {
            Log.Logger = savedLogger;
            ImportTaskTests.RestoreFolder(Path.Combine(outDir, "2024-06"));
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(otherDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
            File.Delete(dbPath);
        }
    }

    [Fact]
    public async Task ExecuteAsync_SidecarWriteFails_WarnsSkippedTagsAndDate()
    {
        string srcDir = ImportTaskTests.TempDir();
        string outDir = ImportTaskTests.TempDir();
        string toolDir = ImportTaskTests.TempDir();
        CapturingSink sink = new();
        ILogger savedLogger = Log.Logger;
        try
        {
            Log.Logger = new LoggerConfiguration()
                .MinimumLevel.Warning()
                .WriteTo.Sink(sink)
                .CreateLogger();
            string datedDir = Path.Combine(srcDir, "2021", "05", "02");
            Directory.CreateDirectory(datedDir);
            string avi = Path.Combine(datedDir, "clip.avi");
            File.Copy(media.SourceFile(TempDirectoryFixture.AviFile), avi);

            ImportTask task = new(
                ImportTaskTests.CreateOptions(outDir, datePath: true, tags: "trip"),
                database: null,
                skipDatabase: null,
                trashDatabase: null,
                new()
            )
            {
                ExifToolCommand = TempDirectoryFixture.WriteExifToolStub(toolDir, "exit 1\n"),
            };
            (int organized, _, _, _, _, _, int failed, _) = await task.ExecuteAsync(
                [avi],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            organized.Should().Be(1);
            failed.Should().Be(0);
            sink.Events.Should()
                .Contain(e =>
                    e.Level == LogEventLevel.Warning
                    && e.RenderMessage().Contains(avi, StringComparison.Ordinal)
                    && e.RenderMessage().Contains("tags [trip]", StringComparison.Ordinal)
                    && e.RenderMessage().Contains("created date", StringComparison.Ordinal)
                );
        }
        finally
        {
            Log.Logger = savedLogger;
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
            Directory.Delete(toolDir, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_DateDryRun_LogsTheDatesAndTagsAndWritesNothing()
    {
        string srcDir = ImportTaskTests.TempDir();
        string outDir = ImportTaskTests.TempDir();
        CapturingSink sink = new();
        ILogger savedLogger = Log.Logger;
        try
        {
            Log.Logger = new LoggerConfiguration()
                .MinimumLevel.Information()
                .WriteTo.Sink(sink)
                .CreateLogger();
            string dated = Path.Combine(srcDir, "dated.jpg");
            string undated = Path.Combine(srcDir, "undated.jpg");
            File.Copy(media.SourceFile(TempDirectoryFixture.SmallJpegFile), dated);
            File.Copy(media.SourceFile(TempDirectoryFixture.SmallJpegFile), undated);
            _ = await Cli.Wrap("exiftool")
                .WithArguments([
                    "-overwrite_original",
                    "-EXIF:DateTimeOriginal=2026:03:04 10:11:12",
                    dated,
                ])
                .ExecuteBufferedAsync(TestContext.Current.CancellationToken);
            string yearOnly = Path.Combine(srcDir, "yearonly.jpg");
            File.Copy(media.SourceFile(TempDirectoryFixture.SmallJpegFile), yearOnly);
            _ = await Cli.Wrap("exiftool")
                .WithArguments(["-overwrite_original", "-XMP:DateTimeOriginal=1987", yearOnly])
                .ExecuteBufferedAsync(TestContext.Current.CancellationToken);

            // An AVI cannot take the date, so its log names the sidecar that gets it.
            string avi = Path.Combine(srcDir, "clip.avi");
            File.Copy(media.SourceFile(TempDirectoryFixture.AviFile), avi);

            ImportTask task = new(
                ImportTaskTests.CreateOptions(
                    outDir,
                    dryRun: true,
                    tags: "album",
                    date: new DateTime(1995, 1, 1)
                ),
                database: null,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );
            (int organized, _, _, _, _, _, int failed, _) = await task.ExecuteAsync(
                [dated, undated, yearOnly, avi],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            organized.Should().Be(4);
            failed.Should().Be(0);
            Directory.GetFiles(outDir, "*", SearchOption.AllDirectories).Should().BeEmpty();
            sink.Events.Where(e => e.Properties.ContainsKey("CreatedDate"))
                .Select(e =>
                    (
                        Text(e, "FilePath"),
                        Text(e, "CreatedDate"),
                        e.Properties.ContainsKey("ReplacedDate") ? Text(e, "ReplacedDate") : ""
                    )
                )
                .Should()
                .BeEquivalentTo([
                    (dated, "1995:01:01 00:00:00", "2026:03:04 10:11:12"),
                    (undated, "1995:01:01 00:00:00", ""),
                    (yearOnly, "1995:01:01 00:00:00", "1987"),
                ]);
            sink.Events.Where(e => e.Properties.ContainsKey("Tags"))
                .Select(e => Text(e, "Tags"))
                .Should()
                .Equal("album", "album", "album");
            sink.Events.Should()
                .ContainSingle(e =>
                    e.Properties.ContainsKey("SidecarPath")
                    && e.Properties["FilePath"].ToString().Contains(avi)
                );
        }
        finally
        {
            Log.Logger = savedLogger;
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
        }

        static string Text(LogEvent logEvent, string property) =>
            logEvent.Properties[property].ToString().Trim('"');
    }

    [Theory]
    [InlineData("Photo.JPG")]
    [InlineData("Photo.Jpg")]
    [InlineData("Photo.jpg")]
    public async Task ExecuteAsync_DryRunExtensionCase_LogsTheLowercaseName(string sourceName)
    {
        string srcDir = ImportTaskTests.TempDir();
        string outDir = ImportTaskTests.TempDir();
        CapturingSink sink = new();
        ILogger savedLogger = Log.Logger;
        try
        {
            Log.Logger = new LoggerConfiguration()
                .MinimumLevel.Information()
                .WriteTo.Sink(sink)
                .CreateLogger();
            string source = Path.Combine(srcDir, sourceName);
            File.Copy(media.SourceFile(TempDirectoryFixture.SmallJpegFile), source);

            ImportTask task = new(
                ImportTaskTests.CreateOptions(outDir, dryRun: true),
                database: null,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );
            _ = await task.ExecuteAsync(
                [source],
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            sink.Events.Where(e =>
                    e.MessageTemplate.Text.StartsWith("Copying", StringComparison.Ordinal)
                )
                .Select(e => e.Properties["DestinationPath"].ToString().Trim('"'))
                .Should()
                .Equal(Path.Combine(outDir, "0001-01", "Photo.jpg"));
            Directory.GetFiles(outDir, "*", SearchOption.AllDirectories).Should().BeEmpty();
            Directory.GetFiles(srcDir).Select(Path.GetFileName).Should().Equal(sourceName);
        }
        finally
        {
            Log.Logger = savedLogger;
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_DryRunSameNameAndDate_SecondReportsNextName()
    {
        string srcDir = ImportTaskTests.TempDir();
        string outDir = ImportTaskTests.TempDir();
        CapturingSink sink = new();
        ILogger savedLogger = Log.Logger;
        try
        {
            Log.Logger = new LoggerConfiguration()
                .MinimumLevel.Information()
                .WriteTo.Sink(sink)
                .CreateLogger();
            List<string> files = [];
            foreach (string sub in new[] { "a", "b" })
            {
                string dir = Path.Combine(srcDir, sub);
                Directory.CreateDirectory(dir);
                string jpg = Path.Combine(dir, "IMG_0001.jpg");
                File.Copy(media.SourceFile(TempDirectoryFixture.SmallJpegFile), jpg);
                files.Add(jpg);
            }

            ImportTask task = new(
                ImportTaskTests.CreateOptions(outDir, dryRun: true),
                database: null,
                skipDatabase: null,
                trashDatabase: null,
                new()
            );
            (int organized, _, _, _, _, _, int failed, _) = await task.ExecuteAsync(
                files,
                new DirectoryInfo(srcDir),
                TestContext.Current.CancellationToken
            );

            organized.Should().Be(2);
            failed.Should().Be(0);
            string[] destinations =
            [
                .. sink
                    .Events.Where(e =>
                        e.MessageTemplate.Text.StartsWith("Copying", StringComparison.Ordinal)
                    )
                    .Select(e => e.Properties["DestinationPath"].ToString().Trim('"')),
            ];
            destinations
                .Should()
                .BeEquivalentTo(
                    Path.Combine(outDir, "0001-01", "IMG_0001.jpg"),
                    Path.Combine(outDir, "0001-01", "IMG_0001_1.jpg")
                );
            sink.Events.Should()
                .ContainSingle(e => e.Level == LogEventLevel.Warning)
                .Which.RenderMessage()
                .Should()
                .Contain(Path.Combine(outDir, "0001-01", "IMG_0001_1.jpg"));
        }
        finally
        {
            Log.Logger = savedLogger;
            Directory.Delete(srcDir, recursive: true);
            Directory.Delete(outDir, recursive: true);
        }
    }
}

public sealed class ImportCopyAndMoveTests : IDisposable
{
    private readonly string _workDir = TempDirectoryFixture.CreateWorkDir();

    private string Source => Path.Combine(_workDir, "source.mp4");

    private string Dest => Path.Combine(_workDir, "library.mp4");

    private string? _otherDir;

    public void Dispose()
    {
        TempDirectoryFixture.DeleteWorkDir(_workDir);
        if (_otherDir is null)
        {
            return;
        }
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                _otherDir,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            );
        }
        Directory.Delete(_otherDir, recursive: true);
    }

    [Fact]
    public async Task CopyToTemporaryAsync_InProgress_HoldsOnlyTheTemporaryName()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Requires File.Copy to read a named pipe");
        await MakePipeAsync(Source);
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(60));

        Task<string> copy = ImportTask.CopyToTemporaryAsync(Source, Dest, CancellationToken.None);
        await using (await WriteToPipeAsync(Source))
        {
            while (!File.Exists(Dest + ".temp"))
            {
                await Task.Delay(20, timeout.Token);
            }
            File.Exists(Dest).Should().BeFalse();
        }
        string tempFile = await copy.WaitAsync(timeout.Token);

        tempFile.Should().Be(Dest + ".temp");
        (await File.ReadAllTextAsync(tempFile, TestContext.Current.CancellationToken))
            .Should()
            .Be("media");
    }

    // Two processes can want one temporary name, and the cleanup of one must leave the copy of the other.
    [Fact]
    public async Task CopyToTemporaryAsync_ManyAtOnce_EachGetsItsOwnCopy()
    {
        const int count = 32;
        string[] sources =
        [
            .. Enumerable.Range(0, count).Select(i => Path.Combine(_workDir, $"source{i}.mp4")),
        ];
        foreach (string source in sources)
        {
            await WriteAsync(source, source);
        }

        string[] copies = await Task.WhenAll(
            sources.Select(source =>
                Task.Run(
                    () => ImportTask.CopyToTemporaryAsync(source, Dest, CancellationToken.None),
                    TestContext.Current.CancellationToken
                )
            )
        );

        copies.Should().OnlyHaveUniqueItems();
        string[] contents = await Task.WhenAll(copies.Select(ReadAsync));
        contents.Should().Equal(sources);
    }

    [Fact]
    public async Task CopyToTemporaryAsync_ReadOnlySource_KeepsItsMode()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Windows has no Unix file modes");
            return;
        }

        await WriteAsync(Source, "media");
        File.SetUnixFileMode(Source, UnixFileMode.UserRead | UnixFileMode.GroupRead);

        string tempFile = await ImportTask.CopyToTemporaryAsync(
            Source,
            Dest,
            CancellationToken.None
        );

        File.GetUnixFileMode(tempFile).Should().Be(UnixFileMode.UserRead | UnixFileMode.GroupRead);
    }

    [Fact]
    public async Task CopyToTemporaryAsync_KilledMidCopy_StopsAndRemovesTheTemporaryFile()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Requires File.Copy to read a named pipe");
        await MakePipeAsync(Source);
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(60));
        using CancellationTokenSource kill = new();

        Task<string> copy = ImportTask.CopyToTemporaryAsync(Source, Dest, kill.Token);
        await using (await WriteToPipeAsync(Source))
        {
            while (!File.Exists(Dest + ".temp"))
            {
                await Task.Delay(20, timeout.Token);
            }

            // The pipe stays open, so the copy itself can never finish here.
            await kill.CancelAsync();
            Func<Task> act = () => copy.WaitAsync(timeout.Token);
            _ = await act.Should().ThrowAsync<OperationCanceledException>();
            timeout.IsCancellationRequested.Should().BeFalse();
            Directory.GetFiles(_workDir).Should().Equal([Source]);
        }
    }

    [Fact]
    public async Task CopyToTemporaryAsync_ReadFailsMidCopy_RemovesTheTemporaryFile()
    {
        // This file opens, and then fails its first read.
        const string unreadable = "/proc/self/mem";
        Assert.SkipUnless(OperatingSystem.IsLinux(), $"Requires {unreadable}");

        Func<Task> copy = () =>
            ImportTask.CopyToTemporaryAsync(unreadable, Dest, CancellationToken.None);

        _ = await copy.Should().ThrowAsync<IOException>();
        Directory.GetFiles(_workDir).Should().BeEmpty();
    }

    [Fact]
    public async Task MoveIntoPlaceAsync_SameVolume_RenamesTheFile()
    {
        await WriteAsync(Source, "media");

        (await MoveAsync(Source, new CancellationToken(canceled: true))).Should().BeTrue();

        // A cancelled kill token ends any copy at once, so only a rename gets here.
        Directory.GetFiles(_workDir).Should().Equal([Dest]);
        (await ReadAsync(Dest)).Should().Be("media");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MoveIntoPlaceAsync_NameTaken_KeepsBothFiles(bool otherVolume)
    {
        string source = otherVolume ? OtherVolumeSource() : Source;
        await WriteAsync(source, "new");
        await WriteAsync(Dest, "old");

        Func<Task> move = () => MoveAsync(source, CancellationToken.None);

        _ = await move.Should().ThrowAsync<IOException>();
        (await ReadAsync(Dest)).Should().Be("old");
        (await ReadAsync(source)).Should().Be("new");
        Directory
            .GetFiles(_workDir)
            .Should()
            .BeEquivalentTo((string[])(otherVolume ? [Dest] : [Source, Dest]));
    }

    [Fact]
    public async Task MoveIntoPlaceAsync_OtherVolume_MovesTheFile()
    {
        string source = OtherVolumeSource();
        await WriteAsync(source, "media");

        (await MoveAsync(source, CancellationToken.None)).Should().BeTrue();

        File.Exists(source).Should().BeFalse();
        Directory.GetFiles(_workDir).Should().Equal([Dest]);
        (await ReadAsync(Dest)).Should().Be("media");
    }

    [Fact]
    public async Task MoveIntoPlaceAsync_OtherVolumeKilled_KeepsOnlyTheSource()
    {
        string source = OtherVolumeSource();
        await WriteAsync(source, "media");

        Func<Task> move = () => MoveAsync(source, new CancellationToken(canceled: true));

        _ = await move.Should().ThrowAsync<OperationCanceledException>();
        (await ReadAsync(source)).Should().Be("media");
        Directory.GetFiles(_workDir).Should().BeEmpty();
    }

    [Fact]
    public async Task MoveIntoPlaceAsync_OtherVolumeSourceCannotBeDeleted_KeepsBoth()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Windows has no Unix file modes");
            return;
        }

        Assert.SkipWhen(Environment.IsPrivilegedProcess, "Root ignores the folder mode");
        string source = OtherVolumeSource();
        await WriteAsync(source, "media");
        File.SetUnixFileMode(_otherDir!, UnixFileMode.UserRead | UnixFileMode.UserExecute);

        (await MoveAsync(source, CancellationToken.None)).Should().BeFalse();

        (await ReadAsync(source)).Should().Be("media");
        Directory.GetFiles(_workDir).Should().Equal([Dest]);
        (await ReadAsync(Dest)).Should().Be("media");
    }

    [Fact]
    public async Task MoveIntoPlaceAsync_OtherVolumeSourceFolderGone_KeepsTheLibraryFile()
    {
        string source = OtherVolumeSource();
        await MakePipeAsync(source);
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(60));

        Task<bool> move = MoveAsync(source, CancellationToken.None);
        await using (await WriteToPipeAsync(source))
        {
            while (!File.Exists(Dest + ".temp"))
            {
                await Task.Delay(20, timeout.Token);
            }

            // A share that drops mid-copy looks the same: the delete fails, and the source is not seen.
            Directory.Delete(_otherDir!, recursive: true);
            _otherDir = null;
        }

        (await move.WaitAsync(timeout.Token)).Should().BeFalse();
        Directory.GetFiles(_workDir).Should().Equal([Dest]);
        (await ReadAsync(Dest)).Should().Be("media");
    }

    // Takes the wanted name alone, so a taken one fails the move.
    private async Task<bool> MoveAsync(string source, CancellationToken killToken)
    {
        (string destFile, bool sourceDeleted) = await ImportTask.MoveIntoPlaceAsync(
            source,
            Dest,
            new FileTrace(source),
            name => NameClaim.TryTake(name, false) ?? throw new IOException("The name is taken"),
            killToken
        );
        destFile.Should().Be(Dest);
        return sourceDeleted;
    }

    [Fact]
    public async Task MoveIntoPlaceAsync_NameTakenDuringTheCopy_ReturnsTheNameTheFileGot()
    {
        string source = OtherVolumeSource();
        await File.WriteAllTextAsync(source, "media", TestContext.Current.CancellationToken);
        string next = Path.Combine(_workDir, "next.mp4");
        int claims = 0;

        (string destFile, bool sourceDeleted) = await ImportTask.MoveIntoPlaceAsync(
            source,
            Dest,
            new FileTrace(source),
            name => NameClaim.TryTake(++claims == 1 ? name : next, false)!,
            CancellationToken.None
        );

        claims.Should().Be(2);
        destFile.Should().Be(next);
        sourceDeleted.Should().BeTrue();
        (await File.ReadAllTextAsync(next, TestContext.Current.CancellationToken))
            .Should()
            .Be("media");
        File.Exists(Dest).Should().BeFalse();
    }

    private string OtherVolumeSource()
    {
        _otherDir = CreateOtherVolumeDir(_workDir);
        return Path.Combine(_otherDir, "source.mp4");
    }

    // Skips where the shared memory folder is missing or on the volume of the given folder.
    internal static string CreateOtherVolumeDir(string workDir)
    {
        const string root = "/dev/shm";
        Assert.SkipUnless(Directory.Exists(root), $"Requires {root}");
        string otherDir = Path.Combine(root, Path.GetFileName(workDir));
        _ = Directory.CreateDirectory(otherDir);
        string probe = Path.Combine(otherDir, "probe");
        File.WriteAllText(probe, string.Empty);
        if (MediaUtilities.TryRename(probe, Path.Combine(workDir, "probe")))
        {
            Directory.Delete(otherDir);
            File.Delete(Path.Combine(workDir, "probe"));
            Assert.Skip($"{root} is on the volume of the temporary folder");
        }
        File.Delete(probe);
        return otherDir;
    }

    private static Task WriteAsync(string path, string text) =>
        File.WriteAllTextAsync(path, text, TestContext.Current.CancellationToken);

    private static Task<string> ReadAsync(string path) =>
        File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);

    internal static async Task MakePipeAsync(string path)
    {
        using System.Diagnostics.Process pipe = System.Diagnostics.Process.Start("mkfifo", path);
        await pipe.WaitForExitAsync(TestContext.Current.CancellationToken);
        pipe.ExitCode.Should().Be(0);
    }

    // The copy stays open until the caller disposes the writer.
    internal static async Task<FileStream> WriteToPipeAsync(string path)
    {
        // Opening a pipe only to write waits for a reader, with no time limit.
        FileStream writer = new(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        await writer.WriteAsync("media"u8.ToArray(), TestContext.Current.CancellationToken);
        await writer.FlushAsync(TestContext.Current.CancellationToken);
        return writer;
    }
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class GlobalLoggerDefinition
{
    internal const string Name = "GlobalLogger";
}

// Collects every event a test logs, from any thread.
internal sealed class CapturingSink : ILogEventSink
{
    internal ConcurrentQueue<LogEvent> Events { get; } = new();

    public void Emit(LogEvent logEvent) => Events.Enqueue(logEvent);
}

// Runs on the thread that logs, so it can hold a run at a known point.
internal sealed class CallbackSink(Action<LogEvent> callback) : ILogEventSink
{
    public void Emit(LogEvent logEvent) => callback(logEvent);
}
