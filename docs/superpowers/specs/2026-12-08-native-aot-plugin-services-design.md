# SuperCli Native AOT 宿主与插件双向服务代理

2026-12-08 · 设计草案，待确认 · SuperCli / SuperCli.PluginSdk 0.2.1 · `master@0dabb7b`

## 开发者使用方式

插件和宿主引用同一份普通 C# 接口。提供方在自己的 DI 容器里管理真实对象，消费方在构造函数中注入接口。宿主可以先发布，之后把实现同一契约的原生插件放入已配置的插件目录，下次启动就能调用新实现。

已确认的选择是注册处声明导入和导出、使用标准 DI 的集合或 keyed 解析、由 DI 管理跨边界服务实例，以及为**每个接口生成专用函数表**。一个方法占一个槽，属性的 getter 和 setter 各占一个槽。业务方法的参数和结果按值传输。以下 API 名称、契约类型范围、版本匹配方式、作用域和日志细节是本稿提议。

下面的注册名为示意。框架从泛型注册调用识别契约。契约项目、业务类和 DTO 都可以独立于 SuperCli。

```csharp
// 共享契约包
public interface ISharedState { int Add(int delta); }
public interface IReportExporter { string Export(string report); }

// 宿主
builder.Services.AddSingleton<ISharedState, SharedState>();
builder.Services.ExportSingleton<ISharedState>(sp => sp.GetRequiredService<ISharedState>());
builder.Services.ImportService<IReportExporter>();
builder.Services.AddLogging(logging => logging.AddConsole());
builder.Services.ExportPluginLogging();
builder.LoadPlugin(pluginDirectory);
await using var app = builder.Build();
return await app.RunAsync(args);
```

```csharp
// 插件 A 的 PluginServices.Configure
services.ImportService<ISharedState>();
services.ImportHostLogging();
services.AddScoped<CsvExporter>();
services.ExportScoped<IReportExporter>(sp => sp.GetRequiredService<CsvExporter>());

// 插件 B 用自己的实现重复相同的导出声明。也可以用同一 API 声明 key: "pdf"。
internal sealed class CsvExporter(ISharedState state, ILogger<CsvExporter> log)
    : IReportExporter
{
    public string Export(string report)
    {
        var count = state.Add(1);
        log.LogInformation("Exported {Report} at {Count}", report, count);
        return $"csv-{count}";
    }
}
```

宿主命令注入 `IEnumerable<IReportExporter>` 即可遍历普通注册。宿主尚无匹配插件时，集合只含本地注册，也可以为空。单项解析沿用标准 DI 规则，缺少必需注册时报告错误。若插件发布了带键导出，宿主可用 `[FromKeyedServices("pdf")] IReportExporter` 或 `GetKeyedServices<IReportExporter>("pdf")`。开发者决定业务 key，插件 ID 用于定位来源和诊断。一个插件可以只导出服务，清单里的命令数组可以为空。

## 0.2.1 的接入点

- `LoadPlugin` 读取磁盘清单，`Build` 冻结快照，帮助和路由使用快照。现有原生执行器首次命中命令才加载库，按路径缓存 `supercli_execute_v1`，取消查询句柄只在一次命令内有效。[注册和快照](../../../src/SuperCli/CliApplicationBuilder.cs) · [原生执行器](../../../src/SuperCli/Plugins/NativePluginExecutor.cs)
- 生成的宿主在启用插件的 `RunAsync` 路径建立异步作用域，插件的 v1 导出使用静态惰性根容器，再为每次命令创建作用域。服务连接需要识别具体宿主应用，多次服务调用也需要复用一个插件作用域。[宿主生成器](../../../src/SuperCli.SourceGenerator/CliApplicationBuilderEmitter.cs) · [插件导出生成器](../../../src/SuperCli.SourceGenerator/PluginExportEmitter.cs) · [插件命令执行](../../../src/SuperCli/Plugins/PluginInvocation.cs)
- 发布任务从托管程序集 PE 元数据读取生成的目录，产出与原生库配对的清单。扩展服务描述可以复用这条路径。[清单发布任务](../../../src/SuperCli.PluginSdk/WritePluginManifest.cs)

## 方案选择

| 方案 | 一次属性写入如何跨界 | 独立维护的协议 |
| --- | --- | --- |
| 共用业务调用入口 | 对实例句柄调用 `Invoke`，传操作编号和编码后的值 | 一个原生调用签名，加各方法的编号和负载格式 |
| **每个接口一张有类型的表，已选** | 调用该表的 `set_Count` 槽，直接传实例句柄和整数 | 一个生命周期协议，加各接口的槽位、原生签名和数据表示 |

两种方案都能支持后来安装的插件、统一错误返回和版本检查。选定方案允许标量直接作为原生参数，宿主和插件各自生成可检查的有类型调用代码。SDK 因此承担了独立编译时验证表布局的责任。性能收益以实际发布物测量为准。

## 注册如何变成能调用的服务

1. 生成器识别编译期可确定的闭合 `ImportService<T>` 和 `ExportSingleton/Scoped/Transient<T>` 注册。在插件模式生成相应清单项，在宿主模式生成本地契约目录。跨界 key 首版支持普通无键注册及按 ordinal 比较的非空常量字符串。相同提供方对同一契约和 key 发布多项时，用显式且唯一的常量 `name` 区分。框架用“提供方、导出项 ID”定位真实对象。
2. 提供方的 resolver 接收当前根或作用域的 `IServiceProvider`，返回本地 DI 已管理的实例。它允许对一个契约分别导出具体类或既有 keyed 注册。导出声明自身只公布解析方式和生命周期。对象只有原本的 DI 所有者负责释放，resolver 不自行 new 可释放服务。声明的生命周期应与目标注册一致。
3. 注册声明随产物发布。无条件执行的注册位置是首版支持的写法，允许普通辅助方法内显式调用。开放泛型、运行时 key 或动态枚举类型无法生成稳定的清单，应在可定位的调用处给编译诊断。运行时核对实际安装的声明与发布目录，对条件分支等产生的缺项给出来源和契约信息。
4. 宿主 `Build` 根据清单为已导入契约添加代理描述符，插件在建立连接时根据宿主声明构建自己的 DI。每项导出对应消费端的一个描述符，保留普通或 keyed 身份和生命周期。普通 `IEnumerable<T>` 只列普通注册，同键多实现可用 `GetKeyedServices<T>(key)`。沿用 .NET DI 单项解析取最后注册的语义。本地注册在前，外部代理按提供方 ID、导出项名 ordinal 排序后追加，避免文件系统枚举顺序影响结果。服务导出只面向对端显式导入的契约。[.NET 服务注册](https://learn.microsoft.com/en-us/dotnet/core/extensions/dependency-injection/service-registration)
5. DI 解析可以只构造轻量代理，首次调用才连接、校验并绑定真实服务。枚举代理、看帮助、调用不依赖插件的命令均可在原生库尚未加载时完成。绑定按导出项 ID 调 resolver 一次，并发首次调用共享结果。即使多个实现使用同一个业务 key，调用也会落到当前代理选中的实现。

## 原生入口与有类型的函数表

原命令入口和请求 JSON 继续按 v1 工作。带服务能力的插件在命令清单增加可选的服务段，并额外导出一个固定的 Cdecl 引导入口（暂名 `supercli_connect_v1`）。此入口交换协议版本、结构长度、二进制目录指纹及双方的管理回调，建立本应用的连接。管理表负责作用域、绑定、句柄释放、增强命令执行和取消协调。**业务方法直接调用绑定所得的专用表槽位**。宿主发布给插件的函数地址通过管理表传入，宿主可执行文件无需对外公开每个业务方法的符号。

例如共享接口含 `int Count { get; set; }`，消费者生成本地 C# 代理，提供者生成两个静态非泛型原生回调。以下表示同步槽的逻辑签名，SDK 另行统一传递每次调用的错误及上下文。

| 槽 | 原生入参 | 原生出参 | 提供方调用 |
| --- | --- | --- | --- |
| `get_Count` | 实例句柄、调用上下文 | `int32` 结果、状态码 | `instance.Count` |
| `set_Count` | 实例句柄、调用上下文、`int32 value` | 状态码 | `instance.Count = value` |

每方从相同契约独立生成同一表布局。多个插件可分别提供符合该布局的函数地址。绑定结果包含表地址、字节长度、指纹和实例句柄。表描述可在同一模块内复用，实例句柄属于一次绑定，由发行方验证和回收。库代码地址按进程寿命持有，应用连接和实例句柄有独立的销毁时机。[.NET 原生共享库](https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot/libraries)

**契约身份与版本。** 默认身份取契约程序集简单名、公钥标记（如有）和接口元数据全名。首版在绑定时要求相同的协议主版本、契约身份及完整 SHA-256 签名指纹。规范化描述包含继承后的成员、方法名、访问器种类、参数及返回类型、同步或异步形态和 DTO 数据表示，按稳定的 ordinal 规则编号。程序集构建版本、源码声明顺序及参数变量名不参与。先验证协商头、表长、指纹和必需槽非空，再读取或调用业务函数指针。改动方法集合、原生签名或 DTO 形状产生新的指纹。有意并存的接口使用不同契约名（如 `IReportExporterV2`），可以同时导出两个版本。实现类或插件私有日志类别的变化不影响契约指纹。

**参数和结果。** 首版支持公开非泛型接口上的实例方法、普通属性及继承成员。同步标量使用固定宽度 ABI 表示，`bool` 使用规定的单字节值，枚举按声明的底层整数表示。字符串使用有长度和 null 标记的 UTF-8，区别 null、空字符串及内含零字节。可空标量带有值标记。复杂数据首版支持一维数组和由这些值组成的公开、封闭、非递归数据类或记录。成员使用公开读写或 init 属性，并具有可明确选择的构造方式。生成器按契约形状直接生成静态 UTF-8 JSON 读写代码，字段名固定为属性名，数值采用约定的文化无关表示。嵌套形状计入指纹。实现计划需列明标量白名单和 DTO 构造规则，并为不支持的签名在构建时指出完整成员。开放泛型、泛型业务方法、委托、事件、流、任意多态对象和返回远端对象句柄均超出首版契约。

**内存和错误。** 同步输入借用至原生调用返回，异步启动槽返回前复制仍需保留的输入。固定宽度结果写入调用方提供的空间。变长结果和错误通过接收方回调一次性交付，回调返回前复制。长度与指针成对校验，一次业务调用只执行一次。异常由生成的回调捕获，转换为带插件 ID、契约、成员和原因的本地错误。业务异常映射为 `PluginServiceException`，协作取消映射为调用方的 `OperationCanceledException`。CLI 顶层映射为可读的英文诊断，维持既有命令退出码和 Ctrl+C 行为。

**异步方法。** 提议支持 `Task`、`Task<T>`、`ValueTask` 和 `ValueTask<T>`，以及末尾可选的一个 `CancellationToken`。每个异步成员占一个有类型的启动槽。调用端注册本次操作和完成回调，提供端接单后可立即返回，由调用端本地的 awaitable 接收最终结果。启动被拒时同步返回错误。接单后恰好完成一次，允许在启动槽返回前完成。取消只表达请求，最终状态由提供端交付。两侧保留本次调用状态直到在途启动、取消和完成回调均已退出。SDK 在进入业务代码、完成回调和等待排空时释放内部锁，允许宿主 → 插件 → 宿主的嵌套调用。

## DI 生命周期与兼容性

- 每个 `CliApplication` 有自己的宿主根容器。对每个实际使用的服务插件按需建立一条连接以及独立的插件根容器。相同原生库可以被两个应用分别连接。Singleton 的句柄绑定对应应用根，两个插件访问同一宿主 singleton 会落在同一实例上。插件 singleton 也可注入宿主 singleton 或日志。
- 每次宿主命令使用一个逻辑作用域，各参与插件首次用到 scoped 服务或执行增强命令时建立对应插件作用域。提供方解析使用本次作用域，同一插件收到再入调用时复用它。Scoped 代理随作用域释放。Transient 每次 DI 解析得到新的代理，首次绑定一个真实实例，后续方法复用该实例。按正常 DI 规则处理 singleton 捕获 scoped 依赖，开启 scope validation 的项目应得到相应诊断。绑定所有者和调用所有者分别记录。命令执行或嵌套回调中调用 singleton 时，调用沿当前逻辑调用链计入排空，真实对象仍属于应用根。命令外从两个显式作用域解析同一 singleton 会得到同一代理。没有活动调用链时，通过它发起的调用由应用根跟踪。关闭其中一个显式作用域不等待根拥有的调用，应用关闭时等待。Scoped 代理则从绑定它的作用域发起顶层调用。
- 提议允许命令外的宿主代码用 `await using var scope = app.CreateAsyncScope()` 创建相同的配对作用域，经 `scope.ServiceProvider` 使用标准 DI API。由 SDK 管理跨界作用域配对，业务方法不返回需要调用方手动释放的远端会话。
- 关闭作用域时停止接收新的顶层工作，等待已接收的调用链完成，包括它们的反向调用，再释放绑定和 DI 作用域。释放顺序为插件侧在先、宿主侧在后。容器拥有的同步与异步可释放对象各释放一次。应用释放等待活动命令与在途工作完成，关闭插件连接及根容器，最后释放宿主根。重复释放安全，使用已释放的代理在本地报错。Singleton 代理在其应用关闭后失效。部分建立失败时回收已取得的句柄，其他独立作用域仍可重试。
- 新宿主对 0.2.1 命令插件走原有 `supercli_execute_v1`。服务插件通过新连接调用增强命令并复用配对作用域。新 SDK 生成的纯命令插件维持 v1。首版把兼容粒度定在插件级。一个插件只要声明导入、导出服务或使用日志桥，它的所有命令都通过新连接执行。在 0.2.1 宿主里选中该插件的任意命令，v1 入口返回“需要支持服务的宿主”的明确诊断，即使其中某条命令自身没有服务依赖。发现与更新沿用启动时目录快照。缺少依赖、版本冲突、必需导出不存在以及清单与二进制不配套，在实际解析或绑定相关服务时报告。坏服务库不会妨碍显示帮助。

## 结构化日志

日志是 SDK 自带的服务契约适配器。插件使用标准本地 `ILogger<T>` 类别生成规则，SDK 通过插件本地的 `ILoggerFactory` 转发。每个实际使用的类别在此插件与宿主的连接上首次绑定一次，宿主调用自己的 `ILoggerFactory.CreateLogger(category)`。后续事件直接调用日志契约上的 `IsEnabled`、`Log` 等有类型槽。宿主的 provider 和过滤配置继续生效。业务接口也使用同一套注册、绑定和生命周期机制。[.NET Logger<T> 类别实现](https://source.dot.net/Microsoft.Extensions.Logging.Abstractions/LoggerT.cs.html)

泛型 `TState`、formatter 和异常实例留在插件内。适配器传级别、事件 ID 及名称、本地格式化消息、原始模板、按序命名字段和必要的异常快照（类型、消息、堆栈）。常用标量保留其类型，其他插件私有值在本地转换为文本。宿主收到的 state 对日志 provider 暴露结构化键值及 `{OriginalFormat}`。插件本地维护 `BeginScope` 的异步上下文，每条事件携带当前 scope 快照，宿主仅在投递这条事件期间重建并释放 scope。连接关闭时释放类别绑定。显式请求日志但宿主未开放它时，首次解析应给出缺少日志服务的诊断。

## 发布产物验收

| 场景 | 通过条件 |
| --- | --- |
| 独立发布、后装插件 | 两个候选 NuGet 包各打一次，记录 SHA-256，从隔离本地源还原。先发布只引用共享契约的宿主，再分别发布同 RID 的插件 A、B，只复制插件发布物。安装前后宿主二进制哈希相同。 |
| 双向调用与多实现 | 一次宿主进程中，`IEnumerable<IReportExporter>` 得到 A、B。两者反向调用同一宿主 singleton，观察到连续计数 1、2，宿主直接读回 2。用不同 key 和同 key 双实现验证 keyed 单项、集合及路由。在只安装宿主的情况下验证空集合、本地回退及缺失必需项。至少一个插件只提供服务，另一个插件命令直接注入宿主服务。 |
| 第三方插件日志 | 宿主发布之后单独构建带私有类别的新插件。测试 provider 实际收到类别、模板、整数类型的字段、事件、级别和 scope，过滤有效。同类别记录两次只绑定一次。 |
| 作用域、并发与释放 | 同一作用域复用 scoped，下一作用域换实例。同一 transient 代理多次调用保持状态，两次解析各有实例。singleton 跨作用域复用。逐项观察正常、异常、取消、并发首次绑定、异步完成和应用关闭后的释放计数与过期代理行为。两个应用共用同一个原生文件时状态隔离。命令外的 singleton 异步调用由根跟踪，关闭无关显式作用域时可继续执行。 |
| ABI 和旧插件回归 | 分别编译两份同名但签名有差异的契约，校验在调用槽位前报错。检查属性 get/set、重载、字符串和 DTO 双向往返。真实 0.2.1 命令插件的帮助、执行、退出码、Ctrl+C 继续通过。旧宿主选中混合插件里不依赖服务的命令时，同样给出插件级兼容诊断。用坏库验证帮助、版本查询、无关命令仍走快速路径。 |
| 严格 Native AOT | 至少 `win-x64` 使用 .NET 10 Release 分别发布宿主和每个原生插件，运行发布目录中的程序。开启 AOT/裁剪分析，ILLink 与 ILC 警告视为错误，关闭 JSON 反射回退。校验链接和原生编译日志没有 AOT/裁剪警告。再运行托管宿主消费相同插件。记录 RID、命令、包及宿主哈希和观察结果。 |

实现者可决定内部类名、生成文件拆分、缓存和同步结构。实现计划需要固定 ABI 字节布局、诊断编号、资源回收的竞态测试和验收命令。验收入口可沿用[现有发布验证脚本](../../../tests/PluginFixtures/Verify-PublishedPlugins.ps1)与[独立包测试](../../../tests/SuperCli.PluginTests/PluginPackageTests.cs)。
