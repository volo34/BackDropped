using System.ComponentModel;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using Microsoft.Win32;
using BackDropped.Core;
using SharpShell.Interop;
using SharpShell.SharpContextMenu;
using static BackDropped.Core.Lang;

namespace BackDropped.ShellExtension;

/// <summary>
/// "Rimuovi sfondo" nel menu del tasto destro (quello classico: su Windows 11 sta sotto "Mostra
/// altre opzioni"). Vive dentro explorer.exe: ogni metodo chiamato da Esplora risorse ingoia le
/// proprie eccezioni e le scrive in shell.log, e fuori da qui non si fa altro lavoro che leggere
/// le impostazioni e lanciare l'app. Sul thread di Esplora nessun accesso al disco per file
/// selezionato: percorsi e "e' una cartella?" vengono dal data object.
/// </summary>
[ComVisible(true)]
[Guid(ShellMenu.ClsidString)]
[SharpShell.Attributes.DisplayName(AppIdentity.DisplayName)]
public sealed class BackDroppedMenu : SharpContextMenu, IShellExtInit, IContextMenu
{
    /// <summary>Dove sta BackDropped.exe: lo scrive la registrazione (valore AppPath della CLSID).</summary>
    internal static Func<string?> AppPathSource { get; set; } = ReadAppPath;

    /// <summary>Come mostrare un errore all'utente (finestra, messaggio). Sostituibile nei test.</summary>
    internal static Action<IntPtr, string> ShowError { get; set; } = (owner, message) =>
        MessageBox.Show(new Owner(owner), message, AppIdentity.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Error);

    /// <summary>La cartella dell'elenco dei file per --input-files (%TEMP%\BackDropped). Sostituibile nei test.</summary>
    internal static Func<string> HandoffDirectory { get; set; } = () => ShellHandoff.DefaultDirectory;

    // La selezione, letta da noi in Initialize (SharpShell taglia i percorsi a 259 caratteri).
    private IReadOnlyList<string> _paths = [];
    private bool _anyFolder;

    // ---- IShellExtInit ----

    void IShellExtInit.Initialize(IntPtr pidlFolder, IntPtr pDataObj, IntPtr hKeyProgID)
    {
        // Mai un'eccezione verso Esplora: una selezione illeggibile vale come "nessun file", e
        // CanShowMenu non mostrera' la voce.
        _paths = [];
        _anyFolder = false;
        if (pDataObj == IntPtr.Zero) return;
        try
        {
            _paths = DataObjectFiles.Paths(pDataObj);
            _anyFolder = _paths.Count > 0 && DataObjectFiles.AnyFolder(pDataObj);
        }
        catch (Exception ex)
        {
            ShellLog.Error("Initialize", ex);
            _paths = [];
        }
    }

    protected override bool CanShowMenu()
    {
        try
        {
            // Il filtro sulle estensioni e' puro; le cartelle (anche una "album.jpg") le dice la shell.
            if (!ShellMenu.CanShow(_paths, _ => _anyFolder)) return false;
            var exe = AppPathSource();
            if (exe is null || !AppExists(exe))
            {
                // App spostata o cancellata: meglio nessuna voce che una voce che non funziona.
                ShellLog.Error($"BackDropped.exe non trovato ({exe ?? "AppPath assente nella registrazione"}): la voce non compare.");
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            ShellLog.Error("CanShowMenu", ex);
            return false;
        }
    }

    // Un solo controllo dell'exe ogni 30 secondi per processo: un'app su una condivisione lenta o
    // irraggiungibile non deve rallentare ogni clic destro. Se nel frattempo sparisce, l'errore
    // arriva al clic (Launch controlla di nuovo).
    private static readonly object AppGate = new();
    private static (string Path, bool Exists, DateTime At) _appCheck;

    private static bool AppExists(string exe)
    {
        lock (AppGate)
        {
            var now = DateTime.UtcNow;
            if (string.Equals(_appCheck.Path, exe, StringComparison.OrdinalIgnoreCase) && now - _appCheck.At < TimeSpan.FromSeconds(30))
                return _appCheck.Exists;
            var exists = File.Exists(exe);
            _appCheck = (exe, exists, now);
            return exists;
        }
    }

    protected override ContextMenuStrip CreateMenu()
    {
        // Nota (review M8): ogni ContextMenuStrip con un sottomenu aggiunge due voci alla lista
        // ToolStripManager.ToolStrips del thread, che WinForms non pota mai: ~150 byte per menu
        // aperto (1,5 MB ogni 10.000 aperture). Accettato: la striscia e' di SharpShell (Lazy),
        // senza un punto in cui liberarla, ed e' lo stesso per FileConverter.
        var strip = new ContextMenuStrip();
        _icons.Clear();
        _menuBuilt = false;
        try
        {
            var exe = AppPathSource() ?? throw new InvalidOperationException("AppPath assente nella registrazione");
            // Installata, le impostazioni stanno in %LOCALAPPDATA%\BackDropped; in sviluppo accanto all'exe (Fase 5).
            var settings = ShellSettings.ReadFile(AppLayout.SettingsPathFor(exe));
            _menuIcons = settings.MenuIcons;
            MenuIcons.AppDirectory = Path.GetDirectoryName(exe);

            // Niente Image sulle voci: SharpShell ne farebbe a ogni menu un HICON e una HBITMAP che
            // non libera mai (misurato: 20 oggetti GDI e 5 USER per menu aperto). Le bitmap le mette
            // QueryContextMenu, prese da una cache che vive quanto explorer.exe.
            var parent = new ToolStripMenuItem(ShellMenu.ParentText);
            AddIcon(parent.Text, MenuIcons.RemoveBackgroundKind);
            foreach (var entry in ShellMenu.PresetEntries())
            {
                var preset = entry.Preset;
                var item = new ToolStripMenuItem(entry.Text);
                item.Click += (_, _) => Guard($"preset {preset}", () => LaunchPreset(exe, preset));
                AddIcon(entry.Text, MenuIcons.GlyphFor(preset));
                parent.DropDownItems.Add(item);
            }
            parent.DropDownItems.Add(new ToolStripSeparator());
            var settingsItem = new ToolStripMenuItem(ShellMenu.SettingsText);
            settingsItem.Click += (_, _) => Guard("Impostazioni", () => Launch(exe, ""));
            AddIcon(settingsItem.Text, MenuIcons.Settings);
            parent.DropDownItems.Add(settingsItem);
            strip.Items.Add(parent);
            _menuBuilt = true;
        }
        catch (Exception ex)
        {
            ShellLog.Error("CreateMenu", ex);
            strip.Items.Clear();
            _icons.Clear();
        }
        return strip;
    }

    // Testo della voce -> che icona disegnare. Le bitmap vere si chiedono in QueryContextMenu,
    // quando il DPI e il tema sono quelli del menu che sta per aprirsi.
    private readonly Dictionary<string, string> _icons = new(StringComparer.Ordinal);
    private string _menuIcons = "auto";
    // Vero solo se l'ultimo CreateMenu ha costruito le voci: SharpShell restituisce S_FALSE (=1) anche
    // quando non inserisce niente, quindi il valore di ritorno da solo non basta (review M6).
    private bool _menuBuilt;
    // CMIC_MASK_FLAG_NO_UI dell'InvokeCommand in corso: niente finestre di errore.
    private bool _noUi;

    private void AddIcon(string text, string kind) => _icons[text] = kind;

    // ---- IContextMenu: quello di SharpShell, piu' le icone, senza eccezioni in uscita ----
    //
    // SharpContextMenu implementa IContextMenu in modo esplicito e i suoi IContextMenu2/3 girano
    // a ((IContextMenu)this): reimplementando qui solo IContextMenu passano tutti da questi tre
    // metodi. L'implementazione di SharpShell si chiama dalla sua mappa d'interfaccia (il suo
    // slot non e' sovrascritto), cosi' struttura, ID e clic restano quelli di CreateMenu.

    private static readonly InterfaceMapping BaseMap = typeof(SharpContextMenu).GetInterfaceMap(typeof(IContextMenu));

    private static readonly MethodInfo BaseQueryContextMenu = BaseMethod(nameof(IContextMenu.QueryContextMenu));
    private static readonly MethodInfo BaseInvokeCommand = BaseMethod(nameof(IContextMenu.InvokeCommand));
    private static readonly MethodInfo BaseGetCommandString = BaseMethod(nameof(IContextMenu.GetCommandString));

    private static MethodInfo BaseMethod(string name) =>
        BaseMap.TargetMethods[Array.FindIndex(BaseMap.InterfaceMethods, m => m.Name == name)];

    private const int E_FAIL = unchecked((int)0x80004005);

    int IContextMenu.QueryContextMenu(IntPtr hMenu, uint indexMenu, int idCmdFirst, int idCmdLast, CMF uFlags)
    {
        // _menuBuilt non si azzera qui: SharpShell crea il menu una volta sola per oggetto, e un
        // secondo QueryContextMenu sullo stesso oggetto deve avere le icone come il primo (N1).
        var hr = CallBase(BaseQueryContextMenu, "QueryContextMenu", hMenu, indexMenu, idCmdFirst, idCmdLast, uFlags);
        if (hr >= 0 && _menuBuilt)
        {
            try { SetIcons(hMenu, indexMenu); }
            catch (Exception ex) { ShellLog.Error("Icone del menu", ex); }
        }
        return hr;
    }

    int IContextMenu.InvokeCommand(IntPtr pici)
    {
        try
        {
            var info = InvokeInfo.Read(pici);
            _noUi = info.NoUi;
            // Le nostre voci si invocano solo per indice (i loro verbi sono GUID casuali di
            // SharpShell): un verbo stringa non e' nostro. Senza questo SharpShell farebbe
            // IntPtr.ToInt32() sul puntatore, che sopra i 2 GB lancia OverflowException (review M7).
            if (info.HasStringVerb) return E_FAIL;
        }
        catch (Exception ex)
        {
            ShellLog.Error("InvokeCommand", ex);
            return E_FAIL;
        }
        return CallBase(BaseInvokeCommand, "InvokeCommand", pici);
    }

    int IContextMenu.GetCommandString(int idcmd, GCS uflags, int reserved, StringBuilder commandstring, int cch) =>
        CallBase(BaseGetCommandString, "GetCommandString", idcmd, uflags, reserved, commandstring, cch);

    private int CallBase(MethodInfo method, string what, params object[] args)
    {
        try
        {
            return (int)method.Invoke(this, args);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is COMException com)
        {
            // SharpShell segnala "comando non mio" lanciando E_FAIL: e' un HRESULT, non un errore.
            return com.ErrorCode;
        }
        catch (Exception ex)
        {
            ShellLog.Error(what, ex is TargetInvocationException { InnerException: { } inner } ? inner : ex);
            return E_FAIL;
        }
    }

    /// <summary>Mette le bitmap sulle voci appena inserite, riconoscendole dal testo.</summary>
    private void SetIcons(IntPtr hMenu, uint indexMenu)
    {
        if (_icons.Count == 0 || indexMenu >= NativeMenu.Count(hMenu)) return;
        var size = MenuIcons.IconSize();
        var color = MenuIcons.ForegroundFor(_menuIcons);
        var accent = MenuIcons.AccentFor(_menuIcons);
        var parent = NativeMenu.Item(hMenu, indexMenu);
        if (parent.Text != ShellMenu.ParentText) return;
        NativeMenu.SetBitmap(hMenu, indexMenu, MenuIcons.Cached(_icons[parent.Text], size, color, accent));
        if (parent.SubMenu == IntPtr.Zero) return;
        var count = NativeMenu.Count(parent.SubMenu);
        for (var i = 0u; i < count; i++)
        {
            var item = NativeMenu.Item(parent.SubMenu, i);
            if (_icons.TryGetValue(item.Text, out var kind))
                NativeMenu.SetBitmap(parent.SubMenu, i, MenuIcons.Cached(kind, size, color, accent));
        }
    }

    private void Guard(string what, Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            ShellLog.Error($"Clic su {what}", ex);
            if (_noUi) return;
            try
            {
                // Solo i messaggi scritti da noi (LaunchException, lanciata solo da Launch) arrivano all'utente: per ogni
                // altra eccezione, anche dello stesso tipo di sistema (FileNotFoundException, Win32Exception), il testo
                // tecnico sta in shell.log.
                var reason = ex is LaunchException ? ex.Message : T("Dettagli nel log.", "See the log for details.");
                ShowError(CurrentInvokeCommandInfo?.WindowHandle ?? IntPtr.Zero, T(
                    $"Impossibile avviare {AppIdentity.DisplayName}.\n\n{reason}\n\n"
                    + "Apri l'app dal menu Start e riattiva la voce in Impostazioni > Avanzate.",
                    $"Can't start {AppIdentity.DisplayName}.\n\n{reason}\n\n"
                    + "Open the app from the Start menu and turn the option back on in Settings > Advanced."));
            }
            catch (Exception uiEx)
            {
                ShellLog.Error("Messaggio d'errore non mostrato", uiEx);
            }
        }
    }

    private void LaunchPreset(string exe, string preset)
    {
        var files = _paths;
        var dir = HandoffDirectory();
        var listPath = ShellHandoff.NewListPath(dir);
        var plan = ShellLaunch.Plan(exe, preset, files, listPath);
        if (plan.ListContent is not null)
        {
            Directory.CreateDirectory(dir);
            ShellHandoff.SweepOld(dir, TimeSpan.FromDays(1));
            File.WriteAllText(listPath, plan.ListContent, new UTF8Encoding(false));
        }
        try
        {
            Launch(exe, plan.Arguments);
        }
        catch when (plan.ListContent is not null)
        {
            // Nessuno leggera' l'elenco: via subito, non al giro di pulizia di domani (review M17).
            try { File.Delete(listPath); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            throw;
        }
        ShellLog.Info($"Avviato {preset} con {files.Count} file" + (plan.ListContent is null ? "" : $" (elenco {listPath})") + ".");
    }

    /// <summary>
    /// CreateProcess diretto, senza ereditare le maniglie di Esplora risorse (Process.Start di .NET
    /// Framework le farebbe ereditare). Non aspetta niente: il menu si chiude subito.
    /// </summary>
    internal static void Launch(string exe, string arguments)
    {
        if (!File.Exists(exe)) throw new LaunchException(T($"Impossibile trovare {exe}. L'app potrebbe essere stata spostata.", $"Can't find {exe}. The app may have been moved."));
        var commandLine = new StringBuilder(ShellLaunch.Quote(exe) + (arguments.Length > 0 ? " " + arguments : ""));
        var si = new STARTUPINFO { cb = Marshal.SizeOf<STARTUPINFO>() };
        if (!CreateProcessW(exe, commandLine, IntPtr.Zero, IntPtr.Zero, false, 0, IntPtr.Zero,
                Path.GetDirectoryName(exe), ref si, out var pi))
        {
            var code = Marshal.GetLastWin32Error();
            // Il testo di Windows (Win32Exception) resta come causa, per shell.log.
            throw new LaunchException(T($"Windows non è riuscito ad avviare {exe} (codice errore {code}).", $"Windows couldn't start {exe} (error code {code})."), new Win32Exception(code));
        }
        try
        {
            // Esplora ha appena ricevuto il clic: passa il permesso di venire in primo piano all'app.
            AllowSetForegroundWindow(pi.dwProcessId);
        }
        finally
        {
            CloseHandle(pi.hThread);
            CloseHandle(pi.hProcess);
        }
    }

    /// <summary>Un avvio non riuscito con un messaggio scritto da noi per l'utente: l'unico testo d'errore che <see cref="Guard"/> mostra.</summary>
    internal sealed class LaunchException : Exception
    {
        public LaunchException(string message, Exception? inner = null) : base(message, inner) { }
    }

    private static string? ReadAppPath()
    {
        using var key = Registry.ClassesRoot.OpenSubKey($@"CLSID\{{{ShellMenu.ClsidString}}}");
        return key?.GetValue("AppPath") as string;
    }

    /// <summary>I campi di CMINVOKECOMMANDINFO(EX) che servono prima di passare la mano a SharpShell.</summary>
    private readonly struct InvokeInfo
    {
        private const int CMIC_MASK_UNICODE = 0x00004000;
        private const int CMIC_MASK_FLAG_NO_UI = 0x00000400;

        private InvokeInfo(bool noUi, bool hasStringVerb)
        {
            NoUi = noUi;
            HasStringVerb = hasStringVerb;
        }

        public bool NoUi { get; }
        public bool HasStringVerb { get; }

        public static InvokeInfo Read(IntPtr pici)
        {
            var cbSize = Marshal.ReadInt32(pici, (int)Marshal.OffsetOf<CMINVOKECOMMANDINFOEX>(nameof(CMINVOKECOMMANDINFOEX.cbSize)));
            var fMask = Marshal.ReadInt32(pici, (int)Marshal.OffsetOf<CMINVOKECOMMANDINFOEX>(nameof(CMINVOKECOMMANDINFOEX.fMask)));
            var verb = Marshal.ReadIntPtr(pici, (int)Marshal.OffsetOf<CMINVOKECOMMANDINFOEX>(nameof(CMINVOKECOMMANDINFOEX.lpVerb)));
            var isString = !IsIntResource(verb);
            var verbWOffset = (int)Marshal.OffsetOf<CMINVOKECOMMANDINFOEX>(nameof(CMINVOKECOMMANDINFOEX.lpVerbW));
            if ((fMask & CMIC_MASK_UNICODE) != 0 && cbSize >= verbWOffset + IntPtr.Size)
                isString |= !IsIntResource(Marshal.ReadIntPtr(pici, verbWOffset));
            return new InvokeInfo((fMask & CMIC_MASK_FLAG_NO_UI) != 0, isString);
        }

        // MAKEINTRESOURCE: un indice sta nella parola bassa, tutto il resto e' zero.
        private static bool IsIntResource(IntPtr p) => ((ulong)p.ToInt64() >> 16) == 0;
    }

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

    private sealed class Owner(IntPtr handle) : IWin32Window
    {
        public IntPtr Handle { get; } = handle;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess, hThread;
        public int dwProcessId, dwThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessW(string lpApplicationName, StringBuilder lpCommandLine,
        IntPtr lpProcessAttributes, IntPtr lpThreadAttributes, bool bInheritHandles, uint dwCreationFlags,
        IntPtr lpEnvironment, string? lpCurrentDirectory, ref STARTUPINFO lpStartupInfo, out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int dwProcessId);
}
