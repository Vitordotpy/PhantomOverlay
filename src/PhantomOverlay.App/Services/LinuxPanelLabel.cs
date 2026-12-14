using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Tmds.DBus.Protocol;

namespace PhantomOverlay.Services;

/// <summary>
/// Linux: um item de painel (StatusNotifierItem/AppIndicator) com o ícone do app e um rótulo de texto ao lado,
/// "CPU: 56%  GPU: 61°C", o equivalente à faixa na barra de tarefas do Windows. O rótulo usa a propriedade
/// XAyatanaLabel, que o GNOME (extensão AppIndicator, inclusive a do Zorin/Ubuntu), o KDE e o XFCE mostram.
/// Tem o mesmo menu do ícone da bandeja (Abrir / Sair); clique abre o app.
/// O TrayIcon do Avalonia não expõe esse rótulo, por isso o item é publicado aqui direto no D-Bus.
/// </summary>
internal sealed class LinuxPanelLabel : IDisposable
{
    private const string ItemPath = "/StatusNotifierItem";
    private const string MenuPath = "/PhantomMenu";
    private const string ItemIface = "org.kde.StatusNotifierItem";
    private const string MenuIface = "com.canonical.dbusmenu";

    private DBusConnection? _conn;
    private string _label = "";
    private string _tooltip = "PhantomOverlay";
    private (int W, int H, byte[] Argb)[] _icon = Array.Empty<(int, int, byte[])>();
    private readonly Action _open, _exit;

    private LinuxPanelLabel(Action open, Action exit) { _open = open; _exit = exit; }

    /// <summary>Cria e registra o item; null se não houver sessão D-Bus ou painel que aceite itens (StatusNotifierWatcher).</summary>
    public static async Task<LinuxPanelLabel?> CreateAsync(Action open, Action exit)
    {
        if (!OperatingSystem.IsLinux() || DBusAddress.Session is not { Length: > 0 } address) return null;
        var item = new LinuxPanelLabel(open, exit) { _icon = LoadIcon() };
        try
        {
            var conn = new DBusConnection(address);
            await conn.ConnectAsync();
            item._conn = conn;
            conn.AddMethodHandler(new Handler(item, ItemPath));
            conn.AddMethodHandler(new Handler(item, MenuPath));
            string name = $"org.kde.StatusNotifierItem-{Environment.ProcessId}-{Random.Shared.Next(1000, 99999)}";
            await conn.RequestNameAsync(name);

            await conn.CallMethodAsync(RegisterMessage(conn, name));
            return item;
        }
        catch
        {
            item.Dispose();
            return null;
        }
    }

    private static MessageBuffer RegisterMessage(DBusConnection conn, string name)
    {
        var w = conn.GetMessageWriter();
        try
        {
            w.WriteMethodCallHeader("org.kde.StatusNotifierWatcher", "/StatusNotifierWatcher",
                                    "org.kde.StatusNotifierWatcher", "RegisterStatusNotifierItem", "s");
            w.WriteString(name);
            return w.CreateMessage();
        }
        finally { w.Dispose(); }
    }

    /// <summary>Troca o texto ao lado do ícone (só envia se mudou).</summary>
    public void Set(string label, string tooltip)
    {
        if (_conn == null) return;
        if (label != _label)
        {
            _label = label;
            Signal("XAyatanaNewLabel", label);
        }
        if (tooltip != _tooltip)
        {
            _tooltip = tooltip;
            Signal("NewToolTip", null);
        }
    }

    /// <summary>Sinal do item; com label, leva (label, guia) como o XAyatanaNewLabel pede.</summary>
    private void Signal(string member, string? label)
    {
        try
        {
            var w = _conn!.GetMessageWriter();
            try
            {
                w.WriteSignalHeader(null, ItemPath, ItemIface, member, label != null ? "ss" : null);
                if (label != null) { w.WriteString(label); w.WriteString(""); }
                _conn.TrySendMessage(w.CreateMessage());
            }
            finally { w.Dispose(); }
        }
        catch { }
    }

    public void Dispose()
    {
        try { _conn?.Dispose(); } catch { }
        _conn = null;
    }

    // ---------------- Ícone ----------------

    /// <summary>Ícone do app em ARGB32 big-endian (formato do IconPixmap), em 22, 32 e 48 px.</summary>
    private static (int, int, byte[])[] LoadIcon()
    {
        try
        {
            using var src = new Bitmap(AssetLoader.Open(new Uri("avares://PhantomOverlay/Assets/app.ico")));
            return new[] { 22, 32, 48 }.Select(size =>
            {
                using var rtb = new RenderTargetBitmap(new PixelSize(size, size), new Vector(96, 96));
                using (var ctx = rtb.CreateDrawingContext())
                    ctx.DrawImage(src, new Rect(src.Size), new Rect(0, 0, size, size));
                var buf = new byte[size * size * 4];
                var h = GCHandle.Alloc(buf, GCHandleType.Pinned);
                try { rtb.CopyPixels(new PixelRect(0, 0, size, size), h.AddrOfPinnedObject(), buf.Length, size * 4); }
                finally { h.Free(); }
                bool rgba = rtb.Format is { } f && f == PixelFormat.Rgba8888;
                var argb = new byte[buf.Length];
                for (int i = 0; i < buf.Length; i += 4)
                {
                    byte r = rgba ? buf[i] : buf[i + 2], g = buf[i + 1], b = rgba ? buf[i + 2] : buf[i], a = buf[i + 3];
                    if (a is > 0 and < 255) // pré-multiplicado → direto
                    {
                        r = (byte)Math.Min(255, r * 255 / a);
                        g = (byte)Math.Min(255, g * 255 / a);
                        b = (byte)Math.Min(255, b * 255 / a);
                    }
                    argb[i] = a; argb[i + 1] = r; argb[i + 2] = g; argb[i + 3] = b;
                }
                return (size, size, argb);
            }).ToArray();
        }
        catch { return Array.Empty<(int, int, byte[])>(); }
    }

    private static void WritePixmaps(ref MessageWriter w, (int W, int H, byte[] Argb)[] icons)
    {
        var arr = w.WriteArrayStart(DBusType.Struct);
        foreach (var (wd, ht, data) in icons)
        {
            w.WriteStructureStart();
            w.WriteInt32(wd);
            w.WriteInt32(ht);
            w.WriteArray(data);
        }
        w.WriteArrayEnd(arr);
    }

    // ---------------- StatusNotifierItem ----------------

    private static readonly string[] ItemProps =
    {
        "Category", "Id", "Title", "Status", "WindowId", "IconThemePath", "IconName", "IconPixmap", "OverlayIconName",
        "OverlayIconPixmap", "AttentionIconName", "AttentionIconPixmap", "AttentionMovieName", "ToolTip", "ItemIsMenu", "Menu",
        "XAyatanaLabel", "XAyatanaLabelGuide", "XAyatanaOrderingIndex"
    };

    private bool WriteItemProp(ref MessageWriter w, string name)
    {
        switch (name)
        {
            case "Category": w.WriteVariantString("SystemServices"); break;
            case "Id": w.WriteVariantString("phantomoverlay-readouts"); break;
            case "Title": w.WriteVariantString("PhantomOverlay"); break;
            case "Status": w.WriteVariantString("Active"); break;
            case "WindowId": w.WriteVariantInt32(0); break;
            case "IconThemePath" or "IconName" or "OverlayIconName" or "AttentionIconName" or "AttentionMovieName":
                w.WriteVariantString(""); break;
            case "IconPixmap": w.WriteSignature("a(iiay)"); WritePixmaps(ref w, _icon); break;
            case "OverlayIconPixmap" or "AttentionIconPixmap": w.WriteSignature("a(iiay)"); WritePixmaps(ref w, Array.Empty<(int, int, byte[])>()); break;
            case "ToolTip":
                w.WriteSignature("(sa(iiay)ss)");
                w.WriteStructureStart();
                w.WriteString("");
                WritePixmaps(ref w, Array.Empty<(int, int, byte[])>());
                w.WriteString("PhantomOverlay");
                w.WriteString(_tooltip);
                break;
            case "ItemIsMenu": w.WriteVariantBool(false); break;
            case "Menu": w.WriteSignature("o"); w.WriteObjectPath(MenuPath); break;
            case "XAyatanaLabel": w.WriteVariantString(_label); break;
            case "XAyatanaLabelGuide": w.WriteVariantString(""); break;
            case "XAyatanaOrderingIndex": w.WriteSignature("u"); w.WriteUInt32(0); break;
            default: return false;
        }
        return true;
    }

    // ---------------- Menu (com.canonical.dbusmenu) ----------------

    private const int IdOpen = 1, IdSep = 2, IdExit = 3;

    private static void WriteMenuItemProps(ref MessageWriter w, int id)
    {
        var d = w.WriteDictionaryStart();
        var (k, v) = id switch
        {
            0 => ("children-display", "submenu"),
            IdOpen => ("label", L.T("Abrir o PhantomOverlay")),
            IdSep => ("type", "separator"),
            IdExit => ("label", L.T("Sair")),
            _ => ("", "")
        };
        if (k.Length > 0) { w.WriteDictionaryEntryStart(); w.WriteString(k); w.WriteVariantString(v); }
        w.WriteDictionaryEnd(d);
    }

    private static void WriteMenuNode(ref MessageWriter w, int id)
    {
        w.WriteStructureStart();
        w.WriteInt32(id);
        WriteMenuItemProps(ref w, id);
        var children = w.WriteArrayStart(DBusType.Variant);
        if (id == 0)
            foreach (int c in new[] { IdOpen, IdSep, IdExit })
            {
                w.WriteSignature("(ia{sv}av)");
                WriteMenuNode(ref w, c);
            }
        w.WriteArrayEnd(children);
    }

    private void MenuClicked(int id)
    {
        if (id == IdOpen) Dispatcher.UIThread.Post(_open);
        else if (id == IdExit) Dispatcher.UIThread.Post(_exit);
    }

    // ---------------- Despacho das chamadas ----------------

    private sealed class Handler(LinuxPanelLabel owner, string path) : IPathMethodHandler
    {
        public string Path => path;
        public bool HandlesChildPaths => false;

        public ValueTask HandleMethodAsync(MethodContext context)
        {
            try { Handle(context); }
            catch { if (!context.ReplySent && !context.NoReplyExpected) context.ReplyError("org.freedesktop.DBus.Error.Failed", "erro"); }
            return default;
        }

        private void Handle(MethodContext ctx)
        {
            var req = ctx.Request;
            string iface = req.InterfaceAsString ?? "", member = req.MemberAsString ?? "";
            bool isItem = path == ItemPath;

            if (iface == "org.freedesktop.DBus.Properties")
            {
                var r = req.GetBodyReader();
                string targetIface = r.ReadString();
                if (member == "GetAll")
                {
                    var w = ctx.CreateReplyWriter("a{sv}");
                    var d = w.WriteDictionaryStart();
                    if (isItem && targetIface == ItemIface)
                        foreach (var p in ItemProps) { w.WriteDictionaryEntryStart(); w.WriteString(p); owner.WriteItemProp(ref w, p); }
                    else if (!isItem && targetIface == MenuIface)
                        foreach (var p in new[] { "Version", "TextDirection", "Status", "IconThemePath" })
                        { w.WriteDictionaryEntryStart(); w.WriteString(p); WriteMenuProp(ref w, p); }
                    w.WriteDictionaryEnd(d);
                    ctx.Reply(w.CreateMessage()); w.Dispose();
                    return;
                }
                if (member == "Get")
                {
                    string prop = r.ReadString();
                    var w = ctx.CreateReplyWriter("v");
                    bool ok = isItem ? owner.WriteItemProp(ref w, prop) : WriteMenuProp(ref w, prop);
                    if (ok) ctx.Reply(w.CreateMessage());
                    else ctx.ReplyError("org.freedesktop.DBus.Error.UnknownProperty", prop);
                    w.Dispose();
                    return;
                }
                ctx.ReplyError("org.freedesktop.DBus.Error.PropertyReadOnly", member);
                return;
            }

            if (isItem && iface == ItemIface)
            {
                switch (member)
                {
                    case "Activate" or "SecondaryActivate" or "XAyatanaSecondaryActivate":
                        Dispatcher.UIThread.Post(owner._open);
                        break;
                }
                if (!ctx.NoReplyExpected)
                {
                    var w = ctx.CreateReplyWriter(null);
                    ctx.Reply(w.CreateMessage()); w.Dispose();
                }
                return;
            }

            if (!isItem && iface == MenuIface)
            {
                switch (member)
                {
                    case "GetLayout":
                    {
                        var w = ctx.CreateReplyWriter("u(ia{sv}av)");
                        w.WriteUInt32(1);
                        WriteMenuNode(ref w, 0);
                        ctx.Reply(w.CreateMessage()); w.Dispose();
                        return;
                    }
                    case "GetGroupProperties":
                    {
                        var r = req.GetBodyReader();
                        int[] ids = r.ReadArrayOfInt32();
                        if (ids.Length == 0) ids = new[] { 0, IdOpen, IdSep, IdExit };
                        var w = ctx.CreateReplyWriter("a(ia{sv})");
                        var arr = w.WriteArrayStart(DBusType.Struct);
                        foreach (int id in ids.Where(i => i is >= 0 and <= IdExit))
                        {
                            w.WriteStructureStart();
                            w.WriteInt32(id);
                            WriteMenuItemProps(ref w, id);
                        }
                        w.WriteArrayEnd(arr);
                        ctx.Reply(w.CreateMessage()); w.Dispose();
                        return;
                    }
                    case "Event":
                    {
                        var r = req.GetBodyReader();
                        int id = r.ReadInt32();
                        string ev = r.ReadString();
                        if (ev == "clicked") owner.MenuClicked(id);
                        if (!ctx.NoReplyExpected) { var w = ctx.CreateReplyWriter(null); ctx.Reply(w.CreateMessage()); w.Dispose(); }
                        return;
                    }
                    case "EventGroup":
                    {
                        var r = req.GetBodyReader();
                        var end = r.ReadArrayStart(DBusType.Struct);
                        while (r.HasNext(end))
                        {
                            r.AlignStruct();
                            int id = r.ReadInt32();
                            string ev = r.ReadString();
                            r.ReadVariantValue();
                            r.ReadUInt32();
                            if (ev == "clicked") owner.MenuClicked(id);
                        }
                        var w = ctx.CreateReplyWriter("ai");
                        w.WriteArray(Array.Empty<int>());
                        ctx.Reply(w.CreateMessage()); w.Dispose();
                        return;
                    }
                    case "AboutToShow":
                    {
                        var w = ctx.CreateReplyWriter("b");
                        w.WriteBool(false);
                        ctx.Reply(w.CreateMessage()); w.Dispose();
                        return;
                    }
                    case "AboutToShowGroup":
                    {
                        var w = ctx.CreateReplyWriter("aiai");
                        w.WriteArray(Array.Empty<int>());
                        w.WriteArray(Array.Empty<int>());
                        ctx.Reply(w.CreateMessage()); w.Dispose();
                        return;
                    }
                }
            }
            ctx.ReplyUnknownMethodError();
        }

        private static bool WriteMenuProp(ref MessageWriter w, string name)
        {
            switch (name)
            {
                case "Version": w.WriteSignature("u"); w.WriteUInt32(3); return true;
                case "TextDirection": w.WriteVariantString("ltr"); return true;
                case "Status": w.WriteVariantString("normal"); return true;
                case "IconThemePath": w.WriteSignature("as"); w.WriteArray(Array.Empty<string>()); return true;
                default: return false;
            }
        }
    }
}
