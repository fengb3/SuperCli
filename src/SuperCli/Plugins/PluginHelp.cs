using System.Text;

namespace SuperCli.Plugins;

internal static class PluginHelp
{
    internal static string Render(CommandNode node, HostGlobalOption[] globals)
    {
        var text = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(node.Summary))
            text.AppendLine(node.Summary).AppendLine();

        var usage = new List<string>(node.Path);
        text.AppendLine("Usage:");
        if (node.Command is { } command)
        {
            var arguments = command.Parameters.Where(p => p.Kind == "argument").ToArray();
            usage.AddRange(arguments.Select(p => p.Required ? $"<{ArgumentName(p)}>" : $"[{ArgumentName(p)}]"));
            usage.Add("[options]");
            text.Append("  ").AppendLine(string.Join(' ', usage));
            AppendSection(text, "Arguments:", arguments.Select(p => ($"<{ArgumentName(p)}>", Description(p))));
        }
        else
        {
            usage.Add("[command] [options]");
            text.Append("  ").AppendLine(string.Join(' ', usage));
            var isRoot = node.Path.Length == 0;
            var commands = isRoot ? Leaves(node) : node.Children.Values.AsEnumerable();
            AppendSection(text, "Commands:", commands.Select(n =>
                (isRoot ? string.Join(' ', n.Path) : n.Path[^1], n.Summary)));
        }

        var options = new List<(string, string)>();
        if (node.Command != null)
        {
            foreach (var p in node.Command.Parameters.Where(p => p.Kind == "option"))
            {
                var label = OptionNames(p.Name, p.ShortName);
                if (!p.IsFlag) label += $" <{p.Type}>";
                options.Add((label, Description(p)));
            }
        }
        foreach (var global in globals)
            options.Add((OptionNames(global.Name, global.ShortName), global.Help));
        options.Add(("-?, -h, --help", "Show help and usage information"));
        if (node.Path.Length == 0)
            options.Add(("--version", "Show version information"));
        options.Add(("--output <format>", "Output format: json or markdown (default: json)"));
        AppendSection(text, "Options:", options);
        if (!string.IsNullOrWhiteSpace(node.Command?.Example))
            text.AppendLine().AppendLine("Example:").Append("  ").AppendLine(node.Command.Example);
        return text.ToString().TrimEnd('\r', '\n');
    }

    private static IEnumerable<CommandNode> Leaves(CommandNode group)
    {
        foreach (var child in group.Children.Values)
        {
            if (child.Command != null) yield return child;
            else foreach (var nested in Leaves(child)) yield return nested;
        }
    }

    private static string ArgumentName(PluginParameter p) => p.Name.TrimStart('-');
    private static string OptionNames(string name, string? alias) => alias is null ? name : $"{alias}, {name}";

    private static string Description(PluginParameter p)
    {
        var details = new List<string>();
        if (p.Kind == "argument") details.Add(p.Type);
        if (p.Required) details.Add("required");
        if (p.Default is not null) details.Add($"default: {p.Default}");
        if (details.Count == 0) return p.Description;
        return $"{p.Description} ({string.Join(", ", details)})".TrimStart();
    }

    private static void AppendSection(StringBuilder text, string title, IEnumerable<(string Label, string Detail)> entries)
    {
        var rows = entries.ToArray();
        if (rows.Length == 0) return;
        text.AppendLine().AppendLine(title);
        var width = rows.Max(row => row.Label.Length);
        foreach (var (label, detail) in rows)
        {
            text.Append("  ").Append(label);
            if (!string.IsNullOrWhiteSpace(detail)) text.Append(' ', width - label.Length + 2).Append(detail);
            text.AppendLine();
        }
    }
}
