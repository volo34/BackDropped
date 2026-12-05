using System.ComponentModel;
using System.Runtime.InteropServices;

namespace BackDropped.ShellExtension;

/// <summary>Lettura delle voci di un HMENU e impostazione della loro bitmap (hbmpItem).</summary>
internal static class NativeMenu
{
    public readonly struct Entry
    {
        public Entry(string text, IntPtr subMenu)
        {
            Text = text;
            SubMenu = subMenu;
        }

        public string Text { get; }
        public IntPtr SubMenu { get; }
    }

    public static uint Count(IntPtr hMenu)
    {
        var n = GetMenuItemCount(hMenu);
        return n < 0 ? 0 : (uint)n;
    }

    public static Entry Item(IntPtr hMenu, uint position)
    {
        var buffer = Marshal.AllocHGlobal(512 * 2);
        try
        {
            var info = new MENUITEMINFO
            {
                cbSize = Marshal.SizeOf<MENUITEMINFO>(),
                fMask = MIIM_FTYPE | MIIM_STRING | MIIM_SUBMENU,
                dwTypeData = buffer,
                cch = 511,
            };
            if (!GetMenuItemInfo(hMenu, position, true, ref info)) throw new Win32Exception(Marshal.GetLastWin32Error());
            var text = (info.fType & MFT_SEPARATOR) != 0 ? "" : Marshal.PtrToStringUni(buffer) ?? "";
            return new Entry(text, info.hSubMenu);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    public static void SetBitmap(IntPtr hMenu, uint position, IntPtr hbitmap)
    {
        if (hbitmap == IntPtr.Zero) return;
        var info = new MENUITEMINFO
        {
            cbSize = Marshal.SizeOf<MENUITEMINFO>(),
            fMask = MIIM_BITMAP,
            hbmpItem = hbitmap,
        };
        if (!SetMenuItemInfo(hMenu, position, true, ref info)) throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    private const uint MIIM_SUBMENU = 0x4, MIIM_STRING = 0x40, MIIM_BITMAP = 0x80, MIIM_FTYPE = 0x100;
    private const uint MFT_SEPARATOR = 0x800;

    [StructLayout(LayoutKind.Sequential)]
    private struct MENUITEMINFO
    {
        public int cbSize;
        public uint fMask, fType, fState, wID;
        public IntPtr hSubMenu, hbmpChecked, hbmpUnchecked, dwItemData, dwTypeData;
        public int cch;
        public IntPtr hbmpItem;
    }

    [DllImport("user32.dll")]
    private static extern int GetMenuItemCount(IntPtr hMenu);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetMenuItemInfo(IntPtr hMenu, uint item, bool byPosition, ref MENUITEMINFO info);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetMenuItemInfo(IntPtr hMenu, uint item, bool byPosition, ref MENUITEMINFO info);
}
