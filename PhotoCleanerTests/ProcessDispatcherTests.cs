using System.Collections.Concurrent;
using PhotoCleaner;
using static PhotoCleaner.ProcessTask;

namespace PhotoCleanerTests;

public class ProcessDispatcherTests(TempDirectoryFixture fixture)
    : IClassFixture<TempDirectoryFixture>
{
    private static readonly string s_folder = Path.Combine(Path.GetTempPath(), "photos");

    private static string InFolder(string name) => Path.Combine(s_folder, name);

    // Records each call, and answers with the outcome the test maps to the name, or with success.
    private sealed class Recorder(Func<string, ProcessOutcome?>? outcomeFor = null)
    {
        internal ConcurrentQueue<string> Calls { get; } = new();

        internal Task<ProcessOutcome> ProcessAsync(string file, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Calls.Enqueue(Path.GetFileName(file));
            return Task.FromResult(
                outcomeFor?.Invoke(Path.GetFileName(file)) ?? new(ProcessResult.Success)
            );
        }
    }

    private static ProcessOutcome Rerun(string name) =>
        new(ProcessResult.Reprocess, InFolder(name));

    private static Task<ProcessTotals> RunAsync(
        Func<string, CancellationToken, Task<ProcessOutcome>> processFile,
        params string[] names
    ) =>
        new ProcessDispatcher(4, processFile).ExecuteAsync(
            names.Select(InFolder),
            TestContext.Current.CancellationToken
        );

    [Fact]
    public async Task ExecuteAsync_EmptyList_CallsNothing()
    {
        Recorder recorder = new();

        ProcessTotals totals = await RunAsync(recorder.ProcessAsync);

        recorder.Calls.Should().BeEmpty();
        totals.Should().Be(new ProcessTotals(0, 0, 0, 0, 0));
    }

    [Theory]
    [InlineData("IMG.mov", "IMG.mp4", "IMG.heic", "IMG.DNG")]
    [InlineData("IMG.DNG", "IMG.heic", "IMG.mp4", "IMG.mov")]
    public async Task ExecuteAsync_OneStem_RunsStillsInOrderThenLiveVideos(params string[] names)
    {
        Recorder recorder = new();

        _ = await RunAsync(recorder.ProcessAsync, names);

        recorder.Calls.Should().Equal("IMG.DNG", "IMG.heic", "IMG.mov", "IMG.mp4");
    }

    [Fact]
    public async Task ExecuteAsync_RerunInTheSameStem_RunsBeforeTheLiveVideo()
    {
        Recorder recorder = new(name => name == "IMG.png" ? Rerun("IMG.heic") : null);

        ProcessTotals totals = await RunAsync(recorder.ProcessAsync, "IMG.mov", "IMG.png");

        recorder.Calls.Should().Equal("IMG.png", "IMG.heic", "IMG.mov");
        totals.Modified.Should().Be(1);
    }

    [Fact]
    public async Task ExecuteAsync_SeveralRounds_RunsEachOutputOnce()
    {
        // The file clip.avi leaves its stem, and the output leaves that stem again
        Recorder recorder = new(name =>
            name switch
            {
                "clip.avi" => Rerun("clip_1.mp4"),
                "clip_1.mp4" => Rerun("clip_1_1.mov"),
                "clip_1_1.mov" => new(ProcessResult.Deleted),
                _ => null,
            }
        );

        ProcessTotals totals = await RunAsync(recorder.ProcessAsync, "clip.avi", "clip.mp4");

        recorder.Calls.Should().Equal("clip.avi", "clip.mp4", "clip_1.mp4", "clip_1_1.mov");
        totals.Should().Be(new ProcessTotals(0, Modified: 2, Deleted: 1, 0, 0));
    }

    [Theory]
    [InlineData("loop.jpg", "loop.jpg")]
    [InlineData("a.jpg", "b.jpg")]
    public async Task ExecuteAsync_FileChangesOnEveryPass_FailsAtTheBound(string one, string other)
    {
        // The second case changes stem on every pass, so the count has to travel between rounds.
        // The recorder settles after 50 calls, so a missing bound fails the test instead of hanging it.
        int calls = 0;
        Recorder recorder = new(name =>
            name == "good.jpg" || Interlocked.Increment(ref calls) > 50
                ? null
                : Rerun(name == one ? other : one)
        );

        ProcessTotals totals = await RunAsync(recorder.ProcessAsync, one, "good.jpg");

        recorder.Calls.Where(name => name != "good.jpg").Should().HaveCount(10);
        recorder.Calls.Should().ContainSingle(name => name == "good.jpg");
        totals.Should().Be(new ProcessTotals(0, Modified: 10, 0, 0, Failed: 1));
    }

    [Fact]
    public async Task ExecuteAsync_SharedStem_NeverRunsTwoOfItsFilesAtOnce()
    {
        ConcurrentDictionary<string, byte> running = new(StringComparer.OrdinalIgnoreCase);
        int overlaps = 0;
        TaskCompletionSource bothStemsRunning = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        _ = await RunAsync(
            async (file, token) =>
            {
                string stem = Path.GetFileNameWithoutExtension(file);
                if (!running.TryAdd(stem, 0))
                {
                    _ = Interlocked.Increment(ref overlaps);
                }
                if (running.Count == 2)
                {
                    _ = bothStemsRunning.TrySetResult();
                }
                await bothStemsRunning.Task.WaitAsync(TimeSpan.FromSeconds(30), token);
                await Task.Yield();
                _ = running.TryRemove(stem, out _);
                return new(ProcessResult.Success);
            },
            "a.jpg",
            "A.png",
            "a.dng",
            "b.jpg",
            "B.png",
            "b.dng"
        );

        overlaps.Should().Be(0);
    }

    [Fact]
    public async Task ExecuteAsync_FileFails_StillRunsTheRestOfItsStem()
    {
        ConcurrentQueue<string> calls = new();

        ProcessTotals totals = await RunAsync(
            (file, _) =>
            {
                calls.Enqueue(Path.GetFileName(file));
                return Path.GetExtension(file) switch
                {
                    ".dng" => throw new IOException("constructed failure"),
                    ".heic" => throw new FileNotFoundException("constructed absence"),
                    _ => Task.FromResult(new ProcessOutcome(ProcessResult.Invalid)),
                };
            },
            "IMG.dng",
            "IMG.heic",
            "IMG.jpg"
        );

        calls.Should().Equal("IMG.dng", "IMG.heic", "IMG.jpg");
        totals.Should().Be(new ProcessTotals(0, 0, 0, Invalid: 1, Failed: 1));
    }

    [Fact]
    public async Task ExecuteAsync_StopBetweenFilesOfAStem_StartsNoOther()
    {
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken
        );
        ConcurrentQueue<string> calls = new();
        ProcessDispatcher dispatcher = new(1, async (file, _) =>
        {
            calls.Enqueue(Path.GetFileName(file));
            await stop.CancelAsync();
            return new(ProcessResult.Success);
        });

        Func<Task> act = () =>
            dispatcher.ExecuteAsync([InFolder("IMG.dng"), InFolder("IMG.jpg")], stop.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        calls.Should().Equal("IMG.dng");
    }

    [Theory]
    [InlineData("IMG_1.jpg", "IMG_1")]
    [InlineData("IMG.2024.dng", "IMG.2024")]
    [InlineData("IMG_1.jpg.heic", "IMG_1")]
    [InlineData("IMG_1_HEVC.mov", "IMG_1")]
    [InlineData("Process.db", "Process.db")]
    [InlineData("README", "README")]
    public void GetGroupKey_DropsMediaExtensionsAndTheHevcSuffix(string name, string expected) =>
        ProcessDispatcher.GetGroupKey(InFolder(name)).Should().Be(InFolder(expected));

    [Fact]
    public void GetGroupKey_DifferentFolders_Differ() =>
        ProcessDispatcher
            .GetGroupKey(Path.Combine(s_folder, "2019", "IMG.jpg"))
            .Should()
            .NotBe(ProcessDispatcher.GetGroupKey(Path.Combine(s_folder, "2020", "IMG.jpg")));

    [Fact]
    public void ReserveFreeName_NameHeldByAnotherFlow_TakesTheNextFreeName()
    {
        ProcessRunState run = new();
        string name = InFolder("clip.mp4");

        string first = run.ReserveFreeName(name, _ => false);
        string second = run.ReserveFreeName(name, _ => false);
        run.ReleaseName(first);
        string afterRelease = run.ReserveFreeName(name, _ => false);

        first.Should().Be(name);
        second.Should().Be(InFolder("clip_1.mp4"));
        afterRelease.Should().Be(name);
    }

    [Fact]
    public void ReserveFreeName_NameTakenOnDisk_KeepsNoReservationOnIt()
    {
        ProcessRunState run = new();
        string name = InFolder("clip.mp4");

        string free = run.ReserveFreeName(name, candidate => candidate == name);

        free.Should().Be(InFolder("clip_1.mp4"));
        run.ReserveFreeName(name, _ => false).Should().Be(name);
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

    private static string[] GetNames(string workDir) =>
        [
            .. Directory
                .GetFiles(workDir)
                .Select(file => Path.GetFileName(file))
                .Order(StringComparer.Ordinal),
        ];

    private static Task<int> RunCommandAsync(string workDir) =>
        new ProcessCommand(
            ProcessTaskTests.CreateOptions(path: workDir),
            CancellationToken.None,
            TestContext.Current.CancellationToken
        ).ExecuteAsync();
}
