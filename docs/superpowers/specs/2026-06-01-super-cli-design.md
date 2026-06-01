# Super CLI — .NET CLI 框架设计文档

> 日期：2026-06-01
> 状态：Draft

## 概述

Super CLI 是一个基于 .NET 10 Source Generator 的 CLI 框架，目标是解决 ConsoleAppFramework v5 的核心痛点：Help 系统不可定制、子命令路由扁平、Filter 管道绕过 Help/Version、参数验证不足。

### 核心目标

- .NET 10 + NativeAOT，零反射，零分配
- 类 = 命令组，方法 = 子命令，XML Doc = Help 元数据
- 层级路由，Help 按级展示
- Help/Version 作为内置 Filter，经过管道
- V1 保持简洁，Attribute 驱动，无运行时配置 API

---

## 1. 编程模型

### 1.1 命令声明

用 `[Command]` Attribute 标注类和方法。类代表命令组（parent command），方法代表子命令（subcommand）。命令名完全由 Attribute 声明，不依赖类名/方法名约定。

```csharp
/// <summary>Database management commands</summary>
/// <note>Requires database connection configured</note>
[Command("db")]
public class DbCommands
{
    /// <summary>Run pending migrations</summary>
    /// <example>myapp db migrate --target v2</example>
    /// <example>myapp db migrate --dry-run</example>
    [Command("migrate")]
    public void Migrate(string? target = null, bool dryRun = false)
    {
        // ...
    }

    /// <summary>Seed initial data</summary>
    /// <example>myapp db seed --env production</example>
    [Command("seed")]
    public void Seed(string env = "development")
    {
        // ...
    }
}

/// <summary>Greet someone</summary>
[Command("greet")]
public class GreetCommands
{
    /// <summary>Say hello</summary>
    /// <example>myapp greet hello --name Alice --count 3</example>
    [Command("hello")]
    public void Hello(string name, int count = 1)
    {
        for (int i = 0; i < count; i++)
            Console.WriteLine($"Hello, {name}!");
    }
}
```

### 1.2 入口点

```csharp
var app = CliApp.Create();
app.Run(args);
```

V1 不提供 `UseFilter`、`AddCommand` 等运行时配置 API。所有声明通过 Attribute + XML Doc 完成，SG 在编译时生成全部代码。

### 1.3 命名规则

| 声明 | Attribute | 示例 |
|------|-----------|------|
| 命令组 | `[Command("db")]` 标注在类上 | `myapp db` |
| 子命令 | `[Command("migrate")]` 标注在方法上 | `myapp db migrate` |
| 选项 | 方法参数自动映射 | `--target v2` |
| 全局选项 | `[Option]` 标注在 GlobalOptions 类属性上 | `--api-key` |

---

## 2. XML Doc 元数据模型

### 2.1 提取机制

SG 从编译中提取 XML Doc 文档注释，生成结构化的 Help 内容数据。不限于特定标签——所有 XML Doc 标签都会被提取。

### 2.2 标准标签

| XML 标签 | 用途 | Help 渲染位置 |
|----------|------|---------------|
| `<summary>` | 命令描述 | 命令列表、命令详情 |
| `<example>` | 使用示例 | Examples 段 |
| `<param>` | 参数描述 | Options 段 |

### 2.3 自定义标签

用户可以添加任意自定义 XML Doc 标签，SG 会全部提取。默认 HelpFilter 渲染已知标签，自定义 HelpFilter 可以处理任意标签。

```csharp
/// <summary>Run pending migrations</summary>
/// <example>myapp db migrate --target v2</example>
/// <note>Requires database connection configured</note>
/// <seealso>db seed</seealso>
/// <tip>Use --dry-run to preview changes</tip>
[Command("migrate")]
public void Migrate(string? target = null) { ... }
```

### 2.4 SG 生成的数据模型

SG 为每个命令生成静态 Help 数据：

```csharp
// SG 生成的代码（概念）
internal sealed class DbCommands_Migrate_HelpData
{
    public static CommandHelpData Data => new()
    {
        CommandPath = "db migrate",
        Summary = "Run pending migrations",
        Examples = ["myapp db migrate --target v2", "myapp db migrate --dry-run"],
        CustomTags = new Dictionary<string, string[]>
        {
            ["note"] = ["Requires database connection configured"],
            ["seealso"] = ["db seed"],
            ["tip"] = ["Use --dry-run to preview changes"],
        },
        Options =
        [
            new OptionHelpData("target", typeof(string), DefaultValue: null, Description: "..."),
            new OptionHelpData("dryRun", typeof(bool), DefaultValue: false, Description: "..."),
        ]
    };
}
```

---

## 3. 层级路由

### 3.1 路由树构建

SG 扫描所有 `[Command]` 标注，构建路由树：

```
root
├── db              → DbCommands 类
│   ├── migrate     → DbCommands.Migrate()
│   └── seed        → DbCommands.Seed()
└── greet           → GreetCommands 类
    └── hello       → GreetCommands.Hello()
```

路由规则：
- `[Command("db")]` 标注在类上 → `db` 成为顶层命令
- `[Command("migrate")]` 标注在类内方法上 → 组合为 `db migrate`
- 支持更深的层级：类 `[Command("db")]` + 方法 `[Command("migrate")]` + ...

### 3.2 Help 按层级展示

HelpFilter 根据当前路由层级渲染对应帮助：

```bash
$ myapp --help

Usage: myapp [command] [options]

Global options:
  -k, --api-key <KEY>    API key for authentication
  -v, --verbose          Enable verbose output

Commands:
  db        Database management commands
  greet     Greet someone

$ myapp db --help

Usage: myapp db [command] [options]

Commands:
  migrate   Run pending migrations
  seed      Seed initial data

Note: Requires database connection configured

$ myapp db migrate --help

Usage: myapp db migrate [options]

Options:
  --target <VERSION>     Target migration version
  --dry-run              Preview changes without applying

Examples:
  myapp db migrate --target v2
  myapp db migrate --dry-run

See also: db seed
```

### 3.3 未知命令处理

输入不存在的命令时，显示当前层级的帮助而非全部命令列表：

```bash
$ myapp foo
Error: Unknown command 'foo'

Commands:
  db        Database management commands
  greet     Greet someone

$ myapp db foo
Error: Unknown command 'foo'

Commands:
  migrate   Run pending migrations
  seed      Seed initial data
```

---

## 4. Filter 管道

### 4.1 设计原则

V1 采用纯 Attribute 声明式 Filter：
- Filter 通过 `[Filter<T>]` Attribute 标注在类或方法上
- 类上的 Filter 对该命令组下所有方法生效
- 方法上的 Filter 仅对该命令生效
- 不提供 `app.UseFilter()` 运行时 API

### 4.2 内置 Filter

Help 和 Version 作为内置 Filter 实现，通过检测 `--help` / `--version` 参数进行截断：

```
请求进入
  │
  ├─ 用户 Filter（类级别）     ← 该命令组下所有命令都经过
  ├─ 用户 Filter（方法级别）   ← 仅该命令经过
  │
  ├─ HelpFilter (内置)         ← 检测 --help → 渲染帮助 + short-circuit
  ├─ VersionFilter (内置)      ← 检测 --version → 输出版本 + short-circuit
  │
  └─ 命令执行                  ← 未被截断时执行
```

### 4.3 Filter 声明

```csharp
[Command("db")]
[Filter<DbConnectionFilter>]    // 类级别：db 下所有命令生效
[Filter<LoggingFilter>]
public class DbCommands
{
    [Command("migrate")]
    [Filter<MigrationFilter>]   // 方法级别：仅 migrate 生效
    public void Migrate(string? target = null) { ... }

    [Command("seed")]
    // 没有 Filter，只用类级别的
    public void Seed(string env = "development") { ... }
}
```

### 4.4 管道合并逻辑

SG 将类级别和方法级别的 Filter 按顺序合并，然后追加内置 Filter：

```
类级别 Filter       方法级别 Filter        内置 Filter
──────────────     ──────────────       ──────────────
DbConnection...    MigrationFilter       HelpFilter
LoggingFilter                            VersionFilter
       ↓                  ↓                    ↓
       └──────────────────┼────────────────────┘
                          ↓
  DbConnectionFilter → LoggingFilter → MigrationFilter → HelpFilter → VersionFilter → 命令
```

### 4.5 Filter 基类

```csharp
public abstract class CommandFilter(CommandFilter next)
{
    protected CommandFilter Next { get; } = next;

    public abstract Task InvokeAsync(CommandContext ctx, CancellationToken ct);
}
```

SG 在生成管道代码时负责 `new` 每个 Filter 实例，按顺序注入 `Next`，形成链式调用。Filter 类必须有一个接收 `CommandFilter` 的主构造函数。

V1 不支持替换内置 Filter。后续版本可以开放 `app.ReplaceFilter<HelpFilter, CustomHelpFilter>()` API。

---

## 5. 全局参数

> V1 不实现。后续版本通过 `[GlobalOptions]` Attribute 标注类，SG 自动扫描并注入到 `CommandContext`。

---

## 6. 参数解析与验证

### 6.1 支持的方法返回值

命令方法支持以下返回值类型：

| 返回值 | 行为 |
|--------|------|
| `void` | 同步执行 |
| `Task` | 异步执行，await 完成后退出 |
| `int` | 同步执行，返回值作为退出码 |
| `Task<int>` | 异步执行，返回值作为退出码 |

### 6.2 自动映射

方法参数自动映射为 CLI 选项：
- 参数名转 kebab-case：`dryRun` → `--dry-run`
- `bool` 类型自动为 flag（无需值）：`--dry-run`
- 默认值从方法参数默认值获取
- `CancellationToken` 和 `CommandContext` 类型自动排除，不作为 CLI 参数

### 6.2 验证 Attribute

SG 生成验证代码，零反射：

```csharp
[Command("deploy")]
public void Deploy(
    [Range(1, 10)] int replicas,
    [Regex(@"^[a-z]+$")] string env,
    [FilePath] string config)
{ ... }
```

### 6.3 内置验证 Attribute

| Attribute | 作用 | 错误信息格式 |
|-----------|------|-------------|
| `[Range(min, max)]` | 数值范围 | `--replicas value '20' is out of range (1-10)` |
| `[Regex(pattern)]` | 正则匹配 | `--env must match pattern ^[a-z]+$ (got 'Prod')` |
| `[FilePath]` | 文件必须存在 | `--config file 'missing.yml' does not exist` |
| `[Required]` | 必填参数 | `--name is required` |
| `[AllowedValues("a", "b")]` | 枚举值限制 | `--env must be one of: dev, staging, prod (got 'test')` |

### 6.4 错误信息

验证失败时输出友好错误，列出所有问题后统一退出：

```bash
$ myapp deploy --replicas 20 --env Prod --config missing.yml

Error: --replicas value '20' is out of range (1-10)
Error: --env must match pattern ^[a-z]+$ (got 'Prod')
Error: --config file 'missing.yml' does not exist
```

---

## 7. Source Generator 生成代码设计

SG 的核心职责：扫描 `[Command]`、`[Filter<T>]`、XML Doc，生成一个完整的 `Run` 方法，包含路由、参数解析、Filter 管道编排、Help 渲染——全部静态代码，零反射。

### 7.1 用户代码（输入）

```csharp
/// <summary>Database management commands</summary>
[Command("db")]
[Filter<LoggingFilter>]
public class DbCommands
{
    /// <summary>Run pending migrations</summary>
    /// <example>myapp db migrate --target v2</example>
    [Command("migrate")]
    public void Migrate(string? target = null, bool dryRun = false)
    {
        Console.WriteLine($"Migrating to {target}, dryRun={dryRun}");
    }

    /// <summary>Seed initial data</summary>
    /// <example>myapp db seed --env production</example>
    [Command("seed")]
    public void Seed(string env = "development")
    {
        Console.WriteLine($"Seeding {env}");
    }
}

/// <summary>Greet someone</summary>
[Command("greet")]
public class GreetCommands
{
    /// <summary>Say hello</summary>
    /// <example>myapp greet hello --name Alice</example>
    [Command("hello")]
    public void Hello(string name, int count = 1)
    {
        for (int i = 0; i < count; i++)
            Console.WriteLine($"Hello, {name}!");
    }
}
```

### 7.2 SG 生成的代码（输出）

以下为概念性输出，展示 SG 为上述用户代码生成的完整 `Run` 方法：

```csharp
// <auto-generated/>
using System;
using System.Threading;
using System.Threading.Tasks;
using SuperCLI;

public static partial class CliApp
{
    public static void Run(string[] args)
    {
        // ---- 第一阶段：路由匹配 ----
        // 根据 args[0] 决定进入哪个命令组
        // 无参数或 --help/-h 显示根级帮助

        if (args.Length == 0)
        {
            ShowRootHelp();
            return;
        }

        var hasHelp = false;
        var hasVersion = false;

        // 预扫描：检测 --help / --version / -h / -v
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--help" || args[i] == "-h") hasHelp = true;
            if (args[i] == "--version" || args[i] == "-v") hasVersion = true;
        }

        // ---- 路由：switch-case 匹配命令组 ----
        switch (args[0])
        {
            case "db":
            {
                // 构建该命令组的 Filter 管道
                // 类级别 Filter: LoggingFilter
                // 内置 Filter: HelpFilter, VersionFilter

                var ctx = new CommandContext("db", args);

                if (args.Length == 1)
                {
                    // myapp db → 显示 db 组帮助
                    // 经过 Filter 管道
                    var pipeline = new LoggingFilter(
                        new HelpFilter(
                            new VersionFilter(
                                new TerminalCommand(ctx, () => ShowDbGroupHelp()))));
                    pipeline.InvokeAsync(ctx, default).GetAwaiter().GetResult();
                    return;
                }

                // ---- 路由：switch-case 匹配子命令 ----
                switch (args[1])
                {
                    case "migrate":
                    {
                        var commandCtx = new CommandContext("db migrate", args);

                        if (hasHelp)
                        {
                            // --help → 经过管道，HelpFilter 截断
                            var pipeline = new LoggingFilter(
                                new HelpFilter(
                                    new VersionFilter(
                                        new TerminalCommand(commandCtx, null))));
                            pipeline.InvokeAsync(commandCtx, default).GetAwaiter().GetResult();
                            return;
                        }

                        // ---- 参数解析：逐个解析命令参数 ----
                        string? target = null;
                        bool dryRun = false;
                        var errors = new System.Collections.Generic.List<string>();

                        for (int i = 2; i < args.Length; i++)
                        {
                            switch (args[i])
                            {
                                case "--target":
                                    if (i + 1 < args.Length)
                                        target = args[++i];
                                    else
                                        errors.Add("--target requires a value");
                                    break;
                                case "--dry-run":
                                    dryRun = true;
                                    break;
                                default:
                                    if (args[i].StartsWith("-"))
                                        errors.Add($"Unknown option: {args[i]}");
                                    break;
                            }
                        }

                        if (errors.Count > 0)
                        {
                            foreach (var e in errors) Console.Error.WriteLine($"Error: {e}");
                            return;
                        }

                        // ---- 构建 Filter 管道并执行 ----
                        var instance = new DbCommands();
                        var execPipeline = new LoggingFilter(
                            new HelpFilter(
                                new VersionFilter(
                                    new TerminalCommand(commandCtx, () => instance.Migrate(target, dryRun)))));
                        execPipeline.InvokeAsync(commandCtx, default).GetAwaiter().GetResult();
                        return;
                    }

                    case "seed":
                    {
                        var commandCtx = new CommandContext("db seed", args);

                        if (hasHelp)
                        {
                            var pipeline = new LoggingFilter(
                                new HelpFilter(
                                    new VersionFilter(
                                        new TerminalCommand(commandCtx, null))));
                            pipeline.InvokeAsync(commandCtx, default).GetAwaiter().GetResult();
                            return;
                        }

                        // ---- 参数解析 ----
                        string env = "development"; // 默认值
                        var errors = new System.Collections.Generic.List<string>();

                        for (int i = 2; i < args.Length; i++)
                        {
                            switch (args[i])
                            {
                                case "--env":
                                    if (i + 1 < args.Length)
                                        env = args[++i];
                                    else
                                        errors.Add("--env requires a value");
                                    break;
                                default:
                                    if (args[i].StartsWith("-"))
                                        errors.Add($"Unknown option: {args[i]}");
                                    break;
                            }
                        }

                        if (errors.Count > 0)
                        {
                            foreach (var e in errors) Console.Error.WriteLine($"Error: {e}");
                            return;
                        }

                        var instance = new DbCommands();
                        var execPipeline = new LoggingFilter(
                            new HelpFilter(
                                new VersionFilter(
                                    new TerminalCommand(commandCtx, () => instance.Seed(env)))));
                        execPipeline.InvokeAsync(commandCtx, default).GetAwaiter().GetResult();
                        return;
                    }

                    default:
                        Console.Error.WriteLine($"Error: Unknown command 'db {args[1]}'");
                        ShowDbGroupHelp();
                        return;
                }
            }

            case "greet":
            {
                var ctx = new CommandContext("greet", args);

                if (args.Length == 1)
                {
                    var pipeline = new HelpFilter(
                        new VersionFilter(
                            new TerminalCommand(ctx, () => ShowGreetGroupHelp())));
                    pipeline.InvokeAsync(ctx, default).GetAwaiter().GetResult();
                    return;
                }

                switch (args[1])
                {
                    case "hello":
                    {
                        var commandCtx = new CommandContext("greet hello", args);

                        if (hasHelp)
                        {
                            var pipeline = new HelpFilter(
                                new VersionFilter(
                                    new TerminalCommand(commandCtx, null)));
                            pipeline.InvokeAsync(commandCtx, default).GetAwaiter().GetResult();
                            return;
                        }

                        // ---- 参数解析 + 验证 ----
                        string? name = null;
                        int count = 1;
                        var errors = new System.Collections.Generic.List<string>();

                        for (int i = 2; i < args.Length; i++)
                        {
                            switch (args[i])
                            {
                                case "--name":
                                    if (i + 1 < args.Length)
                                        name = args[++i];
                                    else
                                        errors.Add("--name requires a value");
                                    break;
                                case "--count":
                                    if (i + 1 < args.Length && int.TryParse(args[++i], out var c))
                                        count = c;
                                    else
                                        errors.Add("--count requires an integer");
                                    break;
                                default:
                                    if (args[i].StartsWith("-"))
                                        errors.Add($"Unknown option: {args[i]}");
                                    break;
                            }
                        }

                        // 验证：[Required] → name 不能为空
                        if (name is null)
                            errors.Add("--name is required");

                        if (errors.Count > 0)
                        {
                            foreach (var e in errors) Console.Error.WriteLine($"Error: {e}");
                            return;
                        }

                        var instance = new GreetCommands();
                        var execPipeline = new HelpFilter(
                            new VersionFilter(
                                new TerminalCommand(commandCtx, () => instance.Hello(name!, count))));
                        execPipeline.InvokeAsync(commandCtx, default).GetAwaiter().GetResult();
                        return;
                    }

                    default:
                        Console.Error.WriteLine($"Error: Unknown command 'greet {args[1]}'");
                        ShowGreetGroupHelp();
                        return;
                }
            }

            case "--help":
            case "-h":
                ShowRootHelp();
                return;

            case "--version":
            case "-v":
                Console.WriteLine("MyApp v1.0.0");
                return;

            default:
                Console.Error.WriteLine($"Error: Unknown command '{args[0]}'");
                ShowRootHelp();
                return;
        }
    }
}
```

### 7.3 Help 数据生成

SG 同时为每个命令和命令组生成静态 Help 数据：

```csharp
// <auto-generated/>
internal static class Generated_HelpData
{
    // 根级帮助
    public static void ShowRootHelp()
    {
        Console.WriteLine("Usage: myapp [command] [options]");
        Console.WriteLine();
        Console.WriteLine("Commands:");
        Console.WriteLine("  db        Database management commands");
        Console.WriteLine("  greet     Greet someone");
        Console.WriteLine();
        Console.WriteLine("Run 'myapp <command> --help' for more information.");
    }

    // db 组帮助
    public static void ShowDbGroupHelp()
    {
        Console.WriteLine("Usage: myapp db [command] [options]");
        Console.WriteLine();
        Console.WriteLine("Commands:");
        Console.WriteLine("  migrate   Run pending migrations");
        Console.WriteLine("  seed      Seed initial data");
        Console.WriteLine();
        Console.WriteLine("Run 'myapp db <command> --help' for more information.");
    }

    // db migrate 命令帮助（含 Example 和自定义标签）
    public static void ShowDbMigrateHelp()
    {
        Console.WriteLine("Usage: myapp db migrate [options]");
        Console.WriteLine();
        Console.WriteLine("Options:");
        Console.WriteLine("  --target <VERSION>     Target migration version");
        Console.WriteLine("  --dry-run              Preview changes without applying");
        Console.WriteLine();
        Console.WriteLine("Examples:");
        Console.WriteLine("  myapp db migrate --target v2");
        Console.WriteLine();
        Console.WriteLine("Run 'myapp db <command> --help' for more information.");
    }

    // ... 其他命令组的帮助方法
}
```

### 7.4 Filter 管道构建模式

SG 生成的 Filter 管道使用嵌套构造，每个 Filter 包装下一个：

```
TerminalCommand（最终执行命令或帮助）
  ↑ 包装
VersionFilter（检测 --version）
  ↑ 包装
HelpFilter（检测 --help）
  ↑ 包装
用户 Filter（类级别 + 方法级别，按声明顺序嵌套）
```

`TerminalCommand` 是一个特殊的内部 Filter，表示管道末端：
- 如果有 action（实际命令），执行 action
- 如果 action 为 null（被 Help/Version 截断场景），直接返回

```csharp
internal sealed class TerminalCommand(CommandFilter next) : CommandFilter(next)
{
    private readonly Action? _action = null;

    public TerminalCommand(CommandContext ctx, Action? action) : this()
    {
        _action = action;
    }

    public override Task InvokeAsync(CommandContext ctx, CancellationToken ct)
    {
        _action?.Invoke();
        return Task.CompletedTask;
    }
}
```

### 7.5 生成代码特征

| 特征 | 实现方式 |
|------|---------|
| 路由 | `switch(args[0])` 嵌套 `switch(args[1])`，支持任意深度 |
| 参数解析 | `for` 循环 + `switch` 匹配 `--option-name`，强类型赋值 |
| 默认值 | 直接在变量声明时赋值：`string env = "development"` |
| 类型转换 | 内联 `TryParse`：`int.TryParse(args[++i], out var c)` |
| 验证 | 解析完成后逐条检查，收集所有错误统一输出 |
| Filter 管道 | 嵌套 `new` 构造，编译时确定完整链 |
| Help 数据 | 静态方法，直接 `Console.WriteLine` 输出 |
| 零反射 | 所有类型在编译时已知，直接 `new` 实例化 |
| 零分配 | 仅在栈上分配解析变量，无 `List`/`Dictionary` 等堆分配 |

---

## 8. 项目结构

```
SuperCLI/
├── src/
│   ├── SuperCLI/                        # 核心运行时库
│   │   ├── CliApp.cs                    # 入口点 + Builder
│   │   ├── Attributes/
│   │   │   ├── CommandAttribute.cs      # [Command]
│   │   │   ├── OptionAttribute.cs       # [Option]
│   │   │   ├── FilterAttribute.cs       # [Filter<T>]
│   │   │   └── Validation/             # 验证 Attribute
│   │   │       ├── RangeAttribute.cs
│   │   │       ├── RegexAttribute.cs
│   │   │       ├── FilePathAttribute.cs
│   │   │       ├── RequiredAttribute.cs
│   │   │       └── AllowedValuesAttribute.cs
│   │   ├── CommandFilter.cs             # Filter 基类
│   │   ├── CommandContext.cs            # 运行时上下文
│   │   ├── TerminalCommand.cs           # 管道末端执行器
│   │   ├── Filters/
│   │   │   ├── HelpFilter.cs           # 内置 Help Filter
│   │   │   └── VersionFilter.cs        # 内置 Version Filter
│   │   ├── Help/
│   │   │   ├── CommandHelpData.cs      # Help 数据模型
│   │   │   └── IHelpRenderer.cs        # Help 渲染器接口
│   │   └── ParseError.cs               # 解析错误
│   │
│   └── SuperCLI.Generator/              # Source Generator
│       ├── SuperCLIGenerator.cs         # 主 IncrementalGenerator
│       ├── CommandRouterGen.cs          # 路由树 + Run 方法生成（switch-case）
│       ├── XmlDocExtractor.cs          # XML Doc 提取
│       ├── ParameterParserGen.cs       # 参数解析代码生成（for + switch）
│       ├── ValidationGen.cs            # 验证代码生成
│       ├── HelpContentGen.cs           # Help 内容数据生成
│       └── FilterPipelineGen.cs        # Filter 管道嵌套构造生成
│
├── tests/
│   ├── SuperCLI.Tests/                  # 运行时测试
│   └── SuperCLI.Generator.Tests/        # Source Generator 测试
│
└── samples/
    └── SampleApp/                       # 示例 CLI 应用
```

---

## 9. V1 范围与限制

### V1 包含

- [x] 类 + 方法命令声明 (`[Command]`)
- [x] XML Doc 元数据提取（summary, example, 自定义标签）
- [x] 层级路由 + 按级 Help 展示
- [x] Attribute 声明式 Filter (`[Filter<T>]`)
- [x] Help / Version 内置 Filter
- [x] 参数验证 (`[Range]`, `[Regex]`, `[FilePath]`, `[Required]`, `[AllowedValues]`)
- [x] 友好错误信息
- [x] .NET 10 + NativeAOT 兼容

### V1 不包含

- [ ] 全局参数 (`[GlobalOptions]`)
- [ ] `app.UseFilter()` 运行时 Filter 注册 API
- [ ] 替换内置 Filter API
- [ ] 自定义 Help 渲染器接口（IHelpRenderer）
- [ ] Shell 自动补全生成
- [ ] DI 容器集成
- [ ] 配置文件绑定

---

## 10. 与 CAF v5 对比

| 特性 | Super CLI | CAF v5 |
|------|-----------|--------|
| 命令声明 | 类 + 方法 + `[Command]` | lambda / 方法引用 |
| Help 元数据 | XML Doc（可扩展自定义标签） | 硬编码格式 |
| Help/Version 处理 | 内置 Filter，经过管道 | 绕过 Filter 管道 |
| 路由展示 | 层级，按级展示 | 一次全列出 |
| Filter 声明 | `[Filter<T>]` Attribute | `app.UseFilter<T>()` |
| 参数验证 | 多种内置验证 Attribute，友好错误 | 基础类型转换 |
| 目标平台 | .NET 10 + NativeAOT | .NET 8 + NativeAOT |
| Example 支持 | XML Doc `<example>` 标签 | 不支持 |
| 自定义 Help 内容 | 任意 XML Doc 标签 | 不支持 |
