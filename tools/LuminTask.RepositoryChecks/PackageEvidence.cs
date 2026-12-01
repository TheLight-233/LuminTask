using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using System.Xml.Linq;

internal static class PackageEvidence
{
    private static readonly Guid SourceLink = new("cc110556-a091-4d38-9fec-25ab9a351a6a");

    internal static void Verify(string package, string symbols, string revision, string[] frameworks)
    {
        using var binaries = ZipFile.OpenRead(package);
        using var debug = ZipFile.OpenRead(symbols);
        using var nuspec = binaries.Entries.Single(entry => entry.Name.EndsWith(".nuspec", StringComparison.Ordinal)).Open();
        var metadata = XDocument.Load(nuspec).Descendants().Single(element => element.Name.LocalName == "metadata");
        var repository = metadata.Elements().Single(element => element.Name.LocalName == "repository");
        Require((string?)repository.Attribute("commit") == revision, "The package repository commit differs from the checkout.");
        var dependencies = metadata.Elements().Single(element => element.Name.LocalName == "dependencies");
        Require(dependencies.Descendants().Where(element => element.Name.LocalName == "dependency")
            .All(element => (string?)element.Attribute("id") == "System.Runtime.CompilerServices.Unsafe"),
            "The package contains an unexpected runtime dependency.");

        foreach (string framework in frameworks)
        foreach (string assembly in new[] { "LuminTask", "LuminTask.AsyncEx" })
        {
            string path = $"lib/{framework}/{assembly}";
            using var pe = new PEReader(Read(binaries, path + ".dll"));
            var assemblyMetadata = pe.GetMetadataReader();
            var definition = assemblyMetadata.GetAssemblyDefinition();
            string expectedFramework = framework.StartsWith("netstandard", StringComparison.Ordinal)
                ? ".NETStandard,Version=v" + framework["netstandard".Length..]
                : ".NETCoreApp,Version=v" + framework["net".Length..];
            Require(assemblyMetadata.GetString(definition.Name) == assembly &&
                ReadTargetFramework(assemblyMetadata, definition) == expectedFramework,
                $"{path} has the wrong assembly identity or target framework.");
            using var pdb = MetadataReaderProvider.FromPortablePdbStream(Read(debug, path + ".pdb"));
            var reader = pdb.GetMetadataReader();
            var codeView = pe.ReadDebugDirectory().Single(entry => entry.Type == DebugDirectoryEntryType.CodeView);
            var identity = new BlobContentId(reader.DebugMetadataHeader!.Id);
            Require(identity.Guid == pe.ReadCodeViewDebugDirectoryData(codeView).Guid && identity.Stamp == codeView.Stamp,
                $"{path} has mismatched symbols.");

            var sourceLink = reader.GetCustomDebugInformation(MetadataTokens.EntityHandle(TableIndex.Module, 1))
                .Select(reader.GetCustomDebugInformation)
                .Single(item => reader.GetGuid(item.Kind) == SourceLink);
            using var json = JsonDocument.Parse(reader.GetBlobBytes(sourceLink.Value));
            var mappings = json.RootElement.GetProperty("documents").EnumerateObject().ToArray();
            Require(mappings.Length != 0 && mappings.All(item =>
                Uri.TryCreate(item.Value.GetString(), UriKind.Absolute, out var uri) &&
                uri.Scheme == Uri.UriSchemeHttps && uri.AbsolutePath.Split('/').Contains(revision, StringComparer.Ordinal)),
                $"{path} has an empty or unpinned Source Link mapping.");
        }
        Console.WriteLine($"Verified package repository revision and Source Link for {frameworks.Length * 2} runtime assemblies.");
    }

    private static string? ReadTargetFramework(MetadataReader metadata, AssemblyDefinition assembly)
    {
        foreach (var handle in assembly.GetCustomAttributes())
        {
            var attribute = metadata.GetCustomAttribute(handle);
            if (attribute.Constructor.Kind != HandleKind.MemberReference) continue;
            var constructor = metadata.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
            if (constructor.Parent.Kind != HandleKind.TypeReference) continue;
            var type = metadata.GetTypeReference((TypeReferenceHandle)constructor.Parent);
            if (metadata.GetString(type.Namespace) != "System.Runtime.Versioning" ||
                metadata.GetString(type.Name) != "TargetFrameworkAttribute") continue;
            var value = metadata.GetBlobReader(attribute.Value);
            return value.ReadUInt16() == 1 ? value.ReadSerializedString() : null;
        }
        return null;
    }

    private static MemoryStream Read(ZipArchive archive, string path)
    {
        using var source = (archive.GetEntry(path) ?? throw new InvalidDataException($"Missing {path}.")).Open();
        var buffer = new MemoryStream();
        source.CopyTo(buffer);
        buffer.Position = 0;
        return buffer;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }
}
