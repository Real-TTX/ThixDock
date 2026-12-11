namespace ThixDock.Core.Models;

/// <summary>The start of the sign-in of this computer in MatDock (<c>POST /api/v1/device/start</c>): the code the person confirms in the browser and where.</summary>
public sealed record MatDockDeviceStart(string DeviceCode, string UserCode, string VerificationUrl, int Interval, int ExpiresIn);

/// <summary>What <c>POST /api/v1/device/poll</c> gives once the person allowed this computer: its own key (<c>mdk_…</c>) and whose it is.</summary>
public sealed record MatDockDeviceToken(string Token, string? AccountName);

/// <summary>
/// An environment of MatDock as this computer may see it (<c>GET /api/v1/device/environments</c>). <paramref name="Reason"/> says why it cannot
/// be connected (switched off, reached through another MatDock) when <paramref name="CanConnect"/> is false.
/// </summary>
public sealed record MatDockEnvironment(long Id, string Name, string Connection, string Host, bool Enabled, bool CanConnect, string? Reason);

/// <summary>The environments of a MatDock and the account this computer is signed in with.</summary>
public sealed record MatDockEnvironments(string AccountName, IReadOnlyList<MatDockEnvironment> Environments);
