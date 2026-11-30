// X25519 (RFC 7748) and Ed25519 signature checking (RFC 8032), in plain C#.
//
// .NET has AES-GCM, HKDF and SHA-2 built in, but not these two, and a
// MultiFunPlayer plugin is a single source file, so they live here instead of
// in an extra library. Only what a player needs is here: checking signatures
// (never making them) and the X25519 key exchange used to unwrap copy keys.
//
// Speed: BigInteger maths is slow next to a native library, but a player only
// does a few of these per opened script (and caches the results), so it is a
// few milliseconds when a video is picked and nothing during playback.

using System;
using System.Numerics;
using System.Security.Cryptography;

namespace Paidscripts.Funlock
{
    public static class Curve25519
    {
        static readonly BigInteger P = BigInteger.Pow(2, 255) - 19;
        static readonly BigInteger L = BigInteger.Pow(2, 252) + BigInteger.Parse("27742317777372353535851937790883648493");
        static readonly BigInteger D = Mod(new BigInteger(-121665) * Inv(121666));
        static readonly BigInteger D2 = Mod(2 * D);
        static readonly BigInteger SqrtM1 = BigInteger.ModPow(2, (P - 1) / 4, P);
        static readonly BigInteger A24 = 121665;
        static readonly EdPoint Base = DecodeBase();

        static BigInteger Mod(BigInteger x)
        {
            var r = x % P;
            return r.Sign < 0 ? r + P : r;
        }

        static BigInteger Inv(BigInteger x) => BigInteger.ModPow(Mod(x), P - 2, P);

        static BigInteger FromLE(ReadOnlySpan<byte> b) => new BigInteger(b, isUnsigned: true, isBigEndian: false);

        static byte[] ToLE32(BigInteger x)
        {
            var raw = x.ToByteArray(isUnsigned: true, isBigEndian: false);
            var out32 = new byte[32];
            Array.Copy(raw, out32, Math.Min(raw.Length, 32));
            return out32;
        }

        // X25519 -----------------------------------------------------------

        /// <summary>X25519(k, u). Throws LockError if the result is all zeros (a bad public key).</summary>
        public static byte[] X25519(ReadOnlySpan<byte> scalar, ReadOnlySpan<byte> uBytes)
        {
            if (scalar.Length != 32 || uBytes.Length != 32)
                throw new LockError("An X25519 key must be 32 bytes.");
            var k = scalar.ToArray();
            k[0] &= 248;
            k[31] &= 127;
            k[31] |= 64;
            var kn = FromLE(k);
            var u = uBytes.ToArray();
            u[31] &= 127;
            var x1 = Mod(FromLE(u));

            BigInteger x2 = 1, z2 = 0, x3 = x1, z3 = 1;
            var swap = 0;
            for (var t = 254; t >= 0; t--)
            {
                var kt = (int)((kn >> t) & 1);
                swap ^= kt;
                if (swap == 1) { (x2, x3) = (x3, x2); (z2, z3) = (z3, z2); }
                swap = kt;

                var a = Mod(x2 + z2);
                var aa = Mod(a * a);
                var b = Mod(x2 - z2);
                var bb = Mod(b * b);
                var e = Mod(aa - bb);
                var c = Mod(x3 + z3);
                var d = Mod(x3 - z3);
                var da = Mod(d * a);
                var cb = Mod(c * b);
                var s1 = Mod(da + cb);
                x3 = Mod(s1 * s1);
                var s2 = Mod(da - cb);
                z3 = Mod(x1 * Mod(s2 * s2));
                x2 = Mod(aa * bb);
                z2 = Mod(e * Mod(aa + A24 * e));
            }
            if (swap == 1) { (x2, x3) = (x3, x2); (z2, z3) = (z3, z2); }
            var result = ToLE32(Mod(x2 * Inv(z2)));
            var allZero = true;
            foreach (var v in result) allZero &= v == 0;
            if (allZero)
                throw new LockError("That key does not check out.");
            return result;
        }

        public static byte[] X25519PublicKey(ReadOnlySpan<byte> privateKey)
        {
            var nine = new byte[32];
            nine[0] = 9;
            return X25519(privateKey, nine);
        }

        public static byte[] NewPrivateKey() => RandomNumberGenerator.GetBytes(32);

        // Ed25519 (checking only) -----------------------------------------------

        readonly struct EdPoint
        {
            public readonly BigInteger X, Y, Z, T;
            public EdPoint(BigInteger x, BigInteger y, BigInteger z, BigInteger t) { X = x; Y = y; Z = z; T = t; }
        }

        static EdPoint Add(EdPoint p, EdPoint q)
        {
            var a = Mod((p.Y - p.X) * (q.Y - q.X));
            var b = Mod((p.Y + p.X) * (q.Y + q.X));
            var c = Mod(p.T * D2 * q.T);
            var d = Mod(p.Z * 2 * q.Z);
            var e = b - a;
            var f = d - c;
            var g = d + c;
            var h = b + a;
            return new EdPoint(Mod(e * f), Mod(g * h), Mod(f * g), Mod(e * h));
        }

        static EdPoint Multiply(BigInteger s, EdPoint p)
        {
            var q = new EdPoint(0, 1, 1, 0);
            for (var i = (int)s.GetBitLength() - 1; i >= 0; i--)
            {
                q = Add(q, q);
                if (((s >> i) & 1) == 1)
                    q = Add(q, p);
            }
            return q;
        }

        static bool TryDecode(ReadOnlySpan<byte> bytes, out EdPoint point)
        {
            point = default;
            if (bytes.Length != 32)
                return false;
            var b = bytes.ToArray();
            var sign = b[31] >> 7;
            b[31] &= 127;
            var y = FromLE(b);
            if (y >= P)
                return false;
            var yy = Mod(y * y);
            var x2 = Mod((yy - 1) * Inv(D * yy + 1));
            var x = BigInteger.ModPow(x2, (P + 3) / 8, P);
            if (Mod(x * x - x2) != 0)
                x = Mod(x * SqrtM1);
            if (Mod(x * x - x2) != 0)
                return false;
            if (x.IsZero && sign == 1)
                return false;
            if ((int)(x & 1) != sign)
                x = P - x;
            point = new EdPoint(x, y, 1, Mod(x * y));
            return true;
        }

        static EdPoint DecodeBase()
        {
            var y = Mod(4 * Inv(5));
            TryDecode(ToLE32(y), out var b);
            return b;
        }

        /// <summary>True if sig is a good Ed25519 signature of message by publicKey.</summary>
        public static bool Ed25519Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature)
        {
            if (publicKey.Length != 32 || signature.Length != 64)
                return false;
            if (!TryDecode(publicKey, out var a) || !TryDecode(signature[..32], out var r))
                return false;
            var s = FromLE(signature[32..]);
            if (s >= L)
                return false;

            var buf = new byte[64 + message.Length];
            signature[..32].CopyTo(buf);
            publicKey.CopyTo(buf.AsSpan(32));
            message.CopyTo(buf.AsSpan(64));
            var h = FromLE(SHA512.HashData(buf)) % L;

            var left = Multiply(s, Base);
            var right = Add(r, Multiply(h, a));
            return Mod(left.X * right.Z - right.X * left.Z) == 0
                && Mod(left.Y * right.Z - right.Y * left.Z) == 0;
        }
    }
}
