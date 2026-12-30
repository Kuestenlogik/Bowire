// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.IO.Compression;
using Kuestenlogik.Bowire.Protocol.Otlp;

namespace Kuestenlogik.Bowire.Protocol.Otlp.Tests;

/// <summary>
/// A gzip body that unpacks to far more than <see cref="BowireLimits.MaxDecompressedBytes"/>
/// is refused at the limit, not unpacked first.
/// </summary>
public sealed class OtlpGzipLimitTests
{
    [Fact]
    public void A_Small_Gzip_That_Unpacks_To_Gigabytes_Is_Refused_Without_Using_The_Memory()
    {
        // 1 GiB of zeros packs to about 1 MB.
        const long unpacked = 1L << 30;
        byte[] packed;
        using (var ms = new MemoryStream())
        {
            using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            {
                var zeros = new byte[1 << 20];
                for (long written = 0; written < unpacked; written += zeros.Length) gz.Write(zeros);
            }
            packed = ms.ToArray();
        }
        Assert.True(packed.Length < 2 * 1024 * 1024, $"packed to {packed.Length} bytes");

        var before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Throws<InvalidDataException>(() => OtlpReceiverEndpoints.Gunzip(packed));
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Bounded by the limit (plus the buffer's growth), nowhere near the 1 GiB it would unpack to.
        Assert.True(allocated < 4L * BowireLimits.MaxDecompressedBytes, $"allocated {allocated} bytes");
    }

    [Fact]
    public void A_Gzip_Under_The_Limit_Unpacks_As_Before()
    {
        var body = "{\"resourceSpans\":[]}"u8.ToArray();
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true)) gz.Write(body);

        Assert.Equal(body, OtlpReceiverEndpoints.Gunzip(ms.ToArray()));
    }
}
