namespace BatchProcessor.Scripts.GenerateJsonZips
{
    public class GenerateJsonZipsSettings
    {
        // Drawing source: download from a links file instead of a local drawings folder
        public bool UseLinks { get; set; }
        public string? LinksFile { get; set; }
        public string? DownloadFolder { get; set; }
        public string? DrawingsFolder { get; set; }
        public string? AppParamsCsvFile { get; set; }
        public string? WorkloadMapCsvFile { get; set; }
        public string? OutputFolder { get; set; }
        public string? AutoCADPath { get; set; }
        // Used for DrawingFileValidations + PreScrutiny passes
        public string? CommonUtilsDll { get; set; }
        // Used for ScrutinyReports pass
        public string? CrxDll { get; set; }
        public int MaxParallelProcesses { get; set; } = 4;
        public bool VerboseLogging { get; set; }
        // Skip AutoCAD for Drawing File Validations + Pre-Scrutiny passes and
        // write a fixed "no failures" JSON for every drawing instead
        public bool MockValidations { get; set; }
        // Turn SECURELOAD off around the NETLOADs so AutoCAD (2026+) loads the plugin DLLs
        // from folders that are not in Trusted Locations; the previous value is restored right after
        public bool DisableSecureLoad { get; set; } = true;
    }
}
