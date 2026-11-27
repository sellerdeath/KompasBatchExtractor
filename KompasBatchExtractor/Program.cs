using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using KompasBatchExtractor.Models;
using KompasBatchExtractor.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace KompasBatchExtractor
{
    public static class Program
    {
        [DllImport("Microsoft.ui.xaml.dll")]
        private static extern void XamlCheckProcessRequirements();

        [STAThread]
        public static void Main(string[] args)
        {
            // Консольный режим для Планировщика заданий Windows работает напрямую без инициализации WinUI 3:
            // Пример: KompasBatchExtractor.exe --source "D:\Models" --out "D:\Models\out.csv" --mode cm --enc utf8
            if (args != null && args.Length >= 2)
            {
                RunCommandLineMode(args);
                return;
            }

            try
            {
                XamlCheckProcessRequirements();
            }
            catch { }

            WinRT.ComWrappersSupport.InitializeComWrappers();

            Application.Start(_ =>
            {
                var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
                SynchronizationContext.SetSynchronizationContext(context);
                new App();
            });
        }

        private static void RunCommandLineMode(string[] args)
        {
            string sourceFolder = null;
            string outCsv = null;
            var calcMode = DimensionCalculationMode.CenterOfMassStabilityRule;
            bool useWin1251 = false;

            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i].ToLowerInvariant();
                if ((arg == "--source" || arg == "-s") && i + 1 < args.Length)
                    sourceFolder = args[++i];
                else if ((arg == "--out" || arg == "-o") && i + 1 < args.Length)
                    outCsv = args[++i];
                else if ((arg == "--mode" || arg == "-m") && i + 1 < args.Length)
                    calcMode = args[++i].ToLowerInvariant() == "std"
                        ? DimensionCalculationMode.StandardRule2_1
                        : DimensionCalculationMode.CenterOfMassStabilityRule;
                else if ((arg == "--enc" || arg == "-e") && i + 1 < args.Length)
                    useWin1251 = args[++i].ToLowerInvariant().Contains("1251");
            }

            if (string.IsNullOrWhiteSpace(sourceFolder) || !Directory.Exists(sourceFolder))
                return;

            if (string.IsNullOrWhiteSpace(outCsv))
                outCsv = Path.Combine(sourceFolder, $"Габариты_и_МЦХ_{DateTime.Now:yyyyMMdd_HHmm}.csv");

            string logPath = Path.ChangeExtension(outCsv, ".log");
            string errCsvPath = CsvAndLogWriter.GetErrorsCsvPath(outCsv);

            var files = Directory.EnumerateFiles(sourceFolder, "*.*", SearchOption.TopDirectoryOnly)
                .Where(f =>
                {
                    string ext = Path.GetExtension(f).ToLowerInvariant();
                    return ext == ".m3d" || ext == ".a3d";
                }).ToList();

            var allRecords = new List<ModelRecord>();
            using var extractor = new KompasExtractorService();

            foreach (var file in files)
            {
                var recs = extractor.ProcessFile(file, calcMode);
                allRecords.AddRange(recs);
                foreach (var r in recs)
                    CsvAndLogWriter.AppendLog(logPath, r, useWin1251);
            }

            CsvAndLogWriter.WriteResultsCsv(outCsv, allRecords, useWin1251);
            CsvAndLogWriter.WriteErrorsCsv(errCsvPath, allRecords, useWin1251);
        }
    }
}
