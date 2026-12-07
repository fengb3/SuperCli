# SuperCli 运行时插件设计

2026-12-04 · 设计草案，待用户确认 · 基于 `master` 的 `4289a4a`

## 用户体验

宿主发布后，插件作者可以独立增加命令。宿主指定插件目录，用户把适配本机的插件放进去，下一次调用 CLI 就能查看帮助和执行命令。插件可以向宿主已有的命令组增加子命令。Native AOT 宿主和插件在同一进程中工作。

```csharp
var builder = CliApplication.CreateBuilder();
builder.LoadPlugin(Path.Combine(AppContext.BaseDirectory, "plugins"));
return await builder.Build().RunAsync(args);
```

假设 `calc add` 和 `tool greet` 是内置命令，插件提供 `calc average`。以下是根帮助的命令列表节选。

```text
$ mycli --help
Commands:
  calc add       两数相加
  calc average   计算平均值
  tool greet     打印问候语

$ mycli calc --help
Commands:
  add            两数相加
  average        计算平均值

$ mycli calc average --x 2 --y 4
3
```

本设计以宿主指定路径、统一帮助和独立发布为需求。以下提出的包名、目录布局、错误策略和调用协议作为 v1 设计决定，供评审。

## 方案选择

| 方案 | 宿主如何执行 | 适用条件与取舍 |
| --- | --- | --- |
| 托管 DLL | `AssemblyLoadContext` 加载，实现共享 .NET 接口 | 普通 .NET 宿主可以共享 DI。Native AOT 宿主无法动态加载托管程序集。 |
| 插件进程 | 宿主启动可执行文件或 .NET Runner | 可使用普通托管插件。需要分发和启动另一个程序，并约定参数、输出和取消的传递方式。 |
| **原生共享库（本设计）** | `NativeLibrary.Load` 加载，调用 SDK 生成的 C ABI 入口 | 支持 Native AOT 和单进程，普通 .NET 宿主也可使用同一插件。插件按操作系统和架构发布，各自持有 DI 容器。 |

.NET 支持把 C# 类库发布为自包含的 Native AOT 共享库，通过 `UnmanagedCallersOnly` 导出函数。已加载的 Native AOT 库需要随进程退出释放。插件安装和更新以下次启动为生效点。宿主信任自己指定的插件目录，插件代码拥有宿主进程权限。[Native AOT 限制](https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot/#limitations-of-native-aot-deployment) · [原生共享库与导出](https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot/libraries)

## 从当前路由接入

今天 `CommandGenerator` 收集当前编译里的 `[Command]` 类和方法。`CommandDispatchEmitter` 取完整命令路径，在编译期构造前缀树，再生成按 `args[i]` 匹配的 `switch`。命中后设置 `CommandExecuteContext`，调用该叶子的过滤器和参数绑定代码。`CommandHelpEmitter` 单独生成各层帮助常量，根帮助目前列出直接子项。空命令项目会跳过 `CliApplication` 的生成。[命令收集与生成入口](../../../src/SuperCli.SourceGenerator/CommandGenerator.cs) · [分发](../../../src/SuperCli.SourceGenerator/CommandDispatchEmitter.cs) · [帮助](../../../src/SuperCli.SourceGenerator/CommandHelpEmitter.cs)

生成器从同一份命令模型产出**路径、帮助元数据和本地执行入口**。宿主的叶子引用本地生成管线，插件的叶子引用所属插件和完整命令路径。路径段使用现有的大小写匹配规则。SDK 继续复用现有的位置参数、默认值、异步返回、过滤器及输出生成代码。宿主 `RunAsync` 仍负责框架选项和宿主全局选项解析。[宿主执行顺序](../../../src/SuperCli.SourceGenerator/CliApplicationBuilderEmitter.cs) · [本地过滤器管线](../../../src/SuperCli.SourceGenerator/CommandFilterEmitter.cs)

调用过 `LoadPlugin` 的宿主在 `Build()` 冻结合并后的命令树。帮助、未知命令提示和执行都查询这棵树。现有应用未启用插件时，继续使用已有静态分发和帮助输出。宿主模式即使零内置命令也要生成 `CreateBuilder`、`Build` 和 `RunAsync`，以支持纯插件宿主。

## 加载和帮助

- `CliApplicationBuilder.LoadPlugin(string path)` 返回 builder。传目录时发现目录自身及其直接子目录里的 `*.supercli.json`，允许一个插件一个目录。传单个清单时只加载该插件。传已存在的原生库文件时读取同目录同主名的 `.supercli.json`，并验证清单声明的入口就是所传文件。相对路径以调用时的工作目录为基准。
- `LoadPlugin` 先读取这次发现的全部清单，验证结构、协议主版本、目标平台和入口文件存在，再按规范化清单路径登记。原生入口只允许引用清单同目录下的文件名。指定路径不存在或清单无效时抛出带来源路径的配置异常，本次调用整体不登记。空目录有效。重复指定同一清单是幂等操作。
- `Build()` 检查所有已登记的路径，包括内置命令。不同文件声明同一插件 ID、两个叶子占同一路径、同一节点同时是叶子和命令组，均报告冲突位置和双方来源。组节点可以共享。显示按完整路径逐段作 ordinal 排序。共享组的摘要优先取宿主，随后取按插件 ID 排序的首个非空摘要。
- 根 `--help` 和无参数调用列出全部可执行命令的完整路径。组帮助列出其直属子项，叶子帮助列出用法、位置参数、选项、默认值和示例。沿用 `-h`、`-?`、`--help` 与宿主 `--version`。未知路径向 stderr 输出错误，向 stdout 输出最近命令组的合并帮助，退出码为 `1`。上述操作只读取元数据。
- 启用插件时，先识别并剥离实际传入的框架和全局选项，随后匹配帮助、版本或执行目标。进入命令执行前才校验必填全局项。即使宿主声明必填 `--profile`，裸调用、组名、各层显式帮助和根 `--version` 仍返回 `0`。用户显式传入格式错误的全局选项（例如 `--output bogus`）仍是解析错误。未启用插件的既有宿主沿用现有顺序。

### 诊断语言

SuperCli 宿主、源生成器和插件 SDK 生成的错误与警告统一使用英文，包括异常消息、编译与发布诊断，以及运行时写入 stderr 的诊断。即使系统或 CLI 使用中文环境，诊断正文和来源标签也使用英文。命令路径、插件 ID、文件路径和用户输入按原值显示。帮助中的命令说明使用作者提供的文本。

宿主与插件注册了相同的命令时，诊断给出完整命令路径、宿主方法和插件清单位置。

```text
Command path conflict: 'calc add' is registered more than once.
  Host: MyCli.CalcCommand.Add
  Plugin: MathExtras (plugins/MathExtras/MathExtras.supercli.json)
```

两个插件注册了相同的命令时，分别列出它们的 ID 和清单位置。

```text
Command path conflict: 'db backup' is registered more than once.
  Plugin: DbAdmin (plugins/DbAdmin/DbAdmin.supercli.json)
  Plugin: DbTools (plugins/DbTools/DbTools.supercli.json)
```

## 插件 SDK 和发布物

宿主项目继续引用 `SuperCli`。插件项目引用一个面向作者的 `SuperCli.PluginSdk` NuGet 包，使用与宿主相同的 `[Command]`、`[Argument]`、`[CommandFilter]` 和 `[Output]`。该包带入运行时依赖、现有生成器的插件模式和发布目标。构建属性显式选择插件模式，同一项目只运行一份生成器。插件作者用方法和 XML 注释一起声明命令及其帮助。

```csharp
[Command("calc")]
internal partial class MathCommands
{
    /// <summary>计算平均值</summary>
    [Command("average")]
    public void Average(double x, double y) => Console.WriteLine((x + y) / 2);
}
```

SDK 为原生共享库配置 `PublishAot`，按指定运行时标识（RID）发布。以 `dotnet publish -c Release -r win-x64` 为例，部署时将下面两个文件一起复制到宿主指定的目录。目标库有额外原生依赖时，随插件部署这些依赖。发布物按目标平台分别分发。Linux 使用该次发布实际产生的 `.so` 文件名。

```text
plugins/
  MathExtras/
    MathExtras.supercli.json
    MathExtras.dll
```

下面是一份清单的精简示例。`path` 是路径段数组，也作为执行标识。`parameters` 按命令参数的声明顺序排列。完整清单还容纳组摘要、命令示例及每个参数的帮助信息（类型显示名、必填性、默认值和说明）。`id` 默认取程序集名，可通过 SDK 属性显式指定。`catalogId` 是 SDK 按同一份命令元数据生成的指纹，原生入口用它识别误配的清单。

```json
{
  "schemaVersion": 1,
  "abiVersion": 1,
  "id": "MathExtras",
  "rid": "win-x64",
  "library": "MathExtras.dll",
  "catalogId": "<生成的目录指纹>",
  "commands": [{
    "path": ["calc", "average"],
    "summary": "计算平均值",
    "parameters": [
      { "name": "--x", "kind": "option", "type": "double", "required": true },
      { "name": "--y", "kind": "option", "type": "double", "required": true }
    ]
  }]
}
```

Roslyn 生成器通过 `AddSource` 生成本地处理器，并将命令目录作为 `AssemblyMetadataAttribute` 写入中间程序集。SDK 的 MSBuild 发布任务用 `PEReader` 读取这个属性，用本次发布的 RID 和实际原生库文件名补全清单，再将 UTF-8 JSON 写入发布目录。提取清单无需在发布机上执行目标架构的插件，业务代码、帮助和清单只维护一份命令声明。各 RID 的发布仍需要 .NET 支持的原生工具链。

## 宿主与插件的调用协议

v1 只导出 `supercli_execute_v1`。SDK 生成 `[UnmanagedCallersOnly]` 入口，宿主用 `NativeLibrary.GetExport` 取得地址。双方显式使用 C 调用约定 `cdecl`。下面的 C 声明描述二进制边界，插件作者无需手写。

```c
typedef int32_t (*supercli_is_cancelled_v1)(void *invocation);

int32_t supercli_execute_v1(
    const uint8_t *request_utf8, int32_t byte_count,
    supercli_is_cancelled_v1 is_cancelled, void *invocation);
```

1. **选中命令。** 宿主依次解析已传入的 `--output` 和宿主全局选项，用剩余参数匹配合并树。对于执行请求，先校验必填全局项。命中内置叶子就进入已有的本地管线。命中插件叶子才加载原生库并查找版本化入口。同一进程内复用该库句柄。
2. **构造调用。** 宿主发送 UTF-8 JSON，字段为 `catalogId`、`path`、`args`、`outputFormat`。`args` 是剥离宿主选项后仍含完整命令路径的字符串数组，保留顺序、重复参数和空字符串。插件验证指纹及路径前缀，在本地建立 `CommandExecuteContext`，令 `CommandDepth = path.Length`。叶子参数由已有绑定器解析一次。内置 `--output` 的生效值显式传入。宿主自定义全局选项归宿主管理，插件声明自己的命令参数。插件模式对插件内的 `[GlobalOptions]` 给出编译诊断。生成器拒绝插件叶子选项占用框架保留拼写，例如 `--output` 和 `--help`。宿主在 `Build()` 检查插件选项与宿主全局选项的长名和短名冲突。
3. **执行和输出。** 插件在自己的 DI 容器中注册命令、过滤器及认识插件 DTO 的 `IOutputFormatter`，为每次调用创建作用域。插件侧提供一个可选的生成代码扩展点，供作者向插件容器注册业务依赖。命令、过滤器和异步方法沿用已有执行顺序。跨库入口同步等待 `Task` 完成，结果沿用命令退出码。命令按 CLI 习惯写到进程标准输出和标准错误，shell 的管道和重定向继续工作。宿主与插件之间传递值，`IServiceProvider`、托管对象及 `Task` 都留在各自运行时。
4. **取消与资源。** 宿主管理 Ctrl+C。调用期间固定请求缓冲区，持有调用专属的取消状态。插件通过只读回调查询取消状态，将信号转换为本地 `CancellationToken`，供长时间运行和异步等待的命令及时观察。插件返回前须停止并等待所有轮询回调结束。宿主在返回后释放缓冲区和调用状态。插件开销及轮询频率留给实现者测量。进程内原生执行对取消采用协作语义。
5. **错误。** SDK 在导出函数内捕获托管异常。插件参数错误将现有诊断写入 stderr 并返回 `1`。`CommandExitException` 保留其消息和退出码。已请求取消时的 `OperationCanceledException` 映射为 `130`。其他托管异常输出包含插件 ID 和路径的诊断并返回 `1`。加载失败、缺少导出、清单和二进制指纹不匹配，都在运行插件命令时报告来源并返回 `1`。跨 ABI 传递退出码，插件已经打印的错误由宿主直接透传。进程级原生故障仍会影响宿主。

## 验收

| 场景 | 可观察结果 |
| --- | --- |
| 先独立发布 Native AOT 宿主，再发布一个同 RID 的插件并复制进目录 | 原宿主二进制哈希保持一致，新进程可发现并执行 `calc average --x 2 --y 4`，stdout 为 `3`，退出码为 `0`。 |
| 宿主与两个插件共享命令组 | 根帮助列出全部完整路径，组帮助同时显示三个来源的直接子项，叶子帮助显示插件的选项和示例。未知子命令显示合并后的组帮助。 |
| 启用插件的宿主声明了必填全局项 `--profile`，调用时省略 | 裸调用、组帮助、叶子帮助和根 `--version` 返回 `0`。调用具体命令报缺少 `--profile` 并返回 `1`。 |
| 清单正确、入口文件存在，但原生文件故意损坏 | 根、组、叶子帮助均成功，内置命令可用。执行所属插件命令时才报告加载错误。 |
| 纯插件宿主、空目录、同一插件经目录和单文件重复加载三种场景 | 三种情况均可构建。有插件时可以执行，空目录得到空命令列表，同一命令只出现一次。 |
| 冲突、无效清单和版本不兼容 | 精确指出路径和来源。一批含坏清单的 `LoadPlugin` 失败后，builder 可继续使用此前成功登记的插件。 |
| 在 `zh-CN` 环境分别触发宿主与插件、插件与插件的命令路径冲突 | 两类诊断均包含英文 `Command path conflict`、完整命令路径和双方来源。中文安装路径按原值显示。 |
| 插件命令接收位置参数、含空格或空字符串的值、异步调用和定制退出码 | 参数边界与本地调用一致，退出码透传。参数错误返回 `1` 并将诊断写入 stderr。 |
| 插件过滤器、自己的 DTO 与 `--output markdown`，另有可取消的长命令 | 执行插件的过滤器和格式化器。Ctrl+C 触发插件 token，按协议完成协作取消。后续调用使用新上下文。 |
| 既有宿主从未调用 `LoadPlugin` | 当前帮助、分发、全局选项、格式化和错误处理的集成测试继续通过。 |

实现时应至少在一个真实 RID 上用发布物完成上述端到端验证。其他平台的支持以对应 RID 的宿主与插件发布验证为准。首版范围覆盖启动时发现、命令执行和帮助。包仓库、安装命令及常驻进程热替换可另行设计。
