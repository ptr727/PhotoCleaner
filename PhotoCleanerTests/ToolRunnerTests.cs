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

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, true)]
    public async Task RunMkvToolNixAsync_ForEachExitCode_ThrowsOnlyOnAnError(int code, bool error)
    {
        Command tool = Cli.Wrap(
            TempDirectoryFixture.WriteExifToolStub(_workDir, $"echo 'Error: broken'; exit {code}")
        );

        Func<Task> run = () =>
            ToolRunner.RunMkvToolNixAsync(
                tool,
                CancellationToken.None,
                TestContext.Current.CancellationToken
            );

        if (error)
        {
            await run.Should()
                .ThrowAsync<InvalidOperationException>()
                .WithMessage("*exited 2: Error: broken*");
        }
        else
        {
            await run.Should().NotThrowAsync();
        }
    }

    [Fact]
    public async Task RunAsync_ToolExitsCleanlyOnStop_StillThrowsCancelled()
    {
        using CancellationTokenSource stop = new();
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(60));
        string stub = TempDirectoryFixture.WriteExifToolStub(
            _workDir,
            "trap 'exit 0' INT; : > \"$0.ready\"; while :; do sleep 0.05; done"
        );

        Task run = ToolRunner.RunAsync(Cli.Wrap(stub), CancellationToken.None, stop.Token);
        while (!File.Exists(stub + ".ready"))
        {
            await Task.Delay(20, timeout.Token);
        }
        await stop.CancelAsync();

        await run.Invoking(task => task.WaitAsync(TimeSpan.FromSeconds(60)))
            .Should()
            .ThrowAsync<OperationCanceledException>();
    }
}
