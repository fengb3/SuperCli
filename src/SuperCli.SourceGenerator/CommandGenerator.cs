using System.Collections.Generic;
using System.Collections.Immutable;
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
    private const string CommandAttributeFullName = "SuperCli.Attributes.CommandAttribute";
    private const string CommandFilterAttributeFullName = "SuperCli.Attributes.CommandFilterAttribute";
    private const string GlobalOptionsAttributeFullName = "SuperCli.Attributes.GlobalOptionsAttribute";
    private const string OptionAttributeFullName = "SuperCli.Attributes.OptionAttribute";
    private const string CliDescriptionAttributeFullName = "SuperCli.CliDescriptionAttribute";
    private const string ArgumentAttributeFullName = "SuperCli.Attributes.ArgumentAttribute";

    private static readonly SymbolDisplayFormat FullyQualifiedFormat = new(
        globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Omitted,
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters);

    private static readonly SymbolDisplayFormat NamespaceFormat = new(
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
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

        // decrepated
        // context.RegisterSourceOutput(allCommandClasses, (spc, models) =>
        // {
        //     if (models.IsDefaultOrEmpty) return;
        //
        //     var runnerSource = CommandEmitter.EmitCommandRunner(models);
        //     spc.AddSource("GeneratedCommandRunner.g.cs", SourceText.From(runnerSource, Encoding.UTF8));
        //
        //     var builderSource = CommandEmitter.EmitBuilderOverride(models);
        //     spc.AddSource("CliApplicationBuilder.g.cs", SourceText.From(builderSource, Encoding.UTF8));
        // });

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
                    new DiagnosticDescriptor("SCGEN001", "SourceGenerator Error", "{0}", "SuperCli", DiagnosticSeverity.Error, true),
                    Location.None, ex.ToString()));
            }
        });

        // 为所有命令方法生成 Args 类和 ParseArgsFilter
        context.RegisterSourceOutput(allCommandClasses, (spc, models) =>
        {
            if (models.IsDefaultOrEmpty) return;

            var seenTypes = new HashSet<string>();
            var deduplicated = models
                .Where(m => m is not null && seenTypes.Add(m.ContainingType))
                .ToImmutableArray();

            try
            {
                var source = CommandArgsEmitter.EmitAllArgsAndParseFilters(deduplicated);
                spc.AddSource("CommandArgs.g.cs", SourceText.From(source, Encoding.UTF8));
            }
            catch (System.Exception ex)
            {
                spc.ReportDiagnostic(Diagnostic.Create(
                    new DiagnosticDescriptor("SCGEN001", "SourceGenerator Error", "{0}", "SuperCli", DiagnosticSeverity.Error, true),
                    Location.None, ex.ToString()));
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
                    new DiagnosticDescriptor("SCGEN001", "SourceGenerator Error", "{0}", "SuperCli", DiagnosticSeverity.Error, true),
                    Location.None, ex.ToString()));
            }
        });

        // 为所有命令生成路由分发方法
        context.RegisterSourceOutput(
            allCommandClasses.Combine(versionProvider),
            (spc, pair) =>
        {
            var models = pair.Left;
            var version = pair.Right;

            if (models.IsDefaultOrEmpty) return;

            var seenTypes = new HashSet<string>();
            var deduplicated = models
                .Where(m => m is not null && seenTypes.Add(m.ContainingType))
                .ToImmutableArray();

            try
            {
                var source = CommandDispatchEmitter.EmitDispatchRunner(deduplicated, version);
                spc.AddSource("CommandDispatch.g.cs", SourceText.From(source, Encoding.UTF8));
            }
            catch (System.Exception ex)
            {
                spc.ReportDiagnostic(Diagnostic.Create(
                    new DiagnosticDescriptor("SCGEN001", "SourceGenerator Error", "{0}", "SuperCli", DiagnosticSeverity.Error, true),
                    Location.None, ex.ToString()));
            }
        });

        // 为所有命令生成帮助文本方法
        context.RegisterSourceOutput(
            allCommandClasses.Combine(allGlobalOptionsClasses).Combine(versionProvider).Combine(rootDescriptionProvider),
            (spc, combined) =>
        {
            var rootDescription = combined.Right;
            var innerCombined = combined.Left;
            var pair = innerCombined.Left;
            var version = innerCombined.Right;
            var models = pair.Left;
            var globalOptsModels = pair.Right;

            if (models.IsDefaultOrEmpty) return;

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
                    new DiagnosticDescriptor("SCGEN001", "SourceGenerator Error", "{0}", "SuperCli", DiagnosticSeverity.Error, true),
                    Location.None, ex.ToString()));
            }
        });

        // 为所有命令生成 CliApplication 和 DI 注册
        context.RegisterSourceOutput(
            allCommandClasses.Combine(allGlobalOptionsClasses),
            (spc, pair) =>
        {
            var models = pair.Left;
            var globalOptsModels = pair.Right;

            if (models.IsDefaultOrEmpty) return;

            var seenTypes = new HashSet<string>();
            var deduplicated = models
                .Where(m => m is not null && seenTypes.Add(m.ContainingType))
                .ToImmutableArray();

            var globalOpts = globalOptsModels.FirstOrDefault(m => m is not null);

            try
            {
                var source = CliApplicationBuilderEmitter.EmitCliApplication(deduplicated, globalOpts);
                spc.AddSource("CliApplication.g.cs", SourceText.From(source, Encoding.UTF8));
            }
            catch (System.Exception ex)
            {
                spc.ReportDiagnostic(Diagnostic.Create(
                    new DiagnosticDescriptor("SCGEN001", "SourceGenerator Error", "{0}", "SuperCli", DiagnosticSeverity.Error, true),
                    Location.None, ex.ToString()));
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
                    new DiagnosticDescriptor("SCGEN001", "SourceGenerator Error", "{0}", "SuperCli", DiagnosticSeverity.Error, true),
                    Location.None, ex.ToString()));
            }
        });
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

        var classDocLines = CollectDocCommentLines(classDecl);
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

        // 收集类级 [CommandFilter] 的泛型参数
        CollectFilterTypes(typeSymbol.GetAttributes(), model.ClassFilters, FullyQualifiedFormat);

        // Iterate methods, find those with [Command]
        var methodNameOverloadIndex = new Dictionary<string, int>();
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

            // 计算重载索引
            if (!methodNameOverloadIndex.TryGetValue(method.Name, out var overloadIndex))
                overloadIndex = 0;
            methodNameOverloadIndex[method.Name] = overloadIndex + 1;

            var methodModel = new CommandMethodModel
            {
                Id = $"{model.ContainingType}_{method.Name}_{overloadIndex}",
                CommandName = methodCommandName,
                MethodName = method.Name,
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
                methodModel.Example = ExtractXmlElement(docLines, "example");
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
                var paramFullyQualified = paramType!.ToDisplayString(FullyQualifiedFormat);
                var specialType = paramType.SpecialType;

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
                    ? FormatDefaultValue(param.ExplicitDefaultValue, paramType)
                    : null;

                methodModel.Parameters.Add(new ParameterModel
                {
                    Name = param.Name,
                    KebabName = kebabName,
                    FullyQualifiedType = paramFullyQualified,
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

            model.Methods.Add(methodModel);
        }

        if (model.Methods.Count == 0)
            return null;

        return model;
    }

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

    private static bool IsExcludedType(ITypeSymbol type, SymbolDisplayFormat format)
    {
        var fullName = type.ToDisplayString(format);
        switch (fullName)
        {
            case "System.Threading.CancellationToken":
            case "SuperCli.CommandExecuteContext":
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
                sb.Append(char.ToLower(c));
            }
            else
            {
                sb.Append(char.ToLower(c));
            }
        }

        return sb.ToString();
    }

    private static string? FormatDefaultValue(object? value, ITypeSymbol type)
    {
        if (value is null) return "null";
        if (value is bool b) return b ? "true" : "false";
        if (value is string s) return $"\"{s}\"";
        if (value is char c) return $"'{c}'";
        if (value.GetType().IsEnum)
            return $"{type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)}.{value}";
        return value.ToString();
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
            var line = lines[i];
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
    /// 收集语法节点前所有 /// 注释行的纯文本内容（去除 /// 前缀和首尾空白）。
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
                var content = trimmed.Substring(3).Trim();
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
            var specialType = propType.SpecialType;
            var isFlag = specialType == SpecialType.System_Boolean;

            // Detect default value from property initializer (e.g. public bool Verbose { get; set; } = false;)
            var propDecl = property.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() as PropertyDeclarationSyntax;
            string? defaultValueExpr = null;
            bool isRequired = true;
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
}
