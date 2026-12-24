// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Control;
using Kuestenlogik.Bowire.Semantics.Extensions;

namespace Kuestenlogik.Bowire.Control.Video;

/// <summary>
/// #1245: a video element for the control panel (#1193). The bundle plays the
/// stream; this descriptor declares the kind, so the host takes cockpits that
/// use it while the package is loaded.
/// </summary>
/// <remarks>
/// The feeds fill the stream's browser addresses: <c>whep</c>, a WebRTC WHEP
/// endpoint, tried first, and <c>hls</c>, an HLS playlist, played where the
/// browser plays HLS itself. <c>channel</c> names the active channel; a feed's
/// value path may use it as <c>{channel}</c> to read that channel's address.
/// #1246: the element takes input; with a binding whose choices are the channels
/// it offers a button per channel and sends the one pressed.
/// #1338: <c>channels</c> is the list of channels the camera reports; a binding
/// whose choices feed is that feed offers a button per reported channel.
/// </remarks>
[BowireExtension]
public sealed class VideoExtension : IBowireUiExtension
{
    /// <summary>A camera stream with its active channel.</summary>
    public const string Video = "kuestenlogik.video";

    /// <inheritdoc />
    public string Id => "kuestenlogik.video";

    /// <inheritdoc />
    public string BowireApiRange => "1.x";

    /// <inheritdoc />
    public IReadOnlyList<string> Kinds { get; } = [];

    /// <inheritdoc />
    public ExtensionCapabilities Capabilities => ExtensionCapabilities.None;

    /// <inheritdoc />
    public string BundleResourceName => "wwwroot/js/video.js";

    /// <inheritdoc />
    public string? StylesResourceName => "wwwroot/css/video.css";

    /// <inheritdoc />
    public IReadOnlyList<BowireControlElementKind> ControlElements { get; } =
    [
        // #1246: a binding with choices switches the channel from the element.
        // #1290: instruments and controls may lie over its picture.
        // #1338: the channels the camera reports, for a binding whose choices feed reads them.
        new(Video, "Video", ["whep", "hls", "channel", "channels"]) { TakesInput = true, HostsOverlays = true },
    ];
}
