namespace ChumCatch.Net
{
    /// <summary>Why the server turned a dash down (or that it took it).</summary>
    public enum DashVerdict : byte
    {
        None = 0,
        Accepted = 1,
        Cooldown = 2,
        NoStamina = 3,
        AlreadyDashing = 5,
    }

    /// <summary>
    /// Everything that decides where a catcher goes next: position in the room (metres east and north of its
    /// origin), facing, stamina and the dash timers. Timers count simulation steps (<see cref="Tick"/> counts the
    /// steps taken), so client and server reach the same numbers without sharing a clock — and a client that sends
    /// more steps than real time allows does not get its cooldown over sooner on the server.
    /// </summary>
    public struct CatcherState
    {
        public float X;
        public float Z;
        /// <summary>Degrees clockwise from north.</summary>
        public float Heading;
        public float Stamina;
        public uint Tick;
        /// <summary>The dash runs while <see cref="Tick"/> is below this.</summary>
        public uint DashUntil;
        /// <summary>No new dash before this step.</summary>
        public uint DashReadyAt;
        public float DashDirX;
        public float DashDirZ;
        /// <summary>Speed of the last step, metres per second (for the walk / run animation).</summary>
        public float Speed;

        public bool Dashing => Tick < DashUntil;

        public const int Size = 4 * 4 + 4 * 3 + 4 * 2 + 4;

        public void Write(PacketWriter w)
        {
            w.F32(X);
            w.F32(Z);
            w.F32(Heading);
            w.F32(Stamina);
            w.U32(Tick);
            w.U32(DashUntil);
            w.U32(DashReadyAt);
            w.F32(DashDirX);
            w.F32(DashDirZ);
            w.F32(Speed);
        }

        public static CatcherState Read(PacketReader r) => new CatcherState
        {
            X = r.F32(),
            Z = r.F32(),
            Heading = r.F32(),
            Stamina = r.F32(),
            Tick = r.U32(),
            DashUntil = r.U32(),
            DashReadyAt = r.U32(),
            DashDirX = r.F32(),
            DashDirZ = r.F32(),
            Speed = r.F32(),
        };

        public static CatcherState Spawn(float x, float z, MotorRules rules) => new CatcherState
        {
            X = x,
            Z = z,
            Stamina = rules.StaminaMax,
        };
    }
}
