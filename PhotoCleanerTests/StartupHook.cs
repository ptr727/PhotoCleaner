// The runtime runs this class in the app when DOTNET_STARTUP_HOOKS names this assembly.
// It finds the class by this exact name, outside any namespace.
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Design",
    "CA1050:Declare types in namespaces",
    Justification = "The runtime looks for a StartupHook class without a namespace."
)]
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
            throw new InvalidOperationException(Message);
        })
        {
            IsBackground = true,
        };
        thread.Start();
    }
}
