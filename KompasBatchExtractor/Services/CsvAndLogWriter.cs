using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using KompasBatchExtractor.Models;

namespace KompasBatchExtractor.Services
{
    public static class CsvAndLogWriter
    {
        private static readonly string SettingsPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "KompasBatchExtractor",
            "settings.json");

        static CsvAndLogWriter()
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        }

        public static Encoding GetSelectedEncoding(bool useWindows1251)
        {
            return useWindows1251
                ? Encoding.GetEncoding(1251)
                : new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
        }

        /// <summary>
        /// Формирует путь к файлу ошибок рядом с итоговым CSV: errors_&lt;имя_итогового_файла&gt;.csv,
        /// чтобы расчёты разных проектов в одной папке не перезаписывали ошибки друг друга.
        /// </summary>
        public static string GetErrorsCsvPath(string resultsCsvPath)
        {
            string dir = Path.GetDirectoryName(resultsCsvPath) ?? string.Empty;
            string baseName = Path.GetFileNameWithoutExtension(resultsCsvPath);
            if (string.IsNullOrWhiteSpace(baseName))
                baseName = "report";

            return Path.Combine(dir, $"errors_{baseName}.csv");
        }

        public static void WriteResultsCsv(string csvFilePath, IEnumerable<ModelRecord> records, bool useWindows1251)
        {
            Encoding enc = GetSelectedEncoding(useWindows1251);
            var culture = new CultureInfo("ru-RU");

            using var writer = new StreamWriter(csvFilePath, false, enc);
            writer.WriteLine("Длина, мм;Ширина, мм;Высота, мм;Масса, кг;Объём, м³;Наименование;Обозначение;Тип (Деталь/Сборка);Имя файла;Полнота состава;Примечание (отсутствующие компоненты)");

            foreach (var r in records.Where(x => x.IsSuccess))
            {
                string completeness = r.IsCompositionComplete ? "Полный" : "Неполный";
                string line = string.Join(";",
                    r.LengthMm.ToString("0.##", culture),
                    r.WidthMm.ToString("0.##", culture),
                    r.HeightMm.ToString("0.##", culture),
                    r.MassKg.ToString("0.####", culture),
                    r.VolumeM3.ToString("0.######", culture),
                    EscapeCsv(r.Name),
                    EscapeCsv(r.Marking),
                    EscapeCsv(r.DocumentType),
                    EscapeCsv(r.FileName),
                    EscapeCsv(completeness),
                    EscapeCsv(r.CompositionNote)
                );
                writer.WriteLine(line);
            }
        }

        public static void WriteErrorsCsv(string errorsCsvPath, IEnumerable<ModelRecord> records, bool useWindows1251)
        {
            var failed = records.Where(x => !x.IsSuccess).ToList();
            if (!failed.Any()) return;

            Encoding enc = GetSelectedEncoding(useWindows1251);
            using var writer = new StreamWriter(errorsCsvPath, false, enc);
            writer.WriteLine("Имя файла;Тип;Причина ошибки");

            foreach (var r in failed)
            {
                writer.WriteLine($"{EscapeCsv(r.FileName)};{EscapeCsv(r.DocumentType)};{EscapeCsv(r.ErrorMessage)}");
            }
        }

        public static void AppendLog(string logFilePath, ModelRecord record, bool useWindows1251)
        {
            Encoding enc = GetSelectedEncoding(useWindows1251);
            string status;
            if (!record.IsSuccess)
            {
                status = $"ошибка чтения ({record.ErrorMessage})";
            }
            else if (!record.IsCompositionComplete)
            {
                status = $"прочитан с предупреждением — НЕПОЛНЫЙ СОСТАВ (Обозначение: {record.Marking}; {record.CompositionNote})";
            }
            else
            {
                status = $"прочитан успешно (Обозначение: {record.Marking})";
            }

            string logLine = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] Файл: {record.FileName} | Время: {record.ProcessingTime.TotalSeconds:0.00} сек | Результат: {status}";
            File.AppendAllText(logFilePath, logLine + Environment.NewLine, enc);
        }

        public static AppSettings LoadSettings()
        {
            try
            {
                if (File.Exists(SettingsPath))
                {
                    string json = File.ReadAllText(SettingsPath, Encoding.UTF8);
                    return JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
                }
            }
            catch { }
            return new AppSettings();
        }

        public static void SaveSettings(AppSettings settings)
        {
            try
            {
                string dir = Path.GetDirectoryName(SettingsPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                string json = JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(SettingsPath, json, Encoding.UTF8);
            }
            catch { }
        }

        private static string EscapeCsv(string value)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            if (value.Contains(';') || value.Contains('"') || value.Contains('\n') || value.Contains('\r'))
            {
                return $"\"{value.Replace("\"", "\"\"")}\"";
            }
            return value;
        }
    }
}
