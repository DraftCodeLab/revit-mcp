<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="assets/banner.png" />
    <source media="(prefers-color-scheme: light)" srcset="assets/banner-light.png" />
    <img src="assets/banner.png" alt="DraftCode Revit MCP" width="100%" />
  </picture>
</p>

# DraftCode Revit MCP

[English](README.md) | Русский

MCP-сервер для Autodesk Revit, написанный полностью на C#. Позволяет ИИ-агенту (Claude Desktop, Claude Code, Cursor, Antigravity, VS Code, OpenCode и другим MCP-клиентам) читать модель, создавать элементы, проверять коллизии и выполнять произвольный C#-код внутри запущенной сессии Revit.

Поддерживаемые версии Revit: **2019–2027**.

[![CI](https://github.com/DraftCodeLab/revit-mcp/actions/workflows/ci.yml/badge.svg)](https://github.com/DraftCodeLab/revit-mcp/actions/workflows/ci.yml)
[![Release](https://img.shields.io/github/v/release/DraftCodeLab/revit-mcp)](https://github.com/DraftCodeLab/revit-mcp/releases/latest)
[![Downloads](https://img.shields.io/github/downloads/DraftCodeLab/revit-mcp/total)](https://github.com/DraftCodeLab/revit-mcp/releases)
[![Stars](https://img.shields.io/github/stars/DraftCodeLab/revit-mcp)](https://github.com/DraftCodeLab/revit-mcp/stargazers)
[![License: AGPL v3](https://img.shields.io/badge/license-AGPL--3.0-blue.svg)](LICENSE)
[![Telegram](https://img.shields.io/badge/Telegram-@draftcodelab-26A5E4?logo=telegram&logoColor=white)](https://t.me/draftcodelab)

---

## Установка

1. Скачайте `RevitMCP-Setup-<version>.exe` со страницы [Releases](https://github.com/DraftCodeLab/revit-mcp/releases/latest).
2. Запустите установщик. Он развернёт бинарные файлы в `%LocalAppData%\RevitMCP\`, создаст манифест `RevitMCP.addin` для всех поддерживаемых версий Revit (2019–2027) и установит настольное приложение **Revit MCP** (в системном трее и меню «Пуск»).
3. Откройте **Revit MCP** (из трея, меню «Пуск» или кнопкой **Revit MCP** на ленте в Revit) и во вкладке **AI-клиенты** подключите ваши ИИ-приложения в один клик.
4. Запустите Revit — агент готов к работе с моделью.

В папку установки самого Revit ничего не записывается — туда попадает только манифест (`.addin`, меньше 1 КБ). Все бинарные файлы и данные остаются изолированными в `%LocalAppData%\RevitMCP\`.

### Обновления

Обновления проверяются автоматически в фоне (задачей Планировщика Windows **RevitMCP Update Check** и каждые 12 часов, пока **Revit MCP** работает в трее), поэтому Revit не обязан быть запущен:

- При выходе новой версии появляется нативное уведомление Windows и бейдж на вкладке **Обновления** (со списком изменений, прогрессом загрузки и проверкой SHA-256).
- В **Настройках** можно включить **Устанавливать обновления автоматически**: приложение тихо скачает и проверит установщик, дождётся закрытия всех окон Revit и само обновится.
- **`RevitMCP.Cli.exe --update`** проверяет обновления без окна и печатает доступную версию; `--update --install` скачивает установщик, сверяет SHA-256 и запускает тихое обновление на месте (закройте Revit или добавьте `--wait`; иначе команда завершится с кодом 3).
- Если во время установки пропадёт питание, следующая проверка увидит незавершённое обновление, заново проверит кэшированный установщик и тихо восстановит установку.

---

## Подключение ИИ-клиента

### В один клик (рекомендуется)

Откройте **Revit MCP → AI-клиенты** и нажмите **Подключить** (или **Подключить найденные**). Перед изменением любого конфига автоматически создаётся резервная копия `.revitmcp.bak`.

То же самое можно сделать из терминала:

```powershell
# Показать найденные клиенты и статус подключения
RevitMCP.Cli.exe connect --list

# Подключить все найденные ИИ-клиенты
RevitMCP.Cli.exe connect --all

# Подключить или отключить конкретный клиент
RevitMCP.Cli.exe connect cursor
RevitMCP.Cli.exe disconnect cursor
```

Из коробки поддерживаются 10 клиентов: **Claude Desktop**, **Claude Code**, **Cursor**, **Antigravity**, **Windsurf**, **Gemini CLI**, **VS Code (Copilot)**, **OpenCode**, **Codex (OpenAI)** и **DSH**.

### Ручная настройка

Сервер общается по протоколу MCP через stdio, поэтому в конфигурации любого MCP-клиента достаточно указать путь к `RevitMCP.Cli.exe`:

```json
{
  "mcpServers": {
    "Revit-MCP": {
      "command": "%LOCALAPPDATA%\\RevitMCP\\bin\\cli\\RevitMCP.Cli.exe",
      "args": []
    }
  }
}
```

Большинство клиентов автоматически раскрывают `%LOCALAPPDATA%` в поле `command`. Если ваш клиент этого не делает, подставьте полный путь, например `C:\Users\<имя>\AppData\Local\RevitMCP\bin\cli\RevitMCP.Cli.exe`.

| Клиент | Файл конфигурации |
| :--- | :--- |
| Claude Desktop | `%APPDATA%\Claude\claude_desktop_config.json` |
| Claude Code | `%USERPROFILE%\.claude.json` или `claude mcp add Revit-MCP -- <путь к exe>` |
| Cursor | `%USERPROFILE%\.cursor\mcp.json` |
| Antigravity | `%USERPROFILE%\.gemini\config\mcp_config.json` (для старой IDE 1.x автоматически используется `%USERPROFILE%\.gemini\antigravity\mcp_config.json`) |
| Windsurf | `%USERPROFILE%\.codeium\windsurf\mcp_config.json` |
| Gemini CLI | `%USERPROFILE%\.gemini\settings.json` |
| VS Code (Copilot) | `%APPDATA%\Code\User\mcp.json` (ключ `servers`) |
| OpenCode | `%USERPROFILE%\.config\opencode\opencode.json` (ключ `mcp`, `type: local`) |
| Codex (OpenAI) | `%USERPROFILE%\.codex\config.toml` (`[mcp_servers.Revit-MCP]`) |
| DSH | `%USERPROFILE%\.dsh\profiles\desktop\cordis.patch.yml` |
| Cline / Roo Code | `%APPDATA%\Code\User\globalStorage\<extension>\settings\cline_mcp_settings.json` |

Перезапустите клиент после редактирования конфигурации: список инструментов кэшируется при запуске. Revit должен быть запущен — без него сервер отвечает, но инструменты модели сообщают об отсутствии активной сессии.

### Прямой CLI-режим (без затрат токенов на MCP-схемы)

Любой инструмент Revit MCP можно вызывать напрямую из терминала или агентами с доступом к консоли — без загрузки десятков JSON-схем MCP в контекст:

```powershell
# Список всех доступных инструментов (или --json)
RevitMCP.Cli.exe tools

# Справка по параметрам инструмента (snake_case или kebab-case)
RevitMCP.Cli.exe query_sql --help

# Прямой вызов через флаги или JSON/stdin
RevitMCP.Cli.exe ping
RevitMCP.Cli.exe query_sql --sql "SELECT category, COUNT(*) FROM elements GROUP BY category"
```

### Профили инструментов: Code Mode (по умолчанию) и Full

Начиная с версии **2.0.0**, `RevitMCP.Cli` по умолчанию запускается в режиме **Code Mode (`code`)**:
- **`code` (по умолчанию):** отдаёт клиенту **21 инструмент** в `tools/list` (`sync_db`, `query_sql`, `stage_sql`, `apply_changes`, `execute_csharp`, `describe_tool`, `manage_documents`, `export_view_image`, `revit_api_lookup`, `ping`, инструменты экземпляров Revit, `manage_dialogs`, фоновых задач `get_job_status`/`cancel_job` и базы знаний). Остальные **20 инструментов** моделирования, документации, семейств, параметров, экспорта и анализа вызываются внутри скриптов `execute_csharp` через встроенный фасад `Tools.*` (`Tools.QueryElements(...)`, `Tools.Call<T>(...)`), а их точные схемы и DTO-структуры подтягиваются через `describe_tool`.
- **`full` (классический режим):** показывает все **41 инструмент** по отдельности в `tools/list`.

```powershell
# Постоянное переключение (%LocalAppData%\RevitMCP\data\settings.json)
RevitMCP.Cli.exe --set-profile full
RevitMCP.Cli.exe --set-profile code

# Проверить активный профиль и источник настройки
RevitMCP.Cli.exe --show-profile

# Переопределение на один запуск (приоритетнее env и settings.json)
RevitMCP.Cli.exe --profile full
```

Также доступна переменная окружения `REVITMCP_TOOL_PROFILE=full|code`. После смены профиля перезапустите MCP-клиент.

---

## Возможности

| Аспект | Revit MCP (C#) |
| :--- | :--- |
| **Стек** | **100% C#**: .NET 8 CLI + мультитаргет headless-плагин (net48 / net8.0-windows / net10.0-windows) + настольное приложение на Avalonia 11 (.NET 8) |
| **IPC-транспорт** | **Неблокирующие Windows Named Pipes** (`\\.\pipe\RevitMCP-{Year}-{PID}`) + NDJSON с мультиплексированием запросов, `notifications/cancelled` и без ограничения размера |
| **Несколько окон Revit** | **Да**, отдельные пул-клиенты по PID; занятый Revit не блокирует работу с другим окном |
| **Защита от тайм-аутов, «локов» и диалогов** | **Двухфазная диспетчеризация** (`acquireTimeout` 5 с → быстрый `RevitUiBusy`), честные статусы `Starting`/`Busy`/`ModalActive`/`Processing`, автоперевод вызовов >25 с в фоновые задачи (`get_job_status`/`cancel_job`) и внешний инспектор модальных окон **`manage_dialogs`** с защитой опасных кнопок |
| **Версии моделей и совместная работа** | **`inspect_model_file`** читает версию и роль `.rvt`/`.rfa` (`central`/`local`) без Revit; **`launch_revit`** запускает нужный релиз; **`manage_documents`** защищает от случайного апгрейда и прямого открытия файла хранилища (`createLocal: true`) |
| **SQLite-модель и Staged Apply (3.0)** | Внешний снимок модели в SQLite (`sync_db` / `query_sql`) с поддержкой связанных RVT, видов/листов, геометрии/помещений, связей, предупреждений (`includeWarnings`) и каталогов аннотаций v5, мгновенным `up_to_date` и дельта-синком по `DocumentChanged`, а также безопасной пакетной правкой (`stage_sql` → `apply_changes`) с `v_staged_diff`, `dryRun`, проверкой занятости Worksharing и авто-батчингом |
| **Произвольный код и Code Mode** | **Полный `IRevitScriptContext` + фасад `Tools.*`**: запуск инлайн-кода `code` (с автосохранением в `%LocalAppData%\RevitMCP\cache\scripts` и автоочисткой) или `.cs`-файла через `scriptPath`, точный маппинг строк `#line` / Portable PDB, `WithTransactionGroup` и трассировка `toolCalls[]` |
| **Roslyn** | **Изолированный `AssemblyLoadContext`** (.NET 8) в отдельном модуле `RevitMCP.Scripting`, SHA-256 кэш делегатов (net48), без утечек памяти между вызовами |
| **Интерфейс** | **Автономное приложение `Revit MCP` (Avalonia 11, светлая и тёмная темы, системный трей)**: подстраивается под системную тему Windows (переключатель Системная / Светлая / Тёмная), лента активности по проектам с выделением элементов в Revit, подключение 10 ИИ-клиентов в один клик, обновления и история версий, настройки (RU / EN) |
| **Прямой CLI-режим** | Вызов любого инструмента напрямую из терминала (`RevitMCP.Cli.exe tools`, `<tool> --help`, `--param`/`--json`) без затрат токенов на MCP-схемы |
| **Моделирование и конструкции** | Стены, плиты с проёмами, балки, колонны, фоновое и стержневое армирование в миллиметрах |
| **Оформление и документация** | **`manage_dimensions`** (2D и 3D-виды, цепочки, высотные отметки, `autoStagger`), **`manage_tags`** (марки и выноски с полкой/прямые), **`manage_annotations`** (линии, текст, облака, штриховки), **`manage_sheets`** (листы и видовые экраны) и 3D-виды/VV в **`visual_override`** |
| **Семейства и параметры проекта** | **`inspect_family`**, **`family_parameters`** (формулы, Lookup Tables, `flex_test`), **`manage_family_geometry`** (3D-формы в редакторе семейств) и **`manage_project_parameters`** (привязки общих параметров и ФОП только для чтения, Revit 2019–2027) |
| **Экспорт модели** | **`export_model`**: единый экспорт видов, листов и 3D-модели в **PDF, DWG, DXF, IFC и NWC**; плюс `export_view_image`, `export_view_dxf` (с картой элементов) и `export_schedule` |
| **Память агента** | Самообучаемая база знаний в Markdown с автоподсказкой в `execute_csharp`, проверкой дублей/конфликтов, обратной связью и консолидацией |
| **Рефлексия по API** | **`revit_api_lookup`**: реальные сигнатуры и перегрузки запущенной версии Revit, `[Obsolete]`, доки и документированные исключения; автоматический разбор ошибок `execute_csharp` |
| **Автообновление** | Фоновые проверки (Планировщик Windows + приложение в трее), нативные уведомления Windows, опция автоустановки после закрытия Revit, прогресс загрузки, проверка SHA-256, самовосстановление из кэша и история версий |
| **Коллизии** | **`check_intersections`**: 3D-пересечения солидов, объём в м³, границы пересечения |

---

## Инструменты MCP (41 зарегистрирован; 21 в `code` по умолчанию, все 41 в `full`)

| Инструмент | Назначение |
| :--- | :--- |
| `sync_db` | Выгрузка активной модели Revit (и опционально связанных RVT, видов/листов, геометрии/помещений, связей, предупреждений `includeWarnings` и каталогов аннотаций) в локальную SQLite (`model.db`) с мгновенной проверкой `up_to_date` и дельта-синком по `DocumentChanged` |
| `query_sql` | Read-only запросы `SELECT` / `WITH` к `model.db` и `v_staged_diff` (`elements`, `param_defs`, `parameters`, `v_element_params`, `v_sheet_views`, `geometry`, `spatial_elements`, `element_relations`, `warnings`, `v_warnings`) |
| `stage_sql` | Подготовка массовых правок параметров, смены типоразмеров и удалений в `staging.db` (`staged_*`) с чтением `model.db` в режиме только чтения |
| `apply_changes` | Безопасное применение `staging.db` к Revit в порядке `типы` → `параметры` → `удаления` с конвертацией единиц, проверкой занятости Worksharing, `dryRun`, `atomic`/`best_effort`, авто-батчингом и одним Undo |
| `ping` | Неблокирующая проверка связи, статуса UI (`Ready`/`Starting`/`Busy`/`ModalActive`/`Processing`), `busyReason` и `lastIdlingUtc` |
| `manage_dialogs` | Внешний Win32-инспектор и кликер модальных диалогов Revit (`inspect`/`click`); работает при заблокированном UI, помечает опасные кнопки (`isDangerous=true`) |
| `get_job_status` | Опрос и получение результата фоновой задачи, запущенной при превышении 25-секундного порога |
| `cancel_job` | Отмена активной фоновой задачи по `jobId` |
| `list_revit_instances` | Поиск запущенных процессов Revit |
| `select_revit_instance` | Переключение активного окна Revit (или `processId` в каждом вызове) |
| `inspect_model_file` | Версия Revit и роль совместной работы (`non_workshared`/`central`/`local`, `centralModelPath`) из заголовка `.rvt`/`.rfa`/`.rte`/`.rft` без запуска Revit, установленные/запущенные версии и рекомендация по открытию |
| `launch_revit` | Запуск установленной версии Revit с ожиданием MCP-сессии; возвращает processId для открытия проекта в правильной версии |
| `describe_tool` | Полное описание, схема параметров и `csharpFacade` (сигнатура `Tools.*`, примеры, структуры Request/Result DTO) для одного, нескольких (до 5 без обрезки) или группы инструментов |
| `execute_csharp` | Компиляция и выполнение C#-кода через Roslyn (инлайн `code` с автосохранением в `%LocalAppData%\RevitMCP\cache\scripts` или файл по `scriptPath`) с доступом к Revit API и `Tools.*`, защитой от конфликта транзакций, точным маппингом строк `#line`/PDB, `dryRun` (`changes[]` + `measurements[]`), трассировкой `toolCalls[]` и MCP-блоками `image` |
| `revit_api_lookup` | Рефлексия по запущенному Revit API: реальные сигнатуры, перегрузки, `[Obsolete]`, значения enum и документированные исключения |
| `inspect_schema` | Категории, семейства, типоразмеры, параметры документа |
| `inspect_family` | Снапшот семейства: параметры (reporting, формула, GUID общих параметров), типоразмеры, размеры с развёрнутыми ссылками, адаптивные точки, опорные линии, формы |
| `family_parameters` | Пакетное добавление/изменение/переименование/удаление/копирование параметров семейства и формул, таблицы выбора (Lookup Tables) и `flex_test`: общие параметры, значения по типоразмерам, единицы, `dryRun`, полный откат при ошибке |
| `manage_family_geometry` | Создание и изменение 3D-геометрии в редакторе семейств (выдавливание, вращение, сдвиг, переход, полые формы и привязка к опорным плоскостям) |
| `query_elements` | Выборка элементов по категории и AABB (в мм) |
| `record_lesson` | Сохранение правила или урока в базу знаний |
| `recall_knowledge` | Подбор правил, применимых к задаче или ошибке; `rawSearch=true` — неупорядоченный аудит-поиск по всем записям (включая архивные) |
| `knowledge_health` | Диагностика дублей, конфликтов, устаревших записей и непокрытых ошибок |
| `consolidate_knowledge` | Объединение дублей, подтверждение рабочих правил, архивация неиспользуемых черновиков |
| `manage_parameters` | Пакетное чтение и запись параметров с конвертацией единиц |
| `manage_project_parameters` | Просмотр ФОП (только чтение), создание/изменение/удаление параметров проекта и привязок общих параметров к категориям (Revit 2019–2027) |
| `export_schedule` | Выгрузка спецификаций, ведомостей арматуры и экспликаций помещений в JSON |
| `manage_documents` | list / open / new_project / new_family / edit_family / activate / save / save_as / close / sync_with_central; выбор неактивного документа по имени; открытие загружаемых семейств из проекта (`edit_family`); `open` запрещает апгрейд версии без `allowUpgrade=true` и прямое открытие файла хранилища без `createLocal=true` / `detachMode` / `allowDirectCentralOpen=true` |
| `export_model` | Единый экспорт видов, листов и 3D-модели в **PDF, DWG, DXF, IFC и NWC** с поддержкой наборов печати, параметров экспорта и именования файлов |
| `export_view_image` | Экспорт вида (или области по рамке / по элементам) в Base64 PNG/JPEG для моделей с поддержкой зрения |
| `export_view_dxf` | Экспорт вида или листа (опционально с рамкой) в ASCII DXF (мм) для точного 2D-анализа без потерь; возвращает путь к файлу и sidecar-карту элементов (`<dxfName>.elements.json`), связывающую каждую сущность DXF с Revit `elementId`/`typeId`/`categoryId` |
| `transform_elements` | move / rotate / copy / delete со смещениями в мм и градусах |
| `create_elements` | Стены, уровни, оси, семейства, помещения, линии; плиты с проёмами, балки, колонны, `area_reinforcement`, `rebar` |
| `manage_dimensions` | Линейные, размерные цепочки и наклонные (`aligned`) размеры (включая 3D-виды с `SketchPlane`), пакетное образмеривание, высотные отметки, авторазбор витражей и рёбер углов (`source: "edge"`), детекция наложений и авто-разведение текста |
| `manage_tags` | Простановка, перемещение и аудит марок элементов (включая выноски с полкой и прямые выноски, возврат `TagText` и предупреждение о пустых марках) |
| `manage_annotations` | 2D-аннотации на видах и листах: линии детализации, текстовые примечания с шириной в пространстве листа, облака изменений (включая дуги) и цветовые области |
| `manage_sheets` | Создание и настройка листов, пакетное размещение и выравнивание видовых экранов, расчёт `workAreaMm` и управление параметрами штампа |
| `check_intersections` | Поиск 3D-коллизий через `ElementIntersectsElementFilter` с fallback на AABB и вычислением объёма |
| `manage_selection` | Чтение и установка выделения элементов в Revit UI |
| `inspect_element_geometry` | Аналитическая геометрия в мм: контуры, проёмы, толщины, центр тяжести |
| `visual_override` | Прозрачность, цвета, изоляция/скрытие, режим 3D Solid для арматуры, настройка видимости/графики вида (VV, включая `RevitLinkType`), создание и настройка 3D-видов (`create_3d_view`/`set_3d_view`, `SectionBox`, пресеты камеры, блокировка) |

Ресурсы: `revit://sessions`, `revit://knowledge/rules`.

### Версии Revit: открытие без обновления модели

Перед открытием файла агент вызывает `inspect_model_file`: он читает версию из заголовка `.rvt`/`.rfa` (Revit не нужен) и показывает установленные и запущенные версии. Дальше — открыть в той же версии, где файл был сохранён, или запустить её через `launch_revit`. Модель новее запущенного Revit не откроется вообще: агент сообщит, какая версия требуется.

**Обновление версии — крайняя мера, а не удобство.** Оно необратимо после сохранения и отрезает коллег, работающих на старой версии, поэтому выполняется только по явному разрешению пользователя: `manage_documents` с `allowUpgrade: true` отказывает без этого флага. Жёсткой блокировки на запись нет — соблюдение держится на инструкциях агента, поэтому при работе с чужими моделями просите открывать их в исходной версии.

---

## Сборка из исходников

Требования:

- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) — обязательно
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) — только для конфигурации `R2027`
- Inno Setup 6 — только для сборки установщика

```powershell
# тесты
dotnet test tests/RevitMCP.Tests/RevitMCP.Tests.csproj -c R2025

# сборка и развёртывание плагина для нужной версии Revit
.\deploy-addin.ps1 -RevitYear 2025

# полная сборка дистрибутива (все версии + установщик)
.\build-installer.ps1 -AppVersion 5.1.0
```

### Поддерживаемые версии Revit

| Revit | Target framework | Конфигурация | Пакет Revit API |
| :--- | :--- | :--- | :--- |
| 2019 | net48 | `R2019` | 2019.0.1 |
| 2020 | net48 | `R2020` | 2020.0.1 |
| 2021 | net48 | `R2021` | 2021.1.9 |
| 2022 | net48 | `R2022` | 2022.1.0 |
| 2023 | net48 | `R2023` | 2023.0.0 |
| 2024 | net48 | `R2024` | 2024.2.0 |
| 2025 | net8.0-windows | `R2025` | 2025.0.0 |
| 2026 | net8.0-windows | `R2026` | 2026.0.0 |
| 2027 | net10.0-windows | `R2027` | 2027.0.0 |

Версии пакетов API зафиксированы в `Directory.Build.props` (`RevitApiVersion`). Различия Revit API между версиями изолированы за директивами `#if REVIT_2019`, `#if REVIT_2019 || REVIT_2020` и `#if REVIT_2026 || REVIT_2027`.

---

## Структура проекта

```
├── Directory.Build.props      # Конфигурации R2019..R2027, TFM и версии API-пакетов
├── RevitMCP.sln
├── deploy-addin.ps1           # Сборка и деплой плагина
├── build-installer.ps1        # Дистрибутив и установщик Inno Setup
├── installer/RevitMCP.iss
├── scripts/                   # Генератор манифеста релизов
├── docs/
└── src/
    ├── RevitMCP.Shared/       # JSON-RPC, NDJSON IPC, DTO, формулы, знания, интроспекция API
    ├── RevitMCP.Scripting/    # Изолированный движок Roslyn-скриптинга
    ├── RevitMCP.Plugin/       # Headless-плагин Revit: Named Pipe сервер, операции в модели, кнопка запуска приложения
    ├── RevitMCP.Cli/          # MCP stdio-сервер, SQLite Model DB и прямой CLI-режим инструментов
    └── RevitMCP.App/          # Настольное приложение в трее (Avalonia 11): активность, AI-клиенты, обновления, настройки
```

## Структура хранения данных

| Путь | Содержимое |
| :--- | :--- |
| `%APPDATA%\Autodesk\Revit\Addins\<year>\RevitMCP.addin` | Единственный файл в папке Revit |
| `%LocalAppData%\RevitMCP\bin\<year>\` | Сборки плагина |
| `%LocalAppData%\RevitMCP\bin\cli\` | `RevitMCP.Cli.exe` |
| `%LocalAppData%\RevitMCP\bin\app\` | `RevitMCP.App.exe` и `update-config.json` |
| `%LocalAppData%\RevitMCP\data\settings.json` | Настройки профиля инструментов, языка и автообновлений |
| `%LocalAppData%\RevitMCP\data\activity.jsonl` | Межпроцессная история активности агента |
| `%LocalAppData%\RevitMCP\data\knowledge\` | База знаний агента (Markdown) |
| `%LocalAppData%\RevitMCP\data\sessions\` | Файлы активных сессий Revit |
| `%LocalAppData%\RevitMCP\data\update-state.json` | Кэш проверки обновлений, язык и история установленных версий |
| `%LocalAppData%\RevitMCP\data\pending-install.json` | Маркер незавершённой установки для самовосстановления |
| `%LocalAppData%\RevitMCP\data\logs\` | Логи проверок обновлений, регистрации задачи и ремонта |
| `%LocalAppData%\RevitMCP\cache\db\` | Локальные SQLite-базы моделей (`model.db`, `staging.db`) |
| `%LocalAppData%\RevitMCP\cache\scripts\` | Автосохранённые черновики `.cs` из `execute_csharp` (автоочистка: 7 дней / не более 50 файлов) |
| `%LocalAppData%\RevitMCP\cache\outputs\` | Крупные ответы MCP (>32 КБ) с автоочисткой |
| `%LocalAppData%\RevitMCP\cache\exports\` | Временные экспорты DXF и изображений |
| `%LocalAppData%\RevitMCP\cache\updates\` | Кэш проверенных установщиков (хранится до подтверждения новой версии) |

---

## Документация

- [Что нового (Русский)](docs/whats-new/ru.md) | [What's new (English)](docs/whats-new/en.md)
- [Changelog](CHANGELOG.md)
- [Contributing](CONTRIBUTING.md)
- [Security policy](SECURITY.md)

## Сообщество и связь

- Telegram-канал: [@draftcodelab](https://t.me/draftcodelab)
- Баги и предложения: [GitHub Issues](https://github.com/DraftCodeLab/revit-mcp/issues)

## Лицензия и коммерческое использование

Проект распространяется под лицензией **GNU Affero General Public License v3.0 (AGPL-3.0)** — см. [LICENSE](LICENSE).

- **Бесплатно для личного и внутреннего использования:** проектировщики и проектные организации могут бесплатно скачивать и использовать `revit-mcp` внутри компании для своих проектов.
- **Коммерческая лицензия:** если вы хотите встроить `revit-mcp` в закрытый коммерческий продукт, распространять white-label сборку, предоставлять его как облачный/SaaS-сервис без раскрытия исходного кода или использовать в корпоративном контуре без ограничений AGPL-3.0 — свяжитесь с [@draftcodelab](https://t.me/draftcodelab) для получения коммерческой лицензии.


