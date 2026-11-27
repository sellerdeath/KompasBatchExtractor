using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using KompasBatchExtractor.Models;
using KompasBatchExtractor.Services;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace KompasBatchExtractor
{
    public sealed partial class MainWindow : Window
    {
        public ObservableCollection<LogEntry> LogEntries { get; } = new ObservableCollection<LogEntry>();

        private readonly IntPtr _hwnd;
        private readonly ThemeHelper _themeHelper = new ThemeHelper();
        private readonly AppNotificationService _notifications = new AppNotificationService();
        private volatile bool _enableNotifications = true;
        private readonly Stopwatch _stopwatch = new Stopwatch();
        private readonly DispatcherQueueTimer _uiSyncTimer;
        private readonly SemaphoreSlim _dialogLock = new SemaphoreSlim(1, 1);

        // Потокобезопасные буферы между рабочим STA-потоком КОМПАС-3D и UI-потоком (исключают любые блокировки при сворачивании)
        private readonly ConcurrentQueue<LogEntry> _pendingLogs = new ConcurrentQueue<LogEntry>();
        private volatile int _processedFilesCount;
        private volatile int _totalFilesCount;
        private volatile int _exportedRowsCount;
        private volatile string _currentFileDisplay = "Ожидание запуска...";
        private volatile bool _isProcessing;

        private CancellationTokenSource _processCts;
        private CancellationTokenSource _scanCts;
        private List<string> _filesToProcess = new List<string>();
        private Func<Task> _pendingDeferredDialog;
        private AppThemePreference _currentThemePref = AppThemePreference.System;
        private bool _isInitialized;
        private Win10TopBorderFix _win10TopBorderFix;
        private bool _isClosed;

        public MainWindow()
        {
            InitializeComponent();

            _hwnd = WindowNative.GetWindowHandle(this);

            ConfigureWindowChromeAndBackdrop();

            // Единый UI-таймер (150 мс): обновляет секундомер, прогресс и батчами забирает логи без блокировки рабочего потока
            _uiSyncTimer = DispatcherQueue.CreateTimer();
            _uiSyncTimer.Interval = TimeSpan.FromMilliseconds(150);
            _uiSyncTimer.IsRepeating = true;
            _uiSyncTimer.Tick += UiSyncTimer_Tick;

            // Реакция на системную смену темы Windows (если выбран режим «Системная»)
            _themeHelper.SystemThemeChanged += () =>
            {
                DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
                {
                    if (!_isClosed && _currentThemePref == AppThemePreference.System)
                    {
                        ApplyCurrentTheme();
                    }
                });
            };

            // Обработка активации / разворачивания окна (снимаем подсветку и показываем отложенный итог)
            Activated += MainWindow_Activated;
            AppWindow.Changed += AppWindow_Changed;
            AppWindow.Closing += AppWindow_Closing;

            _notifications.ActionInvoked += OnNotificationActionInvoked;
            _notifications.Initialize();

            LoadSavedUserSettings();
            _isInitialized = true;

            ApplyCurrentTheme();
            ScheduleFileListScan(debounceMs: 0);
        }

        private void OnNotificationActionInvoked(string action, string csvPath)
        {
            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Normal, () =>
            {
                if (_isClosed)
                    return;

                if (string.Equals(action, "openFolder", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(csvPath))
                {
                    OpenOutputFolder(csvPath);
                    return;
                }

                // Разворачиваем окно из свёрнутого состояния и выводим на передний план
                if (AppWindow.Presenter is OverlappedPresenter p && p.State == OverlappedPresenterState.Minimized)
                    p.Restore();

                Activate();
                TaskbarHelper.StopFlash(_hwnd);
                TryTriggerPendingDialog();
            });
        }

        private void ConfigureWindowChromeAndBackdrop()
        {
            try
            {
                if (MicaController.IsSupported())
                    SystemBackdrop = new MicaBackdrop { Kind = MicaKind.Base };
                else if (DesktopAcrylicController.IsSupported())
                    SystemBackdrop = new DesktopAcrylicBackdrop();
            }
            catch { }

            try
            {
                string icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppLogo.ico");
                if (File.Exists(icoPath))
                    AppWindow.SetIcon(icoPath);
            }
            catch { }

            if (AppWindowTitleBar.IsCustomizationSupported())
            {
                ExtendsContentIntoTitleBar = true;
                SetTitleBar(AppTitleBar);
            }

            _win10TopBorderFix = Win10TopBorderFix.AttachIfNeeded(_hwnd);
            UpdateWin10TopBorderVisibility();

            if (AppWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.PreferredMinimumWidth = 760;
                presenter.PreferredMinimumHeight = 640;
            }

            AppWindow.Resize(new SizeInt32(860, 740));
            CenterOnPrimaryDisplay();
        }

        private void CenterOnPrimaryDisplay()
        {
            try
            {
                var displayArea = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
                if (displayArea != null)
                {
                    var workArea = displayArea.WorkArea;
                    int x = workArea.X + (workArea.Width - AppWindow.Size.Width) / 2;
                    int y = workArea.Y + (workArea.Height - AppWindow.Size.Height) / 2;
                    AppWindow.Move(new PointInt32(Math.Max(workArea.X, x), Math.Max(workArea.Y, y)));
                }
            }
            catch { }
        }

        private void ApplyCurrentTheme()
        {
            _themeHelper.ApplyTheme(RootGrid, AppWindow, _hwnd, _currentThemePref);
        }

        private void CmbTheme_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_isInitialized)
                return;

            int idx = CmbTheme.SelectedIndex;
            _currentThemePref = idx switch
            {
                1 => AppThemePreference.Light,
                2 => AppThemePreference.Dark,
                _ => AppThemePreference.System
            };

            ApplyCurrentTheme();
            SaveCurrentUserSettings();
        }

        private void ChkNotifications_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_isInitialized)
                return;

            _enableNotifications = ChkNotifications.IsChecked == true;
            SaveCurrentUserSettings();
        }

        private void MainWindow_Activated(object sender, WindowActivatedEventArgs args)
        {
            if (args.WindowActivationState != WindowActivationState.Deactivated)
            {
                TaskbarHelper.StopFlash(_hwnd);
                TryTriggerPendingDialog();
            }
        }

        private void UpdateWin10TopBorderVisibility()
        {
            if (Win10TopBorder == null)
                return;

            if (TaskbarHelper.IsWindows11OrGreater)
            {
                Win10TopBorder.Visibility = Visibility.Collapsed;
                return;
            }

            bool isMaximized = AppWindow.Presenter is OverlappedPresenter p && p.State == OverlappedPresenterState.Maximized;
            Win10TopBorder.Visibility = isMaximized ? Visibility.Collapsed : Visibility.Visible;
        }

        private void AppWindow_Changed(AppWindow sender, AppWindowChangedEventArgs args)
        {
            if (args.DidPresenterChange || args.DidSizeChange)
            {
                UpdateWin10TopBorderVisibility();
            }

            if (args.DidPresenterChange && !IsWindowMinimized())
            {
                TryTriggerPendingDialog();
            }
        }

        private void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
        {
            // В WinUI 3 нельзя открывать асинхронный ContentDialog в Closing — отменяем работу и сохраняем настройки синхронно
            _isClosed = true;
            _scanCts?.Cancel();
            _processCts?.Cancel();
            StopProcessingTimer();
            TaskbarHelper.StopFlash(_hwnd);
            TaskbarHelper.ClearProgress(_hwnd);
            _win10TopBorderFix?.Dispose();
            _notifications.Dispose();
            SaveCurrentUserSettings();
        }

        private bool IsWindowMinimized()
        {
            if (AppWindow.Presenter is OverlappedPresenter p && p.State == OverlappedPresenterState.Minimized)
                return true;

            return TaskbarHelper.IsMinimized(_hwnd);
        }

        private void TryTriggerPendingDialog()
        {
            if (_isClosed || _pendingDeferredDialog == null || IsWindowMinimized())
                return;

            var factory = _pendingDeferredDialog;
            _pendingDeferredDialog = null;

            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Normal, async () =>
            {
                if (_isClosed)
                    return;

                TaskbarHelper.StopFlash(_hwnd);
                await factory();
            });
        }

        private void LoadSavedUserSettings()
        {
            var s = CsvAndLogWriter.LoadSettings();

            CmbCalcMode.SelectedIndex = Math.Clamp(s.CalcModeIndex, 0, 1);
            CmbFileFilter.SelectedIndex = Math.Clamp(s.FileFilterIndex, 0, 2);
            CmbEncoding.SelectedIndex = Math.Clamp(s.EncodingIndex, 0, 1);

            int themeIdx = Math.Clamp(s.ThemeModeIndex, 0, 2);
            _currentThemePref = (AppThemePreference)themeIdx;
            CmbTheme.SelectedIndex = themeIdx;

            _enableNotifications = s.EnableNotifications;
            ChkNotifications.IsChecked = s.EnableNotifications;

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
                EncodingIndex = CmbEncoding.SelectedIndex,
                ThemeModeIndex = (int)_currentThemePref,
                EnableNotifications = _enableNotifications
            });
        }

        private async void BtnBrowseSource_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var picker = new FolderPicker
                {
                    SuggestedStartLocation = PickerLocationId.DocumentsLibrary
                };
                picker.FileTypeFilter.Add("*");
                InitializeWithWindow.Initialize(picker, _hwnd);

                var folder = await picker.PickSingleFolderAsync();
                if (folder != null)
                {
                    TxtSourceFolder.Text = folder.Path;
                    TxtOutputCsv.Text = Path.Combine(folder.Path, $"Габариты_и_МЦХ_{DateTime.Now:yyyyMMdd_HHmm}.csv");
                }
            }
            catch (Exception ex)
            {
                await ShowSimpleMessageAsync("Ошибка выбора папки", ex.Message);
            }
        }

        private async void BtnBrowseCsv_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var picker = new FileSavePicker
                {
                    SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                    SuggestedFileName = Path.GetFileNameWithoutExtension(TxtOutputCsv.Text) is { Length: > 0 } name
                        ? name
                        : $"Габариты_и_МЦХ_{DateTime.Now:yyyyMMdd_HHmm}"
                };
                picker.FileTypeChoices.Add("CSV файлы", new List<string> { ".csv" });
                InitializeWithWindow.Initialize(picker, _hwnd);

                var file = await picker.PickSaveFileAsync();
                if (file != null)
                {
                    TxtOutputCsv.Text = file.Path;
                }
            }
            catch (Exception ex)
            {
                await ShowSimpleMessageAsync("Ошибка выбора файла", ex.Message);
            }
        }

        private void TxtSourceFolder_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_isInitialized)
                ScheduleFileListScan(debounceMs: 250);
        }

        private void CmbFileFilter_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isInitialized)
                ScheduleFileListScan(debounceMs: 0);
        }

        /// <summary>
        /// Асинхронный поиск моделей с debounce (не блокирует UI даже на медленных сетевых UNC-путях).
        /// </summary>
        private async void ScheduleFileListScan(int debounceMs)
        {
            _scanCts?.Cancel();
            var cts = new CancellationTokenSource();
            _scanCts = cts;
            var token = cts.Token;

            string folder = TxtSourceFolder.Text?.Trim() ?? string.Empty;
            int filterIdx = CmbFileFilter.SelectedIndex;

            try
            {
                if (debounceMs > 0)
                    await Task.Delay(debounceMs, token);

                if (string.IsNullOrEmpty(folder))
                {
                    _filesToProcess = new List<string>();
                    LblFoundFilesCount.Text = "Найдено файлов для чтения: 0";
                    SetScanningIndicator(false);
                    return;
                }

                SetScanningIndicator(true);
                LblFoundFilesCount.Text = "Сканирование папки...";

                var (files, error) = await Task.Run(() => ScanFolderFiles(folder, filterIdx, token), token);
                if (token.IsCancellationRequested)
                    return;

                if (!string.IsNullOrEmpty(error))
                {
                    _filesToProcess = new List<string>();
                    LblFoundFilesCount.Text = error;
                }
                else
                {
                    _filesToProcess = files;
                    LblFoundFilesCount.Text = $"Найдено файлов для чтения: {_filesToProcess.Count}";
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                if (!token.IsCancellationRequested)
                    SetScanningIndicator(false);
            }
        }

        private static (List<string> Files, string Error) ScanFolderFiles(string folder, int filterIdx, CancellationToken token)
        {
            try
            {
                if (!Directory.Exists(folder))
                    return (new List<string>(), "Найдено файлов для чтения: 0 (папка не найдена)");

                var list = new List<string>();
                foreach (string f in Directory.EnumerateFiles(folder, "*.*", SearchOption.TopDirectoryOnly))
                {
                    token.ThrowIfCancellationRequested();
                    string ext = Path.GetExtension(f).ToLowerInvariant();
                    bool match = filterIdx switch
                    {
                        1 => ext == ".m3d",
                        2 => ext == ".a3d",
                        _ => ext == ".m3d" || ext == ".a3d"
                    };
                    if (match)
                        list.Add(f);
                }
                return (list, null);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return (new List<string>(), $"Ошибка доступа к папке: {ex.Message}");
            }
        }

        private void SetScanningIndicator(bool active)
        {
            RingScanning.IsActive = active;
            RingScanning.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        }

        private static Task RunOnStaThreadAsync(Action action)
        {
            var tcs = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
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

        private void EnqueueLog(string message, LogSeverity severity = LogSeverity.Info)
        {
            _pendingLogs.Enqueue(new LogEntry
            {
                FormattedLine = $"[{DateTime.Now:HH:mm:ss}] {message}",
                Severity = severity
            });
        }

        private void UiSyncTimer_Tick(DispatcherQueueTimer sender, object args)
        {
            if (_isClosed)
                return;

            // Обновляем время только пока обработка активна
            if (_isProcessing)
            {
                LblTimer.Text = $"Время: {_stopwatch.Elapsed.ToString(@"hh\:mm\:ss")}";
                LblCurrentFile.Text = $"Текущий файл: {_currentFileDisplay}";

                int done = _processedFilesCount;
                int total = _totalFilesCount;
                int rows = _exportedRowsCount;

                PbProgress.Maximum = Math.Max(1, total);
                PbProgress.Value = done;
                LblProgressCounter.Text = $"Обработано файлов: {done} из {total} (выгружено строк/исполнений: {rows})";

                if (total > 0)
                {
                    bool cancelling = _processCts != null && _processCts.IsCancellationRequested;
                    TaskbarHelper.SetProgress(
                        _hwnd,
                        cancelling ? TaskbarProgressState.Paused : TaskbarProgressState.Normal,
                        (double)done / total);
                }
            }

            // Выгружаем до 120 записей лога за тик — UI не захлёбывается даже при тысячах деталей
            DrainPendingLogs(maxBatch: 120);
        }

        private void DrainPendingLogs(int maxBatch = int.MaxValue)
        {
            int drained = 0;
            LogEntry lastAdded = null;

            while (drained < maxBatch && _pendingLogs.TryDequeue(out var entry))
            {
                LogEntries.Add(entry);
                lastAdded = entry;
                drained++;
            }

            // Прокручиваем список вниз только когда окно не свёрнуто (экономит проходы layout в фоне)
            if (lastAdded != null && !IsWindowMinimized())
            {
                try { LstLog.ScrollIntoView(lastAdded); } catch { }
            }
        }

        private async void BtnStart_Click(object sender, RoutedEventArgs e)
        {
            SaveCurrentUserSettings();

            string folder = TxtSourceFolder.Text?.Trim() ?? string.Empty;
            int filterIdx = CmbFileFilter.SelectedIndex;

            // Актуальное сканирование папки в фоне перед стартом
            SetUiBusyState(true);
            SetScanningIndicator(true);
            LblCurrentFile.Text = "Текущий файл: Подготовка списка файлов...";

            var (filesSnapshot, scanError) = await Task.Run(() => ScanFolderFiles(folder, filterIdx, CancellationToken.None));
            SetScanningIndicator(false);

            if (!string.IsNullOrEmpty(scanError))
            {
                SetUiBusyState(false);
                LblCurrentFile.Text = "Текущий файл: Ожидание запуска...";
                await ShowSimpleMessageAsync("Внимание", scanError);
                return;
            }

            _filesToProcess = filesSnapshot;
            LblFoundFilesCount.Text = $"Найдено файлов для чтения: {filesSnapshot.Count}";

            if (filesSnapshot.Count == 0)
            {
                SetUiBusyState(false);
                LblCurrentFile.Text = "Текущий файл: Ожидание запуска...";
                await ShowSimpleMessageAsync("Внимание", "В выбранной папке нет подходящих файлов (*.m3d, *.a3d).");
                return;
            }

            if (string.IsNullOrWhiteSpace(TxtOutputCsv.Text))
            {
                SetUiBusyState(false);
                LblCurrentFile.Text = "Текущий файл: Ожидание запуска...";
                await ShowSimpleMessageAsync("Внимание", "Укажите путь сохранения CSV-файла.");
                return;
            }

            LogEntries.Clear();
            while (_pendingLogs.TryDequeue(out _)) { }

            var calcMode = CmbCalcMode.SelectedIndex == 0
                ? DimensionCalculationMode.CenterOfMassStabilityRule
                : DimensionCalculationMode.StandardRule2_1;
            bool useWin1251 = CmbEncoding.SelectedIndex == 1;
            string csvPath = TxtOutputCsv.Text.Trim();
            string logPath = Path.ChangeExtension(csvPath, ".log");
            string errCsvPath = CsvAndLogWriter.GetErrorsCsvPath(csvPath);

            var results = new List<ModelRecord>();

            _pendingDeferredDialog = null;
            _processedFilesCount = 0;
            _totalFilesCount = filesSnapshot.Count;
            _exportedRowsCount = 0;
            _currentFileDisplay = "Подключение к КОМПАС-3D v23...";
            _isProcessing = true;

            PbProgress.Maximum = filesSnapshot.Count;
            PbProgress.Value = 0;
            LblProgressCounter.Text = $"Обработано файлов: 0 из {filesSnapshot.Count}";
            LblTimer.Text = "Время: 00:00:00";

            TaskbarHelper.StopFlash(_hwnd);
            TaskbarHelper.SetProgress(_hwnd, TaskbarProgressState.Normal, 0.0);

            _processCts = new CancellationTokenSource();
            var token = _processCts.Token;

            _stopwatch.Restart();
            _uiSyncTimer.Start();

            EnqueueLog($"Запуск пакетной обработки. Всего файлов: {filesSnapshot.Count}");
            EnqueueLog($"Режим расчета L/W/H: {(calcMode == DimensionCalculationMode.CenterOfMassStabilityRule ? "По Центру Масс (устойчивость)" : "Правило п. 2.1 ТЗ")}");

            try
            {
                // Выносим COM-вызовы КОМПАС-3D и запись логов в выделенный STA-поток —
                // поток вообще не вызывает синхронный UI-диспетчер и не зависит от состояния окна
                await RunOnStaThreadAsync(() =>
                {
                    using var extractor = new KompasExtractorService();

                    for (int i = 0; i < filesSnapshot.Count; i++)
                    {
                        if (token.IsCancellationRequested)
                            break;

                        string currentFile = filesSnapshot[i];
                        _currentFileDisplay = Path.GetFileName(currentFile);

                        List<ModelRecord> fileRecords = extractor.ProcessFile(currentFile, calcMode);
                        results.AddRange(fileRecords);

                        foreach (var rec in fileRecords)
                        {
                            CsvAndLogWriter.AppendLog(logPath, rec, useWin1251);

                            if (!rec.IsSuccess)
                                EnqueueLog($"[ОШИБКА] {rec.FileName} -> {rec.ErrorMessage}", LogSeverity.Error);
                            else if (!rec.IsCompositionComplete)
                                EnqueueLog($"[ВНИМАНИЕ: НЕПОЛНЫЙ СОСТАВ] {rec.FileName} ({rec.Marking}) -> L={rec.LengthMm} мм; W={rec.WidthMm} мм; H={rec.HeightMm} мм; M={rec.MassKg} кг | {rec.CompositionNote}", LogSeverity.Warning);
                            else
                                EnqueueLog($"[OK] {rec.FileName} ({rec.Marking}) -> L={rec.LengthMm} мм; W={rec.WidthMm} мм; H={rec.HeightMm} мм; M={rec.MassKg} кг", LogSeverity.Success);
                        }

                        _exportedRowsCount = results.Count;
                        _processedFilesCount = i + 1;
                    }

                    // Запись итоговых CSV также выполняется вне UI-потока
                    CsvAndLogWriter.WriteResultsCsv(csvPath, results, useWin1251);
                    CsvAndLogWriter.WriteErrorsCsv(errCsvPath, results, useWin1251);
                });

                // Фиксируем итоговое время и прогресс СТРОГО ДО показа итогового окна
                _isProcessing = false;
                StopProcessingTimer();

                int successCount = results.Count(r => r.IsSuccess);
                int errorCount = results.Count(r => !r.IsSuccess);
                int processedFilesCount = results.Select(r => r.FullPath).Distinct().Count();
                int skippedFilesCount = filesSnapshot.Count - processedFilesCount;
                int incompleteCount = results.Count(r => r.IsSuccess && !r.IsCompositionComplete);
                bool wasCancelled = token.IsCancellationRequested;
                TimeSpan totalElapsed = _stopwatch.Elapsed;

                PbProgress.Value = _processedFilesCount;
                LblProgressCounter.Text = $"Обработано файлов: {_processedFilesCount} из {filesSnapshot.Count} (выгружено строк/исполнений: {results.Count})";
                LblCurrentFile.Text = wasCancelled
                    ? "Текущий файл: Обработка прервана пользователем."
                    : "Текущий файл: Обработка завершена.";

                string summary = $"Завершено! Успешно строк: {successCount} (из них с неполным составом: {incompleteCount}) | С ошибками: {errorCount} | Пропущено файлов: {skippedFilesCount}";
                EnqueueLog("--------------------------------------------------");
                EnqueueLog(summary, errorCount > 0 ? LogSeverity.Warning : LogSeverity.Success);
                EnqueueLog($"Итоговый CSV: {csvPath}");
                EnqueueLog($"Лог-файл: {logPath}");
                if (errorCount > 0)
                    EnqueueLog($"Файл ошибок: {errCsvPath}", LogSeverity.Error);

                DrainPendingLogs();

                // Обновляем статус панели задач и подсвечиваем значок, если окно неактивно/свёрнуто
                if (wasCancelled)
                    TaskbarHelper.SetProgress(_hwnd, TaskbarProgressState.Paused, 1.0);
                else if (successCount == 0 && errorCount > 0)
                    TaskbarHelper.SetProgress(_hwnd, TaskbarProgressState.Error, 1.0);
                else if (errorCount > 0)
                    TaskbarHelper.SetProgress(_hwnd, TaskbarProgressState.Paused, 1.0);
                else
                    TaskbarHelper.ClearProgress(_hwnd);

                TaskbarHelper.FlashIfInactive(_hwnd);
                if (_enableNotifications && !TaskbarHelper.IsForeground(_hwnd))
                {
                    _notifications.ShowCompletion(
                        wasCancelled,
                        totalElapsed,
                        successCount,
                        incompleteCount,
                        errorCount,
                        csvPath);
                }

                Func<Task> showSummary = async () =>
                {
                    await ShowSummaryDialogAsync(
                        wasCancelled,
                        totalElapsed,
                        successCount,
                        incompleteCount,
                        errorCount,
                        skippedFilesCount,
                        csvPath,
                        logPath,
                        errCsvPath);

                    TaskbarHelper.StopFlash(_hwnd);
                    TaskbarHelper.ClearProgress(_hwnd);
                };

                if (IsWindowMinimized())
                {
                    // Не открываем ContentDialog поверх свёрнутого окна — покажем при разворачивании
                    _pendingDeferredDialog = showSummary;
                }
                else
                {
                    await showSummary();
                }
            }
            catch (Exception ex)
            {
                _isProcessing = false;
                StopProcessingTimer();
                LblCurrentFile.Text = "Текущий файл: Ошибка выполнения.";
                EnqueueLog($"Критическая ошибка: {ex.Message}", LogSeverity.Error);
                DrainPendingLogs();

                TaskbarHelper.SetProgress(_hwnd, TaskbarProgressState.Error, 1.0);
                TaskbarHelper.FlashIfInactive(_hwnd);
                if (_enableNotifications && !TaskbarHelper.IsForeground(_hwnd))
                {
                    _notifications.ShowError(ex.Message);
                }

                string errMsg = ex.Message;
                Func<Task> showError = async () =>
                {
                    await ShowSimpleMessageAsync("Ошибка выполнения", errMsg);
                    TaskbarHelper.StopFlash(_hwnd);
                    TaskbarHelper.ClearProgress(_hwnd);
                };

                if (IsWindowMinimized())
                {
                    _pendingDeferredDialog = showError;
                }
                else
                {
                    await showError();
                }
            }
            finally
            {
                _isProcessing = false;
                StopProcessingTimer();
                if (_pendingDeferredDialog == null)
                {
                    TaskbarHelper.StopFlash(_hwnd);
                    TaskbarHelper.ClearProgress(_hwnd);
                }
                SetUiBusyState(false);
            }
        }

        private void BtnCancel_Click(object sender, RoutedEventArgs e)
        {
            _processCts?.Cancel();
            TaskbarHelper.SetProgress(
                _hwnd,
                TaskbarProgressState.Paused,
                _totalFilesCount > 0 ? (double)_processedFilesCount / _totalFilesCount : 0.0);
            EnqueueLog("Запрошена остановка пользователем. Дождитесь закрытия текущего файла...", LogSeverity.Warning);
            DrainPendingLogs();
            BtnCancel.IsEnabled = false;
        }

        private void BtnCopyLog_Click(object sender, RoutedEventArgs e)
        {
            if (LogEntries.Count == 0)
                return;

            try
            {
                var sb = new StringBuilder();
                foreach (var item in LogEntries)
                    sb.AppendLine(item.FormattedLine);

                var dp = new DataPackage();
                dp.SetText(sb.ToString());
                Clipboard.SetContent(dp);
            }
            catch { }
        }

        private async void BtnAbout_Click(object sender, RoutedEventArgs e)
        {
            await ShowAboutDialogAsync();
        }

        private void StopProcessingTimer()
        {
            if (_stopwatch.IsRunning)
                _stopwatch.Stop();

            if (_uiSyncTimer.IsRunning)
                _uiSyncTimer.Stop();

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

        // =========================================================================
        // Модальные WinUI 3 ContentDialog-окна (строго синхронизированы с темой и защищены от одновременного открытия)
        // =========================================================================

        private ElementTheme GetEffectiveTheme()
        {
            if (RootGrid.ActualTheme == ElementTheme.Dark || RootGrid.ActualTheme == ElementTheme.Light)
                return RootGrid.ActualTheme;

            return _themeHelper.ResolveEffectiveTheme(_currentThemePref);
        }

        private Brush GetThemeBrush(string key)
        {
            string themeKey = GetEffectiveTheme() == ElementTheme.Dark ? "Dark" : "Light";

            if (Application.Current.Resources.ThemeDictionaries.TryGetValue(themeKey, out object dictObj) &&
                dictObj is ResourceDictionary themeDict &&
                themeDict.TryGetValue(key, out object themedVal) &&
                themedVal is Brush themedBrush)
            {
                return themedBrush;
            }

            if (Application.Current.Resources.TryGetValue(key, out object fallbackVal) &&
                fallbackVal is Brush fallbackBrush)
            {
                return fallbackBrush;
            }

            return null;
        }

        private async Task<ContentDialogResult> ShowDialogSerializedAsync(Func<ContentDialog> factory)
        {
            if (_isClosed || RootGrid.XamlRoot == null)
                return ContentDialogResult.None;

            await _dialogLock.WaitAsync();
            try
            {
                if (_isClosed || RootGrid.XamlRoot == null)
                    return ContentDialogResult.None;

                ContentDialog dialog = factory();
                dialog.XamlRoot = RootGrid.XamlRoot;
                dialog.RequestedTheme = GetEffectiveTheme();

                if (Application.Current.Resources.TryGetValue("DefaultContentDialogStyle", out object styleObj) && styleObj is Style st)
                    dialog.Style = st;

                return await dialog.ShowAsync();
            }
            catch
            {
                return ContentDialogResult.None;
            }
            finally
            {
                _dialogLock.Release();
            }
        }

        private Task ShowSimpleMessageAsync(string title, string message)
        {
            return ShowDialogSerializedAsync(() => new ContentDialog
            {
                Title = title,
                Content = new TextBlock
                {
                    Text = message,
                    TextWrapping = TextWrapping.Wrap
                },
                CloseButtonText = "ОК",
                DefaultButton = ContentDialogButton.Close
            });
        }

        private async Task ShowSummaryDialogAsync(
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
            var res = await ShowDialogSerializedAsync(() =>
            {
                var panel = new StackPanel { Spacing = 12, MinWidth = 420 };

                panel.Children.Add(new TextBlock
                {
                    Text = $"Затрачено времени: {elapsed.ToString(@"hh\:mm\:ss")}",
                    Foreground = GetThemeBrush("DialogSecondaryTextBrush")
                });

                var statsGrid = new Grid { RowSpacing = 6, ColumnSpacing = 16 };
                statsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                statsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                void AddStatRow(int rowIdx, string label, string value, string brushResourceKey = null)
                {
                    statsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                    var tbLabel = new TextBlock { Text = label };
                    Grid.SetRow(tbLabel, rowIdx);
                    Grid.SetColumn(tbLabel, 0);

                    var tbVal = new TextBlock
                    {
                        Text = value,
                        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                        HorizontalAlignment = HorizontalAlignment.Right
                    };
                    if (!string.IsNullOrEmpty(brushResourceKey))
                    {
                        Brush brush = GetThemeBrush(brushResourceKey);
                        if (brush != null)
                            tbVal.Foreground = brush;
                    }
                    Grid.SetRow(tbVal, rowIdx);
                    Grid.SetColumn(tbVal, 1);

                    statsGrid.Children.Add(tbLabel);
                    statsGrid.Children.Add(tbVal);
                }

                AddStatRow(0, "Успешно строк (с учётом исполнений):", successCount.ToString(), "LogSuccessBrush");
                AddStatRow(1, "Из них с неполным составом:", incompleteCount.ToString(), incompleteCount > 0 ? "LogWarningBrush" : null);
                AddStatRow(2, "С ошибками:", errorCount.ToString(), errorCount > 0 ? "LogErrorBrush" : null);
                AddStatRow(3, "Пропущено файлов:", skippedCount.ToString());

                panel.Children.Add(new Border
                {
                    Background = GetThemeBrush("DialogCardBackgroundBrush"),
                    BorderBrush = GetThemeBrush("DialogCardBorderBrush"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(12, 10, 12, 10),
                    Child = statsGrid
                });

                var filesPanel = new StackPanel { Spacing = 2 };
                filesPanel.Children.Add(new TextBlock
                {
                    Text = "Сформированные файлы:",
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
                });
                filesPanel.Children.Add(new TextBlock
                {
                    Text = $"CSV: {Path.GetFileName(csvPath)}",
                    FontSize = 12,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
                filesPanel.Children.Add(new TextBlock
                {
                    Text = $"Лог: {Path.GetFileName(logPath)}",
                    FontSize = 12,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
                if (errorCount > 0 && !string.IsNullOrWhiteSpace(errorsCsvPath))
                {
                    var errTb = new TextBlock
                    {
                        Text = $"Ошибки: {Path.GetFileName(errorsCsvPath)}",
                        FontSize = 12,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    };
                    Brush brush = GetThemeBrush("LogErrorBrush");
                    if (brush != null)
                        errTb.Foreground = brush;
                    filesPanel.Children.Add(errTb);
                }
                panel.Children.Add(filesPanel);

                return new ContentDialog
                {
                    Title = wasCancelled ? "Обработка прервана пользователем" : "Обработка завершена",
                    Content = panel,
                    PrimaryButtonText = "Открыть папку",
                    CloseButtonText = "ОК",
                    DefaultButton = ContentDialogButton.Close
                };
            });

            if (res == ContentDialogResult.Primary)
            {
                OpenOutputFolder(csvPath);
            }
        }

        private static void OpenOutputFolder(string csvPath)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(csvPath) && File.Exists(csvPath))
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{csvPath}\"")
                    {
                        UseShellExecute = true
                    });
                }
                else
                {
                    string dir = Path.GetDirectoryName(csvPath);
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

        private async Task ShowAboutDialogAsync()
        {
            var asm = Assembly.GetExecutingAssembly();

            string infoVersion = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(infoVersion))
            {
                int plusIdx = infoVersion.IndexOf('+');
                if (plusIdx > 0) infoVersion = infoVersion.Substring(0, plusIdx);
            }
            string version = !string.IsNullOrWhiteSpace(infoVersion)
                ? infoVersion
                : asm.GetName().Version?.ToString(3) ?? "2.0.1";

            string author = asm.GetCustomAttributes<AssemblyMetadataAttribute>()
                .FirstOrDefault(a => a.Key == "Author")?.Value;
            if (string.IsNullOrWhiteSpace(author))
                author = "Пирогов Е.М.";

            string copyright = asm.GetCustomAttribute<AssemblyCopyrightAttribute>()?.Copyright;
            if (string.IsNullOrWhiteSpace(copyright))
                copyright = $"Copyright © 2026 {author}";

            string license = asm.GetCustomAttributes<AssemblyMetadataAttribute>()
                .FirstOrDefault(a => a.Key == "License")?.Value;
            if (string.IsNullOrWhiteSpace(license))
                license = "PolyForm Noncommercial 1.0.0";

            var result = await ShowDialogSerializedAsync(() =>
            {
                var root = new StackPanel { Spacing = 12, MinWidth = 440 };

                // Шапка
                var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
                header.Children.Add(new Image
                {
                    Source = new BitmapImage(new Uri("ms-appx:///Assets/AppLogo.png")),
                    Width = 44,
                    Height = 44,
                    VerticalAlignment = VerticalAlignment.Center
                });
                var titleStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
                titleStack.Children.Add(new TextBlock
                {
                    Text = "KompasBatchExtractor",
                    FontSize = 18,
                    FontWeight = Microsoft.UI.Text.FontWeights.Bold
                });
                titleStack.Children.Add(new TextBlock
                {
                    Text = "Извлечение габаритных размеров и МЦХ из моделей КОМПАС-3D v23",
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = GetThemeBrush("DialogSecondaryTextBrush")
                });
                header.Children.Add(titleStack);
                root.Children.Add(header);

                // Метаданные
                var infoGrid = new Grid { RowSpacing = 6, ColumnSpacing = 12 };
                infoGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(105) });
                infoGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                void AddMetaRow(int idx, string key, UIElement val)
                {
                    infoGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                    var k = new TextBlock
                    {
                        Text = key,
                        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    Grid.SetRow(k, idx);
                    Grid.SetColumn(k, 0);
                    Grid.SetRow((FrameworkElement)val, idx);
                    Grid.SetColumn((FrameworkElement)val, 1);
                    infoGrid.Children.Add(k);
                    infoGrid.Children.Add(val);
                }

                AddMetaRow(0, "Версия:", new TextBlock { Text = version, VerticalAlignment = VerticalAlignment.Center });
                AddMetaRow(1, "Автор:", new TextBlock { Text = author, VerticalAlignment = VerticalAlignment.Center });
                AddMetaRow(2, "Платформа:", new TextBlock { Text = "КОМПАС-3D v23 (API7 / API5) • WinUI 3 • .NET 10 (x64)", TextWrapping = TextWrapping.Wrap });

                var licLink = new HyperlinkButton
                {
                    Content = $"{license} (SPDX онлайн)",
                    NavigateUri = new Uri(LegalTextProvider.SpdxLicenseUrl),
                    Padding = new Thickness(0)
                };
                AddMetaRow(3, "Лицензия:", licLink);

                root.Children.Add(new Border
                {
                    Background = GetThemeBrush("DialogCardBackgroundBrush"),
                    BorderBrush = GetThemeBrush("DialogCardBorderBrush"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(12, 10, 12, 10),
                    Child = infoGrid
                });

                // Правовые условия
                var legalStack = new StackPanel { Spacing = 4 };
                legalStack.Children.Add(new TextBlock
                {
                    Text = copyright,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    FontSize = 12
                });
                legalStack.Children.Add(new TextBlock
                {
                    Text = "Бесплатное использование, изучение и модификация разрешены только в личных, учебных и иных некоммерческих целях. Коммерческое и корпоративное использование без письменного разрешения автора запрещено.",
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = GetThemeBrush("DialogSecondaryTextBrush")
                });
                legalStack.Children.Add(new TextBlock
                {
                    Text = "Сторонние компоненты: КОМПАС-3D SDK (ООО «АСКОН»), Microsoft.WindowsAppSDK (MIT).",
                    FontSize = 11,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = GetThemeBrush("DialogTertiaryTextBrush")
                });
                root.Children.Add(legalStack);

                return new ContentDialog
                {
                    Title = "О программе",
                    Content = root,
                    PrimaryButtonText = "Текст лицензии (офлайн)...",
                    CloseButtonText = "Закрыть",
                    DefaultButton = ContentDialogButton.Close
                };
            });

            if (result == ContentDialogResult.Primary)
            {
                await ShowOfflineLicenseDialogAsync();
            }
        }

        private async Task ShowOfflineLicenseDialogAsync()
        {
            string licenseText = LegalTextProvider.GetLicenseText();
            string noticeText = LegalTextProvider.GetNoticeText();
            bool isNoticeSelected = false;

            var res = await ShowDialogSerializedAsync(() =>
            {
                var container = new StackPanel { Spacing = 10, MinWidth = 480 };

                var selectorBar = new SelectorBar();
                var itemLicense = new SelectorBarItem { Text = "Лицензия (LICENSE)", IsSelected = true };
                var itemNotice = new SelectorBarItem { Text = "Сторонние компоненты (NOTICE)" };
                selectorBar.Items.Add(itemLicense);
                selectorBar.Items.Add(itemNotice);

                var tbContent = new TextBlock
                {
                    Text = licenseText,
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true,
                    FontFamily = new FontFamily("Consolas"),
                    FontSize = 12
                };

                var scrollViewer = new ScrollViewer
                {
                    Height = 340,
                    Padding = new Thickness(12),
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                    Content = tbContent
                };

                selectorBar.SelectionChanged += (s, args) =>
                {
                    isNoticeSelected = ReferenceEquals(s.SelectedItem, itemNotice);
                    tbContent.Text = isNoticeSelected ? noticeText : licenseText;
                    scrollViewer.ChangeView(null, 0, null, disableAnimation: true);
                };

                var border = new Border
                {
                    Background = GetThemeBrush("DialogSurfaceBackgroundBrush"),
                    BorderBrush = GetThemeBrush("DialogSurfaceBorderBrush"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Child = scrollViewer
                };

                container.Children.Add(selectorBar);
                container.Children.Add(border);

                return new ContentDialog
                {
                    Title = "Лицензия и правовые сведения (офлайн)",
                    Content = container,
                    PrimaryButtonText = "Копировать текст",
                    SecondaryButtonText = "Открыть в SPDX...",
                    CloseButtonText = "Закрыть",
                    DefaultButton = ContentDialogButton.Close
                };
            });

            if (res == ContentDialogResult.Primary)
            {
                try
                {
                    var dp = new DataPackage();
                    dp.SetText(isNoticeSelected ? noticeText : licenseText);
                    Clipboard.SetContent(dp);
                }
                catch { }
            }
            else if (res == ContentDialogResult.Secondary)
            {
                try
                {
                    Process.Start(new ProcessStartInfo(LegalTextProvider.SpdxLicenseUrl)
                    {
                        UseShellExecute = true
                    });
                }
                catch { }
            }
        }
    }
}
