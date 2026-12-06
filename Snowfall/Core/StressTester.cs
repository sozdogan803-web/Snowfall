using System.Numerics;
using ILGPU;
using ILGPU.Runtime;
using ILGPU.Runtime.Cuda;
using ILGPU.Runtime.OpenCL;

namespace Snowfall.Core;

/// <summary>All-core CPU load (SIMD FMA) and best-effort GPU load (ILGPU: CUDA, then OpenCL).</summary>
public sealed class StressTester : IDisposable
{
    private CancellationTokenSource? _cpuCts;
    private CancellationTokenSource? _gpuCts;
    private readonly List<Thread> _cpuThreads = new();
    private Thread? _gpuThread;

    public bool CpuRunning => _cpuCts != null;
    public bool GpuRunning => _gpuCts != null;
    public string GpuStatus { get; private set; } = "Idle";

    /// <summary>Demo mode: only flag the load for the simulator instead of heating the real machine.</summary>
    public bool Simulated { get; init; }

    public void StartCpu()
    {
        lock (_gate) StartCpuLocked();
    }

    private void StartCpuLocked()
    {
        if (_cpuCts != null) return;
        _cpuCts = new CancellationTokenSource();
        if (Simulated) return;
        var token = _cpuCts.Token;
        for (int i = 0; i < Environment.ProcessorCount; i++)
        {
            var t = new Thread(() => Burn(token))
            {
                IsBackground = true,
                Priority = ThreadPriority.BelowNormal, // saturates every core but keeps the UI and fan loop responsive
                Name = $"Snowfall stress {i}",
            };
            _cpuThreads.Add(t);
            t.Start();
        }
    }

    private static void Burn(CancellationToken token)
    {
        var a = new Vector<double>(1.000001);
        var b = new Vector<double>(0.999999);
        var x0 = new Vector<double>(1.1);
        var x1 = new Vector<double>(1.2);
        var x2 = new Vector<double>(1.3);
        var x3 = new Vector<double>(1.4);
        while (!token.IsCancellationRequested)
        {
            for (int i = 0; i < 200_000; i++)
            {
                x0 = x0 * a + b; x1 = x1 * b + a;
                x2 = x2 * a + b; x3 = x3 * b + a;
                x0 = x0 * b - a; x1 = x1 * a - b;
                x2 = x2 * b - a; x3 = x3 * a - b;
            }
        }
        GC.KeepAlive(x0 + x1 + x2 + x3);
    }

    // Start/stop are locked: a lab's cleanup and the assistant's stop_lab can stop at the same moment.
    private readonly object _gate = new();

    public void StopCpu()
    {
        lock (_gate)
        {
            _cpuCts?.Cancel();
            foreach (var t in _cpuThreads) t.Join(2000);
            _cpuThreads.Clear();
            _cpuCts = null;
        }
    }

    public void StartGpu()
    {
        lock (_gate) StartGpuLocked();
    }

    private void StartGpuLocked()
    {
        if (_gpuCts != null) return;
        _gpuCts = new CancellationTokenSource();
        if (Simulated)
        {
            GpuStatus = "Simulated GPU load";
            return;
        }
        var token = _gpuCts.Token;
        GpuStatus = "Starting…";
        _gpuThread = new Thread(() => GpuLoop(token)) { IsBackground = true, Name = "Snowfall GPU stress" };
        _gpuThread.Start();
    }

    private static void Kernel(Index1D i, ArrayView<float> data, int iters)
    {
        float a = data[i] + i * 1e-7f;
        float b = 1.0001f;
        float c = 0.9999f;
        for (int k = 0; k < iters; k++)
        {
            a = a * b + c;
            b = b * c + 0.00001f;
            c = c * a - 0.00002f;
        }
        data[i] = a + b + c;
    }

    private void GpuLoop(CancellationToken token)
    {
        try
        {
            using var ctx = Context.Create(b => b.Cuda().OpenCL());
            Accelerator? acc = null;
            Action<Index1D, ArrayView<float>, int>? kernel = null;
            foreach (var dev in ctx.Devices.Where(d => d.AcceleratorType != AcceleratorType.CPU)
                                           .OrderBy(d => d.AcceleratorType == AcceleratorType.Cuda ? 0 : 1)
                                           .ThenByDescending(d => d.MemorySize))
            {
                try
                {
                    acc = dev.CreateAccelerator(ctx);
                    kernel = acc.LoadAutoGroupedStreamKernel<Index1D, ArrayView<float>, int>(Kernel);
                    using var probe = acc.Allocate1D<float>(1024);
                    kernel((int)probe.Length, probe.View, 16);
                    acc.Synchronize();
                    break;
                }
                catch
                {
                    acc?.Dispose();
                    acc = null;
                    kernel = null;
                }
            }
            if (acc == null || kernel == null)
            {
                GpuStatus = "No usable GPU compute backend (CUDA/OpenCL)";
                return;
            }

            using (acc)
            {
                GpuStatus = $"Running on {acc.Name}";
                using var buf = acc.Allocate1D<float>(1 << 22);
                int iters = 2000;
                var sw = new System.Diagnostics.Stopwatch();
                while (!token.IsCancellationRequested)
                {
                    sw.Restart();
                    kernel((int)buf.Length, buf.View, iters);
                    acc.Synchronize();
                    // Keep each launch around 40 ms: long enough to saturate, far below the 2 s driver watchdog.
                    var ms = sw.Elapsed.TotalMilliseconds;
                    if (ms < 30) iters = Math.Min(iters * 2, 1 << 20);
                    else if (ms > 60) iters = Math.Max(iters / 2, 64);
                }
            }
            GpuStatus = "Idle";
        }
        catch (Exception ex)
        {
            GpuStatus = "GPU stress unavailable: " + ex.Message;
        }
    }

    public void StopGpu()
    {
        lock (_gate)
        {
            _gpuCts?.Cancel();
            _gpuThread?.Join(5000);
            _gpuThread = null;
            _gpuCts = null;
            if (Simulated) GpuStatus = "Idle";
        }
    }

    public void StopAll()
    {
        StopCpu();
        StopGpu();
    }

    public void Dispose() => StopAll();
}
