using System.Runtime.InteropServices;
using PhotoCleaner;

// The runtime runs this class in the app when DOTNET_STARTUP_HOOKS names this assembly.
// It finds the class by this exact name, outside any namespace.
internal static class StartupHook
{
    internal const string ThrowDuringKillVariable = "PHOTOCLEANER_TEST_THROW_DURING_KILL";
    internal const string KillFinished = "Kill finished before the abort";
    internal const string KillFailure = "Thrown by the kill";
    internal const string ThrowAfterVariable = "PHOTOCLEANER_TEST_THROW_AFTER";
    internal const string Message = "Thrown by the startup hook";

    // Throws once the file has content, on a thread that no catch in the app covers.
    public static void Initialize()
    {
        string? signals = Environment.GetEnvironmentVariable(ThrowDuringKillVariable);
        if (signals is not null)
        {
            ThrowDuringKill(int.Parse(signals, CultureInfo.InvariantCulture));
        }
        string? path = Environment.GetEnvironmentVariable(ThrowAfterVariable);
        if (path is null)
        {
            return;
        }
        Thread thread = new(() =>
        {
            FileInfo file = new(path);
            while (!file.Exists || file.Length == 0)
            {
                Thread.Sleep(50);
                file.Refresh();
            }

            // Added after the app's own handler, so it runs last and leaves the app time to exit first.
            AppDomain.CurrentDomain.UnhandledException += (_, _) => Thread.Sleep(1000);
            throw new InvalidOperationException(Message);
        })
        {
            IsBackground = true,
        };
        thread.Start();
    }

    // With no signal the exception itself starts the kill, and that kill fails.
    // Never returns, so the app's own Main does not start.
    private static void ThrowDuringKill(int signals)
    {
        Lifetime lifetime = new();
        using ManualResetEventSlim killStarted = new();
        using ManualResetEventSlim killFinished = new();
        using CancellationTokenRegistration slowKill = lifetime.KillToken.Register(() =>
        {
            killStarted.Set();
            Thread.Sleep(1000);
            killFinished.Set();
            if (signals == 0)
            {
                throw new InvalidOperationException(KillFailure);
            }
        });

        // Added after the handler under test, so it runs once that one has returned.
        AppDomain.CurrentDomain.UnhandledException += (_, _) =>
            Console.Error.WriteLine(killFinished.IsSet ? KillFinished : "Kill still running");
        for (int i = 0; i < signals; i++)
        {
            lifetime.OnSignal(new PosixSignalContext(PosixSignal.SIGINT));
        }
        if (signals > 0)
        {
            killStarted.Wait();
        }
        Thread thread = new(() => throw new InvalidOperationException(Message));
        thread.Start();
        Thread.Sleep(Timeout.Infinite);
    }
}
