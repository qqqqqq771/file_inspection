namespace FileInspection.Cli;

public sealed class CliException(string message) : Exception(message);

public sealed class CommandSpec
{
    public required string Name { get; init; }

    public string[] ValueOptions { get; init; } = [];

    public string[] Flags { get; init; } = [];

    public bool AllowPositional { get; init; }
}

public sealed class ParsedArgs
{
    private readonly Dictionary<string, List<string>> _values;
    private readonly HashSet<string> _flags;

    internal ParsedArgs(string command, Dictionary<string, List<string>> values, HashSet<string> flags, List<string> positional)
    {
        Command = command;
        _values = values;
        _flags = flags;
        Positional = positional;
    }

    public string Command { get; }

    public IReadOnlyList<string> Positional { get; }

    public bool Has(string flag) => _flags.Contains(flag);

    public string? Get(string option) => _values.TryGetValue(option, out var list) ? list[^1] : null;

    public IReadOnlyList<string> GetAll(string option) => _values.TryGetValue(option, out var list) ? list : [];

    public int? GetInt(string option, int min)
    {
        string? text = Get(option);
        if (text is null)
        {
            return null;
        }

        if (!int.TryParse(text, out int value) || value < min)
        {
            throw new CliException($"{option} 需要不小于 {min} 的整数，实际为“{text}”");
        }

        return value;
    }
}

/// <summary>简单的命令行解析：命令 [--选项 值] [--选项=值] [--开关]，选项可重复。</summary>
public static class ArgParser
{
    private static readonly string[] GlobalValueOptions = ["--db"];
    private static readonly string[] GlobalFlags = ["--help"];

    public static ParsedArgs Parse(IReadOnlyList<string> args, IReadOnlyDictionary<string, CommandSpec> specs)
    {
        var values = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var flags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var positional = new List<string>();

        if (args.Count == 0)
        {
            return new ParsedArgs("help", values, flags, positional);
        }

        string command = args[0].ToLowerInvariant();
        if (command is "-h" or "--help" or "/?")
        {
            command = "help";
        }

        if (!specs.TryGetValue(command, out var spec))
        {
            throw new CliException($"未知命令：{args[0]}");
        }

        var valueOptions = new HashSet<string>(spec.ValueOptions.Concat(GlobalValueOptions), StringComparer.OrdinalIgnoreCase);
        var flagOptions = new HashSet<string>(spec.Flags.Concat(GlobalFlags), StringComparer.OrdinalIgnoreCase);

        for (int i = 1; i < args.Count; i++)
        {
            string arg = args[i];
            if (arg is "-h" or "/?")
            {
                arg = "--help";
            }

            if (!arg.StartsWith("--", StringComparison.Ordinal))
            {
                if (!spec.AllowPositional)
                {
                    throw new CliException($"无法识别的参数：{arg}");
                }

                positional.Add(arg);
                continue;
            }

            string name = arg;
            string? inlineValue = null;
            int equals = arg.IndexOf('=');
            if (equals > 2)
            {
                name = arg[..equals];
                inlineValue = arg[(equals + 1)..];
            }

            name = name.ToLowerInvariant();
            if (flagOptions.Contains(name))
            {
                if (inlineValue is not null)
                {
                    throw new CliException($"开关 {name} 不接受参数值");
                }

                flags.Add(name);
            }
            else if (valueOptions.Contains(name))
            {
                string value;
                if (inlineValue is not null)
                {
                    value = inlineValue;
                }
                else if (i + 1 < args.Count && !IsKnownOption(args[i + 1], valueOptions, flagOptions))
                {
                    value = args[++i];
                }
                else
                {
                    throw new CliException($"选项 {name} 缺少参数值");
                }

                if (!values.TryGetValue(name, out var list))
                {
                    list = [];
                    values[name] = list;
                }

                list.Add(value);
            }
            else
            {
                throw new CliException($"命令 {command} 不支持选项 {name}");
            }
        }

        return new ParsedArgs(command, values, flags, positional);
    }

    private static bool IsKnownOption(string arg, HashSet<string> valueOptions, HashSet<string> flagOptions)
    {
        if (!arg.StartsWith("--", StringComparison.Ordinal))
        {
            return false;
        }

        int equals = arg.IndexOf('=');
        string name = equals > 2 ? arg[..equals] : arg;
        return valueOptions.Contains(name) || flagOptions.Contains(name);
    }
}

public static class CommandSpecs
{
    private static readonly string[] FilterOptions = ["--process", "--path", "--type", "--status", "--since", "--until", "--pid"];

    public static readonly IReadOnlyDictionary<string, CommandSpec> All =
        new Dictionary<string, CommandSpec>(StringComparer.OrdinalIgnoreCase)
        {
            ["help"] = new() { Name = "help", AllowPositional = true },
            ["monitor"] = new()
            {
                Name = "monitor",
                ValueOptions = ["--include", "--exclude", "--process", "--exclude-process", "--duration"],
                Flags = ["--include-streams", "--quiet", "--no-files", "--no-registry", "--no-values"],
            },
            ["list"] = new() { Name = "list", ValueOptions = [.. FilterOptions, "--by", "--limit"], Flags = ["--summary"] },
            ["verify"] = new() { Name = "verify", ValueOptions = [.. FilterOptions, "--by", "--show"] },
            ["export"] = new() { Name = "export", ValueOptions = [.. FilterOptions, "--out", "--format"] },
            ["clear"] = new() { Name = "clear", ValueOptions = FilterOptions, Flags = ["--yes"] },
            ["ui"] = new() { Name = "ui" },
        };
}
