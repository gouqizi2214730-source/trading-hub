using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using TradingHub.Common.Logging;

namespace TradingHub.App.Services.Workbench;

public sealed class FlowMapSidecar : IDisposable
{
    private readonly AppServices _svc;
    private readonly object _startSync = new();
    private readonly object _logSync = new();
    private Process? _proc;
    private StreamWriter? _logWriter;
    private Task<bool>? _bootTask;
    private CancellationTokenSource _disposeCts = new();
    private nint _jobHandle;
    private volatile bool _disposed;
    private readonly HttpClient _probe = new(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(2) };

    public FlowMapSidecar(AppServices svc) => _svc = svc;

    public static string Dir => Environment.GetEnvironmentVariable("TRADINGHUB_FLOWMAP_DIR") is { Length: > 0 } d ? d : Path.Combine(AppContext.BaseDirectory, "flowmap");

    public static string? Python
    {
        get
        {
            foreach (var p in new[] { Path.Combine(Dir, "pyruntime", "python.exe"), Path.Combine(Dir, "pyruntime", "bin", "python3") })
                if (File.Exists(p)) return p;
            return null;
        }
    }

    public bool Available => Python != null;
    public int Port { get; private set; }
    public string BaseUrl => "http" + "://127.0.0.1:" + Port;
    public string? LastError { get; private set; }
    public bool Running
    {
        get
        {
            var p = Volatile.Read(ref _proc);
            if (p == null) return false;
            try { return !p.HasExited; }
            catch (ObjectDisposedException) { return false; }
            catch (InvalidOperationException) { return false; }
        }
    }

    public TimeSpan IdleTimeout { get; set; } = TimeSpan.FromMinutes(15);
    public DateTime LastActivityUtc { get; private set; } = DateTime.UtcNow;

    public void Touch() => LastActivityUtc = DateTime.UtcNow;

    public bool ReclaimIfIdle()
    {
        if (!Running || IdleTimeout <= TimeSpan.Zero) return false;
        if (DateTime.UtcNow - LastActivityUtc < IdleTimeout) return false;
        this.LogInfo("Motor del mapa de calor detenido por inactividad para liberar recursos.");
        Stop();
        return true;
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    /// <summary>
    /// Asegura que el sidecar esté arrancado. El arranque corre desacoplado del <paramref name="ct"/> del pedido HTTP:
    /// si un pedido cancela tras 4 s, el sidecar NO se mata ni se reinicia — sigue arrancando y queda listo para el siguiente.
    /// </summary>
    public async Task<bool> EnsureAsync(CancellationToken ct)
    {
        Touch();
        if (_disposed) return false;
        if (Running && await HealthyAsync().ConfigureAwait(false)) return true;

        Task<bool> boot;
        lock (_startSync)
        {
            if (_disposed) return false;
            if (_bootTask == null || _bootTask.IsCompleted)
                _bootTask = BootCoreAsync(_disposeCts.Token);
            boot = _bootTask;
        }

        return await boot.WaitAsync(ct).ConfigureAwait(false);
    }

    private async Task<bool> BootCoreAsync(CancellationToken ct)
    {
        try
        {
            if (Running && await HealthyAsync().ConfigureAwait(false)) return true;
            var py = Python;
            if (py == null)
            {
                LastError = "Esta instalación no trae el motor del mapa de calor";
                return false;
            }

            Stop();
            Port = FreePort();
            var data = Path.Combine(DataLocation.Root, "Workbench", "flowmap");
            Directory.CreateDirectory(data);
            var psi = new ProcessStartInfo(py, "-m flowmap_server")
            {
                WorkingDirectory = data,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.Environment["FLOWMAP_HOST"] = "127.0.0.1";
            psi.Environment["FLOWMAP_PORT"] = Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
            psi.Environment["FLOWMAP_DATA_DIR"] = data;
            psi.Environment["VPFM_WB_DIR"] = WorkbenchServer.WbDir;
            psi.Environment["FLOWMAP_USE_KVP_BRIDGE"] = "1";
            psi.Environment["PYTHONUTF8"] = "1";
            psi.Environment["PYTHONIOENCODING"] = "utf-8";
            var s = _svc.Settings;
            if (s.ProxyMode == NetworkProxy.Manual && NetworkProxy.Normalize(s.ProxyAddress) is { } proxy)
                foreach (var k in new[] { "http_proxy", "https_proxy", "HTTP_PROXY", "HTTPS_PROXY", "ws_proxy", "wss_proxy" })
                    psi.Environment[k] = proxy;
            psi.Environment["no_proxy"] = "localhost,127.0.0.1,::1";
            var log = Path.Combine(data, "flowmap-server.log");
            var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            lock (_logSync)
            {
                _logWriter?.Dispose();
                _logWriter = new StreamWriter(log, append: false) { AutoFlush = true };
            }

            void WriteLog(string? line)
            {
                if (line == null) return;
                lock (_logSync)
                {
                    try { _logWriter?.WriteLine(line); }
                    catch { /* stream closed during shutdown */ }
                }
            }

            proc.OutputDataReceived += (_, e) => WriteLog(e.Data);
            proc.ErrorDataReceived += (_, e) => WriteLog(e.Data);
            proc.Start();
            bool abortedAfterStart = false;
            lock (_startSync)
            {
                if (_disposed)
                {
                    abortedAfterStart = true;
                }
                else
                {
                    AttachToWindowsJobLocked(proc);
                    Volatile.Write(ref _proc, proc);
                }
            }

            if (abortedAfterStart)
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                try { proc.Dispose(); } catch { }
                return false;
            }

            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            Touch();
            this.LogInfo($"Motor del mapa de calor arrancando en {BaseUrl}");
            for (int i = 0; i < 180 && !ct.IsCancellationRequested; i++)
            {
                if (proc.HasExited)
                {
                    LastError = $"El motor del mapa de calor se cerró al arrancar (código {proc.ExitCode}; ver {log})";
                    Stop();
                    return false;
                }

                if (await HealthyAsync().ConfigureAwait(false))
                {
                    LastError = null;
                    Touch();
                    return true;
                }

                await Task.Delay(500, ct).ConfigureAwait(false);
            }

            LastError = "El motor del mapa de calor no respondió a tiempo";
            Stop();
            return false;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            return false;
        }
    }

    private async Task<bool> HealthyAsync()
    {
        if (Port == 0) return false;
        try
        {
            using var r = await _probe.GetAsync(BaseUrl + "/api/health").ConfigureAwait(false);
            return r.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    private void Stop()
    {
        var p = Interlocked.Exchange(ref _proc, null);
        if (p != null)
        {
            try
            {
                if (!p.HasExited)
                {
                    p.Kill(entireProcessTree: true);
                    p.WaitForExit(1500);
                }
            }
            catch
            {
            }
            finally
            {
                p.Dispose();
            }
        }

        lock (_logSync)
        {
            try { _logWriter?.Dispose(); } catch { }
            _logWriter = null;
        }
    }

    public void Dispose()
    {
        lock (_startSync)
        {
            if (_disposed) return;
            _disposed = true;
            try { _disposeCts.Cancel(); } catch { }
            CloseWindowsJobLocked();
        }

        Stop();
        _probe.Dispose();
    }

    // ---- Windows Job Object (kill-on-close so crashed KVP never orphans Python sidecar)
    private void AttachToWindowsJobLocked(Process proc)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            if (_jobHandle == 0)
            {
                nint job = CreateJobObjectW(0, null);
                if (job == 0) return;
                var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
                {
                    BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION { LimitFlags = 0x2000 /* JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE */ }
                };
                int len = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
                if (!SetInformationJobObject(job, 9 /* JobObjectExtendedLimitInformation */, ref info, (uint)len))
                {
                    CloseHandle(job);
                    return;
                }

                _jobHandle = job;
            }

            AssignProcessToJobObject(_jobHandle, proc.Handle);
        }
        catch
        {
            // best effort on restricted environments
        }
    }

    private void CloseWindowsJobLocked()
    {
        nint job = Interlocked.Exchange(ref _jobHandle, 0);
        if (job != 0)
        {
            try { CloseHandle(job); } catch { }
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateJobObjectW(nint lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(nint hJob, int infoClass, ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION lpJobObjectInfo, uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(nint hJob, nint hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint hObject);

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }
}
