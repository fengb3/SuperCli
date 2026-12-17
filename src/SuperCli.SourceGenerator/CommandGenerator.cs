using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace SuperCli.SourceGenerator;

[Generator]
public sealed class CommandGenerator : IIncrementalGenerator
{
    private static readonly DiagnosticDescriptor GenerationFailure = new("SCGEN001", "Source generation failed",
        "Command source generation failed ({0})", "SuperCli", DiagnosticSeverity.Error, true);

    private const string CommandAttributeFullName = "SuperCli.Attributes.CommandAttribute";
    private const string CommandFilterAttributeFullName = "SuperCli.Attributes.CommandFilterAttribute";
    private const string GlobalOptionsAttributeFullName = "SuperCli.Attributes.GlobalOptionsAttribute";
    private const string OptionAttributeFullName = "SuperCli.Attributes.OptionAttribute";
    private const string CliDescriptionAttributeFullName = "SuperCli.CliDescriptionAttribute";
    private const string ArgumentAttributeFullName = "SuperCli.Attributes.ArgumentAttribute";
    private const string OutputAttributeFullName = "SuperCli.Attributes.OutputAttribute";

    private static readonly SymbolDisplayFormat FullyQualifiedFormat = new(
        globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Omitted,
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters);

    private static readonly SymbolDisplayFormat NamespaceFormat = new(
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces);

    private static readonly SymbolDisplayFormat ArgumentTypeFormat =
        FullyQualifiedFormat.AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var serviceRegistrations = ServiceRegistrationScanner.CreateProvider(context);
        var commandClasses = context.SyntaxProvider
            .CreateSyntaxProvider(
                predicate: static (node, _) => node is ClassDeclarationSyntax { AttributeLists.Count: > 0 },
                transform: static (ctx, _) => BuildCommandClassModel(ctx))
            .Where(static m => m is not null);

        var allCommandClasses = commandClasses.Collect();

        // Scan for [GlobalOptions] classes
        var globalOptionsClasses = context.SyntaxProvider
            .CreateSyntaxProvider(
                predicate: static (node, _) => node is ClassDeclarationSyntax { AttributeLists.Count: > 0 },
                transform: static (ctx, _) => BuildGlobalOptionsModel(ctx))
            .Where(static m => m is not null);

        var allGlobalOptionsClasses = globalOptionsClasses.Collect();

        // Scan for [Output] types (classes/structs/records)
        var outputTypes = context.SyntaxProvider
            .CreateSyntaxProvider(
                predicate: static (node, _) => node is TypeDeclarationSyntax { AttributeLists.Count: > 0 },
                transform: static (ctx, _) => BuildOutputTypeModel(ctx))
            .Where(static m => m is not null);

        var allOutputTypes = outputTypes.Collect();

        var pluginSettings = context.AnalyzerConfigOptionsProvider.Combine(
            context.CompilationProvider.Select((compilation, _) => compilation.AssemblyName))
            .Select((pair, _) =>
            {
                pair.Left.GlobalOptions.TryGetValue("build_property.SuperCliPluginMode", out var mode);
                pair.Left.GlobalOptions.TryGetValue("build_property.SuperCliPluginId", out var id);
                return (Enabled: string.Equals(mode, "true", System.StringComparison.OrdinalIgnoreCase),
                    Id: string.IsNullOrWhiteSpace(id) ? pair.Right ?? "" : id!);
            });

        // Read $(Version) from MSBuild properties
        var versionProvider = context.AnalyzerConfigOptionsProvider
            .Select((options, _) =>
            {
                options.GlobalOptions.TryGetValue("build_property.Version", out var version);
                if (string.IsNullOrEmpty(version))
                    options.GlobalOptions.TryGetValue("build_property.AssemblyVersion", out version);
                return version ?? "";
            });

        // Read root description from [assembly: CliDescription("...")]
        var rootDescriptionProvider = context.CompilationProvider
            .Select((compilation, _) =>
            {
                foreach (var attr in compilation.Assembly.GetAttributes())
                {
                    if (attr.AttributeClass is null) continue;
                    var attrName = attr.AttributeClass.ToDisplayString(FullyQualifiedFormat);
                    if (attrName == CliDescriptionAttributeFullName)
                    {
                        if (attr.ConstructorArguments.Length > 0 &&
                            attr.ConstructorArguments[0].Value is string desc)
                            return desc;
                    }
                }
                return "";
            });

        var catalogInput = allCommandClasses.Combine(allGlobalOptionsClasses).Combine(versionProvider).Combine(rootDescriptionProvider);
        context.RegisterSourceOutput(catalogInput.Combine(pluginSettings).Combine(serviceRegistrations), (spc, combined) =>
        {
            var (input, registrations) = combined;
            var (imports, exports) = CommandCatalogEmitter.ProjectServices(registrations, spc);
            spc.AddSource("ServiceCatalog.g.cs", SourceText.From(CommandCatalogEmitter.EmitServices(input.Right.Id, imports, exports), Encoding.UTF8));
            var (((classes, globals), version), description) = input.Left;
            var models = classes.OfType<CommandClassModel>().GroupBy(c => c.ContainingType).Select(g => g.First());
            var source = input.Right.Enabled
                ? CommandCatalogEmitter.EmitPlugin(models, input.Right.Id, imports, exports, spc)
                : CommandCatalogEmitter.EmitHost(models, globals.FirstOrDefault(), description, version);
            spc.AddSource("CommandCatalog.g.cs", SourceText.From(source, Encoding.UTF8));
        });

        var globalDeclarations = context.SyntaxProvider.ForAttributeWithMetadataName(GlobalOptionsAttributeFullName,
            static (node, _) => node is TypeDeclarationSyntax,
            static (ctx, _) => ((TypeDeclarationSyntax)ctx.TargetNode).Identifier.GetLocation());
        context.RegisterSourceOutput(globalDeclarations.Combine(pluginSettings), (spc, input) =>
        {
            if (input.Right.Enabled)
                spc.ReportDiagnostic(Diagnostic.Create(CommandCatalogEmitter.PluginGlobals, input.Left));
        });

        // 为所有命令类生成统一的扩展方法，放入单一静态类
        context.RegisterSourceOutput(allCommandClasses, (spc, models) =>
        {
            if (models.IsDefaultOrEmpty)
            {
                spc.ReportDiagnostic(Diagnostic.Create(
                    new DiagnosticDescriptor("SCGEN002", "SourceGenerator Info", "No command classes found. Models count: {0}", "SuperCli", DiagnosticSeverity.Hidden, true),
                    Location.None, models.Length.ToString()));
                return;
            }

            spc.ReportDiagnostic(Diagnostic.Create(
                new DiagnosticDescriptor("SCGEN003", "SourceGenerator Info", "Found {0} command class models", "SuperCli", DiagnosticSeverity.Hidden, true),
                Location.None, models.Length.ToString()));

            var seenTypes = new HashSet<string>();
            var deduplicated = models
                .Where(m => m is not null && seenTypes.Add(m.ContainingType))
                .ToImmutableArray();

            try
            {
                var source = CommandExtensionEmitter.EmitAllExtensionMethods(deduplicated);
                spc.ReportDiagnostic(Diagnostic.Create(
                    new DiagnosticDescriptor("SCGEN004", "SourceGenerator Info", "Generated CommandExtensions, source length: {0}", "SuperCli", DiagnosticSeverity.Hidden, true),
                    Location.None, source.Length.ToString()));
                spc.AddSource("CommandExtensions.g.cs", SourceText.From(source, Encoding.UTF8));
            }
            catch (System.Exception ex)
            {
                spc.ReportDiagnostic(Diagnostic.Create(
                    GenerationFailure,
                    Location.None, ex.GetType().Name));
            }
        });

        // A one-shot call must not bypass global option initialization or validation
        // of the compiled host service catalog. Native plugins always use the host.
        var allowDirect = allGlobalOptionsClasses.Combine(serviceRegistrations).Combine(pluginSettings)
            .Select(static (input, _) => !input.Right.Enabled && input.Left.Left.IsDefaultOrEmpty &&
                input.Left.Right.Imports.IsDefaultOrEmpty && input.Left.Right.Exports.IsDefaultOrEmpty);

        // 为所有命令方法生成 Args 类和 ParseArgsFilter
        context.RegisterSourceOutput(allCommandClasses.Combine(allowDirect), (spc, input) =>
        {
            var (models, direct) = input;
            var seenTypes = new HashSet<string>();
            var deduplicated = models
                .Where(m => m is not null && seenTypes.Add(m.ContainingType))
                .ToImmutableArray();

            try
            {
                var source = CommandArgsEmitter.EmitAllArgsAndParseFilters(deduplicated, direct);
                spc.AddSource("CommandArgs.g.cs", SourceText.From(source, Encoding.UTF8));
            }
            catch (System.Exception ex)
            {
                spc.ReportDiagnostic(Diagnostic.Create(
                    GenerationFailure,
                    Location.None, ex.GetType().Name));
            }
        });

        // 为所有命令方法生成 filter 调用链方法
        context.RegisterSourceOutput(allCommandClasses, (spc, models) =>
        {
            if (models.IsDefaultOrEmpty) return;

            var seenTypes = new HashSet<string>();
            var deduplicated = models
                .Where(m => m is not null && seenTypes.Add(m.ContainingType))
                .ToImmutableArray();

            try
            {
                var source = CommandFilterEmitter.EmitAllFilterMethods(deduplicated);
                spc.AddSource("CommandFiltersPipelines.g.cs", SourceText.From(source, Encoding.UTF8));
            }
            catch (System.Exception ex)
            {
                spc.ReportDiagnostic(Diagnostic.Create(
                    GenerationFailure,
                    Location.None, ex.GetType().Name));
            }
        });

        // 为所有命令生成路由分发方法
        context.RegisterSourceOutput(
            allCommandClasses.Combine(versionProvider).Combine(allowDirect).Combine(pluginSettings),
            (spc, pair) =>
        {
            if (pair.Right.Enabled) return;
            var ((models, version), direct) = pair.Left;

            var seenTypes = new HashSet<string>();
            var deduplicated = models
                .Where(m => m is not null && seenTypes.Add(m.ContainingType))
                .ToImmutableArray();

            try
            {
                var source = CommandDispatchEmitter.EmitDispatchRunner(deduplicated, version, direct);
                spc.AddSource("CommandDispatch.g.cs", SourceText.From(source, Encoding.UTF8));
            }
            catch (System.Exception ex)
            {
                spc.ReportDiagnostic(Diagnostic.Create(
                    GenerationFailure,
                    Location.None, ex.GetType().Name));
            }
        });

        // 为所有命令生成帮助文本方法
        context.RegisterSourceOutput(
            catalogInput.Combine(pluginSettings),
            (spc, input) =>
        {
            if (input.Right.Enabled) return;
            var combined = input.Left;
            var rootDescription = combined.Right;
            var innerCombined = combined.Left;
            var pair = innerCombined.Left;
            var version = innerCombined.Right;
            var models = pair.Left;
            var globalOptsModels = pair.Right;

            var seenTypes = new HashSet<string>();
            var deduplicated = models
                .Where(m => m is not null && seenTypes.Add(m.ContainingType))
                .ToImmutableArray();

            // Pick the first global options model (at most one expected)
            var globalOpts = globalOptsModels.FirstOrDefault(m => m is not null);

            try
            {
                var source = CommandHelpEmitter.EmitAllHelpMethods(deduplicated, globalOpts, version, rootDescription);
                spc.AddSource("CommandHelp.g.cs", SourceText.From(source, Encoding.UTF8));
            }
            catch (System.Exception ex)
            {
                spc.ReportDiagnostic(Diagnostic.Create(
                    GenerationFailure,
                    Location.None, ex.GetType().Name));
            }
        });

        // A direct static call or a friend-visible extension already binds to the referenced
        // library. Forward just those calls with the startup compilation's service catalog.
        var libraryBuilds = context.SyntaxProvider.CreateSyntaxProvider(
                static (node, _) => node is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Build" }
                    or MemberBindingExpressionSyntax { Name.Identifier.ValueText: "Build" } or IdentifierNameSyntax { Identifier.ValueText: "Build" } },
                static (ctx, token) => StartupBuildEmitter.GetLocation((InvocationExpressionSyntax)ctx.Node, ctx.SemanticModel, token))
            .Where(static location => location != null).Collect();

        context.RegisterSourceOutput(libraryBuilds.Combine(allCommandClasses).Combine(pluginSettings).Combine(serviceRegistrations),
            static (spc, input) =>
            {
                var (((locations, commands), settings), registrations) = input;
                if (settings.Enabled || !commands.IsDefaultOrEmpty || locations.IsDefaultOrEmpty ||
                    registrations.Imports.IsDefaultOrEmpty && registrations.Exports.IsDefaultOrEmpty) return;
                spc.AddSource("StartupBuild.g.cs", SourceText.From(StartupBuildEmitter.Emit(locations), Encoding.UTF8));
            });

        // 为所有命令生成 CliApplication 和 DI 注册
        var visibleApplication = context.CompilationProvider.Select(static (compilation, _) => FindApplicationFacade(compilation));
        context.RegisterSourceOutput(
            allCommandClasses.Combine(allGlobalOptionsClasses).Combine(pluginSettings).Combine(visibleApplication),
            (spc, combined) =>
        {
            var (input, facade) = combined;
            var pair = input.Left;
            var models = pair.Left;
            var globalOptsModels = pair.Right;

            if (!input.Right.Enabled && models.IsDefaultOrEmpty && facade != ApplicationFacade.None)
            {
                if (facade is ApplicationFacade.NeedsBuildExtension or ApplicationFacade.AcceptsServiceCatalog or ApplicationFacade.AcceptsOptions)
                    spc.AddSource("CliApplicationBuilderExtensions.g.cs", SourceText.From($$"""
                        // <auto-generated/>
                        namespace SuperCli;
                        internal static class CliApplicationBuilderExtensions
                        {
                            public static CliApplication Build(this CliApplicationBuilder builder) =>
                                CliApplication.Build(builder{{(facade != ApplicationFacade.NeedsBuildExtension ? ", GeneratedServiceCatalog.Create()" : "")}});
                            {{(facade == ApplicationFacade.AcceptsOptions ? "public static CliApplication Build(this CliApplicationBuilder builder, global::Microsoft.Extensions.DependencyInjection.ServiceProviderOptions options) => CliApplication.Build(builder, options, GeneratedServiceCatalog.Create());" : "")}}
                        }
                        """, Encoding.UTF8));
                return;
            }

            var seenTypes = new HashSet<string>();
            var deduplicated = models
                .Where(m => m is not null && seenTypes.Add(m.ContainingType))
                .ToImmutableArray();

            var globalOpts = globalOptsModels.FirstOrDefault(m => m is not null);

            try
            {
                if (input.Right.Enabled)
                {
                    spc.AddSource("PluginExports.g.cs", SourceText.From(PluginExportEmitter.Emit(deduplicated), Encoding.UTF8));
                    return;
                }
                var source = CliApplicationBuilderEmitter.EmitCliApplication(deduplicated, globalOpts);
                spc.AddSource("CliApplication.g.cs", SourceText.From(source, Encoding.UTF8));
                spc.AddSource("OutputOptions.g.cs", SourceText.From(OutputFormatterEmitter.EmitOutputOptionsParser(), Encoding.UTF8));
            }
            catch (System.Exception ex)
            {
                spc.ReportDiagnostic(Diagnostic.Create(
                    GenerationFailure,
                    Location.None, ex.GetType().Name));
            }
        });

        // 为全局选项生成解析器
        context.RegisterSourceOutput(allGlobalOptionsClasses, (spc, globalOptsModels) =>
        {
            var globalOpts = globalOptsModels.FirstOrDefault(m => m is not null);
            if (globalOpts is null) return;

            try
            {
                var source = GlobalOptionsEmitter.EmitGlobalOptionsParser(globalOpts);
                spc.AddSource("GlobalOptions.g.cs", SourceText.From(source, Encoding.UTF8));
            }
            catch (System.Exception ex)
            {
                spc.ReportDiagnostic(Diagnostic.Create(
                    GenerationFailure,
                    Location.None, ex.GetType().Name));
            }
        });

        // 为 [Output] 类型生成 JSON context、Markdown 渲染器和 IOutputFormatter 实现。
        // OutputFormatter 始终生成（即使没有 [Output] 类型），保证 DI 注册永远可解析。
        context.RegisterSourceOutput(allOutputTypes, (spc, models) =>
        {
            try
            {
                var closure = BuildOutputClosure(models, spc);
                spc.AddSource("OutputFormatter.g.cs", SourceText.From(OutputFormatterEmitter.EmitOutputFormatter(closure), Encoding.UTF8));
            }
            catch (System.Exception ex)
            {
                spc.ReportDiagnostic(Diagnostic.Create(
                    GenerationFailure,
                    Location.None, ex.GetType().Name));
            }
        });
    }

    private enum ApplicationFacade { None, Available, NeedsBuildExtension, AcceptsServiceCatalog, AcceptsOptions }

    private static ApplicationFacade FindApplicationFacade(Compilation compilation)
    {
        var facades = compilation.GlobalNamespace.GetMembers("SuperCli").OfType<INamespaceSymbol>()
            .SelectMany(ns => ns.GetTypeMembers("CliApplication", 0))
            .Where(type => compilation.IsSymbolAccessibleWithin(type, compilation.Assembly))
            .Take(2).ToArray();
        if (facades.Length == 0) return ApplicationFacade.None;
        // Allow factory calls on multiple libraries without introducing an ambiguous type reference.
        if (facades.Length > 1) return ApplicationFacade.Available;
        var facade = facades[0];
        var extensions = facade.ContainingAssembly.GetTypeByMetadataName("SuperCli.CliApplicationBuilderExtensions");
        if (extensions != null && compilation.IsSymbolAccessibleWithin(extensions, compilation.Assembly))
            return ApplicationFacade.Available;

        // Older command libraries offer only their own application factories.
        var builder = compilation.GetTypeByMetadataName("SuperCli.CliApplicationBuilder");
        var catalog = compilation.GetTypeByMetadataName("SuperCli.Plugins.PluginServiceCatalog");
        if (facade.GetMembers("Build").OfType<IMethodSymbol>().Any(method =>
                method is { IsStatic: true, DeclaredAccessibility: Accessibility.Public } && method.Parameters.Length == 3 &&
                SymbolEqualityComparer.Default.Equals(method.Parameters[0].Type, builder) &&
                method.Parameters[1].Type.ToDisplayString() == "Microsoft.Extensions.DependencyInjection.ServiceProviderOptions" &&
                SymbolEqualityComparer.Default.Equals(method.Parameters[2].Type, catalog) &&
                SymbolEqualityComparer.Default.Equals(method.ReturnType, facade)))
            return ApplicationFacade.AcceptsOptions;
        if (facade.GetMembers("Build").OfType<IMethodSymbol>().Any(method =>
                method is { IsStatic: true, Arity: 0, DeclaredAccessibility: Accessibility.Public } &&
                method.Parameters.Length == 2 && method.Parameters.All(p => p.RefKind == RefKind.None) &&
                SymbolEqualityComparer.Default.Equals(method.Parameters[0].Type, builder) &&
                SymbolEqualityComparer.Default.Equals(method.Parameters[1].Type, catalog) &&
                SymbolEqualityComparer.Default.Equals(method.ReturnType, facade)))
            return ApplicationFacade.AcceptsServiceCatalog;
        var hasBuild = facade.GetMembers("Build").OfType<IMethodSymbol>().Any(method =>
            method is { IsStatic: true, Arity: 0, DeclaredAccessibility: Accessibility.Public } &&
            method.Parameters.Length == 1 && method.Parameters[0].RefKind == RefKind.None &&
            SymbolEqualityComparer.Default.Equals(method.Parameters[0].Type, builder) &&
            SymbolEqualityComparer.Default.Equals(method.ReturnType, facade));
        return hasBuild ? ApplicationFacade.NeedsBuildExtension : ApplicationFacade.Available;
    }

    private static CommandClassModel? BuildCommandClassModel(GeneratorSyntaxContext context)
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

        // Check for class-level [Command]
        string? classCommandName = null;
        foreach (var attr in typeSymbol.GetAttributes())
        {
            if (attr.AttributeClass is null)
                continue;

            var attrName = attr.AttributeClass.ToDisplayString(FullyQualifiedFormat);

            if (attrName == CommandAttributeFullName)
            {
                if (attr.ConstructorArguments.Length > 0 &&
                    attr.ConstructorArguments[0].Value is string name)
                {
                    classCommandName = name;
                }

                break;
            }
        }

        if (classCommandName is null)
            return null;

        var classDocLines = CollectDocCommentLines(GetCommandDeclaration(typeSymbol)!);
        var model = new CommandClassModel
        {
            ClassCommandName = classCommandName,
            FullClassCommandPath = BuildFullCommandPath(typeSymbol, classCommandName, FullyQualifiedFormat),
            ContainingType = typeSymbol.ToDisplayString(FullyQualifiedFormat),
            ContainingNamespace = typeSymbol.ContainingNamespace.ToDisplayString(NamespaceFormat),
            Summary = ExtractXmlElement(classDocLines, "summary"),
            Example = ExtractXmlElement(classDocLines, "example"),
            Location = classDecl.Identifier.GetLocation()
        };

        for (var parent = typeSymbol.ContainingType; parent != null; parent = parent.ContainingType)
        {
            var name = GetCommandName(parent, FullyQualifiedFormat);
            if (name == null) continue;
            var declaration = GetCommandDeclaration(parent);
            model.AncestorGroups.Add((BuildFullCommandPath(parent, name, FullyQualifiedFormat),
                declaration == null ? "" : ExtractSummaryFromSyntax(declaration)));
        }

        // 收集类级 [CommandFilter] 的泛型参数
        CollectFilterTypes(typeSymbol.GetAttributes(), model.ClassFilters, FullyQualifiedFormat);
        var plainClass = model.ClassFilters.Count == 0 && HasTrivialActivation(typeSymbol);

        // Iterate methods, find those with [Command]
        foreach (var member in typeSymbol.GetMembers())
        {
            if (member is not IMethodSymbol method)
                continue;

            if (method.DeclaredAccessibility != Accessibility.Public)
                continue;

            if (method.MethodKind != MethodKind.Ordinary)
                continue;

            string? methodCommandName = null;

            foreach (var attr in method.GetAttributes())
            {
                if (attr.AttributeClass is null)
                    continue;

                var attrName = attr.AttributeClass.ToDisplayString(FullyQualifiedFormat);

                if (attrName == CommandAttributeFullName)
                {
                    if (attr.ConstructorArguments.Length > 0 &&
                        attr.ConstructorArguments[0].Value is string mname)
                    {
                        methodCommandName = mname;
                    }

                    break;
                }
            }

            if (methodCommandName is null)
                continue;

            var signature = method.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);
            var methodModel = new CommandMethodModel
            {
                Id = GeneratedIdentifier.ForMethod(signature),
                CommandName = methodCommandName,
                MethodName = method.Name,
                Signature = signature,
                ContainingType = model.ContainingType,
                Summary = "",
                Location = method.Locations.FirstOrDefault(),
                ReturnType = method.ReturnType.ToDisplayString(FullyQualifiedFormat),
            };

            // 从方法语法节点提取 XML 文档
            var methodDecl = method.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() as MethodDeclarationSyntax;
            if (methodDecl is not null)
            {
                var docLines = CollectDocCommentLines(methodDecl);
                methodModel.Summary = ExtractXmlElement(docLines, "summary");
                methodModel.Example = ExtractExample(docLines);
            }

            // 提取参数描述
            var paramDocs = methodDecl is not null
                ? ExtractParamDocsFromSyntax(methodDecl)
                : new Dictionary<string, string>();

            // 收集方法级 [CommandFilter] 的泛型参数
            CollectFilterTypes(method.GetAttributes(), methodModel.Filters, FullyQualifiedFormat);

            // Build parameter models
            foreach (var param in method.Parameters)
            {
                var paramType = param.Type;
                var specialType = UnwrapNullable(paramType).effective.SpecialType;

                // Check if excluded type
                var isExcluded = IsExcludedType(paramType, FullyQualifiedFormat);

                // Check if parameter has [Argument] attribute
                bool isPositional = false;
                foreach (var paramAttr in param.GetAttributes())
                {
                    if (paramAttr.AttributeClass is null) continue;
                    var paramAttrName = paramAttr.AttributeClass.ToDisplayString(FullyQualifiedFormat);
                    if (paramAttrName == ArgumentAttributeFullName)
                    {
                        isPositional = true;
                        break;
                    }
                }

                var kebabName = ToKebabCase(param.Name);
                var isFlag = specialType == SpecialType.System_Boolean;
                var isRequired = !param.HasExplicitDefaultValue;
                var defaultValueExpr = param.HasExplicitDefaultValue
                    ? FormatDefaultValue(param.ExplicitDefaultValue)
                    : null;

                methodModel.Parameters.Add(new ParameterModel
                {
                    Name = param.Name,
                    Location = param.Locations.FirstOrDefault(),
                    DisplayType = paramType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                    KebabName = kebabName,
                    FullyQualifiedType = paramType.ToDisplayString(isExcluded ? FullyQualifiedFormat : ArgumentTypeFormat),
                    SpecialType = specialType,
                    IsRequired = isRequired,
                    DefaultValueExpr = defaultValueExpr,
                    IsFlag = isFlag,
                    IsExcluded = isExcluded,
                    IsPositional = isPositional,
                    IsReferenceType = paramType.IsReferenceType,
                    Description = paramDocs.TryGetValue(param.Name, out var desc) ? desc : ""
                });
            }

            methodModel.CanRunDirectly = plainClass && !method.IsAsync && !method.IsStatic &&
                (method.ReturnsVoid || method.ReturnType.SpecialType == SpecialType.System_Int32) &&
                methodModel.Filters.Count == 0 && methodModel.Parameters.All(p => !p.IsExcluded &&
                    (p.SpecialType == SpecialType.System_String || CommandArgsEmitter.ParseType(p.SpecialType) != null));
            model.Methods.Add(methodModel);
        }

        if (model.Methods.Count == 0)
            return null;

        return model;
    }

    // Keep constructor side effects, injected services and resource ownership in DI.
    private static bool HasTrivialActivation(INamedTypeSymbol type) =>
        !type.IsAbstract && type.BaseType?.SpecialType == SpecialType.System_Object &&
        type.InstanceConstructors.Length == 1 && type.InstanceConstructors[0] is
            { IsImplicitlyDeclared: true, DeclaredAccessibility: Accessibility.Public, Parameters.Length: 0 } &&
        !type.AllInterfaces.Any(i => i.SpecialType == SpecialType.System_IDisposable ||
            i.ToDisplayString(FullyQualifiedFormat) == "System.IAsyncDisposable") &&
        !type.GetMembers().Any(m => m is IFieldSymbol { IsStatic: false } or IEventSymbol { IsStatic: false }
            or IPropertySymbol { IsRequired: true } or IMethodSymbol { MethodKind: MethodKind.Destructor or MethodKind.StaticConstructor });

    private static string BuildFullCommandPath(INamedTypeSymbol typeSymbol, string classCommandName, SymbolDisplayFormat format)
    {
        var segments = new List<string>();

        // Walk up the ContainingType chain to collect ancestor [Command] names
        var ancestor = typeSymbol.ContainingType;
        while (ancestor is not null)
        {
            var ancestorCommandName = GetCommandName(ancestor, format);
            if (ancestorCommandName is not null)
                segments.Insert(0, ancestorCommandName);
            ancestor = ancestor.ContainingType;
        }

        segments.Add(classCommandName);
        return string.Join(" ", segments);
    }

    private static string? GetCommandName(INamedTypeSymbol typeSymbol, SymbolDisplayFormat format)
    {
        foreach (var attr in typeSymbol.GetAttributes())
        {
            if (attr.AttributeClass is null)
                continue;

            var attrName = attr.AttributeClass.ToDisplayString(format);

            if (attrName == CommandAttributeFullName)
            {
                if (attr.ConstructorArguments.Length > 0 &&
                    attr.ConstructorArguments[0].Value is string name)
                {
                    return name;
                }

                return null;
            }
        }

        return null;
    }

    private static ClassDeclarationSyntax? GetCommandDeclaration(INamedTypeSymbol type) =>
        type.GetAttributes().First(attr => attr.AttributeClass?.ToDisplayString(FullyQualifiedFormat) == CommandAttributeFullName)
            .ApplicationSyntaxReference?.GetSyntax().FirstAncestorOrSelf<ClassDeclarationSyntax>();

    private static bool IsExcludedType(ITypeSymbol type, SymbolDisplayFormat format)
    {
        var fullName = type.ToDisplayString(format);
        switch (fullName)
        {
            case "System.Threading.CancellationToken":
            case "SuperCli.CommandExecuteContext":
            case "SuperCli.IOutputFormatter":
                return true;
            default:
                return false;
        }
    }

    private static string ToKebabCase(string name)
    {
        if (name.Length == 0)
            return name;

        var sb = new StringBuilder(name.Length + 4);
        for (int i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (i > 0 && char.IsUpper(c))
            {
                sb.Append('-');
                sb.Append(char.ToLowerInvariant(c));
            }
            else
            {
                sb.Append(char.ToLowerInvariant(c));
            }
        }

        return sb.ToString();
    }

    private static string? FormatDefaultValue(object? value)
    {
        if (value is null) return "null";
        if (value is bool b) return b ? "true" : "false";
        if (value is string s) return SymbolDisplay.FormatLiteral(s, true);
        if (value is char c) return SymbolDisplay.FormatLiteral(c, true);
        if (value is float f)
        {
            if (float.IsNaN(f)) return "float.NaN";
            if (float.IsPositiveInfinity(f)) return "float.PositiveInfinity";
            if (float.IsNegativeInfinity(f)) return "float.NegativeInfinity";
            return f.ToString("R", CultureInfo.InvariantCulture) + "F";
        }
        if (value is decimal d) return d.ToString(CultureInfo.InvariantCulture) + "M";
        if (value is double number)
        {
            if (double.IsNaN(number)) return "double.NaN";
            if (double.IsPositiveInfinity(number)) return "double.PositiveInfinity";
            if (double.IsNegativeInfinity(number)) return "double.NegativeInfinity";
            return number.ToString("R", CultureInfo.InvariantCulture);
        }
        return System.Convert.ToString(value, CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// 从一组 attribute 中提取 <c>[CommandFilter&lt;T1, T2, ...&gt;]</c> 的所有泛型参数类型，
    /// 将其完全限定名称添加到 <paramref name="filterList"/> 中。
    /// </summary>
    private static void CollectFilterTypes(
        ImmutableArray<AttributeData> attributes,
        List<string> filterList,
        SymbolDisplayFormat format)
    {
        foreach (var attr in attributes)
        {
            if (attr.AttributeClass is null)
                continue;

            var attrName = attr.AttributeClass.ToDisplayString(format);

            // 匹配 SuperCli.Attributes.CommandFilterAttribute<T1, ...>
            if (!attrName.StartsWith(CommandFilterAttributeFullName))
                continue;

            // 提取所有泛型参数类型
            foreach (var typeArg in attr.AttributeClass.TypeArguments)
            {
                filterList.Add(typeArg.ToDisplayString(format));
            }
        }
    }

    /// <summary>
    /// 从语法节点的 leading trivia 中提取 <c>&lt;summary&gt;</c> 文本。
    /// 直接解析原始 trivia 文本，避免依赖 DocumentationMode。
    /// </summary>
    private static string ExtractSummaryFromSyntax(SyntaxNode node)
    {
        var lines = CollectDocCommentLines(node);
        return ExtractXmlElement(lines, "summary");
    }

    /// <summary>
    /// 从方法语法节点的 XML 文档注释中提取所有 <c>&lt;param name="..."&gt;</c> 的描述。
    /// </summary>
    private static Dictionary<string, string> ExtractParamDocsFromSyntax(MethodDeclarationSyntax methodDecl)
    {
        var result = new Dictionary<string, string>();
        var lines = CollectDocCommentLines(methodDecl);

        // 查找所有 <param name="...">...</param> 块
        for (int i = 0; i < lines.Count; i++)
        {
            var line = lines[i].Trim();
            if (!line.StartsWith("<param")) continue;

            // 提取 name 属性值
            var nameStart = line.IndexOf("name=\"");
            if (nameStart < 0) continue;
            nameStart += 6; // "name=\""
            var nameEnd = line.IndexOf('"', nameStart);
            if (nameEnd < 0) continue;
            var paramName = line.Substring(nameStart, nameEnd - nameStart);

            // 提取内容：可能在同一行或跨多行
            var contentStart = line.IndexOf('>');
            if (contentStart < 0) continue;
            var contentAfterOpen = line.Substring(contentStart + 1);

            var contentLines = new List<string>();
            if (contentAfterOpen.Contains("</param>"))
            {
                // 单行：<param name="x">desc</param>
                var closeIdx = contentAfterOpen.IndexOf("</param>");
                contentLines.Add(contentAfterOpen.Substring(0, closeIdx).Trim());
            }
            else
            {
                // 多行
                var firstPart = contentAfterOpen.Trim();
                if (firstPart.Length > 0) contentLines.Add(firstPart);
                for (int j = i + 1; j < lines.Count; j++)
                {
                    if (lines[j].Contains("</param>"))
                    {
                        var beforeClose = lines[j].Substring(0, lines[j].IndexOf("</param>")).Trim();
                        if (beforeClose.Length > 0) contentLines.Add(beforeClose);
                        break;
                    }
                    var trimmed = lines[j].Trim();
                    if (trimmed.Length > 0) contentLines.Add(trimmed);
                }
            }

            result[paramName] = string.Join(" ", contentLines);
        }

        return result;
    }

    /// <summary>
    /// 去除 /// 及紧随其后的一个排版空格，保留作者的示例缩进。
    /// 同时检查 SingleLineDocumentationCommentTrivia 和 SingleLineCommentTrivia 以兼容不同 DocumentationMode。
    /// </summary>
    private static List<string> CollectDocCommentLines(SyntaxNode node)
    {
        var result = new List<string>();

        foreach (var trivia in node.GetLeadingTrivia())
        {
            // 兼容 DocumentationMode.Parse（结构化 trivia）和 DocumentationMode.None（普通注释）
            if (!trivia.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia) &&
                !trivia.IsKind(SyntaxKind.SingleLineCommentTrivia))
                continue;

            var fullText = trivia.ToFullString();
            foreach (var rawLine in fullText.Split(new[] { "\r\n", "\r", "\n" }, System.StringSplitOptions.None))
            {
                var trimmed = rawLine.TrimStart();
                if (!trimmed.StartsWith("///")) continue;
                var content = trimmed.Substring(trimmed.StartsWith("/// ", System.StringComparison.Ordinal) ? 4 : 3);
                result.Add(content);
            }
        }

        return result;
    }

    /// <summary>
    /// 从已收集的文档注释行中提取指定 XML 元素的文本内容。
    /// </summary>
    private static string ExtractXmlElement(List<string> lines, string tagName)
    {
        var openTag = $"<{tagName}>";
        var closeTag = $"</{tagName}>";
        var contentLines = new List<string>();
        var inElement = false;

        foreach (var line in lines)
        {
            if (!inElement)
            {
                var openIdx = line.IndexOf(openTag, System.StringComparison.Ordinal);
                if (openIdx < 0) continue;

                inElement = true;
                var afterOpen = line.Substring(openIdx + openTag.Length);

                // 检查是否在同一行关闭
                var closeIdx = afterOpen.IndexOf(closeTag, System.StringComparison.Ordinal);
                if (closeIdx >= 0)
                {
                    var text = afterOpen.Substring(0, closeIdx).Trim();
                    if (text.Length > 0) contentLines.Add(text);
                    break;
                }

                var remaining = afterOpen.Trim();
                if (remaining.Length > 0) contentLines.Add(remaining);
            }
            else
            {
                var closeIdx = line.IndexOf(closeTag, System.StringComparison.Ordinal);
                if (closeIdx >= 0)
                {
                    var beforeClose = line.Substring(0, closeIdx).Trim();
                    if (beforeClose.Length > 0) contentLines.Add(beforeClose);
                    break;
                }

                var trimmed = line.Trim();
                if (trimmed.Length > 0) contentLines.Add(trimmed);
            }
        }

        return string.Join(" ", contentLines);
    }

    private static string ExtractExample(List<string> lines)
    {
        const string startTag = "<example>";
        const string endTag = "</example>";
        var docs = string.Join("\n", lines);
        var start = docs.IndexOf(startTag, System.StringComparison.Ordinal);
        if (start < 0) return "";
        start += startTag.Length;
        var end = docs.IndexOf(endTag, start, System.StringComparison.Ordinal);
        if (end < 0) return "";
        var example = docs.Substring(start, end - start);
        if (!example.Contains("\n")) return example.Trim();
        var content = example.Split('\n');
        // Exclude the formatting on the opening and closing tag lines themselves.
        var first = string.IsNullOrWhiteSpace(content[0]) ? 1 : 0;
        var last = content.Length - (string.IsNullOrWhiteSpace(content[content.Length - 1]) ? 1 : 0);
        return string.Join("\n", content, first, last - first);
    }

    /// <summary>
    /// 从 <c>GeneratorSyntaxContext</c> 中构建 <c>GlobalOptionsClassModel</c>。
    /// <para>
    /// 扫描标记了 <c>[GlobalOptions]</c> 的类，收集所有标记了 <c>[Option]</c> 的属性，
    /// 提取类型信息、CLI 名称和 XML 文档注释。
    /// </para>
    /// </summary>
    private static GlobalOptionsClassModel? BuildGlobalOptionsModel(GeneratorSyntaxContext context)
    {
        var classDecl = (ClassDeclarationSyntax)context.Node;
        var semanticModel = context.SemanticModel;
        var typeSymbol = semanticModel.GetDeclaredSymbol(classDecl) as INamedTypeSymbol;

        if (typeSymbol is null)
            return null;

        if (typeSymbol.IsAbstract || typeSymbol.IsStatic)
            return null;

        // Check for [GlobalOptions] attribute
        bool hasGlobalOptions = false;
        foreach (var attr in typeSymbol.GetAttributes())
        {
            if (attr.AttributeClass is null) continue;
            var attrName = attr.AttributeClass.ToDisplayString(FullyQualifiedFormat);
            if (attrName == GlobalOptionsAttributeFullName)
            {
                hasGlobalOptions = true;
                break;
            }
        }

        if (!hasGlobalOptions)
            return null;

        var classDocLines = CollectDocCommentLines(classDecl);
        var model = new GlobalOptionsClassModel
        {
            ContainingType = typeSymbol.ToDisplayString(FullyQualifiedFormat),
            ContainingNamespace = typeSymbol.ContainingNamespace.ToDisplayString(NamespaceFormat),
        };

        // Collect properties with [Option] attribute
        foreach (var member in typeSymbol.GetMembers())
        {
            if (member is not IPropertySymbol property) continue;
            if (property.DeclaredAccessibility != Accessibility.Public) continue;
            if (property.IsStatic) continue;

            string? cliName = null;
            string? shortName = null;

            foreach (var attr in property.GetAttributes())
            {
                if (attr.AttributeClass is null) continue;
                var attrName = attr.AttributeClass.ToDisplayString(FullyQualifiedFormat);
                if (attrName != OptionAttributeFullName) continue;

                // Extract Name from constructor argument
                if (attr.ConstructorArguments.Length > 0 &&
                    attr.ConstructorArguments[0].Value is string name)
                {
                    cliName = name;
                }

                // Extract ShortName from named argument
                foreach (var named in attr.NamedArguments)
                {
                    if (named.Key == "ShortName" && named.Value.Value is string sn)
                        shortName = sn;
                }

                break;
            }

            if (cliName is null) continue;

            var propType = property.Type;
            var propFullyQualified = propType.ToDisplayString(FullyQualifiedFormat);
            var (valueType, isNullableValue) = UnwrapNullable(propType);
            var specialType = valueType.SpecialType;
            var isFlag = specialType == SpecialType.System_Boolean;

            // Detect default value from property initializer (e.g. public bool Verbose { get; set; } = false;)
            var propDecl = property.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() as PropertyDeclarationSyntax;
            string? defaultValueExpr = isNullableValue ? "null" : null;
            bool isRequired = !isNullableValue;
            if (propDecl?.Initializer?.Value is { } initializerExpr)
            {
                isRequired = false;
                defaultValueExpr = initializerExpr.ToString();
            }

            // Compute display-friendly default value for help text (suppress complex expressions)
            string? defaultValueDisplay = null;
            if (defaultValueExpr != null && IsSimpleDefaultValue(defaultValueExpr))
                defaultValueDisplay = defaultValueExpr;

            // Flags are never required — they default to false when not present
            if (isFlag)
                isRequired = false;

            // Nullable reference types (string?, etc.) are optional by convention
            if (propType.IsReferenceType && propType.NullableAnnotation == NullableAnnotation.Annotated)
                isRequired = false;

            // Extract description from XML doc comment
            var propDocLines = propDecl is not null ? CollectDocCommentLines(propDecl) : new List<string>();
            var description = ExtractXmlElement(propDocLines, "summary");

            model.Options.Add(new GlobalOptionModel
            {
                PropertyName = property.Name,
                CliName = cliName,
                ShortName = shortName,
                FullyQualifiedType = propFullyQualified,
                SpecialType = specialType,
                IsFlag = isFlag,
                IsRequired = isRequired,
                DefaultValueExpr = defaultValueExpr,
                DefaultValueDisplay = defaultValueDisplay,
                Description = description,
            });
        }

        return model.Options.Count > 0 ? model : null;
    }

    /// <summary>
    /// 判断默认值表达式是否为简单字面量（适合在帮助文本中显示）。
    /// </summary>
    private static bool IsSimpleDefaultValue(string expr)
    {
        var trimmed = expr.Trim();
        // null, true, false
        if (trimmed is "null" or "true" or "false") return true;
        // String literals: "..." or @"..."
        if (trimmed.StartsWith("\"") || trimmed.StartsWith("@\"")) return true;
        // Char literals: '...'
        if (trimmed.StartsWith("'") && trimmed.EndsWith("'") && trimmed.Length <= 3) return true;
        // Numeric literals: digits, possibly with decimal point, type suffix
        if (trimmed.Length > 0 && (char.IsDigit(trimmed[0]) || (trimmed[0] == '-' && trimmed.Length > 1 && char.IsDigit(trimmed[1]))))
        {
            // Allow digits, decimal point, and type suffixes (f, d, m, l, u, ul)
            foreach (var c in trimmed.Skip(trimmed[0] == '-' ? 1 : 0))
                if (!char.IsDigit(c) && c != '.' && c != 'f' && c != 'F' && c != 'd' && c != 'D' && c != 'm' && c != 'M' && c != 'l' && c != 'L' && c != 'u' && c != 'U')
                    return false;
            return true;
        }
        // Enum values like MyEnum.Value — allow single dot-separated identifier
        // Both parts must consist entirely of identifier characters (letters, digits, underscores)
        if (trimmed.Count(c => c == '.') == 1)
        {
            var parts = trimmed.Split('.');
            if (parts.Length == 2 && parts.All(p => p.Length > 0 && p.All(c => char.IsLetterOrDigit(c) || c == '_')))
                return true;
        }
        return false;
    }

    // ===== [Output] type discovery + closure =====

    private static OutputTypeModel? BuildOutputTypeModel(GeneratorSyntaxContext context)
    {
        var typeDecl = (TypeDeclarationSyntax)context.Node;
        var semanticModel = context.SemanticModel;
        var typeSymbol = semanticModel.GetDeclaredSymbol(typeDecl) as INamedTypeSymbol;

        if (typeSymbol is null) return null;

        bool hasOutput = false;
        foreach (var attr in typeSymbol.GetAttributes())
        {
            if (attr.AttributeClass is null) continue;
            var attrName = attr.AttributeClass.ToDisplayString(FullyQualifiedFormat);
            if (attrName == OutputAttributeFullName) { hasOutput = true; break; }
        }
        if (!hasOutput) return null;

        var model = new OutputTypeModel
        {
            FullyQualifiedType = "global::" + typeSymbol.ToDisplayString(FullyQualifiedFormat),
            SimpleName = typeSymbol.Name,
            IsValueType = typeSymbol.IsValueType,
            Location = typeDecl.GetLocation(),
        };

        foreach (var member in typeSymbol.GetMembers())
        {
            if (member is not IPropertySymbol property) continue;
            if (property.DeclaredAccessibility != Accessibility.Public) continue;
            if (property.IsStatic) continue;
            if (property.GetMethod is null) continue;

            var propType = property.Type;
            var (isCollection, elemType) = TryGetCollectionElement(propType);

            // Unwrap Nullable<T> so SpecialType is the underlying type (for correct JSON writer dispatch).
            var (effectiveType, isNullableValue) = UnwrapNullable(propType);

            // For collection elements, also unwrap so element special-type/enum are correct.
            var (effectiveElem, _) = elemType is null ? (null, false) : UnwrapNullable(elemType);

            model.Properties.Add(new OutputPropertyModel
            {
                Name = property.Name,
                FullyQualifiedType = "global::" + propType.ToDisplayString(FullyQualifiedFormat),
                SpecialType = effectiveType.SpecialType,
                IsScalar = IsScalarType(propType),
                IsEnum = effectiveType.TypeKind == TypeKind.Enum,
                IsNullableValue = isNullableValue,
                IsCollection = isCollection,
                IsArray = propType is IArrayTypeSymbol,
                ElementFullyQualifiedType = elemType is null ? "" : "global::" + elemType.ToDisplayString(FullyQualifiedFormat),
                ElementIsScalar = elemType is not null && IsScalarType(elemType),
                ElementSpecialType = effectiveElem?.SpecialType ?? SpecialType.None,
                ElementIsEnum = effectiveElem is not null && effectiveElem.TypeKind == TypeKind.Enum,
                IsRawJson = IsRawJsonType(propType),
            });
        }

        return model;
    }

    /// <summary>
    /// Computes the serialization closure: each [Output] type T plus its List&lt;T&gt; and T[],
    /// plus transitively any nested [Output] property types. Non-[Output] reference-type properties
    /// that are neither scalar nor a collection of scalars produce SCOUT001 (error), because reflecting
    /// over arbitrary types would break Native AOT trimming.
    /// </summary>
    private static ImmutableArray<OutputClosureEntry> BuildOutputClosure(
        ImmutableArray<OutputTypeModel?> models,
        SourceProductionContext spc)
    {
        var byFqn = new Dictionary<string, OutputTypeModel>(System.StringComparer.Ordinal);
        foreach (var m in models)
        {
            if (m is null) continue;
            if (!byFqn.ContainsKey(m.FullyQualifiedType))
                byFqn[m.FullyQualifiedType] = m;
        }

        var entries = new List<OutputClosureEntry>();
        var processed = new HashSet<string>(System.StringComparer.Ordinal);
        var queue = new Queue<string>();

        foreach (var fqn in byFqn.Keys.OrderBy(k => k, System.StringComparer.Ordinal))
            queue.Enqueue(fqn);

        while (queue.Count > 0)
        {
            var fqn = queue.Dequeue();
            if (!byFqn.TryGetValue(fqn, out var model)) continue;
            if (!processed.Add(fqn)) continue;

            var scalarEntry = BuildScalarEntry(model, byFqn, queue, spc);
            entries.Add(scalarEntry);

            // List<T>
            var listFqn = $"System.Collections.Generic.List<{fqn}>";
            if (processed.Add(listFqn))
            {
                entries.Add(new OutputClosureEntry
                {
                    Kind = OutputClosureKind.Collection,
                    TypeFqn = listFqn,
                    SimpleName = model.SimpleName,
                    MarkdownMethodName = model.SimpleName + "List",
                    Element = scalarEntry,
                });
            }

            // T[]
            var arrayFqn = fqn + "[]";
            if (processed.Add(arrayFqn))
            {
                entries.Add(new OutputClosureEntry
                {
                    Kind = OutputClosureKind.Collection,
                    TypeFqn = arrayFqn,
                    SimpleName = model.SimpleName,
                    MarkdownMethodName = model.SimpleName + "Array",
                    Element = scalarEntry,
                });
            }
        }

        return entries.ToImmutableArray();
    }

    private static OutputClosureEntry BuildScalarEntry(
        OutputTypeModel model,
        Dictionary<string, OutputTypeModel> byFqn,
        Queue<string> queue,
        SourceProductionContext spc)
    {
        var entry = new OutputClosureEntry
        {
            Kind = OutputClosureKind.Scalar,
            TypeFqn = model.FullyQualifiedType,
            SimpleName = model.SimpleName,
            MarkdownMethodName = model.SimpleName,
        };

        foreach (var prop in model.Properties)
        {
            var cp = new OutputClosureProperty { Name = prop.Name };

            if (prop.IsRawJson)
            {
                // Raw JSON passthrough (System.Text.Json.JsonElement) — a distinct kind emitted via
                // GetRawText(); must be classified here, before IsScalar, so it never reaches the
                // nested-[Output]/SCOUT001 path.
                cp.IsRawJson = true;
            }
            else if (prop.IsScalar)
            {
                cp.IsScalar = true;
                cp.SpecialType = prop.SpecialType;
                cp.IsEnum = prop.IsEnum;
                cp.IsNullableValue = prop.IsNullableValue;
            }
            else if (prop.IsCollection)
            {
                var elemFqn = prop.ElementFullyQualifiedType;
                if (!string.IsNullOrEmpty(elemFqn) && byFqn.ContainsKey(elemFqn))
                {
                    // Collection of [Output] types — reference the matching List/Array renderer.
                    var suffix = prop.IsArray ? "Array" : "List";
                    cp.IsCollection = true;
                    cp.IsArray = prop.IsArray;
                    cp.CollectionMarkdownMethodName = byFqn[elemFqn].SimpleName + suffix;
                    cp.CollectionElementSimpleName = byFqn[elemFqn].SimpleName;
                    queue.Enqueue(elemFqn);
                }
                else if (prop.ElementIsScalar)
                {
                    // Collection of scalars (primitives/enums) — single source of truth via IsScalarType.
                    cp.IsCollection = true;
                    cp.IsArray = prop.IsArray;
                    cp.CollectionElementIsScalar = true;
                    cp.ElementSpecialType = prop.ElementSpecialType;
                    cp.ElementIsEnum = prop.ElementIsEnum;
                }
                else
                {
                    ReportNonOutputProperty(spc, model, prop, elemFqn.Length > 0 ? elemFqn : prop.FullyQualifiedType);
                }
            }
            else
            {
                // Non-scalar, non-collection reference type
                if (byFqn.ContainsKey(prop.FullyQualifiedType))
                {
                    cp.NestedMarkdownMethodName = byFqn[prop.FullyQualifiedType].SimpleName;
                    queue.Enqueue(prop.FullyQualifiedType);
                }
                else
                {
                    ReportNonOutputProperty(spc, model, prop, prop.FullyQualifiedType);
                }
            }

            entry.Properties.Add(cp);
        }

        return entry;
    }

    private static void ReportNonOutputProperty(
        SourceProductionContext spc, OutputTypeModel model, OutputPropertyModel prop, string typeFqn)
    {
        spc.ReportDiagnostic(Diagnostic.Create(
            new DiagnosticDescriptor(
                "SCOUT001",
                "Non-[Output] reference type inside an [Output] type",
                "[Output] type '{0}' has a property '{1}' of type '{2}' that is not marked [Output] and is not a scalar or a collection of scalars. Mark the type [Output]. (Native AOT requires every serialized type to be known at compile time.)",
                "SuperCli",
                DiagnosticSeverity.Error,
                true),
            model.Location ?? Location.None,
            model.FullyQualifiedType, prop.Name, typeFqn));
    }

    private static readonly HashSet<string> CollectionTypeNames = new(System.StringComparer.Ordinal)
    {
        "List", "IList", "ICollection", "IEnumerable", "IReadOnlyList", "IReadOnlyCollection",
        "HashSet", "ISet", "Queue", "Stack", "LinkedList", "SortedSet"
    };

    private static (bool isCollection, ITypeSymbol? element) TryGetCollectionElement(ITypeSymbol type)
    {
        if (type is IArrayTypeSymbol array)
            return (true, array.ElementType);

        if (type is INamedTypeSymbol named && named.Arity == 1)
        {
            if (named.OriginalDefinition?.Name is { } name && CollectionTypeNames.Contains(name))
                return (true, named.TypeArguments[0]);
        }
        return (false, null);
    }

    private static bool IsScalarType(ITypeSymbol type)
    {
        var effective = type;
        if (type is INamedTypeSymbol nullable && nullable.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
            effective = nullable.TypeArguments[0];

        if (effective.TypeKind == TypeKind.Enum) return true;

        return effective.SpecialType switch
        {
            SpecialType.System_Boolean or SpecialType.System_Byte or SpecialType.System_SByte
            or SpecialType.System_Int16 or SpecialType.System_UInt16 or SpecialType.System_Int32
            or SpecialType.System_UInt32 or SpecialType.System_Int64 or SpecialType.System_UInt64
            or SpecialType.System_Single or SpecialType.System_Double or SpecialType.System_Decimal
            or SpecialType.System_Char or SpecialType.System_String
            or SpecialType.System_DateTime => true,
            _ => effective.ToDisplayString(FullyQualifiedFormat) is "System.DateTimeOffset"
                                                  or "System.Guid"
                                                  or "System.TimeSpan"
        };
    }

    /// <summary>
    /// 判断类型是否为原始 JSON 透传类型 <c>System.Text.Json.JsonElement</c>。
    /// <para>
    /// <see cref="JsonElement"/> 的 <see cref="SpecialType"/> 为 <see cref="SpecialType.None"/>，无法用
    /// <see cref="SpecialType"/> 匹配，因此按完全限定 display string 识别（与 DateTimeOffset/Guid/TimeSpan 同款处理）。
    /// 仅匹配非空 <c>JsonElement</c>（struct 本身已能表示 null/undefined，无需 <c>Nullable&lt;T&gt;</c>）。
    /// </para>
    /// </summary>
    private static bool IsRawJsonType(ITypeSymbol type)
    {
        return type.ToDisplayString(FullyQualifiedFormat) == "System.Text.Json.JsonElement";
    }

    /// <summary>
    /// Unwraps <c>Nullable&lt;T&gt;</c> to its underlying type, returning the effective type and whether
    /// it was nullable. Parsers and scalar JSON writers dispatch on the underlying SpecialType.
    /// </summary>
    private static (ITypeSymbol effective, bool isNullable) UnwrapNullable(ITypeSymbol type)
    {
        if (type is INamedTypeSymbol nullable && nullable.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
            return (nullable.TypeArguments[0], true);
        return (type, false);
    }
}
