using CliWrap;
using CliWrap.Builders;

namespace PhotoCleaner;

// https://mkvtoolnix.download/doc/mkvmerge.html

internal static class MkvMerge
{
    internal sealed class GlobalOptions(ArgumentsBuilder argumentsBuilder)
    {
        public GlobalOptions Quiet() => Add("--quiet");

        // Without this the segment date is the time of the remux, which reads as the date taken.
        public GlobalOptions NoDate() => Add("--no-date");

        // Always escaped and never skipped, since a split or dropped value shifts the arguments after it.
        private GlobalOptions Add(string option)
        {
            _ = argumentsBuilder.Add(option, true);
            return this;
        }
    }

    internal sealed class OutputOptions(ArgumentsBuilder argumentsBuilder)
    {
        public OutputOptions OutputFile(string option) => Add("--output").Add(option);

        private OutputOptions Add(string option)
        {
            _ = argumentsBuilder.Add(option, true);
            return this;
        }
    }

    internal sealed class InputOptions(ArgumentsBuilder argumentsBuilder)
    {
        // Without the = mkvmerge appends the numbered files that follow this one.
        public InputOptions InputFile(string option) => Add($"={option}");

        private InputOptions Add(string option)
        {
            _ = argumentsBuilder.Add(option, true);
            return this;
        }
    }

    internal interface IGlobalOptions
    {
        IOutputOptions GlobalOptions(Action<GlobalOptions> globalOptions);
    }

    internal interface IOutputOptions
    {
        IInputOptions OutputOptions(Action<OutputOptions> outputOptions);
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
            IOutputOptions,
            IInputOptions,
            IBuilder
    {
        private readonly ArgumentsBuilder _argumentsBuilder = new();

        public Command Build() => WithArguments(_argumentsBuilder.Build());

        public IOutputOptions GlobalOptions(Action<GlobalOptions> globalOptions)
        {
            globalOptions(new(_argumentsBuilder));
            return this;
        }

        public IInputOptions OutputOptions(Action<OutputOptions> outputOptions)
        {
            outputOptions(new(_argumentsBuilder));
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
