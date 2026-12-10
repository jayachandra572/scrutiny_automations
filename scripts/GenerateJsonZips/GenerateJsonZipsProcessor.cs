using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BatchProcessor.PreScrutiny;
using BatchProcessor.Utils;

namespace BatchProcessor.Scripts.GenerateJsonZips
{
    public class GenerateJsonZipsProcessor
    {
        private const string DrawingFileValidationsCommand = "RunDrawingFileValidationsBatch";
        private const string PreScrutinyCommand = "RunPreScrutinyOnlyValidationsBatch";
        private const string ScrutinyReportsCommand = "GenerateScrutinyReportBatch";

        // Written for every drawing in passes 1 & 2 when MockValidations is on
        private const string MockValidationsJson =
            "{\n  \"projectType\": \"BuildingPermission\",\n  \"listOfLayerWiseFailedObjects\": []\n}";

        // Links mode: becomes the timestamped download folder once the drawings are downloaded
        private string _drawingsFolder;
        private readonly string _appParamsCsvPath;
        private readonly string _workloadMapCsvPath;
        private readonly string _outputFolder;
        private readonly GenerateJsonZipsSettings _settings;
        private readonly Action<string> _log;

        // Links mode only (null when processing a local drawings folder)
        private readonly IReadOnlyList<DrawingLink>? _links;
        private readonly string? _downloadFolder;
        private bool _linksDownloaded;

        private CsvParameterMapper? _appParamsMapper;
        private WorkloadMapCsvReader? _workloadReader;

        // Per-drawing AutoCAD time of each pass (seconds as text; "mocked" or empty when the pass did not run).
        // Key = drawing name without extension; value = [drawing file validations, pre scrutiny, scrutiny json].
        private readonly Dictionary<string, string[]> _drawingTimes = new(StringComparer.OrdinalIgnoreCase);
        private const int DrawingValidationsColumn = 0;
        private const int PreScrutinyColumn = 1;
        private const int ScrutinyColumn = 2;

        /// <param name="drawingsFolder">Local folder with the DWG files. Ignored when <paramref name="links"/> is given.</param>
        /// <param name="links">Drawing download links. When given, the drawings are downloaded
        /// into a timestamped subfolder of <paramref name="downloadFolder"/> before processing.</param>
        public GenerateJsonZipsProcessor(
            string drawingsFolder,
            string appParamsCsvPath,
            string workloadMapCsvPath,
            string outputFolder,
            GenerateJsonZipsSettings settings,
            Action<string> log,
            IReadOnlyList<DrawingLink>? links = null,
            string? downloadFolder = null)
        {
            _drawingsFolder = drawingsFolder;
            _appParamsCsvPath = appParamsCsvPath;
            _workloadMapCsvPath = workloadMapCsvPath;
            _outputFolder = outputFolder;
            _settings = settings;
            _log = log;
            _links = links;
            _downloadFolder = downloadFolder;
        }

        private bool UseLinks => _links != null;

        /// <summary>
        /// Pre-flight check: load CSVs and report which drawings are missing mappings.
        /// Does not run any AutoCAD processing.
        /// </summary>
        public MappingValidationResult ValidateMappings()
        {
            var result = new MappingValidationResult();

            var appMapper = new CsvParameterMapper(_appParamsCsvPath);
            if (!appMapper.LoadCsv())
            {
                result.ErrorMessage = "Failed to load Application Parameters CSV.";
                return result;
            }

            // Workload Map CSV is optional. When omitted, a random GUID is generated
            // per drawing as its WorkloadID, so there are no "missing workload ID" failures.
            bool hasWorkloadMap = !string.IsNullOrWhiteSpace(_workloadMapCsvPath);
            WorkloadMapCsvReader? workloadReader = null;
            if (hasWorkloadMap)
            {
                workloadReader = new WorkloadMapCsvReader(_workloadMapCsvPath);
                if (!workloadReader.LoadCsv())
                {
                    result.ErrorMessage = "Failed to load Workload Map CSV.";
                    return result;
                }
            }

            var drawings = DiscoverDrawings();
            if (drawings.Count == 0)
            {
                result.ErrorMessage = UseLinks && !_linksDownloaded
                    ? "No download links found in the links file."
                    : $"No .dwg files found in: {_drawingsFolder}";
                return result;
            }

            result.TotalDrawings = drawings.Count;

            foreach (var dwg in drawings)
            {
                string name = Path.GetFileName(dwg);
                if (!appMapper.HasDrawing(dwg))
                    result.MissingAppParams.Add(name);
                if (hasWorkloadMap && !workloadReader!.HasWorkloadId(dwg))
                    result.MissingWorkloadIds.Add(name);
            }

            result.IsValid = result.MissingAppParams.Count == 0 && result.MissingWorkloadIds.Count == 0;
            return result;
        }

        /// <summary>
        /// Main processing pipeline: run up to 3 AutoCAD passes then zip all outputs.
        /// </summary>
        public async Task<GenerateJsonZipsResult> ProcessAsync(CancellationToken cancellationToken = default)
        {
            var totalTimer = System.Diagnostics.Stopwatch.StartNew();
            var result = new GenerateJsonZipsResult();

            // Phase 0 — pre-flight
            _log("🔍 Running pre-flight mapping check...");
            var validation = ValidateMappings();
            if (!validation.IsValid)
            {
                result.ErrorMessage = validation.ErrorMessage
                    ?? $"Mapping check failed. Missing app params: {validation.MissingAppParams.Count}, missing workload IDs: {validation.MissingWorkloadIds.Count}.";
                return result;
            }

            // Phase 1 — load CSVs
            _appParamsMapper = new CsvParameterMapper(_appParamsCsvPath);
            _appParamsMapper.LoadCsv();

            if (!string.IsNullOrWhiteSpace(_workloadMapCsvPath))
            {
                _workloadReader = new WorkloadMapCsvReader(_workloadMapCsvPath);
                _workloadReader.LoadCsv();
            }

            var batchTime = DateTime.Now;

            // Phase 1b — links mode: download the drawings, then process that folder
            var failedDownloads = new List<string>();
            TimeSpan? downloadElapsed = null;
            if (UseLinks)
            {
                string batchDownloadFolder = Path.Combine(_downloadFolder!, batchTime.ToString("yyyyMMdd_HHmmss") + "_drawing_files");
                _log($"📥 Downloading {_links!.Count} drawing(s) ({_settings.MaxParallelProcesses} concurrent) to: {batchDownloadFolder}");
                var swDl = System.Diagnostics.Stopwatch.StartNew();

                var failed = await DrawingLinkDownloader.DownloadAllAsync(
                    _links, batchDownloadFolder, _settings.MaxParallelProcesses, _log, cancellationToken);

                swDl.Stop();
                downloadElapsed = swDl.Elapsed;
                failedDownloads = failed.Select(f => $"{f.Link.FileName} (download failed: {f.Error})").ToList();
                _log($"   → Downloaded: {_links.Count - failed.Count}/{_links.Count}, Failed: {failed.Count}");
                _log($"   ⏱️  Download time: {FormatElapsed(swDl.Elapsed)}");

                _drawingsFolder = batchDownloadFolder;
                _linksDownloaded = true;

                cancellationToken.ThrowIfCancellationRequested();
            }

            // Phase 2 — discover drawings
            var drawings = DiscoverDrawings();
            result.TotalDrawings = drawings.Count + failedDownloads.Count;
            if (drawings.Count == 0)
            {
                result.ErrorMessage = UseLinks
                    ? "None of the drawings could be downloaded."
                    : $"No .dwg files found in: {_drawingsFolder}";
                result.SkippedDrawings = failedDownloads.Count;
                result.SkippedDrawingNames = failedDownloads;
                return result;
            }
            _log($"📂 Found {drawings.Count} drawing(s) to process.");

            foreach (var dwg in drawings)
                _drawingTimes[Path.GetFileNameWithoutExtension(dwg)] = new string[3];

            try
            {
                // Phase 3 — create temp working folder for this batch
                string batchFolder = Path.Combine(_outputFolder, "_tmp_batch_" + batchTime.ToString("yyyyMMdd_HHmmss"));
                Directory.CreateDirectory(batchFolder);

                // Temp sub-folders for each pass
                string tempDrawingValidations = Path.Combine(batchFolder, "_tmp_drawing_validations");
                string tempPreScrutiny = Path.Combine(batchFolder, "_tmp_pre_scrutiny");
                string tempScrutiny = Path.Combine(batchFolder, "_tmp_scrutiny");

                bool mock = _settings.MockValidations;

                // Phase 4 — Drawing File Validations pass
                var sw1 = System.Diagnostics.Stopwatch.StartNew();
                if (mock)
                {
                    _log("⚙️  Pass 1/3: Drawing File Validations — MOCKED (AutoCAD skipped, no failures JSON)");
                    MarkPassMocked(DrawingValidationsColumn);
                }
                else
                {
                    _log($"⚙️  Pass 1/3: Drawing File Validations ({DrawingFileValidationsCommand})...");
                    var summary1 = await RunBatchPassAsync(
                        DrawingFileValidationsCommand,
                        tempDrawingValidations,
                        BuildCommonUtilsDllList(),
                        cancellationToken,
                        totalDrawings: drawings.Count,
                        generateJsonAlways: true);
                    RecordPassTimes(summary1, DrawingValidationsColumn);
                    if (AbortOnEnvironmentFailure(summary1, DrawingFileValidationsCommand, BuildCommonUtilsDllList(), batchFolder, result, failedDownloads))
                        return result;
                }
                sw1.Stop();
                _log($"   ⏱️  Pass 1 time: {FormatElapsed(sw1.Elapsed)}");

                cancellationToken.ThrowIfCancellationRequested();

                // Phase 5 — Pre-Scrutiny Validations pass
                var sw2 = System.Diagnostics.Stopwatch.StartNew();
                if (mock)
                {
                    _log("⚙️  Pass 2/3: Pre-Scrutiny Validations — MOCKED (AutoCAD skipped, no failures JSON)");
                    MarkPassMocked(PreScrutinyColumn);
                }
                else
                {
                    _log($"⚙️  Pass 2/3: Pre-Scrutiny Validations ({PreScrutinyCommand})...");
                    var summary2 = await RunBatchPassAsync(
                        PreScrutinyCommand,
                        tempPreScrutiny,
                        BuildCommonUtilsDllList(),
                        cancellationToken,
                        totalDrawings: drawings.Count,
                        generateJsonAlways: true);
                    RecordPassTimes(summary2, PreScrutinyColumn);
                    if (AbortOnEnvironmentFailure(summary2, PreScrutinyCommand, BuildCommonUtilsDllList(), batchFolder, result, failedDownloads))
                        return result;
                }
                sw2.Stop();
                _log($"   ⏱️  Pass 2 time: {FormatElapsed(sw2.Elapsed)}");

                cancellationToken.ThrowIfCancellationRequested();

                // Phase 6 — Scrutiny Reports pass
                _log($"⚙️  Pass 3/3: Scrutiny Reports Generation ({ScrutinyReportsCommand})...");
                var sw3 = System.Diagnostics.Stopwatch.StartNew();
                var summary3 = await RunBatchPassAsync(
                    ScrutinyReportsCommand,
                    tempScrutiny,
                    BuildCrxDllList(),
                    cancellationToken,
                    totalDrawings: drawings.Count);
                RecordPassTimes(summary3, ScrutinyColumn);
                if (AbortOnEnvironmentFailure(summary3, ScrutinyReportsCommand, BuildCrxDllList(), batchFolder, result, failedDownloads))
                    return result;
                sw3.Stop();
                _log($"   ⏱️  Pass 3 time: {FormatElapsed(sw3.Elapsed)}");

                cancellationToken.ThrowIfCancellationRequested();

                // Phase 7 — Build the 3 inner zips
                _log("📦 Building zip files...");
                var swZip = System.Diagnostics.Stopwatch.StartNew();
                var (succeeded, skipped) = BuildZips(
                    batchFolder,
                    drawings,
                    tempDrawingValidations,
                    tempPreScrutiny,
                    tempScrutiny);
                swZip.Stop();
                _log($"   ⏱️  Zip build time: {FormatElapsed(swZip.Elapsed)}");

                // Phase 8 — Wrap the 3 zips into one outer zip with a readable name
                string outerZipName = $"JsonZips_{batchTime:dd-MMM-yyyy_HH-mm}.zip";
                string outerZipPath = Path.Combine(_outputFolder, outerZipName);
                _log($"📦 Creating outer zip: {outerZipName}...");
                WrapInOuterZip(batchFolder, outerZipPath);

                // Cleanup temp batch folder
                DeleteTempFolder(batchFolder);

                totalTimer.Stop();
                skipped.AddRange(failedDownloads);
                result.SuccessfulDrawings = succeeded;
                result.SkippedDrawings = skipped.Count;
                result.SkippedDrawingNames = skipped;
                result.OutputBatchFolder = _outputFolder;
                result.Success = true;
                result.Duration = totalTimer.Elapsed;

                _log($"");
                int incomplete = skipped.Count - failedDownloads.Count;
                if (incomplete > 0)
                {
                    _log($"⚠️  Done. {succeeded}/{drawings.Count} drawing(s) packaged with real output; " +
                         $"{incomplete} drawing(s) are missing output in one or more passes (placeholder JSON written):");
                    foreach (var name in skipped.Take(incomplete))
                        _log($"   ❌ {name}");
                }
                else
                {
                    _log($"✅ Done. {succeeded} drawing(s) packaged.");
                }
                if (failedDownloads.Count > 0)
                    _log($"⚠️  {failedDownloads.Count} drawing(s) could not be downloaded and were skipped.");
                if (downloadElapsed.HasValue)
                    _log($"⏱️  Download                     : {FormatElapsed(downloadElapsed.Value)}");
                string mockTag = mock ? " (mocked)" : "";
                _log($"⏱️  Pass 1 (Drawing Validations) : {FormatElapsed(sw1.Elapsed)}{mockTag}");
                _log($"⏱️  Pass 2 (Pre-Scrutiny)        : {FormatElapsed(sw2.Elapsed)}{mockTag}");
                _log($"⏱️  Pass 3 (Scrutiny Reports)    : {FormatElapsed(sw3.Elapsed)}");
                _log($"⏱️  Zip packaging                : {FormatElapsed(swZip.Elapsed)}");
                _log($"⏱️  Total                        : {FormatElapsed(totalTimer.Elapsed)}");
                _log($"📁 Output: {outerZipPath}");

                return result;
            }
            finally
            {
                // Also written when a pass aborts or the run is cancelled, with the passes that finished
                await WriteDrawingTimesCsvAsync(batchTime);
            }
        }

        // ── Helpers ──────────────────────────────────────────────────────────

        private List<string> DiscoverDrawings()
        {
            // Links mode before downloading: the CSV mappings match on file name only, so
            // validate against the names the links will be downloaded as.
            if (UseLinks && !_linksDownloaded)
                return _links!.Select(l => l.FileName).OrderBy(f => f).ToList();

            if (!Directory.Exists(_drawingsFolder))
                return new List<string>();

            return Directory.GetFiles(_drawingsFolder, "*.dwg", SearchOption.TopDirectoryOnly)
                .OrderBy(f => f)
                .ToList();
        }

        private async Task<ProcessingSummary> RunBatchPassAsync(string command, string tempOutputFolder, List<string> dlls, CancellationToken ct, int totalDrawings = 0, bool generateJsonAlways = false)
        {
            Directory.CreateDirectory(tempOutputFolder);

            var processor = new DrawingBatchProcessor(
                accoreconsoleExePath: _settings.AutoCADPath ?? string.Empty,
                dllsToLoad: dlls,
                mainCommand: command,
                maxParallelism: _settings.MaxParallelProcesses,
                enableVerboseLogging: _settings.VerboseLogging);

            if (generateJsonAlways)
                processor.AdditionalEnvironmentVariables["GENERATE_JSON_ALWAYS"] = "true";

            processor.DisableSecureLoadDuringNetload = _settings.DisableSecureLoad;

            processor.EnableCsvMapping(_appParamsCsvPath);

            var summary = await processor.ProcessFolderAsync(
                inputFolder: _drawingsFolder,
                outputFolder: tempOutputFolder,
                inputJsonPath: string.Empty,
                cancellationToken: ct);

            // NonProcessedFiles = AutoCAD never ran. FailedFileReasons = AutoCAD ran; "[VALIDATION FAILED]"
            // just means a validation JSON was written (the expected outcome), any other label = no output.
            string validationFailedTag = "[" + DrawingBatchProcessor.FailureLabel(FailureReason.ValidationFailed) + "]";
            var realFailures = summary.FailedFileReasons
                .Where(kv => !kv.Value.StartsWith(validationFailedTag))
                .ToList();

            int noJson = (summary.NonProcessedFiles?.Count ?? 0) + realFailures.Count;
            int jsonGenerated = totalDrawings - noJson;
            _log($"   → JSON generated: {jsonGenerated}/{totalDrawings}, Not generated: {noJson}");

            // DrawingBatchProcessor reports reasons only on the console, which this window does not show
            foreach (var kv in summary.NonProcessedFilesWithErrors)
                _log($"   ❌ {kv.Key}: {kv.Value}");
            foreach (var kv in realFailures)
                _log($"   ❌ {Path.GetFileNameWithoutExtension(kv.Key)}: {kv.Value}");

            return summary;
        }

        /// <summary>
        /// When every drawing in a pass failed because the command never registered (unknown
        /// command or a DLL AutoCAD would not load), the remaining passes would fail the same
        /// way: stop and say why instead of packaging placeholders.
        /// </summary>
        private bool AbortOnEnvironmentFailure(
            ProcessingSummary summary,
            string command,
            List<string> dlls,
            string batchFolder,
            GenerateJsonZipsResult result,
            List<string> failedDownloads)
        {
            if (summary.TotalFiles == 0 || summary.EnvironmentFailures.Count < summary.TotalFiles)
                return false;

            string dllNames = string.Join(", ", ExtractDllNames(summary.DllLoadErrors, dlls));
            string message =
                $"AutoCAD could not load {dllNames} — command '{command}' was not found for any drawing. " +
                "Check SECURELOAD / Trusted Locations in AutoCAD (Options → Files → Trusted Locations): " +
                "add the folder(s) containing the DLL(s)" +
                (_settings.DisableSecureLoad ? "." : ", or tick \"Set SECURELOAD 0 while loading the plugin DLLs\".");

            _log("");
            _log($"🛑 Stopping: {message}");
            foreach (var line in summary.DllLoadErrors)
                _log($"   AutoCAD: {line}");

            DeleteTempFolder(batchFolder);

            result.Success = false;
            result.ErrorMessage = message;
            result.SkippedDrawingNames = summary.EnvironmentFailures
                .Select(kv => $"{kv.Key} ({kv.Value})")
                .Concat(failedDownloads)
                .ToList();
            result.SkippedDrawings = result.SkippedDrawingNames.Count;
            return true;
        }

        /// <summary>DLL file names from AutoCAD's "Unable to load ...dll assembly" lines; the configured DLLs if none are named.</summary>
        private static List<string> ExtractDllNames(List<string> dllLoadErrors, List<string> configuredDlls)
        {
            var names = dllLoadErrors
                .SelectMany(line => System.Text.RegularExpressions.Regex.Matches(line, @"[^\s""']+\.dll", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                .Select(m => Path.GetFileName(m.Value))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (names.Count == 0)
                names = configuredDlls.Select(Path.GetFileName).Where(n => !string.IsNullOrEmpty(n)).Select(n => n!).ToList();
            return names.Count > 0 ? names : new List<string> { "the plugin DLL" };
        }

        private List<string> BuildCommonUtilsDllList()
        {
            var dlls = new List<string>();
            if (!string.IsNullOrWhiteSpace(_settings.CommonUtilsDll))
                dlls.Add(_settings.CommonUtilsDll);
            return dlls;
        }

        private List<string> BuildCrxDllList()
        {
            var dlls = new List<string>();
            if (!string.IsNullOrWhiteSpace(_settings.CrxDll))
                dlls.Add(_settings.CrxDll);
            return dlls;
        }

        private (int succeeded, List<string> skipped) BuildZips(
            string batchFolder,
            List<string> drawings,
            string tempDrawingValidations,
            string tempPreScrutiny,
            string tempScrutiny)
        {
            string zipDrawingValidations = Path.Combine(batchFolder, "drawing-file-validations.zip");
            string zipPreScrutiny = Path.Combine(batchFolder, "pre-scrutiny-json.zip");
            string zipScrutiny = Path.Combine(batchFolder, "scrutinyjson.zip");

            using var archiveDv = ZipFile.Open(zipDrawingValidations, ZipArchiveMode.Create);
            using var archivePs = ZipFile.Open(zipPreScrutiny, ZipArchiveMode.Create);
            using var archiveSr = ZipFile.Open(zipScrutiny, ZipArchiveMode.Create);

            int succeeded = 0;
            var skipped = new List<string>();

            foreach (var dwgPath in drawings)
            {
                string drawingName = Path.GetFileNameWithoutExtension(dwgPath);
                string? workloadId = _workloadReader?.GetWorkloadId(dwgPath);

                if (string.IsNullOrWhiteSpace(workloadId))
                {
                    // No mapping (either no Workload Map CSV was provided, or this drawing
                    // isn't in it) — generate a random 36-char GUID as the WorkloadID.
                    workloadId = Guid.NewGuid().ToString();
                    _log($"   🆔 Generated WorkloadID for {drawingName}: {workloadId}");
                }

                // Each workload is stored as {workloadId}.zip inside the outer zip
                string? mockJson = _settings.MockValidations ? MockValidationsJson : null;
                var missingPasses = new List<string>();
                if (!AddJsonAsNestedZip(archiveDv, tempDrawingValidations, drawingName, workloadId, "drawingFileValidations.json", mockJson))
                    missingPasses.Add("drawing validations");
                if (!AddJsonAsNestedZip(archivePs, tempPreScrutiny, drawingName, workloadId, "prescrutinyValidations.json", mockJson))
                    missingPasses.Add("pre-scrutiny");
                if (!AddJsonAsNestedZip(archiveSr, tempScrutiny, drawingName, workloadId, "reportMetrics.json"))
                    missingPasses.Add("scrutiny report");

                if (missingPasses.Count == 0)
                {
                    succeeded++;
                    _log($"   ✅ Packaged: {drawingName} → {workloadId}.zip");
                }
                else
                {
                    // A placeholder is still written so each inner zip keeps one entry per drawing
                    skipped.Add($"{drawingName} (no output: {string.Join(", ", missingPasses)})");
                    _log($"   ⚠️  Placeholder only: {drawingName} → {workloadId}.zip (no output: {string.Join(", ", missingPasses)})");
                }
            }

            return (succeeded, skipped);
        }

        /// <returns>False when the pass produced no JSON for this drawing and a placeholder was written.</returns>
        private static bool AddJsonAsNestedZip(
            ZipArchive outerArchive,
            string tempFolder,
            string drawingName,
            string workloadId,
            string entryFileName,
            string? overrideJson = null)
        {
            string jsonContent;
            bool hasOutput = true;
            if (overrideJson != null)
            {
                jsonContent = overrideJson;
            }
            else
            {
                string? jsonFile = FindOutputJson(tempFolder, drawingName);
                hasOutput = jsonFile != null && File.Exists(jsonFile);
                jsonContent = hasOutput
                    ? File.ReadAllText(jsonFile!)
                    : $"{{\"drawingName\":\"{drawingName}\",\"status\":\"no_output_generated\"}}";
            }

            // Create a {workloadId}.zip entry inside the outer zip
            var nestedEntry = outerArchive.CreateEntry($"{workloadId}.zip", CompressionLevel.NoCompression);
            using var nestedStream = nestedEntry.Open();
            using var nestedArchive = new ZipArchive(nestedStream, ZipArchiveMode.Create, leaveOpen: true);
            var innerEntry = nestedArchive.CreateEntry(entryFileName, CompressionLevel.Optimal);
            using (var writer = new StreamWriter(innerEntry.Open()))
                writer.Write(jsonContent);
            return hasOutput;
        }

        private static string? FindOutputJson(string tempFolder, string drawingName)
        {
            if (!Directory.Exists(tempFolder))
                return null;

            // DrawingBatchProcessor creates {tempFolder}/{yyyyMMdd_HHmmss_fff}/{drawingName}.json
            return Directory.GetDirectories(tempFolder)
                .OrderByDescending(d => d)
                .Select(d => Path.Combine(d, drawingName + ".json"))
                .FirstOrDefault(f => File.Exists(f));
        }

        private void RecordPassTimes(ProcessingSummary summary, int column)
        {
            foreach (var kv in summary.DrawingDurations)
            {
                if (_drawingTimes.TryGetValue(kv.Key, out var times))
                    times[column] = kv.Value.TotalSeconds.ToString("F1", System.Globalization.CultureInfo.InvariantCulture);
            }
        }

        private void MarkPassMocked(int column)
        {
            foreach (var times in _drawingTimes.Values)
                times[column] = "mocked";
        }

        /// <summary>
        /// Saves each drawing's AutoCAD time per pass as drawing_times_{batch}.csv in the output folder.
        /// A cell is empty when that pass did not run for the drawing (run stopped or cancelled first).
        /// </summary>
        private async Task WriteDrawingTimesCsvAsync(DateTime batchTime)
        {
            if (_drawingTimes.Count == 0)
                return;

            try
            {
                var sb = new System.Text.StringBuilder();
                sb.AppendLine("Drawing File Name,Drawing File Validations (s),Pre Scrutiny Validations (s),Scrutiny JSON (s)");
                foreach (var kv in _drawingTimes.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
                {
                    sb.AppendLine(string.Join(",",
                        CsvField(kv.Key + ".dwg"),
                        kv.Value[DrawingValidationsColumn] ?? "",
                        kv.Value[PreScrutinyColumn] ?? "",
                        kv.Value[ScrutinyColumn] ?? ""));
                }

                Directory.CreateDirectory(_outputFolder);
                string filePath = Path.Combine(_outputFolder, $"drawing_times_{batchTime:yyyyMMdd_HHmmss}.csv");
                await File.WriteAllTextAsync(filePath, sb.ToString());
                _log($"⏱️  Drawing times CSV: {filePath}");
            }
            catch (Exception ex)
            {
                _log($"   ⚠️  Could not save drawing times CSV: {ex.Message}");
            }
        }

        private static string CsvField(string value)
            => value.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0
                ? "\"" + value.Replace("\"", "\"\"") + "\""
                : value;

        private static string FormatElapsed(TimeSpan t)
            => t.TotalHours >= 1
                ? $"{(int)t.TotalHours}h {t.Minutes:D2}m {t.Seconds:D2}s"
                : t.TotalMinutes >= 1
                    ? $"{t.Minutes}m {t.Seconds:D2}s"
                    : $"{t.Seconds}.{t.Milliseconds / 100}s";

        private static void WrapInOuterZip(string sourceFolder, string outerZipPath)
        {
            using var outer = ZipFile.Open(outerZipPath, ZipArchiveMode.Create);
            foreach (var file in Directory.GetFiles(sourceFolder, "*.zip"))
                outer.CreateEntryFromFile(file, Path.GetFileName(file), CompressionLevel.NoCompression);
        }

        private void DeleteTempFolder(string folder)
        {
            try
            {
                if (Directory.Exists(folder))
                    Directory.Delete(folder, recursive: true);
            }
            catch (Exception ex)
            {
                _log($"   ⚠️  Could not delete temp folder {Path.GetFileName(folder)}: {ex.Message}");
            }
        }
    }

    // ── Result / validation models ────────────────────────────────────────────

    public class MappingValidationResult
    {
        public bool IsValid { get; set; }
        public int TotalDrawings { get; set; }
        public List<string> MissingAppParams { get; set; } = new();
        public List<string> MissingWorkloadIds { get; set; } = new();
        public string? ErrorMessage { get; set; }
    }

    public class GenerateJsonZipsResult
    {
        public bool Success { get; set; }
        public int TotalDrawings { get; set; }
        public int SuccessfulDrawings { get; set; }
        public int SkippedDrawings { get; set; }
        public List<string> SkippedDrawingNames { get; set; } = new();
        public string? ErrorMessage { get; set; }
        public string? OutputBatchFolder { get; set; }
        public TimeSpan Duration { get; set; }
    }
}
