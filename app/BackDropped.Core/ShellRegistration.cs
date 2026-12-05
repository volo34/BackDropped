using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32;

namespace BackDropped.Core;

public enum ShellRegistrationState
{
    /// <summary>Nessuna traccia dell'estensione.</summary>
    Absent,

    /// <summary>Registrata, punta alla copia di queste DLL e a questo exe, gestori presenti.</summary>
    Current,

    /// <summary>Registrata, ma per un'altra build, un altro exe o incompleta.</summary>
    Other,
}

/// <summary>
/// Registrazione per utente dell'estensione del menu (spec Fase 3, "Registrazione"): CLSID servita
/// da mscoree.dll e gestore ContextMenuHandlers per ogni estensione immagine, sotto
/// HKCU\Software\Classes, senza amministratore. La CLSID punta a una COPIA delle DLL in una
/// cartella col nome dell'impronta del contenuto: Esplora risorse tiene bloccata la DLL che ha
/// caricato, e cosi' ricompilare o aggiornare l'app non trova mai il file occupato.
/// </summary>
public sealed class ShellRegistration(RegistryKey classesRoot, string copiesDirectory)
{
    public const string ExtensionFileName = "BackDropped.ShellExtension.dll";
    public const string UserClassesPath = @"Software\Classes";

    private const string Clsid = "{" + ShellMenu.ClsidString + "}";
    private const string ClsidPath = @"CLSID\" + Clsid;
    private const string DotNetCategory = "{62C8FE65-4EBB-45E7-B440-6E39B2CDBF29}";

    public static string DefaultCopiesDirectory { get; } = Path.Combine(
        AppLayout.DefaultDataDirectory, "shell");

    /// <summary>La registrazione vera: HKCU\Software\Classes e %LOCALAPPDATA%\BackDropped\shell.</summary>
    public static ShellRegistration ForCurrentUser() =>
        new(Registry.CurrentUser.CreateSubKey(UserClassesPath), DefaultCopiesDirectory);

    private static string HandlerPath(string ext) => $@"SystemFileAssociations\{ext}\shellex\ContextMenuHandlers\{ShellMenu.HandlerName}";

    /// <summary>Dove finisce la copia delle DLL di sourceDirectory: il nome e' l'impronta del loro contenuto.</summary>
    public string VersionedDirectory(string sourceDirectory) => Path.Combine(copiesDirectory, Fingerprint(sourceDirectory));

    private static string[] Dlls(string sourceDirectory)
    {
        var main = Path.Combine(sourceDirectory, ExtensionFileName);
        if (!File.Exists(main))
            throw new InvalidOperationException($"Mancano dei file dell'app ({ExtensionFileName}). Reinstalla l'app.");
        return Directory.GetFiles(sourceDirectory, "*.dll").OrderBy(p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static string Fingerprint(string sourceDirectory)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var dll in Dlls(sourceDirectory))
        {
            sha.AppendData(System.Text.Encoding.UTF8.GetBytes(Path.GetFileName(dll).ToLowerInvariant() + "\0"));
            sha.AppendData(File.ReadAllBytes(dll));
        }
        return Convert.ToHexStringLower(sha.GetHashAndReset())[..16];
    }

    /// <summary>
    /// Come regasm /codebase: file:/// e barre in avanti, SENZA codifica. Misurato su PC A con
    /// CoCreateInstance: il percorso grezzo funziona anche con spazi, apostrofi e '#', mentre
    /// quello codificato (Uri.AbsoluteUri, "%20", "%23") fa fallire mscoree con 0x80070002
    /// anche per un semplice spazio (review M11).
    /// </summary>
    private static string CodeBase(string path) => "file:///" + path.Replace('\\', '/');

    // Due copie dell'app che registrano insieme si cancellerebbero a vicenda la copia appena fatta
    // (RemoveCopiesExcept): registrazione e rimozione passano una alla volta, anche fra processi.
    private static void Exclusive(Action body)
    {
        using var gate = new Mutex(false, @"Local\BackDropped.ShellRegistration");
        var owned = false;
        try
        {
            try { owned = gate.WaitOne(TimeSpan.FromSeconds(30)); }
            catch (AbandonedMutexException) { owned = true; }
            body();
        }
        finally
        {
            if (owned) gate.ReleaseMutex();
        }
    }

    public ShellRegistrationState State(string sourceDirectory, string appExePath)
    {
        using var clsid = classesRoot.OpenSubKey(ClsidPath);
        var handlers = ShellMenu.ImageExtensions.Count(ext => IsOurHandler(ext));
        if (clsid is null) return handlers == 0 ? ShellRegistrationState.Absent : ShellRegistrationState.Other;

        // La cartella con versione costa uno SHA-256 delle DLL: si calcola una volta sola.
        string dll, expected;
        try
        {
            dll = Path.Combine(VersionedDirectory(sourceDirectory), ExtensionFileName);
            expected = CodeBase(dll);
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException) { return ShellRegistrationState.Other; }

        using var inproc = classesRoot.OpenSubKey(ClsidPath + @"\InprocServer32");
        var current = string.Equals(inproc?.GetValue("CodeBase") as string, expected, StringComparison.OrdinalIgnoreCase)
            && string.Equals(clsid.GetValue("AppPath") as string, appExePath, StringComparison.OrdinalIgnoreCase)
            && File.Exists(dll)
            && handlers == ShellMenu.ImageExtensions.Count;
        return current ? ShellRegistrationState.Current : ShellRegistrationState.Other;
    }

    /// <summary>L'exe scritto nella registrazione (valore AppPath della CLSID), null se non registrata.</summary>
    public string? RegisteredAppPath()
    {
        using var clsid = classesRoot.OpenSubKey(ClsidPath);
        return clsid?.GetValue("AppPath") as string;
    }

    /// <summary>
    /// Dopo un aggiornamento dell'app le DLL cambiano e la registrazione punta alla copia vecchia
    /// (stato Other): se l'ha fatta proprio questo exe, la si rifa' in silenzio. Se e' di un'altra
    /// copia dell'app, o non c'e', non si tocca niente (review M16). Vero se ha registrato.
    /// </summary>
    public bool RefreshIfStale(string sourceDirectory, string appExePath)
    {
        if (!string.Equals(RegisteredAppPath(), appExePath, StringComparison.OrdinalIgnoreCase)) return false;
        if (State(sourceDirectory, appExePath) != ShellRegistrationState.Other) return false;
        Register(sourceDirectory, appExePath);
        return true;
    }

    private bool IsOurHandler(string ext)
    {
        using var key = classesRoot.OpenSubKey(HandlerPath(ext));
        return string.Equals(key?.GetValue("") as string, Clsid, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Copia le DLL di sourceDirectory (l'estensione e SharpShell) nella cartella versionata e
    /// registra la CLSID e i gestori. Ripetibile. Poi toglie le copie vecchie non piu' bloccate.
    /// </summary>
    public void Register(string sourceDirectory, string appExePath) =>
        Exclusive(() => RegisterLocked(sourceDirectory, appExePath));

    private void RegisterLocked(string sourceDirectory, string appExePath)
    {
        var target = VersionedDirectory(sourceDirectory);
        CopyOnce(sourceDirectory, target);
        var dll = Path.Combine(target, ExtensionFileName);
        var name = AssemblyName.GetAssemblyName(dll);

        // Da zero: niente sottochiavi di versioni vecchie sotto InprocServer32.
        classesRoot.DeleteSubKeyTree(ClsidPath, false);
        using (var clsid = classesRoot.CreateSubKey(ClsidPath))
        {
            clsid.SetValue("", AppIdentity.DisplayName);
            clsid.SetValue("AppPath", appExePath);
        }
        using (var inproc = classesRoot.CreateSubKey(ClsidPath + @"\InprocServer32"))
        {
            inproc.SetValue("", "mscoree.dll");
            inproc.SetValue("ThreadingModel", "Both");
            WriteAssembly(inproc, name, dll);
        }
        using (var versioned = classesRoot.CreateSubKey($@"{ClsidPath}\InprocServer32\{name.Version}"))
            WriteAssembly(versioned, name, dll);
        classesRoot.CreateSubKey($@"{ClsidPath}\Implemented Categories\{DotNetCategory}").Dispose();

        foreach (var ext in ShellMenu.ImageExtensions)
        {
            using var handler = classesRoot.CreateSubKey(HandlerPath(ext));
            handler.SetValue("", Clsid);
        }

        RemoveCopiesExcept(target);
    }

    private static void WriteAssembly(RegistryKey key, AssemblyName name, string dll)
    {
        key.SetValue("Class", ShellMenu.ClassName);
        key.SetValue("Assembly", name.FullName);
        key.SetValue("RuntimeVersion", "v4.0.30319");
        key.SetValue("CodeBase", CodeBase(dll));
    }

    // In una cartella temporanea e poi rinominata: una copia a meta' non prende mai il nome buono.
    // Una cartella gia' presente ma rimasta a meta' da una pulizia interrotta (una DLL cancellata,
    // l'altra bloccata) si completa con i file che mancano: per impronta il contenuto e' lo stesso.
    private static void CopyOnce(string sourceDirectory, string target)
    {
        var dlls = Dlls(sourceDirectory);
        if (Directory.Exists(target))
        {
            foreach (var dll in dlls)
            {
                var dest = Path.Combine(target, Path.GetFileName(dll));
                if (!File.Exists(dest)) File.Copy(dll, dest);
            }
            return;
        }
        var temp = target + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
        Directory.CreateDirectory(temp);
        foreach (var dll in dlls)
            File.Copy(dll, Path.Combine(temp, Path.GetFileName(dll)));
        try
        {
            Directory.Move(temp, target);
        }
        catch (IOException) when (Directory.Exists(target))
        {
            // Un'altra istanza l'ha appena creata: e' la stessa copia.
            Directory.Delete(temp, true);
        }
    }

    /// <summary>Toglie la CLSID, i nostri gestori, le chiavi rimaste vuote e le copie non bloccate.</summary>
    public void Unregister() => Exclusive(UnregisterLocked);

    private void UnregisterLocked()
    {
        classesRoot.DeleteSubKeyTree(ClsidPath, false);
        foreach (var ext in ShellMenu.ImageExtensions)
        {
            if (!IsOurHandler(ext)) continue;
            classesRoot.DeleteSubKeyTree(HandlerPath(ext), false);
            // Le chiavi create da noi (shellex, ContextMenuHandlers, l'estensione) se restano vuote.
            foreach (var path in new[]
                     {
                         $@"SystemFileAssociations\{ext}\shellex\ContextMenuHandlers",
                         $@"SystemFileAssociations\{ext}\shellex",
                         $@"SystemFileAssociations\{ext}",
                     })
            {
                using (var key = classesRoot.OpenSubKey(path))
                    if (key is null || key.SubKeyCount > 0 || key.ValueCount > 0) break;
                classesRoot.DeleteSubKey(path, false);
            }
        }
        RemoveCopiesExcept(null);
    }

    // Una copia caricata in un explorer.exe non si cancella (file bloccato): resta, e se ne andra'
    // a una registrazione successiva, quando quell'explorer.exe sara' stato chiuso.
    private void RemoveCopiesExcept(string? keep)
    {
        if (!Directory.Exists(copiesDirectory)) return;
        foreach (var dir in Directory.GetDirectories(copiesDirectory))
        {
            if (keep is not null && string.Equals(Path.GetFullPath(dir), Path.GetFullPath(keep), StringComparison.OrdinalIgnoreCase))
                continue;
            try
            {
                // Prima le DLL dell'estensione: se sono bloccate la cartella resta intera e riutilizzabile.
                foreach (var file in Directory.GetFiles(dir).OrderBy(f => !f.EndsWith(ExtensionFileName, StringComparison.OrdinalIgnoreCase)))
                    File.Delete(file);
                Directory.Delete(dir, true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>Avvisa la shell che le associazioni sono cambiate (spec: dopo ogni (de)registrazione).</summary>
    public static void NotifyShell() => SHChangeNotify(SHCNE_ASSOCCHANGED, SHCNF_IDLIST, IntPtr.Zero, IntPtr.Zero);

    private const int SHCNE_ASSOCCHANGED = 0x08000000;
    private const uint SHCNF_IDLIST = 0;

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);
}
