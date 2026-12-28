using System.Runtime.InteropServices;

namespace NAR.Server.Services;

/// <summary>
/// Travail lourd (dessin de l'habillage) sur un fil à part, en priorité minimale : l'antenne passe toujours
/// avant. .NET ignore les priorités de fil sous Linux, d'où l'appel direct au système.
/// </summary>
public static class ArrierePlan
{
    [DllImport("libc", EntryPoint = "setpriority")]
    private static extern int SetPriority(int which, int who, int prio);

    [DllImport("libc", EntryPoint = "gettid")]
    private static extern int GetTid();

    public static Task RunAsync(Action work)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                Lower();
                work();
                done.SetResult();
            }
            catch (OperationCanceledException) { done.TrySetCanceled(); }
            catch (Exception ex) { done.TrySetException(ex); }
        }) { IsBackground = true, Name = "arriere-plan", Priority = ThreadPriority.Lowest };
        thread.Start();
        return done.Task;
    }

    private static void Lower()
    {
        if (!OperatingSystem.IsLinux()) return;
        try { SetPriority(0, GetTid(), 19); }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException) { }
    }
}
