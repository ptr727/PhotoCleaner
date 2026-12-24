using CliWrap;
using CliWrap.Builders;

namespace PhotoCleaner;

// https://mkvtoolnix.download/doc/mkvpropedit.html

internal static class MkvPropEdit
{
    internal sealed class InputOptions(ArgumentsBuilder argumentsBuilder)
    {
        public InputOptions InputFile(string option) => Add(option);

        // Replaces the global tags of the file with those in the XML file.
        public InputOptions GlobalTags(string option) => Add("--tags").Add($"global:{option}");

        // Always escaped and never skipped, since a split or dropped value shifts the arguments after it.
        private InputOptions Add(string option)
        {
            _ = argumentsBuilder.Add(option, true);
            return this;
        }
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
            IInputOptions,
            IBuilder
    {
        private readonly ArgumentsBuilder _argumentsBuilder = new();

        public Command Build() => WithArguments(_argumentsBuilder.Build());

        public IBuilder InputOptions(Action<InputOptions> inputOptions)
        {
            inputOptions(new(_argumentsBuilder));
            return this;
        }

        public static IInputOptions Create(string targetFilePath) => new Builder(targetFilePath);
    }
}
