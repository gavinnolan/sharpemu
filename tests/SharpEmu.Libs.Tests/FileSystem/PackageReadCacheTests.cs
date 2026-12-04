// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.FileSystem.Pkg;
using Xunit;

namespace SharpEmu.Libs.Tests.FileSystem;

// The package read cache returns the package's own bytes for any range (across blocks and the short last block), and a
// cache opened again over the same folder serves the blocks the first one stored without reading the package.
public sealed class PackageReadCacheTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "sharpemu-pkgcache-" + Guid.NewGuid().ToString("N"));
    private readonly string _package;
    private readonly byte[] _bytes;

    public PackageReadCacheTests()
    {
        Directory.CreateDirectory(_folder);
        _package = Path.Combine(_folder, "title.pkg");
        _bytes = new byte[PackageReadCache.BlockBytes * 3 + 12345];
        new System.Random(7).NextBytes(_bytes);
        File.WriteAllBytes(_package, _bytes);
    }

    [Fact]
    public void ReadsMatchThePackageAndASecondOpenServesStoredBlocks()
    {
        var ranges = new (long Offset, int Length)[]
        {
            (0, 100), (PackageReadCache.BlockBytes - 10, 20), (PackageReadCache.BlockBytes * 2 + 5, PackageReadCache.BlockBytes),
            (_bytes.Length - 300, 300), (17, PackageReadCache.BlockBytes * 3),
        };
        var packageReads = 0;
        void ReadPackage(Span<byte> buffer, long offset)
        {
            packageReads++;
            _bytes.AsSpan((int)offset, buffer.Length).CopyTo(buffer);
        }

        using (var first = PackageReadCache.Open(Path.Combine(_folder, "cache"), 1, _package, _bytes.Length))
        {
            Assert.NotNull(first);
            foreach (var (offset, length) in ranges)
            {
                var buffer = new byte[length];
                first!.Read(buffer, offset, _bytes.Length, ReadPackage);
                Assert.Equal(_bytes.AsSpan((int)offset, length).ToArray(), buffer);
            }
        }

        Assert.Equal(4, packageReads);
        packageReads = 0;
        using var second = PackageReadCache.Open(Path.Combine(_folder, "cache"), 1, _package, _bytes.Length);
        foreach (var (offset, length) in ranges)
        {
            var buffer = new byte[length];
            second!.Read(buffer, offset, _bytes.Length, ReadPackage);
            Assert.Equal(_bytes.AsSpan((int)offset, length).ToArray(), buffer);
        }

        Assert.Equal(0, packageReads);
    }

    // Past the budget, blocks come from the package each time and are not stored.
    [Fact]
    public void AFullCacheReadsThePackage()
    {
        var packageReads = 0;
        void ReadPackage(Span<byte> buffer, long offset)
        {
            packageReads++;
            _bytes.AsSpan((int)offset, buffer.Length).CopyTo(buffer);
        }

        var oneBlock = (double)PackageReadCache.BlockBytes / (1L << 30);
        using var cache = PackageReadCache.Open(Path.Combine(_folder, "small"), oneBlock, _package, _bytes.Length);
        var buffer = new byte[64];
        for (var pass = 0; pass < 2; pass++)
        {
            cache!.Read(buffer, 0, _bytes.Length, ReadPackage);
            cache.Read(buffer, PackageReadCache.BlockBytes, _bytes.Length, ReadPackage);
            Assert.Equal(_bytes.AsSpan(PackageReadCache.BlockBytes, 64).ToArray(), buffer);
        }

        // Block 0 is stored on the first pass; block 1 never is.
        Assert.Equal(3, packageReads);
    }

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
