# EasyDependencyInjection Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Build a source generator-based DI framework with service registration + property/constructor injection, replicating the ManInBlack pattern.

**Architecture:** Two projects — a zero-dependency runtime attribute library (`netstandard2.0`) and a Roslyn incremental source generator (`netstandard2.0`) that scans for `[ServiceRegister.*]` and `[FromServices]` attributes, then generates `AddAutoRegisteredServices()` with factory lambdas when injection is needed.

**Tech Stack:** .NET Source Generators (IIncrementalGenerator), Microsoft.CodeAnalysis.CSharp 4.11.0, Fengb3.EasyCodeBuilder 0.1.6, Microsoft.Extensions.DependencyInjection

---

### Task 1: Create EasyDependencyInjection runtime library

**Files:**
- Create: `src/EasyDependencyInjection/EasyDependencyInjection.csproj`
- Create: `src/EasyDependencyInjection/ServiceRegister.cs`
- Create: `src/EasyDependencyInjection/FromServicesAttribute.cs`

- [ ] **Step 1: Create project directory**

```bash
mkdir -p src/EasyDependencyInjection
```

- [ ] **Step 2: Create EasyDependencyInjection.csproj**

```xml
<Project Sdk="Microsoft.NET.Sdk">

  <PropertyGroup>
    <TargetFramework>netstandard2.0</TargetFramework>
    <Nullable>enable</Nullable>
    <LangVersion>latest</LangVersion>
  </PropertyGroup>

</Project>
```

- [ ] **Step 3: Create ServiceRegister.cs**

```csharp
using System;

namespace EasyDependencyInjection;

public class ServiceRegister
{
    /// <summary>
    /// 注册为瞬态服务
    /// </summary>
    [AttributeUsage(AttributeTargets.Class)]
    public class TransientAttribute : Attribute;

    public class Transient
    {
        /// <summary>
        /// 注册为瞬态服务，并指定服务类型
        /// </summary>
        [AttributeUsage(AttributeTargets.Class)]
        public class AsAttribute<T> : Attribute;
    }

    /// <summary>
    /// 注册为作用域服务
    /// </summary>
    [AttributeUsage(AttributeTargets.Class)]
    public class ScopedAttribute : Attribute;

    public class Scoped
    {
        /// <summary>
        /// 注册为作用域服务，并指定服务类型
        /// </summary>
        [AttributeUsage(AttributeTargets.Class)]
        public class AsAttribute<T> : Attribute;
    }

    /// <summary>
    /// 注册为单例服务
    /// </summary>
    [AttributeUsage(AttributeTargets.Class)]
    public class SingletonAttribute : Attribute;

    public class Singleton
    {
        /// <summary>
        /// 注册为单例服务，并指定服务类型
        /// </summary>
        [AttributeUsage(AttributeTargets.Class)]
        public class AsAttribute<T> : Attribute;
    }
}
```

- [ ] **Step 4: Create FromServicesAttribute.cs**

```csharp
using System;

namespace EasyDependencyInjection;

/// <summary>
/// 标注在属性或构造函数参数上，指示该依赖从 DI 容器中解析。
/// 仅对同时标注了 [ServiceRegister.*] 的类生效。
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
public class FromServicesAttribute : Attribute;
```

- [ ] **Step 5: Commit**

```bash
git add src/EasyDependencyInjection/
git commit -m "feat: add EasyDependencyInjection runtime library with ServiceRegister and FromServices attributes"
```

---

### Task 2: Create SourceGenerator project and models

**Files:**
- Create: `src/EasyDependencyInjection.SourceGenerator/EasyDependencyInjection.SourceGenerator.csproj`
- Create: `src/EasyDependencyInjection.SourceGenerator/ServiceRegistrationModel.cs`

- [ ] **Step 1: Create project directory**

```bash
mkdir -p src/EasyDependencyInjection.SourceGenerator
```

- [ ] **Step 2: Create EasyDependencyInjection.SourceGenerator.csproj**

```xml
<Project Sdk="Microsoft.NET.Sdk">

  <PropertyGroup>
    <TargetFramework>netstandard2.0</TargetFramework>
    <EnforceExtendedAnalyzerRules>true</EnforceExtendedAnalyzerRules>
    <IsRoslynComponent>true</IsRoslynComponent>
    <Nullable>enable</Nullable>
    <LangVersion>latest</LangVersion>
    <NoWarn>RS2008</NoWarn>
    <GetTargetPathDependsOn>$(GetTargetPathDependsOn);GetDependencyTargetPaths</GetTargetPathDependsOn>
  </PropertyGroup>

  <ItemGroup>
    <PackageReference Include="Fengb3.EasyCodeBuilder" Version="0.1.6" GeneratePathProperty="true" PrivateAssets="all" />
    <PackageReference Include="Microsoft.CodeAnalysis.CSharp" Version="4.11.0" PrivateAssets="all" />
  </ItemGroup>

  <Target Name="GetDependencyTargetPaths">
    <ItemGroup>
      <TargetPathWithTargetPlatformMoniker
        Include="$(PkgFengb3_EasyCodeBuilder)/lib/netstandard2.0/*.dll"
        IncludeRuntimeDependency="false"
        Condition="'$(PkgFengb3_EasyCodeBuilder)' != ''" />
    </ItemGroup>
  </Target>

</Project>
```

- [ ] **Step 3: Create ServiceRegistrationModel.cs**

This file contains the `ServiceLifetime` enum, `ServiceRegistrationModel`, `ConstructorParameterModel`, and `PropertyInjectionModel`.

```csharp
using System.Collections.Generic;
using Microsoft.CodeAnalysis;

namespace EasyDependencyInjection.SourceGenerator;

public enum ServiceLifetime
{
    Transient,
    Scoped,
    Singleton
}

public sealed class ServiceRegistrationModel
{
    public ServiceLifetime Lifetime { get; set; }
    public string ImplementationType { get; set; } = "";
    public string? ServiceType { get; set; }
    public bool IsValidAssignment { get; set; }
    public Location? Location { get; set; }
    public List<ConstructorParameterModel> ConstructorParameters { get; set; } = [];
    public List<PropertyInjectionModel> InjectedProperties { get; set; } = [];
    public bool NeedsFactory => ConstructorParameters.Count > 0 || InjectedProperties.Count > 0;
}

public sealed class ConstructorParameterModel
{
    public string Name { get; set; } = "";
    public string Type { get; set; } = "";
    public bool HasFromServices { get; set; }
    public bool HasDefaultValue { get; set; }
    public string? DefaultValueExpr { get; set; }
}

public sealed class PropertyInjectionModel
{
    public string Name { get; set; } = "";
    public string Type { get; set; } = "";
    public bool HasSetter { get; set; }
}
```

- [ ] **Step 4: Commit**

```bash
git add src/EasyDependencyInjection.SourceGenerator/
git commit -m "feat: add SourceGenerator project with ServiceRegistrationModel"
```

---

### Task 3: Create ServiceRegistrationGenerator

**Files:**
- Create: `src/EasyDependencyInjection.SourceGenerator/ServiceRegistrationGenerator.cs`

This is the core `IIncrementalGenerator` that scans for `[ServiceRegister.*]` attributes and `[FromServices]` on constructor parameters and properties.

- [ ] **Step 1: Create ServiceRegistrationGenerator.cs**

```csharp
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

        // If the class has [FromServices] properties, include ALL constructor params as injectable
        // (because we need to use a factory method instead of letting MEDI handle ctor injection)
        // If there are constructor params with [FromServices], include those too
        if (model.NeedsFactory)
        {
            // Mark all constructor params that don't already have HasFromServices but
            // need to be resolved in the factory lambda
            // In factory mode, we resolve ALL constructor params from SP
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
```

- [ ] **Step 2: Commit**

```bash
git add src/EasyDependencyInjection.SourceGenerator/ServiceRegistrationGenerator.cs
git commit -m "feat: add ServiceRegistrationGenerator with FromServices scanning"
```

---

### Task 4: Create ServiceRegistrationEmitter

**Files:**
- Create: `src/EasyDependencyInjection.SourceGenerator/ServiceRegistrationEmitter.cs`

This emitter generates `AddAutoRegisteredServices()` with type-based registration for simple services and factory lambdas for services with `[FromServices]` dependencies.

- [ ] **Step 1: Create ServiceRegistrationEmitter.cs**

```csharp
using System.Collections.Generic;
using System.Linq;

using Fengb3.EasyCodeBuilder;
using Fengb3.EasyCodeBuilder.Csharp;
using Fengb3.EasyCodeBuilder.Csharp.OptionConfigurations;

namespace EasyDependencyInjection.SourceGenerator;

public static class ServiceRegistrationEmitter
{
    public static string Emit(List<ServiceRegistrationModel> models, string rootNamespace)
    {
        var option = Code.Create()
            .AppendLine("// <auto-generated/>", "#nullable enable")
            .Using("Microsoft.Extensions.DependencyInjection")
            .Using("System")
            .Namespace(ns =>
            {
                ns.Name = rootNamespace;
                ns.Internal.Static.Class(cls => BuildServiceRegistrationClass(cls, models));
            });

        var body = option.Build();
        return body;
    }

    private static void BuildServiceRegistrationClass(TypeOption cls, List<ServiceRegistrationModel> models)
    {
        cls.WithName("ServiceRegistrationExtensions");

        cls.Internal.Method(m =>
        {
            m.WithName("AddAutoRegisteredServices")
             .WithReturnType("IServiceCollection")
             .WithParameters("this IServiceCollection services")
             .WithKeyword("static");

            foreach (var model in models)
            {
                if (model.NeedsFactory)
                    EmitFactoryRegistration(m, model);
                else
                    EmitTypeRegistration(m, model);
            }

            m.AppendLine("return services;");
        });
    }

    private static void EmitTypeRegistration(MethodOption m, ServiceRegistrationModel model)
    {
        var methodName = GetAddMethodName(model.Lifetime);

        if (model.ServiceType is not null)
            m.AppendLine($"services.{methodName}<{model.ServiceType}, {model.ImplementationType}>();");
        else
            m.AppendLine($"services.{methodName}<{model.ImplementationType}>();");
    }

    private static void EmitFactoryRegistration(MethodOption m, ServiceRegistrationModel model)
    {
        var methodName = GetAddMethodName(model.Lifetime);
        var serviceOrImpl = model.ServiceType ?? model.ImplementationType;

        m.AppendLine($"services.{methodName}<{serviceOrImpl}>(sp =>");
        m.AppendLine("{");

        // Resolve constructor parameters from SP
        foreach (var param in model.ConstructorParameters)
        {
            if (param.HasDefaultValue)
            {
                m.AppendLine($"    var {param.Name} = sp.GetService(typeof({param.Type})) is {param.Type} {param.Name}_val ? {param.Name}_val : {param.DefaultValueExpr ?? "default"};");
            }
            else
            {
                m.AppendLine($"    var {param.Name} = ({param.Type})sp.GetRequiredService(typeof({param.Type}));");
            }
        }

        // Create instance with constructor args
        var ctorArgs = string.Join(", ", model.ConstructorParameters.Select(p => p.Name));
        m.AppendLine($"    var instance = new {model.ImplementationType}({ctorArgs});");

        // Set [FromServices] properties
        foreach (var prop in model.InjectedProperties)
        {
            m.AppendLine($"    instance.{prop.Name} = ({prop.Type})sp.GetRequiredService(typeof({prop.Type}));");
        }

        m.AppendLine("    return instance;");
        m.AppendLine("});");
    }

    private static string GetAddMethodName(ServiceLifetime lifetime) => lifetime switch
    {
        ServiceLifetime.Transient => "AddTransient",
        ServiceLifetime.Scoped => "AddScoped",
        ServiceLifetime.Singleton => "AddSingleton",
        _ => "AddTransient"
    };
}
```

- [ ] **Step 2: Commit**

```bash
git add src/EasyDependencyInjection.SourceGenerator/ServiceRegistrationEmitter.cs
git commit -m "feat: add ServiceRegistrationEmitter with factory lambda generation"
```

---

### Task 5: Update solution and verify build

**Files:**
- Modify: `SuperCli.slnx`

- [ ] **Step 1: Update SuperCli.slnx to include both projects**

Replace the entire `SuperCli.slnx` with:

```xml
<Solution>
  <Folder Name="/Docs/">
    <File Path="docs/superpowers/specs/2026-06-01-super-cli-design.md" />
    <File Path="docs/superpowers/specs/2026-06-02-easy-dependency-injection-design.md" />
  </Folder>
  <Project Path="SuperCli/SuperCli.csproj" />
  <Project Path="src/EasyDependencyInjection/EasyDependencyInjection.csproj" />
  <Project Path="src/EasyDependencyInjection.SourceGenerator/EasyDependencyInjection.SourceGenerator.csproj" />
</Solution>
```

- [ ] **Step 2: Restore and build both projects**

```bash
dotnet restore src/EasyDependencyInjection/EasyDependencyInjection.csproj
dotnet build src/EasyDependencyInjection/EasyDependencyInjection.csproj --no-restore
```

Expected: Build succeeds with no errors.

```bash
dotnet restore src/EasyDependencyInjection.SourceGenerator/EasyDependencyInjection.SourceGenerator.csproj
dotnet build src/EasyDependencyInjection.SourceGenerator/EasyDependencyInjection.SourceGenerator.csproj --no-restore
```

Expected: Build succeeds with no errors.

- [ ] **Step 3: Commit**

```bash
git add SuperCli.slnx
git commit -m "feat: update solution to include EasyDependencyInjection projects"
```

---

### Task 6: Push to GitHub

- [ ] **Step 1: Create .gitignore**

```bash
dotnet new gitignore
```

- [ ] **Step 2: Create private GitHub repo and push**

```bash
gh repo create SuperCli --private --source=. --push
```

Expected: Repository created and code pushed successfully.
