using System;
using System.Security.Cryptography;
using System.Text;
using ChumCatch.Net;
using NUnit.Framework;

namespace ChumCatch.Realtime.Tests
{
    /// <summary>
    /// The encryption of practice 6, piece by piece: each primitive against its standard's test vectors and against
    /// .NET's own implementations; then the sealed packet and the handshake, including what an attacker could try.
    /// </summary>
    public sealed class CryptoTests
    {
        static byte[] H(string hex) => Convert.FromHexString(hex);
        static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

        [Test]
        public void X25519_matches_RFC_7748()
        {
            // §5.2, the first single-step vector.
            var q = new byte[32];
            X25519.ScalarMult(q, H("a546e36bf0527c9d3b16154b82465edd62144c0ac1fc5a18506a2244ba449ac4"),
                H("e6db6867583030db3594c1a424b15f7c726624ec26b3353b10a903a6d0ab1c4c"));
            Assert.That(Hex(q), Is.EqualTo("c3da55379de9c6908e94ea4df28d084f32eccf03491c71f754b4075577a28552"));

            // §6.1, Alice and Bob.
            var alice = H("77076d0a7318a57d3c16c17251b26645df4c2f87ebc0992ab177fba51db92c2a");
            var bob = H("5dab087e624a8a4b79e17f8b83800ee66f3bb1292618b6fd1c2f8b27ff88e0eb");
            Assert.That(Hex(X25519.PublicKey(alice)), Is.EqualTo("8520f0098930a754748b7ddcb43ef75a0dbf3a0d26381af4eba4a98eaa9b4e6a"));
            Assert.That(Hex(X25519.PublicKey(bob)), Is.EqualTo("de9edb7d7b7dc1b4d35b61c2ece435373f8343c85b78674dadfc7e146f882b4f"));
            var s1 = new byte[32];
            var s2 = new byte[32];
            Assert.That(X25519.SharedSecret(alice, X25519.PublicKey(bob), s1), Is.True);
            Assert.That(X25519.SharedSecret(bob, X25519.PublicKey(alice), s2), Is.True);
            Assert.That(Hex(s1), Is.EqualTo("4a5d9d5ba4ce2de1728e3bf480350f25e07e21c947d19e3376f09b3c1e161742"));
            Assert.That(Hex(s2), Is.EqualTo(Hex(s1)));
        }

        [Test]
        public void X25519_refuses_a_small_order_point()
        {
            X25519.GenerateKeyPair(out var priv, out _);
            Assert.That(X25519.SharedSecret(priv, new byte[32], new byte[32]), Is.False, "u = 0");
            var one = new byte[32];
            one[0] = 1;
            Assert.That(X25519.SharedSecret(priv, one, new byte[32]), Is.False, "u = 1");
        }

        [Test]
        public void Hkdf_matches_RFC_5869_and_dotnet()
        {
            var okm = Hkdf.DeriveKey(H("0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b"), H("f0f1f2f3f4f5f6f7f8f9"), 42,
                H("000102030405060708090a0b0c"));
            Assert.That(Hex(okm), Is.EqualTo("3cb25f25faacd57a90434f64d0362f2a2d2d0a90cf1a5a4c5db02d56ecc4c5bf34007208d5b887185865"));
            var noSalt = Hkdf.DeriveKey(H("0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b"), Array.Empty<byte>(), 42);
            Assert.That(Hex(noSalt), Is.EqualTo("8da4e775a563c18f715f802a063c5a31b8a11f5c5ee1879ec3454e5f3c738d2d9d201395faa4b61a96c8"));

            var rng = new Random(5);
            for (int i = 0; i < 20; i++)
            {
                var ikm = new byte[32];
                rng.NextBytes(ikm);
                var mine = Hkdf.DeriveKey(ikm, Handshake.SessionInfo, 32);
                var theirs = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 32, null, Handshake.SessionInfo);
                Assert.That(Hex(mine), Is.EqualTo(Hex(theirs)));
            }
        }

        [Test]
        public void AesGcm_matches_NIST_vectors()
        {
            // SP 800-38D test cases 13 and 14: zero key, zero nonce.
            using var gcm = new AesGcm256(new byte[32]);
            var nonce = new byte[12];
            var tag = new byte[16];
            gcm.Encrypt(nonce, 0, Array.Empty<byte>(), 0, 0, Array.Empty<byte>(), 0, tag, 0, Array.Empty<byte>(), 0, 0);
            Assert.That(Hex(tag), Is.EqualTo("530f8afbc74536b9a963b4f1c4cb738b"));
            var ct = new byte[16];
            gcm.Encrypt(nonce, 0, new byte[16], 0, 16, ct, 0, tag, 0, Array.Empty<byte>(), 0, 0);
            Assert.That(Hex(ct), Is.EqualTo("cea7403d4d606b6e074ec5d3baf39d18"));
            Assert.That(Hex(tag), Is.EqualTo("d0d1c8a799996bf0265b98b5d48ab919"));
        }

        [Test]
        public void AesGcm_agrees_with_dotnet_both_ways()
        {
            var rng = new Random(7);
            foreach (int length in new[] { 0, 1, 15, 16, 17, 31, 64, 100, 333, 1171 })
            foreach (int aadLength in new[] { 0, 5, 16, 21 })
            {
                var key = new byte[32];
                var nonce = new byte[12];
                var plain = new byte[length];
                var aad = new byte[aadLength];
                rng.NextBytes(key);
                rng.NextBytes(nonce);
                rng.NextBytes(plain);
                rng.NextBytes(aad);

                using var mine = new AesGcm256(key);
                using var theirs = new AesGcm(key, 16);
                var c1 = new byte[length];
                var t1 = new byte[16];
                var c2 = new byte[length];
                var t2 = new byte[16];
                mine.Encrypt(nonce, 0, plain, 0, length, c1, 0, t1, 0, aad, 0, aadLength);
                theirs.Encrypt(nonce, plain, c2, t2, aad);
                Assert.That(Hex(c1), Is.EqualTo(Hex(c2)), $"ciphertext, {length} bytes, aad {aadLength}");
                Assert.That(Hex(t1), Is.EqualTo(Hex(t2)), $"tag, {length} bytes, aad {aadLength}");

                var back = new byte[length];
                Assert.That(mine.Decrypt(nonce, 0, c2, 0, length, t2, 0, back, 0, aad, 0, aadLength), Is.True);
                Assert.That(back, Is.EqualTo(plain));
                if (length > 0)
                {
                    c2[rng.Next(length)] ^= 1;
                    Assert.That(mine.Decrypt(nonce, 0, c2, 0, length, t2, 0, back, 0, aad, 0, aadLength), Is.False);
                }
            }
        }

        static (SecureChannel client, SecureChannel server) Pair(ServerIdentity identity = null, byte[] pin = null)
        {
            identity ??= ServerIdentity.Generate();
            var hs = new ClientHandshake();
            var w = new PacketWriter().Begin(PacketType.KeyExchange);
            hs.WriteRequest(w);
            int length = w.Finish(0);
            var reply = new byte[Handshake.PayloadSize];
            Assert.That(ServerHandshake.Respond(identity, w.Buffer, NetProtocol.HeaderSize, length - NetProtocol.HeaderSize, reply, out var server), Is.True);
            Assert.That(hs.Complete(reply, 0, reply.Length, pin, out var client), Is.EqualTo(HandshakeResult.Ok));
            return (client, server);
        }

        static int Plain(PacketWriter w, PacketType type, ushort seq, string text)
        {
            w.Begin(type);
            var b = Encoding.UTF8.GetBytes(text);
            w.Bytes(b, 0, b.Length);
            return w.Finish(seq);
        }

        [Test]
        public void Both_sides_get_the_same_key_and_a_sealed_packet_comes_back_as_it_was()
        {
            var (client, server) = Pair();
            Assert.That(client.KeyId, Is.EqualTo(server.KeyId));
            var w = new PacketWriter();
            int length = Plain(w, PacketType.Movement, 777, "MOVE 12.5 0.0 7.3");
            var sealedPacket = new byte[NetProtocol.MaxPacket];
            int n = client.Seal(w.Buffer, length, sealedPacket);
            Assert.That(n, Is.EqualTo(length + SecureChannel.Overhead));
            Assert.That(PacketHeader.TryRead(sealedPacket, n, out var h), Is.True);
            Assert.That(h.Type, Is.EqualTo(PacketType.Encrypted), "an eavesdropper sees only ENCRYPTED");
            Assert.That(h.Seq, Is.EqualTo(777), "the sequence number stays readable");
            Assert.That(Encoding.ASCII.GetString(sealedPacket, 0, n), Does.Not.Contain("MOVE"));

            var opened = new byte[NetProtocol.MaxPacket];
            int m = server.Open(sealedPacket, n, opened, out var result);
            Assert.That(result, Is.EqualTo(OpenResult.Ok));
            Assert.That(opened.AsSpan(0, m).ToArray(), Is.EqualTo(w.Buffer.AsSpan(0, length).ToArray()));

            // And the other way, with the server's own counters.
            length = Plain(w, PacketType.State, 5, "state");
            n = server.Seal(w.Buffer, length, sealedPacket);
            Assert.That(sealedPacket[SecureChannel.NonceOffset + 11] & 0x80, Is.Not.Zero, "the server's counters have the top bit");
            m = client.Open(sealedPacket, n, opened, out result);
            Assert.That(result, Is.EqualTo(OpenResult.Ok));
            Assert.That(m, Is.EqualTo(length));
        }

        [Test]
        public void Any_changed_byte_is_refused_and_moves_nothing()
        {
            var (client, server) = Pair();
            var w = new PacketWriter();
            int length = Plain(w, PacketType.Movement, 9, "payload of some length");
            var sealedPacket = new byte[NetProtocol.MaxPacket];
            int n = client.Seal(w.Buffer, length, sealedPacket);
            var opened = new byte[NetProtocol.MaxPacket];
            for (int i = 0; i < n; i++)
            {
                var copy = (byte[])sealedPacket.Clone();
                copy[i] ^= 0x01;
                Assert.That(server.Open(copy, n, opened, out var r), Is.Zero, $"byte {i}");
                Assert.That(r, Is.Not.EqualTo(OpenResult.Ok), $"byte {i}");
            }
            // None of that moved the replay window: the real packet still opens.
            Assert.That(server.Open(sealedPacket, n, opened, out var ok), Is.EqualTo(length));
            Assert.That(ok, Is.EqualTo(OpenResult.Ok));
        }

        [Test]
        public void A_replayed_packet_is_dropped_but_reordered_ones_pass()
        {
            var (client, server) = Pair();
            var w = new PacketWriter();
            var packets = new byte[300][];
            for (int i = 0; i < packets.Length; i++)
            {
                int length = Plain(w, PacketType.Movement, (ushort)i, "p" + i);
                var s = new byte[NetProtocol.MaxPacket];
                int n = client.Seal(w.Buffer, length, s);
                packets[i] = s.AsSpan(0, n).ToArray();
            }
            var opened = new byte[NetProtocol.MaxPacket];
            OpenResult r;
            // Out of order within the window: all accepted.
            foreach (int i in new[] { 5, 3, 4, 0, 1, 2, 10, 7 }) Assert.That(server.Open(packets[i], packets[i].Length, opened, out r), Is.Not.Zero, $"packet {i}");
            // The same again: replays.
            server.Open(packets[3], packets[3].Length, opened, out r);
            Assert.That(r, Is.EqualTo(OpenResult.Replay));
            // Far ahead, then one older than the window.
            Assert.That(server.Open(packets[290], packets[290].Length, opened, out r), Is.Not.Zero);
            server.Open(packets[8], packets[8].Length, opened, out r);
            Assert.That(r, Is.EqualTo(OpenResult.Replay), "older than the window");
            Assert.That(server.Open(packets[100], packets[100].Length, opened, out r), Is.Not.Zero, "within the window");
            Assert.That(server.Replays, Is.EqualTo(2));
        }

        [Test]
        public void A_packet_sent_back_to_its_sender_is_refused()
        {
            var (client, _) = Pair();
            var w = new PacketWriter();
            int length = Plain(w, PacketType.Movement, 1, "mine");
            var s = new byte[NetProtocol.MaxPacket];
            int n = client.Seal(w.Buffer, length, s);
            client.Open(s, n, new byte[NetProtocol.MaxPacket], out var r);
            Assert.That(r, Is.EqualTo(OpenResult.Reflected));
        }

        [Test]
        public void Another_session_cannot_read_the_packets()
        {
            var (client, _) = Pair();
            var (_, otherServer) = Pair();
            var w = new PacketWriter();
            int length = Plain(w, PacketType.Movement, 1, "secret");
            var s = new byte[NetProtocol.MaxPacket];
            int n = client.Seal(w.Buffer, length, s);
            otherServer.Open(s, n, new byte[NetProtocol.MaxPacket], out var r);
            Assert.That(r, Is.EqualTo(OpenResult.AuthFail));
        }

        [Test]
        public void A_man_in_the_middle_is_caught_by_the_pin()
        {
            var real = ServerIdentity.Generate();
            var mallory = ServerIdentity.Generate();
            var hs = new ClientHandshake();
            var w = new PacketWriter().Begin(PacketType.KeyExchange);
            hs.WriteRequest(w);
            int length = w.Finish(0);
            var reply = new byte[Handshake.PayloadSize];

            // Mallory answers with his own keys: the pin does not match.
            ServerHandshake.Respond(mallory, w.Buffer, NetProtocol.HeaderSize, length - NetProtocol.HeaderSize, reply, out _);
            Assert.That(hs.Complete(reply, 0, reply.Length, real.PublicKey, out _), Is.EqualTo(HandshakeResult.UnknownServer));

            // Mallory claims the real server's long-term key, but cannot make the proof for it.
            Buffer.BlockCopy(real.PublicKey, 0, reply, 32, 32);
            Assert.That(hs.Complete(reply, 0, reply.Length, real.PublicKey, out _), Is.EqualTo(HandshakeResult.BadProof));

            // He relays the real server's reply but swaps its ephemeral key for his own: the proof covers it.
            ServerHandshake.Respond(real, w.Buffer, NetProtocol.HeaderSize, length - NetProtocol.HeaderSize, reply, out _);
            X25519.GenerateKeyPair(out _, out var his);
            Buffer.BlockCopy(his, 0, reply, 0, 32);
            Assert.That(hs.Complete(reply, 0, reply.Length, real.PublicKey, out _), Is.EqualTo(HandshakeResult.BadProof));

            // Without a pin the client cannot tell: plain Diffie–Hellman, encrypted but not authenticated.
            ServerHandshake.Respond(mallory, w.Buffer, NetProtocol.HeaderSize, length - NetProtocol.HeaderSize, reply, out _);
            Assert.That(hs.Complete(reply, 0, reply.Length, null, out _), Is.EqualTo(HandshakeResult.Ok));
        }

        [Test]
        public void Sealed_packets_still_fit_the_mtu()
        {
            var (client, _) = Pair();
            var w = new PacketWriter().Begin(PacketType.World);
            while (w.Remaining > 0) w.U8(0xAA);
            int length = w.Finish(1);
            Assert.That(length, Is.EqualTo(NetProtocol.MaxPlainPacket));
            int n = client.Seal(w.Buffer, length, new byte[NetProtocol.MaxPacket]);
            Assert.That(n, Is.EqualTo(NetProtocol.MaxPacket));
        }

        [Test]
        public void Key_agreement_is_fast_enough_for_a_server()
        {
            var identity = ServerIdentity.Generate();
            Pair(identity);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            for (int i = 0; i < 20; i++) Pair(identity);
            double ms = sw.Elapsed.TotalMilliseconds / 20;
            TestContext.WriteLine($"one handshake (client + server, 5 scalar multiplications): {ms:0.00} ms");
            Assert.That(ms, Is.LessThan(50));

            var (client, _) = Pair(identity);
            var w = new PacketWriter().Begin(PacketType.World);
            while (w.Remaining > 0) w.U8(0x55);
            int length = w.Finish(1);
            var s = new byte[NetProtocol.MaxPacket];
            sw.Restart();
            for (int i = 0; i < 2000; i++) client.Seal(w.Buffer, length, s);
            double us = sw.Elapsed.TotalMilliseconds * 1000 / 2000;
            TestContext.WriteLine($"sealing a full {length}-byte packet: {us:0.0} µs ({length / us:0.0} MB/s)");
        }
    }
}
