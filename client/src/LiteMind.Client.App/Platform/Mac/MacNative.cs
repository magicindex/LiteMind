using System;
using System.Runtime.InteropServices;

namespace LiteMind.Client.App.Platform.Mac;

[StructLayout(LayoutKind.Sequential)]
internal struct CGPoint
{
    public double X;
    public double Y;

    public CGPoint(double x, double y)
    {
        X = x;
        Y = y;
    }
}

[StructLayout(LayoutKind.Sequential)]
internal struct CGSize
{
    public double Width;
    public double Height;

    public CGSize(double width, double height)
    {
        Width = width;
        Height = height;
    }
}

[StructLayout(LayoutKind.Sequential)]
internal struct CGRect
{
    public CGPoint Origin;
    public CGSize Size;
}

/// <summary>CGEventTap 回调：返回 eventRef 放行事件，返回 0 吞掉事件。</summary>
internal delegate IntPtr MacEventTapCallback(IntPtr proxy, uint type, IntPtr eventRef, IntPtr userInfo);

/// <summary>
/// macOS 原生接口（CoreGraphics / CoreFoundation / libobjc）。
/// 用 DllImport 直接绑定框架里的 C 函数，避免引入 cgo 或额外的原生依赖。
/// </summary>
internal static class MacNative
{
    private const string CoreGraphics =
        "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";

    private const string CoreFoundation =
        "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

    private const string ApplicationServices =
        "/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices";

    private const string ObjC = "/usr/lib/libobjc.A.dylib";
    private const string LibSystem = "/usr/lib/libSystem.B.dylib";

    // ---------- CGEventType ----------
    public const uint CGEventLeftMouseDown = 1;
    public const uint CGEventLeftMouseUp = 2;
    public const uint CGEventRightMouseDown = 3;
    public const uint CGEventRightMouseUp = 4;
    public const uint CGEventMouseMoved = 5;
    public const uint CGEventLeftMouseDragged = 6;
    public const uint CGEventRightMouseDragged = 7;
    public const uint CGEventKeyDown = 10;
    public const uint CGEventKeyUp = 11;
    public const uint CGEventFlagsChanged = 12;
    public const uint CGEventScrollWheel = 22;
    public const uint CGEventOtherMouseDown = 25;
    public const uint CGEventOtherMouseUp = 26;
    public const uint CGEventOtherMouseDragged = 27;
    public const uint CGEventTapDisabledByTimeout = 0xFFFFFFFE;
    public const uint CGEventTapDisabledByUserInput = 0xFFFFFFFF;

    // ---------- CGEventField ----------
    /// <summary>自定义标记字段：用于区分本程序注入的事件与用户真实操作。</summary>
    public const uint CGEventSourceUserData = 42;

    /// <summary>注入事件统一写入的标记值（'LM'）。</summary>
    public const long InjectMark = 0x4C4D;

    public const uint CGEventSourceStateHIDSystemState = 1;

    // ---------- CGEventFlags ----------
    public const ulong FlagShift = 0x00020000;
    public const ulong FlagControl = 0x00040000;
    public const ulong FlagAlternate = 0x00080000;
    public const ulong FlagCommand = 0x00100000;

    // ---------- CGEventTapLocation / Placement / Options ----------
    public const uint CGHIDEventTap = 0;
    public const uint CGSessionEventTap = 1;
    public const uint CGHeadInsertEventTap = 0;
    public const uint CGEventTapOptionDefault = 0;

    // ---------- 位图 ----------
    public const uint CGImageAlphaPremultipliedFirst = 2;
    public const uint CGBitmapByteOrder32Little = 2u << 12;

    public const uint CFStringEncodingUtf8 = 0x08000100;

    // ---------- Display ----------
    [DllImport(CoreGraphics)]
    public static extern uint CGMainDisplayID();

    [DllImport(CoreGraphics)]
    public static extern CGRect CGDisplayBounds(uint display);

    [DllImport(CoreGraphics)]
    public static extern nuint CGDisplayPixelsWide(uint display);

    [DllImport(CoreGraphics)]
    public static extern nuint CGDisplayPixelsHigh(uint display);

    [DllImport(CoreGraphics)]
    public static extern IntPtr CGDisplayCreateImage(uint display);

    [DllImport(CoreGraphics)]
    public static extern int CGGetDisplaysWithPoint(CGPoint point, uint maxDisplays, [Out] uint[] displays, out uint count);

    [DllImport(CoreGraphics)]
    public static extern int CGGetActiveDisplayList(uint maxDisplays, [Out] uint[] displays, out uint count);

    [DllImport(CoreGraphics)]
    public static extern int CGDisplayHideCursor(uint display);

    [DllImport(CoreGraphics)]
    public static extern int CGDisplayShowCursor(uint display);

    // ---------- CGImage / 位图上下文 ----------
    [DllImport(CoreGraphics)]
    public static extern void CGImageRelease(IntPtr image);

    [DllImport(CoreGraphics)]
    public static extern nuint CGImageGetWidth(IntPtr image);

    [DllImport(CoreGraphics)]
    public static extern nuint CGImageGetHeight(IntPtr image);

    [DllImport(CoreGraphics)]
    public static extern IntPtr CGImageCreateWithImageInRect(IntPtr image, CGRect rect);

    [DllImport(CoreGraphics)]
    public static extern IntPtr CGColorSpaceCreateDeviceRGB();

    [DllImport(CoreGraphics)]
    public static extern void CGColorSpaceRelease(IntPtr space);

    [DllImport(CoreGraphics)]
    public static extern IntPtr CGBitmapContextCreate(IntPtr data, nuint width, nuint height,
        nuint bitsPerComponent, nuint bytesPerRow, IntPtr space, uint bitmapInfo);

    [DllImport(CoreGraphics)]
    public static extern void CGContextDrawImage(IntPtr context, CGRect rect, IntPtr image);

    [DllImport(CoreGraphics)]
    public static extern void CGContextRelease(IntPtr context);

    // ---------- 事件注入 ----------
    [DllImport(CoreGraphics)]
    public static extern IntPtr CGEventCreate(IntPtr eventRef);

    [DllImport(CoreGraphics)]
    public static extern IntPtr CGEventCreateMouseEvent(IntPtr source, uint mouseType, CGPoint position, uint mouseButton);

    [DllImport(CoreGraphics)]
    public static extern IntPtr CGEventCreateKeyboardEvent(IntPtr source, ushort virtualKey, [MarshalAs(UnmanagedType.I1)] bool keyDown);

    [DllImport(CoreGraphics)]
    public static extern IntPtr CGEventSourceCreate(uint stateId);

    [DllImport(CoreGraphics)]
    public static extern void CGEventPost(uint tap, IntPtr eventRef);

    [DllImport(CoreGraphics)]
    public static extern void CGEventSetIntegerValueField(IntPtr eventRef, uint field, long value);

    [DllImport(CoreGraphics)]
    public static extern long CGEventGetIntegerValueField(IntPtr eventRef, uint field);

    [DllImport(CoreGraphics)]
    public static extern CGPoint CGEventGetLocation(IntPtr eventRef);

    [DllImport(CoreGraphics)]
    public static extern ulong CGEventGetFlags(IntPtr eventRef);

    [DllImport(CoreGraphics)]
    public static extern void CGEventSetFlags(IntPtr eventRef, ulong flags);

    [DllImport(CoreGraphics)]
    public static extern void CGEventKeyboardSetUnicodeString(IntPtr eventRef, nuint length,
        [MarshalAs(UnmanagedType.LPArray)] ushort[] unicodeString);

    [DllImport(CoreGraphics)]
    public static extern int CGWarpMouseCursorPosition(CGPoint newCursorPosition);

    [DllImport(CoreGraphics)]
    public static extern int CGAssociateMouseAndMouseCursorPosition(int connected);

    // ---------- 事件监听 ----------
    [DllImport(CoreGraphics)]
    public static extern IntPtr CGEventTapCreate(uint tap, uint place, uint options, ulong eventsOfInterest,
        IntPtr callback, IntPtr userInfo);

    [DllImport(CoreGraphics)]
    public static extern void CGEventTapEnable(IntPtr tap, [MarshalAs(UnmanagedType.I1)] bool enable);

    // ---------- 窗口列表 ----------
    [DllImport(CoreGraphics)]
    public static extern IntPtr CGWindowListCopyWindowInfo(uint option, uint relativeToWindow);

    [DllImport(CoreGraphics)]
    [return: MarshalAs(UnmanagedType.I1)]
    public static extern bool CGRectMakeWithDictionaryRepresentation(IntPtr dictionary, out CGRect rect);

    // ---------- 权限 ----------
    /// <summary>是否已被授予「辅助功能」权限（全局事件监听必需）。</summary>
    [DllImport(ApplicationServices)]
    [return: MarshalAs(UnmanagedType.I1)]
    public static extern bool AXIsProcessTrusted();

    /// <summary>是否已被授予「屏幕录制」权限（截屏找图必需），只查询不弹窗。</summary>
    [DllImport(CoreGraphics)]
    [return: MarshalAs(UnmanagedType.I1)]
    public static extern bool CGPreflightScreenCaptureAccess();

    /// <summary>请求「屏幕录制」权限（首次调用会弹系统授权对话框）。</summary>
    [DllImport(CoreGraphics)]
    [return: MarshalAs(UnmanagedType.I1)]
    public static extern bool CGRequestScreenCaptureAccess();

    // ---------- CoreFoundation ----------
    [DllImport(CoreFoundation)]
    public static extern nint CFArrayGetCount(IntPtr array);

    [DllImport(CoreFoundation)]
    public static extern IntPtr CFArrayGetValueAtIndex(IntPtr array, nint index);

    [DllImport(CoreFoundation)]
    public static extern IntPtr CFDictionaryGetValue(IntPtr dictionary, IntPtr key);

    [DllImport(CoreFoundation)]
    [return: MarshalAs(UnmanagedType.I1)]
    public static extern bool CFNumberGetValue(IntPtr number, nint numberType, out double value);

    [DllImport(CoreFoundation)]
    [return: MarshalAs(UnmanagedType.I1)]
    public static extern bool CFStringGetCString(IntPtr str, byte[] buffer, nint bufferSize, uint encoding);

    [DllImport(CoreFoundation)]
    public static extern void CFRelease(IntPtr cf);

    [DllImport(CoreFoundation)]
    public static extern IntPtr CFRunLoopGetCurrent();

    [DllImport(CoreFoundation)]
    public static extern void CFRunLoopRun();

    [DllImport(CoreFoundation)]
    public static extern void CFRunLoopStop(IntPtr runLoop);

    [DllImport(CoreFoundation)]
    public static extern IntPtr CFMachPortCreateRunLoopSource(IntPtr allocator, IntPtr port, nint order);

    [DllImport(CoreFoundation)]
    public static extern void CFRunLoopAddSource(IntPtr runLoop, IntPtr source, IntPtr mode);

    // ---------- libobjc ----------
    [DllImport(ObjC)]
    public static extern IntPtr sel_registerName(string name);

    [DllImport(ObjC)]
    public static extern IntPtr objc_getClass(string name);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    public static extern IntPtr objc_msgSend(IntPtr receiver, IntPtr selector);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    public static extern IntPtr objc_msgSend_ulong(IntPtr receiver, IntPtr selector, nuint value);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    public static extern void objc_msgSend_byte(IntPtr receiver, IntPtr selector, byte value);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    public static extern void objc_msgSend_long(IntPtr receiver, IntPtr selector, nint value);

    [DllImport(ObjC)]
    public static extern IntPtr object_getClass(IntPtr instance);

    [DllImport(ObjC)]
    public static extern IntPtr class_getName(IntPtr cls);

    [DllImport(ObjC)]
    public static extern IntPtr class_getSuperclass(IntPtr cls);

    // ---------- dlsym：读取框架导出的常量 ----------
    [DllImport(LibSystem)]
    public static extern IntPtr dlopen(string path, int mode);

    [DllImport(LibSystem)]
    public static extern IntPtr dlsym(IntPtr handle, string symbol);
}

/// <summary>框架导出常量（CFStringRef / CFStringRef 模式串），启动时用 dlsym 取一次。</summary>
internal static class MacConstants
{
    private static readonly Lazy<IntPtr> _runLoopCommonModes =
        new(() => Read("kCFRunLoopCommonModes", MacNative.dlopen(
            "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation", 2)));

    private static readonly Lazy<IntPtr> _ownerName = new(() => ReadCg("kCGWindowOwnerName"));
    private static readonly Lazy<IntPtr> _windowName = new(() => ReadCg("kCGWindowName"));
    private static readonly Lazy<IntPtr> _bounds = new(() => ReadCg("kCGWindowBounds"));
    private static readonly Lazy<IntPtr> _ownerPid = new(() => ReadCg("kCGWindowOwnerPID"));
    private static readonly Lazy<IntPtr> _layer = new(() => ReadCg("kCGWindowLayer"));
    private static readonly Lazy<IntPtr> _number = new(() => ReadCg("kCGWindowNumber"));

    public static IntPtr RunLoopCommonModes => _runLoopCommonModes.Value;
    public static IntPtr WindowOwnerName => _ownerName.Value;
    public static IntPtr WindowName => _windowName.Value;
    public static IntPtr WindowBounds => _bounds.Value;
    public static IntPtr WindowOwnerPid => _ownerPid.Value;
    public static IntPtr WindowLayer => _layer.Value;
    public static IntPtr WindowNumber => _number.Value;

    private static IntPtr ReadCg(string symbol) => Read(symbol, MacNative.dlopen(
        "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics", 2));

    private static IntPtr Read(string symbol, IntPtr handle)
    {
        if (handle == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }
        var address = MacNative.dlsym(handle, symbol);
        return address == IntPtr.Zero ? IntPtr.Zero : Marshal.ReadIntPtr(address);
    }
}
