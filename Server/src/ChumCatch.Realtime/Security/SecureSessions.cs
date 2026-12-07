using System;
using System.Collections.Generic;
using System.Net;
using ChumCatch.Net;

namespace ChumCatch.Realtime.Security
{
    public enum CryptoPolicy
    {
        /// <summary>No encryption: KEY_EXCHANGE is ignored, everything goes in the clear (the "before" of practice 6).</summary>
        Off,
        /// <summary>Clients may agree a key or stay in the clear.</summary>
        Optional,
        /// <summary>Only sealed packets are taken; a plain HELLO gets REJECT (encryption), anything else plain is dropped.</summary>
        Required,
    }

    /// <summary>
    /// The server's encrypted sessions, one per client address and port (UDP has no connections). Answers
    /// KEY_EXCHANGE, opens what comes in sealed and seals what goes out to a client that has a session.
    ///
    /// A packet that does not open (a changed byte, a wrong key, a replay) is dropped without an answer and logged
    /// as AUTH_FAIL with the sender's address — the first one at once, then a count every few seconds, so a flood of
    /// junk cannot flood the log. Key agreement costs the server three scalar multiplications, so new ones are
    /// limited (in all and per address); a repeated request with the same client key gets the same answer from
    /// memory, without new work. A new key from an address does not replace what is there: it waits as a candidate
    /// (up to three) and becomes the session only when a packet sealed with it arrives — proof that the client holds
    /// it. So a forged or damaged KEY_EXCHANGE from the same address cannot cut a player off, before or after HELLO.
    /// </summary>
    public sealed class SecureSessions
    {
        /// <summary>One agreed key: the client's public key it came from and our answer (to repeat if lost).</summary>
        sealed class Keyed
        {
            public SecureChannel Channel;
            public byte[] ClientKey;
            public byte[] Reply;
        }

        sealed class Session
        {
            public IPEndPoint Address;
            /// <summary>The key the client is known to hold: a packet sealed with it has opened. Replies go with it.</summary>
            public Keyed Confirmed;
            /// <summary>Newer keys nobody has used yet, oldest first.</summary>
            public readonly List<Keyed> Pending = new List<Keyed>();
            public double CreatedMs, LastHeardMs, LastRekeyMs;
            public long Fails;
            public double NextFailLogMs;
            public long FailsSinceLog;
            public OpenResult LastFail;
        }

        readonly ServerIdentity _identity;
        readonly Action<string> _log;
        readonly Dictionary<IPEndPoint, Session> _sessions = new Dictionary<IPEndPoint, Session>();
        readonly List<IPEndPoint> _stale = new List<IPEndPoint>();
        readonly byte[] _plain = new byte[NetProtocol.MaxPacket];
        readonly byte[] _wire = new byte[NetProtocol.MaxPacket];
        readonly PacketWriter _writer = new PacketWriter();
        double _tokens, _tokensAtMs;
        double _nextNoSessionLogMs, _nextPlainLogMs;
        long _noSessionSinceLog, _plainSinceLog;

        public CryptoPolicy Policy { get; set; }
        public ServerIdentity Identity => _identity;
        /// <summary>Key agreements a second (the bucket refills at this rate) and how many may come at once.</summary>
        public double HandshakesPerSecond = 20, HandshakeBurst = 40;
        /// <summary>The same address may agree a new key at most this often.</summary>
        public double RekeyIntervalMs = 1000;
        public double IdleMs = 60000;
        public int MaxSessions = 1024;

        public long Handshakes { get; private set; }
        public long HandshakesRefused { get; private set; }
        public long AuthFailures { get; private set; }
        public long Replays { get; private set; }
        public long PlainDropped { get; private set; }
        public long NoSession { get; private set; }
        public int Count => _sessions.Count;

        public SecureSessions(ServerIdentity identity, CryptoPolicy policy, Action<string> log)
        {
            _identity = identity;
            Policy = policy;
            _log = log ?? (_ => { });
            _tokens = HandshakeBurst;
        }

        public bool HasSession(IPEndPoint address) => _sessions.ContainsKey(address);

        public string KeyId(IPEndPoint address) =>
            _sessions.TryGetValue(address, out var s) ? Best(s)?.Channel.KeyId : null;

        /// <summary>The key to seal with: the confirmed one, or (before any packet came) the newest.</summary>
        static Keyed Best(Session s) => s.Confirmed ?? (s.Pending.Count > 0 ? s.Pending[s.Pending.Count - 1] : null);

        /// <summary>
        /// Takes one datagram from the network. True with the plain packet to handle; false when it was a key exchange
        /// (answered here) or must be dropped. <paramref name="sendRaw"/> sends a datagram as it is.
        /// </summary>
        public bool Incoming(byte[] data, int length, IPEndPoint from, double now, Action<byte[], int, IPEndPoint> sendRaw,
            out byte[] plain, out int plainLength)
        {
            plain = data;
            plainLength = length;
            if (Policy == CryptoPolicy.Off) return true;
            if (!PacketHeader.TryRead(data, length, out var header)) return false;

            if (header.Type == PacketType.KeyExchange)
            {
                OnKeyExchange(data, header, from, now, sendRaw);
                return false;
            }
            if (header.Type != PacketType.Encrypted)
            {
                // In the clear is fine only where allowed and only for an address without a key: once a client has a
                // session, a plain packet "from" it (a forged BYE) is not believed.
                bool keyed = _sessions.ContainsKey(from);
                if (Policy == CryptoPolicy.Optional && !keyed) return true;
                // A plain HELLO is told why; anything else is dropped. REJECT is smaller than HELLO.
                PlainDropped++;
                _plainSinceLog++;
                if (now >= _nextPlainLogMs)
                {
                    _log($"PLAIN dropped from {from} type={header.Type} (+{_plainSinceLog - 1} more): encryption required");
                    _plainSinceLog = 0;
                    _nextPlainLogMs = now + 5000;
                }
                if (header.Type == PacketType.Hello && !keyed)
                {
                    _writer.Begin(PacketType.Reject).U8((byte)RejectReason.Encryption);
                    sendRaw(_writer.Buffer, _writer.Finish(0), from);
                }
                return false;
            }

            if (!_sessions.TryGetValue(from, out var s))
            {
                // Sealed, but no key for this address (the server restarted, or someone guesses): nothing to open with.
                NoSession++;
                _noSessionSinceLog++;
                if (now >= _nextNoSessionLogMs)
                {
                    _log($"AUTH_FAIL from {from} seq={header.Seq}: no session (+{_noSessionSinceLog - 1} more)");
                    _noSessionSinceLog = 0;
                    _nextNoSessionLogMs = now + 5000;
                }
                return false;
            }

            int n = 0;
            var result = OpenResult.AuthFail;
            if (s.Confirmed != null) n = s.Confirmed.Channel.Open(data, length, _plain, out result);
            if (n == 0 && result != OpenResult.Replay)
            {
                // A key still waiting to be used: the newest first (a client that started over uses its latest).
                for (int i = s.Pending.Count - 1; i >= 0 && n == 0; i--)
                {
                    n = s.Pending[i].Channel.Open(data, length, _plain, out var r);
                    if (n == 0)
                    {
                        if (s.Confirmed == null && i == s.Pending.Count - 1) result = r;
                        continue;
                    }
                    // The client holds this one: it is the session now; the older keys are done with.
                    var chosen = s.Pending[i];
                    s.Confirmed?.Channel.Dispose();
                    s.Confirmed = chosen;
                    for (int j = 0; j <= i; j++)
                        if (s.Pending[j] != chosen) s.Pending[j].Channel.Dispose();
                    s.Pending.RemoveRange(0, i + 1);
                }
            }
            if (n == 0)
            {
                Fail(s, header.Seq, result, now);
                return false;
            }
            s.LastHeardMs = now;
            plain = _plain;
            plainLength = n;
            return true;
        }

        void Fail(Session s, ushort seq, OpenResult result, double now)
        {
            if (result == OpenResult.Replay) Replays++;
            else AuthFailures++;
            s.Fails++;
            s.FailsSinceLog++;
            s.LastFail = result;
            if (now < s.NextFailLogMs) return;
            string what = result == OpenResult.Replay ? "REPLAY" : "AUTH_FAIL";
            string more = s.FailsSinceLog > 1 ? $" (+{s.FailsSinceLog - 1} more in 5 s)" : "";
            _log($"{what} from {s.Address} seq={seq} key={Best(s)?.Channel.KeyId}: {result}{more}");
            s.FailsSinceLog = 0;
            s.NextFailLogMs = now + 5000;
        }

        void OnKeyExchange(byte[] data, PacketHeader header, IPEndPoint from, double now, Action<byte[], int, IPEndPoint> sendRaw)
        {
            if (header.PayloadSize != Handshake.PayloadSize) return;
            _sessions.TryGetValue(from, out var s);
            var known = s == null ? null : Find(s, data);
            if (known != null)
            {
                // Our answer was lost: the same one again, no new keys.
                SendReply(from, known, sendRaw);
                return;
            }
            if (s != null && now - s.LastRekeyMs < RekeyIntervalMs)
            {
                HandshakesRefused++;
                return;
            }
            _tokens = Math.Min(HandshakeBurst, _tokens + (now - _tokensAtMs) * HandshakesPerSecond / 1000.0);
            _tokensAtMs = now;
            if (_tokens < 1 || (s == null && _sessions.Count >= MaxSessions))
            {
                HandshakesRefused++;
                return;
            }
            _tokens -= 1;

            var reply = new byte[Handshake.PayloadSize];
            if (!ServerHandshake.Respond(_identity, data, NetProtocol.HeaderSize, header.PayloadSize, reply, out var channel))
            {
                HandshakesRefused++;
                return;
            }
            Handshakes++;
            if (s == null)
            {
                s = new Session { Address = from, CreatedMs = now, LastHeardMs = now };
                _sessions[from] = s;
            }
            if (s.Pending.Count >= 3)
            {
                s.Pending[0].Channel.Dispose();
                s.Pending.RemoveAt(0);
            }
            var keyed = new Keyed { Channel = channel, ClientKey = new byte[32], Reply = reply };
            Buffer.BlockCopy(data, NetProtocol.HeaderSize, keyed.ClientKey, 0, 32);
            s.Pending.Add(keyed);
            s.LastRekeyMs = now;
            if (s.Confirmed == null) s.LastHeardMs = now; // an established player stays alive only by its own packets
            SendReply(from, keyed, sendRaw);
            _log($"[{from}] session established: X25519 + HKDF-SHA256 -> AES-256-GCM, key={channel.KeyId}, sessions={_sessions.Count}");
        }

        static Keyed Find(Session s, byte[] data)
        {
            if (s.Confirmed != null && Handshake.SameBytes(s.Confirmed.ClientKey, 0, data, NetProtocol.HeaderSize, 32)) return s.Confirmed;
            foreach (var k in s.Pending)
                if (Handshake.SameBytes(k.ClientKey, 0, data, NetProtocol.HeaderSize, 32)) return k;
            return null;
        }

        void SendReply(IPEndPoint to, Keyed k, Action<byte[], int, IPEndPoint> sendRaw)
        {
            var w = _writer.Begin(PacketType.KeyExchange);
            w.Bytes(k.Reply, 0, k.Reply.Length);
            sendRaw(w.Buffer, w.Finish(0), to);
        }

        /// <summary>
        /// The datagram to put on the wire for <paramref name="to"/>: sealed if it has a session; as it is if the policy
        /// allows the clear; null if it may not be sent at all.
        /// </summary>
        public byte[] Outgoing(byte[] data, int length, IPEndPoint to, out int wireLength)
        {
            wireLength = length;
            if (Policy == CryptoPolicy.Off) return data;
            if (_sessions.TryGetValue(to, out var s))
            {
                var k = Best(s);
                wireLength = k == null ? 0 : k.Channel.Seal(data, length, _wire);
                return wireLength > 0 ? _wire : null;
            }
            if (Policy == CryptoPolicy.Required) return null;
            return data;
        }

        /// <summary>The player left or timed out: its key goes too.</summary>
        public void Forget(IPEndPoint address)
        {
            if (!_sessions.TryGetValue(address, out var s)) return;
            Close(s);
            _sessions.Remove(address);
        }

        /// <summary>Drops sessions nobody has used for a while (key exchanges that never led to a player).</summary>
        public void Sweep(double now)
        {
            _stale.Clear();
            foreach (var kv in _sessions)
                if (now - kv.Value.LastHeardMs > IdleMs) _stale.Add(kv.Key);
            foreach (var a in _stale) Forget(a);
        }

        static void Close(Session s)
        {
            s.Confirmed?.Channel.Dispose();
            foreach (var k in s.Pending) k.Channel.Dispose();
            s.Pending.Clear();
        }
    }
}
