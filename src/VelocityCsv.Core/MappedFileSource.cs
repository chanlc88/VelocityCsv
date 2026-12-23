using System.IO.MemoryMappedFiles;
using System.Text;

namespace VelocityCsv.Core;

/// <summary>
/// Provides 64-bit memory-mapped read access to arbitrarily large files (10 GB+)
/// without hitting .NET's 2 GB Span length limit.
/// </summary>
public sealed unsafe class MappedFileSource : IDisposable
{
    private readonly FileStream? _fileStream;
    private readonly MemoryMappedFile? _mmf;
    private readonly MemoryMappedViewAccessor? _accessor;
    private byte* _basePtr;
    private bool _disposed;

    public string? FilePath { get; }
    public long ByteLength { get; }
    public Encoding DetectedEncoding { get; }
    public int BomLength { get; }
    public bool IsTemporarySwap { get; }

    private MappedFileSource()
    {
        FilePath = null;
        ByteLength = 0;
        DetectedEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);
        BomLength = 0;
        _basePtr = null;
    }

    private MappedFileSource(string filePath, bool isTemporarySwap)
    {
        FilePath = Path.GetFullPath(filePath);
        IsTemporarySwap = isTemporarySwap;

        _fileStream = new FileStream(
            FilePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 4096,
            FileOptions.RandomAccess);

        ByteLength = _fileStream.Length;

        if (ByteLength > 0)
        {
            _mmf = MemoryMappedFile.CreateFromFile(
                _fileStream,
                mapName: null,
                capacity: 0,
                MemoryMappedFileAccess.Read,
                HandleInheritability.None,
                leaveOpen: false);

            _accessor = _mmf.CreateViewAccessor(0, ByteLength, MemoryMappedFileAccess.Read);
            byte* ptr = null;
            _accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref ptr);
            _basePtr = ptr + _accessor.PointerOffset;
        }

        (DetectedEncoding, BomLength) = DetectEncoding();
    }

    public static MappedFileSource CreateEmpty() => new();

    public static MappedFileSource Open(string filePath, bool isTemporarySwap = false)
        => new(filePath, isTemporarySwap);

    public bool IsUtf16Le => DetectedEncoding.CodePage == 1200;
    public bool IsUtf16Be => DetectedEncoding.CodePage == 1201;
    public bool IsUtf16 => IsUtf16Le || IsUtf16Be;

    /// <summary>
    /// Returns a zero-copy ReadOnlySpan window over [offset .. offset + length).
    /// </summary>
    public ReadOnlySpan<byte> GetSpan(long offset, int length)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (length == 0)
        {
            return ReadOnlySpan<byte>.Empty;
        }

        if (offset < 0 || length < 0 || offset + length > ByteLength)
        {
            throw new ArgumentOutOfRangeException(nameof(offset),
                $"Requested slice [{offset}..{offset + length}) exceeds file length {ByteLength}.");
        }

        return new ReadOnlySpan<byte>(_basePtr + offset, length);
    }

    public byte GetByte(long offset)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if ((ulong)offset >= (ulong)ByteLength)
        {
            throw new ArgumentOutOfRangeException(nameof(offset));
        }
        return *(_basePtr + offset);
    }

    /// <summary>
    /// Streams a raw byte range directly from the memory map to an output stream in 256 KB blocks.
    /// Used during Save to copy untouched multi-GB regions at disk wire speed without parsing.
    /// </summary>
    public void CopyRangeToStream(long offset, long byteCount, Stream destination, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (byteCount <= 0)
        {
            return;
        }
        if (offset < 0 || offset + byteCount > ByteLength)
        {
            throw new ArgumentOutOfRangeException(nameof(offset));
        }

        const int ChunkSize = 256 * 1024;
        long remaining = byteCount;
        long pos = offset;

        while (remaining > 0)
        {
            ct.ThrowIfCancellationRequested();
            int toWrite = (int)Math.Min(ChunkSize, remaining);
            destination.Write(new ReadOnlySpan<byte>(_basePtr + pos, toWrite));
            pos += toWrite;
            remaining -= toWrite;
        }
    }

    private (Encoding encoding, int bomLength) DetectEncoding()
    {
        if (ByteLength >= 3)
        {
            var head = new ReadOnlySpan<byte>(_basePtr, 3);
            if (head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF)
            {
                return (new UTF8Encoding(encoderShouldEmitUTF8Identifier: true, throwOnInvalidBytes: false), 3);
            }
        }

        if (ByteLength >= 2)
        {
            var head2 = new ReadOnlySpan<byte>(_basePtr, 2);
            if (head2[0] == 0xFF && head2[1] == 0xFE)
            {
                return (new UnicodeEncoding(bigEndian: false, byteOrderMark: true, throwOnInvalidBytes: false), 2);
            }
            if (head2[0] == 0xFE && head2[1] == 0xFF)
            {
                return (new UnicodeEncoding(bigEndian: true, byteOrderMark: true, throwOnInvalidBytes: false), 2);
            }
        }

        return (new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false), 0);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        if (_accessor != null && _basePtr != null)
        {
            _accessor.SafeMemoryMappedViewHandle.ReleasePointer();
            _basePtr = null;
        }

        _accessor?.Dispose();
        _mmf?.Dispose();
        _fileStream?.Dispose();

        if (IsTemporarySwap && !string.IsNullOrEmpty(FilePath))
        {
            try
            {
                if (File.Exists(FilePath))
                {
                    File.Delete(FilePath);
                }
            }
            catch
            {
                // Best-effort cleanup of swap backing file
            }
        }
    }
}
