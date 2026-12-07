using System;
using System.Collections.Generic;
using System.Net;

namespace ChumCatch.Net
{
    /// <summary>
    /// Bad-network settings, named after the engine console variables the course uses: delay of outgoing packets
    /// (PktLag), of incoming ones (PktIncomingLag), random spread of the delay (PktLagVariance) and the share of
    /// packets lost each way (PktLoss, PktIncomingLoss), in percent.
    /// </summary>
    public sealed class NetEmulationSettings
    {
        public int PktLag;
        public int PktIncomingLag;
        public int PktLagVariance;
        public float PktLoss;
        public float PktIncomingLoss;
        /// <summary>
        /// Share of outgoing packets with one payload byte flipped on the way, in percent — a man in the middle
        /// changing data (practice 6): in the clear it goes unnoticed, sealed it fails the tag.
        /// </summary>
        public float PktCorrupt;

        public bool Enabled => PktLag > 0 || PktIncomingLag > 0 || PktLagVariance > 0 || PktLoss > 0 || PktIncomingLoss > 0 || PktCorrupt > 0;

        public void Set(int lag, int incomingLag, int variance, float loss, float incomingLoss)
        {
            PktLag = lag;
            PktIncomingLag = incomingLag;
            PktLagVariance = variance;
            PktLoss = loss;
            PktIncomingLoss = incomingLoss;
        }

        public void Off()
        {
            Set(0, 0, 0, 0, 0);
            PktCorrupt = 0;
        }

        public override string ToString() =>
            $"PktLag={PktLag} PktIncomingLag={PktIncomingLag} PktLagVariance={PktLagVariance} PktLoss={PktLoss} PktIncomingLoss={PktIncomingLoss}" +
            (PktCorrupt > 0 ? $" PktCorrupt={PktCorrupt}" : "");
    }

    /// <summary>
    /// Wraps a transport and makes the network worse on purpose, in both directions: packets wait in queues until
    /// their delivery time, some are dropped. With a spread set, packets may overtake each other, as on a real network.
    /// </summary>
    public sealed class NetEmulator : IDatagramTransport
    {
        readonly IDatagramTransport _inner;
        readonly Func<double> _nowMs;
        readonly Random _random;
        readonly List<Delayed> _outgoing = new List<Delayed>();
        readonly List<Delayed> _incoming = new List<Delayed>();
        byte[] _current = Array.Empty<byte>();

        public NetEmulationSettings Settings { get; }
        public long DroppedOut { get; private set; }
        public long DroppedIn { get; private set; }
        public long Corrupted { get; private set; }

        struct Delayed
        {
            public double DueMs;
            public byte[] Data;
            public IPEndPoint Peer;
        }

        public NetEmulator(IDatagramTransport inner, Func<double> nowMs, NetEmulationSettings settings = null, int seed = 1)
        {
            _inner = inner;
            _nowMs = nowMs;
            _random = new Random(seed);
            Settings = settings ?? new NetEmulationSettings();
        }

        double Delay(int lag)
        {
            double d = lag;
            if (Settings.PktLagVariance > 0) d += (_random.NextDouble() * 2 - 1) * Settings.PktLagVariance;
            return Math.Max(0, d);
        }

        bool Lose(float percent) => percent > 0 && _random.NextDouble() * 100 < percent;

        public void Send(byte[] data, int length, IPEndPoint to)
        {
            if (Lose(Settings.PktLoss))
            {
                DroppedOut++;
                return;
            }
            if (length > NetProtocol.HeaderSize && Lose(Settings.PktCorrupt))
            {
                var bad = new byte[length];
                Array.Copy(data, bad, length);
                bad[_random.Next(NetProtocol.HeaderSize, length)] ^= (byte)(1 << _random.Next(8));
                data = bad;
                Corrupted++;
            }
            if (Settings.PktLag <= 0 && Settings.PktLagVariance <= 0 && _outgoing.Count == 0)
            {
                _inner.Send(data, length, to);
                return;
            }
            var copy = new byte[length];
            Array.Copy(data, copy, length);
            _outgoing.Add(new Delayed { DueMs = _nowMs() + Delay(Settings.PktLag), Data = copy, Peer = to });
        }

        /// <summary>Hands due outgoing packets to the real transport; call every frame even when nothing is sent.</summary>
        public void Flush()
        {
            double now = _nowMs();
            for (int i = 0; i < _outgoing.Count; i++)
            {
                if (_outgoing[i].DueMs > now) continue;
                _inner.Send(_outgoing[i].Data, _outgoing[i].Data.Length, _outgoing[i].Peer);
                _outgoing.RemoveAt(i--);
            }
        }

        public bool TryReceive(out byte[] data, out int length, out IPEndPoint from)
        {
            Flush();
            // Everything that arrived goes through the incoming queue (or the bin).
            while (_inner.TryReceive(out var d, out int n, out var f))
            {
                if (Lose(Settings.PktIncomingLoss))
                {
                    DroppedIn++;
                    continue;
                }
                var copy = new byte[n];
                Array.Copy(d, copy, n);
                _incoming.Add(new Delayed { DueMs = _nowMs() + Delay(Settings.PktIncomingLag), Data = copy, Peer = f });
            }
            double now = _nowMs();
            int best = -1;
            for (int i = 0; i < _incoming.Count; i++)
                if (_incoming[i].DueMs <= now && (best < 0 || _incoming[i].DueMs < _incoming[best].DueMs)) best = i;
            if (best < 0)
            {
                data = null;
                length = 0;
                from = null;
                return false;
            }
            _current = _incoming[best].Data;
            from = _incoming[best].Peer;
            _incoming.RemoveAt(best);
            data = _current;
            length = _current.Length;
            return true;
        }

        public void Dispose() => _inner.Dispose();
    }
}
