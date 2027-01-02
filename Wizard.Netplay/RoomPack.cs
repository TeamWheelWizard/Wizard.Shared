using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace WiiWizard.Core.Netplay;

internal sealed record RoomPack(string Identity, byte[] Manifest)
{
    private const int BlockSize = 1024 * 1024;

    internal static RoomPack Refresh(string path, RoomBuild build, RoomMod mod, string? snapshot, CancellationToken ct)
    {
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length > 128 * 1024 * 1024) throw RoomBuild.Invalid();
            var options = new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 32 };
            var pack = JsonNode.Parse(stream, documentOptions: options)?.AsObject() ?? throw RoomBuild.Invalid();
            if ((int?)pack["schema"] != 1 || (string?)pack["gameId"] != build.GameId ||
                (int?)pack["disc"] != build.Disc || (int?)pack["revision"] != build.Revision ||
                (string?)pack["code"] != mod.Code || pack["files"] is not JsonArray files ||
                pack["content"]?.GetValue<string>() is not { } digest || !RoomBuild.Digest(digest) ||
                pack["discFiles"] is not JsonArray discFiles || pack["options"] is not JsonArray || pack["memory"] is not JsonArray)
                throw RoomBuild.Invalid();

            var root = (string?)pack["root"];
            if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root) ||
                File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint)) throw RoomBuild.Invalid();

            if (snapshot != null && files.Any(file => (bool?)file?["code"] == true) &&
                File.GetAttributes(snapshot).HasFlag(FileAttributes.ReparsePoint))
                throw RoomBuild.Invalid();
            var buffer = new byte[BlockSize];
            var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            foreach (var item in files)
            {
                ct.ThrowIfCancellationRequested();
                var file = item?.AsObject() ?? throw RoomBuild.Invalid();
                var name = (string?)file["path"] ?? throw RoomBuild.Invalid();
                if (!seen.Add(name)) throw RoomBuild.Invalid();
                var source = snapshot != null && (bool?)file["code"] == true ? snapshot : root;
                RefreshFile(file, Resolve(source, name), buffer, ct);
            }

            // compare ordered patches, options and actual block hashes without including host paths or timestamps.
            using var portable = new MemoryStream();
            using (var writer = new Utf8JsonWriter(portable))
                WritePortable(writer, pack, SavedChoices(files, discFiles, build.GameId), top: true);
            var content = Convert.ToHexStringLower(SHA256.HashData(portable.GetBuffer().AsSpan(0, (int)portable.Length)));
            pack["content"] = content;
            var identity = $"{mod.Code}\n{content}\n{mod.Payload}".ToLowerInvariant();
            return new(Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(identity))),
                JsonSerializer.SerializeToUtf8Bytes(pack));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or OverflowException or ArgumentException)
        {
            throw new InvalidDataException("The installed mod description is invalid. Reinstall the mod.", ex);
        }
    }

    private static FileInfo Resolve(string root, string name)
    {
        if (name.Contains('\\') || name.Contains(':') || name.Any(char.IsControl)) throw RoomBuild.Invalid();
        var path = root;
        foreach (var part in name.Split('/'))
        {
            if (part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ')) throw RoomBuild.Invalid();
            path = Path.Combine(path, part);
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) throw RoomBuild.Invalid();
        }
        return new FileInfo(path);
    }

    private static void RefreshFile(JsonObject file, FileInfo source, byte[] buffer, CancellationToken ct)
    {
        var code = (bool?)file["code"] ?? throw RoomBuild.Invalid();
        var expected = (string?)file["sha256"] ?? throw RoomBuild.Invalid();
        var size = source.Length;
        var modified = new DateTimeOffset(source.LastWriteTimeUtc).ToUnixTimeMilliseconds();
        if ((long?)file["size"] != size)
            throw new InvalidDataException($"The size of '{source.Name}' changed. Refresh the mod before starting netplay.");

        // the resolver already cached blocks for unchanged data. the runtime checks each block again on use.
        if (!code && (long?)file["modified"] == modified && RoomBuild.Digest(expected) &&
            file["blocks"] is JsonArray cached && cached.Count == (size + BlockSize - 1) / BlockSize &&
            cached.All(block => block?.GetValue<string>() is { } digest && RoomBuild.Digest(digest)))
            return;

        var blocks = new JsonArray();
        using var stream = source.OpenRead();
        using var total = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (long left = size; left > 0;)
        {
            ct.ThrowIfCancellationRequested();
            var bytes = buffer.AsSpan(0, (int)Math.Min(left, buffer.Length));
            stream.ReadExactly(bytes);
            total.AppendData(bytes);
            blocks.Add(Convert.ToHexStringLower(SHA256.HashData(bytes)));
            left -= bytes.Length;
        }
        source.Refresh();
        var actual = Convert.ToHexStringLower(total.GetHashAndReset());
        if (code && actual != expected)
            throw new InvalidDataException($"'{source.Name}' changed. Rebuild the game before starting netplay.");
        if (source.Length != size || new DateTimeOffset(source.LastWriteTimeUtc).ToUnixTimeMilliseconds() != modified)
            throw new InvalidDataException($"'{source.Name}' changed while checking the mod. Try again.");
        file["sha256"] = actual;
        file["blocks"] = blocks;
        file["modified"] = modified;
    }

    private static (JsonNode File, int Index)? SavedChoices(JsonArray files, JsonArray discFiles, string gameId)
    {
        // the resolved options already capture saved choices. keep the xml if a patch also serves it to the game.
        var path = $"riivolution/config/{gameId[..4]}.xml";
        var saved = files.FirstOrDefault(file => (bool?)file?["code"] == true &&
            string.Equals((string?)file?["path"], path, StringComparison.OrdinalIgnoreCase));
        if (saved == null) return null;
        var index = saved.GetElementIndex();
        foreach (var disc in discFiles)
        {
            if (disc?["parts"] is not JsonArray parts) throw RoomBuild.Invalid();
            if (parts.Any(part => (int?)part?["file"] == index)) return null;
        }
        return (saved, index);
    }

    private static void WritePortable(Utf8JsonWriter writer, JsonNode? node,
        (JsonNode File, int Index)? saved, bool top = false)
    {
        switch (node)
        {
            case JsonObject obj:
                writer.WriteStartObject();
                foreach (var (name, value) in obj.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                {
                    if (name == "modified" || top && name is "discRoot" or "root" or "content" or "name" or "warnings")
                        continue;
                    writer.WritePropertyName(name);
                    // pack parts index the sorted file list. removing the config shifts later indices.
                    if (saved is { } config && name == "file" && (string?)obj["from"] == "pack" &&
                        (int?)value is { } index && index > config.Index)
                        writer.WriteNumberValue(index - 1);
                    else
                        WritePortable(writer, value, saved);
                }
                writer.WriteEndObject();
                break;
            case JsonArray array:
                writer.WriteStartArray();
                foreach (var value in array)
                    if (saved == null || !ReferenceEquals(value, saved.Value.File)) WritePortable(writer, value, saved);
                writer.WriteEndArray();
                break;
            case null:
                writer.WriteNullValue();
                break;
            default:
                node.WriteTo(writer);
                break;
        }
    }
}
