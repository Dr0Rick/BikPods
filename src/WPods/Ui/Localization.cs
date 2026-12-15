using System.Text.Json;
using System.Text.Json.Serialization;
using WPods.Core;

namespace WPods.Ui;

internal sealed class LocaleFile
{
    public string OriginalName { get; set; } = "";
    public string EngName { get; set; } = "";
    public Dictionary<string, string> Labels { get; set; } = [];
}

internal sealed record ResolvedLocale(string Code, Dictionary<string, string> Labels, bool Rtl)
{
    public string Text(string key) => Labels.GetValueOrDefault(key, key);
}

internal sealed class Localization
{
    private const string Fallback = "en-US";

    private readonly SortedDictionary<string, LocaleFile> _files;

    private Localization(SortedDictionary<string, LocaleFile> files)
    {
        _files = files;
    }

    public IReadOnlyDictionary<string, LocaleFile> Files => _files;

    public static Localization? Load(string directory)
    {
        var files = new SortedDictionary<string, LocaleFile>(StringComparer.OrdinalIgnoreCase);
        string[] paths;
        try
        {
            paths = Directory.GetFiles(directory, "*.json");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Error("ui", $"locales folder unreadable: {directory}", e);
            return null;
        }
        foreach (string path in paths)
        {
            try
            {
                using FileStream stream = File.OpenRead(path);
                if (JsonSerializer.Deserialize(stream, LocaleJson.Default.LocaleFile) is { } file)
                {
                    foreach (string key in file.Labels.Keys.ToArray())
                    {
                        file.Labels[key] = Brand.Localize(key, file.Labels[key]);
                    }
                    files[Path.GetFileNameWithoutExtension(path)] = file;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            {
                Log.Warn("ui", $"locale file skipped: {path}: {e.Message}");
            }
        }
        return files.Count == 0 ? null : new Localization(files);
    }

    public ResolvedLocale Resolve(string choice)
    {
        string wanted = choice == "system" ? NativeUi.UserUiLanguage() : choice;
        string code = Pick(wanted);
        LocaleFile file = _files[code];
        var labels = new Dictionary<string, string>(file.Labels, StringComparer.Ordinal);
        if (!code.Equals(Fallback, StringComparison.OrdinalIgnoreCase) && _files.TryGetValue(Fallback, out LocaleFile? english))
        {
            foreach ((string key, string text) in english.Labels)
            {
                labels.TryAdd(key, text);
            }
        }
        string language = Subtag(code);
        bool rtl = language.Equals("ar", StringComparison.OrdinalIgnoreCase) || language.Equals("he", StringComparison.OrdinalIgnoreCase)
            || language.Equals("fa", StringComparison.OrdinalIgnoreCase) || language.Equals("ur", StringComparison.OrdinalIgnoreCase);
        return new ResolvedLocale(code, labels, rtl);
    }

    private string Pick(string wanted)
    {
        if (wanted.Length > 0)
        {
            if (_files.ContainsKey(wanted))
            {
                return wanted;
            }
            if (FirstWithLanguage(Subtag(wanted)) is { } sameLanguage)
            {
                return sameLanguage;
            }
        }
        if (_files.ContainsKey(Fallback))
        {
            return Fallback;
        }
        if (FirstWithLanguage("en") is { } english)
        {
            return english;
        }
        return _files.Keys.First();
    }

    private string? FirstWithLanguage(string language)
    {
        foreach (string code in _files.Keys)
        {
            if (Subtag(code).Equals(language, StringComparison.OrdinalIgnoreCase))
            {
                return code;
            }
        }
        return null;
    }

    private static string Subtag(string code)
    {
        int dash = code.IndexOf('-');
        return dash < 0 ? code : code[..dash];
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(LocaleFile))]
internal sealed partial class LocaleJson : JsonSerializerContext;
