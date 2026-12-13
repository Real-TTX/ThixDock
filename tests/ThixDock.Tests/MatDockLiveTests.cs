using System.Diagnostics;
using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ThixDock.Core.Business;
using ThixDock.Core.Infrastructure;
using ThixDock.Core.Infrastructure.Docker;
using ThixDock.Core.Models;

namespace ThixDock.Tests;

/// <summary>
/// ThixDock against a real MatDock (opt-in, never in CI): THIXDOCK_E2E_MATDOCK=http://host:port of a throw-away MatDock whose environment is a
/// throw-away engine (dind), signed in with its test account (THIXDOCK_E2E_MATDOCK_USER / _PASSWORD, default admin@example.com / Start12345 of
/// the Development image). The sign-in of this computer (start, allow in MatDock's page as the browser would, poll), the environments, a connection
/// of the kind MatDock, the Docker API through the tunnel (pull, run, the folder list in a container), and – Windows only – the docker program
/// downloaded as "docker programs set up" does, talking through EngineBridge to the same tunnel: "docker run -v C:\…:/data" reaches the engine as
/// /mnt/c/…. Creates containers only on that engine and removes them again.
/// </summary>
public sealed partial class MatDockLiveTests
{
    private static readonly string? Address = Environment.GetEnvironmentVariable("THIXDOCK_E2E_MATDOCK");
    private static readonly string User = Environment.GetEnvironmentVariable("THIXDOCK_E2E_MATDOCK_USER") ?? "admin@example.com";
    private static readonly string Password = Environment.GetEnvironmentVariable("THIXDOCK_E2E_MATDOCK_PASSWORD") ?? "Start12345";
    private const string Image = "alpine:3.20";

    [Fact]
    public async Task Thixdock_works_through_a_real_matdock()
    {
        if (string.IsNullOrEmpty(Address))
        {
            return; // opt-in
        }

        using var data = new TestData();
        // this test talks to the real MatDock, the real download sites and the real docker program
        MatDockClient.HandlerForTests = null;
        MatDockTransport.ConnectForTests = null;
        MatDockService.SignInPollInterval = null;
        DockerToolsService.HttpHandlerForTests = null;
        ProcessRunner.ForTests = null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var token = timeout.Token;

        // ---- the sign-in of this computer: the code, allowed in MatDock's page, the key kept here
        var start = await MatDockService.StartSignInAsync(Address, token);
        Assert.Matches("^[A-Z0-9]{4}-[A-Z0-9]{4}$", start.UserCode);
        Assert.StartsWith(Address.TrimEnd('/') + "/Account/Apps/Link", start.VerificationUrl);
        var waiting = MatDockService.WaitForSignInAsync(Address, start, token);
        await AllowInBrowserAsync(start, token);
        var account = await waiting;
        Assert.False(string.IsNullOrEmpty(account));
        Assert.True(MatDockService.IsSignedIn(Address));

        // ---- the environments and a connection to the first one that can be connected
        var environments = await MatDockService.EnvironmentsAsync(Address, token);
        Assert.Equal(account, environments.AccountName);
        var environment = environments.Environments.First(candidate => candidate.CanConnect);
        var connection = ConnectionService.Create(new ConnectionInput("Live", ConnectionKind.MatDock, Address, EnvironmentId: environment.Id, EnvironmentName: environment.Name));
        Assert.Null(ConnectionService.ProblemOf(connection));
        var key = "connection:" + connection.Id.ToString("N");
        var info = await EngineService.TestAsync(key, token);
        Assert.False(string.IsNullOrEmpty(info.ServerVersion));
        EngineService.Select(key);
        await EngineService.ConnectOnceAsync();
        Assert.Equal(EngineState.Running, EngineService.Status.State);

        // ---- pull, run and the folder list of a running container (through the tunnel)
        await ImageService.PullAsync(Image, null, token);
        var name = "thixdock-live-" + Guid.NewGuid().ToString("N")[..8];
        var id = await ContainerService.RunAsync(new RunSpec { Image = Image, Name = name, Command = "sh -c \"mkdir -p /srv/live/sub && echo hallo > /srv/live/a.txt && sleep 600\"" }, null, token);
        try
        {
            FileListing? listing = null;
            for (var attempt = 0; attempt < 20 && listing?.Entries.Any(entry => entry.Name == "a.txt") != true; attempt++)
            {
                await Task.Delay(500, token);
                listing = await ContainerFileService.ListAsync(id, "/srv/live", token);
            }

            Assert.NotNull(listing);
            Assert.Contains(listing.Entries, entry => entry.Name == "sub" && entry.IsDirectory);
            Assert.Contains(listing.Entries, entry => entry.Name == "a.txt" && entry.Size == 6);
            Assert.Equal("hallo\n", await ContainerFileService.ReadTextAsync(id, "/srv/live/a.txt", token));
            var root = await ContainerFileService.ListAsync(id, "/", token);
            Assert.Contains(root.Entries, entry => entry.Name == "etc" && entry.IsDirectory);
        }
        finally
        {
            await ContainerService.RemoveAsync([id], false, CancellationToken.None).ContinueWith(_ => { }, CancellationToken.None);
        }

        if (OperatingSystem.IsWindows())
        {
            await DockerProgramThroughTheBridgeAsync(environment.Id, token);
        }

        // ---- the last connection takes the key along and disconnects it in MatDock
        ConnectionService.Delete(connection.Id);
        await MatDockService.LastRevoke;
        Assert.False(MatDockService.IsSignedIn(Address));
    }

    /// <summary>The docker programs as ThixDock sets them up, then "docker run" with a folder of Windows through EngineBridge and MatDock's tunnel.</summary>
    private static async Task DockerProgramThroughTheBridgeAsync(long environmentId, CancellationToken token)
    {
        await DockerToolsService.InstallAsync(null, token);
        Assert.True(File.Exists(DockerToolsService.InstalledDocker), DockerToolsService.InstalledDocker);
        var version = await DockerAsync(null, ["--version"], token);
        Assert.Matches(@"Docker version \d+\.\d+", version.Output);

        var pipe = "thixdock-live-" + Guid.NewGuid().ToString("N")[..8];
        using var transport = new MatDockTransport(Address!, environmentId, () => MatDockService.KeyOf(Address!));
        using var bridge = EngineBridge.TryStart(pipe, transport.ConnectAsync);
        Assert.NotNull(bridge);
        var host = $"npipe:////./pipe/{pipe}";

        // a test engine is no WSL: the folder of --mount (which, unlike -v, has to exist) is made there first
        var prepare = await DockerAsync(host, ["run", "--rm", "-v", "/mnt:/host-mnt", Image, "mkdir", "-p", "/host-mnt/c/Windows/Temp"], token);
        Assert.True(prepare.ExitCode == 0, prepare.Error);

        var folder = @"C:\Users\Public\thixdock live";
        var name = "thixdock-live-bind-" + Guid.NewGuid().ToString("N")[..8];
        var run = await DockerAsync(host, ["run", "--name", name, "-v", folder + ":/data:ro", "--mount", @"type=bind,source=C:\Windows\Temp,target=/tmp2", Image, "sh", "-c", "ls -d /data /tmp2"], token);
        try
        {
            Assert.True(run.ExitCode == 0, run.Output + run.Error);
            Assert.Contains("/data", run.Output);
            var inspect = await DockerAsync(host, ["inspect", name], token);
            Assert.True(inspect.ExitCode == 0, inspect.Error);
            var container = JsonNode.Parse(inspect.Output)!.AsArray()[0]!;
            var binds = container["HostConfig"]!["Binds"]!.AsArray().Select(bind => bind!.GetValue<string>()).ToList();
            Assert.Contains("/mnt/c/Users/Public/thixdock live:/data:ro", binds);
            var mounts = container["Mounts"]!.AsArray().Select(mount => mount!["Source"]!.GetValue<string>()).ToList();
            Assert.Contains("/mnt/c/Windows/Temp", mounts);

            // a plain request goes through unchanged (ps, logs with the multiplexed stream)
            var logs = await DockerAsync(host, ["logs", name], token);
            Assert.Contains("/tmp2", logs.Output);
        }
        finally
        {
            await DockerAsync(host, ["rm", "-f", name], CancellationToken.None);
        }
    }

    private static async Task<(int ExitCode, string Output, string Error)> DockerAsync(string? host, IReadOnlyList<string> arguments, CancellationToken token)
    {
        var start = new ProcessStartInfo(DockerToolsService.InstalledDocker)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment["DOCKER_CONFIG"] = Path.Combine(Path.GetTempPath(), "thixdock-live-docker-config");
        start.Environment.Remove("DOCKER_CONTEXT");
        if (host is not null)
        {
            start.Environment["DOCKER_HOST"] = host;
        }

        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(token);
        var error = process.StandardError.ReadToEndAsync(token);
        await process.WaitForExitAsync(token);
        return (process.ExitCode, await output, await error);
    }

    /// <summary>What the person does in the browser: sign in to MatDock with its local account and press "Allow" on the page of the code.</summary>
    private static async Task AllowInBrowserAsync(MatDockDeviceStart start, CancellationToken token)
    {
        using var handler = new HttpClientHandler { CookieContainer = new CookieContainer(), AllowAutoRedirect = true };
        using var browser = new HttpClient(handler) { BaseAddress = new Uri(Address!.TrimEnd('/') + "/") };
        var login = await browser.GetStringAsync("Account/Login?local=1", token);
        using (var answer = await browser.PostAsync("Account/Login?local=1", new FormUrlEncodedContent(new Dictionary<string, string>
               {
                   ["Input.Username"] = User,
                   ["Input.Password"] = Password,
                   ["__RequestVerificationToken"] = AntiForgery(login),
               }), token))
        {
            Assert.True(answer.IsSuccessStatusCode, $"sign-in {(int)answer.StatusCode}");
            Assert.DoesNotContain("/Account/Login", answer.RequestMessage!.RequestUri!.AbsolutePath, StringComparison.OrdinalIgnoreCase);
        }

        var page = await browser.GetStringAsync(start.VerificationUrl, token);
        Assert.Contains(start.UserCode, page);
        Assert.Contains("ThixDock", page);
        using var allowed = await browser.PostAsync("Account/Apps/Link?handler=Allow", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Code"] = start.UserCode,
            ["__RequestVerificationToken"] = AntiForgery(page),
        }), token);
        Assert.True(allowed.IsSuccessStatusCode, $"allow {(int)allowed.StatusCode}");
        Assert.Contains("Connected", await allowed.Content.ReadAsStringAsync(token));
    }

    private static string AntiForgery(string html) =>
        AntiForgeryField().Match(html) is { Success: true } match ? WebUtility.HtmlDecode(match.Groups[1].Value) : throw new InvalidOperationException("no antiforgery field");

    [GeneratedRegex("name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"")]
    private static partial Regex AntiForgeryField();
}
