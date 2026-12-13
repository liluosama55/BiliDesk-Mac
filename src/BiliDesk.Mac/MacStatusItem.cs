using System.Runtime.InteropServices;
using Avalonia.Threading;
using BiliDesk.Services;

namespace BiliDesk.Mac;

/// <summary>One AppKit status item owned by the desktop lifetime, not by a window.</summary>
internal sealed class MacStatusItem : IDisposable
{
    private const string ObjC = "/usr/lib/libobjc.A.dylib";
    [DllImport(ObjC)] private static extern nint objc_getClass(string name);
    [DllImport(ObjC)] private static extern nint sel_registerName(string name);
    [DllImport(ObjC)] private static extern nint objc_allocateClassPair(nint parent, string name, nuint extraBytes);
    [DllImport(ObjC)] private static extern void objc_registerClassPair(nint cls);
    [DllImport(ObjC)] private static extern byte class_addMethod(nint cls, nint selector, Callback imp, string types);
    // Use fixed signatures: CGFloat is passed in a floating-point register on arm64.
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern nint Get(nint obj, nint sel);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern void Send(nint obj, nint sel);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern void Set(nint obj, nint sel, nint value);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern nint String(nint cls, nint sel, string utf8);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern nint StatusItem(nint bar, nint sel, double length);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern nint Symbol(nint cls, nint sel, nint name, nint description);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern nint AddItem(nint menu, nint sel, nint title, nint action, nint key);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern byte Bool(nint obj, nint sel);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void Callback(nint self, nint selector, nint sender);

    private static nint Sel(string name) => sel_registerName(name);
    private static nint Text(string value) => String(objc_getClass("NSString"), Sel("stringWithUTF8String:"), value);
    private static nint Bar => Get(objc_getClass("NSStatusBar"), Sel("systemStatusBar"));
    private static readonly Callback Dispatch = OnCommand; // IMP must outlive its registered class.
    private static readonly nint Command = Sel("biliDeskCommand:");
    private static readonly Lazy<nint> TargetClass = new(() =>
    {
        var cls = objc_allocateClassPair(objc_getClass("NSObject"), "BiliDeskMenuTarget", 0);
        if (cls == 0 || class_addMethod(cls, Command, Dispatch, "v@:@") == 0)
            throw new InvalidOperationException("Cannot install status menu action");
        objc_registerClassPair(cls);
        return cls;
    });

    private static MacStatusItem? current;
    private readonly Action[] actions;
    private nint item, target;

    public const string FeedbackUrl = "https://github.com/liluosama55/BiliDesk-Mac/issues/new";
    public const string RepoUrl = "https://github.com/liluosama55/BiliDesk-Mac";

    public static void OpenFeedback() => OpenExternalUrl(FeedbackUrl);

    public static void OpenExternalUrl(string url)
    {
        try
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
                return;
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception ex) { AppLogger.Error("UI", ex, "OpenExternalUrl failed"); }
    }

    public static void ShowAbout() =>
        Set(Get(objc_getClass("NSApplication"), Sel("sharedApplication")), Sel("orderFrontStandardAboutPanel:"), 0);

    public bool IsVisible => item != 0 && Bool(item, Sel("isVisible")) != 0;

    public MacStatusItem(Action show, Action hide, Action feedback, Action quit)
    {
        Dispatcher.UIThread.VerifyAccess();
        actions = [show, hide, feedback, quit];
        try
        {
            item = Get(StatusItem(Bar, Sel("statusItemWithLength:"), -1), Sel("retain"));
            var button = Get(item, Sel("button"));
            var image = Symbol(objc_getClass("NSImage"), Sel("imageWithSystemSymbolName:accessibilityDescription:"),
                Text("play.rectangle.fill"), Text("BiliDesk Mac"));
            Set(button, Sel("setImage:"), image);
            Set(button, Sel("setToolTip:"), Text("BiliDesk Mac"));
            if (Get(button, Sel("image")) == 0) throw new InvalidOperationException("Status button has no image");

            target = Get(TargetClass.Value, Sel("new"));
            var menu = Get(objc_getClass("NSMenu"), Sel("new"));
            try
            {
                Add(menu, "显示 BiliDesk", 0);
                Add(menu, "收进菜单栏", 1);
                Set(menu, Sel("addItem:"), Get(objc_getClass("NSMenuItem"), Sel("separatorItem")));
                Add(menu, "问题反馈…", 2);
                Set(menu, Sel("addItem:"), Get(objc_getClass("NSMenuItem"), Sel("separatorItem")));
                Add(menu, "退出 BiliDesk", 3);
                Set(item, Sel("setMenu:"), menu);
                if (Get(item, Sel("menu")) == 0) throw new InvalidOperationException("Missing status menu");
            }
            finally { Send(menu, Sel("release")); }
            current = this;
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void Add(nint menu, string title, int index)
    {
        var entry = AddItem(menu, Sel("addItemWithTitle:action:keyEquivalent:"), Text(title), Command, Text(""));
        if (target == 0 || entry == 0) throw new InvalidOperationException("Missing status menu target or item");
        Set(entry, Sel("setTag:"), index);
        Set(entry, Sel("setTarget:"), target);
    }

    private static void OnCommand(nint self, nint selector, nint sender)
    {
        try
        {
            var owner = current;
            if (owner == null || owner.target != self) return;
            var action = owner.actions[(int)Get(sender, Sel("tag"))];
            // Leave NSMenu tracking before closing windows or tearing down the status item.
            Dispatcher.UIThread.Post(() => { if (owner == current) action(); });
        }
        catch (Exception ex) { AppLogger.Error("Tray", ex, "Status menu dispatch failed"); }
    }

    public void Dispose()
    {
        Dispatcher.UIThread.VerifyAccess();
        if (current == this) current = null;
        if (item != 0)
        {
            Set(item, Sel("setMenu:"), 0);
            Set(Bar, Sel("removeStatusItem:"), item);
            Send(item, Sel("release"));
            item = 0;
        }
        if (target != 0) { Send(target, Sel("release")); target = 0; }
    }
}
