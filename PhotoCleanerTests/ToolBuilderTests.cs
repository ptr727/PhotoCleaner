using System.Text;
using CliWrap;
using PhotoCleaner;

namespace PhotoCleanerTests;

public sealed class ToolBuilderTests
{
    private const string SpacedPath = "/media/summer trip/clip one.mov";
    private const string QuotedPath = "/media/the \"best\" clip.mov";
    private const string TempPath = "/media/summer trip/clip one.temp";

    private static string Raw(params string[] arguments) =>
        Cli.Wrap("tool").WithArguments(arguments).Arguments;

    private static string Ffmpeg(string inputFile, Action<FfMpeg.OutputOptions> outputOptions) =>
        FfMpeg
            .Builder.Create("ffmpeg")
            .GlobalOptions(global => global.NoStdIn().OverwriteOutput())
            .InputOptions(input => input.InputFile(inputFile))
            .OutputOptions(outputOptions)
            .Build()
            .Arguments;

    private static string Ffprobe(Action<FfProbe.InputOptions> inputOptions) =>
        FfProbe
            .Builder.Create("ffprobe")
            .GlobalOptions(global => global.LogLevelError())
            .InputOptions(inputOptions)
            .Build()
            .Arguments;

    private static string Exiftool(string targetFile, Action<ExifTool.Options> options) =>
        ExifTool
            .Builder.Create("exiftool")
            .Options(options)
            .TargetFile(targetFile)
            .Build(useArgumentFile: false)
            .Arguments;

    [Theory]
    [InlineData(SpacedPath)]
    [InlineData(QuotedPath)]
    public void FfMpeg_Remux_MatchesTheRawArguments(string path)
    {
        // Arrange
        string expected = Raw(
            "-nostdin",
            "-y",
            "-i",
            path,
            "-c",
            "copy",
            "-movflags",
            "+faststart",
            "-f",
            "mp4",
            TempPath
        );

        // Act
        string actual = Ffmpeg(path, output =>
            output.CodecCopy().FastStart().FormatMp4().OutputFile(TempPath)
        );

        // Assert
        actual.Should().Be(expected);
    }

    [Fact]
    public void FfMpeg_Map_MatchesTheRawArguments()
    {
        string expected = Raw("-nostdin", "-y", "-i", SpacedPath, "-map", "0:v?", TempPath);

        string actual = Ffmpeg(SpacedPath, output => output.Map("0:v?").OutputFile(TempPath));

        actual.Should().Be(expected);
    }

    [Theory]
    [InlineData(SpacedPath)]
    [InlineData(QuotedPath)]
    public void MkvMerge_Remux_MatchesTheRawArguments(string path)
    {
        string expected = Raw("--quiet", "--no-date", "--output", TempPath, "=" + path);

        string actual = MkvMerge
            .Builder.Create("mkvmerge")
            .GlobalOptions(global => global.Quiet().NoDate())
            .OutputOptions(output => output.OutputFile(TempPath))
            .InputOptions(input => input.InputFile(path))
            .Build()
            .Arguments;

        actual.Should().Be(expected);
    }

    [Theory]
    [InlineData(SpacedPath)]
    [InlineData(QuotedPath)]
    public void MkvPropEdit_AllTags_MatchesTheRawArguments(string path)
    {
        string expected = Raw(path, "--tags", "all:" + TempPath);

        string actual = MkvPropEdit
            .Builder.Create("mkvpropedit")
            .InputOptions(input => input.InputFile(path).AllTags(TempPath))
            .Build()
            .Arguments;

        actual.Should().Be(expected);
    }

    [Theory]
    [InlineData(SpacedPath)]
    [InlineData(QuotedPath)]
    public void MkvPropEdit_DeleteSegmentDate_MatchesTheRawArguments(string path)
    {
        string expected = Raw(path, "--edit", "info", "--delete", "date");

        string actual = MkvPropEdit
            .Builder.Create("mkvpropedit")
            .InputOptions(input => input.InputFile(path).DeleteSegmentDate())
            .Build()
            .Arguments;

        actual.Should().Be(expected);
    }

    [Theory]
    [InlineData(SpacedPath)]
    [InlineData(QuotedPath)]
    public void MkvExtract_Tags_MatchesTheRawArguments(string path)
    {
        string expected = Raw(path, "tags", TempPath);

        string actual = MkvExtract
            .Builder.Create("mkvextract")
            .InputOptions(input => input.InputFile(path).Tags(TempPath))
            .Build()
            .Arguments;

        actual.Should().Be(expected);
    }

    [Fact]
    public void FfMpeg_Still_MatchesTheRawArguments()
    {
        // Arrange
        string expected = Raw(
            "-nostdin",
            "-y",
            "-i",
            SpacedPath,
            "-frames:v",
            "1",
            "-c:v",
            "png",
            "-f",
            "image2",
            TempPath
        );

        // Act
        string actual = Ffmpeg(SpacedPath, output =>
            output.VideoFrames("1").CodecVideo("png").Format("image2").OutputFile(TempPath)
        );

        // Assert
        actual.Should().Be(expected);
    }

    [Fact]
    public void FfMpeg_Reencode_MatchesTheRawArguments()
    {
        // Arrange
        string expected = Raw(
            "-nostdin",
            "-y",
            "-i",
            SpacedPath,
            "-vf",
            "pad=ceil(iw/2)*2:ceil(ih/2)*2",
            "-c:v",
            "libx264",
            "-crf",
            "21",
            "-preset",
            "medium",
            "-pix_fmt",
            "yuv420p",
            "-c:a",
            "aac",
            "-b:a",
            "128k",
            "-movflags",
            "+faststart",
            "-f",
            "mp4",
            TempPath
        );

        // Act
        string actual = Ffmpeg(SpacedPath, output =>
            output
                .VideoFilter("pad=ceil(iw/2)*2:ceil(ih/2)*2")
                .CodecVideo("libx264")
                .Crf("21")
                .Preset("medium")
                .PixelFormat("yuv420p")
                .CodecAudio("aac")
                .BitrateAudio("128k")
                .FastStart()
                .FormatMp4()
                .OutputFile(TempPath)
        );

        // Assert
        actual.Should().Be(expected);
    }

    [Fact]
    public void FfMpeg_LavfiSource_MatchesTheRawArguments()
    {
        // Arrange
        string expected = Raw("-f", "lavfi", "-i", "color=red:size=100x100", SpacedPath);

        // Act
        string actual = FfMpeg
            .Builder.Create("ffmpeg")
            .GlobalOptions(_ => { })
            .InputOptions(input => input.Format("lavfi").InputFile("color=red:size=100x100"))
            .OutputOptions(output => output.OutputFile(SpacedPath))
            .Build()
            .Arguments;

        // Assert
        actual.Should().Be(expected);
    }

    [Theory]
    [InlineData(SpacedPath)]
    [InlineData(QuotedPath)]
    public void FfProbe_StreamQuery_MatchesTheRawArguments(string path)
    {
        // Arrange
        string expected = Raw(
            "-loglevel",
            "error",
            "-select_streams",
            "a:0",
            "-show_entries",
            "stream=codec_name",
            "-of",
            "default=nw=1:nk=1",
            path
        );

        // Act
        string actual = Ffprobe(input =>
            input
                .SelectStreams("a:0")
                .ShowEntries("stream=codec_name")
                .OutputFormat("default=nw=1:nk=1")
                .InputFile(path)
        );

        // Assert
        actual.Should().Be(expected);
    }

    [Fact]
    public void FfProbe_CountPackets_MatchesTheRawArguments()
    {
        // Arrange
        string expected = Raw(
            "-loglevel",
            "error",
            "-count_packets",
            "-select_streams",
            "v:0",
            "-show_entries",
            "stream=nb_read_packets:format=duration",
            "-of",
            "default=nw=1",
            SpacedPath
        );

        // Act
        string actual = Ffprobe(input =>
            input
                .CountPackets()
                .SelectStreams("v:0")
                .ShowEntries("stream=nb_read_packets:format=duration")
                .OutputFormat("default=nw=1")
                .InputFile(SpacedPath)
        );

        // Assert
        actual.Should().Be(expected);
    }

    [Theory]
    [InlineData(SpacedPath)]
    [InlineData(QuotedPath)]
    public void ExifTool_MetadataRead_MatchesTheRawArguments(string path)
    {
        // Arrange
        string expected = Raw(
            "-groupNames",
            "-json",
            "-validate",
            "-all",
            "-ImageDataHash",
            "-api",
            "ImageHashType=SHA256",
            path
        );

        // Act
        string actual = Exiftool(path, options =>
            options.GroupNames().Json().Validate().All().ImageDataHash().Api("ImageHashType=SHA256")
        );

        // Assert
        actual.Should().Be(expected);
    }

    [Fact]
    public void ExifTool_CopyTags_MatchesTheRawArguments()
    {
        // Arrange
        string expected = Raw(
            "-TagsFromFile",
            "%d%f.avi",
            "-all:all",
            "-overwrite_original",
            TempPath
        );

        // Act
        string actual = Exiftool(TempPath, options =>
            options.TagsFromSibling(".avi").CopyAllTags().OverwriteOriginal()
        );

        // Assert
        actual.Should().Be(expected);
    }

    [Fact]
    public void ExifTool_TagWrites_KeepEachValueWhole()
    {
        // Arrange
        string expected = Raw(
            "-EXIF:CreateDate=2009:07:04 10:11:12",
            "-CreateDate=",
            "-XMP:Subject-=summer \"best\" trip",
            "-XMP:Subject+=summer \"best\" trip",
            SpacedPath
        );

        // Act
        string actual = Exiftool(SpacedPath, options =>
            options
                .SetTag("EXIF:CreateDate", "2009:07:04 10:11:12")
                .SetTag("CreateDate", string.Empty)
                .RemoveTagValue("XMP:Subject", "summer \"best\" trip")
                .AddTagValue("XMP:Subject", "summer \"best\" trip")
        );

        // Assert
        actual.Should().Be(expected);
    }

    [Fact]
    public void ExifTool_CreateDateOptions_ReplacedQuickTimeDate_MatchesTheRawArguments()
    {
        // Arrange
        string expected = Raw(
            "-overwrite_original",
            "-DateTimeOriginal=",
            "-OffsetTimeOriginal=",
            "-SubSecTimeOriginal=",
            "-CreateDate=",
            "-OffsetTimeDigitized=",
            "-SubSecTimeDigitized=",
            "-DateTimeDigitized=",
            "-CreationDate=",
            "-CreationTime=",
            "-ContentCreateDate=",
            "-DateCreated=",
            "-TimeCreated=",
            "-DigitalCreationDate=",
            "-DigitalCreationTime=",
            "-QuickTime:CreateDate=2021:05:02 18:01:52",
            "-QuickTime:ModifyDate=2021:05:02 18:01:52",
            "-Keys:CreationDate=2021:05:02 20:01:52+02:00",
            "-QuickTime:TrackCreateDate=2021:05:02 18:01:52",
            "-QuickTime:MediaCreateDate=2021:05:02 18:01:52",
            SpacedPath
        );

        // Act
        string actual = Exiftool(
            SpacedPath,
            MediaUtilities.CreateDateOptions("2021:05:02 20:01:52+02:00", SpacedPath, replace: true)
        );

        // Assert
        actual.Should().Be(expected);
    }

    [Fact]
    public void ExifTool_CreateDateOptions_ZonedStillDate_MatchesTheRawArguments()
    {
        // Arrange
        string expected = Raw(
            "-overwrite_original",
            "-EXIF:CreateDate=2021:05:02 20:01:52-03:30",
            "-EXIF:DateTimeOriginal=2021:05:02 20:01:52-03:30",
            "-EXIF:OffsetTimeDigitized=-03:30",
            "-EXIF:OffsetTimeOriginal=-03:30",
            "/media/photo one.jpg"
        );

        // Act
        string actual = Exiftool(
            "/media/photo one.jpg",
            MediaUtilities.CreateDateOptions("2021:05:02 20:01:52-03:30", "/media/photo one.jpg")
        );

        // Assert
        actual.Should().Be(expected);
    }

    [Fact]
    public async Task ExifTool_ArgumentFile_HoldsOneArgumentPerLine()
    {
        // Arrange
        string path = "/media/\u5199\u771F one.jpg";
        using MemoryStream input = new();

        // Act
        Command command = ExifTool
            .Builder.Create("exiftool")
            .Options(options =>
                options
                    .OverwriteOriginal()
                    .SetTag("CreateDate", string.Empty)
                    .AddTagValue("XMP:Subject", " \u5199")
            )
            .TargetFile(path)
            .Build(useArgumentFile: true);
        await command.StandardInputPipe.CopyToAsync(input, TestContext.Current.CancellationToken);

        // Assert
        command.Arguments.Should().Be(Raw("-charset", "filename=UTF8", "-@", "-"));
        input
            .ToArray()
            .Should()
            .Equal(
                Encoding.UTF8.GetBytes(
                    $"-overwrite_original\n-CreateDate=\n-XMP:Subject+=  \u5199\n{path}\n"
                )
            );
    }

    [Theory]
    [InlineData("one\ntwo")]
    [InlineData("one\rtwo")]
    public async Task ExifTool_ArgumentFile_LineBreakKeepsOnlyItsPartOnTheCommandLine(string value)
    {
        // Arrange
        using MemoryStream input = new();

        // Act
        Command command = ExifTool
            .Builder.Create("exiftool")
            .Options(options =>
                options.OverwriteOriginal().SetTag("XMP:Title", value).SetTag("XMP:Label", "last")
            )
            .TargetFile(SpacedPath)
            .Build(useArgumentFile: true);
        await command.StandardInputPipe.CopyToAsync(input, TestContext.Current.CancellationToken);

        // Assert
        command
            .Arguments.Should()
            .Be(
                Raw(
                    "-charset",
                    "filename=UTF8",
                    "-overwrite_original",
                    $"-XMP:Title={value}",
                    "-@",
                    "-"
                )
            );
        Encoding.UTF8.GetString(input.ToArray()).Should().Be($"-XMP:Label=last\n{SpacedPath}\n");
    }

    [Fact]
    public void ExifTool_Version_AsksForTheVersion()
    {
        // Act
        Command command = ExifTool.Builder.Version("exiftool");

        // Assert
        command.Arguments.Should().Be(Raw("-ver"));
    }
}
