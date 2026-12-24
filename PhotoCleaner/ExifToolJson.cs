using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PhotoCleaner;

// Handles exiftool outputting XMP:Subject as a bare string, bare number, or mixed array
internal sealed class StringOrStringArrayConverter : JsonConverter<string[]?>
{
    public override string[]? Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options
    )
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return null;
        }

        if (reader.TokenType == JsonTokenType.String)
        {
            return [reader.GetString()!];
        }

        if (reader.TokenType == JsonTokenType.Number)
        {
            return [ReadNumberAsString(ref reader)];
        }

        if (reader.TokenType == JsonTokenType.StartArray)
        {
            List<string> list = [];
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                list.Add(
                    reader.TokenType == JsonTokenType.String
                        ? reader.GetString()!
                        : ReadNumberAsString(ref reader)
                );
            }

            return [.. list];
        }

        throw new JsonException($"Unexpected token {reader.TokenType} for XMP:Subject");
    }

    internal static string ReadNumberAsString(ref Utf8JsonReader reader) =>
        reader.TryGetInt64(out long l)
            ? l.ToString(CultureInfo.InvariantCulture)
            : reader.GetDouble().ToString(CultureInfo.InvariantCulture);

    public override void Write(
        Utf8JsonWriter writer,
        string[]? value,
        JsonSerializerOptions options
    )
    {
        if (value is null)
        {
            writer.WriteNullValue();
            return;
        }

        writer.WriteStartArray();
        foreach (string s in value)
        {
            writer.WriteStringValue(s);
        }

        writer.WriteEndArray();
    }
}

// A date tag can hold a year alone, which exiftool outputs as a bare number
internal sealed class StringOrNumberConverter : JsonConverter<string?>
{
    public override string? Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options
    ) =>
        reader.TokenType == JsonTokenType.Number
            ? StringOrStringArrayConverter.ReadNumberAsString(ref reader)
            : reader.GetString();

    public override void Write(
        Utf8JsonWriter writer,
        string? value,
        JsonSerializerOptions options
    ) => writer.WriteStringValue(value);
}

public sealed class ExifToolJson
{
    [JsonPropertyName("File:FileModifyDate")]
    public string? FileModifyDate { get; set; }

    [JsonPropertyName("File:FileType")]
    public string? FileType { get; set; }

    [JsonPropertyName("File:FileTypeExtension")]
    public string? FileTypeExtension { get; set; }

    [JsonPropertyName("File:MIMEType")]
    public string? MIMEType { get; set; }

    [JsonPropertyName("H264:DateTimeOriginal")]
    public string? H264DateTimeOriginal
    {
        get;
        // A camera adds this daylight saving flag after the offset, and no date with it parses.
        set => field = value?.Replace(" DST", string.Empty, StringComparison.Ordinal);
    }

    [JsonPropertyName("H264:Make")]
    public string? H264Make
    {
        get;
        // ExifTool shows a maker code it does not know as a number, which is no camera make.
        set =>
            field = value?.StartsWith("Unknown", StringComparison.Ordinal) == true ? null : value;
    }

    [JsonConverter(typeof(StringOrNumberConverter))]
    [JsonPropertyName("H264:Model")]
    public string? H264Model { get; set; }

    [JsonConverter(typeof(StringOrNumberConverter))]
    [JsonPropertyName("Matroska:Make")]
    public string? MatroskaMake { get; set; }

    [JsonConverter(typeof(StringOrNumberConverter))]
    [JsonPropertyName("Matroska:Model")]
    public string? MatroskaModel { get; set; }

    // An MKV that process made holds these, and its own conversion to MP4 carries them on.
    public string? CameraMake => H264Make ?? MatroskaMake;

    public string? CameraModel => H264Model ?? MatroskaModel;

    [JsonPropertyName("QuickTime:CreateDate")]
    public string? QuickTimeCreateDate { get; set; }

    [JsonPropertyName("QuickTime:ModifyDate")]
    public string? QuickTimeModifyDate { get; set; }

    [JsonPropertyName("ASF:CreationDate")]
    public string? ASFCreationDate { get; set; }

    [JsonConverter(typeof(StringOrNumberConverter))]
    [JsonPropertyName("RIFF:DateTimeOriginal")]
    public string? RIFFDateTimeOriginal { get; set; }

    [JsonConverter(typeof(StringOrNumberConverter))]
    [JsonPropertyName("EXIF:ModifyDate")]
    public string? EXIFModifyDate { get; set; }

    [JsonConverter(typeof(StringOrNumberConverter))]
    [JsonPropertyName("EXIF:DateTimeOriginal")]
    public string? EXIFDateTimeOriginal { get; set; }

    [JsonConverter(typeof(StringOrNumberConverter))]
    [JsonPropertyName("EXIF:CreateDate")]
    public string? EXIFCreateDate { get; set; }

    [JsonPropertyName("EXIF:DNGVersion")]
    public string? EXIFDNGVersion { get; set; }

    [JsonConverter(typeof(StringOrNumberConverter))]
    [JsonPropertyName("XMP:ModifyDate")]
    public string? XMPModifyDate { get; set; }

    [JsonConverter(typeof(StringOrNumberConverter))]
    [JsonPropertyName("XMP:CreateDate")]
    public string? XMPCreateDate { get; set; }

    [SuppressMessage(
        "Performance",
        "CA1819:Properties should not return arrays",
        Justification = "Required for JSON deserialization"
    )]
    [JsonConverter(typeof(StringOrStringArrayConverter))]
    [JsonPropertyName("XMP:Subject")]
    public string[]? XMPSubject { get; set; }

    [SuppressMessage(
        "Performance",
        "CA1819:Properties should not return arrays",
        Justification = "Required for JSON deserialization"
    )]
    [JsonConverter(typeof(StringOrStringArrayConverter))]
    [JsonPropertyName("Matroska:Keywords")]
    public string[]? MatroskaKeywords { get; set; }

    [JsonConverter(typeof(StringOrNumberConverter))]
    [JsonPropertyName("XMP:DateTimeOriginal")]
    public string? XMPDateTimeOriginal { get; set; }

    [JsonConverter(typeof(StringOrNumberConverter))]
    [JsonPropertyName("XMP:DateCreated")]
    public string? XMPDateCreated { get; set; }

    [JsonConverter(typeof(StringOrNumberConverter))]
    [JsonPropertyName("IPTC:DigitalCreationTime")]
    public string? IPTCDigitalCreationTime { get; set; }

    [JsonConverter(typeof(StringOrNumberConverter))]
    [JsonPropertyName("IPTC:DigitalCreationDate")]
    public string? IPTCDigitalCreationDate { get; set; }

    [JsonConverter(typeof(StringOrNumberConverter))]
    [JsonPropertyName("IPTC:DateCreated")]
    public string? IPTCDateCreated { get; set; }

    [JsonConverter(typeof(StringOrNumberConverter))]
    [JsonPropertyName("IPTC:TimeCreated")]
    public string? IPTCTimeCreated { get; set; }

    [JsonPropertyName("Composite:DateTimeCreated")]
    public string? CompositeDateTimeCreated { get; set; }

    [JsonPropertyName("Composite:DigitalCreationDateTime")]
    public string? CompositeDigitalCreationDateTime { get; set; }

    [JsonConverter(typeof(StringOrNumberConverter))]
    [JsonPropertyName("Matroska:DateTimeOriginal")]
    public string? MatroskaDateTimeOriginal { get; set; }

    // Matroska calls this DATE_DIGITIZED.
    [JsonConverter(typeof(StringOrNumberConverter))]
    [JsonPropertyName("Matroska:CreateDate")]
    public string? MatroskaCreateDate { get; set; }

    [JsonConverter(typeof(StringOrNumberConverter))]
    [JsonPropertyName("QuickTime:CreationDate")]
    public string? QuickTimeCreationDate { get; set; }

    [JsonConverter(typeof(StringOrNumberConverter))]
    [JsonPropertyName("QuickTime:ContentCreateDate")]
    public string? QuickTimeContentCreateDate { get; set; }

    [JsonConverter(typeof(StringOrNumberConverter))]
    [JsonPropertyName("QuickTime:DateTimeOriginal")]
    public string? QuickTimeDateTimeOriginal { get; set; }

    [JsonConverter(typeof(StringOrNumberConverter))]
    [JsonPropertyName("QuickTime:TrackCreateDate")]
    public string? QuickTimeTrackCreateDate { get; set; }

    [JsonConverter(typeof(StringOrNumberConverter))]
    [JsonPropertyName("QuickTime:MediaCreateDate")]
    public string? QuickTimeMediaCreateDate { get; set; }

    [JsonConverter(typeof(StringOrNumberConverter))]
    [JsonPropertyName("XMP:DateTimeDigitized")]
    public string? XMPDateTimeDigitized { get; set; }

    [JsonConverter(typeof(StringOrNumberConverter))]
    [JsonPropertyName("PNG:CreationTime")]
    public string? PNGCreationTime { get; set; }

    [JsonConverter(typeof(StringOrNumberConverter))]
    [JsonPropertyName("QuickTime:CreationTime")]
    public string? QuickTimeCreationTime { get; set; }

    [JsonConverter(typeof(StringOrNumberConverter))]
    [JsonPropertyName("XMP:CreationDate")]
    public string? XMPCreationDate { get; set; }

    [JsonConverter(typeof(StringOrNumberConverter))]
    [JsonPropertyName("PNG:CreateDate")]
    public string? PNGCreateDate { get; set; }

    [JsonPropertyName("ExifTool:Validate")]
    public string? Validate { get; set; }

    [JsonPropertyName("ExifTool:Error")]
    public string? ExifToolError { get; set; }

    [JsonPropertyName("QuickTime:ContentIdentifier")]
    public string? QuickTimeContentIdentifier { get; set; }

    [JsonPropertyName("MakerNotes:ContentIdentifier")]
    public string? MakerNotesContentIdentifier { get; set; }

    public string? ContentIdentifier => QuickTimeContentIdentifier ?? MakerNotesContentIdentifier;

    [JsonPropertyName("File:ImageDataHash")]
    public string? ImageDataHash { get; set; }

    public string FileDetails =>
        $"type='{FileType}', extension='{FileTypeExtension}', MIME='{MIMEType}'";

    public bool IsDateSet() => GetDate() is not null;

    private static readonly string[] s_exifDateFormats =
    [
        "yyyy:MM:dd HH:mm",
        "yyyy:MM:dd HH:mmK",
        "yyyy:MM:dd HH:mm:ss",
        "yyyy:MM:dd HH:mm:ssK",
        "yyyy:MM:dd HH:mm:ss.FFFFFFF",
        "yyyy:MM:dd HH:mm:ss.FFFFFFFK",
    ];

    public DateTime? GetDate() => FindDate()?.Date;

    // A date with a time in any tag comes ahead of a day alone, which reads as midnight.
    private (string Raw, DateTime Date)? FindDate()
    {
        foreach (string dateStr in GetDateStrings())
        {
            if (ParseDate(dateStr) is { } date)
            {
                return (dateStr, date.DateTime);
            }
        }
        foreach (string day in GetDateStrings())
        {
            string midnight = AtMidnight(day);
            if (ParseDate(midnight) is { } date)
            {
                return (midnight, date.DateTime);
            }
        }
        return null;
    }

    private static string AtMidnight(string day) => day + " 00:00:00";

    // True for a date with a time, and for a day alone.
    internal static bool IsReadableDate(string dateStr) =>
        ParseDate(dateStr) is not null || ParseDate(AtMidnight(dateStr)) is not null;

    // A date without an offset parses with a zero offset, so the result alone does not say whether one was recorded.
    internal static DateTimeOffset? ParseDate(string dateStr) =>
        DateTimeOffset.TryParseExact(
            TrimFraction(dateStr),
            s_exifDateFormats,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal,
            out DateTimeOffset date
        )
            ? date
            : null;

    // True for a date that ends in Z or in an offset such as +02:00.
    internal static bool HasOffset(string dateStr) =>
        dateStr.EndsWith('Z', StringComparison.Ordinal)
        || (dateStr.Length > 6 && dateStr[^6] is '+' or '-');

    private static string TrimFraction(string dateStr)
    {
        const int fractionStart = 20;
        const int maxDigits = 7;
        if (dateStr.Length <= fractionStart || dateStr[fractionStart - 1] != '.')
        {
            return dateStr;
        }
        int end = fractionStart;
        while (end < dateStr.Length && char.IsAsciiDigit(dateStr[end]))
        {
            end++;
        }
        return end - fractionStart <= maxDigits
            ? dateStr
            : string.Concat(dateStr.AsSpan(0, fractionStart + maxDigits), dateStr.AsSpan(end));
    }

    public string? GetDateString() => FindDate()?.Raw;

    // Falls back to a date that does not parse, then to the tags that date a file only for other readers.
    public string? GetRecordedDateString() =>
        GetDateString()
        ?? GetDateStrings()
            .Concat([
                QuickTimeCreationDate,
                QuickTimeCreationTime,
                QuickTimeContentCreateDate,
                QuickTimeDateTimeOriginal,
                QuickTimeMediaCreateDate,
                QuickTimeTrackCreateDate,
                XMPDateTimeDigitized,
                XMPCreationDate,
                PNGCreateDate,
                PNGCreationTime,
                IPTCDigitalCreationDate,
            ])
            .FirstOrDefault(date =>
                !string.IsNullOrEmpty(date) && !date.StartsWith("0000:", StringComparison.Ordinal)
            );

    private IEnumerable<string> GetDateStrings()
    {
        if (!string.IsNullOrEmpty(EXIFDateTimeOriginal))
        {
            yield return EXIFDateTimeOriginal;
        }
        if (!string.IsNullOrEmpty(EXIFCreateDate))
        {
            yield return EXIFCreateDate;
        }
        if (!string.IsNullOrEmpty(XMPCreateDate))
        {
            yield return XMPCreateDate;
        }
        if (
            !string.IsNullOrEmpty(QuickTimeCreateDate)
            && QuickTimeCreateDate != "0000:00:00 00:00:00"
        )
        {
            yield return QuickTimeCreateDate;
        }
        if (!string.IsNullOrEmpty(H264DateTimeOriginal))
        {
            yield return H264DateTimeOriginal;
        }
        if (
            !string.IsNullOrEmpty(ASFCreationDate)
            && !ASFCreationDate.StartsWith("0000:", StringComparison.Ordinal)
        )
        {
            yield return ASFCreationDate;
        }
        if (!string.IsNullOrEmpty(MatroskaDateTimeOriginal))
        {
            yield return MatroskaDateTimeOriginal;
        }
        if (!string.IsNullOrEmpty(MatroskaCreateDate))
        {
            yield return MatroskaCreateDate;
        }
        if (!string.IsNullOrEmpty(RIFFDateTimeOriginal))
        {
            yield return RIFFDateTimeOriginal;
        }
        if (!string.IsNullOrEmpty(XMPDateTimeOriginal))
        {
            yield return XMPDateTimeOriginal;
        }
        if (!string.IsNullOrEmpty(XMPDateCreated))
        {
            yield return XMPDateCreated;
        }
        if (!string.IsNullOrEmpty(CompositeDateTimeCreated))
        {
            yield return CompositeDateTimeCreated;
        }
        if (!string.IsNullOrEmpty(IPTCDateCreated))
        {
            yield return IPTCDateCreated;
        }
    }

    // Verdicts read "OK", "4 Warnings (all minor)", or "2 Errors, 3 Warnings".
    // Only the leading count of each clause matters, since the minor breakdown qualifies warnings.
    internal static (int Errors, int Warnings) ParseValidate(string? validate)
    {
        if (string.IsNullOrWhiteSpace(validate))
        {
            return (0, 0);
        }

        int errors = 0,
            warnings = 0;
        foreach (Range clauseRange in validate.AsSpan().Split(','))
        {
            ReadOnlySpan<char> clause = validate.AsSpan()[clauseRange].Trim();

            // Strip any minor qualifier in parentheses before looking for the noun.
            int parenIndex = clause.IndexOf('(');
            if (parenIndex >= 0)
            {
                clause = clause[..parenIndex].Trim();
            }

            int spaceIndex = clause.IndexOf(' ');
            if (
                spaceIndex <= 0
                || !int.TryParse(
                    clause[..spaceIndex],
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out int count
                )
            )
            {
                continue;
            }

            ReadOnlySpan<char> noun = clause[(spaceIndex + 1)..].Trim();
            if (noun.StartsWith("Error", StringComparison.OrdinalIgnoreCase))
            {
                errors += count;
            }
            else if (noun.StartsWith("Warning", StringComparison.OrdinalIgnoreCase))
            {
                warnings += count;
            }
        }

        return (errors, warnings);
    }

    internal static bool IsDngVersionNewer(string? versionString)
    {
        if (string.IsNullOrEmpty(versionString))
        {
            return false;
        }

        ReadOnlySpan<char> span = versionString.AsSpan();
        int dotIndex = span.IndexOf('.');
        if (dotIndex < 0)
        {
            return false;
        }

        ReadOnlySpan<char> afterMajor = span[(dotIndex + 1)..];
        int secondDot = afterMajor.IndexOf('.');
        ReadOnlySpan<char> minorSpan = secondDot >= 0 ? afterMajor[..secondDot] : afterMajor;

        return int.TryParse(
                span[..dotIndex],
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out int major
            )
            && int.TryParse(
                minorSpan,
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out int minor
            )
            && (major > 1 || (major == 1 && minor > 4));
    }
}

[JsonSerializable(typeof(ExifToolJson))]
internal partial class ExifToolJsonContext : JsonSerializerContext;
