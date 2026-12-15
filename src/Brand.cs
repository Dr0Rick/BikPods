namespace WPods;

/// <summary>
/// Everything that identifies this build on a PC, compiled into the app and the service. BikPods is a modified version
/// of WPods (GPL-3.0); namespaces and project names keep the original name so upstream fixes still merge.
/// </summary>
internal static class Brand
{
    public const string Name = "BikPods";
    public const string ServiceName = "BikPodsService";
    /// <summary>HKLM key of the service's state; the installer uses the same path.</summary>
    public const string StateKey = @"SOFTWARE\BikPods\Service";

    private const string Original = "WPods";
    private const string ModifiedNotice = "BikPods is a modified version of WPods 0.4.5, changed by Bikrant in December 2026. ";

    /// <summary>Off: the updater installs WPods releases, which would replace this build.</summary>
    public static bool UpdatesEnabled => false;

    /// <summary>Puts this build's name into a locale text; the texts about WPods' own licence and rights keep its name.</summary>
    public static string Localize(string key, string text) => key switch
    {
        "legal.licenseBody" => ModifiedNotice + text,
        "legal.contactBody" => text,
        _ => text.Replace(Original, Name, StringComparison.Ordinal),
    };
}
