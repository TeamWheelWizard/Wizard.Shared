using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WiiWizard.Core.Netplay;

public sealed record RoomMember(int Slot, string Name, bool Ready, bool Connected, int? Ping);

public sealed record RoomView(int LocalSlot, RoomMember[] Members, int Revision, int Delay, bool Running)
{
    [JsonIgnore] public bool CanStart => !Running && Members.Length >= 2 && Members.All(m => m.Connected && m.Ready);
    [JsonIgnore] public bool Reconnecting => Members.Any(m => !m.Connected);
    [JsonIgnore] public RoomMember Local => Members.Single(m => m.Slot == LocalSlot);
}

internal enum Packet : byte
{
    Join = 1, Roster, Ready, Ping, Pong, Input, Frame, Leave, End, Accept, Endpoint
}

internal enum EndReason : byte
{
    Closed, Full, Version, Game, Build, Files, Memory, Expired, Invalid, Timeout,
    LostPlayer, InputMismatch, OutOfSync, LaunchFailed, Mod
}

internal sealed record Greeting(int Version, GameFingerprint Game, string Name, string Ticket, long Received,
    bool Resume, int ReadyRevision);
internal sealed record ReadyChange(int Revision, bool Ready);

internal static class RoomProtocol
{
    internal const int Version = 6;
    internal const int MaxDelay = 12;
    internal const int InputSize = 128;
    internal const int InputsSize = 4 * InputSize;
    internal const int FrameSize = InputsSize + 1; // delay after applying this frame
    // input history and simulation checks, followed by one physical controller
    internal const int SampleSize = 16 + InputSize;
    internal const int Prefix = 1 + sizeof(long);
    private static readonly JsonSerializerOptions Json = new()
    {
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 5
    };

    internal static bool ValidName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name.Length <= 24 && name == name.Trim() &&
        !name.EnumerateRunes().Any(r => Rune.GetUnicodeCategory(r) is UnicodeCategory.Control or
            UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or
            UnicodeCategory.PrivateUse || r == Rune.ReplacementChar);

    internal static byte[] Encode<T>(Packet type, T value)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(value, Json);
        var packet = new byte[1 + data.Length];
        packet[0] = (byte)type;
        data.CopyTo(packet, 1);
        return packet;
    }

    internal static T Decode<T>(byte[] packet, Packet type) where T : class
    {
        if (packet.Length is < 2 or > 2048 || packet[0] != (byte)type) throw Invalid();
        try { return JsonSerializer.Deserialize<T>(packet.AsSpan(1), Json) ?? throw Invalid(); }
        catch (JsonException) { throw Invalid(); }
    }

    internal static void Validate(RoomView view)
    {
        if (view.Members.Length is < 2 or > 4 || view.LocalSlot is < 2 or > 4 ||
            view.Revision < 0 || view.Delay is < 0 or > MaxDelay || !view.Running && view.Delay != 0 ||
            view.Members.Any(m => m == null || m.Slot is < 1 or > 4 || !ValidName(m.Name) || m.Ping is < 0 or > 60000) ||
            view.Members.Select(m => m.Slot).Distinct().Count() != view.Members.Length ||
            !view.Members.Any(m => m.Slot == 1 && m.Ready && m.Connected) ||
            !view.Members.Any(m => m.Slot == view.LocalSlot && m.Connected) ||
            view.Running && (view.Delay == 0 || view.Members.Any(m => !m.Ready)))
            throw Invalid();
    }

    internal static byte[] Numbered(Packet type, long index, int extra = 0)
    {
        var data = new byte[Prefix + extra];
        data[0] = (byte)type;
        BinaryPrimitives.WriteInt64BigEndian(data.AsSpan(1), index);
        return data;
    }

    internal static long Index(byte[] data, Packet type, int extra = 0)
    {
        if (data.Length != Prefix + extra || data[0] != (byte)type) throw Invalid();
        var index = BinaryPrimitives.ReadInt64BigEndian(data.AsSpan(1));
        return index >= 0 ? index : throw Invalid();
    }

    internal static InvalidDataException Invalid() => new("Unexpected netplay data.");

    internal static EndReason? Check(GameFingerprint actual, GameFingerprint expected)
    {
        if (actual.Game != expected.Game) return EndReason.Game;
        if (actual.Mod != expected.Mod) return EndReason.Mod;
        if (actual.Build != expected.Build) return EndReason.Build;
        if (actual.Content != expected.Content) return EndReason.Files;
        if (actual.ExtraMemory != expected.ExtraMemory) return EndReason.Memory;
        return null;
    }

    internal static string Describe(EndReason reason) => reason switch
    {
        EndReason.Closed => "The host closed the room.",
        EndReason.Full => "This room is full or already playing.",
        EndReason.Version => "Both launchers need the same netplay version. Check for updates.",
        EndReason.Mod => "Use the same mod, files, payload and options as the host.",
        EndReason.Game => "Select the same game, region and revision as the host.",
        EndReason.Build => "Update or rebuild this game to match the host.",
        EndReason.Files => "The game files differ. Check the original game and any modifications.",
        EndReason.Memory => "Use the same extra memory setting as the host.",
        EndReason.Expired => "Your place in the room expired. Ask the host for a new invite.",
        EndReason.Timeout => "A player could not reconnect in time. The session ended.",
        EndReason.LostPlayer => "A player left the game. The session ended.",
        EndReason.InputMismatch => "The controllers fell out of sync. The session stopped to protect your game.",
        EndReason.OutOfSync => "The games went out of sync. Start a new room.",
        EndReason.LaunchFailed => "A player could not start the game.",
        _ => "The room received incompatible netplay data."
    };
}
