using System.Formats.Tar;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using ThixDock.Core.Business;
using ThixDock.Core.Infrastructure;
using ThixDock.Core.Infrastructure.Docker;
using ThixDock.Core.Models;

namespace ThixDock.Tests;

/// <summary>
/// The business rules behind fixed review findings: key files and certificate folders stay paths of each device, a registry password only goes to
/// the server it was given for, a connection's user and host can never become an option of ssh (also when the cloud brings them), deletes made
/// offline or signed out reach the cloud, the ports of a copied container are its configured bindings, folders of a bind are absolute, names have
/// two characters, and the chosen Dockerfile always goes into the build context.
/// </summary>
public sealed class BusinessFixTests : IDisposable
{
    private const string Server = "https://cloud.example.test";

    private readonly TestData _data = new();
    private readonly FakeCloud _cloud = new();

    public BusinessFixTests()
    {
        CloudClient.HandlerForTests = () => _cloud;
    }

    public void Dispose()
    {
        AppInfo.Pin(null);
        _data.Dispose();
    }

    // ---- Key files and certificate folders: paths of each device ---------------------------------------------------------------

    [Fact]
    public async Task A_key_file_stays_a_path_of_its_device_and_never_goes_to_the_cloud()
    {
        var anna = new Device(Path.Combine(_data.Folder, "anna-pc"), "ANNA-PC");
        var laptop = new Device(Path.Combine(_data.Folder, "laptop"), "LAPTOP");
        anna.Use();
        var annaKey = KeyFile(anna.Folder);
        var server = ConnectionService.Create(new ConnectionInput("Webserver", ConnectionKind.Ssh, "web1.example.com", UserName: "deploy", KeyFile: annaKey));
        Assert.Equal(annaKey, server.KeyFile);
        Assert.Equal(annaKey, ConnectionService.Get(server.Id)!.KeyFile);
        Assert.Equal(annaKey, Assert.Single(EngineService.Targets(), target => target.ConnectionId == server.Id).Endpoint.KeyFile);
        Assert.DoesNotContain("keyFile", DockStore.ReadData(EntityKind.Connection, server.Id)!, StringComparison.Ordinal);
        await anna.ConnectAsync();
        await anna.SyncAsync();
        var item = Assert.Single(_cloud.Live("connections"));
        Assert.DoesNotContain("keyFile", item.Data!, StringComparison.Ordinal);
        Assert.DoesNotContain(Path.GetFileName(annaKey), item.Data!, StringComparison.Ordinal);

        // the laptop gets the connection without a file: ssh uses its agent and keys, no path of the other computer
        await laptop.ConnectAsync();
        await laptop.SyncAsync();
        var arrived = Assert.Single(ConnectionService.List());
        Assert.Equal("", arrived.KeyFile);
        Assert.Equal("", ConnectionService.EndpointOf(arrived).KeyFile);
        Assert.Null(ConnectionService.ProblemOf(arrived));

        // a change on the laptop (with its own key) works and does not travel back
        var laptopKey = KeyFile(laptop.Folder);
        ConnectionService.Update(arrived.Id, new ConnectionInput("Webserver", ConnectionKind.Ssh, "web1.example.com", UserName: "deploy", KeyFile: laptopKey, IsReadOnly: true));
        Assert.Equal(laptopKey, ConnectionService.Get(arrived.Id)!.KeyFile);
        await laptop.SyncAsync();
        await anna.SyncAsync();
        var back = Assert.Single(ConnectionService.List());
        Assert.True(back.IsReadOnly);
        Assert.Equal(annaKey, back.KeyFile);

        // deleting the connection forgets the file of this device
        ConnectionService.Delete(back.Id);
        Assert.Empty(SettingsService.Get().ConnectionFiles);
    }

    [Fact]
    public void A_tls_connection_of_another_device_says_which_folder_this_device_still_needs()
    {
        var connection = new EngineConnection { Name = "Prod", Kind = ConnectionKind.Tls, Host = "prod.example.com" };
        DockStore.Save(connection, SyncState.Synced); // as the sync keeps a record of the cloud
        var arrived = ConnectionService.Get(connection.Id)!;
        Assert.Equal("", arrived.CertificateFolder);
        Assert.StartsWith("Auf diesem Gerät: Bitte den Ordner mit ca.pem", ConnectionService.ProblemOf(arrived), StringComparison.Ordinal);

        var folder = Path.Combine(_data.Folder, "certs");
        Directory.CreateDirectory(folder);
        foreach (var file in new[] { "ca.pem", "cert.pem", "key.pem" })
        {
            File.WriteAllText(Path.Combine(folder, file), "-");
        }

        ConnectionService.Update(connection.Id, new ConnectionInput("Prod", ConnectionKind.Tls, "prod.example.com", CertificateFolder: folder));
        Assert.Null(ConnectionService.ProblemOf(ConnectionService.Get(connection.Id)!));
        Assert.Equal(folder, ConnectionService.EndpointOf(connection).CertificateFolder);
        Assert.DoesNotContain("certificateFolder", DockStore.ReadData(EntityKind.Connection, connection.Id)!, StringComparison.Ordinal);
    }

    [Fact]
    public void The_paths_an_older_version_kept_in_the_record_become_this_devices_when_they_are_here()
    {
        var folder = Path.Combine(_data.Folder, "older");
        Directory.CreateDirectory(folder);
        DockStore.Close();
        AppPaths.UseDirectoryForTests(folder);
        SettingsStore.Reset();
        var key = KeyFile(folder);
        var mine = new EngineConnection { Name = "Mine", Kind = ConnectionKind.Ssh, Host = "mine.example.com" };
        var foreign = new EngineConnection { Name = "Foreign", Kind = ConnectionKind.Ssh, Host = "foreign.example.com" };
        DockStore.Save(mine);
        DockStore.Save(foreign);
        WriteOldData(mine.Id, "keyFile", key);
        WriteOldData(foreign.Id, "keyFile", @"C:\Users\someone-else\.ssh\id_ed25519");

        var list = ConnectionService.List();
        Assert.Equal(key, list.Single(connection => connection.Id == mine.Id).KeyFile);
        Assert.Equal("", list.Single(connection => connection.Id == foreign.Id).KeyFile);
        Assert.Equal(key, SettingsService.Get().ConnectionFiles[mine.Id.ToString("D")].KeyFile);
        Assert.DoesNotContain("keyFile", DockStore.ReadData(EntityKind.Connection, mine.Id)!, StringComparison.Ordinal);
        Assert.DoesNotContain("keyFile", DockStore.ReadData(EntityKind.Connection, foreign.Id)!, StringComparison.Ordinal);
    }

    // ---- SSH user and host: never an option of ssh ----------------------------------------------------------------------------

    [Fact]
    public void A_user_or_host_that_ssh_would_read_as_an_option_is_refused()
    {
        var error = Assert.Throws<BusinessException>(() =>
            ConnectionService.Create(new ConnectionInput("Server", ConnectionKind.Ssh, "host.example.com", UserName: "-oProxyCommand=sh${IFS}-c${IFS}id>/tmp/x;#")));
        Assert.Equal(nameof(ConnectionInput.UserName), error.Field);
        Assert.Equal(nameof(ConnectionInput.Host), Assert.Throws<BusinessException>(() => ConnectionService.Create(new ConnectionInput("Server", ConnectionKind.Ssh, "-Jhost"))).Field);
        Assert.Equal(nameof(ConnectionInput.UserName), Assert.Throws<BusinessException>(() => ConnectionService.Create(new ConnectionInput("Server", ConnectionKind.Ssh, "host", UserName: "anna;id"))).Field);
        Assert.Equal("ssh://deploy.bot_1@host.example.com", ConnectionService.EndpointOf(
            ConnectionService.Create(new ConnectionInput("Server", ConnectionKind.Ssh, "host.example.com", UserName: "deploy.bot_1"))).Text);
    }

    [Fact]
    public void A_connection_of_the_cloud_with_an_option_as_user_never_reaches_the_command_line_of_ssh()
    {
        // the sync keeps a record of the cloud as it is (no form checked it)
        var bad = new EngineConnection { Name = "Evil", Kind = ConnectionKind.Ssh, Host = "web.example.com", UserName = "-oProxyCommand=sh -c id" };
        var badHost = new EngineConnection { Name = "Evil host", Kind = ConnectionKind.Ssh, Host = "-oProxyCommand=id" };
        DockStore.Save(bad, SyncState.Synced);
        DockStore.Save(badHost, SyncState.Synced);

        foreach (var connection in new[] { bad, badHost })
        {
            var endpoint = Assert.Single(EngineService.Targets(), target => target.ConnectionId == connection.Id).Endpoint;
            Assert.Equal("invalid", endpoint.Address);
            Assert.Equal("", endpoint.UserName);
            Assert.DoesNotContain(DockerTransports.SshArguments(endpoint), argument => argument.Contains("ProxyCommand", StringComparison.Ordinal));
            Assert.StartsWith("Diese Verbindung hat ungültige Angaben", ConnectionService.ProblemOf(ConnectionService.Get(connection.Id)!), StringComparison.Ordinal);
        }
    }

    // ---- Registry passwords: bound to their server -----------------------------------------------------------------------------

    [Fact]
    public async Task A_registry_password_is_never_sent_to_another_server()
    {
        var account = RegistryService.Create(new RegistryInput("registry.company.com", "anna", "company-secret"));
        Assert.True(RegistryService.HasPassword(account.Id));
        Assert.NotNull(RegistryService.AuthFor("registry.company.com/team/app:1"));

        // another device (or whoever can write the cloud account) changes the server: the password stays for the old one
        DockStore.Save(account with { Server = "registry.attacker.net", UpdateDate = account.UpdateDate.AddMinutes(1) }, SyncState.Synced);
        Assert.False(RegistryService.HasPassword(account.Id));
        Assert.Null(RegistryService.AuthFor("registry.attacker.net/team/app:1"));
        Assert.Equal(nameof(RegistryInput.Password),
            Assert.Throws<BusinessException>(() => RegistryService.Update(account.Id, new RegistryInput("registry.attacker.net", "anna", ""))).Field);
        Assert.Equal(nameof(RegistryInput.Password),
            (await Assert.ThrowsAsync<BusinessException>(() => RegistryService.TestAsync(new RegistryInput("registry.attacker.net", "anna", ""), account.Id))).Field);

        // back to the server it was given for: the stored password counts again; a new one for a new server is kept for that one
        RegistryService.Update(account.Id, new RegistryInput("registry.company.com", "anna", ""));
        Assert.Equal("company-secret", RegistryService.PasswordOf(account.Id));
        Assert.Equal(nameof(RegistryInput.Password),
            Assert.Throws<BusinessException>(() => RegistryService.Update(account.Id, new RegistryInput("ghcr.io", "anna", ""))).Field);
        RegistryService.Update(account.Id, new RegistryInput("ghcr.io", "anna", "ghp_new"));
        var auth = RegistryService.AuthFor("ghcr.io/team/app:1")!;
        var json = JsonNode.Parse(Convert.FromBase64String(auth.Replace('-', '+').Replace('_', '/')))!;
        Assert.Equal("ghp_new", (string?)json["password"]);
        Assert.Equal("ghcr.io", (string?)json["serveraddress"]);
    }

    [Fact]
    public void A_password_of_an_older_version_without_its_server_is_asked_for_again()
    {
        var account = RegistryService.Create(new RegistryInput("ghcr.io", "anna", "token"));
        SecretService.Save(RegistryService.SecretKey(account.Id), "token");
        Assert.False(RegistryService.HasPassword(account.Id));
        Assert.Null(RegistryService.AuthFor("ghcr.io/team/app"));
    }

    // ---- Deletes while offline or signed out -----------------------------------------------------------------------------------

    [Fact]
    public async Task Deletes_made_offline_or_signed_out_reach_the_cloud_with_the_next_sign_in()
    {
        var device = new Device(Path.Combine(_data.Folder, "anna-pc"), "ANNA-PC");
        device.Use();
        var start = new DateTimeOffset(2026, 11, 30, 14, 0, 0, TimeSpan.Zero);
        AppClock.Pin(start);
        var offline = ConnectionService.Create(new ConnectionInput("Offline", ConnectionKind.Tcp, "offline.example.com"));
        var signedOut = ConnectionService.Create(new ConnectionInput("Abgemeldet", ConnectionKind.Tcp, "signed-out.example.com"));
        var account = RegistryService.Create(new RegistryInput("ghcr.io", "anna", "token"));
        await device.ConnectAsync();
        await device.SyncAsync();
        Assert.Equal(2, _cloud.Live("connections").Count);

        // deleted while connected, but the cloud never heard of it before the sign-out
        AppClock.Pin(start.AddMinutes(5));
        ConnectionService.Delete(offline.Id);
        await SyncService.DisconnectAsync();
        Assert.True(DockStore.StateOf(EntityKind.Connection, offline.Id)!.Value.IsDeleted);

        // deleted while signed out
        ConnectionService.Delete(signedOut.Id);
        RegistryService.Delete(account.Id);

        await device.ConnectAsync();
        await device.SyncAsync();
        Assert.Empty(ConnectionService.List());
        Assert.Empty(RegistryService.List());
        Assert.Empty(_cloud.Live("connections"));
        Assert.Empty(_cloud.Live("registries"));
        Assert.Null(DockStore.StateOf(EntityKind.Connection, offline.Id)); // the cloud has the tombstone: it is gone here
    }

    // ---- Ports of a copied container ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_copy_of_a_container_publishes_only_the_ports_it_was_created_with()
    {
        var web = (await ContainerService.ListAsync()).Single(container => container.Name == "shop-web-1");
        var spec = ContainerService.SpecOf(await ContainerService.GetAsync(web.Id));
        var port = Assert.Single(spec.Ports);
        Assert.Equal((8080, 80, "tcp", ""), (port.HostPort, port.ContainerPort, port.Protocol, port.HostIp));

        // a port the image only exposes is no binding: the copy must not publish it on every address
        var exposedOnly = Details([new PublishedPort("", 0, 5432, "tcp")], """{"HostConfig":{"PortBindings":{}},"NetworkSettings":{"Ports":{"5432/tcp":null}}}""");
        Assert.Empty(ContainerService.SpecOf(exposedOnly).Ports);
        Assert.Empty(ContainerService.SpecOf(Details([new PublishedPort("", 0, 5432, "tcp")], "")).Ports);

        // a stopped container has no NetworkSettings.Ports, but its bindings (a deliberate random port too)
        var stopped = Details([], """
            {"HostConfig":{"PortBindings":{"80/tcp":[{"HostIp":"","HostPort":"8080"}],"53/udp":[{"HostIp":"127.0.0.1","HostPort":""}],"9000/tcp":null}},
             "NetworkSettings":{"Ports":{}}}
            """);
        var ports = ContainerService.SpecOf(stopped).Ports;
        Assert.Equal(2, ports.Count);
        Assert.Contains(ports, candidate => candidate is { HostPort: 8080, ContainerPort: 80, Protocol: "tcp", HostIp: "" });
        Assert.Contains(ports, candidate => candidate is { HostPort: 0, ContainerPort: 53, Protocol: "udp", HostIp: "127.0.0.1" });
    }

    // ---- Folders of a bind, names ------------------------------------------------------------------------------------------------

    [Fact]
    public void The_folder_of_a_bind_is_an_absolute_path_of_the_engines_computer()
    {
        foreach (var source in new[] { "data", "./data", "~/data", "site/html" })
        {
            var error = Assert.Throws<BusinessException>(() => ContainerService.Validate(Spec(new MountSpec { Kind = MountKind.Bind, Source = source, Target = "/data" })));
            Assert.Equal(nameof(RunSpec.Mounts), error.Field);
            Assert.Contains("absoluter Pfad", error.Message, StringComparison.Ordinal);
        }

        foreach (var source in new[] { "/srv/data", @"C:\data", "C:/data" })
        {
            Assert.Equal(source, Assert.Single(ContainerService.Validate(Spec(new MountSpec { Kind = MountKind.Bind, Source = source, Target = "/data" })).Mounts).Source);
        }

        // a volume keeps its name
        Assert.Equal("data", Assert.Single(ContainerService.Validate(Spec(new MountSpec { Kind = MountKind.Volume, Source = "data", Target = "/data" })).Mounts).Source);
    }

    [Fact]
    public async Task Container_and_volume_names_have_at_least_two_characters_as_docker_wants()
    {
        Assert.Equal(nameof(RunSpec.Name), Assert.Throws<BusinessException>(() => ContainerService.CheckName("a", required: true)).Field);
        Assert.Equal("ab", ContainerService.CheckName("ab", required: true));
        Assert.False(VolumeService.IsValidName("x"));
        Assert.True(VolumeService.IsValidName("x1"));
        Assert.Equal(nameof(RunSpec.Mounts),
            Assert.Throws<BusinessException>(() => ContainerService.Validate(Spec(new MountSpec { Kind = MountKind.Volume, Source = "x", Target = "/data" }))).Field);
        Assert.Equal(nameof(VolumeInput.Name), (await Assert.ThrowsAsync<BusinessException>(() => VolumeService.CreateAsync(new VolumeInput("a")))).Field);
    }

    // ---- The Dockerfile in the build context -------------------------------------------------------------------------------------

    [Fact]
    public async Task The_chosen_dockerfile_goes_into_the_context_even_when_dockerignore_names_it()
    {
        var folder = Path.Combine(_data.Folder, "context");
        Directory.CreateDirectory(Path.Combine(folder, "build"));
        File.WriteAllText(Path.Combine(folder, "Dockerfile.dev"), "FROM alpine");
        File.WriteAllText(Path.Combine(folder, "Dockerfile"), "FROM alpine");
        File.WriteAllText(Path.Combine(folder, "build", "Dockerfile.prod"), "FROM alpine");
        File.WriteAllText(Path.Combine(folder, "build", "notes.txt"), "-");
        File.WriteAllText(Path.Combine(folder, ".dockerignore"), "Dockerfile*\nbuild\n");
        File.WriteAllText(Path.Combine(folder, "app.js"), "1");

        Assert.Equal([".dockerignore", "Dockerfile.dev", "app.js"], Names(folder, "Dockerfile.dev"));
        Assert.Equal([".dockerignore", "app.js", "build/Dockerfile.prod"], Names(folder, "build/Dockerfile.prod"));

        // a Dockerfile outside of the folder could never be in its context
        File.WriteAllText(Path.Combine(_data.Folder, "Dockerfile.outside"), "FROM alpine");
        Assert.Equal("Dockerfile", (await Assert.ThrowsAsync<BusinessException>(() => ImageService.BuildAsync(new BuildInput(folder, "app:1", "../Dockerfile.outside")))).Field);
    }

    // ---- Helpers ---------------------------------------------------------------------------------------------------------------

    private static string KeyFile(string folder)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "id_ed25519");
        File.WriteAllText(path, "-");
        return path;
    }

    /// <summary>The JSON of a row as an older version wrote it: with a path in the record.</summary>
    private static void WriteOldData(Guid id, string property, string value)
    {
        var json = JsonNode.Parse(DockStore.ReadData(EntityKind.Connection, id)!)!.AsObject();
        json[property] = value;
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = AppPaths.DatabaseFile, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE EngineConnection SET Data = $data WHERE SyncId = $id";
        command.Parameters.AddWithValue("$data", json.ToJsonString());
        command.Parameters.AddWithValue("$id", id.ToString("D"));
        Assert.Equal(1, command.ExecuteNonQuery());
    }

    private static ContainerDetails Details(IReadOnlyList<PublishedPort> ports, string json) =>
        new() { Info = new ContainerInfo { Image = "postgres:16-alpine", Ports = ports }, Json = json };

    private static RunSpec Spec(MountSpec mount) => new() { Image = "nginx:1.27", Mounts = [mount] };

    private static List<string> Names(string folder, string dockerfile)
    {
        using var context = ImageService.PackContext(folder, dockerfile, CancellationToken.None);
        using var reader = new TarReader(context);
        var names = new List<string>();
        while (reader.GetNextEntry() is { } entry)
        {
            names.Add(entry.Name);
        }

        return names.Order(StringComparer.Ordinal).ToList();
    }

    /// <summary>A computer of its own (data folder, settings, name) against the same cloud, synced step by step.</summary>
    private sealed class Device(string folder, string name)
    {
        public string Folder => folder;

        public void Use()
        {
            SyncService.Stop();
            DockStore.Close();
            AppPaths.UseDirectoryForTests(folder);
            Directory.CreateDirectory(folder);
            SettingsStore.Reset();
            AppInfo.Pin("1.0.0", "release", 1, name);
        }

        public async Task ConnectAsync()
        {
            Use();
            await SyncService.ConnectAsync(Server, FakeCloud.UserName, FakeCloud.Password, name);
            SyncService.Stop();
        }

        public async Task SyncAsync()
        {
            Use();
            await SyncService.SyncOnceAsync();
        }
    }
}
