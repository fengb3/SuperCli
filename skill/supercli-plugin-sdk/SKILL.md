---
name: supercli-plugin-sdk
description: Use when developing or publishing a SuperCli command or typed service plugin with SuperCli.PluginSdk, adding commands to a published host, or diagnosing a plugin that appears in help but fails to execute.
---

# SuperCli 插件开发

这份指南适用于 v2 插件协议（schemaVersion 和 abiVersion 均为 2）。先确认插件项目能从配置的 NuGet 源还原所选版本的 `SuperCli.PluginSdk`，并向宿主维护者取得 `builder.LoadPlugin(path)` 实际登记的路径和宿主进程 RID，例如 `win-x64`。普通 .NET 和 Native AOT 宿主使用相同的原生插件发布物。

## 写一个独立命令

创建 `net10.0` 类库 `MathExtras`，直接引用可还原版本的 `SuperCli.PluginSdk`。SDK 带入 SuperCli、生成器及发布目标。插件类库由宿主调用，作者只需声明命令和帮助。

在项目文件中显式声明 `PublishAot`，让 NuGet 在首次还原时选择原生编译器。将下例的 `SDK_VERSION` 替换为所用源中的实际版本。

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <PublishAot>true</PublishAot>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="SuperCli.PluginSdk" Version="SDK_VERSION" />
  </ItemGroup>
</Project>
```

```csharp
using SuperCli.Attributes;

[Command("calc")]
internal partial class MathCommands
{
    /// <summary>计算两个数的平均值</summary>
    /// <param name="x">第一个数</param>
    /// <param name="y">第二个数</param>
    /// <example>calc average --x 2 --y 4</example>
    [Command("average")]
    public double Average(double x, double y) => (x + y) / 2;
}
```

已有的 `calc` 分组可以复用，`calc average` 完整路径须空闲。参数沿用 SuperCli 的方法参数和 `[Argument]`。自定义 `[GlobalOptions]` 由宿主声明，插件叶子的选项须避开 `--output`、帮助标志及宿主全局选项。业务依赖和过滤器使用插件自己的 DI 容器。

### 命令结果与格式兼容

- 命令直接返回数据。插件根据宿主选定的格式写入 stdout，模型无需标注。`int`、`Task<int>` 和 `ValueTask<int>` 的结果均为数据。迁移旧命令时，用 `CommandExecuteContext.ExitCode` 设置退出码，或抛出 `CommandExitException` 提前结束。
- 宿主解析 `--output`，将别名转为规范名后发给插件。插件在自身项目中用 `[OutputFormat]` 声明自定义实现，依赖由插件 DI 作用域解析。宿主的 Formatter 实例不会传入插件。
- 带命令的插件必须支持宿主启用的全部格式。宿主在构建应用时检查清单，纯服务插件不受此限制。v2 清单缺少 `outputFormats` 字段时按 `json` 和 `markdown` 处理。遇到不兼容时，用程序集级 `[EnabledOutputFormats]` 将宿主限制在公共格式范围内，或补全插件格式后重新发布。两端的默认值可以不同。

## 发布并用原宿主验证

以下是 Windows PowerShell 示例。先把 `$hostExe` 设为已发布宿主的完整路径，`$pluginRoot` 设为宿主登记的扫描目录。从插件项目的上一级目录运行。示例宿主没有必填全局项。

```powershell
$hostFiles = @($hostExe)
$managedEntry = [IO.Path]::ChangeExtension($hostExe, '.dll')
if (Test-Path -LiteralPath $managedEntry -PathType Leaf) { $hostFiles += $managedEntry }
$before = (Get-FileHash -LiteralPath $hostFiles -Algorithm SHA256).Hash -join ','
& $hostExe --help
dotnet publish ./MathExtras/MathExtras.csproj -c Release -r win-x64 -o ./out/math
if ($LASTEXITCODE -ne 0) { throw 'Plugin publish failed.' }

$manifest = Get-Item -LiteralPath ./out/math/MathExtras.supercli.json
$catalog = Get-Content -Raw -LiteralPath $manifest.FullName | ConvertFrom-Json
$destination = Join-Path $pluginRoot 'MathExtras'
New-Item -ItemType Directory -Force -Path $destination | Out-Null
Copy-Item -LiteralPath $manifest.FullName -Destination $destination
Copy-Item -LiteralPath (Join-Path $manifest.DirectoryName $catalog.library) -Destination $destination

& $hostExe calc --help
& $hostExe calc average --help
& $hostExe calc average --x 2 --y 4
$exitCode = $LASTEXITCODE
$after = (Get-FileHash -LiteralPath $hostFiles -Algorithm SHA256).Hash -join ','
$sameHost = $before -eq $after
```

首次安装后，组帮助应新增 `average`，叶子帮助应含 `--x`、`--y` 和示例。实际执行应输出 `3`，`$exitCode` 为 `0`，`$sameHost` 为 `True`。普通 .NET 宿主由 apphost 启动时，同时校验 apphost 和托管入口 DLL（示例按同主名查找）。若宿主以 `dotnet Host.dll` 启动，用该启动方式调用，并校验 `Host.dll` 的哈希。

部署同一次发布生成的 `*.supercli.json` 和其中 `library` 指定的原生库。Windows 示例是 `MathExtras.dll`，Linux 使用发布目录里实际生成的 `.so` 文件名。插件依赖的其他原生文件也要随包部署。宿主扫描目录自身及其直接子目录，下次启动时发现新增命令。

## 按故障发生的阶段排查

| 现象 | 核对内容 |
| --- | --- |
| 根或分组帮助里没有新命令 | 复核实际扫描路径、清单放置层级、清单 RID 和入口文件是否存在。含无效清单的一次扫描会整体失败，先看宿主报告的来源路径。 |
| 启动时出现 `Command path conflict` | 按英文 `Host:` 或 `Plugin:` 标签找到占用路径的双方。保留共享组，调整重复叶子或占用分组名的叶子。 |
| 帮助正常，执行失败 | 帮助只读清单。先读 stderr，补齐宿主必填项（如 `--profile`）或修正叶子参数。加载错误查实际库的架构与原生依赖，导出错误查 `supercli_connect_v2`，指纹错误查 `catalogId`。错配时从同一次发布重新复制清单和库。 |

## Exporting services and upgrading a deployment

Define public interfaces and DTOs in an ordinary shared contract assembly.
Reference it from the host and each plugin project. The host can export
`IJob` as a scoped service and import `IReport`. A service-only plugin can
consume that host object and export two named, keyed implementations.

```csharp
using Microsoft.Extensions.DependencyInjection;
using Reports;
namespace SuperCli;

internal static partial class PluginServices
{
    static partial void Configure(IServiceCollection services)
    {
        services.ImportService<IJob>();
        services.AddScoped<Report>();
        services.ExportScoped<IReport>(p => p.GetRequiredService<Report>());
        services.ExportSingleton<ITarget>(_ => new Target("text"), key: "format", name: "text");
        services.ExportSingleton<ITarget>(_ => new Target("html"), key: "format", name: "html");
    }
}

internal record Target(string Name) : ITarget;
internal sealed class Report(IJob job) : IReport
{
    public string Write(string work) => $"{work}: {job.Increment()}";
    public Task<string> FinishAsync(string work) => Task.FromResult(Write(work));
}
```

The generated service-only manifest contains `commands: []`. A mixed plugin
can add a normal command whose constructor accepts `IJob`. A worker can call
`Build()`, create an async scope per queue item and resolve
`GetServices<IReport>()` or `GetKeyedServices<ITarget>("format")` directly.
Await operations before disposing the scope and dispose the application on shutdown.

To upgrade a v1 installation, pin the host's `SuperCli` and every plugin's
`SuperCli.PluginSdk` to the same available v2-capable package version. Publish the
host first and republish every plugin separately for the host's process RID,
including plugins containing only commands. Stop the host, replace each manifest
and the library it names from one publish output, include native dependencies,
then restart. When a contract's DTO shape changes, rebuild both sides against
the same contract. A mismatched contract fingerprint fails on first binding.
