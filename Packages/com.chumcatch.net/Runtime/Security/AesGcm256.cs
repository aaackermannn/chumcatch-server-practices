using System;
using System.Security.Cryptography;

namespace ChumCatch.Net
{
    /// <summary>
    /// AES-256-GCM (NIST SP 800-38D) with a 96-bit nonce and a 128-bit tag: encryption and authentication in one
    /// pass, plus additional data that is authenticated but sent in the clear (our packet header). .NET Standard 2.1
    /// (and so Unity on Android) has no AES-GCM, only the AES block cipher, so the counter mode and GHASH are written
    /// out here over the platform's AES. GHASH multiplies bit by bit with masks, not tables, so its timing does not
    /// depend on the key. Checked against NIST's test vectors and against .NET's own AesGcm.
    /// One instance per key; not for use from several threads at once.
    /// </summary>
    public sealed class AesGcm256 : IDisposable
    {
        public const int KeySize = 32;
        public const int NonceSize = 12;
        public const int TagSize = 16;

        readonly Aes _aes;
        readonly ICryptoTransform _block;
        readonly ulong _hHi, _hLo;
        byte[] _counters = new byte[16 * 80];
        byte[] _stream = new byte[16 * 80];
        readonly byte[] _last = new byte[16];

        public AesGcm256(byte[] key)
        {
            if (key == null || key.Length != KeySize) throw new ArgumentException("AES-256 needs a 32-byte key", nameof(key));
            _aes = Aes.Create();
            _aes.Mode = CipherMode.ECB;
            _aes.Padding = PaddingMode.None;
            _aes.Key = key;
            _block = _aes.CreateEncryptor();
            // H = E(K, 0¹²⁸), the GHASH key.
            var h = new byte[16];
            _block.TransformBlock(new byte[16], 0, 16, h, 0);
            _hHi = ReadBE(h, 0);
            _hLo = ReadBE(h, 8);
        }

        /// <summary>Encrypts <paramref name="length"/> bytes and writes the 16-byte tag.</summary>
        public void Encrypt(byte[] nonce, int nonceOffset, byte[] plain, int plainOffset, int length,
            byte[] cipher, int cipherOffset, byte[] tag, int tagOffset, byte[] aad, int aadOffset, int aadLength)
        {
            KeyStream(nonce, nonceOffset, length);
            for (int i = 0; i < length; i++) cipher[cipherOffset + i] = (byte)(plain[plainOffset + i] ^ _stream[16 + i]);
            Tag(aad, aadOffset, aadLength, cipher, cipherOffset, length, _last);
            Buffer.BlockCopy(_last, 0, tag, tagOffset, TagSize);
        }

        /// <summary>
        /// Checks the tag first and decrypts only if it matches: a forged or damaged packet never yields plaintext.
        /// </summary>
        public bool Decrypt(byte[] nonce, int nonceOffset, byte[] cipher, int cipherOffset, int length,
            byte[] tag, int tagOffset, byte[] plain, int plainOffset, byte[] aad, int aadOffset, int aadLength)
        {
            KeyStream(nonce, nonceOffset, length);
            Tag(aad, aadOffset, aadLength, cipher, cipherOffset, length, _last);
            int diff = 0;
            for (int i = 0; i < TagSize; i++) diff |= _last[i] ^ tag[tagOffset + i]; // constant time
            if (diff != 0) return false;
            for (int i = 0; i < length; i++) plain[plainOffset + i] = (byte)(cipher[cipherOffset + i] ^ _stream[16 + i]);
            return true;
        }

        /// <summary>E(K, J0) for the tag, then E(K, J0+1), E(K, J0+2)… for the data: one AES call for the whole packet.</summary>
        void KeyStream(byte[] nonce, int offset, int length)
        {
            int blocks = (length + 15) / 16 + 1;
            if (_counters.Length < blocks * 16)
            {
                _counters = new byte[blocks * 16];
                _stream = new byte[blocks * 16];
            }
            for (int b = 0; b < blocks; b++)
            {
                int o = b * 16;
                Buffer.BlockCopy(nonce, offset, _counters, o, NonceSize);
                uint counter = (uint)(b + 1); // J0 = nonce ‖ 0³¹1; inc32 for each next block
                _counters[o + 12] = (byte)(counter >> 24);
                _counters[o + 13] = (byte)(counter >> 16);
                _counters[o + 14] = (byte)(counter >> 8);
                _counters[o + 15] = (byte)counter;
            }
            _block.TransformBlock(_counters, 0, blocks * 16, _stream, 0);
        }

        /// <summary>T = E(K, J0) ⊕ GHASH(A ‖ pad ‖ C ‖ pad ‖ len(A) ‖ len(C)).</summary>
        void Tag(byte[] aad, int aadOffset, int aadLength, byte[] cipher, int cipherOffset, int length, byte[] tag)
        {
            ulong yHi = 0, yLo = 0;
            Absorb(ref yHi, ref yLo, aad, aadOffset, aadLength);
            Absorb(ref yHi, ref yLo, cipher, cipherOffset, length);
            yHi ^= (ulong)aadLength * 8;
            yLo ^= (ulong)length * 8;
            Multiply(ref yHi, ref yLo);
            WriteBE(tag, 0, yHi ^ ReadBE(_stream, 0));
            WriteBE(tag, 8, yLo ^ ReadBE(_stream, 8));
        }

        void Absorb(ref ulong yHi, ref ulong yLo, byte[] data, int offset, int length)
        {
            if (length <= 0) return;
            int end = offset + length;
            for (int o = offset; o < end; o += 16)
            {
                if (end - o >= 16)
                {
                    yHi ^= ReadBE(data, o);
                    yLo ^= ReadBE(data, o + 8);
                }
                else
                {
                    // The last partial block is padded with zeros.
                    ulong hi = 0, lo = 0;
                    for (int i = 0; i < end - o; i++)
                    {
                        if (i < 8) hi |= (ulong)data[o + i] << (56 - 8 * i);
                        else lo |= (ulong)data[o + i] << (56 - 8 * (i - 8));
                    }
                    yHi ^= hi;
                    yLo ^= lo;
                }
                Multiply(ref yHi, ref yLo);
            }
        }

        /// <summary>Y = Y · H in GF(2¹²⁸) with GCM's bit order (SP 800-38D, algorithm 1), branch-free.</summary>
        void Multiply(ref ulong yHi, ref ulong yLo)
        {
            ulong zHi = 0, zLo = 0, vHi = _hHi, vLo = _hLo;
            for (int i = 0; i < 128; i++)
            {
                ulong bit = i < 64 ? (yHi >> (63 - i)) & 1 : (yLo >> (127 - i)) & 1;
                ulong mask = 0UL - bit;
                zHi ^= vHi & mask;
                zLo ^= vLo & mask;
                ulong reduce = 0UL - (vLo & 1);
                vLo = (vLo >> 1) | (vHi << 63);
                vHi = (vHi >> 1) ^ (0xE100000000000000UL & reduce);
            }
            yHi = zHi;
            yLo = zLo;
        }

        static ulong ReadBE(byte[] b, int o)
        {
            ulong v = 0;
            for (int i = 0; i < 8; i++) v = (v << 8) | b[o + i];
            return v;
        }

        static void WriteBE(byte[] b, int o, ulong v)
        {
            for (int i = 7; i >= 0; i--)
            {
                b[o + i] = (byte)v;
                v >>= 8;
            }
        }

        public void Dispose()
        {
            _block.Dispose();
            _aes.Dispose();
        }
    }
}
