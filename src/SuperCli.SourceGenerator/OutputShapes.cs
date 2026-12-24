using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace SuperCli.SourceGenerator;

internal enum OutputShapeKind { Scalar, RawJson, Nullable, Object, Collection, Stream, Unsupported }

internal sealed class OutputMember(string name, string jsonName, string access, OutputShape shape)
{
    public string Name { get; } = name;
    public string JsonName { get; } = jsonName;
    public string Access { get; } = access;
    public OutputShape Shape { get; } = shape;
}

internal sealed class OutputDerived(OutputShape shape, object? discriminator)
{
    public OutputShape Shape { get; } = shape;
    public object? Discriminator { get; } = discriminator;
}

internal sealed class OutputShape(int id, ITypeSymbol type)
{
    public int Id { get; } = id;
    public ITypeSymbol Type { get; } = type;
    public string TypeName { get; } = OutputShapes.TypeName(type);
    public string Name { get; } = type.Name;
    public OutputShapeKind Kind { get; internal set; } = OutputShapeKind.Unsupported;
    public OutputShape? Element { get; internal set; }
    public IReadOnlyList<OutputMember> Members { get; internal set; } = [];
    public IReadOnlyList<OutputDerived> Derived { get; internal set; } = [];
    public string DiscriminatorName { get; internal set; } = "$type";
}

/// <summary>Build the statically reachable output graph, including only explicitly declared subtypes.</summary>
internal sealed class OutputShapes
{
    private const string Serialization = "System.Text.Json.Serialization.";
    private static readonly SymbolDisplayFormat FullyQualified = SymbolDisplayFormat.FullyQualifiedFormat
        .WithMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers |
                                  SymbolDisplayMiscellaneousOptions.ExpandNullable);

    private static readonly DiagnosticDescriptor Unsupported = Error("SCOUT200", "Unsupported output type",
        "Cannot generate an output writer for '{0}': {1}");
    private static readonly DiagnosticDescriptor DuplicateProperty = Error("SCOUT201", "Duplicate output property",
        "Type '{0}' has multiple properties with the JSON name '{1}'");
    private static readonly DiagnosticDescriptor InvalidSubtype = Error("SCOUT202", "Invalid output subtype",
        "JsonDerivedType on '{0}' must specify a concrete object type derived from or implementing '{0}'");
    private static readonly DiagnosticDescriptor DuplicateSubtype = Error("SCOUT203", "Duplicate output subtype",
        "Type '{0}' declares derived type '{1}' more than once");
    private static readonly DiagnosticDescriptor DuplicateDiscriminator = Error("SCOUT204", "Duplicate type discriminator",
        "Type '{0}' declares discriminator '{1}' more than once");
    private static readonly DiagnosticDescriptor DiscriminatorConflict = Error("SCOUT205", "Conflicting discriminator property",
        "The type discriminator '{0}' on '{1}' conflicts with an output property of '{2}'");

    private static DiagnosticDescriptor Error(string id, string title, string message) =>
        new(id, title, message, "SuperCli", DiagnosticSeverity.Error, true);

    private readonly Action<Diagnostic> _report;
    private readonly Dictionary<ITypeSymbol, OutputShape> _cache = new(SymbolEqualityComparer.Default);
    private readonly List<OutputShape> _all = [];
    private readonly Stack<(ITypeSymbol Type, ISymbol Source)> _path = new();
    public IReadOnlyList<OutputShape> All => _all;

    internal OutputShapes(SourceProductionContext context) : this(context.ReportDiagnostic) { }
    internal OutputShapes(Action<Diagnostic> report) => _report = report;

    public static string TypeName(ITypeSymbol type) => type.ToDisplayString(FullyQualified);

    public OutputShape Get(ITypeSymbol type)
    {
        var first = _all.Count;
        var result = Find(type, type);
        // A child can point back to its parent. Validate after both property lists have been built.
        for (int i = first; i < _all.Count; ++i)
        {
            var model = _all[i];
            if (!model.Derived.Any(d => d.Discriminator != null)) continue;
            if (CheckConflict(model, model)) continue;
            foreach (var d in model.Derived)
                if (d.Discriminator != null) CheckConflict(model, d.Shape);
        }
        return result;
    }

    private bool CheckConflict(OutputShape model, OutputShape candidate)
    {
        if (!candidate.Members.Any(m => m.JsonName == model.DiscriminatorName)) return false;
        _report(Diagnostic.Create(DiscriminatorConflict, LocationOf(model.Type),
            model.DiscriminatorName, model.Type, candidate.Type));
        return true;
    }

    private OutputShape Find(ITypeSymbol type, ISymbol source)
    {
        if (_cache.TryGetValue(type, out var cached)) return cached;
        // Reserve the method ID before visiting properties so recursive DTOs terminate.
        var shape = new OutputShape(_all.Count, type);
        _cache.Add(type, shape);
        _all.Add(shape);
        // Node<T>.Next: Node<T[]> never reuses a closed type. Track growth along this
        // branch only, so unwrapping e.g. Box<Box<int>> still reaches its scalar.
        if (type is INamedTypeSymbol { IsGenericType: true } generic && Expands(generic, source))
        {
            _report(Diagnostic.Create(Unsupported, LocationOf(source), type,
                "recursive generic output types must have a finite set of instantiations"));
            return shape;
        }
        _path.Push((type, source));
        Build(shape, source);
        _path.Pop();
        return shape;
    }

    private bool Expands(INamedTypeSymbol type, ISymbol source)
    {
        int previous = 0;
        foreach (var (ancestor, origin) in _path)
        {
            // A non-generic declaration cannot propagate any of its ancestors' type parameters.
            if (ancestor is INamedTypeSymbol { IsGenericType: false }) break;
            if (!SymbolEqualityComparer.Default.Equals(source.OriginalDefinition, origin.OriginalDefinition)) continue;
            if (!SymbolEqualityComparer.Default.Equals(type.OriginalDefinition, ancestor.OriginalDefinition)) continue;
            // Allow substitutions to settle, then check whether a type argument is
            // reintroduced inside a new wrapper in the same slot, e.g. int[] -> int[][].
            if (++previous > type.Arity && Arguments(type).Zip(Arguments(ancestor), Wraps).Any(grows => grows))
                return true;
        }
        return false;
    }

    private static IEnumerable<ITypeSymbol> Arguments(ITypeSymbol type)
    {
        if (type is IArrayTypeSymbol array) yield return array.ElementType;
        for (var named = type as INamedTypeSymbol; named != null; named = named.ContainingType)
            foreach (var argument in named.TypeArguments) yield return argument;
    }

    private static bool Wraps(ITypeSymbol type, ITypeSymbol previous) =>
        Arguments(type).Any(a => SymbolEqualityComparer.Default.Equals(a, previous) || Wraps(a, previous));

    private void Build(OutputShape shape, ISymbol source)
    {
        var type = shape.Type;
        void Reject(string reason) => _report(Diagnostic.Create(Unsupported, LocationOf(source), type, reason));
        void Sequence(OutputShapeKind kind, ITypeSymbol element)
        {
            shape.Kind = kind;
            shape.Element = Find(element, source);
            if (shape.Element.Kind == OutputShapeKind.Stream)
                Reject("async streams are supported only as the command result");
        }

        if (type is IArrayTypeSymbol { IsSZArray: true } array)
        {
            Sequence(OutputShapeKind.Collection, array.ElementType);
            return;
        }

        if (type is not INamedTypeSymbol named || named.IsAnonymousType || named.IsUnboundGenericType ||
            named.IsRefLikeType || named.IsTupleType || named.IsStatic ||
            named.SpecialType is SpecialType.System_Void or SpecialType.System_Object ||
            named.TypeKind is not (TypeKind.Class or TypeKind.Struct or TypeKind.Interface or TypeKind.Enum) ||
            !Visible(named))
        {
            Reject("an accessible, statically known output type is required");
            return;
        }

        if (named.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
        {
            Sequence(OutputShapeKind.Nullable, named.TypeArguments[0]);
            return;
        }

        if (named.TypeKind == TypeKind.Enum || named.SpecialType is
            SpecialType.System_String or SpecialType.System_Char or SpecialType.System_Boolean or
            SpecialType.System_Byte or SpecialType.System_SByte or SpecialType.System_Int16 or
            SpecialType.System_UInt16 or SpecialType.System_Int32 or SpecialType.System_UInt32 or
            SpecialType.System_Int64 or SpecialType.System_UInt64 or SpecialType.System_Single or
            SpecialType.System_Double or SpecialType.System_Decimal or SpecialType.System_DateTime ||
            shape.TypeName is "global::System.Guid" or "global::System.DateTimeOffset" or
                "global::System.TimeSpan" or "global::System.DateOnly" or "global::System.TimeOnly")
        {
            shape.Kind = OutputShapeKind.Scalar;
            return;
        }
        if (shape.TypeName == "global::System.Text.Json.JsonElement")
        {
            shape.Kind = OutputShapeKind.RawJson;
            return;
        }

        if (named is { Name: "IAsyncEnumerable", Arity: 1, ContainingType: null } &&
            named.ContainingNamespace.ToDisplayString() == "System.Collections.Generic")
        {
            Sequence(OutputShapeKind.Stream, named.TypeArguments[0]);
            return;
        }

        var sequences = named.AllInterfaces.Concat(new[] { named })
            .Where(i => i.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T)
            .ToArray();
        if (sequences.Length == 1)
        {
            Sequence(OutputShapeKind.Collection, sequences[0].TypeArguments[0]);
            return;
        }
        if (sequences.Length > 1 ||
            named.SpecialType == SpecialType.System_Collections_IEnumerable ||
            named.AllInterfaces.Any(i => i.SpecialType == SpecialType.System_Collections_IEnumerable))
        {
            Reject("collection must have a single IEnumerable<T> element type");
            return;
        }

        shape.Kind = OutputShapeKind.Object;
        shape.Members = ReadMembers(named);
        shape.Derived = ReadDerived(shape, named);
    }

    private static bool Visible(INamedTypeSymbol type)
    {
        for (var t = type; t != null; t = t.ContainingType)
            if (t.IsFileLocal || t.DeclaredAccessibility is not
                (Accessibility.Public or Accessibility.Internal or Accessibility.ProtectedOrInternal)) return false;
        return true;
    }

    private static IEnumerable<INamedTypeSymbol> Hierarchy(INamedTypeSymbol type)
    {
        if (type.TypeKind == TypeKind.Interface)
        {
            yield return type;
            foreach (var parent in type.AllInterfaces) yield return parent;
        }
        else
        {
            for (var t = type; t != null && t.SpecialType != SpecialType.System_Object; t = t.BaseType)
                yield return t;
        }
    }

    private IReadOnlyList<OutputMember> ReadMembers(INamedTypeSymbol type)
    {
        var result = new List<OutputMember>();
        var properties = new HashSet<string>(StringComparer.Ordinal);
        var jsonNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var owner in Hierarchy(type))
        {
            foreach (var p in owner.GetMembers().OfType<IPropertySymbol>())
            {
                // Most-derived declarations win, including overrides carrying JsonIgnore.
                if (p.IsStatic || p.IsIndexer || !p.CanBeReferencedByName ||
                    p.GetMethod?.DeclaredAccessibility != Accessibility.Public || !properties.Add(p.Name)) continue;
                var attributes = p.GetAttributes();
                var ignore = attributes.FirstOrDefault(a => Is(a, "JsonIgnoreAttribute"));
                if (ignore != null)
                {
                    var condition = ignore.NamedArguments.FirstOrDefault(a => a.Key == "Condition").Value.Value;
                    if (condition is null or 1 or 4) continue; // Always or WhenWriting
                }
                var rename = attributes.FirstOrDefault(a => Is(a, "JsonPropertyNameAttribute"));
                var jsonName = rename?.ConstructorArguments.FirstOrDefault().Value as string ??
                               char.ToLowerInvariant(p.Name[0]) + p.Name.Substring(1);
                if (!jsonNames.Add(jsonName))
                    _report(Diagnostic.Create(DuplicateProperty, LocationOf(p), type, jsonName));
                var child = Find(p.Type, p);
                if (child.Kind == OutputShapeKind.Stream)
                    _report(Diagnostic.Create(Unsupported, LocationOf(p), p.Type,
                        "async streams are supported only as the command result"));
                var receiver = SymbolEqualityComparer.Default.Equals(owner, type) ? "v" : $"(({TypeName(owner)})v)";
                var member = SyntaxFacts.GetKeywordKind(p.Name) == SyntaxKind.None ? p.Name : "@" + p.Name;
                result.Add(new OutputMember(p.Name, jsonName, receiver + "." + member, child));
            }
        }
        return result;
    }

    private IReadOnlyList<OutputDerived> ReadDerived(OutputShape shape, INamedTypeSymbol type)
    {
        var attributes = type.GetAttributes();
        var options = attributes.FirstOrDefault(a => Is(a, "JsonPolymorphicAttribute"));
        if (options != null)
            foreach (var arg in options.NamedArguments)
                if (arg.Key == "TypeDiscriminatorPropertyName" && arg.Value.Value is string name)
                    shape.DiscriminatorName = name;

        var result = new List<OutputDerived>();
        var seen = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        var labels = new HashSet<object>();
        foreach (var attr in attributes.Where(a => Is(a, "JsonDerivedTypeAttribute")))
        {
            var location = attr.ApplicationSyntaxReference?.GetSyntax().GetLocation() ?? LocationOf(type);
            var args = attr.ConstructorArguments;
            if (args.Length == 0 || args[0].Value is not INamedTypeSymbol derived ||
                derived.IsAbstract || derived.IsUnboundGenericType ||
                !Hierarchy(derived).Skip(1).Concat(derived.AllInterfaces).Contains(type, SymbolEqualityComparer.Default))
            {
                _report(Diagnostic.Create(InvalidSubtype, location, type));
                continue;
            }
            if (!seen.Add(derived))
            {
                _report(Diagnostic.Create(DuplicateSubtype, location, type, derived));
                continue;
            }
            var discriminator = args.Length > 1 ? args[1].Value : null;
            if (discriminator != null && !labels.Add(discriminator))
            {
                _report(Diagnostic.Create(DuplicateDiscriminator, location, type, discriminator));
                continue;
            }
            var subtype = Find(derived, type);
            if (subtype.Kind != OutputShapeKind.Object)
            {
                _report(Diagnostic.Create(InvalidSubtype, location, type));
                continue;
            }
            result.Add(new OutputDerived(subtype, discriminator));
        }
        return result;
    }

    private static bool Is(AttributeData attribute, string name) =>
        attribute.AttributeClass?.ToDisplayString() == Serialization + name;

    private static Location LocationOf(ISymbol symbol) =>
        symbol.Locations.FirstOrDefault(l => l.IsInSource) ?? Location.None;
}
