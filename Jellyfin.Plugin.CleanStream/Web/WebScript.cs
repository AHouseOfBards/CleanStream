namespace Jellyfin.Plugin.CleanStream.Web;

/// <summary>The script the shared injector adds to Jellyfin's web page.</summary>
public static class WebScript
{
    public const string Path = "/CleanStream/web/cleanstream.js";

    private const string Resource = "Jellyfin.Plugin.CleanStream.Web.cleanstream.js";
    private static readonly Lazy<string> Text = new(Load);

    /// <summary>The script, or an empty string if the resource is missing (then the browser runs nothing).</summary>
    public static string Read() => Text.Value;

    /// <summary>Cache-buster for the script tag: the plugin version, so an update reloads it.</summary>
    public static string Version => typeof(WebScript).Assembly.GetName().Version?.ToString() ?? "0";

    private static string Load()
    {
        using var stream = typeof(WebScript).Assembly.GetManifestResourceStream(Resource);
        if (stream is null)
        {
            return string.Empty;
        }

        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
