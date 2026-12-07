using System;
using System.Security.Cryptography;

namespace ChumCatch.Net
{
    /// <summary>
    /// HKDF with HMAC-SHA256 (RFC 5869): turns a Diffie–Hellman secret, which is not uniformly random, into keys.
    /// Extract, then expand with an <c>info</c> label so keys for different purposes never coincide.
    /// </summary>
    public static class Hkdf
    {
        public const int HashSize = 32;

        /// <summary>PRK = HMAC(salt, ikm); no salt means a string of zeros, as the RFC says.</summary>
        public static byte[] Extract(byte[] ikm, byte[] salt = null)
        {
            using (var h = new HMACSHA256(salt == null || salt.Length == 0 ? new byte[HashSize] : salt))
                return h.ComputeHash(ikm);
        }

        /// <summary>T(1) | T(2) | …, where T(i) = HMAC(PRK, T(i−1) | info | i), cut to <paramref name="length"/>.</summary>
        public static byte[] Expand(byte[] prk, byte[] info, int length)
        {
            if (length <= 0 || length > 255 * HashSize) throw new ArgumentOutOfRangeException(nameof(length));
            info ??= Array.Empty<byte>();
            var okm = new byte[length];
            var t = Array.Empty<byte>();
            using (var h = new HMACSHA256(prk))
            {
                int done = 0;
                for (byte i = 1; done < length; i++)
                {
                    var input = new byte[t.Length + info.Length + 1];
                    Buffer.BlockCopy(t, 0, input, 0, t.Length);
                    Buffer.BlockCopy(info, 0, input, t.Length, info.Length);
                    input[input.Length - 1] = i;
                    t = h.ComputeHash(input);
                    int n = Math.Min(t.Length, length - done);
                    Buffer.BlockCopy(t, 0, okm, done, n);
                    done += n;
                }
            }
            return okm;
        }

        public static byte[] DeriveKey(byte[] ikm, byte[] info, int length, byte[] salt = null) =>
            Expand(Extract(ikm, salt), info, length);
    }
}
