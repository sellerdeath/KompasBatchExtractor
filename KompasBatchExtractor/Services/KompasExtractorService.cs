using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Kompas6API5;
using KompasAPI7;
using Kompas6Constants;
using Kompas6Constants3D;
using KompasBatchExtractor.Models;

namespace KompasBatchExtractor.Services
{
    public class KompasExtractorService : IDisposable
    {
        // Флаги размерности API5 (SDK v23, mtypes.html): ST_MIX_MM (0x1) | ST_MIX_KG (0x10)
        private const uint ST_MIX_MM_KG = 0x1u | 0x10u;

        private KompasObject _kompas5;
        private IApplication _kompasApp;
        private bool _createdByApp;

        public void EnsureConnected()
        {
            if (_kompasApp != null)
            {
                try
                {
                    _ = _kompasApp.Visible;
                    return;
                }
                catch (COMException)
                {
                    ResetComReferences();
                }
            }

            // 1. Пытаемся подключиться к уже запущенному КОМПАС-3D (API5 + API7 в одном процессе)
            _kompas5 = TryGetActiveObject("KOMPAS.Application.5") as KompasObject;
            if (_kompas5 != null)
            {
                _kompasApp = _kompas5.ksGetApplication7() as IApplication;
                _createdByApp = false;
            }

            if (_kompasApp == null)
            {
                _kompasApp = TryGetActiveObject("KOMPAS.Application.7") as IApplication;
                if (_kompasApp != null)
                {
                    _createdByApp = false;
                }
            }

            // 2. Если КОМПАС-3D не запущен — поднимаем фоновый экземпляр
            if (_kompasApp == null)
            {
                Type kompas5Type = Type.GetTypeFromProgID("KOMPAS.Application.5");
                if (kompas5Type != null)
                {
                    _kompas5 = (KompasObject)Activator.CreateInstance(kompas5Type);
                    _kompasApp = (IApplication)_kompas5.ksGetApplication7();
                }
                else
                {
                    Type kompas7Type = Type.GetTypeFromProgID("KOMPAS.Application.7");
                    if (kompas7Type == null)
                        throw new InvalidOperationException("КОМПАС-3D v23 не установлен или не зарегистрирован в системе.");

                    _kompasApp = (IApplication)Activator.CreateInstance(kompas7Type);
                }

                _kompasApp.Visible = false;
                _createdByApp = true;
            }

            // Подавляем модальные сообщения при пакетном чтении (ksHideMessageNo = 2)
            _kompasApp.HideMessage = ksHideMessageEnum.ksHideMessageNo;
        }

        /// <summary>
        /// Обрабатывает файл модели (*.m3d / *.a3d) и извлекает данные для всех его исполнений (IEmbodiment).
        /// </summary>
        public List<ModelRecord> ProcessFile(string filePath, DimensionCalculationMode calcMode)
        {
            var records = new List<ModelRecord>();
            var fileStartTime = DateTime.Now;
            string fileName = Path.GetFileName(filePath);
            bool isAssembly = string.Equals(Path.GetExtension(filePath), ".a3d", StringComparison.OrdinalIgnoreCase);
            string docType = isAssembly ? "Сборка" : "Деталь";

            IKompasDocument doc = null;

            try
            {
                if (!File.Exists(filePath))
                    throw new FileNotFoundException("Файл не найден или сетевой ресурс недоступен.");

                EnsureConnected();

                IDocuments docs = _kompasApp.Documents;
                // Открываем невидимым (Visible = false) и с ReadOnly = false, чтобы КОМПАС разрешал Calculate().
                // Неизменность файлов на диске гарантируется закрытием с kdDoNotSaveChanges без сохранения.
                doc = docs.Open(filePath, false, false);

                if (doc == null)
                    throw new InvalidOperationException("Не удалось открыть документ через API КОМПАС-3D (файл занят, поврежден или от более новой версии).");

                IKompasDocument3D doc3D = doc as IKompasDocument3D;
                if (doc3D == null)
                    throw new InvalidOperationException("Документ не является 3D-моделью.");

                IEmbodimentsManager embMgr = doc3D as IEmbodimentsManager;
                int embCount = (embMgr != null && embMgr.EmbodimentCount > 0) ? embMgr.EmbodimentCount : 1;
                int initialEmbIndex = embMgr != null ? embMgr.CurrentEmbodimentIndex : 0;

                for (int i = 0; i < embCount; i++)
                {
                    var embStartTime = DateTime.Now;
                    var rec = new ModelRecord
                    {
                        FullPath = filePath,
                        FileName = fileName,
                        DocumentType = docType
                    };

                    try
                    {
                        if (embMgr != null && embCount > 1)
                        {
                            embMgr.SetCurrentEmbodiment(i);
                        }

                        IPart7 topPart = doc3D.TopPart;
                        if (topPart == null)
                            throw new InvalidOperationException($"Не удалось получить IPart7 для исполнения #{i}.");

                        // 1. Чтение Обозначения и Наименования (без системных разделителей $|)
                        ExtractSystemProperties(topPart, embMgr, out string marking, out string name);
                        rec.Marking = marking;
                        rec.Name = name;

                        // 2. Проверка полноты состава сборки (отсутствующие / незагруженные / битые компоненты)
                        if (isAssembly || !topPart.Detail)
                        {
                            CheckAssemblyCompleteness(topPart, filePath, out bool isComplete, out string compNote);
                            rec.IsCompositionComplete = isComplete;
                            rec.CompositionNote = compNote;
                        }
                        else
                        {
                            rec.IsCompositionComplete = true;
                            rec.CompositionNote = string.Empty;
                        }

                        // 3. Расчет МЦХ (API7 IMassInertiaParam7 с автоматическим резервом через API5 ksPart)
                        ExtractMassInertia(
                            topPart,
                            out double massKg,
                            out double volumeMm3,
                            out double cxMm,
                            out double cyMm,
                            out double czMm);

                        double volumeM3 = volumeMm3 / 1_000_000_000.0; // перевод мм³ -> м³

                        // 4. Чтение габаритного параллелепипеда с исключением компоновочной геометрии (IsLayoutGeometry == true)
                        bool gabaritOk = ExtractGabaritExcludingLayoutGeometry(
                            doc3D,
                            topPart,
                            isAssembly,
                            out double x1, out double y1, out double z1,
                            out double x2, out double y2, out double z2);

                        if (!gabaritOk)
                            throw new InvalidOperationException("Не удалось получить габарит модели (в текущем исполнении отсутствуют твердые тела, кроме компоновочной геометрии).");

                        // 5. Вычисление L, W, H
                        var (L, W, H) = DimensionCalculator.Calculate(x1, y1, z1, x2, y2, z2, cxMm, cyMm, czMm, calcMode);

                        rec.LengthMm = L;
                        rec.WidthMm = W;
                        rec.HeightMm = H;
                        rec.MassKg = Math.Round(massKg, 4);
                        rec.VolumeM3 = Math.Round(volumeM3, 6);
                        rec.IsSuccess = true;
                    }
                    catch (Exception embEx)
                    {
                        rec.IsSuccess = false;
                        rec.ErrorMessage = $"Исполнение #{i}: {embEx.Message}";
                    }
                    finally
                    {
                        rec.ProcessingTime = DateTime.Now - embStartTime;
                        records.Add(rec);
                    }
                }

                if (embMgr != null && embCount > 1)
                {
                    try { embMgr.SetCurrentEmbodiment(initialEmbIndex); } catch { }
                }
            }
            catch (COMException comEx)
            {
                records.Add(new ModelRecord
                {
                    FullPath = filePath,
                    FileName = fileName,
                    DocumentType = docType,
                    IsSuccess = false,
                    ErrorMessage = $"Ошибка COM/API КОМПАС (0x{comEx.ErrorCode:X8}): {comEx.Message}",
                    ProcessingTime = DateTime.Now - fileStartTime
                });

                if ((uint)comEx.ErrorCode == 0x800706BA || (uint)comEx.ErrorCode == 0x80010105)
                {
                    ResetComReferences();
                }
            }
            catch (Exception ex)
            {
                records.Add(new ModelRecord
                {
                    FullPath = filePath,
                    FileName = fileName,
                    DocumentType = docType,
                    IsSuccess = false,
                    ErrorMessage = ex.Message,
                    ProcessingTime = DateTime.Now - fileStartTime
                });
            }
            finally
            {
                if (doc != null)
                {
                    try { doc.Close(DocumentCloseOptions.kdDoNotSaveChanges); } catch { }
                    ReleaseCom(doc);
                }
            }

            return records;
        }

        /// <summary>
        /// Рекурсивно проверяет все активные (не исключенные из расчета и не являющиеся компоновочной геометрией)
        /// компоненты сборки ТОЛЬКО на реальное отсутствие файлов на диске, незагруженное состояние (LoadState)
        /// или явные коды ошибок отсутствия файла/компонента (ErrorType3d).
        /// Ошибки сопряжений, эскизов и контекстных связей в загруженных подсборках НЕ вызывают статус «Неполный».
        /// </summary>
        private static void CheckAssemblyCompleteness(IPart7 rootPart, string assemblyFilePath, out bool isComplete, out string note)
        {
            var missingItems = new List<string>();
            int totalActiveComponents = 0;

            string rootDir = Path.GetDirectoryName(assemblyFilePath) ?? string.Empty;
            InspectSubPartsRecursive(rootPart, rootDir, rootDir, depth: 0, ref totalActiveComponents, missingItems);

            if (missingItems.Count == 0)
            {
                isComplete = true;
                note = string.Empty;
            }
            else
            {
                isComplete = false;
                var uniqueMissing = missingItems.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                const int maxShown = 10;
                string preview = string.Join(", ", uniqueMissing.Take(maxShown));
                if (uniqueMissing.Count > maxShown)
                    preview += $" и ещё {uniqueMissing.Count - maxShown}";

                note = $"Отсутствуют/не загружены компоненты ({missingItems.Count} из {totalActiveComponents}): {preview}";
            }
        }

        private static void InspectSubPartsRecursive(
            IPart7 parentPart,
            string parentDir,
            string rootDir,
            int depth,
            ref int totalActiveComponents,
            List<string> missingItems)
        {
            if (parentPart == null || depth > 24)
                return;

            var children = GetChildParts(parentPart);
            foreach (IPart7 child in children)
            {
                if (child == null)
                    continue;

                try
                {
                    IFeature7 feat = child as IFeature7;

                    // Если компонент штатно исключен из расчета конструктором — не считаем это ошибкой
                    if (feat != null && feat.Excluded)
                        continue;

                    // Компоновочная геометрия — вспомогательный объект, не участвует в проверке полноты состава
                    bool isLayout = false;
                    try { isLayout = child.IsLayoutGeometry; } catch { }
                    if (isLayout)
                        continue;

                    totalActiveComponents++;

                    bool isLocal = false;
                    bool isStandard = false;
                    ksLoadStateEnum loadState = ksLoadStateEnum.ksLUnknown;
                    string childFile = string.Empty;
                    int objectError = 0;

                    try { isLocal = child.IsLocal; } catch { }
                    try { isStandard = child.Standard; } catch { }
                    try { loadState = child.LoadState; } catch { }
                    try { childFile = child.FileName ?? string.Empty; } catch { }
                    if (feat != null)
                    {
                        try { objectError = feat.ObjectError; } catch { }
                    }

                    // 1. Компонент выгружен или не загружен ядром КОМПАС-3D
                    bool isUnloaded = loadState == ksLoadStateEnum.ksLUnload || loadState == ksLoadStateEnum.ksLUnknown;

                    // 2. На объекте стоит именно код ошибки отсутствующего файла/компонента/библиотеки
                    //    (ошибки сопряжений, эскизов и разрыва контекстных связей игнорируются)
                    bool isMissingError = IsMissingComponentErrorCode(objectError);

                    // 3. Для внешних (не локальных и не стандартных) компонентов проверяем физическое наличие файла на диске
                    bool fileMissing = false;
                    if (!isLocal && !isStandard)
                    {
                        if (string.IsNullOrWhiteSpace(childFile))
                        {
                            // Пустое имя файла считаем проблемой только если компонент не загружен полностью
                            fileMissing = loadState != ksLoadStateEnum.ksLCompletely;
                        }
                        else
                        {
                            fileMissing = !DoesComponentFileExist(childFile, parentDir, rootDir);
                        }
                    }

                    if (isUnloaded || isMissingError || fileMissing)
                    {
                        missingItems.Add(FormatComponentDisplayName(child, feat, childFile));
                    }
                    else if (!child.Detail)
                    {
                        // Подсборка реально загружена — рекурсивно проверяем ее дочерние компоненты,
                        // даже если на самой подсборке в родительской сборке есть ошибки сопряжений
                        string cleanPath = StripLibrarySuffix(childFile);
                        string subDir = !string.IsNullOrWhiteSpace(cleanPath)
                            ? (Path.GetDirectoryName(cleanPath) ?? parentDir)
                            : parentDir;
                        InspectSubPartsRecursive(child, subDir, rootDir, depth + 1, ref totalActiveComponents, missingItems);
                    }
                }
                catch
                {
                    missingItems.Add("Неизвестный компонент (ошибка чтения)");
                }
            }
        }

        /// <summary>
        /// Возвращает true только для кодов ErrorType3d (ksConstants3D.h), означающих отсутствие файла компонента или библиотеки моделей.
        /// </summary>
        private static bool IsMissingComponentErrorCode(int errorCode) => errorCode switch
        {
            55 => true, // et3dError55: Ошибка в определении имени файла
            60 => true, // et3dError60: Имя файла компонента сборки не определено
            70 => true, // et3dError70: Библиотека моделей не найдена
            73 => true, // et3dError73: Файл библиотеки моделей не найден
            75 => true, // et3dError75: Ошибка в имени файла библиотеки моделей
            76 => true, // et3dError76: Ошибка в имени модели для библиотеки моделей
            77 => true, // et3dError77: Доступ к модели в библиотеке моделей невозможен
            92 => true, // et3dError92: Компонент не найден
            _ => false
        };

        /// <summary>
        /// Отсекает суффикс имени модели внутри библиотеки КОМПАС (*.l3d|ModelName) для проверки наличия файла на диске.
        /// </summary>
        private static string StripLibrarySuffix(string rawPath)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
                return string.Empty;

            int pipeIdx = rawPath.IndexOf('|');
            return pipeIdx >= 0 ? rawPath.Substring(0, pipeIdx).Trim() : rawPath.Trim();
        }

        private static bool DoesComponentFileExist(string rawFileName, string parentDir, string rootDir)
        {
            string cleanPath = StripLibrarySuffix(rawFileName);
            if (string.IsNullOrWhiteSpace(cleanPath))
                return false;

            try
            {
                if (File.Exists(cleanPath))
                    return true;

                if (!Path.IsPathRooted(cleanPath) && !string.IsNullOrEmpty(parentDir))
                {
                    if (File.Exists(Path.Combine(parentDir, cleanPath)))
                        return true;
                }

                string fileNameOnly = Path.GetFileName(cleanPath);
                if (!string.IsNullOrEmpty(fileNameOnly))
                {
                    if (!string.IsNullOrEmpty(parentDir) && File.Exists(Path.Combine(parentDir, fileNameOnly)))
                        return true;

                    if (!string.IsNullOrEmpty(rootDir) &&
                        !string.Equals(rootDir, parentDir, StringComparison.OrdinalIgnoreCase) &&
                        File.Exists(Path.Combine(rootDir, fileNameOnly)))
                        return true;
                }
            }
            catch { }

            return false;
        }

        private static List<IPart7> GetChildParts(IPart7 parentPart)
        {
            var result = new List<IPart7>();

            try
            {
                IParts7 parts = parentPart.Parts;
                if (parts != null)
                {
                    int count = parts.Count;
                    for (int i = 0; i < count; i++)
                    {
                        IPart7 p = parts.Part[i];
                        if (p != null)
                            result.Add(p);
                    }
                }
            }
            catch
            {
                // Резервный способ через PartsEx(ksAllParts)
                try
                {
                    object raw = parentPart.PartsEx[(int)ksPart7CollectionTypeEnum.ksAllParts];
                    if (raw is Array arr)
                    {
                        foreach (object item in arr)
                        {
                            if (item is IPart7 p)
                                result.Add(p);
                        }
                    }
                    else if (raw is IPart7 single)
                    {
                        result.Add(single);
                    }
                }
                catch { }
            }

            return result;
        }

        private static string FormatComponentDisplayName(IPart7 part, IFeature7 feat, string filePath)
        {
            string label = string.Empty;
            try { label = feat?.Label ?? string.Empty; } catch { }
            label = CleanName(label);
            if (!string.IsNullOrWhiteSpace(label))
                return label;

            string m = string.Empty;
            string n = string.Empty;
            try { m = CleanMarking(part.Marking); } catch { }
            try { n = CleanName(part.Name); } catch { }

            string combined = $"{m} {n}".Trim();
            if (!string.IsNullOrWhiteSpace(combined))
                return combined;

            if (!string.IsNullOrWhiteSpace(filePath))
                return Path.GetFileName(filePath);

            return "Компонент без имени";
        }


        // Предельная разумная координата габарита в мм (10^9 мм = 1000 км).
        // Защищает от неинициализированного габарита ядра КОМПАС-3D (±1e300).
        private const double MaxValidCoordMm = 1e9;

        /// <summary>
        /// Проверяет, что координаты габаритного параллелепипеда корректны:
        /// конечные числа, в разумных пределах (защита от ±1e300) и без инверсии min/max.
        /// </summary>
        private static bool IsValidGabarit(
            double x1, double y1, double z1,
            double x2, double y2, double z2)
        {
            if (!double.IsFinite(x1) || !double.IsFinite(y1) || !double.IsFinite(z1) ||
                !double.IsFinite(x2) || !double.IsFinite(y2) || !double.IsFinite(z2))
                return false;

            if (Math.Abs(x1) >= MaxValidCoordMm || Math.Abs(y1) >= MaxValidCoordMm || Math.Abs(z1) >= MaxValidCoordMm ||
                Math.Abs(x2) >= MaxValidCoordMm || Math.Abs(y2) >= MaxValidCoordMm || Math.Abs(z2) >= MaxValidCoordMm)
                return false;

            // В КОМПАС-3D пустой/неинициализированный габарит часто имеет вид [+1e300, -1e300] (x1 > x2)
            if (x1 > x2 + 1e-6 || y1 > y2 + 1e-6 || z1 > z2 + 1e-6)
                return false;

            return true;
        }

        /// <summary>
        /// Получает габаритный параллелепипед модели без участия компоновочной геометрии (IPart7.IsLayoutGeometry == true).
        /// Обрабатывает только компоновочную геометрию верхнего уровня сборки, т.к. вложенная компоновка подсборок
        /// в КОМПАС-3D не передается в родительскую сборку и не участвует в ее габарите.
        /// </summary>
        private static bool ExtractGabaritExcludingLayoutGeometry(
            IKompasDocument3D doc3D,
            IPart7 topPart,
            bool isAssembly,
            out double x1, out double y1, out double z1,
            out double x2, out double y2, out double z2)
        {
            x1 = y1 = z1 = x2 = y2 = z2 = 0;

            // Для деталей компоновочная геометрия сборок не применима
            if (!isAssembly && topPart.Detail)
            {
                return topPart.GetGabarit(false, false, out x1, out y1, out z1, out x2, out y2, out z2)
                    && IsValidGabarit(x1, y1, z1, x2, y2, z2);
            }

            // Ищем активную компоновочную геометрию ТОЛЬКО на верхнем уровне открытой сборки
            var topLevelLayout = CollectTopLevelActiveLayoutParts(topPart);

            // Если компоновочной геометрии верхнего уровня нет — сразу берем точный габарит ядра КОМПАС
            if (topLevelLayout.Count == 0)
            {
                if (topPart.GetGabarit(false, false, out x1, out y1, out z1, out x2, out y2, out z2)
                    && IsValidGabarit(x1, y1, z1, x2, y2, z2))
                {
                    return true;
                }

                // Резервный обход только если ядро вернуло невалидный габарит (например, ±1e300)
                return TryComputeGabaritFromDirectComponents(topPart, out x1, out y1, out z1, out x2, out y2, out z2);
            }

            IKompasDocument3D1 doc3D1 = doc3D as IKompasDocument3D1;
            bool prevHideLayout = false;
            bool hideChanged = false;
            var excludedByUs = new List<IPart7>();

            try
            {
                if (doc3D1 != null)
                {
                    try
                    {
                        prevHideLayout = doc3D1.HideLayoutGeometry;
                        if (!prevHideLayout)
                        {
                            doc3D1.HideLayoutGeometry = true;
                            hideChanged = true;
                        }
                    }
                    catch { }
                }

                // 1. Временно исключаем компоновочную геометрию верхнего уровня из расчета
                if (doc3D1 != null)
                {
                    try { doc3D1.ExcludeObjects(topLevelLayout.ToArray(), true); } catch { }
                }

                foreach (IPart7 lp in topLevelLayout)
                {
                    IFeature7 feat = lp as IFeature7;
                    if (feat == null) continue;

                    try
                    {
                        if (!feat.Excluded)
                        {
                            feat.Excluded = true;
                            lp.Update();
                        }
                        if (feat.Excluded)
                            excludedByUs.Add(lp);
                    }
                    catch { }
                }

                // 2. Если вся компоновочная геометрия верхнего уровня исключена — берем точный габарит ядра КОМПАС
                if (excludedByUs.Count == topLevelLayout.Count)
                {
                    if (topPart.GetGabarit(false, false, out x1, out y1, out z1, out x2, out y2, out z2)
                        && IsValidGabarit(x1, y1, z1, x2, y2, z2))
                    {
                        return true;
                    }
                }

                // 3. Резервный расчет по прямым компонентам и собственным телам сборки
                //    (без повторного TransformPoint и с жесткой фильтрацией координат ±1e300)
                if (TryComputeGabaritFromDirectComponents(topPart, out x1, out y1, out z1, out x2, out y2, out z2))
                    return true;

                // 4. Крайний случай: если резервный расчет не нашел тел, возвращаем проверенный габарит сборки
                return topPart.GetGabarit(false, false, out x1, out y1, out z1, out x2, out y2, out z2)
                    && IsValidGabarit(x1, y1, z1, x2, y2, z2);
            }
            finally
            {
                // Возвращаем исходное состояние (важно при обходе нескольких исполнений)
                if (excludedByUs.Count > 0)
                {
                    if (doc3D1 != null)
                    {
                        try { doc3D1.ExcludeObjects(excludedByUs.ToArray(), false); } catch { }
                    }
                    foreach (IPart7 lp in excludedByUs)
                    {
                        try
                        {
                            IFeature7 feat = lp as IFeature7;
                            if (feat != null && feat.Excluded)
                            {
                                feat.Excluded = false;
                                lp.Update();
                            }
                        }
                        catch { }
                    }
                }

                if (hideChanged && doc3D1 != null)
                {
                    try { doc3D1.HideLayoutGeometry = prevHideLayout; } catch { }
                }
            }
        }

        private static List<IPart7> CollectTopLevelActiveLayoutParts(IPart7 topPart)
        {
            var result = new List<IPart7>();
            if (topPart == null)
                return result;

            foreach (IPart7 child in GetChildParts(topPart))
            {
                if (child == null) continue;

                try
                {
                    IFeature7 feat = child as IFeature7;
                    if (feat != null && feat.Excluded)
                        continue;

                    if (child.IsLayoutGeometry)
                        result.Add(child);
                }
                catch { }
            }

            return result;
        }

        /// <summary>
        /// Безопасный резервный расчет габарита сборки по ее прямым активным компонентам (кроме компоновочной геометрии)
        /// и собственным твердым телам. В открытой сборке IPart7.GetGabarit и IBody7.GetGabarit возвращают координаты
        /// в СК сборки, поэтому повторный TransformPoint не применяется, а невалидные/пустые габариты (±1e300) отсеиваются.
        /// </summary>
        private static bool TryComputeGabaritFromDirectComponents(
            IPart7 rootPart,
            out double minX, out double minY, out double minZ,
            out double maxX, out double maxY, out double maxZ)
        {
            double gx1 = double.PositiveInfinity, gy1 = double.PositiveInfinity, gz1 = double.PositiveInfinity;
            double gx2 = double.NegativeInfinity, gy2 = double.NegativeInfinity, gz2 = double.NegativeInfinity;
            bool hasAny = false;

            // 1. Собственные твердые тела сборки (например, сварные швы или сборочные операции)
            try
            {
                IFeature7 curFeat = rootPart as IFeature7;
                object rawBodies = curFeat?.ResultBodies;
                if (rawBodies != null)
                {
                    var bodies = new List<IBody7>();
                    if (rawBodies is Array arr)
                    {
                        foreach (object item in arr)
                            if (item is IBody7 b) bodies.Add(b);
                    }
                    else if (rawBodies is IBody7 single)
                    {
                        bodies.Add(single);
                    }

                    foreach (IBody7 body in bodies)
                    {
                        try
                        {
                            if (!body.IsSolid) continue;

                            IPart7 ownerPart = (body as IModelObject)?.Part;
                            if (ownerPart != null && ownerPart.IsLayoutGeometry)
                                continue;

                            if (body.GetGabarit(out double bx1, out double by1, out double bz1, out double bx2, out double by2, out double bz2)
                                && IsValidGabarit(bx1, by1, bz1, bx2, by2, bz2))
                            {
                                ExpandBounds(bx1, by1, bz1, bx2, by2, bz2,
                                    ref hasAny, ref gx1, ref gy1, ref gz1, ref gx2, ref gy2, ref gz2);
                            }
                        }
                        catch { }
                    }
                }
            }
            catch { }

            // 2. Прямые дочерние компоненты верхнего уровня (кроме компоновочной геометрии, исключенных, скрытых и незагруженных)
            foreach (IPart7 child in GetChildParts(rootPart))
            {
                if (child == null) continue;

                try
                {
                    IFeature7 feat = child as IFeature7;
                    if (feat != null && feat.Excluded) continue;
                    if (child.IsLayoutGeometry) continue;

                    bool hidden = false;
                    try { hidden = child.Hidden; } catch { }
                    if (hidden) continue;

                    ksLoadStateEnum loadState = ksLoadStateEnum.ksLCompletely;
                    try { loadState = child.LoadState; } catch { }
                    if (loadState == ksLoadStateEnum.ksLUnload || loadState == ksLoadStateEnum.ksLUnknown)
                        continue;

                    bool valid = true;
                    try { valid = child.Valid; } catch { }
                    if (!valid) continue;

                    if (child.GetGabarit(false, false, out double cx1, out double cy1, out double cz1, out double cx2, out double cy2, out double cz2)
                        && IsValidGabarit(cx1, cy1, cz1, cx2, cy2, cz2))
                    {
                        ExpandBounds(cx1, cy1, cz1, cx2, cy2, cz2,
                            ref hasAny, ref gx1, ref gy1, ref gz1, ref gx2, ref gy2, ref gz2);
                    }
                }
                catch { }
            }

            if (!hasAny || !IsValidGabarit(gx1, gy1, gz1, gx2, gy2, gz2))
            {
                minX = minY = minZ = maxX = maxY = maxZ = 0;
                return false;
            }

            minX = gx1; minY = gy1; minZ = gz1;
            maxX = gx2; maxY = gy2; maxZ = gz2;
            return true;
        }

        private static void ExpandBounds(
            double x1, double y1, double z1,
            double x2, double y2, double z2,
            ref bool hasAny,
            ref double gx1, ref double gy1, ref double gz1,
            ref double gx2, ref double gy2, ref double gz2)
        {
            if (x1 < gx1) gx1 = x1;
            if (y1 < gy1) gy1 = y1;
            if (z1 < gz1) gz1 = z1;
            if (x2 > gx2) gx2 = x2;
            if (y2 > gy2) gy2 = y2;
            if (z2 > gz2) gz2 = z2;
            hasAny = true;
        }

        private void ExtractMassInertia(
            IPart7 topPart,
            out double massKg,
            out double volumeMm3,
            out double cxMm,
            out double cyMm,
            out double czMm)
        {
            massKg = 0;
            volumeMm3 = 0;
            cxMm = 0;
            cyMm = 0;
            czMm = 0;

            IMassInertiaParam7 massParams = topPart as IMassInertiaParam7;
            bool api7Ok = false;
            string diagInfo = "IMassInertiaParam7 не поддерживается";

            if (massParams != null)
            {
                try
                {
                    massParams.LengthUnits = ksLengthUnitsEnum.ksLUnMM;
                    massParams.MassUnits = ksMassUnitsEnum.ksMUnKG;
                }
                catch { /* учтем фактические единицы ниже */ }

                bool calcOk = false;
                try { calcOk = massParams.Calculate(); } catch { }

                if (!calcOk && !massParams.Actual)
                {
                    try
                    {
                        topPart.Update();
                        calcOk = massParams.Calculate();
                    }
                    catch { }
                }

                ksLengthUnitsEnum lenUnits = massParams.LengthUnits;
                ksMassUnitsEnum massUnits = massParams.MassUnits;

                double lenToMm = GetLengthToMmFactor(lenUnits);
                double massToKg = GetMassToKgFactor(massUnits);

                double rawMass = massParams.Mass;
                if (rawMass <= 0)
                    rawMass = massParams.CalculateMass;

                double mKg = rawMass * massToKg;
                double vMm3 = massParams.Volume * lenToMm * lenToMm * lenToMm;

                bool unitsUnambiguous =
                    lenUnits != ksLengthUnitsEnum.ksLUnDocument &&
                    massUnits != ksMassUnitsEnum.ksMUnDocument;

                if ((calcOk || massParams.Actual || mKg > 0 || vMm3 > 0) && (mKg > 0 || vMm3 > 0) && unitsUnambiguous)
                {
                    massKg = mKg;
                    volumeMm3 = vMm3;
                    cxMm = massParams.Xc * lenToMm;
                    cyMm = massParams.Yc * lenToMm;
                    czMm = massParams.Zc * lenToMm;
                    api7Ok = true;
                }
                else
                {
                    diagInfo = $"API7: Calc={calcOk}, Actual={massParams.Actual}, Mass={massParams.Mass}, " +
                               $"CalcMass={massParams.CalculateMass}, Vol={massParams.Volume}, " +
                               $"Density={massParams.Density}, Material='{massParams.Material}', " +
                               $"LenUnits={lenUnits}, MassUnits={massUnits}";

                    if (mKg > 0 || vMm3 > 0)
                    {
                        massKg = mKg;
                        volumeMm3 = vMm3;
                        cxMm = massParams.Xc * lenToMm;
                        cyMm = massParams.Yc * lenToMm;
                        czMm = massParams.Zc * lenToMm;
                    }
                }
            }

            if (api7Ok)
                return;

            // Резервный расчет через API5: ksPart.CalcMassInertiaProperties(ST_MIX_MM | ST_MIX_KG)
            if (TryExtractMassInertiaApi5(topPart, out double m5, out double v5, out double x5, out double y5, out double z5))
            {
                massKg = m5;
                volumeMm3 = v5;
                cxMm = x5;
                cyMm = y5;
                czMm = z5;
                return;
            }

            if (massKg <= 0 && volumeMm3 <= 0)
            {
                throw new InvalidOperationException($"Не удалось рассчитать МЦХ ({diagInfo}).");
            }
        }

        private bool TryExtractMassInertiaApi5(
            IPart7 topPart,
            out double massKg,
            out double volumeMm3,
            out double cxMm,
            out double cyMm,
            out double czMm)
        {
            massKg = 0;
            volumeMm3 = 0;
            cxMm = 0;
            cyMm = 0;
            czMm = 0;

            try
            {
                if (_kompas5 == null)
                    _kompas5 = TryGetActiveObject("KOMPAS.Application.5") as KompasObject;

                if (_kompas5 == null)
                    return false;

                ksPart part5 = _kompas5.TransferInterface(topPart, (int)ksAPITypeEnum.ksAPI5Auto, 0) as ksPart;
                if (part5 == null)
                    return false;

                ksMassInertiaParam mip = part5.CalcMassInertiaProperties(ST_MIX_MM_KG) as ksMassInertiaParam;
                if (mip == null)
                    return false;

                double m = mip.m;
                double v = mip.v;
                if (m <= 0 && v <= 0)
                    return false;

                massKg = m;
                volumeMm3 = v;
                cxMm = mip.xc;
                cyMm = mip.yc;
                czMm = mip.zc;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static double GetLengthToMmFactor(ksLengthUnitsEnum units) => units switch
        {
            ksLengthUnitsEnum.ksLUnSM => 10.0,   // см -> мм
            ksLengthUnitsEnum.ksLUnMM => 1.0,    // мм -> мм
            ksLengthUnitsEnum.ksLUnDM => 100.0,  // дм -> мм
            ksLengthUnitsEnum.ksLUnM  => 1000.0, // м  -> мм
            _ => 1.0
        };

        private static double GetMassToKgFactor(ksMassUnitsEnum units) => units switch
        {
            ksMassUnitsEnum.ksMUnGR => 0.001,    // г  -> кг
            ksMassUnitsEnum.ksMUnKG => 1.0,      // кг -> кг
            ksMassUnitsEnum.ksMUnT  => 1000.0,   // т  -> кг
            _ => 1.0
        };

        private void ExtractSystemProperties(IPart7 topPart, IEmbodimentsManager embMgr, out string marking, out string name)
        {
            marking = string.Empty;
            name = string.Empty;

            // 1. Для Обозначения сначала используем IEmbodimentsManager с AddSystemDelimer = false
            //    (возвращает чистое полное обозначение с номером исполнения без системных разделителей $|).
            if (embMgr != null)
            {
                try
                {
                    marking = embMgr.GetCurrentEmbodimentMarking(ksVariantMarkingTypeEnum.ksVMFullMarking, false) ?? string.Empty;
                }
                catch { }
            }

            if (string.IsNullOrWhiteSpace(marking))
            {
                try { marking = topPart.Marking ?? string.Empty; } catch { }
            }

            // 2. Чтение системных свойств через IPropertyMng / IPropertyKeeper (BaseUnit = false — отформатированное значение)
            IPropertyMng propMng = _kompasApp as IPropertyMng;
            IPropertyKeeper keeper = topPart as IPropertyKeeper;

            if (propMng != null && keeper != null)
            {
                try
                {
                    if (string.IsNullOrWhiteSpace(marking))
                    {
                        _Property propMarking = propMng.GetProperty(string.Empty, 4.0);
                        if (propMarking != null && keeper.GetPropertyValue(propMarking, out object valM, false, out _))
                            marking = valM?.ToString() ?? string.Empty;
                    }

                    _Property propName = propMng.GetProperty(string.Empty, 5.0);
                    if (propName != null && keeper.GetPropertyValue(propName, out object valN, false, out _))
                        name = valN?.ToString() ?? string.Empty;
                }
                catch { /* переходим к резервному чтению */ }
            }

            if (string.IsNullOrWhiteSpace(name))
            {
                try { name = topPart.Name ?? string.Empty; } catch { }
            }

            // 3. Гарантированная очистка от внутренних системных разделителей КОМПАС-3D ($|)
            marking = CleanMarking(marking);
            name = CleanName(name);
        }

        /// <summary>
        /// Удаляет внутренние системные разделители КОМПАС-3D ($|) из строки обозначения.
        /// </summary>
        private static string CleanMarking(string raw)
        {
            if (string.IsNullOrEmpty(raw))
                return string.Empty;

            return raw
                .Replace("$|", string.Empty)
                .Replace("\r", " ")
                .Replace("\n", " ")
                .Trim();
        }

        /// <summary>
        /// Очищает системные разделители ($|) и переносы строк в наименовании, заменяя разделители между словами на пробел.
        /// </summary>
        private static string CleanName(string raw)
        {
            if (string.IsNullOrEmpty(raw))
                return string.Empty;

            var parts = raw
                .Split(new[] { "$|", "\r\n", "\r", "\n" }, StringSplitOptions.RemoveEmptyEntries)
                .Select(p => p.Trim())
                .Where(p => p.Length > 0);

            return string.Join(" ", parts);
        }

        private static object TryGetActiveObject(string progId)
        {
            try
            {
                int hr = CLSIDFromProgIDEx(progId, out Guid clsid);
                if (hr < 0) return null;

                hr = GetActiveObject(ref clsid, IntPtr.Zero, out object activeObj);
                return hr >= 0 ? activeObj : null;
            }
            catch
            {
                return null;
            }
        }

        [DllImport("ole32.dll", CharSet = CharSet.Unicode)]
        private static extern int CLSIDFromProgIDEx(string lpszProgID, out Guid lpclsid);

        [DllImport("oleaut32.dll")]
        private static extern int GetActiveObject(ref Guid rclsid, IntPtr pvReserved, [MarshalAs(UnmanagedType.IUnknown)] out object ppunk);

        private void ResetComReferences()
        {
            ReleaseCom(_kompasApp);
            ReleaseCom(_kompas5);
            _kompasApp = null;
            _kompas5 = null;
        }

        private static void ReleaseCom(object comObj)
        {
            if (comObj != null && Marshal.IsComObject(comObj))
            {
                try { Marshal.ReleaseComObject(comObj); } catch { }
            }
        }

        public void Dispose()
        {
            if (_kompasApp != null)
            {
                try
                {
                    _kompasApp.HideMessage = ksHideMessageEnum.ksShowMessage;
                    if (_createdByApp)
                    {
                        _kompasApp.Quit();
                    }
                }
                catch { }
            }
            ResetComReferences();
        }
    }
}
