using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace BackDropped.ShellExtension;

/// <summary>
/// Le icone del menu, disegnate al momento alla dimensione dei menu per il DPI corrente e nel colore
/// del tema delle app. Bitmap ARGB 32 bpp con alfa vera: SharpShell le passa al menu come
/// HBITMAP PARGB32 (premoltiplicate), quindi niente fondo nero.
/// </summary>
internal static class MenuIcons
{
    // Glifi di Fluent UI System Icons (Microsoft, MIT), variante 20_regular, gli stessi delle schede
    // della pagina Impostazioni. Stringhe e non char: image_sparkle sta fuori dal piano base
    // (U+F01F1, coppia surrogata). Codepoint letti dalla cmap del .ttf incluso, che e' quello che si
    // disegna: la mappa .json del repository di Microsoft non e' allineata al .ttf per i glifi oltre
    // U+F0000 (li' image_sparkle_20 e' U+F0071, che nel .ttf e' "mention_32").
    public const string Veloce = "\uE618";                    // ic_fluent_flash_20_regular (Qualita' bassa)
    public const string Normale = "\uF488";                   // ic_fluent_image_20_regular (Qualita' media)
    public const string Massima = "\U000F01F1";               // ic_fluent_image_sparkle_20_regular (Qualita' alta)
    public const string Settings = "\uF6A9";                  // ic_fluent_settings_20_regular

    // Il font gia' in uso al posto di Fluent System Icons, se il file non c'e' (o non si carica):
    // gli stessi glifi, nei codepoint di Segoe Fluent Icons.
    private static readonly Dictionary<string, string> SegoeFallback = new()
    {
        [Veloce] = "\uE945",
        [Normale] = "\uE9E9",
        [Massima] = "\uE734",
        [Settings] = "\uE713",
    };

    // Il colore di accento di Windows, unico colore delle icone (la collina di «Rimuovi sfondo»):
    // come fanno le app WinUI, la sfumatura dipende dal tema (scuro: SystemAccentColorLight2, chiaro:
    // SystemAccentColorDark1). Fallback, se la palette non si legge: il blu predefinito di Windows
    // (accento #0078D4, le sue sfumature Light2 e Dark1 dalla palette di fabbrica).
    public static readonly Color DefaultAccentOnDark = Color.FromArgb(0x4C, 0xC2, 0xFF);
    public static readonly Color DefaultAccentOnLight = Color.FromArgb(0x00, 0x5A, 0x9E);

    private const int AccentLight2 = 1;
    private const int AccentDark1 = 4;

    /// <summary>
    /// L'accento dalla AccentPalette di Windows (HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\Accent):
    /// colori da 4 byte R,G,B,A (l'alfa nel registro e' 0 e si ignora) nell'ordine Light3, Light2,
    /// Light1, Accent, Dark1, Dark2, Dark3, ... Palette mancante o troppo corta: il blu predefinito.
    /// </summary>
    internal static Color AccentFromPalette(byte[]? palette, bool lightTheme)
    {
        var index = lightTheme ? AccentDark1 : AccentLight2;
        if (palette == null || palette.Length < (AccentDark1 + 1) * 4)
            return lightTheme ? DefaultAccentOnLight : DefaultAccentOnDark;
        var at = index * 4;
        return Color.FromArgb(0xFF, palette[at], palette[at + 1], palette[at + 2]);
    }

    /// <summary>L'accento di Windows per il tema indicato; mai un'eccezione (dentro explorer.exe).</summary>
    public static Color AccentColor(bool lightTheme)
    {
        byte[]? palette = null;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Accent");
            palette = key?.GetValue("AccentPalette") as byte[];
        }
        catch (Exception) { }
        return AccentFromPalette(palette, lightTheme);
    }

    /// <summary>Chiave dell'icona "Rimuovi sfondo" (le altre sono il carattere del glifo).</summary>
    public const string RemoveBackgroundKind = "rimuovi-sfondo";

    private static readonly Dictionary<(string Kind, int Size, int Argb, int AccentArgb), IntPtr> Cache = new();
    private static readonly object CacheGate = new();

    /// <summary>
    /// La HBITMAP PARGB32 di un'icona, creata una volta per tipo, lato e colore e poi riusata da
    /// tutti i menu: dentro explorer.exe non si alloca nulla a ogni apertura. Restano vive quanto il
    /// processo (pochi oggetti: 5 icone per ogni combinazione di DPI, tema e accento usata). L'accento
    /// sta nella chiave solo per l'icona che lo usa: se l'utente lo cambia se ne disegna una nuova.
    /// </summary>
    public static IntPtr Cached(string kind, int size, Color color, Color accent)
    {
        var isApp = kind == RemoveBackgroundKind;
        var key = (kind, size, color.ToArgb(), isApp ? accent.ToArgb() : 0);
        lock (CacheGate)
        {
            if (Cache.TryGetValue(key, out var existing)) return existing;
            using var bmp = kind == RemoveBackgroundKind ? RemoveBackground(size, color, accent) : Glyph(kind, size, color);
            var hbitmap = ToPremultipliedHBitmap(bmp);
            Cache[key] = hbitmap;
            return hbitmap;
        }
    }

    /// <summary>DIB 32 bpp dall'alto in basso con alfa premoltiplicata, il formato che i menu disegnano con trasparenza.</summary>
    internal static IntPtr ToPremultipliedHBitmap(Bitmap bmp)
    {
        int w = bmp.Width, h = bmp.Height;
        var bi = new BITMAPINFOHEADER
        {
            biSize = Marshal.SizeOf<BITMAPINFOHEADER>(),
            biWidth = w,
            biHeight = -h,
            biPlanes = 1,
            biBitCount = 32,
        };
        var hbitmap = CreateDIBSection(IntPtr.Zero, ref bi, 0, out var bits, IntPtr.Zero, 0);
        if (hbitmap == IntPtr.Zero || bits == IntPtr.Zero)
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "CreateDIBSection");

        var src = new byte[w * h * 4];
        var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            for (var y = 0; y < h; y++)
                Marshal.Copy(data.Scan0 + y * data.Stride, src, y * w * 4, w * 4);
        }
        finally
        {
            bmp.UnlockBits(data);
        }
        for (var i = 0; i < src.Length; i += 4)
        {
            var a = src[i + 3];
            src[i] = (byte)((src[i] * a + 127) / 255);
            src[i + 1] = (byte)((src[i + 1] * a + 127) / 255);
            src[i + 2] = (byte)((src[i + 2] * a + 127) / 255);
        }
        Marshal.Copy(src, 0, bits, src.Length);
        return hbitmap;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public int biSize, biWidth, biHeight;
        public short biPlanes, biBitCount;
        public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
    }

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER bmi, uint usage, out IntPtr bits, IntPtr section, uint offset);

    public static string GlyphFor(string preset) => preset switch
    {
        "veloce" => Veloce,
        "normale" => Normale,
        _ => Massima,
    };

    /// <summary>Tema delle app di Windows: chiaro se la chiave manca (il predefinito di Windows).</summary>
    public static bool LightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is not int v || v != 0;
        }
        catch (Exception)
        {
            return true;
        }
    }

    /// <summary>Bianco su scuro, quasi nero su chiaro (come i glifi dei menu di Windows 11).</summary>
    public static Color Foreground(bool light) => light ? Color.FromArgb(0x1B, 0x1B, 0x1B) : Color.White;

    /// <summary>
    /// Colore delle icone secondo l'impostazione "Icone del menu" (MenuIcons): "light" = icone
    /// chiare (bianche, per menu scuri), "dark" = icone scure (quasi nere, per menu chiari),
    /// "auto" = dal tema delle app. Serve quando qualcosa (Nilesoft Shell, StartAllBack, mod di
    /// Windhawk) ridisegna il menu scuro anche in tema chiaro: da dentro non si vede (review M1).
    /// </summary>
    public static Color ForegroundFor(string menuIcons) => Foreground(MenuIsLight(menuIcons));

    /// <summary>Il menu e' chiaro? "light" = icone chiare = menu scuro; "dark" = menu chiaro; "auto" = tema delle app.</summary>
    internal static bool MenuIsLight(string menuIcons) => menuIcons switch
    {
        "light" => false,
        "dark" => true,
        _ => LightTheme(),
    };

    /// <summary>L'accento di Windows nella sfumatura del tema del menu (stessa regola di <see cref="ForegroundFor"/>).</summary>
    public static Color AccentFor(string menuIcons) => AccentColor(MenuIsLight(menuIcons));

    /// <summary>Lato dell'icona dei menu (SM_CXSMICON) al DPI con cui il thread di Esplora disegna.</summary>
    public static int IconSize()
    {
        var dpi = CurrentDpi();
        try
        {
            var size = GetSystemMetricsForDpi(SM_CXSMICON, (uint)dpi);
            if (size > 0) return size;
        }
        catch (EntryPointNotFoundException) { }
        return (int)Math.Round(16 * dpi / 96.0);
    }

    private static int CurrentDpi()
    {
        try
        {
            // Un thread non consapevole del DPI disegna a 96 e Windows lo ingrandisce; uno "di
            // sistema" usa il DPI di sistema; uno per monitor (Esplora risorse) quello del monitor
            // dove si apre il menu: quello sotto il cursore se il cursore e' sulla finestra in
            // primo piano (clic destro, anche sul desktop che copre tutti i monitor), altrimenti
            // quello della finestra (Maiusc+F10 col mouse altrove) (review M9).
            var awareness = GetAwarenessFromDpiAwarenessContext(GetThreadDpiAwarenessContext());
            if (awareness == DPI_AWARENESS_UNAWARE) return 96;
            if (awareness == DPI_AWARENESS_SYSTEM_AWARE) return (int)GetDpiForSystem();
            var foreground = GetForegroundWindow();
            var monitor = GetCursorPos(out var cursor) && GetWindowRect(foreground, out var rect)
                && cursor.X >= rect.Left && cursor.X < rect.Right && cursor.Y >= rect.Top && cursor.Y < rect.Bottom
                ? MonitorFromPoint(cursor, MONITOR_DEFAULTTONEAREST)
                : MonitorFromWindow(foreground, MONITOR_DEFAULTTONEAREST);
            if (monitor != IntPtr.Zero && GetDpiForMonitor(monitor, MDT_EFFECTIVE_DPI, out var x, out _) == 0 && x > 0)
                return (int)x;
            return (int)GetDpiForSystem();
        }
        catch (Exception)
        {
            return 96;
        }
    }

    /// <summary>Un glifo di Fluent System Icons (o, senza il file del font, di Segoe Fluent Icons / Segoe MDL2 Assets), centrato al pixel.</summary>
    public static Bitmap Glyph(string glyph, int size, Color color)
    {
        var family = FluentFamily();
        var text = glyph;
        if (family == null)
        {
            family = SegoeFamily();
            if (!_loggedFallback)
            {
                _loggedFallback = true;
                ShellLog.Info($"Font {FontFileName} non trovato (cartella dell'app: {AppDirectory ?? "?"}): icone di Segoe Fluent Icons.");
            }
            if (SegoeFallback.TryGetValue(glyph, out var fallback)) text = fallback;
        }
        using var font = new Font(family, size, FontStyle.Regular, GraphicsUnit.Pixel);

        // La linea di base cade su un pixel intero: i glifi sono disegnati su una griglia in em e
        // a 16 px (il lato dei menu al 100%) le loro linee cadono cosi' sui pixel.
        var ascent = size * family.GetCellAscent(FontStyle.Regular) / (double)family.GetEmHeight(FontStyle.Regular);
        var baseline = (float)(Math.Ceiling(ascent) - ascent);

        // Prima passata su una tela doppia (niente tagli) per misurare dove cade il glifo, poi lo si
        // centra spostandolo di pixel interi, che non rovinano l'allineamento alla griglia.
        var margin = size / 2;
        int dx, dy;
        using (var probe = Draw(text, font, 2 * size, color, margin, margin + baseline))
        {
            var bounds = AlphaBounds(probe);
            if (bounds.IsEmpty) throw new InvalidOperationException($"Glifo U+{char.ConvertToUtf32(text, 0):X4} vuoto nel font {family.Name}.");
            dx = (int)Math.Round((size - bounds.Width) / 2.0) - (bounds.Left - margin);
            dy = (int)Math.Round((size - bounds.Height) / 2.0) - (bounds.Top - margin);
        }
        return Draw(text, font, size, color, dx, dy + baseline);
    }

    private static Bitmap Draw(string text, Font font, int canvas, Color color, float x, float y)
    {
        var bmp = new Bitmap(canvas, canvas, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.Clear(Color.Transparent);
        // Niente ClearType: su un fondo trasparente i colori dei sottopixel diventerebbero frange.
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        using var brush = new SolidBrush(color);
        g.DrawString(text, font, brush, new PointF(x, y), StringFormat.GenericTypographic);
        return bmp;
    }

    private static bool _loggedFallback;
    private static readonly object FontGate = new();
    private static PrivateFontCollection? _fluentFonts;
    private static bool _fluentTried;

    public const string FontFileName = "FluentSystemIcons-Regular.ttf";

    /// <summary>Cartella dell'app (quella dell'exe da AppPath): l'estensione gira da una copia delle DLL in %LOCALAPPDATA%, il font sta in Assets\Fonts\ dell'app.</summary>
    internal static string? AppDirectory { get; set; }

    /// <summary>Vero se il file del font c'e' e si e' caricato (per i test).</summary>
    internal static bool FluentFontAvailable => FluentFamily() != null;

    /// <summary>
    /// Fluent System Icons dal file del font, caricato in una PrivateFontCollection: niente
    /// installazione nel sistema, vive quanto il processo. Null se il file manca o non si carica
    /// (si ricade su Segoe Fluent Icons).
    /// </summary>
    private static FontFamily? FluentFamily()
    {
        lock (FontGate)
        {
            if (!_fluentTried)
            {
                var path = FindFontFile();
                // Senza file si riprova alla prossima icona (AppDirectory si imposta alla creazione del menu).
                if (path == null) return null;
                _fluentTried = true;
                try
                {
                    var collection = new PrivateFontCollection();
                    collection.AddFontFile(path);
                    if (collection.Families.Length > 0) _fluentFonts = collection;
                    else collection.Dispose();
                }
                catch (Exception ex)
                {
                    ShellLog.Error("Font Fluent System Icons", ex);
                }
            }
            return _fluentFonts?.Families[0];
        }
    }

    /// <summary>Il font si cerca in Assets\Fonts\ dell'app e in Fonts\ accanto alla DLL (harness, build).</summary>
    private static string? FindFontFile()
    {
        var candidates = new List<string>();
        if (AppDirectory != null) candidates.Add(Path.Combine(AppDirectory, "Assets", "Fonts", FontFileName));
        try
        {
            var dir = Path.GetDirectoryName(new Uri(typeof(MenuIcons).Assembly.CodeBase).LocalPath);
            if (dir != null) candidates.Add(Path.Combine(dir, "Fonts", FontFileName));
        }
        catch (Exception) { }
        return candidates.FirstOrDefault(File.Exists);
    }

    private static FontFamily SegoeFamily()
    {
        foreach (var name in new[] { "Segoe Fluent Icons", "Segoe MDL2 Assets" })
        {
            try { return new FontFamily(name); }
            catch (ArgumentException) { }
        }
        throw new InvalidOperationException("Né Fluent System Icons né Segoe Fluent Icons né Segoe MDL2 Assets sono disponibili.");
    }

    /// <summary>Il rettangolo dei pixel con alfa diversa da zero.</summary>
    internal static Rectangle AlphaBounds(Bitmap bmp)
    {
        int left = bmp.Width, top = bmp.Height, right = -1, bottom = -1;
        for (var y = 0; y < bmp.Height; y++)
        for (var x = 0; x < bmp.Width; x++)
        {
            if (bmp.GetPixel(x, y).A == 0) continue;
            if (x < left) left = x;
            if (x > right) right = x;
            if (y < top) top = y;
            if (y > bottom) bottom = y;
        }
        return right < 0 ? Rectangle.Empty : Rectangle.FromLTRB(left, top, right + 1, bottom + 1);
    }

    /// <summary>
    /// "Rimuovi sfondo": una foto a linea (cornice, montagna) nel colore del tema, come l'icona
    /// dell'app: lo sfondo in alto a destra e' a scacchi (tolto) e il soggetto, la collina, e' l'unico
    /// tocco di verde. Disegnata su una griglia di 16 unita' scalata al lato richiesto; linee e
    /// quadretti cadono su pixel interi.
    /// </summary>
    public static Bitmap RemoveBackground(int size, Color line, Color accent)
    {
        var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.Clear(Color.Transparent);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        // Pixel i = [i, i+1]: una linea di spessore dispari e' nitida se centrata su i + 0.5.
        g.PixelOffsetMode = PixelOffsetMode.Half;

        var s = size / 16f;
        var w = Math.Max(1, (int)Math.Round(s));        // spessore delle linee
        var m = Math.Max(1, (int)Math.Round(s));        // margine esterno
        var odd = w % 2 == 1 ? 0.5f : 0f;
        float L(float v) => (float)Math.Floor(v * s) + odd;   // coordinata di una linea

        // Cornice (linea centrata sul bordo) e il suo interno, che taglia scacchi e collina.
        var frame = RectangleF.FromLTRB(m + w / 2f, m + w / 2f, size - m - w / 2f, size - m - w / 2f);
        var radius = Math.Max(2f, 2.5f * s);
        var inner = RectangleF.FromLTRB(m + w, m + w, size - m - w, size - m - w);

        using var clip = RoundedRect(inner, Math.Max(1f, radius - w / 2f));
        g.SetClip(clip);

        // Scacchi in alto a destra: tre colonne per due righe, quadretti pieni alternati.
        var c = Math.Max(2, (int)Math.Round(2 * s));
        var right = (int)inner.Right;
        var top = (int)inner.Top;
        using (var checker = new SolidBrush(Color.FromArgb(120, line)))
        {
            g.SmoothingMode = SmoothingMode.None;
            for (var row = 0; row < 2; row++)
            for (var col = 0; col < 3; col++)
                if ((row + col) % 2 == 1)
                    g.FillRectangle(checker, right - (3 - col) * c, top + row * c, c, c);
            g.SmoothingMode = SmoothingMode.AntiAlias;
        }

        using var pen = new Pen(line, w) { LineJoin = LineJoin.Round, StartCap = LineCap.Flat, EndCap = LineCap.Flat };
        // Montagna: due versanti a 45 gradi che escono dalla cornice, dietro la collina.
        g.DrawLines(pen, new[]
        {
            new PointF(L(0.5f), L(13.5f)),
            new PointF(L(7.5f), L(6.5f)),
            new PointF(L(14.5f), L(13.5f)),
        });

        // Collina davanti, nell'accento: un'ellisse centrata a sinistra, alta a sinistra e piu' bassa a destra.
        using (var hill = new SolidBrush(accent))
            g.FillEllipse(hill, -8 * s, 9.5f * s, 24 * s, 14 * s);
        g.ResetClip();

        using (var path = RoundedRect(frame, radius))
            g.DrawPath(pen, path);
        return bmp;
    }

    private static GraphicsPath RoundedRect(RectangleF r, float radius)
    {
        var d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(r.Left, r.Top, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Top, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    private const int SM_CXSMICON = 49;
    private const int DPI_AWARENESS_UNAWARE = 0;
    private const int DPI_AWARENESS_SYSTEM_AWARE = 1;
    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const int MDT_EFFECTIVE_DPI = 0;

    [DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int nIndex, uint dpi);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForSystem();

    [DllImport("user32.dll")]
    private static extern IntPtr GetThreadDpiAwarenessContext();

    [DllImport("user32.dll")]
    private static extern int GetAwarenessFromDpiAwarenessContext(IntPtr value);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X, Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT point);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);
}
