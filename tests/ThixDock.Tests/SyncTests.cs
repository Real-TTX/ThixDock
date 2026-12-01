using System.Text.Json;
using ThixDock.Core.Business;
using ThixDock.Core.Infrastructure;
using ThixDock.Core.Models;

namespace ThixDock.Tests;

/// <summary>
/// The sync with MatCloud's general sync against <see cref="FakeCloud"/>: two computers (two data folders and computer names) that keep their
/// connections, registry accounts (never their passwords), templates and stacks the same – new, changed, deleted – and the sign-in with a password
/// and in the browser.
/// </summary>
public sealed class SyncTests : IDisposable
{
    private const string Server = "https://cloud.example.test";

    private readonly TestData _data = new();
    private readonly FakeCloud _cloud = new();
    private readonly Device _anna;
    private readonly Device _laptop;

    public SyncTests()
    {
        CloudClient.HandlerForTests = () => _cloud;
        _anna = new Device(Path.Combine(_data.Folder, "anna-pc"), "ANNA-PC");
        _laptop = new Device(Path.Combine(_data.Folder, "laptop"), "LAPTOP");
    }

    public void Dispose()
    {
        AppInfo.Pin(null);
        _data.Dispose();
    }

    [Fact]
    public async Task Two_computers_share_connections_registries_templates_and_stacks_but_never_a_password()
    {
        _anna.Use();
        var server = ConnectionService.Create(new ConnectionInput("Webserver", ConnectionKind.Ssh, "web1.example.com", UserName: "deploy"));
        var registry = RegistryService.Create(new RegistryInput("ghcr.io", "anna", "ghp_secret"));
        var template = TemplateService.Create("Postgres", "", new RunSpec { Image = "postgres:16-alpine", Ports = [new PortMapping { HostPort = 5432, ContainerPort = 5432 }] });
        var stack = StackService.Create(new StackInput("blog", SampleData.BlogCompose, "DB_PASSWORD=x"));
        await _anna.ConnectAsync();
        await _anna.SyncAsync();

        await _laptop.ConnectAsync();
        await _laptop.SyncAsync();
        Assert.Equal("web1.example.com", Assert.Single(ConnectionService.List()).Host);
        Assert.Equal("anna", Assert.Single(RegistryService.List()).UserName);
        Assert.Equal(5432, Assert.Single(TemplateService.List()).Spec.Ports[0].ContainerPort);
        Assert.Equal("DB_PASSWORD=x\n", Assert.Single(StackService.List()).Environment);

        // the password stayed on the first computer: the laptop knows the account, not its secret
        Assert.False(RegistryService.HasPassword(registry.Id));
        Assert.Null(RegistryService.AuthFor("ghcr.io/team/app:1"));
        Assert.DoesNotContain(_cloud.Items.Values, item => item.Data?.Contains("ghp_secret", StringComparison.Ordinal) == true);

        // changed and deleted on the laptop, seen on the first computer
        ConnectionService.Update(server.Id, new ConnectionInput("Webserver (neu)", ConnectionKind.Ssh, "web2.example.com", UserName: "deploy"));
        TemplateService.Delete(template.Id);
        await _laptop.SyncAsync();
        await _anna.SyncAsync();
        Assert.Equal("web2.example.com", Assert.Single(ConnectionService.List()).Host);
        Assert.Empty(TemplateService.List());
        Assert.True(RegistryService.HasPassword(registry.Id));
        Assert.Equal(stack.Id, Assert.Single(StackService.List()).Id);
    }

    [Fact]
    public async Task The_items_in_the_cloud_are_the_records_as_json_in_their_collections()
    {
        _anna.Use();
        var connection = ConnectionService.Create(new ConnectionInput("NAS", ConnectionKind.Tcp, "192.168.1.20", IsReadOnly: true));
        await _anna.ConnectAsync();
        await _anna.SyncAsync();
        var item = Assert.Single(_cloud.Items.Values, candidate => candidate.Collection == "connections");
        Assert.Equal(connection.Id.ToString("D"), item.Key);
        using var json = JsonDocument.Parse(item.Data!);
        Assert.Equal("Tcp", json.RootElement.GetProperty("kind").GetString());
        Assert.True(json.RootElement.GetProperty("isReadOnly").GetBoolean());
        Assert.False(json.RootElement.TryGetProperty("syncState", out _));
    }

    [Fact]
    public async Task Signing_in_in_the_browser_waits_for_the_code_to_be_confirmed()
    {
        _anna.Use();
        var codes = new List<string>();
        var opened = new List<string>();
        var task = SyncService.ConnectInBrowserAsync(Server, "ANNA-PC", start => codes.Add(start.Code), opened.Add);
        while (codes.Count == 0)
        {
            await Task.Delay(10);
        }

        _cloud.Approve(codes[0]);
        Assert.True(await task);
        Assert.True(SettingsService.Get().Cloud.IsConnected);
        Assert.Single(opened);
        await SyncService.DisconnectAsync();
        Assert.False(SettingsService.Get().Cloud.IsConnected);
    }

    [Fact]
    public async Task A_wrong_password_shows_at_its_field()
    {
        _anna.Use();
        var error = await Assert.ThrowsAsync<BusinessException>(() => SyncService.ConnectAsync(Server, FakeCloud.UserName, "falsch", "ANNA-PC"));
        Assert.Equal("Password", error.Field);
        AccessPolicy.UsePolicyReaderForTests(name => name == "DisableCloud");
        await Assert.ThrowsAsync<BusinessException>(() => SyncService.ConnectAsync(Server, FakeCloud.UserName, FakeCloud.Password, "ANNA-PC"));
    }

    /// <summary>One computer: its own data folder and name. <see cref="Use"/> switches the process over to it.</summary>
    private sealed class Device(string folder, string name)
    {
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
            SyncService.Stop(); // the tests sync step by step
        }

        public async Task SyncAsync()
        {
            Use();
            await SyncService.SyncOnceAsync();
        }
    }
}
