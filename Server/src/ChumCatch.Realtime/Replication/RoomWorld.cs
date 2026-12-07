using System;
using System.Collections.Generic;
using ChumCatch.Net;

namespace ChumCatch.Realtime.Replication
{
    /// <summary>One object of the room on the server.</summary>
    public sealed class WorldObject
    {
        public ushort Id;
        public EntityState State;
        /// <summary>Grows on every change other than motion (state, extra): what dormant objects wake up on.</summary>
        public int Version;
        public float HomeX, HomeZ;

        // The chum's wandering: the current phase, how long it lasts and how fast it turns meanwhile.
        internal double PhaseLeft;
        internal float TurnRate;
        // Altars and craters: when the next event happens.
        internal double NextEventIn;
        internal double CooldownLeft, LureLeft, RaidLeft;
    }

    /// <summary>
    /// The objects of the room besides the catchers: wild chums wandering around their homes (stand, walk in
    /// straight lines or gentle curves, now and then run), altars that go on cooldown when spun and get lures, and
    /// craters that change team, defender and raids. Everything follows one seed, so two runs with the same seed
    /// produce the same world — the baseline and the optimised replication are measured on the same traffic.
    /// </summary>
    public sealed class RoomWorld
    {
        public const float DefaultRadius = 450f;

        readonly List<WorldObject> _objects = new List<WorldObject>();
        readonly Dictionary<ushort, WorldObject> _byId = new Dictionary<ushort, WorldObject>();
        SplitMix64 _rng;

        public IReadOnlyList<WorldObject> Objects => _objects;
        public SpatialGrid Grid { get; } = new SpatialGrid(64f);
        public ulong Seed { get; private set; }
        /// <summary>Changes when the world is generated anew (the room moved): replicators start over.</summary>
        public int Generation { get; private set; }
        public int Chums { get; private set; }
        public int Altars { get; private set; }
        public int Craters { get; private set; }

        public bool TryGet(ushort id, out WorldObject o) => _byId.TryGetValue(id, out o);

        public void Generate(ulong seed, int chums = 48, int altars = 24, int craters = 8, float radius = DefaultRadius)
        {
            Seed = seed;
            Generation++;
            _rng = new SplitMix64(seed);
            _objects.Clear();
            _byId.Clear();
            Grid.Clear();
            Chums = chums;
            Altars = altars;
            Craters = craters;
            ushort id = 1;

            for (int i = 0; i < altars; i++)
            {
                var o = Place(id++, EntityKind.Altar, radius);
                o.NextEventIn = _rng.Range(5, 40);
            }
            for (int i = 0; i < craters; i++)
            {
                var o = Place(id++, EntityKind.Crater, radius);
                o.State.State = (byte)_rng.Int(0, 4); // 0 — nobody's yet, 1–3 a team
                o.State.Extra = o.State.State == 0 ? (byte)0 : (byte)_rng.Int(1, 81);
                o.NextEventIn = _rng.Range(20, 90);
            }
            for (int i = 0; i < chums; i++)
            {
                var o = Place(id++, EntityKind.Chum, radius);
                o.State.Species = (byte)_rng.Int(1, 81);
                o.State.Extra = (byte)_rng.Int(1, 31); // level
                o.State.Heading = (float)_rng.Range(0, 360);
                StartPhase(o);
            }
        }

        WorldObject Place(ushort id, EntityKind kind, float radius)
        {
            // Uniform over the disc: sqrt of a uniform number for the distance.
            double a = _rng.Range(0, Math.PI * 2);
            double d = Math.Sqrt(_rng.Next01()) * radius;
            var o = new WorldObject
            {
                Id = id,
                State = new EntityState { Kind = kind, X = (float)(Math.Sin(a) * d), Z = (float)(Math.Cos(a) * d) },
            };
            o.HomeX = o.State.X;
            o.HomeZ = o.State.Z;
            _objects.Add(o);
            _byId[id] = o;
            Grid.Insert(id, o.State.X, o.State.Z);
            return o;
        }

        /// <summary>Advances the world by <paramref name="dt"/> seconds.</summary>
        public void Step(double dt)
        {
            foreach (var o in _objects)
            {
                switch (o.State.Kind)
                {
                    case EntityKind.Chum: StepChum(o, dt); break;
                    case EntityKind.Altar: StepAltar(o, dt); break;
                    case EntityKind.Crater: StepCrater(o, dt); break;
                }
            }
        }

        void StepChum(WorldObject o, double dt)
        {
            o.PhaseLeft -= dt;
            if (o.PhaseLeft <= 0) StartPhase(o);
            ref var s = ref o.State;
            if (s.Speed <= 0) return;
            s.Heading = (float)((s.Heading + o.TurnRate * dt) % 360.0 + 360.0) % 360f;
            double h = s.Heading * Math.PI / 180.0;
            float oldX = s.X, oldZ = s.Z;
            s.X += (float)(Math.Sin(h) * s.Speed * dt);
            s.Z += (float)(Math.Cos(h) * s.Speed * dt);
            Grid.Move(o.Id, oldX, oldZ, s.X, s.Z);
        }

        void StartPhase(WorldObject o)
        {
            ref var s = ref o.State;
            double roll = _rng.Next01();
            float awayX = s.X - o.HomeX, awayZ = s.Z - o.HomeZ;
            bool far = awayX * awayX + awayZ * awayZ > 35f * 35f;
            byte mood;
            if (s.State != ChumMood.Idle && roll < 0.4) mood = ChumMood.Idle;
            else if (roll < 0.85) mood = ChumMood.Walk;
            else mood = ChumMood.Run;
            if (mood != s.State) o.Version++;
            s.State = mood;

            if (mood == ChumMood.Idle)
            {
                s.Speed = 0;
                o.TurnRate = 0;
                o.PhaseLeft = _rng.Range(2, 6);
                return;
            }
            // Head back home when it wandered off; otherwise somewhere new.
            s.Heading = far
                ? (float)((Math.Atan2(-awayX, -awayZ) * 180.0 / Math.PI + _rng.Range(-25, 25) + 360.0) % 360.0)
                : (float)_rng.Range(0, 360);
            // Half the walks are straight lines (extrapolated exactly), the rest gentle curves.
            o.TurnRate = _rng.Next01() < 0.5 ? 0f : (float)_rng.Range(-12, 12);
            if (mood == ChumMood.Walk)
            {
                s.Speed = (float)_rng.Range(1.0, 1.8);
                o.PhaseLeft = _rng.Range(4, 10);
            }
            else
            {
                s.Speed = (float)_rng.Range(3.5, 5.0);
                o.PhaseLeft = _rng.Range(1.5, 3);
            }
        }

        void StepAltar(WorldObject o, double dt)
        {
            ref var s = ref o.State;
            byte before = s.State;
            if ((s.State & AltarBits.Cooldown) != 0 && (o.CooldownLeft -= dt) <= 0) s.State &= unchecked((byte)~AltarBits.Cooldown);
            if ((s.State & AltarBits.Lure) != 0 && (o.LureLeft -= dt) <= 0) s.State &= unchecked((byte)~AltarBits.Lure);
            if ((o.NextEventIn -= dt) <= 0)
            {
                // Somebody spun it (cooldown), now and then with a lure.
                o.NextEventIn = _rng.Range(20, 60);
                s.State |= AltarBits.Cooldown;
                o.CooldownLeft = _rng.Range(10, 25);
                if (_rng.Next01() < 0.25)
                {
                    s.State |= AltarBits.Lure;
                    o.LureLeft = _rng.Range(30, 60);
                }
            }
            if (s.State != before) o.Version++;
        }

        void StepCrater(WorldObject o, double dt)
        {
            ref var s = ref o.State;
            byte state = s.State, extra = s.Extra;
            if ((s.State & CraterBits.Raid) != 0 && (o.RaidLeft -= dt) <= 0) s.State &= unchecked((byte)~CraterBits.Raid);
            if ((o.NextEventIn -= dt) <= 0)
            {
                o.NextEventIn = _rng.Range(30, 90);
                if (_rng.Next01() < 0.3 && (s.State & CraterBits.Raid) == 0)
                {
                    s.State |= CraterBits.Raid;
                    o.RaidLeft = _rng.Range(20, 40);
                }
                else
                {
                    // Taken over: a new team and a new defender.
                    int team = _rng.Int(1, 4);
                    s.State = (byte)((s.State & ~CraterBits.TeamMask) | team);
                    s.Extra = (byte)_rng.Int(1, 81);
                }
            }
            if (s.State != state || s.Extra != extra) o.Version++;
        }
    }

    /// <summary>A small seeded generator (SplitMix64): the same seed gives the same world on every machine.</summary>
    public struct SplitMix64
    {
        ulong _state;

        public SplitMix64(ulong seed) => _state = seed;

        public ulong NextU64()
        {
            ulong z = _state += 0x9E3779B97F4A7C15UL;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            return z ^ (z >> 31);
        }

        /// <summary>Uniform in [0, 1).</summary>
        public double Next01() => (NextU64() >> 11) * (1.0 / (1UL << 53));

        public double Range(double min, double max) => min + (max - min) * Next01();

        /// <summary>Uniform integer in [min, max).</summary>
        public int Int(int min, int max) => min + (int)(Next01() * (max - min));
    }
}
