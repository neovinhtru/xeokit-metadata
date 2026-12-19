using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace XeokitMetadata {

  public class ConversionResult {
    public string InputPath { get; set; }
    public string OutputPath { get; set; }
    public bool Success { get; set; }
    public string Error { get; set; }
    public TimeSpan Duration { get; set; }
    public long MemoryUsedMb { get; set; }
    public ConversionEngine Engine { get; set; }
  }

  public enum ConversionEngine {
    /// <summary>Fast engine, xbim as fallback.</summary>
    Auto,
    Fast,
    Xbim
  }

  /// <summary>
  ///   Handles concurrent IFC-to-JSON conversions with controlled parallelism.
  ///   Uses SemaphoreSlim to limit the number of simultaneous conversions,
  ///   preventing excessive memory usage on the server.
  /// </summary>
  public class ConversionService {
    private readonly int _maxConcurrent;
    private readonly bool _useStreaming;
    private readonly ConversionEngine _engine;
    private readonly int _threadsPerConversion;

    /// <param name="maxConcurrent">
    ///   Maximum number of files to convert simultaneously (batch mode).
    /// </param>
    /// <param name="useStreaming">
    ///   xbim engine only: if true, uses the streaming JSON serializer.
    /// </param>
    /// <param name="engine">
    ///   Auto (default): fast engine, falls back to xbim if the file is not
    ///   supported by it. Fast / Xbim: force one engine.
    /// </param>
    /// <param name="threads">
    ///   Worker threads per conversion for the fast engine; &lt;= 0 splits the
    ///   CPU cores between the concurrent conversions.
    /// </param>
    public ConversionService(
      int maxConcurrent = 2,
      bool useStreaming = true,
      ConversionEngine engine = ConversionEngine.Auto,
      int threads = 0) {
      _maxConcurrent = Math.Max(1, maxConcurrent);
      _useStreaming = useStreaming;
      _engine = engine;
      _threadsPerConversion = threads > 0
        ? threads
        : Math.Max(1, Environment.ProcessorCount / _maxConcurrent);
    }

    /// <summary>
    ///   Converts a single IFC file to metadata JSON.
    /// </summary>
    public ConversionResult ConvertSingle(string ifcPath, string jsonPath) {
      var stopwatch = Stopwatch.StartNew();

      try {
        if (!File.Exists(ifcPath)) {
          return new ConversionResult {
            InputPath = ifcPath,
            OutputPath = jsonPath,
            Success = false,
            Error = $"IFC file not found: {ifcPath}"
          };
        }

        // Ensure output directory exists
        var outputDir = Path.GetDirectoryName(jsonPath);
        if (!string.IsNullOrEmpty(outputDir) && !Directory.Exists(outputDir)) {
          Directory.CreateDirectory(outputDir);
        }

        // Validate first. A damaged file (zero-filled tail, truncated) fails
        // here in a few ms for every engine, instead of xbim spinning on it
        // for many minutes. The output is then the JSON literal null, so
        // callers always get a file; the result still reports the failure.
        try {
          IfcFileIntegrity.Check(ifcPath);
        } catch (IfcFileCorruptException ex) {
          File.WriteAllText(jsonPath, "null");
          stopwatch.Stop();
          return new ConversionResult {
            InputPath = ifcPath,
            OutputPath = jsonPath,
            Success = false,
            Error = ex.Message,
            Duration = stopwatch.Elapsed
          };
        }

        var engineUsed = ConversionEngine.Fast;
        var converted = false;

        if (_engine != ConversionEngine.Xbim) {
          try {
            FastIfcConverter.Convert(ifcPath, jsonPath, _threadsPerConversion);
            converted = true;
          } catch (Exception raw) when (_engine == ConversionEngine.Auto
                                        && Unwrap(raw) is not IfcFileCorruptException) {
            var ex = Unwrap(raw);
            Console.WriteLine(
              $"Fast engine could not convert {Path.GetFileName(ifcPath)} " +
              $"({ex.GetType().Name}: {ex.Message}); falling back to xbim.");
          }
        }

        if (!converted) {
          engineUsed = ConversionEngine.Xbim;
          ConvertWithXbim(ifcPath, jsonPath);
        }

        stopwatch.Stop();
        using var process = Process.GetCurrentProcess();

        return new ConversionResult {
          InputPath = ifcPath,
          OutputPath = jsonPath,
          Success = true,
          Duration = stopwatch.Elapsed,
          // PeakWorkingSet64 is 0 on macOS; fall back to the current working set there.
          MemoryUsedMb = Math.Max(process.PeakWorkingSet64, process.WorkingSet64) / (1024 * 1024),
          Engine = engineUsed
        };
      } catch (Exception ex) {
        stopwatch.Stop();
        return new ConversionResult {
          InputPath = ifcPath,
          OutputPath = jsonPath,
          Success = false,
          Error = Unwrap(ex).Message,
          Duration = stopwatch.Elapsed
        };
      }
    }

    /// <summary>
    ///   Parallel loops wrap failures in AggregateException ("One or more
    ///   errors occurred"): report the actual cause.
    /// </summary>
    private static Exception Unwrap(Exception ex) {
      while (ex is AggregateException ae && ae.InnerExceptions.Count == 1) {
        ex = ae.InnerExceptions[0];
      }
      return ex;
    }

    private void ConvertWithXbim(string ifcPath, string jsonPath) {
      var metaModel = MetaModel.fromIfc(ifcPath);

      if (_useStreaming) {
        metaModel.toJsonStreaming(jsonPath);
      } else {
        metaModel.toJson(jsonPath);
      }

      // Reclaim xbim memory promptly (matters in batch mode).
      metaModel = default;
      GC.Collect();
      GC.WaitForPendingFinalizers();
    }

    /// <summary>
    ///   Converts multiple IFC files concurrently with controlled parallelism.
    /// </summary>
    /// <param name="ifcFiles">Dictionary of IFC path → output JSON path.</param>
    /// <param name="progress">Optional progress callback (completed count).</param>
    /// <param name="cancellationToken">Optional cancellation token.</param>
    /// <returns>List of conversion results.</returns>
    public async Task<List<ConversionResult>> ConvertBatchAsync(
      Dictionary<string, string> ifcFiles,
      IProgress<int> progress = null,
      CancellationToken cancellationToken = default) {

      var results = new List<ConversionResult>();
      var completedCount = 0;
      var totalFiles = ifcFiles.Count;

      Console.WriteLine(
        $"Starting batch conversion: {totalFiles} files, max {_maxConcurrent} concurrent");

      using var semaphore = new SemaphoreSlim(_maxConcurrent, _maxConcurrent);

      var tasks = ifcFiles.Select(async entry => {
        var ifcPath = entry.Key;
        var jsonPath = entry.Value;

        await semaphore.WaitAsync(cancellationToken);
        try {
          var result = await Task.Run(() => {
            Console.WriteLine(
              $"[{Interlocked.Increment(ref completedCount)}/{totalFiles}] " +
              $"Converting: {Path.GetFileName(ifcPath)}");
            return ConvertSingle(ifcPath, jsonPath);
          }, cancellationToken);

          lock (results) { results.Add(result); }

          progress?.Report(completedCount);

          if (result.Success) {
            Console.WriteLine(
              $"  ✓ Done: {Path.GetFileName(ifcPath)} " +
              $"({result.Duration.TotalSeconds:F1}s, {result.Engine}, " +
              $"{result.MemoryUsedMb} MB)");
          } else {
            Console.WriteLine(
              $"  ✗ Failed: {Path.GetFileName(ifcPath)} - {result.Error}");
          }
        } finally {
          semaphore.Release();
        }
      });

      await Task.WhenAll(tasks);

      Console.WriteLine(
        $"Batch complete: {results.Count(r => r.Success)}/{totalFiles} succeeded");

      return results;
    }

    /// <summary>
    ///   Scans a directory for IFC files and builds the conversion map.
    /// </summary>
    /// <param name="inputDir">Directory containing IFC files.</param>
    /// <param name="outputDir">Directory for output JSON files.</param>
    /// <param name="recursive">Whether to scan subdirectories.</param>
    public static Dictionary<string, string> BuildConversionMap(
      string inputDir,
      string outputDir,
      bool recursive = false) {

      var searchOption = recursive
        ? SearchOption.AllDirectories
        : SearchOption.TopDirectoryOnly;

      var ifcFiles = Directory.GetFiles(inputDir, "*.ifc", searchOption);

      if (!Directory.Exists(outputDir)) {
        Directory.CreateDirectory(outputDir);
      }

      return ifcFiles.ToDictionary(
        f => f,
        f => Path.Combine(
          outputDir,
          Path.GetFileNameWithoutExtension(f) + ".json"));
    }
  }
}
