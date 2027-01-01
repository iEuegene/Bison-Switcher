using System.Security.AccessControl;
using System.Security.Principal;

namespace Kright.Services;

/// <summary>What the installer leaves to the app. In admin mode a normal installer may neither
/// close BS nor touch its task, so it only asks: it sets an event, and the running copy, which
/// has the rights, does the rest. The installer itself never asks for admin rights.</summary>
public static class SetupSupport
{
    public const string AfterInstallArg = "--after-install", BeforeUninstallArg = "--before-uninstall";
    /// <summary>The same name as in BisonSwitcher.iss.</summary>
    private const string QuitEvent = @"Local\BisonSwitcher.Quit";
    private const string LeaveAdminEvent = @"Local\BisonSwitcher.LeaveAdminMode";

    private static readonly List<IDisposable> Handles = new(); // must outlive the waits

    /// <summary>Starts listening. <paramref name="quit"/> comes on a pool thread.</summary>
    public static void Listen(Action quit)
    {
        On(QuitEvent, quit);
        On(LeaveAdminEvent, () =>
        {
            if (Environment.IsPrivilegedProcess) StartupManager.RemoveElevatedTask();
            quit();
        });
    }

    private static void On(string name, Action action)
    {
        try
        {
            // An elevated process gives its objects to administrators only; the installer runs
            // as the same user without those rights.
            var rights = new EventWaitHandleSecurity();
            rights.AddAccessRule(new EventWaitHandleAccessRule(WindowsIdentity.GetCurrent().User!,
                EventWaitHandleRights.FullControl, AccessControlType.Allow));
            var e = EventWaitHandleAcl.Create(false, EventResetMode.AutoReset, name, out _, rights);
            Handles.Add(e);
            ThreadPool.RegisterWaitForSingleObject(e, (_, _) => action(), null, Timeout.Infinite, executeOnlyOnce: true);
        }
        catch { } // the installer then closes BS the old way
    }

    private static bool Signal(string name)
    {
        try
        {
            if (!EventWaitHandle.TryOpenExisting(name, out var e)) return false;
            using (e) return e.Set();
        }
        catch { return false; }
    }

    /// <summary>Started by the installer. True if the admin task has taken over and this copy
    /// has to go. The normal autostart would bring up a second copy next to the task.</summary>
    public static bool HandOverToAdminMode()
    {
        if (!StartupManager.ElevatedTaskExists) return false;
        StartupManager.Set(false);
        return !Environment.IsPrivilegedProcess && StartupManager.RunElevatedTask();
    }

    /// <summary>Removes the admin task, which would otherwise start, with the highest rights,
    /// anything put in place of the exe. False if Windows or the user said no.</summary>
    public static bool BeforeUninstall()
    {
        if (!StartupManager.ElevatedTaskExists) return true;
        if (Signal(LeaveAdminEvent)) // no UAC prompt: the running copy has the rights
            for (int i = 0; i < 20; i++)
            {
                Thread.Sleep(250);
                if (!StartupManager.ElevatedTaskExists) return true;
            }
        return StartupManager.RemoveElevatedTask() && !StartupManager.ElevatedTaskExists;
    }
}
