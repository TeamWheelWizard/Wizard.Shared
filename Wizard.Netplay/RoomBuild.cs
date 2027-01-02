using System.Text.Json;

namespace WiiWizard.Core.Netplay;

internal sealed record RoomMod(string Code, string Content, string? Payload);

internal sealed record RoomBuild(int Schema, string SdkBuildId, string Netplay, string GameId, byte Disc,
    byte Revision, string Dol, string Modules, string? Project, RoomMod? Mod, string Executable,
    string ExeSha256, string Identity, string[] UnprovenKinds)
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

    internal static bool Digest(string value) => value.Length == 64 && value.All(char.IsAsciiHexDigit);

    private static RoomBuild ReadFile(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists || file.LinkTarget != null || file.Length > 4 * 1024 * 1024) throw Invalid();
        using var stream = file.OpenRead();
        try { return JsonSerializer.Deserialize<RoomBuild>(stream, Json) ?? throw Invalid(); }
        catch (JsonException) { throw Invalid(); }
    }

    internal static RoomBuild Read(string executable)
    {
        var path = Path.Combine(Path.GetDirectoryName(executable)!, "build.json");
        var build = ReadFile(path);
        if (build.Schema != 1 || string.IsNullOrWhiteSpace(build.SdkBuildId) ||
            build.GameId.Length != 6 || !build.GameId.All(char.IsAsciiLetterOrDigit) ||
            build.Executable != Path.GetFileName(executable) ||
            !Digest(build.ExeSha256) || !Digest(build.Identity) || !Digest(build.Netplay) ||
            !Digest(build.Dol) || !Digest(build.Modules) || build.Project != null && !Digest(build.Project))
            throw Invalid();
        return build;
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
