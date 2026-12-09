using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Extensions.DependencyInjection;
using SuperCli.SourceGenerator;

namespace SuperCli.PluginTests;

public class ServiceRegistrationTests
{
    [Fact]
    public void CollectsBoundRegistrationsFromAHelperWithoutCommands()
    {
        const string source = """
            using Microsoft.Extensions.DependencyInjection;
            using SuperCli;
            namespace Sample;

            public static class Contracts { public interface IReport { } }
            public sealed class Report : Contracts.IReport { }

            public static class Registration
            {
                private const string Pdf = "p" + "df";

                public static void Configure(IServiceCollection services)
                {
                    services.ImportService<Contracts.IReport>();
                    global::SuperCli.ServiceRegistration.ImportService<Contracts.IReport>(services);
                    services.ExportSingleton<Contracts.IReport>(sp => new Report(), Pdf, "a");
                    global::SuperCli.ServiceRegistration.ExportScoped<Contracts.IReport>(
                        name: "b", key: Pdf, services: services, resolve: sp => new Report());
                    services.ExportTransient<Contracts.IReport>(sp => new Report());
                    services.ExportScoped<Contracts.IReport>(sp => new Report(), key: "PDF");
                }
            }
            """;

        var catalog = Collect(source);
        var import = Assert.Single(catalog.Imports);
        Assert.Equal(("MathExtras", "", "Sample.Contracts+IReport"), import.ContractId);
        var exports = catalog.Exports;
        Assert.Equal(2, exports.Count(e => e.Key == "pdf"));
        Assert.Collection(exports.Where(e => e.Key == "pdf").OrderBy(e => e.Name, StringComparer.Ordinal),
            e => Assert.Equal(("a", ServiceRegistrationLifetime.Singleton), (e.Name, e.Lifetime!.Value)),
            e => Assert.Equal(("b", ServiceRegistrationLifetime.Scoped), (e.Name, e.Lifetime!.Value)));
        Assert.All(exports, e => Assert.Equal(import.ContractId, e.ContractId));
        var unkeyed = Assert.Single(exports, e => e.Key is null);
        Assert.Null(unkeyed.Name);
        Assert.Equal(ServiceRegistrationLifetime.Transient, unkeyed.Lifetime);
        Assert.Null(Assert.Single(exports, e => e.Key == "PDF").Name);
    }

    [Fact]
    public void IgnoresUnrelatedRegistrationMethodsWithTheSameNames()
    {
        const string source = """
            using Microsoft.Extensions.DependencyInjection;
            namespace Other;

            public static class ServiceRegistration
            {
                public static void ImportService<T>(this IServiceCollection services) { }
                public static void ExportSingleton<T>(this IServiceCollection services, string key) { }
            }

            public static class Registration
            {
                public static void Configure(IServiceCollection services, string key)
                {
                    services.ImportService<object>();
                    ServiceRegistration.ExportSingleton<object>(services, key);
                }
            }
            """;

        var catalog = Collect(source);
        Assert.Empty(catalog.Imports);
        Assert.Empty(catalog.Exports);
    }

    [Fact]
    public void RetainsTheOriginalResolverOnItsOwnCollectionWithoutRegisteringAnObject()
    {
        IServiceCollection services = new ServiceCollection();
        var report = new Report();
        services.AddSingleton(report);
        var resolverCalls = 0;
        Func<IServiceProvider, IReport> resolver = sp =>
        {
            resolverCalls++;
            return sp.GetRequiredService<Report>();
        };

        Assert.Same(services, services.ImportService<IReport>()
            .ImportService<IReport>()
            .ExportSingleton(resolver, key: "pdf", name: "a")
            .ExportScoped(resolver, key: "pdf", name: "b")
            .ExportTransient(resolver));

        var declarations = ServiceRegistration.GetDeclarations(services);
        Assert.Equal(typeof(IReport), Assert.Single(declarations.Imports));
        Assert.Equal(new (string?, string?, ServiceLifetime)[]
        {
            ("pdf", "a", ServiceLifetime.Singleton),
            ("pdf", "b", ServiceLifetime.Scoped),
            (null, null, ServiceLifetime.Transient)
        }, declarations.Exports.Select(e => (e.Key, e.Name, e.Lifetime)));
        Assert.All(declarations.Exports, e =>
        {
            Assert.Equal(typeof(IReport), e.Contract);
            Assert.Same(resolver, e.Resolve);
        });
        Assert.Empty(ServiceRegistration.GetDeclarations(new ServiceCollection()).Imports);
        Assert.Empty(ServiceRegistration.GetDeclarations(new ServiceCollection()).Exports);
        Assert.Equal(typeof(Report), Assert.Single(services).ServiceType);
        using var provider = services.BuildServiceProvider();
        Assert.Equal(0, resolverCalls);
        Assert.Empty(provider.GetServices<IReport>());
        Assert.Same(report, ((Func<IServiceProvider, IReport>)declarations.Exports[0].Resolve)(provider));
        Assert.Equal(1, resolverCalls);
    }

    [Theory]
    [InlineData("services.ImportService<WireLog>()", "ImportHostLogging")]
    [InlineData("services.ExportSingleton<WireLog>(_ => null!)", "ExportPluginLogging")]
    [InlineData("services.ExportScoped<WireLog>(_ => null!, key: \"wire\")", "ExportPluginLogging")]
    [InlineData("services.ExportTransient<WireLog>(_ => null!, name: \"other\")", "ExportPluginLogging")]
    public void BuiltInLogContractDiagnosticIdentifiesTheDedicatedRegistration(string call, string requiredMethod)
    {
        var source = $$"""
            using Microsoft.Extensions.DependencyInjection;
            using SuperCli;
            using WireLog = SuperCli.Plugins.Logging.IPluginLog;
            public static class Setup
            {
                public static void Configure(IServiceCollection services) => {{call}};
            }
            """;
        var error = Assert.Single(Errors(source));
        AssertAt(error, "SCGEN201", call);
        Assert.Contains(requiredMethod, error.GetMessage());
    }

    [Fact]
    public void OrdinaryRuntimeCallsRejectBuiltInLogContractBeforeChangingDeclarations()
    {
        var services = new ServiceCollection();
        var import = Assert.Throws<ArgumentException>(() => services.ImportService<Plugins.Logging.IPluginLog>());
        Assert.Contains("ImportHostLogging", import.Message);
        Action[] exports =
        [
            () => services.ExportSingleton<Plugins.Logging.IPluginLog>(_ => null!),
            () => services.ExportScoped<Plugins.Logging.IPluginLog>(_ => null!, key: "wire"),
            () => services.ExportTransient<Plugins.Logging.IPluginLog>(_ => null!, name: "other")
        ];
        foreach (var export in exports)
            Assert.Contains("ExportPluginLogging", Assert.Throws<ArgumentException>(export).Message);
        var declarations = ServiceRegistration.GetDeclarations(services);
        Assert.Empty(declarations.Imports);
        Assert.Empty(declarations.Exports);
    }

    [Fact]
    public void UserLogInterfaceWithTheSameShortNameUsesOrdinaryRegistrations()
    {
        const string source = """
            using Microsoft.Extensions.DependencyInjection;
            using SuperCli;
            namespace Domain;
            public interface IPluginLog { bool Ready(); }
            public sealed class Local : IPluginLog { public bool Ready() => true; }
            public static class Setup
            {
                public static void Configure(IServiceCollection services)
                {
                    services.ImportService<IPluginLog>();
                    services.ExportSingleton<IPluginLog>(_ => new Local(), key: "ordinary");
                }
            }
            """;
        var fixture = new GeneratorFixture([source]);
        var assembly = fixture.Emit();
        var services = new ServiceCollection();
        assembly.GetType("Domain.Setup")!.GetMethod("Configure")!.CreateDelegate<Action<IServiceCollection>>()(services);
        var declarations = ServiceRegistration.GetDeclarations(services);
        var type = assembly.GetType("Domain.IPluginLog");
        Assert.Equal(type, Assert.Single(declarations.Imports));
        var export = Assert.Single(declarations.Exports);
        Assert.Equal((type, "ordinary"), (export.Contract, export.Key));
    }

    [Fact]
    public void InvalidRuntimeDeclarationsLeaveTheCollectionUntouched()
    {
        IServiceCollection services = new ServiceCollection();
        Assert.Throws<ArgumentException>(() => services.ImportService<Report>());
        Assert.Throws<ArgumentException>(() => services.ExportSingleton<IReport>(_ => new Report(), key: ""));
        Assert.Throws<ArgumentException>(() => services.ExportScoped<IReport>(_ => new Report(), name: ""));
        Assert.Throws<ArgumentNullException>(() => services.ExportTransient<IReport>(null!));

        var declarations = ServiceRegistration.GetDeclarations(services);
        Assert.Empty(declarations.Imports);
        Assert.Empty(declarations.Exports);
        Assert.Empty(services);
    }

    [Theory]
    [InlineData("services.ImportService<T>()")]
    [InlineData("services.ImportService<int>()")]
    [InlineData("services.ImportService<Report>()")]
    [InlineData("services.ImportService<IGenericReport<>>()")]
    [InlineData("services.ImportService<IGenericReport<string>>()")]
    [InlineData("services.ImportService<Outer<string>.IReport>()")]
    [InlineData("services.ImportService<IInternalReport>()")]
    public void InvalidContractReportsAtTheRegistrationCall(string call)
    {
        var source = $$"""
            using Microsoft.Extensions.DependencyInjection;
            using SuperCli;
            public interface IGenericReport<T> { }
            public sealed class Report { }
            public class Outer<T> { public interface IReport { } }
            internal interface IInternalReport { }
            public static class Services
            {
                public static void Configure<T>(IServiceCollection services) where T : class
                    => {{call}};
            }
            """;

        AssertAt(Assert.Single(Errors(source)), "SCGEN201", call);
    }

    [Theory]
    [InlineData("typeof(ServiceRegistration).GetMethod(nameof(ServiceRegistration.ImportService))!", "ImportService")]
    [InlineData("typeof(ServiceRegistration).GetMethod(\"ExportSingleton\")!", "ExportSingleton")]
    public void ReflectedRegistrationReportsAtGenericConstruction(string methodLookup, string methodName)
    {
        var source = $$"""
            using System;
            using SuperCli;
            public static class Services
            {
                public static void Configure(Type contract)
                {
                    var method = {{methodLookup}};
                    method.MakeGenericMethod(contract);
                }
            }
            """;

        var diagnostic = Assert.Single(Errors(source));
        AssertAt(diagnostic, "SCGEN201", "method.MakeGenericMethod(contract)");
        Assert.Contains(methodName, diagnostic.GetMessage());
    }

    [Theory]
    [InlineData("typeof(ServiceRegistration).GetMethod(nameof(ServiceRegistration.ImportService))?.MakeGenericMethod(contract);",
        ".MakeGenericMethod(contract)")]
    [InlineData("""
        var method = typeof(ServiceRegistration).GetMethod(nameof(ServiceRegistration.ImportService))!;
        method.MakeGenericMethod(contract);
        method = typeof(Services).GetMethod(nameof(ImportService))!;
        """, "method.MakeGenericMethod(contract)")]
    public void ReportsReflectionThroughConditionalAccessOrBeforeAReassignment(string body, string expectedLocation)
    {
        var source = $$"""
            using System;
            using SuperCli;
            public static class Services
            {
                public static void ImportService<T>() { }

                public static void Configure(Type contract)
                {
                    {{body}}
                }
            }
            """;

        AssertAt(Assert.Single(Errors(source)), "SCGEN201", expectedLocation);
    }

    [Theory]
    [InlineData("null", true)]
    [InlineData("method = typeof(Services).GetMethod(nameof(ImportService))", false)]
    public void ReportsMultiDeclaratorReflectionWhenOtherInitializersPreserveTheMethod(string other, bool detected)
    {
        var source = $$"""
            #nullable enable
            using System;
            using System.Reflection;
            using SuperCli;
            public static class Services
            {
                public static void ImportService<T>() { }

                public static void Configure(Type contract)
                {
                    MethodInfo? method = typeof(ServiceRegistration).GetMethod(nameof(ServiceRegistration.ImportService)),
                        other = {{other}};
                    method!.MakeGenericMethod(contract);
                }
            }
            """;

        var fixture = new GeneratorFixture([source]);
        Assert.DoesNotContain(fixture.Compilation.GetDiagnostics(), d => d.Severity == DiagnosticSeverity.Error);
        var diagnostics = fixture.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error);
        if (detected)
            AssertAt(Assert.Single(diagnostics), "SCGEN201", "method!.MakeGenericMethod(contract)");
        else
            Assert.Empty(diagnostics);
    }

    [Theory]
    [InlineData("""
        method = typeof(Services).GetMethod(nameof(ImportService));
        method.MakeGenericMethod(contract);
        """)]
    [InlineData("""
        for (var i = 0; i < 2; i++)
        {
            method.MakeGenericMethod(contract);
            method = typeof(Services).GetMethod(nameof(ImportService));
        }
        """)]
    [InlineData("""
        var i = 0;
        loop:
        method.MakeGenericMethod(contract);
        method = typeof(Services).GetMethod(nameof(ImportService));
        if (++i < 2) goto loop;
        """)]
    [InlineData("""
        ReplaceMethod();
        method.MakeGenericMethod(contract);
        void ReplaceMethod() => method = typeof(Services).GetMethod(nameof(ImportService));
        """)]
    public void IgnoresReflectionWhenReassignmentMayReachTheCall(string body)
    {
        var source = $$"""
            using System;
            using SuperCli;
            public static class Services
            {
                public static void ImportService<T>() { }

                public static void Configure(Type contract)
                {
                    var method = typeof(ServiceRegistration).GetMethod(nameof(ServiceRegistration.ImportService));
                    {{body}}
                }
            }
            """;

        Assert.Empty(Errors(source));
    }

    [Theory]
    [InlineData("key", "variable")]
    [InlineData("name", "variable")]
    [InlineData("key", "\"\"")]
    [InlineData("name", "null")]
    public void InvalidExportArgumentReportsAtItsValue(string parameter, string value)
    {
        var source = $$"""
            using Microsoft.Extensions.DependencyInjection;
            using SuperCli;
            public interface IReport { }
            public static class Services
            {
                public static void Configure(IServiceCollection services, string variable)
                    => services.ExportScoped<IReport>({{parameter}}: {{value}}, resolve: sp => null);
            }
            """;

        var diagnostic = Assert.Single(Errors(source));
        AssertAt(diagnostic, "SCGEN202", value);
        Assert.Contains($"'{parameter}'", diagnostic.GetMessage());
    }

    [Fact]
    public void DynamicExportKeyReportsAtItsValue()
    {
        const string source = """
            using System;
            using Microsoft.Extensions.DependencyInjection;
            using SuperCli;
            public interface IReport { }
            public static class Services
            {
                public static void Configure(IServiceCollection services, Func<IServiceProvider, IReport> resolve, dynamic key)
                    => ServiceRegistration.ExportScoped<IReport>(services, resolve, key: key);
            }
            """;

        AssertAt(Assert.Single(Errors(source)), "SCGEN202", "key");
    }

    [Theory]
    [InlineData(", name: \"pdf-output\"", ", name: \"pdf-output\"", true)]
    [InlineData(", name: \"pdf-output\"", "", false)]
    public void ConflictingExportsReportAtTheDeclarations(string firstName, string secondName, bool bothConflict)
    {
        var first = $"services.ExportSingleton<IReport>(sp => null, key: \"pdf\"{firstName})";
        var second = $"services.ExportTransient<IReport>(sp => null, key: \"pdf\"{secondName})";
        var source = $$"""
            using Microsoft.Extensions.DependencyInjection;
            using SuperCli;
            public interface IReport { }
            public static class Services
            {
                public static void Configure(IServiceCollection services)
                {
                    {{first}};
                    {{second}};
                }
            }
            """;

        var diagnostics = Errors(source).OrderBy(d => d.Location.SourceSpan.Start).ToArray();
        if (bothConflict)
            Assert.Collection(diagnostics, d => AssertAt(d, "SCGEN203", first), d => AssertAt(d, "SCGEN203", second));
        else
            AssertAt(Assert.Single(diagnostics), "SCGEN203", second);
    }

    private static IEnumerable<Diagnostic> Errors(string source) =>
        new GeneratorFixture([source]).Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error);

    private static ServiceRegistrationCatalog Collect(string source)
    {
        var fixture = new GeneratorFixture([source]);
        Assert.DoesNotContain(fixture.Diagnostics.Concat(fixture.Compilation.GetDiagnostics()),
            d => d.Severity == DiagnosticSeverity.Error);
        var tree = fixture.Compilation.SyntaxTrees.First(t => t.FilePath == "Commands0.cs");
        var model = fixture.Compilation.GetSemanticModel(tree);
        return ServiceRegistrationScanner.Collect(tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Select(call => ServiceRegistrationScanner.ReadCall(call, model, default)));
    }

    private static void AssertAt(Diagnostic diagnostic, string id, string source)
    {
        Assert.Equal(id, diagnostic.Id);
        Assert.Equal("Commands0.cs", diagnostic.Location.SourceTree?.FilePath);
        Assert.Equal(source, diagnostic.Location.SourceTree!.GetText().ToString(diagnostic.Location.SourceSpan));
    }

    public interface IReport;
    private sealed class Report : IReport;
}
