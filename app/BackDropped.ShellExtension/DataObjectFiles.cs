using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace BackDropped.ShellExtension;

/// <summary>
/// La selezione dal data object che Esplora passa a IShellExtInit.Initialize, senza toccare il
/// disco per ogni file. SharpShell la legge con un buffer di 260 caratteri e tronca i percorsi
/// lunghi (review M3); qui ogni percorso si legge alla sua lunghezza.
/// </summary>
internal static class DataObjectFiles
{
    private const short CF_HDROP = 15;
    private const uint SIATTRIBFLAGS_OR = 0x2;
    private const uint SFGAO_FOLDER = 0x20000000;

    /// <summary>I percorsi in CF_HDROP; vuoto se il data object non ha file (elementi virtuali, testo...).</summary>
    public static IReadOnlyList<string> Paths(IntPtr pDataObj)
    {
        var dataObject = (IDataObject)Marshal.GetObjectForIUnknown(pDataObj);
        try
        {
            var format = new FORMATETC
            {
                cfFormat = CF_HDROP,
                dwAspect = DVASPECT.DVASPECT_CONTENT,
                lindex = -1,
                tymed = TYMED.TYMED_HGLOBAL,
            };
            if (dataObject.QueryGetData(ref format) != 0) return [];
            dataObject.GetData(ref format, out var medium);
            try
            {
                var hDrop = medium.unionmember;
                if (hDrop == IntPtr.Zero) return [];
                var count = DragQueryFileW(hDrop, uint.MaxValue, null, 0);
                var paths = new List<string>((int)count);
                for (var i = 0u; i < count; i++)
                {
                    var length = DragQueryFileW(hDrop, i, null, 0);
                    if (length == 0) continue;
                    var sb = new StringBuilder((int)length + 1);
                    if (DragQueryFileW(hDrop, i, sb, length + 1) > 0) paths.Add(sb.ToString());
                }
                return paths;
            }
            finally
            {
                ReleaseStgMedium(ref medium);
            }
        }
        finally
        {
            // L'RCW si libera subito invece di aspettare il GC di Esplora (se l'oggetto e' gestito
            // nello stesso processo, come nell'harness, non c'e' un RCW da liberare).
            if (Marshal.IsComObject(dataObject)) Marshal.ReleaseComObject(dataObject);
        }
    }

    /// <summary>
    /// Vero se almeno un elemento e' una cartella, chiesto alla shell (SFGAO_FOLDER) che di solito
    /// lo sa gia' senza andare sul disco. Se la shell non risponde: falso. Il caso raro di una
    /// cartella chiamata "album.jpg" finirebbe allora all'app, che la rifiuta come file illeggibile.
    /// </summary>
    public static bool AnyFolder(IntPtr pDataObj)
    {
        var iid = typeof(IShellItemArray).GUID;
        if (SHCreateShellItemArrayFromDataObject(pDataObj, ref iid, out var array) != 0 || array is null) return false;
        try
        {
            return array.GetAttributes(SIATTRIBFLAGS_OR, SFGAO_FOLDER, out var attributes) >= 0
                && (attributes & SFGAO_FOLDER) != 0;
        }
        finally
        {
            Marshal.ReleaseComObject(array);
        }
    }

    [ComImport, Guid("b63ea76d-1f85-456f-a19c-48159efa858b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemArray
    {
        [PreserveSig] int BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppvOut);
        [PreserveSig] int GetPropertyStore(int flags, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int GetPropertyDescriptionList(IntPtr keyType, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int GetAttributes(uint attribFlags, uint sfgaoMask, out uint psfgaoAttribs);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint DragQueryFileW(IntPtr hDrop, uint iFile, StringBuilder? lpszFile, uint cch);

    [DllImport("shell32.dll")]
    private static extern int SHCreateShellItemArrayFromDataObject(IntPtr pdo, ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItemArray? ppv);

    [DllImport("ole32.dll")]
    private static extern void ReleaseStgMedium(ref STGMEDIUM medium);
}
