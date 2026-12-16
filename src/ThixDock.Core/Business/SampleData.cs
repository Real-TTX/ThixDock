using ThixDock.Core.Infrastructure;
using ThixDock.Core.Infrastructure.Docker;
using ThixDock.Core.Models;

namespace ThixDock.Core.Business;

/// <summary>
/// The samples of the pictures, the self test and the tests: three connections (an SSH server, a NAS over TCP marked "Nur ansehen", a staging
/// server), two registry accounts, three templates and a stack "blog" – next to the containers of the demo engine. Made through the business
/// layer like the user would make them.
/// </summary>
public static class SampleData
{
    /// <summary>The engines the pictures "find" on this computer: Docker Desktop and Podman (macOS: Docker Desktop and Colima).</summary>
    internal static List<EngineTarget> FoundLocalEngines() => OperatingSystem.IsWindows()
        ?
        [
            new("local:npipe:////./pipe/dockerDesktopLinuxEngine", "Docker Desktop", T("Docker Desktop auf diesem PC", "Docker Desktop on this PC"), EngineSource.Local,
                new DockerEndpoint(EndpointKind.NamedPipe, "dockerDesktopLinuxEngine")),
            new("local:npipe:////./pipe/podman-machine-default", "Podman", T("Named Pipe podman-machine-default auf diesem PC", "Named pipe podman-machine-default on this PC"), EngineSource.Local,
                new DockerEndpoint(EndpointKind.NamedPipe, "podman-machine-default")),
        ]
        :
        [
            new("local:unix:///Users/anna/.docker/run/docker.sock", "Docker Desktop", "~/.docker/run/docker.sock", EngineSource.Local,
                new DockerEndpoint(EndpointKind.UnixSocket, "/Users/anna/.docker/run/docker.sock")),
            new("local:unix:///Users/anna/.colima/default/docker.sock", "Colima", "~/.colima/default/docker.sock", EngineSource.Local,
                new DockerEndpoint(EndpointKind.UnixSocket, "/Users/anna/.colima/default/docker.sock")),
        ];

    public static RunSpec RunSpec { get; } = new()
    {
        Image = "nginx:1.27-alpine",
        Name = "website",
        Ports = [new PortMapping { HostPort = 8088, ContainerPort = 80 }],
        Environment = [new EnvironmentVariable("NGINX_HOST", "localhost"), new EnvironmentVariable("NGINX_PORT", "80")],
        Mounts = [new MountSpec { Kind = MountKind.Volume, Source = "website-html", Target = "/usr/share/nginx/html", ReadOnly = true }],
        Restart = RestartPolicy.UnlessStopped,
    };

    public const string BlogCompose = """
        services:
          ghost:
            image: ghost:5-alpine
            restart: unless-stopped
            ports:
              - "2368:2368"
            environment:
              database__client: mysql
              database__connection__host: db
              database__connection__user: ghost
              database__connection__password: ${DB_PASSWORD}
              url: http://localhost:2368
            depends_on:
              - db
          db:
            image: mysql:8.4
            restart: unless-stopped
            environment:
              MYSQL_DATABASE: ghost
              MYSQL_USER: ghost
              MYSQL_PASSWORD: ${DB_PASSWORD}
              MYSQL_ROOT_PASSWORD: ${DB_ROOT_PASSWORD}
            volumes:
              - db-data:/var/lib/mysql
        volumes:
          db-data:
        """;

    public static void Create()
    {
        if (!AccessPolicy.AreRemoteEnginesDisabled && ConnectionService.List().Count == 0)
        {
            ConnectionService.Create(new ConnectionInput("Webserver", ConnectionKind.Ssh, "web1.example.com", UserName: "deploy", Description: "Die Websites der Firma"));
            ConnectionService.Create(new ConnectionInput("NAS im Keller", ConnectionKind.Tcp, "192.168.1.20", IsReadOnly: true, Description: "Nur ansehen: dort laufen die Backups"));
            ConnectionService.Create(new ConnectionInput("Staging", ConnectionKind.Ssh, "staging.example.com", 2222, "anna"));
        }

        if (RegistryService.List().Count == 0)
        {
            RegistryService.Create(new RegistryInput("ghcr.io", "anna-example", "ghp_example_token", "Images der Firma"));
            RegistryService.Create(new RegistryInput("", "anna", "example-password", "Docker Hub"));
        }

        if (TemplateService.List().Count == 0)
        {
            TemplateService.Create("Postgres für die Entwicklung", "Eine Datenbank auf Port 5432 mit eigenem Volume", new RunSpec
            {
                Image = "postgres:16-alpine",
                Name = "dev-postgres",
                Ports = [new PortMapping { HostIp = "127.0.0.1", HostPort = 5432, ContainerPort = 5432 }],
                Environment = [new EnvironmentVariable("POSTGRES_PASSWORD", "dev"), new EnvironmentVariable("POSTGRES_DB", "app")],
                Mounts = [new MountSpec { Source = "dev-postgres-data", Target = "/var/lib/postgresql/data" }],
                Restart = RestartPolicy.UnlessStopped,
            });
            TemplateService.Create("Statische Website", "nginx mit dem Ordner der Website", RunSpec);
            TemplateService.Create("Alpine-Shell", "Eine Shell zum Ausprobieren, wird nach dem Beenden entfernt", new RunSpec
            {
                Image = "alpine:3.21",
                Command = "/bin/sh",
                Interactive = true,
                AutoRemove = true,
            });
        }

        if (StackService.List().Count == 0)
        {
            StackService.Create(new StackInput("blog", BlogCompose, "DB_PASSWORD=change-me\nDB_ROOT_PASSWORD=change-me-too", "Ghost mit MySQL"));
        }
    }

    /// <summary>A minute of measurements of a busy web API (the statistics picture).</summary>
    public static IEnumerable<ContainerStats> Stats()
    {
        var start = AppClock.UtcNow.AddSeconds(-60);
        long received = 48_000_000, sent = 21_000_000, read = 120_000_000, written = 36_000_000;
        for (var second = 0; second < 60; second++)
        {
            var wave = Math.Sin(second / 6.0);
            received += 180_000 + (long)(120_000 * wave) + second * 900;
            sent += 90_000 + (long)(60_000 * wave);
            read += second % 9 == 0 ? 2_400_000 : 40_000;
            written += 220_000 + (long)(80_000 * Math.Cos(second / 4.0));
            yield return new ContainerStats
            {
                Read = start.AddSeconds(second),
                CpuPercent = Math.Round(18 + 9 * wave + (second % 7 == 3 ? 14 : 0), 1),
                MemoryUsage = 182_000_000 + second * 260_000 + (long)(4_000_000 * wave),
                MemoryLimit = 16_646_975_488,
                NetworkReceived = received,
                NetworkSent = sent,
                BlockRead = read,
                BlockWritten = written,
                Processes = 23,
            };
        }
    }
}
