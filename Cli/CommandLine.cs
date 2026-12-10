using Inspector.Engine;

namespace Inspector.Cli;

internal sealed record CommandLine(
    bool Inventory, bool Sha256, GgufPair? Pair, string? Output, IReadOnlyList<string> Inputs)
{
    public const string Help = """
        Usage:
          ai-model-inspector-cli inspect [--format json] [--output FILE] [--sha256] [--] INPUT...
          ai-model-inspector-cli inventory [--output FILE] [--] INPUT...

        INPUT is a model file or folder. Reports are written as JSON to stdout by default.
        --output, -o FILE   Write to a new file at the specified path.
        --sha256            Fingerprint each single-file GGUF or ONNX model.
        --model PATH --projector PATH
                            Pair a GGUF model and projector using their selection-relative paths.
        --                  Treat subsequent arguments as literal input paths.
        """;

    public static CommandLine Parse(string[] args)
    {
        var inventory = args[0] == "inventory";
        var inputs = new List<string>();
        string? output = null;
        string? model = null;
        string? projector = null;
        var sha256 = false;
        var literal = false;
        var firstInput = args[0] is "inspect" or "inventory" ? 1 : 0;

        for (var index = firstInput; index < args.Length; index++)
        {
            var arg = args[index];
            if (literal || !arg.StartsWith('-'))
            {
                inputs.Add(arg);
                continue;
            }

            switch (arg)
            {
                case "--":
                    literal = true;
                    break;
                case "--format":
                    if (!ReadValue().Equals("json", StringComparison.OrdinalIgnoreCase))
                        throw new ArgumentException("The supported output format is JSON.");
                    break;
                case "--output":
                case "-o":
                    output = ReadValue();
                    break;
                case "--sha256":
                    sha256 = true;
                    break;
                case "--model":
                    model = ReadValue().Replace('\\', '/');
                    break;
                case "--projector":
                    projector = ReadValue().Replace('\\', '/');
                    break;
                default:
                    throw new ArgumentException($"Unknown option: {arg}");
            }

            string ReadValue()
            {
                if (++index >= args.Length || string.IsNullOrWhiteSpace(args[index]) ||
                    args[index].StartsWith('-'))
                    throw new ArgumentException($"{arg} requires a value.");
                return args[index];
            }
        }

        if (inputs.Count == 0)
            throw new ArgumentException("Specify at least one model file or folder.");
        if ((model is null) != (projector is null))
            throw new ArgumentException("--model and --projector must be supplied together.");
        if (inventory && (sha256 || model is not null))
            throw new ArgumentException("--sha256 and explicit GGUF pairing are available with inspect.");

        return new CommandLine(inventory, sha256,
            model is not null && projector is not null ? new GgufPair(model, projector) : null,
            output, inputs);
    }
}
