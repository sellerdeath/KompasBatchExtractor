# KompasBatchExtractor (v2.0.1 — WinUI 3 / .NET 10)

Нативное Windows-приложение на **WinUI 3 (.NET 10, x64)** с поддержкой **Mica**, автоматической синхронизацией светлой/тёмной темы с Windows и ручным переключателем темы для пакетного извлечения габаритных размеров (L × W × H), массы, объёма и проверки полноты состава из 3D-моделей деталей (`*.m3d`) и сборок (`*.a3d`) **КОМПАС-3D v23**, включая все их исполнения.

## Основные возможности

- **Современный интерфейс WinUI 3 (.NET 10):** нативный фон Mica / Desktop Acrylic, автоматическое совпадение светлой и тёмной темы с системой (`UISettings.ColorValuesChanged`) и переключатель **«Системная / Светлая / Тёмная»** с сохранением выбора.
- **Устойчивость к сворачиванию и фоновой работе:**
  - COM-вызовы КОМПАС-3D выполняются в выделенном STA-потоке и никогда не вызывают синхронный UI-диспетчер; прогресс и журнал передаются через потокобезопасную очередь и обновляются батчами по таймеру (150 мс) в виртуализированный `ListView`.
  - Сканирование папок (включая сетевые UNC-пути) выполняется асинхронно с debounce 250 мс.
  - Модальные `ContentDialog` сериализованы и автоматически откладываются, если окно свёрнуто — значок на панели задач подсвечивается оранжевым (`FlashWindowEx`), отправляется системное уведомление Windows 10/11 (с кнопками «Открыть папку» и «Показать окно»), а диалог итогов открывается в момент разворачивания.
- **Пакетное чтение моделей и исполнений:** обход всех исполнений (`IEmbodimentsManager`) за одно открытие файла, очистка внутренних разделителей КОМПАС-3D (`$|`).
- **Два режима расчёта габаритов (L, W, H):**
  - *По Центру Масс (устойчивость):* `L = max(ΔX, ΔY, ΔZ)`, `H` — ось с минимальным расстоянием от ЦМ до опорной грани (при равенстве приоритет плоскости `XY`, затем `ZY`), `W` — оставшаяся ось.
  - *Стандартный:* `H = ΔZ`, `L = max(ΔX, ΔY)`, `W = min(ΔX, ΔY)`.
- **Точная геометрия, МЦХ и строгий аудит состава:** исключение компоновочной геометрии верхнего уровня (`IsLayoutGeometry`), защита от `±1e300`, МЦХ через API7 + резерв API5, статус `Неполный` только при реально отсутствующих/незагруженных файлах компонентов (без ложных срабатываний на ошибки сопряжений).
- **Отчётность и CLI:** CSV (`UTF-8 с BOM` / `Windows-1251`), журнал `.log`, отдельный файл ошибок `errors_<имя_итогового_файла>.csv`, прогресс на панели задач (`ITaskbarList3`), консольный режим (запускается напрямую из `Program.Main` без инициализации WinUI 3) и офлайн-просмотр `LICENSE` / `NOTICE` в окне «О программе».

## Системные требования

- **ОС:** Windows 10 (1809+) / Windows 11 (x64).
- **САПР:** установленный **КОМПАС-3D v23 (x64)** с лицензией, разрешающей COM-автоматизацию.
- **Для автономного `.exe`:** установка .NET 10 и Windows App Runtime **не требуется**.
- **Для сборки из исходников:** Visual Studio 2022/2026 (нагрузка «Разработка приложений для Windows») и **.NET 10 SDK**.

## Подготовка зависимостей (SDK КОМПАС-3D v23)

Interop-библиотеки КОМПАС-3D принадлежат ООО «АСКОН» и исключены из репозитория через `.gitignore`. Перед первой сборкой скопируйте 4 файла из локально установленного SDK КОМПАС-3D v23 (`SDK\Samples\CSharp.zip` → `Common\`) в папку `KompasBatchExtractor/Libs/`:

- `KompasAPI7.dll`
- `Kompas6API5.dll`
- `Kompas6Constants.dll`
- `Kompas6Constants3D.dll`

## Сборка и публикация

### Сборка в Visual Studio
1. Скопируйте 4 Interop-библиотеки в `KompasBatchExtractor/Libs/`.
2. Откройте `KompasBatchExtractor.sln`, выберите **`x64`** (`Debug` или `Release`) и выполните сборку (`Ctrl+Shift+B`).

### Публикация релиза
В `KompasBatchExtractor/Properties/PublishProfiles/` подготовлены два профиля:

| Профиль / скрипт | Режим | Примечание | Выходная папка |
| :--- | :--- | :--- | :--- |
| `SingleFile-SelfContained-x64` (`publish_single_standalone.cmd`) | **Один автономный `.exe`** | Включает .NET 10, WinUI 3 и Windows App SDK (установка рантаймов не нужна) | `KompasBatchExtractor\bin\Publish\SingleFile-SelfContained-x64\` |
| `Folder-FrameworkDependent-x64` (`publish_folder_fx.cmd`) | Компактная папка | Требует .NET 10 Desktop Runtime x64 и Windows App Runtime *(WinUI 3 не поддерживает SingleFile без SelfContained)* | `KompasBatchExtractor\bin\Publish\Folder-FrameworkDependent-x64\` |

## Обновление существующего GitHub-репозитория (без потери истории версий)

Чтобы GitHub распознал `v2.0.1` как новую версию того же репозитория (а не другой проект), **не удаляйте скрытую папку `.git`**:

```powershell
# 1. В корне вашего локального клона репозитория очистите старые файлы, сохранив .git и KompasBatchExtractor\Libs
Get-ChildItem -Force | Where-Object { $_.Name -ne '.git' } | ForEach-Object {
    if ($_.Name -eq 'KompasBatchExtractor') {
        Get-ChildItem $_.FullName -Force | Where-Object { $_.Name -ne 'Libs' } | Remove-Item -Recurse -Force
    } else {
        Remove-Item $_.FullName -Recurse -Force
    }
}

# 2. Распакуйте архив v2.0.1 прямо в эту же папку репозитория
# 3. Зафиксируйте обновление и тег новой версии:
git add -A
git commit -m "Migrate KompasBatchExtractor to WinUI 3 and .NET 10 (v2.0.1)"
git push
git tag v2.0.1
git push origin v2.0.1
```

После этого в разделе **Releases** на GitHub создайте релиз на базе тега `v2.0.1` и прикрепите собранный `KompasBatchExtractor.exe`.

## Запуск из командной строки (без GUI)

```cmd
KompasBatchExtractor.exe --source "D:\Models" --out "D:\Models\report.csv" --mode cm --enc utf8
```

## Лицензия

Copyright © 2026 Пирогов Е.М.

Распространяется по лицензии **PolyForm Noncommercial License 1.0.0** (`SPDX: PolyForm-Noncommercial-1.0.0`, см. [LICENSE](./LICENSE) и [SPDX License List](https://spdx.org/licenses/PolyForm-Noncommercial-1.0.0.html)) — бесплатно для личных, учебных и иных некоммерческих целей. Любое коммерческое и корпоративное использование без письменного разрешения автора запрещено.

По вопросам коммерческого лицензирования: `<укажите email или Telegram>`.  
Сведения о сторонних компонентах см. в файле [NOTICE](./NOTICE).
