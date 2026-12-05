using System.Runtime.CompilerServices;

namespace Tracon.AspNetCore.FunctionalTests.Infrastructure;

/// <summary>
/// Process-wide test host defaults applied before any test runs.
/// </summary>
/// <remarks>
/// <para>
/// <c>WebApplication.CreateSlimBuilder</c> enables <c>reloadOnChange</c> for
/// <c>appsettings.json</c> by default, which allocates a native file watcher
/// (<c>FSEvents</c> on macOS, <c>inotify</c> on Linux) on every single test host
/// startup and tears it down on disposal. Thousands of in-process functional
/// tests never modify <c>appsettings.json</c> on disk; disabling config-file
/// watching removes that per-host OS overhead without changing any endpoint or
/// application behavior.
/// </para>
/// </remarks>
internal static class TestHostEnvironmentInit
{
    [ModuleInitializer]
    internal static void Initialize()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE")))
        {
            Environment.SetEnvironmentVariable("DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE", "false");
        }
    }
}
