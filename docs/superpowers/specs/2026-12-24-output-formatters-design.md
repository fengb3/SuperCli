# SuperCli 输出管线与具体类型 Formatter

2026-12-24 · [Issue #25](https://github.com/fengb3/SuperCli/issues/25) · 0.3.1 · 基线 `master@b274c6e`（0.3.0）

**已选方案**　源生成器为每个可用的模型和格式组合生成强类型写入方法。运行时根据 `--output` 选择格式，调用点使用具体 Formatter 类型。接受更多生成代码，避免逐属性反射、装箱和接口分发。

**0.3.1 实现范围**　全局格式配置、普通结果自动输出、通用与精确特化 Formatter、显式多态、异步流和宿主插件格式校验。示例见 [OutputDemo](../../../demo/SuperCli.OutputDemo)，破坏性改动见[升级说明](../../release-notes/0.3.1.md)。

## 希望开发者怎样使用

应用统一声明输出格式。普通命令返回业务数据，开发者无需在方法中检查格式或写 stdout。例如以下命令。

```csharp
[assembly: DefaultOutputFormat("text")]
[assembly: EnabledOutputFormats("text", "json", "markdown")]

public sealed record Server(string Name, int Port);

[Command("server")]
public sealed class ServerCommand(IServerService service)
{
    [Command("get")]
    public Task<Server> GetAsync(string id) => service.GetAsync(id);

    [Command("count")]
    public int Count() => service.Count();
}
```

`server get --id 1` 使用应用默认格式，`server get --id 1 --output json` 输出一个 JSON 对象。`server count` 返回的整数是数据。需要非零退出码时，命令设置 `CommandExecuteContext.ExitCode`，或抛出已有的 `CommandExitException` 提前退出。

| 返回类型 | 目标语义 |
| --- | --- |
| `void`、`Task`、`ValueTask` | 等待命令完成，不追加输出 |
| `T`、`Task<T>`、`ValueTask<T>` | 取出结果并输出一次，包括整数、布尔、字符串和集合 |
| `IAsyncEnumerable<T>` | 优先匹配整个流的精确特化，否则由生成代码逐项异步写出 |
| 手动输出 | 保留可选的 `IOutput` 服务，通常与无结果命令搭配，避免重复输出 |

旧的 `int` 和 `Task<int>` 返回值现在都会输出到 stdout。迁移时需要逐个检查应用和插件命令，尤其是返回成功码 0 的方法。入口的 `RunAsync`、`RunOnceAsync` 仍然返回进程退出码。直接调用优化、普通 DI 管线和插件入口必须一致。

## 全局格式与发现

- `[DefaultOutputFormat]` 指定应用默认值。未声明时默认 JSON。未配置应用继续暴露 JSON 和 Markdown。首批内置格式为 `json`、`markdown`、`text`、`jsonl`。未配置白名单时，额外启用应用通用 Formatter 和显式指定的默认格式。单个特化不会自行启用新格式。CSV、XML 可由应用扩展。
- `[EnabledOutputFormats]` 是可选的全局白名单。先只支持应用级配置。根、分组和叶命令使用同一份选项定义，命令不能覆盖或禁用某个格式。
- 源生成器扫描应用项目中实现 Formatter 契约的具体类，读取 `[OutputFormat("markdown", "md")]` 中的名称和别名。内置实现由框架提供，无需应用逐个注册。依赖由当前调用的服务作用域解析。
- 单一格式表驱动默认值、帮助、校验和错误提示。生成阶段诊断空名称、名称或别名冲突、未知格式、默认值未启用，以及已启用格式无法处理某个自动输出结果的情况。
- 每次调用从默认值开始。沿用 `--output` 在命令绑定前解析的规则，保留 `--` 及其后内容的现有语义。复用、重叠调用和取消后重试不得共享输出状态。

## 编译期绑定与运行时选择

```mermaid
flowchart LR
    A[命令返回类型] --> C[源生成器]
    B[格式声明与实现] --> C
    C --> D[每种返回类型的格式 switch]
    E[本次调用的 --output] --> D
    D --> F[特化 Formatter]
    D --> G[展开的强类型属性访问]
    G --> H[具体类型 Formatter]
```

1. 从命令签名解包 `Task<T>` 或 `ValueTask<T>`，保留完整的声明结果类型用于匹配。按类型符号去重，递归分析集合元素、异步流元素和嵌套属性。已移除 `[Output]`。手动输出调用必须能静态推导出类型。
2. 通用 `IOutputFormatter` 提供对象、集合、空值及各基础类型的写入操作。接口用于发现和校验。生成代码使用具体类型参数和编译期字段名。应用可继承 [OutputFormatterBase](../../../src/SuperCli/Output/IOutputFormatter.cs) 复用默认实现。`BeginArray` 接收扁平对象的属性列名，嵌套和多态集合不预设列头。
3. 支持 `IOutputFormatter<T>` 精确特化。优先顺序为应用特化、内置特化、应用通用、内置通用。同级重复报错。特化只改变某个模型的渲染，不能改变命令可见的格式集合。`Server` 与 `List<Server>` 是不同的结果类型。
4. 对于编译期已知的命令结果，直接调用该类型的输出方法。多个命令返回同一种类型时复用方法。一次输出只选择一次格式，整批记录复用同一 Formatter。保留必要的运行时类型分发，暂缓优化类型 switch 的搜索顺序。
5. 在命令调用作用域内完成写入，执行一次业务方法。结果写 stdout，诊断写 stderr。保持 Native AOT 可裁剪，不在运行时枚举属性或动态构造泛型。

以生成的普通对象写入方法为例。这里省略空值和嵌套深度检查，格式选择已经完成。

```csharp
internal static void WriteServer(OutputJsonFormatter w, Server v)
{
    w.BeginObject(null, "Server");
    w.WriteString("name", v.Name);
    w.WriteInt32("port", v.Port);
    w.EndObject();
}
```

JSON 保留已有缩进、属性名、枚举和可空值处理，`JsonElement` 保留原始结构，未初始化值写为 JSON null。内置 JSON 与 JSONL 使用同一个具体类型，`Utf8JsonWriter` 将数据写入可复用的 `ArrayBufferWriter<byte>`。异步流每次刷新只转写待输出的字节。JSONL 重新写出原始 JSON 的各个标记，避免缩进产生额外物理行。

## 显式多态

只从基类或接口上的 `[JsonDerivedType]` 读取派生类型清单，使用 `[JsonPolymorphic]` 配置 JSON 类型标识字段。保留 Formatter 自动发现，**不扫描派生类或接口实现来推断多态关系**。新增实现类不会自动改变已有命令的输出。

```csharp
using System.Text.Json.Serialization;

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(TextDelta), "text_delta")]
[JsonDerivedType(typeof(Completed), "completed")]
public abstract record AgentEvent;

public sealed record TextDelta(string Text) : AgentEvent;
public sealed record Completed(string Result, int Tokens) : AgentEvent;
```

**先匹配 Formatter，再处理多态。** 例如命令声明返回 `AgentEvent`，运行时得到 `TextDelta`。当前格式若有 `IOutputFormatter<AgentEvent>`，直接交给它处理。`IOutputFormatter<TextDelta>` 只匹配声明结果为 `TextDelta` 的命令。通用路径才按下表选择生成的写入方法。

| 声明与运行时值 | 通用写入行为 |
| --- | --- |
| 未声明多态关系 | 只写声明类型可见的输出属性，避免意外公开子类字段 |
| 已登记的派生类型 | 写入继承和派生属性。JSON 和 JSONL 使用声明的字符串或整数标识，默认字段名为 `$type`，上例为 `type` |
| `[JsonDerivedType]` 只声明类型 | 写派生属性，省略类型标识，不从 CLR 类型名推断值 |
| 已声明多态，遇到未登记的派生类型 | 默认报错。非密封分支需检查精确类型，避免未登记的孙类被父类分支捕获 |
| `null` | 按当前格式的空值规则写出，不做类型分发 |

源生成器检查派生关系、重复登记、重复标识和标识字段与 JSON 属性重名等冲突。为每个多态声明生成封闭的类型 `switch`，分支直接调用具体类型的写入方法。根结果、嵌套属性、数组、列表和异步流共用这套规则。异构集合逐项分发，不能根据首项固定后续类型。这里仅约定上述标注的输出语义，不承诺实现 System.Text.Json 的全部选项。

## 异步流

仅保留 `IOutputFormatter` 和 `IOutputFormatter<T>` 两种扩展契约，取消独立的 `IStreamOutputFormatter` 及其泛型版本。一次命令执行只产生一条结果流，并只选择一个消费者。

| 选择路径 | 谁枚举流 | 谁负责输出 |
| --- | --- | --- |
| 命中 `IOutputFormatter<IAsyncEnumerable<AgentEvent>>` | 该格式的特化实现 | 特化实现接管整条流，按业务规则筛选、聚合并写出 |
| 未命中针对整条流的特化 | 源生成的 `await foreach` | 通用 Formatter 负责格式边界和刷新，每项复用普通模型的强类型写入方法 |

特化按完整的声明结果类型匹配。`IOutputFormatter<AgentEvent>` 不会自动接管 `IAsyncEnumerable<AgentEvent>`。Formatter 的写入方法只返回 `void` 或 `ValueTask`。业务结果由应用定义，框架不接收 Formatter 返回的另一个对象做二次序列化。

### 同一条事件流的三种消费方式

假设应用全局启用 `text`、`json`、`jsonl`，默认 `text`。命令始终返回上例中的 `IAsyncEnumerable<AgentEvent>`，方法内不判断格式。

| 调用 | 输出约定 |
| --- | --- |
| `mib run "任务"` | 应用的 Text 特化收到 `TextDelta` 就写出文本并刷新 |
| `mib run "任务" --output json` | 应用的 JSON 特化从 `Completed` 取最终结果和用量，写出一个对象 |
| `mib run "任务" --output jsonl` | 内置 JSONL 逐条写出完整事件，含类型标识，每条换行并刷新 |

下面展示对应的两行 JSONL，便于阅读已将 Unicode 转义还原成中文。

```jsonl
{"type":"text_delta","text":"你好"}
{"type":"completed","result":"你好","tokens":2}
```

通用 JSON 按序写出一个数组，允许分批刷新，空流输出 `[]`。示例中的单对象 JSON 是应用特化的结果。通用 JSONL 不加数组外壳，空流无输出。每条记录必须只有一个物理行，含换行的文本和带缩进的原始 JSON 也须满足这一约束。

### 枚举与生命周期

- 只枚举一次，无需先收集成列表。按顺序等待当前项的写入和必要的刷新完成，再请求下一项，让慢消费者自然限制读取速度。
- 传递本次调用的取消令牌，支持 Ctrl+C。枚举、写入、刷新和异步释放都在命令 DI 作用域内完成。特化接管后，框架不再枚举或追加内容。
- 流中途失败时保留已经写出的内容，诊断写入 stderr，返回非零退出码。已开始的 JSON 数组可能不完整，JSONL 消费者可以继续使用之前收到的完整行。

## 性能依据

[可复现的基准](../../../benchmarks/Output/README.md) 与 [完整结果](../../../benchmarks/Output/RESULTS.md) 比较了 0.3.0 Direct、具体类型 Concrete 和共享 Visitor。Windows x64、.NET 10.0.16 Native AOT、100 个十属性扁平模型、18 轮。

| 指标 | Direct | Concrete | Visitor |
| --- | ---: | ---: | ---: |
| 仅 JSON 的 EXE | 1,494 KiB | 1,500.5 KiB | 1,599 KiB |
| JSON + Markdown 的 EXE | 1,963 KiB | 1,667 KiB | 1,702.5 KiB |
| JSON 单对象中位耗时 | 1,159 ns | 1,060 ns | 1,209 ns |
| Markdown 单对象中位耗时 | 608 ns | 719 ns | 935 ns |

Concrete 的 JSON 配对耗时差异在本轮波动范围内，完整序列化每份结果多分配 24 B。100 个 JSON 模型的字段转发均已内联。Markdown 单对象逐轮配对耗时中位数增加 21%，双格式体积下降也包含 Markdown 字符串拼接实现变化。以上是独立原型数据，不能外推到任意模型或完整 CLI。

## 当前实现的 Native AOT 验证

在 Windows x64 上使用 Release 和 `JsonSerializerIsReflectionEnabledByDefault=false` 发布两个示例。主 Demo 从本分支过渡实现的 4,066.5 KiB 增至 4,109 KiB，增加 42.5 KiB。数值仅计 EXE，包含示例命令和框架的全部变化。对照 `server list`、`server port`、`server services`、`record list`、`record page`，五份 JSON 与迁移前逐字节一致。检查主 Demo 的 Native AOT 目标文件，`PortInfo` 的数值和字符串字段直接调用 `Utf8JsonWriter`，`JsonElement` 保留具体类型的 `WriteRawJson` 调用。

[OutputDemo](../../../demo/SuperCli.OutputDemo) 的 EXE 为 3,467 KiB。运行 `mib run 你好 --pause --output jsonl`，保持 stdin 打开，读到可解析的 `text_delta` 后才写入换行。进程随后写出 `completed` 并正常退出。Text 同样在放行前读到了增量。空流、JSON 特化、通用 JSON 数组和中途异常也在本机原生程序上验证。

发布前用相同的两个主 Demo 可执行文件，在 Windows x64 上交替启动新进程，测量从启动到退出的耗时。每组先预热文件缓存，再各跑 24 次。`server list` 和 `server port` 各跑 JSON 与 Markdown，四组中位数差均小于 0.54 ms，四分位区间均重叠。共享机器上没有观察到一致的变化。这组结果包含进程启动和输出开销，不能据此推算单独的序列化吞吐量。

## 从 0.3.0 迁移

1. 删除 DTO 上的 `[Output]`。把 `Console.WriteLine(formatter.Serialize(value))` 换成 `return value`，更新方法的返回类型。只有需要手动控制时才注入 `IOutput` 并调用 `await output.WriteAsync(value)`。不要再返回同一份结果。
2. 检查命令里的 `return 0` 和其他整数退出码。成功且不输出时改成 `void`、`Task` 或 `ValueTask`，失败时设置 `context.ExitCode` 或抛 `CommandExitException`。`RunOnceAsync` 的直接调用路径仅用于满足条件的同步 `void` 命令。
3. 旧的 `IOutputFormatter.Serialize` 已移除。通用格式实现 `IOutputFormatter` 的公开方法，特化实现 `IOutputFormatter<T>.WriteAsync(T, TextWriter, CancellationToken)`。在具体实现上标注 `[OutputFormat]`，由生成器完成注册和绑定。每次输出从本次命令的 DI 作用域创建一个 Formatter。
4. 宿主按自己的格式表将别名规范化后发送到插件。声明命令的插件必须支持宿主启用的全部规范名，否则宿主构建时报告错误。纯服务插件不受此约束。旧版 v2 清单省略 `outputFormats` 时按 JSON 和 Markdown 处理。新增格式时同步更新宿主、插件和清单。
5. 如果脚本比较 Markdown 全文，注意自动输出结尾少了手工 `WriteLine` 附加的空行。嵌套集合可能增加字段标题，空集合会显示 `_No items._`。扁平表格里的空记录按列显示 `(none)`。

## 验收

- [x] 对比三种 Native AOT 原型，保留可复现基准和原始数据。
- [x] [格式配置](../../../tests/SuperCli.PluginTests/OutputFormatTests.cs)覆盖默认值、别名、非法值、帮助、参数边界及插件兼容性。
- [x] [命令结果](../../../tests/SuperCli.PluginTests/OutputBindingTests.cs)覆盖两种入口、整数数据与退出码、通用 Formatter、特化和手动输出。[生成器测试](../../../tests/SuperCli.PluginTests/ConcreteOutputTests.cs)验证具体类型绑定和嵌套精度。
- [x] [显式多态](../../../tests/SuperCli.PluginTests/OutputPolymorphismTests.cs)与[模型诊断](../../../tests/SuperCli.PluginTests/OutputShapeTests.cs)覆盖基类、接口、未登记类型、异构嵌套集合与标识冲突。
- [x] [子进程流测试](../../../tests/SuperCli.IntegrationTests/OutputStreamTests.cs)验证生产者等待时可读到完整首行，以及空流、多行原始 JSON、异常和整条流特化。
- [x] [生命周期测试](../../../tests/SuperCli.PluginTests/OutputLifetimeTests.cs)覆盖背压、取消、单次枚举、作用域释放和后续调用的格式重置。
- [x] 复测 Native AOT 示例的进程耗时与体积，补充迁移说明，并将两个包的共享版本更新为 0.3.1。
