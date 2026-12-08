// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

namespace Kuestenlogik.Bowire.Protocol.SocketIo;

/// <summary>
/// #1148: the event names a workspace configures for its Socket.IO servers,
/// for events no traffic has shown yet. <c>emitEvents</c> lists what the
/// client sends, <c>listenEvents</c> what the server sends; both are lists
/// separated by commas or new lines.
/// </summary>
internal static class SocketIoConfiguredEvents
{
    public const string EmitSetting = "emitEvents";
    public const string ListenSetting = "listenEvents";

    public static IEnumerable<(string Name, SocketIoDirection Direction)> Read(string? emit, string? listen) =>
        Names(emit).Select(n => (n, SocketIoDirection.Emit))
            .Concat(Names(listen).Select(n => (n, SocketIoDirection.Listen)));

    private static IEnumerable<string> Names(string? list) =>
        string.IsNullOrWhiteSpace(list)
            ? []
            : list.Split([',', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(n => !SocketIoEventCatalog.IsReserved(n))
                .Distinct(StringComparer.Ordinal);
}
