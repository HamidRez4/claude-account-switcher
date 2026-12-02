using System.IO.Compression;
using SzBaseException = ICSharpCode.SharpZipLib.SharpZipBaseException;
using SzEntry = ICSharpCode.SharpZipLib.Zip.ZipEntry;
using SzFile = ICSharpCode.SharpZipLib.Zip.ZipFile;
using SzOutput = ICSharpCode.SharpZipLib.Zip.ZipOutputStream;

namespace SwitcherCore;

// The zip side of a backup. Without a password it is a plain zip written by System.IO.Compression, exactly as
// before. With one, every file is AES-256 encrypted (WinZip AE-2, which 7-Zip and WinRAR open too) through
// SharpZipLib, while the manifest stays readable so a backup can be inspected before its password is typed.

abstract class BackupWriter : IDisposable
{
    public static BackupWriter Create(Stream output, string? password) =>
        password == null ? new PlainBackupWriter(output) : new AesBackupWriter(output, password);

    /// <summary>Starts a file entry; disposing the returned stream finishes it.</summary>
    public abstract Stream BeginFile(string name, DateTime? lastWrite);

    /// <summary>Starts the manifest entry, which is never encrypted.</summary>
    public abstract Stream BeginManifest(string name);

    public abstract void Dispose();
}

sealed class PlainBackupWriter(Stream output) : BackupWriter
{
    readonly ZipArchive _zip = new(output, ZipArchiveMode.Create);

    public override Stream BeginFile(string name, DateTime? lastWrite)
    {
        var entry = _zip.CreateEntry(name, CompressionLevel.Fastest);
        if (lastWrite != null) try { entry.LastWriteTime = lastWrite.Value; } catch { }
        return entry.Open();
    }

    public override Stream BeginManifest(string name) => _zip.CreateEntry(name, CompressionLevel.Optimal).Open();

    public override void Dispose() => _zip.Dispose();
}

sealed class AesBackupWriter : BackupWriter
{
    readonly SzOutput _zip;
    readonly string _password;

    public AesBackupWriter(Stream output, string password)
    {
        _zip = new SzOutput(output) { IsStreamOwner = false };
        _zip.SetLevel(1); // fast, like CompressionLevel.Fastest in plain backups
        _password = password;
    }

    public override Stream BeginFile(string name, DateTime? lastWrite)
    {
        _zip.Password = _password;
        var entry = new SzEntry(name) { AESKeySize = 256 };
        if (lastWrite != null) try { entry.DateTime = lastWrite.Value; } catch { }
        _zip.PutNextEntry(entry);
        return new EntryStream(_zip);
    }

    public override Stream BeginManifest(string name)
    {
        _zip.Password = null;
        _zip.PutNextEntry(new SzEntry(name));
        return new EntryStream(_zip);
    }

    public override void Dispose() => _zip.Dispose();

    /// <summary>Write side of the current entry; disposing it closes the entry, not the zip.</summary>
    sealed class EntryStream(SzOutput zip) : Stream
    {
        bool _closed;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => !_closed;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Write(byte[] buffer, int offset, int count) => zip.Write(buffer, offset, count);
        public override void Flush() { } // a deflate flush per call would only make the zip bigger
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_closed)
            {
                _closed = true;
                zip.CloseEntry();
            }
            base.Dispose(disposing);
        }
    }
}

/// <summary>A file stored in a backup, whichever library reads it.</summary>
sealed class StoredFile
{
    public required string Name { get; init; }
    public long Length { get; init; }
    public DateTime LastWriteTime { get; init; }
    public required Func<Stream> Open { get; init; }
}

sealed class BackupReader : IDisposable
{
    readonly IDisposable _zip;

    public IReadOnlyList<StoredFile> Files { get; }

    /// <summary>Pass the password for an encrypted backup, null for a plain one.</summary>
    public BackupReader(string zipPath, string? password)
    {
        if (password == null)
        {
            var zip = ZipFile.OpenRead(zipPath);
            _zip = zip;
            Files = zip.Entries.Select(e => new StoredFile
            {
                Name = e.FullName, Length = e.Length, LastWriteTime = e.LastWriteTime.DateTime, Open = e.Open,
            }).ToList();
        }
        else
        {
            var zip = new SzFile(zipPath) { Password = password };
            _zip = zip;
            Files = zip.Cast<SzEntry>().Select(e => new StoredFile
            {
                Name = e.Name, Length = e.Size, LastWriteTime = e.DateTime, Open = () => zip.GetInputStream(e),
            }).ToList();
        }
    }

    /// <summary>True when the password opens the backup's encrypted files (always true when none are encrypted).</summary>
    public static bool PasswordOpens(string zipPath, string password)
    {
        using var zip = new SzFile(zipPath) { Password = password };
        SzEntry? probe = null;
        foreach (SzEntry e in zip)
            if (e.IsFile && e.IsCrypted && (probe == null || e.CompressedSize < probe.CompressedSize))
                probe = e;
        if (probe == null) return true;
        try
        {
            // Reading to the end checks the AES password verifier and the entry's authentication code.
            using var s = zip.GetInputStream(probe);
            s.CopyTo(Stream.Null);
            return true;
        }
        catch (SzBaseException)
        {
            return false;
        }
    }

    public void Dispose() => _zip.Dispose();
}
