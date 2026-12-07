using System;
using System.Collections.Generic;
using System.Diagnostics;
using ChumCatch.Net;

namespace ChumCatch.Realtime.Replication
{
    public sealed class ReplicationSettings
    {
        /// <summary>Objects closer than this are relevant to a catcher (with <see cref="ReplicationFlags.Relevancy"/>).</summary>
        public float RelevanceRadius = 160f;
        /// <summary>A relevant object stays relevant until this much farther, so it does not blink at the edge.</summary>
        public float RelevanceMargin = 20f;
        /// <summary>The view cone applies beyond this distance: what is close is always relevant.</summary>
        public float ConeNear = 50f;
        /// <summary>Half-angle of the cone to enter it, and the wider one to leave it.</summary>
        public float ConeEnterDeg = 75f, ConeLeaveDeg = 90f;
        /// <summary>A moving object's position is re-sent when the client's extrapolation is off by more than this.</summary>
        public float ExtrapolationErrorM = 0.3f;
        /// <summary>Bytes of WORLD packets per tick (with <see cref="ReplicationFlags.Rates"/>).</summary>
        public int BudgetBytes = 900;
        /// <summary>Update intervals with <see cref="ReplicationFlags.Rates"/>: chums near, middle, far; static objects.</summary>
        public double NearIntervalMs = 100, MidIntervalMs = 200, FarIntervalMs = 500, StaticIntervalMs = 500;
        public float NearM = 40f, MidM = 100f;

        /// <summary>The client stops extrapolating after this long (as <see cref="NetWorld"/> does).</summary>
        public double MaxExtrapolationMs = 1500;
    }

    /// <summary>
    /// Decides, for one client, what of the room to send in each WORLD packet. It remembers what the client has
    /// confirmed (acks of packet numbers come back with every input packet): each object's fields as last
    /// acknowledged, what is in flight and since when. With every optimisation off it sends every object in full,
    /// with floats, every tick — the baseline to compare with. Each <see cref="ReplicationFlags"/> bit cuts it down:
    /// <list type="bullet">
    /// <item>Relevancy — only objects within the radius (a spatial grid finds them); the others get a "gone".</item>
    /// <item>Dormancy — altars and craters are not even looked at until their version changes.</item>
    /// <item>Delta — only fields that differ from what the client acknowledged, and not again while in flight.</item>
    /// <item>Quantize — 16-bit positions, byte heading and speed.</item>
    /// <item>Rates — near chums 10 times a second, far ones twice, altars twice; a priority that grows while an
    /// object waits; a byte budget per tick.</item>
    /// <item>ViewCone — far objects behind the camera are paused (not removed: turning back costs nothing).</item>
    /// <item>Extrapolation — a moving chum's position is sent only when the client's dead reckoning (heading × speed
    /// since the last position) is off by more than <see cref="ReplicationSettings.ExtrapolationErrorM"/>.</item>
    /// </list>
    /// </summary>
    public sealed class WorldReplicator
    {
        const int HistorySize = 256;
        const EntityFields Motion = EntityFields.Position | EntityFields.Heading | EntityFields.Speed;

        sealed class Record
        {
            public ushort Id;
            public int Generation;
            /// <summary>The client confirmed the creating update.</summary>
            public bool Created;
            public EntityState Acked;
            public double AckedPosTime;
            public int AckedVersion = -1;
            public ushort VersionSeq;
            public readonly ushort[] AckSeq = new ushort[6];

            public EntityState Sent;
            public double SentPosTime;
            public EntityFields InFlight;
            public readonly ushort[] SentSeq = new ushort[6];
            public readonly double[] SentAt = new double[6];

            public bool Relevant, InCone = true, Seen;
            public bool Leaving;
            public double GoneAt;
            public double Priority, LastUpdateMs;
        }

        struct HistUpdate
        {
            public ushort Id;
            public int Generation;
            public EntityFields Fields;
            public EntityState State;
            public double PosTime;
            public int Version;
        }

        sealed class SentPacket
        {
            public ushort Seq;
            public bool Live;
            public double SentAt;
            public readonly List<HistUpdate> Updates = new List<HistUpdate>();
        }

        struct Candidate
        {
            public WorldObject Object;
            public Record Record;
            public EntityFields Fields;
            public double Priority;
        }

        readonly RoomWorld _world;
        readonly ReplicationSettings _settings;
        readonly NetProfiler _profiler;
        readonly Dictionary<ushort, Record> _records = new Dictionary<ushort, Record>();
        readonly SentPacket[] _history = new SentPacket[HistorySize];
        readonly List<ushort> _query = new List<ushort>();
        readonly List<Candidate> _candidates = new List<Candidate>();
        readonly List<HistUpdate> _pending = new List<HistUpdate>();
        readonly List<Record> _drop = new List<Record>();
        int _recordGeneration;
        int _worldGeneration = -1;
        double _lastSendMs;
        /// <summary>Server time of the tick being built: what positions are stamped with.</summary>
        double _serverTime;

        public ReplicationFlags Flags { get; private set; }
        public byte Epoch { get; private set; }
        /// <summary>Smoothed round trip from acks, for deciding when an unacknowledged update counts as lost.</summary>
        public double RttMs { get; private set; } = 200;
        /// <summary>Objects the client currently has (or is being sent).</summary>
        public int Known => _records.Count;

        public WorldReplicator(RoomWorld world, ReplicationSettings settings, NetProfiler profiler, ReplicationFlags flags)
        {
            _world = world;
            _settings = settings;
            _profiler = profiler;
            Flags = flags;
            for (int i = 0; i < HistorySize; i++) _history[i] = new SentPacket();
        }

        bool Has(ReplicationFlags f) => (Flags & f) != 0;

        /// <summary>The client switched optimisations: start its view over under a new epoch.</summary>
        public void SetFlags(ReplicationFlags flags)
        {
            if (flags == Flags) return;
            Flags = flags;
            StartOver();
        }

        void StartOver()
        {
            Epoch++;
            _records.Clear();
            _recordGeneration++;
            foreach (var h in _history) h.Live = false;
        }

        static bool Newer(ushort a, ushort b) => (short)(a - b) > 0;

        double ResendAfterMs => Math.Max(80, RttMs * 1.3 + 40);

        /// <summary>The client received packet <paramref name="ackSeq"/> and those flagged in <paramref name="bits"/> before it.</summary>
        public void OnAck(ushort ackSeq, uint bits, double now)
        {
            Acked(ackSeq, now);
            for (int i = 0; i < 32; i++)
                if ((bits & (1u << i)) != 0) Acked((ushort)(ackSeq - 1 - i), now);
        }

        void Acked(ushort seq, double now)
        {
            var h = _history[seq % HistorySize];
            if (!h.Live || h.Seq != seq) return;
            h.Live = false;
            double sample = now - h.SentAt;
            if (sample >= 0 && sample < 5000) RttMs += (sample - RttMs) * 0.125;

            foreach (var u in h.Updates)
            {
                if (!_records.TryGetValue(u.Id, out var r) || r.Generation != u.Generation) continue;
                if ((u.Fields & EntityFields.Gone) != 0)
                {
                    // Any of its "gone" updates arriving removes it on the client (the generation says it is this life).
                    if (r.Leaving) _records.Remove(u.Id);
                    continue;
                }
                for (int f = 0; f < 6; f++)
                {
                    var bit = (EntityFields)(1 << f);
                    if ((u.Fields & bit) == 0) continue;
                    if (r.SentSeq[f] == seq) r.InFlight &= ~bit;
                    if (!Newer(seq, r.AckSeq[f])) continue;
                    r.AckSeq[f] = seq;
                    r.Acked.Merge(u.State, bit);
                    if (bit == EntityFields.Position) r.AckedPosTime = u.PosTime;
                    if (bit == EntityFields.Create) r.Created = true;
                }
                if ((u.Fields & (EntityFields.Create | EntityFields.State | EntityFields.Extra)) != 0 && Newer(seq, r.VersionSeq))
                {
                    r.VersionSeq = seq;
                    r.AckedVersion = u.Version;
                }
            }
        }

        Record NewRecord(ushort id, ushort lastSeq)
        {
            var r = new Record { Id = id, Generation = ++_recordGeneration };
            // Only packets from now on count for it: an ack of an older one is about a previous life of the object.
            for (int f = 0; f < 6; f++) r.AckSeq[f] = r.SentSeq[f] = lastSeq;
            r.VersionSeq = lastSeq;
            return r;
        }

        /// <summary>
        /// Builds this tick's WORLD packets for a catcher at (<paramref name="x"/>, <paramref name="z"/>) looking
        /// along <paramref name="viewYaw"/>. <paramref name="send"/> finishes the packet in the writer, sends it and
        /// returns its sequence number. Returns the number of packets sent.
        /// </summary>
        public int Send(PacketWriter w, float x, float z, float viewYaw, double now, uint serverTime, ushort nextSeq,
            Func<ushort> send)
        {
            var timer = _profiler.Enabled ? Stopwatch.StartNew() : null;
            if (_worldGeneration != _world.Generation)
            {
                _worldGeneration = _world.Generation;
                StartOver();
            }
            double dt = _lastSendMs > 0 ? Math.Min(1000, now - _lastSendMs) : 50;
            _lastSendMs = now;
            _serverTime = serverTime;
            bool quantized = Has(ReplicationFlags.Quantize);

            // 1. Which objects are relevant now.
            foreach (var r in _records.Values) r.Seen = false;
            int considered = 0;
            _candidates.Clear();
            if (Has(ReplicationFlags.Relevancy))
            {
                float reach = _settings.RelevanceRadius + _settings.RelevanceMargin;
                _query.Clear();
                _world.Grid.Query(x, z, reach, _query);
                foreach (ushort id in _query)
                    if (_world.TryGet(id, out var o)) Consider(o, x, z, viewYaw, now, dt, nextSeq, ref considered);
            }
            else
            {
                foreach (var o in _world.Objects) Consider(o, x, z, viewYaw, now, dt, nextSeq, ref considered);
            }

            // 2. What the client has that is no longer relevant: a "gone" until it confirms.
            _drop.Clear();
            foreach (var r in _records.Values)
            {
                if (r.Seen) continue;
                if (!r.Created && r.InFlight == EntityFields.None && !r.Leaving)
                {
                    _drop.Add(r); // never reached the client
                    continue;
                }
                if (r.Leaving && now - r.GoneAt < ResendAfterMs) continue;
                _candidates.Add(new Candidate { Record = r, Fields = EntityFields.Gone, Priority = double.MaxValue });
            }
            foreach (var r in _drop) _records.Remove(r.Id);

            // 3. Most urgent first; with Rates only as much as the budget allows.
            if (Has(ReplicationFlags.Rates)) _candidates.Sort((a, b) => b.Priority.CompareTo(a.Priority));
            int budget = Has(ReplicationFlags.Rates) ? _settings.BudgetBytes : int.MaxValue;
            int packets = 0, count = 0, spent = 0;
            ushort seq = nextSeq;

            foreach (var c in _candidates)
            {
                int size = WorldCodec.Size(c.Fields, quantized);
                if (spent + size > budget) continue; // waits, its priority keeps growing
                if (count > 0 && (w.Length + size > NetProtocol.MaxPlainPacket || count == 255))
                {
                    WorldCodec.SetCount(w, count);
                    Flush(send, now, ref seq);
                    packets++;
                    count = 0;
                }
                if (count == 0)
                {
                    w.Begin(PacketType.World);
                    WorldCodec.WriteHeader(w, serverTime, Epoch, quantized);
                    spent += NetProtocol.HeaderSize + WorldCodec.HeaderSize + 28;
                }
                Write(w, c, quantized, now, serverTime);
                spent += size;
                count++;
            }
            if (count > 0)
            {
                WorldCodec.SetCount(w, count);
                Flush(send, now, ref seq);
                packets++;
            }

            if (timer != null) _profiler.ReplicationTime(timer.Elapsed.TotalMilliseconds, considered);
            return packets;
        }

        void Flush(Func<ushort> send, double now, ref ushort seq)
        {
            ushort used = send();
            var h = _history[used % HistorySize];
            h.Seq = used;
            h.Live = true;
            h.SentAt = now;
            h.Updates.Clear();
            foreach (var u in _pending)
            {
                var copy = u;
                h.Updates.Add(copy);
                if (_records.TryGetValue(u.Id, out var r) && r.Generation == u.Generation)
                {
                    for (int f = 0; f < 6; f++)
                        if ((u.Fields & (EntityFields)(1 << f)) != 0) r.SentSeq[f] = used;
                }
            }
            _pending.Clear();
            seq = (ushort)(used + 1);
        }

        void Write(PacketWriter w, in Candidate c, bool quantized, double now, uint serverTime)
        {
            var r = c.Record;
            var u = new EntityUpdate { Id = r.Id, Fields = c.Fields };
            int version = 0;
            if (c.Object != null)
            {
                u.State = quantized ? c.Object.State.Quantized() : c.Object.State;
                version = c.Object.Version;
                r.Sent.Merge(u.State, c.Fields);
                if ((c.Fields & EntityFields.Position) != 0) r.SentPosTime = serverTime;
                for (int f = 0; f < 6; f++)
                    if ((c.Fields & (EntityFields)(1 << f)) != 0) r.SentAt[f] = now;
                r.InFlight |= c.Fields;
                r.Priority = 0;
                r.LastUpdateMs = now;
            }
            else
            {
                r.Leaving = true;
                r.GoneAt = now;
            }
            int before = w.Length;
            WorldCodec.Write(w, u, quantized);
            _profiler.Update(c.Object != null ? c.Object.State.Kind : r.Sent.Kind, r.Id, c.Fields, w.Length - before, Flags);
            _pending.Add(new HistUpdate
            {
                Id = r.Id,
                Generation = r.Generation,
                Fields = c.Fields,
                State = u.State,
                PosTime = serverTime,
                Version = version,
            });
        }

        void Consider(WorldObject o, float px, float pz, float viewYaw, double now, double dt, ushort nextSeq, ref int considered)
        {
            _records.TryGetValue(o.Id, out var r);
            float dx = o.State.X - px, dz = o.State.Z - pz;
            float dist = (float)Math.Sqrt(dx * dx + dz * dz);

            if (Has(ReplicationFlags.Relevancy))
            {
                float limit = _settings.RelevanceRadius + (r != null && r.Relevant && !r.Leaving ? _settings.RelevanceMargin : 0);
                if (dist > limit)
                {
                    if (r != null) r.Relevant = false;
                    return; // not marked seen: a "gone" goes out if the client has it
                }
            }

            if (r == null || r.Leaving)
            {
                // New to this client (or coming back before its removal was confirmed): created from scratch.
                r = NewRecord(o.Id, (ushort)(nextSeq - 1));
                _records[o.Id] = r;
            }
            r.Seen = true;
            r.Relevant = true;

            if (Has(ReplicationFlags.ViewCone) && dist > _settings.ConeNear)
            {
                double bearing = Math.Atan2(dx, dz) * 180.0 / Math.PI;
                double off = Math.Abs(((bearing - viewYaw) % 360 + 540) % 360 - 180);
                r.InCone = off <= (r.InCone ? _settings.ConeLeaveDeg : _settings.ConeEnterDeg);
                if (!r.InCone) return; // paused, not removed
            }
            else r.InCone = true;

            // Asleep: nothing about it changed since what the client confirmed — not even compared.
            bool dormant = Has(ReplicationFlags.Dormancy) && o.State.IsStatic && r.Created && r.AckedVersion == o.Version;
            if (dormant)
            {
                _profiler.Dormant();
                return;
            }

            double priority = 1;
            if (Has(ReplicationFlags.Rates))
            {
                double interval = o.State.IsStatic ? _settings.StaticIntervalMs
                    : dist < _settings.NearM ? _settings.NearIntervalMs
                    : dist < _settings.MidM ? _settings.MidIntervalMs
                    : _settings.FarIntervalMs;
                r.Priority += dt / interval;
                if (!r.Created && (r.InFlight & EntityFields.Create) == 0) r.Priority += 1; // new objects first
                if (r.Priority < 1) return; // not due yet
                priority = r.Priority;
            }

            considered++;
            var fields = Needed(o, r, now);
            if (fields == EntityFields.None)
            {
                r.Priority = 0; // checked: nothing to send, look again after its interval
                return;
            }
            _candidates.Add(new Candidate { Object = o, Record = r, Fields = fields, Priority = priority });
        }

        EntityFields Needed(WorldObject o, Record r, double now)
        {
            bool quantized = Has(ReplicationFlags.Quantize);
            var target = quantized ? o.State.Quantized() : o.State;
            double resend = ResendAfterMs;

            EntityFields fields;
            bool creating = false;
            if (!Has(ReplicationFlags.Delta)) fields = EntityFields.Everything; // the whole state every time
            else if (!r.Created)
            {
                // Nothing but the creating update until the client confirms it: an update that overtook it would be
                // dropped by the client yet counted as delivered here.
                if ((r.InFlight & EntityFields.Create) != 0 && now - r.SentAt[0] < resend) return EntityFields.None;
                fields = EntityFields.Everything;
                creating = true;
            }
            else
            {
                fields = target.Diff(r.Acked) & ~EntityFields.Create;
                // Already sent and not yet overdue: not again.
                var sentDiff = target.Diff(r.Sent);
                for (int f = 1; f < 6; f++)
                {
                    var bit = (EntityFields)(1 << f);
                    if ((fields & bit) != 0 && (r.InFlight & bit) != 0 && (sentDiff & bit) == 0 && now - r.SentAt[f] < resend)
                        fields &= ~bit;
                }
            }

            if (Has(ReplicationFlags.Extrapolation) && o.State.Kind == EntityKind.Chum && !creating && r.Created)
                fields = Extrapolate(target, r, fields, now, resend);
            return fields;
        }

        /// <summary>
        /// Dead reckoning: the motion fields go only when where the client draws the chum (its latest position moved
        /// along its heading at its speed) is too far from where it is, or it changed pace.
        /// </summary>
        EntityFields Extrapolate(in EntityState target, Record r, EntityFields fields, double now, double resend)
        {
            // What the client is drawing from: the latest motion sent, if not overdue; otherwise the confirmed one.
            bool sentFresh = (r.InFlight & EntityFields.Position) != 0 && now - r.SentAt[1] < resend;
            var basis = sentFresh ? r.Sent : r.Acked;
            double baseTime = sentFresh ? r.SentPosTime : r.AckedPosTime;
            double ms = Math.Max(0, Math.Min(_settings.MaxExtrapolationMs, _serverTime - baseTime));
            basis.Extrapolate(ms / 1000.0, out float ex, out float ez);
            float dx = ex - target.X, dz = ez - target.Z;
            bool off = dx * dx + dz * dz > _settings.ExtrapolationErrorM * _settings.ExtrapolationErrorM;
            bool pace = Math.Abs(basis.Speed - target.Speed) > NetQuant.SpeedStep * 0.5f;
            if (off || pace) return fields | Motion;
            return fields & ~Motion;
        }
    }
}
