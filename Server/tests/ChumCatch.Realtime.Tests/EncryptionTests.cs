using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;
using ChumCatch.Net;
using ChumCatch.Realtime.Security;
using NUnit.Framework;

namespace ChumCatch.Realtime.Tests
{
    /// <summary>
    /// The encrypted channel end to end (practice 6): the real client and server over an in-memory network, with a
    /// tap on the wire that records every datagram (what Wireshark would show) and can change or replay them.
    /// </summary>
    public sealed class EncryptionTests
    {
        /// <summary>Sits between a client and the network: records what passes, may rewrite it.</summary>
        sealed class Tap : IDatagramTransport
        {
            readonly IDatagramTransport _inner;
            public readonly List<byte[]> Out = new List<byte[]>();
            public readonly List<byte[]> In = new List<byte[]>();
            public Func<byte[], byte[]> Rewrite;

            public Tap(IDatagramTransport inner) => _inner = inner;

            public void Send(byte[] data, int length, IPEndPoint to)
            {
                var copy = data.AsSpan(0, length).ToArray();
                Out.Add(copy);
                var wire = Rewrite?.Invoke(copy) ?? copy;
                if (wire.Length > 0) _inner.Send(wire, wire.Length, to);
            }

            public bool TryReceive(out byte[] data, out int length, out IPEndPoint from)
            {
                if (!_inner.TryReceive(out data, out length, out from)) return false;
                In.Add(data.AsSpan(0, length).ToArray());
                return true;
            }

            public void Dispose() => _inner.Dispose();
        }

        double _now;
        LoopbackNetwork _net;
        LoopbackNetwork.Endpoint _serverEnd;
        RealtimeServer _server;
        ServerIdentity _identity;
        readonly List<string> _log = new List<string>();

        void StartServer(CryptoPolicy policy)
        {
            _now = 1000;
            _net = new LoopbackNetwork();
            _serverEnd = _net.Open(NetProtocol.DefaultPort);
            _log.Clear();
            _identity = ServerIdentity.Generate();
            _server = new RealtimeServer(_serverEnd, () => _now,
                new ServerOptions { OriginLat = 55.752, OriginLng = 37.6135, Crypto = policy, Identity = _identity }, _log.Add);
        }

        (NetClient client, Tap tap, LoopbackNetwork.Endpoint end) Join(string name, bool encryption = true, byte[] pin = null,
            NetEmulationSettings emulation = null)
        {
            var end = _net.Open();
            var tap = new Tap(end);
            IDatagramTransport t = tap;
            if (emulation != null) t = new NetEmulator(tap, () => _now, emulation, name.GetHashCode());
            var client = new NetClient(t, () => _now);
            client.Options.Encryption = encryption;
            client.Options.ServerKey = pin;
            client.Connect(_serverEnd.Address, name, 55.752, 37.6135, SpawnMode.Here);
            return (client, tap, end);
        }

        void Run(double seconds, params NetClient[] clients)
        {
            double end = _now + seconds * 1000;
            while (_now < end)
            {
                _now += 1000.0 / 60;
                foreach (var c in clients) c.Update(new ControlInput { MoveZ = 1 });
                _server.Update();
            }
        }

        [Test]
        public void The_wire_shows_nothing_but_key_exchange_and_encrypted_packets()
        {
            StartServer(CryptoPolicy.Required);
            var (c, tap, _) = Join("Plaintext-Name-Marker");
            Run(3, c);
            Assert.That(c.Status, Is.EqualTo(NetClientStatus.Connected));
            Assert.That(c.Security.State, Is.EqualTo(SecureState.Secure));
            Assert.That(_log.Any(l => l.Contains("session established") && l.Contains("key=" + c.Security.KeyId)), Is.True,
                "both sides derived the same key");

            var all = tap.Out.Concat(tap.In).ToList();
            Assert.That(all.Count, Is.GreaterThan(100));
            var types = all.Select(d => (PacketType)d[0]).Distinct().ToList();
            Assert.That(types, Is.EquivalentTo(new[] { PacketType.KeyExchange, PacketType.Encrypted }));
            // The player's name goes in HELLO and in every ROSTER: never readable on the wire.
            var marker = Encoding.UTF8.GetBytes("Plaintext-Name-Marker");
            Assert.That(all.Any(d => d.AsSpan().IndexOf(marker) >= 0), Is.False);
            Assert.That(_log.Any(l => l.Contains("joined") && l.Contains("sealed key=" + c.Security.KeyId)), Is.True);
        }

        [Test]
        public void In_the_clear_the_same_name_is_plainly_visible()
        {
            StartServer(CryptoPolicy.Optional);
            var (c, tap, _) = Join("Plaintext-Name-Marker", encryption: false);
            Run(2, c);
            Assert.That(c.Status, Is.EqualTo(NetClientStatus.Connected));
            Assert.That(c.Security.State, Is.EqualTo(SecureState.Off));
            var marker = Encoding.UTF8.GetBytes("Plaintext-Name-Marker");
            Assert.That(tap.Out.Any(d => d.AsSpan().IndexOf(marker) >= 0), Is.True, "HELLO carries the name in the clear");
        }

        [Test]
        public void A_server_that_requires_encryption_turns_a_plain_client_away()
        {
            StartServer(CryptoPolicy.Required);
            var (plain, _, _) = Join("Plain", encryption: false);
            var (sealedClient, _, _) = Join("Sealed");
            Run(2, plain, sealedClient);
            Assert.That(plain.Status, Is.EqualTo(NetClientStatus.Rejected));
            Assert.That(sealedClient.Status, Is.EqualTo(NetClientStatus.Connected));
            Assert.That(_server.PlayerCount, Is.EqualTo(1));
            Assert.That(_log.Any(l => l.StartsWith("PLAIN dropped")), Is.True);
        }

        [Test]
        public void A_changed_byte_is_dropped_and_logged_as_AUTH_FAIL_with_the_address()
        {
            StartServer(CryptoPolicy.Required);
            var (c, tap, end) = Join("Victim");
            Run(2, c);
            int n = 0;
            // From now on every fifth packet the client sends has one byte flipped, as the proxy of the course does.
            tap.Rewrite = d =>
            {
                if (d[0] != (byte)PacketType.Encrypted || ++n % 5 != 0) return d;
                d[d.Length / 2] ^= 0x01;
                return d;
            };
            var before = _server.Security.AuthFailures;
            Run(3, c);
            Assert.That(_server.Security.AuthFailures - before, Is.GreaterThan(10)); // about 30 packets a second, every fifth
            Assert.That(c.Status, Is.EqualTo(NetClientStatus.Connected), "the game goes on: the good packets still come");
            var line = _log.First(l => l.StartsWith("AUTH_FAIL"));
            Assert.That(line, Does.Contain(end.Address.ToString()));
            Assert.That(line, Does.Contain("AuthFail"));
            // The log is rate-limited: not one line per bad packet.
            Assert.That(_log.Count(l => l.StartsWith("AUTH_FAIL")), Is.LessThan(5));
        }

        [Test]
        public void A_replayed_packet_is_refused()
        {
            StartServer(CryptoPolicy.Required);
            var (c, tap, end) = Join("Victim");
            Run(2, c);
            var recorded = tap.Out.Last(d => d[0] == (byte)PacketType.Encrypted);
            Run(1, c);
            var replays = _server.Security.Replays;
            for (int i = 0; i < 3; i++) end.Send(recorded, recorded.Length, _serverEnd.Address);
            Run(0.1, c);
            Assert.That(_server.Security.Replays - replays, Is.EqualTo(3));
            Assert.That(_log.Any(l => l.StartsWith("REPLAY from " + end.Address)), Is.True);
        }

        [Test]
        public void Forged_plain_packets_from_a_player_s_address_are_ignored()
        {
            StartServer(CryptoPolicy.Optional);
            var (c, _, end) = Join("Victim");
            Run(2, c);
            // Someone sends BYE in the clear "from" the player.
            var w = new PacketWriter().Begin(PacketType.Bye);
            end.Send(w.Buffer, w.Finish(999), _serverEnd.Address);
            Run(1, c);
            Assert.That(_server.PlayerCount, Is.EqualTo(1));
            Assert.That(c.Status, Is.EqualTo(NetClientStatus.Connected));
        }

        [Test]
        public void A_forged_key_exchange_does_not_cut_the_player_off()
        {
            StartServer(CryptoPolicy.Required);
            var (c, _, end) = Join("Victim");
            Run(2, c);
            _now += 2000; // past the re-key limit
            var hs = new ClientHandshake();
            var w = new PacketWriter().Begin(PacketType.KeyExchange);
            hs.WriteRequest(w);
            end.Send(w.Buffer, w.Finish(0), _serverEnd.Address); // spoofed: the answer goes to the real client, which ignores it
            Run(3, c);
            Assert.That(c.Status, Is.EqualTo(NetClientStatus.Connected));
            Assert.That(_server.PlayerCount, Is.EqualTo(1));
            Assert.That(c.Security.AuthFailures, Is.Zero, "the server still answers with the key the client holds");
        }

        [Test]
        public void The_pinned_server_is_verified_and_an_impostor_is_not()
        {
            StartServer(CryptoPolicy.Required);
            var (good, _, _) = Join("Good", pin: _identity.PublicKey);
            var (fooled, _, _) = Join("Fooled", pin: ServerIdentity.Generate().PublicKey);
            Run(2, good, fooled);
            Assert.That(fooled.Status, Is.EqualTo(NetClientStatus.Connecting), "one bad answer may be forged: it keeps asking");
            Run(2, good, fooled);
            Assert.That(good.Status, Is.EqualTo(NetClientStatus.Connected));
            Assert.That(good.Security.ServerVerified, Is.True);
            Assert.That(good.Security.ServerFingerprint, Is.EqualTo(_identity.Fingerprint));
            Assert.That(fooled.Status, Is.EqualTo(NetClientStatus.Rejected));
            Assert.That(fooled.Security.Error, Is.EqualTo(HandshakeResult.UnknownServer));
            Assert.That(fooled.Security.BadReplies, Is.GreaterThan(1));
        }

        [Test]
        public void A_forged_answer_to_the_key_exchange_does_not_stop_the_connect()
        {
            StartServer(CryptoPolicy.Required);
            var (c, _, end) = Join("Target", pin: _identity.PublicKey);
            // Someone off the path answers first, "from" the server's address, with keys of his own.
            var mallory = ServerIdentity.Generate();
            var w = new PacketWriter().Begin(PacketType.KeyExchange);
            var reply = new byte[Handshake.PayloadSize];
            var request = new byte[Handshake.PayloadSize];
            ServerHandshake.Respond(mallory, request, 0, request.Length, reply, out _);
            w.Bytes(reply, 0, reply.Length);
            int length = w.Finish(0);
            _serverEnd.Send(w.Buffer, length, end.Address); // arrives before the real answer
            Run(2, c);
            Assert.That(c.Status, Is.EqualTo(NetClientStatus.Connected));
            Assert.That(c.Security.BadReplies, Is.EqualTo(1));
            Assert.That(c.Security.ServerVerified, Is.True);
        }

        [Test]
        public void A_damaged_key_exchange_is_recovered_by_the_next_one()
        {
            StartServer(CryptoPolicy.Required);
            var (c, tap, _) = Join("Unlucky");
            int kx = 0;
            // The first request loses a byte of the client's public key on the way: the server answers for a key
            // the client does not have.
            tap.Rewrite = d =>
            {
                if (d[0] == (byte)PacketType.KeyExchange && kx++ == 0) d[NetProtocol.HeaderSize + 7] ^= 0x10;
                return d;
            };
            Run(4, c);
            Assert.That(c.Status, Is.EqualTo(NetClientStatus.Connected));
            Assert.That(c.Security.BadReplies, Is.GreaterThanOrEqualTo(1));
            Assert.That(c.Security.AuthFailures, Is.Zero);
            Assert.That(_server.PlayerCount, Is.EqualTo(1));
        }

        [Test]
        public void A_damaged_repeat_of_the_key_exchange_does_not_spoil_the_session()
        {
            StartServer(CryptoPolicy.Required);
            var (c, tap, end) = Join("Victim");
            Run(0.05, c);
            // A copy of the client's request with a changed key arrives late (after the re-key interval), before
            // the client's HELLO got through: the server must keep the key the client really has.
            var request = tap.Out.First(d => d[0] == (byte)PacketType.KeyExchange);
            var bad = (byte[])request.Clone();
            bad[NetProtocol.HeaderSize + 3] ^= 0x40;
            _now += 1100;
            end.Send(bad, bad.Length, _serverEnd.Address);
            Run(3, c);
            Assert.That(c.Status, Is.EqualTo(NetClientStatus.Connected));
            Assert.That(c.Security.AuthFailures, Is.Zero);
        }

        [Test]
        public void The_handshake_survives_loss_and_the_session_survives_reordering()
        {
            StartServer(CryptoPolicy.Required);
            var emulation = new NetEmulationSettings();
            emulation.Set(60, 60, 40, 30, 30); // 30 % loss each way, 20–100 ms with overtaking
            var (c, _, _) = Join("Lossy", emulation: emulation);
            Run(8, c);
            Assert.That(c.Status, Is.EqualTo(NetClientStatus.Connected));
            Assert.That(c.Security.State, Is.EqualTo(SecureState.Secure));
            Assert.That(c.Security.AuthFailures + c.Security.Replays, Is.Zero, "reordered packets are not replays");
            Assert.That(_server.Security.AuthFailures + _server.Security.Replays, Is.Zero);
        }

        [Test]
        public void The_emulator_s_corruption_goes_unnoticed_in_the_clear_and_is_caught_sealed()
        {
            StartServer(CryptoPolicy.Optional);
            var emulation = new NetEmulationSettings { PktCorrupt = 20 };
            var (sealedClient, _, _) = Join("Sealed", emulation: emulation);
            Run(3, sealedClient);
            Assert.That(sealedClient.Status, Is.EqualTo(NetClientStatus.Connected));
            Assert.That(_server.Security.AuthFailures, Is.GreaterThan(10));

            var plainEmulation = new NetEmulationSettings { PktCorrupt = 20 };
            var (plain, _, _) = Join("Plain", encryption: false, emulation: plainEmulation);
            var before = _server.Security.AuthFailures;
            Run(3, sealedClient, plain);
            Assert.That(plain.Status, Is.EqualTo(NetClientStatus.Connected));
            Assert.That(_server.Security.AuthFailures - before, Is.GreaterThan(0), "only the sealed client's damage is seen");
        }
    }
}
