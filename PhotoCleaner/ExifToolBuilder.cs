using CliWrap;
using CliWrap.Builders;

namespace PhotoCleaner;

// https://exiftool.org/exiftool_pod.html

internal static class ExifTool
{
    internal sealed class Options(ArgumentsBuilder argumentsBuilder)
    {
        public Options GroupNames() => Add("-groupNames");

        public Options Json() => Add("-json");

        public Options Duplicates() => Add("-duplicates");

        public Options ValuesOnly() => Add("-s3");

        public Options Tag(string tag) => Add($"-{tag}");

        public Options Validate() => Add("-validate");

        public Options All() => Add("-all");

        public Options ImageDataHash() => Add("-ImageDataHash");

        public Options Api(string option) => Add("-api").Add(option);

        public Options OverwriteOriginal() => Add("-overwrite_original");

        // Reads the file beside the written one that has its name with this extension.
        // ExifTool takes a percent sign in the name here as a format code and has no escape for it.
        public Options TagsFromSibling(string extension) =>
            Add("-TagsFromFile").Add($"%d%f{extension}");

        public Options CopyAllTags() => Add("-all:all");

        // An empty value clears the tag.
        public Options SetTag(string tag, string value) => Add($"-{tag}={value}");

        public Options AddTagValue(string tag, string value) => Add($"-{tag}+={value}");

        public Options RemoveTagValue(string tag, string value) => Add($"-{tag}-={value}");

        // Always escaped and never skipped, since a split or dropped value shifts the arguments after it.
        private Options Add(string option)
        {
            _ = argumentsBuilder.Add(option, true);
            return this;
        }
    }

    internal interface IOptions
    {
        ITargetFile Options(Action<Options> options);
    }

    internal interface ITargetFile
    {
        IBuilder TargetFile(string path);
    }

    internal interface IBuilder
    {
        Command Build();
    }

    internal sealed class Builder(string targetFilePath)
        : Command(targetFilePath),
            IOptions,
            ITargetFile,
            IBuilder
    {
        private readonly ArgumentsBuilder _argumentsBuilder = new();

        public Command Build() => WithArguments(_argumentsBuilder.Build());

        public ITargetFile Options(Action<Options> options)
        {
            options(new(_argumentsBuilder));
            return this;
        }

        public IBuilder TargetFile(string path)
        {
            _ = _argumentsBuilder.Add(path, true);
            return this;
        }

        public static IOptions Create(string targetFilePath) => new Builder(targetFilePath);

        public static Command Version(string targetFilePath) =>
            new Builder(targetFilePath).WithArguments(args => args.Add("-ver").Build());
    }
}
