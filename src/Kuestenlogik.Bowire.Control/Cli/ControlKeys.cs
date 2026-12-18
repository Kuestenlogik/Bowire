// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

namespace Kuestenlogik.Bowire.Control.Cli;

/// <summary>The keys <c>bowire control operate</c> reads.</summary>
internal interface IControlKeys
{
    /// <summary>The next key pressed; null when no more come (input closed).</summary>
    Task<ConsoleKeyInfo?> ReadAsync(CancellationToken ct);
}

/// <summary>
/// The terminal's keys, read without echo. <see cref="Console.ReadKey(bool)"/>
/// blocks, so it runs on a thread of its own; a cancelled read leaves that
/// thread waiting for one more key, which the process ending releases.
/// </summary>
internal sealed class ConsoleKeys : IControlKeys
{
    public async Task<ConsoleKeyInfo?> ReadAsync(CancellationToken ct)
    {
        if (Console.IsInputRedirected)
            throw new ControlCliException("operate reads keys from a terminal; its input is redirected.");
        var read = Task.Factory.StartNew(() => (ConsoleKeyInfo?)Console.ReadKey(intercept: true),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        return await read.WaitAsync(ct).ConfigureAwait(false);
    }
}
