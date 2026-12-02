using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.Json;
using ThixDock.Core.Business;
using ThixDock.Core.Infrastructure.Docker;
using ThixDock.Core.Infrastructure;

namespace ThixDock.Core.Models;

/// <summary>What the ThixDock engine is doing.</summary>
public enum ThixEngineState
{
    Unsupported,
    NotInstalled,
    Installing,
    Stopped,
    Starting,
    Running,
    Stopping,
    Removing,
    Failed,
}

/// <summary>What a computer brings for the ThixDock engine.</summary>
public sealed record EngineRequirements(bool IsMet, string Message, bool CanInstallPrerequisite, string PrerequisiteAction = "");
