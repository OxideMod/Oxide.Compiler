using Oxide.CompilerServices;

namespace Oxide.Compiler;

// Remembers the reference files received on a connection.
// Not thread safe, it is only called from the reader thread.
public sealed class ReferenceCache
{
    private readonly Dictionary<string, byte[]> _files = new Dictionary<string, byte[]>(StringComparer.Ordinal);

    // Stores the references that came with data and fills in the ones that came without.
    public bool Resolve(CompilerData data, out string missingReference)
    {
        CompilerFile[] references = data.ReferenceFiles;

        for (int i = 0; i < references.Length; i++)
        {
            CompilerFile reference = references[i];
            if (reference.Data != null)
            {
                _files[Key(reference)] = reference.Data;
            }
        }

        for (int i = 0; i < references.Length; i++)
        {
            CompilerFile reference = references[i];
            if (reference.Data != null)
            {
                continue;
            }

            if (!_files.TryGetValue(Key(reference), out byte[]? cached))
            {
                missingReference = reference.Name;
                return false;
            }

            reference.Data = cached;
        }

        missingReference = string.Empty;
        return true;
    }

    private static string Key(CompilerFile file)
    {
        return file.Name.ToUpperInvariant() + "|" + BitConverter.ToString(file.Sha256);
    }
}
