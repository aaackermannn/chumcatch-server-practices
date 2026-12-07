using System;
using System.Security.Cryptography;

namespace ChumCatch.Net
{
    /// <summary>
    /// Diffie–Hellman on Curve25519 (RFC 7748): 32-byte private and public keys, a 32-byte shared secret. .NET
    /// Standard 2.1 (and so Unity) has no X25519, so it is written out here: field elements of 16 limbs of 16 bits,
    /// the Montgomery ladder with constant-time swaps — no branch and no memory access depends on a secret bit.
    /// Checked against the RFC's test vectors.
    /// </summary>
    public static class X25519
    {
        public const int KeySize = 32;

        static readonly long[] A24 = { 0xDB41, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }; // 121665
        static readonly byte[] BasePoint = Basepoint();

        static byte[] Basepoint()
        {
            var b = new byte[KeySize];
            b[0] = 9;
            return b;
        }

        /// <summary>A fresh key pair from the system's cryptographic random generator (never a seeded one).</summary>
        public static void GenerateKeyPair(out byte[] privateKey, out byte[] publicKey)
        {
            privateKey = new byte[KeySize];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(privateKey);
            publicKey = PublicKey(privateKey);
        }

        public static byte[] PublicKey(byte[] privateKey)
        {
            var q = new byte[KeySize];
            ScalarMult(q, privateKey, BasePoint);
            return q;
        }

        /// <summary>
        /// The shared secret of our private key and the peer's public key. False when the peer sent a small-order
        /// point (the result would be all zeros and known to anyone), as RFC 7748 §6.1 advises to check.
        /// </summary>
        public static bool SharedSecret(byte[] privateKey, byte[] peerPublic, byte[] secret)
        {
            if (peerPublic == null || peerPublic.Length != KeySize) return false;
            ScalarMult(secret, privateKey, peerPublic);
            int any = 0;
            for (int i = 0; i < KeySize; i++) any |= secret[i];
            return any != 0;
        }

        /// <summary>q = n · p (u-coordinates). <paramref name="n"/> is clamped as the RFC says.</summary>
        public static void ScalarMult(byte[] q, byte[] n, byte[] p)
        {
            var z = new byte[32];
            Array.Copy(n, z, 32);
            z[31] = (byte)((n[31] & 127) | 64);
            z[0] &= 248;
            var x = new long[16];
            Unpack(x, p);
            long[] a = new long[16], b = new long[16], c = new long[16], d = new long[16], e = new long[16], f = new long[16];
            for (int i = 0; i < 16; i++) b[i] = x[i];
            a[0] = d[0] = 1;
            for (int i = 254; i >= 0; --i)
            {
                int r = (z[i >> 3] >> (i & 7)) & 1;
                Swap(a, b, r);
                Swap(c, d, r);
                Add(e, a, c);
                Sub(a, a, c);
                Add(c, b, d);
                Sub(b, b, d);
                Mul(d, e, e);
                Mul(f, a, a);
                Mul(a, c, a);
                Mul(c, b, e);
                Add(e, a, c);
                Sub(a, a, c);
                Mul(b, a, a);
                Sub(c, d, f);
                Mul(a, c, A24);
                Add(a, a, d);
                Mul(c, c, a);
                Mul(a, d, f);
                Mul(d, b, x);
                Mul(b, e, e);
                Swap(a, b, r);
                Swap(c, d, r);
            }
            Invert(c, c);
            Mul(a, a, c);
            Pack(q, a);
            Array.Clear(z, 0, z.Length);
        }

        // Field arithmetic mod 2^255 − 19: 16 signed limbs of 16 bits, reduced lazily.

        static void Carry(long[] o)
        {
            for (int i = 0; i < 16; i++)
            {
                o[i] += 1L << 16;
                long c = o[i] >> 16;
                if (i < 15) o[i + 1] += c - 1;
                else o[0] += 38 * (c - 1);
                o[i] -= c << 16;
            }
        }

        /// <summary>Swaps p and q when b is 1, without a branch.</summary>
        static void Swap(long[] p, long[] q, int b)
        {
            long mask = ~(b - 1L);
            for (int i = 0; i < 16; i++)
            {
                long t = mask & (p[i] ^ q[i]);
                p[i] ^= t;
                q[i] ^= t;
            }
        }

        static void Pack(byte[] o, long[] n)
        {
            long[] m = new long[16], t = new long[16];
            for (int i = 0; i < 16; i++) t[i] = n[i];
            Carry(t);
            Carry(t);
            Carry(t);
            for (int j = 0; j < 2; j++)
            {
                m[0] = t[0] - 0xffed;
                for (int i = 1; i < 15; i++)
                {
                    m[i] = t[i] - 0xffff - ((m[i - 1] >> 16) & 1);
                    m[i - 1] &= 0xffff;
                }
                m[15] = t[15] - 0x7fff - ((m[14] >> 16) & 1);
                int b = (int)((m[15] >> 16) & 1);
                m[14] &= 0xffff;
                Swap(t, m, 1 - b);
            }
            for (int i = 0; i < 16; i++)
            {
                o[2 * i] = (byte)(t[i] & 0xff);
                o[2 * i + 1] = (byte)((t[i] >> 8) & 0xff);
            }
        }

        static void Unpack(long[] o, byte[] n)
        {
            for (int i = 0; i < 16; i++) o[i] = n[2 * i] + ((long)n[2 * i + 1] << 8);
            o[15] &= 0x7fff; // the top bit is ignored (RFC 7748 §5)
        }

        static void Add(long[] o, long[] a, long[] b)
        {
            for (int i = 0; i < 16; i++) o[i] = a[i] + b[i];
        }

        static void Sub(long[] o, long[] a, long[] b)
        {
            for (int i = 0; i < 16; i++) o[i] = a[i] - b[i];
        }

        [ThreadStatic] static long[] _t;

        static void Mul(long[] o, long[] a, long[] b)
        {
            var t = _t ??= new long[31];
            Array.Clear(t, 0, 31);
            for (int i = 0; i < 16; i++)
            {
                long ai = a[i];
                for (int j = 0; j < 16; j++) t[i + j] += ai * b[j];
            }
            for (int i = 0; i < 15; i++) t[i] += 38 * t[i + 16];
            for (int i = 0; i < 16; i++) o[i] = t[i];
            Carry(o);
            Carry(o);
        }

        static void Invert(long[] o, long[] input)
        {
            var c = new long[16];
            for (int a = 0; a < 16; a++) c[a] = input[a];
            for (int a = 253; a >= 0; a--)
            {
                Mul(c, c, c);
                if (a != 2 && a != 4) Mul(c, c, input);
            }
            for (int a = 0; a < 16; a++) o[a] = c[a];
        }
    }
}
