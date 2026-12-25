using System.Buffers.Binary;
using System.Text;
using System.Xml.Linq;
using CliWrap;
using CliWrap.Buffered;
using Microsoft.Data.Sqlite;
using PhotoCleaner;
using Serilog;
using Serilog.Events;

namespace PhotoCleanerTests;

public sealed class ProcessTaskTests(TempDirectoryFixture fixture)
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

    // -- Extension / MIME handling --------------------------------------------

    // A file exiftool cannot open looks like one it cannot parse: an error plus valid JSON.
    // The shared metadata call separates them by opening the file first.
    // A permission problem is therefore never recorded as damaged media, in any command.
    [Fact]
    public async Task GetExifToolJsonAsync_UnreadableFile_Throws()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Skip("File mode permissions are only enforced on Linux");
            return;
        }

        string workDir = TempDirectoryFixture.CreateWorkDir();
        string locked = Path.Combine(workDir, "locked.jpg");
        try
        {
            // Arrange
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), locked);
            File.SetUnixFileMode(locked, UnixFileMode.None);
            using (FileStream? readable = TryOpen(locked))
            {
                if (readable is not null)
                {
                    Assert.Skip("Running with permission to read anything");
                    return;
                }
            }

            // Act
            Func<Task> act = async () =>
                await MediaUtilities.GetExifToolJsonAsync(
                    locked,
                    CancellationToken.None,
                    TestContext.Current.CancellationToken
                );

            // Assert
            await act.Should().ThrowAsync<UnauthorizedAccessException>();
        }
        finally
        {
            if (File.Exists(locked))
            {
                File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    private static FileStream? TryOpen(string path)
    {
        try
        {
            return File.OpenRead(path);
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    [Fact]
    public async Task ExecuteAsync_UnknownExtension_ReturnsUnknownExtension()
    {
        // Arrange
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string filePath = Path.Combine(workDir, "file.xyz");
            File.WriteAllBytes(filePath, []);

            // Act
            (ProcessTask.ProcessResult result, _, _, _) = await CreateContext(filePath);

            // Assert
            result.Should().Be(ProcessTask.ProcessResult.UnknownExtension);
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Fact]
    public async Task ExecuteAsync_MixedCaseExtension_RenamesFile()
    {
        // Arrange
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            // On a case-insensitive filesystem the two names are the same file.
            // The rename is then meaningless and File.Exists cannot distinguish them.
            if (!TempDirectoryFixture.IsFileSystemCaseSensitive(workDir))
            {
                Assert.Skip(
                    "Filesystem is case-insensitive; mixed-case extension rename test only runs on case-sensitive filesystems"
                );
            }

            string filePath = Path.Combine(workDir, "photo.Jpg");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), filePath);

            // Act
            (ProcessTask.ProcessResult result, _, _, _) = await CreateContext(filePath);

            // Assert
            result.Should().Be(ProcessTask.ProcessResult.Reprocess);
            File.Exists(Path.Combine(workDir, "photo.jpg")).Should().BeTrue();
            File.Exists(filePath).Should().BeFalse();
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Theory]
    [InlineData("Photo.JPG", true)]
    [InlineData("Photo.Jpg", true)]
    [InlineData("Photo.jpg", false)]
    public async Task ExecuteAsync_ExtensionCase_LowersOnlyTheExtension(
        string fileName,
        bool renamed
    )
    {
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string filePath = Path.Combine(workDir, fileName);
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), filePath);

            (ProcessTask.ProcessResult result, _, _, _) = await CreateContext(filePath);

            result
                .Should()
                .Be(
                    renamed
                        ? ProcessTask.ProcessResult.Reprocess
                        : ProcessTask.ProcessResult.Success
                );
            Directory.GetFiles(workDir).Select(Path.GetFileName).Should().Equal("Photo.jpg");
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Fact]
    public async Task ExecuteAsync_VariantOfTheWholeNameTaken_RenamesToFreeName()
    {
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            if (!TempDirectoryFixture.IsFileSystemCaseSensitive(workDir))
            {
                Assert.Skip(
                    "Filesystem is case-insensitive; a case-variant name cannot hold a second file"
                );
            }

            string filePath = Path.Combine(workDir, "a.JPG");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), filePath);
            File.Copy(
                fixture.SourceFile(TempDirectoryFixture.SmallPngFile),
                Path.Combine(workDir, "A.jpg")
            );

            (ProcessTask.ProcessResult result, _, _, _) = await CreateContext(filePath);

            result.Should().Be(ProcessTask.ProcessResult.Reprocess);
            Directory
                .GetFiles(workDir)
                .Select(Path.GetFileName)
                .Should()
                .BeEquivalentTo("A.jpg", "a_1.jpg");
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Fact]
    public async Task ExecuteAsync_NameHoldingWildcards_MatchesOnlyItself()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Requires a name holding * and ?");
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string filePath = Path.Combine(workDir, "a*?.JPG");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), filePath);
            File.Copy(
                fixture.SourceFile(TempDirectoryFixture.SmallJpegFile),
                Path.Combine(workDir, "abc.jpg")
            );

            (ProcessTask.ProcessResult result, _, _, _) = await CreateContext(filePath);

            result.Should().Be(ProcessTask.ProcessResult.Reprocess);
            Directory
                .GetFiles(workDir)
                .Select(Path.GetFileName)
                .Should()
                .BeEquivalentTo("abc.jpg", "a*?.jpg");
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    // A first run that holds only the still leaves it processed before its video arrives.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ProcessCommand_UppercaseLivePhotoPair_DeletesTheVideo(
        bool useDatabase,
        bool stillFirst
    )
    {
        string workDir = TempDirectoryFixture.CreateWorkDir();
        string dbDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            CommandLine.Options options = CreateOptions(
                path: workDir,
                dbFile: useDatabase ? new FileInfo(Path.Combine(dbDir, "process.db")) : null
            );
            Task<int> RunAsync() =>
                new ProcessCommand(
                    options,
                    CancellationToken.None,
                    TestContext.Current.CancellationToken
                ).ExecuteAsync();

            // Only a video container takes a ContentIdentifier here, so the brand then makes it a HEIC.
            string still = Path.Combine(workDir, "IMG.HEIC");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.LongVideoFile), still);
            await SetContentIdentifierAsync(still, "test-uuid-uppercase");
            byte[] stillBytes = await File.ReadAllBytesAsync(
                still,
                TestContext.Current.CancellationToken
            );
            "heic"u8.CopyTo(stillBytes.AsSpan(8));
            await File.WriteAllBytesAsync(still, stillBytes, TestContext.Current.CancellationToken);
            if (stillFirst)
            {
                (await RunAsync()).Should().Be(ExitCode.Success);
            }

            string video = Path.Combine(workDir, "IMG.MOV");
            await TempDirectoryFixture.RunFfmpegAsync([
                "-i",
                fixture.SourceFile(TempDirectoryFixture.LiveVideoFile),
                "-c",
                "copy",
                "-f",
                "mov",
                video,
            ]);
            await SetContentIdentifierAsync(video, "test-uuid-uppercase");

            (await RunAsync()).Should().Be(ExitCode.Success);

            Directory
                .GetFiles(workDir)
                .Select(Path.GetFileName)
                .Should()
                .BeEquivalentTo("IMG.heic", "IMG.mov.bak");
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
            TempDirectoryFixture.DeleteWorkDir(dbDir);
        }
    }

    [Fact]
    public async Task ExecuteAsync_MismatchedMimeExtension_RenamesFile()
    {
        // Arrange
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            // JPEG bytes saved with .png extension - MIME mismatch
            string filePath = Path.Combine(workDir, "photo.png");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), filePath);

            // Act
            (ProcessTask.ProcessResult result, _, _, _) = await CreateContext(filePath);

            // Assert
            result.Should().Be(ProcessTask.ProcessResult.Reprocess);
            File.Exists(Path.Combine(workDir, "photo.jpg")).Should().BeTrue();
            File.Exists(filePath).Should().BeFalse();
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Fact]
    public async Task ExecuteAsync_MultipleExtensions_RenamesFile()
    {
        // Arrange
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            // JPEG bytes with compound extension .heic.jpg - GetFileMediaExtension strips it
            string filePath = Path.Combine(workDir, "photo.heic.jpg");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), filePath);

            // Act
            (ProcessTask.ProcessResult result, _, _, _) = await CreateContext(filePath);

            // Assert
            result.Should().Be(ProcessTask.ProcessResult.Reprocess);
            File.Exists(Path.Combine(workDir, "photo.jpg")).Should().BeTrue();
            File.Exists(filePath).Should().BeFalse();
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Fact]
    public async Task ExecuteAsync_NonPreferredExtension_RenamesFile()
    {
        // Arrange
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            // JPEG bytes with .jpeg extension - .jpg is the preferred extension
            string filePath = Path.Combine(workDir, "photo.jpeg");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), filePath);

            // Act
            (ProcessTask.ProcessResult result, _, _, _) = await CreateContext(filePath);

            // Assert
            result.Should().Be(ProcessTask.ProcessResult.Reprocess);
            File.Exists(Path.Combine(workDir, "photo.jpg")).Should().BeTrue();
            File.Exists(filePath).Should().BeFalse();
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_MixedCaseExtensionNameTaken_RenamesToFreeName(bool skipBackup)
    {
        // Arrange
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            // Two case variants are two files only on a case-sensitive filesystem.
            if (!TempDirectoryFixture.IsFileSystemCaseSensitive(workDir))
            {
                Assert.Skip(
                    "Filesystem is case-insensitive; a case-variant name cannot hold a second file"
                );
            }

            string filePath = Path.Combine(workDir, "photo.Jpg");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), filePath);
            string takenPath = Path.Combine(workDir, "photo.jpg");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallPngFile), takenPath);

            // Act
            (ProcessTask.ProcessResult result, _, _, _) = await CreateContext(
                filePath,
                skipBackup: skipBackup
            );

            // Assert
            result.Should().Be(ProcessTask.ProcessResult.Reprocess);
            File.Exists(filePath).Should().BeFalse();
            File.Exists(Path.Combine(workDir, "photo_1.jpg")).Should().BeTrue();
            (await File.ReadAllBytesAsync(takenPath, TestContext.Current.CancellationToken))
                .Should()
                .Equal(
                    await File.ReadAllBytesAsync(
                        fixture.SourceFile(TempDirectoryFixture.SmallPngFile),
                        TestContext.Current.CancellationToken
                    )
                );
            Directory.GetFiles(workDir, "*.bak*").Should().BeEmpty();
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_MixedCaseExtensionCaseInsensitive_KeepsName(bool skipBackup)
    {
        // Arrange
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            // Only a case-insensitive filesystem reports the source under its lowercase name.
            if (TempDirectoryFixture.IsFileSystemCaseSensitive(workDir))
            {
                Assert.Skip(
                    "Filesystem is case-sensitive; a case-only rename cannot meet the source itself"
                );
            }

            string filePath = Path.Combine(workDir, "photo.Jpg");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), filePath);

            // Act
            (ProcessTask.ProcessResult result, _, _, _) = await CreateContext(
                filePath,
                skipBackup: skipBackup
            );

            // Assert
            result.Should().Be(ProcessTask.ProcessResult.Reprocess);
            Directory.GetFiles(workDir).Select(Path.GetFileName).Should().Equal("photo.jpg");
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    // -- Live photos / short videos -------------------------------------------

    [Fact]
    public async Task ExecuteAsync_ShortVideo_DeletesFile()
    {
        // Arrange
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string filePath = Path.Combine(workDir, TempDirectoryFixture.ShortVideoFile);
            File.Copy(fixture.SourceFile(TempDirectoryFixture.ShortVideoFile), filePath);

            // Act
            (ProcessTask.ProcessResult result, _, _, _) = await CreateContext(filePath);

            // Assert
            result.Should().Be(ProcessTask.ProcessResult.Deleted);
            File.Exists(filePath + ".bak").Should().BeTrue();
            File.Exists(filePath).Should().BeFalse();
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Fact]
    public async Task ExecuteAsync_ShortVideoConvertedThisRun_DeletesItAndItsMarkerWithoutBackup()
    {
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string filePath = Path.Combine(workDir, TempDirectoryFixture.ShortVideoFile);
            File.Copy(fixture.SourceFile(TempDirectoryFixture.ShortVideoFile), filePath);
            string originalBackup = Path.Combine(workDir, "original.3gp.bak");
            string marker = originalBackup + UndoTask.MarkerExtension;
            await File.WriteAllBytesAsync(
                originalBackup,
                [1, 2, 3],
                TestContext.Current.CancellationToken
            );
            await File.WriteAllTextAsync(marker, filePath, TestContext.Current.CancellationToken);
            ProcessRunState run = new();
            run.ConvertedOutputs[filePath] = marker;

            (ProcessTask.ProcessResult result, _, _, _) = await ProcessTask.ExecuteAsync(
                CreateOptions(),
                new FileInfo(filePath),
                null,
                null,
                run,
                new FileTrace(filePath),
                CancellationToken.None,
                TestContext.Current.CancellationToken
            );

            result.Should().Be(ProcessTask.ProcessResult.Deleted);
            File.Exists(filePath).Should().BeFalse();
            File.Exists(filePath + ".bak").Should().BeFalse();
            File.Exists(marker).Should().BeFalse();
            File.Exists(originalBackup).Should().BeTrue();
            run.ConvertedOutputs.Should().BeEmpty();
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Fact]
    public async Task ExecuteAsync_ShortVideoNamedByAStaleMarker_IsBackedUp()
    {
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string filePath = Path.Combine(workDir, TempDirectoryFixture.ShortVideoFile);
            File.Copy(fixture.SourceFile(TempDirectoryFixture.ShortVideoFile), filePath);
            string originalBackup = Path.Combine(workDir, "original.3gp.bak");
            await File.WriteAllBytesAsync(
                originalBackup,
                [1, 2, 3],
                TestContext.Current.CancellationToken
            );
            await File.WriteAllTextAsync(
                originalBackup + UndoTask.MarkerExtension,
                filePath,
                TestContext.Current.CancellationToken
            );

            (ProcessTask.ProcessResult result, _, _, _) = await RunWithRecord(filePath, new());

            result.Should().Be(ProcessTask.ProcessResult.Deleted);
            File.Exists(filePath + ".bak").Should().BeTrue();
            File.Exists(originalBackup + UndoTask.MarkerExtension).Should().BeTrue();
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Fact]
    public async Task ExecuteAsync_LivePhotoVideo_DeletesVideoWithMatchingContentIdentifier()
    {
        // Arrange
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string videoPath = Path.Combine(workDir, "livephoto.mp4");
            string imagePath = Path.Combine(workDir, "livephoto.heic");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.LiveVideoFile), videoPath);
            // Use a copy of the video file as companion (ISOBMFF container supports ContentIdentifier)
            File.Copy(fixture.SourceFile(TempDirectoryFixture.LiveVideoFile), imagePath);
            await SetContentIdentifierAsync(videoPath, "test-uuid-livephoto");
            await SetContentIdentifierAsync(imagePath, "test-uuid-livephoto");

            // Act
            (ProcessTask.ProcessResult result, _, _, _) = await CreateContext(videoPath);

            // Assert
            result.Should().Be(ProcessTask.ProcessResult.Deleted);
            File.Exists(videoPath + ".bak").Should().BeTrue();
            File.Exists(videoPath).Should().BeFalse();
            File.Exists(imagePath).Should().BeTrue();
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Fact]
    public async Task ExecuteAsync_LivePhotoHevcSuffix_DeletesVideoWithMatchingContentIdentifier()
    {
        // Arrange - new iPhone naming: IMG_1234_HEVC.mov pairs with IMG_1234.heic
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string videoPath = Path.Combine(workDir, "img_1234_hevc.mp4");
            string imagePath = Path.Combine(workDir, "img_1234.heic");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.LiveVideoFile), videoPath);
            File.Copy(fixture.SourceFile(TempDirectoryFixture.LiveVideoFile), imagePath);
            await SetContentIdentifierAsync(videoPath, "test-uuid-hevc");
            await SetContentIdentifierAsync(imagePath, "test-uuid-hevc");

            // Act
            (ProcessTask.ProcessResult result, _, _, _) = await CreateContext(videoPath);

            // Assert
            result.Should().Be(ProcessTask.ProcessResult.Deleted);
            File.Exists(videoPath + ".bak").Should().BeTrue();
            File.Exists(videoPath).Should().BeFalse();
            File.Exists(imagePath).Should().BeTrue();
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Fact]
    public async Task ExecuteAsync_LivePhotoContentIdentifierMismatch_KeepsVideo()
    {
        // Arrange - same name, different ContentIdentifier: not a live photo pair
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string videoPath = Path.Combine(workDir, "photo.mp4");
            string imagePath = Path.Combine(workDir, "photo.heic");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.LiveVideoFile), videoPath);
            File.Copy(fixture.SourceFile(TempDirectoryFixture.LiveVideoFile), imagePath);
            await SetContentIdentifierAsync(videoPath, "uuid-video-AAA");
            await SetContentIdentifierAsync(imagePath, "uuid-image-BBB");

            // Act
            (ProcessTask.ProcessResult result, _, _, _) = await CreateContext(videoPath);

            // Assert - mismatch means not a live pair, video kept
            result.Should().Be(ProcessTask.ProcessResult.Success);
            File.Exists(videoPath).Should().BeTrue();
            File.Exists(videoPath + ".bak").Should().BeFalse();
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Fact]
    public async Task ExecuteAsync_LivePhotoNoContentIdentifier_KeepsVideo()
    {
        // Arrange - companion image found by name but no ContentIdentifier on either file
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string videoPath = Path.Combine(workDir, "photo.mp4");
            string imagePath = Path.Combine(workDir, "photo.heic");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.LiveVideoFile), videoPath);
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), imagePath);

            // Act - no ContentIdentifier set on either file
            (ProcessTask.ProcessResult result, _, _, _) = await CreateContext(videoPath);

            // Assert - cannot confirm pair without ContentIdentifier, video kept
            result.Should().Be(ProcessTask.ProcessResult.Success);
            File.Exists(videoPath).Should().BeTrue();
            File.Exists(videoPath + ".bak").Should().BeFalse();
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Fact]
    public async Task ExecuteAsync_LongVideoWithMatchingImage_KeepsVideo()
    {
        // Arrange
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string videoPath = Path.Combine(workDir, "longvideo.mp4");
            string imagePath = Path.Combine(workDir, "longvideo.heic");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.LongVideoFile), videoPath);
            File.Copy(fixture.SourceFile(TempDirectoryFixture.LiveVideoFile), imagePath);
            await SetContentIdentifierAsync(videoPath, "test-uuid-long");
            await SetContentIdentifierAsync(imagePath, "test-uuid-long");

            // Act
            (ProcessTask.ProcessResult result, _, _, _) = await CreateContext(videoPath);

            // Assert - long video is always kept regardless of ContentIdentifier match
            result.Should().Be(ProcessTask.ProcessResult.Success);
            File.Exists(videoPath).Should().BeTrue();
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Fact]
    public async Task ExecuteAsync_LiveDurationVideoNoMatchingImage_KeepsVideo()
    {
        // Arrange
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string videoPath = Path.Combine(workDir, "solo.mp4");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.LiveVideoFile), videoPath);

            // Act
            (ProcessTask.ProcessResult result, _, _, _) = await CreateContext(videoPath);

            // Assert - no matching image candidate, so video is kept
            result.Should().Be(ProcessTask.ProcessResult.Success);
            File.Exists(videoPath).Should().BeTrue();
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    // -- Video conversion - remux ---------------------------------------------

    [Fact]
    public async Task ExecuteAsync_MtsFile_RemuxesToMp4()
    {
        // Arrange
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string filePath = Path.Combine(workDir, TempDirectoryFixture.MtsFile);
            File.Copy(fixture.SourceFile(TempDirectoryFixture.MtsFile), filePath);

            // For MPEG-TS, exiftool returns "m2t", so the first pass renames and re-queues.
            // The remux to .mp4 happens on the second pass.
            (ProcessTask.ProcessResult result, _, _, _) = await CreateContext(filePath);

            // Assert
            result.Should().Be(ProcessTask.ProcessResult.Reprocess);
            File.Exists(filePath).Should().BeFalse();
            File.Exists(Path.ChangeExtension(filePath, ".m2t")).Should().BeTrue();
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Fact]
    public async Task ExecuteAsync_M2tsFile_RemuxesToMp4()
    {
        // Arrange
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string filePath = Path.Combine(workDir, TempDirectoryFixture.M2tsFile);
            File.Copy(fixture.SourceFile(TempDirectoryFixture.M2tsFile), filePath);

            // For MPEG-TS, exiftool returns "m2t", so the first pass renames and re-queues.
            // The remux to .mp4 happens on the second pass.
            (ProcessTask.ProcessResult result, _, _, _) = await CreateContext(filePath);

            // Assert
            result.Should().Be(ProcessTask.ProcessResult.Reprocess);
            File.Exists(filePath).Should().BeFalse();
            File.Exists(Path.ChangeExtension(filePath, ".m2t")).Should().BeTrue();
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Fact]
    public async Task ExecuteAsync_MkvFile_RemuxesToMp4()
    {
        // Arrange
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string filePath = Path.Combine(workDir, TempDirectoryFixture.MkvFile);
            File.Copy(fixture.SourceFile(TempDirectoryFixture.MkvFile), filePath);

            // Act
            (ProcessTask.ProcessResult result, _, _, _) = await CreateContext(filePath);

            // Assert
            result.Should().Be(ProcessTask.ProcessResult.Reprocess);
            File.Exists(filePath + ".bak").Should().BeTrue();
            File.Exists(Path.ChangeExtension(filePath, ".mp4")).Should().BeTrue();
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    // -- Video conversion - reencode ------------------------------------------

    [Fact]
    public async Task ExecuteAsync_AviFile_ReencodesToMp4()
    {
        // Arrange
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string filePath = Path.Combine(workDir, TempDirectoryFixture.AviFile);
            File.Copy(fixture.SourceFile(TempDirectoryFixture.AviFile), filePath);

            // Act
            (ProcessTask.ProcessResult result, _, _, _) = await CreateContext(filePath);

            // Assert
            result.Should().Be(ProcessTask.ProcessResult.Reprocess);
            File.Exists(filePath + ".bak").Should().BeTrue();
            File.Exists(Path.ChangeExtension(filePath, ".mp4")).Should().BeTrue();
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Fact]
    public async Task ExecuteAsync_WmvFile_ReencodesToMp4()
    {
        // Arrange
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string filePath = Path.Combine(workDir, TempDirectoryFixture.WmvFile);
            File.Copy(fixture.SourceFile(TempDirectoryFixture.WmvFile), filePath);

            // Act
            (ProcessTask.ProcessResult result, _, _, _) = await CreateContext(filePath);

            // Assert
            result.Should().Be(ProcessTask.ProcessResult.Reprocess);
            File.Exists(filePath + ".bak").Should().BeTrue();
            File.Exists(Path.ChangeExtension(filePath, ".mp4")).Should().BeTrue();
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Fact]
    public async Task ExecuteAsync_3gpFile_ReencodesToMp4()
    {
        // Arrange
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string filePath = Path.Combine(workDir, TempDirectoryFixture.ThreeGpFile);
            File.Copy(fixture.SourceFile(TempDirectoryFixture.ThreeGpFile), filePath);

            // Act
            (ProcessTask.ProcessResult result, _, _, _) = await CreateContext(filePath);

            // Assert
            result.Should().Be(ProcessTask.ProcessResult.Reprocess);
            File.Exists(filePath + ".bak").Should().BeTrue();
            File.Exists(Path.ChangeExtension(filePath, ".mp4")).Should().BeTrue();
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Fact]
    public async Task ExecuteAsync_GifFile_ReencodesToMp4()
    {
        // Arrange
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string filePath = Path.Combine(workDir, TempDirectoryFixture.GifFile);
            File.Copy(fixture.SourceFile(TempDirectoryFixture.GifFile), filePath);

            // Act
            (ProcessTask.ProcessResult result, _, _, _) = await CreateContext(filePath);

            // Assert
            result.Should().Be(ProcessTask.ProcessResult.Reprocess);
            File.Exists(filePath + ".bak").Should().BeTrue();
            File.Exists(Path.ChangeExtension(filePath, ".mp4")).Should().BeTrue();
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Theory]
    [InlineData(".mp4")]
    [InlineData(".MP4")]
    public async Task ExecuteAsync_GifFileWhenMp4AlreadyExists_WritesCompanionWithUniquifiedOutputPath(
        string existingExtension
    )
    {
        // Arrange
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string gifPath = Path.Combine(workDir, TempDirectoryFixture.GifFile);
            File.Copy(fixture.SourceFile(TempDirectoryFixture.GifFile), gifPath);

            // Pre-create a same-stem .mp4 so GetUniqueFileName appends _1
            string canonicalMp4 = Path.ChangeExtension(gifPath, existingExtension);
            File.WriteAllBytes(canonicalMp4, []);

            // Act
            (ProcessTask.ProcessResult result, _, _, _) = await CreateContext(gifPath);

            // Assert
            result.Should().Be(ProcessTask.ProcessResult.Reprocess);
            string bakPath = gifPath + ".bak";
            string companionPath = bakPath + ".out";
            File.Exists(bakPath).Should().BeTrue();
            File.Exists(companionPath).Should().BeTrue();

            string trackedOutput = (
                await File.ReadAllTextAsync(
                    companionPath,
                    cancellationToken: TestContext.Current.CancellationToken
                )
            ).Trim();
            string expectedUnique = Path.Combine(
                workDir,
                Path.GetFileNameWithoutExtension(TempDirectoryFixture.GifFile) + "_1.mp4"
            );
            trackedOutput.Should().Be(expectedUnique);
            File.Exists(trackedOutput).Should().BeTrue();
            File.Exists(canonicalMp4).Should().BeTrue(); // pre-existing mp4 untouched
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    // -- Video conversion - skipbackup ----------------------------------------

    [Fact]
    public async Task ExecuteAsync_GifFile_SkipBackup_NoBackupFilesCreated()
    {
        // Arrange
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string filePath = Path.Combine(workDir, TempDirectoryFixture.GifFile);
            File.Copy(fixture.SourceFile(TempDirectoryFixture.GifFile), filePath);

            // Act
            (ProcessTask.ProcessResult result, _, _, _) = await CreateContext(
                filePath,
                skipBackup: true
            );

            // Assert
            result.Should().Be(ProcessTask.ProcessResult.Reprocess);
            File.Exists(filePath + ".bak").Should().BeFalse();
            File.Exists(filePath + ".bak.out").Should().BeFalse();
            File.Exists(filePath).Should().BeFalse(); // original deleted after conversion
            File.Exists(Path.ChangeExtension(filePath, ".mp4")).Should().BeTrue();
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Theory]
    [InlineData("color=c=red:s=32x32", "-frames:v", "1", false)]
    [InlineData("color=c=red:s=32x32", "-frames:v", "1", true)]
    [InlineData("color=c=red:s=32x32:r=0.5", "-frames:v", "1", false)]
    [InlineData("color=c=red:s=32x32:r=0.5", "-frames:v", "1", true)]
    [InlineData("testsrc=s=32x32:r=10", "-t", "0.5", false)]
    [InlineData("testsrc=s=32x32:r=10", "-t", "0.5", true)]
    public async Task ExecuteAsync_StillOrShortGif_ConvertsToStillImageThatSurvives(
        string source,
        string lengthOption,
        string lengthValue,
        bool skipBackup
    )
    {
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string filePath = Path.Combine(workDir, "clip.gif");
            _ = await Cli.Wrap("ffmpeg")
                .WithArguments([
                    "-nostdin",
                    "-y",
                    "-f",
                    "lavfi",
                    "-i",
                    source,
                    lengthOption,
                    lengthValue,
                    filePath,
                ])
                .ExecuteAsync(TestContext.Current.CancellationToken);

            (ProcessTask.ProcessResult result, _, _, _) = await CreateContext(
                filePath,
                skipBackup: skipBackup
            );
            string stillPath = Path.ChangeExtension(filePath, ".png");
            (ProcessTask.ProcessResult reprocessResult, _, _, _) = await CreateContext(
                stillPath,
                skipBackup: skipBackup
            );

            result.Should().Be(ProcessTask.ProcessResult.Reprocess);
            reprocessResult.Should().Be(ProcessTask.ProcessResult.Success);
            File.Exists(stillPath).Should().BeTrue();
            File.Exists(Path.ChangeExtension(filePath, ".mp4")).Should().BeFalse();
            File.Exists(filePath).Should().BeFalse();
            File.Exists(filePath + ".bak").Should().Be(!skipBackup);
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Fact]
    public async Task ExecuteAsync_RemuxConvertedAgain_KeepsOneMarkerOnTheOriginal()
    {
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string source = Path.Combine(workDir, "clip.m2t");
            // The mkvmerge remux unwraps LATM sound, so the MKV of the first pass fits MP4 in the next.
            await MakeClipAsync(source, "-c:a", "aac", "-mpegts_flags", "latm", "-f", "mpegts");
            string intermediate = Path.Combine(workDir, "clip.mkv");
            string output = Path.Combine(workDir, "clip.mp4");
            string originalMarker = source + ".bak" + UndoTask.MarkerExtension;
            ProcessRunState run = new();

            (ProcessTask.ProcessResult remux, _, _, _) = await RunWithRecord(source, run);

            remux.Should().Be(ProcessTask.ProcessResult.Reprocess);
            run.ConvertedOutputs.Should()
                .ContainKey(intermediate)
                .WhoseValue.Should()
                .Be(originalMarker);

            (ProcessTask.ProcessResult second, _, _, _) = await RunWithRecord(intermediate, run);

            second.Should().Be(ProcessTask.ProcessResult.Reprocess);
            run.ConvertedOutputs.Should().ContainKey(output).WhoseValue.Should().Be(originalMarker);
            File.Exists(intermediate).Should().BeFalse();
            File.Exists(intermediate + ".bak").Should().BeFalse();
            File.Exists(intermediate + ".bak" + UndoTask.MarkerExtension).Should().BeFalse();
            File.Exists(source + ".bak").Should().BeTrue();
            (await File.ReadAllTextAsync(originalMarker, TestContext.Current.CancellationToken))
                .Should()
                .Be(output);
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    private static Task<ProcessTask.ProcessOutcome> RunWithRecord(
        string filePath,
        ProcessRunState run
    ) =>
        ProcessTask.ExecuteAsync(
            CreateOptions(),
            new FileInfo(filePath),
            null,
            null,
            run,
            new FileTrace(filePath),
            CancellationToken.None,
            TestContext.Current.CancellationToken
        );

    [Fact]
    public async Task ExecuteAsync_VideoExactlyAtDuration_DeletesShortClip()
    {
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string filePath = Path.Combine(workDir, "boundary.mp4");
            _ = await Cli.Wrap("ffmpeg")
                .WithArguments([
                    "-nostdin",
                    "-y",
                    "-f",
                    "lavfi",
                    "-i",
                    "testsrc=s=32x32:r=10",
                    "-t",
                    "1.1",
                    "-c:v",
                    "libx264",
                    "-pix_fmt",
                    "yuv420p",
                    filePath,
                ])
                .ExecuteAsync(TestContext.Current.CancellationToken);

            (ProcessTask.ProcessResult result, _, _, _) = await ProcessTask.ExecuteAsync(
                CreateOptions(skipBackup: true, shortVideoDuration: 1.1),
                new FileInfo(filePath),
                null,
                null,
                new ProcessRunState(),
                new FileTrace(filePath),
                CancellationToken.None,
                TestContext.Current.CancellationToken
            );

            result.Should().Be(ProcessTask.ProcessResult.Deleted);
            File.Exists(filePath).Should().BeFalse();
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Fact]
    public async Task ExecuteAsync_GifExactlyAtDuration_ConvertsToStillImage()
    {
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string filePath = Path.Combine(workDir, "boundary.gif");
            _ = await Cli.Wrap("ffmpeg")
                .WithArguments([
                    "-nostdin",
                    "-y",
                    "-f",
                    "lavfi",
                    "-i",
                    "testsrc=s=32x32:r=10",
                    "-t",
                    "1.1",
                    filePath,
                ])
                .ExecuteAsync(TestContext.Current.CancellationToken);

            (ProcessTask.ProcessResult result, _, _, _) = await ProcessTask.ExecuteAsync(
                CreateOptions(skipBackup: true, shortVideoDuration: 1.1),
                new FileInfo(filePath),
                null,
                null,
                new ProcessRunState(),
                new FileTrace(filePath),
                CancellationToken.None,
                TestContext.Current.CancellationToken
            );

            result.Should().Be(ProcessTask.ProcessResult.Reprocess);
            File.Exists(Path.ChangeExtension(filePath, ".png")).Should().BeTrue();
            File.Exists(Path.ChangeExtension(filePath, ".mp4")).Should().BeFalse();
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Fact]
    public async Task ExecuteAsync_Gif87aStill_ConvertsToStillImage()
    {
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string filePath = Path.Combine(workDir, "still.gif");
            await File.WriteAllBytesAsync(
                filePath,
                [
                    .. "GIF87a"u8,
                    0x01,
                    0x00,
                    0x01,
                    0x00,
                    0x80,
                    0x00,
                    0x00,
                    0xFF,
                    0x00,
                    0x00,
                    0x00,
                    0x00,
                    0x00,
                    0x2C,
                    0x00,
                    0x00,
                    0x00,
                    0x00,
                    0x01,
                    0x00,
                    0x01,
                    0x00,
                    0x00,
                    0x02,
                    0x02,
                    0x44,
                    0x01,
                    0x00,
                    0x3B,
                ],
                TestContext.Current.CancellationToken
            );
            BufferedCommandResult probe = await Cli.Wrap("ffprobe")
                .WithArguments([
                    "-loglevel",
                    "error",
                    "-show_entries",
                    "format=duration",
                    "-of",
                    "default=nw=1:nk=1",
                    filePath,
                ])
                .ExecuteBufferedAsync(TestContext.Current.CancellationToken);
            probe.StandardOutput.Trim().Should().Be("N/A");

            (ProcessTask.ProcessResult result, _, _, _) = await CreateContext(
                filePath,
                skipBackup: true
            );

            result.Should().Be(ProcessTask.ProcessResult.Reprocess);
            File.Exists(Path.ChangeExtension(filePath, ".png")).Should().BeTrue();
            File.Exists(filePath).Should().BeFalse();
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Theory]
    [InlineData("2009-01-02_clip.avi", "", true, "2009:01:02 00:00:00")]
    [InlineData("20090102_030405123_iOS.avi", "", true, "2009:01:02 03:04:05")]
    [InlineData("clip.avi", "2009-01-02", true, "2009:01:02 00:00:00")]
    [InlineData("clip.avi", "2009/01/02", true, "2009:01:02 00:00:00")]
    [InlineData("clip.avi", "", true, "0000:00:00 00:00:00")]
    [InlineData("clip.avi", "0001/01/01", true, "0000:00:00 00:00:00")]
    [InlineData("2009-01-02_clip.avi", "", false, "0000:00:00 00:00:00")]
    public async Task ExecuteAsync_ConvertedUndatedSource_DatePathDatesTheOutput(
        string fileName,
        string folder,
        bool datePath,
        string expected
    )
    {
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string root = Path.Combine(workDir, "2015-06-07");
            string dir = Directory.CreateDirectory(Path.Combine(root, folder)).FullName;
            string filePath = Path.Combine(dir, fileName);
            File.Copy(fixture.SourceFile(TempDirectoryFixture.AviFile), filePath);

            (await RunAsync(filePath, datePath, root))
                .Should()
                .NotBe(ProcessTask.ProcessResult.Failure);

            (await ReadVideoDateAsync(Path.ChangeExtension(filePath, ".mp4")))
                .Should()
                .Be(expected);
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Fact]
    public async Task ExecuteAsync_ConvertedDatedSource_DatePathKeepsTheEmbeddedDate()
    {
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string filePath = Path.Combine(workDir, "2009-01-02_clip.mov");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.PcmMovFile), filePath);
            _ = await Cli.Wrap("exiftool")
                .WithArguments([
                    "-overwrite_original",
                    "-QuickTime:CreateDate=2021:05:02 01:02:03",
                    filePath,
                ])
                .ExecuteBufferedAsync(TestContext.Current.CancellationToken);

            (await RunAsync(filePath, datePath: true, workDir))
                .Should()
                .NotBe(ProcessTask.ProcessResult.Failure);

            (await ReadVideoDateAsync(Path.ChangeExtension(filePath, ".mp4")))
                .Should()
                .Be("2021:05:02 01:02:03");
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Theory]
    [InlineData("-TagsFromFile", false)]
    [InlineData("-TagsFromFile", true)]
    [InlineData("CreateDate=", false)]
    [InlineData("CreateDate=", true)]
    public async Task ExecuteAsync_ConvertedMetadataWriteFails_KeepsOriginal(
        string failOn,
        bool skipBackup
    )
    {
        // Arrange
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string filePath = Path.Combine(workDir, TempDirectoryFixture.PcmMovFile);
            File.Copy(fixture.SourceFile(TempDirectoryFixture.PcmMovFile), filePath);
            _ = await Cli.Wrap("exiftool")
                .WithArguments([
                    "-overwrite_original",
                    "-QuickTime:CreateDate=2021:05:02 00:00:00",
                    filePath,
                ])
                .ExecuteBufferedAsync(TestContext.Current.CancellationToken);
            byte[] original = await File.ReadAllBytesAsync(
                filePath,
                TestContext.Current.CancellationToken
            );
            string stub = ExifToolWriteStub(Path.Combine(workDir, "stub"), failOn);

            // Act
            ProcessTask task = new(
                CreateOptions(skipBackup: skipBackup),
                new FileInfo(filePath),
                null,
                null,
                new ProcessRunState(),
                new FileTrace(filePath),
                CancellationToken.None,
                TestContext.Current.CancellationToken
            )
            {
                ExifToolCommand = stub,
            };
            (ProcessTask.ProcessResult result, ReportReason reason, _, _) =
                await task.ExecuteAsync();

            // Assert
            result.Should().Be(ProcessTask.ProcessResult.Failure);
            reason.Should().Be(ReportReason.MetadataWriteFailed);
            (await File.ReadAllBytesAsync(filePath, TestContext.Current.CancellationToken))
                .Should()
                .Equal(original);
            Directory.GetFiles(workDir).Should().Equal([filePath]);
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_ConvertedMetadataWrites_RunBeforeTheOriginalMoves(
        bool skipBackup
    )
    {
        // Arrange
        string workDir = TempDirectoryFixture.CreateWorkDir();
        string stubDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string filePath = Path.Combine(workDir, TempDirectoryFixture.PcmMovFile);
            File.Copy(fixture.SourceFile(TempDirectoryFixture.PcmMovFile), filePath);
            _ = await Cli.Wrap("exiftool")
                .WithArguments([
                    "-overwrite_original",
                    "-QuickTime:CreateDate=2021:05:02 00:00:00",
                    filePath,
                ])
                .ExecuteBufferedAsync(TestContext.Current.CancellationToken);
            DateTime sourceTime = new(2020, 3, 4, 5, 6, 7, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(filePath, sourceTime);
            string listing = Path.Combine(stubDir, "listing");
            ProcessTask task = new(
                CreateOptions(skipBackup: skipBackup),
                new FileInfo(filePath),
                null,
                null,
                new ProcessRunState(),
                new FileTrace(filePath),
                CancellationToken.None,
                TestContext.Current.CancellationToken
            )
            {
                ExifToolCommand = TempDirectoryFixture.WriteListingExifToolStub(stubDir, listing),
            };

            // Act
            (ProcessTask.ProcessResult result, _, string? output, _) = await task.ExecuteAsync();

            // Assert
            result.Should().Be(ProcessTask.ProcessResult.Reprocess);
            string temp = Path.GetFileName(Path.ChangeExtension(filePath, ".temp"));
            string[] names = await File.ReadAllLinesAsync(
                listing,
                TestContext.Current.CancellationToken
            );
            names.Distinct().Should().BeEquivalentTo([Path.GetFileName(filePath), temp]);
            File.GetLastWriteTimeUtc(output!).Should().Be(sourceTime);
            ExifToolJson? metadata = await MediaUtilities.GetExifToolJsonAsync(
                output!,
                CancellationToken.None,
                TestContext.Current.CancellationToken
            );
            metadata!.GetDateString().Should().StartWith("2021:05:02");
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
            TempDirectoryFixture.DeleteWorkDir(stubDir);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_ConvertedOutputCannotBePlaced_KeepsOriginal(bool skipBackup)
    {
        // Arrange
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string filePath = Path.Combine(workDir, TempDirectoryFixture.PcmMovFile);
            File.Copy(fixture.SourceFile(TempDirectoryFixture.PcmMovFile), filePath);
            _ = Directory.CreateDirectory(Path.ChangeExtension(filePath, ".mp4"));

            // Act
            Func<Task> act = () => CreateContext(filePath, skipBackup: skipBackup);

            // Assert
            await act.Should().ThrowAsync<IOException>();
            Directory.GetFiles(workDir).Should().Equal([filePath]);
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_ConvertedMetadataWriteThrows_KeepsOriginal(bool skipBackup)
    {
        // Arrange
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string filePath = Path.Combine(workDir, TempDirectoryFixture.PcmMovFile);
            File.Copy(fixture.SourceFile(TempDirectoryFixture.PcmMovFile), filePath);
            byte[] original = await File.ReadAllBytesAsync(
                filePath,
                TestContext.Current.CancellationToken
            );
            ProcessTask task = new(
                CreateOptions(skipBackup: skipBackup),
                new FileInfo(filePath),
                null,
                null,
                new ProcessRunState(),
                new FileTrace(filePath),
                CancellationToken.None,
                TestContext.Current.CancellationToken
            )
            {
                ExifToolCommand = Path.Combine(workDir, "missing", "exiftool"),
            };

            // Act
            Func<Task> act = task.ExecuteAsync;

            // Assert
            await act.Should().ThrowAsync<Exception>();
            (await File.ReadAllBytesAsync(filePath, TestContext.Current.CancellationToken))
                .Should()
                .Equal(original);
            Directory.GetFiles(workDir).Should().Equal([filePath]);
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    private static string ExifToolWriteStub(string dir, string failOn) =>
        TempDirectoryFixture.WriteExifToolStub(
            dir,
            $"case \"$*\" in *{failOn}*) echo 'Error: stub write failure' >&2; exit 1;; esac\nexit 0\n"
        );

    // -- Video conversion - odd dimensions ------------------------------------

    [Theory]
    [InlineData(25, 70, 26, 70)]
    [InlineData(64, 33, 64, 34)]
    public async Task ExecuteAsync_GifFileOddDimensions_PadsToEvenDimensions(
        int width,
        int height,
        int expectedWidth,
        int expectedHeight
    )
    {
        // Arrange
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string filePath = Path.Combine(workDir, "odd.gif");
            _ = await Cli.Wrap("ffmpeg")
                .WithArguments([
                    "-nostdin",
                    "-y",
                    "-f",
                    "lavfi",
                    "-i",
                    $"testsrc=s={width}x{height}:r=5",
                    "-t",
                    "2",
                    filePath,
                ])
                .ExecuteAsync(TestContext.Current.CancellationToken);

            // Act
            (ProcessTask.ProcessResult result, _, _, _) = await CreateContext(filePath);

            // Assert
            result.Should().Be(ProcessTask.ProcessResult.Reprocess);
            string outputPath = Path.ChangeExtension(filePath, ".mp4");
            File.Exists(outputPath).Should().BeTrue();
            BufferedCommandResult probe = await Cli.Wrap("ffprobe")
                .WithArguments([
                    "-loglevel",
                    "error",
                    "-select_streams",
                    "v:0",
                    "-show_entries",
                    "stream=width,height",
                    "-of",
                    "csv=p=0",
                    outputPath,
                ])
                .ExecuteBufferedAsync(TestContext.Current.CancellationToken);
            probe.StandardOutput.Trim().Should().Be($"{expectedWidth},{expectedHeight}");
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    // -- Video conversion - PCM audio -----------------------------------------

    [Fact]
    public async Task ExecuteAsync_MovWithPcmAudio_ReencodesAudio()
    {
        // Arrange
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string filePath = Path.Combine(workDir, TempDirectoryFixture.PcmMovFile);
            File.Copy(fixture.SourceFile(TempDirectoryFixture.PcmMovFile), filePath);

            // Act
            (ProcessTask.ProcessResult result, _, _, _) = await CreateContext(filePath);

            // For QuickTime, exiftool returns "mov", which matches the extension, so no rename occurs.
            // PCM audio is detected and re-encoded directly in the first pass.
            result.Should().Be(ProcessTask.ProcessResult.Reprocess);
            File.Exists(filePath).Should().BeFalse();
            File.Exists(filePath + ".bak").Should().BeTrue();
            File.Exists(Path.ChangeExtension(filePath, ".mp4")).Should().BeTrue();
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Fact]
    public async Task ExecuteAsync_MovWithAacAudio_NoConversion()
    {
        // Arrange
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string filePath = Path.Combine(workDir, TempDirectoryFixture.AacMovFile);
            File.Copy(fixture.SourceFile(TempDirectoryFixture.AacMovFile), filePath);

            // Act
            (ProcessTask.ProcessResult result, _, _, _) = await CreateContext(filePath);

            // For QuickTime, exiftool returns "mov", which matches the extension, so no rename occurs.
            // AAC audio needs no conversion, so the file is left as-is.
            result.Should().Be(ProcessTask.ProcessResult.Success);
            File.Exists(filePath).Should().BeTrue();
            File.Exists(Path.ChangeExtension(filePath, ".mp4")).Should().BeFalse();
            File.Exists(filePath + ".bak").Should().BeFalse();
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Fact]
    public async Task ExecuteAsync_Mp4WithPcmAudio_ReencodesAudio()
    {
        // Arrange
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string filePath = Path.Combine(workDir, TempDirectoryFixture.PcmMp4File);
            File.Copy(fixture.SourceFile(TempDirectoryFixture.PcmMp4File), filePath);

            // Act - second pass: .mp4 with PCM audio triggers audio reencode
            (ProcessTask.ProcessResult result, _, _, _) = await CreateContext(filePath);

            // Assert - original backed up, re-encoded output has same path
            result.Should().Be(ProcessTask.ProcessResult.Reprocess);
            File.Exists(filePath + ".bak").Should().BeTrue();
            File.Exists(filePath).Should().BeTrue();
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Fact]
    public async Task ExecuteAsync_Mp4WithPcmAudio_SkipBackup_KeepsSameName()
    {
        // Arrange
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string filePath = Path.Combine(workDir, TempDirectoryFixture.PcmMp4File);
            File.Copy(fixture.SourceFile(TempDirectoryFixture.PcmMp4File), filePath);

            // Act
            (ProcessTask.ProcessResult result, _, _, _) = await CreateContext(
                filePath,
                skipBackup: true
            );

            // Assert
            result.Should().Be(ProcessTask.ProcessResult.Reprocess);
            File.Exists(filePath).Should().BeTrue();
            Directory.GetFiles(workDir).Should().ContainSingle();
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Fact]
    public async Task ExecuteAsync_Mp4WithAacAudio_ReturnsSuccess()
    {
        // Arrange
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string filePath = Path.Combine(workDir, TempDirectoryFixture.AacMp4File);
            File.Copy(fixture.SourceFile(TempDirectoryFixture.AacMp4File), filePath);

            // Act - second pass: .mp4 with AAC audio requires no conversion
            (ProcessTask.ProcessResult result, _, _, _) = await CreateContext(filePath);

            // Assert
            result.Should().Be(ProcessTask.ProcessResult.Success);
            File.Exists(filePath).Should().BeTrue();
            File.Exists(filePath + ".bak").Should().BeFalse();
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Fact]
    public async Task ExecuteAsync_PcmMp4WithContentIdentifier_PreservesContentIdentifierAfterConversion()
    {
        // The first pass re-encodes the audio, since no companion image exists yet.
        // The companion is then added and the second pass deletes the video as a live photo.
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string videoPath = Path.Combine(workDir, "livephoto.mp4");
            string imagePath = Path.Combine(workDir, "livephoto.heic");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.PcmMp4File), videoPath);
            await SetContentIdentifierAsync(videoPath, "test-uuid-pcm-preserved");

            // Act - first pass: no companion yet -> PCM audio re-encoded, .mp4 queued for reprocess
            (ProcessTask.ProcessResult firstResult, _, _, _) = await CreateContext(videoPath);

            // Assert - first pass queues for reprocess; original backed up
            firstResult.Should().Be(ProcessTask.ProcessResult.Reprocess);
            File.Exists(videoPath).Should().BeTrue();
            File.Exists(videoPath + ".bak").Should().BeTrue();

            // Add companion image so live photo detection fires on second pass
            File.Copy(fixture.SourceFile(TempDirectoryFixture.LiveVideoFile), imagePath);
            await SetContentIdentifierAsync(imagePath, "test-uuid-pcm-preserved");

            // Act - second pass: live photo detection on the re-encoded .mp4
            (ProcessTask.ProcessResult secondResult, _, _, _) = await CreateContext(videoPath);

            // Assert - ContentIdentifier was preserved through PCM re-encoding, video is deleted
            secondResult.Should().Be(ProcessTask.ProcessResult.Deleted);
            File.Exists(videoPath + ".bak").Should().BeTrue();
            File.Exists(videoPath).Should().BeFalse();
            File.Exists(imagePath).Should().BeTrue();
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    // -- exiftool validation ---------------------------------------------------

    [Fact]
    public async Task ExecuteAsync_FileWithValidationWarnings_IsNotTreatedAsInvalid()
    {
        // A truncated JPEG makes exiftool report "1 Warning: JPEG format error".
        // Warnings must stay advisory, since roughly three quarters of healthy files carry one.
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            // Arrange
            string filePath = Path.Combine(workDir, "truncated.jpg");
            byte[] source = await File.ReadAllBytesAsync(
                fixture.SourceFile(TempDirectoryFixture.SmallJpegFile),
                TestContext.Current.CancellationToken
            );
            await File.WriteAllBytesAsync(
                filePath,
                source[..(source.Length / 2)],
                TestContext.Current.CancellationToken
            );

            // Act
            (ProcessTask.ProcessResult result, _, _, _) = await CreateContext(filePath);

            // Assert
            result.Should().NotBe(ProcessTask.ProcessResult.Invalid);
            File.Exists(filePath).Should().BeTrue();
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Fact]
    public async Task ExecuteAsync_FileExifToolErrorsOn_ReturnsInvalid()
    {
        // On exactly these files, exiftool exits non-zero while still emitting the JSON verdict.
        // Without validation disabled on that call this path throws and is counted as a failure.
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            // Arrange
            string filePath = Path.Combine(workDir, "garbage.jpg");
            await File.WriteAllBytesAsync(
                filePath,
                [.. Enumerable.Range(0, 500).Select(i => (byte)(i % 251))],
                TestContext.Current.CancellationToken
            );

            // Act
            (ProcessTask.ProcessResult result, _, _, _) = await CreateContext(filePath);

            // Assert
            result.Should().Be(ProcessTask.ProcessResult.Invalid);
            File.Exists(filePath).Should().BeTrue();
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Fact]
    public async Task ExecuteAsync_HealthyFile_ReturnsSuccessWithValidationEnabled()
    {
        // Guards the always-on -validate addition: it must not perturb the existing pipeline.
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            // Arrange
            string filePath = Path.Combine(workDir, "photo.jpg");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), filePath);

            // Act
            (ProcessTask.ProcessResult result, _, _, _) = await CreateContext(filePath);

            // Assert
            result.Should().Be(ProcessTask.ProcessResult.Success);
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    // -- Timestamp preservation -----------------------------------------------

    [Fact]
    public async Task ExecuteAsync_MkvFile_ConversionPreservesLastWriteTime()
    {
        // Arrange
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string filePath = Path.Combine(workDir, TempDirectoryFixture.MkvFile);
            File.Copy(fixture.SourceFile(TempDirectoryFixture.MkvFile), filePath);
            DateTime originalMtime = new(2019, 7, 22, 14, 30, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(filePath, originalMtime);

            // Act
            (ProcessTask.ProcessResult result, _, _, _) = await CreateContext(filePath);

            // Assert - ffmpeg and exiftool both reset mtime; original must be restored on output
            result.Should().Be(ProcessTask.ProcessResult.Reprocess);
            string outputFile = Path.ChangeExtension(filePath, ".mp4");
            File.Exists(outputFile).Should().BeTrue();
            File.GetLastWriteTimeUtc(outputFile)
                .Should()
                .BeCloseTo(originalMtime, TimeSpan.FromSeconds(1));
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    // -- GetUniqueFileName -----------------------------------------------------

    [Fact]
    public void GetUniqueFileName_CaseVariantHoldsTheNumber_TakesTheNextFreeNumber()
    {
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            File.WriteAllBytes(Path.Combine(workDir, "photo_1.jpg"), []);
            int counter = 1;

            string result = ProcessCommand.GetUniqueFileName(
                Path.Combine(workDir, "photo.JPG"),
                ref counter
            );

            result.Should().Be(Path.Combine(workDir, "photo_2.JPG"));
            counter.Should().Be(3);
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Fact]
    public void GetUniqueFileName_FileDoesNotExist_ReturnsSamePath()
    {
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string filePath = Path.Combine(workDir, "output.mp4");

            string result = MediaUtilities.GetUniqueFileName(filePath);

            result.Should().Be(filePath);
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Fact]
    public void GetUniqueFileName_FileExists_AppendsUnderscore1()
    {
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string filePath = Path.Combine(workDir, "output.mp4");
            File.WriteAllBytes(filePath, []);

            string result = MediaUtilities.GetUniqueFileName(filePath);

            result.Should().Be(Path.Combine(workDir, "output_1.mp4"));
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Fact]
    public void GetUniqueFileName_FileAndUnderscore1Exist_AppendsUnderscore2()
    {
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string filePath = Path.Combine(workDir, "output.mp4");
            File.WriteAllBytes(filePath, []);
            File.WriteAllBytes(Path.Combine(workDir, "output_1.mp4"), []);

            string result = MediaUtilities.GetUniqueFileName(filePath);

            result.Should().Be(Path.Combine(workDir, "output_2.mp4"));
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Theory]
    [InlineData(TempDirectoryFixture.SmallJpegFile, "photo.png", "photo.jpg", "photo_1.jpg")]
    [InlineData(TempDirectoryFixture.PcmMovFile, "clip.mov", "clip.mp4", "clip_1.mp4")]
    public async Task ExecuteAsync_NameReservedByAnotherFlow_TakesTheNextNameAndReleasesIt(
        string sourceFile,
        string name,
        string reservedName,
        string expectedName
    )
    {
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string filePath = Path.Combine(workDir, name);
            File.Copy(fixture.SourceFile(sourceFile), filePath);
            string expected = Path.Combine(workDir, expectedName);
            ProcessRunState run = new();
            _ = run.ReserveFreeName(Path.Combine(workDir, reservedName), _ => false);

            (ProcessTask.ProcessResult result, _, string? rerunPath, _) = await RunWithRecord(
                filePath,
                run
            );

            result.Should().Be(ProcessTask.ProcessResult.Reprocess);
            rerunPath.Should().Be(expected);
            File.Exists(expected).Should().BeTrue();
            run.ReserveFreeName(expected, _ => false).Should().Be(expected);
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Fact]
    public async Task ProcessCommand_RenamedFilesShareATarget_KeepsEveryFileAndSettlesInOneRun()
    {
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            // Every name holds a JPEG, so each file but photo.jpg is renamed onto a name already taken
            string[] names = ["photo.jpg", "photo.png", "photo.heic", "photo.jpg.dng"];
            foreach (string name in names)
            {
                File.Copy(
                    fixture.SourceFile(TempDirectoryFixture.SmallJpegFile),
                    Path.Combine(workDir, name)
                );
            }

            int first = await RunCommandAsync(workDir);
            string[] settled = GetNames(workDir);
            int second = await RunCommandAsync(workDir);

            first.Should().Be(ExitCode.Success);
            settled.Should().Equal("photo.jpg", "photo_1.jpg", "photo_2.jpg", "photo_3.jpg");
            second.Should().Be(ExitCode.Success);
            GetNames(workDir).Should().Equal(settled);
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Fact]
    public async Task ProcessCommand_BackupNameTakenInAnotherCase_UndoRestoresBothFiles()
    {
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            Assert.SkipUnless(
                TempDirectoryFixture.IsFileSystemCaseSensitive(workDir),
                "Two names that differ only in case need a case-sensitive file system"
            );
            byte[] earlier = [1, 2, 3];
            string source = Path.Combine(workDir, "IMG.MOV");
            await MakeClipAsync(source, "-c:a", "aac", "-t", "0.5", "-f", "mov");
            byte[] video = await File.ReadAllBytesAsync(
                source,
                TestContext.Current.CancellationToken
            );
            await File.WriteAllBytesAsync(
                source + ".bak",
                earlier,
                TestContext.Current.CancellationToken
            );

            (await RunCommandAsync(workDir)).Should().Be(ExitCode.Success);
            (await RunCommandAsync(workDir)).Should().Be(ExitCode.Success);
            GetNames(workDir).Should().Equal("IMG.MOV.bak", "IMG.mov.bak1");
            _ = new UndoTask(CreateOptions(), MediaUtilities.PathComparer).Execute(
                Directory.GetFiles(workDir),
                cancellationToken: TestContext.Current.CancellationToken
            );

            GetNames(workDir).Should().Equal("IMG.MOV", "IMG.mov");
            (
                await File.ReadAllBytesAsync(
                    Path.Combine(workDir, "IMG.MOV"),
                    TestContext.Current.CancellationToken
                )
            )
                .Should()
                .Equal(earlier);
            (
                await File.ReadAllBytesAsync(
                    Path.Combine(workDir, "IMG.mov"),
                    TestContext.Current.CancellationToken
                )
            )
                .Should()
                .Equal(video);
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    private static string[] GetNames(string workDir) =>
        [
            .. Directory
                .GetFiles(workDir)
                .Select(file => Path.GetFileName(file))
                .Order(StringComparer.Ordinal),
        ];

    private static Task<int> RunCommandAsync(string workDir) =>
        new ProcessCommand(
            CreateOptions(path: workDir),
            CancellationToken.None,
            TestContext.Current.CancellationToken
        ).ExecuteAsync();

    // -- TrashDb: file matching trash hash is deleted from disk, its row stays --

    [Fact]
    public async Task ExecuteAsync_TrashDb_MatchingFile_DeletedFromDiskAndRowKept()
    {
        string workDir = TempDirectoryFixture.CreateWorkDir();
        string dbPath = Path.Combine(workDir, "Process.db");
        string trashDbPath = Path.Combine(workDir, "Trash.db");
        try
        {
            string filePath = Path.Combine(workDir, "photo.jpg");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), filePath);
            (string _, string sha1) = await Database.ComputeHashesAsync(
                filePath,
                cancellationToken: TestContext.Current.CancellationToken
            );

            await using Database db = new(dbPath);
            await db.InitializeAsync(TestContext.Current.CancellationToken);
            await using TrashDatabase trashDb = new(trashDbPath);
            await trashDb.InitializeAsync(TestContext.Current.CancellationToken);
            await trashDb.InsertHashAsync(
                sha1,
                cancellationToken: TestContext.Current.CancellationToken
            );

            ProcessRunState run = new();
            run.ConvertedOutputs[filePath] = Path.Combine(workDir, "photo.png.bak.out");

            (ProcessTask.ProcessResult result, _, _, _) = await ProcessTask.ExecuteAsync(
                CreateOptions(),
                new FileInfo(filePath),
                db,
                trashDb,
                run,
                new FileTrace(filePath),
                CancellationToken.None,
                TestContext.Current.CancellationToken
            );

            result.Should().Be(ProcessTask.ProcessResult.Deleted);
            File.Exists(filePath).Should().BeFalse();
            run.ConvertedOutputs.Should().BeEmpty();
            FileRecord? row = await db.GetByPathAsync(
                filePath,
                cancellationToken: TestContext.Current.CancellationToken
            );
            row.Should().NotBeNull();
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Fact]
    public async Task ExecuteAsync_TrashDb_NonMatchingFile_NotDeleted()
    {
        string workDir = TempDirectoryFixture.CreateWorkDir();
        string dbPath = Path.Combine(workDir, "Process.db");
        string trashDbPath = Path.Combine(workDir, "Trash.db");
        try
        {
            string filePath = Path.Combine(workDir, "photo.jpg");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), filePath);

            await using Database db = new(dbPath);
            await db.InitializeAsync(TestContext.Current.CancellationToken);
            await using TrashDatabase trashDb = new(trashDbPath);
            await trashDb.InitializeAsync(TestContext.Current.CancellationToken);
            await trashDb.InsertHashAsync(
                "0000000000000000000000000000000000000000",
                cancellationToken: TestContext.Current.CancellationToken
            );

            (ProcessTask.ProcessResult result, _, _, _) = await ProcessTask.ExecuteAsync(
                CreateOptions(),
                new FileInfo(filePath),
                db,
                trashDb,
                new ProcessRunState(),
                new FileTrace(filePath),
                CancellationToken.None,
                TestContext.Current.CancellationToken
            );

            result.Should().NotBe(ProcessTask.ProcessResult.Deleted);
            File.Exists(filePath).Should().BeTrue();
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_TrashDb_MetadataOnlyCopy_DeletedOnlyWithImageHash(bool imageHash)
    {
        string workDir = TempDirectoryFixture.CreateWorkDir();
        string dbPath = Path.Combine(workDir, "Process.db");
        string trashDbPath = Path.Combine(workDir, "Trash.db");
        try
        {
            // The trashed asset is the original, and the file on disk differs only in metadata
            string original = Path.Combine(workDir, "IMG_1234.jpg");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), original);
            (string _, string sha1) = await Database.ComputeHashesAsync(
                original,
                cancellationToken: TestContext.Current.CancellationToken
            );
            string? originalImageHash = (
                await MediaUtilities.GetCatalogExifToolJsonAsync(
                    original,
                    CancellationToken.None,
                    TestContext.Current.CancellationToken
                )
            )?.ImageDataHash;
            originalImageHash.Should().NotBeNullOrEmpty();
            string filePath = Path.Combine(workDir, "processed", "IMG_1234.jpg");
            _ = Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
            File.Copy(original, filePath);
            _ = await Cli.Wrap("exiftool")
                .WithArguments(["-overwrite_original", "-XMP:Subject=extra", filePath])
                .WithValidation(CommandResultValidation.None)
                .ExecuteAsync(TestContext.Current.CancellationToken);

            await using Database db = new(dbPath);
            await db.InitializeAsync(TestContext.Current.CancellationToken);
            await using TrashDatabase trashDb = new(trashDbPath);
            await trashDb.InitializeAsync(TestContext.Current.CancellationToken);
            await trashDb.InsertHashAsync(
                sha1,
                "IMG_1234.jpg",
                originalImageHash,
                TestContext.Current.CancellationToken
            );

            (ProcessTask.ProcessResult result, _, _, _) = await ProcessTask.ExecuteAsync(
                CreateOptions(imageHash: imageHash),
                new FileInfo(filePath),
                db,
                trashDb,
                new ProcessRunState(),
                new FileTrace(filePath),
                CancellationToken.None,
                TestContext.Current.CancellationToken
            );

            if (imageHash)
            {
                result.Should().Be(ProcessTask.ProcessResult.Deleted);
                File.Exists(filePath).Should().BeFalse();
            }
            else
            {
                result.Should().NotBe(ProcessTask.ProcessResult.Deleted);
                File.Exists(filePath).Should().BeTrue();
            }
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Fact]
    public async Task ExecuteAsync_TrashDb_MatchingFileDeleteFails_FailsAndStaysUnmarked()
    {
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess)
        {
            Assert.Skip("Requires Unix directory modes and a non-privileged process");
            return;
        }

        string workDir = TempDirectoryFixture.CreateWorkDir();
        string lockedDir = Path.Combine(workDir, "locked");
        try
        {
            _ = Directory.CreateDirectory(lockedDir);
            string filePath = Path.Combine(lockedDir, "photo.jpg");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), filePath);
            (string _, string sha1) = await Database.ComputeHashesAsync(
                filePath,
                cancellationToken: TestContext.Current.CancellationToken
            );
            await using Database db = new(Path.Combine(workDir, "Process.db"));
            await db.InitializeAsync(TestContext.Current.CancellationToken);
            await using TrashDatabase trashDb = new(Path.Combine(workDir, "Trash.db"));
            await trashDb.InitializeAsync(TestContext.Current.CancellationToken);
            await trashDb.InsertHashAsync(
                sha1,
                cancellationToken: TestContext.Current.CancellationToken
            );
            File.SetUnixFileMode(lockedDir, UnixFileMode.UserRead | UnixFileMode.UserExecute);

            (ProcessTask.ProcessResult result, ReportReason reason, _, _) =
                await ProcessTask.ExecuteAsync(
                    CreateOptions(),
                    new FileInfo(filePath),
                    db,
                    trashDb,
                    new ProcessRunState(),
                    new FileTrace(filePath),
                    CancellationToken.None,
                    TestContext.Current.CancellationToken
                );

            result.Should().Be(ProcessTask.ProcessResult.Failure);
            reason.Should().Be(ReportReason.DeleteFailed);
            File.Exists(filePath).Should().BeTrue();
            FileRecord? row = await db.GetByPathAsync(
                filePath,
                cancellationToken: TestContext.Current.CancellationToken
            );
            row.Should().NotBeNull();
            row.IsProcessed.Should().BeFalse();
        }
        finally
        {
            if (Directory.Exists(lockedDir))
            {
                File.SetUnixFileMode(
                    lockedDir,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                );
            }
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Fact]
    public async Task ExecuteAsync_DryRunWithDatabaseWouldRename_CountsModifiedAndLeavesRowUnmarked()
    {
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string filePath = Path.Combine(workDir, "photo.png");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), filePath);
            await using Database db = new(Path.Combine(workDir, "Process.db"));
            await db.InitializeAsync(TestContext.Current.CancellationToken);

            (ProcessTask.ProcessResult result, _, _, _) = await ProcessTask.ExecuteAsync(
                CreateOptions(dryRun: true),
                new FileInfo(filePath),
                db,
                null,
                new ProcessRunState(),
                new FileTrace(filePath),
                CancellationToken.None,
                TestContext.Current.CancellationToken
            );

            result.Should().Be(ProcessTask.ProcessResult.Modified);
            File.Exists(filePath).Should().BeTrue();
            FileRecord? row = await db.GetByPathAsync(
                filePath,
                cancellationToken: TestContext.Current.CancellationToken
            );
            (row?.IsProcessed ?? false).Should().BeFalse();
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Theory]
    [InlineData(TempDirectoryFixture.SmallJpegFile, "photo.png", false)]
    [InlineData(TempDirectoryFixture.SmallJpegFile, "photo.Jpg", false)]
    [InlineData(TempDirectoryFixture.SmallJpegFile, "photo.JPG", false)]
    [InlineData(TempDirectoryFixture.ShortVideoFile, "short.mp4", true)]
    [InlineData(TempDirectoryFixture.ShortVideoFile, "short.MP4", true)]
    [InlineData(TempDirectoryFixture.MkvFile, "remux.mkv", false)]
    [InlineData(TempDirectoryFixture.MkvFile, "remux.MKV", false)]
    public async Task ExecuteAsync_DryRun_CountsTheChangeAndLeavesTheFile(
        string sourceFile,
        string fileName,
        bool deleted
    )
    {
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string filePath = Path.Combine(workDir, fileName);
            File.Copy(fixture.SourceFile(sourceFile), filePath);

            (ProcessTask.ProcessResult result, _, _, _) = await CreateContext(
                filePath,
                dryRun: true
            );

            result
                .Should()
                .Be(
                    deleted ? ProcessTask.ProcessResult.Deleted : ProcessTask.ProcessResult.Modified
                );
            Directory.GetFiles(workDir).Select(Path.GetFileName).Should().Equal(fileName);
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Theory]
    [InlineData("livephoto.mp4", "livephoto.heic")]
    [InlineData("livephoto.MP4", "livephoto.Heic")]
    public async Task ExecuteAsync_DryRunLivePhotoVideo_CountsDeletedAndKeepsVideo(
        string videoName,
        string imageName
    )
    {
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string videoPath = Path.Combine(workDir, videoName);
            string imagePath = Path.Combine(workDir, imageName);
            File.Copy(fixture.SourceFile(TempDirectoryFixture.LiveVideoFile), videoPath);
            File.Copy(fixture.SourceFile(TempDirectoryFixture.LiveVideoFile), imagePath);
            await SetContentIdentifierAsync(videoPath, "test-uuid-dryrun");
            await SetContentIdentifierAsync(imagePath, "test-uuid-dryrun");

            (ProcessTask.ProcessResult result, _, _, _) = await CreateContext(
                videoPath,
                dryRun: true
            );

            result.Should().Be(ProcessTask.ProcessResult.Deleted);
            File.Exists(videoPath).Should().BeTrue();
            File.Exists(videoPath + ".bak").Should().BeFalse();
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Fact]
    public async Task ProcessCommand_DryRunWouldRename_ExitsSuccessAndLeavesTheFile()
    {
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string filePath = Path.Combine(workDir, "photo.png");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), filePath);

            int exitCode = await new ProcessCommand(
                CreateOptions(dryRun: true, path: workDir),
                CancellationToken.None,
                TestContext.Current.CancellationToken
            ).ExecuteAsync();

            exitCode.Should().Be(ExitCode.Success);
            Directory.GetFiles(workDir).Select(Path.GetFileName).Should().Equal("photo.png");
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Fact]
    public async Task ProcessCommand_DryRunCaseConflict_EndsAndLeavesBothFiles()
    {
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            if (!TempDirectoryFixture.IsFileSystemCaseSensitive(workDir))
            {
                Assert.Skip(
                    "Filesystem is case-insensitive; a case-variant name cannot hold a second file"
                );
            }
            File.Copy(
                fixture.SourceFile(TempDirectoryFixture.SmallJpegFile),
                Path.Combine(workDir, "a.jpg")
            );
            File.Copy(
                fixture.SourceFile(TempDirectoryFixture.SmallJpegFile),
                Path.Combine(workDir, "A.jpg")
            );
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(
                TestContext.Current.CancellationToken
            );
            timeout.CancelAfter(TimeSpan.FromSeconds(30));

            int exitCode = await new ProcessCommand(
                CreateOptions(dryRun: true, path: workDir),
                CancellationToken.None,
                timeout.Token
            ).ExecuteAsync();

            exitCode.Should().Be(ExitCode.Success);
            Directory
                .GetFiles(workDir)
                .Select(Path.GetFileName)
                .Should()
                .BeEquivalentTo("a.jpg", "A.jpg");
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProcessCommand_DryRunWithDatabase_LeavesTheDatabaseUntouched(bool dbExists)
    {
        string workDir = TempDirectoryFixture.CreateWorkDir();
        string dbDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string filePath = Path.Combine(workDir, "photo.png");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), filePath);
            string dbPath = Path.Combine(dbDir, "new", "Process.db");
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

            int exitCode = await new ProcessCommand(
                CreateOptions(dryRun: true, path: workDir, dbFile: new FileInfo(dbPath)),
                CancellationToken.None,
                TestContext.Current.CancellationToken
            ).ExecuteAsync();

            exitCode.Should().Be(ExitCode.Success);
            Directory.GetFiles(workDir).Select(Path.GetFileName).Should().Equal("photo.png");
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
                    .Equal("Process.db");
                (await File.ReadAllBytesAsync(dbPath, TestContext.Current.CancellationToken))
                    .Should()
                    .Equal(before);
            }
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
            TempDirectoryFixture.DeleteWorkDir(dbDir);
        }
    }

    // -- Video container by codec ---------------------------------------------

    [Fact]
    public async Task ExecuteAsync_MtsWithAc3_RemuxesToMp4WithBothStreams()
    {
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string source = Path.Combine(workDir, "clip.mts");
            await MakeClipAsync(source, [.. s_ac3Sound, .. s_cameraStream]);

            (ProcessTask.ProcessResult result, _, _, _) = await CreateContext(source);

            result.Should().Be(ProcessTask.ProcessResult.Reprocess);
            (await ReadStreamsAsync(Path.Combine(workDir, "clip.mp4")))
                .Should()
                .Equal("h264,video", "ac3,audio");
            File.Exists(source + ".bak").Should().BeTrue();
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Fact]
    public async Task ExecuteAsync_MtsWithLpcm_RemuxesToMkvWithPcmAndTheInferredDate()
    {
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string source = Path.Combine(workDir, "20240807_101112.mts");
            await MakeClipAsync(source, [.. s_lpcmSound, .. s_cameraStream]);
            string output = Path.ChangeExtension(source, ".mkv");

            ProcessTask.ProcessOutcome outcome = await RunAsync(source, true, workDir);

            outcome.RerunPath.Should().Be(output);
            (await ReadStreamsAsync(output)).Should().Equal("h264,video", "pcm_s16le,audio");
            (await ReadMkvDateAsync(output)).Should().Be("2024:08:07 10:11:12");
            (await RunAsync(output, true, workDir))
                .Result.Should()
                .Be(ProcessTask.ProcessResult.Success);
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    private static Task<ProcessTask.ProcessOutcome> RunPassAsync(
        string path,
        FileTrace trace,
        CommandLine.Options? options = null
    ) =>
        ProcessTask.ExecuteAsync(
            options ?? CreateOptions(),
            new FileInfo(path),
            null,
            null,
            new ProcessRunState(),
            trace,
            CancellationToken.None,
            TestContext.Current.CancellationToken
        );

    // A camera writes its date in the video stream, with a flag for daylight saving time.
    [Theory]
    [InlineData('\u0004', false)]
    [InlineData('D', false)]
    [InlineData('\u0004', true)]
    [InlineData('D', true)]
    public async Task ExecuteAsync_MtsWithCameraDate_KeepsTheDateAndOffset(char zone, bool toMp4)
    {
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string source = Path.Combine(workDir, "clip.mts");
            FileTrace trace = new(source);
            string cameraDate = $"MDPM\u0002\u0018{zone} $\u0008\u0019\u0007\u0010\u0011\u0012";
            await MakeClipAsync(
                source,
                [
                    .. toMp4 ? s_ac3Sound : s_lpcmSound,
                    "-bsf:v",
                    $"filter_units=remove_types=6,h264_metadata=sei_user_data=17ee8c60f84d11d98cd60800200c9a66+{cameraDate}",
                    .. s_cameraStream,
                ]
            );

            (ProcessTask.ProcessResult result, _, string? output, _) = await RunPassAsync(
                source,
                trace
            );

            result.Should().Be(ProcessTask.ProcessResult.Reprocess);
            // The next pass reads the date of an MP4 in UTC, and the report keeps the camera's own time.
            (await RunPassAsync(output!, trace))
                .Result.Should()
                .Be(ProcessTask.ProcessResult.Success);
            trace.Date.Should().Be(new DateTime(2024, 8, 7, 10, 11, 12));
            if (!toMp4)
            {
                (await ReadMkvDateAsync(Path.Combine(workDir, "clip.mkv")))
                    .Should()
                    .Be("2024:08:07 10:11:12+02:00");
                return;
            }
            BufferedCommandResult dates = await Cli.Wrap("exiftool")
                .WithArguments([
                    "-s3",
                    "-QuickTime:CreateDate",
                    "-Keys:CreationDate",
                    Path.Combine(workDir, "clip.mp4"),
                ])
                .ExecuteBufferedAsync(TestContext.Current.CancellationToken);
            dates
                .StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Trim())
                .Should()
                .Equal("2024:08:07 08:11:12", "2024:08:07 10:11:12+02:00");
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    // A camera writes its make and model beside the date in the video stream.
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task ExecuteAsync_MtsWithCameraMakeAndModel_CarriesThemOver(bool toMp4, bool dated)
    {
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string source = Path.Combine(workDir, "clip.mts");
            await MakeSonyClipAsync(source, toMp4 ? s_ac3Sound : s_lpcmSound, dated);

            (ProcessTask.ProcessResult result, _, _, _) = await CreateContext(source);

            result.Should().Be(ProcessTask.ProcessResult.Reprocess);
            string group = toMp4 ? "Keys" : "Matroska";
            string output = Path.Combine(workDir, toMp4 ? "clip.mp4" : "clip.mkv");
            BufferedCommandResult camera = await Cli.Wrap("exiftool")
                .WithArguments(["-ee", "-s3", $"-{group}:Make", $"-{group}:Model", output])
                .ExecuteBufferedAsync(TestContext.Current.CancellationToken);
            camera
                .StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Trim())
                .Should()
                .Equal("Sony", "DSC-RX100M3A");
            ExifToolJson? metadata = await MediaUtilities.GetExifToolJsonAsync(
                output,
                killToken: CancellationToken.None,
                cancellationToken: TestContext.Current.CancellationToken
            );
            metadata!.IsDateSet().Should().Be(dated);
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    // A transport stream with sound that MP4 takes only after mkvmerge goes through an MKV.
    [Fact]
    public async Task ExecuteAsync_MkvWithCameraMake_CarriesItToTheMp4()
    {
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string source = Path.Combine(workDir, "clip.mkv");
            await MakeClipAsync(source, "-c:a", "aac");
            await MkvMetadata.WriteAsync(
                source,
                null,
                [],
                "Sony",
                "1000",
                false,
                CancellationToken.None,
                TestContext.Current.CancellationToken
            );

            (ProcessTask.ProcessResult result, _, _, _) = await CreateContext(source);

            result.Should().Be(ProcessTask.ProcessResult.Reprocess);
            BufferedCommandResult camera = await Cli.Wrap("exiftool")
                .WithArguments([
                    "-s3",
                    "-Keys:Make",
                    "-Keys:Model",
                    Path.Combine(workDir, "clip.mp4"),
                ])
                .ExecuteBufferedAsync(TestContext.Current.CancellationToken);
            camera
                .StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Trim())
                .Should()
                .Equal("Sony", "1000");
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Fact]
    public async Task ExecuteAsync_MkvWithTwoAudioTracks_RemuxesToMp4WithBoth()
    {
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string source = Path.Combine(workDir, "clip.mkv");
            await MakeClipAsync(source, "-map", "0:v", "-map", "1:a", "-map", "1:a", "-c:a", "aac");

            (ProcessTask.ProcessResult result, _, _, _) = await CreateContext(source);

            result.Should().Be(ProcessTask.ProcessResult.Reprocess);
            (await ReadStreamsAsync(Path.Combine(workDir, "clip.mp4")))
                .Should()
                .Equal("h264,video", "aac,audio", "aac,audio");
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_MkvThatMp4CannotHold_StaysAsItIs(bool subtitles)
    {
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string source = Path.Combine(workDir, "clip.mkv");
            if (subtitles)
            {
                await MakeClipWithSubtitlesAsync(source);
            }
            else
            {
                await MakeClipAsync(source, "-c:a", "pcm_s16le");
            }
            byte[] before = await File.ReadAllBytesAsync(
                source,
                TestContext.Current.CancellationToken
            );

            (ProcessTask.ProcessResult dryRun, _, _, _) = await CreateContext(source, dryRun: true);
            (ProcessTask.ProcessResult result, _, _, _) = await CreateContext(source);

            dryRun.Should().Be(ProcessTask.ProcessResult.Success);
            result.Should().Be(ProcessTask.ProcessResult.Success);
            GetNames(workDir).Should().Equal("clip.mkv");
            (await File.ReadAllBytesAsync(source, TestContext.Current.CancellationToken))
                .Should()
                .Equal(before);
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Theory]
    [InlineData(".MTS", ".mts", "clip.mkv")]
    [InlineData(".M2TS", ".mts", "clip.mkv")]
    [InlineData(".M2T", ".m2t", "clip.mp4")]
    public async Task ExecuteAsync_CameraExtensionInCapitals_IsLoweredAndKeepsItsSound(
        string extension,
        string lowered,
        string outputName
    )
    {
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string source = Path.Combine(workDir, "clip" + extension);
            // Plain 188 byte packets do not carry the LPCM sound of a camera.
            string[] arguments =
                lowered == ".m2t"
                    ? [.. s_ac3Sound, "-f", "mpegts"]
                    : [.. s_lpcmSound, .. s_cameraStream];
            await MakeClipAsync(source, arguments);

            ProcessTask.ProcessOutcome rename = await CreateContext(source);

            rename.RerunPath.Should().Be(Path.Combine(workDir, "clip" + lowered));
            (ProcessTask.ProcessResult result, _, _, _) = await CreateContext(rename.RerunPath);
            result.Should().Be(ProcessTask.ProcessResult.Reprocess);
            (await ReadStreamsAsync(Path.Combine(workDir, outputName))).Should().HaveCount(2);
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Fact]
    public async Task ExecuteAsync_RemuxThatLosesAStream_FailsAndLeavesTheSource()
    {
        string workDir = TempDirectoryFixture.CreateWorkDir();
        string stubDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string source = Path.Combine(workDir, "clip.mts");
            await MakeClipAsync(source, [.. s_lpcmSound, .. s_cameraStream]);
            ProcessTask task = new(
                CreateOptions(),
                new FileInfo(source),
                null,
                null,
                new ProcessRunState(),
                new FileTrace(source),
                CancellationToken.None,
                TestContext.Current.CancellationToken
            )
            {
                MkvMergeCommand = TempDirectoryFixture.WriteExifToolStub(
                    stubDir,
                    "exec mkvmerge \"$1\" \"$2\" \"$3\" \"$4\" --no-audio \"$5\"\n"
                ),
            };

            (ProcessTask.ProcessResult result, ReportReason reason, _, _) =
                await task.ExecuteAsync();

            result.Should().Be(ProcessTask.ProcessResult.Failure);
            reason.Should().Be(ReportReason.StreamLost);
            GetNames(workDir).Should().Equal("clip.mts");
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
            TempDirectoryFixture.DeleteWorkDir(stubDir);
        }
    }

    [Theory]
    [InlineData("clip.mts", "clip.mkv", "pcm_s16le")]
    [InlineData("clip.mkv", "clip.mp4", "aac")]
    public async Task ExecuteAsync_UndoneRemux_RestoresTheSource(
        string sourceName,
        string outputName,
        string sound
    )
    {
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string source = Path.Combine(workDir, sourceName);
            string[] arguments =
                sound == "aac" ? ["-c:a", "aac"] : [.. s_lpcmSound, .. s_cameraStream];
            await MakeClipAsync(source, arguments);
            byte[] before = await File.ReadAllBytesAsync(
                source,
                TestContext.Current.CancellationToken
            );
            _ = await CreateContext(source);
            GetNames(workDir).Should().Contain(outputName);

            _ = new UndoTask(CreateOptions(), MediaUtilities.PathComparer).Execute(
                Directory.GetFiles(workDir),
                cancellationToken: TestContext.Current.CancellationToken
            );

            GetNames(workDir).Should().Equal(sourceName);
            (await File.ReadAllBytesAsync(source, TestContext.Current.CancellationToken))
                .Should()
                .Equal(before);
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Fact]
    public async Task ExecuteAsync_ShortMkv_IsDeleted()
    {
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string source = Path.Combine(workDir, "clip.mkv");
            await MakeClipAsync(source, "-c:a", "pcm_s16le", "-t", "0.5");

            (ProcessTask.ProcessResult result, _, _, _) = await CreateContext(source);

            result.Should().Be(ProcessTask.ProcessResult.Deleted);
            GetNames(workDir).Should().Equal("clip.mkv.bak");
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Fact]
    public async Task ExecuteAsync_MkvWithNoDuration_IsKept()
    {
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            // A pipe cannot be rewound to record the duration, as in a live recording.
            string source = Path.Combine(workDir, "clip.mkv");
            _ = await (
                Cli.Wrap("ffmpeg")
                    .WithArguments([
                        "-nostdin",
                        "-f",
                        "lavfi",
                        "-i",
                        "testsrc=s=32x32:r=10:d=3",
                        "-f",
                        "lavfi",
                        "-i",
                        "sine=d=3",
                        "-c:v",
                        "libx264",
                        "-pix_fmt",
                        "yuv420p",
                        "-c:a",
                        "pcm_s16le",
                        "-f",
                        "matroska",
                        "pipe:1",
                    ]) | PipeTarget.ToFile(source)
            ).ExecuteAsync(TestContext.Current.CancellationToken);

            (ProcessTask.ProcessResult result, _, _, _) = await CreateContext(source);

            result.Should().Be(ProcessTask.ProcessResult.Success);
            GetNames(workDir).Should().Equal("clip.mkv");
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Fact]
    public async Task ExecuteAsync_DryRunMtsThatNeedsMkv_ReportsModifiedAndKeepsTheFile()
    {
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string source = Path.Combine(workDir, "clip.mts");
            await MakeClipAsync(source, [.. s_lpcmSound, .. s_cameraStream]);

            (ProcessTask.ProcessResult result, _, _, _) = await CreateContext(source, dryRun: true);

            result.Should().Be(ProcessTask.ProcessResult.Modified);
            GetNames(workDir).Should().Equal("clip.mts");
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Theory]
    [InlineData("video", "h264", true)]
    [InlineData("video", "hevc", true)]
    [InlineData("video", "av1", true)]
    [InlineData("video", "vp9", true)]
    [InlineData("video", "mpeg4", true)]
    [InlineData("video", "mpeg2video", true)]
    [InlineData("video", "mjpeg", true)]
    [InlineData("video", "png", true)]
    [InlineData("video", "vp8", false)]
    [InlineData("video", null, false)]
    [InlineData("audio", "aac", true)]
    [InlineData("audio", "ac3", true)]
    [InlineData("audio", "eac3", true)]
    [InlineData("audio", "mp3", true)]
    [InlineData("audio", "mp2", true)]
    [InlineData("audio", "alac", true)]
    [InlineData("audio", "dts", true)]
    [InlineData("audio", "flac", true)]
    [InlineData("audio", "opus", true)]
    [InlineData("audio", "pcm_s16le", false)]
    [InlineData("audio", "pcm_bluray", false)]
    [InlineData("audio", "vorbis", false)]
    [InlineData("audio", "truehd", false)]
    [InlineData("subtitle", "mov_text", true)]
    [InlineData("subtitle", "subrip", false)]
    [InlineData("subtitle", "hdmv_pgs_subtitle", false)]
    [InlineData("attachment", "ttf", false)]
    [InlineData("data", "bin_data", true)]
    public void FitsMp4_ForEachStream_FollowsTheTable(string type, string? codec, bool fits) =>
        MediaStreams
            .FitsMp4([new MediaStream { CodecType = type, CodecName = codec }])
            .Should()
            .Be(fits);

    [Theory]
    [InlineData(1, 2, 1, false)]
    [InlineData(2, 3, 2, false)]
    [InlineData(0, 2, 1, true)]
    [InlineData(1, 1, 1, true)]
    [InlineData(1, 2, 0, true)]
    public void StreamCounts_HasFewerThan_IsTrueForALossOfAnyType(
        int video,
        int audio,
        int subtitle,
        bool fewer
    ) =>
        new StreamCounts(video, audio, subtitle)
            .HasFewerThan(new StreamCounts(1, 2, 1))
            .Should()
            .Be(fewer);

    [Theory]
    [InlineData("old,trip", "old", "trip")]
    [InlineData("trip", "trip")]
    [InlineData("2020", "2020")]
    [InlineData("2024.10", "2024.10")]
    [InlineData("old, trip|family|trip", "old", "trip", "family")]
    public async Task ExecuteAsync_MkvWithKeywords_WritesThemAsSubjects(
        string keywords,
        params string[] expected
    )
    {
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string source = Path.Combine(workDir, "clip.mkv");
            await MakeClipAsync(source, "-c:a", "aac");
            string tags = Path.Combine(workDir, "tags.xml");
            new XDocument(
                new XElement(
                    "Tags",
                    new XElement(
                        "Tag",
                        keywords
                            .Split('|')
                            .Select(value => new XElement(
                                "Simple",
                                new XElement("Name", "KEYWORDS"),
                                new XElement("String", value)
                            ))
                    )
                )
            ).Save(tags);
            _ = await Cli.Wrap("mkvpropedit")
                .WithArguments([source, "--tags", $"global:{tags}"])
                .ExecuteBufferedAsync(TestContext.Current.CancellationToken);

            (ProcessTask.ProcessResult result, _, _, _) = await CreateContext(source);

            result.Should().Be(ProcessTask.ProcessResult.Reprocess);
            ExifToolJson? metadata = await MediaUtilities.GetExifToolJsonAsync(
                Path.Combine(workDir, "clip.mp4"),
                killToken: CancellationToken.None,
                cancellationToken: TestContext.Current.CancellationToken
            );
            metadata!.XMPSubject.Should().Equal(expected);
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Fact]
    public async Task ExecuteAsync_MovWithTwoPcmTracks_KeepsBothAsAac()
    {
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string source = Path.Combine(workDir, "clip.mov");
            await MakeClipAsync(
                source,
                "-map",
                "0:v",
                "-map",
                "1:a",
                "-map",
                "1:a",
                "-c:a",
                "pcm_s16le"
            );

            (ProcessTask.ProcessResult result, _, _, _) = await CreateContext(source);

            result.Should().Be(ProcessTask.ProcessResult.Reprocess);
            (await ReadStreamsAsync(Path.Combine(workDir, "clip.mp4")))
                .Should()
                .Equal("h264,video", "aac,audio", "aac,audio");
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Theory]
    [InlineData("memo.3gp", "aac")]
    [InlineData("memo.wmv", "wmav2")]
    public async Task ExecuteAsync_ReencodeWithoutVideo_KeepsTheSound(string name, string sound)
    {
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string source = Path.Combine(workDir, name);
            await MakeClipAsync(source, "-map", "1:a", "-c:a", sound);

            (ProcessTask.ProcessResult result, _, _, _) = await CreateContext(source);

            result.Should().Be(ProcessTask.ProcessResult.Reprocess);
            (await ReadStreamsAsync(Path.Combine(workDir, "memo.mp4"))).Should().Equal("aac,audio");
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Fact]
    public async Task ExecuteAsync_PcmBesideACodecMp4CannotHold_EncodesBoth()
    {
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string source = Path.Combine(workDir, "clip.mov");
            await MakeClipAsync(
                source,
                "-map",
                "0:v",
                "-map",
                "1:a",
                "-map",
                "1:a",
                "-c:a:0",
                "pcm_s16le",
                "-c:a:1",
                "adpcm_ima_qt"
            );

            (ProcessTask.ProcessResult result, _, _, _) = await CreateContext(source);

            result.Should().Be(ProcessTask.ProcessResult.Reprocess);
            (await ReadStreamsAsync(Path.Combine(workDir, "clip.mp4")))
                .Should()
                .Equal("h264,video", "aac,audio", "aac,audio");
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Theory]
    [InlineData("clip.mov")]
    [InlineData("clip.mp4")]
    public async Task ExecuteAsync_PcmAfterAac_CopiesTheAac(string name)
    {
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string source = Path.Combine(workDir, name);
            await MakeClipAsync(
                source,
                "-map",
                "0:v",
                "-map",
                "1:a",
                "-map",
                "1:a",
                "-c:a:0",
                "aac",
                "-c:a:1",
                "pcm_s16le",
                "-f",
                "mov"
            );
            string before = await HashAudioAsync(source);

            (ProcessTask.ProcessResult result, _, _, _) = await CreateContext(source);

            result.Should().Be(ProcessTask.ProcessResult.Reprocess);
            string output = Path.Combine(workDir, "clip.mp4");
            (await ReadStreamsAsync(output)).Should().Equal("h264,video", "aac,audio", "aac,audio");
            (await HashAudioAsync(output)).Should().Be(before);
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Theory]
    [InlineData("clip.avi", "mpeg4", "mp3")]
    [InlineData("clip.wmv", "wmv2", "wmav2")]
    public async Task ExecuteAsync_ReencodeWithTwoAudioTracks_KeepsBoth(
        string name,
        string video,
        string sound
    )
    {
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string source = Path.Combine(workDir, name);
            await MakeClipAsync(
                source,
                "-map",
                "0:v",
                "-map",
                "1:a",
                "-map",
                "1:a",
                "-c:v",
                video,
                "-c:a",
                sound
            );

            (ProcessTask.ProcessResult result, _, _, _) = await CreateContext(source);

            result.Should().Be(ProcessTask.ProcessResult.Reprocess);
            (await ReadStreamsAsync(Path.Combine(workDir, "clip.mp4")))
                .Should()
                .Equal("h264,video", "aac,audio", "aac,audio");
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_WmvWithCoverPicture_ConvertsWithoutThePicture(bool dryRun)
    {
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string source = Path.Combine(workDir, "clip.wmv");
            await MakeClipWithCoverAsync(source);
            (await ReadStreamsAsync(source)).Should().Contain("mjpeg,video");

            FileTrace trace = new(source);
            CommandLine.Options options = CreateOptions(
                dryRun,
                report: new FileInfo(Path.Combine(workDir, "report.json"))
            );
            (ProcessTask.ProcessResult result, _, _, _) = await RunPassAsync(
                source,
                trace,
                options
            );

            // A dry run warns as the live run does.
            trace.Warnings.Should().Contain(ReportWarning.StreamLeftOut);
            if (dryRun)
            {
                result.Should().Be(ProcessTask.ProcessResult.Modified);
                return;
            }
            result.Should().Be(ProcessTask.ProcessResult.Reprocess);
            (await ReadStreamsAsync(Path.Combine(workDir, "clip.mp4")))
                .Should()
                .Equal("h264,video", "aac,audio");
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Theory]
    [InlineData("clip.mov", "pcm_s16le")]
    [InlineData("clip.mp4", "pcm_s16le")]
    [InlineData("clip.3gp", "aac")]
    public async Task ExecuteAsync_EncodedClipWithSubtitle_KeepsTheSubtitle(
        string name,
        string sound
    )
    {
        string workDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string source = Path.Combine(workDir, name);
            string clip = Path.Combine(workDir, "plain.mov");
            string subtitles = Path.Combine(workDir, "plain.srt");
            await MakeClipAsync(clip, "-c:a", sound);
            await File.WriteAllTextAsync(
                subtitles,
                "1\n00:00:00,000 --> 00:00:01,000\nHello\n",
                TestContext.Current.CancellationToken
            );
            await TempDirectoryFixture.RunFfmpegAsync([
                "-i",
                clip,
                "-i",
                subtitles,
                "-c",
                "copy",
                "-c:s",
                "mov_text",
                source,
            ]);
            File.Delete(clip);
            File.Delete(subtitles);

            (ProcessTask.ProcessResult result, _, _, _) = await CreateContext(source);

            result.Should().Be(ProcessTask.ProcessResult.Reprocess);
            (await ReadStreamsAsync(Path.Combine(workDir, "clip.mp4")))
                .Should()
                .Equal("h264,video", "aac,audio", "mov_text,subtitle");
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Fact]
    public async Task ProcessCommand_BitmapSubtitleThatCannotBecomeText_FailsAndLeavesTheSource()
    {
        string workDir = TempDirectoryFixture.CreateWorkDir();
        string toolDir = TempDirectoryFixture.CreateWorkDir();
        try
        {
            string source = Path.Combine(workDir, "clip.mp4");
            await MakeClipWithBitmapSubtitleAsync(source, toolDir);
            byte[] before = await File.ReadAllBytesAsync(
                source,
                TestContext.Current.CancellationToken
            );

            int exitCode = await RunCommandAsync(workDir);

            exitCode.Should().Be(ExitCode.Failed);
            GetNames(workDir).Should().Equal("clip.mp4");
            (await File.ReadAllBytesAsync(source, TestContext.Current.CancellationToken))
                .Should()
                .Equal(before);
        }
        finally
        {
            TempDirectoryFixture.DeleteWorkDir(workDir);
            TempDirectoryFixture.DeleteWorkDir(toolDir);
        }
    }

    [Theory]
    [InlineData("video", 1, true)]
    [InlineData("video", 0, false)]
    [InlineData("audio", 0, false)]
    [InlineData("subtitle", 0, false)]
    [InlineData("data", 0, true)]
    public void IsLeftOutOfReencode_ForEachStream_LeavesOutCoverAndData(
        string type,
        int attachedPicture,
        bool leftOut
    ) =>
        MediaStreams
            .IsLeftOutOfReencode(
                new MediaStream
                {
                    CodecType = type,
                    Disposition = new() { AttachedPicture = attachedPicture },
                }
            )
            .Should()
            .Be(leftOut);

    private static readonly string[] s_ac3Sound = ["-c:a", "ac3"];
    private static readonly string[] s_lpcmSound = ["-c:a", "pcm_bluray", "-ac", "2"];

    // The 192 byte packets of a camera, which exiftool names mts.
    private static readonly string[] s_cameraStream = ["-mpegts_m2ts_mode", "1", "-f", "mpegts"];

    private static Task MakeClipAsync(string path, params string[] arguments) =>
        TempDirectoryFixture.RunFfmpegAsync([
            "-f",
            "lavfi",
            "-i",
            "testsrc=s=32x32:r=10:d=3",
            "-f",
            "lavfi",
            "-i",
            "sine=d=3",
            "-c:v",
            "libx264",
            "-pix_fmt",
            "yuv420p",
            .. arguments,
            path,
        ]);

    // The maker entries have bytes that no argument can carry, so they are patched in afterwards.
    private static async Task MakeSonyClipAsync(string path, string[] sound, bool dated)
    {
        string date = dated ? "\u0018\u0004 $\u0008\u0019\u0007\u0010\u0011\u0012" : string.Empty;
        // Each entry is a tag byte and four bytes, and the lower case letters stand for the tags.
        string camera = "a\u0001\u0008\u0001\u0001bDSC-cRX10d0M3A";
        char count = dated ? '\u0006' : '\u0004';
        await MakeClipAsync(
            path,
            [
                .. sound,
                "-bsf:v",
                $"filter_units=remove_types=6,h264_metadata=sei_user_data=17ee8c60f84d11d98cd60800200c9a66+MDPM{count}{date}{camera}",
                .. s_cameraStream,
            ]
        );

        byte[] bytes = await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken);
        int entries = bytes.AsSpan().IndexOf("MDPM"u8) + 5 + (dated ? 10 : 0);
        byte[] tags = [0xe0, 0xe4, 0xe5, 0xe6];
        for (int index = 0; index < tags.Length; index++)
        {
            bytes[entries + (index * 5)] = tags[index];
        }
        await File.WriteAllBytesAsync(path, bytes, TestContext.Current.CancellationToken);
    }

    private static async Task MakeClipWithSubtitlesAsync(string path)
    {
        string clip = Path.ChangeExtension(path, ".clip.mp4");
        string subtitles = Path.ChangeExtension(path, ".srt");
        await MakeClipAsync(clip, "-c:a", "aac");
        await File.WriteAllTextAsync(
            subtitles,
            "1\n00:00:00,000 --> 00:00:01,000\nHello\n",
            TestContext.Current.CancellationToken
        );
        await TempDirectoryFixture.RunFfmpegAsync([
            "-i",
            clip,
            "-i",
            subtitles,
            "-c",
            "copy",
            "-c:s",
            "srt",
            path,
        ]);
        File.Delete(clip);
        File.Delete(subtitles);
    }

    private static async Task<string> HashAudioAsync(string path)
    {
        BufferedCommandResult result = await Cli.Wrap("ffmpeg")
            .WithArguments([
                "-v",
                "error",
                "-i",
                path,
                "-map",
                "0:a:0",
                "-c",
                "copy",
                "-f",
                "md5",
                "-",
            ])
            .ExecuteBufferedAsync(TestContext.Current.CancellationToken);
        return result.StandardOutput.Trim();
    }

    // The ffmpeg muxer writes no ASF picture, so the value of a text tag is patched into one.
    private static async Task MakeClipWithCoverAsync(string path)
    {
        string cover = Path.ChangeExtension(path, ".jpg");
        await TempDirectoryFixture.RunFfmpegAsync([
            "-f",
            "lavfi",
            "-i",
            "testsrc=s=32x32",
            "-frames:v",
            "1",
            cover,
        ]);
        byte[] picture = await File.ReadAllBytesAsync(cover, TestContext.Current.CancellationToken);
        File.Delete(cover);
        await MakeClipAsync(
            path,
            "-c:v",
            "wmv2",
            "-c:a",
            "wmav2",
            "-metadata",
            "WM/Picture=" + new string('x', 4000)
        );

        byte[] bytes = await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken);
        byte[] name = Encoding.Unicode.GetBytes("WM/Picture\0");
        // A value type and a value length follow the name, each of two bytes.
        int type = bytes.AsSpan().IndexOf(name) + name.Length;
        Span<byte> value = bytes.AsSpan(
            type + 4,
            BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(type + 2))
        );
        value.Clear();
        // A binary picture is its use, its size, its MIME type, its description, and its data.
        byte[] header =
        [
            3,
            .. BitConverter.GetBytes(picture.Length),
            .. Encoding.Unicode.GetBytes("image/jpeg\0\0"),
        ];
        header.CopyTo(value);
        picture.CopyTo(value[header.Length..]);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(type), 1);
        await File.WriteAllBytesAsync(path, bytes, TestContext.Current.CancellationToken);
    }

    // One 2x2 PGS picture, shown for a second.
    private static async Task MakeClipWithBitmapSubtitleAsync(string path, string toolDir)
    {
        string subtitles = Path.Combine(toolDir, "picture.sup");
        await File.WriteAllBytesAsync(
            subtitles,
            Convert.FromHexString(
                "5047000000000000000016001300200020100000800000010000000000000000"
                    + "5047000000000000000017000A01000000000000020002504700000000000000"
                    + "00140007000001EB8080FF50470000000000000000150013000000C000000C00"
                    + "020002010100000101000050470000000000000000800000504700015F900000"
                    + "000016000B0020002010000100000000504700015F900000000017000A010000"
                    + "00000000020002504700015F9000000000800000"
            ),
            TestContext.Current.CancellationToken
        );
        await TempDirectoryFixture.RunFfmpegAsync([
            "-f",
            "lavfi",
            "-i",
            "testsrc=s=32x32:r=10:d=3",
            "-f",
            "lavfi",
            "-i",
            "sine=d=3",
            "-fix_sub_duration",
            "-i",
            subtitles,
            "-c:v",
            "libx264",
            "-pix_fmt",
            "yuv420p",
            "-c:a",
            "pcm_s16le",
            "-c:s",
            "dvdsub",
            "-f",
            "mp4",
            path,
        ]);
    }

    private static async Task<string[]> ReadStreamsAsync(string path)
    {
        BufferedCommandResult result = await Cli.Wrap("ffprobe")
            .WithArguments([
                "-v",
                "error",
                "-show_entries",
                "stream=codec_name,codec_type",
                "-of",
                "csv=p=0",
                path,
            ])
            .ExecuteBufferedAsync(TestContext.Current.CancellationToken);
        // The ffprobe output can end a transport stream line with a comma.
        return
        [
            .. result
                .StandardOutput.Split(
                    '\n',
                    StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
                )
                .Select(line => line.TrimEnd(',')),
        ];
    }

    // An older exiftool finds the tag only with -ee.
    private static async Task<string> ReadMkvDateAsync(string path)
    {
        BufferedCommandResult result = await Cli.Wrap("exiftool")
            .WithArguments(["-ee", "-s3", "-Matroska:DateTimeOriginal", path])
            .ExecuteBufferedAsync(TestContext.Current.CancellationToken);
        return result.StandardOutput.Trim();
    }

    // -- Helpers ---------------------------------------------------------------

    private static Task<ProcessTask.ProcessOutcome> RunAsync(
        string filePath,
        bool datePath,
        string path
    ) =>
        ProcessTask.ExecuteAsync(
            CreateOptions(datePath: datePath, path: path),
            new FileInfo(filePath),
            null,
            null,
            new ProcessRunState(),
            new FileTrace(filePath),
            CancellationToken.None,
            TestContext.Current.CancellationToken
        );

    private static async Task<string?> ReadVideoDateAsync(string filePath) =>
        (
            await MediaUtilities.GetExifToolJsonAsync(
                filePath,
                killToken: CancellationToken.None,
                cancellationToken: TestContext.Current.CancellationToken
            )
        )!.QuickTimeCreateDate;

    private static async Task SetContentIdentifierAsync(string filePath, string contentId) =>
        // ExifTool may exit with code 1 for warnings, so suppress validation.
        await Cli.Wrap("exiftool")
            .WithArguments([
                $"-Keys:ContentIdentifier={contentId}",
                "-overwrite_original",
                filePath,
            ])
            .WithValidation(CommandResultValidation.None)
            .ExecuteAsync();

    private static CommandLine.Options CreateOptions(
        bool dryRun = false,
        bool skipBackup = false,
        bool rehash = false,
        bool imageHash = false,
        double shortVideoDuration = MediaUtilities.ShortVideoDuration,
        string? path = null,
        FileInfo? dbFile = null,
        bool datePath = false,
        FileInfo? report = null
    ) =>
        new()
        {
            Path = new DirectoryInfo(path ?? Path.GetTempPath()),
            Threads = 1,
            DryRun = dryRun,
            DatePath = datePath,
            SkipBackup = skipBackup,
            OutPath = null,
            Format = "yyyy/MM/dd",
            DeleteEmpty = false,
            Move = false,
            TagPath = false,
            Tags = null,
            DbFile = dbFile,
            Rehash = rehash,
            Report = report,
            ShortVideoDuration = shortVideoDuration,
            Reprocess = false,
            MarkProcessed = false,
            ImmichUrl = null,
            ImmichApiKey = null,
            TrashDbFile = null,
            SkipDbFile = null,
            ImageHash = imageHash,
            LogOptions = new LoggerFactory.Options
            {
                Level = LogEventLevel.Information,
                File = null,
                FileClear = false,
            },
        };

    internal static Task<ProcessTask.ProcessOutcome> CreateContext(
        string filePath,
        bool dryRun = false,
        bool skipBackup = false,
        bool rehash = false
    ) =>
        ProcessTask.ExecuteAsync(
            CreateOptions(dryRun: dryRun, skipBackup: skipBackup, rehash: rehash),
            new FileInfo(filePath),
            null,
            null,
            new ProcessRunState(),
            new FileTrace(filePath),
            CancellationToken.None,
            default
        );
}

// Swapping the global logger is safe only while no other test class runs.
[Collection(GlobalLoggerDefinition.Name)]
public sealed class ProcessTaskLogTests(TempDirectoryFixture fixture)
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_MismatchedMimeExtensionNameTaken_RenamesToFreeName(
        bool skipBackup
    )
    {
        // Arrange
        string workDir = TempDirectoryFixture.CreateWorkDir();
        CapturingSink sink = new();
        ILogger savedLogger = Log.Logger;
        try
        {
            Log.Logger = new LoggerConfiguration()
                .MinimumLevel.Warning()
                .WriteTo.Sink(sink)
                .CreateLogger();

            // JPEG bytes saved as .dng, beside a different file already named photo.jpg
            string filePath = Path.Combine(workDir, "photo.dng");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallJpegFile), filePath);
            string takenPath = Path.Combine(workDir, "photo.jpg");
            File.Copy(fixture.SourceFile(TempDirectoryFixture.SmallPngFile), takenPath);
            byte[] takenBytes = await File.ReadAllBytesAsync(
                takenPath,
                TestContext.Current.CancellationToken
            );

            // Act
            (ProcessTask.ProcessResult result, _, _, _) = await ProcessTaskTests.CreateContext(
                filePath,
                skipBackup: skipBackup
            );

            // Assert
            result.Should().Be(ProcessTask.ProcessResult.Reprocess);
            File.Exists(filePath).Should().BeFalse();
            string freePath = Path.Combine(workDir, "photo_1.jpg");
            (await File.ReadAllBytesAsync(freePath, TestContext.Current.CancellationToken))
                .Should()
                .Equal(
                    await File.ReadAllBytesAsync(
                        fixture.SourceFile(TempDirectoryFixture.SmallJpegFile),
                        TestContext.Current.CancellationToken
                    )
                );
            (await File.ReadAllBytesAsync(takenPath, TestContext.Current.CancellationToken))
                .Should()
                .Equal(takenBytes);
            Directory.GetFiles(workDir, "*.bak*").Should().BeEmpty();
            sink.Events.Should()
                .Contain(e =>
                    e.Level == LogEventLevel.Warning
                    && e.RenderMessage().Contains("is taken", StringComparison.Ordinal)
                    && e.RenderMessage().Contains("photo_1.jpg", StringComparison.Ordinal)
                );
        }
        finally
        {
            Log.Logger = savedLogger;
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Fact]
    public async Task ExecuteAsync_DngV1_4_NoWarning()
    {
        // Arrange
        string workDir = TempDirectoryFixture.CreateWorkDir();
        CapturingSink sink = new();
        ILogger savedLogger = Log.Logger;
        try
        {
            Log.Logger = new LoggerConfiguration()
                .MinimumLevel.Warning()
                .WriteTo.Sink(sink)
                .CreateLogger();

            string filePath = Path.Combine(workDir, TempDirectoryFixture.DngV14File);
            File.Copy(fixture.SourceFile(TempDirectoryFixture.DngV14File), filePath);

            // Act
            (ProcessTask.ProcessResult result, _, _, _) = await ProcessTaskTests.CreateContext(
                filePath
            );

            // Assert
            result.Should().Be(ProcessTask.ProcessResult.Success);
            sink.Events.Where(e => e.Level == LogEventLevel.Warning)
                .Should()
                .NotContain(e =>
                    e.RenderMessage().Contains("DNG version", StringComparison.Ordinal)
                );
        }
        finally
        {
            Log.Logger = savedLogger;
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }

    [Fact]
    public async Task ExecuteAsync_DngV1_5_LogsWarning()
    {
        // Arrange
        string workDir = TempDirectoryFixture.CreateWorkDir();
        CapturingSink sink = new();
        ILogger savedLogger = Log.Logger;
        try
        {
            Log.Logger = new LoggerConfiguration()
                .MinimumLevel.Warning()
                .WriteTo.Sink(sink)
                .CreateLogger();

            string filePath = Path.Combine(workDir, TempDirectoryFixture.DngV15File);
            File.Copy(fixture.SourceFile(TempDirectoryFixture.DngV15File), filePath);

            // Act
            (ProcessTask.ProcessResult result, _, _, _) = await ProcessTaskTests.CreateContext(
                filePath
            );

            // Assert
            result.Should().Be(ProcessTask.ProcessResult.Success);
            sink.Events.Should()
                .Contain(e =>
                    e.Level == LogEventLevel.Warning
                    && e.RenderMessage().Contains("DNG version", StringComparison.Ordinal)
                    && e.RenderMessage()
                        .Contains(TempDirectoryFixture.DngVersion15, StringComparison.Ordinal)
                );
        }
        finally
        {
            Log.Logger = savedLogger;
            TempDirectoryFixture.DeleteWorkDir(workDir);
        }
    }
}
