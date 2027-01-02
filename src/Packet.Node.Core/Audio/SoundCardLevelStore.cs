using System.Text.Json;

namespace Packet.Node.Core.Audio;

/// <summary>The levels set for one sound card. A null has never been set.</summary>
/// <param name="ReceiveDb">The capture level, as the card read it back.</param>
/// <param name="TransmitDb">The transmit level: the card's control plus the software part.</param>
/// <param name="TrimDb">The software part of it, for when the card's mixer cannot be reached.</param>
internal sealed record SavedCardLevels(double? ReceiveDb = null, double? TransmitDb = null, double TrimDb = 0)
{
    /// <summary>Whether either level has been set here, from when the node owns the card's mixer.</summary>
    public bool Any => ReceiveDb is not null || TransmitDb is not null;
}

/// <summary>
/// The levels the node holds, one entry for each physical sound card, in
/// <c>audio-levels.json</c> in the node's state directory.
/// </summary>
/// <remarks>
/// Keyed by the card and not by the port: a level belongs to one sound card and the radio wired to it.
/// A port pointed at another card starts with that card's own levels, not with ones that would
/// over-deviate its radio.
/// </remarks>
internal sealed class SoundCardLevelStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly string path;
    private readonly Dictionary<string, SavedCardLevels> levels;

    /// <param name="directory">The node's state directory.</param>
    /// <param name="problem">Why a file that is there could not be used, or null.</param>
    public SoundCardLevelStore(string directory, out string? problem)
    {
        path = Path.Combine(directory, "audio-levels.json");
        problem = null;
        levels = [];
        try
        {
            if (File.Exists(path)
                && JsonSerializer.Deserialize<Dictionary<string, SavedCardLevels?>>(File.ReadAllText(path), Json) is { } read)
            {
                foreach ((string card, SavedCardLevels? saved) in read)
                {
                    if (saved is not null)
                    {
                        levels[card] = saved;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            problem = $"{path}: {ex.Message}";
        }
    }

    public SavedCardLevels For(string card) => levels.GetValueOrDefault(card) ?? new SavedCardLevels();

    /// <summary>Saves through a temporary file, so that a power cut leaves the old levels or the new.
    /// Throws when they cannot be written; they are then in force only until the node stops.</summary>
    public void Save(string card, SavedCardLevels saved)
    {
        levels[card] = saved;
        string temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(levels, Json) + "\n");
        File.Move(temporary, path, overwrite: true);
    }
}
