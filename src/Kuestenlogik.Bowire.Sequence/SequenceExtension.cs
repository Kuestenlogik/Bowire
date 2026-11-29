// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Semantics.Extensions;

namespace Kuestenlogik.Bowire.Sequence;

/// <summary>
/// The sequence view (#1048): who sent what to whom, in time. Mounts on a
/// stream whose frames name a <c>message.sender</c> and a
/// <c>message.recipient</c>, and pairs requests with replies through
/// <c>message.correlation</c> and <c>message.role</c> where the frames
/// carry them.
/// </summary>
[BowireExtension]
public sealed class SequenceExtension : IBowireUiExtension
{
    /// <summary>The umbrella kind the view registers for; its fields are the <c>message.*</c> kinds.</summary>
    public const string Kind = "message.exchange";

    /// <inheritdoc />
    public string Id => "kuestenlogik.sequence";

    /// <inheritdoc />
    public string BowireApiRange => "1.x";

    /// <inheritdoc />
    public IReadOnlyList<string> Kinds { get; } = [Kind];

    /// <inheritdoc />
    public ExtensionCapabilities Capabilities => ExtensionCapabilities.Viewer;

    /// <inheritdoc />
    public string BundleResourceName => "wwwroot/js/sequence.js";

    /// <inheritdoc />
    public string? StylesResourceName => "wwwroot/css/sequence.css";
}
