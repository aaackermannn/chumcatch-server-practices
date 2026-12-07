using System;

namespace ChumCatch.Net
{
    /// <summary>
    /// The replication optimisations the server applies to one client — each can be switched on its own, so their
    /// effect can be measured one by one. <see cref="None"/> is the naive baseline: every object, to every client,
    /// in full, with floats, on every server tick.
    /// </summary>
    [Flags]
    public enum ReplicationFlags : byte
    {
        None = 0,
        /// <summary>A spatial grid: only objects within the relevance radius of the catcher (with a margin before they leave).</summary>
        Relevancy = 1,
        /// <summary>Static objects (altars, craters) sleep: sent once, then only when their state changes.</summary>
        Dormancy = 2,
        /// <summary>Only the fields that changed since what the client confirmed (by acks), not the whole state.</summary>
        Delta = 4,
        /// <summary>Positions in 2 cm steps on 16 bits, heading and speed on a byte, instead of 32-bit floats.</summary>
        Quantize = 8,
        /// <summary>Update rates and priorities by importance and distance, within a byte budget per tick.</summary>
        Rates = 16,
        /// <summary>Relevance also by the camera's direction: far objects behind the camera are not sent.</summary>
        ViewCone = 32,
        /// <summary>Moving objects: the position is re-sent only when the client's extrapolation drifts too far.</summary>
        Extrapolation = 64,

        All = Relevancy | Dormancy | Delta | Quantize | Rates | ViewCone | Extrapolation,
    }
}
