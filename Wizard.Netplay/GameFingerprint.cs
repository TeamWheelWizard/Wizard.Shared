using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace WiiWizard.Core.Netplay;

public sealed record GameFingerprint(string Game, string Build, string Content, bool ExtraMemory, string? Mod = null);

public sealed class VerifiedGame
{
    public GameFingerprint Fingerprint { get; }
    internal byte[]? Manifest { get; }

    internal VerifiedGame(GameFingerprint fingerprint, byte[]? manifest)
    {
        Fingerprint = fingerprint;
        Manifest = manifest;
    }
}

public sealed class RoomInstallation(string installRoot, string executable, string discRoot, bool extraMemory)
{
    internal delegate void ImageCheck(string root, string key, string? path, ReadOnlySpan<byte> id, byte[] dolHash,
        ContentFiles.NetplayFiles files, CancellationToken ct);

    internal Func<string, string?>? Link { get; init; }
    internal ImageCheck? CheckImage { get; init; }
    internal bool UseSnapshot { get; init; }

    public static bool MatchesSdk(string executable, string sdk)
    {
        try { return RoomBuild.Read(executable).SdkBuildId.Equals(sdk, StringComparison.OrdinalIgnoreCase); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { return false; }
    }

    private sealed record CachedAssets(string Snapshot, byte[] Hash);
    private CachedAssets? _assets;

    public Task<VerifiedGame> VerifyAsync(IProgress<double>? progress, CancellationToken ct) => Task.Run(() =>
    {
        ct.ThrowIfCancellationRequested();
        var buffer = new byte[128 * 1024];
        var inputs = Inspect(installRoot, executable, discRoot, buffer, null, ct);
        var build = inputs.Build;
        var mod = build.CheckMod(executable, buffer, UseSnapshot, ct);
        var previous = Volatile.Read(ref _assets);
        var cached = previous?.Snapshot == inputs.DiscSnapshot ? previous.Hash : null;
        var (key, content, assets) = CheckContent(discRoot, build, inputs, cached, buffer, progress, ct);
        ct.ThrowIfCancellationRequested();
        if (Inspect(installRoot, executable, discRoot, buffer, build, ct).Snapshot != inputs.Snapshot)
            throw new InvalidOperationException("The game files changed while checking them. Try starting netplay again.");
        ct.ThrowIfCancellationRequested();
        if (cached == null) Volatile.Write(ref _assets, new CachedAssets(inputs.DiscSnapshot, assets));
        progress?.Report(1);
        return new VerifiedGame(new(key, build.Identity.ToUpperInvariant(), content, extraMemory, mod?.Identity),
            mod?.Manifest);
    }, ct);

    private sealed record SystemFiles(string Boot, string Dol, string? Header, string? Region,
        string? Bi2, string? Apploader, string? Tmd, string? Ticket);

    private sealed record Inputs(RoomBuild Build, string Snapshot, string DiscSnapshot, SystemFiles System, string? Image,
        SortedDictionary<string, FileInfo> Files);

    private static void InspectOutputs(string folder, RoomBuild build, Action<FileInfo> include, byte[]? buffer,
        CancellationToken ct)
    {
        if (build.UnprovenKinds.Length != 0)
            throw new InvalidDataException("This build contains unproven code and cannot join or host netplay rooms.");

        // snapshot both times, hash each output once even when it also appears in programs
        foreach (var (name, expected) in build.Files)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var path = ResolveOutput(folder, name, ct);
                var file = new FileInfo(path);
                if (!file.Exists)
                    throw new InvalidDataException($"Build file '{name}' is missing. Rebuild the game before starting netplay.");
                include(file);
                if (buffer == null) continue;
                var digest = HashFile(path, buffer, ct, name == build.Executable ? "WIICOMPILED_NETPLAY_V1"u8 : default);
                if (!expected.Equals(Convert.ToHexString(digest), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Build file '{name}' changed. Rebuild the game before starting netplay.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new InvalidDataException($"Build file '{name}' is missing or unreadable. Rebuild the game before starting netplay.", ex);
            }
        }
    }

    private static string ResolveOutput(string folder, string name, CancellationToken ct)
    {
        var parts = name.Split('/');
        for (int i = 0; i < parts.Length - 1; i++)
        {
            ct.ThrowIfCancellationRequested();
            folder = Path.Combine(folder, parts[i]);
            RejectLink(folder);
        }
        return Path.Combine(folder, parts[^1]);
    }

    private Inputs Inspect(string root, string binary, string disc, byte[] buffer, RoomBuild? verified, CancellationToken ct)
    {
        var relative = Path.GetRelativePath(root, binary).Replace(Path.DirectorySeparatorChar, '/');
        if (!RoomBuild.RelativePath(relative))
            throw new InvalidDataException("The executable is outside the managed game installation.");
        RejectLink(root);

        using var snapshot = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        binary = ResolveOutput(root, relative, ct);
        var folder = Path.GetDirectoryName(binary)!;
        if (!Optional(Path.Combine(folder, "build.json"))) throw RoomBuild.Invalid();
        var build = verified ?? RoomBuild.Read(binary, ct);
        InspectOutputs(folder, build, Include, verified == null ? buffer : null, ct);
        var inputs = Path.Combine(folder, "inputs");
        if (Directory.Exists(inputs))
        {
            RejectLink(inputs);
            Optional(Path.Combine(inputs, "pack.json"));
            Optional(Path.Combine(inputs, "payload.bin"));
        }
        RejectLink(disc);
        var sys = Path.Combine(disc, "sys");
        RejectLink(sys);
        var boot = Path.Combine(sys, "boot.bin");
        var dol = Path.Combine(sys, "main.dol");
        Include(new FileInfo(boot));
        Include(new FileInfo(dol));
        var outer = Path.Combine(disc, "disc");
        var hasOuter = Directory.Exists(outer);
        if (hasOuter) RejectLink(outer);
        var system = new SystemFiles(boot, dol,
            hasOuter ? Find(outer, "header.bin") : null,
            hasOuter ? Find(outer, "region.bin") : null,
            Find(sys, "bi2.bin"), Find(sys, "apploader.img"),
            Metadata("tmd.bin"), Metadata("ticket.bin"));

        // system files are always hashed. changing them need not invalidate the much larger asset cache.
        var startupSnapshot = Convert.ToHexString(snapshot.GetHashAndReset());
        if (Optional(Path.Combine(disc, "disc-image.path")) && Link == null) throw RoomBuild.Invalid();
        var image = Link?.Invoke(disc);
        var table = Path.Combine(sys, "fst.bin");
        var hasTable = CheckOptionalFile(table);
        if (image != null)
        {
            if (!hasTable) throw new InvalidDataException("Missing disc file table. Repair this game in Settings.");
            Include(new FileInfo(table));
            if (!File.Exists(image))
                throw new InvalidDataException("Locate the original game file in Settings before starting netplay.");
            Include(new FileInfo(image));
            // rvzsharp also opens adjacent parts of split images
            if (image.EndsWith(".part0.iso", StringComparison.OrdinalIgnoreCase))
                for (int i = 1; Optional(image[..^5] + i + ".iso"); i++) ct.ThrowIfCancellationRequested();
            else if (image.EndsWith(".wbfs", StringComparison.OrdinalIgnoreCase))
                for (int i = 1; Optional(image[..^1] + i); i++) ct.ThrowIfCancellationRequested();
        }

        var files = Path.Combine(disc, "files");
        RejectLink(files);
        var entries = new SortedDictionary<string, FileInfo>(StringComparer.Ordinal);
        var names = new ContentFiles.NetplayNames();
        Visit(new DirectoryInfo(files), 0);
        foreach (var file in entries.Values)
        {
            ct.ThrowIfCancellationRequested();
            Include(file);
        }
        var discSnapshot = Convert.ToHexString(snapshot.GetHashAndReset());
        return new Inputs(build, startupSnapshot + discSnapshot, discSnapshot, system, image, entries);

        string? Metadata(string name)
        {
            var primary = Find(disc, name);
            if (primary != null && ValidMetadata(primary, name == "ticket.bin")) return primary;
            return Find(sys, name) ?? primary;
        }

        string? Find(string folder, string name)
        {
            var path = Path.Combine(folder, name);
            return Optional(path) ? path : null;
        }

        bool Optional(string path)
        {
            if (!CheckOptionalFile(path)) return false;
            Include(new FileInfo(path));
            return true;
        }

        void Include(FileInfo file)
        {
            if (!file.Exists) throw new InvalidDataException($"Missing game file '{file.Name}'. Repair this game in Settings.");
            RejectLink(file.FullName, file.Attributes);
            snapshot.AppendData(Encoding.UTF8.GetBytes(
                $"{file.FullName}\0{file.Length}\0{file.LastWriteTimeUtc.Ticks}\0{file.CreationTimeUtc.Ticks}\0"));
        }

        void Visit(DirectoryInfo folder, int depth)
        {
            if (depth > 256) throw new InvalidDataException("The game folder is nested too deeply.");
            foreach (var item in folder.EnumerateFileSystemInfos())
            {
                ct.ThrowIfCancellationRequested();
                RejectLink(item.FullName, item.Attributes);
                if (item is DirectoryInfo child) Visit(child, depth + 1);
                else if (item is FileInfo file && !ContentFiles.HostMetadata(file.Name))
                {
                    var name = Path.GetRelativePath(files, file.FullName).Replace(Path.DirectorySeparatorChar, '/');
                    // with a linked image only cached startup files are read locally. mods come from the resolved pack.
                    if (image == null || ContentFiles.StartupFile(name)) entries.Add(names.Add(name), file);
                }
            }
        }
    }

    // match DiscInfo and TmdView when deciding whether the runtime falls back to sys/
    private static bool ValidMetadata(string path, bool ticket)
    {
        using var file = File.OpenRead(path);
        var size = file.Length;
        if (ticket ? size != 0x2a4 : size is < 0x1e4 or > 0x1e4 + 0xffff * 0x24) return false;
        Span<byte> header = stackalloc byte[0x1e4];
        file.ReadExactly(header);
        var type = BinaryPrimitives.ReadUInt32BigEndian(header);
        if (type is < 0x10000 or > 0x10002) return false;
        if (ticket) return header[0x1bc] == 0;
        var count = BinaryPrimitives.ReadUInt16BigEndian(header[0x1de..]);
        return (type != 0x10000 || size >= 0x280) && 0x1e4 + count * 0x24 <= size;
    }

    private (string Key, string Content, byte[] Assets) CheckContent(string disc, RoomBuild build, Inputs inputs, byte[]? cached,
        byte[] buffer, IProgress<double>? progress, CancellationToken ct)
    {
        var files = new ContentFiles.NetplayFiles(buffer, cached != null, progress, ct);
        using var content = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var system = inputs.System;
        // the runtime rebuilds the boot offsets and file table from the files in a room.
        Span<byte> id = stackalloc byte[8];
        AppendSystemFile(system.Boot, 0x420, id);
        AppendSystemFile(system.Bi2);
        AppendSystemFile(system.Apploader);
        Span<byte> outer = stackalloc byte[8];
        AppendSystemFile(system.Header, 0x100, outer);
        AppendSystemFile(system.Region, 0x20);
        AppendSystemFile(system.Tmd);
        AppendSystemFile(system.Ticket);

        if (new FileInfo(system.Dol).Length < 0x100) throw new InvalidDataException("The game's main.dol is incomplete.");
        var dolHash = HashFile(system.Dol, buffer, ct);
        // the builder identifies the partition. invites use the outer revision of a reissued disc.
        var revision = id[7];
        if (system.Header != null)
        {
            if (!outer[..6].SequenceEqual(id[..6])) throw RoomBuild.Invalid();
            revision = outer[7];
        }
        if (Encoding.ASCII.GetString(id[..6]) != build.GameId || id[6] != build.Disc || id[7] != build.Revision ||
            !build.Dol.Equals(Convert.ToHexString(dolHash), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The game files no longer match this build. Rebuild the game before starting netplay.");

        if (inputs.Image == null)
        {
            foreach (var (name, file) in inputs.Files)
            {
                ct.ThrowIfCancellationRequested();
                if (files.NeedsHash(name)) files.Include(file.Length);
            }
        }

        foreach (var (name, file) in inputs.Files)
        {
            ct.ThrowIfCancellationRequested();
            if (!files.NeedsHash(name)) continue;
            RejectLink(file.FullName);
            using var stream = file.OpenRead();
            var target = ContentFiles.StartupFile(name) ? files.Startup : files.Assets;
            target.Add(name, files.Hash(stream, file.Length));
        }
        var key = $"{build.GameId}-{revision}";
        CheckImage?.Invoke(disc, key, inputs.Image, id, dolHash, files, ct);

        var linked = inputs.Image != null;
        var assets = cached ?? Combine(files.Assets, linked, ct);
        content.AppendData(dolHash);
        content.AppendData(Combine(files.Startup, linked, ct));
        content.AppendData(assets);
        return (key, Convert.ToHexString(content.GetHashAndReset()), assets);

        void AppendSystemFile(string? path, long limit = long.MaxValue, Span<byte> identity = default)
        {
            ct.ThrowIfCancellationRequested();
            if (path == null)
            {
                content.AppendData("0"u8);
                return;
            }
            using var file = File.OpenRead(path);
            if (!identity.IsEmpty)
            {
                if (file.Length < identity.Length) throw new InvalidDataException("The disc header is incomplete.");
                file.ReadExactly(identity);
                file.Position = 0;
            }
            content.AppendData("1"u8);
            content.AppendData(files.Hash(file, Math.Min(file.Length, limit)));
        }
    }

    private static byte[] Combine(SortedDictionary<string, byte[]> files, bool linked, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var nonAscii = false;
        foreach (var (name, digest) in files)
        {
            ct.ThrowIfCancellationRequested();
            nonAscii |= !Ascii.IsValid(name);
            hash.AppendData(Encoding.UTF8.GetBytes(name + '\0'));
            hash.AppendData(digest);
        }
        // the image exposes the disc's own name bytes, while the folder exposes utf-8.
        if (nonAscii) hash.AppendData(linked ? "linked"u8 : "folder"u8);
        return hash.GetHashAndReset();
    }

    internal static byte[] HashFile(string path, byte[] buffer, CancellationToken ct, ReadOnlySpan<byte> marker = default)
    {
        using var file = File.OpenRead(path);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var found = marker.IsEmpty;
        var kept = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var count = file.Read(buffer, kept, buffer.Length - kept);
            if (count == 0) break;
            hash.AppendData(buffer, kept, count);
            if (found) continue;

            // retain just enough to find a marker split across two reads
            var bytes = buffer.AsSpan(0, kept + count);
            found = bytes.IndexOf(marker) >= 0;
            kept = found ? 0 : Math.Min(marker.Length - 1, bytes.Length);
            bytes[^kept..].CopyTo(buffer);
        }
        if (!found)
            throw new InvalidDataException("This game build does not support netplay. Rebuild it with a newer WiiCompiled SDK.");
        return hash.GetHashAndReset();
    }

    private static bool CheckOptionalFile(string path)
    {
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return false; }
        RejectLink(path, attributes);
        if (attributes.HasFlag(FileAttributes.Directory))
            throw new InvalidDataException("A game file has been replaced by a folder. Reinstall this game.");
        return true;
    }

    private static void RejectLink(string path, FileAttributes? attributes = null)
    {
        if ((attributes ?? File.GetAttributes(path)).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("Netplay cannot follow symbolic links in game files or folders.");
    }
}
