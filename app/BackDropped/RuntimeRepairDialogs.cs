using System.Runtime.InteropServices;
using BackDropped.Core;

namespace BackDropped;

/// <summary>
/// I dialoghi Win32 della riparazione del Windows App Runtime (Fase 5c): girano prima del bootstrap,
/// quindi niente WinUI. TaskDialog (Common Controls 6, dichiarato in app.manifest) per avere i
/// pulsanti «Installa»/«Chiudi» e la barra di avanzamento; se non si carica, MessageBox con i
/// pulsanti di sistema (Si'/No, OK) e il lavoro senza finestra di avanzamento.
/// </summary>
internal static class RuntimeRepairDialogs
{
    private const int IdInstall = 100;
    private const int IdClose = 101;
    private const int IDCANCEL = 2;

    /// <summary>«Manca Windows App Runtime. Installarlo ora?» Vero = Installa.</summary>
    internal static bool AskInstall()
    {
        try
        {
            return Show(RuntimeRepairTexts.Ask, TD_WARNING_ICON,
                [(IdInstall, RuntimeRepairTexts.Install), (IdClose, RuntimeRepairTexts.Close)], IdInstall) == IdInstall;
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException or COMException)
        {
            Program.Log($"TaskDialog non disponibile ({ex.Message}): MessageBox.");
            return MessageBoxW(IntPtr.Zero, RuntimeRepairTexts.Ask, AppIdentity.DisplayName,
                MB_YESNO | MB_ICONWARNING | MB_SETFOREGROUND) == IDYES;
        }
    }

    /// <summary>Un esito non riuscito, con il solo pulsante «Chiudi».</summary>
    internal static void ShowError(string message)
    {
        try
        {
            Show(message, TD_ERROR_ICON, [(IdClose, RuntimeRepairTexts.Close)], IdClose);
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException or COMException)
        {
            Program.Log($"TaskDialog non disponibile ({ex.Message}): MessageBox.");
            _ = MessageBoxW(IntPtr.Zero, message, AppIdentity.DisplayName, MB_OK | MB_ICONERROR | MB_SETFOREGROUND);
        }
    }

    /// <summary>
    /// Esegue la riparazione con una finestra di avanzamento: barra con la percentuale durante il
    /// download (annullabile), barra continua durante l'installazione (Annulla spento: l'installer
    /// di Microsoft non si interrompe a meta').
    /// </summary>
    internal static RepairOutcome RunWithProgress(RuntimeRepair repair)
    {
        using var cancel = new CancellationTokenSource();
        var state = new ProgressState();
        var work = Task.Run(async () =>
        {
            try
            {
                return await repair.RunAsync(s => state.Stage = (int)s, p => state.Percent = p, cancel.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Program.Log($"Riparazione del Windows App Runtime interrotta da un errore inatteso: {ex}");
                return RepairOutcome.InstallFailed;
            }
        });

        try
        {
            ShowProgress(work, state, cancel);
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException or COMException)
        {
            Program.Log($"TaskDialog non disponibile ({ex.Message}): riparazione senza finestra di avanzamento.");
        }
        return work.GetAwaiter().GetResult();
    }

    private sealed class ProgressState
    {
        public volatile int Stage = -1;
        public volatile int Percent;
    }

    // ---- TaskDialog ----

    private static int Show(string content, IntPtr icon, (int Id, string Text)[] buttons, int defaultButton)
    {
        using var strings = new NativeStrings();
        var config = NewConfig(strings, content, icon, buttons, defaultButton);
        // Esc e la X valgono come Chiudi (IDCANCEL, mai Installa).
        config.dwFlags = TDF_SIZE_TO_CONTENT | TDF_ALLOW_DIALOG_CANCELLATION;
        var hr = TaskDialogIndirect(ref config, out var pressed, IntPtr.Zero, IntPtr.Zero);
        // Senza convertire l'hr in eccezione: un tipo imprevisto uscirebbe dal bootstrap.
        if (hr < 0) throw new COMException("TaskDialogIndirect non riuscito.", hr);
        return pressed;
    }

    private static void ShowProgress(Task<RepairOutcome> work, ProgressState state, CancellationTokenSource cancel)
    {
        using var strings = new NativeStrings();
        var config = NewConfig(strings, RuntimeRepairTexts.Downloading, IntPtr.Zero,
            [(IDCANCEL, RuntimeRepairTexts.Cancel)], IDCANCEL);
        config.dwFlags = TDF_SHOW_PROGRESS_BAR | TDF_CALLBACK_TIMER | TDF_SIZE_TO_CONTENT | TDF_ALLOW_DIALOG_CANCELLATION;

        var shownStage = -1;
        var closing = false;
        TaskDialogCallback callback = (hwnd, msg, wParam, lParam, data) =>
        {
            try
            {
                switch (msg)
                {
                    case TDN_CREATED:
                        SetForegroundWindow(hwnd);
                        break;
                    case TDN_TIMER:
                        if (work.IsCompleted && !closing)
                        {
                            closing = true;
                            SendMessageW(hwnd, TDM_CLICK_BUTTON, IDCANCEL, IntPtr.Zero);
                            break;
                        }
                        var stage = state.Stage;
                        if (stage != shownStage && stage == (int)RepairStage.Installing)
                        {
                            SetText(hwnd, RuntimeRepairTexts.Installing);
                            SendMessageW(hwnd, TDM_ENABLE_BUTTON, IDCANCEL, IntPtr.Zero);
                            SendMessageW(hwnd, TDM_SET_MARQUEE_PROGRESS_BAR, 1, IntPtr.Zero);
                            SendMessageW(hwnd, TDM_SET_PROGRESS_BAR_MARQUEE, 1, IntPtr.Zero);
                        }
                        shownStage = stage;
                        if (stage == (int)RepairStage.Downloading)
                            SendMessageW(hwnd, TDM_SET_PROGRESS_BAR_POS, state.Percent, IntPtr.Zero);
                        break;
                    case TDN_BUTTON_CLICKED:
                        if (closing) return S_OK;
                        // Annulla (o Esc, o la X) durante il download: si ferma e la finestra si chiude
                        // al prossimo giro del timer, a lavoro finito. Durante l'installazione non si chiude.
                        if (state.Stage != (int)RepairStage.Installing)
                        {
                            Program.Log("Riparazione del Windows App Runtime: Annulla.");
                            cancel.Cancel();
                        }
                        return S_FALSE;
                }
            }
            catch (Exception ex)
            {
                // Un'eccezione non deve mai uscire da un callback nativo.
                Program.Log($"Finestra di avanzamento: {ex.Message}");
            }
            return S_OK;
        };
        config.pfCallback = Marshal.GetFunctionPointerForDelegate(callback);
        var hr = TaskDialogIndirect(ref config, out _, IntPtr.Zero, IntPtr.Zero);
        GC.KeepAlive(callback);
        if (hr < 0) throw new COMException("TaskDialogIndirect non riuscito.", hr);

        void SetText(IntPtr hwnd, string text)
        {
            var p = Marshal.StringToHGlobalUni(text);
            try { SendMessageW(hwnd, TDM_SET_ELEMENT_TEXT, TDE_CONTENT, p); }
            finally { Marshal.FreeHGlobal(p); }
        }
    }

    private static TASKDIALOGCONFIG NewConfig(NativeStrings strings, string content, IntPtr icon,
        (int Id, string Text)[] buttons, int defaultButton)
    {
        // TASKDIALOG_BUTTON con impacchettamento 1 (commctrl.h, pshpack1.h): int + puntatore.
        var size = sizeof(int) + IntPtr.Size;
        var array = strings.Alloc(size * buttons.Length);
        for (var i = 0; i < buttons.Length; i++)
        {
            Marshal.WriteInt32(array, i * size, buttons[i].Id);
            Marshal.WriteIntPtr(array, i * size + sizeof(int), strings.Add(buttons[i].Text));
        }
        return new TASKDIALOGCONFIG
        {
            cbSize = (uint)Marshal.SizeOf<TASKDIALOGCONFIG>(),
            pszWindowTitle = strings.Add(AppIdentity.DisplayName),
            hMainIcon = icon,
            pszContent = strings.Add(content),
            cButtons = (uint)buttons.Length,
            pButtons = array,
            nDefaultButton = defaultButton,
        };
    }

    /// <summary>Memoria non gestita per le stringhe e i pulsanti di un dialogo, liberata alla fine.</summary>
    private sealed class NativeStrings : IDisposable
    {
        private readonly List<IntPtr> _blocks = [];
        public IntPtr Add(string s) { var p = Marshal.StringToHGlobalUni(s); _blocks.Add(p); return p; }
        public IntPtr Alloc(int bytes) { var p = Marshal.AllocHGlobal(bytes); _blocks.Add(p); return p; }
        public void Dispose() { foreach (var p in _blocks) Marshal.FreeHGlobal(p); _blocks.Clear(); }
    }

    private const int S_OK = 0;
    private const int S_FALSE = 1;

    private const int TDF_ALLOW_DIALOG_CANCELLATION = 0x0008;
    private const int TDF_SHOW_PROGRESS_BAR = 0x0200;
    private const int TDF_CALLBACK_TIMER = 0x0800;
    private const int TDF_SIZE_TO_CONTENT = 0x01000000;

    private const uint TDN_CREATED = 0;
    private const uint TDN_BUTTON_CLICKED = 2;
    private const uint TDN_TIMER = 4;

    private const uint WM_USER = 0x0400;
    private const uint TDM_CLICK_BUTTON = WM_USER + 102;
    private const uint TDM_SET_MARQUEE_PROGRESS_BAR = WM_USER + 103;
    private const uint TDM_SET_PROGRESS_BAR_POS = WM_USER + 106;
    private const uint TDM_SET_PROGRESS_BAR_MARQUEE = WM_USER + 107;
    private const uint TDM_SET_ELEMENT_TEXT = WM_USER + 108;
    private const uint TDM_ENABLE_BUTTON = WM_USER + 111;
    private const int TDE_CONTENT = 0;

    // MAKEINTRESOURCEW(-1) e (-2).
    private static readonly IntPtr TD_WARNING_ICON = new(0xFFFF);
    private static readonly IntPtr TD_ERROR_ICON = new(0xFFFE);

    private const uint MB_OK = 0x00000000;
    private const uint MB_YESNO = 0x00000004;
    private const uint MB_ICONERROR = 0x00000010;
    private const uint MB_ICONWARNING = 0x00000030;
    private const uint MB_SETFOREGROUND = 0x00010000;
    private const int IDYES = 6;

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int TaskDialogCallback(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, IntPtr refData);

    // commctrl.h dichiara le strutture del TaskDialog dentro pshpack1.h.
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct TASKDIALOGCONFIG
    {
        public uint cbSize;
        public IntPtr hwndParent;
        public IntPtr hInstance;
        public int dwFlags;
        public int dwCommonButtons;
        public IntPtr pszWindowTitle;
        public IntPtr hMainIcon;
        public IntPtr pszMainInstruction;
        public IntPtr pszContent;
        public uint cButtons;
        public IntPtr pButtons;
        public int nDefaultButton;
        public uint cRadioButtons;
        public IntPtr pRadioButtons;
        public int nDefaultRadioButton;
        public IntPtr pszVerificationText;
        public IntPtr pszExpandedInformation;
        public IntPtr pszExpandedControlText;
        public IntPtr pszCollapsedControlText;
        public IntPtr hFooterIcon;
        public IntPtr pszFooter;
        public IntPtr pfCallback;
        public IntPtr lpCallbackData;
        public uint cxWidth;
    }

    [DllImport("comctl32.dll", ExactSpelling = true)]
    private static extern int TaskDialogIndirect(ref TASKDIALOGCONFIG config, out int button, IntPtr radioButton, IntPtr verificationChecked);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr SendMessageW(IntPtr hWnd, uint msg, nint wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);
}
