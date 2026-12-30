// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

namespace Kuestenlogik.Bowire;

/// <summary>
/// The size limits Bowire applies to what a peer sends it, in one place: a
/// single message, frame or event read off the wire, and a body after it has
/// been unpacked. A peer that sends more is refused instead of being buffered,
/// so a small request can't make Bowire reserve or fill gigabytes.
/// </summary>
public static class BowireLimits
{
    /// <summary>
    /// Largest single message Bowire buffers: a Connect frame, a WebSocket
    /// message, a server-sent event. 64 MiB, well above what any API sends in
    /// one message and far below what would hurt the process.
    /// </summary>
    public const int MaxMessageBytes = 64 * 1024 * 1024;

    /// <summary>Largest body Bowire produces by unpacking a compressed one (gzip). 64 MiB.</summary>
    public const int MaxDecompressedBytes = 64 * 1024 * 1024;

    /// <summary>
    /// Read <paramref name="source"/> to its end, refusing more than
    /// <paramref name="maxBytes"/>. Reads in small chunks, so a source that
    /// would produce far more (a gzip bomb) stops at the limit instead of
    /// being unpacked first.
    /// </summary>
    /// <exception cref="InvalidDataException">The source holds more than <paramref name="maxBytes"/>.</exception>
    public static byte[] ReadToEndBounded(Stream source, int maxBytes)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        using var output = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (output.Length + read > maxBytes)
                throw new InvalidDataException($"Body exceeds the limit of {maxBytes} bytes.");
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }
}
