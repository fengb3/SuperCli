using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;

namespace SuperCli.SourceGenerator;

internal sealed class ServiceContractModel
{
    internal INamedTypeSymbol Contract { get; }
    internal (string AssemblyName, string PublicKeyToken, string MetadataName) ContractId { get; }
    internal ImmutableArray<ServiceSlot> Slots { get; }
    internal ImmutableArray<ServiceValueShape> Values { get; }
    internal byte[] CanonicalBytes { get; }
    internal byte[] Hash { get; }
    internal string GeneratedName { get; }
    internal bool Disposable { get; }
    internal bool AsyncDisposable { get; }

    private ServiceContractModel(INamedTypeSymbol contract, List<ServiceSlot> slots, ServiceShapeBuilder shapes)
    {
        Contract = contract;
        ContractId = ServiceRegistrationScanner.GetContractIdentity(contract);
        var interfaces = contract.AllInterfaces.Concat(new[] { contract });
        Disposable = interfaces.Any(i => i.SpecialType == SpecialType.System_IDisposable);
        AsyncDisposable = interfaces.Any(i => ServiceShapeBuilder.IsFrameworkType(i, "System.IAsyncDisposable"));
        slots.Sort(ServiceSlot.Compare);
        Slots = slots.ToImmutableArray();
        Values = new SortedSet<ServiceValueShape>(shapes.Values, ServiceValueShape.Order).ToImmutableArray();
        using var buffer = new MemoryStream();
        using (var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(2u);
            ContractEncoding.WriteIdentity(writer, contract);
            writer.Write((uint)slots.Count);
            foreach (var slot in slots) slot.Write(writer);
            var dtos = Values.Where(v => v.Dto != null).ToArray();
            writer.Write((uint)dtos.Length);
            foreach (var value in dtos)
            {
                ContractEncoding.WriteIdentity(writer, (INamedTypeSymbol)value.Type);
                var properties = value.Dto!.Properties;
                writer.Write((uint)properties.Length);
                foreach (var property in properties)
                {
                    ContractEncoding.WriteString(writer, property.Symbol.MetadataName);
                    property.Shape.Write(writer);
                }
            }
            // Local lifetime members affect compatibility but occupy no native slots.
            if (Disposable || AsyncDisposable)
            {
                writer.Write(Disposable);
                writer.Write(AsyncDisposable);
            }
        }
        CanonicalBytes = buffer.ToArray();
        using var sha = SHA256.Create();
        Hash = sha.ComputeHash(CanonicalBytes);
        GeneratedName = "ServiceCodecs_" + string.Concat(Hash.Select(b => b.ToString("x2")));
    }

    internal string CodecName(ServiceValueShape shape) =>
        "global::SuperCli.Generated." + GeneratedName + ".T" + Values.BinarySearch(shape, ServiceValueShape.Order);

    internal static ServiceContractModel? Create(INamedTypeSymbol contract, SourceProductionContext context)
        => Create(contract, context.ReportDiagnostic);

    internal static ServiceContractModel? Create(INamedTypeSymbol contract, Action<Diagnostic> report)
    {
        var slots = new List<ServiceSlot>();
        var shapes = new ServiceShapeBuilder();
        var valid = true;
        foreach (var type in contract.AllInterfaces.Concat(new[] { contract }))
        {
            if (type.SpecialType == SpecialType.System_IDisposable || ServiceShapeBuilder.IsFrameworkType(type, "System.IAsyncDisposable"))
                continue;
            foreach (var member in type.GetMembers())
            {
                if (member is IMethodSymbol { AssociatedSymbol: not null } || member is INamedTypeSymbol) continue;
                if (member.DeclaredAccessibility == Accessibility.Private) continue;
                try
                {
                    if (member.IsStatic || member.DeclaredAccessibility != Accessibility.Public)
                        throw ServiceShapeError.Member(member, "only public instance members are supported");
                    switch (member)
                    {
                        case IMethodSymbol { MethodKind: MethodKind.Ordinary } method:
                            slots.Add(ServiceSlot.Create(method, "method", shapes));
                            break;
                        case IPropertySymbol { IsIndexer: false } property:
                            if (property.SetMethod?.IsInitOnly == true)
                                throw ServiceShapeError.Member(property, "init-only service accessors cannot be invoked on a bound instance");
                            if (property.GetMethod is { DeclaredAccessibility: not Accessibility.Public } ||
                                property.SetMethod is { DeclaredAccessibility: not Accessibility.Public })
                                throw ServiceShapeError.Member(property, "property accessors must be public");
                            if (property.GetMethod is { DeclaredAccessibility: Accessibility.Public } get)
                                slots.Add(ServiceSlot.Create(get, "get", shapes));
                            if (property.SetMethod is { DeclaredAccessibility: Accessibility.Public } set)
                                slots.Add(ServiceSlot.Create(set, "set", shapes));
                            break;
                        default:
                            throw ServiceShapeError.Member(member, "unsupported interface member");
                    }
                }
                catch (ServiceShapeError error)
                {
                    report(error.Diagnostic);
                    valid = false;
                }
            }
        }
        return valid ? new ServiceContractModel(contract, slots, shapes) : null;
    }
}

internal sealed class ServiceSlot(IMethodSymbol member, string kind, ImmutableArray<ServiceValueShape> parameters,
    ServiceValueShape result, string asyncKind, bool hasCancellationToken)
{
    // For accessors Member is the getter/setter. Its AssociatedSymbol identifies the property.
    internal IMethodSymbol Member { get; } = member;
    internal string Kind { get; } = kind;
    internal string Name => (Member.AssociatedSymbol ?? Member).MetadataName;
    internal ImmutableArray<ServiceValueShape> Parameters { get; } = parameters;
    internal ServiceValueShape Result { get; } = result;
    internal string AsyncKind { get; } = asyncKind;
    internal bool HasCancellationToken { get; } = hasCancellationToken;

    internal static ServiceSlot Create(IMethodSymbol member, string kind, ServiceShapeBuilder shapes)
    {
        if (member.Arity != 0 || member.RefKind != RefKind.None || member.IsVararg ||
            member.Parameters.Any(p => p.RefKind != RefKind.None))
            throw ServiceShapeError.Member(member, "generic, variadic and by-reference signatures are unsupported");
        var parameters = ImmutableArray.CreateBuilder<ServiceValueShape>();
        var token = false;
        foreach (var p in member.Parameters)
        {
            if (ServiceShapeBuilder.IsFrameworkType(p.Type, "System.Threading.CancellationToken"))
            {
                if (kind != "method" || p.Ordinal != member.Parameters.Length - 1)
                    throw ServiceShapeError.Member(member, "CancellationToken must be the last method parameter");
                token = true;
            }
            else parameters.Add(shapes.Get(p.Type, member, p.Name));
        }
        var resultType = member.ReturnType;
        var asyncKind = "sync";
        if (resultType is INamedTypeSymbol named && ServiceShapeBuilder.AsyncKind(named) is { } asyncResult)
        {
            asyncKind = asyncResult;
            resultType = named.TypeArguments.FirstOrDefault() ?? named.InstanceConstructors[0].ReturnType;
        }
        var result = shapes.Get(resultType, member, "return");
        return new ServiceSlot(member, kind, parameters.ToImmutable(), result, asyncKind, token);
    }

    internal static int Compare(ServiceSlot a, ServiceSlot b)
    {
        var c = ContractEncoding.CompareIdentity(a.Member.ContainingType, b.Member.ContainingType);
        if (c != 0) return c;
        c = string.CompareOrdinal(a.Name, b.Name);
        if (c != 0) return c;
        c = string.CompareOrdinal(a.Kind, b.Kind);
        if (c != 0) return c;
        c = ContractEncoding.CompareSequence(a.Parameters, b.Parameters, ServiceValueShape.Compare);
        if (c != 0) return c;
        c = ServiceValueShape.Compare(a.Result, b.Result);
        if (c != 0) return c;
        c = string.CompareOrdinal(a.AsyncKind, b.AsyncKind);
        return c != 0 ? c : a.HasCancellationToken.CompareTo(b.HasCancellationToken);
    }

    internal void Write(BinaryWriter writer)
    {
        ContractEncoding.WriteIdentity(writer, Member.ContainingType);
        ContractEncoding.WriteString(writer, Name);
        ContractEncoding.WriteString(writer, Kind);
        writer.Write((uint)Parameters.Length);
        foreach (var parameter in Parameters) parameter.Write(writer);
        Result.Write(writer);
        ContractEncoding.WriteString(writer, AsyncKind);
        writer.Write(HasCancellationToken);
    }
}

internal static class ContractEncoding
{
    internal static void WriteString(BinaryWriter writer, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        writer.Write((uint)bytes.Length);
        writer.Write(bytes);
    }

    // The enclosing metadata name contains each arity. A constructed name also carries
    // its outer-to-inner, position-ordered type arguments.
    internal static void WriteIdentity(BinaryWriter writer, INamedTypeSymbol type)
    {
        var (assembly, token, name) = ServiceRegistrationScanner.GetContractIdentity(type);
        WriteString(writer, assembly);
        WriteString(writer, token);
        WriteString(writer, name);
        if (type.IsGenericType)
        {
            var args = TypeArguments(type);
            writer.Write((uint)args.Length);
            foreach (var arg in args) WriteTypeArgument(writer, arg);
        }
    }

    private static ImmutableArray<ITypeSymbol> TypeArguments(INamedTypeSymbol type)
        => type.ContainingType is null ? type.TypeArguments : TypeArguments(type.ContainingType).AddRange(type.TypeArguments);

    private static string ArgumentTag(ITypeSymbol type)
        => type.TypeKind == TypeKind.Dynamic || type.SpecialType == SpecialType.System_Object ? "object"
            : ServiceShapeBuilder.ScalarTag(type.SpecialType) ?? (type is IArrayTypeSymbol ? "array" : "named");

    private static void WriteTypeArgument(BinaryWriter writer, ITypeSymbol type)
    {
        WriteString(writer, ArgumentTag(type));
        if (type is IArrayTypeSymbol array)
        {
            writer.Write((uint)array.Rank);
            WriteTypeArgument(writer, array.ElementType);
        }
        else if (ArgumentTag(type) == "named") WriteIdentity(writer, (INamedTypeSymbol)type);
    }

    internal static int CompareIdentity(INamedTypeSymbol a, INamedTypeSymbol b)
    {
        var left = ServiceRegistrationScanner.GetContractIdentity(a);
        var right = ServiceRegistrationScanner.GetContractIdentity(b);
        var c = string.CompareOrdinal(left.AssemblyName, right.AssemblyName);
        if (c != 0) return c;
        c = string.CompareOrdinal(left.PublicKeyToken, right.PublicKeyToken);
        if (c != 0) return c;
        c = string.CompareOrdinal(left.MetadataName, right.MetadataName);
        return c != 0 ? c : CompareSequence(TypeArguments(a), TypeArguments(b), CompareArgument);
    }

    private static int CompareArgument(ITypeSymbol a, ITypeSymbol b)
    {
        var c = string.CompareOrdinal(ArgumentTag(a), ArgumentTag(b));
        if (c != 0) return c;
        if (a is IArrayTypeSymbol left && b is IArrayTypeSymbol right)
        {
            c = left.Rank.CompareTo(right.Rank);
            return c != 0 ? c : CompareArgument(left.ElementType, right.ElementType);
        }
        return ArgumentTag(a) == "named" ? CompareIdentity((INamedTypeSymbol)a, (INamedTypeSymbol)b) : 0;
    }

    internal static int CompareSequence<T>(ImmutableArray<T> a, ImmutableArray<T> b, Comparison<T> compare)
    {
        for (var i = 0; i < Math.Min(a.Length, b.Length); i++)
        {
            var c = compare(a[i], b[i]);
            if (c != 0) return c;
        }
        return a.Length.CompareTo(b.Length);
    }
}
