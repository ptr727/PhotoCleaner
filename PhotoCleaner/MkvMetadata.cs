using System.Xml.Linq;
using CliWrap.Buffered;

namespace PhotoCleaner;

// ExifTool cannot write MKV, so mkvpropedit writes its tags.
internal static class MkvMetadata
{
    private const string DateRecordedName = "DATE_RECORDED";
    private const string DateDigitizedName = "DATE_DIGITIZED";
    private const string KeywordsName = "KEYWORDS";

    // The tags are merged here, since mkvpropedit replaces tags as a whole.
    // The segment date is never set, since Immich would report it in UTC and lose the offset.
    internal static async Task WriteAsync(
        string filePath,
        string? createdDate,
        IReadOnlyCollection<string> keywords,
        string? make,
        string? model,
        bool replaceDate,
        CancellationToken killToken,
        CancellationToken cancellationToken
    )
    {
        string? recordedDate = string.IsNullOrEmpty(createdDate)
            ? null
            : FormatDate(createdDate, filePath);
        string tagsFile = Path.Combine(
            Path.GetTempPath(),
            $"PhotoCleaner_{Path.GetRandomFileName()}.xml"
        );
        try
        {
            XDocument document = await ReadTagsAsync(
                    filePath,
                    tagsFile,
                    killToken,
                    cancellationToken
                )
                .ConfigureAwait(false);
            MergeTags(document.Root!, recordedDate, keywords, make, model, replaceDate);

            await using (FileStream stream = File.Create(tagsFile))
            {
                await document
                    .SaveAsync(stream, SaveOptions.None, cancellationToken)
                    .ConfigureAwait(false);
            }
            await RunPropEditAsync(
                    filePath,
                    input => input.AllTags(tagsFile),
                    killToken,
                    cancellationToken
                )
                .ConfigureAwait(false);
            // Readers report the segment date first, so it would hide the new date.
            // A call of its own, since one with the tags can leave ExifTool unable to find them.
            if (replaceDate && recordedDate is not null)
            {
                await RunPropEditAsync(
                        filePath,
                        input => input.DeleteSegmentDate(),
                        killToken,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            MediaUtilities.RemoveTemporaryFile(tagsFile);
        }
    }

    private static Task RunPropEditAsync(
        string filePath,
        Action<MkvPropEdit.InputOptions> edit,
        CancellationToken killToken,
        CancellationToken cancellationToken
    ) =>
        ToolRunner.RunMkvToolNixAsync(
            MkvPropEdit
                .Builder.Create("mkvpropedit")
                .InputOptions(input => edit(input.InputFile(filePath)))
                .Build(),
            killToken,
            cancellationToken
        );

    private static string FormatDate(string createdDate, string filePath)
    {
        DateTimeOffset date = ExifToolJson.ParseDate(createdDate)
            ?? throw new InvalidOperationException(
                $"Cannot read the date '{createdDate}' for '{filePath}'"
            );
        string format = ExifToolJson.HasOffset(createdDate)
            ? "yyyy-MM-dd HH:mm:sszzz"
            : "yyyy-MM-dd HH:mm:ss";
        return date.ToString(format, CultureInfo.InvariantCulture);
    }

    private static async Task<XDocument> ReadTagsAsync(
        string filePath,
        string tagsFile,
        CancellationToken killToken,
        CancellationToken cancellationToken
    )
    {
        await ToolRunner
            .RunMkvToolNixAsync(
                MkvExtract
                    .Builder.Create("mkvextract")
                    .InputOptions(input => input.InputFile(filePath).Tags(tagsFile))
                    .Build(),
                killToken,
                cancellationToken
            )
            .ConfigureAwait(false);
        if (!File.Exists(tagsFile))
        {
            return new(new XElement("Tags"));
        }

        await using FileStream stream = File.OpenRead(tagsFile);
        return await XDocument
            .LoadAsync(stream, LoadOptions.None, cancellationToken)
            .ConfigureAwait(false);
    }

    private static IEnumerable<string> SplitKeywords(IEnumerable<string> values) =>
        values.SelectMany(value =>
            value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        );

    // The JSON read shows one KEYWORDS tag alone, and a file can hold several.
    internal static async Task<string[]> ReadKeywordsAsync(
        string filePath,
        CancellationToken killToken,
        CancellationToken cancellationToken
    )
    {
        BufferedCommandResult result = await ToolRunner
            .RunCheckedAsync(
                ExifTool
                    .Builder.Create("exiftool")
                    .Options(options => options.Duplicates().ValuesOnly().Tag("Matroska:Keywords"))
                    .TargetFile(filePath)
                    .Build(),
                killToken,
                cancellationToken
            )
            .ConfigureAwait(false);
        return
        [
            .. SplitKeywords(
                    result.StandardOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                )
                .Distinct(StringComparer.Ordinal),
        ];
    }

    private static void MergeTags(
        XElement tags,
        string? recordedDate,
        IReadOnlyCollection<string> keywords,
        string? make,
        string? model,
        bool replaceDate
    )
    {
        // A tag that targets a track, chapter, edition, or attachment names it by a UID.
        List<XElement> globalTags =
        [
            .. tags.Elements("Tag")
                .Where(tag =>
                    tag.Element("Targets")
                        ?.Elements()
                        .Any(target =>
                            target.Name.LocalName.EndsWith("UID", StringComparison.Ordinal)
                        ) != true
                ),
        ];

        if (recordedDate is not null)
        {
            if (replaceDate)
            {
                tags.Descendants("Simple").Where(IsDate).Remove();
            }
            // An older ExifTool misses this tag, so an inferred date must not replace it.
            else if (
                Values(globalTags, DateRecordedName)
                    .Any(value => ExifToolJson.IsReadableDate(ToExifDate(value)))
            )
            {
                recordedDate = null;
            }
        }

        // Readers return one KEYWORDS tag alone, so every value goes into that one.
        string? joined =
            keywords.Count == 0
                ? null
                : string.Join(
                    ',',
                    SplitKeywords(Values(globalTags, KeywordsName))
                        .Concat(keywords)
                        .Distinct(StringComparer.Ordinal)
                );

        XElement? target = tags.Elements("Tag")
            .FirstOrDefault(tag => tag.Element("Targets")?.HasElements != true);
        if (target is null)
        {
            target = new("Tag", new XElement("Targets"));
            tags.Add(target);
        }

        foreach (
            (string name, string? value) in new[]
            {
                (DateRecordedName, recordedDate),
                (KeywordsName, joined),
                ("MAKE", make),
                ("MODEL", model),
            }
        )
        {
            if (string.IsNullOrEmpty(value))
            {
                continue;
            }

            Named(globalTags, name).Remove();
            target.Add(
                new XElement("Simple", new XElement("Name", name), new XElement("String", value))
            );
        }

        // A tag that holds no value is rejected by mkvpropedit.
        tags.Elements("Tag").Where(tag => !tag.Elements("Simple").Any()).Remove();
    }

    // ExifTool shows the day of a Matroska date with colons.
    private static string ToExifDate(string value)
    {
        int day = Math.Min(value.Length, 10);
        return string.Concat(value[..day].Replace('-', ':'), value.AsSpan(day));
    }

    private static IEnumerable<XElement> Named(IEnumerable<XElement> tags, string name) =>
        tags.Elements("Simple")
            .Where(simple =>
                string.Equals(
                    (string?)simple.Element("Name"),
                    name,
                    StringComparison.OrdinalIgnoreCase
                )
            );

    private static IEnumerable<string> Values(IEnumerable<XElement> tags, string name) =>
        Named(tags, name).Select(simple => (string?)simple.Element("String") ?? string.Empty);

    // ExifTool shows these two under other names, and drops the underscores of any other.
    private static bool IsDate(XElement simple)
    {
        string name = (string?)simple.Element("Name") ?? string.Empty;
        return string.Equals(name, DateRecordedName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, DateDigitizedName, StringComparison.OrdinalIgnoreCase)
            || MediaUtilities.IsClearedDateTag(
                name.Replace("_", string.Empty, StringComparison.Ordinal)
            );
    }
}
