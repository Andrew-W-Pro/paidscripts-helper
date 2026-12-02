// Paidscripts plugin for MultiFunPlayer: plays locked (.funlock) scripts from memory.
// Put this file in MultiFunPlayer's "Plugins" folder. See players/README.md.
//
// Made by build_plugin.py from players/csharp/Paidscripts.Funlock and
// players/multifunplayer/PaidscriptsPlugin.part.cs. Edit those, not this file.
// plugin-version: 14

//#r "System.Text.Json"
//#r "System.Runtime.Numerics"
//#r "System.Security.Cryptography"
//#r "System.IO.Compression"
//#r "System.Net.Http"
//#r "System.Net.Primitives"
//#r "System.Net.Sockets"
//#r "System.Runtime.InteropServices"
//#r "System.Memory"

// ===== Curve25519.cs =====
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

namespace Paidscripts.Funlock
{
    using System;
    using System.Numerics;
    using System.Security.Cryptography;

    public sealed class Curve25519 : object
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

// ===== Funlock.cs =====
// Reading and unlocking .funlock files, and the player's data folder.
// Same format as the Paidscripts website and its reference player.
// See format-spec/locked-format.md.
//
// Rule: an unlocked script only ever lives in memory. Nothing in here writes
// an open funscript to disk, a temp folder or a cache file.

namespace Paidscripts.Funlock
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.IO.Compression;
    using System.Linq;
    using System.Security.Cryptography;
    using System.Text;
    using System.Text.Json;

    /// <summary>Something about a locked file, pass or license is not right. The message is meant for the user.</summary>
    public sealed class LockError : Exception
    {
        public LockError(string message) : base(message) { }

        /// <summary>The site's HTTP status, when the site answered with an error (0 otherwise).</summary>
        public int Status { get; init; }
        /// <summary>The site's error code, such as "banned", when it sent one.</summary>
        public string Code { get; init; }
        /// <summary>The site refused this device's pass (signed out on the website, pass no longer valid, or banned),
        /// so the pass on this PC was dropped and the person needs to sign in again.</summary>
        public bool SignedOut { get; init; }
    }

    public sealed class Canon : object
    {
        /// <summary>The exact bytes that get signed: keys sorted, no spaces, non-ASCII left as it is.
        /// Numbers are copied exactly as they were written, so they match Python and JavaScript.</summary>
        public static byte[] Bytes(JsonElement e)
        {
            var sb = new StringBuilder();
            Write(sb, e);
            return Encoding.UTF8.GetBytes(sb.ToString());
        }

        /// <summary>Canonical bytes of an object, leaving out one key (used for "sig").</summary>
        public static byte[] BytesWithout(JsonElement obj, string skip)
        {
            var sb = new StringBuilder();
            WriteObject(sb, obj, skip);
            return Encoding.UTF8.GetBytes(sb.ToString());
        }

        static void Write(StringBuilder sb, JsonElement e)
        {
            switch (e.ValueKind)
            {
                case JsonValueKind.Object: WriteObject(sb, e, null); break;
                case JsonValueKind.Array:
                    sb.Append('[');
                    var first = true;
                    foreach (var item in e.EnumerateArray())
                    {
                        if (!first) sb.Append(',');
                        first = false;
                        Write(sb, item);
                    }
                    sb.Append(']');
                    break;
                case JsonValueKind.String: WriteString(sb, e.GetString()); break;
                case JsonValueKind.Number: sb.Append(e.GetRawText()); break;
                case JsonValueKind.True: sb.Append("true"); break;
                case JsonValueKind.False: sb.Append("false"); break;
                default: sb.Append("null"); break;
            }
        }

        static void WriteObject(StringBuilder sb, JsonElement e, string skip)
        {
            var props = e.EnumerateObject().Where(p => p.Name != skip).ToList();
            props.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
            sb.Append('{');
            for (var i = 0; i < props.Count; i++)
            {
                if (i > 0) sb.Append(',');
                WriteString(sb, props[i].Name);
                sb.Append(':');
                Write(sb, props[i].Value);
            }
            sb.Append('}');
        }

        static void WriteString(StringBuilder sb, string s)
        {
            sb.Append('"');
            foreach (var ch in s)
            {
                switch (ch)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    default:
                        if (ch < 0x20) sb.Append("\\u").Append(((int)ch).ToString("x4"));
                        else sb.Append(ch);
                        break;
                }
            }
            sb.Append('"');
        }
    }

    public sealed class Crypto : object
    {
        public static byte[] FromHex(string hex) => Convert.FromHexString(hex.Trim());
        public static string ToHex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

        public static void CheckSignature(string publicKeyHex, byte[] message, string signatureB64)
        {
            byte[] sig;
            try { sig = Convert.FromBase64String(signatureB64 ?? ""); }
            catch (FormatException) { sig = Array.Empty<byte>(); }
            if (!Curve25519.Ed25519Verify(FromHex(publicKeyHex), message, sig))
                throw new LockError("The signature does not check out. This was not made by paidscripts.fun, or it was changed afterwards.");
        }

        /// <summary>Checks the "sig" of a signed pass, license or final unlock file.</summary>
        public static void CheckSigned(string publicKeyHex, JsonElement obj)
        {
            var sig = obj.TryGetProperty("sig", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : "";
            CheckSignature(publicKeyHex, Canon.BytesWithout(obj, "sig"), sig);
        }

        /// <summary>AES-256-GCM. The 16 byte tag is on the end of ciphertext.</summary>
        public static byte[] OpenSealed(byte[] key, byte[] nonce, byte[] ciphertext, byte[] aad)
        {
            if (ciphertext.Length < 16)
                throw new LockError("The data was changed, or this is the wrong key.");
            var plain = new byte[ciphertext.Length - 16];
            try
            {
                using var gcm = new AesGcm(key, 16);
                gcm.Decrypt(nonce, ciphertext.AsSpan(0, plain.Length), ciphertext.AsSpan(plain.Length), plain, aad);
            }
            catch (CryptographicException)
            {
                throw new LockError("The data was changed, or this is the wrong key.");
            }
            return plain;
        }

        /// <summary>Opens a key that was wrapped for this device (X25519 + HKDF-SHA256 + AES-256-GCM).</summary>
        public static byte[] UnwrapOnDevice(byte[] devicePrivateKey, JsonElement wrapped, string context)
        {
            var ctx = Encoding.UTF8.GetBytes(context);
            var shared = Curve25519.X25519(devicePrivateKey, FromHex(wrapped.GetProperty("eph").GetString()));
            var info = Encoding.UTF8.GetBytes("paidscripts wrap v1|").Concat(ctx).ToArray();
            var wrapKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 32, Array.Empty<byte>(), info);
            return OpenSealed(wrapKey,
                Convert.FromBase64String(wrapped.GetProperty("nonce").GetString()),
                Convert.FromBase64String(wrapped.GetProperty("ct").GetString()), ctx);
        }
    }

    /// <summary>The readable part of a locked file. Safe to show before unlocking.</summary>
    public sealed class LockedHeader : object
    {
        public JsonElement Raw { get; init; }
        public string ScriptId => Str("script_id");
        public string Serial => Str("serial");
        /// <summary>Which video of the post this is (a post can hold many). 0 when not given.</summary>
        public int Item => Raw.TryGetProperty("item", out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0;
        public string FileName => Str("file_name");
        public string Title => Str("title") ?? Path.GetFileNameWithoutExtension(FileName ?? "");
        public string Creator => Str("creator");
        public string Set => Str("set") ?? "stroke";
        public bool IsMulti => Set == "multi";
        public IReadOnlyList<string> Axes => Raw.TryGetProperty("axes", out var a) && a.ValueKind == JsonValueKind.Array
            ? a.EnumerateArray().Select(x => x.GetString()).ToList() : new List<string>();
        public string Key => $"{ScriptId}|{Serial}";

        string Str(string name) => Raw.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }

    /// <summary>One unlocked video: every axis as funscript JSON text, in memory only.
    /// "main" is the stroke; other keys are the original axis names (pitch, roll, suckManual...).</summary>
    public sealed class UnlockedScript : object
    {
        public LockedHeader Header { get; init; }
        public IReadOnlyDictionary<string, string> Axes { get; init; }
        public string Main => Axes["main"];
    }

    public sealed class LockedFile : object
    {
        public const string Magic = "paidscripts_locked";
        public const int Version = 1;
        /// <summary>Every format version this code opens. A new version is ADDED here, never swapped in:
        /// older versions stay readable forever (tests/compat holds frozen files of each one).</summary>
        public static readonly int[] ReadableVersions = { 1 };
        public const string Extension = ".funlock";
        public const string MultiExtension = ".multi.funlock";

        readonly JsonDocument _doc;
        public LockedHeader Header { get; }
        public string Path { get; }
        /// <summary>The locked format version this file is in.</summary>
        public int FormatVersion => _doc.RootElement.GetProperty(Magic).GetInt32();

        LockedFile(JsonDocument doc, string path)
        {
            _doc = doc;
            Path = path;
            Header = new LockedHeader { Raw = doc.RootElement.GetProperty("header").Clone() };
        }

        public static bool LooksLocked(string path)
        {
            try
            {
                using var f = File.OpenRead(path);
                var buf = new byte[64];
                var n = f.Read(buf, 0, buf.Length);
                return Encoding.UTF8.GetString(buf, 0, n).Contains(Magic);
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        public static LockedFile Load(string path)
        {
            byte[] bytes;
            try { bytes = File.ReadAllBytes(path); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            { throw new LockError($"{path} could not be read."); }
            return Parse(bytes, path);
        }

        public static LockedFile Parse(byte[] bytes, string path = null)
        {
            JsonDocument doc;
            try { doc = JsonDocument.Parse(StripBom(bytes)); }
            catch (JsonException) { throw new LockError($"{path ?? "This"} is not a locked script."); }
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(Magic, out var ver) || !root.TryGetProperty("header", out _))
                throw new LockError($"{path ?? "This"} is not a locked script.");
            if (ver.ValueKind != JsonValueKind.Number || !ver.TryGetInt32(out var v) || Array.IndexOf(ReadableVersions, v) < 0)
                throw new LockError($"{path ?? "This file"} uses locked format version {ver.GetRawText()}, which this player does not know yet. Open the Paidscripts helper to update it.");
            return new LockedFile(doc, path);
        }

        public void CheckHeader(string serverPublicHex)
        {
            var sig = _doc.RootElement.TryGetProperty("header_sig", out var s) ? s.GetString() : "";
            Crypto.CheckSignature(serverPublicHex, Canon.Bytes(Header.Raw), sig);
        }

        /// <summary>Decrypts into memory and returns every axis. Nothing is written anywhere.</summary>
        public UnlockedScript Unlock(byte[] copyKey, string serverPublicHex)
        {
            CheckHeader(serverPublicHex);
            var root = _doc.RootElement;
            var inner = Crypto.OpenSealed(copyKey,
                Convert.FromBase64String(root.GetProperty("nonce").GetString()),
                Convert.FromBase64String(root.GetProperty("data").GetString()),
                Canon.Bytes(Header.Raw));
            if (Header.Raw.TryGetProperty("compression", out var comp) && comp.GetString() == "zlib")
            {
                using var src = new MemoryStream(inner);
                using var z = new ZLibStream(src, CompressionMode.Decompress);
                using var dst = new MemoryStream(inner.Length * 6);
                z.CopyTo(dst);
                inner = dst.ToArray();
            }
            var want = Header.Raw.GetProperty("inner_sha256").GetString();
            if (Crypto.ToHex(SHA256.HashData(inner)) != want)
                throw new LockError("The unlocked script does not match its header.");

            var axes = new Dictionary<string, string>(StringComparer.Ordinal);
            using (var doc = JsonDocument.Parse(StripBom(inner)))
            {
                if (doc.RootElement.TryGetProperty("paidscripts_bundle", out _))
                    foreach (var p in doc.RootElement.GetProperty("files").EnumerateObject())
                        axes[p.Name] = p.Value.GetRawText();
                else
                    axes["main"] = Encoding.UTF8.GetString(StripBom(inner));
            }
            Array.Clear(inner);
            return new UnlockedScript { Header = Header, Axes = axes };
        }

        static byte[] StripBom(byte[] b) =>
            b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF ? b[3..] : b;
    }
}

// ===== DeviceKeyStore.cs =====
// Where this PC's device key lives.
//
// On Windows it is sealed with DPAPI (the Windows data protection the system
// itself uses for saved passwords), tied to the signed-in Windows user on this
// PC. The file on disk (device.key.dpapi) is useless on another PC or to
// another Windows user, so copying the player data folder gets nobody anywhere.
//
// Limit, said plainly: a program running as the same Windows user on the same
// PC can ask Windows to open it too. Holding the key inside the TPM chip
// closes that, and is planned before real users (it needs a P-256 device key,
// a small change to the locked format).
//
// Elsewhere (Linux, Mac, test machines) it stays a plain device.key file, the
// same as the Python reference player.

namespace Paidscripts.Funlock
{
    using System;
    using System.IO;
    using System.Runtime.InteropServices;
    using System.Text;

    public sealed class DeviceKeyStore : object
    {
        const string Sealed = "device.key.dpapi";
        const string Plain = "device.key";
        static readonly byte[] Entropy = Encoding.UTF8.GetBytes("paidscripts device key v1");

        public static bool UsesWindowsProtection => OperatingSystem.IsWindows();

        /// <summary>Loads this PC's device key, making one the first time. On Windows a plain
        /// device.key from an older version is sealed with DPAPI and the plain file is wiped.</summary>
        public static byte[] LoadOrCreate(string root)
        {
            var sealedPath = Path.Combine(root, Sealed);
            var plainPath = Path.Combine(root, Plain);
            if (!UsesWindowsProtection)
            {
                if (!File.Exists(plainPath))
                    File.WriteAllText(plainPath, Crypto.ToHex(Curve25519.NewPrivateKey()) + "\n");
                return Crypto.FromHex(File.ReadAllText(plainPath));
            }

            if (File.Exists(sealedPath))
            {
                try { return Unprotect(Convert.FromBase64String(File.ReadAllText(sealedPath).Trim())); }
                catch (Exception e) when (e is FormatException || e is LockError)
                {
                    throw new LockError("This PC's Paidscripts key cannot be opened. It was probably copied from another PC or another Windows user. Sign in again in the Paidscripts Helper to make a new one.");
                }
            }

            byte[] key;
            if (File.Exists(plainPath))
            {
                key = Crypto.FromHex(File.ReadAllText(plainPath));
            }
            else
            {
                key = Curve25519.NewPrivateKey();
            }
            File.WriteAllText(sealedPath, Convert.ToBase64String(Protect(key)));
            if (File.Exists(plainPath))
            {
                File.WriteAllBytes(plainPath, new byte[64]);
                File.Delete(plainPath);
            }
            return key;
        }

        /// <summary>Throws away this PC's key (a new one is made next time). Used when the sealed key cannot be opened.</summary>
        public static void Reset(string root)
        {
            foreach (var n in new[] { Sealed, Plain })
            {
                var p = Path.Combine(root, n);
                if (File.Exists(p)) File.Delete(p);
            }
        }

        // DPAPI through crypt32.dll directly, so nothing extra has to be installed or referenced.

        [StructLayout(LayoutKind.Sequential)]
        struct Blob { public int Size; public IntPtr Data; }

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool CryptProtectData(ref Blob dataIn, string description, ref Blob entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob dataOut);

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool CryptUnprotectData(ref Blob dataIn, IntPtr description, ref Blob entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob dataOut);

        [DllImport("kernel32.dll")]
        static extern IntPtr LocalFree(IntPtr mem);

        const int UiForbidden = 0x1;

        static byte[] Protect(byte[] data) => Run(data, true);
        static byte[] Unprotect(byte[] data) => Run(data, false);

        static byte[] Run(byte[] data, bool protect)
        {
            var inH = GCHandle.Alloc(data, GCHandleType.Pinned);
            var enH = GCHandle.Alloc(Entropy, GCHandleType.Pinned);
            try
            {
                var input = new Blob { Size = data.Length, Data = inH.AddrOfPinnedObject() };
                var entropy = new Blob { Size = Entropy.Length, Data = enH.AddrOfPinnedObject() };
                var ok = protect
                    ? CryptProtectData(ref input, "Paidscripts device key", ref entropy, IntPtr.Zero, IntPtr.Zero, UiForbidden, out var output)
                    : CryptUnprotectData(ref input, IntPtr.Zero, ref entropy, IntPtr.Zero, IntPtr.Zero, UiForbidden, out output);
                if (!ok)
                    throw new LockError("Windows could not " + (protect ? "protect" : "open") + " this PC's Paidscripts key.");
                try
                {
                    var result = new byte[output.Size];
                    Marshal.Copy(output.Data, result, 0, output.Size);
                    return result;
                }
                finally { LocalFree(output.Data); }
            }
            finally
            {
                inH.Free();
                enH.Free();
            }
        }
    }
}

// ===== PlayerData.cs =====
// The player's side of the locked format: the same data folder as
// the Paidscripts reference player (Python), so every Paidscripts player can
// share one folder.
//
//   device.key            this device's private key (hex). The Windows helper app
//                         will move this into the Windows key store (DPAPI / TPM).
//   client-id.txt         random id of this device, for EroScripts sign-in
//   server-public.key     the paidscripts.fun public key
//   pass.json             the signed pass from the last sign-in
//   licenses/             one signed license per locked script
//   library/              the locked files (Name.funlock, Name.multi.funlock)
//   final-unlock.json     only if the service ever shuts down
//   shutdown-release.key  only if the service ends and the keepers release it
//   adjust.json           the person's own timing/strength/range settings per script (adjuster page),
//                         applied while opening; the locked files themselves never change
//
// Everything below works offline. Unlocked scripts are kept in memory only.

namespace Paidscripts.Funlock
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Security.Cryptography;
    using System.Text;
    using System.Text.Json;

    public sealed class PassInfo : object
    {
        public string Account { get; init; }
        public string Username { get; init; }
        public double Expires { get; init; }
        public string ExpiresText { get; init; }
        public string RawJson { get; init; }
    }

    public sealed class LibraryEntry : object
    {
        public string Path { get; init; }
        public LockedHeader Header { get; init; }
        /// <summary>Unix time the license lets it open offline until, or null if there is no license here.</summary>
        public double? OfflineUntil { get; init; }
        public string OfflineUntilText { get; init; }
        public bool UnlockedForGood { get; init; }
    }

    public sealed class PlayerData : object
    {
        public const int CacheSize = 16;

        public string Root { get; }
        public string DevicePublicHex { get; }
        public string ClientId { get; }
        public string ServerPublicHex { get; private set; }

        readonly byte[] _deviceKey;
        readonly object _lock = new();
        // Memory only: file identity -> (good until, unlocked script). Most recent last.
        readonly LinkedList<(string id, double until, UnlockedScript script)> _cache = new();
        // Signatures already checked, by the exact text (so passes and licenses are not checked again on every open).
        readonly Dictionary<string, bool> _checked = new();

        public static string DefaultFolder =>
            System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Paidscripts", "player-data");

        public PlayerData(string folder, string serverPublicHex = null)
        {
            Root = System.IO.Path.GetFullPath(folder);
            Directory.CreateDirectory(Sub("licenses"));
            Directory.CreateDirectory(Sub("library"));

            try { _deviceKey = DeviceKeyStore.LoadOrCreate(Root); }
            catch (LockError)
            {
                // Copied in from another PC or Windows user: start fresh. The old pass and
                // licenses were for the other key, so they go too; signing in again fixes it.
                DeviceKeyStore.Reset(Root);
                SignOutLocally();
                _deviceKey = DeviceKeyStore.LoadOrCreate(Root);
            }
            DevicePublicHex = Crypto.ToHex(Curve25519.X25519PublicKey(_deviceKey));

            var cp = Sub("client-id.txt");
            if (!File.Exists(cp))
                File.WriteAllText(cp, Crypto.ToHex(RandomNumberGenerator.GetBytes(16)) + "\n");
            ClientId = File.ReadAllText(cp).Trim();

            var sp = Sub("server-public.key");
            if (!string.IsNullOrWhiteSpace(serverPublicHex))
                File.WriteAllText(sp, serverPublicHex.Trim() + "\n");
            ServerPublicHex = File.Exists(sp) ? File.ReadAllText(sp).Trim() : null;
        }

        public string Sub(params string[] parts) => System.IO.Path.Combine(new[] { Root }.Concat(parts).ToArray());
        public string LibraryFolder => Sub("library");

        public void SetServerPublicKey(string hex)
        {
            File.WriteAllText(Sub("server-public.key"), hex.Trim() + "\n");
            ServerPublicHex = hex.Trim();
            Forget();
        }

        static double Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

        string NeedServerKey() => ServerPublicHex
            ?? throw new LockError("The player does not know the paidscripts.fun public key yet. Sign in once to get it.");

        JsonElement ReadSigned(string path)
        {
            var text = File.ReadAllText(path, Encoding.UTF8);
            var el = JsonDocument.Parse(text).RootElement.Clone();
            lock (_lock)
                if (_checked.ContainsKey(text))
                    return el;
            Crypto.CheckSigned(NeedServerKey(), el);
            lock (_lock)
            {
                if (_checked.Count > 512) _checked.Clear();
                _checked[text] = true;
            }
            return el;
        }

        // The pass ------------------------------------------------------------

        public bool HasPass => File.Exists(Sub("pass.json"));

        /// <summary>Why the site signed this PC out (signed out on the website, pass no longer valid, or banned), or null.
        /// Cleared by the next sign-in.</summary>
        public string SignedOutNote => File.Exists(Sub("signed-out.txt")) ? File.ReadAllText(Sub("signed-out.txt"), Encoding.UTF8).Trim() : null;

        /// <summary>The site refused this PC's pass: drop it (licenses stay on disk, but nothing opens without a pass)
        /// and remember why, so players and the helper can say so.</summary>
        public void DropPass(string why)
        {
            var p = Sub("pass.json");
            if (File.Exists(p)) File.Delete(p);
            File.WriteAllText(Sub("signed-out.txt"), why ?? "Please sign in again.", new UTF8Encoding(false));
            Forget();
        }

        public PassInfo CurrentPass(double? now = null)
        {
            var p = Sub("pass.json");
            if (!File.Exists(p))
                throw new LockError(SignedOutNote ?? "Not signed in yet. Sign in with EroScripts once, then it works offline.");
            var body = ReadSigned(p);
            if (body.GetProperty("device").GetString() != DevicePublicHex)
                throw new LockError("This pass belongs to a different device. Please sign in on this one.");
            var expires = body.GetProperty("expires").GetDouble();
            var info = new PassInfo
            {
                Account = body.GetProperty("account").GetString(),
                Username = body.TryGetProperty("username", out var u) ? u.GetString() : "",
                Expires = expires,
                ExpiresText = body.TryGetProperty("expires_text", out var t) ? t.GetString() : "",
                RawJson = File.ReadAllText(p, Encoding.UTF8),
            };
            if (expires <= (now ?? Now()))
                throw new LockError($"Your pass ran out on {info.ExpiresText}. Connect to the internet and sign in again (it only takes a click), then it works offline again.");
            return info;
        }

        /// <summary>Saves a pass the server just gave, after checking it.</summary>
        public void SavePass(string passJson)
        {
            var el = JsonDocument.Parse(passJson).RootElement;
            Crypto.CheckSigned(NeedServerKey(), el);
            if (el.GetProperty("device").GetString() != DevicePublicHex)
                throw new LockError("The pass is for a different device.");
            File.WriteAllText(Sub("pass.json"), passJson, new UTF8Encoding(false));
            var note = Sub("signed-out.txt");
            if (File.Exists(note)) File.Delete(note);
        }

        public void SaveLicense(JsonElement license)
        {
            Crypto.CheckSigned(NeedServerKey(), license);
            var name = $"{license.GetProperty("script_id").GetString()}-{license.GetProperty("serial").GetString()}.json";
            File.WriteAllText(Sub("licenses", Safe(name)), license.GetRawText(), new UTF8Encoding(false));
        }

        /// <summary>Saves a locked file fetched from the site into library\ (checked first).</summary>
        public string SaveLocked(string lockedText)
        {
            var bytes = Encoding.UTF8.GetBytes(lockedText);
            var lf = LockedFile.Parse(bytes);
            lf.CheckHeader(NeedServerKey());
            var stem = Stem(lf.Header.FileName ?? lf.Header.ScriptId);
            var dest = Sub("library", Safe(stem + (lf.Header.IsMulti ? LockedFile.MultiExtension : LockedFile.Extension)));
            File.WriteAllBytes(dest, bytes);
            return dest;
        }

        public void SignOutLocally()
        {
            var p = Sub("pass.json");
            if (File.Exists(p)) File.Delete(p);
            if (File.Exists(Sub("signed-out.txt"))) File.Delete(Sub("signed-out.txt"));
            foreach (var f in Directory.GetFiles(Sub("licenses"), "*.json"))
                File.Delete(f);
            Forget();
        }

        public static string Stem(string fileName) =>
            fileName != null && fileName.EndsWith(".funscript", StringComparison.OrdinalIgnoreCase)
                ? fileName[..^".funscript".Length] : fileName;

        static string Safe(string name)
        {
            foreach (var c in System.IO.Path.GetInvalidFileNameChars().Concat(new[] { '\\', '/', ':', '*', '?', '"', '<', '>', '|' }))
                name = name.Replace(c, '_');
            return name;
        }

        // Opening (offline) ---------------------------------------------------

        /// <summary>Every axis of a locked video, unlocked into memory. Cached, so picking the
        /// same video again, seeking and scrolling cost nothing. Treat the result as read-only.</summary>
        public UnlockedScript Open(string path, double? now = null)
        {
            var t = now ?? Now();
            var fi = new FileInfo(path);
            if (!fi.Exists)
                throw new LockError($"{path} is not there.");
            var adjustments = LoadAdjustments();
            var id = $"{fi.FullName}|{fi.LastWriteTimeUtc.Ticks}|{fi.Length}|{_adjustStamp}";
            lock (_lock)
            {
                for (var node = _cache.First; node != null; node = node.Next)
                {
                    if (node.Value.id != id) continue;
                    if (node.Value.until > t)
                    {
                        _cache.Remove(node);
                        _cache.AddLast(node);
                        return node.Value.script;
                    }
                    _cache.Remove(node);
                    break;
                }
            }
            var (until, script) = OpenUncached(path, t);
            script = Adjust.Apply(script, adjustments);
            lock (_lock)
            {
                _cache.AddLast((id, until, script));
                while (_cache.Count > CacheSize) _cache.RemoveFirst();
            }
            return script;
        }

        // Adjustments (the site's adjuster page) -----------------------------

        long _adjustStamp;
        Dictionary<string, Adjust> _adjust = new();

        /// <summary>Saved by Sync from the site's answer: { "script_id:item": { offset_ms, boost, low, high } }.</summary>
        public void SaveAdjustments(JsonElement adjustments)
        {
            var path = Sub("adjust.json");
            var text = adjustments.ValueKind == JsonValueKind.Object ? adjustments.GetRawText() : "{}";
            if (File.Exists(path) && File.ReadAllText(path) == text) return;
            File.WriteAllText(path, text);
        }

        Dictionary<string, Adjust> LoadAdjustments()
        {
            var path = Sub("adjust.json");
            var fi = new FileInfo(path);
            var stamp = fi.Exists ? fi.LastWriteTimeUtc.Ticks ^ fi.Length : 0;
            lock (_lock)
            {
                if (stamp == _adjustStamp) return _adjust;
                var map = new Dictionary<string, Adjust>();
                try
                {
                    if (fi.Exists)
                        foreach (var p in JsonDocument.Parse(File.ReadAllText(path)).RootElement.EnumerateObject())
                            map[p.Name] = Adjust.From(p.Value);
                }
                catch (Exception) { map.Clear(); }
                _adjust = map;
                _adjustStamp = stamp;
                return map;
            }
        }

        /// <summary>Unlock several scripts ahead of time (a playlist), so switching is instant.</summary>
        public void Preload(IEnumerable<string> paths, double? now = null)
        {
            foreach (var p in paths)
                try { Open(p, now); } catch (LockError) { }
        }

        /// <summary>Drop every unlocked script from memory (sign-out, closing the player).</summary>
        public void Forget()
        {
            lock (_lock)
            {
                _cache.Clear();
                _checked.Clear();
            }
            lock (_licenses) _licenses.Clear();
        }

        byte[] ReleaseKey()
        {
            var p = Sub("shutdown-release.key");
            if (!File.Exists(p)) return null;
            try { return Crypto.FromHex(File.ReadAllText(p)); } catch (FormatException) { return null; }
        }

        Dictionary<string, string> FinalKeys()
        {
            var p = Sub("final-unlock.json");
            if (!File.Exists(p)) return null;
            var body = ReadSigned(p);
            return body.GetProperty("keys").EnumerateObject().ToDictionary(x => x.Name, x => x.Value.GetString());
        }

        string LicensePath(LockedHeader h) => Sub("licenses", Safe($"{h.ScriptId}-{h.Serial}.json"));

        (double until, UnlockedScript script) OpenUncached(string path, double now)
        {
            var server = NeedServerKey();
            var lf = LockedFile.Load(path);
            lf.CheckHeader(server);
            var h = lf.Header;

            // 1. Release checks: any of these opens it with no pass, for good.
            var rel = ReleaseKey();
            if (rel != null && h.Raw.TryGetProperty("escrow", out var esc)
                && esc.TryGetProperty("to", out var to) && to.GetString() == Crypto.ToHex(Curve25519.X25519PublicKey(rel)))
                return (double.PositiveInfinity, lf.Unlock(Crypto.UnwrapOnDevice(rel, esc, $"escrow|{h.ScriptId}|{h.Serial}"), server));

            var final = FinalKeys();
            if (final != null && final.TryGetValue(h.Key, out var fk))
                return (double.PositiveInfinity, lf.Unlock(Convert.FromBase64String(fk), server));

            // (The scripter's unlock date, proven by a drand beacon, is not in the C# code yet.
            //  Until it is, those scripts keep opening through their license as normal.)

            // 2. The pass, then this script's license.
            var p = CurrentPass(now);
            var lp = LicensePath(h);
            if (!File.Exists(lp))
                throw new LockError($"This copy of '{h.Title}' is not on the Paidscripts account signed in here (EroScripts user {p.Username}). It only opens for the account it was made for. If you just got it, press Sync.");
            var lic = ReadSigned(lp);
            if (lic.GetProperty("account").GetString() != p.Account || lic.GetProperty("device").GetString() != DevicePublicHex)
                throw new LockError("This license is for a different account or device. Press Sync to get a new one.");
            var offlineUntil = lic.GetProperty("offline_until").GetDouble();
            if (offlineUntil <= now)
                throw new LockError($"The offline time for '{h.Title}' ran out on {Text(lic, "offline_until_text")} (the scripter picks how long). Connect to the internet and press Sync, and it works offline again.");
            var context = $"{h.ScriptId}|{h.Serial}|{p.Account}|{DevicePublicHex}";
            var key = Crypto.UnwrapOnDevice(_deviceKey, lic.GetProperty("key"), context);
            var script = lf.Unlock(key, server);
            Array.Clear(key);
            return (Math.Min(offlineUntil, p.Expires), script);
        }

        static string Text(JsonElement e, string name) => e.TryGetProperty(name, out var v) ? v.GetString() : "";

        // Finding files ---------------------------------------------------------

        /// <summary>The locked file for a video, if there is one: next to the video first, then the
        /// library, then the user's script folders (with their subfolders if picked). Every axis
        /// (.multi.funlock) is preferred over stroke only. videoFolder can be null (a streamed video).</summary>
        public string FindForVideo(string videoName, string videoFolder, IEnumerable<ScriptFolder> scriptFolders = null)
        {
            var stem = System.IO.Path.GetFileNameWithoutExtension(videoName ?? "");
            if (stem.Length == 0) return null;
            var flat = new List<string>();
            if (!string.IsNullOrEmpty(videoFolder) && Directory.Exists(videoFolder)) flat.Add(videoFolder);
            flat.Add(LibraryFolder);
            var folders = (scriptFolders ?? Enumerable.Empty<ScriptFolder>()).Where(f => !string.IsNullOrWhiteSpace(f.Path) && Directory.Exists(f.Path)).ToList();
            flat.AddRange(folders.Where(f => !f.Subfolders).Select(f => f.Path));
            foreach (var ext in new[] { LockedFile.MultiExtension, LockedFile.Extension })
            {
                foreach (var f in flat)
                {
                    var p = System.IO.Path.Combine(f, stem + ext);
                    if (File.Exists(p)) return p;
                }
                foreach (var f in folders.Where(f => f.Subfolders))
                    if (Index(f.Path, false).TryGetValue(stem + ext, out var hit) && File.Exists(hit))
                        return hit;
            }
            // Not found: the folders may have changed since they were last looked through. Look once more, fresh.
            foreach (var ext in new[] { LockedFile.MultiExtension, LockedFile.Extension })
                foreach (var f in folders.Where(f => f.Subfolders))
                    if (Index(f.Path, true).TryGetValue(stem + ext, out var hit) && File.Exists(hit))
                        return hit;
            return null;
        }

        // File name -> full path, for each folder looked through with its subfolders.
        readonly Dictionary<string, (DateTime made, Dictionary<string, string> files)> _index = new(StringComparer.OrdinalIgnoreCase);

        Dictionary<string, string> Index(string folder, bool fresh)
        {
            lock (_index)
            {
                if (_index.TryGetValue(folder, out var hit))
                {
                    var age = DateTime.UtcNow - hit.made;
                    if (age < TimeSpan.FromSeconds(5) || (!fresh && age < TimeSpan.FromMinutes(2)))
                        return hit.files;
                }
            }
            var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in AllLockedIn(folder, true))
                files.TryAdd(System.IO.Path.GetFileName(p), p);
            lock (_index)
                _index[folder] = (DateTime.UtcNow, files);
            return files;
        }

        static IEnumerable<string> AllLockedIn(string folder, bool subfolders)
        {
            try
            {
                return Directory.EnumerateFiles(folder, "*" + LockedFile.Extension, new EnumerationOptions
                {
                    RecurseSubdirectories = subfolders, IgnoreInaccessible = true, MatchCasing = MatchCasing.CaseInsensitive,
                    AttributesToSkip = FileAttributes.System | FileAttributes.ReparsePoint,
                }).ToList();
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { return Enumerable.Empty<string>(); }
        }

        /// <summary>Every locked file in the library (and the given script folders), with what the licenses here say about it.
        /// includeLibrary false lists only the given folders.</summary>
        readonly Dictionary<string, (long len, DateTime time, LockedHeader header)> _headers = new(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, (long len, DateTime time, double? until, string text)> _licenses = new(StringComparer.OrdinalIgnoreCase);

        LockedHeader CachedHeader(string path)
        {
            try
            {
                var fi = new FileInfo(path);
                if (!fi.Exists) return null;
                lock (_headers)
                    if (_headers.TryGetValue(path, out var hit) && hit.len == fi.Length && hit.time == fi.LastWriteTimeUtc)
                        return hit.header;
                var h = LockedFile.Load(path).Header;
                lock (_headers) _headers[path] = (fi.Length, fi.LastWriteTimeUtc, h);
                return h;
            }
            catch (LockError) { return null; }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        (double? until, string text) CachedLicense(string path)
        {
            try
            {
                var fi = new FileInfo(path);
                if (!fi.Exists) return (null, null);
                lock (_licenses)
                    if (_licenses.TryGetValue(path, out var hit) && hit.len == fi.Length && hit.time == fi.LastWriteTimeUtc)
                        return (hit.until, hit.text);
                double? until = null;
                string text = null;
                try
                {
                    var lic = ReadSigned(path);
                    until = lic.GetProperty("offline_until").GetDouble();
                    text = Text(lic, "offline_until_text");
                }
                catch (LockError) { }
                lock (_licenses) _licenses[path] = (fi.Length, fi.LastWriteTimeUtc, until, text);
                return (until, text);
            }
            catch (IOException) { return (null, null); }
            catch (UnauthorizedAccessException) { return (null, null); }
        }

        public List<LibraryEntry> Library(IEnumerable<ScriptFolder> scriptFolders = null, bool includeLibrary = true)
        {
            var out1 = new List<LibraryEntry>();
            var paths = includeLibrary ? AllLockedIn(LibraryFolder, false).ToList() : new List<string>();
            foreach (var sf in scriptFolders ?? Enumerable.Empty<ScriptFolder>())
                if (!string.IsNullOrWhiteSpace(sf.Path) && Directory.Exists(sf.Path))
                    paths.AddRange(AllLockedIn(sf.Path, sf.Subfolders));
            var finalKeys = FinalKeys();
            foreach (var f in paths.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => System.IO.Path.GetFileName(x), StringComparer.OrdinalIgnoreCase))
            {
                // Thousands of scripts: each file's header and each license are read (and checked) once,
                // then reused until that file changes.
                var h = CachedHeader(f);
                if (h == null) continue;
                var (until, untilText) = CachedLicense(LicensePath(h));
                var forGood = finalKeys?.ContainsKey(h.Key) ?? false;
                out1.Add(new LibraryEntry { Path = f, Header = h, OfflineUntil = until, OfflineUntilText = untilText, UnlockedForGood = forGood });
            }
            return out1;
        }
    }

    /// <summary>One person's settings for one video of a locked script. offset_ms moves every axis in time;
    /// boost (percent, around the middle) and then low..high only change the stroke. Same maths as the site.</summary>
    public sealed class Adjust : object
    {
        public int OffsetMs { get; init; }
        public int Boost { get; init; } = 100;
        public int Low { get; init; }
        public int High { get; init; } = 100;
        public bool IsNone => OffsetMs == 0 && Boost == 100 && Low == 0 && High == 100;

        static int Int(JsonElement o, string name, int d, int min, int max) =>
            o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? Math.Clamp((int)Math.Round(v.GetDouble()), min, max) : d;

        public static Adjust From(JsonElement o) => new()
        {
            OffsetMs = Int(o, "offset_ms", 0, -5000, 5000), Boost = Int(o, "boost", 100, 50, 200),
            Low = Int(o, "low", 0, 0, 100), High = Int(o, "high", 100, 0, 100),
        };

        public int Pos(double pos)
        {
            var v = Math.Clamp(50 + (pos - 50) * Boost / 100.0, 0, 100);
            return (int)Math.Floor(Low + v * (High - Low) / 100.0 + 0.5);
        }

        /// <summary>A copy of the unlocked script with these settings, or the same object when there are none.</summary>
        public static UnlockedScript Apply(UnlockedScript script, IReadOnlyDictionary<string, Adjust> all)
        {
            if (all == null || all.Count == 0 || !all.TryGetValue($"{script.Header.ScriptId}:{script.Header.Item}", out var a) || a.IsNone)
                return script;
            // A file downloaded from the adjuster already has the settings in it.
            if (script.Header.Raw.TryGetProperty("adjusted", out _)) return script;
            var axes = new Dictionary<string, string>();
            foreach (var (axis, text) in script.Axes) axes[axis] = a.Change(text, axis == "main");
            return new UnlockedScript { Header = script.Header, Axes = axes };
        }

        string Change(string funscript, bool stroke)
        {
            System.Text.Json.Nodes.JsonNode root;
            try { root = System.Text.Json.Nodes.JsonNode.Parse(funscript); } catch (JsonException) { return funscript; }
            if (root?["actions"] is not System.Text.Json.Nodes.JsonArray acts) return funscript;
            var keep = new System.Text.Json.Nodes.JsonArray();
            foreach (var n in acts)
            {
                if (n is not System.Text.Json.Nodes.JsonObject o) continue;
                var at = (double)o["at"] + OffsetMs;
                if (at < 0) continue; // moved before the video starts
                var x = new System.Text.Json.Nodes.JsonObject { ["at"] = (long)Math.Floor(at + 0.5), ["pos"] = stroke ? Pos((double)o["pos"]) : (double)o["pos"] };
                foreach (var kv in o) if (kv.Key != "at" && kv.Key != "pos") x[kv.Key] = kv.Value?.DeepClone();
                keep.Add(x);
            }
            root["actions"] = keep;
            return root.ToJsonString();
        }
    }
}

// ===== Settings.cs =====
// Settings shared by the Paidscripts Helper and the player plugins, kept in
// the player data folder as settings.json. The helper writes it; plugins only read it.

namespace Paidscripts.Funlock
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Text;
    using System.Text.Json;
    using System.Text.Json.Serialization;

    public sealed class ScriptFolder : object
    {
        [JsonPropertyName("path")] public string Path { get; set; }
        /// <summary>Also look in every folder inside it.</summary>
        [JsonPropertyName("subfolders")] public bool Subfolders { get; set; } = true;
    }

    public sealed class SharedSettings : object
    {
        public const string DefaultSite = "https://paidscripts.fun";

        [JsonPropertyName("site_url")] public string SiteUrl { get; set; } = DefaultSite;
        /// <summary>"both", "stroke" or "multi": which locked files Sync fetches.</summary>
        [JsonPropertyName("want")] public string Want { get; set; } = "both";
        [JsonPropertyName("pass_days")] public int PassDays { get; set; } = 30;
        /// <summary>Folders where the user keeps locked files (besides next to the video and the library).</summary>
        [JsonPropertyName("script_folders")] public List<ScriptFolder> ScriptFolders { get; set; } = new();
        /// <summary>Where the helper app is, so a plugin can open it.</summary>
        [JsonPropertyName("helper_path")] public string HelperPath { get; set; }
        [JsonPropertyName("multifunplayer_path")] public string MultiFunPlayerPath { get; set; }
        /// <summary>"Help rank popular scripts": send play counts to the site on Sync. On unless the user turns it off.</summary>
        [JsonPropertyName("share_plays")] public bool SharePlays { get; set; } = true;

        // The Paidscripts drive (for players without a plugin) ------------------------------
        /// <summary>Video folders shown on the Paidscripts drive, with unlocked scripts next to the videos.</summary>
        [JsonPropertyName("drive_folders")] public List<string> DriveFolders { get; set; } = new();
        /// <summary>The drive letter, like "P". Empty picks the first free one from P down.</summary>
        [JsonPropertyName("drive_letter")] public string DriveLetter { get; set; } = "";
        /// <summary>The players allowed to read scripts on the drive (full paths to their .exe).</summary>
        [JsonPropertyName("drive_players")] public List<string> DrivePlayers { get; set; } = new();
        [JsonPropertyName("start_with_windows")] public bool StartWithWindows { get; set; }
        /// <summary>Where the helper window was when it last closed: x, y, width, height, and 1 if maximized. Empty the first time.</summary>
        [JsonPropertyName("helper_window")] public List<int> HelperWindow { get; set; } = new();

        // The Handy --------------------------------------------------------------------------
        /// <summary>The Handy's connection key (from the Handy app), for its online sync.</summary>
        [JsonPropertyName("handy_key")] public string HandyKey { get; set; } = "";
        /// <summary>Moves the script earlier (+) or later (-) than the video, in ms.</summary>
        [JsonPropertyName("handy_offset")] public int HandyOffset { get; set; }

        // Sorting scripts and their videos into folders (see FileSorter).
        /// <summary>The folder sorted scripts and videos go into.</summary>
        [JsonPropertyName("sort_root")] public string SortRoot { get; set; } = "";
        /// <summary>The folder levels in order: "@scripter", "@post", a tag group name such as "Studio" (the script's tag in that group), or "tag:Name" (a folder only when the script has that tag).</summary>
        [JsonPropertyName("sort_levels")] public List<string> SortLevels { get; set; } = new() { "@scripter", "@post" };
        /// <summary>When a script has nothing for a level: true puts it in "Unknown Studio", false leaves that level out.</summary>
        [JsonPropertyName("sort_unknown")] public bool SortUnknown { get; set; }
        /// <summary>Download folders the helper watches and sorts by itself.</summary>
        [JsonPropertyName("sort_watch")] public List<string> SortWatch { get; set; } = new();
        [JsonPropertyName("sort_auto")] public bool SortAuto { get; set; }
        /// <summary>Sorting workflows, tried in order: the first one that takes a script sorts it. Each has its own folder and layout.
        /// When empty, the older single settings above (sort_root, sort_levels, sort_unknown) are the one workflow.</summary>
        [JsonPropertyName("sort_workflows")] public List<SortWorkflow> SortWorkflows { get; set; } = new();
        /// <summary>The last stop: a folder for what no workflow can sort (no script or video partner, not on Paidscripts,
        /// no workflow takes it), in subfolders by reason. Empty means those files stay where they are. Used by manual sorts only.</summary>
        [JsonPropertyName("sort_leftovers")] public string SortLeftovers { get; set; } = "";

        /// <summary>Game tools: one shared copy of EDI and CubiLink for every modded game. Empty means the default
        /// (%LOCALAPPDATA%\Paidscripts\Tools). Game folders the person added on the Game tools page.</summary>
        [JsonPropertyName("tools_folder")] public string ToolsFolder { get; set; } = "";
        [JsonPropertyName("game_folders")] public List<string> GameFolders { get; set; } = new();

        /// <summary>The workflows, turning the older single settings into the first one if there are none yet.</summary>
        public List<SortWorkflow> EnsureWorkflows()
        {
            if (SortWorkflows.Count == 0)
                SortWorkflows.Add(new SortWorkflow { Name = "Everything", Root = SortRoot ?? "", Levels = (SortLevels ?? new List<string>()).ToList(), Unknown = SortUnknown });
            return SortWorkflows;
        }

        public static SharedSettings Load(string dataFolder)
        {
            var p = System.IO.Path.Combine(dataFolder, "settings.json");
            try
            {
                if (File.Exists(p))
                    return JsonSerializer.Deserialize<SharedSettings>(File.ReadAllText(p, Encoding.UTF8)) ?? new SharedSettings();
            }
            catch (Exception e) when (e is JsonException || e is IOException) { }
            return new SharedSettings();
        }

        public void Save(string dataFolder)
        {
            Directory.CreateDirectory(dataFolder);
            var p = System.IO.Path.Combine(dataFolder, "settings.json");
            File.WriteAllText(p, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        }
    }

    /// <summary>One way of sorting: which scripts it takes (by tags), where they go, and the folder layout there.</summary>
    public sealed class SortWorkflow : object
    {
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        [JsonPropertyName("root")] public string Root { get; set; } = "";
        /// <summary>The folder levels in order (see SharedSettings.SortLevels).</summary>
        [JsonPropertyName("levels")] public List<string> Levels { get; set; } = new() { "@scripter" };
        [JsonPropertyName("unknown")] public bool Unknown { get; set; }
        /// <summary>Takes only scripts with at least one of these tags. Empty: takes every script.</summary>
        [JsonPropertyName("only_tags")] public List<string> OnlyTags { get; set; } = new();
        /// <summary>Never takes scripts with any of these tags.</summary>
        [JsonPropertyName("not_tags")] public List<string> NotTags { get; set; } = new();
    }
}

// ===== PlayCounter.cs =====
// Counting plays for "Most played" on the site.
//
// A play counts when at least half of the script's moving parts have actually been played
// (long holds with no movement and the end after the last point do not count, and jumping
// ahead does not count). Plays wait in plays.json in the player data
// folder and go to the site with the next Sync, only while "Help rank popular scripts" is on.
// What is sent per play: the script, which video of the post, the day, and where it was seen.

namespace Paidscripts.Funlock
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.IO;
    using System.Linq;
    using System.Text;
    using System.Text.Json;
    using System.Text.Json.Serialization;
    using System.Threading;

    public sealed class PendingPlay : object
    {
        [JsonPropertyName("script_id")] public string ScriptId { get; set; }
        [JsonPropertyName("item")] public int Item { get; set; }
        /// <summary>The PC's local date when the half way mark was reached, yyyy-MM-dd.</summary>
        [JsonPropertyName("day")] public string Day { get; set; }
        /// <summary>"funlock" (played through a Paidscripts plugin) or "other" (a load seen from another player).</summary>
        [JsonPropertyName("source")] public string Source { get; set; }
    }

    /// <summary>The play count tag in a plain (not locked) .funscript from paidscripts.fun, when the
    /// scripter allowed play counting: a top-level "paidscripts": {"v": 1, "script_id": "...", "item": 0}.</summary>
    public sealed class PlayTag : object
    {
        /// <summary>Returns the post and video the tag names (as a header with script_id and item), or null.</summary>
        public static LockedHeader Read(string funscript)
        {
            if (string.IsNullOrEmpty(funscript) || funscript.IndexOf("\"paidscripts\"", StringComparison.Ordinal) < 0) return null;
            try
            {
                using var doc = JsonDocument.Parse(funscript);
                if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("paidscripts", out var tag) || tag.ValueKind != JsonValueKind.Object)
                    return null;
                if (!tag.TryGetProperty("script_id", out var sid) || sid.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(sid.GetString()))
                    return null;
                var item = tag.TryGetProperty("item", out var it) && it.TryGetInt32(out var n) ? n : 0;
                var raw = JsonSerializer.Serialize(new Dictionary<string, object> { ["script_id"] = sid.GetString(), ["item"] = item });
                return new LockedHeader { Raw = JsonDocument.Parse(raw).RootElement.Clone() };
            }
            catch (JsonException) { return null; }
        }
    }

    public sealed class PlayLog : object
    {
        static string FileOf(PlayerData data) => data.Sub("plays.json");

        /// <summary>Adds a play, once per script, video and day. A "funlock" play replaces an "other" one.</summary>
        public static void Record(PlayerData data, LockedHeader h, string source, DateTime? when = null)
        {
            if (string.IsNullOrEmpty(h?.ScriptId)) return;
            var day = (when ?? DateTime.Now).ToString("yyyy-MM-dd");
            Change(data, list =>
            {
                var have = list.FirstOrDefault(p => p.ScriptId == h.ScriptId && p.Item == h.Item && p.Day == day);
                if (have == null) list.Add(new PendingPlay { ScriptId = h.ScriptId, Item = h.Item, Day = day, Source = source });
                else if (source == "funlock") have.Source = "funlock";
                // Keep it small: the site only takes the last 30 days anyway.
                var oldest = DateTime.Now.AddDays(-30).ToString("yyyy-MM-dd");
                list.RemoveAll(p => string.CompareOrdinal(p.Day, oldest) < 0);
            });
        }

        public static List<PendingPlay> Pending(PlayerData data)
        {
            var result = new List<PendingPlay>();
            Change(data, list => result.AddRange(list), write: false);
            return result;
        }

        /// <summary>Takes plays out once the site has answered for them.</summary>
        public static void Remove(PlayerData data, IEnumerable<PendingPlay> sent)
        {
            var keys = sent.Select(p => (p.ScriptId, p.Item, p.Day, p.Source)).ToHashSet();
            Change(data, list => list.RemoveAll(p => keys.Contains((p.ScriptId, p.Item, p.Day, p.Source))));
        }

        // The plugin and the helper both use this file, so take turns.
        static void Change(PlayerData data, Action<List<PendingPlay>> change, bool write = true)
        {
            var path = FileOf(data);
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    Directory.CreateDirectory(data.Root);
                    using var fs = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    List<PendingPlay> list;
                    try
                    {
                        var text = new StreamReader(fs, Encoding.UTF8, false, 4096, leaveOpen: true).ReadToEnd();
                        list = string.IsNullOrWhiteSpace(text) ? new() : JsonSerializer.Deserialize<List<PendingPlay>>(text) ?? new();
                    }
                    catch (JsonException) { list = new(); }
                    change(list);
                    if (write)
                    {
                        fs.SetLength(0);
                        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(list));
                        fs.Write(bytes, 0, bytes.Length);
                    }
                    return;
                }
                catch (IOException) when (attempt < 20) { Thread.Sleep(50); }
            }
        }
    }

    /// <summary>Works out how much of the script has really been played. Feed it what the player reports.
    ///
    /// The script is split into one second steps. A step "has movement" if the stroke moves there.
    /// Holds where the position does not change for more than IdleSeconds, and everything before
    /// the first point and after the last one, do not count. A play is half of the steps with
    /// movement actually played through. Only normal playback counts: a jump ahead (a seek) moves
    /// past steps without playing them. Playing the same part twice counts once.
    /// If the player gives no positions, or the script has almost no movement, it falls back to
    /// time spent playing against half the video length.</summary>
    public sealed class PlayTimer : object
    {
        public const double IdleSeconds = 10;
        const double Slack = 1.5; // how far past "time played x speed" a position may move and still be normal playback

        readonly object _gate = new();
        readonly Stopwatch _clock = new(), _sinceLast = new();
        LockedHeader _script;
        bool[] _moving, _played;
        int _movingTotal, _playedCount;
        double _timePlayed, _duration, _speed = 1, _lastPos = -1;
        bool _playing, _counted;

        /// <summary>A new video or script: start again. script is null when no Paidscripts script is playing.
        /// stroke is the main axis funscript JSON, used to find where the script moves.</summary>
        public void Start(LockedHeader script, string stroke = null)
        {
            lock (_gate)
            {
                Bank();
                _script = script;
                _timePlayed = 0;
                _counted = false;
                _lastPos = -1;
                _moving = script == null ? null : MovingSeconds(stroke);
                _movingTotal = _moving?.Count(x => x) ?? 0;
                if (_movingTotal < 10) _moving = null; // too little to go by: use the time instead
                _played = _moving == null ? null : new bool[_moving.Length];
                _playedCount = 0;
            }
        }

        /// <summary>Which one second steps of the script have movement.</summary>
        public static bool[] MovingSeconds(string funscript)
        {
            if (string.IsNullOrEmpty(funscript)) return null;
            try
            {
                using var doc = JsonDocument.Parse(funscript);
                if (!doc.RootElement.TryGetProperty("actions", out var arr) || arr.ValueKind != JsonValueKind.Array) return null;
                var pts = new List<(double t, double pos)>();
                foreach (var a in arr.EnumerateArray())
                    if (a.TryGetProperty("at", out var at) && a.TryGetProperty("pos", out var pos) && at.TryGetDouble(out var t) && pos.TryGetDouble(out var p))
                        pts.Add((t / 1000.0, p));
                if (pts.Count < 2) return null;
                pts.Sort((x, y) => x.t.CompareTo(y.t));
                var end = (int)Math.Ceiling(pts[^1].t) + 1;
                if (end <= 0 || end > 24 * 3600) return null;
                var moving = new bool[end];
                for (var i = 1; i < pts.Count; i++)
                {
                    var (t0, p0) = pts[i - 1];
                    var (t1, p1) = pts[i];
                    if (t1 <= t0) continue;
                    if (Math.Abs(p1 - p0) < 1 && t1 - t0 > IdleSeconds) continue; // a long hold: no movement
                    for (var sec = Math.Max(0, (int)Math.Floor(t0)); sec < Math.Min(end, (int)Math.Ceiling(t1)); sec++)
                        moving[sec] = true;
                }
                return moving;
            }
            catch (JsonException) { return null; }
        }

        public void Duration(TimeSpan d) { lock (_gate) _duration = d.TotalSeconds; }
        public void Speed(double s) { lock (_gate) { Bank(); _speed = s > 0 ? s : 1; } }
        public void Playing(bool on) { lock (_gate) { Bank(); _playing = on; if (on) { _clock.Restart(); _sinceLast.Restart(); } } }

        /// <summary>The player says where the video is now.</summary>
        public void Position(TimeSpan position)
        {
            lock (_gate)
            {
                var pos = position.TotalSeconds;
                if (_playing && _played != null && _lastPos >= 0)
                {
                    var step = pos - _lastPos;
                    var allowed = _sinceLast.Elapsed.TotalSeconds * _speed + Slack;
                    if (step > 0 && step <= allowed) Mark(_lastPos, pos);
                }
                _lastPos = pos;
                _sinceLast.Restart();
            }
        }

        void Mark(double from, double to)
        {
            for (var sec = Math.Max(0, (int)Math.Floor(from)); sec <= Math.Min(_played.Length - 1, (int)Math.Floor(to)); sec++)
                if (_moving[sec] && !_played[sec]) { _played[sec] = true; _playedCount++; }
        }

        /// <summary>Called often (on every position update). Returns the script the first time it
        /// counts as played, otherwise null.</summary>
        public LockedHeader Check()
        {
            lock (_gate)
            {
                Bank();
                if (_counted || _script == null) return null;
                var done = _played != null
                    ? _playedCount * 2 >= _movingTotal
                    : _duration >= 1 && _timePlayed >= _duration / 2;
                if (!done) return null;
                _counted = true;
                return _script;
            }
        }

        /// <summary>How far along it is, 0 to 1 (for showing, and for tests).</summary>
        public double Progress
        {
            get
            {
                lock (_gate)
                {
                    Bank();
                    if (_played != null) return (double)_playedCount / _movingTotal;
                    return _duration >= 1 ? Math.Min(1, _timePlayed / (_duration / 2) / 2) : 0;
                }
            }
        }

        void Bank()
        {
            if (_playing && _clock.IsRunning)
            {
                // Long gaps (the PC slept) do not count.
                var s = _clock.Elapsed.TotalSeconds;
                if (s < 30) _timePlayed += s * _speed;
                _clock.Restart();
            }
        }
    }
}

// ===== SiteClient.cs =====
// Talking to the paidscripts.fun player API (site/src/index.js, /api/player/...).
// Only signing in and syncing need the internet. Playing never does.

namespace Paidscripts.Funlock
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Net.Http;
    using System.Text;
    using System.Text.Json;
    using System.Threading;
    using System.Threading.Tasks;

    public sealed class SyncResult : object
    {
        public int Licenses { get; set; }
        public List<string> Files { get; } = new();
        public List<string> Problems { get; } = new();
        /// <summary>Plays the site counted from what was sent with this Sync.</summary>
        public int PlaysSent { get; set; }
    }

    public sealed partial class SiteClient : object
    {
        static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

        public string BaseUrl { get; }
        readonly PlayerData _data;

        public SiteClient(string baseUrl, PlayerData data)
        {
            BaseUrl = (baseUrl ?? "").Trim().TrimEnd('/');
            _data = data;
        }

        async Task<string> Send(HttpMethod method, string path, object body, CancellationToken ct)
        {
            using var req = new HttpRequestMessage(method, BaseUrl + path);
            if (body != null)
                req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            HttpResponseMessage res;
            try { res = await Http.SendAsync(req, ct); }
            catch (HttpRequestException) { throw new LockError($"Could not reach {BaseUrl}. Check the internet connection and the site address."); }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested) { throw new LockError($"{BaseUrl} took too long to answer."); }
            using (res)
            {
                var text = await res.Content.ReadAsStringAsync(ct);
                if (!res.IsSuccessStatusCode)
                {
                    string msg = null, code = null;
                    try { msg = JsonDocument.Parse(text).RootElement.GetProperty("error").GetString(); } catch { }
                    try { code = JsonDocument.Parse(text).RootElement.GetProperty("code").GetString(); } catch { }
                    var status = (int)res.StatusCode;
                    // The site refused this device's pass: it was signed out on the website, is no longer valid,
                    // or the account is banned. Treat this PC as signed out (licenses stay, but nothing opens
                    // without a pass), so players stop and the helper asks to sign in again.
                    var sentPass = body is IDictionary<string, object> d && d.ContainsKey("pass");
                    if (sentPass && (status == 401 || (status == 403 && code == "banned")))
                    {
                        var note = code == "banned" ? (msg ?? "This account is banned from Paidscripts.") : "This PC was signed out. Please sign in again.";
                        _data.DropPass(note);
                        throw new LockError(msg ?? note) { Status = status, Code = code, SignedOut = true };
                    }
                    throw new LockError(msg ?? $"The site said {status} {res.ReasonPhrase}.") { Status = status, Code = code };
                }
                return text;
            }
        }

        /// <summary>Fetches the site's public key. The first time, the player keeps it; after that
        /// a different key is refused, so a fake site cannot swap it.</summary>
        public async Task EnsureServerKey(CancellationToken ct = default)
        {
            var text = await Send(HttpMethod.Get, "/api/player/public-key", null, ct);
            var key = JsonDocument.Parse(text).RootElement.GetProperty("server_public_key").GetString();
            if (_data.ServerPublicHex == null)
                _data.SetServerPublicKey(key);
            else if (!string.Equals(_data.ServerPublicHex, key, StringComparison.OrdinalIgnoreCase))
                throw new LockError("This site's key is not the one this player knows. If you changed sites on purpose, pick a new player data folder.");
        }

        /// <summary>Test mode: the site's pretend EroScripts sign-in takes a username.
        /// The real EroScripts User API Key sign-in plugs in here once it is switched on.</summary>
        public async Task<PassInfo> SignInTestMode(string username, int days, CancellationToken ct = default)
        {
            await EnsureServerKey(ct);
            var text = await Send(HttpMethod.Post, "/api/player/sign-in",
                new Dictionary<string, object> { ["device"] = _data.DevicePublicHex, ["days"] = days, ["username"] = username }, ct);
            _data.SavePass(text);
            _data.Forget();
            return _data.CurrentPass();
        }

        /// <summary>True while the site is in test mode (pretend EroScripts sign-in by name).</summary>
        public async Task<bool> IsTestMode(CancellationToken ct = default)
        {
            var text = await Send(HttpMethod.Get, "/api/me", null, ct);
            return JsonDocument.Parse(text).RootElement.TryGetProperty("mock", out var m) && m.ValueKind == JsonValueKind.True;
        }

        /// <summary>Sign in with your Paidscripts account, using a pairing code. The site gives a
        /// short code; showCode gets it and the address to type it at (which can be opened in the browser). The
        /// person types it while signed in on the website, and this waits for the pass (up to 10 minutes).</summary>
        public async Task<PassInfo> SignInWithCode(int days, string app, Action<string, string> showCode, CancellationToken ct = default)
        {
            await EnsureServerKey(ct);
            var start = JsonDocument.Parse(await Send(HttpMethod.Post, "/api/player/pair/start",
                new Dictionary<string, object> { ["device"] = _data.DevicePublicHex, ["days"] = days, ["app"] = app }, ct)).RootElement;
            var poll = start.GetProperty("poll").GetString();
            showCode(start.GetProperty("code").GetString(), start.GetProperty("link").GetString());
            var until = DateTime.UtcNow.AddSeconds(start.TryGetProperty("expires_in", out var e) ? e.GetInt32() : 600);
            while (DateTime.UtcNow < until)
            {
                await Task.Delay(3000, ct);
                var text = await Send(HttpMethod.Post, "/api/player/pair/poll", new Dictionary<string, object> { ["poll"] = poll }, ct);
                if (JsonDocument.Parse(text).RootElement.TryGetProperty("waiting", out _)) continue;
                _data.SavePass(text);
                _data.Forget();
                return _data.CurrentPass();
            }
            throw new LockError("The code ran out before it was typed in. Click Sign in to get a new one.");
        }

        /// <summary>Gets fresh licenses for everything the account has, and any locked files not here yet.
        /// want: "both", "stroke" or "multi".</summary>
        public async Task<SyncResult> Sync(string want = "both", CancellationToken ct = default)
        {
            var pass = _data.CurrentPass();
            var passObj = JsonDocument.Parse(pass.RawJson).RootElement;
            var text = await Send(HttpMethod.Post, "/api/player/licenses", new Dictionary<string, object> { ["pass"] = passObj, ["formats"] = LockedFile.ReadableVersions }, ct);
            var result = new SyncResult();
            var answer = JsonDocument.Parse(text).RootElement;
            // The person's own adjustments (timing, strength, range) from the site's adjuster page.
            if (answer.TryGetProperty("adjustments", out var adj)) _data.SaveAdjustments(adj);
            foreach (var entry in answer.GetProperty("licenses").EnumerateArray())
            {
                var lic = entry.GetProperty("license");
                _data.SaveLicense(lic);
                result.Licenses++;
                var sid = lic.GetProperty("script_id").GetString();
                if (!entry.TryGetProperty("videos", out var videos)) continue;
                foreach (var v in videos.EnumerateArray())
                {
                    var sets = new List<string>();
                    foreach (var s in v.GetProperty("sets").EnumerateArray()) sets.Add(s.GetString());
                    var pick = want == "stroke" ? new List<string> { "stroke" }
                             : want == "multi" ? new List<string> { sets.Contains("multi") ? "multi" : "stroke" }
                             : sets;
                    var stem = PlayerData.Stem(v.GetProperty("file_name").GetString());
                    // When the site moves a script to a newer format this player reads, the copy here is
                    // fetched again in that format (same purchase, nothing to buy again).
                    var format = v.TryGetProperty("format", out var fv) && fv.TryGetInt32(out var fi) && Array.IndexOf(LockedFile.ReadableVersions, fi) >= 0 ? fi : 0;
                    foreach (var set in pick)
                    {
                        var dest = _data.Sub("library", stem + (set == "multi" ? LockedFile.MultiExtension : LockedFile.Extension));
                        if (System.IO.File.Exists(dest) && SameCopy(dest, sid, lic.GetProperty("serial").GetString(), format))
                            continue;
                        try
                        {
                            var file = await Send(HttpMethod.Post, "/api/player/file", new Dictionary<string, object>
                            { ["pass"] = passObj, ["script_id"] = sid, ["item"] = v.GetProperty("item").GetInt32(), ["set"] = set, ["formats"] = LockedFile.ReadableVersions }, ct);
                            result.Files.Add(_data.SaveLocked(file));
                        }
                        catch (LockError e) when (!e.SignedOut) { result.Problems.Add($"{v.GetProperty("title").GetString()}: {e.Message}"); }
                    }
                }
            }
            _data.Forget();
            result.PlaysSent = await SendPlays(passObj, ct);
            return result;
        }

        /// <summary>Sends waiting play counts, if "Help rank popular scripts" is on. Never fails a Sync:
        /// if the site cannot take them now, they wait for next time.</summary>
        public async Task<int> SendPlays(JsonElement? pass = null, CancellationToken ct = default)
        {
            try
            {
                if (!SharedSettings.Load(_data.Root).SharePlays) return 0;
                var plays = PlayLog.Pending(_data);
                if (plays.Count == 0) return 0;
                var passObj = pass ?? JsonDocument.Parse(_data.CurrentPass().RawJson).RootElement;
                var text = await Send(HttpMethod.Post, "/api/player/plays", new Dictionary<string, object> { ["pass"] = passObj, ["plays"] = plays }, ct);
                // The site answered for the whole batch (counted or skipped), so none of them need sending again.
                PlayLog.Remove(_data, plays);
                try { return JsonDocument.Parse(text).RootElement.GetProperty("counted").GetInt32(); } catch { return 0; }
            }
            catch (LockError) { return 0; }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { return 0; }
        }

        static bool SameCopy(string path, string scriptId, string serial, int format = 0)
        {
            try
            {
                var f = LockedFile.Load(path);
                var h = f.Header;
                return h.ScriptId == scriptId && h.Serial == serial && (format == 0 || f.FormatVersion == format);
            }
            catch (LockError) { return false; }
        }

        /// <summary>What the site says is the newest helper and plugin, or null if it does not say (or cannot be reached).
        /// Never throws: an update check must not get in the way of playing.</summary>
        public async Task<LatestVersions> Latest(CancellationToken ct = default)
        {
            try
            {
                var j = JsonDocument.Parse(await Send(HttpMethod.Get, "/api/player/version", null, ct)).RootElement;
                var r = new LatestVersions
                {
                    Helper = j.TryGetProperty("helper", out var h) ? h.GetString() : null,
                    Plugin = j.TryGetProperty("plugin", out var p) && p.TryGetInt32(out var pi) ? pi : 0,
                    Download = j.TryGetProperty("download", out var d) ? d.GetString() : null,
                    Note = j.TryGetProperty("note", out var n) ? n.GetString() : null,
                };
                // Only ever send people to the site itself for a download.
                if (r.Download != null && !(Uri.TryCreate(r.Download, UriKind.Absolute, out var u) && Uri.TryCreate(BaseUrl, UriKind.Absolute, out var b)
                    && u.Scheme == b.Scheme && string.Equals(u.Host, b.Host, StringComparison.OrdinalIgnoreCase)))
                    r.Download = null;
                return r;
            }
            catch { return null; }
        }

        // ---- Asking for players that are not supported yet (everyone sees the list and can upvote)

        internal JsonElement? PassOrNull()
        {
            try { return JsonDocument.Parse(_data.CurrentPass().RawJson).RootElement; } catch (LockError) { return null; }
        }

        /// <summary>Everyone's player requests, most wanted first. Works signed out too (then nothing shows as voted).</summary>
        public async Task<List<PlayerRequest>> PlayerRequests(CancellationToken ct = default)
        {
            var pass = PassOrNull();
            var q = pass == null ? "" : "?pass=" + Uri.EscapeDataString(pass.Value.GetRawText());
            var j = JsonDocument.Parse(await Send(HttpMethod.Get, "/api/player/requests" + q, null, ct)).RootElement;
            var list = new List<PlayerRequest>();
            foreach (var r in j.GetProperty("requests").EnumerateArray()) list.Add(PlayerRequest.From(r));
            return list;
        }

        /// <summary>Asks for a player. If someone already asked for it, this adds a vote to theirs.</summary>
        public async Task<PlayerRequest> AskForPlayer(string name, string url, CancellationToken ct = default)
        {
            var pass = PassOrNull() ?? throw new LockError("Sign in first, so each person counts once.");
            var j = JsonDocument.Parse(await Send(HttpMethod.Post, "/api/player/requests",
                new Dictionary<string, object> { ["pass"] = pass, ["name"] = name, ["url"] = url ?? "" }, ct)).RootElement;
            return PlayerRequest.From(j.GetProperty("request"));
        }

        public async Task<PlayerRequest> VoteForPlayer(int id, bool vote, CancellationToken ct = default)
        {
            var pass = PassOrNull() ?? throw new LockError("Sign in first, so each person counts once.");
            var j = JsonDocument.Parse(await Send(HttpMethod.Post, "/api/player/requests/vote",
                new Dictionary<string, object> { ["pass"] = pass, ["id"] = id, ["vote"] = vote }, ct)).RootElement;
            return PlayerRequest.From(j.GetProperty("request"));
        }

        public async Task SignOut(CancellationToken ct = default)
        {
            if (_data.HasPass)
            {
                try
                {
                    var raw = System.IO.File.ReadAllText(_data.Sub("pass.json"));
                    await Send(HttpMethod.Post, "/api/player/sign-out", new Dictionary<string, object> { ["pass"] = JsonDocument.Parse(raw).RootElement }, ct);
                }
                catch (LockError) { }
            }
            _data.SignOutLocally();
        }
    }

    public sealed class LatestVersions : object
    {
        public string Helper;   // e.g. "0.4.0"
        public int Plugin;      // MultiFunPlayer plugin version
        public string Download; // on the site only
        public string Note;     // one plain line about what is new

        public bool HelperIsNewerThan(string current) =>
            Version.TryParse(Helper ?? "", out var a) && Version.TryParse(current ?? "", out var b) && a > b;
    }

    public sealed class PlayerRequest : object
    {
        public int Id;
        public string Name, Url, Status, AddedNote;
        public int Votes;
        public bool Mine;
        public bool Added => Status == "added";

        public static PlayerRequest From(JsonElement r) => new()
        {
            Id = r.GetProperty("id").GetInt32(),
            Name = r.GetProperty("name").GetString(),
            Url = r.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null,
            Votes = r.TryGetProperty("votes", out var v) && v.TryGetInt32(out var vi) ? vi : 0,
            Status = r.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : "open",
            AddedNote = r.TryGetProperty("added_note", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null,
            Mine = r.TryGetProperty("mine", out var m) && m.ValueKind == JsonValueKind.True,
        };

        /// <summary>Only plain web links are ever opened.</summary>
        public string SafeUrl => Uri.TryCreate(Url ?? "", UriKind.Absolute, out var x) && (x.Scheme == "https" || x.Scheme == "http") ? x.AbsoluteUri : null;
    }
}

// ---------------------------------------------------------------------------
// The MultiFunPlayer plugin itself.
//
// When a video is picked, MultiFunPlayer looks for scripts as usual. Right
// after that, this plugin looks for "<video name>.multi.funlock" or
// "<video name>.funlock" next to the video, then in the Paidscripts library
// and any extra folders picked in the Paidscripts Helper. If it finds one, it
// unlocks every axis in memory and hands them to MultiFunPlayer. Nothing open
// is ever written to disk.
//
// Signing in happens only in the Paidscripts Helper. This plugin reads the
// pass and licenses the helper keeps, and notices by itself when they change.
//
// Written for the plugin system of MultiFunPlayer's releases (1.29 and newer):
// one class extends AsyncPluginBase, its settings and panel live in a class
// that extends PluginSettingsBase, and this file brings its own usings
// (MultiFunPlayer adds none).
// ---------------------------------------------------------------------------

namespace Paidscripts.MultiFunPlayerPlugin
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;
    using MultiFunPlayer.Common;
    using MultiFunPlayer.MediaSource.MediaResource;
    using MultiFunPlayer.Plugin;
    using MultiFunPlayer.Script;
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    using Paidscripts.Funlock;
    using Stylet;

    /// <summary>The plugin. MultiFunPlayer makes a new one each time the plugin is started.</summary>
    public class PaidscriptsPlugin : AsyncPluginBase
    {
        public const int PluginVersion = 14; // plugin-version: 14

        readonly PaidscriptsSettings _settings;
        readonly PlayTimer _plays = new();
        string _playSource = "funlock";
        int _generation;
        MediaResourceInfo _lastMedia;
        CancellationToken _token;

        public PaidscriptsPlugin(PaidscriptsSettings settings) { _settings = settings; }

        protected override async Task ExecuteAsync(CancellationToken cancellationToken)
        {
            _token = cancellationToken;
            RegisterAction("Paidscripts::Sync", () => { _ = _settings.SyncAsync(cancellationToken); });
            RegisterAction("Paidscripts::ReloadScripts", ReloadCurrent);
            RegisterAction("Paidscripts::OpenHelper", _settings.OpenHelper);
            _settings.Running = this;
            // Tells the Paidscripts Helper the plugin is running, so its Players list shows "Working".
            // Only a time is written, nothing about scripts.
            using var alive = new System.Threading.Timer(_ => _settings.Heartbeat(true), null, 0, 30_000);
            _settings.SetStatus("Running. Pick a video. Locked scripts next to it, in your library or in your script folders, open by themselves.", false);
            try { await base.ExecuteAsync(cancellationToken); }
            finally
            {
                if (ReferenceEquals(_settings.Running, this)) _settings.Running = null;
                _settings.Heartbeat(false);
                _settings.SetStatus("Stopped. Press Start (or turn on start with MultiFunPlayer) so locked scripts open.", false);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (ReferenceEquals(_settings.Running, this)) _settings.Running = null;
            try
            {
                UnregisterAction("Paidscripts::Sync");
                UnregisterAction("Paidscripts::ReloadScripts");
                UnregisterAction("Paidscripts::OpenHelper");
            }
            catch { }
            base.Dispose(disposing);
        }

        // Playing ---------------------------------------------------------------------

        protected override void HandleMessage(PostScriptSearchMessage message)
        {
            _lastMedia = message.MediaResource;
            Unlock(message.MediaResource, message);
        }

        /// <summary>Opens the locked script for the video that is already loaded again (after Sync, sign-in or "Reload scripts").</summary>
        internal void ReloadCurrent()
        {
            var media = _lastMedia;
            if (media == null)
                _settings.SetStatus("No video is loaded yet.", false);
            else
                Unlock(media, null);
        }

        void Unlock(MediaResourceInfo media, PostScriptSearchMessage search)
        {
            if (media == null)
                return;
            var gen = Interlocked.Increment(ref _generation);
            _plays.Start(null);
            var data = _settings.Data;
            try
            {
                var path = data.FindForVideo(media.Name, media.IsFile ? media.Source : null, _settings.Shared.ScriptFolders);
                if (path == null)
                {
                    if (search != null)
                        WatchTaggedScript(search);
                    return;
                }
                var unlocked = data.Open(path);
                var scripts = ToResources(unlocked, path, out var skipped);
                if (gen != Volatile.Read(ref _generation) || scripts.Count == 0)
                    return;
                PublishMessage(new ChangeScriptMessage(scripts));
                _playSource = "funlock";
                _plays.Start(unlocked.Header, unlocked.Axes.TryGetValue("main", out var stroke) ? stroke : null);
                var axes = string.Join(", ", scripts.Keys.Select(a => a.Name));
                _settings.SetStatus($"Playing '{unlocked.Header.Title}' from memory ({axes})."
                    + (skipped.Count > 0 ? $" Not used by your device settings: {string.Join(", ", skipped)}." : ""), false);
            }
            catch (LockError e)
            {
                _settings.SetStatus(e.Message + (data.HasPass ? "" : " Open the Paidscripts Helper to sign in."), true);
            }
            catch (Exception e)
            {
                _settings.SetStatus("Could not open the locked script: " + e.Message, true);
            }
        }

        // Counting plays (half of the script's moving parts actually played = one play) --

        protected override void HandleMessage(MediaPlayingChangedMessage message) { _plays.Playing(message.IsPlaying); CheckPlay(); }
        protected override void HandleMessage(MediaDurationChangedMessage message) { if (message.Duration is TimeSpan d) _plays.Duration(d); }
        protected override void HandleMessage(MediaSpeedChangedMessage message) => _plays.Speed(message.Speed);
        protected override void HandleMessage(MediaPositionChangedMessage message) { if (message.Position is TimeSpan p) { _plays.Position(p); CheckPlay(); } }
        protected override void HandleMessage(MediaPathChangedMessage message)
        {
            if (message.Path != null) return;
            _lastMedia = null;
            _plays.Start(null);
        }

        /// <summary>A normal .funscript from paidscripts.fun (not locked) whose scripter allowed play counting
        /// carries a small "paidscripts" tag. Count those the same way.</summary>
        void WatchTaggedScript(PostScriptSearchMessage message)
        {
            try
            {
                if (!_settings.Shared.SharePlays || message.Scripts == null) return;
                var stroke = AxisFor("*") ?? AxisFor("stroke");
                var res = stroke != null && message.Scripts.TryGetValue(stroke, out var r) ? r : message.Scripts.Values.FirstOrDefault();
                if (res?.Source == null || res.Name == null) return;
                var file = new System.IO.FileInfo(System.IO.Path.Combine(res.Source, res.Name));
                if (!file.Exists || file.Length > 64L * 1024 * 1024) return;
                var text = System.IO.File.ReadAllText(file.FullName);
                var tag = PlayTag.Read(text);
                if (tag == null) return;
                _playSource = "tagged";
                _plays.Start(tag, text);
            }
            catch { }
        }

        void CheckPlay()
        {
            var played = _plays.Check();
            if (played == null) return;
            try
            {
                var shared = _settings.Shared;
                if (!shared.SharePlays) return; // "Help rank popular scripts" is off: nothing is kept or sent
                var data = _settings.Data;
                PlayLog.Record(data, played, _playSource);
                var token = _token;
                if (data.HasPass)
                    _ = Task.Run(async () =>
                    {
                        try { await new SiteClient(shared.SiteUrl, data).SendPlays(null, token); }
                        catch { }
                    });
            }
            catch { }
        }

        static DeviceAxis AxisFor(string funscriptName) =>
            DeviceAxis.All.FirstOrDefault(a => a.FunscriptNames.Any(n => string.Equals(n, funscriptName, StringComparison.OrdinalIgnoreCase)))
            ?? DeviceAxis.All.FirstOrDefault(a => string.Equals(a.Name, funscriptName, StringComparison.OrdinalIgnoreCase));

        static Dictionary<DeviceAxis, IScriptResource> ToResources(UnlockedScript unlocked, string path, out List<string> skipped)
        {
            var result = new Dictionary<DeviceAxis, IScriptResource>();
            skipped = new List<string>();
            var stem = PlayerData.Stem(unlocked.Header.FileName ?? System.IO.Path.GetFileName(path));
            var source = System.IO.Path.GetDirectoryName(path);
            foreach (var (axisName, json) in unlocked.Axes.OrderBy(a => a.Key == "main" ? 0 : 1))
            {
                var name = axisName == "main" ? $"{stem}.funscript" : $"{stem}.{axisName}.funscript";
                var read = FunscriptReader.Default.FromText(name + " (Paidscripts)", source, json);
                if (!read.IsSuccess)
                    continue;
                if (read.IsMultiAxis)
                {
                    foreach (var (axis, res) in read.Resources)
                        result.TryAdd(axis, res);
                    continue;
                }
                var target = axisName == "main" ? AxisFor("*") ?? AxisFor("stroke") : AxisFor(axisName);
                if (target == null || !result.TryAdd(target, read.Resource))
                    skipped.Add(axisName);
            }
            return result;
        }
    }

    /// <summary>The plugin's saved setting and its panel in MultiFunPlayer's Plugins tab.
    /// This one object lives as long as the plugin file is loaded, also while the plugin is stopped.</summary>
    [JsonObject(MemberSerialization.OptIn)]
    public class PaidscriptsSettings : PluginSettingsBase
    {
        /// <summary>Empty means the usual place, the same one the Paidscripts Helper uses.</summary>
        [JsonProperty] public string DataFolder { get; set; } = "";

        /// <summary>Press play for the user when MultiFunPlayer opens (AIR 2026-12-02). On unless turned off in the panel.</summary>
        [JsonProperty] public bool AutoStart { get; set; } = true;

        internal PaidscriptsPlugin Running { get; set; }

        readonly object _gate = new();
        PlayerData _data;
        System.IO.FileSystemWatcher _watcher;
        System.Threading.Timer _debounce;
        string _status = "Press Start so locked scripts open. Then pick a video.";
        bool _statusIsProblem;

        System.Windows.Controls.TextBlock _statusText, _passText;
        System.Windows.Controls.ListBox _list;

        string Folder => string.IsNullOrWhiteSpace(DataFolder) ? PlayerData.DefaultFolder : DataFolder.Trim();

        internal PlayerData Data
        {
            get
            {
                lock (_gate)
                {
                    if (_data == null)
                    {
                        _data = new PlayerData(Folder);
                        Watch(_data.Root);
                    }
                    return _data;
                }
            }
        }

        internal SharedSettings Shared => SharedSettings.Load(Data.Root);

        public override void HandleSettings(JObject settings, SettingsAction action)
        {
            base.HandleSettings(settings, action);
            if (action == SettingsAction.Loading)
            {
                _settingsLoaded = true;
                Execute.OnUIThread(() => { if (_autoStartBox != null) _autoStartBox.IsChecked = AutoStart; });
                lock (_gate)
                {
                    _watcher?.Dispose();
                    _watcher = null;
                    _data = null;
                }
                Execute.OnUIThread(RefreshView);
            }
        }

        // When the helper signs in, syncs or signs out, reload by ourselves.
        void Watch(string root)
        {
            try
            {
                _watcher?.Dispose();
                _watcher = new System.IO.FileSystemWatcher(root) { IncludeSubdirectories = true, EnableRaisingEvents = true };
                System.IO.FileSystemEventHandler changed = (_, e) =>
                {
                    var name = e.Name ?? "";
                    if (name == "pass.json" || name.StartsWith("licenses") || name.StartsWith("library") || name.EndsWith("final-unlock.json") || name == "settings.json")
                        (_debounce ??= new System.Threading.Timer(_ => OnDataChanged())).Change(800, System.Threading.Timeout.Infinite);
                };
                _watcher.Changed += changed;
                _watcher.Created += changed;
                _watcher.Deleted += changed;
            }
            catch { }
        }

        // Starting by itself -----------------------------------------------------------
        // MultiFunPlayer never starts plugins by itself and has no setting for it. Its plug list keeps one
        // "container" per plugin file with a public Start(), the same one its play button calls. Once this
        // file is compiled and its settings are loaded, find our own container (the one showing this panel)
        // and call Start() once. Only ever touches our own plugin. If MultiFunPlayer changes inside,
        // nothing breaks: the plugin just waits for the play button like before.

        bool _settingsLoaded, _autoStartDone;
        System.Threading.Timer _autoStartTimer;
        System.Windows.UIElement _view;
        System.Windows.Controls.CheckBox _autoStartBox;
        int _autoStartTries;

        void BeginAutoStart()
        {
            _autoStartTimer = new System.Threading.Timer(_ => Execute.OnUIThread(TryAutoStart), null, 500, 500);
        }

        void TryAutoStart()
        {
            if (_autoStartDone) return;
            if (++_autoStartTries > 240) { StopAutoStart(); return; } // gave up after about 2 minutes
            if (!_settingsLoaded) return;
            if (!AutoStart) { StopAutoStart(); return; }
            try
            {
                var root = System.Windows.Application.Current?.MainWindow?.DataContext;
                var plugins = root?.GetType().GetProperty("Plugin")?.GetValue(root);
                var containers = plugins?.GetType().GetProperty("Containers")?.GetValue(plugins) as System.Collections.IEnumerable;
                if (containers == null) return;
                foreach (var pair in containers)
                {
                    var container = pair?.GetType().GetProperty("Value")?.GetValue(pair);
                    var type = container?.GetType();
                    if (type == null || !ReferenceEquals(type.GetProperty("SettingsView")?.GetValue(container), _view)) continue;
                    var state = type.GetProperty("State")?.GetValue(container)?.ToString();
                    if (state == "Compiling") return;                 // not ready yet, try again shortly
                    if (state == "Idle" && type.GetProperty("CanStart")?.GetValue(container) is true)
                        type.GetMethod("Start", Type.EmptyTypes)?.Invoke(container, null);
                    StopAutoStart();                                  // started, or the user already did something: done
                    return;
                }
            }
            catch { StopAutoStart(); }
        }

        void StopAutoStart()
        {
            _autoStartDone = true;
            _autoStartTimer?.Dispose();
            _autoStartTimer = null;
        }

        /// <summary>players\multifunplayer.alive in the data folder holds the time the plugin last said it is running.</summary>
        internal void Heartbeat(bool running)
        {
            try
            {
                var dir = System.IO.Path.Combine(Data.Root, "players");
                var file = System.IO.Path.Combine(dir, "multifunplayer.alive");
                if (running)
                {
                    System.IO.Directory.CreateDirectory(dir);
                    System.IO.File.WriteAllText(file, DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString());
                }
                else if (System.IO.File.Exists(file))
                    System.IO.File.Delete(file);
            }
            catch { }
        }

        void OnDataChanged()
        {
            try { Data.Forget(); } catch { }
            Execute.OnUIThread(RefreshView);
            Running?.ReloadCurrent();
        }

        void Reload()
        {
            var plugin = Running;
            if (plugin == null)
                SetStatus("The plugin is stopped. Press Start first.", true);
            else
                plugin.ReloadCurrent();
        }

        // Syncing (uses the helper's sign-in) -----------------------------------------

        internal async Task SyncAsync(CancellationToken token)
        {
            SetStatus("Syncing...", false);
            try
            {
                var s = Shared;
                var r = await new SiteClient(s.SiteUrl, Data).Sync(s.Want, token);
                SetStatus($"Synced {r.Licenses} script(s), {r.Files.Count} new locked file(s)."
                    + (r.Problems.Count > 0 ? " Problems: " + string.Join(" ", r.Problems) : ""), r.Problems.Count > 0);
                Running?.ReloadCurrent();
            }
            catch (LockError e) { SetStatus(e.Message + (Data.HasPass ? "" : " Open the Paidscripts Helper to sign in."), true); }
            catch (Exception e) { SetStatus("Something went wrong: " + e.Message, true); }
            Execute.OnUIThread(RefreshView);
        }

        internal void OpenHelper()
        {
            var exe = Shared.HelperPath;
            try
            {
                if (!string.IsNullOrEmpty(exe) && System.IO.File.Exists(exe))
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = true });
                else
                    SetStatus("The Paidscripts Helper is not on this PC yet (or it moved). Download it from the site and open it once.", true);
            }
            catch (Exception e) { SetStatus("Could not open the Paidscripts Helper: " + e.Message, true); }
        }

        // The panel -------------------------------------------------------------------

        internal void SetStatus(string text, bool problem)
        {
            _status = text;
            _statusIsProblem = problem;
            Execute.OnUIThread(() =>
            {
                if (_statusText == null) return;
                _statusText.Text = _status;
                if (_statusIsProblem) _statusText.Foreground = System.Windows.Media.Brushes.IndianRed;
                else _statusText.ClearValue(System.Windows.Controls.TextBlock.ForegroundProperty);
            });
        }

        public override System.Windows.UIElement CreateView()
        {
            System.Windows.Controls.Button Button(string text, Action onClick)
            {
                var b = new System.Windows.Controls.Button { Content = text, Margin = new System.Windows.Thickness(0, 0, 8, 8) };
                b.Click += (_, _) => onClick();
                return b;
            }

            _statusText = new System.Windows.Controls.TextBlock { TextWrapping = System.Windows.TextWrapping.Wrap, Margin = new System.Windows.Thickness(0, 0, 0, 8) };
            _passText = new System.Windows.Controls.TextBlock { TextWrapping = System.Windows.TextWrapping.Wrap, Margin = new System.Windows.Thickness(0, 0, 0, 8), Opacity = 0.8 };
            _list = new System.Windows.Controls.ListBox { MaxHeight = 260, Margin = new System.Windows.Thickness(0, 4, 0, 0) };

            var buttons = new System.Windows.Controls.WrapPanel { Margin = new System.Windows.Thickness(0, 0, 0, 4) };
            buttons.Children.Add(Button("Open Paidscripts Helper", OpenHelper));
            buttons.Children.Add(Button("Sync", () => { _ = SyncAsync(CancellationToken.None); }));
            buttons.Children.Add(Button("Reload scripts", Reload));
            buttons.Children.Add(Button("Open library folder", () =>
            {
                try { System.Diagnostics.Process.Start("explorer.exe", "\"" + Data.LibraryFolder + "\""); } catch { }
            }));

            _autoStartBox = new System.Windows.Controls.CheckBox { Content = "Start by itself when MultiFunPlayer opens", IsChecked = AutoStart, Margin = new System.Windows.Thickness(0, 0, 0, 8) };
            _autoStartBox.Click += (_, _) => AutoStart = _autoStartBox.IsChecked == true;

            var panel = new System.Windows.Controls.StackPanel { Margin = new System.Windows.Thickness(8) };
            panel.Children.Add(_passText);
            panel.Children.Add(buttons);
            panel.Children.Add(_autoStartBox);
            panel.Children.Add(_statusText);
            panel.Children.Add(new System.Windows.Controls.TextBlock { Text = "Your locked scripts", FontWeight = System.Windows.FontWeights.SemiBold });
            panel.Children.Add(_list);

            SetStatus(_status, _statusIsProblem);
            RefreshView();
            _view = panel;
            BeginAutoStart();
            return panel;
        }

        void RefreshView()
        {
            if (_list == null) return;
            try
            {
                var d = Data;
                try
                {
                    var p = d.CurrentPass();
                    _passText.Text = $"Signed in as {p.Username} through the Paidscripts Helper. This PC works offline until {p.ExpiresText}.";
                }
                catch (LockError e) { _passText.Text = e.Message + " Sign in with the Paidscripts Helper."; }

                _list.Items.Clear();
                var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                foreach (var e in d.Library(Shared.ScriptFolders))
                {
                    var kind = e.Header.IsMulti ? $"every axis ({string.Join(", ", new[] { "stroke" }.Concat(e.Header.Axes))})" : "stroke";
                    var state = e.UnlockedForGood ? "unlocked for good"
                              : e.OfflineUntil == null ? "no license on this PC yet, press Sync"
                              : e.OfflineUntil <= now ? "offline time ran out, press Sync"
                              : $"offline until {e.OfflineUntilText}";
                    _list.Items.Add(new System.Windows.Controls.ListBoxItem
                    {
                        Content = $"{e.Header.Title}   ·   {kind}   ·   {state}",
                        ToolTip = e.Path,
                    });
                }
                if (_list.Items.Count == 0)
                    _list.Items.Add(new System.Windows.Controls.ListBoxItem { Content = "Nothing here yet. Sign in with the Paidscripts Helper.", IsEnabled = false });
            }
            catch (Exception e)
            {
                _passText.Text = "The player data folder could not be used: " + e.Message;
            }
        }
    }
}
