namespace BackDropped.Core.Tests;

/// <summary>Come trovare Python e il motore finto, condiviso dai test del runner e del controller.</summary>
internal static class TestEngine
{
    public static readonly string FakeScript = Path.Combine(AppContext.BaseDirectory, "FakeEngine", "fake_engine.py");

    public static EngineSettings Settings(string scenario, string logDir, string? python = null, string? workDir = null) => new(
        python ?? Environment.GetEnvironmentVariable("REMOVEBG_TEST_PYTHON")
            ?? EngineSettings.DefaultPythonPath,
        [FakeScript, scenario],
        logDir,
        workDir ?? Path.GetTempPath());
}
