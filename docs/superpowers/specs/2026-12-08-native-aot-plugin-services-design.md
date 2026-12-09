# SuperCli Native AOT 宿主与插件双向服务代理

2026-12-08 · 设计草案，待确认 · 基于 SuperCli / SuperCli.PluginSdk 0.2.1，`master@0dabb7b`

## 宿主和插件怎么用

宿主与插件引用同一个 C# 接口，各自用自己的 DI 容器管理实现。以 `IReportExporter` 为例，宿主只引用定义这个接口的契约包。宿主发布后，再把实现 `IReportExporter` 的插件放进插件目录，下次启动就能调用它。反过来，插件也可以在构造函数中注入宿主提供的 `ISharedState`。两个插件拿到各自的代理，调用的是同一个宿主实例。 宿主命令、常驻服务和其他普通 C# 代码都可以作为调用方。

双方已确定在注册服务时声明导入和导出，使用 `IEnumerable<T>` 或 Keyed DI 选择实现，由 DI 管理实例的生命周期，并为**每个共享接口生成一张专用函数表**。每个方法占一个槽位，属性的 `get` 和 `set` 各占一个。业务方法按值传递参数和结果。

**本次允许破坏性更新。** 新宿主和所有插件统一使用新版插件 ABI，包括只提供命令的插件。下游升级 `SuperCli` 和 `SuperCli.PluginSdk` 后重新发布宿主与插件。文中的新 API 名称、入口名及版本号是设计提议。

**宿主。** `AddSingleton` 把真实对象注册在宿主容器里。拟议的 `ExportSingleton` 声明插件可以使用哪个服务，`ImportService` 声明宿主要使用插件提供的哪个接口。这样，契约项目、业务类和 DTO 都可以独立于 SuperCli，共享接口上也不需要添加特性（attribute）。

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

**插件。** 在已有的 `PluginServices.Configure` 中注册自己的实现。`ExportScoped` 告诉 SDK 到哪个容器取 `CsvExporter`，以及这个实例可以使用多久。SDK 负责生成代理，业务类只声明构造函数依赖。

```csharp
// 插件 A 的 PluginServices.Configure
services.ImportService<ISharedState>();
services.ImportHostLogging();
services.AddScoped<CsvExporter>();
services.ExportScoped<IReportExporter>(sp => sp.GetRequiredService<CsvExporter>());

// 插件 A 的实现。state 来自宿主，log 的类别由 CsvExporter 决定。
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

第二个插件可以用同一 API 导出自己的实现。宿主命令注入 `IEnumerable<IReportExporter>` 就能遍历所有不带键的注册。尚未安装插件时，这个集合只含本地注册，也可以为空。若命令需要单个实现，`GetRequiredService<IReportExporter>()` 沿用 .NET DI 的规则，缺少注册时会报错。

开发者也可以约定服务键。例如，插件以 `key: "pdf"` 导出实现，宿主用 `[FromKeyedServices("pdf")]` 注入，或用 `GetKeyedServices<IReportExporter>("pdf")` 取得同键的全部实现。插件 ID 用于识别来源和报错，服务键由开发者决定。只提供服务的插件可以在清单里保留空的 `commands` 数组。

## 常驻宿主如何调用插件

宿主可以没有任何 `[Command]`。`builder.LoadPlugin(...)` 登记插件后，`Build()` 就让已导入的接口可供 DI 解析。服务连接由首次接口调用触发，不依赖 `CliApplication.RunAsync(args)`、命令路由或 `CommandExecuteContext`。插件回调宿主服务、写结构化日志也使用这条连接。命令外的业务异常和取消结果直接返回给调用方。

例如，宿主有一个持续读取报表队列的服务。下面的 `builder` 已按上例注册共享状态、日志和 `IReportExporter`，`reports` 是宿主的 `ChannelReader<string>`。宿主只构建一次应用，把 `app` 交给工作循环。若使用 `BackgroundService`，可在 `ExecuteAsync(stoppingToken)` 中调用同一个 `ProcessReportsAsync`。

```csharp
builder.Services.AddScoped<ReportJob>();
await using var app = builder.Build();
await ProcessReportsAsync(app, reports, stoppingToken);

static async Task ProcessReportsAsync(
    CliApplication app,
    ChannelReader<string> reports,
    CancellationToken stoppingToken)
{
    await foreach (var report in reports.ReadAllAsync(stoppingToken))
    {
        stoppingToken.ThrowIfCancellationRequested();
        await using var scope = app.CreateAsyncScope();
        var job = scope.ServiceProvider.GetRequiredService<ReportJob>();
        job.Export(report);
    }
}

internal sealed class ReportJob(IEnumerable<IReportExporter> exporters)
{
    public void Export(string report)
    {
        foreach (var exporter in exporters)
            exporter.Export(report);
    }
}
```

`app.CreateAsyncScope()` 是拟议的宿主 API。每份报表有自己的 DI 作用域。`ReportJob` 可以直接注入 `IEnumerable<IReportExporter>`，也可以用 Keyed DI 选择某个实现。只有实际调用某个代理时才加载对应的插件。处理下一份报表时复用已建立的连接和宿主单例，`Scoped` 服务则取得新实例。多个任务并发处理时各自创建作用域。

宿主管理工作循环及停止信号。收到停止请求后停止接收新任务，等待已开始的处理结束，依次释放任务作用域和应用。若业务接口接受 `CancellationToken`，宿主可以把 `stoppingToken` 传给它。示例中的同步 `Export` 会执行到返回。

## 0.2.1 的源码基线

- **发现插件。** `LoadPlugin` 读取 `*.supercli.json` 清单。宿主执行 `Build()` 时通过 `PluginRegistry.Snapshot()` 固定本次应用看到的插件，帮助和命令路由都使用这份快照。第一次执行对应的插件命令时，`NativePluginExecutor` 才调用 `NativeLibrary.Load`，取得并按库路径缓存 `supercli_execute_v1` 的地址。现有的取消回调 `IsCancelled` 使用一次调用专属的 `GCHandle`，命令返回即释放。[宿主构建入口](../../../src/SuperCli/CliApplicationBuilder.cs) · [NativePluginExecutor](../../../src/SuperCli/Plugins/NativePluginExecutor.cs)
- **创建作用域。** 启用插件后，生成的宿主在 `RunAsync` 中调用 `CreateAsyncScope()`。现有插件导出代码通过 `PluginExports.Provider`（`Lazy<IServiceProvider>`）延迟创建根容器，`PluginInvocation` 为每次命令另建作用域。新增的服务连接要能区分使用同一插件的两个宿主应用，也要让同一条命令的多次服务调用复用插件作用域。[宿主生成器](../../../src/SuperCli.SourceGenerator/CliApplicationBuilderEmitter.cs) · [插件导出生成器](../../../src/SuperCli.SourceGenerator/PluginExportEmitter.cs) · [PluginInvocation](../../../src/SuperCli/Plugins/PluginInvocation.cs)
- **发布清单。** `WritePluginManifest` 从托管程序集的 PE 元数据中读取 `SuperCli.PluginCatalog.v1`，写出与原生库配对的清单。清单中的 `catalogId` 是现有命令目录的指纹，执行插件命令时与 `PluginCatalog.CatalogId` 核对。后文为服务接口设计的签名指纹有单独的用途。服务声明可以沿用这条发布路径。[WritePluginManifest](../../../src/SuperCli.PluginSdk/WritePluginManifest.cs)

## 为什么选择每个接口一张函数表

| 方案 | 执行 `state.Count = 42` 时发生什么 | SDK 需要维护什么 |
| --- | --- | --- |
| 共用调用入口 | 代理调用 `Invoke`，传入实例句柄、写属性的操作编号和编码后的 `42` | 一个原生调用签名，以及各方法的编号和参数格式 |
| **每个接口一张专用函数表（已选）** | 代理通过 `set_Count` 对应的函数指针直接传入实例句柄和整数 `42` | 一套生命周期协议，以及各接口的槽位、原生签名和数据表示 |

两种方案都能支持独立安装的插件，也都能统一处理错误和版本检查。选定方案让整数等标量可以直接作为原生参数传递。相应地，SDK 必须确认独立编译的两端对每个槽位都有相同理解。实际性能以发布产物的测量结果为准。

## 注册和绑定

1. SuperCli 的源生成器（Source Generator）识别 `ImportService<T>`、`ExportSingleton<T>`、`ExportScoped<T>` 和 `ExportTransient<T>` 中具体的 `T`。编译插件时生成清单项，编译宿主时生成本地契约目录。首版支持不带键的注册，也支持用非空字符串常量作键，比较规则为 `StringComparer.Ordinal`。同一提供方为同一接口和同一键导出多项时，用唯一的常量 `name` 区分。SDK 用提供方 ID 和导出项 ID 定位实例。 即使项目没有 `[Command]`，生成器也要处理这些注册。宿主仍要生成导入接口的代理和契约目录，纯服务插件仍要生成清单和原生入口。
2. 导出时传入的委托（例如 `sp => sp.GetRequiredService<CsvExporter>()`）从根容器或当前作用域的 `IServiceProvider` 取得真实对象。开发者也可以在这里选择已有的 Keyed DI 注册。对象仍由原容器释放。导出委托只取已有服务，不自行 `new` 需要释放的对象。导出声明的生命周期应当与目标注册一致。
3. 首版支持无条件执行的注册，也允许将这些调用写在普通辅助方法里。对开放泛型、运行时才确定的键、动态枚举得出的类型，生成器在能够定位的调用处给出编译诊断。运行时还要核对实际注册和发布的契约目录。如果条件分支跳过了清单中声明的某一项，诊断应指出提供方和契约。
4. 宿主在 `Build()` 时按清单为导入的契约添加代理。每项导出在消费方的 `IServiceCollection` 中对应一个 `ServiceDescriptor`，保留原来的键和 `ServiceLifetime`。插件建立服务连接时，根据宿主的声明构建自己的容器。只有消费方显式导入的契约才对它开放。本地注册在前，外部代理按提供方 ID、导出项名使用 `StringComparer.Ordinal` 排序后追加。这样 `GetRequiredService<T>()` 仍然取得最后一项，`IEnumerable<T>` 的顺序也不会受文件系统枚举顺序影响。[.NET DI 服务注册](https://learn.microsoft.com/en-us/dotnet/core/extensions/dependency-injection/service-registration)
5. 从容器取得代理时可以先不加载原生库。第一次调用接口方法才建立连接、校验契约、绑定实例。每个绑定只执行一次导出委托，并发的首次调用复用同一结果。多个实现即使使用相同的服务键，每个代理也会按自己的导出项 ID 找到正确实例。因此枚举代理、查看帮助或执行无关命令都能保留原来的快速启动路径。

## 原生入口与函数表

新版 SDK 为所有插件生成同一个 Cdecl 入口，拟名 `supercli_connect_v2`，取代 0.2.1 的 `supercli_execute_v1`。纯命令插件、纯服务插件和两者兼有的插件都走这个入口。清单拟使用 `schemaVersion: 2` 和 `abiVersion: 2`，发布任务从 `SuperCli.PluginCatalog.v2` 读取目录。`commands` 和服务声明分别列出插件提供的命令和服务。新版 `catalogId` 覆盖这两部分，单个服务接口的签名指纹仍在绑定时校验。

宿主扫描清单即可生成帮助和命令路由。首次执行该插件的命令，或首次通过代理调用其服务时，宿主才加载原生库，并通过 `supercli_connect_v2` 核对协议版本、结构大小与目录指纹，交换管理回调，为当前应用建立连接。管理表负责作用域、实例句柄、命令执行和取消请求。纯命令插件只使用执行命令所需的部分，未声明服务时无需绑定业务接口或创建日志适配器。

**业务方法直接使用绑定时取得的接口函数表。** 宿主通过管理表传入自己的函数地址，无需为每个业务方法单独导出原生符号。

以 C# 属性 `int Count { get; set; }` 为例，生成器在消费方生成实现该属性的代理，在提供方生成两个静态、非泛型的原生回调。`get` 和 `set` 各占一个槽位。下表展示同步调用的逻辑签名，SDK 另行统一传递每次调用的错误和上下文。

| 函数表槽位 | 原生入参 | 原生出参 | 提供方执行 |
| --- | --- | --- | --- |
| `get_Count` | 实例句柄、调用上下文 | `int32` 结果、状态码 | `instance.Count` |
| `set_Count` | 实例句柄、调用上下文、`int32 value` | 状态码 | `instance.Count = value` |

宿主和插件根据同一契约独立生成相同的表布局。两个插件实现同一接口时，各自提供自己的函数地址。绑定结果包含表地址、字节长度、指纹和实例句柄。一个模块可以复用同一张表，每个实例句柄则归一次绑定，由签发它的一方验证和回收。原生库的代码地址在进程生命周期内有效，服务连接和句柄可以先行释放。[.NET 原生共享库](https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot/libraries)

**契约如何匹配。** 默认以程序集简单名、公钥标记（public key token，如有）和接口的完整元数据名识别契约。绑定时，双方的协议主版本、契约标识和 SHA-256 签名指纹必须完全一致。计算指纹时纳入继承的成员、方法名、访问器种类、参数类型、返回类型、同步或异步形式及 DTO 的数据表示，并按稳定的 ordinal 顺序分配槽位。程序集构建版本、源码声明顺序、参数名不影响指纹。SDK 先核对协议头、表长和指纹，再读取必需槽位，确认函数指针均非空才允许调用。增减方法、修改原生签名或变更 DTO 形状都会改变指纹。有意并存的版本可分别命名为 `IReportExporter` 和 `IReportExporterV2`，并同时导出。更换实现类或新增插件私有日志类别不会改变契约指纹。

**哪些 C# 签名可以跨边界。** 首版支持 `public` 非泛型接口的实例方法、普通属性和继承成员。同步标量使用固定宽度的 ABI 表示。`bool` 用一个约定的字节表示，`enum` 按声明的底层整数类型传递。`string` 用 UTF-8 表示，另传字节长度和 `null` 标记，以区分 `null`、`string.Empty` 和内含 `'\0'` 的字符串。可空标量（如 `int?`）另带有值标记。

复杂数据支持一维数组，以及由受支持类型组成的 `public class` 或 `record`。跨界时所有类型参数都必须已经确定，数据结构不能递归引用自身。构造函数应能唯一确定，属性需要公开的 `get`，以及公开的 `set` 或 `init`。生成器按契约形状生成静态 UTF-8 JSON 读写代码，JSON 字段名使用属性名，数值格式与当前区域设置无关。嵌套类型的数据形状也计入指纹。实现计划需列出支持的标量和 DTO 构造规则，遇到不支持的签名时，编译诊断应指出具体成员。首版范围之外的签名包括开放泛型、泛型业务方法、委托、事件、流、任意多态对象，以及返回远端对象句柄的方法。

**内存与错误。** 同步输入借用到原生调用返回。异步方法若需要保留输入，提供方在启动槽返回前完成复制。固定宽度的结果写入调用方提供的缓冲区。变长结果和错误通过回调一次交付，接收方在回调返回前完成复制。SDK 成对检查指针和长度，每次业务操作只执行一次。生成的回调捕获异常，并把插件 ID、契约、成员和原因带回调用方。业务异常映射为 `PluginServiceException`，协作取消映射为 `OperationCanceledException`。CLI 输出英文诊断，沿用现有命令退出码和 Ctrl+C 行为。

**异步调用。** 提议支持 `Task`、`Task<T>`、`ValueTask` 和 `ValueTask<T>`。方法末尾可以声明一个 `CancellationToken`。每个异步方法有一个专用启动槽。调用方先登记本次操作和完成回调。若提供方拒绝启动，则同步返回错误。若接受，它可以立即返回，由调用方本地的 `Task` 或 `ValueTask` 交付结果。完成回调恰好执行一次，也允许在启动槽返回前就完成。取消只表示请求，最终结果由提供方交付。两端保留调用状态，直至所有进行中的启动、取消和完成回调都已退出。SDK 在执行业务代码、运行完成回调和等待调用结束时放开内部锁，允许宿主调用插件期间，插件再回调宿主。

## DI 生命周期

每个 `CliApplication` 拥有自己的宿主根容器。首次执行插件命令或调用插件服务时，为该应用建立与插件的连接，并在插件中创建独立的根容器。同一个原生库可被两个应用分别连接。服务代理沿用导出方声明的 `ServiceLifetime`。

| DI 生命周期 | 在双向调用中的行为 |
| --- | --- |
| `ServiceLifetime.Singleton` | 实例属于对应应用的根容器。两个插件从同一宿主取得 `ISharedState`，访问同一个实例。插件自己的单例也可以注入宿主单例或 `ILogger<T>`。 |
| `ServiceLifetime.Scoped` | 在命令内，作用域随本次命令建立。在常驻服务中，由宿主通过 `app.CreateAsyncScope()` 为一项工作建立。首次执行插件命令或使用该插件的作用域服务时，SDK 配对创建插件作用域。嵌套调用和反向调用沿用同一对作用域，结束时释放代理与实例。 |
| `ServiceLifetime.Transient` | 每次从 DI 取得一个新代理。该代理首次调用时绑定一个真实实例，以后通过同一代理调用，始终访问这个实例。 |

如果单例持有作用域服务，沿用 .NET DI 的作用域校验规则。启用 `ServiceProviderOptions.ValidateScopes` 的项目应得到相应诊断。

实例由谁持有、一次调用由谁等待，分别记录。在命令或嵌套回调内调用单例时，真实实例仍属于应用根容器，本次调用则随当前调用链一起等待。命令外，从两个显式作用域取得的是同一个单例代理。没有活动调用链时，通过这个代理发起的调用由应用根容器跟踪，只有应用关闭才等待它结束。由任务作用域解析的 `Scoped` 和 `Transient` 代理，其顶层调用随该作用域结束而排空。作用域配对由 SDK 管理，业务方法不返回需要调用方手动释放的远端会话。

关闭作用域时，先停止接收新的顶层调用，等待已接受的调用链及其反向调用结束，再释放绑定和作用域。先释放插件侧，后释放宿主侧。容器拥有的 `IDisposable` 和 `IAsyncDisposable` 实例各释放一次。应用开始关闭后，停止接受新的顶层作用域和顶层调用。先等待活动命令、后台任务中已受理的调用及其反向调用结束，再关闭插件连接、释放插件根容器，最后释放宿主根容器。重复释放是安全的。已失效的代理在本地报错，单例代理在所属应用关闭后失效。如果建立连接或绑定中途失败，SDK 回收已取得的句柄，其他独立作用域可以重试。

## 下游如何升级

宿主项目升级 `SuperCli`，插件项目升级 `SuperCli.PluginSdk` 及显式引用的 `SuperCli`。分别用 `dotnet publish` 重新发布同一 RID 的宿主和插件，再将新版插件的原生库与配套的 `*.supercli.json` 一起替换到插件目录，重启宿主。只提供命令的插件也需要重新发布。完成这次迁移后，遵守已有服务契约的新插件仍可单独发布、安装。

`LoadPlugin` 读取清单时检查 `schemaVersion` 和 `abiVersion`，并沿用现有的 RID 和库文件存在性校验。如果某次扫描包含旧清单，该次 `LoadPlugin` 整批注册失败，此前成功的注册仍然有效。英文诊断指出清单路径、发现的版本和重新发布插件的办法。对于版本受支持的清单，帮助和无关命令仍无需加载插件库。清单与原生库不配套或缺少新版入口时，在首次使用该插件时报告。缺少必需服务或接口指纹不匹配时，在解析或绑定该服务时报告，并在调用函数指针前终止。

## 结构化日志

标准 `ILogger<T>` 在插件本地确定日志类别。例如，`ILogger<CsvExporter>` 的类别由 `CsvExporter` 决定。SDK 通过插件本地的 `ILoggerFactory` 转发日志。一个类别在同一条服务连接上只绑定一次，宿主使用自己的 `ILoggerFactory.CreateLogger(category)` 取得记录器。后续事件直接走日志契约的 `IsEnabled`、`Log` 等函数表槽位，沿用宿主的 `ILoggerProvider` 和过滤配置。业务接口也使用这套注册、绑定和生命周期机制。[Logger<T> 的类别生成规则](https://source.dot.net/Microsoft.Extensions.Logging.Abstractions/LoggerT.cs.html)

`ILogger.Log<TState>` 的 `state`、`formatter` 委托和异常实例留在插件内。插件传递 `LogLevel`、`EventId` 的编号与名称、格式化后的消息、原始模板、按原顺序排列的命名字段，以及异常的类型、消息和堆栈。常用标量保留原类型，其他插件私有值在本地转为文本。宿主日志提供程序可以从收到的 `state` 中读取结构化键值和 `{OriginalFormat}`。

日志作用域与 DI 作用域各有自己的生命周期。插件在本地异步上下文中维护 `ILogger.BeginScope<TState>`，每条日志携带当时的日志作用域快照。宿主只在写入这条日志期间重建并释放对应的日志作用域。服务连接关闭时释放类别绑定。如果插件显式请求日志而宿主没有开放日志服务，在首次解析时报告缺少该服务。

## 发布产物验收

| 场景 | 通过条件 |
| --- | --- |
| 独立发布、后装插件 | 两个候选 NuGet 包各执行一次 `dotnet pack`，记录 SHA-256，从隔离的本地包源还原。先发布只引用共享契约的宿主，再分别发布同 RID 的插件 A、B，仅复制插件发布物。安装前后宿主二进制文件的哈希一致。 |
| 双向调用与多实现 | 同一宿主进程中，`IEnumerable<IReportExporter>` 取得 A 和 B。两者回调同一宿主单例，分别得到 1 和 2，宿主直接读回 2。用不同键以及同键的两个实现，验证 Keyed DI 的单项解析、集合和调用目标。只安装宿主时验证空集合、本地注册和缺少必需注册。至少一个插件只提供服务，另一个插件的命令直接注入宿主服务。 |
| 常驻宿主，全程无命令调用 | 独立发布一个没有 `[Command]` 的 Native AOT 宿主和至少一个 `commands: []` 的服务插件。宿主通过工作队列处理两个任务，全程不调用 `CliApplication.RunAsync`。创建任务作用域及解析代理时原生库仍未加载，首次接口调用才建立连接。验证插件回调宿主后两轮看到同一个宿主单例，同一任务内复用 `Scoped` 实例，跨任务取得新实例，每个任务结束时各释放一次。宿主发出停止信号后，验证已开始的异步操作正确完成或取消，进程能正常退出。 |
| 第三方插件日志 | 宿主发布后，再单独构建带私有日志类别的插件。测试用 `ILoggerProvider` 应能读到类别、原始模板、整数类型的字段、`EventId`、`LogLevel` 和日志作用域。过滤生效，同类别连续记录两次只绑定一次。 |
| 生命周期与并发释放 | 验证 `Scoped` 实例只在同一作用域复用，`Transient` 的两次解析各有实例且同一代理保持状态，`Singleton` 跨作用域复用。观察正常完成、异常、取消、并发首次绑定、异步完成和应用关闭后的释放次数与过期代理行为。两个应用加载同一原生文件时状态隔离。命令外由根容器跟踪的单例异步调用，在关闭无关显式作用域后仍可继续。 |
| 新 ABI 与命令行为 | 用新版 SDK 独立发布纯命令插件，实际验证帮助、执行、退出码和 Ctrl+C。给 `LoadPlugin` 一份旧版本清单，验证它在加载原生库之前指出版本问题和升级办法。再使用有效的新版清单配上损坏的库，验证 `Build()`、根帮助、插件命令帮助、版本查询和执行无关命令都不会加载该库，首次执行该插件的命令才报告错误。 |
| 接口契约匹配 | 分别编译两份同名、签名不同的接口，验证绑定时在调用槽位前报告不匹配。检查属性的 `get` / `set`、重载、字符串和 DTO 在新版宿主与插件间的双向往返。 |
| 严格 Native AOT | 至少在 `win-x64` 用 .NET 10 Release 对宿主及每个原生插件分别执行 `dotnet publish`，运行发布目录中的程序。开启 AOT 和裁剪分析，将 ILLink 与 ILC 警告视为错误，并关闭 `System.Text.Json` 的反射回退。确认链接和原生编译日志中没有 AOT 或裁剪警告，再用托管宿主运行相同插件。记录 RID、命令、包与宿主哈希及运行结果。 |

内部类名、生成文件如何拆分、缓存及同步结构可由实现者决定。实现计划需明确 ABI 的字节布局、诊断编号、资源回收的竞态测试和验收命令。[现有发布验证脚本](../../../tests/PluginFixtures/Verify-PublishedPlugins.ps1) · [独立 NuGet 包测试](../../../tests/SuperCli.PluginTests/PluginPackageTests.cs)。
