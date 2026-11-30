// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Tmds.DBus.Protocol;

namespace Kuestenlogik.Bowire.Desktop;

/// <summary>
/// #1073 — the tray item on Linux: a StatusNotifierItem on the session bus,
/// which KDE, GNOME with the AppIndicator extension, Xfce and most panels
/// show, with its menu as <c>com.canonical.dbusmenu</c>. Registered with the
/// <c>org.kde.StatusNotifierWatcher</c>; a desktop without one gets no item.
/// </summary>
/// <remarks>
/// The item answers on its own connection; the methods are short and never
/// block, so they run where Tmds.DBus delivers them. When the watcher comes
/// back (a panel restart), the item registers again.
/// </remarks>
internal sealed class LinuxTray : IDisposable
{
    internal const string WatcherName = "org.kde.StatusNotifierWatcher";
    internal const string WatcherPath = "/StatusNotifierWatcher";
    internal const string ItemPath = "/StatusNotifierItem";
    internal const string ItemInterface = "org.kde.StatusNotifierItem";
    internal const string MenuPath = "/MenuBar";
    internal const string MenuInterface = "com.canonical.dbusmenu";
    private const string PropertiesInterface = "org.freedesktop.DBus.Properties";

    internal const int IdRoot = 0;
    internal const int IdStatus = 1;
    internal const int IdOpen = 2;
    internal const int IdStartAtLogin = 3;
    internal const int IdQuit = 4;
    internal const int IdSeparator = 5;

    private static readonly int[] s_pixmapSizes = [22, 32, 48, 64];
    private static readonly Lazy<IReadOnlyList<(int Size, byte[] Argb)>> s_pixmaps = new(LoadPixmaps);

    private readonly BowireTrayOptions _options;
    private readonly DBusConnection _connection;
    private readonly string _serviceName = $"org.kde.StatusNotifierItem-{Environment.ProcessId}-1";
    private IDisposable? _watcherWatch;
    private uint _revision = 1;
    private int _disposed;

    private LinuxTray(BowireTrayOptions options, DBusConnection connection)
    {
        _options = options;
        _connection = connection;
    }

    /// <summary>The name the item is registered under.</summary>
    internal string ServiceName => _serviceName;

    /// <summary>
    /// Connect to <paramref name="busAddress"/> (null: the session bus) and
    /// register the item. Null when there is no bus or no watcher on it.
    /// </summary>
    public static LinuxTray? TryStart(BowireTrayOptions options, string? busAddress)
    {
        var address = busAddress ?? DBusAddress.Session;
        if (string.IsNullOrEmpty(address)) return null;
        var tray = new LinuxTray(options, new DBusConnection(address));
        try
        {
            // On the thread pool: the connection's handlers and continuations
            // must not be bound to a synchronization context of the caller,
            // which this very wait blocks.
            if (Task.Run(tray.StartAsync).GetAwaiter().GetResult()) return tray;
        }
        catch (Exception ex) when (ex is DBusExceptionBase or IOException or System.Net.Sockets.SocketException or InvalidOperationException)
        {
            _ = ex;
        }
        tray.Dispose();
        return null;
    }

    private async Task<bool> StartAsync()
    {
        await _connection.ConnectAsync().ConfigureAwait(false);
        var services = await _connection.ListServicesAsync().ConfigureAwait(false);
        if (!services.Contains(WatcherName, StringComparer.Ordinal)) return false;

        _connection.AddMethodHandler(new Handler(this, ItemPath));
        _connection.AddMethodHandler(new Handler(this, MenuPath));
        await _connection.RequestNameAsync(_serviceName).ConfigureAwait(false);

        // A watcher that comes back — a panel restarted — knows nothing of the
        // item, so it is told again.
        _watcherWatch = await _connection.WatchSignalAsync(
            "org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "NameOwnerChanged",
            static (Message message, object? _) =>
            {
                var reader = message.GetBodyReader();
                return (Name: reader.ReadString(), Old: reader.ReadString(), New: reader.ReadString());
            },
            (Notification<(string Name, string Old, string New)> change) =>
            {
                if (change.HasValue && change.Value.Name == WatcherName && change.Value.New.Length > 0)
                    _ = RegisterQuietlyAsync();
            },
            ObserverFlags.None, emitOnCapturedContext: false).ConfigureAwait(false);

        await RegisterAsync().ConfigureAwait(false);
        return true;
    }

    private Task RegisterAsync()
    {
        using var writer = _connection.GetMessageWriter();
        writer.WriteMethodCallHeader(WatcherName, WatcherPath, WatcherName, "RegisterStatusNotifierItem", "s");
        writer.WriteString(_serviceName);
        return _connection.CallMethodAsync(writer.CreateMessage());
    }

    private async Task RegisterQuietlyAsync()
    {
        try { await RegisterAsync().ConfigureAwait(false); }
        catch (DBusExceptionBase) { /* the watcher went again; its next start brings us back */ }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _watcherWatch?.Dispose();
        // Closing the connection drops the name, which is how the watcher
        // learns the item is gone.
        _connection.Dispose();
    }

    // ---- what a click does ----

    internal void Activate(int id)
    {
        switch (id)
        {
            case IdOpen:
                _options.Open();
                break;
            case IdQuit:
                _options.Quit();
                break;
            case IdStartAtLogin when _options.Login is { } login:
                login.SetEnabled(!login.IsEnabled);
                LayoutChanged();
                break;
        }
    }

    private void LayoutChanged()
    {
        var revision = Interlocked.Increment(ref _revision);
        using var writer = _connection.GetMessageWriter();
        writer.WriteSignalHeader(null, MenuPath, MenuInterface, "LayoutUpdated", "ui");
        writer.WriteUInt32(revision);
        writer.WriteInt32(IdRoot);
        _connection.TrySendMessage(writer.CreateMessage());
    }

    // ---- the menu ----

    private int[] Children() => _options.Login is null
        ? [IdStatus, IdSeparator, IdOpen, IdQuit]
        : [IdStatus, IdSeparator, IdOpen, IdStartAtLogin, IdQuit];

    private bool Exists(int id) => id == IdRoot || Children().Contains(id);

    // dbusmenu reads "_" as a mnemonic marker; a literal one is doubled.
    private static string Label(string text) => text.Replace("_", "__", StringComparison.Ordinal);

    private void WriteItemProperties(ref MessageWriter writer, int id)
    {
        var dict = writer.WriteDictionaryStart();
        switch (id)
        {
            case IdRoot:
                Entry(ref writer, "children-display", "submenu");
                break;
            case IdStatus:
                Entry(ref writer, "label", Label(_options.Status));
                writer.WriteDictionaryEntryStart();
                writer.WriteString("enabled");
                writer.WriteVariantBool(false);
                break;
            case IdSeparator:
                Entry(ref writer, "type", "separator");
                break;
            case IdOpen:
                Entry(ref writer, "label", Label(_options.OpenLabel));
                break;
            case IdStartAtLogin:
                Entry(ref writer, "label", Label(_options.StartAtLoginLabel));
                Entry(ref writer, "toggle-type", "checkmark");
                writer.WriteDictionaryEntryStart();
                writer.WriteString("toggle-state");
                writer.WriteVariantInt32(_options.Login?.IsEnabled == true ? 1 : 0);
                break;
            case IdQuit:
                Entry(ref writer, "label", Label(_options.QuitLabel));
                break;
        }
        writer.WriteDictionaryEnd(dict);

        static void Entry(ref MessageWriter writer, string key, string value)
        {
            writer.WriteDictionaryEntryStart();
            writer.WriteString(key);
            writer.WriteVariantString(value);
        }
    }

    // (ia{sv}av): the item, and its children as variants of the same shape.
    private void WriteLayout(ref MessageWriter writer, int id, int depth)
    {
        writer.WriteStructureStart();
        writer.WriteInt32(id);
        WriteItemProperties(ref writer, id);
        var children = writer.WriteArrayStart(DBusType.Variant);
        if (id == IdRoot && depth != 0)
        {
            foreach (var child in Children())
            {
                writer.WriteSignature("(ia{sv}av)");
                WriteLayout(ref writer, child, depth - 1);
            }
        }
        writer.WriteArrayEnd(children);
    }

    // ---- the item's properties ----

    private void WriteItemProperty(ref MessageWriter writer, string name)
    {
        switch (name)
        {
            case "Category": writer.WriteVariantString("ApplicationStatus"); break;
            case "Id": writer.WriteVariantString("bowire"); break;
            case "Title": writer.WriteVariantString("Bowire"); break;
            case "Status": writer.WriteVariantString("Active"); break;
            case "WindowId": writer.WriteVariantInt32(0); break;
            // No theme name: a tool installed with dotnet has no icon in the
            // theme, and a host that finds a name but no icon shows a blank.
            case "IconName": writer.WriteVariantString(""); break;
            case "IconThemePath": writer.WriteVariantString(""); break;
            case "IconPixmap":
                writer.WriteSignature("a(iiay)");
                WritePixmaps(ref writer, s_pixmaps.Value);
                break;
            case "OverlayIconName" or "AttentionIconName" or "AttentionMovieName": writer.WriteVariantString(""); break;
            case "OverlayIconPixmap" or "AttentionIconPixmap":
                writer.WriteSignature("a(iiay)");
                WritePixmaps(ref writer, []);
                break;
            case "ToolTip":
                writer.WriteSignature("(sa(iiay)ss)");
                writer.WriteStructureStart();
                writer.WriteString("");
                WritePixmaps(ref writer, []);
                writer.WriteString("Bowire");
                writer.WriteString(_options.Status);
                break;
            case "ItemIsMenu": writer.WriteVariantBool(false); break;
            case "Menu": writer.WriteVariantObjectPath(MenuPath); break;
        }
    }

    private static readonly string[] s_itemProperties =
    [
        "Category", "Id", "Title", "Status", "WindowId", "IconName", "IconThemePath", "IconPixmap",
        "OverlayIconName", "OverlayIconPixmap", "AttentionIconName", "AttentionIconPixmap",
        "AttentionMovieName", "ToolTip", "ItemIsMenu", "Menu",
    ];

    private static readonly string[] s_menuProperties = ["Version", "TextDirection", "Status", "IconThemePath"];

    private static void WriteMenuProperty(ref MessageWriter writer, string name)
    {
        switch (name)
        {
            case "Version": writer.WriteVariantUInt32(3); break;
            case "TextDirection": writer.WriteVariantString("ltr"); break;
            case "Status": writer.WriteVariantString("normal"); break;
            case "IconThemePath":
                writer.WriteSignature("as");
                writer.WriteArray(Array.Empty<string>());
                break;
        }
    }

    private static void WritePixmaps(ref MessageWriter writer, IReadOnlyList<(int Size, byte[] Argb)> pixmaps)
    {
        var array = writer.WriteArrayStart(DBusType.Struct);
        foreach (var (size, argb) in pixmaps)
        {
            writer.WriteStructureStart();
            writer.WriteInt32(size);
            writer.WriteInt32(size);
            writer.WriteArray(argb);
        }
        writer.WriteArrayEnd(array);
    }

    private static List<(int Size, byte[] Argb)> LoadPixmaps()
    {
        var found = new List<(int, byte[])>();
        foreach (var size in s_pixmapSizes)
        {
            using var stream = typeof(LinuxTray).Assembly.GetManifestResourceStream($"Kuestenlogik.Bowire.Desktop.tray-{size}.argb");
            if (stream is null || stream.Length != size * size * 4) continue;
            var argb = new byte[stream.Length];
            stream.ReadExactly(argb);
            found.Add((size, argb));
        }
        return found;
    }

    // ---- dispatch ----

    private delegate void WriteBody(ref MessageWriter writer);

    private sealed class Handler(LinuxTray tray, string path) : IPathMethodHandler
    {
        public string Path => path;

        public bool HandlesChildPaths => false;

        public ValueTask HandleMethodAsync(MethodContext context)
        {
            if (context.IsDBusIntrospectRequest)
            {
                context.ReplyIntrospectXml([path == ItemPath ? ItemXml : MenuXml, PropertiesXml]);
                return default;
            }
            var request = context.Request;
            var iface = request.InterfaceAsString;
            var member = request.MemberAsString;
            if (iface == PropertiesInterface)
                Properties(context, member);
            else if (path == ItemPath && iface == ItemInterface)
                Item(context, member);
            else if (path == MenuPath && iface == MenuInterface)
                Menu(context, member);
            else
                context.ReplyUnknownMethodError();
            return default;
        }

        private void Properties(MethodContext context, string? member)
        {
            var reader = context.Request.GetBodyReader();
            var iface = reader.ReadString();
            var isItem = path == ItemPath && iface == ItemInterface;
            var isMenu = path == MenuPath && iface == MenuInterface;
            if (!isItem && !isMenu)
            {
                context.ReplyError("org.freedesktop.DBus.Error.UnknownInterface", $"No interface {iface} at {path}.");
                return;
            }
            var names = isItem ? s_itemProperties : s_menuProperties;
            switch (member)
            {
                case "Get":
                {
                    var name = reader.ReadString();
                    if (!names.Contains(name, StringComparer.Ordinal))
                    {
                        context.ReplyError("org.freedesktop.DBus.Error.UnknownProperty", $"No property {name}.");
                        return;
                    }
                    Reply(context, "v", (ref MessageWriter w) =>
                    {
                        Write(ref w, isItem, name);
                    });
                    return;
                }
                case "GetAll":
                {
                    Reply(context, "a{sv}", (ref MessageWriter w) =>
                    {
                        var dict = w.WriteDictionaryStart();
                        foreach (var name in names)
                        {
                            w.WriteDictionaryEntryStart();
                            w.WriteString(name);
                            Write(ref w, isItem, name);
                        }
                        w.WriteDictionaryEnd(dict);
                    });
                    return;
                }
                case "Set":
                    context.ReplyError("org.freedesktop.DBus.Error.PropertyReadOnly", "The properties are read-only.");
                    return;
                default:
                    context.ReplyUnknownMethodError();
                    return;
            }
        }

        private void Write(ref MessageWriter writer, bool isItem, string name)
        {
            if (isItem) tray.WriteItemProperty(ref writer, name);
            else WriteMenuProperty(ref writer, name);
        }

        private void Item(MethodContext context, string? member)
        {
            switch (member)
            {
                case "Activate" or "SecondaryActivate":
                    tray.Activate(IdOpen);
                    ReplyEmpty(context);
                    return;
                case "ContextMenu" or "Scroll":
                    ReplyEmpty(context);
                    return;
                default:
                    context.ReplyUnknownMethodError();
                    return;
            }
        }

        private void Menu(MethodContext context, string? member)
        {
            var reader = context.Request.GetBodyReader();
            switch (member)
            {
                case "GetLayout":
                {
                    var parent = reader.ReadInt32();
                    var depth = reader.ReadInt32();
                    if (!tray.Exists(parent))
                    {
                        context.ReplyError("org.freedesktop.DBus.Error.InvalidArgs", $"No menu item {parent}.");
                        return;
                    }
                    Reply(context, "u(ia{sv}av)", (ref MessageWriter w) =>
                    {
                        w.WriteUInt32(Volatile.Read(ref tray._revision));
                        tray.WriteLayout(ref w, parent, depth);
                    });
                    return;
                }
                case "GetGroupProperties":
                {
                    var ids = reader.ReadArrayOfInt32();
                    Reply(context, "a(ia{sv})", (ref MessageWriter w) =>
                    {
                        var array = w.WriteArrayStart(DBusType.Struct);
                        foreach (var id in ids.Length == 0 ? tray.Children() : ids)
                        {
                            if (!tray.Exists(id)) continue;
                            w.WriteStructureStart();
                            w.WriteInt32(id);
                            tray.WriteItemProperties(ref w, id);
                        }
                        w.WriteArrayEnd(array);
                    });
                    return;
                }
                case "GetProperty":
                {
                    var id = reader.ReadInt32();
                    var name = reader.ReadString();
                    if (id != IdStartAtLogin || name != "toggle-state")
                    {
                        context.ReplyError("org.freedesktop.DBus.Error.InvalidArgs", $"No property {name} on item {id}.");
                        return;
                    }
                    Reply(context, "v", (ref MessageWriter w) =>
                    {
                        w.WriteVariantInt32(tray._options.Login?.IsEnabled == true ? 1 : 0);
                    });
                    return;
                }
                case "Event":
                {
                    var id = reader.ReadInt32();
                    var eventId = reader.ReadString();
                    if (eventId == "clicked") tray.Activate(id);
                    ReplyEmpty(context);
                    return;
                }
                case "EventGroup":
                {
                    var events = reader.ReadArrayStart(DBusType.Struct);
                    while (reader.HasNext(events))
                    {
                        reader.AlignStruct();
                        var id = reader.ReadInt32();
                        var eventId = reader.ReadString();
                        reader.ReadVariantValue();
                        reader.ReadUInt32();
                        if (eventId == "clicked") tray.Activate(id);
                    }
                    Reply(context, "ai", (ref MessageWriter w) =>
                    {
                        w.WriteArray(Array.Empty<int>());
                    });
                    return;
                }
                case "AboutToShow":
                {
                    Reply(context, "b", (ref MessageWriter w) =>
                    {
                        w.WriteBool(false);
                    });
                    return;
                }
                case "AboutToShowGroup":
                {
                    Reply(context, "aiai", (ref MessageWriter w) =>
                    {
                        w.WriteArray(Array.Empty<int>());
                        w.WriteArray(Array.Empty<int>());
                    });
                    return;
                }
                default:
                    context.ReplyUnknownMethodError();
                    return;
            }
        }

        private static void ReplyEmpty(MethodContext context)
        {
            var writer = context.CreateReplyWriter(null);
            try { context.Reply(writer.CreateMessage()); }
            finally { writer.Dispose(); }
        }

        // The writer is a ref struct: written through by reference, and
        // disposed by the one that created it, after the message is taken.
        private static void Reply(MethodContext context, string signature, WriteBody body)
        {
            var writer = context.CreateReplyWriter(signature);
            try
            {
                body(ref writer);
                context.Reply(writer.CreateMessage());
            }
            finally
            {
                writer.Dispose();
            }
        }
    }

    // ---- introspection ----

    private static readonly ReadOnlyMemory<byte> ItemXml = """
        <interface name="org.kde.StatusNotifierItem">
          <property name="Category" type="s" access="read"/>
          <property name="Id" type="s" access="read"/>
          <property name="Title" type="s" access="read"/>
          <property name="Status" type="s" access="read"/>
          <property name="WindowId" type="i" access="read"/>
          <property name="IconName" type="s" access="read"/>
          <property name="IconThemePath" type="s" access="read"/>
          <property name="IconPixmap" type="a(iiay)" access="read"/>
          <property name="OverlayIconName" type="s" access="read"/>
          <property name="OverlayIconPixmap" type="a(iiay)" access="read"/>
          <property name="AttentionIconName" type="s" access="read"/>
          <property name="AttentionIconPixmap" type="a(iiay)" access="read"/>
          <property name="AttentionMovieName" type="s" access="read"/>
          <property name="ToolTip" type="(sa(iiay)ss)" access="read"/>
          <property name="ItemIsMenu" type="b" access="read"/>
          <property name="Menu" type="o" access="read"/>
          <method name="ContextMenu"><arg name="x" type="i" direction="in"/><arg name="y" type="i" direction="in"/></method>
          <method name="Activate"><arg name="x" type="i" direction="in"/><arg name="y" type="i" direction="in"/></method>
          <method name="SecondaryActivate"><arg name="x" type="i" direction="in"/><arg name="y" type="i" direction="in"/></method>
          <method name="Scroll"><arg name="delta" type="i" direction="in"/><arg name="orientation" type="s" direction="in"/></method>
          <signal name="NewTitle"/>
          <signal name="NewIcon"/>
          <signal name="NewToolTip"/>
          <signal name="NewStatus"><arg name="status" type="s"/></signal>
        </interface>

        """u8.ToArray();

    private static readonly ReadOnlyMemory<byte> MenuXml = """
        <interface name="com.canonical.dbusmenu">
          <property name="Version" type="u" access="read"/>
          <property name="TextDirection" type="s" access="read"/>
          <property name="Status" type="s" access="read"/>
          <property name="IconThemePath" type="as" access="read"/>
          <method name="GetLayout"><arg type="i" name="parentId" direction="in"/><arg type="i" name="recursionDepth" direction="in"/><arg type="as" name="propertyNames" direction="in"/><arg type="u" name="revision" direction="out"/><arg type="(ia{sv}av)" name="layout" direction="out"/></method>
          <method name="GetGroupProperties"><arg type="ai" name="ids" direction="in"/><arg type="as" name="propertyNames" direction="in"/><arg type="a(ia{sv})" name="properties" direction="out"/></method>
          <method name="GetProperty"><arg type="i" name="id" direction="in"/><arg type="s" name="name" direction="in"/><arg type="v" name="value" direction="out"/></method>
          <method name="Event"><arg type="i" name="id" direction="in"/><arg type="s" name="eventId" direction="in"/><arg type="v" name="data" direction="in"/><arg type="u" name="timestamp" direction="in"/></method>
          <method name="EventGroup"><arg type="a(isvu)" name="events" direction="in"/><arg type="ai" name="idErrors" direction="out"/></method>
          <method name="AboutToShow"><arg type="i" name="id" direction="in"/><arg type="b" name="needUpdate" direction="out"/></method>
          <method name="AboutToShowGroup"><arg type="ai" name="ids" direction="in"/><arg type="ai" name="updatesNeeded" direction="out"/><arg type="ai" name="idErrors" direction="out"/></method>
          <signal name="ItemsPropertiesUpdated"><arg type="a(ia{sv})" name="updatedProps"/><arg type="a(ias)" name="removedProps"/></signal>
          <signal name="LayoutUpdated"><arg type="u" name="revision"/><arg type="i" name="parent"/></signal>
          <signal name="ItemActivationRequested"><arg type="i" name="id"/><arg type="u" name="timestamp"/></signal>
        </interface>

        """u8.ToArray();

    private static readonly ReadOnlyMemory<byte> PropertiesXml = """
        <interface name="org.freedesktop.DBus.Properties">
          <method name="Get"><arg type="s" name="interface_name" direction="in"/><arg type="s" name="property_name" direction="in"/><arg type="v" name="value" direction="out"/></method>
          <method name="GetAll"><arg type="s" name="interface_name" direction="in"/><arg type="a{sv}" name="properties" direction="out"/></method>
          <method name="Set"><arg type="s" name="interface_name" direction="in"/><arg type="s" name="property_name" direction="in"/><arg type="v" name="value" direction="in"/></method>
        </interface>

        """u8.ToArray();
}
