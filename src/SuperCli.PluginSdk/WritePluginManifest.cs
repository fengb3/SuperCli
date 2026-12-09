using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using Microsoft.Build.Framework;
using SuperCli.Exceptions;
using SuperCli.Plugins;

namespace SuperCli.PluginSdk;

public sealed class WritePluginManifest : Microsoft.Build.Utilities.Task
{
    private const string CatalogKey = "SuperCli.PluginCatalog.v2";

    [Required] public string ManagedAssembly { get; set; } = "";
    [Required] public string RuntimeIdentifier { get; set; } = "";
    [Required] public string NativeBinary { get; set; } = "";
    [Required] public string PublishDirectory { get; set; } = "";

    public override bool Execute()
    {
        try
        {
            var library = Path.GetFileName(NativeBinary);
            var published = Path.Combine(PublishDirectory, library);
            if (!File.Exists(published))
                throw new InvalidDataException($"Published native library '{published}' does not exist.");

            using var stream = File.OpenRead(ManagedAssembly);
            using var pe = new PEReader(stream);
            using var document = ReadCatalog(pe.GetMetadataReader());
            var catalog = document.RootElement;
            PluginManifest.ValidateCatalog(catalog, ManagedAssembly, RuntimeIdentifier, library);

            var manifest = Path.ChangeExtension(published, ".supercli.json");
            var temporary = manifest + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var output = File.Create(temporary))
                using (var writer = new Utf8JsonWriter(output, new JsonWriterOptions { Indented = true }))
                {
                    writer.WriteStartObject();
                    foreach (var property in catalog.EnumerateObject())
                        if (!property.NameEquals("rid") && !property.NameEquals("library"))
                            property.WriteTo(writer);
                    writer.WriteString("rid", RuntimeIdentifier);
                    writer.WriteString("library", library);
                    writer.WriteEndObject();
                }
                File.Move(temporary, manifest, overwrite: true);
            }
            finally
            {
                File.Delete(temporary);
            }
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                                      BadImageFormatException or InvalidOperationException or JsonException or InvalidDataException
                                      or PluginConfigurationException or ArgumentException)
        {
            var reason = error switch
            {
                InvalidDataException => error.Message,
                PluginConfigurationException => $"Invalid v2 plugin catalog. {error.Message}",
                JsonException => "Invalid plugin catalog JSON.",
                ArgumentException or InvalidOperationException => "Invalid v2 plugin catalog.",
                BadImageFormatException => "Invalid managed assembly metadata.",
                UnauthorizedAccessException => "Access to the assembly or publish directory was denied.",
                _ => $"Could not read the assembly or write to '{PublishDirectory}'."
            };
            Log.LogError($"Could not write plugin manifest from '{ManagedAssembly}': {reason}");
            return false;
        }
    }

    private static JsonDocument ReadCatalog(MetadataReader metadata)
    {
        string? json = null;
        foreach (var handle in metadata.GetAssemblyDefinition().GetCustomAttributes())
        {
            var attribute = metadata.GetCustomAttribute(handle);
            if (attribute.Constructor.Kind != HandleKind.MemberReference) continue;
            var constructor = metadata.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
            if (constructor.Parent.Kind != HandleKind.TypeReference) continue;
            var type = metadata.GetTypeReference((TypeReferenceHandle)constructor.Parent);
            if (!metadata.StringComparer.Equals(type.Namespace, "System.Reflection") ||
                !metadata.StringComparer.Equals(type.Name, "AssemblyMetadataAttribute")) continue;

            var value = metadata.GetBlobReader(attribute.Value);
            if (value.ReadUInt16() != 1) throw new InvalidDataException("Invalid assembly metadata attribute.");
            if (value.ReadSerializedString() != CatalogKey) continue;
            if (json != null) throw new InvalidDataException($"Duplicate '{CatalogKey}' assembly metadata.");
            json = value.ReadSerializedString() ?? throw new InvalidDataException("The plugin catalog is empty.");
        }

        if (json == null) throw new InvalidDataException($"Missing '{CatalogKey}' assembly metadata.");
        return JsonDocument.Parse(json, new JsonDocumentOptions { AllowDuplicateProperties = false });
    }
}
