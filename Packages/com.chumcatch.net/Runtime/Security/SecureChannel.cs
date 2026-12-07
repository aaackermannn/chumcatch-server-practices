using System;
using System.Security.Cryptography;

namespace ChumCatch.Net
{
    public enum OpenResult : byte
    {
        Ok,
        /// <summary>Too short, not an ENCRYPTED packet, or a nonce of the wrong shape.</summary>
        Malformed,
        /// <summary>The tag does not match: the packet was changed on the way, or made without the key.</summary>
        AuthFail,
        /// <summary>This counter was accepted before (or is older than the window): a replayed or duplicated packet.</summary>
        Replay,
        /// <summary>A nonce of our own direction: our own packet sent back to us.</summary>
        Reflected,
    }

    /// <summary>
    /// One side of an encrypted session with one peer: AES-256-GCM under the key from <see cref="Handshake"/>, the
    /// sender's packet counter as the nonce, and a <see cref="ReplayWindow"/> for what comes in.
    ///
    /// <code>
    /// plain   = [type u8][seq u16][size u16][payload n]
    /// sealed  = [ENCRYPTED][seq u16][size = 12+1+n+16] [nonce 12] [type u8 | payload n — encrypted] [tag 16]
    ///           └──────────── header: open, authenticated (AAD) ───┘
    /// nonce   = 00 00 00 00 ‖ counter u64 (little-endian); the server's counters have the top bit set
    /// </code>
    /// The sequence number stays readable — acks and loss counting work before decryption — but the header is the
    /// additional data, so changing it breaks the tag. The real packet type moves inside the encryption: an
    /// eavesdropper sees only ENCRYPTED. A nonce must never repeat under one key (in GCM a repeat leaks the XOR of
    /// two plaintexts and lets one forge tags), so it is a counter that only grows, never a random number; client
    /// and server share the key, so the top bit keeps their counters apart.
    /// </summary>
    public sealed class SecureChannel : IDisposable
    {
        public const int NonceOffset = NetProtocol.HeaderSize;
        public const int CipherOffset = NonceOffset + AesGcm256.NonceSize;
        /// <summary>Bytes a sealed packet has over the plain one: nonce, the moved type byte, tag.</summary>
        public const int Overhead = AesGcm256.NonceSize + 1 + AesGcm256.TagSize;
        public const ulong ServerBit = 1UL << 63;

        readonly AesGcm256 _gcm;
        readonly bool _server;
        readonly ReplayWindow _window = new ReplayWindow();
        readonly byte[] _scratch = new byte[NetProtocol.MaxPacket];
        ulong _sent;

        /// <summary>A short fingerprint of the key (SHA-256, first 4 bytes) to compare in both logs; not the key.</summary>
        public string KeyId { get; }
        public bool IsServer => _server;
        public ulong SentCounter => _sent;
        public ulong HighestReceived => _window.Highest;
        public long Sealed { get; private set; }
        public long Opened { get; private set; }
        public long AuthFailures { get; private set; }
        public long Replays { get; private set; }
        public long Malformed { get; private set; }

        public SecureChannel(byte[] key, bool server)
        {
            _gcm = new AesGcm256(key);
            _server = server;
            using (var sha = SHA256.Create())
                KeyId = Hex(sha.ComputeHash(key), 0, 4);
        }

        /// <summary>Encrypts a plain datagram into <paramref name="output"/>; returns the sealed length (0 if not a packet).</summary>
        public int Seal(byte[] plain, int length, byte[] output)
        {
            if (!PacketHeader.TryRead(plain, length, out var h)) return 0;
            int n = h.PayloadSize;
            int sealedLength = NetProtocol.HeaderSize + Overhead + n;
            if (sealedLength > output.Length) return 0;
            new PacketHeader(PacketType.Encrypted, h.Seq, (ushort)(sealedLength - NetProtocol.HeaderSize)).Write(output, 0);

            ulong counter = ++_sent | (_server ? ServerBit : 0);
            for (int i = 0; i < 4; i++) output[NonceOffset + i] = 0;
            for (int i = 0; i < 8; i++) output[NonceOffset + 4 + i] = (byte)(counter >> (8 * i));

            _scratch[0] = (byte)h.Type;
            Buffer.BlockCopy(plain, NetProtocol.HeaderSize, _scratch, 1, n);
            _gcm.Encrypt(output, NonceOffset, _scratch, 0, n + 1, output, CipherOffset,
                output, CipherOffset + n + 1, output, 0, NetProtocol.HeaderSize);
            Sealed++;
            return sealedLength;
        }

        /// <summary>
        /// Checks and decrypts a sealed packet into <paramref name="output"/> as the plain datagram it was (same seq).
        /// Returns its length, or 0 with the reason in <paramref name="result"/>.
        /// </summary>
        public int Open(byte[] packet, int length, byte[] output, out OpenResult result)
        {
            result = OpenResult.Malformed;
            if (!PacketHeader.TryRead(packet, length, out var h) || h.Type != PacketType.Encrypted ||
                h.PayloadSize < Overhead)
            {
                Malformed++;
                return 0;
            }
            if ((packet[NonceOffset] | packet[NonceOffset + 1] | packet[NonceOffset + 2] | packet[NonceOffset + 3]) != 0)
            {
                Malformed++;
                return 0;
            }
            ulong counter = 0;
            for (int i = 7; i >= 0; i--) counter = (counter << 8) | packet[NonceOffset + 4 + i];
            bool fromServer = (counter & ServerBit) != 0;
            if (fromServer == _server)
            {
                result = OpenResult.Reflected;
                AuthFailures++;
                return 0;
            }
            counter &= ~ServerBit;
            if (counter == 0)
            {
                Malformed++;
                return 0;
            }
            if (!_window.IsFresh(counter))
            {
                result = OpenResult.Replay;
                Replays++;
                return 0;
            }
            int n = h.PayloadSize - Overhead; // payload without the type byte
            if (!_gcm.Decrypt(packet, NonceOffset, packet, CipherOffset, n + 1, packet, CipherOffset + n + 1,
                    _scratch, 0, packet, 0, NetProtocol.HeaderSize))
            {
                result = OpenResult.AuthFail;
                AuthFailures++;
                return 0;
            }
            _window.Mark(counter);
            new PacketHeader((PacketType)_scratch[0], h.Seq, (ushort)n).Write(output, 0);
            Buffer.BlockCopy(_scratch, 1, output, NetProtocol.HeaderSize, n);
            Opened++;
            result = OpenResult.Ok;
            return NetProtocol.HeaderSize + n;
        }

        internal static string Hex(byte[] b, int offset, int count)
        {
            var c = new char[count * 2];
            const string digits = "0123456789abcdef";
            for (int i = 0; i < count; i++)
            {
                c[2 * i] = digits[b[offset + i] >> 4];
                c[2 * i + 1] = digits[b[offset + i] & 15];
            }
            return new string(c);
        }

        public void Dispose() => _gcm.Dispose();
    }
}
