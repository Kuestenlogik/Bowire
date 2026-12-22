// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.App.Cli;

namespace Kuestenlogik.Bowire.Tests;

/// <summary>
/// Makes <c>BrowserUiHost</c> find its port free, whatever listens on the
/// machine, and puts the real probe back on dispose.
/// </summary>
/// <remarks>
/// <c>RunAsync</c> asks the port before it calls the host runner (#684). A test
/// that stubs the runner binds nothing, yet it failed on every machine with a
/// workbench on 5080 (#1337). What the probe itself answers is covered by
/// <see cref="BrowserUiHostPortInUseTests"/>. The seam is static, so this is
/// only safe inside <see cref="BrowserUiHostTests.CollectionName"/>.
/// </remarks>
internal sealed class FreePort : IDisposable
{
    private readonly Func<int, CancellationToken, Task<BrowserUiHost.PortOccupant>> _probe = BrowserUiHost.ProbePortAsync;

    private FreePort() => BrowserUiHost.ProbePortAsync = (_, _) => Task.FromResult(BrowserUiHost.PortOccupant.None);

    /// <summary>Every port is free for the lifetime of the returned scope.</summary>
    public static FreePort Assume() => new();

    public void Dispose() => BrowserUiHost.ProbePortAsync = _probe;
}
