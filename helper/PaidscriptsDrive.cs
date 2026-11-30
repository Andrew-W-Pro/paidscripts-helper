// The Paidscripts drive: a read only drive (made with WinFsp) that shows the user's video folders, with
// unlocked scripts next to the videos. The scripts are made in memory when a player opens them, and only
// the players the user allowed in the helper may read them. Everything else (Explorer, copy tools, other
// apps) sees the script files but cannot open them. Nothing open is ever written to disk.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using Fsp;
using Paidscripts.Funlock;
using FspFileInfo = Fsp.Interop.FileInfo;
using VolumeInfo = Fsp.Interop.VolumeInfo;

namespace Paidscripts.Helper
{
    public sealed class PaidscriptsDrive : FileSystemBase
    {
        const uint FILE_ATTRIBUTE_READONLY = 0x1, FILE_ATTRIBUTE_DIRECTORY = 0x10;
        const uint FILE_READ_DATA = 0x1, FILE_EXECUTE = 0x20;

        readonly DriveModel _model;
        readonly Func<SharedSettings> _settings;
        readonly Action<DriveEntry, string> _opened; // a script was opened by this player (for play counts)
        readonly byte[] _security;
        readonly ConcurrentDictionary<int, (DateTime at, string exe)> _exeOf = new();

        sealed class Handle
        {
            public DriveEntry Entry;
            public string Path;         // the drive path it was opened as
            public FileStream Stream;   // a real file
            public byte[] Content;      // a script made in memory
            public List<DriveEntry> Listing;
        }

        public PaidscriptsDrive(DriveModel model, Func<SharedSettings> settings, Action<DriveEntry, string> opened)
        {
            _model = model;
            _settings = settings;
            _opened = opened;
            // Everyone may look; nobody may change anything (the drive refuses writes anyway).
            var sd = new RawSecurityDescriptor("O:BAG:BAD:P(A;;FRFX;;;WD)(A;;FA;;;SY)");
            _security = new byte[sd.BinaryLength];
            sd.GetBinaryForm(_security, 0);
        }

        // ------------------------------------------------------------------ who is asking

        string ExeOf(int pid)
        {
            if (_exeOf.TryGetValue(pid, out var hit) && (DateTime.UtcNow - hit.at).TotalSeconds < 10) return hit.exe;
            string exe = null;
            try { using var p = Process.GetProcessById(pid); exe = p.MainModule?.FileName; } catch { }
            _exeOf[pid] = (DateTime.UtcNow, exe);
            return exe;
        }

        bool Allowed(string exe)
        {
            if (string.IsNullOrEmpty(exe)) return false;
            string Norm(string p) { try { return Path.GetFullPath(p).TrimEnd('\\'); } catch { return p; } }
            var me = Norm(exe);
            return (_settings().DrivePlayers ?? new List<string>()).Any(p => string.Equals(Norm(p), me, StringComparison.OrdinalIgnoreCase));
        }

        // ------------------------------------------------------------------ helpers

        static ulong Time(DateTime utc) => utc <= DateTime.FromFileTimeUtc(0) ? 0 : (ulong)utc.ToFileTimeUtc();

        static FspFileInfo InfoOf(DriveEntry e)
        {
            var fi = default(FspFileInfo);
            fi.FileAttributes = e.IsDirectory ? FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_READONLY : FILE_ATTRIBUTE_READONLY;
            fi.FileSize = e.IsDirectory ? 0 : (ulong)Math.Max(0, e.Size);
            fi.AllocationSize = (fi.FileSize + 4095) / 4096 * 4096;
            fi.CreationTime = Time(e.Created);
            fi.LastWriteTime = fi.ChangeTime = fi.LastAccessTime = Time(e.Written);
            return fi;
        }

        // ------------------------------------------------------------------ the file system

        public override int ExceptionHandler(Exception ex) => STATUS_INVALID_DEVICE_REQUEST;

        public override int GetVolumeInfo(out VolumeInfo info)
        {
            info = default;
            info.TotalSize = 1UL << 40;
            info.FreeSize = 0;
            info.SetVolumeLabel("Paidscripts");
            return STATUS_SUCCESS;
        }

        public override int GetSecurityByName(string FileName, out uint FileAttributes, ref byte[] SecurityDescriptor)
        {
            var e = _model.Find(FileName);
            if (e == null) { FileAttributes = 0; return STATUS_OBJECT_NAME_NOT_FOUND; }
            FileAttributes = InfoOf(e).FileAttributes;
            if (SecurityDescriptor != null) SecurityDescriptor = _security;
            return STATUS_SUCCESS;
        }

        public override int GetSecurity(object FileNode, object FileDesc, ref byte[] SecurityDescriptor)
        {
            SecurityDescriptor = _security;
            return STATUS_SUCCESS;
        }

        public override int Create(string FileName, uint CreateOptions, uint GrantedAccess, uint FileAttributes, byte[] SecurityDescriptor, ulong AllocationSize,
            out object FileNode, out object FileDesc, out FspFileInfo FileInfo, out string NormalizedName)
        {
            FileNode = FileDesc = null; FileInfo = default; NormalizedName = null;
            return STATUS_MEDIA_WRITE_PROTECTED;
        }

        public override int Open(string FileName, uint CreateOptions, uint GrantedAccess,
            out object FileNode, out object FileDesc, out FspFileInfo FileInfo, out string NormalizedName)
        {
            FileNode = FileDesc = null; FileInfo = default; NormalizedName = null;
            var e = _model.Find(FileName);
            if (e == null) return STATUS_OBJECT_NAME_NOT_FOUND;
            var h = new Handle { Entry = e, Path = FileName };
            if (e.IsScript && (GrantedAccess & (FILE_READ_DATA | FILE_EXECUTE)) != 0)
            {
                var exe = ExeOf(GetOperationProcessId());
                if (!Allowed(exe)) return STATUS_ACCESS_DENIED; // only the players allowed in the helper
                try { h.Content = _model.Content(e); }
                catch (LockError) { return STATUS_ACCESS_DENIED; }
                if (e.IsMainScript) { try { _opened?.Invoke(e, exe); } catch { } }
            }
            else if (!e.IsDirectory && e.RealPath != null && (GrantedAccess & (FILE_READ_DATA | FILE_EXECUTE)) != 0)
            {
                try { h.Stream = new FileStream(e.RealPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.RandomAccess); }
                catch (FileNotFoundException) { return STATUS_OBJECT_NAME_NOT_FOUND; }
                catch (UnauthorizedAccessException) { return STATUS_ACCESS_DENIED; }
            }
            FileNode = e;
            FileDesc = h;
            FileInfo = InfoOf(e);
            return STATUS_SUCCESS;
        }

        public override int Overwrite(object FileNode, object FileDesc, uint FileAttributes, bool ReplaceFileAttributes, ulong AllocationSize, out FspFileInfo FileInfo)
        {
            FileInfo = default;
            return STATUS_MEDIA_WRITE_PROTECTED;
        }

        public override void Cleanup(object FileNode, object FileDesc, string FileName, uint Flags) { }

        public override void Close(object FileNode, object FileDesc)
        {
            if (FileDesc is Handle h)
            {
                h.Stream?.Dispose();
                if (h.Content != null) Array.Clear(h.Content); // do not leave the open script lying in memory
                h.Content = null;
            }
        }

        public override int Read(object FileNode, object FileDesc, IntPtr Buffer, ulong Offset, uint Length, out uint BytesTransferred)
        {
            BytesTransferred = 0;
            var h = (Handle)FileDesc;
            if (h.Content != null)
            {
                if (Offset >= (ulong)h.Content.Length) return STATUS_END_OF_FILE;
                var n = (int)Math.Min(Length, (ulong)h.Content.Length - Offset);
                Marshal.Copy(h.Content, (int)Offset, Buffer, n);
                BytesTransferred = (uint)n;
                return STATUS_SUCCESS;
            }
            if (h.Stream == null) return h.Entry.IsDirectory ? STATUS_FILE_IS_A_DIRECTORY : STATUS_ACCESS_DENIED;
            if (Offset >= (ulong)h.Stream.Length) return STATUS_END_OF_FILE;
            var buf = new byte[Length];
            int got;
            lock (h.Stream)
            {
                h.Stream.Position = (long)Offset;
                got = h.Stream.Read(buf, 0, (int)Length);
            }
            Marshal.Copy(buf, 0, Buffer, got);
            BytesTransferred = (uint)got;
            return STATUS_SUCCESS;
        }

        public override int Write(object FileNode, object FileDesc, IntPtr Buffer, ulong Offset, uint Length, bool WriteToEndOfFile, bool ConstrainedIo,
            out uint BytesTransferred, out FspFileInfo FileInfo)
        {
            BytesTransferred = 0; FileInfo = default;
            return STATUS_MEDIA_WRITE_PROTECTED;
        }

        public override int Flush(object FileNode, object FileDesc, out FspFileInfo FileInfo)
        {
            FileInfo = FileNode is DriveEntry e ? InfoOf(e) : default;
            return STATUS_SUCCESS;
        }

        public override int GetFileInfo(object FileNode, object FileDesc, out FspFileInfo FileInfo)
        {
            FileInfo = InfoOf((DriveEntry)FileNode);
            return STATUS_SUCCESS;
        }

        public override int SetBasicInfo(object FileNode, object FileDesc, uint FileAttributes, ulong CreationTime, ulong LastAccessTime, ulong LastWriteTime, ulong ChangeTime, out FspFileInfo FileInfo)
        {
            FileInfo = InfoOf((DriveEntry)FileNode);
            return STATUS_MEDIA_WRITE_PROTECTED;
        }

        public override int SetFileSize(object FileNode, object FileDesc, ulong NewSize, bool SetAllocationSize, out FspFileInfo FileInfo)
        {
            FileInfo = InfoOf((DriveEntry)FileNode);
            return STATUS_MEDIA_WRITE_PROTECTED;
        }

        public override int CanDelete(object FileNode, object FileDesc, string FileName) => STATUS_MEDIA_WRITE_PROTECTED;
        public override int Rename(object FileNode, object FileDesc, string FileName, string NewFileName, bool ReplaceIfExists) => STATUS_MEDIA_WRITE_PROTECTED;
        public override int SetSecurity(object FileNode, object FileDesc, AccessControlSections Sections, byte[] SecurityDescriptor) => STATUS_MEDIA_WRITE_PROTECTED;

        public override bool ReadDirectoryEntry(object FileNode, object FileDesc, string Pattern, string Marker, ref object Context, out string FileName, out FspFileInfo FileInfo)
        {
            var h = (Handle)FileDesc;
            if (h.Listing == null)
            {
                h.Listing = new List<DriveEntry>();
                var dirEntry = h.Entry;
                var top = string.IsNullOrEmpty(h.Path?.Trim('\\'));
                if (!top)
                {
                    // Not the top: "." and ".." first, like a normal folder.
                    h.Listing.Add(new DriveEntry { Name = ".", IsDirectory = true, Created = dirEntry.Created, Written = dirEntry.Written });
                    h.Listing.Add(new DriveEntry { Name = "..", IsDirectory = true, Created = dirEntry.Created, Written = dirEntry.Written });
                }
                h.Listing.AddRange(_model.List(h.Path ?? "\\").OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase));
            }
            var index = Context is int i ? i : 0;
            if (Context == null && Marker != null)
            {
                // Carry on after the entry named Marker.
                index = h.Listing.FindIndex(e => string.Compare(e.Name, Marker, StringComparison.OrdinalIgnoreCase) > 0 && e.Name != "." && e.Name != "..");
                if (index < 0) index = h.Listing.Count;
            }
            if (index >= h.Listing.Count) { FileName = null; FileInfo = default; return false; }
            var hit = h.Listing[index];
            Context = index + 1;
            FileName = hit.Name;
            FileInfo = InfoOf(hit);
            return true;
        }

    }

    /// <summary>Starts and stops the drive, and says whether WinFsp is there.</summary>
    public static class DriveHost
    {
        static FileSystemHost _host;
        static PaidscriptsDrive _fs;
        public static string MountedAt { get; private set; }
        public static string Problem { get; private set; }

        public const string WinFspDownload = "https://winfsp.dev/rel/";

        public static bool WinFspInstalled()
        {
            try
            {
                using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\WinFsp") ?? Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WinFsp");
                var dir = k?.GetValue("InstallDir") as string;
                return dir != null && File.Exists(Path.Combine(dir, "bin", Environment.Is64BitProcess ? "winfsp-x64.dll" : "winfsp-x86.dll"));
            }
            catch { return false; }
        }

        static string PickLetter(string wanted)
        {
            var used = new HashSet<char>(DriveInfo.GetDrives().Select(d => char.ToUpperInvariant(d.Name[0])));
            if (!string.IsNullOrWhiteSpace(wanted) && !used.Contains(char.ToUpperInvariant(wanted.Trim()[0]))) return char.ToUpperInvariant(wanted.Trim()[0]) + ":";
            foreach (var c in "PQRSTUVWXYZONMLKJIHG")
                if (!used.Contains(c)) return c + ":";
            return null;
        }

        /// <summary>Starts the drive if it is not running. Returns true when it is ready.</summary>
        public static bool Start(DriveModel model, Func<SharedSettings> settings, Action<DriveEntry, string> opened)
        {
            if (_host != null) return true;
            Problem = null;
            if (!WinFspInstalled()) { Problem = "WinFsp is not installed yet."; return false; }
            var s = settings();
            if (s.DriveFolders == null || s.DriveFolders.Count == 0) { Problem = "Add a video folder first."; return false; }
            var letter = PickLetter(s.DriveLetter);
            if (letter == null) { Problem = "There is no free drive letter."; return false; }
            try
            {
                _fs = new PaidscriptsDrive(model, settings, opened);
                var host = new FileSystemHost(_fs)
                {
                    SectorSize = 4096, SectorsPerAllocationUnit = 1, MaxComponentLength = 255,
                    VolumeCreationTime = (ulong)DateTime.UtcNow.ToFileTimeUtc(), VolumeSerialNumber = 0x50414944,
                    FileInfoTimeout = 1000, CaseSensitiveSearch = false, CasePreservedNames = true, UnicodeOnDisk = true,
                    PersistentAcls = false, FlushAndPurgeOnCleanup = true, FileSystemName = "Paidscripts",
                };
                var status = host.Mount(letter, null, false, 0);
                if (status != FileSystemBase.STATUS_SUCCESS) { host.Dispose(); Problem = $"Windows would not start the drive (code {status:X8})."; return false; }
                _host = host;
                MountedAt = letter + "\\";
                if (s.DriveLetter != letter[..1]) { s.DriveLetter = letter[..1]; }
                return true;
            }
            catch (Exception e) when (e is DllNotFoundException || e is TypeInitializationException || e is BadImageFormatException || e is EntryPointNotFoundException)
            {
                Problem = "WinFsp could not be loaded. Install it again from winfsp.dev, then restart the helper.";
                return false;
            }
        }

        public static void Stop()
        {
            try { _host?.Unmount(); _host?.Dispose(); } catch { }
            _host = null;
            MountedAt = null;
        }

        public static bool Running => _host != null;
    }
}
