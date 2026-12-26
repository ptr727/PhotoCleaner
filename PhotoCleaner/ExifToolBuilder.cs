using System.Text;
using CliWrap;

namespace PhotoCleaner;

// https://exiftool.org/exiftool_pod.html

internal static class ExifTool
{
    internal sealed class Options(List<string> arguments)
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

        private Options Add(string option)
        {
            arguments.Add(option);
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

        Command Build(bool useArgumentFile);
    }

    internal sealed class Builder(string targetFilePath)
        : Command(targetFilePath),
            IOptions,
            ITargetFile,
            IBuilder
    {
        private readonly List<string> _arguments = [];

        // On Windows a command line reaches ExifTool in the system code page.
        // A character outside that page changes on the way, so the arguments go through standard input there.
        public Command Build() => Build(OperatingSystem.IsWindows());

        public Command Build(bool useArgumentFile)
        {
            if (!useArgumentFile)
            {
                return WithArguments(_arguments);
            }

            // An argument file has no safe way to write a line break.
            // The escape ExifTool offers for one also changes a dollar or at sign.
            // Arguments keep their order, so those up to the last line break stay on the command line.
            int onCommandLine =
                _arguments.FindLastIndex(argument => argument.AsSpan().ContainsAny('\r', '\n')) + 1;
            return WithArguments([
                    "-charset",
                    "filename=UTF8",
                    .. _arguments.Take(onCommandLine),
                    "-@",
                    "-",
                ])
                .WithStandardInputPipe(
                    PipeSource.FromString(
                        string.Concat(_arguments.Skip(onCommandLine).Select(ToArgumentFileLine)),
                        Encoding.UTF8
                    )
                );
        }

        public ITargetFile Options(Action<Options> options)
        {
            options(new(_arguments));
            return this;
        }

        public IBuilder TargetFile(string path)
        {
            _arguments.Add(path);
            return this;
        }

        public static IOptions Create(string targetFilePath) => new Builder(targetFilePath);

        public static Command Version(string targetFilePath) =>
            new Builder(targetFilePath).WithArguments(["-ver"]);

        // ExifTool drops one space after the equals sign of a line, so a value that starts with one gets another.
        private static string ToArgumentFileLine(string argument)
        {
            int value = argument.IndexOf('=', StringComparison.Ordinal) + 1;
            bool startsWithSpace =
                argument.StartsWith('-', StringComparison.Ordinal)
                && value > 0
                && value < argument.Length
                && argument[value] == ' ';
            return (startsWithSpace ? argument.Insert(value, " ") : argument) + "\n";
        }
    }
}
