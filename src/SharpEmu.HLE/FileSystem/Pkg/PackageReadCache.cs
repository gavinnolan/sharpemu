// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Win32.SafeHandles;

namespace SharpEmu.HLE.FileSystem.Pkg;

// SHARPEMU_PKG_CACHE_DIR=<folder> (SHARPEMU_PKG_CACHE_GB, default 48): a copy of the package blocks a title reads, kept on a
// faster drive. A package on a hard disk serves a streaming title's reads at one seek each (GTA VI's intro: ~95 reads of
// ~90 KB a second from a dozen threads kept a 5400 rpm disk 98 % busy at 6 MB/s, and its credit cards, whose movie
// worker waits on those reads, came minutes late); the same blocks come back on every run of the same scenes. Reads are served in aligned blocks: a block the cache holds is read
// from its data file, any other is read from the package once and appended. An append-only index (block, slot) names the
// blocks; it is written after the block's bytes, so a run that stops between the two only loses that block. The folder is
// per package (its name, length and write time), so a changed package starts a new cache. Once the budget is full, blocks
// it does not hold are read from the package as before.
internal sealed class PackageReadCache : IDisposable
{
    internal const int BlockBytes = 256 * 1024;
    private const int IndexEntryBytes = 16;

    private readonly SafeFileHandle _data;
    private readonly FileStream _index;
    private readonly object _indexGate = new();
    private readonly ConcurrentDictionary<long, long> _slots = new();
    private readonly long _maxSlots;
    private long _nextSlot;

    private PackageReadCache(SafeFileHandle data, FileStream index, long maxSlots)
    {
        _data = data;
        _index = index;
        _maxSlots = maxSlots;
        Span<byte> entry = stackalloc byte[IndexEntryBytes];
        var entries = index.Length / IndexEntryBytes;
        index.Position = 0;
        for (var i = 0; i < entries; i++)
        {
            index.ReadExactly(entry);
            var block = BitConverter.ToInt64(entry);
            var slot = BitConverter.ToInt64(entry[8..]);
            _slots.TryAdd(block, slot);
            _nextSlot = Math.Max(_nextSlot, slot + 1);
        }

        index.SetLength(entries * IndexEntryBytes);
        index.Position = index.Length;
    }

    public static PackageReadCache? TryOpen(string packagePath, long packageLength)
    {
        var folder = Environment.GetEnvironmentVariable("SHARPEMU_PKG_CACHE_DIR");
        if (string.IsNullOrWhiteSpace(folder))
        {
            return null;
        }

        var budgetGb = double.TryParse(Environment.GetEnvironmentVariable("SHARPEMU_PKG_CACHE_GB"), NumberStyles.Float,
            CultureInfo.InvariantCulture, out var gb) && gb > 0 ? gb : 48;
        return Open(folder, budgetGb, packagePath, packageLength);
    }

    internal static PackageReadCache? Open(string folder, double budgetGb, string packagePath, long packageLength)
    {
        try
        {
            var info = new FileInfo(packagePath);
            var name = string.Create(CultureInfo.InvariantCulture,
                $"{Path.GetFileNameWithoutExtension(packagePath)}-{packageLength:X}-{info.LastWriteTimeUtc.Ticks:X}");
            var directory = Path.Combine(folder, string.Concat(name.Select(c => char.IsLetterOrDigit(c) || c is '-' ? c : '_')));
            Directory.CreateDirectory(directory);
            var data = File.OpenHandle(Path.Combine(directory, "blocks.bin"), FileMode.OpenOrCreate, FileAccess.ReadWrite,
                FileShare.Read, FileOptions.RandomAccess);
            var index = new FileStream(Path.Combine(directory, "index.bin"), FileMode.OpenOrCreate, FileAccess.ReadWrite,
                FileShare.Read);
            var cache = new PackageReadCache(data, index, (long)(budgetGb * (1L << 30)) / BlockBytes);
            Console.Error.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"[LOADER][INFO] Package read cache: {directory} holds {cache._slots.Count} blocks of {BlockBytes / 1024} KB (budget {budgetGb:0.#} GB)."));
            return cache;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"[LOADER][WARN] Package read cache unavailable: {exception.Message}");
            return null;
        }
    }

    // Fills `buffer` with the package bytes at `offset` (within the package), block by block.
    public void Read(Span<byte> buffer, long offset, long packageLength, Action<Span<byte>, long> readPackage)
    {
        var position = offset;
        var end = offset + buffer.Length;
        byte[]? scratch = null;
        while (position < end)
        {
            var block = position / BlockBytes;
            var blockStart = block * BlockBytes;
            var blockLength = (int)Math.Min(BlockBytes, packageLength - blockStart);
            var take = (int)(Math.Min(end, blockStart + blockLength) - position);
            var destination = buffer.Slice((int)(position - offset), take);
            if (_slots.TryGetValue(block, out var slot))
            {
                ReadData(destination, slot * BlockBytes + (position - blockStart));
            }
            else if (Volatile.Read(ref _nextSlot) < _maxSlots)
            {
                scratch ??= GC.AllocateUninitializedArray<byte>(BlockBytes);
                var bytes = scratch.AsSpan(0, blockLength);
                readPackage(bytes, blockStart);
                bytes.Slice((int)(position - blockStart), take).CopyTo(destination);
                Store(block, bytes);
            }
            else
            {
                readPackage(destination, position);
            }

            position += take;
        }
    }

    private void ReadData(Span<byte> destination, long dataOffset)
    {
        var done = 0;
        while (done < destination.Length)
        {
            var read = RandomAccess.Read(_data, destination[done..], dataOffset + done);
            if (read == 0)
            {
                throw new InvalidDataException("The package read cache ended unexpectedly.");
            }

            done += read;
        }
    }

    private void Store(long block, ReadOnlySpan<byte> bytes)
    {
        if (_slots.ContainsKey(block))
        {
            return;
        }

        var slot = Interlocked.Increment(ref _nextSlot) - 1;
        if (slot >= _maxSlots)
        {
            return;
        }

        try
        {
            RandomAccess.Write(_data, bytes, slot * BlockBytes);
            Span<byte> entry = stackalloc byte[IndexEntryBytes];
            BitConverter.TryWriteBytes(entry, block);
            BitConverter.TryWriteBytes(entry[8..], slot);
            lock (_indexGate)
            {
                if (!_slots.TryAdd(block, slot))
                {
                    return;
                }

                _index.Write(entry);
                _index.Flush();
            }
        }
        catch (IOException)
        {
            // A full or failing cache drive leaves reads on the package.
        }
    }

    public void Dispose()
    {
        lock (_indexGate)
        {
            _index.Dispose();
        }

        _data.Dispose();
    }
}
