using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;

namespace SuperCli.SourceGenerator;

internal sealed class ServiceValueShape(ITypeSymbol type, string tag, ServiceValueShape? element = null,
    ServiceDtoShape? dto = null)
{
    internal ITypeSymbol Type { get; } = type;
    internal string Tag { get; } = tag;
    // Array element, nullable underlying type, or enum storage type.
    internal ServiceValueShape? Element { get; } = element;
    internal ServiceDtoShape? Dto { get; } = dto;
    internal static readonly IComparer<ServiceValueShape> Order = Comparer<ServiceValueShape>.Create(Compare);

    internal static int Compare(ServiceValueShape a, ServiceValueShape b)
    {
        var c = string.CompareOrdinal(a.Tag, b.Tag);
        if (c != 0) return c;
        if (a.Tag is "dto" or "enum")
        {
            c = ContractEncoding.CompareIdentity((INamedTypeSymbol)a.Type, (INamedTypeSymbol)b.Type);
            if (c != 0) return c;
        }
        return a.Element is null ? 0 : Compare(a.Element, b.Element!);
    }

    internal void Write(BinaryWriter writer)
    {
        ContractEncoding.WriteString(writer, Tag);
        if (Tag is "dto" or "enum") ContractEncoding.WriteIdentity(writer, (INamedTypeSymbol)Type);
        Element?.Write(writer);
    }
}

internal sealed class ServiceDtoShape(ImmutableArray<ServiceDtoProperty> properties, IMethodSymbol constructor,
    ImmutableArray<int> constructorProperties)
{
    internal ImmutableArray<ServiceDtoProperty> Properties { get; } = properties;
    internal IMethodSymbol Constructor { get; } = constructor;
    internal ImmutableArray<int> ConstructorProperties { get; } = constructorProperties;
}

internal sealed class ServiceDtoProperty(IPropertySymbol symbol, ServiceValueShape shape)
{
    internal IPropertySymbol Symbol { get; } = symbol;
    internal ServiceValueShape Shape { get; } = shape;
}

internal sealed class ServiceShapeError : Exception
{
    private static readonly DiagnosticDescriptor UnsupportedMember = new("SCGEN204", "Unsupported service member",
        "Service member '{0}': {1}", "SuperCli", DiagnosticSeverity.Error, true);
    private static readonly DiagnosticDescriptor InvalidDto = new("SCGEN205", "Invalid service data type",
        "Service member '{0}', data path '{1}': {2}", "SuperCli", DiagnosticSeverity.Error, true);
    internal Diagnostic Diagnostic { get; }
    private ServiceShapeError(Diagnostic diagnostic) => Diagnostic = diagnostic;
    internal static ServiceShapeError Member(ISymbol member, string message) =>
        new(Diagnostic.Create(UnsupportedMember, member.Locations.FirstOrDefault(), member.ToDisplayString(), message));
    internal static ServiceShapeError Shape(ISymbol member, string path, string message) =>
        new(Diagnostic.Create(InvalidDto, member.Locations.FirstOrDefault(), member.ToDisplayString(), path, message));
}

internal sealed class ServiceShapeBuilder
{
    private readonly Dictionary<ITypeSymbol, ServiceValueShape> _values = new(SymbolEqualityComparer.Default);
    private readonly List<INamedTypeSymbol> _visiting = new();
    internal IEnumerable<ServiceValueShape> Values => _values.Values;

    internal ServiceValueShape Get(ITypeSymbol type, IMethodSymbol member, string path)
    {
        if (_values.TryGetValue(type, out var existing)) return existing;

        var tag = ScalarTag(type.SpecialType);
        ServiceValueShape shape;
        if (tag != null) shape = new ServiceValueShape(type, tag);
        else if (type is IArrayTypeSymbol { IsSZArray: true } array)
            shape = new ServiceValueShape(type, "array", Get(array.ElementType, member, path + "[]"));
        else if (type is INamedTypeSymbol { EnumUnderlyingType: { } storage })
            shape = new ServiceValueShape(type, "enum", Get(storage, member, path));
        else if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
            shape = new ServiceValueShape(type, "nullable", Get(nullable.TypeArguments[0], member, path));
        else if (type is INamedTypeSymbol { TypeKind: TypeKind.Class, SpecialType: SpecialType.None } dto &&
                 !IsPlatformClass(dto))
            shape = new ServiceValueShape(type, "dto", dto: BuildDto(dto, member, path));
        else if (_visiting.Count != 0)
            throw ServiceShapeError.Shape(member, path, $"unsupported property type '{type}'");
        else throw ServiceShapeError.Member(member, $"unsupported type '{type}' at '{path}'");

        _values.Add(type, shape);
        return shape;
    }

    internal static string? ScalarTag(SpecialType type) => type switch
    {
        SpecialType.System_Void => "void",
        SpecialType.System_Boolean => "bool",
        SpecialType.System_SByte => "i8",
        SpecialType.System_Byte => "u8",
        SpecialType.System_Int16 => "i16",
        SpecialType.System_UInt16 => "u16",
        SpecialType.System_Int32 => "i32",
        SpecialType.System_UInt32 => "u32",
        SpecialType.System_Int64 => "i64",
        SpecialType.System_UInt64 => "u64",
        SpecialType.System_Char => "char",
        SpecialType.System_Single => "f32",
        SpecialType.System_Double => "f64",
        SpecialType.System_String => "string",
        _ => null
    };

    internal static string? AsyncKind(INamedTypeSymbol type)
    {
        if (!IsFrameworkAssembly(type) || type.ContainingNamespace.ToDisplayString() != "System.Threading.Tasks" ||
            type.ContainingType != null) return null;
        return type.MetadataName switch
        {
            "Task" => "task", "Task`1" => "taskOf", "ValueTask" => "valueTask", "ValueTask`1" => "valueTaskOf",
            _ => null
        };
    }

    internal static bool IsFrameworkType(ITypeSymbol type, string name)
        => type is INamedTypeSymbol named && IsFrameworkAssembly(named) && named.ToDisplayString() == name;

    private static bool IsFrameworkAssembly(INamedTypeSymbol type)
        => type.ContainingAssembly.Name is "mscorlib" or "System.Private.CoreLib" or "System.Runtime" or
            "System.Threading.Tasks" or "System.Threading.Tasks.Extensions" or "System.Threading" or "netstandard";

    private static bool IsPlatformClass(INamedTypeSymbol type)
    {
        for (var item = type; item != null && item.SpecialType != SpecialType.System_Object; item = item.BaseType)
        {
            if (IsFrameworkAssembly(item) || (item.ContainingAssembly.Name.StartsWith("System.", StringComparison.Ordinal) &&
                item.ContainingNamespace.ToDisplayString().StartsWith("System.", StringComparison.Ordinal)))
                return true;
        }
        return false;
    }

    private ServiceDtoShape BuildDto(INamedTypeSymbol dto, IMethodSymbol member, string path)
    {
        ServiceShapeError Error(string reason) => ServiceShapeError.Shape(member, path, $"DTO '{dto}': {reason}");
        if (dto.IsAbstract || !PubliclyVisible(dto))
            throw Error("a concrete public class is required");
        // Box<Box<int>> can terminate by descending into its type argument. Reject a
        // repeated generic definition that is equal or growing (Node<T> -> Node<T[]>).
        foreach (var ancestor in _visiting)
            if (SymbolEqualityComparer.Default.Equals(dto.OriginalDefinition, ancestor.OriginalDefinition) &&
                !ContainsTypeArgument(ancestor, dto))
                throw Error("recursive DTO");
        _visiting.Add(dto);
        try
        {
            var properties = new SortedDictionary<string, IPropertySymbol>(StringComparer.Ordinal);
            var overridden = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
            for (var type = dto; type != null && type.SpecialType != SpecialType.System_Object; type = type.BaseType)
            {
                foreach (var item in type.GetMembers().Where(m => !m.IsStatic && m.DeclaredAccessibility == Accessibility.Public))
                {
                    if (item is IFieldSymbol)
                        throw Error($"public field '{item.Name}' is unsupported");
                    if (item is not IPropertySymbol p || overridden.Contains(p)) continue;
                    if (p.IsIndexer || p.RefKind != RefKind.None || p.GetMethod?.DeclaredAccessibility != Accessibility.Public ||
                        p.SetMethod?.DeclaredAccessibility != Accessibility.Public || properties.ContainsKey(p.Name))
                        throw Error($"property '{p.Name}' must have a unique name and public get and set/init");
                    properties.Add(p.Name, p);
                    for (var parent = p.OverriddenProperty; parent != null; parent = parent.OverriddenProperty)
                        overridden.Add(parent);
                }
            }
            var fields = properties.Values.Select(p => new ServiceDtoProperty(p, Get(p.Type, member, path + "." + p.Name)))
                .ToImmutableArray();
            var candidates = dto.InstanceConstructors.Where(c => c.DeclaredAccessibility == Accessibility.Public)
                .Select(c => (Constructor: c, Mappings: MatchConstructor(c, fields)))
                .Where(c => !c.Mappings.IsDefault).ToList();
            if (candidates.Count != 1) throw Error("exactly one public constructor must map its parameters to properties");
            return new ServiceDtoShape(fields, candidates[0].Constructor, candidates[0].Mappings);
        }
        finally { _visiting.RemoveAt(_visiting.Count - 1); }
    }

    private static ImmutableArray<int> MatchConstructor(IMethodSymbol constructor, ImmutableArray<ServiceDtoProperty> properties)
    {
        var indices = ImmutableArray.CreateBuilder<int>();
        foreach (var parameter in constructor.Parameters)
        {
            if (parameter.RefKind != RefKind.None) return default;
            var index = -1;
            for (var i = 0; i < properties.Length; i++)
            {
                var property = properties[i].Symbol;
                if (!string.Equals(parameter.Name, property.Name, StringComparison.OrdinalIgnoreCase)) continue;
                if (index >= 0 || !SymbolEqualityComparer.Default.Equals(property.Type, parameter.Type)) return default;
                index = i;
            }
            if (index < 0 || indices.Contains(index)) return default;
            indices.Add(index);
        }
        return indices.ToImmutable();
    }

    private static bool PubliclyVisible(INamedTypeSymbol type)
    {
        for (var item = type; item != null; item = item.ContainingType)
            if (item.DeclaredAccessibility != Accessibility.Public || item.IsFileLocal) return false;
        return true;
    }

    private static bool ContainsTypeArgument(ITypeSymbol owner, INamedTypeSymbol target)
    {
        if (owner is IArrayTypeSymbol array)
            return SymbolEqualityComparer.Default.Equals(array.ElementType, target) || ContainsTypeArgument(array.ElementType, target);
        if (owner is not INamedTypeSymbol named) return false;
        return named.TypeArguments.Any(a => SymbolEqualityComparer.Default.Equals(a, target) || ContainsTypeArgument(a, target))
            || named.ContainingType != null && ContainsTypeArgument(named.ContainingType, target);
    }
}
