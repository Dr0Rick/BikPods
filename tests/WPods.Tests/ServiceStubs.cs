namespace WPods.Service;

/// <summary>Takes the place of the service's log file.</summary>
internal static class Log
{
    public static void Info(string category, string message) { }

    public static void Warn(string category, string message) { }

    public static void Error(string category, string message, Exception? e = null) { }
}
