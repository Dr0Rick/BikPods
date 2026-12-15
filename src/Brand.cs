namespace WPods;

internal static class Brand
{
    public const string Name = "BikPods";
    public const string ServiceName = "BikPodsService";
    public const string StateKey = @"SOFTWARE\BikPods\Service";

    private const string Original = "WPods";
    private const string ModifiedNotice = "BikPods is a modified version of WPods 0.4.5, changed by Bikrant in December 2026. ";

    // The updater would install WPods over this build.
    public static bool UpdatesEnabled => false;

    public static string Localize(string key, string text) => key switch
    {
        "legal.licenseBody" => ModifiedNotice + text,
        "legal.contactBody" => text,
        _ => text.Replace(Original, Name, StringComparison.Ordinal),
    };
}
