# EasyDependencyInjection — 源生成器 DI 框架设计文档

> 日期：2026-06-02
> 状态：Approved

## 概述

从 ManInBlack.AI.SourceGenerator 复刻 ServiceRegistration 模式，建立独立的源生成器 DI 框架。用户通过 Attribute 标注类，SG 在编译时自动生成 `AddAutoRegisteredServices()` 扩展方法，注册到 `Microsoft.Extensions.DependencyInjection`。

支持两种依赖注入方式：
- **服务注册**：`[ServiceRegister.*]` 标注类，自动注册到 DI 容器
- **属性/构造函数注入**：`[FromServices]` 标注属性或构造函数参数，SG 生成工厂方法，编译时解析依赖并赋值，零反射

## 1. 项目结构

```
SuperCli/src/
├── EasyDependencyInjection/                            # 运行时 Attributes 库
│   ├── EasyDependencyInjection.csproj                  # netstandard2.0, 零依赖
│   ├── ServiceRegister.cs                              # 服务注册 Attribute 定义
│   └── FromServicesAttribute.cs                        # 属性/构造函数注入 Attribute
│
└── EasyDependencyInjection.SourceGenerator/            # 源生成器
    ├── EasyDependencyInjection.SourceGenerator.csproj  # netstandard2.0 + Roslyn
    ├── ServiceRegistrationModel.cs                     # 注册数据模型
    ├── ServiceRegistrationGenerator.cs                 # IncrementalGenerator 主逻辑
    └── ServiceRegistrationEmitter.cs                   # EasyCodeBuilder 代码生成
```

两个项目作为 SuperCli 解决方案的子项目存在，设计上完全解耦，可被任何 .NET 项目独立引用。

## 2. 运行时库 — EasyDependencyInjection

### 2.1 项目配置

- 目标框架：`netstandard2.0`（兼容所有 .NET 版本）
- NuGet 依赖：无（只有 Attribute 定义）
- Nullable：enable
- ImplicitUsings：disable（netstandard2.0 不支持）

### 2.2 Attribute 定义

**ServiceRegister.cs** — 服务注册 Attribute，命名空间 `EasyDependencyInjection`：

```csharp
using System;

namespace EasyDependencyInjection;

public class ServiceRegister
{
    [AttributeUsage(AttributeTargets.Class)]
    public class TransientAttribute : Attribute;

    public class Transient
    {
        [AttributeUsage(AttributeTargets.Class)]
        public class AsAttribute<T> : Attribute;
    }

    [AttributeUsage(AttributeTargets.Class)]
    public class ScopedAttribute : Attribute;

    public class Scoped
    {
        [AttributeUsage(AttributeTargets.Class)]
        public class AsAttribute<T> : Attribute;
    }

    [AttributeUsage(AttributeTargets.Class)]
    public class SingletonAttribute : Attribute;

    public class Singleton
    {
        [AttributeUsage(AttributeTargets.Class)]
        public class AsAttribute<T> : Attribute;
    }
}
```

**FromServicesAttribute.cs** — 属性/构造函数注入：

```csharp
using System;

namespace EasyDependencyInjection;

/// <summary>
/// 标注在属性或构造函数参数上，指示该依赖从 DI 容器中解析。
/// 仅对同时标注了 [ServiceRegister.*] 的类生效。
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
public class FromServicesAttribute : Attribute;
```

### 2.3 使用方式

```csharp
// 基础注册 — 无注入依赖
[ServiceRegister.Scoped.As<IMyService>]
public class MyServiceImpl : IMyService { }

// 属性注入 — [FromServices] 标注属性
[ServiceRegister.Scoped]
public class OrderService
{
    [FromServices]
    public IProductRepository Products { get; set; } = null!;

    [FromServices]
    public ILogger<OrderService> Logger { get; set; } = null!;
}

// 构造函数 + 属性混合注入
[ServiceRegister.Transient]
public class UserController
{
    public IUserService Users { get; set; }

    [FromServices]
    public IEmailService Email { get; set; } = null!;

    // 构造函数参数标注 [FromServices]
    public UserController([FromServices] IUserService users)
    {
        Users = users;
    }
}

// Program.cs — 一行注册所有
services.AddAutoRegisteredServices();
```

## 3. 源生成器 — EasyDependencyInjection.SourceGenerator

### 3.1 项目配置

- 目标框架：`netstandard2.0`
- EnforceExtendedAnalyzerRules：true
- IsRoslynComponent：true
- LangVersion：latest
- NuGet 依赖：
  - `Microsoft.CodeAnalysis.CSharp` 4.11.0（PrivateAssets="all"）
  - `Fengb3.EasyCodeBuilder` 0.1.6（PrivateAssets="all", GeneratePathProperty=true）

### 3.2 ServiceRegistrationModel.cs

数据模型，命名空间 `EasyDependencyInjection.SourceGenerator`：

```csharp
public enum ServiceLifetime
{
    Transient,
    Scoped,
    Singleton
}

public sealed class ServiceRegistrationModel
{
    public ServiceLifetime Lifetime { get; set; }
    public string ImplementationType { get; set; } = "";
    public string? ServiceType { get; set; }
    public bool IsValidAssignment { get; set; }
    public Location? Location { get; set; }
    public List<ConstructorParameterModel> ConstructorParameters { get; set; } = [];
    public List<PropertyInjectionModel> InjectedProperties { get; set; } = [];
    public bool NeedsFactory => ConstructorParameters.Count > 0 || InjectedProperties.Count > 0;
}

public sealed class ConstructorParameterModel
{
    public string Name { get; set; } = "";
    public string Type { get; set; } = "";           // 完全限定类型名
    public bool HasFromServices { get; set; }         // 是否标注了 [FromServices]
    public bool HasDefaultValue { get; set; }
    public string? DefaultValueExpr { get; set; }
}

public sealed class PropertyInjectionModel
{
    public string Name { get; set; } = "";
    public string Type { get; set; } = "";            // 完全限定类型名
    public bool HasSetter { get; set; }
}
```

### 3.3 ServiceRegistrationGenerator.cs

`[Generator]` 标注的 `IIncrementalGenerator` 实现：

1. **SyntaxProvider** 过滤：只处理有 Attribute 的 `ClassDeclarationSyntax`
2. **Transform**：检查类上的 Attribute，匹配以下全名：
   - `EasyDependencyInjection.ServiceRegister.TransientAttribute`
   - `EasyDependencyInjection.ServiceRegister.Transient.AsAttribute`（前缀匹配）
   - `EasyDependencyInjection.ServiceRegister.ScopedAttribute`
   - `EasyDependencyInjection.ServiceRegister.Scoped.AsAttribute`（前缀匹配）
   - `EasyDependencyInjection.ServiceRegister.SingletonAttribute`
   - `EasyDependencyInjection.ServiceRegister.Singleton.AsAttribute`（前缀匹配）
3. **类型校验**：对 `.As<T>` 注册，用 `CSharpCompilation.ClassifyConversion` 校验实现类型是否可赋值给服务类型
4. **构造函数扫描**：找到类的主构造函数（参数最多的 public 构造函数），提取所有参数：
   - 检查参数是否标注 `[FromServices]`
   - 记录参数名、类型、默认值
5. **属性扫描**：扫描类中所有标注了 `[FromServices]` 的属性：
   - 记录属性名、类型
   - 校验属性有 public set 访问器
6. **诊断输出**：类型不兼容报 `EDI001`，属性无 setter 报 `EDI002`
7. **代码生成**：调用 `ServiceRegistrationEmitter.Emit()`

### 3.4 ServiceRegistrationEmitter.cs

使用 `Fengb3.EasyCodeBuilder` 生成代码：

- 生成文件名：`ServiceRegistrationExtensions.g.cs`
- 生成内容：
  - `using Microsoft.Extensions.DependencyInjection;`
  - `namespace <RootNamespace>` 下的 `internal static class ServiceRegistrationExtensions`
  - `internal static IServiceCollection AddAutoRegisteredServices(this IServiceCollection services)` 扩展方法
  - 方法内按 Lifetime 调用 `AddTransient<>()` / `AddScoped<>()` / `AddSingleton<>()`
  - **无注入依赖时**（`NeedsFactory == false`）：
    - 有 ServiceType → `AddScoped<IService, Impl>()`
    - 无 ServiceType → `AddTransient<Impl>()`
  - **有注入依赖时**（`NeedsFactory == true`）→ 生成工厂 lambda：
    ```csharp
    services.AddScoped<IService>(sp =>
    {
        var dep1 = sp.GetRequiredService<IDep1>();
        var instance = new MyImpl(dep1);
        instance.Prop1 = sp.GetRequiredService<IProp1>();
        return instance;
    });
    ```
  - 工厂 lambda 中：
    - 构造函数参数通过 `sp.GetRequiredService<T>()` 解析（仅 `[FromServices]` 标注的参数，或当类有 `[FromServices]` 属性时所有参数）
    - `[FromServices]` 属性在实例创建后通过 `sp.GetRequiredService<T>()` 赋值
  - 返回 `services`

### 3.5 生成代码示例

**无注入依赖的注册**（直接类型注册）：

```csharp
// <auto-generated/>
#nullable enable
using Microsoft.Extensions.DependencyInjection;

namespace MyApp;

internal static class ServiceRegistrationExtensions
{
    internal static IServiceCollection AddAutoRegisteredServices(
        this IServiceCollection services)
    {
        services.AddScoped<IMyService, MyServiceImpl>();
        services.AddTransient<HelperService>();
        return services;
    }
}
```

**有注入依赖的注册**（工厂 lambda）：

用户代码：
```csharp
[ServiceRegister.Scoped]
public class OrderService
{
    [FromServices]
    public IProductRepository Products { get; set; } = null!;

    [FromServices]
    public ILogger Logger { get; set; } = null!;
}
```

生成代码：
```csharp
services.AddScoped<OrderService>(sp =>
{
    var instance = new OrderService();
    instance.Products = sp.GetRequiredService<IProductRepository>();
    instance.Logger = sp.GetRequiredService<ILogger>();
    return instance;
});
```

**构造函数 + 属性混合注入**：

用户代码：
```csharp
[ServiceRegister.Transient]
public class UserController
{
    [FromServices]
    public IEmailService Email { get; set; } = null!;

    public UserController([FromServices] IUserService users)
    {
        Users = users;
    }
}
```

生成代码：
```csharp
services.AddTransient<UserController>(sp =>
{
    var users = sp.GetRequiredService<IUserService>();
    var instance = new UserController(users);
    instance.Email = sp.GetRequiredService<IEmailService>();
    return instance;
});
```

## 4. 诊断规则

| ID | 严重性 | 消息 |
|----|--------|------|
| EDI001 | Error | Type '{implementation}' does not implement or inherit from '{serviceType}' |
| EDI002 | Error | Property '{name}' on '{type}' is marked [FromServices] but has no public setter |

## 5. 过滤规则

生成器跳过以下类：
- `abstract` 类
- `static` 类
- 开放泛型类（有类型参数但无类型实参）

## 6. 与 ManInBlack 的差异

| 项目 | ManInBlack | EasyDependencyInjection |
|------|------------|------------------------|
| 命名空间 | `ManInBlack.AI.Abstraction.Attributes` | `EasyDependencyInjection` |
| 诊断 ID | `MIB001` | `EDI001`, `EDI002` |
| SG 命名空间 | `ManInBlack.AI.SourceGenerator` | `EasyDependencyInjection.SourceGenerator` |
| ToolCaller | 包含 | 不包含 |
| 属性注入 | 无 | `[FromServices]` 属性 + 构造函数参数 |
| 工厂注册 | 无 | 有注入依赖时生成工厂 lambda |
| 其他服务注册 | 完全一致 | 完全一致 |
