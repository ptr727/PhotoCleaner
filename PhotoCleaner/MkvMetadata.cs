using System.Xml.Linq;

namespace PhotoCleaner;

// ExifTool cannot write MKV, so mkvpropedit writes its tags.
internal static class MkvMetadata
{
    // The segment date stays unset, since Immich would report it in UTC and lose the offset.
    internal static async Task WriteDateRecordedAsync(
        string filePath,
        string createdDate,
        CancellationToken killToken,
        CancellationToken cancellationToken
    )
    {
        DateTimeOffset date = ExifToolJson.ParseDate(createdDate)
            ?? throw new InvalidOperationException(
                $"Cannot read the date '{createdDate}' for '{filePath}'"
            );
        string format = ExifToolJson.HasOffset(createdDate)
            ? "yyyy-MM-dd HH:mm:sszzz"
            : "yyyy-MM-dd HH:mm:ss";
        XDocument tags = new(
            new XElement(
                "Tags",
                new XElement(
                    "Tag",
                    new XElement("Targets"),
                    new XElement(
                        "Simple",
                        new XElement("Name", "DATE_RECORDED"),
                        new XElement("String", date.ToString(format, CultureInfo.InvariantCulture))
                    )
                )
            )
        );

        string tagsFile = Path.Combine(
            Path.GetTempPath(),
            $"PhotoCleaner_{Path.GetRandomFileName()}.xml"
        );
        try
        {
            await using (FileStream stream = File.Create(tagsFile))
            {
                await tags.SaveAsync(stream, SaveOptions.None, cancellationToken)
                    .ConfigureAwait(false);
            }
            await ToolRunner
                .RunMkvToolNixAsync(
                    MkvPropEdit
                        .Builder.Create("mkvpropedit")
                        .InputOptions(input => input.InputFile(filePath).GlobalTags(tagsFile))
                        .Build(),
                    killToken,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        finally
        {
            MediaUtilities.RemoveTemporaryFile(tagsFile);
        }
    }
}
