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

        // 为每个命令类生成扩展方法
        context.RegisterSourceOutput(allCommandClasses, (spc, models) =>
        {
            if (models.IsDefaultOrEmpty)
            {
                spc.ReportDiagnostic(Diagnostic.Create(
                    new DiagnosticDescriptor("SCGEN002", "SourceGenerator Info", "No command classes found. Models count: {0}", "SuperCli", DiagnosticSeverity.Warning, true),
                    Location.None, models.Length.ToString()));
                return;
            }

            spc.ReportDiagnostic(Diagnostic.Create(
                new DiagnosticDescriptor("SCGEN003", "SourceGenerator Info", "Found {0} command class models", "SuperCli", DiagnosticSeverity.Warning, true),
                Location.None, models.Length.ToString()));

            var seenTypes = new HashSet<string>();
            foreach (var m in models)
            {
                if (m is null) continue;
                if (!seenTypes.Add(m.ContainingType)) continue;

                var sanitizedTypeName = m.ContainingType.Replace('.', '_');
                var hintName = $"GeneratedCommandExtensions_{sanitizedTypeName}.g.cs";
                try
                {
                    var source = CommandExtensionEmitter.EmitExtensionMethods(m);
                    spc.ReportDiagnostic(Diagnostic.Create(
                        new DiagnosticDescriptor("SCGEN004", "SourceGenerator Info", "Generated {0}, source length: {1}", "SuperCli", DiagnosticSeverity.Warning, true),
                        Location.None, hintName, source.Length.ToString()));
                    spc.AddSource(hintName, SourceText.From(source, Encoding.UTF8));
                }
                catch (System.Exception ex)
                {
                    spc.ReportDiagnostic(Diagnostic.Create(
                        new DiagnosticDescriptor("SCGEN001", "SourceGenerator Error", "{0}", "SuperCli", DiagnosticSeverity.Error, true),
                        Location.None, ex.ToString()));
                }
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

        var model = new CommandClassModel
        {
            ClassCommandName = classCommandName,
            FullClassCommandPath = BuildFullCommandPath(typeSymbol, classCommandName, FullyQualifiedFormat),
            ContainingType = typeSymbol.ToDisplayString(FullyQualifiedFormat),
            ContainingNamespace = typeSymbol.ContainingNamespace.ToDisplayString(NamespaceFormat),
            Location = classDecl.Identifier.GetLocation()
        };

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
                Id = $"{model.ContainingNamespace}_{model.ContainingType}_{method.Name}_{overloadIndex}",
                CommandName = methodCommandName,
                MethodName = method.Name,
                ContainingType = model.ContainingType,
                Location = method.Locations.FirstOrDefault()
            };

            // Build parameter models
            foreach (var param in method.Parameters)
            {
                var paramType = param.Type;
                var paramFullyQualified = paramType!.ToDisplayString(FullyQualifiedFormat);
                var specialType = paramType.SpecialType;

                // Check if excluded type
                var isExcluded = IsExcludedType(paramType, FullyQualifiedFormat);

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
                    IsReferenceType = paramType.IsReferenceType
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
}
