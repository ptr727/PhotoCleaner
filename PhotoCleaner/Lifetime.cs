using System.Runtime.InteropServices;

namespace PhotoCleaner;

[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "A signal handler can still run after its registration is disposed."
)]
internal sealed partial class Lifetime
{
    // Exit stores this when it finds no signal, so a later signal keeps its default action.
    private const int ExitDecided = -1;

    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationTokenSource _kill = new();
    private readonly ManualResetEventSlim _cleanupDone = new();
    private readonly PosixSignalRegistration[] _registrations;
    private int _stopCount;
    private int _killArmed;
    private int _signalNumber;
    private volatile bool _aborting;

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "The registrations live for the whole run, and Exit disposes them before re-sending a signal."
    )]
    internal Lifetime()
    {
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        List<PosixSignalRegistration> registrations =
        [
            PosixSignalRegistration.Create(PosixSignal.SIGINT, OnSignal),
            PosixSignalRegistration.Create(PosixSignal.SIGTERM, OnSignal),
        ];
        if (!IsHangupIgnored())
        {
            registrations.Add(PosixSignalRegistration.Create(PosixSignal.SIGHUP, OnSignal));
        }
        _registrations = [.. registrations];
    }

    // Below the 10 second container stop grace, with room for the container removal in VerifyTask and the log flush.
    internal static TimeSpan KillBound => TimeSpan.FromSeconds(5);

    internal CancellationToken StopToken => _stop.Token;

    internal CancellationToken KillToken => _kill.Token;

    internal bool StopRequested => _stop.IsCancellationRequested;

    internal int Exit(int exitCode)
    {
        // The runtime aborts once the exception handler returns, and a normal exit would hide that.
        if (_aborting)
        {
            Thread.Sleep(Timeout.Infinite);
        }
        _cleanupDone.Set();
        int number = Interlocked.CompareExchange(ref _signalNumber, ExitDecided, 0);
        if (number == 0)
        {
            return exitCode;
        }
        foreach (PosixSignalRegistration registration in _registrations)
        {
            registration.Dispose();
        }
        if (!OperatingSystem.IsWindows() && Environment.ProcessId != 1)
        {
            _ = SetSignalHandler(number, 0);
            _ = Kill(Environment.ProcessId, number);
        }
        return ExitCode.SignalBase + number;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "An exception escaping a signal handler ends the process."
    )]
    private void OnSignal(PosixSignalContext context)
    {
        try
        {
            if (
                OperatingSystem.IsWindows()
                && context.Signal is PosixSignal.SIGHUP or PosixSignal.SIGTERM
            )
            {
                _ = Interlocked.CompareExchange(ref _signalNumber, SignalNumber(context.Signal), 0);
                RequestStop();
                _ = _kill.CancelAsync();
                Log.Warning(
                    "{Signal} received, the process ends when this returns",
                    context.Signal
                );
                _ = _cleanupDone.Wait(TimeSpan.FromSeconds(4));
                return;
            }
            if (
                Interlocked.CompareExchange(ref _signalNumber, SignalNumber(context.Signal), 0)
                == ExitDecided
            )
            {
                return;
            }
            int count = Interlocked.Increment(ref _stopCount);

            // Each stop acts before it logs, since a reader that stalls the output also stalls the log.
            // The third logs nothing, so that it always ends the process.
            if (count >= 3)
            {
                _kill.Cancel();
                return;
            }
            context.Cancel = true;
            if (count == 2)
            {
                _ = _kill.CancelAsync();
                Log.Warning("{Signal} received again, killing tools", context.Signal);
                return;
            }
            RequestStop();
            Log.Warning("{Signal} received, stopping", context.Signal);
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"Signal handler failed: {exception.Message}");
        }
    }

    private void RequestStop()
    {
        if (Interlocked.Exchange(ref _killArmed, 1) == 0)
        {
            _kill.CancelAfter(KillBound);
        }
        _ = _stop.CancelAsync();
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "The process aborts after this handler, so a failure here only loses the kill."
    )]
    private void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        _aborting = true;
        Console.Error.WriteLine($"Unhandled exception: {e.ExceptionObject}");
        try
        {
            // The stopped run can continue on the cancelling thread, and it waits in Exit for this one.
            _ = _kill.CancelAsync().Wait(TimeSpan.FromSeconds(3));
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"Killing the tools failed: {exception.Message}");
        }
        Thread flush = new(Log.CloseAndFlush) { IsBackground = true };
        flush.Start();
        _ = flush.Join(TimeSpan.FromSeconds(3));
    }

    private static void OnUnobservedTaskException(
        object? sender,
        UnobservedTaskExceptionEventArgs e
    ) => Log.Error(e.Exception, "Unobserved task exception");

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Style",
        "IDE0072:Populate switch",
        Justification = "Only these signals are registered, and the discard arm throws on another"
    )]
    private static int SignalNumber(PosixSignal signal) =>
        signal switch
        {
            PosixSignal.SIGHUP => 1,
            PosixSignal.SIGINT => 2,
            PosixSignal.SIGTERM => 15,
            _ => throw new ArgumentOutOfRangeException(nameof(signal), signal, null),
        };

    private static bool IsHangupIgnored()
    {
        if (OperatingSystem.IsWindows())
        {
            return false;
        }
        const nint ignore = 1;
        int hangup = SignalNumber(PosixSignal.SIGHUP);
        nint previous = SetSignalHandler(hangup, ignore);
        _ = SetSignalHandler(hangup, previous);
        return previous == ignore;
    }

    [LibraryImport("libc", EntryPoint = "signal")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial nint SetSignalHandler(int signalNumber, nint handler);

    [LibraryImport("libc", EntryPoint = "kill")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial int Kill(int processId, int signalNumber);
}
