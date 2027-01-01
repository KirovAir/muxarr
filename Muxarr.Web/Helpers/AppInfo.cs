using System.Reflection;

namespace Muxarr.Web.Helpers;

public static class AppInfo
{
    public static string Version { get; } = GetVersion();

    // With the commit, which tells dev images apart.
    public static string FullVersion { get; } = Assembly.GetExecutingAssembly()
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? Version;

    private static string GetVersion()
    {
        var version = Assembly.GetExecutingAssembly().GetName().Version;
        return version != null ? $"{version.Major}.{version.Minor}.{version.Build}" : "0.0.0";
    }
}
