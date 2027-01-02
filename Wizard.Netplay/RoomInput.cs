using System.IO.Hashing;
using System.Text;

namespace WiiWizard.Core.Netplay;

public sealed record RoomGamepad(string Id, string Name, string? Selector);

public static class RoomInput
{
    public const string Variable = "WIICOMPILED_NETPLAY_INPUT";
    public const string Physical = "physical";

    public static string Gamepad(string selector, bool mapped) => (mapped ? "mapped:" : "gamecube:") + selector;

    public static (uint Instance, RoomGamepad Device)[] Identify(IEnumerable<(uint Instance, string Guid, string Name)> pads,
        Func<uint, string?>? pathForId = null)
    {
        // the runtime numbers identical guids by sdl instance order, independently of display names
        var ordered = pads.OrderBy(pad => pad.Instance).ToArray();
        var slots = new Dictionary<string, int>();
        var labels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var paths = ordered.ToDictionary(pad => pad.Instance, pad => pathForId?.Invoke(pad.Instance));
        return ordered.Select(pad =>
        {
            var slot = slots[pad.Guid] = slots.GetValueOrDefault(pad.Guid) + 1;
            var id = slot == 1 ? pad.Guid : $"{pad.Guid}:{slot}";
            var label = pad.Name;
            for (int n = 2; !labels.Add(label); n++) label = $"{pad.Name} ({n})";
            // capture the path before a long launch can reorder the guid ordinals.
            var path = paths[pad.Instance];
            var ambiguous = ordered.Any(other => other.Instance != pad.Instance && other.Guid == pad.Guid &&
                (string.IsNullOrEmpty(path) || paths[other.Instance] == path));
            string? selector = ambiguous ? null : string.IsNullOrEmpty(path) ? pad.Guid :
                FormattableString.Invariant($"{pad.Guid}@{XxHash3.HashToUInt64(Encoding.UTF8.GetBytes(path))}");
            return (pad.Instance, new RoomGamepad(id, label, selector));
        }).ToArray();
    }
}
