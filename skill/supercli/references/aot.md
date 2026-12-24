# Native AOT

SuperCli is designed to publish as **Native AOT** — a single self-contained native binary with fast
startup and low memory, with no runtime reflection.

## Why it works

Everything is resolved at compile time by the source generator:

- **Routing** — a prefix tree compiled into nested `switch/case` (no attribute scan at startup).
- **Argument parsing** — strongly-typed per-command args classes generated up front.
- **Serialization** — per-type writers emitted for the declared results and enabled formats.
  The generator follows nested properties, supported collections, streams and explicit subtypes.

Because every type is known statically, the trimmer never needs to preserve reflection metadata.
There are no `[RequiresUnreferencedCode]`, `[DynamicDependency]`, or `MakeGenericType` calls.

## Publish an AOT binary

Enable it in your project:

```xml
<!-- YourApp.csproj -->
<PropertyGroup>
  <PublishAot>true</PublishAot>
</PropertyGroup>
```

From your project directory, publish for a RID:

```bash
dotnet publish -c Release -r win-x64
dotnet publish -c Release -r linux-x64
```

Then run the native binary directly:

```bash
# Windows
bin/Release/net10.0/win-x64/publish/YourApp.exe server list --output markdown
# Linux
./bin/Release/net10.0/linux-x64/publish/YourApp server list --output markdown
```

> You still develop and `dotnet run` exactly as usual — `PublishAot` only changes what
> `dotnet publish` produces.

## The AOT gate

The authoritative check: the publish must succeed with **zero** `IL2026` / `IL3050` trim/AOT
warnings. Any such warning means reflection crept in somewhere and is a failure to fix before
shipping — not something to suppress with `<TrimmerRootDescriptor>` or `#pragma`.

## Keep the result type visible

Return a concrete model, a supported collection or an explicitly declared polymorphic base.
The generated command calls its result writer directly. The writer switches on the format
once and uses typed property access for the whole result, including streamed items.
For manual output, call `IOutput.WriteAsync<T>` with a type the generator can determine
at the call site. Open generic helpers cannot provide a closed set of writers.

## Why not `System.Text.Json` source generation?

`System.Text.Json` source generation (`JsonSerializerContext`) is itself a source generator. **One
source generator cannot see another generator's output** (Roslyn runs them independently), so STJ
would never observe a context that SuperCli emits. SuperCli uses `Utf8JsonWriter` directly
and reads explicit `[JsonDerivedType]` and `[JsonPolymorphic]` metadata at compile time.

## AOT-hostile things to avoid in your commands

- Reflection-based `JsonSerializer.Serialize(object, ...)` overloads (IL2026). Return the result directly.
- `typeof(T).GetProperties()` / `Activator.CreateInstance` / `MakeGenericType`.
- Reflection-based serializers (YamlDotNet, Newtonsoft with reflection, etc.).
- Runtime scans for derived types. Declare the supported variants on the base or interface.
