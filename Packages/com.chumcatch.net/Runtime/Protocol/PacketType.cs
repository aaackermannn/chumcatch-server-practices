namespace ChumCatch.Net
{
    /// <summary>
    /// The first byte of every datagram. 1–3 and 10–11 keep the numbers of the course's base protocol; 20+ are the
    /// real-time session messages.
    /// </summary>
    public enum PacketType : byte
    {
        /// <summary>Client → server: the latest movement inputs (not positions), sent several times over for loss.</summary>
        Movement = 1,
        Shoot = 2,
        Ack = 3,
        KeyExchange = 10,
        Encrypted = 11,

        /// <summary>Client → server: join the room (protocol version, name, where to spawn).</summary>
        Hello = 20,
        /// <summary>Server → client: the player's id, the room origin, the movement rules and the spawn point.</summary>
        Welcome = 21,
        /// <summary>Server → client: the authoritative state of this catcher and of the others around.</summary>
        State = 22,
        /// <summary>Server → client: ids and names of the catchers in the room.</summary>
        Roster = 23,
        /// <summary>Server → client: the join was refused (wrong version, room full).</summary>
        Reject = 24,
        /// <summary>Either way: leaving.</summary>
        Bye = 25,
        /// <summary>Server → client: objects of the room (chums, altars, craters) — see <see cref="WorldCodec"/>.</summary>
        World = 26,
    }

    public static class NetProtocol
    {
        /// <summary>3: key exchange and sealed packets (practice 6); 2: the room's objects (practice 5).</summary>
        public const ushort Version = 3;
        public const int DefaultPort = 9000;
        /// <summary>Kept under the usual internet MTU minus IP/UDP headers, so no datagram is fragmented.</summary>
        public const int MaxPacket = 1200;
        /// <summary>The largest plain datagram: sealed, it grows by <see cref="SecureChannel.Overhead"/> and must still fit <see cref="MaxPacket"/>.</summary>
        public const int MaxPlainPacket = MaxPacket - SecureChannel.Overhead;
        public const int HeaderSize = 5;
    }
}
