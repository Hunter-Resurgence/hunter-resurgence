namespace Resurgence.Launcher;

/// <summary>
/// The launcher's profile (<c>profile</c> in settings.json, docs/launcher.md#the-staging-profile): the default one, or <c>staging</c>, a launcher built for the operator's staging server that runs beside the real one.
/// Every name the two could share (the data folder, the single-instance mutex, the device key, the browser's user data folder, the problem report's folder) comes from here, with the staging profile's own.
/// </summary>
public sealed record LauncherProfile(bool Staging)
{
    /// <summary>This launcher's profile, read once from the settings.json next to the exe.</summary>
    public static LauncherProfile Current { get; } = new(Settings.Load().Staging);

    string Suffix => Staging ? "-staging" : "";

    /// <summary>The data folder's name, in <c>%APPDATA%</c> and, for the staging profile's browser, in <c>%LOCALAPPDATA%</c>; the problem report's in the temp folder.</summary>
    public string Folder => "hunter-resurgence" + Suffix;
    /// <summary>launcher.json, session.dat, launcher.log, runs.json, device-key-misses.txt, dxvk and moved-files live here.</summary>
    public string DataDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), Folder);
    public string PrefsPath => Path.Combine(DataDir, "launcher.json");
    /// <summary>The single-instance mutex's name; the "show" event is <c>&lt;name&gt;.show</c>.</summary>
    public string Instance => "hunter-resurgence-launcher" + Suffix;
    public string DeviceKeyName => Staging ? DeviceKey.DefaultName + ".Staging" : DeviceKey.DefaultName;
    /// <summary>The browser's user data folder; null: the default one, which the real launcher keeps. BlazorWebView derives the default from the assembly name, which both builds share.</summary>
    public string? WebViewFolder => Staging ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Folder, "WebView2") : null;
    /// <summary>Where the problem report's zip is built; the next report deletes the older zips there.</summary>
    public string ReportFolder => Path.Combine(Path.GetTempPath(), Folder);
}
