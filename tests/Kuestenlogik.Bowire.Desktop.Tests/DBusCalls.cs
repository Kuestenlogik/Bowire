// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Threading.Channels;
using Tmds.DBus.Protocol;

namespace Kuestenlogik.Bowire.Desktop.Tests;

/// <summary>A menu item as a panel reads it from <c>GetLayout</c>.</summary>
internal sealed record MenuItem(int Id, Dictionary<string, VariantValue> Props);

/// <summary>A queue of signals a test waits on, one at a time.</summary>
internal sealed class SignalQueue : IAsyncDisposable
{
    private readonly Channel<bool> _signals = Channel.CreateUnbounded<bool>();

    public IDisposable? Subscription { get; set; }

    public void Post() => _signals.Writer.TryWrite(true);

    public async Task NextAsync(CancellationToken ct) => await _signals.Reader.ReadAsync(ct);

    public ValueTask DisposeAsync()
    {
        Subscription?.Dispose();
        return default;
    }
}

/// <summary>What a panel asks a StatusNotifierItem and its dbusmenu.</summary>
internal static class DBusCalls
{
    private static VariantValue Unwrap(VariantValue value)
        => value.Type == VariantValueType.Variant ? value.GetVariantValue() : value;

    public static Task<Dictionary<string, VariantValue>> GetAllAsync(DBusConnection client, string service, string path, string @interface)
    {
        using var writer = client.GetMessageWriter();
        writer.WriteMethodCallHeader(service, path, "org.freedesktop.DBus.Properties", "GetAll", "s");
        writer.WriteString(@interface);
        return client.CallMethodAsync(writer.CreateMessage(), static (Message message, object? _) =>
        {
            var reader = message.GetBodyReader();
            var props = new Dictionary<string, VariantValue>(StringComparer.Ordinal);
            var end = reader.ReadArrayStart(DBusType.DictEntry);
            while (reader.HasNext(end))
            {
                reader.AlignStruct();
                var key = reader.ReadString();
                props[key] = Unwrap(reader.ReadVariantValue());
            }
            return props;
        });
    }

    public static Task<List<MenuItem>> GetLayoutAsync(DBusConnection client, string service)
    {
        using var writer = client.GetMessageWriter();
        writer.WriteMethodCallHeader(service, LinuxTray.MenuPath, LinuxTray.MenuInterface, "GetLayout", "iias");
        writer.WriteInt32(0);
        writer.WriteInt32(-1);
        writer.WriteArray(Array.Empty<string>());
        return client.CallMethodAsync(writer.CreateMessage(), static (Message message, object? _) =>
        {
            var reader = message.GetBodyReader();
            reader.ReadUInt32();
            reader.AlignStruct();
            reader.ReadInt32();
            var props = reader.ReadArrayStart(DBusType.DictEntry);
            reader.SkipTo(props);
            var items = new List<MenuItem>();
            var children = reader.ReadArrayStart(DBusType.Variant);
            while (reader.HasNext(children))
            {
                var child = Unwrap(reader.ReadVariantValue());
                var dict = child.GetItem(1);
                var childProps = new Dictionary<string, VariantValue>(StringComparer.Ordinal);
                for (var i = 0; i < dict.Count; i++)
                {
                    var entry = dict.GetDictionaryEntry(i);
                    childProps[entry.Key.GetString()] = Unwrap(entry.Value);
                }
                items.Add(new MenuItem(child.GetItem(0).GetInt32(), childProps));
            }
            return items;
        });
    }

    public static Task ClickAsync(DBusConnection client, string service, int id)
    {
        using var writer = client.GetMessageWriter();
        writer.WriteMethodCallHeader(service, LinuxTray.MenuPath, LinuxTray.MenuInterface, "Event", "isvu");
        writer.WriteInt32(id);
        writer.WriteString("clicked");
        writer.WriteVariantInt32(0);
        writer.WriteUInt32(0);
        return client.CallMethodAsync(writer.CreateMessage());
    }

    public static Task ActivateAsync(DBusConnection client, string service)
    {
        using var writer = client.GetMessageWriter();
        writer.WriteMethodCallHeader(service, LinuxTray.ItemPath, LinuxTray.ItemInterface, "Activate", "ii");
        writer.WriteInt32(0);
        writer.WriteInt32(0);
        return client.CallMethodAsync(writer.CreateMessage());
    }

    public static async Task<SignalQueue> WatchLayoutUpdatesAsync(DBusConnection client, string service)
    {
        _ = service;
        var queue = new SignalQueue();
        queue.Subscription = await client.WatchSignalAsync(
            null, LinuxTray.MenuPath, LinuxTray.MenuInterface, "LayoutUpdated",
            (Notification notification) => { if (!notification.IsCompletion) queue.Post(); },
            ObserverFlags.None, emitOnCapturedContext: false);
        return queue;
    }

    public static async Task<SignalQueue> WatchNameGoneAsync(DBusConnection client, string name)
    {
        var queue = new SignalQueue();
        queue.Subscription = await client.WatchSignalAsync(
            "org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "NameOwnerChanged",
            static (Message message, object? _) =>
            {
                var reader = message.GetBodyReader();
                return (Name: reader.ReadString(), Old: reader.ReadString(), New: reader.ReadString());
            },
            (Notification<(string Name, string Old, string New)> change) =>
            {
                if (change.HasValue && change.Value.Name == name && change.Value.New.Length == 0) queue.Post();
            },
            ObserverFlags.None, emitOnCapturedContext: false);
        return queue;
    }
}
