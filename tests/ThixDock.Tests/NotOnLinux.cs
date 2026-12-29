using Xunit;

namespace ThixDock.Tests;

/// <summary>A test of something the app does not have on Linux; there it is skipped with the reason.</summary>
public sealed class FactNotOnLinuxAttribute : FactAttribute
{
    public FactNotOnLinuxAttribute(string reason) => Skip = OperatingSystem.IsLinux() ? reason : null;
}

/// <summary>The same with data.</summary>
public sealed class TheoryNotOnLinuxAttribute : TheoryAttribute
{
    public TheoryNotOnLinuxAttribute(string reason) => Skip = OperatingSystem.IsLinux() ? reason : null;
}
