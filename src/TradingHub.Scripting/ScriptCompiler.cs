using System.Reflection;
using System.Runtime.Loader;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace TradingHub.Scripting;

/// <summary>Un error o advertencia de compilación.</summary>
public sealed record ScriptDiagnostic(string File, int Line, int Column, string Severity, string Id, string Message)
{
    public override string ToString() => $"{Path.GetFileName(File)}({Line},{Column}): {Severity} {Id}: {Message}";
}

public sealed class ScriptCompileResult
{
    private Assembly? _assembly;
    private AssemblyLoadContext? _loadContext;

    public bool Success { get; init; }

    public Assembly? Assembly
    {
        get => _assembly;
        init => _assembly = value;
    }

    public AssemblyLoadContext? LoadContext
    {
        get => _loadContext;
        init => _loadContext = value;
    }

    public WeakReference? ContextRef { get; init; }
    public IReadOnlyList<ScriptDiagnostic> Diagnostics { get; init; } = Array.Empty<ScriptDiagnostic>();
    public TimeSpan Elapsed { get; init; }

    /// <summary>Descarga el AssemblyLoadContext coleccionable y suelta las referencias al ensamblado compilado.</summary>
    public void Unload()
    {
        var alc = Interlocked.Exchange(ref _loadContext, null);
        _assembly = null;
        if (alc is { IsCollectible: true })
        {
            try { alc.Unload(); }
            catch { /* ya descargado */ }
        }
    }
}

/// <summary>
/// Compila indicadores en C# en tiempo de ejecución (Roslyn), igual que ATAS compila los suyos.
/// Acepta código escrito para ATAS: traduce sus namespaces (ATAS.Indicators, OFT.Rendering...)
/// a los de Trading Hub, que tienen la misma API.
/// </summary>
public sealed class ScriptCompiler
{
    private static readonly (Regex Pattern, string Replacement)[] NamespaceMap =
    {
        (new Regex(@"\bATAS\.Indicators\.Technical\b"), "TradingHub.Indicators.Technical"),
        (new Regex(@"\bATAS\.Indicators\.Drawing\b"), "TradingHub.Indicators.Drawing"),
        (new Regex(@"\bATAS\.Indicators\b"), "TradingHub.Indicators"),
        (new Regex(@"\bATAS\.DataFeedsCore\b"), "TradingHub.Trading"),
        (new Regex(@"\bOFT\.Localization\b"), "TradingHub.Localization"),
        (new Regex(@"\bOFT\.Attributes\.Editors\b"), "TradingHub.Attributes.Editors"),
        (new Regex(@"\bOFT\.Attributes\b"), "TradingHub.Attributes"),
        (new Regex(@"\bOFT\.Rendering\.Context\.GDIPlus\b"), "TradingHub.Rendering.Context"),
        (new Regex(@"\bOFT\.Rendering\.Settings\b"), "TradingHub.Rendering.Settings"),
        (new Regex(@"\bOFT\.Rendering\.Tools\b"), "TradingHub.Rendering.Tools"),
        (new Regex(@"\bOFT\.Rendering\.Control\b"), "TradingHub.Rendering.Control"),
        (new Regex(@"\bOFT\.Rendering\.Context\b"), "TradingHub.Rendering.Context"),
        (new Regex(@"\bOFT\.Rendering\b"), "TradingHub.Rendering"),
        (new Regex(@"\bUtils\.Common\.Logging\b"), "TradingHub.Common.Logging"),
        (new Regex(@"\bUtils\.Common\.Collections\b"), "TradingHub.Common.Collections"),
        (new Regex(@"\bUtils\.Common\b"), "TradingHub.Common"),
    };

    private const string GlobalUsings = """
        global using System;
        global using System.Collections.Generic;
        global using System.Linq;
        global using CrossColor = System.Drawing.Color;
        global using CrossColors = System.Drawing.Color;
        global using CrossKey = Avalonia.Input.Key;
        global using CrossKeyEventArgs = Avalonia.Input.KeyEventArgs;
        global using CrossSolidBrush = TradingHub.Common.UniversalSolidBrush;
        global using CrossPen = TradingHub.Common.UniversalPen;
        global using CrossPens = TradingHub.Common.UniversalPens;
        """;

    /// <summary>Adapta el código escrito para ATAS a los namespaces de Trading Hub.</summary>
    public static string Preprocess(string source)
    {
        foreach (var (p, r) in NamespaceMap) source = p.Replace(source, r);
        return source;
    }

    private static readonly object RefLock = new();
    private static readonly Dictionary<string, MetadataReference> CachedRefs = new(StringComparer.OrdinalIgnoreCase);
    private static MetadataReference[]? CachedRefArray;
    private static bool TpaInitialized;

    /// <summary>True si la ruta pertenece a una carpeta de compilación (bin/ u obj/), tanto en Windows como en POSIX.</summary>
    public static bool IsBuildArtifactPath(string path) =>
        path.Contains("/bin/", StringComparison.OrdinalIgnoreCase)
        || path.Contains("\\bin\\", StringComparison.OrdinalIgnoreCase)
        || path.Contains("/obj/", StringComparison.OrdinalIgnoreCase)
        || path.Contains("\\obj\\", StringComparison.OrdinalIgnoreCase);

    private static bool IsBlockedReference(string fileName) =>
        fileName.Equals("TradingHub.dll", StringComparison.OrdinalIgnoreCase)
        || fileName.Equals("TradingHub.App.dll", StringComparison.OrdinalIgnoreCase)
        || fileName.Equals("TradingHub.Tests.dll", StringComparison.OrdinalIgnoreCase)
        || fileName.Equals("TradingHub.UiSnapshot.dll", StringComparison.OrdinalIgnoreCase);

    private static IReadOnlyList<MetadataReference> BuildReferences()
    {
        lock (RefLock)
        {
            bool changed = false;
            if (!TpaInitialized)
            {
                TpaInitialized = true;
                if (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") is string tpa)
                {
                    foreach (var path in tpa.Split(Path.PathSeparator))
                    {
                        if (path.Length == 0 || !File.Exists(path)) continue;
                        string fileName = Path.GetFileName(path);
                        if (IsBlockedReference(fileName) || CachedRefs.ContainsKey(fileName)) continue;
                        CachedRefs[fileName] = MetadataReference.CreateFromFile(path);
                        changed = true;
                    }
                }
            }

            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (asm.IsDynamic || asm.IsCollectible || string.IsNullOrEmpty(asm.Location)) continue;
                string fileName = Path.GetFileName(asm.Location);
                if (IsBlockedReference(fileName) || CachedRefs.ContainsKey(fileName)) continue;
                if (!File.Exists(asm.Location)) continue;
                CachedRefs[fileName] = MetadataReference.CreateFromFile(asm.Location);
                changed = true;
            }

            if (changed || CachedRefArray == null)
                CachedRefArray = CachedRefs.Values.ToArray();
            return CachedRefArray;
        }
    }

    /// <summary>Compila archivos .cs en un ensamblado cargado en memoria (descargable).</summary>
    public ScriptCompileResult Compile(IReadOnlyList<string> files, string assemblyName)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var parse = new CSharpParseOptions(LanguageVersion.Latest, preprocessorSymbols: new[] { "CROSS_PLATFORM", "TRADINGHUB" });
        var trees = new List<SyntaxTree> { CSharpSyntaxTree.ParseText(GlobalUsings, parse, path: "GlobalUsings.g.cs", encoding: System.Text.Encoding.UTF8) };
        var kvsErrors = new List<ScriptDiagnostic>();
        foreach (var f in files)
        {
            string source;
            try
            {
                source = File.ReadAllText(f);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                continue; // se borró entre que se listó la carpeta y se leyó: queda afuera (quien vigila la carpeta vuelve a compilar)
            }

            // scripts KVS: se traducen a C# (los errores de C# vuelven con la línea del .kvs)
            if (f.EndsWith(".kvs", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    source = KvsTranslator.Translate(source, Path.GetFileNameWithoutExtension(f), f);
                }
                catch (KvsTranslator.KvsException ex)
                {
                    kvsErrors.Add(new ScriptDiagnostic(f, ex.Line, 1, "error", "KVS", ex.Message));
                    continue;
                }
            }

            var text = Preprocess(source);
            trees.Add(CSharpSyntaxTree.ParseText(text, parse, path: f, encoding: System.Text.Encoding.UTF8));
        }

        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
            optimizationLevel: OptimizationLevel.Release,
            nullableContextOptions: NullableContextOptions.Annotations,
            allowUnsafe: false);
        var compilation = CSharpCompilation.Create(assemblyName + "_" + Guid.NewGuid().ToString("N")[..8], trees, BuildReferences(), options);

        using var pe = new MemoryStream();
        using var pdb = new MemoryStream();
        var emit = compilation.Emit(pe, pdb);
        var diags = emit.Diagnostics
            .Where(d => d.Severity == DiagnosticSeverity.Error || (d.Severity == DiagnosticSeverity.Warning && !IgnoredWarnings.Contains(d.Id)))
            .Select(d =>
            {
                var span = d.Location.GetMappedLineSpan(); // con #line (scripts KVS): la línea del .kvs
                return new ScriptDiagnostic(span.Path ?? "", span.StartLinePosition.Line + 1, span.StartLinePosition.Character + 1,
                    d.Severity == DiagnosticSeverity.Error ? "error" : "advertencia", d.Id, d.GetMessage(TradingHub.Common.UiCulture.Current));
            })
            .ToList();
        diags.InsertRange(0, kvsErrors);

        if (!emit.Success || kvsErrors.Count > 0)
            return new ScriptCompileResult { Success = false, Diagnostics = diags, Elapsed = sw.Elapsed };

        pe.Position = 0;
        pdb.Position = 0;
        var alc = new AssemblyLoadContext(assemblyName, isCollectible: true);
        var asm = alc.LoadFromStream(pe, pdb);
        return new ScriptCompileResult
        {
            Success = true,
            Assembly = asm,
            LoadContext = alc,
            ContextRef = new WeakReference(alc),
            Diagnostics = diags,
            Elapsed = sw.Elapsed,
        };
    }

    private static readonly HashSet<string> IgnoredWarnings = new()
    {
        "CS0168", "CS0219", "CS0414", "CS0649", "CS0169", "CS0067", "CS0618", "CS0612", "CS8632", "CS1998", "CS4014", "CS0162", "CS0108", "CS0114",
    };
}
