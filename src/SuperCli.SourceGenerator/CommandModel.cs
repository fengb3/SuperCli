using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;

namespace SuperCli.SourceGenerator;

internal static class GeneratedIdentifier
{
    internal static string ForMethod(string signature)
    {
        using var sha256 = SHA256.Create();
        var digest = sha256.ComputeHash(Encoding.UTF8.GetBytes(signature));
        var identifier = new StringBuilder("M", 65);
        foreach (var octet in digest)
            identifier.Append(octet.ToString("x2", CultureInfo.InvariantCulture));
        return identifier.ToString();
    }

    // Encode delimiters and the escape marker itself, so distinct names stay distinct in C#.
    internal static string Encode(string value)
    {
        var name = new StringBuilder();
        foreach (var ch in value)
        {
            if (char.IsLetterOrDigit(ch)) name.Append(ch);
            else name.Append('_').Append(((int)ch).ToString("X4", CultureInfo.InvariantCulture));
        }
        return name.ToString();
    }
}

/// <summary>
/// 表示 CLI 命令中单个参数的描述模型。
/// <para>
/// 由 <see cref="CommandGenerator"/> 在分析标记了 <c>[Command]</c> 的方法参数时构建，
/// 随后被 <see cref="CommandEmitter"/> 用于生成参数解析、类型转换和校验代码。
/// </para>
/// </summary>
public sealed class ParameterModel
{
    public Location? Location { get; set; }
    public string DisplayType { get; set; } = "";
    /// <summary>
    /// 参数的原始名称（与 C# 方法参数名一致，PascalCase 形式）。
    /// <para>例如方法签名 <c>void Add(int X, int Y)</c> 中，此值为 <c>"X"</c>。</para>
    /// </summary>
    public string Name { get; set; } = "";

    /// <summary>
    /// 参数名称的 kebab-case 形式，用于 CLI 命令行参数的显示名称。
    /// <para>
    /// 生成器将 PascalCase 转换为 kebab-case，以便用户以 <c>--param-name</c> 的方式传参。
    /// 例如 <c>"MaxCount"</c> → <c>"--max-count"</c>。
    /// </para>
    /// </summary>
    public string KebabName { get; set; } = "";

    /// <summary>
    /// 参数类型的完全限定名称（包含命名空间）。
    /// <para>例如 <c>"System.Int32"</c>、<c>"System.String"</c>、<c>"System.Collections.Generic.List&lt;System.String&gt;"</c>。</para>
    /// <para>用于在生成的源码中生成正确的类型转换代码。</para>
    /// </summary>
    public string FullyQualifiedType { get; set; } = "";

    /// <summary>
    /// 参数的 Roslyn 特殊类型枚举值（<see cref="SpecialType"/>）。
    /// <para>
    /// 用于快速判断参数是否为基本类型（如 <see cref="SpecialType.System_Int32"/>、
    /// <see cref="SpecialType.System_String"/>），从而在代码生成时选择合适的
    /// <c>TryParse</c> 或直接赋值策略。
    /// </para>
    /// </summary>
    public SpecialType SpecialType { get; set; }

    /// <summary>
    /// 指示该参数是否为必填参数（即没有默认值）。
    /// <para>
    /// 设为 <c>true</c> 时，生成的参数解析代码会在运行时校验该参数是否已提供，
    /// 若用户未提供则会输出错误提示并终止命令执行。
    /// </para>
    /// </summary>
    public bool IsRequired { get; set; }

    /// <summary>
    /// 参数默认值的 C# 表达式文本；若无默认值则为 <c>null</c>。
    /// <para>
    /// 例如 <c>"0"</c>、<c>"\"default\""</c>、<c>"null"</c>。
    /// 生成器在用户未提供该参数时使用此表达式初始化参数值。
    /// </para>
    /// </summary>
    public string? DefaultValueExpr { get; set; }

    /// <summary>
    /// 指示该参数是否为布尔标志（flag）参数。
    /// <para>
    /// 当参数类型为 <c>bool</c> 时自动设为 <c>true</c>。
    /// 标志参数不需要显式传值（例如 <c>--verbose</c> 即表示 <c>true</c>），
    /// 生成器会为其生成特殊的无值解析逻辑。
    /// </para>
    /// </summary>
    public bool IsFlag { get; set; }

    /// <summary>
    /// 指示该参数是否应从 CLI 参数解析中排除。
    /// <para>
    /// 某些方法参数属于框架内部使用，不应暴露给命令行用户，例如：
    /// <list type="bullet">
    ///   <item><description><c>CancellationToken</c> — 由运行时自动传入</description></item>
    ///   <item><description><c>CommandExecuteContext</c> — 框架提供的执行上下文</description></item>
    /// </list>
    /// 生成器在构建参数列表时会跳过这些参数。
    /// </para>
    /// </summary>
    public bool IsExcluded { get; set; }

    /// <summary>
    /// 指示该参数是否为位置参数（标记了 <c>[Argument]</c> attribute）。
    /// 位置参数可以按位置传值，也可以通过 --name 传值。
    /// </summary>
    public bool IsPositional { get; set; }

    /// <summary>
    /// 指示该参数的类型是否为引用类型。
    /// <para>
    /// 用于在生成参数解析代码时区分处理逻辑：引用类型参数在未提供时
    /// 默认赋值为 <c>null</c>（而非触发必填校验错误）。
    /// </para>
    /// </summary>
    public bool IsReferenceType { get; set; }

    /// <summary>
    /// 参数的描述文本，来自 XML 文档注释中的 <c>&lt;param&gt;</c> 元素。
    /// </summary>
    public string Description { get; set; } = "";
}

/// <summary>
/// 表示标记了 <c>[Command]</c> 特性的单个命令方法的描述模型。
/// <para>
/// 每个被 <c>[Command("name")]</c> 标记的方法都会生成一个此模型实例。
/// 该模型包含命令名称、方法元数据及其参数列表，用于生成该命令的
/// 入口分发方法和参数解析代码。
/// </para>
/// </summary>
public sealed class CommandMethodModel
{
    internal bool CanRunDirectly { get; set; }
    public string Signature { get; set; } = "";
    /// <summary>
    /// 命令方法签名编码后的标识符，共享于生成的参数、过滤器和分发管线。
    /// </summary>
    public string Id { get; set; } = "";

    /// <summary>
    /// 命令的名称，来自 <c>[Command("name")]</c> 特性参数。
    /// <para>
    /// 这是用户在 CLI 中输入的子命令名称。
    /// 例如 <c>[Command("add")]</c> 对应此值为 <c>"add"</c>。
    /// </para>
    /// </summary>
    public string CommandName { get; set; } = "";

    /// <summary>
    /// 命令方法的 C# 方法名称。
    /// <para>
    /// 用于在生成的源码中构造方法调用表达式。
    /// 例如方法 <c>void Add(int x, int y)</c> 对应此值为 <c>"Add"</c>。
    /// </para>
    /// </summary>
    public string MethodName { get; set; } = "";

    /// <summary>
    /// 包含此方法的类型的完全限定名称（含命名空间和嵌套类型路径）。
    /// <para>
    /// 用于在生成的代码中正确定位和实例化命令类，以及构造方法调用表达式。
    /// 例如 <c>"MyApp.Commands.CalcCommand"</c>。
    /// </para>
    /// </summary>
    public string ContainingType { get; set; } = "";

    /// <summary>
    /// 该命令方法的所有参数模型列表。
    /// <para>
    /// 列表中排除了 <see cref="ParameterModel.IsExcluded"/> 为 <c>true</c> 的框架参数，
    /// 仅包含需要在 CLI 中暴露给用户的参数。
    /// 生成器遍历此列表来生成参数解析和值绑定代码。
    /// </para>
    /// </summary>
    public List<ParameterModel> Parameters { get; set; } = [];

    /// <summary>
    /// 方法上的 <c>[CommandFilter]</c> 特性中声明的 filter 类型的完全限定名称列表。
    /// <para>
    /// 例如方法标记了 <c>[CommandFilter&lt;ValidationFilter, HappyFilter&gt;]</c>，
    /// 则此列表包含 <c>["ValidationFilter", "HappyFilter"]</c> 的完全限定名。
    /// </para>
    /// </summary>
    public List<string> Filters { get; set; } = [];

    /// <summary>
    /// 该 <c>[Command]</c> 特性在源代码中的位置信息。
    /// <para>
    /// 用于在编译时生成诊断信息（如错误或警告）时，精确定位到源码位置，
    /// 使 IDE 能够在正确的行上显示错误提示。
    /// </para>
    /// </summary>
    /// <summary>
    /// 命令方法的摘要描述，来自 XML 文档注释中的 <c>&lt;summary&gt;</c> 元素。
    /// </summary>
    public string Summary { get; set; } = "";

    /// <summary>
    /// 命令方法的示例描述，来自 XML 文档注释中的 <c>&lt;example&gt;</c> 元素。
    /// </summary>
    public string Example { get; set; } = "";

    /// <summary>
    /// 命令返回的业务类型。Task 和 ValueTask 先解包，无数据时为空。
    /// </summary>
    internal ITypeSymbol? ResultType { get; set; }

    /// <summary>调用命令后是否需要等待任务完成。</summary>
    internal bool AwaitReturn { get; set; }

    public Location? Location { get; set; }
}

/// <summary>
/// 表示一个完整的命令类的描述模型，包含类级命令和所有方法级子命令。
/// <para>
/// 每个标记了 <c>[Command("name")]</c> 特性的类都会生成一个此模型实例。
/// 该模型描述了命令层级结构（支持嵌套类形成多级命令路径）、
/// 所有子命令方法，以及类所在的命名空间等元数据。
/// </para>
/// <para>
/// 此模型是源生成器的顶层输出对象，被 <see cref="CommandEmitter"/> 用于生成：
/// <list type="bullet">
///   <item><description>命令分发树（<c>CommandDispatchNode</c> 层级结构）</description></item>
///   <item><description>各子命令的 <c>RunCommand_*</c> 执行方法</description></item>
///   <item><description>DI 注册代码</description></item>
/// </list>
/// </para>
/// </summary>
public sealed class CommandClassModel
{
    public List<(string Path, string Summary)> AncestorGroups { get; } = [];
    /// <summary>
    /// 类级别的命令名称，来自类上的 <c>[Command("name")]</c> 特性。
    /// <para>
    /// 这是用户在 CLI 中输入的顶层命令名称。
    /// 例如 <c>[Command("calc")] class CalcCommand</c> 对应此值为 <c>"calc"</c>。
    /// </para>
    /// </summary>
    public string ClassCommandName { get; set; } = "";

    /// <summary>
    /// 命令的完整路径，由外层嵌套类的命令名称逐级拼接而成。
    /// <para>
    /// 支持多级嵌套命令场景。例如一个嵌套在 <c>[Command("calc")]</c> 类中
    /// 的 <c>[Command("advanced")]</c> 嵌套类中的 <c>[Command("pow")]</c> 方法，
    /// 其完整命令路径为 <c>"calc advanced pow"</c>。
    /// </para>
    /// <para>
    /// 生成器使用此路径在命令分发树中构建正确的层级关系。
    /// </para>
    /// </summary>
    public string FullClassCommandPath { get; set; } = "";

    /// <summary>
    /// 命令类的完全限定类型名称（含命名空间和嵌套类型路径）。
    /// <para>
    /// 用于在生成的代码中引用和实例化该命令类。
    /// 例如 <c>"MyApp.Commands.CalcCommand"</c>。
    /// </para>
    /// </summary>
    public string ContainingType { get; set; } = "";

    /// <summary>
    /// 命令类所在的命名空间。
    /// <para>
    /// 用于在生成的源码文件顶部生成正确的 <c>using</c> 语句，
    /// 确保类型引用能够正确解析。
    /// </para>
    /// </summary>
    public string ContainingNamespace { get; set; } = "";

    /// <summary>
    /// 该命令类中所有标记了 <c>[Command]</c> 特性的方法模型列表。
    /// <para>
    /// 每个方法对应一个子命令。生成器遍历此列表为每个子命令生成
    /// 独立的参数解析和执行方法。
    /// </para>
    /// </summary>
    public List<CommandMethodModel> Methods { get; set; } = [];

    /// <summary>
    /// 类上的 <c>[CommandFilter]</c> 特性中声明的 filter 类型的完全限定名称列表。
    /// <para>
    /// 例如类标记了 <c>[CommandFilter&lt;LoggingFilter&gt;]</c>，
    /// 则此列表包含 <c>["LoggingFilter"]</c> 的完全限定名。
    /// 类级 filter 会应用于该类中的所有命令方法。
    /// </para>
    /// </summary>
    public List<string> ClassFilters { get; set; } = [];

    internal bool HasUserFilters(CommandMethodModel method) =>
        ClassFilters.Count != 0 || method.Filters.Count != 0;

    /// <summary>
    /// 命令类的摘要描述，来自 XML 文档注释中的 <c>&lt;summary&gt;</c> 元素。
    /// </summary>
    public string Summary { get; set; } = "";

    /// <summary>
    /// 命令类的示例描述，来自 XML 文档注释中的 <c>&lt;example&gt;</c> 元素。
    /// </summary>
    public string Example { get; set; } = "";

    /// <summary>
    /// 类级别 <c>[Command]</c> 特性在源代码中的位置信息。
    /// <para>
    /// 用于在编译时生成诊断信息时精确定位到源码位置，
    /// 使 IDE 能够在正确的行上显示错误或警告。
    /// </para>
    /// </summary>
    public Location? Location { get; set; }
}

/// <summary>
/// 表示全局选项类中单个属性的描述模型。
/// <para>
/// 由 <see cref="CommandGenerator"/> 在分析标记了 <c>[GlobalOptions]</c> 的类属性时构建，
/// 用于生成全局选项解析代码和帮助文本。
/// </para>
/// </summary>
public sealed class GlobalOptionModel
{
    /// <summary>
    /// 属性的原始名称（与 C# 属性名一致）。
    /// </summary>
    public string PropertyName { get; set; } = "";

    /// <summary>
    /// CLI 长选项名称，来自 <c>[Option("--name")]</c>，例如 <c>"--verbose"</c>。
    /// </summary>
    public string CliName { get; set; } = "";

    /// <summary>
    /// CLI 短选项名称，来自 <c>[Option(ShortName = "-v")]</c>，例如 <c>"-v"</c>。若无则为 <c>null</c>。
    /// </summary>
    public string? ShortName { get; set; }

    /// <summary>
    /// 属性类型的完全限定名称。
    /// </summary>
    public string FullyQualifiedType { get; set; } = "";

    /// <summary>
    /// 属性的 Roslyn 特殊类型枚举值。
    /// </summary>
    public SpecialType SpecialType { get; set; }

    /// <summary>
    /// 指示该选项是否为布尔标志（flag）。
    /// </summary>
    public bool IsFlag { get; set; }

    /// <summary>
    /// 指示该选项是否为必填。
    /// </summary>
    public bool IsRequired { get; set; }

    /// <summary>
    /// 属性默认值的 C# 表达式文本；若无默认值则为 <c>null</c>。
    /// </summary>
    public string? DefaultValueExpr { get; set; }

    /// <summary>
    /// 简化的默认值显示文本，用于帮助文本。复杂表达式不显示。
    /// </summary>
    public string? DefaultValueDisplay { get; set; }

    /// <summary>
    /// 属性的描述文本，来自 XML 文档注释中的 <c>&lt;summary&gt;</c> 元素。
    /// </summary>
    public string Description { get; set; } = "";
}

/// <summary>
/// 表示标记了 <c>[GlobalOptions]</c> 特性的全局选项类的描述模型。
/// <para>
/// 全局选项在命令分发前解析，从 args 中剥离后通过 DI 注入到命令中。
/// </para>
/// </summary>
public sealed class GlobalOptionsClassModel
{
    /// <summary>
    /// 全局选项类的完全限定类型名称。
    /// </summary>
    public string ContainingType { get; set; } = "";

    /// <summary>
    /// 全局选项类所在的命名空间。
    /// </summary>
    public string ContainingNamespace { get; set; } = "";

    /// <summary>
    /// 该类中所有标记了 <c>[Option]</c> 特性的属性模型列表。
    /// </summary>
    public List<GlobalOptionModel> Options { get; set; } = [];
}
