using System.Globalization;

namespace FancyToolAva.Cli;

public sealed class CliUsageException(string message) : Exception(message);

/// <summary>按命令目录解析选项，统一别名，保留片段和重复输入的原始顺序。</summary>
public sealed class CliArgs
{
    private readonly Dictionary<string, List<string>> _values = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (string Name, CliOptionSpec Spec)> _options = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<KeyValuePair<string, string?>> _ordered = [];
    private readonly bool _zh;

    private CliArgs(IEnumerable<CliOptionSpec> specs, bool zh)
    {
        _zh = zh;
        foreach (CliOptionSpec spec in specs)
        {
            string[] tokens = [.. spec.Tokens];
            string name = tokens.FirstOrDefault(t => t.StartsWith("--", StringComparison.Ordinal)) ?? tokens[0];
            foreach (string token in tokens) _options[token] = (name, spec);
        }
    }

    public IReadOnlyList<KeyValuePair<string, string?>> Ordered => _ordered;

    public static CliArgs Parse(IReadOnlyList<string> tokens, IEnumerable<CliOptionSpec> specs, bool zh)
    {
        var args = new CliArgs(specs, zh);
        for (int i = 0; i < tokens.Count; i++)
        {
            string token = tokens[i];
            int equals = token.IndexOf('=');
            string alias = equals < 0 ? token : token[..equals];
            if (!args._options.TryGetValue(alias, out var option))
            {
                if (!alias.StartsWith('-') || alias is "-" or "--")
                    throw new CliUsageException(zh ? "命令不接受位置参数。" : "Unexpected positional argument.");
                throw new CliUsageException(zh ? $"未知选项 {alias}。" : $"Unknown option {alias}.");
            }

            (string name, CliOptionSpec spec) = option;
            string? value = equals < 0 ? null : token[(equals + 1)..];
            if (spec.Value is not null)
            {
                if (value is null && i + 1 < tokens.Count && args.CanBeValue(tokens[i + 1], name))
                    value = tokens[++i];
                if (value is null || (name != "--text" && string.IsNullOrWhiteSpace(value)))
                    throw new CliUsageException(zh ? $"{alias} 缺少参数值。" : $"Missing value for {alias}.");
            }
            else if (value is not null)
            {
                value = value.ToLowerInvariant() switch
                {
                    string flag when IsTrue(flag) => "true",
                    "false" or "0" or "no" or "off" => "false",
                    _ => throw new CliUsageException(zh ? $"{alias} 需要布尔值。" : $"{alias} requires a boolean value."),
                };
            }

            if (!args._values.TryGetValue(name, out var list))
                args._values[name] = list = [];
            else if (!spec.Repeatable)
                throw new CliUsageException(zh ? $"请勿重复指定 {name}。" : $"Specify {name} only once.");
            list.Add(value ?? "true");
            args._ordered.Add(new(name, value));
        }

        args.GetChoice("--lang", null, "zh", "en", "zh-CN", "en-US");
        if ((args.Has("--input") ? 1 : 0) + (args.Has("--text") ? 1 : 0) + (args.GetBool("--stdin") ? 1 : 0) > 1)
            throw new CliUsageException(zh ? "-i、-t 与 --stdin 只能选一项。" : "Use only one of -i, -t or --stdin.");
        if (args.Has("--out") && args.Has("--out-dir"))
            throw new CliUsageException(zh ? "-o 与 --out-dir 不能同时使用。" : "Use either -o or --out-dir.");
        if (args.Has("--key-value") && args.Has("--key"))
            throw new CliUsageException(zh ? "-k 与 --key-value 不能同时使用。" : "Use either -k or --key-value.");
        if (args.Has("--key-file") && (args.Has("--key") || args.Has("--iv")))
            throw new CliUsageException(zh ? "--key-file 不能同时指定 -k 或 --iv。" : "Do not combine --key-file with -k or --iv.");
        return args;
    }

    internal static bool IsTrue(string value) => value.ToLowerInvariant() is "true" or "1" or "yes" or "on";

    private bool CanBeValue(string value, string name)
    {
        if (!value.StartsWith('-') || value.Length == 1 || char.IsAsciiDigit(value[1]) || value[1] == '.') return true;
        if (name is "--key-value" or "--key" && value.StartsWith("-----BEGIN ", StringComparison.Ordinal)) return true;
        // 自动生成的文本密钥或 IV 也可能以短横线开头。与选项撞名时仍可用 --key=...。
        if (name is not ("--key" or "--iv") || value.Length is not (8 or 16 or 24 or 32)) return false;
        int equals = value.IndexOf('=');
        return !_options.ContainsKey(equals < 0 ? value : value[..equals]);
    }

    private string Canonical(string name) => _options.TryGetValue(name, out var option) ? option.Name : name;

    public bool Has(string name) => _values.ContainsKey(Canonical(name));

    public string? Get(string name, string? fallback = null) =>
        _values.TryGetValue(Canonical(name), out var list) ? list[^1] : fallback;

    public bool GetBool(string name) => Has(name) && Get(name) != "false";

    public string Require(string name, string message) => Get(name) ?? throw new CliUsageException(message);

    public IReadOnlyList<string> GetAll(string name) =>
        _values.TryGetValue(Canonical(name), out var list) ? list : [];

    public int GetInt(string name, int fallback) => GetNullableInt(name) ?? fallback;

    public int? GetNullableInt(string name)
    {
        if (Get(name) is not { } value) return null;
        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)) return parsed;
        throw new CliUsageException(_zh ? $"{name} 需要整数。" : $"{name} requires an integer.");
    }

    public double GetDouble(string name, double fallback) => GetNullableDouble(name) ?? fallback;

    public double? GetNullableDouble(string name)
    {
        if (Get(name) is not { } value) return null;
        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) && double.IsFinite(parsed))
            return parsed;
        throw new CliUsageException(_zh ? $"{name} 需要有限数值。" : $"{name} requires a finite number.");
    }

    public string? GetChoice(string name, string? fallback, params string[] allowed)
    {
        if (Get(name) is not { } value) return fallback;
        foreach (string candidate in allowed)
        {
            if (string.Equals(candidate, value, StringComparison.OrdinalIgnoreCase)) return candidate;
        }
        string choices = string.Join(", ", allowed);
        throw new CliUsageException(_zh ? $"{name} 仅支持 {choices}。" : $"{name} must be one of {choices}.");
    }
}
