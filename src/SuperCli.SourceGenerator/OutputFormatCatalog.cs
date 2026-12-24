using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;

namespace SuperCli.SourceGenerator;

internal sealed class OutputRegistration(string format, INamedTypeSymbol implementation, ITypeSymbol? target)
{
    public string Format { get; } = format;
    public INamedTypeSymbol Implementation { get; } = implementation;
    public ITypeSymbol? Target { get; } = target;
}

/// <summary>One application-wide set of canonical formats, used for binding, parsing, help and plugins.</summary>
internal sealed class OutputFormatCatalog
{
    private static readonly DiagnosticDescriptor BadName = Error("SCOUT100", "Invalid output format name",
        "Output format name or alias '{0}' must be non-empty and contain no whitespace, control characters or leading '-'");
    private static readonly DiagnosticDescriptor BadFormatter = Error("SCOUT101", "Invalid output formatter",
        "Formatter '{0}' must be an accessible, concrete, non-generic class with [OutputFormat] implementing IOutputFormatter or IOutputFormatter<T>");
    private static readonly DiagnosticDescriptor Conflict = Error("SCOUT102", "Conflicting output formats",
        "Output format name or alias '{0}' is already in use");
    private static readonly DiagnosticDescriptor Duplicate = Error("SCOUT103", "Duplicate output formatter",
        "Output format '{0}' has multiple formatters for {1}: '{2}' and '{3}'");
    private static readonly DiagnosticDescriptor Unknown = Error("SCOUT104", "Unknown output format",
        "Unknown output format '{0}'");
    private static readonly DiagnosticDescriptor Disabled = Error("SCOUT105", "Default output format is disabled",
        "Default output format '{0}' must be included in [EnabledOutputFormats]");
    private static readonly DiagnosticDescriptor Empty = Error("SCOUT106", "Empty output format list",
        "[EnabledOutputFormats] requires at least one output format");
    private static readonly DiagnosticDescriptor InaccessibleOperation = Error("SCOUT107", "Inaccessible output formatter method",
        "General formatter '{0}' must expose '{1}' as a public method so generated code can call it directly");

    private static DiagnosticDescriptor Error(string id, string title, string message) =>
        new(id, title, message, "SuperCli", DiagnosticSeverity.Error, true);

    private readonly List<Diagnostic> diagnostics = [];
    private readonly List<string> formats = [];
    private readonly Dictionary<string, string> aliases = new(StringComparer.Ordinal);
    private readonly List<OutputRegistration> registrations = [];
    private readonly HashSet<string> known = new(StringComparer.Ordinal) { "json", "markdown", "text", "jsonl" };

    public IReadOnlyList<string> Formats => formats;
    public string Default { get; private set; } = "json";
    public IReadOnlyList<OutputRegistration> Registrations => registrations;
    public IEnumerable<string> Spellings(string format) =>
        new[] { format }.Concat(aliases.Where(a => a.Value == format).Select(a => a.Key).OrderBy(n => n, StringComparer.Ordinal));

    public string Help
    {
        get
        {
            var names = formats.Select(f => string.Join("/", Spellings(f)));
            var choices = string.Join(formats.Count == 2 ? " or " : ", ", names);
            return $"Output format: {choices} (default: {Default})";
        }
    }

    public static OutputFormatCatalog Build(Compilation compilation)
    {
        var catalog = new OutputFormatCatalog();
        catalog.Discover(compilation);
        catalog.SelectFormats(compilation.Assembly);
        return catalog;
    }

    public static OutputFormatCatalog Build(Compilation compilation, SourceProductionContext context)
    {
        var catalog = Build(compilation);
        catalog.ReportDiagnostics(context);
        return catalog;
    }

    public void ReportDiagnostics(SourceProductionContext context)
    {
        foreach (var diagnostic in diagnostics)
            context.ReportDiagnostic(diagnostic);
    }

    private void Discover(Compilation compilation)
    {
        var general = compilation.GetTypeByMetadataName("SuperCli.IOutputFormatter");
        var specialized = compilation.GetTypeByMetadataName("SuperCli.IOutputFormatter`1");
        foreach (var type in Types(compilation.Assembly.GlobalNamespace))
        {
            if (type.TypeKind != TypeKind.Class || type.IsImplicitlyDeclared) continue;
            var declaration = Attribute(type, "OutputFormat");
            var contracts = type.AllInterfaces.Where(i => SymbolEqualityComparer.Default.Equals(i, general) ||
                SymbolEqualityComparer.Default.Equals(i.OriginalDefinition, specialized)).ToArray();
            if (declaration == null && (contracts.Length == 0 || type.IsAbstract)) continue;
            var location = declaration?.ApplicationSyntaxReference?.GetSyntax().GetLocation() ?? type.Locations.FirstOrDefault();
            if (declaration == null || contracts.Length == 0 || type.IsAbstract || type.IsGenericType ||
                !compilation.IsSymbolAccessibleWithin(type, compilation.Assembly) || IsFileLocal(type))
            {
                diagnostics.Add(Diagnostic.Create(BadFormatter, location, type));
                continue;
            }
            var format = Name(declaration);
            if (!Validate(format, location)) continue;
            if (aliases.ContainsKey(format))
            {
                diagnostics.Add(Diagnostic.Create(Conflict, location, format));
                continue;
            }
            known.Add(format);
            var declaredAliases = new HashSet<string>(StringComparer.Ordinal);
            foreach (var alias in Names(declaration, 1))
            {
                if (!Validate(alias, location)) continue;
                if (!declaredAliases.Add(alias) || known.Contains(alias) ||
                    (aliases.TryGetValue(alias, out var existing) && existing != format))
                {
                    diagnostics.Add(Diagnostic.Create(Conflict, location, alias));
                    continue;
                }
                aliases[alias] = format;
            }

            foreach (var contract in contracts)
            {
                var target = contract.TypeArguments.FirstOrDefault();
                if (target == null)
                {
                    var hidden = contract.GetMembers().OfType<IMethodSymbol>().FirstOrDefault(method =>
                        type.FindImplementationForInterfaceMember(method) is not IMethodSymbol
                            { DeclaredAccessibility: Accessibility.Public, ContainingType.TypeKind: TypeKind.Class });
                    if (hidden != null)
                    {
                        diagnostics.Add(Diagnostic.Create(InaccessibleOperation, location, type, hidden.Name));
                        continue;
                    }
                }
                var prior = registrations.FirstOrDefault(r => r.Format == format && SymbolEqualityComparer.Default.Equals(r.Target, target));
                if (prior != null)
                    diagnostics.Add(Diagnostic.Create(Duplicate, location, format, target?.ToDisplayString() ?? "general output", prior.Implementation, type));
                else
                    registrations.Add(new OutputRegistration(format, type, target));
            }
        }
    }

    private void SelectFormats(IAssemblySymbol assembly)
    {
        var configured = Attribute(assembly, "DefaultOutputFormat");
        if (configured != null) Default = Resolve(Name(configured), configured) ?? "json";
        var enabled = Attribute(assembly, "EnabledOutputFormats");
        if (enabled == null)
        {
            formats.AddRange(["json", "markdown"]);
            foreach (var name in registrations.Where(r => r.Target == null).Select(r => r.Format).Append(Default)
                         .OrderBy(n => n, StringComparer.Ordinal))
                if (!formats.Contains(name)) formats.Add(name);
        }
        else
        {
            var location = enabled.ApplicationSyntaxReference?.GetSyntax().GetLocation();
            var names = Names(enabled, 0);
            if (names.Length == 0) diagnostics.Add(Diagnostic.Create(Empty, location));
            foreach (var name in names)
            {
                var format = Resolve(name, enabled);
                if (format == null) continue;
                if (formats.Contains(format)) diagnostics.Add(Diagnostic.Create(Conflict, location, name));
                else formats.Add(format);
            }
            if (!formats.Contains(Default))
                diagnostics.Add(Diagnostic.Create(Disabled, configured?.ApplicationSyntaxReference?.GetSyntax().GetLocation() ?? location, Default));
        }
        registrations.RemoveAll(r => !formats.Contains(r.Format));
    }

    private string? Resolve(string name, AttributeData attribute)
    {
        var location = attribute.ApplicationSyntaxReference?.GetSyntax().GetLocation();
        if (!Validate(name, location)) return null;
        if (known.Contains(name)) return name;
        if (aliases.TryGetValue(name, out var canonical)) return canonical;
        diagnostics.Add(Diagnostic.Create(Unknown, location, name));
        return null;
    }

    private bool Validate(string name, Location? location)
    {
        if (name.Length != 0 && name[0] != '-' && !name.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            return true;
        diagnostics.Add(Diagnostic.Create(BadName, location, name));
        return false;
    }

    private static AttributeData? Attribute(ISymbol symbol, string name) =>
        symbol.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == "SuperCli.Attributes." + name + "Attribute");

    private static string Name(AttributeData attribute) =>
        attribute.ConstructorArguments.FirstOrDefault().Value as string ?? "";

    private static string[] Names(AttributeData attribute, int index)
    {
        if (attribute.ConstructorArguments.Length <= index) return [];
        var array = attribute.ConstructorArguments[index];
        if (array.Kind != TypedConstantKind.Array || array.IsNull) return [""];
        return array.Values.Select(v => v.Value as string ?? "").ToArray();
    }

    private static bool IsFileLocal(INamedTypeSymbol type)
    {
        for (var current = type; current != null; current = current.ContainingType)
            if (current.IsFileLocal) return true;
        return false;
    }

    private static IEnumerable<INamedTypeSymbol> Types(INamespaceOrTypeSymbol parent)
    {
        foreach (var member in parent.GetMembers().OfType<INamespaceOrTypeSymbol>())
        {
            if (member is INamedTypeSymbol type) yield return type;
            foreach (var nested in Types(member)) yield return nested;
        }
    }
}
