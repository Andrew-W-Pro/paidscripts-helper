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

using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Paidscripts.Funlock
{
    public static class DeviceKeyStore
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
