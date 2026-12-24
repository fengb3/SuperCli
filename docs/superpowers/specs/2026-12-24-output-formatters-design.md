# SuperCli 输出管线与具体类型 Formatter

2026-12-24 · [Issue #25](https://github.com/fengb3/SuperCli/issues/25) · 暂定 0.3.1 · 基线 `master@b274c6e`（0.3.0）

**已选方案**　源生成器为每个可用的模型和格式组合生成强类型写入方法。运行时根据 `--output` 选择格式，调用点使用具体 Formatter 类型。接受更多生成代码，避免逐属性反射、装箱和接口分发。

**本次草案的进度**　已对比三种 Native AOT 实现。第一步把已有 JSON 写入路径切到具体类型 Formatter，保持原有命令、`[Output]`、`IOutputFormatter.Serialize` 和 Markdown 行为。以下目标 API 用于后续实现和评审。多态与异步流另行讨论。

## 希望开发者怎样使用

应用统一声明输出格式。普通命令返回业务数据，开发者无需在方法中检查格式或写 stdout。下面是目标用法。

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
| 手动输出 | 保留可选的 `IOutput` 服务，通常与无结果命令搭配，避免重复输出 |

旧的 `int` 和 `Task<int>` 退出码语义会发生破坏性变化。迁移时需要逐个检查应用和插件命令，尤其是返回成功码 0 的方法。入口的 `RunAsync`、`RunOnceAsync` 仍然返回进程退出码。直接调用优化、普通 DI 管线和插件入口必须一致。

## 全局格式与发现

- `[DefaultOutputFormat]` 指定应用默认值。未声明时默认 JSON。未配置应用继续暴露 JSON 和 Markdown。示例中的 Text 和后续新增内置格式如何默认启用，需兼顾既有帮助和脚本。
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

1. 从命令签名解包任务和集合，按类型符号去重，递归分析普通嵌套模型。目标是取消 `[Output]` 的必需性并移除旧标注。手动输出中无法静态推导的类型需有明确诊断。
2. 通用 Formatter 提供对象、集合、空值及各基础类型的写入操作。接口用于发现和校验。生成代码使用具体类型参数和编译期字段名。具体方法签名、表格列头及取消和资源释放协议随实现核定。
3. 支持 `IOutputFormatter<T>` 精确特化。优先顺序为应用特化、内置特化、应用通用、内置通用。同级重复报错。特化只改变某个模型的渲染，不能改变命令可见的格式集合。`Server` 与 `List<Server>` 是不同的结果类型。
4. 对于编译期已知的命令结果，直接调用该类型的输出方法。多个命令返回同一种类型时复用方法。一次输出只选择一次格式，整批记录复用同一 Formatter。保留必要的运行时类型分发，暂缓优化类型 switch 的搜索顺序。
5. 在命令调用作用域内完成写入，执行一次业务方法。结果写 stdout，诊断写 stderr。保持 Native AOT 可裁剪，不在运行时枚举属性或动态构造泛型。

以生成的普通对象写入方法为例。这里的 `OutputJsonFormatter` 是内部具体类型，格式选择已经完成。

```csharp
internal static void WriteServer(OutputJsonFormatter w, Server v)
{
    w.BeginObject();
    w.WriteString("name", v.Name);
    w.WriteInt32("port", v.Port);
    w.EndObject();
}
```

JSON 保留已有缩进、属性名、枚举和可空值处理，`JsonElement` 保留原始结构，未初始化值写为 JSON null。第一步沿用 `Utf8JsonWriter`、`MemoryStream` 和最终字符串转换，便于独立验证。后续开放自定义通用格式时应将模型访问与具体格式语法分开。

## 性能依据

[可复现的基准](../../../benchmarks/Output/README.md) 与 [完整结果](../../../benchmarks/Output/RESULTS.md) 比较了 0.3.0 Direct、具体类型 Concrete 和共享 Visitor。Windows x64、.NET 10.0.16 Native AOT、100 个十属性扁平模型、18 轮。

| 指标 | Direct | Concrete | Visitor |
| --- | ---: | ---: | ---: |
| 仅 JSON 的 EXE | 1,494 KiB | 1,500.5 KiB | 1,599 KiB |
| JSON + Markdown 的 EXE | 1,963 KiB | 1,667 KiB | 1,702.5 KiB |
| JSON 单对象中位耗时 | 1,159 ns | 1,060 ns | 1,209 ns |
| Markdown 单对象中位耗时 | 608 ns | 719 ns | 935 ns |

Concrete 的 JSON 配对耗时差异在本轮波动范围内，完整序列化每份结果多分配 24 B。100 个 JSON 模型的字段转发均已内联。Markdown 单对象逐轮配对耗时中位数增加 21%，双格式体积下降也包含 Markdown 字符串拼接实现变化。以上是独立原型数据，不能外推到任意模型或完整 CLI。

## 后续工作与验收

- [x] 三种方案对照，检查生成代码、逐字节输出、托管分配和 Native AOT 发布体积。
- [x] 内置 JSON 使用具体 Formatter，保留旧命令兼容性作为过渡。[生成器测试](../../../tests/SuperCli.PluginTests/ConcreteOutputTests.cs)验证类型绑定和嵌套精度，[集成测试](../../../tests/SuperCli.IntegrationTests/OutputTests.cs)覆盖对象、数组和列表、可空值、枚举及原始 JSON。
- [ ] 统一全局格式表、帮助与诊断，测试默认值、别名、非法值、`--` 边界和调用隔离。
- [ ] 自动绑定普通返回值并迁移退出码。覆盖直接执行、过滤器、DI、插件和下游迁移示例。
- [ ] 开放通用 Formatter 和精确特化，迁移 Markdown，确定 Text、CSV 等内置格式的首批范围。对旧的手动序列化接口提供迁移说明。
- [ ] 明确宿主与插件支持集合不一致时的处理。当前插件请求仅接受 JSON 和 Markdown，必须同步考虑清单、帮助和请求校验，避免在执行后才报格式错误。
- [ ] 运行集成测试和 Native AOT 验证，复测正式实现。发布前确认版本号和破坏性更新说明，再统一更新两个包的共享版本。

### 留待单独讨论

- **多态**　基类或接口结果的模型发现、类型标识、未知派生类型、集合内部处理，以及复用 System.Text.Json 标注的范围。
- **异步流**　保留 #25 要求的实时文本、最终 JSON 和 JSONL 首条事件在任务结束前可读的验收目标。流式接口、聚合、刷新、背压、异常和取消语义尚未定稿。

这两项在本轮不引入公开 API，也不预设回退行为。
