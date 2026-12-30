using MatCloud.Contract;
using ThixDock.Core.Business;
using ThixDock.Core.Infrastructure;
using ThixDock.Core.Models;
using ThixDock.Core.Platform;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace ThixDock.Tests;

/// <summary>
/// Every test gets its own data folder, a fresh demo engine (no real Docker engine), a token store in memory and no machine policies. Nothing
/// a test does touches the real engines, settings, Keychain, registry or WSL, no file is opened, shown or moved to the trash by the
/// system and no address or folder opens (<see cref="FileSystemActions.ForTests"/>: Ui.OpenExternal goes there too). A test begins when the app of the UI test
/// before is gone, and closes its own windows at its end (<see cref="UiTestApp"/>).
/// </summary>
internal sealed class TestData : IDisposable
{
    public TestData()
    {
        UiTestApp.BeginTest();
        Folder = Path.Combine(Path.GetTempPath(), "thixdock-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Folder);
        DockStore.Close();
        AppPaths.UseDirectoryForTests(Folder);
        SettingsStore.Reset();
        TokenStore.UseMemoryForTests(true);
        CloudHandoff.Folder = Path.Combine(Folder, "handoff"); // never the sign-in a real MatLauncher left
        AccessPolicy.UsePolicyReaderForTests(_ => false);
        CloudClient.HandlerForTests = null;
        FileSystemActions.ForTests = (action, path) => Actions.Add((action, path));
        SyncService.ResetForTests();
        EngineService.UseDemo(demoOnly: true);
        // never the real wsl.exe, colima or docker: every program answers "done" and the ThixDock engine is not set up
        ProcessRunner.ForTests = (_, _) => new ProcessResult(0, "", "");
        ThixEngineService.UseStateForTests(ThixEngineState.NotInstalled);

        // the docker programs: never the real user PATH, ~/.docker or a download
        UserPath.ForTests = new FakeUserPath(null);
        DockerToolsService.UseLocationsForTests(Path.Combine(Folder, "docker-bin"), Path.Combine(Folder, "cli-plugins"), Path.Combine(Folder, "docker-config.json"));
        DockerToolsService.HttpHandlerForTests = () => throw new InvalidOperationException("Tests download nothing.");

        // no engine of the real computer is found or offered (its pipes, sockets, Docker Desktop installed)
        EngineService.DetectForTests = () => [];
        LocalEngineService.InstalledForTests = () => [];

        // never a real MatDock: its device API and its tunnel are what a test hands in
        MatDockClient.HandlerForTests = () => throw new InvalidOperationException("Tests reach no real MatDock.");
        Core.Infrastructure.Docker.MatDockTransport.ConnectForTests = (_, _, _) => throw new IOException("Tests reach no real MatDock.");
        MatDockService.SignInPollInterval = TimeSpan.FromMilliseconds(1);
    }

    public string Folder { get; }

    /// <summary>What the system would have done (open, reveal, trash, delete) with which path.</summary>
    public List<(string Action, string Path)> Actions { get; } = [];

    public void Dispose()
    {
        try
        {
            UiTestApp.CloseWindows();
        }
        finally
        {
            Restore();
        }
    }

    private void Restore()
    {
        SyncService.Stop();
        EngineService.UseDemo(demoOnly: false);
        ProcessRunner.ForTests = null;
        ProcessRunner.StandardInputForTests = null;
        UserPath.ForTests = null;
        DockerToolsService.UseLocationsForTests(null);
        DockerToolsService.HttpHandlerForTests = null;
        ThixEngineService.UseStateForTests(null);
        EngineService.DetectForTests = null;
        LocalEngineService.InstalledForTests = null;
        try
        {
            MatDockService.LastRevoke.Wait(TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
            // a disconnect that reached no MatDock of the test
        }

        MatDockClient.HandlerForTests = null;
        Core.Infrastructure.Docker.MatDockTransport.ConnectForTests = null;
        MatDockService.SignInPollInterval = null;
        DockStore.Close();
        CloudClient.HandlerForTests = null;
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
