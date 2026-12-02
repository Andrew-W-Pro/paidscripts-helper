// Reading and unlocking .funlock files, and the player's data folder.
// Same format as the Paidscripts website and its reference player.
// See format-spec/locked-format.md.
//
// Rule: an unlocked script only ever lives in memory. Nothing in here writes
// an open funscript to disk, a temp folder or a cache file.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Paidscripts.Funlock
{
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

    public static class Canon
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

    public static class Crypto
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
    public sealed class LockedHeader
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
    public sealed class UnlockedScript
    {
        public LockedHeader Header { get; init; }
        public IReadOnlyDictionary<string, string> Axes { get; init; }
        public string Main => Axes["main"];
    }

    public sealed class LockedFile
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
