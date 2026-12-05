using System.Text.Json.Nodes;

namespace BackDropped.Core.Tests;

/// <summary>Le impostazioni nuove della Fase 5: ForzaGpu e ControllaVersioni, e gli argomenti che ne derivano.</summary>
public sealed class Fase5SettingsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rb-f5s-" + Guid.NewGuid().ToString("N"));
    private string P => Path.Combine(_dir, "s.json");
    private static readonly Catalog C = TestCatalog.Default;
    private static readonly Dictionary<string, string> None = [];

    public Fase5SettingsTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => Directory.Delete(_dir, true);

    [Fact]
    public void Defaults_NoForceAndChecksOn()
    {
        var s = EngineSettings.Load(P, @"C:\log", C);
        Assert.False(s.ForceGpu);
        Assert.True(s.CheckUpdates);
    }

    [Fact]
    public void Load_ReadsBothKeys()
    {
        File.WriteAllText(P, "{\"ForzaGpu\":true,\"ControllaVersioni\":false}");
        var s = EngineSettings.Load(P, @"C:\log", C);
        Assert.True(s.ForceGpu);
        Assert.False(s.CheckUpdates);
        var l = EngineSettings.LoadLenient(P, @"C:\log", C);
        Assert.True(l.ForceGpu);
        Assert.False(l.CheckUpdates);
    }

    [Fact]
    public void Load_WrongType_IsAnError_LenientIgnoresIt()
    {
        File.WriteAllText(P, "{\"ForzaGpu\":\"si\",\"Device\":\"cpu\"}");
        Assert.Throws<SettingsFileException>(() => EngineSettings.Load(P, @"C:\log", C));
        var l = EngineSettings.LoadLenient(P, @"C:\log", C);
        Assert.False(l.ForceGpu);
        Assert.Equal("cpu", l.Device);
    }

    [Fact]
    public void Save_WritesOnlyNonDefaults_AndLeavesThemAloneWhenNull()
    {
        EngineSettings.Save(P, C, None, "auto", forceGpu: true, checkUpdates: false);
        var root = JsonNode.Parse(File.ReadAllText(P))!.AsObject();
        Assert.True((bool)root["ForzaGpu"]!);
        Assert.False((bool)root["ControllaVersioni"]!);

        // null = non toccare
        EngineSettings.Save(P, C, None, "cpu");
        root = JsonNode.Parse(File.ReadAllText(P))!.AsObject();
        Assert.True((bool)root["ForzaGpu"]!);
        Assert.False((bool)root["ControllaVersioni"]!);

        // tornati ai predefiniti: chiavi tolte
        EngineSettings.Save(P, C, None, "cpu", forceGpu: false, checkUpdates: true);
        root = JsonNode.Parse(File.ReadAllText(P))!.AsObject();
        Assert.False(root.ContainsKey("ForzaGpu"));
        Assert.False(root.ContainsKey("ControllaVersioni"));
    }

    [Fact]
    public void Save_KeepsTheKeysOfTheOtherCallers()
    {
        File.WriteAllText(P, "{\"forzagpu\":true,\"PythonPath\":\"X:\\\\py.exe\"}");
        EngineSettings.Save(P, C, None, "auto", menuIcons: "dark");
        var s = EngineSettings.Load(P, @"C:\log", C);
        Assert.True(s.ForceGpu);
        Assert.Equal(@"X:\py.exe", s.PythonPath);
    }

    [Fact]
    public void Reset_DoesNotTouchThem()
    {
        // «Ripristina» passa solo modelli e dispositivo: le altre chiavi restano.
        EngineSettings.Save(P, C, None, "auto", forceGpu: true, checkUpdates: false);
        EngineSettings.Save(P, C, None, "auto");
        var s = EngineSettings.Load(P, @"C:\log", C);
        Assert.True(s.ForceGpu);
        Assert.False(s.CheckUpdates);
    }

    // ---- argomenti del motore ----

    private static EngineSettings S(string device, bool force) =>
        new EngineSettings("py", [], "log", "w") { Device = device, ForceGpu = force };

    [Fact]
    public void BatchArgs_Auto_NoDeviceArgument()
    {
        var args = EngineRunner.BatchArgs(S("auto", false), "normale", "list.txt");
        Assert.DoesNotContain("--device", args);
        Assert.DoesNotContain("--forza-gpu", args);
    }

    [Fact]
    public void BatchArgs_Forced_CudaAndForza()
    {
        var args = EngineRunner.BatchArgs(S("auto", true), "normale", "list.txt");
        Assert.Equal(["--preset", "normale", "--device", "cuda", "--forza-gpu", "--files-from", "list.txt"], args);
    }

    [Fact]
    public void BatchArgs_CpuWinsOverForce()
    {
        var args = EngineRunner.BatchArgs(S("cpu", true), "normale", "list.txt");
        Assert.Equal(["--preset", "normale", "--device", "cpu", "--files-from", "list.txt"], args);
    }
}
