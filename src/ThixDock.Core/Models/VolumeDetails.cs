using System.Text.RegularExpressions;
using ThixDock.Core.Business;

namespace ThixDock.Core.Models;

/// <summary>A volume with what uses it and its raw JSON (the details page).</summary>
public sealed record VolumeDetails(VolumeInfo Volume, string Json);
