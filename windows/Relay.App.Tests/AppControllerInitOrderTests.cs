using Xunit;

namespace Relay.App.Tests;

/// <summary>
/// <c>AppController.Instance</c> constructs the tunnel host while static
/// initializers are still running. A path field declared after Instance is
/// still null then, and the elevation call fails with "a file name has not
/// been provided" even though a later log line shows the real path.
/// </summary>
public class AppControllerInitOrderTests
{
    [Fact]
    public void The_tunnel_path_is_initialized_before_the_singleton()
    {
        var source = File.ReadAllText(Path.Combine(
            SharedContracts.RepoRoot, "windows", "Relay.App", "Services", "AppController.cs"));
        var path = source.IndexOf("static readonly string TunnelExecutablePath", StringComparison.Ordinal);
        var instance = source.IndexOf("static AppController Instance", StringComparison.Ordinal);
        Assert.True(path >= 0 && instance > path,
            "TunnelExecutablePath must be declared above Instance, or the host is built with a null path.");
    }
}
