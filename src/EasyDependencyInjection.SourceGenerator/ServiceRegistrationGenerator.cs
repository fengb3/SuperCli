using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace EasyDependencyInjection.SourceGenerator;

[Generator]
public sealed class ServiceRegistrationGenerator : IIncrementalGenerator
{
    private const string TransientAttributeFullName = "EasyDependencyInjection.ServiceRegister.TransientAttribute";
    private const string TransientAsAttributePrefix = "EasyDependencyInjection.ServiceRegister.Transient.AsAttribute";
    private const string ScopedAttributeFullName = "EasyDependencyInjection.ServiceRegister.ScopedAttribute";
    private const string ScopedAsAttributePrefix = "EasyDependencyInjection.ServiceRegister.Scoped.AsAttribute";
    private const string SingletonAttributeFullName = "EasyDependencyInjection.ServiceRegister.SingletonAttribute";
    private const string SingletonAsAttributePrefix = "EasyDependencyInjection.ServiceRegister.Singleton.AsAttribute";
    private const string FromServicesAttributeFullName = "EasyDependencyInjection.FromServicesAttribute";

    private static readonly DiagnosticDescriptor ServiceTypeNotAssignable = new(
        id: "EDI001",
        title: "Service type is not assignable from implementation type",
        messageFormat: "Type '{0}' does not implement or inherit from '{1}'",
        category: "ServiceRegister",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "The implementation type must be assignable to the service type specified in [ServiceRegister.X.As<T>].");

    private static readonly DiagnosticDescriptor PropertyHasNoSetter = new(
        id: "EDI002",
        title: "Property marked [FromServices] has no public setter",
        messageFormat: "Property '{0}' on '{1}' is marked [FromServices] but has no public setter",
        category: "ServiceRegister",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Properties marked with [FromServices] must have a public set accessor.");

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var registrations = context.SyntaxProvider
            .CreateSyntaxProvider(
                predicate: static (node, _) => node is ClassDeclarationSyntax { AttributeLists.Count: > 0 },
                transform: static (ctx, _) => GetServiceRegistrationModel(ctx))
            .Where(static m => m is not null)
            .Collect();

        var rootNamespaces = context.AnalyzerConfigOptionsProvider
            .Select(static (options, _) =>
                options.GlobalOptions.TryGetValue("build_property.RootNamespace", out var ns) ? ns : "");

        var registrationsWithNamespace = registrations.Combine(rootNamespaces);

        context.RegisterSourceOutput(registrationsWithNamespace, (spc, pair) =>
        {
            var models = pair.Left;
            var rootNamespace = pair.Right;

            var modelList = models.Where(m => m is not null).Select(m => m!).ToList();

            // Report EDI001: type not assignable
            foreach (var model in modelList.Where(m => !m.IsValidAssignment))
            {
                spc.ReportDiagnostic(Diagnostic.Create(
                    ServiceTypeNotAssignable,
                    model.Location,
                    model.ImplementationType,
                    model.ServiceType));
            }

            // Report EDI002: property has no setter
            foreach (var model in modelList)
            {
                foreach (var prop in model.InjectedProperties.Where(p => !p.HasSetter))
                {
                    spc.ReportDiagnostic(Diagnostic.Create(
                        PropertyHasNoSetter,
                        model.Location,
                        prop.Name,
                        model.ImplementationType));
                }
            }

            // Only emit for valid models with all injected properties having setters
            var validModels = modelList
                .Where(m => m.IsValidAssignment)
                .Where(m => m.InjectedProperties.All(p => p.HasSetter))
                .ToList();

            if (validModels.Count == 0)
                return;

            var sourceText = ServiceRegistrationEmitter.Emit(validModels, rootNamespace);
            spc.AddSource("ServiceRegistrationExtensions.g.cs", SourceText.From(sourceText, Encoding.UTF8));
        });
    }

    private static ServiceRegistrationModel? GetServiceRegistrationModel(GeneratorSyntaxContext context)
    {
        var classDecl = (ClassDeclarationSyntax)context.Node;
        var semanticModel = context.SemanticModel;
        var typeSymbol = semanticModel.GetDeclaredSymbol(classDecl) as INamedTypeSymbol;

        if (typeSymbol is null)
            return null;

        if (typeSymbol.IsAbstract || typeSymbol.IsStatic)
            return null;

        if (typeSymbol.TypeParameters.Length > 0 && typeSymbol.TypeArguments.Length == 0)
            return null;

        var fullyQualifiedFormat = new SymbolDisplayFormat(
            globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Omitted,
            typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
            genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters);

        ServiceLifetime? lifetime = null;
        ITypeSymbol? serviceTypeSymbol = null;

        foreach (var attr in typeSymbol.GetAttributes())
        {
            if (attr.AttributeClass is null)
                continue;

            var attrName = attr.AttributeClass.ToDisplayString(fullyQualifiedFormat);

            if (attrName == TransientAttributeFullName)
            {
                lifetime = ServiceLifetime.Transient;
            }
            else if (attrName.StartsWith(TransientAsAttributePrefix))
            {
                lifetime = ServiceLifetime.Transient;
                serviceTypeSymbol = attr.AttributeClass.TypeArguments.FirstOrDefault();
            }
            else if (attrName == ScopedAttributeFullName)
            {
                lifetime = ServiceLifetime.Scoped;
            }
            else if (attrName.StartsWith(ScopedAsAttributePrefix))
            {
                lifetime = ServiceLifetime.Scoped;
                serviceTypeSymbol = attr.AttributeClass.TypeArguments.FirstOrDefault();
            }
            else if (attrName == SingletonAttributeFullName)
            {
                lifetime = ServiceLifetime.Singleton;
            }
            else if (attrName.StartsWith(SingletonAsAttributePrefix))
            {
                lifetime = ServiceLifetime.Singleton;
                serviceTypeSymbol = attr.AttributeClass.TypeArguments.FirstOrDefault();
            }
        }

        if (lifetime is null)
            return null;

        var model = new ServiceRegistrationModel
        {
            Lifetime = lifetime.Value,
            ImplementationType = typeSymbol.ToDisplayString(fullyQualifiedFormat),
            Location = classDecl.Identifier.GetLocation()
        };

        if (serviceTypeSymbol is not null)
        {
            model.ServiceType = serviceTypeSymbol.ToDisplayString(fullyQualifiedFormat);

            var csharpCompilation = (CSharpCompilation)semanticModel.Compilation;
            var conversion = csharpCompilation.ClassifyConversion(typeSymbol, serviceTypeSymbol);
            model.IsValidAssignment = conversion.Exists &&
                                      (conversion.IsIdentity || conversion.IsReference || conversion.IsBoxing);
        }
        else
        {
            model.IsValidAssignment = true;
        }

        // --- Scan constructor parameters ---
        var ctors = typeSymbol.InstanceConstructors
            .Where(c => c.DeclaredAccessibility == Accessibility.Public)
            .ToList();

        // Pick the constructor with the most parameters
        var primaryCtor = ctors.OrderByDescending(c => c.Parameters.Length).FirstOrDefault();

        if (primaryCtor is not null && primaryCtor.Parameters.Length > 0)
        {
            foreach (var param in primaryCtor.Parameters)
            {
                var hasFromServices = param.GetAttributes().Any(a =>
                    a.AttributeClass is not null &&
                    a.AttributeClass.ToDisplayString(fullyQualifiedFormat) == FromServicesAttributeFullName);

                model.ConstructorParameters.Add(new ConstructorParameterModel
                {
                    Name = param.Name,
                    Type = param.Type.ToDisplayString(fullyQualifiedFormat),
                    HasFromServices = hasFromServices,
                    HasDefaultValue = param.HasExplicitDefaultValue,
                    DefaultValueExpr = param.HasExplicitDefaultValue
                        ? FormatDefaultValue(param.ExplicitDefaultValue, param.Type)
                        : null
                });
            }
        }

        // --- Scan [FromServices] properties ---
        foreach (var member in typeSymbol.GetMembers())
        {
            if (member is not IPropertySymbol property)
                continue;

            var hasFromServices = property.GetAttributes().Any(a =>
                a.AttributeClass is not null &&
                a.AttributeClass.ToDisplayString(fullyQualifiedFormat) == FromServicesAttributeFullName);

            if (hasFromServices)
            {
                model.InjectedProperties.Add(new PropertyInjectionModel
                {
                    Name = property.Name,
                    Type = property.Type.ToDisplayString(fullyQualifiedFormat),
                    HasSetter = property.SetMethod is not null &&
                                property.SetMethod.DeclaredAccessibility == Accessibility.Public
                });
            }
        }

        // If the class needs a factory (has injected properties or ctor params with [FromServices]),
        // mark ALL constructor params as resolvable from SP in the factory lambda
        if (model.NeedsFactory)
        {
            foreach (var ctorParam in model.ConstructorParameters)
            {
                if (!ctorParam.HasFromServices)
                    ctorParam.HasFromServices = true;
            }
        }

        return model;
    }

    private static string? FormatDefaultValue(object? value, ITypeSymbol type)
    {
        if (value is null) return "null";
        if (value is bool b) return b ? "true" : "false";
        if (value is string s) return $"\"{s}\"";
        if (value is char c) return $"'{c}'";
        if (value.GetType().IsEnum) return $"{type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)}.{value}";
        return value.ToString();
    }
}
