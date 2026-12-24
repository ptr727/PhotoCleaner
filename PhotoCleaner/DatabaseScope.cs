namespace PhotoCleaner;

internal static class DatabaseScope
{
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "Database is disposed in the finally block"
    )]
    internal static async Task<T> RunAsync<T>(
        FileInfo? dbFile,
        Func<Database?, Task<T>> work,
        bool readOnly = false,
        string label = "database",
        bool catalogsMetadata = true,
        bool dryRun = false,
        CancellationToken killToken = default,
        CancellationToken cancellationToken = default
    )
    {
        if (dbFile is null)
        {
            return await work(null).ConfigureAwait(false);
        }

        bool inMemory = dryRun && !readOnly;
        if (!readOnly && !dryRun)
        {
            _ = Directory.CreateDirectory(dbFile.DirectoryName!);
        }

        Database database = new(dbFile.FullName, readOnly, inMemory);
        try
        {
            Log.Information(
                inMemory
                    ? "Using an in-memory copy of {Label} '{DbFile}'"
                    : "Using {Label} '{DbFile}'",
                label,
                dbFile.FullName
            );
            await database.InitializeAsync(cancellationToken).ConfigureAwait(false);
            if (!readOnly && catalogsMetadata)
            {
                // A command that catalogs files stops here on an unsupported exiftool.
                await MediaUtilities
                    .EnsureImageHashSupportAsync(killToken, cancellationToken)
                    .ConfigureAwait(false);
            }

            return await work(database).ConfigureAwait(false);
        }
        finally
        {
            await database.DisposeAsync().ConfigureAwait(false);
        }
    }

    internal static async Task RunAsync(
        FileInfo? dbFile,
        Func<Database?, Task> work,
        bool readOnly = false,
        string label = "database",
        bool catalogsMetadata = true,
        bool dryRun = false,
        CancellationToken killToken = default,
        CancellationToken cancellationToken = default
    ) =>
        await RunAsync<object?>(
                dbFile,
                async db =>
                {
                    await work(db).ConfigureAwait(false);
                    return null;
                },
                readOnly,
                label,
                catalogsMetadata,
                dryRun,
                killToken,
                cancellationToken
            )
            .ConfigureAwait(false);
}
