using Packet.Ax25.Sdl;

namespace Packet.Ax25.Session;

/// <summary>
/// An action verb in a table has no binding in <see cref="ActionDispatcher"/>. Raised for a verb
/// of a machine packet.net does not run (physical layer, link multiplexer, reassembler,
/// management data-link subroutines), or for a verb a new Packet.Ax25.Sdl version added to a
/// machine it does run; the table-surface test names every such verb before it can run.
/// </summary>
public sealed class SdlVerbNotBoundException : InvalidOperationException
{
    /// <summary>The verb that has no binding.</summary>
    public Ax25ActionVerb Verb { get; }

    /// <param name="verb">The unbound verb.</param>
    public SdlVerbNotBoundException(Ax25ActionVerb verb)
        : base($"Ax25ActionVerb.{verb} is not bound in ActionDispatcher.")
    {
        Verb = verb;
    }
}

/// <summary>
/// A guard atom in a table has no binding in <see cref="Ax25SessionBindings"/>. See
/// <see cref="SdlVerbNotBoundException"/>.
/// </summary>
public sealed class SdlGuardNotBoundException : InvalidOperationException
{
    /// <summary>The atom that has no binding.</summary>
    public Ax25Guard Atom { get; }

    /// <param name="atom">The unbound atom.</param>
    public SdlGuardNotBoundException(Ax25Guard atom)
        : base($"Ax25Guard.{atom} is not bound in Ax25SessionBindings.")
    {
        Atom = atom;
    }
}
