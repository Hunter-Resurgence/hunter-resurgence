using System.Runtime.CompilerServices;
using Resurgence.Launcher;

namespace Resurgence.Tests;

/// <summary>#1833: from the first line of the run, the launcher's own data folder, log, session, report folder and device key are a temporary folder's, never the Windows user's (<see cref="LauncherProfile.Root"/>).</summary>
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
