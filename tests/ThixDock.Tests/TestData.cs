using MatCloud.Contract;
using ThixDock.Core.Business;
using ThixDock.Core.Infrastructure;
using ThixDock.Core.Platform;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace ThixDock.Tests;

/// <summary>
/// Every test gets its own data folder, a fresh demo engine (no real Docker engine), a token store in memory and no machine policies. Nothing
/// a test does touches the real engines, settings, Keychain, registry or WSL, no file is opened, shown or moved to the trash by the
/// system (<see cref="FileSystemActions.ForTests"/>), and no address or folder opens (<see cref="Ui.OpenExternalForTests"/>).
/// </summary>
internal sealed class TestData : IDisposable
{
    public TestData()
    {
        Folder = Path.Combine(Path.GetTempPath(), "thixdock-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Folder);
        DockStore.Close();
        AppPaths.UseDirectoryForTests(Folder);
        SettingsStore.Reset();
        TokenStore.UseMemoryForTests(true);
        CloudHandoff.Folder = Path.Combine(Folder, "handoff"); // never the sign-in a real ThixLauncher left
        AccessPolicy.UsePolicyReaderForTests(_ => false);
        CloudClient.HandlerForTests = null;
        Ui.OpenExternalForTests = _ => { }; // never a real browser or folder
        FileSystemActions.ForTests = (action, path) => Actions.Add((action, path));
        SyncService.ResetForTests();
        EngineService.UseDemo(demoOnly: true);
        // never the real wsl.exe, colima or docker: every program answers "done" and the ThixDock engine is not set up
        ProcessRunner.ForTests = (_, _) => new ProcessResult(0, "", "");
        ThixEngineService.UseStateForTests(ThixEngineState.NotInstalled);

        // no engine of the real computer is found or offered (its pipes, sockets, Docker Desktop installed)
        EngineService.DetectForTests = () => [];
        LocalEngineService.InstalledForTests = () => [];
    }

    public string Folder { get; }

    /// <summary>What the system would have done (open, reveal, trash, delete) with which path.</summary>
    public List<(string Action, string Path)> Actions { get; } = [];

    public void Dispose()
    {
        SyncService.Stop();
        EngineService.UseDemo(demoOnly: false);
        ProcessRunner.ForTests = null;
        ThixEngineService.UseStateForTests(null);
        EngineService.DetectForTests = null;
        LocalEngineService.InstalledForTests = null;
        DockStore.Close();
        CloudClient.HandlerForTests = null;
        Ui.OpenExternalForTests = null;
        FileSystemActions.ForTests = null;
        AccessPolicy.UsePolicyReaderForTests(null);
        TokenStore.UseMemoryForTests(false);
        CloudHandoff.Folder = CloudHandoff.DefaultFolder();
        SettingsStore.Reset();
        AppPaths.UseDirectoryForTests(null);
        AppClock.Pin(null);
        try
        {
            Directory.Delete(Folder, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }
}
