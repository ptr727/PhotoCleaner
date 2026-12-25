using System.Text.Json;
using PhotoCleaner;

namespace PhotoCleanerTests;

public sealed class ExifToolJsonTests
{
    // -- StringOrStringArrayConverter -----------------------------------------

    private static ExifToolJson Deserialize(string json) =>
        JsonSerializer.Deserialize(json, ExifToolJsonContext.Default.ExifToolJson)!;

    // ExifTool shows a text date that is a year alone as a number.
    [Theory]
    [InlineData("EXIF:DateTimeOriginal")]
    [InlineData("EXIF:CreateDate")]
    [InlineData("EXIF:ModifyDate")]
    [InlineData("RIFF:DateTimeOriginal")]
    [InlineData("IPTC:DateCreated")]
    [InlineData("IPTC:TimeCreated")]
    [InlineData("IPTC:DigitalCreationDate")]
    [InlineData("IPTC:DigitalCreationTime")]
    [InlineData("Matroska:DateTimeOriginal")]
    [InlineData("Matroska:CreateDate")]
    public void DateTag_BareNumber_Deserializes(string tag)
    {
        Action act = () => Deserialize($$"""{"{{tag}}": 2020}""");

        act.Should().NotThrow();
    }

    [Theory]
    [InlineData("2020")]
    [InlineData("true")]
    [InlineData("false")]
    public void TextTag_UnquotedValue_KeepsItsText(string value)
    {
        ExifToolJson result = Deserialize(
            $$"""{"XMP:CreateDate": {{value}}, "QuickTime:ContentIdentifier": {{value}}, "MakerNotes:ContentIdentifier": {{value}}}"""
        );

        result.XMPCreateDate.Should().Be(value);
        result.QuickTimeContentIdentifier.Should().Be(value);
        result.MakerNotesContentIdentifier.Should().Be(value);
    }

    [Fact]
    public void XMPSubject_StringArray_DeserializesCorrectly()
    {
        ExifToolJson result = Deserialize("""{"XMP:Subject": ["tag1", "tag2"]}""");

        result.XMPSubject.Should().BeEquivalentTo(["tag1", "tag2"]);
    }

    [Fact]
    public void XMPSubject_BareString_DeserializesAsSingleElementArray()
    {
        ExifToolJson result = Deserialize("""{"XMP:Subject": "solo"}""");

        result.XMPSubject.Should().BeEquivalentTo(["solo"]);
    }

    [Fact]
    public void XMPSubject_BareNumber_DeserializesAsStringArray()
    {
        ExifToolJson result = Deserialize("""{"XMP:Subject": 2009}""");

        result.XMPSubject.Should().BeEquivalentTo(["2009"]);
    }

    [Theory]
    [InlineData("true")]
    [InlineData("false")]
    public void XMPSubject_BareBoolean_DeserializesAsStringArray(string value)
    {
        ExifToolJson result = Deserialize($$"""{"XMP:Subject": {{value}}}""");

        result.XMPSubject.Should().Equal(value);
    }

    [Fact]
    public void XMPSubject_MixedArray_DeserializesAllAsStrings()
    {
        ExifToolJson result = Deserialize(
            """{"XMP:Subject": ["tag1", 2009, 2024.10, true, "tag2"]}"""
        );

        result.XMPSubject.Should().Equal("tag1", "2009", "2024.10", "true", "tag2");
    }

    [Fact]
    public void XMPSubject_Null_DeserializesAsNull()
    {
        ExifToolJson result = Deserialize("""{"XMP:Subject": null}""");

        result.XMPSubject.Should().BeNull();
    }

    [Fact]
    public void XMPSubject_Missing_DeserializesAsNull()
    {
        ExifToolJson result = Deserialize("""{}""");

        result.XMPSubject.Should().BeNull();
    }

    [Fact]
    public void Deserialize_WhenXmpDatesAreYearsAlone_ReadsThemAsText()
    {
        ExifToolJson result = Deserialize(
            """{"XMP:DateTimeOriginal": 1965, "XMP:CreateDate": 1966, "XMP:DateCreated": 1967, "XMP:ModifyDate": 1968}"""
        );

        result.XMPDateTimeOriginal.Should().Be("1965");
        result.XMPCreateDate.Should().Be("1966");
        result.XMPDateCreated.Should().Be("1967");
        result.XMPModifyDate.Should().Be("1968");
        result.IsDateSet().Should().BeFalse();
    }

    public static TheoryData<ExifToolJson> IsDateSet_ValidDates =>
        [
            new ExifToolJson { EXIFDateTimeOriginal = "2024:01:15 12:30:45" },
            new ExifToolJson { EXIFCreateDate = "2024:01:15 12:30:45" },
            new ExifToolJson { XMPCreateDate = "2024:01:15 12:30:45" },
            new ExifToolJson { QuickTimeCreateDate = "2024:01:15 12:30:45" },
            new ExifToolJson { H264DateTimeOriginal = "2024:01:15 12:30:45" },
            new ExifToolJson { ASFCreationDate = "2024:01:15 12:30:45" },
            new ExifToolJson { MatroskaDateTimeOriginal = "2024:01:15 12:30:45" },
            new ExifToolJson { MatroskaCreateDate = "2024:01:15 12:30:45" },
            new ExifToolJson { XMPDateTimeOriginal = "2024:01:15 12:30:45" },
            new ExifToolJson { XMPDateCreated = "2024:01:15 12:30:45" },
            new ExifToolJson { CompositeDateTimeCreated = "2024:01:15 12:30:45-08:00" },
        ];

    public static TheoryData<ExifToolJson, string> GetDateString_SingleFieldData =>
        new()
        {
            {
                new ExifToolJson { EXIFDateTimeOriginal = "2024:01:15 12:30:45" },
                "2024:01:15 12:30:45"
            },
            {
                new ExifToolJson { EXIFCreateDate = "2024:01:16 13:45:00" },
                "2024:01:16 13:45:00"
            },
            {
                new ExifToolJson { XMPCreateDate = "2024:01:17 14:00:00" },
                "2024:01:17 14:00:00"
            },
            {
                new ExifToolJson { QuickTimeCreateDate = "2024:01:18 15:15:00" },
                "2024:01:18 15:15:00"
            },
            {
                new ExifToolJson { H264DateTimeOriginal = "2024:01:19 16:30:00" },
                "2024:01:19 16:30:00"
            },
            {
                new ExifToolJson { ASFCreationDate = "2024:01:20 17:45:00" },
                "2024:01:20 17:45:00"
            },
            {
                new ExifToolJson { MatroskaDateTimeOriginal = "2024:01:21 18:00:00" },
                "2024:01:21 18:00:00"
            },
        };

    [Fact]
    public void IsDateSet_WhenAllDatesNull_ReturnsFalse()
    {
        // Arrange
        ExifToolJson json = new();

        // Act
        bool result = json.IsDateSet();

        // Assert
        result.Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(IsDateSet_ValidDates))]
    public void IsDateSet_WhenDateFieldSet_ReturnsTrue(ExifToolJson json)
    {
        // Act
        bool result = json.IsDateSet();

        // Assert
        result.Should().BeTrue();
    }

    [Theory]
    [InlineData("0000:00:00 00:00:00")]
    [InlineData("")]
    public void IsDateSet_WhenQuickTimeCreateDateIsInvalid_ReturnsFalse(string value)
    {
        // Arrange
        ExifToolJson json = new() { QuickTimeCreateDate = value };

        // Act
        bool result = json.IsDateSet();

        // Assert
        result.Should().BeFalse();
    }

    [Fact]
    public void IsDateSet_WhenMultipleDatesSet_ReturnsTrue()
    {
        // Arrange
        ExifToolJson json = new()
        {
            EXIFDateTimeOriginal = "2024:01:15 12:30:45",
            QuickTimeCreateDate = "2024:01:16 13:45:00",
        };

        // Act
        bool result = json.IsDateSet();

        // Assert
        result.Should().BeTrue();
    }

    [Fact]
    public void GetDateString_WhenAllDatesNull_ReturnsNull()
    {
        // Arrange
        ExifToolJson json = new();

        // Act
        string? result = json.GetDateString();

        // Assert
        result.Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(GetDateString_SingleFieldData))]
    public void GetDateString_WhenSingleFieldSet_ReturnsThatDate(ExifToolJson json, string expected)
    {
        // Act
        string? result = json.GetDateString();

        // Assert
        result.Should().Be(expected);
    }

    [Fact]
    public void GetDateString_WhenQuickTimeCreateDateIsZero_SkipsToNextDate()
    {
        // Arrange
        ExifToolJson json = new()
        {
            QuickTimeCreateDate = "0000:00:00 00:00:00",
            H264DateTimeOriginal = "2024:01:19 16:30:00",
        };

        // Act
        string? result = json.GetDateString();

        // Assert
        result.Should().Be("2024:01:19 16:30:00");
    }

    [Fact]
    public void GetDateString_WhenQuickTimeCreateDateIsEmpty_SkipsToNextDate()
    {
        // Arrange
        ExifToolJson json = new()
        {
            QuickTimeCreateDate = "",
            H264DateTimeOriginal = "2024:01:19 16:30:00",
        };

        // Act
        string? result = json.GetDateString();

        // Assert
        result.Should().Be("2024:01:19 16:30:00");
    }

    [Fact]
    public void GetDateString_PrioritizesEXIFDateTimeOriginalOverOthers()
    {
        // Arrange
        ExifToolJson json = new()
        {
            EXIFDateTimeOriginal = "2024:01:15 12:30:45",
            EXIFCreateDate = "2024:01:16 13:45:00",
            XMPCreateDate = "2024:01:17 14:00:00",
            QuickTimeCreateDate = "2024:01:18 15:15:00",
        };

        // Act
        string? result = json.GetDateString();

        // Assert
        result.Should().Be("2024:01:15 12:30:45");
    }

    [Fact]
    public void GetDateString_PrioritizesEXIFCreateDateOverXMP()
    {
        // Arrange
        ExifToolJson json = new()
        {
            EXIFCreateDate = "2024:01:16 13:45:00",
            XMPCreateDate = "2024:01:17 14:00:00",
            QuickTimeCreateDate = "2024:01:18 15:15:00",
        };

        // Act
        string? result = json.GetDateString();

        // Assert
        result.Should().Be("2024:01:16 13:45:00");
    }

    [Fact]
    public void GetDateString_PrioritizesXMPCreateDateOverQuickTime()
    {
        // Arrange
        ExifToolJson json = new()
        {
            XMPCreateDate = "2024:01:17 14:00:00",
            QuickTimeCreateDate = "2024:01:18 15:15:00",
            H264DateTimeOriginal = "2024:01:19 16:30:00",
        };

        // Act
        string? result = json.GetDateString();

        // Assert
        result.Should().Be("2024:01:17 14:00:00");
    }

    [Fact]
    public void GetDateString_PrioritizesQuickTimeCreateDateOverH264()
    {
        // Arrange
        ExifToolJson json = new()
        {
            QuickTimeCreateDate = "2024:01:18 15:15:00",
            H264DateTimeOriginal = "2024:01:19 16:30:00",
            ASFCreationDate = "2024:01:20 17:45:00",
        };

        // Act
        string? result = json.GetDateString();

        // Assert
        result.Should().Be("2024:01:18 15:15:00");
    }

    [Fact]
    public void GetDateString_PrioritizesH264DateTimeOriginalOverASF()
    {
        // Arrange
        ExifToolJson json = new()
        {
            H264DateTimeOriginal = "2024:01:19 16:30:00",
            ASFCreationDate = "2024:01:20 17:45:00",
            MatroskaDateTimeOriginal = "2024:01:21 18:00:00",
        };

        // Act
        string? result = json.GetDateString();

        // Assert
        result.Should().Be("2024:01:19 16:30:00");
    }

    [Fact]
    public void GetDateString_PrioritizesASFCreationDateOverMatroska()
    {
        // Arrange
        ExifToolJson json = new()
        {
            ASFCreationDate = "2024:01:20 17:45:00",
            MatroskaDateTimeOriginal = "2024:01:21 18:00:00",
        };

        // Act
        string? result = json.GetDateString();

        // Assert
        result.Should().Be("2024:01:20 17:45:00");
    }

    [Fact]
    public void GetDateString_WhenOnlyEmptyStrings_ReturnsNull()
    {
        // Arrange
        ExifToolJson json = new()
        {
            EXIFDateTimeOriginal = "",
            EXIFCreateDate = "",
            XMPCreateDate = "",
            QuickTimeCreateDate = "",
        };

        // Act
        string? result = json.GetDateString();

        // Assert
        result.Should().BeNull();
    }

    // -- GetDate --------------------------------------------------------------

    [Fact]
    public void GetDate_WhenValidDateSet_ReturnsParsedDateTime()
    {
        ExifToolJson json = new() { EXIFDateTimeOriginal = "2024:06:15 10:30:00" };

        DateTime? result = json.GetDate();

        result.Should().Be(new DateTime(2024, 6, 15, 10, 30, 0));
    }

    [Fact]
    public void GetDate_WhenNoDatesSet_ReturnsNull()
    {
        ExifToolJson json = new();

        DateTime? result = json.GetDate();

        result.Should().BeNull();
    }

    [Fact]
    public void GetDate_ReturnsNullForZeroQuickTimeDate()
    {
        ExifToolJson json = new() { QuickTimeCreateDate = "0000:00:00 00:00:00" };

        DateTime? result = json.GetDate();

        result.Should().BeNull();
    }

    [Theory]
    [InlineData("2020:01:02 03:04:05+02:00")]
    [InlineData("2020:01:02 03:04:05-11:30")]
    [InlineData("2020:01:02 03:04:05Z")]
    [InlineData("2020:01:02 03:04:05.25")]
    [InlineData("2020:01:02 03:04:05.123456+02:00")]
    public void GetDate_WhenOffsetOrSubSeconds_ReturnsRecordedWallClockDate(string value)
    {
        ExifToolJson json = new() { XMPCreateDate = value };

        DateTime? result = json.GetDate();

        result.Should().NotBeNull();
        result.Value.Date.Should().Be(new DateTime(2020, 1, 2));
        result.Value.Hour.Should().Be(3);
        json.IsDateSet().Should().BeTrue();
    }

    [Theory]
    [InlineData("not a date")]
    [InlineData("0000:00:00 00:00:00")]
    [InlineData("2020:13:45 03:04:05")]
    public void IsDateSet_WhenDateDoesNotParse_ReturnsFalse(string value)
    {
        ExifToolJson json = new() { EXIFDateTimeOriginal = value };

        json.GetDate().Should().BeNull();
        json.IsDateSet().Should().BeFalse();
        json.GetDateString().Should().BeNull();
    }

    [Fact]
    public void GetDateString_WhenOnlyRiffDateSet_ReturnsRiffDate()
    {
        ExifToolJson json = new() { RIFFDateTimeOriginal = "2024:01:21 18:00:00" };

        json.GetDateString().Should().Be("2024:01:21 18:00:00");
    }

    [Theory]
    [InlineData("2021:03:04 23:30:00.123456001281738Z")]
    [InlineData("2021:03:04 23:30:00")]
    [InlineData("2021:03:04 23:30")]
    [InlineData("2021:03:04 23:30+02:00")]
    public void GetDate_WhenMatroskaOrLessPreciseDate_Parses(string value)
    {
        ExifToolJson json = new() { MatroskaDateTimeOriginal = value };

        json.GetDate().Should().NotBeNull();
        json.GetDate()!.Value.Date.Should().Be(new DateTime(2021, 3, 4));
    }

    [Fact]
    public void GetDateString_PrioritizesMatroskaOverRIFF()
    {
        ExifToolJson json = new()
        {
            MatroskaDateTimeOriginal = "2024:01:21 18:00:00",
            RIFFDateTimeOriginal = "2024:01:22 18:00:00",
        };

        json.GetDateString().Should().Be("2024:01:21 18:00:00");
        json.GetDate().Should().Be(new DateTime(2024, 1, 21, 18, 0, 0));
    }

    [Fact]
    public void GetDateString_PrioritizesRiffOverXmpAndIptcOriginalDates()
    {
        ExifToolJson json = new()
        {
            RIFFDateTimeOriginal = "2024:01:21 18:00:00",
            XMPDateTimeOriginal = "2024:01:22 18:00:00",
            XMPDateCreated = "2024:01:23 18:00:00",
            CompositeDateTimeCreated = "2024:01:24 18:00:00",
        };

        json.GetDateString().Should().Be("2024:01:21 18:00:00");
    }

    [Fact]
    public void GetDateString_WhenOnlyADayIsRecorded_ReturnsMidnight()
    {
        ExifToolJson xmp = new() { XMPDateCreated = "1965:07:04" };
        ExifToolJson iptc = new() { IPTCDateCreated = "1965:07:04" };

        xmp.GetDateString().Should().Be("1965:07:04 00:00:00");
        xmp.GetDate().Should().Be(new DateTime(1965, 7, 4));
        iptc.GetDateString().Should().Be("1965:07:04 00:00:00");
        iptc.IsDateSet().Should().BeTrue();
    }

    [Fact]
    public void GetDateString_WhenALaterTagRecordsATime_PrefersItOverADay()
    {
        ExifToolJson json = new()
        {
            XMPCreateDate = "2020:01:02",
            QuickTimeCreateDate = "2020:01:02 03:04:05",
        };

        json.GetDateString().Should().Be("2020:01:02 03:04:05");
    }

    [Theory]
    [InlineData("2020:01:02 03:04:05+02:00", true)]
    [InlineData("2020:01:02 03:04-11:30", true)]
    [InlineData("2020:01:02 03:04:05.25Z", true)]
    [InlineData("2020:01:02 03:04:05", false)]
    [InlineData("2020:01:02 03:04", false)]
    [InlineData("2020:01:02 03:04:05.123456", false)]
    [InlineData("", false)]
    public void HasOffset_ReturnsWhetherTheDateRecordsOne(string value, bool expected) =>
        ExifToolJson.HasOffset(value).Should().Be(expected);

    [Fact]
    public void GetDateString_WhenFirstDateIsZero_ReturnsNextDateThatParses()
    {
        ExifToolJson json = new()
        {
            EXIFDateTimeOriginal = "0000:00:00 00:00:00",
            XMPCreateDate = "2020:01:02 03:04:05+02:00",
        };

        json.GetDateString().Should().Be("2020:01:02 03:04:05+02:00");
    }

    [Fact]
    public void GetDate_WhenFirstDateIsZero_UsesNextDateThatParses()
    {
        ExifToolJson json = new()
        {
            EXIFDateTimeOriginal = "0000:00:00 00:00:00",
            XMPCreateDate = "2020:01:02 03:04:05+02:00",
        };

        json.GetDate().Should().Be(new DateTime(2020, 1, 2, 3, 4, 5));
        json.IsDateSet().Should().BeTrue();
    }

    [Fact]
    public void Deserialize_WhenMatroskaDateOnly_ReadsDate()
    {
        ExifToolJson result = Deserialize(
            """{"Matroska:DateTimeOriginal":"2021:03:04 05:06:07"}"""
        );

        result.GetDate().Should().Be(new DateTime(2021, 3, 4, 5, 6, 7));
    }

    // -- IsDngVersionNewer ----------------------------------------------------

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void IsDngVersionNewer_WhenNullOrEmpty_ReturnsFalse(string? version)
    {
        // Act
        bool result = ExifToolJson.IsDngVersionNewer(version);

        // Assert
        result.Should().BeFalse();
    }

    [Theory]
    [InlineData("0.9.0.0")]
    [InlineData("1.0.0.0")]
    [InlineData("1.3.0.0")]
    [InlineData("1.4.0.0")]
    [InlineData("1.4")]
    public void IsDngVersionNewer_WhenVersionAtOrBelow1_4_ReturnsFalse(string version)
    {
        // Act
        bool result = ExifToolJson.IsDngVersionNewer(version);

        // Assert
        result.Should().BeFalse();
    }

    [Theory]
    [InlineData("1.5.0.0")]
    [InlineData("1.6.0.0")]
    [InlineData("2.0.0.0")]
    [InlineData("1.5")]
    [InlineData("2.0")]
    public void IsDngVersionNewer_WhenVersionAbove1_4_ReturnsTrue(string version)
    {
        // Act
        bool result = ExifToolJson.IsDngVersionNewer(version);

        // Assert
        result.Should().BeTrue();
    }

    [Theory]
    [InlineData("notaversion")]
    [InlineData("1")]
    [InlineData("abc.def")]
    [InlineData(".")]
    [InlineData("1.")]
    public void IsDngVersionNewer_WhenMalformed_ReturnsFalse(string version)
    {
        // Act
        bool result = ExifToolJson.IsDngVersionNewer(version);

        // Assert
        result.Should().BeFalse();
    }

    // -- Validate verdict parsing ---------------------------------------------
    // The sample strings below are verbatim from a sweep of a real collection.
    // Roughly three quarters of healthy files carry warnings, so only the error count is acted on.

    [Theory]
    [InlineData("OK", 0, 0)]
    [InlineData("1 Warning", 0, 1)]
    [InlineData("1 Warning (minor)", 0, 1)]
    [InlineData("2 Warnings", 0, 2)]
    [InlineData("4 Warnings (all minor)", 0, 4)]
    [InlineData("5 Warnings (1 minor)", 0, 5)]
    [InlineData("12 Warnings (9 minor)", 0, 12)]
    [InlineData("1 Error", 1, 0)]
    [InlineData("2 Errors, 3 Warnings", 2, 3)]
    [InlineData("1 Error, 11 Warnings (3 minor)", 1, 11)]
    public void ParseValidate_KnownVerdicts_ReturnsCounts(
        string validate,
        int expectedErrors,
        int expectedWarnings
    )
    {
        // Act
        (int errors, int warnings) = ExifToolJson.ParseValidate(validate);

        // Assert
        errors.Should().Be(expectedErrors);
        warnings.Should().Be(expectedWarnings);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("something unexpected")]
    public void ParseValidate_AbsentOrUnrecognized_ReturnsZeroCounts(string? validate)
    {
        // An unreadable verdict must not count as an error.
        // An exiftool output change would otherwise start failing every file in the collection.
        (int errors, int warnings) = ExifToolJson.ParseValidate(validate);

        errors.Should().Be(0);
        warnings.Should().Be(0);
    }

    [Fact]
    public void GetDateString_CameraDateWithDaylightSavingFlag_DropsTheFlag()
    {
        ExifToolJson metadata = new() { H264DateTimeOriginal = "2024:08:07 10:11:12+02:00 DST" };

        metadata.GetDateString().Should().Be("2024:08:07 10:11:12+02:00");
    }

    [Theory]
    [InlineData("Canon", "Canon")]
    [InlineData("Unknown (0x313)", null)]
    public void CameraMake_ForEachH264Make_LeavesOutAnUnknownCode(string make, string? expected) =>
        new ExifToolJson { H264Make = make }
            .CameraMake.Should()
            .Be(expected);
}
