using System;

namespace ChumCatch.Net
{
    /// <summary>What lives in the room besides the catchers.</summary>
    public enum EntityKind : byte
    {
        /// <summary>A wild chum wandering around its home: moves, stops, now and then runs.</summary>
        Chum = 1,
        /// <summary>An altar: stands still; its state changes when someone spins it or sets a lure.</summary>
        Altar = 2,
        /// <summary>A crater: stands still; its team, defender and raid change now and then.</summary>
        Crater = 3,
    }

    /// <summary>Which parts of an object an update carries.</summary>
    [Flags]
    public enum EntityFields : byte
    {
        None = 0,
        /// <summary>Kind and species: the client creates the object.</summary>
        Create = 1,
        Position = 2,
        Heading = 4,
        Speed = 8,
        State = 16,
        Extra = 32,
        /// <summary>The object is no longer relevant to this client: remove it.</summary>
        Gone = 128,

        Everything = Create | Position | Heading | Speed | State | Extra,
    }

    /// <summary>Chum moods in <see cref="EntityState.State"/>.</summary>
    public static class ChumMood
    {
        public const byte Idle = 0, Walk = 1, Run = 2;
    }

    /// <summary>Altar bits in <see cref="EntityState.State"/>.</summary>
    public static class AltarBits
    {
        public const byte Cooldown = 1, Lure = 2;
    }

    /// <summary>Crater bits in <see cref="EntityState.State"/>: the team in the low two bits, then a raid.</summary>
    public static class CraterBits
    {
        public const byte TeamMask = 3, Raid = 4;
    }

    /// <summary>
    /// The replicated state of one object. Position is in metres east/north of the room origin, heading in degrees
    /// clockwise from north, speed in m/s. <see cref="Extra"/> is the chum's level or the crater's defender species.
    /// </summary>
    public struct EntityState
    {
        public EntityKind Kind;
        public byte Species;
        public byte State;
        public byte Extra;
        public float X, Z, Heading, Speed;

        public bool IsStatic => Kind != EntityKind.Chum;

        /// <summary>The fields that differ (exact compare: quantise both sides first when quantising).</summary>
        public EntityFields Diff(in EntityState o)
        {
            var f = EntityFields.None;
            if (Kind != o.Kind || Species != o.Species) f |= EntityFields.Create;
            if (X != o.X || Z != o.Z) f |= EntityFields.Position;
            if (Heading != o.Heading) f |= EntityFields.Heading;
            if (Speed != o.Speed) f |= EntityFields.Speed;
            if (State != o.State) f |= EntityFields.State;
            if (Extra != o.Extra) f |= EntityFields.Extra;
            return f;
        }

        /// <summary>Copies the given fields from <paramref name="from"/>.</summary>
        public void Merge(in EntityState from, EntityFields fields)
        {
            if ((fields & EntityFields.Create) != 0) { Kind = from.Kind; Species = from.Species; }
            if ((fields & EntityFields.Position) != 0) { X = from.X; Z = from.Z; }
            if ((fields & EntityFields.Heading) != 0) Heading = from.Heading;
            if ((fields & EntityFields.Speed) != 0) Speed = from.Speed;
            if ((fields & EntityFields.State) != 0) State = from.State;
            if ((fields & EntityFields.Extra) != 0) Extra = from.Extra;
        }

        /// <summary>The same state as the client will see it after quantisation.</summary>
        public EntityState Quantized()
        {
            var q = this;
            q.X = NetQuant.Pos(NetQuant.Pos(X));
            q.Z = NetQuant.Pos(NetQuant.Pos(Z));
            q.Heading = NetQuant.Heading(NetQuant.Heading(Heading));
            q.Speed = NetQuant.Speed(NetQuant.Speed(Speed));
            return q;
        }

        /// <summary>Where the object would be after <paramref name="seconds"/> at its heading and speed.</summary>
        public void Extrapolate(double seconds, out float x, out float z)
        {
            double h = Heading * Math.PI / 180.0;
            x = (float)(X + Math.Sin(h) * Speed * seconds);
            z = (float)(Z + Math.Cos(h) * Speed * seconds);
        }
    }

    /// <summary>
    /// Fixed-point encodings, like the engine's quantised vectors: position in 2 cm steps on a signed 16-bit value
    /// (±655 m — the room is 600 m), heading in 1/256 of a turn, speed in 0.1 m/s on a byte.
    /// </summary>
    public static class NetQuant
    {
        public const float PosStep = 0.02f;
        public const float SpeedStep = 0.1f;

        public static short Pos(float metres)
        {
            double v = Math.Round(metres / PosStep);
            return (short)Math.Max(short.MinValue, Math.Min(short.MaxValue, v));
        }

        public static float Pos(short q) => q * PosStep;

        public static byte Heading(float degrees)
        {
            double turns = degrees / 360.0;
            turns -= Math.Floor(turns);
            return (byte)((int)Math.Round(turns * 256) & 0xFF);
        }

        public static float Heading(byte q) => q * (360f / 256f);

        public static byte Speed(float mps) => (byte)Math.Max(0, Math.Min(255, Math.Round(mps / SpeedStep)));

        public static float Speed(byte q) => q * SpeedStep;
    }
}
