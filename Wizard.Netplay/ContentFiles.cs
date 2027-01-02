using System.Security.Cryptography;

namespace WiiWizard.Core.Netplay;

internal static class ContentFiles
{
    internal static bool StartupFile(string name)
    {
        var file = Path.GetFileName(name);
        if (file.StartsWith("RFL", StringComparison.OrdinalIgnoreCase) ||
            file.Contains(".rso.", StringComparison.OrdinalIgnoreCase) ||
            file.Contains(".sel.", StringComparison.OrdinalIgnoreCase) ||
            file.Contains(".rel.", StringComparison.OrdinalIgnoreCase)) return true;
        if (Path.GetExtension(name).ToLowerInvariant() is ".lz" or ".szs")
            name = Path.GetFileNameWithoutExtension(name);
        return Path.GetFileName(name).ToLowerInvariant() is "rels.arc" or "opening.bnr" ||
            Path.GetExtension(name).ToLowerInvariant() is ".rel" or ".rso" or ".sel";
    }

    internal static bool HostMetadata(string name) =>
        name is ".DS_Store" or "Thumbs.db" or "desktop.ini";

    internal sealed class NetplayNames
    {
        private readonly Dictionary<(int Parent, string Key), (string Name, int Directory)> _entries = [];
        private int _remaining = 16 * 1024 * 1024;

        internal string Add(string path)
        {
            _remaining -= path.Length;
            if (_remaining < 0) throw new InvalidDataException("The game has too many files.");
            if (path.Contains('\\')) throw new InvalidDataException("A game file has an invalid path.");

            // dvd lookups fold ascii case at every level, but the file table preserves each component's spelling.
            var parent = 0;
            foreach (var range in path.AsSpan().Split('/'))
            {
                var name = path[range];
                if (name is "" or "." or "..") throw new InvalidDataException("A game file has an invalid path.");
                var directory = range.End.GetOffset(path.Length) < path.Length;
                var key = (parent, FoldAscii(name));
                if (!_entries.TryGetValue(key, out var entry))
                {
                    if (_entries.Count >= 262144) throw new InvalidDataException("The game has too many files.");
                    entry = (name, directory ? _entries.Count + 1 : 0);
                    _entries.Add(key, entry);
                }
                else if (!directory || entry.Directory == 0 || entry.Name != name)
                    throw new InvalidDataException("Two game files or folders have the same DVD path.");
                parent = entry.Directory;
            }
            return path;
        }

        private static string FoldAscii(string name) =>
            name.AsSpan().IndexOfAnyInRange('A', 'Z') < 0 ? name :
                string.Create(name.Length, name, static (dest, source) =>
                {
                    for (var i = 0; i < source.Length; i++)
                        dest[i] = source[i] is >= 'A' and <= 'Z' ? char.ToLowerInvariant(source[i]) : source[i];
                });
    }

    internal sealed class NetplayFiles(byte[] buffer, bool reuseAssets, IProgress<double>? progress, CancellationToken ct)
    {
        internal readonly byte[] Buffer = buffer;
        internal readonly SortedDictionary<string, byte[]> Startup = new(StringComparer.Ordinal);
        internal readonly SortedDictionary<string, byte[]> Assets = new(StringComparer.Ordinal);
        private long _total, _read, _reported;

        internal bool NeedsHash(string name) => !reuseAssets || StartupFile(name);
        internal void Include(long size) => _total = checked(_total + size);

        internal byte[] Hash(Stream data, long size)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            while (size > 0)
            {
                ct.ThrowIfCancellationRequested();
                var chunk = Buffer.AsSpan(0, (int)Math.Min(size, Buffer.Length));
                try { data.ReadExactly(chunk); }
                catch (EndOfStreamException ex)
                {
                    throw new InvalidDataException("A game file is incomplete. Check your installation before starting netplay.", ex);
                }
                hash.AppendData(chunk);
                size -= chunk.Length;
                if (_total == 0) continue;
                _read += chunk.Length;
                if (_read - _reported >= 4 * 1024 * 1024 && _read < _total)
                {
                    progress?.Report((double)_read / _total);
                    _reported = _read;
                }
            }
            return hash.GetHashAndReset();
        }
    }
}
