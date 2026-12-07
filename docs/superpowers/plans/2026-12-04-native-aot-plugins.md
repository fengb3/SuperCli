# SuperCli 运行时插件实现计划

> **执行者**　审阅通过后，按任务使用 `superpowers:subagent-driven-development`（逐任务实现和评审）或 `superpowers:executing-plans`（当前会话顺序实现）。下方复选框记录实际完成情况。

**目标**　先发布宿主，再向指定目录放入独立发布的同 RID 插件。原宿主在下次启动时能显示并执行新增命令。

**架构**　生成器从现有命令模型同时生成帮助元数据和本地叶子入口。调用 `LoadPlugin` 的 builder 在 `Build()` 合并宿主目录与已登记清单，帮助和分发使用同一棵树。执行插件叶子时，普通 .NET 与 Native AOT 宿主都通过同一个 C ABI 把参数交给插件自己的生成管线。

**技术栈**　现有 `net10.0` 运行时、`netstandard2.0` Roslyn 增量生成器、Microsoft.Extensions.DependencyInjection、System.Text.Json、MSBuild、PEReader、Native AOT、xUnit 和 PowerShell 7。

**设计依据**　分支 `codex/native-aot-plugin-design`，初稿 `276b726`，英文诊断修订 `7a63bb2`。[运行时插件设计](../specs/2026-12-04-native-aot-plugins-design.md)

## 全局约束

- 公开入口为 `CliApplicationBuilder LoadPlugin(string path)`。宿主指定信任目录，插件在宿主进程内执行，安装和更新在下次启动生效。
- `schemaVersion = 1`、`abiVersion = 1`。唯一的 SuperCli 导出是 `supercli_execute_v1`。入口和取消回调均为 `cdecl`，整数为有符号 32 位。库句柄保留至进程结束。[Native AOT 共享库](https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot/libraries)
- 命令路径按段、区分大小写匹配，显示按段 ordinal 排序。用户输入、方法名、插件 ID、文件路径和作者的帮助文本保留原值。
- 框架异常、stderr、源生成器和 SDK 编译与发布的错误或警告统一使用英文，包括 `zh-CN`。业务显式抛出的 `CommandExitException` 消息和退出码按原值传递。
- 未调用 `LoadPlugin` 的宿主沿用静态帮助、分发和全局选项顺序。验证范围以实际发布运行过的 RID 为准，首轮选择 `win-x64`。

## 自检重点

| 容易漏掉的输入或时序 | 要证明的行为 | 对应任务 |
| --- | --- | --- |
| 一次扫描中，合法清单排在损坏清单前 | 本次零登记，前一次成功的插件仍可用，修复后可重试 | 1、8 |
| 两个来源以相反顺序注册叶子及其后代，安装路径含中文 | 两种顺序均给出冲突节点和双方英文来源，路径原样保留 | 2 |
| 必填全局项缺失，同时请求帮助、版本、未知路径或传错格式 | 分开验证 stdout、stderr 和退出码，解析错误仍优先 | 7 |
| 有效清单配损坏的库、缺少导出的库或另一版插件 | 帮助和内置命令可用，执行目标插件才报一次相应错误 | 6、8 |
| 异步插件在取消回调进行中返回，随后同一进程再次调用 | 先等回调退出再释放宿主调用状态，每次使用新的 token 和作用域 | 4、6、8 |

## 文件与验证入口

| 位置 | 现状与职责 |
| --- | --- |
| `src/SuperCli/` | 当前 `CliApplicationBuilder.cs` 只持有 `Services`。在运行时库放清单、合并树和原生调用代码，供所有宿主复用。 |
| `src/SuperCli.SourceGenerator/` | `CommandGenerator.cs` 分别驱动帮助、dispatch、builder、参数、过滤器和输出生成。保留已有静态 emitters，增加目录和插件入口。 |
| `src/SuperCli.PluginSdk/`（新增） | 插件作者引用的 NuGet 包，含模式设置和发布任务。读取编译后的元数据，补全平台字段。 |
| [插件 SDK 开发 skill](../../../skill/supercli-plugin-sdk/SKILL.md) | 插件作者指南，包含独立类库、SDK 生成的部署文件和原宿主验收示例。任务 5 将它装入 SDK 包并验证安装，任务 8 用已发布宿主验证指南示例。 |
| `tests/SuperCli.PluginTests/`、`tests/PluginFixtures/`（新增） | 前者用 xUnit 测协议、生成结果和生命周期，后者作为独立 NuGet 消费者，在真实发布目录验收。 |
| `tests/SuperCli.IntegrationTests/` | 已有 `CliRunner` 固定运行 `demo/SuperCli.Demo/bin/Debug/net10.0/SuperCli.Demo.exe`。在 Windows 根目录先构建 Debug，再运行这组测试。 |

下文的命令从仓库根目录运行。PowerShell 会话先设置以下变量。首次执行任务 1 时创建 `$pt` 指向的测试项目。从空临时目录或唯一版本生成测试包，防止 NuGet 命中上一次的包。

```powershell
$pt = 'tests/SuperCli.PluginTests/SuperCli.PluginTests.csproj'
$legacy = 'tests/SuperCli.IntegrationTests/SuperCli.IntegrationTests.csproj'
dotnet build SuperCli.slnx -c Debug
dotnet test $legacy -c Debug --no-build
```

真实发布步骤需要对应 RID 的 Native AOT 链接工具。首轮 Windows 环境使用含 MSVC x64 C++ 工具和 Windows SDK 的构建机。

基线预期为 Demo 构建成功，现有帮助、版本、参数、过滤器、输出和错误处理测试全部通过。每项任务先运行指定的失败用例，实施后重跑相同命令，确认实际执行了该类测试且失败数为零。每项结束仅暂存该项文件，再执行给出的本地提交命令。

### 任务 1　按调用原子登记清单

**文件**　修改 `src/SuperCli/CliApplicationBuilder.cs`、`SuperCli.slnx`。新增 `src/SuperCli/Plugins/PluginManifest.cs`、`PluginRegistry.cs`（同目录）、`src/SuperCli/Exceptions/PluginConfigurationException.cs`、`tests/SuperCli.PluginTests/SuperCli.PluginTests.csproj` 和同目录 `PluginRegistryTests.cs`。

**接口**　builder 返回自身。运行时内部 `void PluginRegistry.Load(string path)` 与 `PluginRegistration[] Snapshot()`。每条登记保留规范化清单路径、入口绝对路径和已验证的 `PluginManifest`。测试程序集通过在 `src/SuperCli/SuperCli.csproj` 声明的 `InternalsVisibleTo` 读取快照。

- [x] 在独立临时目录写清单和占位库。测试目录自身、直接子目录、忽略孙目录、单清单、单库、相对于调用时工作目录的路径、空目录、同文件以三种方式重复加载。断言 `Assert.Same(builder, builder.LoadPlugin(dir))`。在 `BatchFailurePreservesPreviousSnapshot` 中先登记 A，再扫描 B 加坏 C，断言异常含 C 路径、快照 ID 仍为 `["A"]`，修复后为 `["A","B","C"]`（比较前排序）。
- [x] 创建引用运行时项目的 xUnit 测试项目并加入 solution。运行 `dotnet test $pt --filter FullyQualifiedName~PluginRegistryTests`，确认因缺少登记接口而失败。
- [x] 定义 v1 字段 `schemaVersion, abiVersion, id, rid, library, catalogId, groups, commands`。组记录 `path, summary`，叶子记录 `path, summary, example, parameters`。参数含 `name, kind, type, required, isFlag, shortName?, default?, description`，保持声明顺序。`kind` 为 `argument` 或 `option`，位置参数也保留可绑定的 `--name`。缺省的说明和示例取空字符串，缺省的组与参数取空数组，`commands` 必须是数组。用 `JsonDocument` 显式读取字段，验证必需字段、非空路径段、已知版本、当前进程 RID（用 `RuntimeInformation.RuntimeIdentifier` 对照）和入口存在。两类目录分隔符、绝对路径、盘符及 `.`、`..` 一律不能作为 `library` 文件名。单库 `X.dll` / `X.so` / `X.dylib` 对应相邻的 `X.supercli.json`，还须核对声明的库路径。
- [x] 先读验证临时批次，再一次性合入登记表，成功的空扫描也记录“已启用”。按完整清单路径幂等，Windows 路径用 ordinal 忽略大小写，命令段保留大小写。参数化验证不存在、残缺 JSON、空 ID、错误 RID、版本不兼容、入口越界、缺库和单库指向另一入口。重跑本任务测试，预期尝试每个无效输入都得到含来源的英文配置异常。
- [x] `git commit -m "feat: register validated plugin manifests atomically"`

### 任务 2　冻结带来源的命令树并渲染帮助

**文件**　新增 `src/SuperCli/Plugins/CommandCatalog.cs`、`PluginCommandTree.cs`、`PluginHelp.cs` 和 `tests/SuperCli.PluginTests/PluginCommandTreeTests.cs`。修改 `src/SuperCli/CliApplicationBuilder.cs`，复用任务 1 的清单模型。

**接口**　提供给消费方生成代码的 `PluginCommandTree? CreatePluginTree(Func<HostCommandCatalog> createHostCatalog)` 放在 builder 上，用 `EditorBrowsable(Never)` 标识框架桥接 API。未启用时直接返回 null。启用时才调用目录工厂。`HostCommandCatalog` 携带根说明、版本、宿主全局项（长短名及帮助）、组、叶子。宿主叶子另带方法显示名及 `Func<IServiceProvider, CommandExecuteContext, Task<int>>`。树提供 `CommandRoute Route(string[] args)` 和 `string RenderHelp(CommandRoute route)`。`CommandRoute.Kind` 为 `Help / Version / Unknown / Local / Plugin`，并保存对应节点及未知词（如有）。构建后的树独立于 builder 后续登记。

- [x] 建立宿主 `calc add`、插件 MathExtras 的 `calc average`、Stats 的 `calc stats min`。断言根命令行依次为 `calc add, calc average, calc stats min`，`calc` 的直属项为 `add, average, stats`。叶子有用法、参数、默认值、示例和中文说明。调换登记顺序，断言帮助逐字相等。增加 `calc A` 和 `calc a`，验证可分别匹配和排序。
- [x] 运行 `dotnet test $pt --filter FullyQualifiedName~PluginCommandTreeTests`，预期缺少合并树或断言失败。
- [x] 按段构树，先保留所有声明和来源，再检查不同清单重复 ID、叶子重复、叶子与显式或隐式分组重叠（两种插入顺序）、插件可接受的选项拼写与宿主全局项长名或短名重复。包括位置参数的命名写法，按实际绑定器的大小写规则检测。共享分组摘要取宿主的非空摘要，否则按插件 ID ordinal 取首个非空值。根帮助遍历全部叶子，组帮助遍历直接子项，未知路径保存最近有效组。根和组只在相应路径位置识别帮助，叶子沿用现有帮助标志规则。
- [x] 在 `CurrentCulture` 和 `CurrentUICulture` 均为 `zh-CN` 时断言两个具体冲突。宿主/插件包含 `Command path conflict: 'calc add' is registered more than once.`、`Host: MyCli.CalcCommand.Add` 和 `Plugin: MathExtras (<完整中文清单路径>)`。插件/插件断言 `db backup` 和两行各自的 `Plugin:`、ID 与路径。对叶组冲突断言冲突前缀和双方来源，对重复 ID 断言两个文件，对长短名冲突断言拼写及双方。重跑本任务测试，预期全部通过。
- [x] `git commit -m "feat: merge command catalogs with source-aware help and conflicts"`

### 任务 3　从命令模型生成目录及本地叶子入口

**文件**　修改 `src/SuperCli.SourceGenerator/CommandGenerator.cs`、`CommandModel.cs`、`CommandDispatchEmitter.cs`。新增同目录 `CommandCatalogEmitter.cs` 和 `tests/SuperCli.PluginTests/CommandCatalogGeneratorTests.cs`、`GeneratorFixture.cs`。在测试项目中按仓库版本引用 Roslyn、生成器及其 EasyCodeBuilder 依赖。

**接口**　宿主生成 `GeneratedCommandCatalog.CreateHostCatalog()` 返回任务 2 的 `HostCommandCatalog`。插件模式由 `build_property.SuperCliPluginMode=true` 显式选择。ID 取 `SuperCliPluginId` 或当前编译的程序集名。插件生成 `PluginCatalog.Id`、`PluginCatalog.CatalogId`、`PluginCatalog.InvokeAsync(string[] path, IServiceProvider sp, CommandExecuteContext context)`（返回 `Task<int>`）及 `AssemblyMetadataAttribute("SuperCli.PluginCatalog.v1", catalogJson)`。

- [x] 用 `CSharpGeneratorDriver` 编译包含外层纯分组、嵌套命令、中文 XML、引号、可空默认值、位置参数、过滤器和注入 token 的小程序集。断言生成的程序集可编译。宿主叶子保留方法来源。读取程序集元数据断言路径为 `["calc","average"]`、选项顺序 `["--x","--y"]`、示例原样、注入参数未进入清单。交换语法树顺序或编译文化，指纹相等。修改帮助或参数顺序，指纹改变。
- [x] 运行 `dotnet test $pt --filter FullyQualifiedName~CommandCatalogGeneratorTests`，预期缺目录或元数据属性。
- [x] 在现有类型去重后，按每个方法投影路径段、来源、可绑定参数及帮助。另收集只含嵌套子命令的外层组的 XML 摘要（当前 `Methods.Count == 0` 会丢弃它）。为每条本地叶子绑定已有的 `CommandFiltersPipelines.LoadFiltersAndCall_*`，以同一元数据生成插件的路径索引。重复声明留给冲突检查，避免静态字段或重复 switch 标签使生成代码提前编译失败。静态宿主继续使用 `CommandDispatchEmitter`、`CommandHelpEmitter` 的原路径。
- [x] 使用固定字段顺序、按段 ordinal 排序的组和叶子、原声明顺序的参数生成规范 UTF-8 目录（含 ID，排除 RID、库文件名和指纹本身）。对这些字节求 SHA-256 小写十六进制，作为常量并写回元数据。同一份元数据供任务 5 提取。对 JSON 和生成的 C# 字面量分别转义，默认值显示采用稳定格式。加入插件含 `[GlobalOptions]`、叶子占用 `--output` 或 `--help` 等框架拼写（含帮助别名、`--version`）的带源码位置英文编译诊断。分别测宿主默认模式、SDK 模式和显式 ID。重跑本任务测试，预期合法样例编译，非法样例只按指定诊断失败。
- [x] `git commit -m "feat: generate command catalogs and local execution bindings"`

### 任务 4　生成插件导出并执行本地管线

**文件**　新增 `src/SuperCli/Plugins/PluginRequest.cs`、`PluginInvocation.cs`、`src/SuperCli.SourceGenerator/PluginExportEmitter.cs` 和 `tests/SuperCli.PluginTests/PluginInvocationTests.cs`。修改 `CommandGenerator.cs`、`CliApplicationBuilderEmitter.cs`（均在生成器目录，共用 DI 注册生成）、`src/SuperCli/SuperCli.csproj`（原生桥接允许 unsafe）。

**接口**　请求只有 `catalogId, path, args, outputFormat`。生成在插件主程序集里的入口是 `[UnmanagedCallersOnly(EntryPoint = "supercli_execute_v1", CallConvs = [typeof(CallConvCdecl)])]` 的静态方法，签名为 `int Execute(byte* request, int byteCount, delegate* unmanaged[Cdecl]<void*, int> isCancelled, void* invocation)`。生成 `SuperCli.PluginServices` 为 internal static partial class，作者可实现 `static partial void Configure(IServiceCollection services)`。

- [x] 在生成的测试插件内放一个可从托管测试调用的桥，经函数指针调用真实导出方法。用 UTF-8 请求和计数回调测错指纹、错误路径前缀、未知路径、无效 JSON、无效长度。用 `args = ["calc","echo","a b","","--tag","甲","--tag","乙"]` 验证原数组及深度 2、位置值和重复选项的现有绑定语义。用异步命令、作者注册的 scoped 服务、类/方法过滤器及插件 DTO 测执行次序、`markdown` 输出和自定义退出码。
- [x] 运行 `dotnet test $pt --filter FullyQualifiedName~PluginInvocationTests`，预期无法找到生成的导出或执行断言失败。
- [x] 插件启动时惰性建立自己的 DI 容器。按调用创建并释放 scope，`CommandExecuteContext`、使用它的 `IOutputFormatter` 采用 scoped 生命周期。设置完整 `Arguments`、`CommandName`、`CommandDepth = path.Length`、`OutputFormat`、本地 token，再调用任务 3 的叶子绑定。仅现有 `ParseArgsFilter__*` 绑定一次。入口把指针转换为有界 UTF-8 数据，同步等待异步管线完成。指纹和已知路径校验先于命令执行。
- [x] 将回调的非零值转为本地取消，执行前检查一次，执行期间轮询。在 finally 中停止并等待轮询结束再返回。测试通过同步事件令回调停在中间，确认导出尚未返回，放行后回调计数保持稳定，下一调用获得新 token、空 `Items`、默认退出码。导出捕获托管异常。参数错写英文 stderr 返回 1，`CommandExitException(23,"停")` 输出 `停` 返回 23，已请求取消的 OCE 返回 130，其他异常给出插件 ID 与命令路径并返回 1。分别检查 stdout/stderr，重跑本任务测试。
- [x] `git commit -m "feat: export the v1 plugin execution pipeline"`

### 任务 5　打包 PluginSdk，从中间程序集生成发布清单

**文件**　新增 `src/SuperCli.PluginSdk/SuperCli.PluginSdk.csproj`、`SuperCli.PluginSdk.nuspec`、`build/SuperCli.PluginSdk.props`、`build/SuperCli.PluginSdk.targets`、`WritePluginManifest.cs`（均位于该项目），以及 `tests/PluginFixtures/MathExtras/MathExtras.csproj`、`Commands.cs`、`tests/SuperCli.PluginTests/PluginPackageTests.cs`、`PublishedPluginFixture.cs`。SDK 夹具在打包和还原前以 SDK 预发布版本及本地源配置建临时消费者目录，各测试单独运行时也能获得同一组发布输入。将 SDK 项目加入 `SuperCli.slnx`。

**接口**　插件项目只引用 `SuperCli.PluginSdk`。SDK 的 nuspec 将 `SuperCli` 依赖锁定到同一精确版本，包含 compile、runtime 和 analyzers 资产。生成器及 EasyCodeBuilder 的包内来源统一为 SuperCli 的 `analyzers/dotnet/cs`。SDK 包的 `tasks/net10.0` 放 MSBuild 任务，使用构建宿主的 Microsoft.Build assemblies。`WritePluginManifest` 接收托管 IL 路径、RID、原生发布文件路径、发布目录。

- [x] 把包写入测试专用的空 feed，从此 feed 还原一个只有 SDK PackageReference 的类库。MathExtras 提供平均值、等待取消和返回指定退出码的命令，供任务 6 单独发布并运行。在 `PluginPackageTests` 中读取还原资产及编译的 Analyzer 列表，断言 SuperCli 生成器恰好一份。发布 MathExtras 后检查 `MathExtras.supercli.json` 的 UTF-8、实际 `library` 文件存在、`rid` 和编译常量的指纹一致，ID 覆盖时清单仍与实际库同主名。测试元数据缺失/损坏时任务失败，英文错误含输入文件。
- [x] 运行 `dotnet test $pt --filter FullyQualifiedName~PluginPackageTests`，预期本地 SDK 包或清单缺失。测试使用每次唯一的本地预发布版本，`dotnet pack` 时将同一版本同时传给两个包及 nuspec 的依赖。
- [x] 在 props 设置插件模式、`PublishAot=true`、`NativeLib=Shared`、`AllowUnsafeBlocks=true`，由 targets 用 `CompilerVisibleProperty` 暴露 `SuperCliPluginMode`、`SuperCliPluginId`。测试夹具先在临时副本还原依赖，再运行 `dotnet publish -c Release -r win-x64`，将 nupkg 作为唯一 SuperCli 来源。通用 .NET 依赖仍走已配置的 NuGet 源。
- [x] 在 `ComputeLinkedFilesToPublish` 改写 `@(IntermediateAssembly)` 前保存托管实现程序集路径。在 `CopyNativeBinary` 后取 `$(NativeBinary)` 的实际文件名并核对发布目录。以 `PEReader`/`MetadataReader` 定位程序集级 `System.Reflection.AssemblyMetadataAttribute`、解码指定键，补 RID 和库名，写入同主名的 `*.supercli.json`。用一个静态初始化会抛错的样例验证提取过程只读 PE，并检查重新发布会更新清单。重跑本任务测试，预期从真实 nupkg 生成可配对的两个发布文件。
- [x] 在 `PluginPackageTests` 加入 `SdkInstallsPluginAuthorSkill`，先解包断言 `build/skill/supercli-plugin-sdk/SKILL.md` 与仓库源文件逐字节一致，再构建仅引用 SDK 的临时消费者，断言项目根下 `.agents/skills/supercli-plugin-sdk/SKILL.md` 内容相同。运行 `dotnet test $pt --filter FullyQualifiedName~SdkInstallsPluginAuthorSkill`，预期先因缺少文件而失败。在 SDK 的 nuspec 打入 `skill/supercli-plugin-sdk/`，在 SDK targets 沿用宿主 skill 的安装约定，包括 `SuperCliSkillRoot`、`SuperCliInstallSkill=false` 和 `.claude/skills/supercli-plugin-sdk` 链接。重跑测试覆盖默认安装、重复构建、自定义根目录和关闭安装。
- [x] `git commit -m "feat: package the plugin SDK and emit manifests on publish"`

### 任务 6　宿主惰性加载原生库并传递调用状态

**文件**　新增 `src/SuperCli/Plugins/NativePluginExecutor.cs`、`tests/SuperCli.PluginTests/NativePluginExecutorTests.cs` 和控制台探针 `tests/PluginFixtures/AbiProbe/AbiProbe.csproj`、`Program.cs`。在 `src/SuperCli/Plugins/PluginCommandTree.cs` 接入原生执行桥，复用任务 4 的请求类型。

**接口**　`int NativePluginExecutor.Execute(PluginRegistration plugin, string[] path, string[] args, string outputFormat, CancellationToken token)`。树公开 `int ExecutePlugin(CommandRoute route, string[] args, string outputFormat, CancellationToken token)`，登记和原生指针保持在运行时程序集内部。探针通过 builder 和这个入口调用测试库，父进程用 OS 重定向读取两个运行时的 stdout/stderr。

- [x] 对任务 5 发布的库调用 `calc average --x 2 --y 4`。检查结果 0、stdout 为 `3`。用预取消和在命令启动后取消的 token 调不同调用，断言后者从异步等待中退出并返回 130。另一次正常调用返回 0。探针在一个进程内让两个调用并发通过首次加载，仅取消其中一个。断言一个缓存入口、退出码分别为 130 和 0，随后第三次调用仍成功。
- [x] 运行 `dotnet test $pt --filter FullyQualifiedName~NativePluginExecutorTests`，预期缺少原生执行器。发布物通过测试夹具以当前 RID 准备，测试应能单独运行。
- [x] 首次执行时按规范化入口路径缓存 `Lazy` 加载结果，调用 `NativeLibrary.Load`、`NativeLibrary.GetExport(handle, "supercli_execute_v1")` 后按任务 4 的 cdecl 类型调用。固定 UTF-8 缓冲直到同步返回，以调用独有的 `GCHandle` 保持 token 状态，回调只读状态、返回 0 或 1。调用的 finally 释放 GCHandle 和固定缓冲。加载成功的库由进程持有。
- [x] 分别用坏文件、缺导出的有效库（win-x64 测试可复制系统 `version.dll` 到隔离的插件目录）、与另一份有效二进制错配的清单测失败路径。加载或取符号失败由宿主以英文输出插件 ID 和来源路径并返回 1。指纹错误由插件报告自己的 ID、请求命令及错误种类。对插件已经返回的 1、23 和 130 直接透传，对 stderr 中同一错误断言只出现一次。重跑本任务测试。
- [x] `git commit -m "feat: invoke native plugins lazily with per-call cancellation"`

### 任务 7　接通 builder、运行顺序、纯插件宿主和英文诊断

**文件**　修改 `src/SuperCli.SourceGenerator/CommandGenerator.cs`、`CliApplicationBuilderEmitter.cs`、`GlobalOptionsEmitter.cs`、`CommandArgsEmitter.cs`、`src/SuperCli/build/SuperCli.targets` 和 `src/SuperCli/Plugins/PluginCommandTree.cs`。新增 `tests/SuperCli.PluginTests/PluginHostTests.cs`，复用 `GeneratorFixture.cs`。

**接口**　宿主生成的 `CreateBuilder()`、`Build(this CliApplicationBuilder builder)` 和 `Task<int> RunAsync(string[] args)` 签名保持兼容。`Build` 冻结任务 2 的树。按实际全局选项类型 `TOptions` 生成 `string[] ParseProvided(string[] args, TOptions opts)` 和 `void ValidateRequired(TOptions opts)`。静态路径的 `ParseAndStrip` 串起两步，动态路径延后调用第二步。

- [x] 编译三个宿主，分别覆盖有内置命令并加载插件、零内置命令且加载空目录、声明必填 `--profile`/短名 `-p` 的宿主。测试 `[]`、裸组、根/组/叶的 `-h`、`-?`、`--help`、根 `--version` 都返回 0。指定宿主测试版本 `1.2.3` 并断言输出。缺 profile 执行本地或插件叶子返回 1，提供 `-p dev` 后可执行。未知子命令返回 1，stderr 含原词，stdout 是最近的合并组帮助。
- [x] 运行 `dotnet test $pt --filter FullyQualifiedName~PluginHostTests`，预期空宿主无法编译或帮助受必填项阻断。
- [x] 对宿主生成分支处理零命令时的 builder、dispatcher 和帮助输出，保持插件类库走其专用模式。为包消费者暴露 `Version` 编译属性。生成代码通过运行时公开桥接调用树。无插件调用走现有静态逻辑。启用时每次调用建 scope，解析实际提供的 `--output` 与全局项，按剩余数组路由。仅执行叶子前校验必填。宿主本地叶子仍进入已有过滤器管线，插件叶子调用任务 6。启用时让解析器、命令和 formatter 解析到同一 scope 的上下文/全局项，沿用现有 Ctrl+C 订阅与 finally 退订。
- [x] 在 `zh-CN` 检查 `--output bogus --help`、缺显式选项值及无效数字的英文错误、原输入、stderr、退出码 1。审计 `CommandArgsEmitter` 的 `TryIncrementIndex`（当前末尾也返回 true）及叶子/全局数字的 `Parse`，让绑定边界将格式/溢出转换为英文参数错误。生成器的 `SCGEN001` 用固定英文模板与异常类型替代直接转发本地化异常全文。检查新旧 DiagnosticDescriptor 与 SDK 任务的错误/警告文本。测试英文框架文本与中文用户值并存。再次在同一 app 中执行，检查 profile、输出格式和取消状态按本次调用建立。重跑本任务测试及基线命令，预期静态宿主的全部既有用例继续通过。
- [x] `git commit -m "feat: route plugin-enabled hosts through the merged command tree"`

### 任务 8　用发布物验收宿主先发布、插件后安装

**文件**　新增 `tests/PluginFixtures/Host/Host.csproj`、`Program.cs`、`HostCommands.cs`、`ProfileOptions.cs`（该项目）、`tests/PluginFixtures/Stats/Stats.csproj`、`Commands.cs`（该项目）以及 `tests/PluginFixtures/Verify-PublishedPlugins.ps1`。扩展任务 5 的 MathExtras 命令。宿主只引用 SuperCli，两个插件各自只引用 PluginSdk。普通宿主与 AOT 宿主由同一 Host 源码分别发布。部署示例和信任目录、平台依赖、下次启动生效的说明写入 `README.md`。

**接口**　`pwsh -File tests/PluginFixtures/Verify-PublishedPlugins.ps1 -Rid win-x64`。脚本从本地包源构建消费者，使用每次独立的临时目录。检查每条外部命令的退出码，分别捕获 stdout/stderr，以独立进程运行每个 CLI 用例。复制消费者源码到该次临时目录，使用本次包版本、全新的 bin/obj 和发布目录。`ProcessStartInfo.ArgumentList` 原样传递空串及带空格的参数。

- [x] 先写验收脚本、Host 和能独立发布的 Stats 夹具，在 Stats 尚未提供 `calc stats min` 时运行脚本。已有的 MathExtras 仍可执行，预期失败在共享组缺少 `stats` 的断言。再为 Stats 添加该叶子。分阶段记录时间、RID、运行命令、输出、退出码和 SHA-256。
- [x] 在本次临时源码根目录设置 `$aotDir`、`$managedDir`、`$mathDir`、`$statsDir` 四个独立输出目录，分别对应两种宿主和两个插件。先打两个本地包，仅发布 Host 项目。以下命令执行成功后再创建各自的空 `plugins`，运行根帮助，断言仅有内置命令，`calc average` 尚不可用。用 `Get-FileHash -Algorithm SHA256` 分别记录 AOT 的 `Host.exe`、普通宿主的 apphost 和 `Host.dll`。

  ```powershell
  dotnet publish tests/PluginFixtures/Host/Host.csproj -c Release -r $Rid -p:PublishAot=true -o $aotDir
  dotnet publish tests/PluginFixtures/Host/Host.csproj -c Release -r $Rid -p:PublishAot=false --self-contained false -o $managedDir
  ```

- [x] **以上哈希落盘后**才执行本步骤的两条插件发布命令。各取清单、其声明的原生库及所需原生依赖，复制同一批字节到两个宿主各自的 `plugins/MathExtras`、`plugins/Stats`。整个后半程直接启动已发布的宿主。两种宿主分别执行 `calc average --x 2 --y 4`，断言 `(stdout.TrimEnd(), stderr, exitCode) == ("3", "", 0)`。核对三个哈希前后分别相等，任何差异均使脚本失败。

  ```powershell
  dotnet publish tests/PluginFixtures/MathExtras/MathExtras.csproj -c Release -r $Rid -o $mathDir
  dotnet publish tests/PluginFixtures/Stats/Stats.csproj -c Release -r $Rid -o $statsDir
  ```

- [x] 在两个真实宿主上断言三方共享 `calc` 的根/组/叶帮助、示例、未知路径、位置值与空串、异步命令、过滤器、插件专属 DTO 的 `--output markdown`、自定义退出码和参数错误。在独立部署副本以坏字节替换 MathExtras 库，根/组/叶帮助、内置 `calc add` 和 Stats 命令仍成功，执行 MathExtras 才出现英文加载错误。在中文路径的独立副本改写测试清单，构造两类重复命令。让 Host 夹具在启动时按测试环境变量设置 `CurrentCulture` 和 `CurrentUICulture` 为 `zh-CN`，在配置错误边界打印异常消息，检查任务 2 的双方标签。用 Host 项目另设 `FixturePureHost=true` 排除 `HostCommands.cs`，发布一份零内置命令的宿主。用夹具环境变量传入额外加载路径，在同一个 builder 上验证空目录、目录与单文件重复登记只出现一个叶子，以及捕获坏批次异常后仍能构建并执行先前登记的插件。
- [x] 另行以 `FixtureProfile=true` 编入 `ProfileOptions.cs`，用这份发布宿主重复任务 7 的必填项与错误优先级验收。普通样例 Host 默认排除此文件。脚本保留本次发布目录并打印可直接执行的绝对路径。在真实前台控制台运行已发布 AOT 宿主 `Host.exe calc wait`，等插件打印 `ready` 后按 Ctrl+C，记录插件观察到取消及 PowerShell 的 `$LASTEXITCODE` 为 130。记录退出码后再运行 `calc average --x 2 --y 4` 得 3。任务 4、6 的自动测试另证同进程后续调用和回调收尾。最后运行以下命令，核对每个测试类均被发现，所有测试通过、验收脚本退出 0，保存脚本输出的两个阶段哈希作为证据。真实运行通过后才在验收记录中填写哈希和退出码。

  ```powershell
  dotnet build SuperCli.slnx -c Debug
  dotnet test $legacy -c Debug --no-build
  dotnet test $pt -c Debug --no-build
  pwsh -File tests/PluginFixtures/Verify-PublishedPlugins.ps1 -Rid win-x64
  ```

- [x] `git commit -m "test: verify independently published plugins against unchanged hosts"`

## 计划自检

| 设计验收项 | 可复核的位置 |
| --- | --- |
| 两类宿主、真实同 RID、先发布宿主、独立发布插件、哈希不变 | 任务 8 的阶段顺序、两个宿主对同一份库的输出与三个哈希 |
| 插件作者拿到与 SDK 同版本的开发 skill 并能照例执行 | 任务 5 检查包内和安装后的指南。任务 8 采用指南中的 `calc average` 示例核对根与叶子帮助、实际输出及宿主哈希。 |
| 宿主与两个插件共享组，三级帮助、选项、示例及未知命令 | 任务 2 的顺序及来源测试，任务 7 的 stdout/stderr，任务 8 的真实进程 |
| 必填全局项与显式格式错误 | 任务 7 的分支断言和任务 8 的必填 profile 发布宿主 |
| 坏库、缺导出、指纹错配与惰性加载 | 任务 4 的指纹校验，任务 6 的实际调用，任务 8 的损坏部署副本 |
| 纯宿主、空目录、幂等、坏批次、版本及 RID | 任务 1 的事务、任务 7 的生成、任务 8 的再次启动 |
| 英文冲突、重复 ID、叶组冲突、选项冲突及双方来源 | 任务 1–3、5、7 的分层诊断，任务 8 的中文路径 |
| 参数边界、退出码、过滤器、DTO、异步取消与新上下文 | 任务 4、6 的同进程测试和任务 8 的管道、终端 |
| 未启用插件的兼容性 | 开头的 Debug 基线及任务 7、8 的全套回归 |

评审时以设计提交 `7a63bb2` 和本计划为一组。以上命令及哈希均是实现阶段的验收条件。

## 实施验收记录

已在本地分支 `codex/native-aot-plugin-design` 完成八个任务，最终实现提交为 `5208786`。Debug 构建通过。既有集成测试 60 项、插件测试 129 项全部通过，零跳过。构建基线已有三个 C# 编译器警告（CS9113 一处、CS8618 两处）。

2026-12-04 在 Windows x64 使用全新本地包源和独立消费者目录验收。先发布普通 .NET 与 Native AOT 宿主，确认空目录中找不到 `calc average`，再独立发布 `MathExtras` 和 `Stats` 并把同一批插件文件复制到两种宿主。两者执行 `calc average --x 2 --y 4` 都只向 stdout 输出 `3`，stderr 为空，退出码为 0。下列三个文件在安装前与完成验收后的 SHA-256 逐项相同。

| 发布文件 | 两次采样均得到的 SHA-256 |
| --- | --- |
| Native AOT 宿主 `Host.exe` | `28AC592062E87AF9DB50D75090DB8AD11F93DD2E65CC8F91E2B00EA7025429EB` |
| 普通 .NET 宿主 `Host.exe` | `CB2BEC67AD1B4BD0CAD8A62718550FC1E35E3CE3BF57383D0C418BA20F9026E0` |
| 普通 .NET 宿主 `Host.dll` | `9412ED2BF9B068441E63E8B5A1ED2A123D00DA85C56B59354ECB7F0FC1F80FE3` |

损坏库仍可查看根、分组和叶子帮助。中文环境中的冲突和协议版本错误输出英文并保留原始中文路径。AOT 宿主在独立控制台收到真实 Ctrl+C 后，等待命令依次输出 `ready` 和 `cancelled`，退出码为 130，再次执行平均值命令成功。另用 SDK 安装的指南代码独立发布插件，验证了根帮助、叶子帮助和实际输出。[发布验收脚本](../../../tests/PluginFixtures/Verify-PublishedPlugins.ps1) · [插件开发 skill](../../../skill/supercli-plugin-sdk/SKILL.md)

实现时，插件项目显式设置 `<PublishAot>true</PublishAot>`，使首次 NuGet 还原就选择原生编译器。旧静态宿主继续保留省略非可空数值全局选项时使用默认值的行为，启用插件的宿主会区分缺失与显式传入的零。原生调用在宿主工作线程执行，等待插件的调用方能够立即取得 `RunAsync` 返回的任务。
