# Руководство по установке, сборке и настройке + Спецификация API КОМПАС-3D v23

## 1. Системные требования
- **ОС:** Windows 10 / Windows 11 (64-разрядная).
- **САПР:** Установленный КОМПАС-3D v23 (x64) с активной лицензией, разрешающей автоматизацию через COM API.
- **Платформа:** .NET 10.0 Desktop Runtime (x64) + Windows App Runtime (либо автономный `.exe`).
- **Инструменты сборки:** Visual Studio 2022 (нагрузка «Разработка классических приложений .NET») или .NET 10 SDK (`dotnet build`).

## 2. Сборка проекта из исходного кода
Проприетарные .NET Interop-библиотеки из SDK КОМПАС-3D v23 исключены из репозитория через `.gitignore`. Перед первой сборкой скопируйте 4 файла из локально установленного SDK КОМПАС-3D v23 (`SDK\Samples\CSharp.zip` → `Common\`) в папку `KompasBatchExtractor\Libs\` (они уже прописаны в `KompasBatchExtractor.csproj` без зависимости от регистрации `.tlb` в реестре Windows):
- `Libs\KompasAPI7.dll`
- `Libs\Kompas6Constants.dll`
- `Libs\Kompas6Constants3D.dll`
- `Libs\Kompas6API5.dll`

Порядок сборки:
1. Распакуйте архив и откройте `KompasBatchExtractor.sln` в **Visual Studio 2022**.
2. Убедитесь, что выбрана платформа **`x64`** (конфигурация `Debug | x64` для отладки или `Release | x64` для выпуска).
3. Выполните сборку (`Сборка -> Собрать решение` / `Ctrl+Shift+B`) или запустите проект клавишей **`F5`**.
   *(Также поддерживается консольная сборка командой `dotnet build -c Release`.)*
4. Готовый исполняемый файл `KompasBatchExtractor.exe` вместе с Interop-библиотеками появится в папке `KompasBatchExtractor\bin\x64\Release\net10.0-windows10.0.19041.0\`.

## 2.1. Публикация релиза в один `.exe`-файл
В проект (`KompasBatchExtractor\Properties\PublishProfiles\`) добавлены два готовых профиля публикации в один файл (`PublishSingleFile=true`, без `.pdb` и без тримминга для корректной работы WPF и COM Interop):

| Профиль / скрипт | Режим | Размер | Выходная папка |
| :--- | :--- | :--- | :--- |
| `Folder-FrameworkDependent-x64` (`publish_folder_fx.cmd`) | Компактная папка (зависимая от **.NET 10** и **Windows App Runtime**) | ~2–3 МБ | `KompasBatchExtractor\bin\Publish\Folder-FrameworkDependent-x64\` |
| `SingleFile-SelfContained-x64` (`publish_single_standalone.cmd`) | Полностью автономный (включает .NET 10, WinUI 3 и Windows App SDK) | ~65–75 МБ | `KompasBatchExtractor\bin\Publish\SingleFile-SelfContained-x64\` |

**Способы публикации:**
- **В Visual Studio:** ПКМ по проекту `KompasBatchExtractor` → **Опубликовать (Publish)** → выберите профиль (`Folder-FrameworkDependent-x64` или `SingleFile-SelfContained-x64`) → **Опубликовать**.
- **Через скрипт:** запустите `publish_folder_fx.cmd` или `publish_single_standalone.cmd` в корне решения.
- **Через CLI:**
  ```powershell
  dotnet publish KompasBatchExtractor\KompasBatchExtractor.csproj -p:PublishProfile=Folder-FrameworkDependent-x64
  dotnet publish KompasBatchExtractor\KompasBatchExtractor.csproj -p:PublishProfile=SingleFile-SelfContained-x64
  ```

## 3. Спецификация используемых вызовов API КОМПАС-3D v23 (сверено по SDK v23)

| Задача | Интерфейс / API | Сигнатура и параметры (по `KAPI7Dual.h`, `ksConstants.h`, `KOMPAS_SDK_ru-RU.zip`) |
| :--- | :--- | :--- |
| Подключение к КОМПАС | `ole32.dll` / `oleaut32.dll` + `KompasObject` + `IApplication` | P/Invoke `CLSIDFromProgIDEx` + `GetActiveObject("KOMPAS.Application.5")` с получением API7 через `ksGetApplication7()` (или прямое подключение к `KOMPAS.Application.7`); при отсутствии запущенного процесса — `Activator.CreateInstance` с `Visible = false`. |
| Подавление диалогов | `IApplication::HideMessage` | `ksHideMessageEnum.ksHideMessageNo` (`2`) — скрывать все сообщения без вывода диалогов. |
| Открытие модели | `IDocuments::Open` | `Open(PathName, Visible: false, ReadOnly: false)` — `ReadOnly = false` необходим, чтобы КОМПАС разрешал пересчёт `IMassInertiaParam7::Calculate()`; неизменность файлов на диске гарантируется закрытием без сохранения. |
| Безопасное закрытие | `IKompasDocument::Close` | `Close(DocumentCloseOptions.kdDoNotSaveChanges)` (`0`). |
| Обход исполнений | `IEmbodimentsManager` | `EmbodimentCount`, `CurrentEmbodimentIndex`, `SetCurrentEmbodiment(index)`, `GetCurrentEmbodimentMarking(ksVariantMarkingTypeEnum.ksVMFullMarking, true)`. |
| Расчет габаритов | `IPart7::GetGabarit` | `GetGabarit(Full: false, Customizable: false, out x1, out y1, out z1, out x2, out y2, out z2)` — габаритный параллелепипед только по физическим твердым телам (в миллиметрах). |
| Расчет МЦХ и ЦМ | `IMassInertiaParam7` + резерв API5 `ksPart::CalcMassInertiaProperties` | Основной путь: `LengthUnits = ksLUnMM` (`1`), `MassUnits = ksMUnKG` (`1`), вызов `Calculate()` с проверкой `Actual`, пересчётом фактических единиц и чтением `Mass`/`CalculateMass`, `Volume` ($\text{мм}^3 \to \text{м}^3$), `Xc`, `Yc`, `Zc`. Резервный путь (для файлов с атрибутом «Только чтение» или неоднозначными единицами документа): `KompasObject::TransferInterface(topPart, ksAPI5Auto, 0)` → `ksPart::CalcMassInertiaProperties(0x11u)` (`ST_MIX_MM | ST_MIX_KG`) → `ksMassInertiaParam` (`m`, `v`, `xc`, `yc`, `zc`). |
| Системные свойства | `IPropertyMng`, `IPropertyKeeper`, `_Property` | `_Property p = propMng.GetProperty("", 4.0)` (Обозначение) и `5.0` (Наименование); чтение через `keeper.GetPropertyValue(p, out object val, BaseUnit: true, out bool fromSource)`. Резервное чтение — `IEmbodimentsManager::GetCurrentEmbodimentMarking` и `IPart7::Marking` / `Name`. |
| Проверка полноты состава сборки | `IPart7::Parts`, `IPart7::LoadState`, `IPart7::FileName`, `IFeature7::ObjectError` | Рекурсивный обход всех активных (`Excluded == false`, `IsLayoutGeometry == false`) компонентов и загруженных подсборок. Статус `Неполный` выставляется строго при реально отсутствующем или незагруженном компоненте: `LoadState` равен `ksLUnload`/`ksLUnknown`, физическое отсутствие внешнего файла компонента на диске (с поддержкой путей библиотек `*.l3d|...`), либо специфический код отсутствия файла/компонента из `ErrorType3d` (`55, 60, 70, 73, 75, 76, 77, 92`). Ошибки сопряжений, эскизов и контекстных связей в загруженных подсборках не вызывают ложного срабатывания. |
| Очистка системных разделителей | `IEmbodimentsManager::GetCurrentEmbodimentMarking(..., false)`, `CleanMarking` / `CleanName` | Передача `AddSystemDelimer = false` и принудительное удаление внутренних разделителей КОМПАС-3D (`$|`) из строк «Обозначение» и «Наименование». |
| Исключение компоновочной геометрии | `IPart7::IsLayoutGeometry`, `IKompasDocument3D1::ExcludeObjects`, `HideLayoutGeometry`, `IsValidGabarit` | В сборках (`*.a3d`) исключается компоновочная геометрия верхнего уровня (`IsLayoutGeometry == true`) через `ExcludeObjects` / `IFeature7::Excluded` и `HideLayoutGeometry = true` перед штатным `IPart7::GetGabarit(false, false, ...)` с восстановлением в `finally`. Вложенная компоновка подсборок не пересчитывается вручную, так как в КОМПАС-3D она не попадает в габарит родительской сборки. Все координаты проходят валидацию `IsValidGabarit` (отсечение неинициализированных значений ядра `±1e300`, `NaN`/`Infinity` и инвертированных интервалов `min > max`). |
