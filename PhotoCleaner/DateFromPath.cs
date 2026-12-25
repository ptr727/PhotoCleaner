using System.Text.RegularExpressions;

namespace PhotoCleaner;

internal static partial class DateFromPath
{
    internal const string DateFormat = "yyyy:MM:dd HH:mm:ss";

    // Reads the path below rootPath alone, since a date in a folder above it says nothing about the file.
    internal static bool InferCreatedDateBelow(
        string rootPath,
        string filePath,
        ref string createdDate
    ) =>
        // A folder name counts only between separators, so the first one needs its own.
        InferCreatedDate(
            Path.DirectorySeparatorChar + Path.GetRelativePath(rootPath, filePath),
            ref createdDate
        );

    // Follows the order above, where a plausible date in the file name wins over any folder.
    internal static ReportDateSource FindSource(string filePath) =>
        IsDateValid(ExtractDateFromFilename(Path.GetFileName(filePath)))
            ? ReportDateSource.FileName
            : ReportDateSource.Folder;

    // A date known to be UTC carries a +00:00 offset.
    // Any other date carries none, since its zone is unknown.
    internal static bool InferCreatedDate(string fullPath, ref string createdDate)
    {
        DateTime? date = ExtractDateFromFilename(Path.GetFileName(fullPath));
        if (!IsDateValid(date))
        {
            date = ExtractDateFromPath(fullPath);
        }
        if (!IsDateValid(date))
        {
            return false;
        }

        createdDate =
            date!.Value.ToString(DateFormat, CultureInfo.InvariantCulture)
            + (date.Value.Kind == DateTimeKind.Utc ? "+00:00" : string.Empty);
        return true;
    }

    internal static bool IsDateValid(DateTime? date) =>
        date is { Year: >= 1900 } && !IsInFuture(date.Value);

    // The extra day allows for a zone ahead of UTC.
    internal static bool IsInFuture(DateTime date) => date > DateTime.UtcNow.AddDays(1);

    // The first plausible date wins, else the first date of any year.
    internal static DateTime? ExtractDateFromFilename(string fileName)
    {
        List<DateTime> dates =
        [
            .. FilenameCompactRegex()
                .Matches(fileName)
                .Concat(FilenameSeparatedRegex().Matches(fileName))
                .OrderBy(match => match.Index)
                .Select(ReadFilenameDate)
                .OfType<DateTime>(),
        ];
        int plausible = dates.FindIndex(date => IsDateValid(date));
        return dates.Count == 0 ? null : dates[Math.Max(plausible, 0)];
    }

    // A date with an impossible time keeps the date alone.
    private static DateTime? ReadFilenameDate(Match match)
    {
        if (ParseDate(match) is not { } date)
        {
            return null;
        }
        if (!match.Groups["hour"].Success)
        {
            return date;
        }

        int hour = int.Parse(match.Groups["hour"].ValueSpan, CultureInfo.InvariantCulture);
        int minute = int.Parse(match.Groups["minute"].ValueSpan, CultureInfo.InvariantCulture);
        int second = match.Groups["second"].Success
            ? int.Parse(match.Groups["second"].ValueSpan, CultureInfo.InvariantCulture)
            : 0;
        if (match.Groups["half"].Success)
        {
            if (hour is < 1 or > 12)
            {
                return date;
            }
            bool isPm = match.Groups["half"].Value.Equals("P", StringComparison.OrdinalIgnoreCase);
            hour = (hour % 12) + (isPm ? 12 : 0);
        }
        if (hour > 23 || minute > 59 || second > 59)
        {
            return date;
        }

        DateTime time = date.Add(new TimeSpan(hour, minute, second));
        return match.Groups["utc"].Success ? DateTime.SpecifyKind(time, DateTimeKind.Utc) : time;
    }

    // The directory nearest the file wins, and a year alone counts only when no directory holds a full date.
    internal static DateTime? ExtractDateFromPath(string fullPath)
    {
        DateTime? date = PathDateRegex()
            .Matches(fullPath)
            .Select(ParseDate)
            .LastOrDefault(IsDateValid);
        return date
            ?? PathYearOnlyRegex()
                .Matches(fullPath)
                .Select(match => ParseDate(match.Value + "0101"))
                .LastOrDefault(IsDateValid);
    }

    private static DateTime? ParseDate(Match match) =>
        ParseDate(
            match.Groups["year"].Value + match.Groups["month"].Value + match.Groups["day"].Value
        );

    private static DateTime? ParseDate(string digits) =>
        DateTime.TryParseExact(
            digits,
            "yyyyMMdd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out DateTime date
        )
            ? date
            : null;

    // A time holds 6 digits, or 9 with milliseconds, so a second 8-digit date is not read as a time.
    // An iPhone file name ending in _iOS holds UTC.
    private const string CompactTime =
        @"(?<hour>[0-9]{2})(?<minute>[0-9]{2})(?<second>[0-9]{2})(?:[0-9]{3})?(?!\d)(?<utc>_iOS(?![A-Za-z]))?";

    // The hour, minute, and second share one mark.
    // A 12-hour time ends in AM or PM, with or without dots and a space between the letters.
    private const string MarkedTime =
        @"(?<hour>[0-9]{1,2})(?<mark>[-._])(?<minute>[0-9]{2})\k<mark>(?<second>[0-9]{2})(?!\d)"
        + @"(?:\s*(?<half>[AP])(?:\.\s*)?M(?![A-Za-z]))?";

    // The digits have to stand alone, so a longer number is not read as a date.
    // A 4-digit time counts only when joined to the date, since a separate 4-digit number is mostly a counter.
    // Handles: 20210502_200152957_iOS-1747.jpg, Screenshot_20210502-200152.png, 20210502200152.jpg, EX_20030219_3378.jpg
    [GeneratedRegex(
        @"(?<!\d)(?<year>[0-9]{4})(?<month>[0-9]{2})(?<day>[0-9]{2})(?:[-_\s]?"
            + CompactTime
            + @"|[-_\s]"
            + MarkedTime
            + @"|(?<hour>[0-9]{2})(?<minute>[0-9]{2}))?(?!\d)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    )]
    private static partial Regex FilenameCompactRegex();

    // The same date with one separator throughout: hyphen, underscore, or white space.
    // Handles: 2021-05-02_200152957_iOS.jpg, PHOTO-2024-06-22-07-56-41.jpg, 2021-05-02 20.01.52.jpg,
    // WhatsApp Image 2018-09-22 at 7.48.17 PM.jpg, EV 2014 07 03_0003.tif
    [GeneratedRegex(
        @"(?<!\d)(?<year>[0-9]{4})(?<separator>[-_]|\s+)(?<month>[0-9]{2})\k<separator>(?<day>[0-9]{2})(?!\d)(?:[-_\s]"
            + CompactTime
            + @"|(?:[-_\s]|\s+at\s+)"
            + MarkedTime
            + ")?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    )]
    private static partial Regex FilenameSeparatedRegex();

    // One directory named YYYY-MM-DD, YYYY_MM_DD, or YYYYMMDD, or three nested ones as YYYY/MM/DD.
    [GeneratedRegex(
        @"(?<=[/\\])(?<year>[0-9]{4})(?<separator>[-_/\\]?)(?<month>[0-9]{2})\k<separator>(?<day>[0-9]{2})(?=[/\\])"
    )]
    private static partial Regex PathDateRegex();

    // One directory named YYYY.
    [GeneratedRegex(@"(?<=[/\\])[0-9]{4}(?=[/\\])")]
    private static partial Regex PathYearOnlyRegex();
}
