# SolidWorks MCP Pro (`solidworks-mcp`)

Модернизированный MCP-сервер (Model Context Protocol) для автоматизации 3D-моделирования, анализа, чертежей и сборок в **SolidWorks 2025 / 2026** (полная поддержка русской и английской локализаций).

> Форк [eyfel/mcp-server-solidworks](https://github.com/eyfel/mcp-server-solidworks) (SolidPilot) с расширением с **47 до 80 MCP-инструментов**, **29 типами узлов Feature Graph IR**, полноценным чертёжным движком ЕСКД/ГОСТ (`create_drawing` А4–А0, `add_drawing_annotation` с осевыми, обрезкой местных видов `crop_view` и нативной шероховатостью ГОСТ 2.309, 2-точечные размеры с допусками по 3D-координатам, русские виды, точный full-sheet `screenshot`), бронебойным COM-слоем (Win32 `IOleMessageFilter`, кэширование STA, авторетрай занятости, очистка зомби-процессов), пакетным ускорением (`set_performance_mode`, `DisplayWhenAdded=false`, `planar_only`), спецификациями BOM (`get_bom`), свойствами ЕСКД/ГОСТ (`custom_properties`), переносом на цилиндры (`wrap_feature`), трансформациями тел (`transform_body`), 3D-кривыми XYZ (`curve_through_xyz`), управлением компонентами сборок (`assembly_component_control`), реалистичными покрытиями (`set_appearance`), 3D-гравировкой текста (`add_sketch_text`), кинематическими сопряжениями сборок (`symmetric`, `limit distance`, `lock_rotation`, `gear`, `width`, `screw`), точной метрологией и сверкой с чертежом (`measure_geometry`, `inspect_dimensions_summary`, `capture_orthographic_sheet`), глобальными уравнениями и конфигурациями, проверкой пересечений и массы сборок, прямым редактированием граней, 3D-поверхностями/спиралями, Hole Wizard и ГОСТ-материалами.
> Подробный список всех отличий и исправлений: [CHANGELOG.md](CHANGELOG.md).

---

## Ключевые возможности

- **Feature Graph IR (`submit_feature_graph`)** — декларативное описание всей детали в одном JSON (или через `graph_path` к файлу на диске) с детерминированной компиляцией, автоматическим `set_performance_mode` для больших графов, геометрическими якорями, серверными фильтрами рёбер (`edge_filter` с `convexity`/`min_length`/`axis`), точными мировыми векторами направления (`direction_vec`), эскизным текстом (`texts`), покрытиями (`appearance`) и автооткатом при ошибке (`rollback_on_error=True`).
- **80 MCP-инструментов + 13 MCP-ресурсов**:
  - **Чертёжный движок ЕСКД / ГОСТ (v1.4.0):** автовыбор шаблонов и форматов ГОСТ А4–А0, сохранение масштаба листа в штампе (`2:1`), строгие подписи разрезов ГОСТ 2.305 (`А-А`, `Б-Б (1:1)`), русские системные виды (`*Спереди`/`*Сверху`/`*Снизу`/`*Слева`/`*Справа`), 2-точечные размеры по 3D-координатам модели с допусками и `prefer_vertex`/`prefer_sketch`, новый инструмент `add_drawing_annotation` (`note`, нативная шероховатость ГОСТ `surface_finish`, осевые `sketch_line`, обрезка местных видов `crop_view`, `view_info`, `move_view`, `delete_dimensions`, `align_dimensions`, `fill_title_block`) и полный экспорт листа в `screenshot`.
  - **Стабильность, скорость и инженерная автоматизация (v1.3.0):** Win32 `IOleMessageFilter` + 4× COM-ретрай + кэшированный STA (**3–4 мс**) + автоочистка зомби-`SLDWORKS`; `set_performance_mode` (заморозка графики и дерева, ускорение 3–5×), `manage_document_units` (MMGS/IPS/MKS/CGS и точность), `custom_properties` (штампы ГОСТ/ЕСКД/ISO и `"SW-Mass"`), `get_bom` (спецификация `.SLDASM` с массами и материалами), `transform_body` (`move`/`rotate`/`copy`/`scale`), `wrap_feature` (гравировка/выдавливание эскиза и текста на цилиндры), `curve_through_xyz` (3D-сплайн по XYZ), `assembly_component_control` (`fix`/`float`/`suppress`/`hide`/`show`/`set_config`/`move_transform`), диагностика сопряжений и DOF сборок в `check_model_health`, проверка массы в `inspect_dimensions_summary`, `add_edge_feature(skip_failed=True)`, `analyze_model(faces, planar_only=True)` и сопряжения `gear`/`width`/`screw`.
  - **Покрытия, 3D-гравировка и кинематика сборок (v1.2.0):** `set_appearance` (10 пресетов покрытий: `black_oxide`, `dark_steel`, `gunmetal`, `machined_steel`, `white_engraving` и др. на деталь/тело/грани/фичи), `add_sketch_text` (3D-гравировка и маркировка), `add_mate` с **`symmetric`**, **граничным расстоянием (`min_value`/`max_value`)** и **`lock_rotation`**, `analyze_assembly("mass")`, `extrude_feature(direction_vec)` и мировая turntable-камера (`iso_left`, `iso_back`, `bottom_iso`, `zoom_padding`).
  - **Метрология и сверка с чертежом (v1.1.0):** `measure_geometry` (рулетка `IMeasure` между гранями/рёбрами/плоскостями + замер толщины стенок лучом `wall_thickness`), `inspect_dimensions_summary` («паспорт детали»: точный аналитический `bbox`, все цилиндры `boss`/`hole`, уровни плоскостей X/Y/Z, скругления, конусы и автоматическая таблица проверок `expected_checks` PASS/FAIL), `capture_orthographic_sheet` (единая 2×2 карточка: Спереди + Сверху + Разрез + Изометрия + габариты).
  - **Параметризация и проверки сборок (v1.1.0):** `manage_equations` (глобальные переменные и уравнения с автолокализацией единиц `mm`), `manage_configurations` (исполнения деталей и сборок), `check_interference` (поиск пересечений и точного объёма коллизий в `.SLDASM`).
  - **2D и 3D эскизы:** примитивы, пакетное создание (`add_sketch_entities`), мгновенная замена геометрии на месте (`replace_sketch_geometry` с флагом `preserve_centerlines=True` для `Revolve`/`RevCut`), 3D-эскизы (`create_3d_sketch`), 3D-спирали (`helix_curve`).
  - **Твёрдотельное, поверхностное и прямое моделирование:** `boss` / `cut` / `revolve` / `revolve_cut` / `sweep` / `sweep_cut` / `loft` / `loft_cut` / `surface_loft` (с `guide_curves`, касательностью, `thin_thickness` и `merge`), `boundary_feature`, `surface_edit` (`knit`, `offset`, `fill`), `direct_edit_face` (Move Face `offset`/`translate`/`rotate` и Delete Face `delete_patch`/`delete_fill` для импортированных STEP), `thicken_surface`, `shell_feature`, `draft_feature`, `combine_bodies`, массивы фич и твёрдых тел (`pattern_bodies`, 2D-сетки, круговые массивы по цилиндрической грани).
  - **Отверстия и резьбы:** `hole_wizard` (ISO/DIN/ANSI/BSI/JIS/GB), `add_cosmetic_thread` (условная резьба), `thread_feature` (физическая 3D-резьба).
  - **Листовой металл, сборки и чертежи:** `sheet_metal_feature`, `insert_component`, `add_mate`, `analyze_assembly`, `create_drawing`, `analyze_drawing` (DXF/DWG → IR), `export_document` (STEP/IGES/STL/PDF/DWG/DXF).
  - **Контроль качества и визуализация:** `check_model_health` (ошибки дерева + `IBody2.Check3`), `screenshot` с живым разрезом **Section View** (с гарантированным автосбросом) и чистым `shaded_edges` без треугольников сетки, `analyze_model` с точным аналитическим `bbox` (`IBody2.GetExtremePoint`) и серверной фильтрацией рёбер, `search_materials` с алиасами ГОСТ (`Д16Т`, `Сталь 45`, `12Х18Н10Т`, `ВТ6` и др.).

---

## Архитектура

```mermaid
flowchart TD
    AI["AI-клиент (Antigravity · Claude Desktop · Cursor)"]
    ADAPT["adapters/claude/server.py<br/>Python MCP SDK (80 tools · 13 resources)"]
    COMP["compiler/solidworks/pycompiler<br/>Детерминированный IR-компилятор + резолвер"]
    EXE["execution/solidworks/SolidworksExecution.exe<br/>C# .NET 4.8 · HTTP REST :5000 · STA-поток"]
    SW["SolidWorks 2025 / 2026 (COM API)"]

    AI -- "MCP (stdio)" --> ADAPT
    ADAPT -- "Feature Graph IR" --> COMP
    ADAPT -- "REST" --> EXE
    COMP -- "REST" --> EXE
    EXE -- "COM (STA)" --> SW
```

| Слой | Каталог | Язык | Назначение |
|---|---|---|---|
| Контракты и IR-схема | `cad-planner/` | JSON / Python | Схема Feature Graph IR (`feature-graph.schema.json`), рецепты (`recipe-usage.md`), чтение DXF/DWG |
| IR-компилятор | `compiler/solidworks/pycompiler/` | Python | Валидация IR, трансляция узлов в команды, резолвер граней/рёбер/осей |
| Исполнительный сервер | `execution/solidworks/` | C# (.NET 4.8) | Единственный слой, работающий с SolidWorks COM API (строго в одном STA-потоке) |
| MCP-адаптер | `adapters/claude/` | Python | MCP-сервер (80 инструментов, 13 ресурсов), автозапуск `SolidworksExecution.exe` |

---

## Быстрая установка и запуск

### Требования
- **Windows 10/11 (x64)**
- **SolidWorks 2025 или 2026** (установлен локально)
- **.NET Framework 4.8** (встроен в Windows 10/11)
- **Python 3.10+** (проверено вплоть до Python 3.13/3.15)
- *(Опционально, только для пересборки C#)* Visual Studio 2022 MSBuild **или** Roslyn `csc.exe` (для `build.ps1`)

### Шаг 1. Клонирование репозитория

```powershell
git clone https://github.com/itzpashok/solidworks-mcp.git
cd solidworks-mcp
```

> В репозитории уже включена свежая скомпилированная сборка `execution\solidworks\SolidworksExecution\bin\Debug\SolidworksExecution.exe` (также доступна отдельным архивом в GitHub Releases) — **компилировать C# для старта не обязательно**.

### Шаг 2. Настройка Python-окружения

```powershell
python -m venv .venv
.\.venv\Scripts\Activate.ps1
pip install -r adapters\claude\requirements.txt
```

### Шаг 3. Подключение к AI-клиенту

MCP-адаптер сам поднимет `SolidworksExecution.exe` при вызове `ensure_ready` (либо можно запустить демон вручную — см. ниже). Замените `<PATH_TO_REPO>` на ваш абсолютный путь (например, `C:\\Users\\you\\solidworks-mcp`).

#### Antigravity (`~/.gemini/config/mcp_config.json`)
```json
{
  "mcpServers": {
    "solidworks": {
      "command": "<PATH_TO_REPO>\\.venv\\Scripts\\python.exe",
      "args": ["<PATH_TO_REPO>\\adapters\\claude\\server.py"],
      "cwd": "<PATH_TO_REPO>\\adapters\\claude"
    }
  }
}
```

#### Claude Desktop (`%APPDATA%\Claude\claude_desktop_config.json`)
```json
{
  "mcpServers": {
    "solidworks": {
      "command": "<PATH_TO_REPO>\\.venv\\Scripts\\python.exe",
      "args": ["<PATH_TO_REPO>\\adapters\\claude\\server.py"],
      "cwd": "<PATH_TO_REPO>\\adapters\\claude"
    }
  }
}
```

#### Cursor (`.cursor/mcp.json`)
```json
{
  "mcpServers": {
    "solidworks": {
      "command": "<PATH_TO_REPO>\\.venv\\Scripts\\python.exe",
      "args": ["<PATH_TO_REPO>\\adapters\\claude\\server.py"],
      "cwd": "<PATH_TO_REPO>\\adapters\\claude"
    }
  }
}
```

После изменения конфига **перезапустите AI-клиент / переподключите MCP-сервер** и выполните в чате проверку: `ensure_ready`.

### Ручной запуск C#-демона (опционально)

```powershell
Start-Process -FilePath ".\execution\solidworks\SolidworksExecution\bin\Debug\SolidworksExecution.exe" `
  -WorkingDirectory ".\execution\solidworks\SolidworksExecution\bin\Debug" `
  -WindowStyle Hidden

# Проверка здоровья сервера:
Invoke-RestMethod http://localhost:5000/health
```

---

## Сборка C#-сервера из исходников

### Вариант A: Через `build.ps1` (без Visual Studio, ~2 сек)
Если в `.tools\roslyn\tasks\net472\csc.exe` лежит пакет `Microsoft.Net.Compilers.Toolset`:
```powershell
.\execution\solidworks\build.ps1
```

### Вариант B: Через MSBuild (Visual Studio 2022)
```powershell
& "C:\Program Files\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\MSBuild.exe" `
  execution\solidworks\SolidworksExecution\SolidworksExecution.csproj /t:Build /p:Configuration=Debug
```

---

## Список MCP-инструментов (80)

> Все линейные размеры в API и Feature Graph IR — в **метрах** (`0.01 = 10 мм`). Углы в низкоуровневых инструментах — в **градусах**, в IR (`revolve`, `chamfer`, `draft`, `sketched_bend`, `mate`) — в **радианах**.

### Жизненный цикл, ускорение и метаданные (9)
- `ensure_ready`, `open_new_part`, `open_document`, `activate_document`, `save_document`, `close_document`
- **`set_performance_mode`** *(v1.3.0)* — пакетная заморозка графики и дерева FeatureManager (ускорение 3–5×)
- **`manage_document_units`** *(v1.3.0)* — система единиц (MMGS/IPS/MKS/CGS) и точность отображения
- **`custom_properties`** *(v1.3.0)* — свойства файла и конфигураций (ЕСКД/ГОСТ/ISO, `"SW-Mass"`)

### 2D / 3D эскизы и кривые (10)
- `create_sketch`, `edit_sketch`, `add_sketch_entity`, `add_sketch_entities`, `add_sketch_constraint`, `add_dimension`
- **`add_sketch_text`** *(v1.2.0)* — 2D-текст для 3D-гравировки и маркировки
- **`replace_sketch_geometry`** — мгновенная замена сегментов в существующем эскизе + `ForceRebuild3` (`preserve_centerlines=True`)
- **`create_3d_sketch`** — 3D-линии, 3D-сплайны и 3D-дуги по 3 точкам
- **`curve_through_xyz`** *(v1.3.0)* — точный 3D-сплайн через массив XYZ-координат

### Твёрдотельное, поверхностное и прямое моделирование (19)
- `extrude_feature` (`boss`, `cut`, `revolve`, `revolve_cut`, `sweep`, `sweep_cut`, `loft`, `loft_cut`, `surface_loft`; `direction_vec`, `guide_curves`, `thin_thickness`, `merge`)
- `add_edge_feature` (`fillet` / `chamfer`; `edge_indices`, `face_index`, `feature_name`, `skip_failed=True`)
- `create_rib`, `add_reference_geometry`, `sheet_metal_feature`, `create_pattern` (`linear` 1D/2D, `circular`, `mirror`, `pattern_bodies=True`)
- `shell_feature`, `draft_feature`, `thicken_surface`, `helix_curve`, `combine_bodies`
- `hole_wizard`, `add_cosmetic_thread`, `thread_feature`
- `boundary_feature`, `surface_edit` (`knit`/`offset`/`fill`), `direct_edit_face` (`offset`/`translate`/`rotate`/`delete_*`)
- **`transform_body`** *(v1.3.0)* — перемещение, поворот, копирование и масштабирование твёрдых тел
- **`wrap_feature`** *(v1.3.0)* — перенос эскиза/текста (`emboss`/`deboss`/`scribe`) на цилиндры и криволинейные грани

### Параметризация, материалы и покрытия (7)
- `modify_dimension`, `edit_feature`, `manage_equations`, `manage_configurations`
- `set_part_material` *(с алиасами ГОСТ)*, `search_materials`, **`set_appearance`** *(v1.2.0, 10 пресетов)*

### Метрология, диагностика и визуализация (8)
- `analyze_model` (`mass_properties`, `geometry`, `bodies`, `edges` с `axis`/`convexity`/`min_length`, `faces` с `planar_only`/`axis`, `features`, `sketch`, `feature_map`)
- `measure_geometry` (`entities` + лучевой замер `wall_thickness`)
- `inspect_dimensions_summary` (паспорт детали + `mass_kg` + `expected_checks`)
- `check_model_health` (ошибки дерева + `IBody2.Check3` + диагностика сопряжений и DOF сборок)
- `screenshot` (turntable-камера, живой разрез `section_plane`, `zoom_padding`), `capture_orthographic_sheet` (2×2 карточка)
- `get_selection`, `verify_state`

### Feature Graph IR и сверка (6)
- `submit_feature_graph` (`graph`, `graph_path`, `rollback_on_error`, авто-`set_performance_mode`), `rebuild_from_ir`, `save_analysis`, `compare_parts`, `compare_assemblies`, `get_recipe`

### Сборки (8)
- `open_new_assembly`, `insert_component`, `add_mate` (`coincident`, `concentric`, `distance`/limit, `angle`, `symmetric`, `gear`, `width`, `screw`, `lock_rotation`), `analyze_assembly`, `save_body_as_part`, `check_interference`
- **`get_bom`** *(v1.3.0)* — структурированная спецификация (BOM) с массами, материалами и свойствами
- **`assembly_component_control`** *(v1.3.0)* — `fix`/`float`/`suppress`/`hide`/`show`/`delete`/`set_config`/`move_transform`

### Чертежи и экспорт (13)
- `create_drawing`, `add_drawing_view`, `add_flat_pattern_view`, `add_drawing_dimension`, `add_drawing_annotation` *(v1.4.0)*, `auto_dimension_drawing`, `auto_center_marks`, `add_hole_callout`, `add_section_view`, `analyze_drawing`, `analyze_slddrw_test`, `export_document`, `batch_export`

---

## Примеры Feature Graph IR

### 1. 3D-пружина (`helix` + `sweep`)
```json
{
  "schema_version": "0.7.2",
  "units": "meters",
  "name": "HelixSpring",
  "nodes": [
    {"id": "s_base", "type": "sketch", "ref": {"datum": "top"},
     "profile": [{"kind": "circle", "diameter": 0.030}]},
    {"id": "h_spring", "type": "helix", "sketch": "s_base",
     "defined_by": "pitch_rev", "pitch": 0.010, "revolutions": 3.0},
    {"id": "s_wire", "type": "sketch", "ref": {"datum": "front"},
     "profile": [{"kind": "circle", "cx": 0.015, "cy": 0.0, "diameter": 0.004}]},
    {"id": "sw_spring", "type": "sweep", "sketch": "s_wire", "path": "h_spring"}
  ]
}
```

### 2. Лопаточное колесо через поверхность + `thicken` + `body_pattern` + `combine` + `edge_filter`
```json
{
  "schema_version": "0.7.2",
  "units": "meters",
  "name": "SurfaceImpeller",
  "nodes": [
    {"id": "s_hub", "type": "sketch", "ref": {"datum": "top"},
     "profile": [{"kind": "circle", "diameter": 0.040}]},
    {"id": "e_hub", "type": "extrude", "sketch": "s_hub", "operation": "boss", "depth": 0.030},
    {"id": "s_b1", "type": "sketch", "ref": {"datum": "top", "offset": 0.005},
     "frame": {"origin": [0, 0.005, 0], "xdir": [1, 0, 0], "ydir": [0, 0, -1]},
     "profile": [{"kind": "spline", "points": [0.015, 0.0, 0.035, 0.005, 0.055, 0.015]}]},
    {"id": "s_b2", "type": "sketch", "ref": {"datum": "top", "offset": 0.025},
     "frame": {"origin": [0, 0.025, 0], "xdir": [1, 0, 0], "ydir": [0, 0, -1]},
     "profile": [{"kind": "spline", "points": [0.015, 0.0, 0.035, -0.005, 0.055, -0.005]}]},
    {"id": "g_tip", "type": "sketch_3d",
     "segments": [{"entity_type": "line", "x1": 0.055, "y1": 0.005, "z1": -0.015,
                   "x2": 0.055, "y2": 0.025, "z2": 0.005}]},
    {"id": "sl_blade", "type": "surface_loft", "profiles": ["s_b1", "s_b2"], "guide_curves": ["g_tip"]},
    {"id": "th_blade", "type": "thicken", "thickness": 0.003, "side": "both", "merge": false},
    {"id": "pat_blades", "type": "circular_pattern", "pattern_bodies": true, "feature": "th_blade",
     "axis": {"datums": ["front", "right"]}, "count": 4, "angle_deg": 360.0},
    {"id": "cb_all", "type": "combine", "operation": "add"},
    {"id": "fil_top", "type": "fillet", "radius": 0.002,
     "edge_filter": {"edge_type": "circle", "radius": 0.020, "radius_tol": 0.001, "y_min": 0.029, "y_max": 0.031}}
  ]
}
```

---

## Тестирование (офлайн, без запуска SolidWorks)

```powershell
$env:PYTHONPATH = ".\adapters\claude;.\compiler\solidworks"
.\.venv\Scripts\python.exe adapters\claude\tests\test_schema_contract.py
.\.venv\Scripts\python.exe adapters\claude\tests\test_execution_client_http.py
.\.venv\Scripts\python.exe compiler\solidworks\pycompiler\tests\test_ir_schema_contract.py
.\.venv\Scripts\python.exe compiler\solidworks\pycompiler\tests\test_compiler.py
```

Ожидаемый результат:
- `test_schema_contract.py` — `OK - 80 tools in sync; 13 resources + 1 template in sync`
- `test_ir_schema_contract.py` — `OK - 24 vocabulary sets / 131 tokens in sync`
- `test_compiler.py` — `59/59 passed`

---

## Частые вопросы и устранение проблем

1. **`COM attach via the Running Object Table failed` при запущенном SolidWorks**
   Убедитесь, что SolidWorks и AI-клиент / `SolidworksExecution.exe` запущены с **одинаковым уровнем прав UAC** (оба без «Запуска от имени администратора», либо оба с ним — Windows изолирует ROT между уровнями целостности).
2. **Новые инструменты не появились после обновления кода**
   Python MCP-адаптер не делает hot-reload: переподключите MCP-сервер `solidworks` в настройках клиента (или перезапустите клиент).
3. **`SaveBMP failed` в `screenshot`**
   Окно SolidWorks не должно быть свёрнуто в панель задач (`SaveBMP` читает OpenGL-буфер активного окна).
4. **Русский SolidWorks (плоскости и материалы)**
   Плоскости `"Front Plane" / "Top Plane" / "Right Plane"` и канонические IR-датумы `"front" / "top" / "right"` автоматически мапятся на `"Спереди" / "Сверху" / "Справа"`. Для материалов можно передавать как ГОСТ (`"Д16Т"`, `"Сталь 45"`, `"12Х18Н10Т"`), так и английские/русские имена из `search_materials`.

---

## Лицензия и атрибуция

Основано на **SolidPilot** ([eyfel/mcp-server-solidworks](https://github.com/eyfel/mcp-server-solidworks)), Copyright (c) 2025–2026 Çağatay Bakan.
Распространяется по лицензии **[GNU Affero General Public License v3.0](LICENSE)** (AGPL-3.0).
