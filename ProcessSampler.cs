using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ProcessLogger;

/// <summary>Потребление одного процесса за последний интервал.</summary>
/// <param name="GpuEngines">Загрузка по движкам GPU (3D, видео и т.д.), в процентах.</param>
public sealed record ProcessSample(
    int Pid, long CreateTime, string Name, double Cpu, long MemoryBytes,
    IReadOnlyDictionary<string, double> GpuEngines);

/// <param name="Elapsed">Время с предыдущего замера; ноль у самого первого.</param>
public sealed record SystemSample(IReadOnlyList<ProcessSample> Processes, TimeSpan Elapsed);

/// <summary>
/// Снимает показатели всех процессов одним системным вызовом. Права администратора не нужны.
/// Не потокобезопасен: вызовы Sample должны идти последовательно.
/// </summary>
public sealed unsafe class ProcessSampler : IDisposable
{
    private const int SystemProcessInformation = 5;
    private const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);
    private static readonly Dictionary<string, double> NoGpu = [];

    private readonly GpuCounter _gpu = new();
    private byte[] _buffer = GC.AllocateUninitializedArray<byte>(1024 * 1024, pinned: true);
    // PID переиспользуются, поэтому процесс определяется парой PID + время запуска.
    private Dictionary<(int Pid, long CreateTime), long> _previousCpuTimes = [];
    private long _previousTimestamp;

    public SystemSample Sample()
    {
        QueryProcesses();
        long now = Stopwatch.GetTimestamp();
        // Время CPU измеряется в тиках по 100 нс, как и TimeSpan.
        var elapsed = _previousTimestamp == 0 ? TimeSpan.Zero : Stopwatch.GetElapsedTime(_previousTimestamp, now);
        double capacity = elapsed.Ticks * (double)Environment.ProcessorCount;
        _previousTimestamp = now;

        var gpu = _gpu.Read();
        var cpuTimes = new Dictionary<(int, long), long>(_previousCpuTimes.Count);
        var processes = new List<ProcessSample>(_previousCpuTimes.Count);

        fixed (byte* start = _buffer)
        {
            byte* entry = start;
            while (true)
            {
                var info = (ProcessInformation*)entry;
                int pid = (int)info->ProcessId;
                long cpuTime = info->UserTime + info->KernelTime;
                var key = (pid, info->CreateTime);
                cpuTimes[key] = cpuTime;

                // Процесс, появившийся между замерами, потратил всё своё время в этом интервале.
                long delta = cpuTime - _previousCpuTimes.GetValueOrDefault(key);
                double cpu = capacity > 0 ? Math.Clamp(delta / capacity * 100, 0, 100) : 0;

                if (pid != 0) // 0 — «Бездействие системы»
                {
                    string name = info->NameBuffer == null
                        ? $"PID {pid}"
                        : new string(info->NameBuffer, 0, info->NameLength / sizeof(char));
                    processes.Add(new ProcessSample(
                        pid, info->CreateTime, name, cpu, info->PrivateWorkingSet,
                        gpu?.GetValueOrDefault(pid) ?? NoGpu));
                }

                if (info->NextEntryOffset == 0) break;
                entry += info->NextEntryOffset;
            }
        }
        _previousCpuTimes = cpuTimes;

        return new SystemSample(processes, elapsed);
    }

    public void Dispose() => _gpu.Dispose();

    private void QueryProcesses()
    {
        while (true)
        {
            // Имена процессов — указатели внутрь буфера, поэтому он выделен закреплённым (pinned).
            int status;
            int needed;
            fixed (byte* p = _buffer)
                status = NtQuerySystemInformation(SystemProcessInformation, p, _buffer.Length, out needed);

            if (status == 0) return;
            if (status != StatusInfoLengthMismatch)
                throw new InvalidOperationException($"NtQuerySystemInformation: 0x{status:X8}");
            _buffer = GC.AllocateUninitializedArray<byte>(needed + 256 * 1024, pinned: true);
        }
    }

    // Начало SYSTEM_PROCESS_INFORMATION для 64-битных систем.
    [StructLayout(LayoutKind.Explicit)]
    private struct ProcessInformation
    {
        [FieldOffset(0)] public uint NextEntryOffset;
        [FieldOffset(8)] public long PrivateWorkingSet;
        [FieldOffset(32)] public long CreateTime;
        [FieldOffset(40)] public long UserTime;
        [FieldOffset(48)] public long KernelTime;
        [FieldOffset(56)] public ushort NameLength;
        [FieldOffset(64)] public char* NameBuffer;
        [FieldOffset(80)] public nint ProcessId;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(int infoClass, byte* buffer, int length, out int returnLength);
}
