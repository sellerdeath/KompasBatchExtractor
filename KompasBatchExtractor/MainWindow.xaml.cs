using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Shell;
using System.Windows.Threading;
using Microsoft.Win32;
using KompasBatchExtractor.Models;
using KompasBatchExtractor.Services;

namespace KompasBatchExtractor
{
    public partial class MainWindow : Window
    {
        private CancellationTokenSource _cts;
        private readonly DispatcherTimer _uiTimer;
        private readonly Stopwatch _stopwatch = new Stopwatch();
        private List<string> _filesToProcess = new List<string>();
        private Action _pendingSummaryAction;

        public MainWindow()
        {
            InitializeComponent();

            _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            _uiTimer.Tick += (s, e) =>
            {
                LblTimer.Text = $"Время: {_stopwatch.Elapsed.ToString(@"hh\:mm\:ss")}";
            };

            Activated += (s, e) =>
            {
                StopTaskbarFlash();
                TryShowPendingSummary();
            };
            StateChanged += (s, e) =>
            {
                if (WindowState != WindowState.Minimized)
                    TryShowPendingSummary();
            };

            LoadSavedUserSettings();
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FLASHWINFO
        {
            public uint cbSize;
            public IntPtr hwnd;
            public uint dwFlags;
            public uint uCount;
            public uint dwTimeout;
        }

        private const uint FLASHW_STOP = 0;
        private const uint FLASHW_ALL = 3;
        private const uint FLASHW_TIMERNOFG = 12;

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FlashWindowEx(ref FLASHWINFO pwfi);

        private void FlashTaskbarIfInactive()
        {
            if (IsActive && WindowState != WindowState.Minimized)
                return;

            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero)
                return;

            var info = new FLASHWINFO
            {
                cbSize = (uint)Marshal.SizeOf<FLASHWINFO>(),
                hwnd = hwnd,
                dwFlags = FLASHW_ALL | FLASHW_TIMERNOFG,
                uCount = uint.MaxValue,
                dwTimeout = 0
            };
            FlashWindowEx(ref info);
        }

        private void StopTaskbarFlash()
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero)
                return;

            var info = new FLASHWINFO
            {
                cbSize = (uint)Marshal.SizeOf<FLASHWINFO>(),
                hwnd = hwnd,
                dwFlags = FLASHW_STOP,
                uCount = 0,
                dwTimeout = 0
            };
            FlashWindowEx(ref info);
        }

        private void TryShowPendingSummary()
        {
            if (_pendingSummaryAction == null || WindowState == WindowState.Minimized)
                return;

            var action = _pendingSummaryAction;
            _pendingSummaryAction = null;

            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
            {
                if (!IsLoaded)
                    return;

                StopTaskbarFlash();
                action();
            }));
        }

        private void LoadSavedUserSettings()
        {
            var s = CsvAndLogWriter.LoadSettings();
            CmbCalcMode.SelectedIndex = s.CalcModeIndex;
            CmbFileFilter.SelectedIndex = s.FileFilterIndex;
            CmbEncoding.SelectedIndex = s.EncodingIndex;
            if (!string.IsNullOrWhiteSpace(s.LastSourceFolder))
                TxtSourceFolder.Text = s.LastSourceFolder;
            if (!string.IsNullOrWhiteSpace(s.LastOutputCsv))
                TxtOutputCsv.Text = s.LastOutputCsv;
        }

        private void SaveCurrentUserSettings()
        {
            CsvAndLogWriter.SaveSettings(new AppSettings
            {
                LastSourceFolder = TxtSourceFolder.Text?.Trim() ?? "",
                LastOutputCsv = TxtOutputCsv.Text?.Trim() ?? "",
                CalcModeIndex = CmbCalcMode.SelectedIndex,
                FileFilterIndex = CmbFileFilter.SelectedIndex,
                EncodingIndex = CmbEncoding.SelectedIndex
            });
        }

        private void Window_Closing(object sender, CancelEventArgs e)
        {
            SaveCurrentUserSettings();
        }

        private void BtnBrowseSource_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFolderDialog
            {
                Title = "Выберите папку с моделями КОМПАС-3D (*.m3d, *.a3d)"
            };

            if (dialog.ShowDialog() == true)
            {
                TxtSourceFolder.Text = dialog.FolderName;
                TxtOutputCsv.Text = Path.Combine(dialog.FolderName, $"Габариты_и_МЦХ_{DateTime.Now:yyyyMMdd_HHmm}.csv");
            }
        }

        private void BtnBrowseCsv_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new SaveFileDialog
            {
                Title = "Укажите место сохранения CSV-файла",
                Filter = "CSV файлы (*.csv)|*.csv",
                FileName = Path.GetFileName(TxtOutputCsv.Text)
            };

            if (dialog.ShowDialog() == true)
            {
                TxtOutputCsv.Text = dialog.FileName;
            }
        }

        private void TxtSourceFolder_TextChanged(object sender, TextChangedEventArgs e) => RefreshFileList();
        private void CmbFileFilter_SelectionChanged(object sender, SelectionChangedEventArgs e) => RefreshFileList();

        private void RefreshFileList()
        {
            if (LblFoundFilesCount == null) return;

            string folder = TxtSourceFolder.Text?.Trim();
            _filesToProcess.Clear();

            if (!string.IsNullOrEmpty(folder) && Directory.Exists(folder))
            {
                try
                {
                    var allFiles = Directory.EnumerateFiles(folder, "*.*", SearchOption.TopDirectoryOnly);
                    int filterIdx = CmbFileFilter.SelectedIndex;

                    _filesToProcess = allFiles.Where(f =>
                    {
                        string ext = Path.GetExtension(f).ToLowerInvariant();
                        return filterIdx switch
                        {
                            1 => ext == ".m3d",
                            2 => ext == ".a3d",
                            _ => ext == ".m3d" || ext == ".a3d"
                        };
                    }).ToList();
                }
                catch (Exception ex)
                {
                    LblFoundFilesCount.Text = $"Ошибка доступа к папке: {ex.Message}";
                    return;
                }
            }

            LblFoundFilesCount.Text = $"Найдено файлов для чтения: {_filesToProcess.Count}";
        }

        private static Task RunOnStaThreadAsync(Action action)
        {
            var tcs = new TaskCompletionSource<object>();
            var thread = new Thread(() =>
            {
                try
                {
                    action();
                    tcs.SetResult(null);
                }
                catch (Exception ex)
                {
                    tcs.SetException(ex);
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.IsBackground = true;
            thread.Start();
            return tcs.Task;
        }

        private async void BtnStart_Click(object sender, RoutedEventArgs e)
        {
            RefreshFileList();
            SaveCurrentUserSettings();

            if (_filesToProcess.Count == 0)
            {
                MessageBox.Show(this, "В выбранной папке нет подходящих файлов (*.m3d, *.a3d).", "Внимание", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (string.IsNullOrWhiteSpace(TxtOutputCsv.Text))
            {
                MessageBox.Show(this, "Укажите путь сохранения CSV-файла.", "Внимание", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            SetUiBusyState(true);
            TxtLog.Clear();

            var calcMode = CmbCalcMode.SelectedIndex == 0
                ? DimensionCalculationMode.CenterOfMassStabilityRule
                : DimensionCalculationMode.StandardRule2_1;
            bool useWin1251 = CmbEncoding.SelectedIndex == 1;
            string csvPath = TxtOutputCsv.Text.Trim();
            string logPath = Path.ChangeExtension(csvPath, ".log");
            string errCsvPath = CsvAndLogWriter.GetErrorsCsvPath(csvPath);

            var filesSnapshot = _filesToProcess.ToList();
            var results = new List<ModelRecord>();

            PbProgress.Maximum = filesSnapshot.Count;
            PbProgress.Value = 0;
            _pendingSummaryAction = null;
            StopTaskbarFlash();
            TaskbarInfo.ProgressValue = 0;
            TaskbarInfo.ProgressState = TaskbarItemProgressState.Normal;

            _cts = new CancellationTokenSource();
            var token = _cts.Token;

            LblTimer.Text = "Время: 00:00:00";
            _stopwatch.Restart();
            _uiTimer.Start();

            AppendUiLog($"Запуск пакетной обработки. Всего файлов: {filesSnapshot.Count}");
            AppendUiLog($"Режим расчета L/W/H: {(calcMode == DimensionCalculationMode.CenterOfMassStabilityRule ? "По Центру Масс (устойчивость)" : "Правило п. 2.1 ТЗ")}");

            try
            {
                // Выносим COM-вызовы КОМПАС-3D в выделенный STA-поток (безопасная работа с out-of-proc COM без зависания UI)
                await RunOnStaThreadAsync(() =>
                {
                    using var extractor = new KompasExtractorService();

                    for (int i = 0; i < filesSnapshot.Count; i++)
                    {
                        if (token.IsCancellationRequested)
                            break;

                        string currentFile = filesSnapshot[i];
                        int currentIndex = i + 1;

                        Dispatcher.Invoke(() =>
                        {
                            LblCurrentFile.Text = $"Текущий файл: {Path.GetFileName(currentFile)}";
                        });

                        List<ModelRecord> fileRecords = extractor.ProcessFile(currentFile, calcMode);
                        results.AddRange(fileRecords);

                        foreach (var rec in fileRecords)
                        {
                            CsvAndLogWriter.AppendLog(logPath, rec, useWin1251);
                        }

                        Dispatcher.Invoke(() =>
                        {
                            PbProgress.Value = currentIndex;
                            TaskbarInfo.ProgressValue = filesSnapshot.Count > 0
                                ? (double)currentIndex / filesSnapshot.Count
                                : 0;
                            LblProgressCounter.Text = $"Обработано файлов: {currentIndex} из {filesSnapshot.Count} (выгружено строк/исполнений: {results.Count})";

                            foreach (var rec in fileRecords)
                            {
                                if (!rec.IsSuccess)
                                    AppendUiLog($"[ОШИБКА] {rec.FileName} -> {rec.ErrorMessage}");
                                else if (!rec.IsCompositionComplete)
                                    AppendUiLog($"[ВНИМАНИЕ: НЕПОЛНЫЙ СОСТАВ] {rec.FileName} ({rec.Marking}) -> L={rec.LengthMm} мм; W={rec.WidthMm} мм; H={rec.HeightMm} мм; M={rec.MassKg} кг | {rec.CompositionNote}");
                                else
                                    AppendUiLog($"[OK] {rec.FileName} ({rec.Marking}) -> L={rec.LengthMm} мм; W={rec.WidthMm} мм; H={rec.HeightMm} мм; M={rec.MassKg} кг");
                            }
                        });
                    }
                });

                CsvAndLogWriter.WriteResultsCsv(csvPath, results, useWin1251);
                CsvAndLogWriter.WriteErrorsCsv(errCsvPath, results, useWin1251);

                int successCount = results.Count(r => r.IsSuccess);
                int errorCount = results.Count(r => !r.IsSuccess);
                int processedFilesCount = results.Select(r => r.FullPath).Distinct().Count();
                int skippedFilesCount = filesSnapshot.Count - processedFilesCount;

                int incompleteCount = results.Count(r => r.IsSuccess && !r.IsCompositionComplete);
                string summary = $"Завершено! Успешно строк: {successCount} (из них с неполным составом: {incompleteCount}) | С ошибками: {errorCount} | Пропущено файлов: {skippedFilesCount}";
                // Останавливаем таймер и фиксируем итоговое время ДО показа всплывающего окна
                StopProcessingTimer();
                LblCurrentFile.Text = token.IsCancellationRequested
                    ? "Текущий файл: Обработка прервана пользователем."
                    : "Текущий файл: Обработка завершена.";

                AppendUiLog("--------------------------------------------------");
                AppendUiLog(summary);
                AppendUiLog($"Итоговый CSV: {csvPath}");
                AppendUiLog($"Лог-файл: {logPath}");
                if (errorCount > 0)
                    AppendUiLog($"Файл ошибок: {errCsvPath}");

                // Обновляем состояние индикатора на панели задач и подсвечиваем значок, если окно не активно
                if (token.IsCancellationRequested)
                {
                    TaskbarInfo.ProgressState = TaskbarItemProgressState.Paused;
                }
                else if (successCount == 0 && errorCount > 0)
                {
                    TaskbarInfo.ProgressValue = 1.0;
                    TaskbarInfo.ProgressState = TaskbarItemProgressState.Error;
                }
                else if (errorCount > 0)
                {
                    TaskbarInfo.ProgressValue = 1.0;
                    TaskbarInfo.ProgressState = TaskbarItemProgressState.Paused;
                }
                else
                {
                    TaskbarInfo.ProgressState = TaskbarItemProgressState.None;
                    TaskbarInfo.ProgressValue = 0;
                }

                FlashTaskbarIfInactive();

                TimeSpan totalElapsed = _stopwatch.Elapsed;
                bool wasCancelled = token.IsCancellationRequested;

                Action showSummary = () =>
                {
                    var dlg = new SummaryWindow(
                        wasCancelled,
                        totalElapsed,
                        successCount,
                        incompleteCount,
                        errorCount,
                        skippedFilesCount,
                        csvPath,
                        logPath,
                        errCsvPath)
                    {
                        Owner = this,
                        ShowActivated = IsActive
                    };
                    dlg.ShowDialog();
                    StopTaskbarFlash();
                    TaskbarInfo.ProgressState = TaskbarItemProgressState.None;
                    TaskbarInfo.ProgressValue = 0;
                };

                if (WindowState == WindowState.Minimized)
                {
                    // Если окно свёрнуто — не выводим оторванный диалог поверх рабочего стола;
                    // покажем его сразу по центру окна в момент разворачивания из панели задач
                    _pendingSummaryAction = showSummary;
                }
                else
                {
                    showSummary();
                }
            }
            catch (Exception ex)
            {
                StopProcessingTimer();
                LblCurrentFile.Text = "Текущий файл: Ошибка выполнения.";
                AppendUiLog($"Критическая ошибка: {ex.Message}");

                TaskbarInfo.ProgressValue = 1.0;
                TaskbarInfo.ProgressState = TaskbarItemProgressState.Error;
                FlashTaskbarIfInactive();

                string errText = ex.Message;
                Action showErr = () =>
                {
                    MessageBox.Show(this, $"Ошибка при выполнении: {errText}", "Ошибка", MessageBoxButton.OK, MessageBoxImage.Error);
                    StopTaskbarFlash();
                    TaskbarInfo.ProgressState = TaskbarItemProgressState.None;
                    TaskbarInfo.ProgressValue = 0;
                };

                if (WindowState == WindowState.Minimized)
                {
                    _pendingSummaryAction = showErr;
                }
                else
                {
                    showErr();
                }
            }
            finally
            {
                StopProcessingTimer();
                if (_pendingSummaryAction == null)
                {
                    StopTaskbarFlash();
                    TaskbarInfo.ProgressState = TaskbarItemProgressState.None;
                    TaskbarInfo.ProgressValue = 0;
                }
                SetUiBusyState(false);
            }
        }

        private void BtnCancel_Click(object sender, RoutedEventArgs e)
        {
            _cts?.Cancel();
            TaskbarInfo.ProgressState = TaskbarItemProgressState.Paused;
            AppendUiLog("Запрошена остановка пользователем. Дождитесь закрытия текущего файла...");
            BtnCancel.IsEnabled = false;
        }

        private void BtnAbout_Click(object sender, RoutedEventArgs e)
        {
            var about = new AboutWindow { Owner = this };
            about.ShowDialog();
        }

        private void AppendUiLog(string message)
        {
            TxtLog.AppendText($"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");
            TxtLog.ScrollToEnd();
        }

        private void StopProcessingTimer()
        {
            if (_stopwatch.IsRunning)
                _stopwatch.Stop();

            if (_uiTimer.IsEnabled)
                _uiTimer.Stop();

            LblTimer.Text = $"Время: {_stopwatch.Elapsed.ToString(@"hh\:mm\:ss")}";
        }

        private void SetUiBusyState(bool isBusy)
        {
            BtnStart.IsEnabled = !isBusy;
            BtnCancel.IsEnabled = isBusy;
            BtnBrowseSource.IsEnabled = !isBusy;
            BtnBrowseCsv.IsEnabled = !isBusy;
            TxtSourceFolder.IsEnabled = !isBusy;
            TxtOutputCsv.IsEnabled = !isBusy;
            CmbCalcMode.IsEnabled = !isBusy;
            CmbFileFilter.IsEnabled = !isBusy;
            CmbEncoding.IsEnabled = !isBusy;
        }
    }
}
