using System.Diagnostics;
using System.Runtime.InteropServices;

namespace RemoteDesktopWin;

/// <summary>
/// Sees that Windows gives the app an ordinary program's share of the
/// processor, the disk and memory, whatever started it.
///
/// An elevated app is started at sign-in by a scheduled task (see
/// MainWindow.ApplyStartupRegistration), and Task Scheduler runs a task at
/// its own priority 7 unless told otherwise: below normal for the processor,
/// low for the disk, and memory that is the first to be taken back. A copy
/// the app starts, such as the one an update leaves running, takes after it.
/// With processor to spare nothing shows. With every core busy on ordinary
/// programs a below-normal thread runs only when Windows rescues it from
/// starving, and .NET's waits make that far worse than it sounds: before a
/// thread sleeps on a lock or an event it offers the processor to others a
/// dozen times, each offer gives away the turn it was rescued for, and the
/// next is seconds off. On 2026-12-09, beside a load test of 200 busy
/// processes, the watchdog's wait of one second took 32 s every time for an
/// hour and a half. The relay dropped the PC for not answering, the PC was
/// too slow saying hello to be let back in, a phone that asked for the
/// screen got no picture, and the copy that saves the app's memory, as slow
/// as the app, held all of it still for 27 minutes. At normal priority the
/// same waits took their second.
///
/// Only ever raises: a priority somebody set higher on purpose is left alone.
/// </summary>
internal static class OwnPriority
{
    /// <summary>The disk priority of an ordinary program (IoPriorityNormal).</summary>
    internal const int NormalDisk = 2;
    /// <summary>The memory priority of an ordinary program (MEMORY_PRIORITY_NORMAL).</summary>
    internal const int NormalMemory = 5;

    /// <summary>Where this process stands. Disk and memory are -1 if Windows would not say.</summary>
    internal readonly record struct Standing(ProcessPriorityClass Processor, int Disk, int Memory);

    /// <summary>
    /// Raises whatever is below an ordinary program's. Never throws.
    /// </summary>
    /// <returns>A line for the log saying what was found and done, or null if
    /// nothing was below normal.</returns>
    internal static string? Restore()
    {
        try
        {
            var before = Read();
            bool processor = before.Processor is ProcessPriorityClass.BelowNormal or ProcessPriorityClass.Idle;
            bool disk = before.Disk >= 0 && before.Disk < NormalDisk;
            bool memory = before.Memory >= 0 && before.Memory < NormalMemory;
            if (!processor && !disk && !memory) return null;

            Set(new Standing(
                processor ? ProcessPriorityClass.Normal : before.Processor,
                disk ? NormalDisk : before.Disk,
                memory ? NormalMemory : before.Memory));
            var after = Read();
            bool raised = after.Processor is not (ProcessPriorityClass.BelowNormal or ProcessPriorityClass.Idle) &&
                (after.Disk < 0 || after.Disk >= NormalDisk) && (after.Memory < 0 || after.Memory >= NormalMemory);
            return $"Windows started the app at a low priority ({Describe(before)}), as it does what Task Scheduler starts. " +
                (raised ? "Now normal." : $"Raising it left {Describe(after)}.");
        }
        catch (Exception ex)
        {
            return "Couldn't check the app's priority: " + ex.Message;
        }
    }

    internal static Standing Read()
    {
        using var self = Process.GetCurrentProcess();
        int disk = NtQueryInformationProcess(self.Handle, ProcessIoPriority, out int io, sizeof(int), out _) == 0 ? io : -1;
        int memory = GetProcessInformation(self.Handle, ProcessMemoryPriority, out int page, sizeof(int)) ? page : -1;
        return new Standing(self.PriorityClass, disk, memory);
    }

    /// <summary>Sets all three; a part given as -1 is left as it is. Lowering is for a test.</summary>
    internal static void Set(Standing standing)
    {
        using var self = Process.GetCurrentProcess();
        self.PriorityClass = standing.Processor;
        int disk = standing.Disk, memory = standing.Memory;
        if (disk >= 0) NtSetInformationProcess(self.Handle, ProcessIoPriority, ref disk, sizeof(int));
        if (memory >= 0) SetProcessInformation(self.Handle, ProcessMemoryPriority, ref memory, sizeof(int));
    }

    private static string Describe(Standing standing)
    {
        string processor = standing.Processor switch
        {
            ProcessPriorityClass.Idle => "lowest",
            ProcessPriorityClass.BelowNormal => "below normal",
            ProcessPriorityClass.Normal => "normal",
            ProcessPriorityClass.AboveNormal => "above normal",
            ProcessPriorityClass.High => "high",
            _ => standing.Processor.ToString(),
        };
        string disk = standing.Disk switch { < 0 => "unknown", 0 => "very low", 1 => "low", NormalDisk => "normal", _ => "high" };
        string memory = standing.Memory < 0 ? "unknown" : $"{standing.Memory} of {NormalMemory}";
        return $"processor {processor}, disk {disk}, memory {memory}";
    }

    // PROCESSINFOCLASS.ProcessIoPriority. Windows documents no call that sets a
    // whole process's disk priority back to normal: the background mode of
    // SetPriorityClass only ends a mode the process itself began.
    private const int ProcessIoPriority = 33;
    // PROCESS_INFORMATION_CLASS.ProcessMemoryPriority, a MEMORY_PRIORITY_INFORMATION of one ULONG.
    private const int ProcessMemoryPriority = 0;

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(IntPtr process, int infoClass, out int value, int length, out int returned);

    [DllImport("ntdll.dll")]
    private static extern int NtSetInformationProcess(IntPtr process, int infoClass, ref int value, int length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessInformation(IntPtr process, int infoClass, out int value, int length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessInformation(IntPtr process, int infoClass, ref int value, int length);
}
