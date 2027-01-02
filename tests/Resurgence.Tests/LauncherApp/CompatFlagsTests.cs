using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32;
using Resurgence.Launcher;

namespace Resurgence.Tests.LauncherApp;

public class CompatFlagsTests
{
    const string Layers = @"Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers";
    const string Exe = @"C:\fictional\bin\client.exe";

    [Theory]
    [InlineData("~ RUNASADMIN", "RUNASADMIN")]
    [InlineData("$ win7rtm", "WIN7RTM")]
    [InlineData("~ WINXPSP3 HIGHDPIAWARE RUNASADMIN", "RUNASADMIN WINXPSP3")]
    [InlineData("~ HIGHDPIAWARE DISABLEDXMAXIMIZEDWINDOWEDMODE", "")]
    [InlineData("$ ~ # DPIUNAWARE RUNASINVOKER ELEVATECREATEPROCESS", "")]
    [InlineData("", "")]
    public void OnlySettingsThatCanStopAStartCount(string value, string harm) => Assert.Equal(harm, string.Join(' ', CompatFlags.Harm([value])));

    [Fact]
    public void TheUsersAndAllUsersValuesOfThisExeAreRead()
    {
        var (u, m, w) = ($@"Software\hr-test-{Guid.NewGuid():N}", $@"Software\hr-test-{Guid.NewGuid():N}", $@"Software\hr-test-{Guid.NewGuid():N}");
        using var user = Registry.CurrentUser.CreateSubKey(u);
        using var machine = Registry.CurrentUser.CreateSubKey(m);
        using var machine32 = Registry.CurrentUser.CreateSubKey(w);
        try
        {
            user.CreateSubKey(Layers).SetValue(Exe, "~ RUNASADMIN");
            user.CreateSubKey(Layers).SetValue(@"C:\other.exe", "~ WIN95");
            machine.CreateSubKey(Layers).SetValue(Exe, "~ WIN7RTM");
            machine32.CreateSubKey(Layers).SetValue(Exe, "$ WIN8RTM");

            Assert.Equal(["~ RUNASADMIN", "~ WIN7RTM", "$ WIN8RTM"], CompatFlags.Read(user, machine, machine32, Exe));

            // a key that cannot be read gives nothing and the others still count
            using var closed = machine.OpenSubKey(Layers, RegistryKeyPermissionCheck.ReadWriteSubTree, RegistryRights.ChangePermissions | RegistryRights.ReadPermissions)!;
            var deny = new RegistryAccessRule(WindowsIdentity.GetCurrent().User!, RegistryRights.QueryValues, AccessControlType.Deny);
            var rights = closed.GetAccessControl();
            rights.AddAccessRule(deny);
            closed.SetAccessControl(rights);
            try { Assert.Equal(["~ RUNASADMIN", "$ WIN8RTM"], CompatFlags.Read(user, machine, machine32, Exe)); }
            finally
            {
                rights.RemoveAccessRule(deny);
                closed.SetAccessControl(rights);
            }
        }
        finally { foreach (var key in (string[])[u, m, w]) Registry.CurrentUser.DeleteSubKeyTree(key, false); }
    }
}
