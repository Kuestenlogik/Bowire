// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Security.Cryptography;
using System.Text;

namespace Kuestenlogik.Bowire.Mock.Replay;

/// <summary>
/// The random source behind the response tokens (<c>{{uuid}}</c>,
/// <c>{{random}}</c>, <c>{{faker.*}}</c>). Unseeded it draws from the crypto
/// RNG; seeded (#1099) it is a SplitMix64 sequence, so the same seed gives the
/// same values on every run and every platform.
/// </summary>
/// <remarks>
/// A seeded mock keys the sequence on the seed and the request
/// (<see cref="ForRequest"/>): the same request gets the same answer, whatever
/// else the mock served before it or alongside it. A test in CI therefore sees
/// byte-identical bodies across runs, concurrency included.
/// </remarks>
public sealed class MockRandom
{
    private ulong _state;
    private readonly bool _seeded;

    private MockRandom(ulong state, bool seeded)
    {
        _state = state;
        _seeded = seeded;
    }

    /// <summary>Values from the crypto RNG, different on every call.</summary>
    public static MockRandom Unseeded { get; } = new(0, seeded: false);

    /// <summary>Whether the values follow from a seed.</summary>
    public bool IsSeeded => _seeded;

    // The token resolution runs deep inside the replayers; the handler sets the
    // request's source here for the length of the request, and every
    // substitution on its async flow draws from it.
    private static readonly AsyncLocal<MockRandom?> s_current = new();

    /// <summary>The source of the request being answered; <see cref="Unseeded"/> outside one.</summary>
    public static MockRandom Current => s_current.Value ?? Unseeded;

    /// <summary>Make <paramref name="random"/> the source for the rest of this async flow.</summary>
    public static void Use(MockRandom random) => s_current.Value = random;

    /// <summary>
    /// The sequence for one request under <paramref name="seed"/>: the seed and
    /// every part of <paramref name="requestKey"/> (step, method, path, query)
    /// decide it, through a stable hash.
    /// </summary>
    public static MockRandom ForRequest(long seed, params string?[] requestKey)
    {
        ArgumentNullException.ThrowIfNull(requestKey);
        var text = new StringBuilder().Append(seed.ToString(System.Globalization.CultureInfo.InvariantCulture));
        foreach (var part in requestKey) text.Append('\u001f').Append(part);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()));
        return new MockRandom(BitConverter.ToUInt64(hash, 0), seeded: true);
    }

    /// <summary>A uniform integer in [<paramref name="minInclusive"/>, <paramref name="maxExclusive"/>).</summary>
    public int Next(int minInclusive, int maxExclusive)
    {
        if (maxExclusive <= minInclusive) return minInclusive;
        if (!_seeded) return RandomNumberGenerator.GetInt32(minInclusive, maxExclusive);
        var range = (ulong)((long)maxExclusive - minInclusive);
        return (int)((long)minInclusive + (long)(NextUInt64() % range));
    }

    /// <summary>A uniform integer in [0, <paramref name="maxExclusive"/>).</summary>
    public int Next(int maxExclusive) => Next(0, maxExclusive);

    /// <summary>A uniform <c>uint32</c>.</summary>
    public uint NextUInt32()
    {
        if (_seeded) return (uint)(NextUInt64() >> 32);
        Span<byte> b = stackalloc byte[4];
        RandomNumberGenerator.Fill(b);
        return System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(b);
    }

    /// <summary>A version-4 UUID drawn from this source.</summary>
    public Guid NextGuid()
    {
        if (!_seeded) return Guid.NewGuid();
        Span<byte> b = stackalloc byte[16];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(b, NextUInt64());
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(b[8..], NextUInt64());
        b[7] = (byte)((b[7] & 0x0F) | 0x40); // version 4 (Guid's byte order puts it here)
        b[8] = (byte)((b[8] & 0x3F) | 0x80); // RFC 4122 variant
        return new Guid(b);
    }

    // SplitMix64 — small, fast, and the same sequence everywhere.
    private ulong NextUInt64()
    {
        var z = _state += 0x9E3779B97F4A7C15UL;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }
}
