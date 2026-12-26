using System.Runtime.CompilerServices;
using Resurgence.Launcher;

namespace Resurgence.Tests;

/// <summary>#1833: from the first line of the run, the launcher's own data folder, log, session, report folder and device key are a temporary folder's, never the Windows user's (<see cref="LauncherProfile.Root"/>). Tests write only to temporary folders and to <c>HKCU\Software\resurgence-test-&lt;guid&gt;</c> keys each test deletes, never to the real compatibility-flag (Layers) keys; the launcher's real services still read this PC's Steam keys and find the game, so tests pass with or without them.</summary>
static class Sandbox
{
    public static readonly string Root = Path.Combine(Path.GetTempPath(), "hr-tests-" + Guid.NewGuid().ToString("N"));

    [ModuleInitializer]
    internal static void Enter()
    {
        LauncherProfile.Current = new LauncherProfile(false, Root);
        // best effort, as TempDir: a log or file still in use stays in the temp folder
        AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { Directory.Delete(Root, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } };
    }
}
