using System.Diagnostics;
using PhotoCleaner;

namespace PhotoCleanerTests;

// Signals the built app while a stub ExifTool runs, since only a real process can die by a signal.
public sealed class LifetimeTests : IDisposable
{
    private const string ReleaseImage = "photocleaner:local";

    // The first line names the app and the tool, and each interrupt the tool sees adds one more.
    // It lingers after the first, so a second one would show, and a kill would cut its cleanup short.
    private const string StopsOnInterrupt = """
        trap 'echo interrupted >> "$0.log"; stop=1' INT
        echo "$PPID $$" >> "$0.log"
        while [ -z "$stop" ]; do sleep 0.05; done
        for i in 1 2 3 4 5 6 7 8 9 10; do sleep 0.05; done
        echo cleaned >> "$0.log"
        exit 130
        """;

    private const string IgnoresInterrupt = """
        trap '' INT
        echo "$PPID $$" >> "$0.log"
        while :; do sleep 0.05; done
        """;

    // Its own child outlives it when only the tool is killed, as the kernel does when the app dies.
    private const string StartsAChild = """
        sleep 300 &
        echo "$PPID $$ $!" >> "$0.log"
        wait
        """;

    private readonly string _workDir = TempDirectoryFixture.CreateWorkDir();
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(60));

    private string ToolLog => Path.Combine(_workDir, "bin", "exiftool.log");

    public void Dispose()
    {
        _timeout.Dispose();
        TempDirectoryFixture.DeleteWorkDir(_workDir);
    }

    [Theory]
    [InlineData("INT", 130, null)]
    [InlineData("TERM", 143, "Terminated")]
    [InlineData("HUP", 129, "Hangup")]
    public async Task Main_SignalToAppAlone_InterruptsToolOnceAndDiesBySignal(
        string signal,
        int status,
        string? shellReport
    )
    {
        using Process shell = StartApp(StopsOnInterrupt);
        (Task<string> output, int app, int tool) = await WaitForToolAsync(shell);

        await SendAsync(signal, $"{app}");
        string log = await output;

        log.Should().Contain($"SIG{signal} received, stopping");
        log.Should().Contain("Index cancelled");
        log.Should().Contain($"status {status}");

        // Bash names the signal only when the child died by it, and stays silent for SIGINT.
        if (shellReport is not null)
        {
            log.Should().Contain(shellReport);
        }
        IsRunning(tool).Should().BeFalse();
        (await File.ReadAllLinesAsync(ToolLog, _timeout.Token))
            .Skip(1)
            .Should()
            .Equal("interrupted", "cleaned");
    }

    // The runtime can run the two handlers in either order, so the logged signal is the one to match.
    [Theory]
    [InlineData("HUP", "HUP")]
    [InlineData("TERM", "HUP")]
    [InlineData("HUP", "TERM")]
    public async Task Main_HangupBackToBackWithAnotherSignal_LetsToolCleanUp(
        string first,
        string second
    )
    {
        using Process shell = StartApp(StopsOnInterrupt);
        (Task<string> output, int app, int tool) = await WaitForToolAsync(shell);

        // The kernel merges a second pending signal of the same number, so that pair needs a gap.
        (
            await RunAsync(
                "bash",
                "-c",
                "kill -s \"$1\" \"$3\"; [ \"$1\" != \"$2\" ] || sleep 0.05; kill -s \"$2\" \"$3\"",
                "bash",
                first,
                second,
                $"{app}"
            )
        )
            .ExitCode.Should()
            .Be(0);
        string log = await output;

        log.Should().NotContain("killing tools");
        string logged = log.Contains("SIGHUP received, stopping", StringComparison.Ordinal)
            ? "HUP"
            : "TERM";
        logged.Should().BeOneOf(first, second);
        log.Should().Contain($"SIG{logged} received, stopping");
        log.Should().Contain($"status {(logged == "HUP" ? 129 : 143)}");
        IsRunning(tool).Should().BeFalse();
        (await File.ReadAllLinesAsync(ToolLog, _timeout.Token))
            .Skip(1)
            .Should()
            .Equal("interrupted", "cleaned");
    }

    [Fact]
    public async Task Main_InterruptToProcessGroup_ReachesToolOnceAndStopsCallingLoop()
    {
        using Process shell = StartApp(StopsOnInterrupt);
        (Task<string> output, _, int tool) = await WaitForToolAsync(shell);

        await SendAsync("INT", $"-{shell.Id}");
        string log = await output;

        log.Should().Contain("Index cancelled");
        log.Should().NotContain("status");
        IsRunning(tool).Should().BeFalse();
        (await File.ReadAllLinesAsync(ToolLog, _timeout.Token))
            .Skip(1)
            .Should()
            .Equal("interrupted", "cleaned");
    }

    [Fact]
    public async Task Main_SignalDuringImport_LeavesTheEarlierReport()
    {
        // The version is read before the first file, so only the read of the file waits.
        const string script = "[ \"$1\" = -ver ] && { echo 13.25; exit 0; }\n" + StopsOnInterrupt;
        string reports = Path.Combine(_workDir, "reports");
        string report = Path.Combine(reports, "report.json");
        _ = Directory.CreateDirectory(reports);
        await File.WriteAllTextAsync(report, "earlier", _timeout.Token);
        using Process shell = StartApp(
            script,
            command:
            [
                "import",
                "--path",
                Path.Combine(_workDir, "media"),
                "--outpath",
                Path.Combine(_workDir, "library"),
                "--report",
                report,
            ]
        );
        (Task<string> output, int app, _) = await WaitForToolAsync(shell);

        await SendAsync("INT", $"{app}");
        string log = await output;

        log.Should().Contain("Import cancelled");
        Directory.GetFiles(reports).Should().Equal(report);
        (await File.ReadAllTextAsync(report, _timeout.Token)).Should().Be("earlier");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Main_ToolIgnoresInterrupt_IsKilledAtTheBoundOrBySecondSignal(int signals)
    {
        using Process shell = StartApp(IgnoresInterrupt);
        (Task<string> output, int app, int tool) = await WaitForToolAsync(shell);
        Stopwatch elapsed = Stopwatch.StartNew();

        await SendAsync("INT", $"{app}");
        if (signals == 2)
        {
            await Task.Delay(500, _timeout.Token);
            IsRunning(tool).Should().BeTrue();
            await SendAsync("INT", $"{app}");
        }
        string log = await output;

        log.Should().Contain("Index cancelled");
        log.Should().Contain("status 130");
        IsRunning(tool).Should().BeFalse();
        if (signals == 1)
        {
            elapsed.Elapsed.Should().BeGreaterThan(Lifetime.KillBound - TimeSpan.FromSeconds(1));
        }
        else
        {
            log.Should().Contain("SIGINT received again, killing tools");
            TimeSpan untilKilled =
                LoggedTime(log, "Index cancelled") - LoggedTime(log, "SIGINT received, stopping");
            if (untilKilled < TimeSpan.Zero)
            {
                untilKilled += TimeSpan.FromDays(1);
            }
            untilKilled.Should().BeLessThan(Lifetime.KillBound);
        }
    }

    [Fact]
    public async Task Main_HangupIgnoredAtStart_SurvivesHangupAndStopsOnTerminate()
    {
        using Process shell = StartApp(StopsOnInterrupt, "--ignore-signal=HUP");
        (Task<string> output, int app, int tool) = await WaitForToolAsync(shell);

        await SendAsync("HUP", $"{app}");
        await Task.Delay(500, _timeout.Token);
        IsRunning(tool).Should().BeTrue();
        await SendAsync("TERM", $"{app}");
        string log = await output;

        log.Should().NotContain("SIGHUP received");
        log.Should().Contain("status 143");
    }

    [Fact]
    public async Task Main_ExceptionOnAnotherThread_IsPrintedAndEndsTheToolTree()
    {
        using Process shell = StartApp(
            StartsAChild,
            environment: new()
            {
                ["DOTNET_STARTUP_HOOKS"] = typeof(StartupHook).Assembly.Location,
                [StartupHook.ThrowAfterVariable] = ToolLog,
            }
        );
        (Task<string> output, _, int tool) = await WaitForToolAsync(shell);
        int child = int.Parse(
            (await WaitForToolLogAsync()).Split(' ')[2],
            CultureInfo.InvariantCulture
        );

        string log = await output;

        log.Should()
            .Contain($"Unhandled exception: {typeof(InvalidOperationException)}")
            .And.Contain(StartupHook.Message);
        log.Should().Contain("status 134");
        (await EndsAsync(tool)).Should().BeTrue();
        (await EndsAsync(child)).Should().BeTrue("the handler kills the whole tool tree");
    }

    // One signal starts the kill from the timer at the kill bound, and the second starts it at once.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Lifetime_ExceptionDuringKill_WaitsForTheKillToFinish(int signals) =>
        (await AbortDuringKillAsync(signals)).Should().Contain(StartupHook.KillFinished);

    [Fact]
    public async Task Lifetime_KillFailsAfterAnException_IsPrinted()
    {
        string log = await AbortDuringKillAsync(signals: 0);

        log.Should().Contain(StartupHook.KillFinished);
        log.Should().Contain("Killing the tools failed").And.Contain(StartupHook.KillFailure);
    }

    // Runs on every platform, since the hook makes the signals inside the app.
    private async Task<string> AbortDuringKillAsync(int signals)
    {
        ProcessStartInfo start = new("dotnet", [AppPath, "--version"])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.Environment["DOTNET_STARTUP_HOOKS"] = typeof(StartupHook).Assembly.Location;
        start.Environment[StartupHook.ThrowDuringKillVariable] = $"{signals}";

        using Process app = Process.Start(start)!;
        string log = await ReadToExitAsync(app);

        app.ExitCode.Should().NotBe(ExitCode.Success);
        log.Should().Contain(StartupHook.Message);
        return log;
    }

    [Fact]
    public async Task Main_FailureBeforeTheLogger_IsPrinted()
    {
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess)
        {
            Assert.Skip("Requires a directory this user cannot delete from");
            return;
        }

        // The log file cannot be cleared from a read-only directory, so building the logger throws.
        string logDir = Path.Combine(_workDir, "log");
        string logFile = Path.Combine(logDir, "app.log");
        _ = Directory.CreateDirectory(logDir);
        await File.WriteAllTextAsync(logFile, "old", _timeout.Token);
        File.SetUnixFileMode(logDir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        ProcessStartInfo start = new("dotnet")
        {
            ArgumentList =
            {
                AppPath,
                "index",
                "--path",
                _workDir,
                "--db",
                Path.Combine(_workDir, "x.db"),
                "--logfile",
                logFile,
                "--logclear",
            },
            RedirectStandardOutput = true,
        };

        using Process app = Process.Start(start)!;
        string log = await app.StandardOutput.ReadToEndAsync(_timeout.Token);
        await app.WaitForExitAsync(_timeout.Token);
        File.SetUnixFileMode(
            logDir,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
        );

        app.ExitCode.Should().Be(ExitCode.Error);
        log.Should().Contain("Exception in RunAsync");
    }

    // As PID 1 the kernel drops the default action, so the app has to return the status itself.
    [Theory]
    [InlineData("INT", 130)]
    [InlineData("TERM", 143)]
    [InlineData("HUP", 129)]
    public async Task Image_SignalAsPidOne_ExitsWithSignalStatus(string signal, int status)
    {
        SkipUnlessLinux();
        if ((await RunAsync("docker", "image", "inspect", ReleaseImage)).ExitCode != 0)
        {
            Assert.Skip($"Requires the image built as {ReleaseImage}, see Docker/Dockerfile");
        }
        WriteTool(StopsOnInterrupt);
        string name = $"photocleaner-test-{Guid.NewGuid():N}";
        try
        {
            (int started, string startLog) = await RunAsync(
                "docker",
                "run",
                "--detach",
                "--name",
                name,
                "--user",
                $"{(await RunAsync("id", "-u")).Output.Trim()}",
                "--volume",
                $"{_workDir}:/work",
                "--env",
                "PATH=/work/bin:/usr/bin:/bin",
                ReleaseImage,
                "index",
                "--path",
                "/work/media",
                "--db",
                "/work/x.db"
            );
            started.Should().Be(0, startLog);
            _ = await WaitForToolLogAsync();

            (await RunAsync("docker", "kill", "--signal", signal, name)).ExitCode.Should().Be(0);

            (await RunAsync("docker", "wait", name)).Output.Trim().Should().Be($"{status}");
            string log = (await RunAsync("docker", "logs", name)).Output;
            log.Should().Contain($"SIG{signal} received, stopping");
            log.Should().Contain("Index cancelled");
        }
        finally
        {
            _ = await RunAsync("docker", "rm", "--force", name);
        }
    }

    private static string AppPath => Path.Combine(AppContext.BaseDirectory, "PhotoCleaner.dll");

    private static void SkipUnlessLinux() =>
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Requires setsid, env --default-signal, bash");

    private void WriteTool(string script)
    {
        string bin = Path.Combine(_workDir, "bin");
        File.Move(
            TempDirectoryFixture.WriteExifToolStub(bin, script),
            Path.Combine(bin, "exiftool")
        );
        _ = Directory.CreateDirectory(Path.Combine(_workDir, "media"));
        File.WriteAllText(Path.Combine(_workDir, "media", "a.jpg"), "stub");
    }

    // The shell prints a status only when it outlives the app, so a missing one means it stopped too.
    private Process StartApp(
        string tool,
        string disposition = "--default-signal=HUP",
        string[]? command = null,
        Dictionary<string, string>? environment = null
    )
    {
        SkipUnlessLinux();
        WriteTool(tool);
        ProcessStartInfo start = new("setsid")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList =
            {
                "env",
                "--default-signal=INT,TERM,QUIT",
                disposition,
                "bash",
                "-c",
                "\"$@\"; echo \"status $?\"",
                "bash",
                "dotnet",
                AppPath,
            },
        };
        string[] index =
        [
            "index",
            "--path",
            Path.Combine(_workDir, "media"),
            "--db",
            Path.Combine(_workDir, "x.db"),
        ];
        foreach (string argument in command ?? index)
        {
            start.ArgumentList.Add(argument);
        }
        start.Environment["PATH"] =
            $"{Path.Combine(_workDir, "bin")}:{Environment.GetEnvironmentVariable("PATH")}";
        start.Environment["LC_ALL"] = "C";
        foreach ((string name, string value) in environment ?? [])
        {
            start.Environment[name] = value;
        }
        return Process.Start(start)!;
    }

    private async Task<(Task<string> Output, int App, int Tool)> WaitForToolAsync(Process shell)
    {
        Task<string> output = ReadToExitAsync(shell);
        string[] ids = (await WaitForToolLogAsync()).Split(' ');
        return (
            output,
            int.Parse(ids[0], CultureInfo.InvariantCulture),
            int.Parse(ids[1], CultureInfo.InvariantCulture)
        );
    }

    private async Task<string> WaitForToolLogAsync()
    {
        while (true)
        {
            string log = File.Exists(ToolLog)
                ? await File.ReadAllTextAsync(ToolLog, _timeout.Token)
                : string.Empty;
            if (log.EndsWith('\n', StringComparison.Ordinal))
            {
                return log.Trim();
            }
            await Task.Delay(50, _timeout.Token);
        }
    }

    private async Task<string> ReadToExitAsync(Process process)
    {
        Task<string> output = process.StandardOutput.ReadToEndAsync(_timeout.Token);
        Task<string> error = process.StandardError.ReadToEndAsync(_timeout.Token);
        try
        {
            await process.WaitForExitAsync(_timeout.Token);
            return await output + await error;
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
    }

    // The app's own times leave out what a busy host takes to start and end the other processes.
    private static TimeSpan LoggedTime(string log, string message) =>
        TimeSpan.Parse(
            log.Split('\n').Single(line => line.Contains(message, StringComparison.Ordinal))[1..9],
            CultureInfo.InvariantCulture
        );

    private async Task SendAsync(string signal, string target) =>
        (await RunAsync("kill", "-s", signal, "--", target)).ExitCode.Should().Be(0);

    private async Task<(int ExitCode, string Output)> RunAsync(string tool, params string[] args)
    {
        ProcessStartInfo start = new(tool, args)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        try
        {
            using Process process = Process.Start(start)!;
            string output = await ReadToExitAsync(process);
            return (process.ExitCode, output);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            return (127, ex.Message);
        }
    }

    // A killed orphan stays visible until init reaps it.
    private async Task<bool> EndsAsync(int processId)
    {
        Stopwatch elapsed = Stopwatch.StartNew();
        while (IsRunning(processId))
        {
            if (elapsed.Elapsed > TimeSpan.FromSeconds(10))
            {
                return false;
            }
            await Task.Delay(50, _timeout.Token);
        }
        return true;
    }

    private static bool IsRunning(int processId)
    {
        try
        {
            using Process process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
