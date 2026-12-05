using System.Runtime.InteropServices;

namespace BackDropped.ShellExtension.Tests;

/// <summary>
/// Chiamate COM "a mano", attraverso le vtable, come le fa Esplora risorse: l'estensione si
/// raggiunge solo dal suo IUnknown (CCW), e un'eccezione che uscisse da un metodo diventerebbe
/// un HRESULT di errore, non un'eccezione qui.
/// </summary>
internal static class Native
{
    public static readonly Guid IID_IShellExtInit = new("000214E8-0000-0000-C000-000000000046");
    public static readonly Guid IID_IContextMenu = new("000214E4-0000-0000-C000-000000000046");
    public static readonly Guid IID_IDataObject = new("0000010e-0000-0000-C000-000000000046");
    public static readonly Guid BHID_DataObject = new("B8C0BD9F-ED24-455c-83E6-D5390C4FE8C4");

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int InitializeFn(IntPtr self, IntPtr pidlFolder, IntPtr dataObject, IntPtr hkeyProgId);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int QueryContextMenuFn(IntPtr self, IntPtr hmenu, uint indexMenu, uint idCmdFirst, uint idCmdLast, uint flags);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int InvokeCommandFn(IntPtr self, IntPtr info);

    private static T Method<T>(IntPtr itf, int slot) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(itf), slot * IntPtr.Size));

    public static IntPtr QueryInterface(object obj, Guid iid)
    {
        var unk = Marshal.GetIUnknownForObject(obj);
        try
        {
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(unk, ref iid, out var itf));
            return itf;
        }
        finally
        {
            Marshal.Release(unk);
        }
    }

    public static int Initialize(IntPtr shellExtInit, IntPtr dataObject) =>
        Method<InitializeFn>(shellExtInit, 3)(shellExtInit, IntPtr.Zero, dataObject, IntPtr.Zero);

    public static int QueryContextMenu(IntPtr contextMenu, IntPtr hmenu, uint first, uint last, uint flags = 0, uint indexMenu = 0) =>
        Method<QueryContextMenuFn>(contextMenu, 3)(contextMenu, hmenu, indexMenu, first, last, flags);

    public const uint CMF_DEFAULTONLY = 0x1;
    public const int CMIC_MASK_FLAG_NO_UI = 0x400;
    public const int CMIC_MASK_UNICODE = 0x4000;

    /// <summary>
    /// InvokeCommand con CMINVOKECOMMANDINFOEX: verbo per indice o stringa (ANSI e, con
    /// CMIC_MASK_UNICODE, anche Unicode) e maschera a scelta.
    /// </summary>
    public static int InvokeCommandEx(IntPtr contextMenu, int? index, string? verb, int mask)
    {
        var ansi = verb is null ? IntPtr.Zero : Marshal.StringToHGlobalAnsi(verb);
        var wide = verb is null ? IntPtr.Zero : Marshal.StringToHGlobalUni(verb);
        var info = new CMINVOKECOMMANDINFOEX
        {
            cbSize = Marshal.SizeOf<CMINVOKECOMMANDINFOEX>(),
            fMask = mask,
            lpVerb = index is { } i ? new IntPtr(i) : ansi,
            lpVerbW = index is { } j ? new IntPtr(j) : wide,
            nShow = 1,
        };
        var mem = Marshal.AllocHGlobal(info.cbSize);
        try
        {
            Marshal.StructureToPtr(info, mem, false);
            return Method<InvokeCommandFn>(contextMenu, 4)(contextMenu, mem);
        }
        finally
        {
            Marshal.FreeHGlobal(mem);
            if (ansi != IntPtr.Zero) Marshal.FreeHGlobal(ansi);
            if (wide != IntPtr.Zero) Marshal.FreeHGlobal(wide);
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetCommandStringFn(IntPtr self, UIntPtr idCmd, uint type, IntPtr reserved, IntPtr name, uint cch);

    /// <summary>IContextMenu::GetCommandString (slot 5) con un buffer da 260 caratteri.</summary>
    public static int GetCommandString(IntPtr contextMenu, uint idCmd, uint type)
    {
        var buffer = Marshal.AllocHGlobal(520);
        try
        {
            Marshal.WriteInt64(buffer, 0);
            return Method<GetCommandStringFn>(contextMenu, 5)(contextMenu, new UIntPtr(idCmd), type, IntPtr.Zero, buffer, 260);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int HandleMenuMsg2Fn(IntPtr self, uint msg, IntPtr wParam, IntPtr lParam, IntPtr plResult);

    public static readonly Guid IID_IContextMenu3 = new("BCFCE0A0-EC17-11d0-8D10-00A0C90F2719");

    /// <summary>IContextMenu3::HandleMenuMsg2 (slot 7, l'unico metodo che Esplora chiama su IContextMenu3).</summary>
    public static int HandleMenuMsg2(IntPtr cm3, uint msg, IntPtr wParam, IntPtr lParam, IntPtr plResult) =>
        Method<HandleMenuMsg2Fn>(cm3, 7)(cm3, msg, wParam, lParam, plResult);

    /// <summary>Un data object con CF_HDROP fatto da WinForms: i percorsi non devono esistere.</summary>
    public static IntPtr FileDropDataObject(string[] paths)
    {
        var managed = new System.Windows.Forms.DataObject(System.Windows.Forms.DataFormats.FileDrop, paths);
        return Marshal.GetComInterfaceForObject(managed, typeof(System.Runtime.InteropServices.ComTypes.IDataObject));
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern bool AppendMenu(IntPtr hmenu, uint flags, UIntPtr id, string text);

    [StructLayout(LayoutKind.Sequential)]
    private struct CMINVOKECOMMANDINFOEX
    {
        public int cbSize;
        public int fMask;
        public IntPtr hwnd;
        public IntPtr lpVerb;
        public IntPtr lpParameters;
        public IntPtr lpDirectory;
        public int nShow;
        public int dwHotKey;
        public IntPtr hIcon;
        public IntPtr lpTitle;
        public IntPtr lpVerbW;
        public IntPtr lpParametersW;
        public IntPtr lpDirectoryW;
        public IntPtr lpTitleW;
        public int ptInvokeX, ptInvokeY;
    }

    /// <summary>InvokeCommand con il verbo per indice (lo scostamento dall'idCmdFirst), come fa Esplora dopo un clic.</summary>
    public static int InvokeCommand(IntPtr contextMenu, int offset)
    {
        var info = new CMINVOKECOMMANDINFO
        {
            cbSize = Marshal.SizeOf<CMINVOKECOMMANDINFO>(),
            lpVerb = new IntPtr(offset),
            nShow = 1,
        };
        var mem = Marshal.AllocHGlobal(info.cbSize);
        try
        {
            Marshal.StructureToPtr(info, mem, false);
            return Method<InvokeCommandFn>(contextMenu, 4)(contextMenu, mem);
        }
        finally
        {
            Marshal.FreeHGlobal(mem);
        }
    }

    /// <summary>Un data object vero della shell (lo stesso tipo che Esplora passa a Initialize).</summary>
    public static IntPtr ShellDataObject(IReadOnlyList<string> paths)
    {
        var pidls = new IntPtr[paths.Count];
        try
        {
            for (var i = 0; i < paths.Count; i++)
                Marshal.ThrowExceptionForHR(SHParseDisplayName(paths[i], IntPtr.Zero, out pidls[i], 0, out _));
            Marshal.ThrowExceptionForHR(SHCreateShellItemArrayFromIDLists((uint)pidls.Length, pidls, out var array));
            try
            {
                var bhid = BHID_DataObject;
                var iid = IID_IDataObject;
                Marshal.ThrowExceptionForHR(array.BindToHandler(IntPtr.Zero, ref bhid, ref iid, out var dataObject));
                return dataObject;
            }
            finally
            {
                Marshal.ReleaseComObject(array);
            }
        }
        finally
        {
            foreach (var p in pidls) if (p != IntPtr.Zero) Marshal.FreeCoTaskMem(p);
        }
    }

    // ---- lettura del menu ----

    public sealed record MenuItem(uint Id, string Text, bool Separator, IntPtr SubMenu, IntPtr Bitmap);

    public static List<MenuItem> Items(IntPtr hmenu)
    {
        var result = new List<MenuItem>();
        var count = GetMenuItemCount(hmenu);
        for (var i = 0; i < count; i++)
        {
            var info = new MENUITEMINFO
            {
                cbSize = Marshal.SizeOf<MENUITEMINFO>(),
                fMask = MIIM_FTYPE | MIIM_ID | MIIM_SUBMENU | MIIM_BITMAP | MIIM_STRING,
                dwTypeData = Marshal.AllocHGlobal(1024),
                cch = 511,
            };
            try
            {
                if (!GetMenuItemInfo(hmenu, (uint)i, true, ref info)) throw new InvalidOperationException("GetMenuItemInfo");
                var separator = (info.fType & MFT_SEPARATOR) != 0;
                var text = separator ? "" : Marshal.PtrToStringUni(info.dwTypeData) ?? "";
                result.Add(new MenuItem(info.wID, text, separator, info.hSubMenu, info.hbmpItem));
            }
            finally
            {
                Marshal.FreeHGlobal(info.dwTypeData);
            }
        }
        return result;
    }

    /// <summary>I pixel BGRA di una bitmap del menu (dall'alto in basso) e i bit per pixel.</summary>
    public static (int Width, int Height, int Bpp, byte[] Bgra) Pixels(IntPtr hbitmap)
    {
        var bm = new BITMAP();
        if (GetObject(hbitmap, Marshal.SizeOf<BITMAP>(), ref bm) == 0) throw new InvalidOperationException("GetObject");
        var bi = new BITMAPINFOHEADER
        {
            biSize = Marshal.SizeOf<BITMAPINFOHEADER>(),
            biWidth = bm.bmWidth,
            biHeight = -bm.bmHeight,
            biPlanes = 1,
            biBitCount = 32,
        };
        var bytes = new byte[bm.bmWidth * bm.bmHeight * 4];
        var dc = GetDC(IntPtr.Zero);
        try
        {
            if (GetDIBits(dc, hbitmap, 0, (uint)bm.bmHeight, bytes, ref bi, 0) == 0) throw new InvalidOperationException("GetDIBits");
        }
        finally
        {
            ReleaseDC(IntPtr.Zero, dc);
        }
        return (bm.bmWidth, bm.bmHeight, bm.bmBitsPixel, bytes);
    }

    public static int GdiObjects() => (int)GetGuiResources(System.Diagnostics.Process.GetCurrentProcess().Handle, 0);
    public static int UserObjects() => (int)GetGuiResources(System.Diagnostics.Process.GetCurrentProcess().Handle, 1);

    private const uint MIIM_ID = 0x2, MIIM_SUBMENU = 0x4, MIIM_STRING = 0x40, MIIM_BITMAP = 0x80, MIIM_FTYPE = 0x100;
    private const uint MFT_SEPARATOR = 0x800;

    [StructLayout(LayoutKind.Sequential)]
    private struct CMINVOKECOMMANDINFO
    {
        public int cbSize;
        public int fMask;
        public IntPtr hwnd;
        public IntPtr lpVerb;
        public IntPtr lpParameters;
        public IntPtr lpDirectory;
        public int nShow;
        public int dwHotKey;
        public IntPtr hIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MENUITEMINFO
    {
        public int cbSize;
        public uint fMask, fType, fState, wID;
        public IntPtr hSubMenu, hbmpChecked, hbmpUnchecked, dwItemData, dwTypeData;
        public int cch;
        public IntPtr hbmpItem;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAP
    {
        public int bmType, bmWidth, bmHeight, bmWidthBytes;
        public ushort bmPlanes, bmBitsPixel;
        public IntPtr bmBits;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public int biSize, biWidth, biHeight;
        public short biPlanes, biBitCount;
        public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
        // BITMAPINFO: spazio per i colori (non usati a 32 bpp ma GetDIBits puo' scriverli).
        public int c0, c1, c2;
    }

    [ComImport, Guid("b63ea76d-1f85-456f-a19c-48159efa858b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemArray
    {
        [PreserveSig]
        int BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppvOut);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHParseDisplayName(string name, IntPtr bindingContext, out IntPtr pidl, uint sfgaoIn, out uint sfgaoOut);

    [DllImport("shell32.dll")]
    private static extern int SHCreateShellItemArrayFromIDLists(uint cidl, IntPtr[] rgpidl, out IShellItemArray ppsiItemArray);

    [DllImport("user32.dll")]
    public static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll")]
    public static extern bool DestroyMenu(IntPtr hmenu);

    [DllImport("user32.dll")]
    private static extern int GetMenuItemCount(IntPtr hmenu);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMenuItemInfo(IntPtr hmenu, uint item, bool byPosition, ref MENUITEMINFO info);

    [DllImport("gdi32.dll")]
    private static extern int GetObject(IntPtr h, int size, ref BITMAP bm);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(IntPtr hdc, IntPtr hbm, uint start, uint lines, byte[] bits, ref BITMAPINFOHEADER bi, uint usage);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);

    [DllImport("user32.dll")]
    private static extern uint GetGuiResources(IntPtr process, uint flags);
}
