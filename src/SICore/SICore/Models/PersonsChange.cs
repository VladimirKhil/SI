using SIData;

namespace SICore.Models;

/// <summary>
/// Defines a kind of showman or players change.
/// </summary>
public enum PersonsChangeKind
{
    /// <summary>
    /// A person has taken a place (joined the game or moved from viewers).
    /// </summary>
    Joined,

    /// <summary>
    /// A person has disconnected and the place has become free.
    /// </summary>
    Disconnected,

    /// <summary>
    /// A person has been removed from the place by the host (and became a viewer).
    /// </summary>
    Freed,

    /// <summary>
    /// A person at the place has been replaced. Two places are affected when persons are swapped.
    /// </summary>
    Replaced,

    /// <summary>
    /// A place type has been switched between human and computer.
    /// </summary>
    TypeChanged,

    /// <summary>
    /// A new player table has been added.
    /// </summary>
    TableAdded,

    /// <summary>
    /// A player table has been removed. Indices of the subsequent players are shifted.
    /// </summary>
    TableRemoved,
}

/// <summary>
/// Defines an affected showman or player place.
/// </summary>
/// <param name="Role">Place role (showman or player).</param>
/// <param name="Index">Player index; -1 for showman.</param>
/// <param name="OldName">Name at the place before the change; null for an added table.</param>
/// <param name="NewName">Name at the place after the change; null for a removed table.</param>
public sealed record PersonPlaceChange(GameRole Role, int Index, string? OldName, string? NewName);

/// <summary>
/// Describes a change of showman and players.
/// </summary>
/// <param name="Kind">Change kind.</param>
/// <param name="Places">Affected places.</param>
/// <param name="Persons">Snapshot of showman and players after the change.</param>
/// <param name="WithError">Was a disconnection caused by an error.</param>
public sealed record PersonsChange(
    PersonsChangeKind Kind,
    IReadOnlyList<PersonPlaceChange> Places,
    IReadOnlyList<ConnectionPersonData> Persons,
    bool WithError = false);
