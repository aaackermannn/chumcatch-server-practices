using System;
using System.Collections.Generic;
using System.Net;

namespace ChumCatch.Net
{
    public enum NetClientStatus
    {
        Offline,
        Connecting,
        Connected,
        /// <summary>The server stopped answering.</summary>
        Lost,
        Rejected,
    }

    /// <summary>What the player is doing this frame, in the room's frame (x = east, z = north, length ≤ 1).</summary>
    public struct ControlInput
    {
        public float MoveX;
        public float MoveZ;
        public bool Run;
        /// <summary>The dash button went down this frame; kept until the next simulation step takes it.</summary>
        public bool DashPressed;
        /// <summary>Where the camera looks, degrees clockwise from north: the server's view cone uses it.</summary>
        public float ViewYaw;
    }

    /// <summary>Switches for the experiments of the course work.</summary>
    public sealed class NetClientOptions
    {
        /// <summary>Move at once with the local copy of the movement rules (client-side prediction).</summary>
        public bool Prediction = true;
        /// <summary>After a correction, apply the inputs the server has not confirmed yet again on top of its state.</summary>
        public bool Replay = true;
        /// <summary>Show other catchers between two server states, a little in the past, instead of jumping.</summary>
        public bool Interpolation = true;
        public int InterpolationDelayMs = 100;
        /// <summary>A prediction this far from the server's result is corrected.</summary>
        public float CorrectionThresholdM = 0.05f;
        /// <summary>Corrections up to this size are blended in over a few frames; larger ones snap.</summary>
        public float SmoothCorrectionMaxM = 3f;
        /// <summary>The replication optimisations to ask the server for (sent with every input packet).</summary>
        public ReplicationFlags Replication = ReplicationFlags.All;
        /// <summary>Agree a key with the server before HELLO and seal every packet with it (practice 6).</summary>
        public bool Encryption = true;
        /// <summary>The server's long-term public key known in advance (pinned); null accepts whoever answers.</summary>
        public byte[] ServerKey;
    }

    /// <summary>
    /// Ways for the client to break the rules on purpose and see the server refuse (the "intentional divergence"
    /// of the course): they only change what this client predicts; the server keeps its own rules.
    /// </summary>
    public sealed class NetCheats
    {
        /// <summary>On a dash press the client forgets its own cooldown and dashes at once; the server still refuses.</summary>
        public bool NoCooldown;
        /// <summary>The local clock runs faster: more inputs per second than the server allows (a speed hack).</summary>
        public float TimeScale = 1f;
    }

    /// <summary>
    /// The client side of a real-time room. Each simulation step it turns the controls into an <see cref="InputCmd"/>,
    /// moves its own catcher at once with <see cref="CatcherMotor"/> (prediction) and remembers the input with the
    /// state it led to (the saved moves). Inputs, not positions, go to the server. When the server's state for an
    /// input arrives, the remembered state is compared with it: on a difference the server's state is taken and the
    /// inputs it has not seen yet are applied again (reconciliation). Other catchers are drawn between the last two
    /// server states, slightly in the past (interpolation).
    /// Engine-free: Unity calls <see cref="Update"/> every frame; the bots in the server tools do the same.
    /// </summary>
    public sealed class NetClient : IDisposable
    {
        struct SavedMove
        {
            public InputCmd Input;
            public CatcherState After;
            public double PressedAtMs;
        }

        internal struct Snapshot
        {
            public double TimeMs;
            public float X, Z, Heading, Speed;
            public bool Dashing;
        }

        public sealed class RemoteCatcher
        {
            public ushort Id;
            public string Name = "";
            public float X, Z, Heading, Speed;
            public bool Dashing;
            internal readonly List<Snapshot> Snapshots = new List<Snapshot>();
            internal double LastSeenMs;
        }

        readonly IDatagramTransport _transport;
        readonly Func<double> _clock;
        readonly PacketWriter _writer = new PacketWriter();
        readonly PacketReader _reader = new PacketReader();
        readonly List<SavedMove> _moves = new List<SavedMove>();
        readonly List<InputCmd> _sendBuffer = new List<InputCmd>();
        readonly List<RemoteSnapshot> _snapshots = new List<RemoteSnapshot>();
        readonly Dictionary<ushort, RemoteCatcher> _remotes = new Dictionary<ushort, RemoteCatcher>();
        readonly List<RemoteCatcher> _remoteList = new List<RemoteCatcher>();
        readonly Dictionary<ushort, string> _names = new Dictionary<ushort, string>();
        readonly double _startMs;
        readonly byte[] _wire = new byte[NetProtocol.MaxPacket];
        readonly byte[] _plain = new byte[NetProtocol.MaxPacket];
        /// <summary>With only unproven answers to the key exchange this long, the connect is refused.</summary>
        const double UntrustedAfterMs = 3000;
        ClientHandshake _handshake;
        SecureChannel _channel;
        double _lastKeyExchangeMs;

        IPEndPoint _server;
        HelloMsg _hello;
        ushort _packetSeq;
        uint _inputSeq;
        double _lastUpdateMs, _accumMs, _connectStartedMs, _lastHelloMs, _lastHeardMs;
        bool _dashLatched;
        double _dashPressedAtMs;
        uint _lastDashSeqSeen;
        uint _lastAck;
        bool _haveServerSelf;
        uint _latestServerTime;
        double _latestServerRecvMs;
        ushort _ackSeq;
        uint _ackBits;
        bool _haveAckSeq;
        float _viewYaw;
        bool _wasIdle = true;
        uint _moveStartSeq;
        double _moveStartMs = -1;

        CatcherState _predicted, _previousPredicted, _serverSelf, _displaySelf;
        bool _predictionWas = true;
        float _offsetX, _offsetZ;
        bool _hasSelf;

        public NetClientStatus Status { get; private set; }
        public NetClientOptions Options { get; } = new NetClientOptions();
        public NetCheats Cheats { get; } = new NetCheats();
        public NetStats Stats { get; } = new NetStats();
        /// <summary>The encrypted session: its state, the server's key, what was refused.</summary>
        public NetSecurity Security { get; } = new NetSecurity();
        public event Action<NetEvent> Event;

        public ushort PlayerId { get; private set; }
        public RoomFrame Frame { get; private set; }
        /// <summary>The room's objects (chums, altars, craters) as replicated to this client.</summary>
        public NetWorld World { get; } = new NetWorld();
        /// <summary>The server's clock as estimated here: its last state's time plus the time since it came.</summary>
        public double ServerNowMs => _latestServerTime + (Now - _latestServerRecvMs);
        /// <summary>The server's movement rules (the client predicts with a copy, possibly cheated).</summary>
        public MotorRules Rules { get; private set; } = MotorRules.Default;
        public IPEndPoint Server => _server;

        /// <summary>The own catcher where it is drawn: predicted (smoothed after corrections) or the server's state.</summary>
        public bool HasSelf => _hasSelf;
        public float SelfX => _displaySelf.X + _offsetX;
        public float SelfZ => _displaySelf.Z + _offsetZ;
        public float SelfHeading => _displaySelf.Heading;
        public float SelfSpeed => _displaySelf.Speed;
        public bool SelfDashing => _displaySelf.Dashing;
        /// <summary>The latest state the server confirmed for this catcher.</summary>
        public CatcherState ServerSelf => _serverSelf;
        public CatcherState PredictedSelf => _predicted;
        public float Stamina01 => Rules.StaminaMax > 0 ? Current.Stamina / Rules.StaminaMax : 0;

        /// <summary>0 when a dash is ready, 1 just after one, going down as the cooldown runs.</summary>
        public float DashCooldown01
        {
            get
            {
                var s = Current;
                if (s.Tick >= s.DashReadyAt || Rules.DashCooldownTicks <= 0) return 0;
                return (float)(s.DashReadyAt - s.Tick) / Rules.DashCooldownTicks;
            }
        }

        CatcherState Current => Options.Prediction ? _predicted : _serverSelf;

        public IReadOnlyList<RemoteCatcher> Remotes => _remoteList;

        public NetClient(IDatagramTransport transport, Func<double> clockMs)
        {
            _transport = transport;
            _clock = clockMs;
            _startMs = clockMs();
        }

        double Now => _clock();
        uint ClientTime => (uint)(Now - _startMs);

        public void Connect(IPEndPoint server, string name, double lat, double lng, SpawnMode spawn)
        {
            if (Status == NetClientStatus.Connected || Status == NetClientStatus.Connecting) Disconnect();
            _server = server;
            _hello = new HelloMsg { Version = NetProtocol.Version, Spawn = spawn, Lat = lat, Lng = lng, Name = name };
            Status = NetClientStatus.Connecting;
            _connectStartedMs = Now;
            _lastHelloMs = double.MinValue;
            ResetSession();
            Raise(NetEventKind.Connecting);
        }

        public void Disconnect()
        {
            if (Status == NetClientStatus.Connected || Status == NetClientStatus.Connecting)
            {
                Send(_writer.Begin(PacketType.Bye));
                Raise(NetEventKind.Disconnected);
            }
            Status = NetClientStatus.Offline;
            _hasSelf = false;
            _remotes.Clear();
            _remoteList.Clear();
            World.Reset();
        }

        void ResetSession()
        {
            _moves.Clear();
            _remotes.Clear();
            _remoteList.Clear();
            _names.Clear();
            _inputSeq = 0;
            _lastAck = 0;
            _accumMs = 0;
            _dashLatched = false;
            _lastDashSeqSeen = 0;
            _haveServerSelf = false;
            _hasSelf = false;
            _offsetX = _offsetZ = 0;
            _wasIdle = true;
            _moveStartMs = -1;
            _haveAckSeq = false;
            _ackBits = 0;
            World.Reset();
            Stats.Reset();
            // A fresh ephemeral key for every connect: nothing of an earlier session is reused.
            _channel?.Dispose();
            _channel = null;
            _handshake = Options.Encryption ? new ClientHandshake() : null;
            _lastKeyExchangeMs = double.MinValue;
            Security.Reset(Options.Encryption);
        }

        /// <summary>Moves this client's catcher without telling the server — which then puts it back.</summary>
        public void CheatTeleport(float dx, float dz)
        {
            if (!_hasSelf) return;
            // Only the current state changes, as a memory edit would: the inputs already sent keep their old
            // results, so the server's answers disagree from the first input after the jump — one round trip later.
            _predicted.X += dx;
            _predicted.Z += dz;
            _previousPredicted = _predicted;
            Raise(NetEventKind.Teleported, Math.Sqrt(dx * dx + dz * dz));
        }

        /// <summary>Once a frame: receive, step the simulation at its fixed rate, send the inputs, update the views.</summary>
        public void Update(ControlInput controls)
        {
            double now = Now;
            double frameMs = _lastUpdateMs > 0 ? now - _lastUpdateMs : 0;
            _lastUpdateMs = now;
            // Before anything arrives: a state received with stale predictions would count as a correction.
            if (Options.Prediction != _predictionWas)
            {
                _predictionWas = Options.Prediction;
                if (Options.Prediction && Status == NetClientStatus.Connected) Resync(Rules);
            }
            (_transport as NetEmulator)?.Flush();
            Receive(now);
            Stats.Tick(now);

            switch (Status)
            {
                case NetClientStatus.Connecting:
                    if (_handshake != null && _channel == null)
                    {
                        // Key agreement first; the request goes again until the server answers.
                        if (Security.State == SecureState.Handshaking && now - _lastKeyExchangeMs >= 500)
                        {
                            _lastKeyExchangeMs = now;
                            _handshake.WriteRequest(_writer.Begin(PacketType.KeyExchange));
                            Send(_writer);
                            Security.KeyExchangesSent++;
                        }
                        if (Security.Error != HandshakeResult.Ok && now - _connectStartedMs > UntrustedAfterMs)
                        {
                            // Answers came, but none from a server that could prove who it is: do not talk to it.
                            Security.State = SecureState.Failed;
                            Status = NetClientStatus.Rejected;
                            Raise(NetEventKind.Untrusted, (int)Security.Error);
                            return;
                        }
                    }
                    else if (now - _lastHelloMs >= 500)
                    {
                        _lastHelloMs = now;
                        _hello.Write(_writer.Begin(PacketType.Hello));
                        Send(_writer);
                    }
                    if (now - _connectStartedMs > 10000) Lose();
                    return;
                case NetClientStatus.Connected:
                    break;
                default:
                    return;
            }

            if (now - _lastHeardMs > 5000)
            {
                Lose();
                return;
            }

            _viewYaw = controls.ViewYaw;
            if (controls.DashPressed && !_dashLatched)
            {
                _dashLatched = true;
                _dashPressedAtMs = now;
            }

            var rules = Rules;
            double stepMs = 1000.0 / rules.TickRate;
            _accumMs += frameMs * Math.Max(0.1f, Cheats.TimeScale);
            int steps = 0;
            bool stepped = false;
            while (_accumMs >= stepMs && steps < 8)
            {
                _accumMs -= stepMs;
                steps++;
                Step(controls, rules, now);
                stepped = true;
            }
            if (_accumMs > stepMs * 8) _accumMs = 0; // a long hitch: do not try to catch up for seconds

            if (stepped) SendInputs();
            UpdateViews(now, frameMs, stepMs);
        }

        void Step(ControlInput c, MotorRules rules, double now)
        {
            _inputSeq++;
            bool dash = _dashLatched;
            _dashLatched = false;
            var input = InputCmd.From(_inputSeq, c.MoveX, c.MoveZ, c.Run, dash);

            // The delay from starting to walk until the catcher moves on screen.
            bool idle = input.MoveX == 0 && input.MoveZ == 0;
            if (_wasIdle && !idle)
            {
                _moveStartSeq = _inputSeq;
                _moveStartMs = now;
                if (Options.Prediction) Stats.MoveReactionMs = 0;
            }
            _wasIdle = idle;

            var move = new SavedMove { Input = input, PressedAtMs = dash ? _dashPressedAtMs : -1 };
            if (Options.Prediction)
            {
                _previousPredicted = _predicted;
                // The cheat a hacked client would do: forget its own cooldown. The server keeps its own.
                if (dash && Cheats.NoCooldown) _predicted.DashReadyAt = 0;
                var verdict = CatcherMotor.Step(ref _predicted, input, rules);
                if (dash)
                {
                    if (verdict == DashVerdict.Accepted)
                    {
                        Stats.DashReactionMs = (float)(now - _dashPressedAtMs);
                        Raise(NetEventKind.DashPredicted, Stats.DashReactionMs);
                    }
                    else
                    {
                        Raise(NetEventKind.DashRefusedLocally, 0, verdict);
                    }
                }
                move.After = _predicted;
            }
            _moves.Add(move);
            // A server that stopped confirming must not make the list grow for ever.
            if (_moves.Count > rules.TickRate * 10) _moves.RemoveAt(0);
            Stats.PendingInputs = _moves.Count;
        }

        void SendInputs()
        {
            _sendBuffer.Clear();
            int from = Math.Max(0, _moves.Count - MovementMsg.MaxInputs);
            for (int i = from; i < _moves.Count; i++) _sendBuffer.Add(_moves[i].Input);
            var msg = new MovementMsg
            {
                ClientTimeMs = ClientTime,
                PredX = _predicted.X,
                PredZ = _predicted.Z,
                AckSeq = _ackSeq,
                AckBits = _haveAckSeq ? _ackBits : 0,
                ViewYaw = _viewYaw,
                Replication = Options.Replication,
                Inputs = _sendBuffer,
            };
            msg.Write(_writer.Begin(PacketType.Movement));
            Send(_writer);
        }

        void Receive(double now)
        {
            while (_transport.TryReceive(out var data, out int length, out var from))
            {
                if (_server == null || !from.Equals(_server)) continue;
                if (!PacketHeader.TryRead(data, length, out var header)) continue;
                int wire = length;
                if (header.Type == PacketType.KeyExchange)
                {
                    OnKeyExchange(data, header, now);
                    continue;
                }
                if (header.Type == PacketType.Encrypted)
                {
                    // Opened only with the key; a changed, forged or replayed packet is dropped (counted in Security).
                    if (_channel == null) continue;
                    length = _channel.Open(data, length, _plain, out _);
                    if (length == 0) continue;
                    data = _plain;
                    PacketHeader.TryRead(data, length, out header);
                }
                else if (_handshake != null)
                {
                    // Encryption is on: a plain packet could come from anyone (a forged REJECT or BYE) — not trusted.
                    Security.PlainDropped++;
                    continue;
                }
                Stats.Received(wire + 28); // + IPv4 and UDP headers, as a capture would count
                _reader.Reset(data, NetProtocol.HeaderSize, header.PayloadSize);
                _lastHeardMs = now;
                // The server numbers every packet to this client: gaps are losses; what came is acknowledged.
                if (Status == NetClientStatus.Connected)
                {
                    Stats.StateSeq(header.Seq);
                    NoteReceived(header.Seq);
                }
                switch (header.Type)
                {
                    case PacketType.Welcome:
                        OnWelcome(WelcomeMsg.Read(_reader), now);
                        break;
                    case PacketType.State:
                        if (Status != NetClientStatus.Connected) break;
                        Stats.ReceivedState(wire + 28);
                        var state = StateMsg.Read(_reader, _snapshots);
                        if (_reader.Failed) break;
                        OnState(state, now);
                        break;
                    case PacketType.World:
                        if (Status != NetClientStatus.Connected) break;
                        Stats.ReceivedWorld(wire + 28);
                        World.Apply(_reader, header.Seq);
                        break;
                    case PacketType.Roster:
                        OnRoster();
                        break;
                    case PacketType.Reject:
                        Status = NetClientStatus.Rejected;
                        Raise(NetEventKind.Rejected, _reader.U8());
                        break;
                    case PacketType.Bye:
                        Lose();
                        break;
                }
            }
        }

        void OnKeyExchange(byte[] data, PacketHeader header, double now)
        {
            if (_handshake == null || _channel != null || Status != NetClientStatus.Connecting) return;
            var result = _handshake.Complete(data, NetProtocol.HeaderSize, header.PayloadSize, Options.ServerKey, out var channel);
            if (_handshake.ServerKey != null) Security.ServerFingerprint = Handshake.Fingerprint(_handshake.ServerKey);
            if (result != HandshakeResult.Ok)
            {
                // Anyone can send a datagram "from" the server's address, and our request may have been damaged on
                // the way: one bad answer must not end the connect. Keep asking; if no answer proves to be the
                // server within a few seconds, give up (see Update).
                if (result != HandshakeResult.Malformed) Security.Error = result;
                Security.BadReplies++;
                return;
            }
            _channel = channel;
            Security.Channel = channel;
            Security.State = SecureState.Secure;
            Security.KeyId = channel.KeyId;
            Security.ServerVerified = Options.ServerKey != null;
            Security.HandshakeMs = now - _connectStartedMs;
            _lastHeardMs = now;
            _lastHelloMs = double.MinValue; // HELLO at once, now sealed
            Raise(NetEventKind.Secured, Security.HandshakeMs);
        }

        /// <summary>Remembers the newest packet number and which of the 32 before it came — sent back as acks.</summary>
        void NoteReceived(ushort seq)
        {
            if (!_haveAckSeq)
            {
                _ackSeq = seq;
                _ackBits = 0;
                _haveAckSeq = true;
                return;
            }
            int d = (short)(seq - _ackSeq);
            if (d > 0)
            {
                _ackBits = d > 32 ? 0 : d == 32 ? 1u << 31 : (_ackBits << d) | (1u << (d - 1));
                _ackSeq = seq;
            }
            else if (d < 0 && d >= -32)
            {
                _ackBits |= 1u << (-d - 1);
            }
        }

        void OnWelcome(WelcomeMsg w, double now)
        {
            if (_reader.Failed || Status != NetClientStatus.Connecting) return;
            PlayerId = w.PlayerId;
            Frame = new RoomFrame(w.OriginLat, w.OriginLng);
            Rules = w.Rules;
            _predicted = _previousPredicted = _serverSelf = _displaySelf = w.Spawn;
            _inputSeq = 0;
            _lastAck = 0;
            _hasSelf = true;
            Status = NetClientStatus.Connected;
            _lastHeardMs = now;
            Raise(NetEventKind.Connected);
        }

        void OnRoster()
        {
            int n = _reader.U8();
            var seen = new HashSet<ushort>();
            for (int i = 0; i < n && !_reader.Failed; i++)
            {
                ushort id = _reader.U16();
                string name = _reader.Str();
                seen.Add(id);
                if (id == PlayerId) continue;
                if (!_names.ContainsKey(id)) Raise(NetEventKind.PlayerJoined, 0, DashVerdict.None, name);
                _names[id] = name;
                if (_remotes.TryGetValue(id, out var r)) r.Name = name;
            }
            if (_reader.Failed) return;
            var gone = new List<ushort>();
            foreach (var id in _names.Keys)
                if (!seen.Contains(id)) gone.Add(id);
            foreach (var id in gone)
            {
                Raise(NetEventKind.PlayerLeft, 0, DashVerdict.None, _names[id]);
                _names.Remove(id);
                if (_remotes.Remove(id)) RebuildRemoteList();
            }
        }

        void OnState(StateMsg s, double now)
        {
            // Out-of-order datagrams: an older state than the newest one already applied changes nothing.
            if (_haveServerSelf && (int)(s.ServerTimeMs - _latestServerTime) < 0) return;
            Stats.Rtt((float)(ClientTime - s.EchoClientTimeMs) - s.HoldMs);
            _latestServerTime = s.ServerTimeMs;
            _latestServerRecvMs = now;
            _haveServerSelf = true;
            _serverSelf = s.Self;

            OnDashVerdict(s, now);

            // The first time the server's catcher moves after the player started walking.
            if (_moveStartMs >= 0 && !Options.Prediction && s.LastInputSeq >= _moveStartSeq && s.Self.Speed > 0.01f)
            {
                Stats.MoveReactionMs = (float)(now - _moveStartMs);
                _moveStartMs = -1;
            }

            if (s.LastInputSeq > _lastAck || _moves.Count == 0 || !Options.Prediction) Reconcile(s, now);
            UpdateRemotes(s, now);
        }

        void OnDashVerdict(StateMsg s, double now)
        {
            if (s.LastDashSeq == 0 || s.LastDashSeq == _lastDashSeqSeen) return;
            _lastDashSeqSeen = s.LastDashSeq;
            double pressed = -1;
            foreach (var m in _moves)
                if (m.Input.Seq == s.LastDashSeq) pressed = m.PressedAtMs;
            float ms = pressed >= 0 ? (float)(now - pressed) : -1;
            if (ms >= 0) Stats.DashConfirmMs = ms;
            if (s.LastDashVerdict == DashVerdict.Accepted)
            {
                if (!Options.Prediction && ms >= 0) Stats.DashReactionMs = ms;
                Raise(NetEventKind.DashAccepted, ms);
            }
            else
            {
                Raise(NetEventKind.DashRejected, ms, s.LastDashVerdict);
            }
        }

        /// <summary>
        /// Compares the remembered state for the input the server has just confirmed with the server's state; on a
        /// difference takes the server's state and applies the unconfirmed inputs again.
        /// </summary>
        void Reconcile(StateMsg s, double now)
        {
            uint ack = s.LastInputSeq;
            _lastAck = Math.Max(_lastAck, ack);

            int ackIndex = -1;
            for (int i = 0; i < _moves.Count; i++)
                if (_moves[i].Input.Seq == ack) { ackIndex = i; break; }

            if (!Options.Prediction)
            {
                DropConfirmed(ack);
                return;
            }

            bool wrong;
            float error = 0;
            if (ackIndex >= 0)
            {
                error = CatcherMotor.Error(_moves[ackIndex].After, s.Self);
                wrong = error > Options.CorrectionThresholdM;
            }
            else
            {
                // The confirmed input is no longer remembered (switching prediction on, a long stall): start over
                // from the server's state.
                wrong = _moves.Count == 0 || ack > _moves[_moves.Count - 1].Input.Seq || ack < _moves[0].Input.Seq;
                if (wrong) error = CatcherMotor.Error(_predicted, s.Self);
            }
            DropConfirmed(ack);
            if (!wrong) return;

            var before = _predicted;
            var rules = Rules;
            _predicted = s.Self;
            int replayed = 0;
            if (Options.Replay)
            {
                for (int i = 0; i < _moves.Count; i++)
                {
                    var m = _moves[i];
                    if (m.Input.Seq <= ack) continue;
                    CatcherMotor.Step(ref _predicted, m.Input, rules);
                    m.After = _predicted;
                    _moves[i] = m;
                    replayed++;
                }
            }
            else
            {
                // Without replay the unconfirmed inputs are forgotten: the catcher snaps back to where the server was
                // a round trip ago — the rubber-banding replay exists to avoid.
                _moves.Clear();
                _inputSeq = Math.Max(_inputSeq, ack);
            }
            _previousPredicted = _predicted;

            float jump = (float)Math.Sqrt((before.X - _predicted.X) * (before.X - _predicted.X) + (before.Z - _predicted.Z) * (before.Z - _predicted.Z));
            if (error > 0.1f || jump > 0.1f)
            {
                Stats.Corrections++;
                Stats.LastCorrectionM = Math.Max(error, jump);
                Stats.LastCorrectionAtMs = now;
                Stats.ReplayedInputs = replayed;
                Raise(NetEventKind.Correction, Stats.LastCorrectionM, DashVerdict.None, null, replayed);
            }
            // Small corrections are blended in so the catcher glides to the right place; big ones jump.
            if (jump <= Options.SmoothCorrectionMaxM)
            {
                _offsetX += before.X - _predicted.X;
                _offsetZ += before.Z - _predicted.Z;
            }
            else
            {
                _offsetX = _offsetZ = 0;
            }
        }

        /// <summary>
        /// Prediction switched back on: nothing was predicted meanwhile, so start from the server's confirmed state
        /// and apply the inputs it has not confirmed yet — the same as a reconciliation, but not a correction.
        /// </summary>
        void Resync(MotorRules rules)
        {
            _predicted = _serverSelf;
            for (int i = 0; i < _moves.Count; i++)
            {
                var m = _moves[i];
                if (m.Input.Seq < _lastAck) continue;
                if (m.Input.Seq > _lastAck) CatcherMotor.Step(ref _predicted, m.Input, rules);
                m.After = _predicted;
                _moves[i] = m;
            }
            _previousPredicted = _predicted;
            _offsetX = _offsetZ = 0;
        }

        void DropConfirmed(uint ack)
        {
            int n = 0;
            while (n < _moves.Count && _moves[n].Input.Seq < ack) n++;
            if (n > 0) _moves.RemoveRange(0, n);
            Stats.PendingInputs = _moves.Count;
        }

        void UpdateRemotes(StateMsg s, double now)
        {
            bool changed = false;
            foreach (var o in s.Others)
            {
                if (o.Id == PlayerId) continue;
                if (!_remotes.TryGetValue(o.Id, out var r))
                {
                    r = new RemoteCatcher { Id = o.Id, X = o.X, Z = o.Z, Heading = o.Heading };
                    if (_names.TryGetValue(o.Id, out var name)) r.Name = name;
                    _remotes[o.Id] = r;
                    changed = true;
                }
                r.LastSeenMs = now;
                r.Snapshots.Add(new Snapshot { TimeMs = s.ServerTimeMs, X = o.X, Z = o.Z, Heading = o.Heading, Speed = o.Speed, Dashing = o.Dashing });
                if (r.Snapshots.Count > 40) r.Snapshots.RemoveAt(0);
            }
            var stale = new List<ushort>();
            foreach (var kv in _remotes)
                if (now - kv.Value.LastSeenMs > 1500) stale.Add(kv.Key);
            foreach (var id in stale) _remotes.Remove(id);
            if (changed || stale.Count > 0) RebuildRemoteList();
        }

        void RebuildRemoteList()
        {
            _remoteList.Clear();
            _remoteList.AddRange(_remotes.Values);
        }

        void UpdateViews(double now, double frameMs, double stepMs)
        {
            if (Options.Prediction)
            {
                // Between two simulation steps: blend the last two predicted states by the time left over.
                float a = (float)Math.Min(1.0, _accumMs / stepMs);
                _displaySelf = _predicted;
                _displaySelf.X = _previousPredicted.X + (_predicted.X - _previousPredicted.X) * a;
                _displaySelf.Z = _previousPredicted.Z + (_predicted.Z - _previousPredicted.Z) * a;
                float decay = (float)Math.Exp(-frameMs / 80.0);
                _offsetX *= decay;
                _offsetZ *= decay;
            }
            else
            {
                // Without prediction the own catcher is wherever the server last said, glided to over a frame or two.
                float k = 1f - (float)Math.Exp(-frameMs / 40.0);
                var target = _serverSelf;
                _displaySelf.X += (target.X - _displaySelf.X) * k;
                _displaySelf.Z += (target.Z - _displaySelf.Z) * k;
                _displaySelf.Heading = target.Heading;
                _displaySelf.Speed = target.Speed;
                _displaySelf.Tick = target.Tick;
                _displaySelf.DashUntil = target.DashUntil;
                _offsetX = _offsetZ = 0;
            }

            double renderTime = _latestServerTime + (now - _latestServerRecvMs) - Options.InterpolationDelayMs;
            foreach (var r in _remoteList) SampleRemote(r, renderTime);
            if (_haveServerSelf) World.Advance(_latestServerTime + (now - _latestServerRecvMs), (float)(frameMs / 1000.0));
        }

        void SampleRemote(RemoteCatcher r, double renderTime)
        {
            var list = r.Snapshots;
            if (list.Count == 0) return;
            var last = list[list.Count - 1];
            if (!Options.Interpolation || list.Count == 1 || renderTime >= last.TimeMs)
            {
                Apply(r, last);
                return;
            }
            int i = list.Count - 2;
            while (i > 0 && list[i].TimeMs > renderTime) i--;
            var a = list[i];
            var b = list[i + 1];
            if (renderTime <= a.TimeMs)
            {
                Apply(r, a);
                return;
            }
            float t = (float)((renderTime - a.TimeMs) / Math.Max(1.0, b.TimeMs - a.TimeMs));
            r.X = a.X + (b.X - a.X) * t;
            r.Z = a.Z + (b.Z - a.Z) * t;
            float dh = ((b.Heading - a.Heading + 540f) % 360f) - 180f;
            r.Heading = (a.Heading + dh * t + 360f) % 360f;
            r.Speed = a.Speed + (b.Speed - a.Speed) * t;
            r.Dashing = t < 0.5f ? a.Dashing : b.Dashing;
        }

        static void Apply(RemoteCatcher r, Snapshot s)
        {
            r.X = s.X;
            r.Z = s.Z;
            r.Heading = s.Heading;
            r.Speed = s.Speed;
            r.Dashing = s.Dashing;
        }

        void Lose()
        {
            if (Status == NetClientStatus.Connected || Status == NetClientStatus.Connecting) Raise(NetEventKind.Lost);
            Status = NetClientStatus.Lost;
            _hasSelf = false;
        }

        void Send(PacketWriter w)
        {
            if (_server == null) return;
            int length = w.Finish(_packetSeq++);
            if (_channel != null)
            {
                int n = _channel.Seal(w.Buffer, length, _wire);
                _transport.Send(_wire, n, _server);
                Stats.Sent(n + 28);
                return;
            }
            // With encryption on nothing but the key exchange goes out in the clear.
            if (_handshake != null && (PacketType)w.Buffer[0] != PacketType.KeyExchange) return;
            _transport.Send(w.Buffer, length, _server);
            Stats.Sent(length + 28);
        }

        void Raise(NetEventKind kind, double value = 0, DashVerdict verdict = DashVerdict.None, string name = null, int count = 0) =>
            Event?.Invoke(new NetEvent { Kind = kind, AtMs = Now, Value = (float)value, Verdict = verdict, Name = name, Count = count });

        public void Dispose()
        {
            Disconnect();
            _channel?.Dispose();
            _transport.Dispose();
        }
    }
}
