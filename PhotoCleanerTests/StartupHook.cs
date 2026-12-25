// The runtime runs this class in the app when DOTNET_STARTUP_HOOKS names this assembly.
// It finds the class by this exact name, outside any namespace.
internal static class StartupHook
{
    internal const string ThrowAfterVariable = "PHOTOCLEANER_TEST_THROW_AFTER";
    internal const string Message = "Thrown by the startup hook";

    // Throws once the file has content, on a thread that no catch in the app covers.
    public static void Initialize()
    {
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
}
