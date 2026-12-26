using System.Diagnostics;
using System.Text;
using CliWrap;
using CliWrap.Buffered;

namespace PhotoCleaner;

// Every child tool starts here, so one place decides how a tool is started and stopped.
internal static class ToolRunner
{
    private const int SigKill = 9;

    // The stop token interrupts the tool and the kill token ends it.
    // A requested stop throws, even when the tool still exits cleanly, so no caller reads half of its output.
    internal static async Task<BufferedCommandResult> RunAsync(
        Command command,
        CancellationToken killToken,
        CancellationToken cancellationToken
    )
    {
        StringBuilder output = new();
        StringBuilder error = new();

        // CliWrap kills a tree by listing every process on the system, and one tool after another.
        // On a busy host that outlasts the exception handler, and can leave a stopped process behind.
        // One signal ends everything in the session that a tool leads.
        bool leadsGroup = !OperatingSystem.IsWindows();
        killToken.ThrowIfCancellationRequested();
        using CommandTask<CommandResult> run = command
            .WithStandardOutputPipe(PipeTarget.ToStringBuilder(output))
            .WithStandardErrorPipe(PipeTarget.ToStringBuilder(error))
            .WithValidation(CommandResultValidation.None)
            .ExecuteAsync(
                ConfigureStartInfo,
                null,
                leadsGroup ? CancellationToken.None : killToken,
                cancellationToken
            );
        await using CancellationTokenRegistration groupKill = leadsGroup
            ? killToken.Register(() => _ = Lifetime.Kill(-run.ProcessId, SigKill))
            : default;
        CommandResult result = await run.ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        killToken.ThrowIfCancellationRequested();
        return new BufferedCommandResult(
            result.ExitCode,
            result.StartTime,
            result.ExitTime,
            output.ToString(),
            error.ToString()
        );
    }

    // For a tool whose output means nothing after a failure.
    internal static async Task<BufferedCommandResult> RunCheckedAsync(
        Command command,
        CancellationToken killToken,
        CancellationToken cancellationToken
    )
    {
        BufferedCommandResult result = await RunAsync(command, killToken, cancellationToken)
            .ConfigureAwait(false);
        return result.IsSuccess
            ? result
            : throw new InvalidOperationException(
                $"{command.TargetFilePath} exited {result.ExitCode}: {result.StandardError.Trim()}"
            );
    }

    // MKVToolNix exits 1 for output written with warnings, and prints its errors on standard output.
    internal static async Task RunMkvToolNixAsync(
        Command command,
        CancellationToken killToken,
        CancellationToken cancellationToken
    )
    {
        BufferedCommandResult result = await RunAsync(command, killToken, cancellationToken)
            .ConfigureAwait(false);
        if (result.ExitCode is not (0 or 1))
        {
            throw new InvalidOperationException(
                $"{command.TargetFilePath} exited {result.ExitCode}: {(result.StandardOutput + result.StandardError).Trim()}"
            );
        }
        if (result.ExitCode == 1)
        {
            Log.Warning(
                "{ToolPath} finished with warnings: {Warnings}",
                command.TargetFilePath,
                result.StandardOutput.Trim()
            );
        }
    }

    // In a session of its own a tool misses the terminal's Ctrl+C, so only this app stops it, and once.
    // Windows stops a tool through its console, which a detached one lacks.
    private static void ConfigureStartInfo(ProcessStartInfo startInfo)
    {
        if (!OperatingSystem.IsWindows())
        {
            startInfo.StartDetached = true;
        }
        if (OperatingSystem.IsLinux() || OperatingSystem.IsWindows())
        {
            startInfo.KillOnParentExit = true;
        }
    }
}
