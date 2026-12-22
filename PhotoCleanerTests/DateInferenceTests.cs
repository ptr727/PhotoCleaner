namespace PhotoCleanerTests;

public sealed class DateInferenceTests
{
    [Theory]
    [InlineData("Foo_2021_05_02_200152957_iOS-1747.jpg", "2021:05:02 20:01:52")]
    [InlineData("Foo_2021_05_02_iOS-1747.jpg", "2021:05:02 00:00:00")]
    [InlineData("Foo_2021-05-02_200152957_iOS-1747.jpg", "2021:05:02 20:01:52")]
    [InlineData("Foo_2021-05-02_iOS-1747.jpg", "2021:05:02 00:00:00")]
    [InlineData("20210502_200152957_iOS-1747.jpg", "2021:05:02 20:01:52")]
    [InlineData("20030219_123456.jpg", "2003:02:19 12:34:56")]
    [InlineData("20090709_081500.mov", "2009:07:09 08:15:00")]
    [InlineData("20090709.mov", "2009:07:09 00:00:00")]
    [InlineData("20090709_0815.mov", "2009:07:09 00:00:00")] // 4 digits - no time parsing
    [InlineData("EX_20030219_3378.jpg", "2003:02:19 00:00:00")]
    [InlineData("PV_20090709_0081.mp4", "2009:07:09 00:00:00")]
    [InlineData("PHOTO-2024-06-22-07-56-41.jpg", "2024:06:22 07:56:41")]
    [InlineData("WhatsApp Image 2024-06-30.jpg", "2024:06:30 00:00:00")]
    [InlineData("EV 2014 07 03_0003.tif", "2014:07:03 00:00:00")]
    [InlineData("IMG_20240101_123456.jpg", "2024:01:01 12:34:56")]
    [InlineData("VID-20231225-WA0001.mp4", "2023:12:25 00:00:00")]
    [InlineData("Screenshot_2024-03-15-10-30-45.png", "2024:03:15 10:30:45")]
    [InlineData("2024_01_15_photo.jpg", "2024:01:15 00:00:00")]
    [InlineData("Screenshot 2023-12-25 at 10.30.15 AM.png", "2023:12:25 10:30:15")]
    [InlineData("WhatsApp Image 2018-09-22 at 7.48.17 PM-253.jpg", "2018:09:22 19:48:17")]
    [InlineData("WhatsApp Image 2024-06-30 at 12.00.00 AM.jpg", "2024:06:30 00:00:00")]
    [InlineData("WhatsApp Image 2024-06-30 at 12.30.00 PM.jpg", "2024:06:30 12:30:00")]
    [InlineData("IMG_2023-01-01_New_Year.jpg", "2023:01:01 00:00:00")]
    [InlineData("Video_2022-06-15_12-30-45_HD.mp4", "2022:06:15 12:30:45")]
    [InlineData("Screenshot_20210502-200152.png", "2021:05:02 20:01:52")]
    [InlineData("20210502200152.jpg", "2021:05:02 20:01:52")]
    [InlineData("2021-05-02 20.01.52.jpg", "2021:05:02 20:01:52")]
    [InlineData("2021_05_02_20_01_52.jpg", "2021:05:02 20:01:52")]
    [InlineData("Screenshot 2023-12-25 at 22.30.15.png", "2023:12:25 22:30:15")]
    [InlineData("WhatsApp Image 2024-06-30 at 13.30.00 PM.jpg", "2024:06:30 00:00:00")] // No hour 13 PM
    [InlineData("20210502_246060.jpg", "2021:05:02 00:00:00")] // Impossible time keeps the date
    [InlineData("55359129300_20150704_120000.jpg", "2015:07:04 12:00:00")] // An ID number comes first
    [InlineData("12345678_20150704.jpg", "2015:07:04 00:00:00")] // 1234-56-78 is no date
    [InlineData("17760704_20150704.jpg", "2015:07:04 00:00:00")] // The first date is implausible
    [InlineData("20151340_2015-07-04.jpg", "2015:07:04 00:00:00")]
    [InlineData("Screenshot 2023-12-25 223015.png", "2023:12:25 22:30:15")]
    [InlineData("signal-2021-05-02-200152.jpg", "2021:05:02 20:01:52")]
    [InlineData("20210502 200152.jpg", "2021:05:02 20:01:52")]
    [InlineData("Screen Shot 2019-04-12 at 2.32.11 p.m..png", "2019:04:12 14:32:11")]
    [InlineData("Screen Shot 2019-04-12 at 12.32.11 a.m..png", "2019:04:12 00:32:11")]
    [InlineData("WhatsApp Image 2021-05-02 at 2.32.11 p. m..jpeg", "2021:05:02 14:32:11")]
    [InlineData("WhatsApp Image 2021-05-02 at 12.32.11 a. m..jpeg", "2021:05:02 00:32:11")]
    [InlineData("Screenshot 2024-02-03 at 2.32.11\u202FPM.png", "2024:02:03 14:32:11")]
    [InlineData("2019-04-12 02.32.11 PM.jpg", "2019:04:12 14:32:11")]
    [InlineData("20190412 02.32.11 pm.jpg", "2019:04:12 14:32:11")]
    [InlineData("2019-04-12 14.32.11 Amsterdam.jpg", "2019:04:12 14:32:11")] // Not an AM marker
    [InlineData("WP_20131026_12_30_45_Pro.jpg", "2013:10:26 12:30:45")]
    [InlineData("201507041234.jpg", "2015:07:04 12:34:00")]
    [InlineData("201507049999.jpg", "2015:07:04 00:00:00")]
    [InlineData("2015-07-04_20160126.jpg", "2015:07:04 00:00:00")] // The first date wins in either form
    [InlineData("20150704_2016-01-26.jpg", "2015:07:04 00:00:00")]
    [InlineData("20150704_20160805.jpg", "2015:07:04 00:00:00")] // A second date is not a time
    [InlineData("Backup_2021-03-20_evening.jpg", "2021:03:20 00:00:00")]
    [InlineData("20240229_120000.jpg", "2024:02:29 12:00:00")] // leap year
    [InlineData("20230228_120000.jpg", "2023:02:28 12:00:00")]
    [InlineData("20201231_235959.jpg", "2020:12:31 23:59:59")]
    [InlineData("20220101_000000.jpg", "2022:01:01 00:00:00")]
    public void ExtractDateFromFilename_ValidDateFormats_ReturnsCorrectDate(
        string filename,
        string expectedDateString
    )
    {
        // Act
        DateTime? result = PhotoCleaner.DateFromPath.ExtractDateFromFilename(filename);

        // Assert
        result.Should().NotBeNull();
        string actualDateString = result.Value.ToString(
            "yyyy:MM:dd HH:mm:ss",
            CultureInfo.InvariantCulture
        );
        actualDateString.Should().Be(expectedDateString);
    }

    [Theory]
    [InlineData("random_file.jpg")]
    [InlineData("no_date_here.mov")]
    [InlineData("image_file.png")]
    [InlineData("invalid_20301301_120000.jpg")] // Invalid month 13
    [InlineData("bad_format_2023-13-01.jpg")] // Invalid month
    [InlineData("PHOTO-2024-02-30.jpg")] // February 30th
    [InlineData("IMG-2023-13-01.jpg")] // Month 13
    [InlineData("VID-2022-06-32.jpg")] // Day 32
    [InlineData("20240230_120000.jpg")] // February 30th compact
    [InlineData("20150704123_n.jpg")] // Part of a longer number
    [InlineData("99920150704.jpg")]
    [InlineData("120210-05-02.jpg")]
    [InlineData("2021-05_02.jpg")] // Mixed separators
    public void ExtractDateFromFilename_InvalidOrNoDate_ReturnsNull(string filename)
    {
        // Act
        DateTime? result = PhotoCleaner.DateFromPath.ExtractDateFromFilename(filename);

        // Assert
        result.Should().BeNull();
    }

    [Theory]
    [InlineData("20991231_120000.jpg", "2099:12:31 12:00:00")] // Future date - extracted but fails validation
    [InlineData("18991231_120000.jpg", "1899:12:31 12:00:00")] // Too old - extracted but fails validation
    public void ExtractDateFromFilename_OutOfRangeDate_StillReturnsDate(
        string filename,
        string expectedDateString
    )
    {
        // Act
        DateTime? result = PhotoCleaner.DateFromPath.ExtractDateFromFilename(filename);

        // Assert
        result.Should().NotBeNull();
        string actualDateString = result.Value.ToString(
            "yyyy:MM:dd HH:mm:ss",
            CultureInfo.InvariantCulture
        );
        actualDateString.Should().Be(expectedDateString);
    }

    [Theory]
    [InlineData("photos/2021/05/02/vacation.jpg", "2021:05:02 00:00:00")]
    [InlineData("photos/2021/2021-05-02/vacation.jpg", "2021:05:02 00:00:00")]
    [InlineData("photos/2021/20210502/vacation.jpg", "2021:05:02 00:00:00")]
    [InlineData("photos/2021/2021_05_02/vacation.jpg", "2021:05:02 00:00:00")]
    [InlineData("photos/Lumia/2015-11-18/image.jpg", "2015:11:18 00:00:00")]
    [InlineData("archive/MP Navigator EX/2014_07_14/scan.tif", "2014:07:14 00:00:00")]
    [InlineData("backup/photos/2020/file.jpg", "2020:01:01 00:00:00")] // Year-only fallback
    [InlineData("Photos/2024/01/15/image.jpg", "2024:01:15 00:00:00")]
    [InlineData("backup/2023/01/photos/file.jpg", "2023:01:01 00:00:00")] // Year-only fallback
    [InlineData("media/2022/vacation.mp4", "2022:01:01 00:00:00")] // Year-only fallback
    [InlineData(
        "Volumes/External/Photos/2023/Christmas/2023-12-25/dinner.jpg",
        "2023:12:25 00:00:00"
    )]
    [InlineData("Users/Photos/Vacation/2022/2022-07-15/beach.png", "2022:07:15 00:00:00")]
    [InlineData(
        "storage/emulated/0/DCIM/Camera/2021/2021-01-01/new_year.mp4",
        "2021:01:01 00:00:00"
    )]
    public void ExtractDateFromPath_ValidPathFormats_ReturnsCorrectDate(
        string fullPath,
        string expectedDateString
    )
    {
        // Act
        DateTime? result = PhotoCleaner.DateFromPath.ExtractDateFromPath(fullPath);

        // Assert
        result.Should().NotBeNull();
        string actualDateString = result.Value.ToString(
            "yyyy:MM:dd HH:mm:ss",
            CultureInfo.InvariantCulture
        );
        actualDateString.Should().Be(expectedDateString);
    }

    [Theory]
    [InlineData("/import/2026-01-26/2015/2015-07-04/a.jpg", "2015:07:04 00:00:00")]
    [InlineData("/import/20260126/2015/07/04/a.jpg", "2015:07:04 00:00:00")]
    [InlineData("/import/2026-01-26/trip/a.jpg", "2026:01:26 00:00:00")]
    [InlineData("/import/2020-01-01/2015-07-04/a.jpg", "2015:07:04 00:00:00")] // Adjacent directories
    [InlineData("/import/2015-07-04/2015-13-01/a.jpg", "2015:07:04 00:00:00")] // The nearest is no date
    [InlineData("/import/2015-07-04/2099-01-01/a.jpg", "2015:07:04 00:00:00")] // The nearest is in the future
    [InlineData("/import/2020/2015/a.jpg", "2015:01:01 00:00:00")]
    [InlineData("/import/2015/9999/a.jpg", "2015:01:01 00:00:00")]
    [InlineData("/import/2015-07-04/2020/a.jpg", "2015:07:04 00:00:00")] // A full date beats a year
    public void ExtractDateFromPath_SeveralDates_ReturnsTheNearestPlausibleDate(
        string fullPath,
        string expectedDateString
    )
    {
        DateTime? result = PhotoCleaner.DateFromPath.ExtractDateFromPath(fullPath);

        result.Should().NotBeNull();
        result
            .Value.ToString("yyyy:MM:dd HH:mm:ss", CultureInfo.InvariantCulture)
            .Should()
            .Be(expectedDateString);
    }

    [Theory]
    [InlineData("random/path/file.jpg")]
    [InlineData("no/date/in/path.mov")]
    [InlineData("photos/not_a_date/image.png")]
    public void ExtractDateFromPath_InvalidOrNoDate_ReturnsNull(string fullPath)
    {
        // Act
        DateTime? result = PhotoCleaner.DateFromPath.ExtractDateFromPath(fullPath);

        // Assert
        result.Should().BeNull();
    }

    [Theory]
    [InlineData(2024, true)]
    [InlineData(2000, true)]
    [InlineData(1950, true)]
    [InlineData(1900, true)]
    [InlineData(1899, false)] // Too old
    [InlineData(2099, false)] // Future date
    public void IsDateValid_WithVariousDates_ReturnsExpectedResult(int year, bool expectedValid)
    {
        // Arrange
        DateTime testDate = new(year, 6, 15, 12, 30, 45);

        // Act
        bool result = PhotoCleaner.DateFromPath.IsDateValid(testDate);

        // Assert
        result.Should().Be(expectedValid);
    }

    [Fact]
    public void IsDateValid_NullDate_ReturnsFalse()
    {
        // Act
        bool result = PhotoCleaner.DateFromPath.IsDateValid(null);

        // Assert
        result.Should().BeFalse();
    }

    [Fact]
    public void IsDateValid_CurrentYear_ReturnsTrue()
    {
        // Arrange
        DateTime currentDate = DateTime.Now;

        // Act
        bool result = PhotoCleaner.DateFromPath.IsDateValid(currentDate);

        // Assert
        result.Should().BeTrue();
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(3, false)]
    public void IsDateValid_DaysAhead_RejectsAFutureDate(int days, bool expected) =>
        PhotoCleaner.DateFromPath.IsDateValid(DateTime.UtcNow.AddDays(days)).Should().Be(expected);

    [Fact]
    public void IsDateValid_FutureYear_ReturnsFalse()
    {
        // Arrange
        DateTime futureDate = new(DateTime.Now.Year + 2, 1, 1);

        // Act
        bool result = PhotoCleaner.DateFromPath.IsDateValid(futureDate);

        // Assert
        result.Should().BeFalse();
    }

    [Theory]
    [InlineData("photos/vacation/IMG_20210502_200152.jpg", "2021:05:02 20:01:52")] // Filename wins
    [InlineData("photos/2020/2020-12-25/random_file.jpg", "2020:12:25 00:00:00")] // Path fallback
    [InlineData("photos/2023/2023-01-01/IMG_20240315_143000.jpg", "2024:03:15 14:30:00")] // Filename overrides path
    public void InferCreatedDate_DateFound_ReturnsExpectedDate(string fullPath, string expectedDate)
    {
        // Act
        string createdDate = string.Empty;
        bool result = PhotoCleaner.DateFromPath.InferCreatedDate(fullPath, ref createdDate);

        // Assert
        result.Should().BeTrue();
        createdDate.Should().Be(expectedDate);
    }

    [Theory]
    [InlineData("a/20210502_200152957_iOS.jpg", "2021:05:02 20:01:52+00:00")]
    [InlineData("a/20210502_200152957_iOS-1747.jpg", "2021:05:02 20:01:52+00:00")]
    [InlineData("a/20210502_200152957_ios.mp4", "2021:05:02 20:01:52+00:00")]
    [InlineData("a/Foo_2021-05-02_200152957_iOS.jpg", "2021:05:02 20:01:52+00:00")]
    [InlineData("a/20210502_200152957.jpg", "2021:05:02 20:01:52")]
    [InlineData("a/20210502_200152957_iOSphere.jpg", "2021:05:02 20:01:52")]
    [InlineData("a/20210502_iOS.jpg", "2021:05:02 00:00:00")] // No time to read as UTC
    [InlineData("a/20210502_996060957_iOS.jpg", "2021:05:02 00:00:00")]
    [InlineData("photos/2021/05/02/iOS.jpg", "2021:05:02 00:00:00")]
    public void InferCreatedDate_OnlyAnIosTimeCarriesTheUtcOffset(string path, string expected)
    {
        string createdDate = string.Empty;

        PhotoCleaner.DateFromPath.InferCreatedDate(path, ref createdDate).Should().BeTrue();

        createdDate.Should().Be(expected);
    }

    [Theory]
    [InlineData("random/path/no_date.jpg")]
    [InlineData("photos/unknown/IMG_12345.jpg")]
    [InlineData("random/path/no_date_file.mov")]
    [InlineData("temp/processing/temp_file.jpg")]
    public void InferCreatedDate_NoDateAvailable_ReturnsFalse(string fullPath)
    {
        // Act
        string createdDate = string.Empty;
        bool result = PhotoCleaner.DateFromPath.InferCreatedDate(fullPath, ref createdDate);

        // Assert
        result.Should().BeFalse();
        createdDate.Should().BeEmpty();
    }
}
