using System.Globalization;
using System.Net.Sockets;

namespace WiiWizard.Core.Netplay;

// The game key lets a cold launch select a library entry. It's only a hint.
// The authenticated handshake still checks the local game and runtime fingerprints.
public readonly record struct PlayInvite(string GameKey, string Code)
{
    public bool RequiresIPv6 => DirectInvite.Parse(Code)?.Endpoint.AddressFamily == AddressFamily.InterNetworkV6;
    public string Encode() => $"{GameKey}.{Code}";

    public static PlayInvite? Parse(string? value)
    {
        if (value is not { Length: > 0 and <= 128 }) return null;
        int split = value.IndexOf('.');
        if (split is < 8 or > 10 || value[6] != '-' ||
            !byte.TryParse(value.AsSpan(7, split - 7), NumberStyles.None, CultureInfo.InvariantCulture, out var revision) ||
            revision.ToString(CultureInfo.InvariantCulture).Length != split - 7 ||
            !value[..6].All(c => char.IsAsciiLetterOrDigit(c)) || !DirectPeer.IsValidInvite(value[(split + 1)..]))
            return null;
        return new(value[..split], value[(split + 1)..]);
    }

    public override string ToString() => $"Invite to {GameKey}";
}

public sealed record PlayJoinRequest(string Name, Func<bool> IsCurrent, Func<bool, bool> Respond);

public enum InviteStatus { Offline, Pending, Published }

public interface IPlayInvites
{
    InviteStatus Status { get; }
    event Action? Changed;
    event Action<string>? Received;
    event Action<PlayJoinRequest>? Requested;
    Task<bool> EnableLinksAsync(CancellationToken ct);
    void Advertise(string title, string partyId, int players, string? code);
    void Clear();
}
