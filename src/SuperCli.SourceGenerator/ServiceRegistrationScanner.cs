using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

[assembly: InternalsVisibleTo("SuperCli.PluginTests")]

namespace SuperCli.SourceGenerator;

internal static class ServiceRegistrationScanner
{
    private static readonly ConditionalWeakTable<Compilation, Compilation> DiscoveryCompilations = new();

    private const string RegistrationTypeName = "SuperCli.ServiceRegistration";
    private const string ImportMethod = "ImportService";
    private const string ConstructGenericMethod = "MakeGenericMethod";

    private static readonly DiagnosticDescriptor InvalidContract = new("SCGEN201", "Invalid service contract",
        "Service registration '{0}' requires a concrete public non-generic interface. Found '{1}'.",
        "SuperCli", DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor ReservedLoggingContract = new("SCGEN201", "Invalid service contract",
        "The SDK reserves '{0}' for plugin logging. Use {1}().",
        "SuperCli", DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor ReflectedRegistration = new("SCGEN201", "Invalid service contract",
        "Service registration '{0}' must directly specify a concrete public non-generic interface",
        "SuperCli", DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor InvalidArgument = new("SCGEN202", "Invalid service export argument",
        "Service export '{0}' must be a non-empty string constant when specified",
        "SuperCli", DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor ConflictingExport = new("SCGEN203", "Conflicting service exports",
        "Service exports for contract '{0}' and key {1} must each have a unique name. {2}.",
        "SuperCli", DiagnosticSeverity.Error, true);

    internal static IncrementalValueProvider<ServiceRegistrationCatalog> CreateProvider(
        IncrementalGeneratorInitializationContext context)
        => context.SyntaxProvider.CreateSyntaxProvider(
                static (node, _) => node is InvocationExpressionSyntax call && IsCandidate(call),
                static (ctx, token) => ReadSourceCall((InvocationExpressionSyntax)ctx.Node, ctx.SemanticModel, token))
            .Where(static call => call is not null)
            .Collect()
            .Select(static (calls, _) => Collect(calls));

    private static ServiceRegistrationCall? ReadSourceCall(InvocationExpressionSyntax call, SemanticModel model,
        CancellationToken token)
    {
        // A source generator cannot see its own output. Model the generated factory's return type
        // so 'var builder = CliApplication.CreateBuilder()' binds the real extension methods.
        var compilation = model.Compilation;
        if (compilation.GetTypeByMetadataName("SuperCli.CliApplication") == null)
        {
            var discovery = DiscoveryCompilations.GetValue(compilation, original =>
                original.AddSyntaxTrees(CSharpSyntaxTree.ParseText(
                    "namespace SuperCli { internal sealed class CliApplication { public static CliApplicationBuilder CreateBuilder() => throw null; } }",
                    (CSharpParseOptions)call.SyntaxTree.Options)));
            model = discovery.GetSemanticModel(call.SyntaxTree);
        }
        return ReadCall(call, model, token);
    }

    private static bool IsCandidate(InvocationExpressionSyntax call)
    {
        var name = call.Expression switch
        {
            SimpleNameSyntax simple => simple.Identifier.ValueText,
            MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
            MemberBindingExpressionSyntax member => member.Name.Identifier.ValueText,
            _ => null
        };
        return name == ConstructGenericMethod || IsRegistrationMethod(name);
    }

    private static bool IsRegistrationMethod(string? name) => name == ImportMethod || name == "ImportHostLogging" || GetLifetime(name).HasValue;

    private static bool IsLoggingMethod(string name) => name is "ImportHostLogging" or "ExportPluginLogging";

    private static ServiceRegistrationLifetime? GetLifetime(string? name) => name switch
    {
        "ExportSingleton" or "ExportPluginLogging" => ServiceRegistrationLifetime.Singleton,
        "ExportScoped" => ServiceRegistrationLifetime.Scoped,
        "ExportTransient" => ServiceRegistrationLifetime.Transient,
        _ => null
    };

    internal static ServiceRegistrationCall? ReadCall(InvocationExpressionSyntax call, SemanticModel model,
        CancellationToken token)
    {
        var registrationType = model.Compilation.GetTypeByMetadataName(RegistrationTypeName);
        if (registrationType?.ContainingAssembly.Name != "SuperCli")
            return null;

        var bound = model.GetOperation(call, token);
        var operation = bound as IInvocationOperation;
        if (operation?.TargetMethod.Name == ConstructGenericMethod)
            return ReadReflectionCall(operation, model, registrationType, token);

        var candidates = bound is IDynamicInvocationOperation
            ? model.GetMemberGroup(call.Expression, token)
            : operation is null ? model.GetSymbolInfo(call, token).CandidateSymbols : [];
        var method = operation?.TargetMethod ?? candidates
            .OfType<IMethodSymbol>().FirstOrDefault(candidate => IsRegistrationMethod(candidate, registrationType));
        if (method is null || !IsRegistrationMethod(method, registrationType))
            return null;

        var location = call.GetLocation();
        var loggingContract = registrationType.ContainingAssembly.GetTypeByMetadataName("SuperCli.Plugins.Logging.IPluginLog");
        bool loggingMethod = IsLoggingMethod(method.Name);
        var contractType = loggingMethod ? loggingContract! : method.TypeArguments[0];
        if (!loggingMethod && SymbolEqualityComparer.Default.Equals(contractType, loggingContract))
            return Error(Diagnostic.Create(ReservedLoggingContract, location, contractType.ToDisplayString(),
                method.Name == ImportMethod ? "ImportHostLogging" : "ExportPluginLogging"));
        if (contractType is not INamedTypeSymbol contract || contract.TypeKind != TypeKind.Interface ||
            !IsPublicNonGeneric(contract))
            return Error(Diagnostic.Create(InvalidContract, location, method.Name, contractType.ToDisplayString()));

        // An export resolver can reference generated members that Roslyn cannot bind yet.
        // Recover only an unambiguous framework candidate with an explicit lambda resolver.
        if (bound is not (IInvocationOperation or IDynamicInvocationOperation) &&
            (bound is not IInvalidOperation || candidates.Length != 1 ||
             !IsResolverLambda(FindSyntaxArgument(call, method, "resolve")?.Expression)))
            return null;

        var diagnostics = ImmutableArray.CreateBuilder<Diagnostic>();
        var lifetime = GetLifetime(method.Name);
        IOperation? Argument(string parameter) => bound is IInvalidOperation
            ? FindSyntaxArgument(call, method, parameter) is { } argument ? model.GetOperation(argument.Expression, token) : null
            : FindArgument(bound!, method, parameter);
        var key = lifetime.HasValue ? ReadExportArgument(Argument("key"), "key", diagnostics) : null;
        var name = lifetime.HasValue ? ReadExportArgument(Argument("name"), "name", diagnostics) : null;
        var registration = diagnostics.Count == 0
            ? new ServiceRegistrationModel(contract, GetContractIdentity(contract), key, name, lifetime, location)
            : null;
        return new ServiceRegistrationCall(registration, diagnostics.ToImmutable());
    }

    private static bool IsResolverLambda(ExpressionSyntax? expression)
    {
        while (expression is ParenthesizedExpressionSyntax parentheses)
            expression = parentheses.Expression;
        return expression is AnonymousFunctionExpressionSyntax;
    }

    private static bool IsRegistrationMethod(IMethodSymbol method, INamedTypeSymbol registrationType)
    {
        var definition = (method.ReducedFrom ?? method).OriginalDefinition;
        return method.TypeArguments.Length == (IsLoggingMethod(definition.Name) ? 0 : 1) && IsRegistrationMethod(definition.Name) &&
            SymbolEqualityComparer.Default.Equals(definition.ContainingType, registrationType);
    }

    private static bool IsPublicNonGeneric(INamedTypeSymbol contract)
    {
        for (INamedTypeSymbol? type = contract; type is not null; type = type.ContainingType)
        {
            if (type.DeclaredAccessibility != Accessibility.Public || type.Arity != 0 || type.IsFileLocal)
                return false;
        }

        return true;
    }

    internal static (string AssemblyName, string PublicKeyToken, string MetadataName) GetContractIdentity(
        INamedTypeSymbol contract)
    {
        var names = new Stack<string>();
        for (INamedTypeSymbol? type = contract; type is not null; type = type.ContainingType)
            names.Push(type.MetadataName);

        var namespaces = new Stack<string>();
        for (var ns = contract.ContainingNamespace; !ns.IsGlobalNamespace; ns = ns.ContainingNamespace)
            namespaces.Push(ns.MetadataName);

        var metadataName = string.Join("+", names);
        if (namespaces.Count > 0) metadataName = string.Join(".", namespaces) + "." + metadataName;

        var identity = contract.ContainingAssembly.Identity;
        var publicKeyToken = string.Concat(identity.PublicKeyToken.Select(b => b.ToString("x2")));
        return (identity.Name, publicKeyToken, metadataName);
    }

    private static IOperation? FindArgument(IOperation operation, IMethodSymbol method, string parameter)
    {
        if (operation is IInvocationOperation invocation)
            return invocation.Arguments.FirstOrDefault(a => a is { ArgumentKind: ArgumentKind.Explicit } &&
                a.Parameter?.Name == parameter)?.Value;

        if (operation is IDynamicInvocationOperation dynamicInvocation)
        {
            for (var i = 0; i < dynamicInvocation.Arguments.Length; i++)
            {
                var name = dynamicInvocation.GetArgumentName(i) ?? method.Parameters.ElementAtOrDefault(i)?.Name;
                if (name == parameter) return dynamicInvocation.Arguments[i];
            }
        }

        return null;
    }

    private static ArgumentSyntax? FindSyntaxArgument(InvocationExpressionSyntax call, IMethodSymbol method, string parameter)
    {
        var args = call.ArgumentList.Arguments;
        for (int i = 0; i < args.Count; i++)
        {
            var name = args[i].NameColon?.Name.Identifier.ValueText ?? method.Parameters.ElementAtOrDefault(i)?.Name;
            if (name == parameter) return args[i];
        }
        return null;
    }

    private static string? ReadExportArgument(IOperation? value, string parameter,
        ImmutableArray<Diagnostic>.Builder diagnostics)
    {
        if (value is null) return null;

        if (value.ConstantValue is { HasValue: true, Value: string { Length: > 0 } constant })
            return constant;

        diagnostics.Add(Diagnostic.Create(InvalidArgument, value.Syntax.GetLocation(), parameter));
        return null;
    }

    private static ServiceRegistrationCall? ReadReflectionCall(IInvocationOperation operation,
        SemanticModel model, INamedTypeSymbol registrationType, CancellationToken token)
    {
        if (!SymbolEqualityComparer.Default.Equals(operation.TargetMethod.ContainingType,
                model.Compilation.GetTypeByMetadataName("System.Reflection.MethodInfo")) ||
            FollowInitializer(operation.Instance, model, token) is not IInvocationOperation lookup ||
            lookup.TargetMethod.Name != "GetMethod" ||
            !SymbolEqualityComparer.Default.Equals(lookup.TargetMethod.ContainingType,
                model.Compilation.GetTypeByMetadataName("System.Type")) ||
            FollowInitializer(lookup.Instance, model, token) is not ITypeOfOperation typeOf ||
            !SymbolEqualityComparer.Default.Equals(typeOf.TypeOperand, registrationType))
            return null;

        var name = lookup.Arguments.FirstOrDefault(a => a.Parameter?.Name == "name")?.Value.ConstantValue;
        return name is { HasValue: true, Value: string methodName } && IsRegistrationMethod(methodName)
            ? Error(Diagnostic.Create(ReflectedRegistration, operation.Syntax.GetLocation(), methodName))
            : null;
    }

    private static IOperation? FollowInitializer(IOperation? operation, SemanticModel model, CancellationToken token)
    {
        while (true)
        {
            if (operation is IConversionOperation { OperatorMethod: null } conversion)
            {
                operation = conversion.Operand;
                continue;
            }

            if (operation is IConditionalAccessInstanceOperation instance)
            {
                operation = FindConditionalReceiver(instance);
                continue;
            }

            if (operation is not ILocalReferenceOperation reference ||
                reference.Local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(token)
                    is not VariableDeclaratorSyntax { Initializer: { } initializer } declarator ||
                initializer.SpanStart >= reference.Syntax.SpanStart ||
                !IsUnchangedLocalAtUse(reference, declarator, model) ||
                model.GetOperation(initializer, token) is not IVariableInitializerOperation boundInitializer)
                return operation;

            operation = boundInitializer.Value;
        }
    }

    private static IOperation? FindConditionalReceiver(IConditionalAccessInstanceOperation instance)
    {
        for (var parent = instance.Parent; parent is not null; parent = parent.Parent)
        {
            if (parent is IConditionalAccessOperation access)
                return access.Operation;
        }

        return null;
    }

    private static bool IsUnchangedLocalAtUse(ILocalReferenceOperation reference,
        VariableDeclaratorSyntax declarator, SemanticModel model)
    {
        if (declarator.Parent?.Parent is not LocalDeclarationStatementSyntax { Parent: BlockSyntax block } declaration)
            return false;

        // A later declarator in the same statement can write the local before the next statement starts.
        var variables = declaration.Declaration.Variables;
        foreach (var following in variables.Skip(variables.IndexOf(declarator) + 1))
        {
            if (following.Initializer is not { Value: { } value }) continue;
            var initializerFlow = model.AnalyzeDataFlow(value);
            if (initializerFlow is not { Succeeded: true } ||
                initializerFlow.WrittenInside.Contains(reference.Local, SymbolEqualityComparer.Default))
                return false;
        }

        var next = block.Statements.IndexOf(declaration) + 1;
        if (next == block.Statements.Count) return true;

        var first = block.Statements[next];
        var flow = model.AnalyzeDataFlow(first, block.Statements.Last());
        if (flow is not { Succeeded: true }) return false;
        if (!flow.WrittenInside.Contains(reference.Local, SymbolEqualityComparer.Default)) return true;

        // A capture or jump can make a write in a later statement reach this use.
        if (flow.Captured.Contains(reference.Local, SymbolEqualityComparer.Default) ||
            block.DescendantNodes().Any(node => node is GotoStatementSyntax))
            return false;

        // Keep the enclosing statement intact so a write in a loop remains visible.
        var use = reference.Syntax.Ancestors().OfType<StatementSyntax>().FirstOrDefault(s => s.Parent == block);
        if (use is null || use.SpanStart < first.SpanStart) return false;

        var throughUse = model.AnalyzeDataFlow(first, use);
        return throughUse is { Succeeded: true } &&
            !throughUse.WrittenInside.Contains(reference.Local, SymbolEqualityComparer.Default);
    }

    private static ServiceRegistrationCall Error(Diagnostic diagnostic) => new(null, [diagnostic]);

    internal static ServiceRegistrationCatalog Collect(IEnumerable<ServiceRegistrationCall?> calls)
    {
        var registrations = new List<ServiceRegistrationModel>();
        var diagnostics = ImmutableArray.CreateBuilder<Diagnostic>();
        foreach (var call in calls)
        {
            if (call is null) continue;
            diagnostics.AddRange(call.Diagnostics);
            if (call.Registration is not null) registrations.Add(call.Registration);
        }

        var imports = registrations.Where(r => r.Lifetime is null).GroupBy(r => r.ContractId)
            .Select(g => g.First()).ToImmutableArray();
        var exports = registrations.Where(r => r.Lifetime.HasValue).ToImmutableArray();
        foreach (var group in exports.GroupBy(e => e.ContractId)
                     .SelectMany(e => e.GroupBy(registration => registration.Key, StringComparer.Ordinal)))
        {
            if (group.Count() == 1) continue;

            foreach (var names in group.GroupBy(e => e.Name, StringComparer.Ordinal))
            {
                if (names.Key is not null && names.Count() == 1) continue;

                foreach (var export in names)
                {
                    var key = export.Key is null ? "(unkeyed)" : $"'{export.Key}'";
                    var reason = names.Key is null ? "The export is missing a name" : $"Name '{names.Key}' is repeated";
                    diagnostics.Add(Diagnostic.Create(ConflictingExport, export.Location,
                        export.Contract.ToDisplayString(), key, reason));
                }
            }
        }

        return new ServiceRegistrationCatalog(imports, exports, diagnostics.ToImmutable());
    }
}

internal enum ServiceRegistrationLifetime { Singleton, Scoped, Transient }

internal sealed class ServiceRegistrationModel(INamedTypeSymbol contract,
    (string AssemblyName, string PublicKeyToken, string MetadataName) contractId, string? key, string? name,
    ServiceRegistrationLifetime? lifetime, Location location)
{
    public INamedTypeSymbol Contract { get; } = contract;
    public (string AssemblyName, string PublicKeyToken, string MetadataName) ContractId { get; } = contractId;
    public string? Key { get; } = key;
    public string? Name { get; } = name;
    public ServiceRegistrationLifetime? Lifetime { get; } = lifetime;
    public Location Location { get; } = location;
}

internal sealed class ServiceRegistrationCall(ServiceRegistrationModel? registration, ImmutableArray<Diagnostic> diagnostics)
{
    public ServiceRegistrationModel? Registration { get; } = registration;
    public ImmutableArray<Diagnostic> Diagnostics { get; } = diagnostics;
}

internal sealed class ServiceRegistrationCatalog(ImmutableArray<ServiceRegistrationModel> imports,
    ImmutableArray<ServiceRegistrationModel> exports, ImmutableArray<Diagnostic> diagnostics)
{
    public ImmutableArray<ServiceRegistrationModel> Imports { get; } = imports;
    public ImmutableArray<ServiceRegistrationModel> Exports { get; } = exports;
    public ImmutableArray<Diagnostic> Diagnostics { get; } = diagnostics;
}
