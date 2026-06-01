using System.Collections.Generic;
using Microsoft.CodeAnalysis;

namespace EasyDependencyInjection.SourceGenerator;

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
    public string Type { get; set; } = "";
    public bool HasFromServices { get; set; }
    public bool HasDefaultValue { get; set; }
    public string? DefaultValueExpr { get; set; }
}

public sealed class PropertyInjectionModel
{
    public string Name { get; set; } = "";
    public string Type { get; set; } = "";
    public bool HasSetter { get; set; }
}
