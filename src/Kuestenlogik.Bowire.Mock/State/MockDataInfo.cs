// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

namespace Kuestenlogik.Bowire.Mock.State;

/// <summary>A bucket as the mock's admin surface shows it (#1100).</summary>
/// <param name="Name">The bucket's name in the configuration.</param>
/// <param name="IdProperty">The field that identifies a record.</param>
/// <param name="Kind"><see cref="ArrayKind"/> for a bucket of records, <see cref="ObjectKind"/> for one object.</param>
/// <param name="Count">Records in an array bucket, properties in an object bucket, as it is now.</param>
public sealed record MockBucketInfo(string Name, string IdProperty, string Kind, int Count)
{
    /// <summary>A bucket of records.</summary>
    public const string ArrayKind = "array";

    /// <summary>A bucket that is one object.</summary>
    public const string ObjectKind = "object";
}

/// <summary>A CRUD route as the mock's admin surface shows it (#1100).</summary>
/// <param name="Path">The collection path the route answers on.</param>
/// <param name="Bucket">The bucket it reads and writes.</param>
/// <param name="Enabled">False while the route is switched off: its requests go on to the recording or schema as if it did not exist.</param>
public sealed record MockCrudRouteInfo(string Path, string Bucket, bool Enabled);
