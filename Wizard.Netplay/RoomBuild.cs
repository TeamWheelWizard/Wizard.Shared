using System.Text.Json;

namespace WiiWizard.Core.Netplay;

internal sealed record RoomMod(string Code, string Content, string? Payload);
internal sealed record RoomProgram(string Executable, string ExeSha256);

internal sealed record RoomBuild(int Schema, string SdkBuildId, string Netplay, string GameId, byte Disc,
    byte Revision, string Dol, string Modules, string? Project, RoomMod? Mod, string Executable,
    string ExeSha256, string Identity, string[] UnprovenKinds, RoomProgram[] Programs, Dictionary<string, string> Files)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true
    };

    internal static InvalidDataException Invalid() =>
        new("This build is missing or out of date. Update or rebuild the game before starting netplay.");

    internal static bool Digest(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);

    // cloud files can be reparse points without redirecting. LinkTarget hides errors reading a link.
    internal static bool IsLink(string path, FileAttributes? attributes = null)
    {
        path = Path.TrimEndingDirectorySeparator(path);
        return (attributes ?? File.GetAttributes(path)).HasFlag(FileAttributes.ReparsePoint) &&
            (!OperatingSystem.IsWindows() || Directory.ResolveLinkTarget(path, returnFinalTarget: false) != null);
    }

    internal static bool RelativePath(string name) =>
        !name.Any(c => char.IsControl(c) || c is '\\' or ':' or '<' or '>' or '"' or '|' or '?' or '*') &&
        name.Split('/').All(part => part.Length > 0 && !part.EndsWith('.') && !part.EndsWith(' '));

    private static RoomBuild ReadFile(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists || IsLink(path, file.Attributes) || file.Length > 4 * 1024 * 1024) throw Invalid();
        using var stream = file.OpenRead();
        try { return JsonSerializer.Deserialize<RoomBuild>(stream, Json) ?? throw Invalid(); }
        catch (JsonException) { throw Invalid(); }
    }

    internal static RoomBuild Read(string executable, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var path = Path.Combine(Path.GetDirectoryName(executable)!, "build.json");
        var build = ReadFile(path);
        if (build.Schema != 1 || string.IsNullOrWhiteSpace(build.SdkBuildId) ||
            build.GameId.Length != 6 || !build.GameId.All(char.IsAsciiLetterOrDigit) ||
            build.Executable != Path.GetFileName(executable) ||
            !Digest(build.Identity) || !Digest(build.Netplay) ||
            !Digest(build.Dol) || !Digest(build.Modules) || build.Project != null && !Digest(build.Project))
            throw Invalid();

        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, hash) in build.Files)
        {
            ct.ThrowIfCancellationRequested();
            if (!RelativePath(name) || !files.Add(name) || !Digest(hash) ||
                name.Equals("build.json", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("inputs/", StringComparison.OrdinalIgnoreCase))
                throw Invalid();
        }

        CheckProgram(build.Executable, build.ExeSha256);
        foreach (var program in build.Programs)
        {
            ct.ThrowIfCancellationRequested();
            if (program == null) throw Invalid();
            CheckProgram(program.Executable, program.ExeSha256);
        }
        return build;

        void CheckProgram(string name, string hash)
        {
            // each executable must claim exactly one entry with the same spelling and hash
            if (name.Contains('/') || !files.Remove(name) || !build.Files.TryGetValue(name, out var listed) ||
                !listed.Equals(hash, StringComparison.OrdinalIgnoreCase))
                throw Invalid();
        }
    }

    internal RoomPack? CheckMod(string executable, byte[] buffer, bool useSnapshot, CancellationToken ct)
    {
        var inputs = Path.Combine(Path.GetDirectoryName(executable)!, "inputs");
        var manifest = Path.Combine(inputs, "pack.json");
        var payload = Path.Combine(inputs, "payload.bin");
        if (Mod == null)
        {
            if (File.Exists(manifest) || File.Exists(payload)) throw Invalid();
            return null;
        }

        if (!Digest(Mod.Code) || !Digest(Mod.Content) ||
            File.Exists(payload) != (Mod.Payload != null))
            throw Invalid();
        if (Mod.Payload != null)
        {
            var digest = RoomInstallation.HashFile(payload, buffer, ct);
            if (!Mod.Payload.Equals(Convert.ToHexString(digest), StringComparison.OrdinalIgnoreCase)) throw Invalid();
        }

        return RoomPack.Refresh(manifest, this, Mod, useSnapshot ? Path.Combine(inputs, "files") : null, ct);
    }
}
