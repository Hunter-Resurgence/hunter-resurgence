namespace Resurgence.Launcher;

/// <summary>
/// The launcher's profile (<c>profile</c> in settings.json, docs/launcher.md#the-staging-profile): the default one, or <c>staging</c>, a launcher built for the operator's staging server that runs beside the real one.
/// Every name the two could share (the data folder, the single-instance mutex, the device key, the browser's user data folder, the problem report's folder) comes from here, with the staging profile's own.
/// </summary>
/// <param name="Staging">The staging profile.</param>
/// <param name="Root">Null: the Windows user's folders (%APPDATA%, %LOCALAPPDATA%, the temp folder). A folder: every one of them is under it instead, and no device key is made or opened (<see cref="LauncherServices.Keys"/>): the tests' sandbox (#1833).</param>
public sealed record LauncherProfile(bool Staging, string? Root = null)
{
    /// <summary>This launcher's profile, read once from the settings.json next to the exe. Only the tests replace it, before anything reads it (<see cref="Root"/>).</summary>
    public static LauncherProfile Current { get; internal set; } = new(Settings.Load().Staging);

    string Suffix => Staging ? "-staging" : "";

    /// <summary>The data folder's name, in <c>%APPDATA%</c> and, for the staging profile's browser, in <c>%LOCALAPPDATA%</c>; the problem report's in the temp folder.</summary>
    public string Folder => "hunter-resurgence" + Suffix;
    /// <summary>launcher.json, session.dat, launcher.log, runs.json, device-key-misses.txt, dxvk and moved-files live here.</summary>
    public string DataDir => Path.Combine(Root ?? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), Folder);
    public string PrefsPath => Path.Combine(DataDir, "launcher.json");
    /// <summary>The single-instance mutex's name; the "show" event is <c>&lt;name&gt;.show</c>.</summary>
    public string Instance => "hunter-resurgence-launcher" + Suffix;
    public string DeviceKeyName => Staging ? DeviceKey.DefaultName + ".Staging" : DeviceKey.DefaultName;
    /// <summary>The browser's user data folder; null: the default one, which the real launcher keeps. BlazorWebView derives the default from the assembly name, which both builds share. One user data folder takes one hardware-acceleration setting at a time: shared, the second launcher would fail to start when its setting differs.</summary>
    public string? WebViewFolder => Staging ? Path.Combine(Root ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Folder, "WebView2") : null;
    /// <summary>The content packages' folder (<see cref="ContentPackages"/>, docs/launcher.md#content-packages): per user and outside the roaming profile, in <c>%LOCALAPPDATA%</c>.</summary>
    public string ContentDir => Path.Combine(Root ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Folder, "content");
    /// <summary>Where the problem report's zip is built; later reports delete the older zips there (those older than 10 minutes, and all past the newest three).</summary>
    public string ReportFolder => Path.Combine(Root ?? Path.GetTempPath(), Folder);
}
