# SuperCli 宿主与插件双向 DI 服务 Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 宿主和独立发布的 Native AOT 插件通过普通 C# 接口双向调用。命令和常驻工作循环使用相同的 DI 注册、作用域和结构化日志。

**Architecture:** 编译期收集显式导入和导出，为每个接口生成代理、回调、契约指纹和专用函数表。宿主在 `Build()` 时根据清单注册代理，首次业务调用或插件命令才连接原生库。每个应用拥有独立连接与插件根容器，每条调用链携带可跨边界识别的作用域身份。

**Tech Stack:** .NET 10、Microsoft.Extensions.DependencyInjection、Microsoft.Extensions.Logging.Abstractions、Roslyn 增量生成器（netstandard2.0）、Cdecl、xUnit、PowerShell 7、win-x64 Native AOT。

**Spec:** [Native AOT 宿主与插件双向服务代理设计](../specs/2026-12-08-native-aot-plugin-services-design.md)。本文对应分支 `codex/typed-plugin-services@565759e`。设计基线是 `master@0dabb7b`，`src/SuperCli.Version.props` 为 `0.2.1`。`0.3.2` 是工作名称，候选包继续使用验证脚本的唯一临时版本。

## Global Constraints

- 所有新版插件统一使用 `supercli_connect_v2`、`schemaVersion: 2`、`abiVersion: 2` 和 `SuperCli.PluginCatalog.v2`。命令、服务及两者混合的插件均须重新发布。
- 共享契约由宿主和插件各自引用，接口和 DTO 无需 SuperCli 特性。只有显式导入的契约可见，业务数据按值传递。两个容器各自持有并释放自己的对象。
- `StringComparer.Ordinal` 用于服务键、导出名称和提供方排序。保留原 `ServiceLifetime`、.NET DI 的单项/集合解析规则、CLI 英文诊断与退出码。
- 枚举清单、帮助、版本、执行无关命令、解析和枚举代理都应保留延迟加载。业务异常在 C# 调用方表现为 `PluginServiceException`，协作取消表现为 `OperationCanceledException`。
- 发布验收使用 .NET 10 Release，至少覆盖 `win-x64` 原生宿主、独立原生插件及使用同一批插件的托管宿主。关闭 JSON 反射回退，ILLink 和 ILC 警告按错误处理。

## Review Focus

| 容易遗漏的输入或时序 | 可观察结果 | 测试归属 |
| --- | --- | --- |
| 同一接口由不同编译产生，继承菱形、声明重排、DTO 内层属性改变 | 重排仍可绑定，内层形状改变在执行槽位前失败 | 2、5 |
| 同键同提供方的两个导出，并发首次调用同一代理 | 每个代理找到自己的对象，每个绑定只运行一次委托 | 1、5 |
| 连接或绑定取得部分资源后失败，第二个应用或新作用域再尝试 | 临时资源回到基线，独立调用成功 | 3、4、5 |
| 启动槽尚未返回时完成，取消、反向回调和关闭同时发生 | 只完成一次，已受理调用能结束，最后一个回调退出后回收状态 | 3、6 |
| 命令外的单例由两个任务作用域解析。其中一个作用域先关闭 | 单例调用由应用等待，作用域服务各自在所属任务排空 | 5、6、8 |

## 文件分工与执行顺序

以下路径相对仓库根目录。后续任务中的 `runtime/`、`gen/`、`test/`、`fixtures/` 分别指 `src/SuperCli/`、`src/SuperCli.SourceGenerator/`、`tests/SuperCli.PluginTests/`、`tests/PluginFixtures/`。

| 任务 | 主要交付物 |
| --- | --- |
| 1 | `runtime/Plugins/ServiceRegistration.cs` 记录实际注册，`gen/ServiceRegistrationScanner.cs` 识别相同的注册调用 |
| 2 | `gen/ServiceContractModel.cs` 固定成员和槽位，`gen/ServiceCodecEmitter.cs` 生成静态 DTO 编解码 |
| 3 | `runtime/Plugins/Interop/PluginAbi.cs` 固定原生表，`PluginEndpoint.cs` 管理本端句柄和在途调用 |
| 4 | 在现有清单发布器、应用生成器和命令执行器中一起切换 v2，先使纯命令插件通过 |
| 5 | `gen/ServiceProxyEmitter.cs` 生成双向业务槽，`runtime/Plugins/PluginServiceScope.cs` 接通 DI 和作用域 |
| 6 | `runtime/Plugins/Interop/PluginOperation.cs` 与生成的异步启动槽管理完成、取消和排空 |
| 7 | `runtime/Plugins/Logging/PluginLoggerFactory.cs` 与宿主日志契约连接两端 |
| 8 | 扩展现有发布脚本，用共享契约、常驻宿主和两个后装插件验证打包产物，更新下游指引 |

按 1–8 顺序执行。下列测试名为要新增或更新的用例。各任务先添加断言，运行所列命令观察指定失败，再实现并复跑同一命令。编译期新增 API 的首次失败可以是缺少该符号。每次提交只暂存本任务文件。

### 任务 1 · 向生成器和运行时提供同一组注册声明

**文件**　新建 `runtime/Plugins/ServiceRegistration.cs`、`gen/ServiceRegistrationScanner.cs`、`test/ServiceRegistrationTests.cs`。修改 `gen/CommandGenerator.cs`。

**接口**　在 `SuperCli` 命名空间提供返回 `IServiceCollection` 的扩展方法 `ImportService<T>(this IServiceCollection services)` 和 `ExportSingleton<T>(this IServiceCollection services, Func<IServiceProvider,T> resolve, string? key = null, string? name = null)`。另两个导出方法 `ExportScoped<T>`、`ExportTransient<T>` 同签名。四者均使用 `where T : class`。导入一次即接收该契约已声明的有键和无键导出。

- [x] 写 `ServiceRegistrationTests`。在无命令项目普通辅助方法中注册。限定名调用、扩展语法与命名参数产生相同模型，同名第三方方法产生零项。断言 `Assert.Equal(2, exports.Count(e => e.Key == "pdf"))`，两项名称为 `a`、`b`。对开放类型参数、非恒定键、同组重复标识逐一断言下表诊断 ID 及源码位置。
- [x] 运行 `dotnet test tests/SuperCli.PluginTests --filter FullyQualifiedName~ServiceRegistrationTests`，确认测试在声明收集处失败。
- [x] 用 Roslyn 的方法符号及实参绑定收集调用，扫描与命令特性独立。生成期保留提供方内的 `(contractId,key,name)` 和 lifetime。键缺省为 null。给定键或名称须为非空字符串常量。同一契约和键只导出一项时允许省略名称，多项时每项都须显式命名且唯一。相同导入可合并。运行时将声明及原始委托附在当前服务集合上，后续 Build/连接能逐项对照。导出声明自身不向 DI 再注册一个业务对象。
- [x] 复跑上述命令，通过后提交 `feat: collect typed service registrations`。

| 生成诊断（Error，英文） | 触发点 |
| --- | --- |
| `SCGEN201` | 需具体 public 非泛型接口的位置传入类、泛型接口、未闭合类型或动态选择的类型。可定位的反射构造注册调用也在其调用位置报告。运行时兜底校验实际目录 |
| `SCGEN202` | 导出实参 key/name 不是允许的常量或为空串 |
| `SCGEN203` | 同提供方、契约、键下缺少必需名称或名称重复 |
| `SCGEN204` | 不支持的成员种类、方法形参、异步形态或返回类型，指出接口和成员 |
| `SCGEN205` | DTO 构造不唯一、成员不可访问、递归或形状不受支持，指出从接口成员开始的属性路径 |

### 任务 2 · 固定契约指纹、槽位及值编码

**文件**　新建 `gen/ServiceContractModel.cs`、`gen/ServiceCodecEmitter.cs`、`test/ServiceContractTests.cs`。修改 `gen/CommandGenerator.cs` 接入任务 1 的闭合契约。

**接口**　`ServiceContractModel.Create(INamedTypeSymbol contract, SourceProductionContext context)` 产出契约 ID、32 字节指纹、排序后的槽位和 DTO 形状。失败时报告诊断并跳过该契约。编解码器按具体闭合类型生成 `Write(Utf8JsonWriter writer, T value)` 和 `T Read(ref Utf8JsonReader reader)`，供任务 5、6 的两端使用。

- [x] 写 `ServiceContractTests`，用 `GeneratorFixture` 分别编译同简单名、不同程序集版本的契约。断言 `Assert.Equal(original.Hash, reordered.Hash)`，`Assert.NotEqual(original.Hash, nestedDtoChanged.Hash)`。改变公钥标记、重载、访问器或 Task/ValueTask 各产生不同身份或指纹。菱形继承的同一声明仅占一槽，两个基接口中独立声明的同签名成员分别可调用。固定一个人工核对的槽位顺序、规范字节串与 SHA-256 金样本，独立编译双方都须匹配。
- [x] 运行 `dotnet test tests/SuperCli.PluginTests --filter FullyQualifiedName~ServiceContractTests`，确认缺少契约模型或往返断言失败。
- [x] 固定身份为程序集简单名、公钥标记（小写 hex，无则空）、接口完整元数据名（嵌套用 `+`）。规范编码使用按字段顺序的 UTF-8 长度前缀串（每串前置小端 u32 字节数，列表以 u32 项数起始）。槽位按声明接口身份、元数据方法/属性名、种类、参数类型序列、返回类型和异步种类的元组逐字段 ordinal 排序。种类用 `method/get/set`，async 用 `sync/task/taskOf/valueTask/valueTaskOf`。先编码协议主版本与身份，再编码排序后的槽位、末尾 token 标志和涉及的 DTO 形状。DTO 按闭合身份、属性按 ordinal 名排序。类型记录可空值、数组元素、枚举身份及底层类型、嵌套 DTO。参数名、实现类型、程序集构建版本和源码顺序不入指纹。代理用显式接口实现保留同名继承槽。
- [x] 按下表生成静态编解码。测试双向 `null`、空字符串、`"中\\0文"`、枚举所有整数宽度、可空数值、DTO 嵌套数组、record 主构造函数、两种区域文化及 int64 边界。反例用递归 DTO、歧义构造、event、索引器、泛型方法、ref/out、委托、Stream、object、返回共享接口触发 204/205。拒绝返回句柄和任意多态对象。
- [x] 复跑任务测试，通过后提交 `feat: generate deterministic service contracts and value codecs`。

| C# 形状 | v2 表示和构造规则 |
| --- | --- |
| `void`、`bool`、`sbyte/byte`、`short/ushort`、`int/uint`、`long/ulong`、`char`、`float/double` | void 仅作结果。bool 为 u8 的 0/1，char 为 UTF-16 码元 u16，其余为等宽整数或 IEEE 754。enum 用声明的底层整数。可空值加 u8 hasValue。其余内建标量（如 decimal、nint、DateTime）在本版报 204。 |
| `string`、一维数组、DTO | string 为严格 UTF-8 + 明确长度和 null 标记。数组与 DTO 使用静态 UTF-8 JSON。JSON 字段为原属性名。enum 和 char 写其数值，有限浮点写 JSON 数，非有限值以固定字符串 `NaN`、`Infinity`、`-Infinity` 往返。处理显式 null、空数组及嵌套值。非法 UTF-8、缺少必需字段或类型不符返回协议错误。 |
| DTO 构造 | public、可实例化的 class/record，所有类型实参闭合。遍历继承的 public 实例属性，每项有 public get 和 public set/init，拒绝重名冲突、索引器、公开实例字段和递归。选择唯一可用的 public 构造函数。参数名按 ordinal-ignore-case 唯一对应同类型属性，剩余属性可通过初始化器写入。无参也算候选，多解报 205。先读各字段，再生成直接构造和初始化器。处理 C# required 成员。形状取决于传输属性及其类型，接受等价的构造参数改名/声明重排。 |
| 接口成员 | public 非泛型接口，支持实例方法、普通属性及继承成员。参数按值。末尾至多一个 CancellationToken，作为调用控制。结果为受支持的值、void、Task、Task&lt;T&gt;、ValueTask、ValueTask&lt;T&gt;。 |

### 任务 3 · 用内存中的两个端点验证 v2 ABI

**文件**　新建 `runtime/Plugins/Interop/PluginAbi.cs`、`runtime/Plugins/Interop/PluginEndpoint.cs`、`runtime/Exceptions/PluginServiceException.cs`、`test/PluginAbiTests.cs`。在测试项目开启 unsafe 以测试真实 Cdecl 函数指针。

**接口**　`supercli_connect_v2(ConnectIn* input, Endpoint* output, Call* call) -> i32` 是唯一有名字的 SuperCli 原生入口。管理槽和业务槽均为 Cdecl。生成代码在消费项目中编译，因此供它引用的运行时互操作类型使用 public 并标记 EditorBrowsable(Never)。托管异常 `SuperCli.Exceptions.PluginServiceException` 携带 PluginId、ContractId、Member 和原因。

- [x] 写 `PluginAbiTests.LayoutMatchesV2` 检查下表结构尺寸及字段偏移。用两套独立静态回调接线，记录每个槽进入次数。对错误版本、截短表、缺槽、错误指纹、非法 Slice 和过期实例分别断言业务槽调用次数为 0。测试取得句柄后校验失败会释放一次。
- [x] 运行 `dotnet test tests/SuperCli.PluginTests --filter FullyQualifiedName~PluginAbiTests`，预期找不到 v2 表类型。
- [x] 按下列布局实现 blittable 结构和验证。先检查结构头、长度、身份与指纹，再读取对应的指针。所有入口捕获异常，错误通过调用方回调复制。错误报告本身失败时使用固定英文 fallback。模块签发的实例 ID 在该模块内唯一，可从实例 ID 找到所属连接。作用域及操作 ID 以连接为界。各注册表验证类型、所有者和存活状态，0 表示缺省/根。回收后避免与仍可到达的旧句柄复用。
- [x] 用屏障让 Release/Close 与执行中的回调交错。断言新顶层请求被拒绝、已受理的子调用可完成、最后一个租约退出才回收，重复 Close 安全。业务、反向调用、完成回调和等待都在内部锁外进行。复跑本任务用例后提交 `feat: define and verify plugin ABI v2`。

**ABI 字节布局**　同进程、同 RID、小端。整数用下列固定位宽，指针为本 RID 的 `P = sizeof(void*)`。顺序布局 Pack=8，以下偏移和尺寸以必验的 win-x64 表示。所有 Header 都是 `u32 abiVersion@0=2, u32 byteSize@4`。保留字段写 0。管理表和契约表存活到模块进程结束，连接、绑定和调用状态分别计寿命。Native AOT 共享库保留在进程中。[.NET Native AOT 共享库](https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot/libraries)

| 结构（win-x64 大小） | 字段与校验 |
| --- | --- |
| Slice（16） | `byte* data@0, i32 count@8, u8 isNull@12, zero[3]@13`。count 为字节数且 ≥0，正数须有指针，null 必须是 (0,0,1)，空值为 (0,0,0)。 |
| Endpoint（24）、ConnectIn（56） | Endpoint 为 Header、`u64 connection@8, Mgmt* table@16`。ConnectIn 为 Header、`byte expectedCatalogSha256[32]@8, Endpoint* host@40, Slice* hostOffers@48`。hostOffers 是包含 `exports` 和布尔字段 `validateScopes` 的 UTF-8 JSON 对象。插件按本地导入取交集，并采用宿主的作用域校验设置。插件核对自身编译期 catalogId 后提交 output。两端都验证对方管理表。 |
| Mgmt（64） | Header 后的 7 个函数地址依次为 OpenScope@8、CloseScope@16、Bind@24、Release@32、Execute@40、Cancel@48、Close@56。 |
| 宿主反向服务管理表（88） | 保留上述 64 字节前缀，Header.byteSize 写 88。追加 EnterCall@64、LeaveCall@72、BeginWait@80 三个 Cdecl 指针。宿主向本连接提供匹配的服务时发布扩展表。插件在建立容器前校验长度及三个非空槽；没有匹配服务的连接和纯命令端仍支持 64 字节表。插件自己的管理表可保持 64 字节。 |
| 反向调用票据（16） | `u64 ticket@0, u64 chain@8`。两者非零，ticket 只能在签发它的连接释放。 |
| Binding（32）、ContractTable（40+N×P） | Binding 为 Header、`u64 instance@8, ContractTable* table@16, u32 tableBytes@24, u32 reserved@28`。表为 Header、`byte contractSha256[32]@8`、从偏移 40 起的 N 个必需非空函数地址。绑定须核对请求的契约 ID、版本、双重表长及指纹。任一失败均在读业务槽前结束。 |
| Call（64） | Header、`u64 chain@8, scope@16, operation@24, sinkId@32, deliverFn*@40, isCancelledFn*@48, u32 flags@56, u32 reserved@60`。scope 在接收端的当前连接命名空间内。flags 位 0 表示启动前已请求取消，位 1 表示携带绑定路径，位 2 仅用于宿主在关闭期间授权的内置日志回调，其他位为 0。该日志调用只在本次关闭有效，可绑定或调用宿主根作用域的日志服务。其他服务仍遵循正常的关闭规则。链 ID 由宿主统一签发，所有嵌套和反向调用沿用链身份。本地另存链与任务作用域的映射。 |
| 带绑定路径的 Call（80） | 保留 Call 前缀，位 1 置位且 byteSize 至少为 80。追加 `BindingToken* path@64, i32 count@72, u32 reserved@76=0`。每项 16 字节，是不解引用的签发模块标识（指针宽度）和模块内唯一 u64 序号。count 必须为正，path 非空。发送方固定数组到本次原生入口返回，接收方在执行业务前复制。解析导出委托时将该绑定的 token 加入路径，跨模块或 Task.Run 仍可检测真实循环；同链独立分支可并发等待。普通无绑定路径的 Call 仍为 64 字节。编译后的服务适配器须支持位 1，旧适配器应按未知标志拒绝。 |
| 固定宽度结果 | 调用方提供对齐的 out 指针。可空结果额外提供单独的 u8* hasValue。固定宽度入参直接传值，可空入参依次传 u8 hasValue 和底层值。变长入参传 Slice*。字符串结果交付原始 UTF-8，DTO/数组结果交付 JSON。 |

**函数原型**　下表的 `C/I/S/O` 分别为 u64 连接、实例、作用域、操作 ID。所有返回 i32 的函数以 0 表示成功/已接受，1 协议或配置错误，2 业务错误，3 协作取消，4 对象已关闭。绑定 JSON 使用清单中的 contractId、fingerprint、exportId。只允许当前连接授权的导出。实例归属作用域与 Call 中的调用作用域可不同。

| 槽位 | Cdecl 参数（按传参顺序） |
| --- | --- |
| OpenScope / CloseScope | `(C, u64 peerScope, Call*, u64* outScope)` / `(C, S, Call*)`，按连接配对作用域 |
| Bind / Release | `(C, S ownerScope, Slice* request, Call*, Binding* outBinding)` / `(C, I, Call*)` |
| Execute / Cancel / Close | `(C, S, Slice* commandRequest, Call*, i32* exitCode)` / `(C, O)` / `(C, Call*)`。Execute 的退出码与协议状态分开。 |
| 宿主 EnterCall / LeaveCall | `(C, S owner, S invocation, u64 inheritedChain, Call* error, Ticket* output) -> i32` / `(C, u64 ticket) -> i32`。顶层传 inheritedChain=0，宿主签发新链；嵌套传入原链并核对返回同一 ID。error 仅交付诊断，其临时 ID 不参与准入。EnterCall 失败时输出归零并撤销部分准入。成功时宿主保留应用、绑定所属作用域、调用作用域和端点租约。插件在绑定或编码输入之前获得票据，在调用完成且本地租约退出之后释放。关闭拒绝新顶层调用，仍允许已受理链回入，并等票据排空。LeaveCall 移除活跃票据，无需保留历史；过期或跨连接票据返回 Closed。管理 OpenScope、CloseScope 和连接关闭使用宿主签发的独立链。 |
| 宿主 BeginWait | `(C, u64 admissionTicket, Call* path, u64* waitTicket) -> i32`。反向代理在解析导出委托期间等待另一个正在绑定的代理时调用。宿主核对连接、活动票据和链，并复制至少两个 token 的绑定路径，最后一项为等待目标。宿主和插件的等待关系按应用统一检查；成环即失败。成功时返回独立票据，等待结束立即通过 LeaveCall 释放。无绑定祖先的调用者直接共享已有绑定结果。 |
| 普通方法、访问器 | `(I, Call*, 契约入参…, 固定结果的 out 指针…)->i32`。void/变长结果省去 out。属性 get/set 各占一槽。继承的标准 IDisposable.Dispose 和 IAsyncDisposable.DisposeAsync 只在本地使代理失效。两者无原生槽；具有任一接口时，在规范化契约字节末尾依次附加两个单字节布尔值，分别表示是否支持同步、异步释放。末尾 CancellationToken 映射到 Call 控制字段。 |
| 异步启动 | `(I, Call* operationCall, Call* startError, 契约入参…, 固定结果的 out 指针…)->i32`。拒绝时只向 startError 交付原因。受理后用 operationCall 的 deliver 通知终态。 |
| 调用方回调 | `deliver(u64 sinkId, i32 status, Slice* payload)->void`、`isCancelled(u64 sinkId)->i32`。deliver 内复制 payload。错误体是含 pluginId、contractId、member、reason 的 UTF-8 JSON。同步固定结果只写 out，变长结果或错误仅交付一次。异步成功和取消也须通知完成。 |

同步输入与 Call 指针只借用至槽返回。异步启动在返回前复制 Call 值及所需输入。固定结果 out 缓冲、回调代码与 sink 状态保持有效直到最终回调退出。异步 Start 有两个上下文，startError 只在 Start 返回前有效，operationCall 的完成 sink 则由已受理操作持有。初始连接/绑定输出归零，成功提交才转移所有权，双方分别清理自己尚未转移的资源。

### 任务 4 · 一次切换发布清单、应用连接和纯命令执行

**文件**　修改 `gen/{CommandCatalogEmitter,CommandGenerator,CliApplicationBuilderEmitter,PluginExportEmitter}.cs`、`runtime/CliApplicationBuilder.cs`、`runtime/Plugins/{PluginManifest,PluginRegistry,NativePluginExecutor,PluginCommandTree,PluginInvocation}.cs` 及 `src/SuperCli.PluginSdk/{WritePluginManifest.cs,SuperCli.PluginSdk.csproj}`。新建 `runtime/Plugins/PluginApplicationSession.cs`。迁移 `test/{CommandCatalogGeneratorTests,PluginRegistryTests,PluginCommandTreeTests,PluginHostTests,PluginPackageTests,NativePluginExecutorTests,PluginInvocationTests}.cs`、`fixtures/AbiProbe/Program.cs` 及 `fixtures/Verify-PublishedPlugins.ps1` 的 v1 断言。

**接口**　清单增加 `imports: [{contractId,fingerprint}]` 和 `exports: [{contractId,fingerprint,exportId,key,name,lifetime}]`。lifetime 用 `singleton/scoped/transient`，空键和缺省名称写 null。exportId 为任务 2 长度前缀规则下身份、可空键、可空名的 SHA-256 小写 hex（可空字段先编码有值标志）。提供方 ID 与 exportId 一起定位真实实例。应用会话从同一份 `PluginRegistry.Snapshot()` 创建命令树和服务目录，拥有连接及与命令配对的作用域。

- [x] 写 `PluginRegistryTests.V1InMixedBatchKeepsPriorSnapshot`，先 Load 成功，再交付有效 v2 和旧 v1 的混合批次，断言原快照一致、错误有绝对路径、两个实测版本及重发布办法。更新独立 PE 测试检查 v2 元数据、纯命令空服务目录、导出表含新入口。篡改服务项或命令应改变编译期 catalogId。将清单与另一个真实库配对在首次使用时失败。
- [x] 运行 `dotnet test tests/SuperCli.PluginTests --filter "FullyQualifiedName~PluginRegistryTests|FullyQualifiedName~PluginPackageTests|FullyQualifiedName~NativePluginExecutorTests"`，预期 v2 清单或新入口断言失败。
- [x] 生成 v2 目录，确定性序列化 id、groups、commands、排序后的 imports/exports，按现有先求哈希再写 catalogId 的模式输出。SDK 仍只读 PE 元数据，链接共享验证代码、原子替换清单。Load 先检查版本，再校验 RID、配套库及目录。保留批次原子性。英文迁移信息包含 `Republish the host and plugin with matching SuperCli and SuperCli.PluginSdk packages.`。同一应用遇到不同清单使用同一 providerId 时在 Build 定位两份清单。
- [x] 将进程级缓存限制为成功加载的模块/入口地址。每个应用按插件创建自己的连接，插件用 `PluginServices.Configure` 为每条连接构建一个根容器。以实际执行的声明同编译目录逐项比较，条件跳过或多出注册时报出 providerId 与 contractId。绑定失败只撤销对应绑定。连接失败回滚已取得的资源并允许新作用域重试。更新 AbiProbe 中旧的失败缓存假设，保留成功模块复用的检查。
- [x] 令生成的应用实现 `IAsyncDisposable`，Build 只扫描/注册。RunAsync 在所选命令执行期持有调用链。Execute 使用配对的作用域，去掉 PluginInvocation 每次另建的第二个作用域。延用 PluginRequest 的命令数据、输出格式、CommandExitException 映射及 Ctrl+C=130。将命令外共享的会话交由应用关闭。保持无插件应用原有命令行为以及公开命令树/AbiProbe 路径可用。
- [x] 运行上述过滤测试及 `dotnet test tests/SuperCli.PluginTests --filter "FullyQualifiedName~CommandCatalogGeneratorTests|FullyQualifiedName~PluginInvocationTests|FullyQualifiedName~PluginHostTests|FullyQualifiedName~PluginCommandTreeTests"`。运行 `pwsh -NoProfile -File tests/PluginFixtures/Verify-PublishedPlugins.ps1 -Rid win-x64`，预期纯命令、坏库的延迟失败、退出码、Ctrl+C 和下游示例全部通过。同步更新脚本读取的 `skill/supercli-plugin-sdk/SKILL.md` 旧 ABI 说明。提交 `feat: migrate all plugin commands and manifests to ABI v2`。

### 任务 5 · 从真实 DI 容器解析代理、配对作用域并进行同步双向调用

**文件**　新建 `gen/ServiceProxyEmitter.cs`、`runtime/Plugins/PluginServiceScope.cs`、`test/PluginServiceBindingTests.cs`。修改 `runtime/Plugins/{ServiceRegistration,PluginApplicationSession}.cs`、`runtime/CliApplicationBuilder.cs`、`gen/{CommandGenerator,CliApplicationBuilderEmitter,PluginExportEmitter}.cs`、`src/SuperCli/build/SuperCli.targets` 及 `test/GeneratorFixture.cs`。

**接口**　生成的 `CliApplication.CreateAsyncScope()` 返回公开的 `SuperCli.Plugins.PluginServiceScope`，提供 `IServiceProvider ServiceProvider` 和 `ValueTask DisposeAsync()`。保留无参 Build，新增 `Build(ServiceProviderOptions options)` 供启用 ValidateScopes 的宿主使用，并将同一校验设置带到插件容器。每个闭合契约生成具体代理类型、生成的描述符工厂及静态非泛型回调。本地运行时通过生成的目录取得它们，在宿主和插件对调角色时复用同一份代码。

- [x] 写 `PluginServiceBindingTests`，用两个内存端点和真实 ServiceCollection。断言空集合/本地实现/缺少必需服务。单项解析返回最后注册项，集合顺序是 local、A、B。`GetKeyedServices<T>("pdf")` 返回同键两项，各调用各自的 exportId，大小写不同的键单独解析。只导入一个契约时，另一个已导出的契约对消费方不可解析。
- [x] 运行 `dotnet test tests/SuperCli.PluginTests --filter FullyQualifiedName~PluginServiceBindingTests`，确认解析代理的断言失败。
- [x] 将实际服务集合复制为应用私有快照。先保留本地注册，再按 providerId、导出项名 ordinal 追加匹配该导入的描述符（同名跨键用 exportId 作最终排序）。每个描述符使用其原始 lifecycle 和 key、具体生成的工厂。插件建根容器前同样处理宿主目录。导出委托从其真实根/作用域解析已有实例。Build/连接都核对声明，单例实例及其依赖交回本端容器释放。避免重复 Build 给 builder 累加代理。
- [x] 生成具体的同步槽调用和静态 `[UnmanagedCallersOnly]` 回调，使用任务 2 的值编码和任务 3 的绑定布局。用对端计数器证明序列化、绑定和执行业务只发生一次。验证属性 get/set、同名重载、嵌套 DTO 和双向 string 往返。用同 ID、不同指纹的独立契约断言 `Assert.Equal(0, provider.Invocations)`。将业务异常映射为带双方可定位信息的 PluginServiceException，命令外直接抛给调用方。首调同步方法的末尾 token 由调用控制映射到本地 CancellationToken，并在方法返回时回收监听。
- [x] 覆盖两种宿主编译方式。包的 build target 为使用生成槽位的消费者启用 `AllowUnsafeBlocks`，直接引用工程的服务 fixture 明确设置。另以 `allowUnsafe: false` 编译纯命令宿主，确保其生成文件无 unsafe 要求。服务声明收集要在无命令分支和已有应用门面快捷路径之前完成。用无命令主程序、普通辅助方法、引用可见旧门面的生成用例证明执行 Build 的应用使用本地契约目录，并保留原有 facade 测试。
- [x] 在显式作用域和命令作用域上登记相同的宿主侧跟踪对象。首次调用才为相应连接创建插件作用域。分别记录绑定和调用链的归属。singleton 的绑定属于根，顶层调用无活动链时也归根。scoped/transient 的顶层调用归解析作用域。嵌套及反向调用继承进入时的链。根跟踪的调用若需要对端根服务就用 S=0，遵守 ValidateScopes。并发首调共用一个成功绑定，执行委托期间释放锁。以同一客户端代理复用 transient 的实例，每次解析新开代理。失败时撤销临时资源，独立作用域可重试。
- [x] 增加 `TwoAppsSameModule`、`ConcurrentFirstBind`、`ScopedRoundTripReusesPair`、`TransientPerResolution`、`SingletonCannotCaptureScopedWhenValidated`、`ClosingTwiceDisposesInOrder`。对正常/抛错路径记录两端异步与同步 disposable 计数。断言 plugin scope → host scope，plugin root → host root，各一次。关闭开始拒绝新的顶层工作。等待在途链后释放句柄和原容器，关闭后使用代理本地抛 ObjectDisposedException。复跑任务测试及 `dotnet test tests/SuperCli.PluginTests --filter FullyQualifiedName~PluginHostTests`，通过后提交 `feat: resolve bidirectional typed services in paired DI scopes`。

### 任务 6 · 异步启动、取消与关闭竞态

**文件**　新建 `runtime/Plugins/Interop/PluginOperation.cs`、`test/PluginOperationTests.cs`。修改 `gen/ServiceProxyEmitter.cs`、`runtime/Plugins/Interop/PluginEndpoint.cs`、`runtime/Plugins/{PluginApplicationSession,PluginServiceScope}.cs`。

**接口**　`Task`、`Task<T>`、`ValueTask`、`ValueTask<T>` 分别生成专用 Start 槽。v2 的 Cancel 使用连接及 operation 定位。接收端为有 token 的操作创建独立 CTS。启动的同步拒绝通过 startError 的 sink 报错并返回非零，已接受的启动返回 0，最终状态只交付一次。对同步完成的业务也沿用同一完成路径。

- [x] 写 `PluginOperationTests`，用屏障/TCS 控制启动、取消、完成、回调退出及清理时机，给等待设置上限。覆盖拒绝启动、内联完成、延迟完成、异常、预取消、取消与正常返回交错、重复取消，以及宿主→插件→宿主嵌套过程中应用关闭。断言 `Assert.Equal(1, completions)`（拒绝时为 0）、`Assert.Equal(0, outstandingHandles)`。确实协作取消时断言 OperationCanceledException，忽略取消返回值时断言业务值。
- [x] 运行 `dotnet test tests/SuperCli.PluginTests --filter FullyQualifiedName~PluginOperationTests`，确认首次在 Start/完成路径失败。
- [x] 调用方先登记 operation、sink、结果缓冲与链租约，再调用 Start。提供方先复制字符串/DTO/数组、登记本地 CTS，然后接受工作。把 Task 和 ValueTask 的同步/延迟完成汇合到同一状态转换。ValueTask 只消费一次。启动未返回前收到的取消记为 pending，已接受时按需重放，已完成则忽略。用异步运行 continuation 的本地完成源，锁外调用用户代码、取消和 deliver。释放条件为已收到终态，且 start、cancel、deliver 的活跃计数都已归零。不要在自己仍持有租约的回调内阻塞等待该租约。
- [x] 用两个显式作用域解析同一单例、启动耗时操作。先释放另一个作用域，断言操作仍可完成。关闭应用须等待它。再让 scoped/transient 异步操作随拥有者关闭排空，关闭期间已受理的链仍可反向回调。验证异步输入在 Start 返回后被调用方覆盖仍能正确读回，旧 operation 的迟到取消不会影响另一个操作。重复运行屏障用例，句柄和释放计数每轮归零。
- [x] 复跑任务测试及任务 5 的测试，提交 `feat: propagate asynchronous results and drain active calls`。

### 任务 7 · 插件私有日志类别进入宿主 ILoggerProvider

**文件**　新建 `runtime/Plugins/Logging/{PluginLoggerFactory,PluginLogContract}.cs`、`test/PluginLoggingTests.cs`。修改 `runtime/SuperCli.csproj`、`runtime/Plugins/ServiceRegistration.cs` 及 `gen/ServiceRegistrationScanner.cs`。运行时引用与现有 DI 依赖系列对应的 Microsoft.Extensions.Logging.Abstractions。

**接口**　`ExportPluginLogging(this IServiceCollection services)` 与 `ImportHostLogging(this IServiceCollection services)` 均返回 IServiceCollection。将其展开为 SDK 内置日志契约的一对导出/导入，包含在目录及 catalogId 内。绑定时请求附加 category 字段，仅内置日志导出解释它。提供方调用宿主 ILoggerFactory.CreateLogger(category)，返回有 IsEnabled 和 Log 槽的绑定。category 是连接内绑定缓存键的一部分，不是应用服务的 DI key。

- [x] 在 `PluginLoggingTests` 使用捕获 state 和作用域的宿主 provider。让插件本地的 `ILogger<PrivateExporter>` 用相同类别记录两次，断言 `Assert.Equal(1, categoryBindings)`，模板为 `Exported {Report} at {Count}`，Count 的类型为 Int32。核对原顺序、级别、EventId.Id/Name、异常原类型名/消息/堆栈、嵌套日志作用域及宿主过滤。显式导入而宿主未开放时，首次解析记录器报缺少服务。命令插件未声明日志时绑定计数为 0。
- [x] 运行 `dotnet test tests/SuperCli.PluginTests --filter FullyQualifiedName~PluginLoggingTests`，预期宿主 provider 收不到事件。
- [x] 在插件 DI 中提供本地 `ILoggerFactory` 和标准 `Logger<T>`，在本地求 category、运行 formatter、提取模板及异常。用有类型标签的字段数组传递结构化值。null、string 和任务 2 的基础标量保留类型，其他值在插件内格式化为文本。宿主重建有序 state（含一次 `{OriginalFormat}`）、消息 formatter 及保存原异常信息的本地异常表示。调用 ILogger.IsEnabled 使用宿主过滤。连接内同类别只绑定一次。
- [x] 以插件本地异步上下文管理 BeginScope，逐条记录捕获快照，宿主写入期间由外到内重建 scope，结束逆序释放。测试并发工作循环的类别可共享、scope 不串线。释放连接清空类别绑定。复跑任务测试，通过后提交 `feat: forward structured plugin logs through host logging`。

### 任务 8 · 用独立发布物验收常驻宿主、命令和下游升级

**文件**　扩展 `fixtures/Verify-PublishedPlugins.ps1`、`test/PluginPackageTests.cs` 和 `test/PublishedPluginFixture.cs`。修改 `fixtures/Host/{Program.cs,Host.csproj}`，引用共享契约并为 B 的命令注册宿主状态。在 `fixtures/` 新建 `ServiceContracts/{ServiceContracts.csproj,Contracts.cs}`、`WorkerHost/{WorkerHost.csproj,Program.cs}`、`ExporterA/{ExporterA.csproj,Services.cs}`、`ExporterB/{ExporterB.csproj,Services.cs}`。更新 `README.md`、`skill/supercli/references/di.md`、`skill/supercli-plugin-sdk/SKILL.md` 的宿主与插件示例。保留现有 Host、MathExtras、Stats 和 Send-TestCtrlC.py 命令验收。

**接口**　WorkerHost 无 `[Command]`，通过 `ChannelReader<string>` 处理两份工作，整个 fixture 仅使用 Build、CreateAsyncScope 和正常 DI。ExporterA 的 `commands: []`，ExporterB 还包含一个通过构造函数注入宿主服务的命令。应用与插件只各自引用相同的纯契约项目及本端候选包。fixture 以结构化输出或退出码报告下列断言，PowerShell 解析并失败即停。

- [x] 先把下表断言加入脚本和独立包测试。执行 `pwsh -NoProfile -File tests/PluginFixtures/Verify-PublishedPlugins.ps1 -Rid win-x64`，预期新增 fixture 或新场景缺失时失败。
- [x] 扩展现有临时 feed 和 New-Consumer 布局，保持各项目的独立还原/发布目录，为项目引用保留相邻的 ServiceContracts。每轮给两个候选包相同唯一版本，各 pack 一次，立即记录 SHA-256。使用临时 NUGET_PACKAGES 及 NuGet.Config 的 packageSourceMapping，把精确包 ID `SuperCli`、`SuperCli.PluginSdk` 指向本地源，其余依赖允许从配置的依赖源还原。检查各消费者 project.assets.json 的实际版本。包测试使用自己的隔离轮次。
- [x] 首先发布并运行 WorkerHost、原有命令宿主的 AOT/托管版本，记录安装前宿主二进制哈希。然后分别独立发布 A、B、纯命令插件。安装只复制插件发布目录中的原生发布物、配套清单及必要原生依赖。托管宿主复用原样插件。每次安装后重启宿主。在同一轮进程中运行需要验证共享状态和顺序的断言。
- [x] 将运行用到的 `dotnet --info`、RID、实际 pack/restore/publish 命令、包哈希、安装前后宿主哈希、每次编译和运行的 stdout/stderr/退出码写到现有临时证据目录。给每个 AOT 发布启用下列参数。检查完整链接和 ILC 日志中无裁剪/AOT 警告。应用代码和 fixture 禁用反射 JSON 回退。托管宿主使用 `-p:PublishAot=false --self-contained false`，同样关闭 JSON 反射回退。
- [x] 更新英文升级指引及可运行样例。列出升级两个匹配包、同 RID 分别 publish、成对替换库与清单、重启宿主的顺序。示范双向注册、键、纯服务插件、无命令循环和释放。未升级的纯命令插件也要重新发布。运行以下完整命令和已有文档示例，通过后提交 `test: verify independently published typed plugin services`。

| 场景 | 通过条件 |
| --- | --- |
| 后装与多实现 | 未安装时集合为空或只有本地项，缺少单项抛 DI 错误。安装后 A、B 依 ordinal 得到计数 1、2，宿主直接读取 2。不同键、同键多实现、同一提供方不同导出名分别验证单项、集合及调用目标。B 的命令能注入同一宿主服务。 |
| 常驻与延迟加载 | 两轮报表全程没有 RunAsync，scope 创建及解析/枚举真实代理后，在进程模块列表或测试加载探针中对应模块仍未出现。首次调用后出现。任务内 scoped 身份相同，任务间不同，各释放一次。应用单例身份相同。停止收取新任务后，正在处理的异步任务正确完成或协作取消，进程正常退出。 |
| 失效和隔离 | 同进程中两个应用连接同一库，插件单例独立。关闭一个应用后另一个继续成功。根单例的独立在途调用、配对作用域的嵌套回调、并发绑定、过期代理分别复查任务 5–6 的计数。 |
| 业务数据与日志 | 两侧独立构建，属性、重载、UTF-8/null/空串/内嵌 NUL、DTO 数组、异步结果往返值相等。换用同契约 ID 但修改内层 DTO 的独立插件，在业务执行前收到绑定错误。捕获第三方私有类别、类型化字段、模板、级别、EventId、异常、作用域、过滤以及一次类别绑定。 |
| 纯命令及错误时机 | 旧清单整批拒绝，已有注册继续工作。新清单+坏库能 Build、看根帮助及插件命令帮助、查版本、运行无关命令。首次使用该库给出英文错误。分别验证缺少 connect 符号、catalogId 不匹配。正常命令输出、业务退出码 23、Ctrl+C 退出 130。 |
| 发布隔离与严格 AOT | 先发宿主再发插件，所有产物同 RID。两包哈希可追溯，安装前后所有受测宿主可执行文件及托管入口 DLL 的 SHA-256 相同，AOT 和托管宿主都通过上述行为矩阵。 |

从仓库根目录运行。现有 CliRunner 固定查找 `bin/Debug/net10.0/SuperCli.Demo.exe`，先构建 Debug 供集成测试使用。独立发布统一使用 Release。脚本负责调用每个独立项目的 publish 并执行发布目录中的程序。

```powershell
dotnet build SuperCli.slnx -c Debug
dotnet test SuperCli.slnx -c Debug --no-build
pwsh -NoProfile -File tests/PluginFixtures/Verify-PublishedPlugins.ps1 -Rid win-x64
```

脚本中的 AOT 发布命令形状如下，变量分别取本轮独立消费者的项目文件、RID 和输出目录。宿主与每个插件各执行一次。预期测试全部通过、脚本打印 `PASS win-x64` 并报告证据路径。

```powershell
dotnet publish $project -c Release -r $rid -o $outputDir -p:PublishAot=true -p:PublishTrimmed=true -p:EnableAotAnalyzer=true -p:EnableTrimAnalyzer=true -p:ILLinkTreatWarningsAsErrors=true -p:IlcTreatWarningsAsErrors=true -p:JsonSerializerIsReflectionEnabledByDefault=false
```
