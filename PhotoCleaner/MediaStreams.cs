using System.Text.Json.Serialization;

namespace PhotoCleaner;

internal sealed class MediaStream
{
    [JsonPropertyName("codec_type")]
    public string? CodecType { get; set; }

    [JsonPropertyName("codec_name")]
    public string? CodecName { get; set; }

    [JsonPropertyName("disposition")]
    public MediaDisposition? Disposition { get; set; }
}

internal sealed class MediaDisposition
{
    [JsonPropertyName("attached_pic")]
    public int AttachedPicture { get; set; }
}

internal sealed class FfProbeStreams
{
    [JsonPropertyName("streams")]
    public IReadOnlyList<MediaStream>? Streams { get; set; }
}

[JsonSerializable(typeof(FfProbeStreams))]
internal sealed partial class FfProbeJsonContext : JsonSerializerContext;

internal sealed record StreamCounts(int Video, int Audio, int Subtitle)
{
    internal static StreamCounts Of(IReadOnlyCollection<MediaStream> streams) =>
        new(
            streams.Count(stream => stream.CodecType == MediaStreams.Video),
            streams.Count(stream => stream.CodecType == MediaStreams.Audio),
            streams.Count(stream => stream.CodecType == MediaStreams.Subtitle)
        );

    internal bool HasFewerThan(StreamCounts other) =>
        Video < other.Video || Audio < other.Audio || Subtitle < other.Subtitle;
}

internal static class MediaStreams
{
    internal const string Video = "video";
    internal const string Audio = "audio";
    internal const string Subtitle = "subtitle";
    private const string Attachment = "attachment";

    // The mjpeg and png codecs are here for cover art.
    private static readonly FrozenSet<string> s_mp4VideoCodecs = new[]
    {
        "h264",
        "hevc",
        "av1",
        "vp9",
        "mpeg4",
        "mpeg2video",
        "mjpeg",
        "png",
    }.ToFrozenSet(StringComparer.Ordinal);

    // PCM is left out, since a later pass would encode it again as AAC.
    private static readonly FrozenSet<string> s_mp4AudioCodecs = new[]
    {
        "aac",
        "ac3",
        "eac3",
        "mp3",
        "mp2",
        "alac",
        "dts",
        "flac",
        "opus",
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string> s_mp4SubtitleCodecs = new[]
    {
        "mov_text",
    }.ToFrozenSet(StringComparer.Ordinal);

    internal static bool FitsMp4(IEnumerable<MediaStream> streams) => streams.All(FitsMp4);

    // Neither MP4 nor MKV takes a data stream, so it has no say in the container.
    internal static bool IsLeftOut(MediaStream stream) =>
        stream.CodecType is not (Video or Audio or Subtitle or Attachment);

    // A re-encode would make a second video of a cover picture, so it takes none.
    internal static bool IsLeftOutOfReencode(MediaStream stream) =>
        IsLeftOut(stream) || stream.Disposition?.AttachedPicture == 1;

    internal static bool IsPcm(MediaStream stream) =>
        stream.CodecName?.StartsWith("pcm", StringComparison.Ordinal) == true;

    internal static bool FitsMp4(MediaStream stream) =>
        stream.CodecType switch
        {
            Video => s_mp4VideoCodecs.Contains(stream.CodecName ?? string.Empty),
            Audio => s_mp4AudioCodecs.Contains(stream.CodecName ?? string.Empty),
            Subtitle => s_mp4SubtitleCodecs.Contains(stream.CodecName ?? string.Empty),
            _ => IsLeftOut(stream),
        };
}
