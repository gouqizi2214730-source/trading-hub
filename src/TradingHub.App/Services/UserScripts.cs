using Avalonia.Threading;
using TradingHub.Common.Logging;
using TradingHub.Scripting;

namespace TradingHub.App.Services;

/// <summary>
/// Indicadores propios del usuario: compila los .cs de ~/Documents/Trading Hub/Indicadores al arrancar y
/// cada vez que cambian (recarga en caliente), y los suma al catálogo.
/// </summary>
public sealed class UserScripts : IDisposable
{
    public const string Source = "Mis indicadores";
    private readonly IndicatorCatalog _catalog;
    private readonly ScriptCompiler _compiler = new();
    private readonly FileSystemWatcher? _watcher;
    private readonly DispatcherTimer _debounce;
    private readonly SemaphoreSlim _compileGate = new(1, 1);
    private ScriptCompileResult? _loaded;
    private int _pendingAsync;
    private volatile bool _disposed;

    public UserScripts(IndicatorCatalog catalog)
    {
        _catalog = catalog;
        Folder = AppPaths.UserIndicators;
        Directory.CreateDirectory(Folder);
        WriteExampleIfEmpty();
        _debounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _debounce.Tick += (_, _) =>
        {
            _debounce.Stop();
            _ = CompileAllAsync();
        };

        try
        {
            // los .cs y los scripts .kvs
            _watcher = new FileSystemWatcher(Folder) { IncludeSubdirectories = true, EnableRaisingEvents = true };
            _watcher.Filters.Add("*.cs");
            _watcher.Filters.Add("*.kvs");
            _watcher.Changed += (_, _) => Dispatcher.UIThread.Post(Restart);
            _watcher.Created += (_, _) => Dispatcher.UIThread.Post(Restart);
            _watcher.Deleted += (_, _) => Dispatcher.UIThread.Post(Restart);
            _watcher.Renamed += (_, _) => Dispatcher.UIThread.Post(Restart);
        }
        catch (Exception ex)
        {
            this.LogWarn("No se pudo vigilar la carpeta de indicadores: " + ex.Message);
        }
    }

    public string Folder { get; }
    public ScriptCompileResult? LastResult { get; private set; }

    /// <summary>Se dispara después de cada compilación (con éxito o con errores).</summary>
    public event Action<ScriptCompileResult>? Compiled;

    private void Restart()
    {
        _debounce.Stop();
        _debounce.Start();
    }

    private List<string> ListSourceFiles() =>
        !Directory.Exists(Folder)
            ? new List<string>()
            : Directory.EnumerateFiles(Folder, "*.*", SearchOption.AllDirectories)
                .Where(f => f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".kvs", StringComparison.OrdinalIgnoreCase))
                .Where(f => !ScriptCompiler.IsBuildArtifactPath(f))
                .OrderBy(f => f)
                .ToList();

    private void ApplyResult(ScriptCompileResult? res, int fileCount)
    {
        if (_disposed)
        {
            res?.Unload();
            return;
        }

        if (res == null)
        {
            _catalog.RemoveSource(Source);
            var prevEmpty = Interlocked.Exchange(ref _loaded, null);
            prevEmpty?.Unload();
            return;
        }

        LastResult = res;
        if (res.Success && res.Assembly != null)
        {
            _catalog.RemoveSource(Source);
            _catalog.Scan(res.Assembly, Source);
            var prev = Interlocked.Exchange(ref _loaded, res);
            if (prev != null && !ReferenceEquals(prev, res)) prev.Unload();
            this.LogInfo($"Indicadores propios compilados ({fileCount} archivos, {res.Elapsed.TotalMilliseconds:0} ms)");
        }
        else
        {
            foreach (var d in res.Diagnostics.Where(d => d.Severity == "error").Take(20)) this.LogWarn(d.ToString());
        }

        Compiled?.Invoke(res);
    }

    /// <summary>Compila los scripts del usuario en segundo plano sin congelar el hilo de UI y aplica el resultado en la UI.</summary>
    public async Task<ScriptCompileResult?> CompileAllAsync()
    {
        if (_disposed) return LastResult;
        bool entered = false;
        try
        {
            if (!await _compileGate.WaitAsync(0).ConfigureAwait(false))
            {
                Interlocked.Exchange(ref _pendingAsync, 1);
                return LastResult;
            }

            entered = true;
            ScriptCompileResult? last = LastResult;
            do
            {
                Interlocked.Exchange(ref _pendingAsync, 0);
                if (_disposed) break;
                var files = ListSourceFiles();
                if (files.Count == 0)
                {
                    if (!_disposed)
                    {
                        try { await Dispatcher.UIThread.InvokeAsync(() => ApplyResult(null, 0)); }
                        catch (Exception ex) when (ex is TaskCanceledException or OperationCanceledException or ObjectDisposedException) { break; }
                    }

                    last = null;
                    continue;
                }

                ScriptCompileResult? res = null;
                bool retry = false;
                try
                {
                    res = await Task.Run(() => _compiler.Compile(files, "TradingHubUserIndicators")).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    this.LogWarn("No se pudieron leer los indicadores propios: " + ex.Message);
                    retry = true;
                }

                if (_disposed)
                {
                    res?.Unload();
                    break;
                }

                if (retry)
                {
                    try { Dispatcher.UIThread.Post(Restart); }
                    catch { /* shutdown */ }
                    continue;
                }

                if (res != null)
                {
                    last = res;
                    int count = files.Count;
                    try
                    {
                        await Dispatcher.UIThread.InvokeAsync(() => ApplyResult(res, count));
                    }
                    catch (Exception ex) when (ex is TaskCanceledException or OperationCanceledException or ObjectDisposedException)
                    {
                        res.Unload();
                        break;
                    }
                }
            }
            while (Interlocked.Exchange(ref _pendingAsync, 0) != 0 && !_disposed);

            return last;
        }
        catch (Exception ex) when (!_disposed)
        {
            this.LogWarn("Error compilando indicadores propios: " + ex.Message);
            return LastResult;
        }
        catch
        {
            return LastResult;
        }
        finally
        {
            if (entered) _compileGate.Release();
        }
    }

    public ScriptCompileResult? CompileAll()
    {
        if (_disposed) return LastResult;
        _compileGate.Wait();
        try
        {
            if (_disposed) return LastResult;
            var files = ListSourceFiles();
            if (files.Count == 0)
            {
                ApplyResult(null, 0);
                return null;
            }

            ScriptCompileResult res;
            try
            {
                res = _compiler.Compile(files, "TradingHubUserIndicators");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // un archivo a medio guardar o que se movió: se reintenta con el próximo cambio de la carpeta
                this.LogWarn("No se pudieron leer los indicadores propios: " + ex.Message);
                Restart();
                return LastResult;
            }

            ApplyResult(res, files.Count);
            return res;
        }
        finally
        {
            _compileGate.Release();
        }
    }

    /// <summary>
    /// El ejemplo se escribe una sola vez (la primera vez que la carpeta está vacía): si se borra, no vuelve. Una marca
    /// oculta en la carpeta lo recuerda.
    /// </summary>
    private void WriteExampleIfEmpty()
    {
        var mark = Path.Combine(Folder, ".ejemplo-creado");
        if (File.Exists(mark)) return;
        try
        {
            if (!Directory.EnumerateFiles(Folder, "*.cs", SearchOption.AllDirectories).Any())
                File.WriteAllText(Path.Combine(Folder, "EjemploDeltaPorcentual.cs"), ExampleSource);
            File.WriteAllText(mark, "");
            File.SetAttributes(mark, File.GetAttributes(mark) | FileAttributes.Hidden);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // sin ejemplo esta vez
        }
    }

    public const string ExampleSource = """
        // Ejemplo de indicador propio. Guardá cambios y Trading Hub lo recompila solo.
        // La API es la misma que la de ATAS: podés pegar indicadores escritos para ATAS.
        using System.ComponentModel;
        using System.ComponentModel.DataAnnotations;
        using System.Drawing;
        using TradingHub.Indicators;

        [DisplayName("Ejemplo: delta % por vela")]
        [Category("Mis indicadores")]
        public class EjemploDeltaPorcentual : Indicator
        {
            private readonly ValueDataSeries _serie = new("DeltaPct", "Delta %")
            {
                VisualType = VisualMode.Histogram,
            };

            [Display(Name = "Umbral para resaltar (%)", GroupName = "Configuración")]
            public decimal Umbral { get; set; } = 30;

            public EjemploDeltaPorcentual()
            {
                Panel = IndicatorDataProvider.NewPanel;
                DataSeries[0] = _serie;
            }

            protected override void OnCalculate(int bar, decimal value)
            {
                var vela = GetCandle(bar);
                var pct = vela.Volume > 0 ? vela.Delta / vela.Volume * 100 : 0;
                _serie[bar] = pct;
                _serie.Colors[bar] = Math.Abs(pct) >= Umbral
                    ? (pct > 0 ? Color.FromArgb(255, 73, 209, 73) : Color.FromArgb(255, 232, 69, 72))
                    : Color.FromArgb(255, 110, 120, 140);
            }
        }
        """;

    public void Dispose()
    {
        _disposed = true;
        _debounce.Stop();
        _watcher?.Dispose();
        var loaded = Interlocked.Exchange(ref _loaded, null);
        loaded?.Unload();
        // No liberar _compileGate aquí: CompileAllAsync puede seguir en curso en otro hilo y SemaphoreSlim no usa handles SO si no se accede a AvailableWaitHandle
    }
}
