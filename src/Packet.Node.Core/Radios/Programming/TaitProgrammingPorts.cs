using System.Text.RegularExpressions;
using Packet.Node.Core.Configuration;
using Packet.Node.Core.Modems;
using Packet.Node.Core.Rigs;

namespace Packet.Node.Core.Radios.Programming;

/// <summary>A serial port on this machine, and whether a Tait can be programmed through it.</summary>
/// <param name="DevicePath">The path to send back as <c>programmingPort</c>: the by-id path where
/// there is an unambiguous one, else the kernel name.</param>
/// <param name="Name">What the USB device calls itself, or null when it cannot be told apart.</param>
/// <param name="Usable">Whether a programming run may use it.</param>
/// <param name="Reason">Why it may not, when it may not.</param>
public sealed record TaitProgrammingPort(string DevicePath, string? Name, bool Usable, string? Reason);

/// <summary>
/// The serial ports a programming lead could be on. A Tait is programmed through its microphone
/// socket only, which is usually not where the port's own modem or radio control is connected, so
/// the operator picks the lead. This is the one authority on which ports may be picked: the panel's
/// list and the start of a run both come from here.
/// </summary>
internal static partial class TaitProgrammingPorts
{
    /// <summary>List the serial ports on this machine for a run on <paramref name="port"/>.</summary>
    /// <param name="config">The node's config, for the devices its other ports name.</param>
    /// <param name="port">The port whose radio is to be programmed.</param>
    /// <param name="live">Device path to user, for radios other ports have open. A radio bound by its
    /// serial number names no device in the config.</param>
    /// <param name="devices">Test seam: the serial devices present.</param>
    /// <param name="byId">Test seam: a device's by-id path.</param>
    /// <param name="product">Test seam: a device's USB product name.</param>
    internal static IReadOnlyList<TaitProgrammingPort> List(
        NodeConfig config,
        PortConfig port,
        IReadOnlyDictionary<string, string>? live = null,
        IReadOnlyList<string>? devices = null,
        Func<string, string?>? byId = null,
        Func<string, string?>? product = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(port);
        byId ??= new SerialByIdResolver().Resolve;
        product ??= UsbProduct;
        var claimed = new Dictionary<string, string>(ClaimedSerialDevices.Collect(config), StringComparer.Ordinal);
        foreach (var (path, user) in live ?? new Dictionary<string, string>())
        {
            claimed.TryAdd(ClaimedSerialDevices.Canonicalise(path), user);
        }

        // A radio controlled through the microphone socket is programmed over that same lead.
        string? own = string.IsNullOrWhiteSpace(port.Radio?.Port)
            ? null
            : ClaimedSerialDevices.Canonicalise(port.Radio.Port);

        return [.. (devices ?? ModemScanner.EnumerateCandidateDevices()).Select(device =>
        {
            string canonical = ClaimedSerialDevices.Canonicalise(device);
            string? link = byId(device);
            string? name = link is null ? product(device) : Path.GetFileName(link);
            string? reason = InternalBoardReason(name);
            if (reason is null && canonical != own && claimed.TryGetValue(canonical, out string? user))
            {
                reason = $"in use by {user}";
            }

            return new TaitProgrammingPort(link ?? device, name, reason is null, reason);
        })];
    }

    /// <summary>
    /// Why a port of an M9TWM internal CM108 board cannot program, or null when
    /// <paramref name="name"/> is not one. The radio does not offer its programming interface on the
    /// internal options connector, but it does obey the programmer's <c>^</c> reset there, so a run
    /// would restart the radio over and over while it waited.
    /// </summary>
    internal static string? InternalBoardReason(string? name) =>
        name is not null && InternalBoard().IsMatch(name)
            ? "the internal board's own port: the radio can only be programmed through its microphone socket"
            : null;

    /// <summary>As <see cref="InternalBoardReason"/>, for a device path of either form.</summary>
    internal static string? InternalBoardReasonFor(string devicePath) =>
        InternalBoardReason(Path.GetFileName(devicePath))
        ?? InternalBoardReason(Path.GetFileName(new SerialByIdResolver().Resolve(devicePath)))
        ?? InternalBoardReason(UsbProduct(devicePath));

    /// <summary>The USB product name behind a serial device, or null. The by-id name is missing when
    /// two boards share one, and a board must be recognised then too.</summary>
    private static string? UsbProduct(string devicePath)
    {
        try
        {
            string tty = Path.GetFileName(ClaimedSerialDevices.Canonicalise(devicePath));
            // device links to the port, below the USB interface, below the USB device.
            var port = new DirectoryInfo($"/sys/class/tty/{tty}/device").ResolveLinkTarget(returnFinalTarget: true);
            for (var dir = port is null ? null : new DirectoryInfo(port.FullName); dir is not null; dir = dir.Parent)
            {
                string file = Path.Combine(dir.FullName, "product");
                if (File.Exists(file))
                {
                    return File.ReadAllText(file).Trim();
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // No sysfs, or the device went away: it just has no name.
        }

        return null;
    }

    [GeneratedRegex("Tait(Interface|Programming)(_|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex InternalBoard();
}
