using System.Reflection;
using Microsoft.Win32;

namespace BackDropped.Core.Tests;

/// <summary>
/// La registrazione per utente dell'estensione, provata su un ramo di registro di prova
/// (HKCU\Software\BackDropped.Tests\...) al posto di HKCU\Software\Classes, e su cartelle
/// temporanee al posto di %LOCALAPPDATA%\BackDropped\shell.
/// </summary>
public sealed class ShellRegistrationTests : IDisposable
{
    private const string Clsid = "{" + ShellMenu.ClsidString + "}";

    private readonly string _branch = @"Software\BackDropped.Tests\" + Guid.NewGuid().ToString("N");
    private readonly RegistryKey _classes;
    // Apostrofo e spazio: un profilo con apostrofo e accenti (C:\Users\Niccolò D'Angelo\...).
    private readonly string _root = Path.Combine(Path.GetTempPath(), "rb reg d'è #" + Guid.NewGuid().ToString("N")[..6]);
    private readonly string _source;
    private readonly string _copies;
    private readonly string _exe;
    private readonly ShellRegistration _reg;

    public ShellRegistrationTests()
    {
        _classes = Registry.CurrentUser.CreateSubKey(_branch);
        _source = Path.Combine(_root, "app", "shell");
        _copies = Path.Combine(_root, "copie");
        _exe = Path.Combine(_root, "app", "BackDropped.exe");
        Directory.CreateDirectory(_source);
        File.WriteAllText(_exe, "finto");
        // Un assembly vero (serve a leggerne il nome completo) con il nome della DLL dell'estensione.
        File.Copy(typeof(ShellMenu).Assembly.Location, Path.Combine(_source, ShellRegistration.ExtensionFileName));
        File.WriteAllBytes(Path.Combine(_source, "SharpShell.dll"), [1, 2, 3]);
        _reg = new ShellRegistration(_classes, _copies);
    }

    public void Dispose()
    {
        _classes.Dispose();
        Registry.CurrentUser.DeleteSubKeyTree(_branch, false);
        using (var parent = Registry.CurrentUser.OpenSubKey(@"Software\BackDropped.Tests", true))
            if (parent is not null && parent.SubKeyCount == 0)
                Registry.CurrentUser.DeleteSubKey(@"Software\BackDropped.Tests", false);
        Directory.Delete(_root, true);
    }

    private RegistryKey? Open(string path) => _classes.OpenSubKey(path);

    [Fact]
    public void Fresh_StateAbsent() => Assert.Equal(ShellRegistrationState.Absent, _reg.State(_source, _exe));

    [Fact]
    public void Register_WritesClsidForMscoree_PointingToAVersionedCopy()
    {
        _reg.Register(_source, _exe);

        var copy = _reg.VersionedDirectory(_source);
        Assert.StartsWith(_copies, copy);
        var dll = Path.Combine(copy, ShellRegistration.ExtensionFileName);
        Assert.True(File.Exists(dll));
        Assert.True(File.Exists(Path.Combine(copy, "SharpShell.dll")));

        using var clsid = Open($@"CLSID\{Clsid}");
        Assert.NotNull(clsid);
        Assert.Equal(_exe, clsid!.GetValue("AppPath"));
        using var inproc = Open($@"CLSID\{Clsid}\InprocServer32")!;
        Assert.Equal("mscoree.dll", inproc.GetValue(""));
        Assert.Equal("Both", inproc.GetValue("ThreadingModel"));
        Assert.Equal(ShellMenu.ClassName, inproc.GetValue("Class"));
        Assert.Equal("v4.0.30319", inproc.GetValue("RuntimeVersion"));
        var name = AssemblyName.GetAssemblyName(dll);
        Assert.Equal(name.FullName, inproc.GetValue("Assembly"));
        // Come regasm /codebase: file:/// e barre in avanti, senza codifica. La cartella di prova ha
        // spazio, apostrofo, accento e '#': in questa forma mscoree la carica (misurato), mentre
        // un CodeBase codificato ("%20") fallisce con 0x80070002.
        Assert.Equal("file:///" + dll.Replace('\\', '/'), inproc.GetValue("CodeBase"));
        using var versioned = Open($@"CLSID\{Clsid}\InprocServer32\{name.Version}")!;
        Assert.Equal(inproc.GetValue("Assembly"), versioned.GetValue("Assembly"));
        Assert.Equal(inproc.GetValue("CodeBase"), versioned.GetValue("CodeBase"));
        Assert.NotNull(Open($@"CLSID\{Clsid}\Implemented Categories\{{62C8FE65-4EBB-45E7-B440-6E39B2CDBF29}}"));
    }

    [Fact]
    public void Register_AddsTheHandlerForEveryImageExtension()
    {
        _reg.Register(_source, _exe);
        foreach (var ext in ShellMenu.ImageExtensions)
        {
            using var handler = Open($@"SystemFileAssociations\{ext}\shellex\ContextMenuHandlers\{ShellMenu.HandlerName}");
            Assert.NotNull(handler);
            Assert.Equal(Clsid, handler!.GetValue(""));
        }
        Assert.Null(Open(@"SystemFileAssociations\.txt"));
    }

    [Fact]
    public void Register_StateCurrent_ThenOtherWhenTheDllChanges()
    {
        _reg.Register(_source, _exe);
        Assert.Equal(ShellRegistrationState.Current, _reg.State(_source, _exe));

        // Una ricompilazione: stessa cartella, contenuto diverso -> la registrazione punta alla copia vecchia.
        File.WriteAllBytes(Path.Combine(_source, "SharpShell.dll"), [4, 5, 6]);
        Assert.Equal(ShellRegistrationState.Other, _reg.State(_source, _exe));

        _reg.Register(_source, _exe);
        Assert.Equal(ShellRegistrationState.Current, _reg.State(_source, _exe));
    }

    [Fact]
    public void State_OtherWhenAnotherAppIsRegistered()
    {
        _reg.Register(_source, _exe);
        Assert.Equal(ShellRegistrationState.Other, _reg.State(_source, Path.Combine(_root, "altra", "BackDropped.exe")));
    }

    [Fact]
    public void State_OtherWhenAHandlerIsMissing()
    {
        _reg.Register(_source, _exe);
        _classes.DeleteSubKeyTree(@"SystemFileAssociations\.png\shellex\ContextMenuHandlers\" + ShellMenu.HandlerName);
        Assert.Equal(ShellRegistrationState.Other, _reg.State(_source, _exe));
    }

    [Fact]
    public void Register_Twice_SameCopyNoLeftovers()
    {
        _reg.Register(_source, _exe);
        _reg.Register(_source, _exe);
        Assert.Equal([_reg.VersionedDirectory(_source)], Directory.GetDirectories(_copies));
    }

    [Fact]
    public void Register_NewBuild_RemovesOldCopiesThatAreNotInUse()
    {
        _reg.Register(_source, _exe);
        var old = _reg.VersionedDirectory(_source);
        File.WriteAllBytes(Path.Combine(_source, "SharpShell.dll"), [7, 8, 9]);
        _reg.Register(_source, _exe);

        Assert.False(Directory.Exists(old));
        Assert.Equal([_reg.VersionedDirectory(_source)], Directory.GetDirectories(_copies));
    }

    [Fact]
    public void Register_OldCopyInUse_StaysAndIsRemovedLater()
    {
        _reg.Register(_source, _exe);
        var old = _reg.VersionedDirectory(_source);
        File.WriteAllBytes(Path.Combine(_source, "SharpShell.dll"), [7, 8, 9]);
        // Come Esplora risorse che tiene caricata la DLL: aperta senza condivisione in cancellazione.
        using (new FileStream(Path.Combine(old, ShellRegistration.ExtensionFileName), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            _reg.Register(_source, _exe);
            Assert.True(File.Exists(Path.Combine(old, ShellRegistration.ExtensionFileName)));
        }
        _reg.Register(_source, _exe);
        Assert.False(Directory.Exists(old));
    }

    [Fact]
    public void RegisteredAppPath_NullWhenAbsent_ExeWhenRegistered()
    {
        Assert.Null(_reg.RegisteredAppPath());
        _reg.Register(_source, _exe);
        Assert.Equal(_exe, _reg.RegisteredAppPath());
        _reg.Unregister();
        Assert.Null(_reg.RegisteredAppPath());
    }

    [Fact]
    public void RefreshIfStale_ReRegistersOnlyTheSameExeAfterAnUpdate()
    {
        // Mai registrato: non si registra da solo.
        Assert.False(_reg.RefreshIfStale(_source, _exe));
        Assert.Equal(ShellRegistrationState.Absent, _reg.State(_source, _exe));

        // Registrato da questo exe, poi aggiornato (DLL diverse): si rinfresca da solo.
        _reg.Register(_source, _exe);
        Assert.False(_reg.RefreshIfStale(_source, _exe));
        File.WriteAllBytes(Path.Combine(_source, "SharpShell.dll"), [4, 5, 6]);
        Assert.True(_reg.RefreshIfStale(_source, _exe));
        Assert.Equal(ShellRegistrationState.Current, _reg.State(_source, _exe));

        // Registrato da un'altra copia dell'app: non si tocca.
        var other = Path.Combine(_root, "altra", "BackDropped.exe");
        File.WriteAllBytes(Path.Combine(_source, "SharpShell.dll"), [7, 8, 9]);
        Assert.False(_reg.RefreshIfStale(_source, other));
        Assert.Equal(_exe, _reg.RegisteredAppPath());
    }

    [Fact]
    public void Register_CopyLeftHalfDeleted_IsRepaired()
    {
        // Una pulizia interrotta (SharpShell.dll bloccata) lascia la cartella senza la nostra DLL:
        // registrare di nuovo la stessa build deve rimetterla, non fallire per sempre (review M4).
        _reg.Register(_source, _exe);
        var copy = _reg.VersionedDirectory(_source);
        File.Delete(Path.Combine(copy, ShellRegistration.ExtensionFileName));

        _reg.Register(_source, _exe);

        Assert.True(File.Exists(Path.Combine(copy, ShellRegistration.ExtensionFileName)));
        Assert.Equal(ShellRegistrationState.Current, _reg.State(_source, _exe));
    }

    [Fact]
    public void Register_ConcurrentFromTwoBuilds_NeverLeavesAMissingCopy()
    {
        var other = Path.Combine(_root, "altra", "shell");
        Directory.CreateDirectory(other);
        File.Copy(Path.Combine(_source, ShellRegistration.ExtensionFileName), Path.Combine(other, ShellRegistration.ExtensionFileName));
        File.WriteAllBytes(Path.Combine(other, "SharpShell.dll"), [9, 9, 9]);

        // Le registrazioni si serializzano (mutex): dopo ognuna la copia registrata esiste.
        Parallel.For(0, 8, i =>
        {
            var source = i % 2 == 0 ? _source : other;
            new ShellRegistration(_classes, _copies).Register(source, _exe);
        });
        using var inproc = Open($@"CLSID\{Clsid}\InprocServer32")!;
        Assert.True(File.Exists(((string)inproc.GetValue("CodeBase")!).Substring("file:///".Length)));
    }

    [Fact]
    public void Register_MissingExtensionDll_ThrowsReadableError()
    {
        File.Delete(Path.Combine(_source, ShellRegistration.ExtensionFileName));
        var ex = Assert.ThrowsAny<InvalidOperationException>(() => _reg.Register(_source, _exe));
        Assert.Contains(ShellRegistration.ExtensionFileName, ex.Message);
        Assert.Equal(ShellRegistrationState.Absent, _reg.State(_source, _exe));
    }

    [Fact]
    public void Unregister_RemovesKeysAndCopies_KeepsForeignHandlers()
    {
        _reg.Register(_source, _exe);
        using (var other = _classes.CreateSubKey(@"SystemFileAssociations\.jpg\shellex\ContextMenuHandlers\AltroProgramma"))
            other.SetValue("", "{00000000-0000-0000-0000-000000000001}");

        _reg.Unregister();

        Assert.Equal(ShellRegistrationState.Absent, _reg.State(_source, _exe));
        Assert.Null(Open($@"CLSID\{Clsid}"));
        foreach (var ext in ShellMenu.ImageExtensions)
            Assert.Null(Open($@"SystemFileAssociations\{ext}\shellex\ContextMenuHandlers\{ShellMenu.HandlerName}"));
        // Le chiavi rimaste vuote se ne vanno, quelle di altri programmi no.
        Assert.Null(Open(@"SystemFileAssociations\.png"));
        Assert.NotNull(Open(@"SystemFileAssociations\.jpg\shellex\ContextMenuHandlers\AltroProgramma"));
        Assert.Empty(Directory.GetDirectories(_copies));
    }

    [Fact]
    public void Unregister_WhenAbsent_DoesNothing()
    {
        _reg.Unregister();
        Assert.Equal(ShellRegistrationState.Absent, _reg.State(_source, _exe));
    }

    [Fact]
    public void Unregister_LeavesAHandlerThatPointsElsewhere()
    {
        using (var k = _classes.CreateSubKey($@"SystemFileAssociations\.jpg\shellex\ContextMenuHandlers\{ShellMenu.HandlerName}"))
            k.SetValue("", "{00000000-0000-0000-0000-000000000002}");
        _reg.Unregister();
        Assert.NotNull(Open($@"SystemFileAssociations\.jpg\shellex\ContextMenuHandlers\{ShellMenu.HandlerName}"));
    }

    [Fact]
    public void DefaultPaths_AreTheUserOnes()
    {
        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BackDropped", "shell"),
            ShellRegistration.DefaultCopiesDirectory);
        Assert.Equal(@"Software\Classes", ShellRegistration.UserClassesPath);
    }
}
