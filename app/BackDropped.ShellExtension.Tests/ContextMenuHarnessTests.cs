using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using BackDropped.Core;
using Xunit.Abstractions;

namespace BackDropped.ShellExtension.Tests;

/// <summary>
/// L'harness COM della spec: crea l'oggetto, Initialize con un data object vero della shell,
/// QueryContextMenu su un HMENU, lettura di voci, testi e bitmap, InvokeCommand verso un exe finto
/// che scrive gli argomenti ricevuti. Tutto su un thread STA, come in Esplora risorse.
/// I test non girano in parallelo: l'estensione ha impostazioni statiche (percorso dell'app, log).
/// </summary>
[Collection("estensione")]
public sealed class ContextMenuHarnessTests : IDisposable
{
    private const uint First = 100;
    private const uint Last = 0x7FFF;

    private readonly ITestOutputHelper _out;
    private readonly string _root;
    private readonly string _photos;
    private readonly string _appDir;
    private readonly string _exe;
    private readonly string _received;
    private readonly List<string> _shown = [];

    public ContextMenuHarnessTests(ITestOutputHelper output)
    {
        _out = output;
        // Apostrofo, accenti e spazi in ogni percorso: cartella delle foto e cartella dell'app.
        _root = Path.Combine(Path.GetTempPath(), "rb shell d'è più " + Guid.NewGuid().ToString("N").Substring(0, 6));
        _photos = Path.Combine(_root, "foto d'estate perchè");
        _appDir = Path.Combine(_root, "app con spazi d'è");
        Directory.CreateDirectory(_photos);
        Directory.CreateDirectory(_appDir);
        _exe = Path.Combine(_appDir, "FakeApp.exe");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "FakeApp.exe"), _exe);
        _received = Path.Combine(_root, "ricevuto.txt");
        Environment.SetEnvironmentVariable("RB_FAKEAPP_OUT", _received);

        BackDroppedMenu.AppPathSource = () => _exe;
        BackDroppedMenu.ShowError = (_, message) => _shown.Add(message);
        ShellLog.Directory = Path.Combine(_root, "logs");
        // I testi attesi sono italiani qualunque sia la lingua di Windows del PC che fa girare i test;
        // l'inglese lo provano i test con Lang.Use(false).
        Lang.SetDefault(italian: true);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("RB_FAKEAPP_OUT", null);
        BackDroppedMenu.HandoffDirectory = () => ShellHandoff.DefaultDirectory;
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private string Photo(string name)
    {
        var path = Path.Combine(_photos, name);
        using var bmp = new Bitmap(8, 8);
        bmp.Save(path, ImageFormat.Png);
        return path;
    }

    private string[] ThreePhotos() => [Photo("gatto d'estate.jpg"), Photo("perchè no.png"), Photo("terza foto.webp")];

    private static T Sta<T>(Func<T> body)
    {
        T result = default!;
        Exception? failure = null;
        var t = new Thread(() =>
        {
            try { result = body(); }
            catch (Exception ex) { failure = ex; }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        if (failure is not null) throw new Exception("Fallito sul thread STA", failure);
        return result;
    }

    /// <summary>Un giro completo come in Esplora: oggetto nuovo, Initialize, QueryContextMenu, poi il resto.</summary>
    private sealed class Session : IDisposable
    {
        public readonly BackDroppedMenu Menu = new();
        public readonly IntPtr HMenu = Native.CreatePopupMenu();
        public IntPtr ContextMenu;
        public int InitHr;
        public int QueryHr;

        public static Session Open(IReadOnlyList<string> paths) => Open(Native.ShellDataObject(paths));

        public static Session Open(IntPtr dataObject, uint flags = 0, uint indexMenu = 0, Action<IntPtr>? populate = null)
        {
            var s = new Session();
            populate?.Invoke(s.HMenu);
            var init = Native.QueryInterface(s.Menu, Native.IID_IShellExtInit);
            try { s.InitHr = Native.Initialize(init, dataObject); }
            finally
            {
                Marshal.Release(init);
                Marshal.Release(dataObject);
            }
            s.ContextMenu = Native.QueryInterface(s.Menu, Native.IID_IContextMenu);
            s.QueryHr = Native.QueryContextMenu(s.ContextMenu, s.HMenu, First, Last, flags, indexMenu);
            return s;
        }

        public List<Native.MenuItem> Top => Native.Items(HMenu);
        public List<Native.MenuItem> Sub => Native.Items(Top.Single().SubMenu);

        public int Invoke(string text) => Native.InvokeCommand(ContextMenu, (int)(Sub.Single(i => i.Text == text).Id - First));

        public void Dispose()
        {
            Native.DestroyMenu(HMenu);
            if (ContextMenu != IntPtr.Zero) Marshal.Release(ContextMenu);
        }
    }

    private List<string> WaitForLaunch(string prefix = "ARG\t")
    {
        for (var i = 0; i < 200 && !File.Exists(_received); i++) Thread.Sleep(50);
        Assert.True(File.Exists(_received), "l'exe finto non e' partito");
        return File.ReadAllLines(_received, Encoding.UTF8).Where(l => l.StartsWith(prefix)).Select(l => l.Substring(prefix.Length)).ToList();
    }

    // ---- voci e testi ----

    [Fact]
    public void ThreePhotos_ParentWithPresetsSeparatorAndSettings_ModelNotShown()
    {
        File.WriteAllText(Path.Combine(_appDir, "removebg.settings.json"), "{\"Models\":{\"normale\":\"birefnet_matting\"}}");
        var files = ThreePhotos();
        var (top, sub, hr) = Sta(() =>
        {
            using var s = Session.Open(files);
            return (s.Top, s.Sub, s.QueryHr);
        });

        Assert.Equal(0, hr >> 31);
        Assert.Equal(["Rimuovi sfondo"], top.Select(i => i.Text));
        Assert.NotEqual(IntPtr.Zero, top[0].SubMenu);
        Assert.Equal(["Qualità bassa", "Qualità media", "Qualità alta", "", "Impostazioni…"],
            sub.Select(i => i.Text));
        Assert.True(sub[3].Separator);
        // QueryContextMenu dichiara quanti ID ha usato: tutti quelli delle voci devono starci dentro.
        Assert.All(sub.Where(i => !i.Separator), i => Assert.InRange(i.Id, First, First + (uint)(hr & 0xFFFF) - 1));
    }

    [Fact]
    public void English_ParentPresetsAndSettings()
    {
        var files = ThreePhotos();
        using var english = Lang.Use(italian: false);
        var (top, sub) = Sta(() =>
        {
            using var s = Session.Open(files);
            return (s.Top, s.Sub);
        });

        Assert.Equal(["Remove background"], top.Select(i => i.Text));
        Assert.Equal(["Low quality", "Medium quality", "High quality", "", "Settings…"],
            sub.Select(i => i.Text));
    }

    [Fact]
    public void English_AppGoneBeforeClick_ErrorInEnglish()
    {
        var files = ThreePhotos();
        using var english = Lang.Use(italian: false);
        var hr = Sta(() =>
        {
            using var s = Session.Open(files);
            File.Delete(_exe);
            return s.Invoke("Low quality");
        });
        Assert.Equal(0, hr);
        var text = Assert.Single(_shown);
        Assert.StartsWith("Can't start BackDropped.", text);
        Assert.Contains("The app may have been moved.", text);
        Assert.Contains("turn the option back on in Settings > Advanced.", text);
    }

    [Fact]
    public void BrokenSettingsFile_MenuStillBuilt()
    {
        File.WriteAllText(Path.Combine(_appDir, "removebg.settings.json"), "{ rotto");
        var files = ThreePhotos();
        var sub = Sta(() => { using var s = Session.Open(files); return s.Sub; });
        Assert.Equal(["Qualità bassa", "Qualità media", "Qualità alta", "", "Impostazioni…"],
            sub.Select(i => i.Text));
    }

    [Fact]
    public void SecondQueryOnSameObject_StillHasIcons()
    {
        // N1: SharpShell crea il menu una volta per oggetto; il secondo QueryContextMenu non passa
        // da CreateMenu e le icone devono esserci lo stesso.
        var files = ThreePhotos();
        var (first, second) = Sta(() =>
        {
            using var s = Session.Open(files);
            var hMenu2 = Native.CreatePopupMenu();
            try
            {
                Native.QueryContextMenu(s.ContextMenu, hMenu2, First, Last, 0, 0);
                var top2 = Native.Items(hMenu2);
                var all2 = top2.Concat(Native.Items(top2.Single().SubMenu)).Where(i => !i.Separator).Select(i => i.Bitmap != IntPtr.Zero).ToList();
                var all1 = s.Top.Concat(s.Sub).Where(i => !i.Separator).Select(i => i.Bitmap != IntPtr.Zero).ToList();
                return (all1, all2);
            }
            finally { Native.DestroyMenu(hMenu2); }
        });
        Assert.Equal(5, first.Count);
        Assert.All(first, ok => Assert.True(ok));
        Assert.Equal(5, second.Count);
        Assert.All(second, ok => Assert.True(ok));
    }

    [Fact]
    public void FluentSystemIconsFont_LoadsFromFile_AllGlyphsDraw()
    {
        Assert.True(MenuIcons.FluentFontAvailable, "FluentSystemIcons-Regular.ttf non trovato accanto alla DLL");
    }

    [Fact]
    public void Icons_32bppPremultiplied_TransparentAround_AtMenuSize()
    {
        var files = ThreePhotos();
        var dump = Path.Combine(AppContext.BaseDirectory, "icone");
        Directory.CreateDirectory(dump);
        var icons = Sta(() =>
        {
            using var s = Session.Open(files);
            return s.Top.Concat(s.Sub).Where(i => !i.Separator).Select(i => (i.Text, Native.Pixels(i.Bitmap))).ToList();
        });

        var size = MenuIcons.IconSize();
        Assert.Equal(5, icons.Count);
        foreach (var (text, (w, h, bpp, px)) in icons)
        {
            Assert.Equal(32, bpp);
            Assert.Equal(size, w);
            Assert.Equal(size, h);
            int A(int x, int y) => px[(y * w + x) * 4 + 3];
            // Angoli trasparenti: niente fondo nero.
            Assert.All(new[] { A(0, 0), A(w - 1, 0), A(0, h - 1), A(w - 1, h - 1) }, a => Assert.Equal(0, a));
            var opaque = 0;
            var clear = 0;
            for (var i = 0; i < px.Length; i += 4)
            {
                var (b, g, r, a) = (px[i], px[i + 1], px[i + 2], px[i + 3]);
                // Premoltiplicata: nessun canale supera l'alfa.
                Assert.True(r <= a && g <= a && b <= a, $"{text}: pixel non premoltiplicato {r},{g},{b},{a}");
                if (a >= 200) opaque++;
                if (a == 0) clear++;
            }
            Assert.True(opaque >= w, $"{text}: icona quasi vuota ({opaque} pixel pieni)");
            Assert.True(clear >= w * h / 4, $"{text}: troppo pochi pixel trasparenti ({clear})");
            Save(Path.Combine(dump, $"{Safe(text)}-{w}.png"), w, h, px);
        }
        _out.WriteLine($"icone {size}px salvate in {dump}");
    }

    private static string Safe(string text) => new(text.Where(char.IsLetterOrDigit).ToArray());

    private static void Save(string path, int w, int h, byte[] premultiplied)
    {
        using var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
        var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
        Marshal.Copy(premultiplied, 0, data.Scan0, premultiplied.Length);
        bmp.UnlockBits(data);
        bmp.Save(path, ImageFormat.Png);
    }

    // ---- quando non compare ----

    [Fact]
    public void ImageAndTextFile_NoItems()
    {
        var txt = Path.Combine(_photos, "note.txt");
        File.WriteAllText(txt, "x");
        string[] files = [Photo("a.jpg"), txt];
        var (count, hr) = Sta(() => { using var s = Session.Open(files); return (s.Top.Count, s.QueryHr); });
        Assert.Equal(0, count);
        Assert.Equal(0, hr >> 31);
    }

    [Fact]
    public void FolderNamedJpg_NoItems()
    {
        var folder = Path.Combine(_photos, "album.jpg");
        Directory.CreateDirectory(folder);
        string[] files = [Photo("a.jpg"), folder];
        var count = Sta(() => { using var s = Session.Open(files); return s.Top.Count; });
        Assert.Equal(0, count);
    }

    [Fact]
    public void AppMissing_NoItems_AndLogged()
    {
        BackDroppedMenu.AppPathSource = () => Path.Combine(_appDir, "manca.exe");
        var files = ThreePhotos();
        var count = Sta(() => { using var s = Session.Open(files); return s.Top.Count; });
        Assert.Equal(0, count);
        Assert.Contains("manca.exe", File.ReadAllText(Path.Combine(_root, "logs", "shell.log")));
    }

    [Fact]
    public void AppPathSourceThrows_NoItems_NoExceptionOut()
    {
        BackDroppedMenu.AppPathSource = () => throw new InvalidOperationException("registro illeggibile");
        var files = ThreePhotos();
        var (count, hr) = Sta(() => { using var s = Session.Open(files); return (s.Top.Count, s.QueryHr); });
        Assert.Equal(0, count);
        Assert.Equal(0, hr >> 31);
        Assert.Contains("registro illeggibile", File.ReadAllText(Path.Combine(_root, "logs", "shell.log")));
    }

    [Fact]
    public void DataObjectWithoutFiles_InitializeSucceedsQuietly_NoItems()
    {
        var (initHr, count) = Sta(() =>
        {
            var managed = new System.Windows.Forms.DataObject(System.Windows.Forms.DataFormats.UnicodeText, "solo testo");
            var dataObject = Marshal.GetComInterfaceForObject(managed, typeof(System.Runtime.InteropServices.ComTypes.IDataObject));
            using var s = Session.Open(dataObject);
            return (s.InitHr, s.Top.Count);
        });
        // Una selezione senza file (testo, elementi virtuali) non e' un errore: nessuna voce, niente log.
        Assert.Equal(0, initHr);
        Assert.Equal(0, count);
        Assert.False(File.Exists(Path.Combine(_root, "logs", "shell.log")));
    }

    // ---- percorsi lunghi, menu gia' popolato, flag e verbi (review M3, M6, M7, M10, M15) ----

    [Fact]
    public void PathLongerThan260_ReachesTheAppWhole()
    {
        // SharpShell legge CF_HDROP con un buffer di 260 caratteri; noi alla lunghezza vera.
        var longPath = @"C:\percorso lungo d'è\" + string.Join(@"\", Enumerable.Repeat(new string('c', 60), 5)) + @"\foto lunga.jpg";
        Assert.True(longPath.Length > 300);
        var hr = Sta(() =>
        {
            using var s = Session.Open(Native.FileDropDataObject([longPath]));
            var log = Path.Combine(_root, "logs", "shell.log");
            Assert.True(s.Top.Count == 1, "nessuna voce; log: " + (File.Exists(log) ? File.ReadAllText(log) : "(vuoto)"));
            Assert.Equal(["Rimuovi sfondo"], s.Top.Select(i => i.Text));
            return s.Invoke("Qualità bassa");
        });
        Assert.Equal(0, hr);
        Assert.Equal(["--preset", "veloce", longPath], WaitForLaunch());
    }

    [Fact]
    public void PopulatedMenu_InsertsAtIndex_WithIcon_OthersUntouched()
    {
        var files = ThreePhotos();
        var top = Sta(() =>
        {
            using var s = Session.Open(Native.ShellDataObject(files), indexMenu: 2, populate: h =>
            {
                Native.AppendMenu(h, 0, new UIntPtr(1), "Apri");
                Native.AppendMenu(h, 0, new UIntPtr(2), "Modifica");
                Native.AppendMenu(h, 0, new UIntPtr(3), "Stampa");
            });
            return s.Top;
        });
        Assert.Equal(["Apri", "Modifica", "Rimuovi sfondo", "Stampa"], top.Select(i => i.Text));
        Assert.NotEqual(IntPtr.Zero, top[2].Bitmap);
        Assert.NotEqual(IntPtr.Zero, top[2].SubMenu);
        Assert.All(new[] { top[0], top[1], top[3] }, i => Assert.Equal(IntPtr.Zero, i.Bitmap));
    }

    [Fact]
    public void DefaultOnly_AddsNothing()
    {
        var files = ThreePhotos();
        var (count, hr) = Sta(() =>
        {
            using var s = Session.Open(Native.ShellDataObject(files), flags: Native.CMF_DEFAULTONLY);
            return (Native.Items(s.HMenu).Count, s.QueryHr);
        });
        Assert.Equal(0, count);
        Assert.Equal(0, hr & 0xFFFF);
    }

    [Fact]
    public void NotShown_ThenQueryAgain_NoIconErrorsLogged()
    {
        // SharpShell risponde S_FALSE (=1) quando non mostra niente: non va scambiato per "voci aggiunte".
        var txt = Path.Combine(_photos, "note.txt");
        File.WriteAllText(txt, "x");
        string[] files = [Photo("a.jpg"), txt];
        Sta(() =>
        {
            using var s = Session.Open(files);
            Native.QueryContextMenu(s.ContextMenu, s.HMenu, First, Last);
            return 0;
        });
        Assert.False(File.Exists(Path.Combine(_root, "logs", "shell.log")));
    }

    [Fact]
    public void StringVerb_NotOurs_EFailWithoutLaunchOrLog()
    {
        var files = ThreePhotos();
        var (ansi, unicode) = Sta(() =>
        {
            using var s = Session.Open(files);
            return (Native.InvokeCommandEx(s.ContextMenu, null, "open", 0),
                Native.InvokeCommandEx(s.ContextMenu, null, "open", Native.CMIC_MASK_UNICODE));
        });
        Assert.Equal(unchecked((int)0x80004005), ansi);
        Assert.Equal(unchecked((int)0x80004005), unicode);
        Thread.Sleep(500);
        Assert.False(File.Exists(_received));
        Assert.False(File.Exists(Path.Combine(_root, "logs", "shell.log")));
    }

    [Fact]
    public void UnicodeExIndexVerb_Launches()
    {
        var files = ThreePhotos();
        var hr = Sta(() =>
        {
            using var s = Session.Open(files);
            var id = s.Sub.Single(i => i.Text == "Qualità bassa").Id;
            return Native.InvokeCommandEx(s.ContextMenu, (int)(id - First), null, Native.CMIC_MASK_UNICODE);
        });
        Assert.Equal(0, hr);
        Assert.Equal(["--preset", "veloce", .. files], WaitForLaunch());
    }

    [Fact]
    public void NoUiFlag_AppGone_NoMessageBox()
    {
        var files = ThreePhotos();
        var hr = Sta(() =>
        {
            using var s = Session.Open(files);
            File.Delete(_exe);
            var id = s.Sub.Single(i => i.Text == "Qualità bassa").Id;
            return Native.InvokeCommandEx(s.ContextMenu, (int)(id - First), null, Native.CMIC_MASK_FLAG_NO_UI);
        });
        Assert.Equal(0, hr);
        Assert.Empty(_shown);
        Assert.Contains("Clic su preset veloce", File.ReadAllText(Path.Combine(_root, "logs", "shell.log")));
    }

    [Fact]
    public void GetCommandString_AndHandleMenuMsg2_NoExceptionOut()
    {
        var files = ThreePhotos();
        var (outOfRange, helpText, msg2) = Sta(() =>
        {
            using var s = Session.Open(files);
            var cm3 = Native.QueryInterface(s.Menu, Native.IID_IContextMenu3);
            try
            {
                return (Native.GetCommandString(s.ContextMenu, 99, 4 /* GCS_VERBW */),
                    Native.GetCommandString(s.ContextMenu, 0, 5 /* GCS_HELPTEXTW */),
                    Native.HandleMenuMsg2(cm3, 0x0117 /* WM_INITMENUPOPUP */, s.Top[0].SubMenu, IntPtr.Zero, IntPtr.Zero));
            }
            finally
            {
                Marshal.Release(cm3);
            }
        });
        Assert.True(outOfRange < 0);
        Assert.Equal(0, helpText);
        Assert.Equal(0, msg2);
    }

    // ---- colore delle icone dall'impostazione MenuIcons (review M1) ----

    [Theory]
    [InlineData("light", 255)]
    [InlineData("dark", 0x1B)]
    public void MenuIconsSetting_ChoosesGlyphColour(string setting, int channel)
    {
        File.WriteAllText(Path.Combine(_appDir, "removebg.settings.json"), "{\"MenuIcons\":\"" + setting + "\"}");
        var files = ThreePhotos();
        var px = Sta(() =>
        {
            using var s = Session.Open(files);
            return Native.Pixels(s.Sub.Single(i => i.Text == "Impostazioni…").Bitmap).Bgra;
        });
        // Pixel pieni (alfa 255) dell'ingranaggio: il colore e' quello scelto, non quello del tema.
        var solid = Enumerable.Range(0, px.Length / 4).Where(i => px[i * 4 + 3] == 255).ToList();
        Assert.NotEmpty(solid);
        Assert.All(solid, i => Assert.InRange(px[i * 4 + 2], channel - 2, channel + 2));
    }

    // ---- clic ----

    [Fact]
    public void Normale_OneProcessWithAllFiles()
    {
        var files = ThreePhotos();
        var hr = Sta(() => { using var s = Session.Open(files); return s.Invoke("Qualità media"); });
        Assert.Equal(0, hr);
        Assert.Equal(["--preset", "normale", .. files], WaitForLaunch());
        Assert.Equal(_appDir, WaitForLaunch("CWD\t").Single());
    }

    [Fact]
    public void Settings_LaunchesWithoutArguments()
    {
        var files = ThreePhotos();
        var hr = Sta(() => { using var s = Session.Open(files); return s.Invoke("Impostazioni…"); });
        Assert.Equal(0, hr);
        Assert.Empty(WaitForLaunch());
    }

    [Fact]
    public void ManyLongPaths_OverThreshold_ListFileWithInputFiles()
    {
        // Percorsi lunghi (sotto i 260 caratteri, quanto SharpShell legge per file) e tanti:
        // la riga di comando supererebbe gli 8000 caratteri.
        var files = Enumerable.Range(0, 60)
            .Select(i => Photo($"foto lunga d'estate perchè {i:D2} " + new string('x', 110) + ".jpg"))
            .ToArray();
        Assert.True(files.Sum(f => f.Length + 3) > ShellLaunch.MaxCommandLineChars);
        Assert.All(files, f => Assert.True(f.Length < 260));

        var hr = Sta(() => { using var s = Session.Open(files); return s.Invoke("Qualità alta"); });
        Assert.Equal(0, hr);
        var args = WaitForLaunch();
        try
        {
            Assert.Equal(["--preset", "massima", "--input-files"], args.Take(3));
            Assert.True(ShellHandoff.IsHandoffList(args[3], ShellHandoff.DefaultDirectory), args[3]);
            Assert.Equal(files, WaitForLaunch("LIST\t"));
        }
        finally
        {
            File.Delete(args.Last());
        }
    }

    [Fact]
    public void AppGoneBeforeClick_ErrorShown_NoExceptionOut()
    {
        var files = ThreePhotos();
        var hr = Sta(() =>
        {
            using var s = Session.Open(files);
            File.Delete(_exe);
            return s.Invoke("Qualità bassa");
        });
        Assert.Equal(0, hr);
        var text = Assert.Single(_shown);
        Assert.StartsWith("Impossibile avviare BackDropped.", text);
        Assert.Contains("L'app potrebbe essere stata spostata.", text);
        Assert.Contains("riattiva la voce in Impostazioni > Avanzate.", text);
        Assert.False(File.Exists(_received));
    }

    [Fact]
    public void SystemExceptionOfTheSameTypeAsOurs_ShowsOnlyDetailsInLog()
    {
        // S3 / M-h: una FileNotFoundException che non viene da Launch (qui dalla cartella dell'elenco) ha un testo
        // di sistema, che non va all'utente: solo «Dettagli nel log.», il testo tecnico in shell.log.
        BackDroppedMenu.HandoffDirectory = () => throw new FileNotFoundException("Testo tecnico di sistema.", "x");
        var files = ThreePhotos();
        var hr = Sta(() =>
        {
            using var s = Session.Open(files);
            return s.Invoke("Qualità bassa");
        });
        Assert.Equal(0, hr);
        var text = Assert.Single(_shown);
        Assert.StartsWith("Impossibile avviare BackDropped.", text);
        Assert.Contains("Dettagli nel log.", text);
        Assert.DoesNotContain("Testo tecnico di sistema.", text);
        Assert.Contains("Testo tecnico di sistema.", File.ReadAllText(Path.Combine(_root, "logs", "shell.log")));
        Assert.False(File.Exists(_received));
    }

    // ---- risorse ----

    [Fact]
    public void GdiAndUserObjects_NotLeakedPerMenu()
    {
        var files = ThreePhotos();
        var (gdi, user) = Sta(() =>
        {
            void Once() { using var s = Session.Open(files); _ = s.Sub; }
            Once();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            var g0 = Native.GdiObjects();
            var u0 = Native.UserObjects();
            const int n = 20;
            for (var i = 0; i < n; i++) Once();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            return ((Native.GdiObjects() - g0) / (double)n, (Native.UserObjects() - u0) / (double)n);
        });
        // Con le Image sulle voci SharpShell 2.7.2 lasciava 20 oggetti GDI e 5 USER a ogni menu
        // (HICON di GetHicon e hbmpItem mai liberati): Esplora ne ha 10.000 in tutto. Ora le
        // bitmap vengono da una cache e un menu in piu' non deve costare nulla.
        _out.WriteLine($"Per menu aperto: {gdi:F2} oggetti GDI e {user:F2} oggetti USER non liberati.");
        Assert.True(gdi < 0.5 && user < 0.5, $"il menu perde oggetti: GDI {gdi}, USER {user} per apertura");
    }
}

[CollectionDefinition("estensione", DisableParallelization = true)]
public sealed class ExtensionCollection;

/// <summary>L'accento di Windows nell'icona: lettura della palette, sfumatura per tema, fallback, chiave della cache.</summary>
public sealed class AccentColorTests
{
    // Palette di fabbrica di Windows 11 (accento #0078D4): R,G,B,0 per colore (l'alfa nel registro e' 0).
    private static readonly byte[] BluePalette =
    {
        0x99, 0xEB, 0xFF, 0, 0x4C, 0xC2, 0xFF, 0, 0x00, 0x91, 0xF8, 0, 0x00, 0x78, 0xD4, 0,
        0x00, 0x5A, 0x9E, 0, 0x00, 0x42, 0x75, 0, 0x00, 0x26, 0x42, 0, 0xF7, 0x63, 0x0C, 0,
    };

    private static readonly byte[] OrangePalette =
    {
        0xFF, 0xD1, 0xA6, 0, 0xFF, 0xB1, 0x62, 0, 0xFF, 0x8C, 0x1A, 0, 0xF7, 0x63, 0x0C, 0,
        0xCA, 0x50, 0x10, 0, 0x99, 0x3C, 0x0C, 0, 0x6B, 0x2A, 0x08, 0, 0x00, 0x00, 0x00, 0,
    };

    [Fact]
    public void DarkTheme_UsesLight2_LightTheme_UsesDark1()
    {
        Assert.Equal(Color.FromArgb(0xFF, 0xFF, 0xB1, 0x62), MenuIcons.AccentFromPalette(OrangePalette, lightTheme: false));
        Assert.Equal(Color.FromArgb(0xFF, 0xCA, 0x50, 0x10), MenuIcons.AccentFromPalette(OrangePalette, lightTheme: true));
    }

    [Fact]
    public void FactoryBluePalette_GivesTheWindowsBlueShades_AlwaysOpaque()
    {
        Assert.Equal(MenuIcons.DefaultAccentOnDark, MenuIcons.AccentFromPalette(BluePalette, false));
        Assert.Equal(MenuIcons.DefaultAccentOnLight, MenuIcons.AccentFromPalette(BluePalette, true));
        Assert.Equal(255, MenuIcons.AccentFromPalette(BluePalette, true).A);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(19)]
    public void MissingOrShortPalette_FallsBackToWindowsBlue(int length)
    {
        var palette = length == 0 ? null : new byte[length];
        Assert.Equal(MenuIcons.DefaultAccentOnDark, MenuIcons.AccentFromPalette(palette, false));
        Assert.Equal(MenuIcons.DefaultAccentOnLight, MenuIcons.AccentFromPalette(palette, true));
        Assert.Equal(MenuIcons.DefaultAccentOnDark, MenuIcons.AccentFromPalette(null, false));
    }

    [Fact]
    public void DefaultBlue_IsTheWindowsBlueFamily()
    {
        // #0078D4 con le sue varianti: la chiara e' piu' chiara dell'accento, la scura piu' scura.
        Assert.True(MenuIcons.DefaultAccentOnDark.GetBrightness() > Color.FromArgb(0x00, 0x78, 0xD4).GetBrightness());
        Assert.True(MenuIcons.DefaultAccentOnLight.GetBrightness() < Color.FromArgb(0x00, 0x78, 0xD4).GetBrightness());
    }

    [Fact]
    public void AccentColor_FromTheRegistry_IsNeverTransparentAndNeverThrows()
    {
        Assert.Equal(255, MenuIcons.AccentColor(true).A);
        Assert.Equal(255, MenuIcons.AccentColor(false).A);
    }

    [Fact]
    public void AccentFor_FollowsTheMenuIconsSetting()
    {
        Assert.Equal(MenuIcons.AccentColor(false), MenuIcons.AccentFor("light"));   // icone chiare = menu scuro
        Assert.Equal(MenuIcons.AccentColor(true), MenuIcons.AccentFor("dark"));
    }

    [Fact]
    public void Hill_IsDrawnInTheAccent_AndTheCacheKeepsOneBitmapPerAccent()
    {
        var line = MenuIcons.Foreground(true);
        var orange = Color.FromArgb(0xFF, 0xCA, 0x50, 0x10);
        var blue = Color.FromArgb(0xFF, 0x00, 0x5A, 0x9E);
        using var a = MenuIcons.RemoveBackground(32, line, orange);
        using var b = MenuIcons.RemoveBackground(32, line, blue);
        // Un pixel dentro la collina (in basso a sinistra, dentro la cornice).
        Assert.Equal(orange, Color.FromArgb(a.GetPixel(8, 26).ToArgb()));
        Assert.Equal(blue, Color.FromArgb(b.GetPixel(8, 26).ToArgb()));

        Assert.Equal(MenuIcons.Cached(MenuIcons.RemoveBackgroundKind, 32, line, orange), MenuIcons.Cached(MenuIcons.RemoveBackgroundKind, 32, line, orange));
        Assert.NotEqual(MenuIcons.Cached(MenuIcons.RemoveBackgroundKind, 32, line, orange), MenuIcons.Cached(MenuIcons.RemoveBackgroundKind, 32, line, blue));
        // I glifi non hanno l'accento: una sola bitmap qualunque sia.
        Assert.Equal(MenuIcons.Cached(MenuIcons.Settings, 32, line, orange), MenuIcons.Cached(MenuIcons.Settings, 32, line, blue));
    }
}

/// <summary>Le icone in entrambi i temi e ai lati di 100-200% di DPI, salvate per guardarle.</summary>
public sealed class IconSheetTests
{
    [Theory]
    [InlineData(16)]
    [InlineData(20)]
    [InlineData(24)]
    [InlineData(32)]
    public void AllIcons_BothThemes_TransparentAndCentered(int size)
    {
        var dump = Path.Combine(AppContext.BaseDirectory, "icone");
        Directory.CreateDirectory(dump);
        foreach (var light in new[] { false, true })
        {
            var color = MenuIcons.Foreground(light);
            var accent = MenuIcons.AccentColor(light);
            foreach (var kind in new[] { MenuIcons.RemoveBackgroundKind, MenuIcons.Veloce, MenuIcons.Normale, MenuIcons.Massima, MenuIcons.Settings })
            {
                using var bmp = kind == MenuIcons.RemoveBackgroundKind ? MenuIcons.RemoveBackground(size, color, accent) : MenuIcons.Glyph(kind, size, color);
                var bounds = MenuIcons.AlphaBounds(bmp);
                Assert.False(bounds.IsEmpty);
                // Centrata entro un pixel e senza toccare il bordo.
                Assert.InRange(bounds.Left - (size - bounds.Right), -1, 1);
                Assert.InRange(bounds.Top - (size - bounds.Bottom), -1, 1);
                Assert.Equal(0, bmp.GetPixel(0, 0).A);
                var name = kind == MenuIcons.RemoveBackgroundKind ? "rimuovi" : char.ConvertToUtf32(kind, 0).ToString("X4");
                bmp.Save(Path.Combine(dump, $"{(light ? "chiaro" : "scuro")}-{name}-{size}.png"), System.Drawing.Imaging.ImageFormat.Png);
            }
        }
    }
}
