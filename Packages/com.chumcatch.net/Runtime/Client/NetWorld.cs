using System;
using System.Collections.Generic;

namespace ChumCatch.Net
{
    /// <summary>An object of the room as this client knows it.</summary>
    public sealed class WorldEntity
    {
        public ushort Id;
        /// <summary>The latest state from the server.</summary>
        public EntityState State;
        /// <summary>Server time of the latest position: the base the client extrapolates from.</summary>
        public double PositionTimeMs;
        /// <summary>Where to draw it: the extrapolated position, smoothed.</summary>
        public float ShowX, ShowZ, ShowHeading;
        /// <summary>Changes when anything but the motion changes (state, extra, species) — views refresh on it.</summary>
        public int Version;

        /// <summary>Newest packet number per field: fields of a late packet still apply if nothing newer came.</summary>
        internal readonly ushort[] FieldSeq = new ushort[6];
        internal bool Shown;
    }

    /// <summary>
    /// The client's copy of the room's objects, fed by WORLD packets. Updates are merged field by field — a packet
    /// that arrives late still brings the fields nothing newer has replaced, since the server counts them as
    /// delivered once the client acknowledged the packet. Objects are drawn at their extrapolated position (heading ×
    /// speed since the last position), which is what lets the server send positions rarely.
    /// </summary>
    public sealed class NetWorld
    {
        /// <summary>Extrapolation stops after this long without a position, rather than run off.</summary>
        const double MaxExtrapolationMs = 1500;
        /// <summary>Corrections bigger than this snap instead of gliding.</summary>
        const float SnapDistance = 8f;

        readonly Dictionary<ushort, WorldEntity> _entities = new Dictionary<ushort, WorldEntity>();
        readonly Dictionary<ushort, ushort> _goneAt = new Dictionary<ushort, ushort>();
        byte _epoch;
        bool _haveEpoch;

        public Dictionary<ushort, WorldEntity>.ValueCollection Entities => _entities.Values;
        public int Count => _entities.Count;
        /// <summary>Updates applied so far (one object in one packet = one update).</summary>
        public long UpdatesApplied { get; private set; }

        public event Action<WorldEntity> Added;
        public event Action<WorldEntity> Removed;

        public bool TryGet(ushort id, out WorldEntity e) => _entities.TryGetValue(id, out e);

        public void Clear()
        {
            if (Removed != null)
                foreach (var e in _entities.Values) Removed(e);
            _entities.Clear();
            _goneAt.Clear();
        }

        /// <summary>Forgets the epoch too: the next WORLD packet starts a new view (a new connection).</summary>
        public void Reset()
        {
            Clear();
            _haveEpoch = false;
        }

        static bool Newer(ushort a, ushort b) => (short)(a - b) > 0;

        /// <summary>Applies the payload of WORLD packet number <paramref name="seq"/>.</summary>
        public void Apply(PacketReader r, ushort seq)
        {
            WorldCodec.ReadHeader(r, out uint serverTime, out byte epoch, out bool quantized, out int count);
            if (r.Failed) return;
            if (!_haveEpoch || epoch != _epoch)
            {
                if (_haveEpoch && (sbyte)(epoch - _epoch) < 0) return; // a late packet of the old view
                Clear();
                _epoch = epoch;
                _haveEpoch = true;
            }

            for (int i = 0; i < count; i++)
            {
                var u = WorldCodec.Read(r, quantized);
                if (r.Failed) return;
                _entities.TryGetValue(u.Id, out var e);

                if ((u.Fields & EntityFields.Gone) != 0)
                {
                    if (e != null && !Newer(seq, Latest(e))) continue;
                    if (e != null)
                    {
                        _entities.Remove(u.Id);
                        Removed?.Invoke(e);
                    }
                    _goneAt[u.Id] = seq;
                    continue;
                }

                if (e == null)
                {
                    if (_goneAt.TryGetValue(u.Id, out ushort gone) && !Newer(seq, gone)) continue; // older than its removal
                    if ((u.Fields & EntityFields.Create) == 0) continue; // the creating update is still on its way
                    e = new WorldEntity { Id = u.Id };
                    for (int f = 0; f < e.FieldSeq.Length; f++) e.FieldSeq[f] = (ushort)(seq - 1);
                    _entities[u.Id] = e;
                    _goneAt.Remove(u.Id);
                    Merge(e, u, seq, serverTime);
                    e.ShowX = e.State.X;
                    e.ShowZ = e.State.Z;
                    e.ShowHeading = e.State.Heading;
                    e.Shown = true;
                    UpdatesApplied++;
                    Added?.Invoke(e);
                    continue;
                }

                Merge(e, u, seq, serverTime);
                UpdatesApplied++;
            }
        }

        static ushort Latest(WorldEntity e)
        {
            ushort m = e.FieldSeq[0];
            for (int f = 1; f < e.FieldSeq.Length; f++)
                if (Newer(e.FieldSeq[f], m)) m = e.FieldSeq[f];
            return m;
        }

        static void Merge(WorldEntity e, in EntityUpdate u, ushort seq, uint serverTime)
        {
            var take = EntityFields.None;
            for (int f = 0; f < 6; f++)
            {
                var bit = (EntityFields)(1 << f);
                if ((u.Fields & bit) == 0 || !Newer(seq, e.FieldSeq[f])) continue;
                e.FieldSeq[f] = seq;
                take |= bit;
            }
            if (take == EntityFields.None) return;
            var before = e.State;
            e.State.Merge(u.State, take);
            if ((take & EntityFields.Position) != 0) e.PositionTimeMs = serverTime;
            if ((take & (EntityFields.Create | EntityFields.State | EntityFields.Extra)) != 0 &&
                (before.State != e.State.State || before.Extra != e.State.Extra || before.Species != e.State.Species))
                e.Version++;
        }

        /// <summary>Moves what is drawn toward where each object should be now.</summary>
        public void Advance(double serverNowMs, float dt)
        {
            float k = 1f - (float)Math.Exp(-dt * 12f);
            foreach (var e in _entities.Values)
            {
                double ms = Math.Max(0, Math.Min(MaxExtrapolationMs, serverNowMs - e.PositionTimeMs));
                e.State.Extrapolate(ms / 1000.0, out float x, out float z);
                float dx = x - e.ShowX, dz = z - e.ShowZ;
                if (!e.Shown || dx * dx + dz * dz > SnapDistance * SnapDistance)
                {
                    e.ShowX = x;
                    e.ShowZ = z;
                    e.Shown = true;
                }
                else
                {
                    e.ShowX += dx * k;
                    e.ShowZ += dz * k;
                }
                float dh = ((e.State.Heading - e.ShowHeading) % 360f + 540f) % 360f - 180f;
                e.ShowHeading = (e.ShowHeading + dh * k + 360f) % 360f;
            }
        }
    }
}
