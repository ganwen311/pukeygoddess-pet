using System.Runtime.InteropServices;
using System.Text;

namespace FxePet.Platform.Mac;

/// <summary>
/// Thin Objective-C runtime + CoreGraphics + CoreAudio interop layer.
/// Everything here is macOS-only; on Windows these entry points are simply never invoked.
/// </summary>
internal static class MacInterop
{
    private const string ObjC = "/usr/lib/libobjc.A.dylib";
    private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const string CoreAudio = "/System/Library/Frameworks/CoreAudio.framework/CoreAudio";
    private const string LibSystem = "/usr/lib/libSystem.B.dylib";

    // 鈹€鈹€ Objective-C runtime 鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€
    [DllImport(ObjC)] internal static extern IntPtr objc_getClass(string name);
    [DllImport(ObjC)] internal static extern IntPtr sel_registerName(string name);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    internal static extern IntPtr Send0(IntPtr receiver, IntPtr selector);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    internal static extern IntPtr SendPtr(IntPtr receiver, IntPtr selector, IntPtr arg);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    internal static extern void SendVoidLong(IntPtr receiver, IntPtr selector, long arg);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    internal static extern void SendVoidULong(IntPtr receiver, IntPtr selector, ulong arg);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    internal static extern void SendVoidBool(IntPtr receiver, IntPtr selector, byte arg);

    internal static void SetBool(IntPtr window, string selector, bool value)
        => SendVoidBool(window, sel_registerName(selector), value ? (byte)1 : (byte)0);

    internal static void SetLong(IntPtr window, string selector, long value)
        => SendVoidLong(window, sel_registerName(selector), value);

    internal static void SetULong(IntPtr window, string selector, ulong value)
        => SendVoidULong(window, sel_registerName(selector), value);

    // 鈹€鈹€ CoreFoundation 鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€
    internal const uint Utf8 = 0x08000100;
    internal const int NumberDoubleType = 13;
    internal const int NumberIntType = 9;
    internal const int NumberSInt64Type = 4;

    [DllImport(CoreFoundation)] internal static extern int CFArrayGetCount(IntPtr array);
    [DllImport(CoreFoundation)] internal static extern IntPtr CFArrayGetValueAtIndex(IntPtr array, int index);
    [DllImport(CoreFoundation)] internal static extern IntPtr CFDictionaryGetValue(IntPtr dict, IntPtr key);
    [DllImport(CoreFoundation)] internal static extern IntPtr CFStringCreateWithCString(IntPtr allocator, string cStr, uint encoding);
    [DllImport(CoreFoundation)] internal static extern bool CFStringGetCString(IntPtr str, byte[] buffer, int bufferSize, uint encoding);
    [DllImport(CoreFoundation)] internal static extern bool CFNumberGetValue(IntPtr number, int type, out double value);
    [DllImport(CoreFoundation)] internal static extern bool CFNumberGetValue(IntPtr number, int type, out int value);
    [DllImport(CoreFoundation)] internal static extern bool CFNumberGetValue(IntPtr number, int type, out long value);
    [DllImport(CoreFoundation)] internal static extern void CFRelease(IntPtr obj);

    // 鈹€鈹€ CoreGraphics windows / displays / events 鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€
    internal const uint WindowListOnScreenOnly = 1 << 0;
    internal const uint WindowListExcludeDesktopElements = 1 << 4;

    [DllImport(CoreGraphics)]
    internal static extern IntPtr CGWindowListCopyWindowInfo(uint option, uint relativeToWindow);

    [StructLayout(LayoutKind.Sequential)]
    internal struct CGPoint { public double X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct CGSize { public double Width, Height; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct CGRect { public CGPoint Origin; public CGSize Size; }

    [DllImport(CoreGraphics)]
    internal static extern IntPtr CGEventCreate(IntPtr source);

    [DllImport(CoreGraphics)]
    internal static extern CGPoint CGEventGetLocation(IntPtr @event);

    [DllImport(CoreGraphics)]
    internal static extern int CGGetActiveDisplayList(uint maxDisplays, uint[] activeDisplays, out uint displayCount);

    [DllImport(CoreGraphics)]
    internal static extern CGRect CGDisplayBounds(uint display);

    [DllImport(CoreGraphics)]
    internal static extern bool CGDisplayIsMain(uint display);

    [DllImport(CoreGraphics)]
    internal static extern uint CGMainDisplayID();

    [DllImport(CoreGraphics)]
    internal static extern nuint CGDisplayPixelsWide(uint display);

    [DllImport(CoreGraphics)]
    internal static extern nuint CGDisplayPixelsHigh(uint display);

    // 鈹€鈹€ CoreAudio (HAL) 鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€
    internal const uint AudioObjectPropertyScopeGlobal = 0x676C6F62; // 'glob'

    internal static uint FourCC(string s)
        => (uint)((s[0] << 24) | (s[1] << 16) | (s[2] << 8) | s[3]);

    [StructLayout(LayoutKind.Sequential)]
    internal struct AudioObjectPropertyAddress
    {
        public uint Selector;
        public uint Scope;
        public uint Element;
    }

    [DllImport(CoreAudio)]
    internal static extern int AudioObjectGetPropertyData(
        uint objectId,
        ref AudioObjectPropertyAddress address,
        uint qualifierDataSize,
        IntPtr qualifierData,
        ref uint dataSize,
        IntPtr outData);

    // 鈹€鈹€ dlsym helpers for the kCGWindow* CFString constants 鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€
    [DllImport(LibSystem)]
    private static extern IntPtr dlopen(string path, int mode);

    [DllImport(LibSystem)]
    private static extern IntPtr dlsym(IntPtr handle, string symbol);

    private static readonly Dictionary<string, IntPtr> _symbolCache = new();
    private static readonly object _symbolLock = new();

    /// <summary>Resolves an exported CoreGraphics data symbol (e.g. "kCGWindowBounds").</summary>
    internal static IntPtr Symbol(string name)
    {
        lock (_symbolLock)
        {
            if (_symbolCache.TryGetValue(name, out var cached))
                return cached;

            IntPtr handle = dlopen(CoreGraphics, 2 /* RTLD_NOW */);
            IntPtr addr = IntPtr.Zero;
            if (handle != IntPtr.Zero)
            {
                IntPtr slot = dlsym(handle, name);
                if (slot != IntPtr.Zero)
                    addr = Marshal.ReadIntPtr(slot); // dereference the CFStringRef global
            }

            // Fallback: the value of every kCGWindow* CFString global is exactly its symbol name,
            // so build an equivalent CFString if dlsym/deref failed. Avoids "0 windows" if the
            // exported data symbol layout ever changes.
            if (addr == IntPtr.Zero)
                addr = CFStringCreateWithCString(IntPtr.Zero, name, Utf8);

            _symbolCache[name] = addr;
            return addr;
        }
    }
}
