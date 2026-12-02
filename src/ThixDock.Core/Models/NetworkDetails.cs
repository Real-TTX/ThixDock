using System.Net.Sockets;
using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ThixDock.Core.Business;

namespace ThixDock.Core.Models;

/// <summary>A network with its containers and its raw JSON (the details page).</summary>
public sealed record NetworkDetails(NetworkInfo Network, string Json);
