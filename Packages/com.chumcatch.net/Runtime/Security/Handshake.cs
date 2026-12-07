using System;
using System.Security.Cryptography;
using System.Text;

namespace ChumCatch.Net
{
    public enum HandshakeResult : byte
    {
        Ok,
        /// <summary>Wrong length, or a public key that is a small-order point.</summary>
        Malformed,
        /// <summary>The server's proof does not match: the reply was changed on the way or forged.</summary>
        BadProof,
        /// <summary>The server's long-term key is not the one this client knows: someone else answered.</summary>
        UnknownServer,
    }

    /// <summary>
    /// The server's long-term X25519 key pair. Its public half is built into the client (pinned), so the client can
    /// tell the real server from a man in the middle. Kept in a file on the server; the private half never leaves it.
    /// </summary>
    public sealed class ServerIdentity
    {
        public byte[] PrivateKey { get; }
        public byte[] PublicKey { get; }

        ServerIdentity(byte[] privateKey)
        {
            PrivateKey = privateKey;
            PublicKey = X25519.PublicKey(privateKey);
        }

        public static ServerIdentity Generate()
        {
            X25519.GenerateKeyPair(out var priv, out _);
            return new ServerIdentity(priv);
        }

        public static ServerIdentity FromPrivateKey(byte[] privateKey)
        {
            if (privateKey == null || privateKey.Length != X25519.KeySize) throw new ArgumentException("32 bytes expected");
            return new ServerIdentity((byte[])privateKey.Clone());
        }

        public string PublicHex => SecureChannel.Hex(PublicKey, 0, PublicKey.Length);
        public string Fingerprint => Handshake.Fingerprint(PublicKey);
    }

    /// <summary>
    /// Key agreement before HELLO. Both messages are KEY_EXCHANGE packets, in the clear.
    /// <code>
    /// client → server  KEY_EXCHANGE [e_c: 32][zeros: 64]
    /// server → client  KEY_EXCHANGE [e_s: 32][S: 32][proof: 32]
    ///
    /// session key = HKDF-SHA256(ikm = X25519(e, e'), salt = none, info = "game-udp-v1", 32 bytes)
    /// proof       = HMAC-SHA256(HKDF(X25519(s, e_c), info = "game-udp-v1 server-auth"), "game-udp-v1" ‖ e_c ‖ e_s ‖ S)
    /// </code>
    /// e_c and e_s are fresh ephemeral keys for every session (forward secrecy: a key stolen later decrypts nothing
    /// recorded). S is the server's long-term key: only the holder of its private half can compute the proof for this
    /// client's e_c, so a man in the middle who swaps e_s for his own cannot answer with a valid proof, and one who
    /// swaps S as well fails the client's pin. Without a pin the client still gets encryption, but not the knowledge of
    /// who is on the other end (plain Diffie–Hellman). The request is padded to the reply's 96 bytes so a spoofed
    /// request never makes the server send more than it got (no amplification).
    /// </summary>
    public static class Handshake
    {
        public const int PayloadSize = 96;
        public static readonly byte[] SessionInfo = Encoding.ASCII.GetBytes("game-udp-v1");
        static readonly byte[] AuthInfo = Encoding.ASCII.GetBytes("game-udp-v1 server-auth");

        /// <summary>The session key from the ephemeral Diffie–Hellman secret, as the course's scheme has it.</summary>
        public static byte[] SessionKey(byte[] sharedSecret) => Hkdf.DeriveKey(sharedSecret, SessionInfo, AesGcm256.KeySize);

        internal static byte[] Proof(byte[] staticSecret, byte[] clientPublic, byte[] serverEphemeral, byte[] serverStatic)
        {
            var authKey = Hkdf.DeriveKey(staticSecret, AuthInfo, 32);
            var transcript = new byte[SessionInfo.Length + 96];
            Buffer.BlockCopy(SessionInfo, 0, transcript, 0, SessionInfo.Length);
            Buffer.BlockCopy(clientPublic, 0, transcript, SessionInfo.Length, 32);
            Buffer.BlockCopy(serverEphemeral, 0, transcript, SessionInfo.Length + 32, 32);
            Buffer.BlockCopy(serverStatic, 0, transcript, SessionInfo.Length + 64, 32);
            using (var h = new HMACSHA256(authKey)) return h.ComputeHash(transcript);
        }

        /// <summary>First 8 bytes of SHA-256 of a public key, in groups: what a person compares.</summary>
        public static string Fingerprint(byte[] publicKey)
        {
            using (var sha = SHA256.Create())
            {
                var d = sha.ComputeHash(publicKey);
                return $"{SecureChannel.Hex(d, 0, 2)}:{SecureChannel.Hex(d, 2, 2)}:{SecureChannel.Hex(d, 4, 2)}:{SecureChannel.Hex(d, 6, 2)}";
            }
        }

        public static byte[] ParseKey(string hex)
        {
            if (string.IsNullOrWhiteSpace(hex)) return null;
            hex = hex.Trim();
            if (hex.Length != 64) return null;
            var b = new byte[32];
            for (int i = 0; i < 32; i++)
            {
                int hi = Digit(hex[2 * i]), lo = Digit(hex[2 * i + 1]);
                if (hi < 0 || lo < 0) return null;
                b[i] = (byte)(hi << 4 | lo);
            }
            return b;
        }

        static int Digit(char c) =>
            c >= '0' && c <= '9' ? c - '0' : c >= 'a' && c <= 'f' ? c - 'a' + 10 : c >= 'A' && c <= 'F' ? c - 'A' + 10 : -1;

        /// <summary>Compares in constant time (no early exit that would tell how many bytes matched).</summary>
        public static bool SameBytes(byte[] a, int aOffset, byte[] b, int bOffset, int count)
        {
            int diff = 0;
            for (int i = 0; i < count; i++) diff |= a[aOffset + i] ^ b[bOffset + i];
            return diff == 0;
        }
    }

    /// <summary>The client's half: one ephemeral key for the whole connect (the request is resent unchanged on loss).</summary>
    public sealed class ClientHandshake
    {
        readonly byte[] _private;
        public byte[] PublicKey { get; }
        /// <summary>The server's long-term key from the reply (to show its fingerprint).</summary>
        public byte[] ServerKey { get; private set; }

        public ClientHandshake()
        {
            X25519.GenerateKeyPair(out _private, out var pub);
            PublicKey = pub;
        }

        public void WriteRequest(PacketWriter w)
        {
            w.Bytes(PublicKey, 0, 32);
            for (int i = 0; i < Handshake.PayloadSize - 32; i++) w.U8(0);
        }

        /// <summary>
        /// Checks the server's reply and makes the session. With <paramref name="pinnedServerKey"/> set, only that
        /// server is accepted.
        /// </summary>
        public HandshakeResult Complete(byte[] data, int offset, int length, byte[] pinnedServerKey, out SecureChannel channel)
        {
            channel = null;
            if (length != Handshake.PayloadSize) return HandshakeResult.Malformed;
            var ephemeral = new byte[32];
            var serverStatic = new byte[32];
            Buffer.BlockCopy(data, offset, ephemeral, 0, 32);
            Buffer.BlockCopy(data, offset + 32, serverStatic, 0, 32);
            ServerKey = serverStatic;
            if (pinnedServerKey != null && !Handshake.SameBytes(pinnedServerKey, 0, serverStatic, 0, 32))
                return HandshakeResult.UnknownServer;
            var staticSecret = new byte[32];
            var sessionSecret = new byte[32];
            if (!X25519.SharedSecret(_private, serverStatic, staticSecret) || !X25519.SharedSecret(_private, ephemeral, sessionSecret))
                return HandshakeResult.Malformed;
            var proof = Handshake.Proof(staticSecret, PublicKey, ephemeral, serverStatic);
            if (!Handshake.SameBytes(proof, 0, data, offset + 64, 32)) return HandshakeResult.BadProof;
            channel = new SecureChannel(Handshake.SessionKey(sessionSecret), server: false);
            Array.Clear(sessionSecret, 0, 32);
            Array.Clear(staticSecret, 0, 32);
            return HandshakeResult.Ok;
        }
    }

    /// <summary>The server's half: answers one request with a fresh ephemeral key and the proof.</summary>
    public static class ServerHandshake
    {
        /// <summary>Fills <paramref name="reply"/> (96 bytes) and makes the session; false for a bad request.</summary>
        public static bool Respond(ServerIdentity identity, byte[] data, int offset, int length, byte[] reply, out SecureChannel channel)
        {
            channel = null;
            if (length != Handshake.PayloadSize) return false;
            var clientPublic = new byte[32];
            Buffer.BlockCopy(data, offset, clientPublic, 0, 32);
            X25519.GenerateKeyPair(out var ephemeralPrivate, out var ephemeralPublic);
            var sessionSecret = new byte[32];
            var staticSecret = new byte[32];
            if (!X25519.SharedSecret(ephemeralPrivate, clientPublic, sessionSecret) ||
                !X25519.SharedSecret(identity.PrivateKey, clientPublic, staticSecret))
                return false;
            var proof = Handshake.Proof(staticSecret, clientPublic, ephemeralPublic, identity.PublicKey);
            Buffer.BlockCopy(ephemeralPublic, 0, reply, 0, 32);
            Buffer.BlockCopy(identity.PublicKey, 0, reply, 32, 32);
            Buffer.BlockCopy(proof, 0, reply, 64, 32);
            channel = new SecureChannel(Handshake.SessionKey(sessionSecret), server: true);
            Array.Clear(ephemeralPrivate, 0, 32);
            Array.Clear(sessionSecret, 0, 32);
            Array.Clear(staticSecret, 0, 32);
            return true;
        }
    }
}
