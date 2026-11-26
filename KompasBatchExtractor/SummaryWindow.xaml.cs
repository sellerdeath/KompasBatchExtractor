using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;

namespace KompasBatchExtractor
{
    public partial class SummaryWindow : Window
    {
        private readonly string _csvPath;

        public SummaryWindow(
            bool wasCancelled,
            TimeSpan elapsed,
            int successCount,
            int incompleteCount,
            int errorCount,
            int skippedCount,
            string csvPath,
            string logPath,
            string errorsCsvPath)
        {
            InitializeComponent();

            _csvPath = csvPath;

            LblHeader.Text = wasCancelled
                ? "Обработка прервана пользователем"
                : "Обработка завершена";
            LblElapsed.Text = $"Затрачено времени: {elapsed.ToString(@"hh\:mm\:ss")}";

            LblSuccessCount.Text = successCount.ToString();
            LblIncompleteCount.Text = incompleteCount.ToString();
            LblIncompleteCount.Foreground = incompleteCount > 0
                ? new SolidColorBrush(Color.FromRgb(180, 83, 9))
                : new SolidColorBrush(Color.FromRgb(75, 85, 99));

            LblErrorCount.Text = errorCount.ToString();
            LblErrorCount.Foreground = errorCount > 0
                ? new SolidColorBrush(Color.FromRgb(185, 28, 28))
                : new SolidColorBrush(Color.FromRgb(75, 85, 99));

            LblSkippedCount.Text = skippedCount.ToString();

            LblCsvFile.Text = $"CSV: {Path.GetFileName(csvPath)}";
            LblCsvFile.ToolTip = csvPath;

            LblLogFile.Text = $"Лог: {Path.GetFileName(logPath)}";
            LblLogFile.ToolTip = logPath;

            if (errorCount > 0 && !string.IsNullOrWhiteSpace(errorsCsvPath))
            {
                LblErrorFile.Text = $"Ошибки: {Path.GetFileName(errorsCsvPath)}";
                LblErrorFile.ToolTip = errorsCsvPath;
                LblErrorFile.Visibility = Visibility.Visible;
            }
        }

        private void BtnOpenFolder_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(_csvPath) && File.Exists(_csvPath))
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{_csvPath}\"")
                    {
                        UseShellExecute = true
                    });
                }
                else
                {
                    string dir = Path.GetDirectoryName(_csvPath);
                    if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                    {
                        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"")
                        {
                            UseShellExecute = true
                        });
                    }
                }
            }
            catch { }
        }

        private void BtnOk_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }
    }
}
