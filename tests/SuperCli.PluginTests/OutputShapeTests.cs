using Microsoft.CodeAnalysis;
using SuperCli.SourceGenerator;

namespace SuperCli.PluginTests;

public sealed class OutputShapeTests
{
    private static (OutputShapes Shapes, OutputShape Root, List<Diagnostic> Errors) Analyze(string source)
    {
        var compilation = new GeneratorFixture(["""
            #nullable enable
            using System.Collections.Generic;
            using System.Text.Json;
            using System.Text.Json.Serialization;
            """ + "\n" + source]).Compilation;
        var errors = new List<Diagnostic>();
        var shapes = new OutputShapes(errors.Add);
        var root = shapes.Get(compilation.GetTypeByMetadataName("Commands")!
            .GetMembers("Run").OfType<IMethodSymbol>().Single().ReturnType);
        return (shapes, root, errors);
    }

    [Fact]
    public void DiscoversOnlyExplicitSubtypesInsideStreamsAndPreservesInheritedProperties()
    {
        var (shapes, root, errors) = Analyze("""
            public class Commands { public IAsyncEnumerable<Event> Run() => throw new System.Exception(); }
            [JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
            [JsonDerivedType(typeof(A.Result), "done")]
            [JsonDerivedType(typeof(B.Result), 1)]
            [JsonDerivedType(typeof(Pulse))]
            public abstract record Event(int Sequence);
            namespace A { public sealed record Result(int Sequence, JsonElement Data) : Event(Sequence); }
            namespace B { public sealed record Result(int Sequence, string Text) : Event(Sequence); }
            public sealed record Pulse(int Sequence) : Event(Sequence);
            public sealed record Hidden(int Sequence, string Secret) : Event(Sequence);
            """);

        Assert.Empty(errors);
        Assert.Equal(OutputShapeKind.Stream, root.Kind);
        var model = root.Element!;
        Assert.Equal("kind", model.DiscriminatorName);
        Assert.Equal(new object?[] { "done", 1, null }, model.Derived.Select(d => d.Discriminator));
        var first = model.Derived[0].Shape;
        Assert.Equal("global::A.Result", first.TypeName);
        Assert.Equal("global::B.Result", model.Derived[1].Shape.TypeName);
        Assert.Single(first.Members, m => m.Name == "Sequence");
        Assert.Equal(OutputShapeKind.RawJson, first.Members.Single(m => m.Name == "Data").Shape.Kind);
        Assert.DoesNotContain(shapes.All, s => s.Name == "Hidden");
        Assert.Equal(Enumerable.Range(0, shapes.All.Count), shapes.All.Select(s => s.Id));
    }

    [Fact]
    public void RetainsDeclaredInterfaceAndReusesShapesAcrossNestedCollectionsAndCycles()
    {
        var (shapes, root, errors) = Analyze("""
            public class Commands { public Container Run() => throw new System.Exception(); }
            public interface IIdentity { int Id { get; } }
            [JsonDerivedType(typeof(Leaf), 3)]
            public interface INode : IIdentity { string @event { get; } }
            public sealed record Leaf(int Id, string @event, INode? Next) : INode;
            public record Container(List<INode?> Nodes, INode[] More, int?[] Values, IIdentity View);
            """);

        Assert.Empty(errors);
        var node = root.Members[0].Shape.Element!;
        Assert.Equal(OutputShapeKind.Collection, root.Members[0].Shape.Kind);
        Assert.Equal("global::System.Collections.Generic.List<global::INode>", root.Members[0].Shape.TypeName);
        Assert.Same(node, root.Members[1].Shape.Element);
        Assert.Equal("v.@event", node.Members.Single(m => m.Name == "event").Access);
        Assert.Single(node.Members, m => m.Name == "Id");
        Assert.Equal("$type", node.DiscriminatorName);
        var leaf = Assert.Single(node.Derived).Shape;
        Assert.Same(node, leaf.Members.Single(m => m.Name == "Next").Shape);
        var nullable = root.Members[2].Shape.Element!;
        Assert.Equal(OutputShapeKind.Nullable, nullable.Kind);
        Assert.Same(node.Members.Single(m => m.Name == "Id").Shape, nullable.Element);
        var view = root.Members[3].Shape;
        Assert.Empty(view.Derived);
        Assert.Equal("Id", Assert.Single(view.Members).Name);
        Assert.Single(shapes.All, s => s.Name == "INode");
    }

    [Fact]
    public void UnwrapsRepeatedGenericDefinitionsAndPreservesDictionaryElementTypes()
    {
        var (_, dictionary, errors) = Analyze("""
            public class Commands { public Dictionary<string, Box<Box<int>>> Run() => new(); }
            public record Box<T>(T Value);
            """);
        Assert.Empty(errors);
        Assert.Equal(OutputShapeKind.Collection, dictionary.Kind);
        var entry = dictionary.Element!;
        Assert.Equal("KeyValuePair", entry.Name);
        var box = entry.Members.Single(m => m.Name == "Value").Shape;
        Assert.Equal("global::System.Int32", Assert.Single(Assert.Single(box.Members).Shape.Members).Shape.TypeName);
    }

    [Fact]
    public void ReusingTheSameGenericMemberForDifferentModelsIsNotAGenericCycle()
    {
        var (_, _, errors) = Analyze("""
            public class Commands { public Page<Folder> Run() => new(); }
            public class Page<T> { public List<T> Items { get; } = []; }
            public record Folder(Page<Subfolder> Children);
            public record Subfolder(Page<Box<Subfolder>> Files);
            public record Box<T>(T Value);
            """);
        Assert.Empty(errors);
    }

    [Fact]
    public void ExpandingGenericReferenceIsDiagnosedInsteadOfRecursingIndefinitely()
    {
        var (_, _, errors) = Analyze("""
            public class Commands { public Node<int> Run() => new(); }
            public class Node<T> { public Node<T[]>? Next { get; set; } }
            """);
        var error = Assert.Single(errors);
        Assert.Equal("SCOUT200", error.Id);
        Assert.True(error.Location.IsInSource);
    }

    [Fact]
    public void IncludesOnlyReadableInstancePropertiesAndRespectsExplicitNamesAndIgnore()
    {
        var (_, model, errors) = Analyze("""
            public class Commands { public Packet Run() => new(); }
            public class Base { public virtual int Count => 0; }
            public class Packet : Base
            {
                [JsonPropertyName("size-in-bytes")] public override int Count => 1;
                [JsonIgnore] public object Hidden => new();
                [JsonIgnore(Condition = JsonIgnoreCondition.Never)] public string URL => "test";
                public static string Text => "";
                public string this[int index] => "";
                public bool Flag { private get; set; }
            }
            """);

        Assert.Empty(errors);
        Assert.Equal(new[] { "size-in-bytes", "uRL" }, model.Members.Select(m => m.JsonName));
    }

    [Theory]
    [InlineData("[JsonDerivedType(typeof(string))]", "SCOUT202")]
    [InlineData("[JsonDerivedType(typeof(A), 1), JsonDerivedType(typeof(A), 2)]", "SCOUT203")]
    [InlineData("[JsonDerivedType(typeof(A), 2), JsonDerivedType(typeof(B), 2)]", "SCOUT204")]
    [InlineData("[JsonDerivedType(typeof(A), \"item\"), JsonDerivedType(typeof(B), \"item\")]", "SCOUT204")]
    [InlineData("[JsonPolymorphic(TypeDiscriminatorPropertyName = \"kind\"), JsonDerivedType(typeof(A), \"a\")]", "SCOUT205")]
    public void InvalidRegistrationsProduceSourceDiagnostics(string attributes, string id)
    {
        var (_, _, errors) = Analyze($$"""
            public class Commands { public Root Run() => new A(1); }
            {{attributes}}
            public abstract record Root;
            public sealed record A([property:JsonPropertyName("kind")] int Type) : Root;
            public sealed record B : Root;
            """);
        var error = Assert.Single(errors);
        Assert.Equal(id, error.Id);
        Assert.True(error.Location.IsInSource);
    }

    [Theory]
    [InlineData("public object Value => new();", "SCOUT200")]
    [InlineData("public System.Collections.IDictionary Values => new System.Collections.Hashtable();", "SCOUT200")]
    [InlineData("public IAsyncEnumerable<int> Items => throw new System.Exception();", "SCOUT200")]
    [InlineData("public int X => 1; public int x => 2;", "SCOUT201")]
    public void RejectsUnrepresentableMembers(string members, string id)
    {
        var (_, _, errors) = Analyze($$"""
            public class Commands { public Model Run() => new(); }
            public class Model { {{members}} }
            """);
        Assert.Equal(id, Assert.Single(errors).Id);
    }

    [Fact]
    public void ReportsInheritedDiscriminatorCollisionOnceAcrossOutputFormats()
    {
        var fixture = new GeneratorFixture(["""
            using System.Text.Json.Serialization;
            using SuperCli.Attributes;
            [Command("events")] public class Commands
            {
                [Command("run")] public Root Run() => new Item();
            }
            [JsonDerivedType(typeof(Item), 1)]
            public abstract class Root { [JsonPropertyName("$type")] public int Id => 1; }
            public sealed class Item : Root { }
            """]);
        var error = Assert.Single(fixture.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Equal("SCOUT205", error.Id);
        Assert.True(error.Location.IsInSource);
    }
}
