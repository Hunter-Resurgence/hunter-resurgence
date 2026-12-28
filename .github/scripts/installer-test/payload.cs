// A harmless stand-in for the launcher's Setup in run.ps1: writes down how it was started, and stays while the file "hold" exists.
using System;
using System.Diagnostics;
using System.IO;
using System.Threading;

static class Payload
{
    static string Text(string s) { return "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\""; }

    static void Main()
    {
        const string folder = @"C:\installer-test\";
        var me = Process.GetCurrentProcess();
        var admin = new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent()).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        File.WriteAllText(folder + @"ran\" + me.Id + ".json", "{\"path\":" + Text(me.MainModule.FileName) + ",\"user\":" + Text(Environment.UserName) + ",\"admin\":" + (admin ? "true" : "false") + ",\"line\":" + Text(Environment.CommandLine) + "}");
        while (File.Exists(folder + "hold")) Thread.Sleep(100);
    }
}
