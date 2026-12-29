using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MatDesktop;
using ThixDock.Controls;
using ThixDock.Core.Business;
using ThixDock.Core.Infrastructure;
using ThixDock.Core.Infrastructure.Docker;
using ThixDock.Core.Models;
using ThixDock.Pages;

namespace ThixDock.Tests;

/// <summary>
/// ThixDock at a MatDock: the sign-in of this computer in the browser against a MatDock in memory (its device API), the environments, the
/// connections of the kind MatDock (the checks, the key only on the device, the last connection disconnects), the tunnel – the Docker API through
/// a WebSocket to a small engine of the test (keep-alive, message borders, half close, MatDock's reasons) – and the form.
/// </summary>
public sealed class MatDockTests
{
    private const string Address = "https://dock.example.test/matdock";
    private static readonly string? ShotFolder = Environment.GetEnvironmentVariable("THIXDOCK_SCREENSHOTS");

    // ---- Sign-in and environments --------------------------------------------------------------------------------------

    [Fact]
    public async Task The_sign_in_in_the_browser_keeps_the_key_on_this_device()
    {
        using var data = new TestData();
        var matDock = FakeMatDock.Use();
        matDock.PendingPolls = 2;

        Assert.False(MatDockService.IsSignedIn(Address));
        var start = await MatDockService.StartSignInAsync(Address + "/");
        Assert.Equal("ABCD-EFGH", start.UserCode);
        Assert.StartsWith(Address + "/Account/Apps/Link", start.VerificationUrl);
        Assert.Contains("\"client\":\"thixdock\"", matDock.Bodies[0]);
        Assert.Contains($"\"deviceName\":\"{AppInfo.MachineName}\"", matDock.Bodies[0]);

        var account = await MatDockService.WaitForSignInAsync(Address, start);
        Assert.Equal("anna", account);
        Assert.True(MatDockService.IsSignedIn(Address));
        Assert.True(MatDockService.IsSignedIn("HTTPS://Dock.Example.Test/matdock/")); // one MatDock, one key
        Assert.Equal(FakeMatDock.Key, MatDockService.KeyOf(Address));
        Assert.Equal(3, matDock.Requests.Count(request => request == "POST /matdock/api/v1/device/poll"));

        // the key is a secret of the device: never in the settings as it is
        var settings = await File.ReadAllTextAsync(AppPaths.SettingsFile);
        Assert.DoesNotContain(FakeMatDock.Key, settings);
    }

    [Fact]
    public async Task A_denied_or_expired_sign_in_says_so_at_the_sign_in()
    {
        using var data = new TestData();
        var matDock = FakeMatDock.Use();
        var start = await MatDockService.StartSignInAsync(Address);

        matDock.PollError = "access_denied";
        var denied = await Assert.ThrowsAsync<BusinessException>(() => MatDockService.WaitForSignInAsync(Address, start));
        Assert.Equal(MatDockService.SignInField, denied.Field);
        Assert.Contains("abgelehnt", denied.Message);

        matDock.PollError = "expired_token";
        var expired = await Assert.ThrowsAsync<BusinessException>(() => MatDockService.WaitForSignInAsync(Address, start));
        Assert.Contains("abgelaufen", expired.Message);
        Assert.False(MatDockService.IsSignedIn(Address));
    }

    [Fact]
    public async Task A_matdock_without_the_sign_in_of_thixdock_needs_an_update()
    {
        using var data = new TestData();
        var matDock = FakeMatDock.Use();
        matDock.StartStatus = HttpStatusCode.NotFound;
        var old = await Assert.ThrowsAsync<BusinessException>(() => MatDockService.StartSignInAsync(Address));
        Assert.Equal(nameof(ConnectionInput.Host), old.Field);
        Assert.Contains("Update", old.Message);

        var wrong = await Assert.ThrowsAsync<BusinessException>(() => MatDockService.StartSignInAsync("dock.example.test"));
        Assert.Equal(nameof(ConnectionInput.Host), wrong.Field);
    }

    [Fact]
    public void Addresses_of_matdock_are_cleaned_and_checked()
    {
        Assert.Equal("https://dock.example.test", MatDockService.Normalize(" HTTPS://Dock.Example.Test/ "));
        Assert.Equal("https://example.test/MatDock", MatDockService.Normalize("https://example.test/MatDock/?tab=1#x"));
        Assert.Equal("http://192.168.1.20:8080", MatDockService.Normalize("http://192.168.1.20:8080"));
        Assert.Null(MatDockService.Normalize("dock.example.test"));
        Assert.Null(MatDockService.Normalize("ftp://dock.example.test"));
        Assert.Null(MatDockService.Normalize("https://anna:secret@dock.example.test"));
        Assert.Null(MatDockService.Normalize(""));
        Assert.True(MatDockService.IsUnencrypted("http://192.168.1.20:8080"));
        Assert.False(MatDockService.IsUnencrypted("https://dock.example.test"));
        Assert.Equal(nameof(ConnectionInput.Host), Assert.Throws<BusinessException>(() => MatDockService.CheckAddress("nonsense")).Field);
    }

    [Fact]
    public async Task The_environments_come_sorted_with_the_key_and_a_key_matdock_forgot_is_dropped()
    {
        using var data = new TestData();
        var matDock = FakeMatDock.Use();
        await SignInAsync();

        var answer = await MatDockService.EnvironmentsAsync(Address);
        Assert.Equal("anna", answer.AccountName);
        Assert.Equal(["prod", "staging", "test"], answer.Environments.Select(environment => environment.Name));
        Assert.Equal($"Bearer {FakeMatDock.Key}", matDock.LastAuthorization);
        Assert.False(answer.Environments.Single(environment => environment.Name == "test").CanConnect);

        matDock.EnvironmentsStatus = HttpStatusCode.Forbidden;
        var notAdmin = await Assert.ThrowsAsync<BusinessException>(() => MatDockService.EnvironmentsAsync(Address));
        Assert.Contains("Administratoren", notAdmin.Message);
        Assert.True(MatDockService.IsSignedIn(Address));

        // disconnected in MatDock (Profile › Apps): the key is forgotten, the form offers the sign-in again
        matDock.EnvironmentsStatus = HttpStatusCode.Unauthorized;
        var forgotten = await Assert.ThrowsAsync<BusinessException>(() => MatDockService.EnvironmentsAsync(Address));
        Assert.Equal(MatDockService.SignInField, forgotten.Field);
        Assert.False(MatDockService.IsSignedIn(Address));
    }

    // ---- Connections ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_connection_to_matdock_needs_the_sign_in_and_an_environment()
    {
        using var data = new TestData();
        FakeMatDock.Use();
        var input = new ConnectionInput("Produktion", ConnectionKind.MatDock, Address + "/", Port: 2222, UserName: "deploy", EnvironmentId: 3,
            EnvironmentName: "prod");

        var notSignedIn = Assert.Throws<BusinessException>(() => ConnectionService.Create(input));
        Assert.Equal(MatDockService.SignInField, notSignedIn.Field);

        await SignInAsync();
        Assert.Equal(nameof(ConnectionInput.EnvironmentId), Assert.Throws<BusinessException>(() => ConnectionService.Create(input with { EnvironmentId = 0 })).Field);
        Assert.Equal(nameof(ConnectionInput.Host), Assert.Throws<BusinessException>(() => ConnectionService.Create(input with { Host = "dock.example.test" })).Field);

        var connection = ConnectionService.Create(input);
        Assert.Equal(Address, connection.Host);
        Assert.Equal(0, connection.Port);
        Assert.Equal("", connection.UserName);
        Assert.Equal(3, connection.EnvironmentId);
        Assert.Equal("prod", connection.EnvironmentName);

        var endpoint = ConnectionService.EndpointOf(connection);
        Assert.Equal(new DockerEndpoint(EndpointKind.MatDock, Address, EnvironmentId: 3), endpoint);
        Assert.Equal($"{Address}/environments/3", endpoint.Text);
        Assert.Equal("MatDock · prod auf dock.example.test", ConnectionService.DescriptionOf(connection));
        var target = Assert.Single(EngineService.Targets(), candidate => candidate.ConnectionId == connection.Id);
        Assert.Equal("MatDock · prod auf dock.example.test", target.Description);

        // what goes to the cloud: the address and the environment, never the key
        var record = DockStore.ReadData(EntityKind.Connection, connection.Id)!;
        Assert.Contains("\"environmentId\":3", record);
        Assert.DoesNotContain(FakeMatDock.Key, record);
        Assert.Null(ConnectionService.ProblemOf(connection));

        // another device without its own sign-in: the form says what this device still needs
        SecretService.Forget("matdock:" + Address);
        Assert.StartsWith("Auf diesem Gerät:", ConnectionService.ProblemOf(connection));
    }

    [Fact]
    public async Task The_last_connection_to_a_matdock_disconnects_this_computer()
    {
        using var data = new TestData();
        var matDock = FakeMatDock.Use();
        await SignInAsync();
        var prod = ConnectionService.Create(new ConnectionInput("Produktion", ConnectionKind.MatDock, Address, EnvironmentId: 3, EnvironmentName: "prod"));
        var staging = ConnectionService.Create(new ConnectionInput("Staging", ConnectionKind.MatDock, Address, EnvironmentId: 4, EnvironmentName: "staging"));

        ConnectionService.Delete(prod.Id);
        Assert.True(MatDockService.IsSignedIn(Address));
        Assert.DoesNotContain("DELETE /matdock/api/v1/device/key", matDock.Requests);

        ConnectionService.Delete(staging.Id);
        Assert.False(MatDockService.IsSignedIn(Address));
        await MatDockService.LastRevoke;
        Assert.Contains("DELETE /matdock/api/v1/device/key", matDock.Requests);
        Assert.Equal($"Bearer {FakeMatDock.Key}", matDock.LastAuthorization);
    }

    [Fact]
    public async Task Stacks_are_not_brought_up_on_an_environment_of_matdock()
    {
        using var data = new TestData();
        FakeMatDock.Use();
        await SignInAsync();
        var connection = ConnectionService.Create(new ConnectionInput("Produktion", ConnectionKind.MatDock, Address, EnvironmentId: 3, EnvironmentName: "prod"));
        Assert.True(StackService.CanDeployOn(EngineService.Current)); // the demo
        EngineService.Select("connection:" + connection.Id.ToString("N"));
        Assert.False(StackService.CanDeployOn(EngineService.Current));

        var stack = StackService.Create(new StackInput("blog", "services:\n  web:\n    image: nginx:alpine\n", "", ""));
        var refused = await Assert.ThrowsAsync<BusinessException>(() => StackService.DeployAsync(stack.Id));
        Assert.Contains("MatDock", refused.Message);
    }

    // ---- The tunnel ----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_docker_api_of_an_environment_goes_through_the_tunnel_of_matdock()
    {
        using var data = new TestData();
        FakeMatDock.Use();
        using var tunnel = FakeTunnel.Use();
        await SignInAsync();
        var connection = ConnectionService.Create(new ConnectionInput("Produktion", ConnectionKind.MatDock, Address, EnvironmentId: 3, EnvironmentName: "prod"));
        EngineService.Select("connection:" + connection.Id.ToString("N"));

        await EngineService.ConnectOnceAsync();
        var status = EngineService.Status;
        Assert.Equal(EngineState.Running, status.State);
        Assert.Equal("29.1.2", status.Info!.ServerVersion);
        Assert.Equal("prod-host", status.Info.Name);

        // info and version over one connection (keep-alive), with the key of this computer, to the environment's tunnel
        var (tunnelAddress, key) = Assert.Single(tunnel.Opened);
        Assert.Equal(new Uri("wss://dock.example.test/matdock/api/v1/device/environments/3/docker"), tunnelAddress);
        Assert.Equal(FakeMatDock.Key, key);
        Assert.Equal(2, tunnel.Requests.Count);

        // "Testen" of the list goes the same way
        var info = await EngineService.TestAsync("connection:" + connection.Id.ToString("N"));
        Assert.Equal("29.1.2", info.ServerVersion);
    }

    [Fact]
    public async Task Without_a_key_or_with_a_refusal_the_tunnel_says_why()
    {
        using var data = new TestData();
        using var withoutKey = new MatDockTransport(Address, 3, () => null);
        await Assert.ThrowsAsync<IOException>(() => withoutKey.ConnectAsync(CancellationToken.None));
        Assert.Contains("nicht angemeldet", withoutKey.LastError);

        Assert.Contains("neu anmelden", MatDockTransport.Refusal(HttpStatusCode.Unauthorized));
        Assert.Contains("Administratoren", MatDockTransport.Refusal(HttpStatusCode.Forbidden));
        Assert.Contains("kennt diese Umgebung nicht", MatDockTransport.Refusal(HttpStatusCode.NotFound));
        Assert.Contains("ausgeschaltet", MatDockTransport.Refusal(HttpStatusCode.Conflict));
        Assert.Contains("HTTP 502", MatDockTransport.Refusal(HttpStatusCode.BadGateway));

        Assert.Equal(new Uri("ws://192.168.1.20:8080/api/v1/device/environments/7/docker"), MatDockTransport.TunnelOf("http://192.168.1.20:8080/", 7));
        Assert.Equal(new Uri("wss://invalid/api/v1/device/environments/7/docker"), MatDockTransport.TunnelOf("not an address", 7));
    }

    [Fact]
    public async Task The_tunnel_opens_a_websocket_with_the_key_and_says_why_matdock_refused()
    {
        using var data = new TestData();
        MatDockTransport.ConnectForTests = null; // the real ClientWebSocket, against a server of the test on this computer
        using var server = new LoopbackMatDock();

        using (var transport = new MatDockTransport(server.Address, 3, () => FakeMatDock.Key))
        using (var client = new DockerClient(transport))
        {
            var info = await client.GetInfoAsync(CancellationToken.None);
            Assert.Equal("29.1.2", info.ServerVersion);
            Assert.Null(transport.LastError);
        }

        var head = Assert.Single(server.Heads);
        Assert.StartsWith("GET /api/v1/device/environments/3/docker HTTP/1.1", head);
        Assert.Contains($"Authorization: Bearer {FakeMatDock.Key}", head);
        Assert.Contains("User-Agent: ThixDock/", head);

        server.Refuse = HttpStatusCode.Forbidden;
        using var refused = new MatDockTransport(server.Address, 3, () => FakeMatDock.Key);
        await Assert.ThrowsAsync<IOException>(() => refused.ConnectAsync(CancellationToken.None));
        Assert.Contains("Administratoren", refused.LastError);
    }

    [Fact]
    public async Task The_tunnel_stream_waits_for_data_half_closes_and_keeps_matdocks_reason()
    {
        // a read of nothing waits for data and keeps it; the half close still lets the rest come
        var (client, server) = await WebSocketPairAsync();
        string? reason = null;
        using (var stream = new WebSocketTunnelStream(client, error => reason = error))
        {
            var waiting = stream.ReadAsync(Memory<byte>.Empty).AsTask();
            await server.SendAsync("hello"u8.ToArray(), WebSocketMessageType.Binary, true, CancellationToken.None);
            Assert.Equal(0, await waiting);
            Assert.Equal("hello", await ReadAllAsync(stream, 5));

            stream.CloseWrite();
            var buffer = new byte[64];
            var closing = await server.ReceiveAsync(buffer, CancellationToken.None);
            Assert.Equal(WebSocketMessageType.Close, closing.MessageType);
            await server.SendAsync("rest"u8.ToArray(), WebSocketMessageType.Binary, true, CancellationToken.None);
            await server.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
            Assert.Equal("rest", await ReadAllAsync(stream, 64));
            Assert.Equal(0, await stream.ReadAsync(buffer));
        }

        Assert.Null(reason);

        // MatDock ends a tunnel with a reason (the host does not answer): it becomes the transport's error
        (client, server) = await WebSocketPairAsync();
        using (var stream = new WebSocketTunnelStream(client, error => reason = error))
        {
            await server.CloseOutputAsync(WebSocketCloseStatus.InternalServerError, "On 'prod': ssh: connect to host prod port 22: Connection refused", CancellationToken.None);
            Assert.Equal(0, await stream.ReadAsync(new byte[16]));
        }

        Assert.Equal("MatDock: On 'prod': ssh: connect to host prod port 22: Connection refused", reason);
    }

    // ---- The form ------------------------------------------------------------------------------------------------------

    [AvaloniaFact]
    public void The_connection_form_of_matdock_signs_in_and_offers_the_environments()
    {
        using var data = new TestData();
        var matDock = FakeMatDock.Use();
        matDock.PendingPolls = 1;
        Task.Run(() => EngineService.ConnectOnceAsync()).GetAwaiter().GetResult();
        var window = Open();
        window.ShowEngines();
        var page = window.EnginesPage;
        Click(page.NewButton);
        Settle(window);
        var form = page.Form;

        form.KindBox.SelectedIndex = 3; // MatDock
        Settle(window);
        Assert.Equal("Adresse von MatDock", form.HostField.Label);
        Assert.False(form.PortField.IsVisible);
        Assert.False(form.UserNameField.IsVisible);
        Assert.False(form.KeyFileField.IsVisible);
        Assert.False(form.CertificateField.IsVisible);
        Assert.True(form.MatDock.IsVisible);

        // saving before the sign-in: the error shows at the sign-in, on its tab
        form.NameBox.Text = "Produktion";
        form.HostBox.Text = Address;
        Click(form.SaveButton);
        Settle(window);
        Assert.Equal(1, form.Tabs.SelectedIndex);
        Assert.NotNull(FieldError(form, MatDockService.SignInField));
        Assert.Equal("Noch nicht angemeldet.", form.MatDock.AccountText.Text);
        Assert.False(form.MatDock.HttpWarning.IsVisible);

        // the sign-in: the code shows, the browser opens MatDock's page, then the environments come
        Click(form.MatDock.SignInButton);
        WaitUntil(window, () => form.MatDock.EnvironmentBox.ItemCount == 3);
        Assert.Contains(data.Actions, action => action.Path.StartsWith(Address + "/Account/Apps/Link", StringComparison.Ordinal));
        Assert.Equal("ABCD-EFGH", form.MatDock.CodeText.Text);
        Assert.False(form.MatDock.CodeCard.IsVisible);
        Assert.Equal("Angemeldet als anna.", form.MatDock.AccountText.Text);
        Assert.Null(FieldError(form, MatDockService.SignInField)); // the error of before is gone
        var items = form.MatDock.EnvironmentBox.Items.OfType<ComboBoxItem>().ToList();
        Assert.Equal("prod (SSH · prod.example.test)", items[0].Content);
        Assert.False(items[2].IsEnabled); // switched off in MatDock
        Assert.Equal("test – in MatDock ausgeschaltet", items[2].Content);
        Assert.Equal("far – über einen anderen MatDock erreicht – verbinde ThixDock mit jenem MatDock",
            MatDockAccess.TextOf(new MatDockEnvironment(9, "far", "bridge", "other.example.test", true, false, "reached through another MatDock")));

        // an empty name takes the environment's
        form.NameBox.Text = "";
        form.MatDock.EnvironmentBox.SelectedIndex = 0;
        Settle(window);
        Assert.Equal("prod", form.NameBox.Text);
        Save(window, "connection-matdock");
        Click(form.SaveButton);
        Settle(window);
        var saved = Assert.Single(ConnectionService.List());
        Assert.Equal((ConnectionKind.MatDock, 3L, "prod"), (saved.Kind, saved.EnvironmentId, saved.EnvironmentName));

        // plain http: the warning shows
        Click(page.NewButton);
        Settle(window);
        page.Form.KindBox.SelectedIndex = 3;
        page.Form.HostBox.Text = "http://192.168.1.20:8080";
        Settle(window);
        Assert.True(page.Form.MatDock.HttpWarning.IsVisible);
        window.Close();
    }

    // ---- Helpers -------------------------------------------------------------------------------------------------------

    private static async Task SignInAsync()
    {
        var start = await MatDockService.StartSignInAsync(Address);
        await MatDockService.WaitForSignInAsync(Address, start);
    }

    private static async Task<string> ReadAllAsync(Stream stream, int length)
    {
        var buffer = new byte[length];
        var total = 0;
        while (total < length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total));
            if (read == 0)
            {
                break;
            }

            total += read;
        }

        return Encoding.UTF8.GetString(buffer, 0, total);
    }

    /// <summary>Two WebSockets that talk to each other over a loopback socket (no HTTP upgrade: the tunnel starts after it).</summary>
    private static async Task<(WebSocket Client, WebSocket Server)> WebSocketPairAsync()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var connecting = new TcpClient();
            var connect = connecting.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            var accepted = await listener.AcceptTcpClientAsync();
            await connect;
            return (WebSocket.CreateFromStream(connecting.GetStream(), new WebSocketCreationOptions { IsServer = false }),
                WebSocket.CreateFromStream(accepted.GetStream(), new WebSocketCreationOptions { IsServer = true }));
        }
        finally
        {
            listener.Stop();
        }
    }

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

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

    private static void WaitUntil(Window window, Func<bool> condition)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!condition() && watch.Elapsed < TimeSpan.FromSeconds(20))
        {
            Settle(window);
        }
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
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        if (ShotFolder is not null)
        {
            Directory.CreateDirectory(ShotFolder);
            frame.Save(Path.Combine(ShotFolder, $"{name}.png"));
        }
    }

    /// <summary>
    /// MatDock's device API in memory: the sign-in (a few polls wait, then the key – or a refusal), the environments of the key's account and the
    /// disconnect. It notes every request, its body and the last Authorization.
    /// </summary>
    private sealed class FakeMatDock : HttpMessageHandler
    {
        public const string Key = "mdk_ThixDockTestKey0123456789";

        private int _polls;

        public int PendingPolls { get; set; } = 1;

        public string? PollError { get; set; }

        public HttpStatusCode? StartStatus { get; set; }

        public HttpStatusCode EnvironmentsStatus { get; set; } = HttpStatusCode.OK;

        public List<string> Requests { get; } = [];

        public List<string> Bodies { get; } = [];

        public string? LastAuthorization { get; private set; }

        public static FakeMatDock Use()
        {
            var fake = new FakeMatDock();
            MatDockClient.HandlerForTests = () => new Shared(fake);
            return fake;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            lock (Requests)
            {
                Requests.Add($"{request.Method} {path}");
            }

            LastAuthorization = request.Headers.Authorization?.ToString();
            Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
            var signedIn = LastAuthorization == $"Bearer {Key}";
            return path switch
            {
                "/matdock/api/v1/device/start" when StartStatus is { } status => Json(status, new { error = "Not found." }),
                "/matdock/api/v1/device/start" => Json(HttpStatusCode.OK, new
                {
                    deviceCode = "device-secret",
                    userCode = "ABCD-EFGH",
                    verificationUrl = Address + "/Account/Apps/Link?code=ABCD-EFGH",
                    interval = 5,
                    expiresIn = 600,
                }),
                "/matdock/api/v1/device/poll" => Poll(),
                "/matdock/api/v1/device/environments" when !signedIn => Json(HttpStatusCode.Unauthorized, new { error = "Unknown key." }),
                "/matdock/api/v1/device/environments" when EnvironmentsStatus != HttpStatusCode.OK => Json(EnvironmentsStatus, new { error = "No." }),
                "/matdock/api/v1/device/environments" => Json(HttpStatusCode.OK, new
                {
                    accountName = "anna",
                    environments = new object[]
                    {
                        new { id = 4, name = "staging", connection = "ssh", host = "staging.example.test", enabled = true, canConnect = true, reason = (string?)null },
                        new { id = 3, name = "prod", connection = "ssh", host = "prod.example.test", enabled = true, canConnect = true, reason = (string?)null },
                        new { id = 5, name = "test", connection = "local", host = "", enabled = false, canConnect = false,
                            reason = "The environment 'test' is switched off in MatDock." },
                    },
                }),
                "/matdock/api/v1/device/key" when request.Method == HttpMethod.Delete && signedIn => new HttpResponseMessage(HttpStatusCode.NoContent),
                _ => Json(HttpStatusCode.NotFound, new { error = "Not found." }),
            };
        }

        private HttpResponseMessage Poll()
        {
            if (PollError is { } error)
            {
                return Json(HttpStatusCode.BadRequest, new { error });
            }

            return Interlocked.Increment(ref _polls) <= PendingPolls
                ? Json(HttpStatusCode.PreconditionRequired, new { error = "authorization_pending" })
                : Json(HttpStatusCode.OK, new { token = Key, accountName = "anna" });
        }

        private static HttpResponseMessage Json(HttpStatusCode status, object body) =>
            new(status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

        /// <summary>Every client gets its own handler (it disposes it); all of them answer as the one fake.</summary>
        private sealed class Shared(FakeMatDock fake) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                fake.SendAsync(request, cancellationToken);
        }
    }

    /// <summary>
    /// MatDock's tunnel in memory: every connection is a pair of WebSockets over a loopback socket; behind it a small engine answers /info and
    /// /version, each answer in three messages (the head, then the body in two halves – the borders of the messages mean nothing).
    /// </summary>
    private sealed class FakeTunnel : IDisposable
    {
        public List<(Uri Address, string Key)> Opened { get; } = [];

        public List<string> Requests { get; } = [];

        public static FakeTunnel Use()
        {
            var tunnel = new FakeTunnel();
            MatDockTransport.ConnectForTests = tunnel.ConnectAsync;
            return tunnel;
        }

        public void Dispose() => MatDockTransport.ConnectForTests = null;

        private async Task<WebSocket> ConnectAsync(Uri address, string key, CancellationToken cancellationToken)
        {
            lock (Opened)
            {
                Opened.Add((address, key));
            }

            var (client, server) = await WebSocketPairAsync();
            _ = Task.Run(() => ServeAsync(server), CancellationToken.None);
            return client;
        }

        /// <summary>The small engine behind a server WebSocket: answers every request, ends when the client closes.</summary>
        public async Task ServeAsync(WebSocket socket)
        {
            var pending = new List<byte>();
            var buffer = new byte[8192];
            try
            {
                while (true)
                {
                    var result = await socket.ReceiveAsync(buffer, CancellationToken.None);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
                        return;
                    }

                    pending.AddRange(buffer.AsSpan(0, result.Count).ToArray());
                    while (TakeRequest(pending) is { } path)
                    {
                        lock (Requests)
                        {
                            Requests.Add(path);
                        }

                        await AnswerAsync(socket, path);
                    }
                }
            }
            catch (Exception exception) when (exception is WebSocketException or IOException or ObjectDisposedException)
            {
                // the client went away
            }
        }

        /// <summary>The path of the next complete request (a GET without body), or null while it is not all there.</summary>
        private static string? TakeRequest(List<byte> pending)
        {
            var text = Encoding.ASCII.GetString(pending.ToArray());
            var end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (end < 0)
            {
                return null;
            }

            pending.RemoveRange(0, end + 4);
            return text[..text.IndexOf("\r\n", StringComparison.Ordinal)].Split(' ')[1];
        }

        private static async Task AnswerAsync(WebSocket socket, string path)
        {
            var body = Encoding.UTF8.GetBytes(path.EndsWith("/version", StringComparison.Ordinal)
                ? """{"Version":"29.1.2","ApiVersion":"1.52"}"""
                : """{"Name":"prod-host","ServerVersion":"29.1.2","OperatingSystem":"Debian GNU/Linux 13","NCPU":4,"Containers":7,"ContainersRunning":5}""");
            var head = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\n\r\n");
            await socket.SendAsync(head, WebSocketMessageType.Binary, true, CancellationToken.None);
            await socket.SendAsync(body.AsMemory(0, body.Length / 2), WebSocketMessageType.Binary, true, CancellationToken.None);
            await socket.SendAsync(body.AsMemory(body.Length / 2), WebSocketMessageType.Binary, true, CancellationToken.None);
        }
    }

    /// <summary>
    /// MatDock's tunnel as a real WebSocket server on this computer (127.0.0.1, a free port): it notes the head of each upgrade, refuses with
    /// <see cref="Refuse"/> when set, otherwise answers 101 and serves the small engine of <see cref="FakeTunnel"/>.
    /// </summary>
    private sealed class LoopbackMatDock : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly FakeTunnel _engine = new();

        public LoopbackMatDock()
        {
            _listener.Start();
            _ = Task.Run(AcceptAsync);
        }

        public string Address => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";

        public List<string> Heads { get; } = [];

        public HttpStatusCode? Refuse { get; set; }

        public void Dispose() => _listener.Stop();

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                {
                    var client = await _listener.AcceptTcpClientAsync();
                    _ = Task.Run(() => ServeAsync(client));
                }
            }
            catch (Exception exception) when (exception is SocketException or ObjectDisposedException)
            {
                // stopped
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            var stream = client.GetStream();
            var head = new StringBuilder();
            var one = new byte[1];
            while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal) && await stream.ReadAsync(one) == 1)
            {
                head.Append((char)one[0]);
            }

            lock (Heads)
            {
                Heads.Add(head.ToString());
            }

            if (Refuse is { } status)
            {
                var body = Encoding.UTF8.GetBytes("""{"error":"Only administrators."}""");
                await stream.WriteAsync(Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 {(int)status} {status}\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"));
                await stream.WriteAsync(body);
                client.Dispose();
                return;
            }

            var key = head.ToString().Split("\r\n").First(line => line.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase))[18..].Trim();
            var accept = Convert.ToBase64String(System.Security.Cryptography.SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                $"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"));
            using var socket = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions { IsServer = true });
            await _engine.ServeAsync(socket);
            client.Dispose();
        }
    }
}
