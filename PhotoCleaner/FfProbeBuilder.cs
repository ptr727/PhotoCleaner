using CliWrap;
using CliWrap.Builders;

namespace PhotoCleaner;

// https://github.com/FFmpeg/FFmpeg/blob/master/doc/fftools-common-opts.texi
// https://github.com/FFmpeg/FFmpeg/blob/master/doc/ffprobe.texi

internal static class FfProbe
{
    internal sealed class GlobalOptions(ArgumentsBuilder argumentsBuilder)
    {
        public GlobalOptions LogLevel(string option) => Add("-loglevel").Add(option);

        public GlobalOptions LogLevelError() => LogLevel("error");

        // Always escaped and never skipped, since a split or dropped value shifts the arguments after it.
        private GlobalOptions Add(string option)
        {
            _ = argumentsBuilder.Add(option, true);
            return this;
        }
    }

    internal sealed class InputOptions(ArgumentsBuilder argumentsBuilder)
    {
        public InputOptions CountPackets() => Add("-count_packets");

        public InputOptions SelectStreams(string option) => Add("-select_streams").Add(option);

        public InputOptions ShowEntries(string option) => Add("-show_entries").Add(option);

        public InputOptions OutputFormat(string option) => Add("-of").Add(option);

        public InputOptions InputFile(string option) => Add(option);

        private InputOptions Add(string option)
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
        IBuilder InputOptions(Action<InputOptions> inputOptions);
    }

    internal interface IBuilder
    {
        Command Build();
    }

    internal sealed class Builder(string targetFilePath)
        : Command(targetFilePath),
            IGlobalOptions,
            IInputOptions,
            IBuilder
    {
        private readonly ArgumentsBuilder _argumentsBuilder = new();

        public Command Build() => WithArguments(_argumentsBuilder.Build());

        public IInputOptions GlobalOptions(Action<GlobalOptions> globalOptions)
        {
            globalOptions(new(_argumentsBuilder));
            return this;
        }

        public IBuilder InputOptions(Action<InputOptions> inputOptions)
        {
            inputOptions(new(_argumentsBuilder));
            return this;
        }

        public static IGlobalOptions Create(string targetFilePath) => new Builder(targetFilePath);
    }
}
