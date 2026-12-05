using System.Diagnostics;

namespace BackDropped.Core.Tests;

/// <summary>
/// Una giunzione di cartella (mklink /J: non servono privilegi, a differenza di un symlink), per
/// provare che cancellazioni ed enumerazioni non escono dalla cartella seguendo un collegamento.
/// </summary>
internal static class TestJunction
{
    public static void Create(string link, string target)
    {
        var psi = new ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in new[] { "/c", "mklink", "/J", link, target }) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, $"mklink /J non riuscito: {output}");
        Assert.True(new DirectoryInfo(link).Attributes.HasFlag(FileAttributes.ReparsePoint));
    }
}
