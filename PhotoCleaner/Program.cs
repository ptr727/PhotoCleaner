using System.CommandLine;

namespace PhotoCleaner;

internal sealed class Program
{
    internal static async Task<int> Main(string[] args)
    {
        Lifetime lifetime = new();
        int exitCode = await RunAsync(args, lifetime).ConfigureAwait(false);
        return lifetime.Exit(exitCode);
    }

    private static async Task<int> RunAsync(string[] args, Lifetime lifetime)
    {
        try
        {
            // The console logs until the options name the real logger, so an early failure or signal shows.
            Log.Logger = LoggerFactory.Create();

            // Parse commandline
            CommandLine commandLine = new(args, lifetime.KillToken);
            ConfigureInvocation(commandLine.Result);

            // Bypass startup for errors or help and version commands
            if (CommandLine.BypassStartup(commandLine.Result))
            {
                return await commandLine
                    .Result.InvokeAsync(cancellationToken: lifetime.StopToken)
                    .ConfigureAwait(false);
            }

            // Create logger
            Log.Logger = LoggerFactory.Create(
                commandLine.CreateOptions(commandLine.Result).LogOptions
            );
            ptr727.Utilities.LogOptions.SetFactory(LoggerFactory.CreateLoggerFactory());

            // Invoke command
            Log.Logger.LogOverrideContext().Information("Starting: {Args}", args);
            return await commandLine
                .Result.InvokeAsync(cancellationToken: lifetime.StopToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.StopRequested)
        {
            return ExitCode.Error;
        }
        catch (Exception ex) when (Log.Logger.LogAndHandle(ex))
        {
            return ExitCode.Error;
        }
        finally
        {
            await Log.CloseAndFlushAsync().ConfigureAwait(false);
        }
    }

    internal static void ConfigureInvocation(ParseResult parseResult)
    {
        parseResult.InvocationConfiguration.EnableDefaultExceptionHandler = false;
        parseResult.InvocationConfiguration.ProcessTerminationTimeout = null;
    }
}
