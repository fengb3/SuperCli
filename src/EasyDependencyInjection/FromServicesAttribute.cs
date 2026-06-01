using System;

namespace EasyDependencyInjection;

/// <summary>
/// 标注在属性或构造函数参数上，指示该依赖从 DI 容器中解析。
/// 仅对同时标注了 [ServiceRegister.*] 的类生效。
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
public class FromServicesAttribute : Attribute;
