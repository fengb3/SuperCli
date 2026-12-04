using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace SuperCli.SourceGenerator;

internal static class CommandCatalogEmitter
{
    internal static readonly DiagnosticDescriptor PluginGlobals = new("SCGEN101", "Invalid plugin global options",
        "Plugin projects cannot declare [GlobalOptions]", "SuperCli", DiagnosticSeverity.Error, true);
    private static readonly DiagnosticDescriptor ReservedOption = new("SCGEN102", "Reserved plugin option",
        "Plugin command '{0}' uses reserved framework option '{1}'", "SuperCli", DiagnosticSeverity.Error, true);
    private static readonly DiagnosticDescriptor ReservedPath = new("SCGEN103", "Reserved plugin command path",
        "Plugin command '{0}' contains reserved framework segment '{1}'", "SuperCli", DiagnosticSeverity.Error, true);

    // Each member's order is part of the v1 fingerprint. The manifest is the same document
    // with catalogId populated, and the SDK adds the RID and native file name at publish time.
    [DataContract]
    private sealed class Catalog
    {
        [DataMember(Name = "schemaVersion", Order = 1)] public int SchemaVersion = 1;
        [DataMember(Name = "abiVersion", Order = 2)] public int AbiVersion = 1;
        [DataMember(Name = "id", Order = 3)] public string Id = "";
        [DataMember(Name = "groups", Order = 4)] public Group[] Groups = [];
        [DataMember(Name = "commands", Order = 5)] public Leaf[] Commands = [];
        [DataMember(Name = "catalogId", Order = 6, EmitDefaultValue = false)] public string? CatalogId;
    }

    [DataContract]
    private sealed class Group
    {
        [DataMember(Name = "path", Order = 1)] public string[] Path = [];
        [DataMember(Name = "summary", Order = 2)] public string Summary = "";
    }

    [DataContract]
    private sealed class Leaf
    {
        [DataMember(Name = "path", Order = 1)] public string[] Path = [];
        [DataMember(Name = "summary", Order = 2)] public string Summary = "";
        [DataMember(Name = "example", Order = 3)] public string Example = "";
        [DataMember(Name = "parameters", Order = 4)] public Parameter[] Parameters = [];
        public string MethodName = "";
        public string Pipeline = "";
        public Location? Location;
    }

    [DataContract]
    private sealed class Parameter
    {
        [DataMember(Name = "name", Order = 1)] public string Name = "";
        [DataMember(Name = "kind", Order = 2)] public string Kind = "";
        [DataMember(Name = "type", Order = 3)] public string Type = "";
        [DataMember(Name = "required", Order = 4)] public bool Required;
        [DataMember(Name = "isFlag", Order = 5)] public bool IsFlag;
        [DataMember(Name = "default", Order = 6, EmitDefaultValue = false)] public string? Default;
        [DataMember(Name = "description", Order = 7)] public string Description = "";
        public Location? Location;
    }

    private static readonly IComparer<string[]> PathComparer = Comparer<string[]>.Create((left, right) =>
    {
        for (var i = 0; i < Math.Min(left.Length, right.Length); i++)
        {
            var comparison = string.CompareOrdinal(left[i], right[i]);
            if (comparison != 0) return comparison;
        }
        return left.Length.CompareTo(right.Length);
    });

    private static Catalog Project(IEnumerable<CommandClassModel> models, string id)
    {
        var groups = new SortedDictionary<string[], Group>(PathComparer);
        var commands = new List<Leaf>();
        foreach (var model in models.OrderBy(m => m.ContainingType, StringComparer.Ordinal))
        {
            foreach (var group in model.AncestorGroups.Concat(new[] { (Path: model.FullClassCommandPath, model.Summary) }))
            {
                var path = group.Path.Split(' ');
                if (!groups.TryGetValue(path, out var existing) || existing.Summary.Length == 0)
                    groups[path] = new Group { Path = path, Summary = group.Summary };
            }

            var overloads = model.Methods.ToLookup(m => m.MethodName);
            foreach (var method in model.Methods)
            {
                commands.Add(new Leaf
                {
                    Path = (model.FullClassCommandPath + " " + method.CommandName).Split(' '),
                    Summary = method.Summary,
                    Example = method.Example,
                    MethodName = overloads[method.MethodName].Count() > 1
                        ? method.Signature : model.ContainingType + "." + method.MethodName,
                    Location = method.Location,
                    Pipeline = "CommandFiltersPipelines.LoadFiltersAndCall_" + method.Id,
                    Parameters = method.Parameters.Where(p => !p.IsExcluded).Select(p => new Parameter
                    {
                        Name = "--" + p.KebabName, Kind = p.IsPositional ? "argument" : "option", Type = p.DisplayType,
                        Required = p.IsRequired, IsFlag = p.IsFlag, Default = p.DefaultValueExpr,
                        Description = p.Description, Location = p.Location
                    }).ToArray()
                });
            }
        }
        return new Catalog
        {
            Id = id,
            Groups = groups.Values.ToArray(),
            Commands = commands.OrderBy(c => c.Path, PathComparer).ThenBy(c => c.MethodName, StringComparer.Ordinal).ToArray()
        };
    }

    private static string Literal(string? value) => value == null ? "null" : SymbolDisplay.FormatLiteral(value, true);
    private static string Elements(IEnumerable<string> items) => "[" + string.Join(", ", items) + "]";
    private static string PathExpression(string[] path) => Elements(path.Select(Literal));
    private static string Boolean(bool value) => value ? "true" : "false";

    internal static string EmitHost(IEnumerable<CommandClassModel> models, GlobalOptionsClassModel? globals,
        string description, string version)
    {
        var catalog = Project(models, "");
        var globalOptions = globals?.Options.Select(o =>
        {
            var details = o.IsRequired ? "(required)" : o.DefaultValueDisplay == null ? "" : $"(default: {o.DefaultValueDisplay})";
            var help = (o.Description + " " + details).Trim();
            var property = Literal($"{globals.ContainingType}.{o.PropertyName}");
            return $"new({Literal(o.CliName)}, {Literal(o.ShortName)}, {Literal(help)}) {{ PropertyName = {property} }}";
        }) ?? Enumerable.Empty<string>();
        var groups = catalog.Groups.Select(g => $"new({PathExpression(g.Path)}, {Literal(g.Summary)})");
        var commands = catalog.Commands.Select(c =>
        {
            var parameters = c.Parameters.Select(p => $"new({Literal(p.Name)}, {Literal(p.Kind)}, {Literal(p.Type)}, " +
                $"{Boolean(p.Required)}, {Boolean(p.IsFlag)}, null, {Literal(p.Default)}, {Literal(p.Description)})");
            return $"new(new({PathExpression(c.Path)}, {Literal(c.Summary)}, {Literal(c.Example)}, {Elements(parameters)}), " +
                $"{Literal(c.MethodName)}, {c.Pipeline})";
        });
        return $$"""
            // <auto-generated/>
            #nullable enable
            namespace SuperCli;
            internal static class GeneratedCommandCatalog
            {
                public static global::SuperCli.Plugins.HostCommandCatalog CreateHostCatalog() =>
                    new({{Literal(description)}}, {{Literal(version)}},
                        {{Elements(globalOptions)}},
                        {{Elements(groups)}},
                        {{Elements(commands)}});
            }
            """;
    }

    internal static string EmitPlugin(IEnumerable<CommandClassModel> models, string id, SourceProductionContext context)
    {
        var catalog = Project(models, id);
        var serializer = new DataContractJsonSerializer(typeof(Catalog));
        using var bytes = new MemoryStream();
        serializer.WriteObject(bytes, catalog);
        using var hash = SHA256.Create();
        catalog.CatalogId = string.Concat(hash.ComputeHash(bytes.ToArray()).Select(b => b.ToString("x2", CultureInfo.InvariantCulture)));
        bytes.SetLength(0);
        serializer.WriteObject(bytes, catalog);

        var source = new StringBuilder();
        source.AppendLine("// <auto-generated/>").AppendLine("#nullable enable");
        source.AppendLine($"[assembly: global::System.Reflection.AssemblyMetadata(\"SuperCli.PluginCatalog.v1\", {Literal(Encoding.UTF8.GetString(bytes.ToArray()))})]");
        source.AppendLine("namespace SuperCli;");
        source.AppendLine("internal static class PluginCatalog").AppendLine("{");
        source.AppendLine($"    public const string Id = {Literal(id)};");
        source.AppendLine($"    public const string CatalogId = {Literal(catalog.CatalogId)};");
        source.AppendLine("    public static global::System.Threading.Tasks.Task<int> InvokeAsync(string[] path, global::System.IServiceProvider sp, CommandExecuteContext context)");
        source.AppendLine("        => (ResolveCommand(path) ?? throw new global::System.ArgumentException($\"Unknown plugin command '{string.Join(\" \", path)}'.\"))(sp, context);");
        source.AppendLine("    internal static global::System.Func<global::System.IServiceProvider, CommandExecuteContext, global::System.Threading.Tasks.Task<int>>? ResolveCommand(string[] path)");
        source.AppendLine("        => path switch").AppendLine("        {");
        // Keep every declaration in the manifest for Build() conflict diagnostics, but generate
        // one switch arm per path. The host rejects ambiguous catalogs before dispatch.
        var emittedPaths = new SortedSet<string[]>(PathComparer);
        foreach (var command in catalog.Commands)
        {
            var reserved = command.Path.FirstOrDefault(s => s is "--help" or "-h" or "-?" or "--output");
            if (reserved != null || command.Path[0] == "--version")
                context.ReportDiagnostic(Diagnostic.Create(ReservedPath, command.Location, string.Join(" ", command.Path), reserved ?? "--version"));
            foreach (var parameter in command.Parameters)
            {
                if (parameter.Name is "--output" or "--help" or "--version")
                    context.ReportDiagnostic(Diagnostic.Create(ReservedOption, parameter.Location, string.Join(" ", command.Path), parameter.Name));
            }
            if (emittedPaths.Add(command.Path))
                source.AppendLine($"            {PathExpression(command.Path)} => {command.Pipeline},");
        }
        source.AppendLine("            _ => null");
        return source.AppendLine("        };").AppendLine("}").ToString();
    }
}
