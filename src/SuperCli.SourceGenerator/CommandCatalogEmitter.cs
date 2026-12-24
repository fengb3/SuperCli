using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text;
using Fengb3.EasyCodeBuilder.Csharp;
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

    // Each member's order is part of the v2 fingerprint. The manifest is the same document
    // with catalogId populated, and the SDK adds the RID and native file name at publish time.
    [DataContract]
    private sealed class Catalog
    {
        [DataMember(Name = "schemaVersion", Order = 1)] public int SchemaVersion = 2;
        [DataMember(Name = "abiVersion", Order = 2)] public int AbiVersion = 2;
        [DataMember(Name = "id", Order = 3)] public string Id = "";
        [DataMember(Name = "groups", Order = 4)] public Group[] Groups = [];
        [DataMember(Name = "commands", Order = 5)] public Leaf[] Commands = [];
        [DataMember(Name = "imports", Order = 6)] public Import[] Imports = [];
        [DataMember(Name = "exports", Order = 7)] public Export[] Exports = [];
        [DataMember(Name = "outputFormats", Order = 8, EmitDefaultValue = false)] public string[]? OutputFormats;
        [DataMember(Name = "catalogId", Order = 9, EmitDefaultValue = false)] public string? CatalogId;
    }

    [DataContract]
    internal class Import
    {
        [DataMember(Name = "contractId", Order = 1)] public string ContractId = "";
        [DataMember(Name = "fingerprint", Order = 2)] public string Fingerprint = "";
        public string TypeName = "";
        public string Adapter = "";
        public int Slots;
    }

    [DataContract]
    internal sealed class Export : Import
    {
        [DataMember(Name = "exportId", Order = 3)] public string ExportId = "";
        [DataMember(Name = "key", Order = 4)] public string? Key;
        [DataMember(Name = "name", Order = 5)] public string? Name;
        [DataMember(Name = "lifetime", Order = 6)] public string Lifetime = "";
    }

    internal static (Import[] Imports, Export[] Exports) ProjectServices(ServiceRegistrationCatalog registrations,
        SourceProductionContext context)
    {
        foreach (var diagnostic in registrations.Diagnostics) context.ReportDiagnostic(diagnostic);
        var imports = new List<Import>();
        var exports = new List<Export>();
        foreach (var group in registrations.Imports.Concat(registrations.Exports).GroupBy(r => r.ContractId))
        {
            var model = ServiceContractModel.Create(group.First().Contract, context);
            if (model == null) continue;
            context.AddSource(model.GeneratedName + ".g.cs", Microsoft.CodeAnalysis.Text.SourceText.From(ServiceCodecEmitter.Emit(model), Encoding.UTF8));
            var (assembly, token, metadataName) = group.Key;
            var id = string.Join(":", new[] { assembly, token, metadataName }.Select(Uri.EscapeDataString));
            var fingerprint = Hex(model.Hash);
            var type = model.Contract.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            var adapter = "global::SuperCli.Generated." + ServiceProxyEmitter.Name(model);
            context.AddSource(ServiceProxyEmitter.Name(model) + ".g.cs", Microsoft.CodeAnalysis.Text.SourceText.From(
                ServiceProxyEmitter.Emit(model, id, fingerprint), Encoding.UTF8));
            foreach (var declaration in group)
            {
                if (declaration.Lifetime == null)
                    imports.Add(new Import { ContractId = id, Fingerprint = fingerprint, TypeName = type, Adapter = adapter, Slots = model.Slots.Length });
                else
                    exports.Add(new Export { ContractId = id, Fingerprint = fingerprint, TypeName = type, Adapter = adapter,
                        ExportId = ExportId(declaration), Key = declaration.Key, Name = declaration.Name,
                        Lifetime = declaration.Lifetime.Value.ToString().ToLowerInvariant() });
            }
        }
        return (imports.OrderBy(i => i.ContractId, StringComparer.Ordinal).ToArray(),
            exports.OrderBy(e => e.ContractId, StringComparer.Ordinal).ThenBy(e => e.Key, StringComparer.Ordinal)
                .ThenBy(e => e.Name, StringComparer.Ordinal).ToArray());
    }

    private static string Hex(byte[] bytes) =>
        string.Concat(bytes.Select(b => b.ToString("x2", CultureInfo.InvariantCulture)));

    private static string ExportId(ServiceRegistrationModel declaration)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer, Encoding.UTF8, true);
        ContractEncoding.WriteIdentity(writer, declaration.Contract);
        foreach (var text in new[] { declaration.Key, declaration.Name })
        {
            writer.Write(text != null);
            if (text != null) ContractEncoding.WriteString(writer, text);
        }
        using var hash = SHA256.Create();
        return Hex(hash.ComputeHash(buffer.ToArray()));
    }

    internal static string EmitServices(string id, Import[] imports, Export[] exports)
    {
        var input = imports.Select(i => $"new(typeof({i.TypeName}), new({Literal(i.ContractId)}, {Literal(i.Fingerprint)}), {i.Adapter}.Create, {i.Slots})");
        var output = exports.Select(e => $"new(typeof({e.TypeName}), new({Literal(e.ContractId)}, {Literal(e.Fingerprint)}, " +
            $"{Literal(e.ExportId)}, {Literal(e.Key)}, {Literal(e.Name)}, {Literal(e.Lifetime)}), {e.Adapter}.Bind)");
        return $$"""
            // <auto-generated/>
            #nullable enable
            namespace SuperCli;
            internal static class GeneratedServiceCatalog
            {
                internal static global::SuperCli.Plugins.PluginServiceCatalog Create() =>
                    new({{Literal(id)}}, {{Elements(input)}}, {{Elements(output)}});
            }
            """;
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

    // An option separator can also be a literal command segment. Only those prefixes
    // need a static path check, and plugin hosts already have the merged command tree.
    private static string EmitSeparatorCheck(Catalog catalog, GlobalOptionsClassModel? globals)
    {
        var prefixes = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var command in catalog.Commands)
            for (var i = 0; i < command.Path.Length; i++)
                if (command.Path[i] == "--")
                    prefixes.Add(PathExpression(command.Path.Take(i + 1).ToArray()));
        var options = new List<string>();
        foreach (var option in globals?.Options ?? [])
        {
            var names = Literal(option.CliName);
            if (option.ShortName != null) names += " or " + Literal(option.ShortName);
            options.Add($"case {names}: {(option.IsFlag ? "" : "if (++i == prefix.Length) return false; ")}continue;");
        }
        return $$"""
            internal static bool IsLiteralSeparator(global::System.ReadOnlySpan<string> prefix,
                global::SuperCli.Plugins.PluginCommandTree? plugins)
            {
                {{(prefixes.Count == 0 ? "if (plugins == null) return false;" : "")}}
                // --output is already stripped. Skip global options without binding or validating them.
                var path = new global::System.Collections.Generic.List<string>();
                for (int i = 0; i < prefix.Length; i++)
                {
                    switch (prefix[i])
                    {
                        {{string.Join("\n            ", options)}}
                        default: path.Add(prefix[i]); break;
                    }
                }
                path.Add("--");
                {{(prefixes.Count == 0 ? "return plugins.ContainsPath(path);" : $"return plugins == null ? path is {string.Join(" or ", prefixes)} : plugins.ContainsPath(path);")}}
            }
            """;
    }

    internal static string EmitHost(IEnumerable<CommandClassModel> models, GlobalOptionsClassModel? globals,
        string description, string version, OutputFormatCatalog formats)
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
                        {{Elements(commands)}})
                    {
                        OutputFormats = {{Elements(formats.Formats.Select(Literal))}},
                        OutputHelp = {{Literal(formats.Help)}}
                    };

                {{EmitSeparatorCheck(catalog, globals).Replace("\n", "\n    ")}}
            }
            """;
    }

    internal static string EmitPlugin(IEnumerable<CommandClassModel> models, string id, Import[] imports, Export[] exports,
        SourceProductionContext context, OutputFormatCatalog formats)
    {
        var catalog = Project(models, id);
        catalog.Imports = imports;
        catalog.Exports = exports;
        // A v2 catalog with no outputFormats field supports the original JSON and Markdown.
        // Only the set of accepted canonical names is part of the wire protocol.
        var canonical = formats.Formats.OrderBy(n => n, StringComparer.Ordinal).ToArray();
        if (!canonical.SequenceEqual(["json", "markdown"])) catalog.OutputFormats = canonical;
        var serializer = new DataContractJsonSerializer(typeof(Catalog));
        using var bytes = new MemoryStream();
        serializer.WriteObject(bytes, catalog);
        using var hash = SHA256.Create();
        catalog.CatalogId = string.Concat(hash.ComputeHash(bytes.ToArray()).Select(b => b.ToString("x2", CultureInfo.InvariantCulture)));
        bytes.SetLength(0);
        serializer.WriteObject(bytes, catalog);

        // Keep every declaration in the manifest for Build() conflict diagnostics, but generate
        // one switch arm per path. The host rejects ambiguous catalogs before dispatch.
        var emittedPaths = new SortedSet<string[]>(PathComparer);
        var arms = new List<string>();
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
                arms.Add($"{PathExpression(command.Path)} => {command.Pipeline},");
        }

        var metadata = Literal(Encoding.UTF8.GetString(bytes.ToArray()));
        var source = Code.Create()
            .AppendLine("// <auto-generated/>", "#nullable enable")
            .AppendLine($"[assembly: global::System.Reflection.AssemblyMetadata(\"SuperCli.PluginCatalog.v2\", {metadata})]")
            .AppendLine("namespace SuperCli;");
        source.Class(cls =>
        {
            cls.WithName("PluginCatalog").WithKeywords("internal", "static");
            cls.Field(f => f.WithName("Id").WithType("string").WithKeyword("public").WithKeyword("const")
                .WithInitializer(Literal(id)));
            cls.Field(f => f.WithName("CatalogId").WithType("string").WithKeyword("public").WithKeyword("const")
                .WithInitializer(Literal(catalog.CatalogId)));
            cls.AppendLine($"internal static string[] OutputFormats => {Elements(canonical.Select(Literal))};");
            cls.AppendLine("""
                public static global::System.Threading.Tasks.Task<int> InvokeAsync(string[] path, global::System.IServiceProvider sp, CommandExecuteContext context)
                    => (ResolveCommand(path) ?? throw new global::System.ArgumentException($"Unknown plugin command '{string.Join(" ", path)}'."))(sp, context);
                internal static global::System.Func<global::System.IServiceProvider, CommandExecuteContext, global::System.Threading.Tasks.Task<int>>? ResolveCommand(string[] path)
                """);
            cls.OnChildren += cb =>
            {
                using (cb.Indent)
                    return cb.CodeBlock(body => body.AppendLines(arms).AppendLine("_ => null"), "=> path switch", ";");
            };
        });
        return source.Build();
    }
}
