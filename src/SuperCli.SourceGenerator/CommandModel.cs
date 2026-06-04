using System.Collections.Generic;
using Microsoft.CodeAnalysis;

namespace SuperCli.SourceGenerator;

public sealed class ParameterModel
{
    public string Name { get; set; } = "";
    public string KebabName { get; set; } = "";
    public string FullyQualifiedType { get; set; } = "";
    public SpecialType SpecialType { get; set; }
    public bool IsRequired { get; set; }
    public string? DefaultValueExpr { get; set; }
    public bool IsFlag { get; set; }
    public bool IsExcluded { get; set; }
    public bool IsReferenceType { get; set; }
}

public sealed class CommandMethodModel
{
    public string CommandName { get; set; } = "";
    public string MethodName { get; set; } = "";
    public string ContainingType { get; set; } = "";
    public List<ParameterModel> Parameters { get; set; } = [];
    public Location? Location { get; set; }
}

public sealed class CommandClassModel
{
    public string ClassCommandName { get; set; } = "";
    public string FullClassCommandPath { get; set; } = "";
    public string ContainingType { get; set; } = "";
    public string ContainingNamespace { get; set; } = "";
    public List<CommandMethodModel> Methods { get; set; } = [];
    public Location? Location { get; set; }
}
