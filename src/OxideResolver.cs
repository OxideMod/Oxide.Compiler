using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.CodeAnalysis;
using Oxide.CompilerServices;
using Serilog;

namespace Oxide.Compiler;

public class OxideResolver : MetadataReferenceResolver
{
    private const string ReferencesName = "Oxide.References.dll";

    private readonly ILogger _logger;
    private readonly string _libraryDirectory;
    private readonly string _runtimeDirectory = RuntimeEnvironment.GetRuntimeDirectory();
    private readonly Dictionary<string, AssemblyMetadata> _references = new();
    private readonly HashSet<string> _mergedAssemblyNames;

    public override bool ResolveMissingAssemblies => true;

    public OxideResolver(ILogger logger, string libraryDirectory)
    {
        _logger = logger;
        _libraryDirectory = libraryDirectory;
        _mergedAssemblyNames = GetMergedAssemblies(Path.Combine(libraryDirectory, ReferencesName));
    }

    public override bool Equals(object? other) => ReferenceEquals(this, other);

    public override int GetHashCode() => RuntimeHelpers.GetHashCode(this);

    public override ImmutableArray<PortableExecutableReference> ResolveReference(string reference, string? baseFilePath,
        MetadataReferenceProperties properties) => ImmutableArray<PortableExecutableReference>.Empty;

    public override PortableExecutableReference? ResolveMissingAssembly(MetadataReference metadataReference,
        AssemblyIdentity assemblyIdentity)
    {
        _logger.Debug("{0} requires {1}", metadataReference.Display, assemblyIdentity.GetDisplayName());

        string name = $"{assemblyIdentity.Name}.dll";
        if (name == "System.Private.CoreLib.dll")
        {
            name = "mscorlib.dll";
        }

        name = RouteMerged(name);

        PortableExecutableReference? cachedReference = GetCachedReference(name);
        if (cachedReference != null)
        {
            return cachedReference;
        }

        string path = Path.Combine(_libraryDirectory, name);
        if (!File.Exists(path))
        {
            path = Path.Combine(_runtimeDirectory, name);
        }

        if (!File.Exists(path))
        {
            _logger.Error("Unable to find required dependency {0}", name);
            return null;
        }

        _logger.Debug("Creating reference {0} from {1}", name, path);
        return AddReference(name, AssemblyMetadata.CreateFromFile(path));
    }

    public PortableExecutableReference GetOrAddReference(CompilerFile compilerFile)
    {
        string name = RouteMerged(compilerFile.Name);

        PortableExecutableReference? cachedReference = GetCachedReference(name);
        if (cachedReference != null)
        {
            return cachedReference;
        }

        if (compilerFile.Data == null || compilerFile.Data.Length == 0)
        {
            _logger.Debug("Creating reference {0} from file", name);
            return AddReference(name, AssemblyMetadata.CreateFromFile(name));
        }

        _logger.Debug("Creating reference {0} from image", name);
        return AddReference(name, AssemblyMetadata.CreateFromImage(ImmutableCollectionsMarshal.AsImmutableArray(compilerFile.Data)));
    }

    public void Cleanup()
    {
        foreach (AssemblyMetadata metadata in _references.Values)
        {
            metadata.Dispose();
        }

        _references.Clear();
    }

    private string RouteMerged(string name)
    {
        if (!_mergedAssemblyNames.Contains(name))
        {
            return name;
        }

        _logger.Debug("Assembly {0} is a merged assembly, routing to {1}", name, ReferencesName);
        return ReferencesName;
    }

    private PortableExecutableReference? GetCachedReference(string name)
    {
        if (!_references.TryGetValue(name, out AssemblyMetadata? metadata))
        {
            return null;
        }

        return metadata.GetReference(filePath: name);
    }

    private PortableExecutableReference AddReference(string name, AssemblyMetadata metadata)
    {
        _references.Add(name, metadata);
        return metadata.GetReference(filePath: name);
    }

    private static HashSet<string> GetMergedAssemblies(string path)
    {
        using AssemblyMetadata metadata = AssemblyMetadata.CreateFromFile(path);
        MetadataReader metadataReader = metadata.GetModules()[0].GetMetadataReader();

        AssemblyDefinition assemblyDefinition = metadataReader.GetAssemblyDefinition();
        CustomAttributeHandleCollection customAttributes = assemblyDefinition.GetCustomAttributes();

        HashSet<string> collection = new();
        foreach (CustomAttributeHandle customAttributeHandle in customAttributes)
        {
            CustomAttribute customAttribute = metadataReader.GetCustomAttribute(customAttributeHandle);
            if (!IsAssemblyMetadataAttribute(metadataReader, customAttribute))
            {
                continue;
            }

            BlobReader blobReader = metadataReader.GetBlobReader(customAttribute.Value);

            blobReader.ReadUInt16();

            string? key = blobReader.ReadSerializedString();
            if (key != "Oxide.MergedAssembly")
            {
                continue;
            }

            string? value = blobReader.ReadSerializedString();
            if (string.IsNullOrEmpty(value))
            {
                continue;
            }

            collection.Add($"{value}.dll");
        }

        return collection;
    }

    private static bool IsAssemblyMetadataAttribute(MetadataReader metadataReader, CustomAttribute customAttribute)
    {
        EntityHandle constructor = customAttribute.Constructor;
        if (constructor.Kind != HandleKind.MemberReference)
        {
            return false;
        }

        MemberReference memberReference = metadataReader.GetMemberReference((MemberReferenceHandle)constructor);
        if (memberReference.Parent.Kind != HandleKind.TypeReference)
        {
            return false;
        }

        TypeReference typeRef = metadataReader.GetTypeReference((TypeReferenceHandle)memberReference.Parent);

        return metadataReader.GetString(typeRef.Namespace) == "System.Reflection"
               && metadataReader.GetString(typeRef.Name) == "AssemblyMetadataAttribute";
    }
}
