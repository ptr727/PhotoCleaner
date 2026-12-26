using System.Text;
using CliWrap;

namespace PhotoCleaner;

// https://exiftool.org/exiftool_pod.html

internal static class ExifTool
{
    internal sealed class Options(List<string> arguments)
    {
        public Options GroupNames() => Add("-groupNames");

        // Names each copy of a tag that a file holds more than once, and the one a reader sees has no copy number.
        public Options GroupNamesWithCopies() => Add("-groupNames1:4");

        // Without quotes a tag that is exactly True or False comes back in lowercase.
        // ExifTool quotes the values of a list from 13.00, and an older version ignores what it does not know.
        public Options Json() => Add("-json").Api("StructFormat=JSONQ");

        public Options Duplicates() => Add("-duplicates");

        public Options Structures() => Add("-struct");

        public Options ValuesOnly() => Add("-s3");

        public Options Tag(string tag) => Add($"-{tag}");

        public Options Validate() => Add("-validate");

        public Options All() => Add("-all");

        public Options ImageDataHash() => Add("-ImageDataHash");

        public Options Api(string option) => Add("-api").Add(option);

        public Options OverwriteOriginal() => Add("-overwrite_original");

        // Lets every minor problem in the written blocks pass, and drops its warning.
        public Options IgnoreMinorErrors() => Add("-m");

        // Rewrites the XMP even when no tag in it changes.
        public Options ForceXmpWrite() => SetTag("ForceWrite", "XMP");

        // The written file goes to standard output, so nothing on disk changes.
        public Options WriteToStandardOutput() => Add("-o").Add("-");

        // Reads the file beside the written one that has its name with this extension.
        // ExifTool takes a percent sign in the name here as a format code and has no escape for it.
        public Options TagsFromSibling(string extension) =>
            Add("-TagsFromFile").Add($"%d%f{extension}");

        public Options CopyAllTags() => Add("-all:all");

        // Copies within the written file, from the values it held before this run.
        public Options CopyTag(string source, string target) => Add($"-{target}<{source}");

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

            // A line ends an argument, so a value with a line break is written with XML escapes.
            // The C escapes of an argument file would also change a dollar or at sign.
            IEnumerable<string> arguments = _arguments.Any(HasLineBreak)
                ? _arguments.Select(EscapeValue).Prepend("-ex")
                : _arguments;
            return WithArguments(["-charset", "filename=UTF8", "-@", "-"])
                .WithStandardInputPipe(
                    PipeSource.FromString(
                        string.Concat(arguments.Select(ToArgumentFileLine)),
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

        private static bool HasLineBreak(string argument) =>
            argument.AsSpan().ContainsAny('\r', '\n');

        // ExifTool undoes the escapes in tag values alone, so a file name stays as it is.
        private static string EscapeValue(string argument) =>
            argument.StartsWith('-', StringComparison.Ordinal)
                ? argument
                    .Replace("&", "&amp;", StringComparison.Ordinal)
                    .Replace("\r", "&#13;", StringComparison.Ordinal)
                    .Replace("\n", "&#10;", StringComparison.Ordinal)
                : argument;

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
