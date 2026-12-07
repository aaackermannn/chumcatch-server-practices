using System;
using System.Collections.Generic;
using System.Net;
using ChumCatch.Net;
using ChumCatch.Realtime.Replication;
using ChumCatch.Realtime.Security;

namespace ChumCatch.Realtime
{
    public sealed class ServerOptions
    {
        public int Port = NetProtocol.DefaultPort;
        /// <summary>Authoritative states sent to each client per second.</summary>
        public int SendRate = 20;
        public int MaxPlayers = 64;
        public double TimeoutMs = 10000;
        public MotorRules Rules = MotorRules.Default;
        /// <summary>A fixed room centre; without one the room is centred on whoever joins it empty.</summary>
        public double? OriginLat, OriginLng;
        /// <summary>A client claiming a position this far from the server's result is logged as diverged.</summary>
        public float DivergenceLogM = 0.5f;
        /// <summary>Inputs a client may send ahead of real time (lag spikes bunch them up) before it is throttled.</summary>
        public float InputBurstSeconds = 0.5f;
        /// <summary>
        /// Input credit grows this much faster than real time. Without it a burst (the client's catch-up after a
        /// frame hitch) leaves an honest client with a backlog for good: its credit refills exactly as fast as it is
        /// spent. With 5 % a backlog of half a second drains in about ten seconds, and a sped-up client still gains
        /// no more than 5 %.
        /// </summary>
        public float InputDriftAllowance = 0.05f;

        /// <summary>The room's objects (practice 5): the same seed gives the same world and the same traffic.</summary>
        public ulong WorldSeed = 20261206;
        public int Chums = 48, Altars = 24, Craters = 8;
        public float WorldRadius = RoomWorld.DefaultRadius;
        public ReplicationSettings Replication = new ReplicationSettings();

        /// <summary>Encryption (practice 6): off, the client's choice, or required.</summary>
        public CryptoPolicy Crypto = CryptoPolicy.Optional;
        /// <summary>The server's long-term key that clients pin; null makes a new one for this run.</summary>
        public ServerIdentity Identity;
    }

    /// <summary>
    /// The authoritative real-time room. Clients send inputs; the server applies them with the same
    /// <see cref="CatcherMotor"/> the clients predict with, decides every dash itself (on the ground of its own
    /// state: cooldown, stamina, direction) and sends each client its confirmed state and the other catchers.
    /// Positions claimed by clients are never applied — only compared, for the log.
    /// A client may not send more inputs than real time allows (one per step plus a short burst): extra inputs
    /// wait, and those that fall out of the client's resend window are skipped, so a sped-up client does not move
    /// faster or dash sooner here.
    /// UDP has no connections: players are keyed by their address and port.
    /// </summary>
    public sealed class RealtimeServer
    {
        sealed class Player
        {
            public ushort Id;
            public IPEndPoint Address;
            public string Name;
            public CatcherState State;
            public uint LastInput;
            public double Credit;
            public double LastHeardMs;
            public uint LastClientTime;
            public double LastClientTimeAtMs;
            public uint LastDashSeq;
            public DashVerdict LastVerdict;
            public bool Diverged;
            public ushort PacketSeq;
            public WorldReplicator Replicator;
            /// <summary>The replication flags come with the first input packet; no WORLD before it.</summary>
            public bool HaveFlags;
            public float ViewYaw;
            public ReplicationFlags Flags => Replicator.Flags;
            public long Throttled, Skipped;
            public double NextThrottleLogMs;
            public string Tag => $"{Name}#{Id} {Address}";
        }

        readonly IDatagramTransport _transport;
        readonly Func<double> _clock;
        readonly Action<string> _log;
        readonly ServerOptions _options;
        readonly PacketWriter _writer = new PacketWriter();
        readonly PacketReader _reader = new PacketReader();
        readonly Dictionary<IPEndPoint, Player> _players = new Dictionary<IPEndPoint, Player>();
        readonly List<Player> _order = new List<Player>();
        readonly List<InputCmd> _inputs = new List<InputCmd>();
        readonly List<RemoteSnapshot> _others = new List<RemoteSnapshot>();
        readonly Random _random = new Random();
        readonly double _startMs;
        ushort _nextId = 1;
        double _lastPollMs, _nextSendMs, _nextRosterMs, _nextStatsMs;
        bool _rosterDirty;
        RoomFrame _frame;
        bool _hasFrame;
        readonly RoomWorld _world = new RoomWorld();
        readonly SecureSessions _security;
        readonly Action<byte[], int, IPEndPoint> _sendRaw;
        double _nextSweepMs;

        public long BytesIn { get; private set; }
        public long BytesOut { get; private set; }
        public long WorldBytesOut { get; private set; }
        public int PlayerCount => _order.Count;
        public RoomWorld World => _world;
        public NetProfiler Profiler { get; } = new NetProfiler();
        public SecureSessions Security => _security;

        public RealtimeServer(IDatagramTransport transport, Func<double> clockMs, ServerOptions options, Action<string> log)
        {
            _transport = transport;
            _clock = clockMs;
            _options = options;
            _log = log ?? (_ => { });
            _startMs = clockMs();
            _lastPollMs = _startMs;
            _sendRaw = (b, n, to) =>
            {
                _transport.Send(b, n, to);
                BytesOut += n + 28;
            };
            _security = new SecureSessions(options.Identity ?? ServerIdentity.Generate(), options.Crypto, _log);
            if (options.Crypto != CryptoPolicy.Off)
                _log($"encryption {options.Crypto.ToString().ToLowerInvariant()}: X25519 + HKDF-SHA256 + AES-256-GCM, server key {_security.Identity.Fingerprint}");
            if (options.OriginLat.HasValue && options.OriginLng.HasValue)
            {
                _frame = new RoomFrame(options.OriginLat.Value, options.OriginLng.Value);
                _hasFrame = true;
                GenerateWorld();
            }
        }

        void GenerateWorld()
        {
            _world.Generate(_options.WorldSeed, _options.Chums, _options.Altars, _options.Craters, _options.WorldRadius);
            _log($"world: {_world.Chums} chums, {_world.Altars} altars, {_world.Craters} craters within {_options.WorldRadius:0} m, seed {_options.WorldSeed}");
        }

        uint ServerTime => (uint)(_clock() - _startMs);

        /// <summary>Reads everything waiting, applies inputs, sends states when due. Call every few milliseconds.</summary>
        public void Update()
        {
            double now = _clock();
            double dt = now - _lastPollMs;
            _lastPollMs = now;
            double cap = _options.Rules.TickRate * _options.InputBurstSeconds;
            foreach (var p in _order) p.Credit = Math.Min(cap, p.Credit + dt * _options.Rules.TickRate * (1 + _options.InputDriftAllowance) / 1000.0);

            (_transport as NetEmulator)?.Flush();
            while (_transport.TryReceive(out var data, out int length, out var from))
            {
                BytesIn += length + 28;
                if (_security.Incoming(data, length, from, now, _sendRaw, out var plain, out int plainLength))
                    Handle(plain, plainLength, length, from, now);
            }

            DropSilent(now);
            if (now >= _nextSweepMs)
            {
                _nextSweepMs = now + 1000;
                _security.Sweep(now);
            }
            if (now >= _nextSendMs)
            {
                _nextSendMs = Math.Max(now, _nextSendMs + 1000.0 / _options.SendRate);
                double step = 1.0 / _options.SendRate;
                _world.Step(step);
                Profiler.Tick(now);
                foreach (var p in _order)
                {
                    SendState(p, now);
                    if (p.HaveFlags) SendWorld(p, now);
                    Profiler.PlayerTime(p.Id, p.Flags, step);
                }
            }
            if (_rosterDirty || now >= _nextRosterMs)
            {
                _rosterDirty = false;
                _nextRosterMs = now + 1000;
                SendRoster();
            }
            if (now >= _nextStatsMs)
            {
                if (_nextStatsMs > 0 && _order.Count > 0)
                    _log($"players={_order.Count} in={BytesIn / 1024.0:0.0}KB out={BytesOut / 1024.0:0.0}KB total, world out={WorldBytesOut / 1024.0:0.0}KB");
                _nextStatsMs = now + 30000;
            }
        }

        /// <summary>A plain packet (opened already if it came sealed); <paramref name="wireLength"/> is what the network carried.</summary>
        void Handle(byte[] data, int length, int wireLength, IPEndPoint from, double now)
        {
            if (!PacketHeader.TryRead(data, length, out var header)) return;
            Profiler.Received(header.Type, wireLength);
            _reader.Reset(data, NetProtocol.HeaderSize, header.PayloadSize);
            _players.TryGetValue(from, out var player);
            if (player != null) player.LastHeardMs = now;
            switch (header.Type)
            {
                case PacketType.Hello:
                    var hello = HelloMsg.Read(_reader);
                    if (!_reader.Failed) OnHello(hello, from, player, now);
                    break;
                case PacketType.Movement:
                    if (player == null) return;
                    var move = MovementMsg.Read(_reader, _inputs);
                    if (!_reader.Failed) OnMovement(player, move, now);
                    break;
                case PacketType.Bye:
                    if (player != null) Remove(player, "left");
                    break;
            }
        }

        void OnHello(HelloMsg hello, IPEndPoint from, Player existing, double now)
        {
            if (existing != null)
            {
                // The welcome was lost: say it again, nothing else changes.
                SendWelcome(existing);
                return;
            }
            if (hello.Version != NetProtocol.Version)
            {
                SendReject(from, RejectReason.Version);
                _log($"{from} rejected: protocol {hello.Version}, server speaks {NetProtocol.Version}");
                return;
            }
            if (_order.Count >= _options.MaxPlayers)
            {
                SendReject(from, RejectReason.Full);
                return;
            }
            if (!IsFinite(hello.Lat) || !IsFinite(hello.Lng) || Math.Abs(hello.Lat) > 85 || Math.Abs(hello.Lng) > 180)
            {
                hello.Lat = 55.752;
                hello.Lng = 37.6135;
            }
            if (!_hasFrame || (_order.Count == 0 && !_options.OriginLat.HasValue))
            {
                _frame = new RoomFrame(hello.Lat, hello.Lng);
                _hasFrame = true;
                GenerateWorld(); // the room moved: its objects are placed around the new centre
            }

            var p = new Player
            {
                Id = _nextId++,
                Address = from,
                Name = string.IsNullOrWhiteSpace(hello.Name) ? "Catcher" : hello.Name.Trim(),
                LastHeardMs = now,
                Credit = _options.Rules.TickRate * _options.InputBurstSeconds,
                Replicator = new WorldReplicator(_world, _options.Replication, Profiler, ReplicationFlags.All),
            };
            if (_nextId == 0) _nextId = 1;
            SpawnPoint(hello, out float x, out float z);
            p.State = CatcherState.Spawn(x, z, _options.Rules);
            _players[from] = p;
            _order.Add(p);
            _rosterDirty = true;
            SendWelcome(p);
            string channel = _security.HasSession(from) ? $"sealed key={_security.KeyId(from)}" : "in the clear";
            _log($"[{p.Tag}] joined at ({x:0.0}, {z:0.0}) m, spawn={hello.Spawn}, {channel}, players={_order.Count}");
        }

        void SpawnPoint(HelloMsg hello, out float x, out float z)
        {
            float radius = _options.Rules.RoomRadius * 0.9f;
            if (hello.Spawn == SpawnMode.Here)
            {
                _frame.ToLocal(hello.Lat, hello.Lng, out x, out z);
                float d = (float)Math.Sqrt(x * x + z * z);
                if (d <= radius) return;
            }
            float cx = 0, cz = 0;
            if (_order.Count > 0)
            {
                var near = _order[_random.Next(_order.Count)];
                cx = near.State.X;
                cz = near.State.Z;
            }
            double angle = _random.NextDouble() * Math.PI * 2;
            float dist = _order.Count > 0 ? 8f : 0f;
            x = cx + (float)Math.Sin(angle) * dist;
            z = cz + (float)Math.Cos(angle) * dist;
        }

        void OnMovement(Player p, MovementMsg msg, double now)
        {
            if (!p.HaveFlags || msg.Replication != p.Flags)
            {
                if (p.HaveFlags) _log($"[{p.Tag}] replication {NetProfiler.Describe(p.Flags)} -> {NetProfiler.Describe(msg.Replication)}");
                p.HaveFlags = true;
                p.Replicator.SetFlags(msg.Replication);
            }
            p.Replicator.OnAck(msg.AckSeq, msg.AckBits, now);
            if (IsFinite(msg.ViewYaw)) p.ViewYaw = msg.ViewYaw;

            if ((int)(msg.ClientTimeMs - p.LastClientTime) > 0 || p.LastClientTime == 0)
            {
                p.LastClientTime = msg.ClientTimeMs;
                p.LastClientTimeAtMs = now;
            }

            var rules = _options.Rules;
            uint lastInPacket = 0;
            bool throttled = false;
            foreach (var cmd in msg.Inputs)
            {
                lastInPacket = Math.Max(lastInPacket, cmd.Seq);
                if (cmd.Seq <= p.LastInput) continue;
                if (p.Credit < 1)
                {
                    // Faster than real time: wait. The client repeats unconfirmed inputs, so they come back.
                    throttled = true;
                    p.Throttled++;
                    break;
                }
                if (cmd.Seq > p.LastInput + 1)
                {
                    // Inputs that never arrived in any resend (or fell out of a sped-up client's window): skipped.
                    p.Skipped += cmd.Seq - p.LastInput - 1;
                }
                var input = cmd;
                input.Buttons &= InputButtons.Run | InputButtons.Dash; // unknown flags are ignored, not trusted
                var verdict = CatcherMotor.Step(ref p.State, input, rules);
                p.Credit -= 1;
                p.LastInput = cmd.Seq;
                if (input.Dash)
                {
                    p.LastDashSeq = cmd.Seq;
                    p.LastVerdict = verdict;
                    if (verdict == DashVerdict.Accepted)
                        _log($"[{p.Tag}] DASH accepted input={cmd.Seq} stamina={p.State.Stamina:0}");
                    else
                        _log($"[{p.Tag}] DASH REJECTED input={cmd.Seq}: {Describe(verdict, p.State, rules)}");
                }
            }

            if (throttled && now >= p.NextThrottleLogMs)
            {
                p.NextThrottleLogMs = now + 2000;
                _log($"[{p.Tag}] inputs faster than real time: held back {p.Throttled}, skipped {p.Skipped} (speed hack?)");
            }

            // The client's own idea of where it stands after its newest input — compared, never applied.
            if (p.LastInput == lastInPacket && IsFinite(msg.PredX) && IsFinite(msg.PredZ))
            {
                float dx = msg.PredX - p.State.X, dz = msg.PredZ - p.State.Z;
                float error = (float)Math.Sqrt(dx * dx + dz * dz);
                bool diverged = error > _options.DivergenceLogM;
                if (diverged && !p.Diverged)
                    _log($"[{p.Tag}] client claims ({msg.PredX:0.0}, {msg.PredZ:0.0}), server has ({p.State.X:0.0}, {p.State.Z:0.0}): off by {error:0.0} m -> client corrected");
                p.Diverged = diverged;
            }
        }

        static string Describe(DashVerdict v, CatcherState s, MotorRules rules) => v switch
        {
            DashVerdict.Cooldown => $"cooldown, {(s.DashReadyAt - s.Tick) / (float)rules.TickRate:0.00} s left",
            DashVerdict.NoStamina => $"stamina {s.Stamina:0} < {rules.DashStaminaCost:0}",
            DashVerdict.AlreadyDashing => "already dashing",
            _ => v.ToString(),
        };

        void SendWelcome(Player p)
        {
            var w = new WelcomeMsg
            {
                PlayerId = p.Id,
                OriginLat = _frame.OriginLat,
                OriginLng = _frame.OriginLng,
                Rules = _options.Rules,
                Spawn = p.State,
            };
            w.Write(_writer.Begin(PacketType.Welcome));
            Send(p, PacketType.Welcome);
        }

        void SendReject(IPEndPoint to, RejectReason reason)
        {
            _writer.Begin(PacketType.Reject).U8((byte)reason);
            Transmit(_writer.Buffer, _writer.Finish(0), to);
        }

        void SendState(Player p, double now)
        {
            _others.Clear();
            bool relevancy = p.HaveFlags && (p.Flags & ReplicationFlags.Relevancy) != 0;
            float reach = _options.Replication.RelevanceRadius + _options.Replication.RelevanceMargin;
            foreach (var o in _order)
            {
                if (o == p) continue;
                if (relevancy)
                {
                    float dx = o.State.X - p.State.X, dz = o.State.Z - p.State.Z;
                    if (dx * dx + dz * dz > reach * reach) continue; // too far to matter (the roster still names them)
                }
                _others.Add(new RemoteSnapshot
                {
                    Id = o.Id,
                    X = o.State.X,
                    Z = o.State.Z,
                    Heading = o.State.Heading,
                    Speed = o.State.Speed,
                    Dashing = o.State.Dashing,
                });
            }
            var msg = new StateMsg
            {
                ServerTimeMs = ServerTime,
                EchoClientTimeMs = p.LastClientTime,
                HoldMs = (ushort)Math.Min(ushort.MaxValue, Math.Max(0, now - p.LastClientTimeAtMs)),
                LastInputSeq = p.LastInput,
                Self = p.State,
                LastDashSeq = p.LastDashSeq,
                LastDashVerdict = p.LastVerdict,
                Diverged = p.Diverged,
                Quantized = p.HaveFlags && (p.Flags & ReplicationFlags.Quantize) != 0,
                Others = _others,
            };
            msg.Write(_writer.Begin(PacketType.State));
            Send(p, PacketType.State);
        }

        void SendWorld(Player p, double now)
        {
            p.Replicator.Send(_writer, p.State.X, p.State.Z, p.ViewYaw, now, ServerTime, p.PacketSeq, () =>
            {
                ushort seq = p.PacketSeq;
                WorldBytesOut += Send(p, PacketType.World);
                return seq;
            });
        }

        void SendRoster()
        {
            if (_order.Count == 0) return;
            var w = _writer.Begin(PacketType.Roster);
            int n = Math.Min(_order.Count, 40);
            w.U8((byte)n);
            for (int i = 0; i < n; i++)
            {
                w.U16(_order[i].Id);
                w.Str(_order[i].Name, 24);
            }
            int length = 0;
            foreach (var p in _order)
            {
                length = Transmit(w.Buffer, w.Finish(p.PacketSeq++), p.Address);
                Profiler.Sent(PacketType.Roster, length, p.HaveFlags ? p.Flags : ReplicationFlags.All);
            }
        }

        int Send(Player p, PacketType type)
        {
            int length = Transmit(_writer.Buffer, _writer.Finish(p.PacketSeq++), p.Address);
            Profiler.Sent(type, length, p.Flags);
            return length + 28;
        }

        /// <summary>Puts a plain datagram on the wire, sealed for a client with a session; returns the bytes sent (0: not allowed in the clear).</summary>
        int Transmit(byte[] data, int length, IPEndPoint to)
        {
            var wire = _security.Outgoing(data, length, to, out int n);
            if (wire == null) return 0;
            _transport.Send(wire, n, to);
            BytesOut += n + 28;
            return n;
        }

        void DropSilent(double now)
        {
            for (int i = _order.Count - 1; i >= 0; i--)
                if (now - _order[i].LastHeardMs > _options.TimeoutMs) Remove(_order[i], "timed out");
        }

        void Remove(Player p, string why)
        {
            _players.Remove(p.Address);
            _order.Remove(p);
            _security.Forget(p.Address);
            _rosterDirty = true;
            _log($"[{p.Tag}] {why}, players={_order.Count}");
        }

        static bool IsFinite(double v) => !double.IsNaN(v) && !double.IsInfinity(v);
    }
}
