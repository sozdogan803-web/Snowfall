using System.Diagnostics;
using System.IO;
using System.Security.Principal;

namespace Snowfall.Core;

public static class SystemInfo
{
    public static bool IsAdmin()
    {
        using var id = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }

    public static string ExePath => Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule!.FileName;

    /// <summary>Relaunches elevated. Returns false when the user declined the UAC prompt.</summary>
    public static bool RelaunchElevated(string args)
    {
        try
        {
            Process.Start(new ProcessStartInfo(ExePath, args) { UseShellExecute = true, Verb = "runas" });
            return true;
        }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }

    private static readonly string[] MsiProcesses = { "MSI.CentralServer", "MSI Center", "MSI.Center", "MSI_Central_Service" };

    /// <summary>MSI Center processes that may fight Snowfall for the fan controller.</summary>
    public static List<string> RunningMsiTools()
    {
        var found = new List<string>();
        foreach (var name in MsiProcesses)
        {
            try
            {
                var ps = Process.GetProcessesByName(name);
                if (ps.Length > 0) found.Add(name);
                foreach (var p in ps) p.Dispose();
            }
            catch { }
        }
        return found;
    }

    private const string TaskName = "Snowfall";

    private static (int code, string output) Schtasks(params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo("schtasks.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            p.WaitForExit(5000);
            return (p.ExitCode, output.Trim());
        }
        catch (Exception ex) { return (-1, ex.Message); }
    }

    public static bool AutostartEnabled() => Schtasks("/Query", "/TN", TaskName).code == 0;

    /// <summary>A logon task with highest privileges starts Snowfall elevated without a UAC prompt every boot.</summary>
    /// <remarks>Written as XML because plain schtasks defaults would stop Snowfall after 3 days (leaving the fans at
    /// their last manual speed), run it at below-normal priority, and refuse to start it on battery.</remarks>
    public static string? SetAutostart(bool on)
    {
        if (!on)
        {
            var (c, o) = Schtasks("/Delete", "/TN", TaskName, "/F");
            return c == 0 ? null : o;
        }
        var user = System.Security.SecurityElement.Escape(WindowsIdentity.GetCurrent().Name);
        var xml = $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>{user}</UserId></LogonTrigger></Triggers>
              <Principals><Principal id="Author"><UserId>{user}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>4</Priority>
              </Settings>
              <Actions Context="Author"><Exec><Command>{System.Security.SecurityElement.Escape(ExePath)}</Command><Arguments>--tray</Arguments></Exec></Actions>
            </Task>
            """;
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, xml, System.Text.Encoding.Unicode); // schtasks wants UTF-16
            var (code, output) = Schtasks("/Create", "/TN", TaskName, "/XML", file, "/F");
            return code == 0 ? null : output;
        }
        finally { try { File.Delete(file); } catch { } }
    }

    /// <summary>Deletes the autostart task only if it starts this exe, so uninstalling one copy can't remove another's.</summary>
    public static bool RemoveAutostart()
    {
        var (code, xml) = Schtasks("/Query", "/TN", TaskName, "/XML");
        if (code != 0 || !xml.Contains(System.Security.SecurityElement.Escape(ExePath), StringComparison.OrdinalIgnoreCase)) return true;
        return SetAutostart(false) == null;
    }

    /// <summary>Re-writes an existing autostart task so it points at this exe with current settings (the folder may
    /// have moved, or the task may predate the XML settings). Needs admin; a running instance survives the rewrite.</summary>
    public static void RepairAutostart()
    {
        if (IsAdmin() && AutostartEnabled()) SetAutostart(true);
    }

    public static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }
}
