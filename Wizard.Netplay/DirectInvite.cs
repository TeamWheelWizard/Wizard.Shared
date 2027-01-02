using System.Buffers.Binary;
using System.Buffers.Text;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace WiiWizard.Core.Netplay;

internal sealed class DirectInvite(IPEndPoint endpoint, byte[] fingerprint, byte[] capability)
{
    private const string Prefix = "WW1_";
    internal const int CapabilitySize = 32;
    private const int TrailerSize = sizeof(ushort) + SHA256.HashSizeInBytes + CapabilitySize;

    internal IPEndPoint Endpoint { get; } = endpoint;
    internal byte[] Capability { get; } = capability;

    internal bool Matches(byte[] hash) => CryptographicOperations.FixedTimeEquals(hash, fingerprint);

    internal bool SameRoom(DirectInvite other) => other.Matches(fingerprint) &&
        CryptographicOperations.FixedTimeEquals(Capability, other.Capability);

    internal string WithEndpoint(IPEndPoint address) => Encode(address, fingerprint, Capability);

    // address, big-endian port, certificate SHA-256, private join capability
    internal static string Encode(IPEndPoint endpoint, byte[] hash, byte[] secret)
    {
        if (!IsUnicast(endpoint)) throw new ArgumentException("Invalid direct endpoint.", nameof(endpoint));
        var address = endpoint.Address.GetAddressBytes();
        Span<byte> data = stackalloc byte[address.Length + TrailerSize];
        address.CopyTo(data);
        BinaryPrimitives.WriteUInt16BigEndian(data[address.Length..], (ushort)endpoint.Port);
        hash.CopyTo(data[(address.Length + sizeof(ushort))..]);
        secret.CopyTo(data[^CapabilitySize..]);
        return Prefix + Base64Url.EncodeToString(data);
    }

    internal static DirectInvite? Parse(string? invite)
    {
        if (invite is null || invite.Length > 128 || !invite.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        var encoded = invite.AsSpan(Prefix.Length);
        if (!Base64Url.IsValid(encoded, out var length)) return null;
        var addressLength = length - TrailerSize;
        if (addressLength is not (4 or 16)) return null;

        var data = Base64Url.DecodeFromChars(encoded);
        if (!encoded.SequenceEqual(Base64Url.EncodeToString(data))) return null;

        var address = new IPAddress(data.AsSpan(0, addressLength));
        var port = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(addressLength));
        var endpoint = new IPEndPoint(address, port);
        if (!IsUnicast(endpoint)) return null;
        return new DirectInvite(endpoint, data[(addressLength + sizeof(ushort))..^CapabilitySize], data[^CapabilitySize..]);
    }

    private static bool IsUnicast(IPEndPoint endpoint)
    {
        if (endpoint.Port == 0) return false;
        var address = endpoint.Address;
        if (address.AddressFamily == AddressFamily.InterNetwork)
            return address.GetAddressBytes()[0] is > 0 and < 224;
        return address.ScopeId == 0 && !address.IsIPv4MappedToIPv6 && !address.Equals(IPAddress.IPv6Any)
            && !address.IsIPv6Multicast && !address.IsIPv6LinkLocal;
    }
}
