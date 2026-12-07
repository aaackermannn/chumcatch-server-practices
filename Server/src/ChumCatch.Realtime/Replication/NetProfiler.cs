using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using ChumCatch.Net;

namespace ChumCatch.Realtime.Replication
{
    /// <summary>
    /// Counts what the server sends, the way the engine's network profiler does: bytes by packet type, by object
    /// kind and by field, the heaviest objects, updates per second, and the time spent deciding what to send.
    /// Everything is also split by the set of optimisations each client asked for, so bots with the baseline and
    /// bots with every optimisation can share one server and be compared in one report.
    /// </summary>
    public sealed class NetProfiler
    {
        /// <summary>UDP and IPv4 headers, counted with every datagram.</summary>
        public const int Overhead = 28;

        sealed class Group
        {
            public long Packets, Bytes, WorldBytes, StateBytes, Updates;
            public readonly HashSet<ushort> Players = new HashSet<ushort>();
            public double PlayerSeconds;
        }

        readonly Dictionary<PacketType, (long packets, long bytes)> _out = new Dictionary<PacketType, (long, long)>();
        readonly Dictionary<PacketType, (long packets, long bytes)> _in = new Dictionary<PacketType, (long, long)>();
        readonly Dictionary<EntityKind, (long updates, long bytes)> _kinds = new Dictionary<EntityKind, (long, long)>();
        readonly Dictionary<ushort, (EntityKind kind, long updates, long bytes)> _objects = new Dictionary<ushort, (EntityKind, long, long)>();
        readonly long[] _fieldCount = new long[8];
        readonly Dictionary<ReplicationFlags, Group> _groups = new Dictionary<ReplicationFlags, Group>();
        long _updates, _gone, _dormant, _considered, _ticks;
        double _replicationMs, _maxReplicationMs;
        double _startMs = double.NaN, _lastMs;

        public bool Enabled = true;
        public int Players;

        public void Begin(double nowMs)
        {
            _startMs = nowMs;
            _lastMs = nowMs;
        }

        /// <summary>Time spent deciding what to send, per tick, for all players together.</summary>
        public double ReplicationMsPerTick => _ticks > 0 ? _replicationMs / _ticks : 0;

        /// <summary>Objects compared with what their client has, a second (dormant ones are not).</summary>
        public double ComparedPerSecond => Seconds > 0 ? _considered / Seconds : 0;

        public double Seconds => double.IsNaN(_startMs) ? 0 : (_lastMs - _startMs) / 1000.0;

        Group G(ReplicationFlags f)
        {
            if (!_groups.TryGetValue(f, out var g)) _groups[f] = g = new Group();
            return g;
        }

        /// <summary>One second of one player with these flags (called once per player per tick with its share).</summary>
        public void PlayerTime(ushort id, ReplicationFlags flags, double seconds)
        {
            if (!Enabled) return;
            var g = G(flags);
            g.Players.Add(id);
            g.PlayerSeconds += seconds;
        }

        public void Tick(double nowMs)
        {
            if (!Enabled) return;
            if (double.IsNaN(_startMs)) _startMs = nowMs;
            _lastMs = nowMs;
            _ticks++;
        }

        public void Sent(PacketType type, int bytes, ReplicationFlags flags)
        {
            if (!Enabled) return;
            bytes += Overhead;
            _out.TryGetValue(type, out var t);
            _out[type] = (t.packets + 1, t.bytes + bytes);
            var g = G(flags);
            g.Packets++;
            g.Bytes += bytes;
            if (type == PacketType.World) g.WorldBytes += bytes;
            if (type == PacketType.State) g.StateBytes += bytes;
        }

        public void Received(PacketType type, int bytes)
        {
            if (!Enabled) return;
            _in.TryGetValue(type, out var t);
            _in[type] = (t.packets + 1, t.bytes + bytes + Overhead);
        }

        public void Update(EntityKind kind, ushort id, EntityFields fields, int bytes, ReplicationFlags flags)
        {
            if (!Enabled) return;
            _updates++;
            G(flags).Updates++;
            if ((fields & EntityFields.Gone) != 0) _gone++;
            _kinds.TryGetValue(kind, out var k);
            _kinds[kind] = (k.updates + 1, k.bytes + bytes);
            _objects.TryGetValue(id, out var o);
            _objects[id] = (kind, o.updates + 1, o.bytes + bytes);
            for (int f = 0; f < 8; f++)
                if (((int)fields & (1 << f)) != 0) _fieldCount[f]++;
        }

        public void Dormant()
        {
            if (Enabled) _dormant++;
        }

        public void ReplicationTime(double ms, int considered)
        {
            if (!Enabled) return;
            _replicationMs += ms;
            _maxReplicationMs = Math.Max(_maxReplicationMs, ms);
            _considered += considered;
        }

        public void Reset()
        {
            _out.Clear();
            _in.Clear();
            _kinds.Clear();
            _objects.Clear();
            Array.Clear(_fieldCount, 0, _fieldCount.Length);
            _groups.Clear();
            _updates = _gone = _dormant = _considered = _ticks = 0;
            _replicationMs = _maxReplicationMs = 0;
            _startMs = double.NaN;
        }

        /// <summary>Bytes a second per player for the given flags (all packets / WORLD only), or NaN without data.</summary>
        public (double total, double world, double state, double updates) PerPlayer(ReplicationFlags flags)
        {
            if (!_groups.TryGetValue(flags, out var g) || g.PlayerSeconds <= 0) return (double.NaN, double.NaN, double.NaN, double.NaN);
            return (g.Bytes / g.PlayerSeconds, g.WorldBytes / g.PlayerSeconds, g.StateBytes / g.PlayerSeconds, g.Updates / g.PlayerSeconds);
        }

        public static string Describe(ReplicationFlags f)
        {
            if (f == ReplicationFlags.None) return "None (baseline)";
            if (f == ReplicationFlags.All) return "All";
            var missing = ReplicationFlags.All & ~f;
            int bits = 0;
            for (int i = 0; i < 7; i++) if (((int)f & (1 << i)) != 0) bits++;
            // Most switched on: name what is off.
            if (bits >= 4) return "All − " + missing.ToString().Replace(", ", " − ");
            return f.ToString().Replace(", ", "+");
        }

        static string Kb(double bytes) => (bytes / 1024.0).ToString("0.0", CultureInfo.InvariantCulture);
        static string N(double v, string format = "0") => v.ToString(format, CultureInfo.InvariantCulture);

        /// <summary>A Markdown report of everything counted since <see cref="Begin"/> or <see cref="Reset"/>.</summary>
        public string Report(string title, string worldLine)
        {
            double s = Math.Max(0.001, Seconds);
            var b = new StringBuilder();
            b.AppendLine($"# {title}").AppendLine();
            b.AppendLine($"- Duration: {N(s, "0.0")} s, {_ticks} send ticks ({N(_ticks / s, "0.0")}/s)");
            b.AppendLine($"- World: {worldLine}");
            b.AppendLine($"- Generated: {DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture)}");
            b.AppendLine();

            b.AppendLine("## Per player, by replication flags").AppendLine();
            b.AppendLine("| Flags | Players | Out, KB/s | WORLD, KB/s | STATE, KB/s | Updates/s |");
            b.AppendLine("|---|---:|---:|---:|---:|---:|");
            foreach (var kv in _groups.OrderBy(k => k.Key == ReplicationFlags.None ? -1 : (int)k.Key))
            {
                var g = kv.Value;
                if (g.PlayerSeconds <= 0) continue;
                b.AppendLine($"| {Describe(kv.Key)} | {g.Players.Count} | {Kb(g.Bytes / g.PlayerSeconds)} | {Kb(g.WorldBytes / g.PlayerSeconds)} | " +
                             $"{Kb(g.StateBytes / g.PlayerSeconds)} | {N(g.Updates / g.PlayerSeconds)} |");
            }
            b.AppendLine();

            b.AppendLine("## Outgoing by packet type (all players)").AppendLine();
            b.AppendLine("| Type | Packets/s | KB/s | Avg size, B | Share |");
            b.AppendLine("|---|---:|---:|---:|---:|");
            long total = _out.Values.Sum(v => v.bytes);
            foreach (var kv in _out.OrderByDescending(k => k.Value.bytes))
                b.AppendLine($"| {kv.Key} | {N(kv.Value.packets / s, "0.0")} | {Kb(kv.Value.bytes / s)} | {N(kv.Value.bytes / (double)kv.Value.packets)} | {N(100.0 * kv.Value.bytes / Math.Max(1, total), "0.0")} % |");
            b.AppendLine($"| **Total** | {N(_out.Values.Sum(v => v.packets) / s, "0.0")} | {Kb(total / s)} | | |");
            b.AppendLine();

            if (_in.Count > 0)
            {
                b.AppendLine("## Incoming by packet type").AppendLine();
                b.AppendLine("| Type | Packets/s | KB/s |");
                b.AppendLine("|---|---:|---:|");
                foreach (var kv in _in.OrderByDescending(k => k.Value.bytes))
                    b.AppendLine($"| {kv.Key} | {N(kv.Value.packets / s, "0.0")} | {Kb(kv.Value.bytes / s)} |");
                b.AppendLine();
            }

            b.AppendLine("## WORLD updates by object kind").AppendLine();
            b.AppendLine("| Kind | Updates/s | KB/s | Avg update, B |");
            b.AppendLine("|---|---:|---:|---:|");
            foreach (var kv in _kinds.OrderByDescending(k => k.Value.bytes))
                b.AppendLine($"| {kv.Key} | {N(kv.Value.updates / s)} | {Kb(kv.Value.bytes / s)} | {N(kv.Value.bytes / (double)Math.Max(1, kv.Value.updates), "0.0")} |");
            b.AppendLine();

            b.AppendLine("## Fields in updates").AppendLine();
            b.AppendLine("| Field | Per second | Share of updates |");
            b.AppendLine("|---|---:|---:|");
            string[] names = { "Create", "Position", "Heading", "Speed", "State", "Extra", "-", "Gone" };
            for (int f = 0; f < 8; f++)
                if (_fieldCount[f] > 0)
                    b.AppendLine($"| {names[f]} | {N(_fieldCount[f] / s)} | {N(100.0 * _fieldCount[f] / Math.Max(1, _updates), "0")} % |");
            b.AppendLine();

            b.AppendLine("## Heaviest objects").AppendLine();
            b.AppendLine("| Id | Kind | Updates/s | B/s |");
            b.AppendLine("|---:|---|---:|---:|");
            foreach (var kv in _objects.OrderByDescending(k => k.Value.bytes).Take(10))
                b.AppendLine($"| {kv.Key} | {kv.Value.kind} | {N(kv.Value.updates / s, "0.0")} | {N(kv.Value.bytes / s)} |");
            b.AppendLine();

            b.AppendLine("## Server work").AppendLine();
            b.AppendLine($"- Objects compared: {N(_considered / s)}/s; skipped as dormant: {N(_dormant / s)}/s");
            b.AppendLine($"- Replication time: {N(_replicationMs / Math.Max(1, _ticks), "0.000")} ms per tick for all players " +
                         $"(max {N(_maxReplicationMs, "0.000")} ms for one player)");
            b.AppendLine($"- \"Gone\" updates: {N(_gone / s, "0.0")}/s");
            return b.ToString();
        }
    }
}
