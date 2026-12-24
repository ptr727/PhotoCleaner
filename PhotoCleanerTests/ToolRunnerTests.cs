using CliWrap;
using CliWrap.Buffered;
using PhotoCleaner;

namespace PhotoCleanerTests;

public sealed class ToolRunnerTests : IDisposable
{
    private readonly string _workDir = TempDirectoryFixture.CreateWorkDir();

    public void Dispose() => TempDirectoryFixture.DeleteWorkDir(_workDir);

    [Fact]
    public async Task RunAsync_ToolEndedBySignalWithoutStop_IsAToolFailure()
    {
        Command tool = Cli.Wrap(
            TempDirectoryFixture.WriteExifToolStub(_workDir, "echo partial; kill -s KILL $$")
        );

        BufferedCommandResult result = await ToolRunner.RunAsync(
            tool,
            CancellationToken.None,
            TestContext.Current.CancellationToken
        );
        Func<Task> check = () =>
            ToolRunner.RunCheckedAsync(
                tool,
                CancellationToken.None,
                TestContext.Current.CancellationToken
            );

        result.ExitCode.Should().Be(137);
        result.StandardOutput.Should().Be("partial\n");
        await check.Should().ThrowAsync<InvalidOperationException>().WithMessage("*exited 137*");
    }

    [Fact]
    public async Task WriteExifToolAsync_ToolKilledMidWrite_RemovesItsTemporaryFile()
    {
        using CancellationTokenSource kill = new();
        string file = Path.Combine(_workDir, "a.jpg");
        string leftover = file + "_exiftool_tmp";
        await File.WriteAllTextAsync(file, "photo", TestContext.Current.CancellationToken);
        string stub = TempDirectoryFixture.WriteExifToolStub(
            _workDir,
            $"echo partial > '{leftover}'; while :; do sleep 0.05; done"
        );

        Task run = MediaUtilities.WriteExifToolAsync(
            stub,
            [file],
            false,
            kill.Token,
            CancellationToken.None
        );
        while (!File.Exists(leftover))
        {
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
        await kill.CancelAsync();

        await run.Invoking(task => task).Should().ThrowAsync<OperationCanceledException>();
        File.Exists(leftover).Should().BeFalse();
        File.Exists(file).Should().BeTrue();
    }

    [Fact]
    public async Task WriteExifToolAsync_ToolLosesTheTarget_KeepsItsTemporaryFile()
    {
        string file = Path.Combine(_workDir, "a.jpg");
        string leftover = file + "_exiftool_tmp";
        await File.WriteAllTextAsync(file, "photo", TestContext.Current.CancellationToken);
        string stub = TempDirectoryFixture.WriteExifToolStub(
            _workDir,
            $"mv '{file}' '{leftover}'; exit 1"
        );

        string? failure = await MediaUtilities.WriteExifToolAsync(
            stub,
            [file],
            false,
            CancellationToken.None,
            CancellationToken.None
        );

        failure.Should().NotBeNull();
        (await File.ReadAllTextAsync(leftover, TestContext.Current.CancellationToken))
            .Should()
            .Be("photo");
    }

    [Fact]
    public async Task RunAsync_ToolExitsCleanlyOnStop_StillThrowsCancelled()
    {
        using CancellationTokenSource stop = new();
        string stub = TempDirectoryFixture.WriteExifToolStub(
            _workDir,
            "trap 'exit 0' INT; : > \"$0.ready\"; while :; do sleep 0.05; done"
        );

        Task run = ToolRunner.RunAsync(Cli.Wrap(stub), CancellationToken.None, stop.Token);
        while (!File.Exists(stub + ".ready"))
        {
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
        await stop.CancelAsync();

        await run.Invoking(task => task).Should().ThrowAsync<OperationCanceledException>();
    }
}
