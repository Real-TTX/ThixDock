using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MatDesktop;
using ThixDock.Controls;
using ThixDock.Core.Business;
using ThixDock.Core.Infrastructure.Docker;
using ThixDock.Core.Models;

namespace ThixDock.Tests;

/// <summary>
/// "Lokale Engine hinzufügen", the quick add of an engine of this computer: the addresses it takes (a pipe on Windows, a socket elsewhere – never
/// another computer), what it offers (found engines, Docker Desktop installed but not running), one click adds and shows it, the added engine
/// keeps the key of the found one and its name while it does not run, changes and removal, the policy, and the page driven like a user would.
/// The found and installed engines are given (<see cref="EngineService.DetectForTests"/>, <see cref="LocalEngineService.InstalledForTests"/>).
/// </summary>
public sealed class AddLocalEngineTests
{
    private static readonly string DesktopAddress = OperatingSystem.IsWindows() ? "npipe:////./pipe/dockerDesktopLinuxEngine" : "unix:///Users/anna/.docker/run/docker.sock";
    private static readonly string PodmanAddress = OperatingSystem.IsWindows() ? "npipe:////./pipe/podman-machine-default" : "unix:///Users/anna/.colima/default/docker.sock";

    // ---- Addresses --------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("dockerDesktopLinuxEngine", "dockerDesktopLinuxEngine")]
    [InlineData(@"\\.\pipe\docker_engine", "docker_engine")]
    [InlineData("//./pipe/docker_engine", "docker_engine")]
    [InlineData("npipe:////./pipe/podman-machine-default", "podman-machine-default")]
    [InlineData("  npipe:////./pipe/docker_engine  ", "docker_engine")]
    public void Windows_takes_a_pipe_by_its_name_or_address(string address, string pipe)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Assert.Equal(new DockerEndpoint(EndpointKind.NamedPipe, pipe), LocalEngineService.ParseAddress(address));
    }

    [Theory]
    [InlineData("/var/run/docker.sock", "/var/run/docker.sock")]
    [InlineData("unix:///var/run/docker.sock", "/var/run/docker.sock")]
    [InlineData("unix:/var/run/docker.sock", "/var/run/docker.sock")]
    public void macOS_takes_a_socket_by_its_path(string address, string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        Assert.Equal(new DockerEndpoint(EndpointKind.UnixSocket, path), LocalEngineService.ParseAddress(address));
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.Equal(Path.Combine(home, ".colima", "default", "docker.sock"), LocalEngineService.ParseAddress("~/.colima/default/docker.sock").Address);
    }

    [Theory]
    [InlineData("")]
    [InlineData("tcp://server:2375")]
    [InlineData("ssh://anna@server")]
    [InlineData("https://server:2376")]
    public void Another_computer_or_nothing_is_no_local_engine(string address)
    {
        var exception = Assert.Throws<BusinessException>(() => LocalEngineService.ParseAddress(address));
        Assert.Equal(nameof(LocalEngineInput.Address), exception.Field);
        if (address.Contains("://", StringComparison.Ordinal))
        {
            Assert.Contains("Neue Verbindung", exception.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("unix:///var/run/docker.sock")]
    [InlineData("pipe with spaces")]
    [InlineData("-option")]
    [InlineData(@"\\server\pipe\docker_engine")]
    public void Windows_refuses_what_is_no_pipe_of_this_computer(string address)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Assert.Throws<BusinessException>(() => LocalEngineService.ParseAddress(address));
    }

    [Theory]
    [InlineData("npipe:////./pipe/docker_engine")]
    [InlineData("relative/docker.sock")]
    [InlineData("docker.sock")]
    public void macOS_refuses_what_is_no_socket_path(string address)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        Assert.Throws<BusinessException>(() => LocalEngineService.ParseAddress(address));
    }

    // ---- The quick add ----------------------------------------------------------------------------------------------------

    [Fact]
    public void The_quick_add_offers_the_found_engines_and_Docker_Desktop_installed_but_not_running()
    {
        using var data = new TestData();
        EngineService.DetectForTests = () => [Found("Podman", PodmanAddress)];
        LocalEngineService.InstalledForTests = () => [("Docker Desktop", DesktopAddress)];

        var candidates = LocalEngineService.Candidates();

        Assert.Equal(["Podman", "Docker Desktop"], candidates.Select(candidate => candidate.Name));
        Assert.True(candidates[0].IsRunning);
        Assert.False(candidates[1].IsRunning);
        Assert.Equal("Installiert, läuft gerade nicht", candidates[1].Description);
        Assert.All(candidates, candidate => Assert.False(candidate.IsAdded));

        // installed and running: offered once, as running
        EngineService.DetectForTests = () => [Found("Docker Desktop", DesktopAddress)];
        Assert.True(Assert.Single(LocalEngineService.Candidates()).IsRunning);
    }

    [Fact]
    public void One_click_adds_it_with_the_key_of_the_found_one_and_it_stays_under_its_name_while_it_does_not_run()
    {
        using var data = new TestData();
        var desktop = Found("Docker Desktop", DesktopAddress);
        EngineService.DetectForTests = () => [desktop];
        EngineService.Select(desktop.Key); // chosen before it was added

        var engine = LocalEngineService.Add(Assert.Single(LocalEngineService.Candidates()));

        Assert.Equal("Docker Desktop", engine.Name);
        Assert.Equal(desktop.Key, LocalEngineService.KeyOf(engine));
        var listed = Assert.Single(EngineService.Targets(), target => target.Source == EngineSource.Local);
        Assert.Equal(engine.Id, listed.LocalEngineId);
        Assert.Equal(desktop.Description, listed.Description);
        Assert.Equal(desktop.Key, EngineService.Current?.Key); // the choice survived the adding
        Assert.True(Assert.Single(LocalEngineService.Candidates()).IsAdded);

        // Docker Desktop quits: the added engine stays, saying so
        EngineService.DetectForTests = () => [];
        var stopped = Assert.Single(EngineService.Targets(), target => target.Source == EngineSource.Local);
        Assert.Equal("Docker Desktop", stopped.Name);
        Assert.Contains("nicht gefunden", stopped.Description, StringComparison.Ordinal);
    }

    [Fact]
    public void A_found_engine_nobody_added_is_listed_as_before()
    {
        using var data = new TestData();
        EngineService.DetectForTests = () => [Found("Docker Desktop", DesktopAddress), Found("Podman", PodmanAddress)];
        LocalEngineService.Add(LocalEngineService.Candidates()[0]);

        var local = EngineService.Targets().Where(target => target.Source == EngineSource.Local).ToList();

        Assert.Equal(["Docker Desktop", "Podman"], local.Select(target => target.Name));
        Assert.NotNull(local[0].LocalEngineId);
        Assert.Null(local[1].LocalEngineId);
    }

    [Fact]
    public void A_name_taken_gets_a_number_and_the_same_engine_is_not_added_twice()
    {
        using var data = new TestData();
        EngineService.DetectForTests = () => [Found("Docker Desktop", DesktopAddress)];
        LocalEngineService.Create(new LocalEngineInput("Docker Desktop", PodmanAddress));

        Assert.Equal("Docker Desktop 2", LocalEngineService.Add(Assert.Single(LocalEngineService.Candidates())).Name);

        var twice = Assert.Throws<BusinessException>(() => LocalEngineService.Create(new LocalEngineInput("Noch einmal", DesktopAddress)));
        Assert.Equal(nameof(LocalEngineInput.Address), twice.Field);
        Assert.Contains("Docker Desktop 2", twice.Message, StringComparison.Ordinal);
        var sameName = Assert.Throws<BusinessException>(() => LocalEngineService.Create(new LocalEngineInput("docker desktop", OperatingSystem.IsWindows() ? "other_pipe" : "/tmp/other.sock")));
        Assert.Equal(nameof(LocalEngineInput.Name), sameName.Field);
    }

    [Fact]
    public void Changing_the_address_takes_the_choice_along_and_removing_leaves_the_found_engine()
    {
        using var data = new TestData();
        var desktop = Found("Docker Desktop", DesktopAddress);
        EngineService.DetectForTests = () => [desktop, Found("Podman", PodmanAddress)];
        var engine = LocalEngineService.Create(new LocalEngineInput("Meine Engine", DesktopAddress));
        EngineService.Select(LocalEngineService.KeyOf(engine));

        var changed = LocalEngineService.Update(engine.Id, new LocalEngineInput("Meine Engine", PodmanAddress));

        Assert.Equal(LocalEngineService.KeyOf(changed), SettingsService.Get().SelectedEngine);
        Assert.Equal("Meine Engine", EngineService.Current?.Name);

        LocalEngineService.Remove(engine.Id);
        Assert.Empty(LocalEngineService.List());
        Assert.Equal(["Docker Desktop", "Podman"], EngineService.Targets().Where(target => target.Source == EngineSource.Local).Select(target => target.Name));
        Assert.Throws<BusinessException>(() => LocalEngineService.Remove(engine.Id));
    }

    [Fact]
    public void The_added_engines_stay_settings_of_this_device_through_other_changes()
    {
        using var data = new TestData();
        LocalEngineService.Create(new LocalEngineInput("Docker Desktop", DesktopAddress));

        SettingsService.Update(settings => settings with { LogTail = 500 });
        SettingsService.Update(_ => new AppSettings { LogTail = 1000 }); // a page that builds the whole settings anew

        Assert.Equal(["Docker Desktop"], LocalEngineService.List().Select(engine => engine.Name));
    }

    [Fact]
    public void A_locked_configuration_adds_nothing()
    {
        using var data = new TestData();
        var engine = LocalEngineService.Create(new LocalEngineInput("Docker Desktop", DesktopAddress));
        AccessPolicy.UsePolicyReaderForTests(name => name == "LockConfiguration");

        Assert.Throws<BusinessException>(() => LocalEngineService.Create(new LocalEngineInput("Podman", PodmanAddress)));
        Assert.Throws<BusinessException>(() => LocalEngineService.Update(engine.Id, new LocalEngineInput("Anders", DesktopAddress)));
        Assert.Throws<BusinessException>(() => LocalEngineService.Remove(engine.Id));
        Assert.Single(LocalEngineService.List());
    }

    [FactNotOnLinux("ThixDock has no engine of its own on Linux")]
    public void The_ThixDock_engine_is_not_added_a_second_time()
    {
        using var data = new TestData();
        if (OperatingSystem.IsWindows())
        {
            return; // there it is the pipe EngineBridge serves while dockerd runs – not running here
        }

        var exception = Assert.Throws<BusinessException>(() => LocalEngineService.Create(new LocalEngineInput("Colima", "unix://" + ThixEngineService.Endpoint.Address)));
        Assert.Contains("ThixDock-Engine", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Testen_asks_the_engine_at_the_address()
    {
        using var data = new TestData();
        var exception = await Assert.ThrowsAsync<BusinessException>(() => LocalEngineService.TestAsync(new LocalEngineInput("", OperatingSystem.IsWindows()
            ? "thixdock-test-no-such-pipe-" + Guid.NewGuid().ToString("N")
            : "/tmp/thixdock-test-no-such-socket-" + Guid.NewGuid().ToString("N") + ".sock")));
        Assert.NotEmpty(exception.Message);
    }

    // ---- What the review found ----------------------------------------------------------------------------------------

    [Fact]
    public void A_pipe_typed_in_another_case_is_the_same_engine()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var data = new TestData();
        var desktop = Found("Docker Desktop", DesktopAddress);
        EngineService.DetectForTests = () => [desktop];

        var engine = LocalEngineService.Create(new LocalEngineInput("Mein Docker", "dockerdesktoplinuxengine"));

        Assert.Equal(desktop.Key, LocalEngineService.KeyOf(engine));
        var listed = Assert.Single(EngineService.Targets(), target => target.Source == EngineSource.Local);
        Assert.Equal("Mein Docker", listed.Name);
        Assert.Equal(desktop.Description, listed.Description);
        Assert.True(Assert.Single(LocalEngineService.Candidates()).IsAdded);
        Assert.Throws<BusinessException>(() => LocalEngineService.Create(new LocalEngineInput("Noch einmal", "DOCKERDESKTOPLINUXENGINE")));
    }

    [Fact]
    public void Without_a_choice_a_running_engine_is_shown_not_an_added_one_that_does_not_run()
    {
        using var data = new TestData();
        EngineService.UseDemo(demoOnly: false);
        LocalEngineService.Create(new LocalEngineInput("Alte Engine", OperatingSystem.IsWindows() ? "old_engine" : "/tmp/thixdock-old-engine.sock"));
        EngineService.DetectForTests = () => [Found("Podman", PodmanAddress)];

        Assert.Equal("Podman", EngineService.Current?.Name);
    }

    [Fact]
    public async Task Testen_never_boots_the_ThixDock_engine_that_is_not_set_up()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // on macOS its socket starts nothing
        }

        using var data = new TestData();
        EngineService.UseDemo(demoOnly: false);
        var exception = await Assert.ThrowsAsync<BusinessException>(() => EngineService.TestAsync(EngineService.ThixEngineKey));
        Assert.Contains("noch nicht eingerichtet", exception.Message, StringComparison.Ordinal);
    }

    // ---- The page ---------------------------------------------------------------------------------------------------------

    [AvaloniaFact]
    public void The_button_opens_the_quick_add_and_one_click_adds_and_shows_the_engine()
    {
        using var data = new TestData();
        EngineService.DetectForTests = () => [Found("Docker Desktop", DesktopAddress), Found("Podman", PodmanAddress)];
        var window = Open();
        window.ShowEngines();
        var page = window.EnginesPage;
        Settle(window);
        Assert.True(page.AddLocalButton.IsEnabled);

        Click(page.AddLocalButton);
        Settle(window);
        Assert.Same(page.LocalForm, page.Content);
        var form = page.LocalForm;
        Assert.Null(form.EngineId);
        Assert.Equal(["Docker Desktop", "Podman"], form.Candidates.Select(candidate => candidate.Name));
        Assert.Equal(2, form.AddButtons.Count);
        Assert.False(form.RemoveButton.IsVisible);
        Save(window, "local-engine");

        Click(form.AddButtons[0]);
        Settle(window);

        Assert.NotSame(page.LocalForm, page.Content);
        Assert.Contains("ist in der Liste", page.Message.Text, StringComparison.Ordinal);
        var added = Assert.Single(LocalEngineService.List());
        Assert.Equal("Docker Desktop", added.Name);
        Assert.Equal(LocalEngineService.KeyOf(added), EngineService.Current?.Key);
        Assert.Contains(page.Targets, target => target.LocalEngineId == added.Id);

        // the added one offers itself no more; the other still does
        Click(page.AddLocalButton);
        Settle(window);
        Assert.True(form.Candidates[0].IsAdded);
        Assert.Single(form.AddButtons);
        window.Close();
    }

    [AvaloniaFact]
    public void An_own_address_with_its_error_at_the_field_then_saved_and_changed()
    {
        using var data = new TestData();
        var window = Open();
        window.ShowEngines();
        var page = window.EnginesPage;
        page.ShowAddLocalEngine();
        Settle(window);
        var form = page.LocalForm;
        Assert.Contains(Texts(form), text => text.Contains("keine Docker-Engine", StringComparison.Ordinal));

        form.NameBox.Text = "Rancher";
        form.AddressBox.Text = "tcp://server:2375";
        Click(form.SaveButton);
        Settle(window);
        Assert.Contains("Neue Verbindung", FieldError(form, nameof(LocalEngineInput.Address)) ?? "", StringComparison.Ordinal);
        Assert.Empty(LocalEngineService.List());

        form.AddressBox.Text = PodmanAddress;
        Click(form.SaveButton);
        Settle(window);
        var engine = Assert.Single(LocalEngineService.List());
        Assert.Equal("Rancher", engine.Name);

        // the list: choose it, "Bearbeiten" opens it with Entfernen
        page.Table.SelectedItem = page.Table.Items.OfType<EngineTarget>().First(target => target.LocalEngineId == engine.Id);
        Settle(window);
        Assert.True(page.EditButton.IsEnabled);
        Assert.True(page.DeleteButton.IsEnabled);
        Assert.Equal("Entfernen", ((IconLabel)page.DeleteButton.Content!).Text); // the engine stays, it only leaves the list
        Assert.True(page.TestButton.IsEnabled);
        Click(page.EditButton);
        Settle(window);
        Assert.Equal(engine.Id, form.EngineId);
        Assert.True(form.RemoveButton.IsVisible);
        Assert.Equal("Rancher", form.NameBox.Text);
        form.NameBox.Text = "Rancher Desktop";
        Click(form.SaveButton);
        Settle(window);
        Assert.Equal("Rancher Desktop", Assert.Single(LocalEngineService.List()).Name);
        window.Close();
    }

    [AvaloniaFact]
    public void A_locked_configuration_hides_nothing_but_adds_nothing()
    {
        using var data = new TestData();
        AccessPolicy.UsePolicyReaderForTests(name => name == "LockConfiguration");
        var window = Open();
        window.ShowEngines();
        var page = window.EnginesPage;
        Settle(window);

        Assert.False(page.AddLocalButton.IsEnabled);
        page.ShowAddLocalEngine();
        Settle(window);
        Assert.NotSame(page.LocalForm, page.Content);
        Assert.Contains("gesperrt", page.Message.Text, StringComparison.Ordinal);

        // an added engine opens no form that could only fail
        AccessPolicy.UsePolicyReaderForTests(_ => false);
        var engine = LocalEngineService.Create(new LocalEngineInput("Docker Desktop", DesktopAddress));
        AccessPolicy.UsePolicyReaderForTests(name => name == "LockConfiguration");
        page.ShowLocalEngine(engine.Id);
        Settle(window);
        Assert.NotSame(page.LocalForm, page.Content);
        window.Close();
    }

    // ---- Helpers ----------------------------------------------------------------------------------------------------------

    private static EngineTarget Found(string name, string address)
    {
        var endpoint = DockerEndpoint.Parse(address)!;
        return new EngineTarget("local:" + endpoint.Text, name, $"{name} auf diesem PC", EngineSource.Local, endpoint);
    }

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static List<string> Texts(Control root) =>
        root.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text ?? "").ToList();

    private static string? FieldError(Control root, string field) =>
        root.GetVisualDescendants().OfType<MatFormField>().FirstOrDefault(candidate => FormErrors.GetField(candidate) == field)?.Error;

    private static MainWindow Open(double width = 1360, double height = 860)
    {
        SettingsService.Remember(settings => settings with { WindowWidth = width, WindowHeight = height });
        var window = new MainWindow { Width = width, Height = height };
        window.ShowFromTray();
        window.Width = width;
        window.Height = height;
        Settle(window);
        return window;
    }

    private static void Settle(Window window)
    {
        for (var round = 0; round < 8; round++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Thread.Sleep(15);
        }

        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private static void Save(Window window, string name)
    {
        if (Environment.GetEnvironmentVariable("THIXDOCK_SCREENSHOTS") is not { Length: > 0 } folder)
        {
            return;
        }

        Directory.CreateDirectory(folder);
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        using var frame = window.CaptureRenderedFrame();
        frame?.Save(Path.Combine(folder, $"{name}.png"));
    }
}
