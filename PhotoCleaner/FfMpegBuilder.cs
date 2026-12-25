using CliWrap;
using CliWrap.Builders;

namespace PhotoCleaner;

// https://github.com/FFmpeg/FFmpeg/blob/master/doc/fftools-common-opts.texi
// https://github.com/FFmpeg/FFmpeg/blob/master/doc/formats.texi
// https://github.com/FFmpeg/FFmpeg/blob/master/doc/ffmpeg.texi

internal static class FfMpeg
{
    internal sealed class GlobalOptions(ArgumentsBuilder argumentsBuilder)
    {
        public GlobalOptions NoStdIn() => Add("-nostdin");

        public GlobalOptions OverwriteOutput() => Add("-y");

        // Always escaped and never skipped, since a split or dropped value shifts the arguments after it.
        private GlobalOptions Add(string option)
        {
            _ = argumentsBuilder.Add(option, true);
            return this;
        }
    }

    internal sealed class InputOptions(ArgumentsBuilder argumentsBuilder)
    {
        public InputOptions Format(string option) => Add("-f").Add(option);

        public InputOptions InputFile(string option) => Add("-i").Add(option);

        private InputOptions Add(string option)
        {
            _ = argumentsBuilder.Add(option, true);
            return this;
        }
    }

    internal sealed class OutputOptions(ArgumentsBuilder argumentsBuilder)
    {
        public OutputOptions Map(string option) => Add("-map").Add(option);

        public OutputOptions Codec(string option) => Add("-c").Add(option);

        public OutputOptions CodecCopy() => Codec("copy");

        public OutputOptions CodecVideo(string option) => Add("-c:v").Add(option);

        public OutputOptions CodecAudio(string option) => Add("-c:a").Add(option);

        // The index counts the output streams of this type alone.
        public OutputOptions CodecAudio(int index, string option) =>
            Add($"-c:a:{index.ToString(CultureInfo.InvariantCulture)}").Add(option);

        public OutputOptions CodecSubtitle(string option) => Add("-c:s").Add(option);

        public OutputOptions CodecSubtitle(int index, string option) =>
            Add($"-c:s:{index.ToString(CultureInfo.InvariantCulture)}").Add(option);

        public OutputOptions Crf(string option) => Add("-crf").Add(option);

        public OutputOptions Preset(string option) => Add("-preset").Add(option);

        public OutputOptions PixelFormat(string option) => Add("-pix_fmt").Add(option);

        public OutputOptions BitrateAudio(string option) => Add("-b:a").Add(option);

        public OutputOptions BitrateAudio(int index, string option) =>
            Add($"-b:a:{index.ToString(CultureInfo.InvariantCulture)}").Add(option);

        public OutputOptions VideoFrames(string option) => Add("-frames:v").Add(option);

        public OutputOptions VideoFilter(string option) => Add("-vf").Add(option);

        public OutputOptions MovFlags(string option) => Add("-movflags").Add(option);

        public OutputOptions FastStart() => MovFlags("+faststart");

        public OutputOptions Format(string option) => Add("-f").Add(option);

        public OutputOptions FormatMp4() => Format("mp4");

        public OutputOptions OutputFile(string option) => Add(option);

        private OutputOptions Add(string option)
        {
            _ = argumentsBuilder.Add(option, true);
            return this;
        }
    }

    internal interface IGlobalOptions
    {
        IInputOptions GlobalOptions(Action<GlobalOptions> globalOptions);
    }

    internal interface IInputOptions
    {
        IOutputOptions InputOptions(Action<InputOptions> inputOptions);
    }

    internal interface IOutputOptions
    {
        IBuilder OutputOptions(Action<OutputOptions> outputOptions);
    }

    internal interface IBuilder
    {
        Command Build();
    }

    internal sealed class Builder(string targetFilePath)
        : Command(targetFilePath),
            IGlobalOptions,
            IInputOptions,
            IOutputOptions,
            IBuilder
    {
        private readonly ArgumentsBuilder _argumentsBuilder = new();

        public Command Build() => WithArguments(_argumentsBuilder.Build());

        public IInputOptions GlobalOptions(Action<GlobalOptions> globalOptions)
        {
            globalOptions(new(_argumentsBuilder));
            return this;
        }

        public IOutputOptions InputOptions(Action<InputOptions> inputOptions)
        {
            inputOptions(new(_argumentsBuilder));
            return this;
        }

        public IBuilder OutputOptions(Action<OutputOptions> outputOptions)
        {
            outputOptions(new(_argumentsBuilder));
            return this;
        }

        public static IGlobalOptions Create(string targetFilePath) => new Builder(targetFilePath);
    }
}
