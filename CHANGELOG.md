# Changelog

Все значимые изменения модернизированного форка **`itzpashok/solidworks-mcp`** (на базе `eyfel/mcp-server-solidworks`, коммит `506ef87`).

---

## [1.0.0] — 2026-11-29

Крупное обновление функциональности, точности и стабильности для работы с **SolidWorks 2025/2026** (включая русскую локализацию интерфейса): расширение с **47 до 60 MCP-инструментов**, с **21 до 26 типов узлов Feature Graph IR**, 3D-поверхности и спирали, визуальная верификация с живыми разрезами, быстрое in-place редактирование эскизов и диагностика здоровья модели.

### Новые MCP-инструменты (+13 инструментов: 47 → 60)

#### Отверстия, резьбы и элементы ГОСТ
- **`add_cosmetic_thread`** — нативное условное изображение резьбы (ISO/DIN/ANSI/BSI/JIS/GB, `blind` / `up_to_next` / `through`, выбор рёбер по `edge_indices` или автоматически по `feature_name` + `on_face_index`, настройка `callout` и `shaded`).
- **`hole_wizard`** — нативный SolidWorks Hole Wizard (`tap`, `counterbore`, `countersink`, `hole`, `pipe_tap`) с поддержкой нескольких точек на выбранной грани, резьбовых классов и условной резьбы.
- **`thread_feature`** — физическая 3D-винтовая резьба (`swFmSweepThread`, `Metric Die` / `Metric Tap` / `Inch Die` / `Inch Tap`, `cut` / `extrude`, глубина или число витков, правая/левая, смещение, подрезка торцов).

#### Продвинутое 3D-моделирование (поверхности, спирали, оболочки, булевы операции)
- **`shell_feature`** — оболочка (`InsertFeatureShell`) с удалением выбранных граней (`face_indices`) и направлением внутрь/наружу.
- **`draft_feature`** — уклон граней (`InsertMultiFaceDraft`) от нейтральной плоскости или грани (`neutral_plane` / `neutral_face_index`).
- **`create_3d_sketch`** — 3D-эскиз (`Insert3DSketch`) с 3D-линиями (`line`), 3D-сплайнами (`spline`) и 3D-дугами по 3 точкам (`arc_3pt`) для направляющих кривых лофта и 3D-траекторий.
- **`thicken_surface`** — придание постоянной нормальной толщины поверхностному телу (`FeatureBossThicken` / `FeatureCutThicken`, стороны `side1` / `side2` / `both` с равномерным делением `t/2` при `split_both=True`, флаг `merge`).
- **`helix_curve`** — 3D-спираль / геликоид (`InsertHelix`) из кругового эскиза (`pitch_rev`, `height_rev`, `height_pitch`, `spiral`, конусность, направление, начальный угол) для пружин, шнеков и винтовых каналов.
- **`combine_bodies`** — булевы операции над твёрдыми телами (`InsertCombineFeature`: `add`, `subtract`, `common`) в многотельных деталях.

#### Визуальная верификация, материалы, диагностика и быстрые правки
- **`screenshot`** — рендер вьюпорта SolidWorks (`SaveBMP` → PNG/BMP) в стандартных видах (`isometric`, `front`, `back`, `top`, `bottom`, `left`, `right`, `trimetric`, `dimetric`, `current`), режимах отображения (`shaded_edges`, `shaded`, `hlr`, `hlv`, `wireframe`), с поддержкой:
  - живого **разреза `Section View`** (`section_plane`, `section_offset`, `section_flip`) с авто-сбросом после снимка;
  - скрытия осей/плоскостей/триады/эскизов (`hide_origins=True`);
  - произвольного вращения вида (`yaw_deg`, `pitch_deg`);
  - сохранения напрямую в `file_path` или `output_path`.
- **`search_materials`** — поиск материалов по установленным библиотекам `.sldmat` (русским и английским) с возвратом плотности `density_kg_m3` и встроенной таблицей алиасов ГОСТ (например, `Д16Т`, `АМг6`, `Сталь 45`, `12Х18Н10Т`, `ВТ6`, `Л63`, `Капролон`).
- **`check_model_health`** — комплексная диагностика без изменения `state_version`: обход всего дерева FeatureManager (`GetErrorCode2` — красные ошибки и жёлтые предупреждения) + геометрическая проверка всех тел через `IBody2.Check3`.
- **`replace_sketch_geometry`** — замена всех примитивов внутри существующего 2D-эскиза на месте + `ForceRebuild3` и возврат `check_model_health` (~1 сек вместо полной пересборки модели).

---

### Улучшения существующих инструментов и IR-компилятора

- **`extrude_feature`**:
  - добавлены операции вырезания `revolve_cut`, `sweep_cut`, `loft_cut`;
  - добавлена операция **`surface_loft`** (`InsertLoftRefSurface2`);
  - добавлены параметры **`merge`** (для многотельного моделирования), **`thin_thickness` / `thin_thickness2` / `thin_type`** (тонкостенные `boss`, `revolve`, `sweep`, `loft`), **`guide_curves`** (направляющие кривые `Mark=2` в `loft` / `surface_loft`), `closed`, `start_tangency`, `end_tangency`, `profile_sketch`;
  - `sweep` / `sweep_cut` теперь принимают в `path_sketch` не только 2D-эскизы, но и 3D-кривые / спирали (`REFERENCECURVES` / `helix_curve`).
- **`create_pattern`**:
  - добавлен 2D-линейный массив (`direction2`, `count2`, `spacing2`, `flip2`);
  - добавлена ось по цилиндрической/конической грани (`axis_face_index`) для кругового массива;
  - добавлен **массив твёрдых тел** (`pattern_bodies=True`, `body_indices`, `merge`) для `linear`, `circular` и `mirror`, с автопоиском нужного тела по имени порождающей фичи (`feature_name`) — обходит особенность SolidWorks `GetBodies2` с обратным порядком тел.
- **`add_edge_feature`**:
  - умные селекторы рёбер: `face_index` (внешний контур грани), `feature_name` + `edge_type` (`circle` / `line`) + `on_face_index`, и флаг `tangent_propagate`.
- **`analyze_model`**:
  - `mass_properties`: все числа форматируются через `CultureInfo.InvariantCulture` (точка вместо русской запятой), добавлены `mass_kg`, `density`, `material` и точный плотный **`bbox`** по тесселяции реальных граней твёрдых тел (`IFace2.GetTessTriangles`);
  - `edges`: серверные фильтры `edge_type` (`circle | line | spline`), `radius` + `radius_tol`, границы `x_min/x_max/y_min/y_max/z_min/z_max`, `limit`, плюс поля `type`, `radius`, `center` на отфильтрованных круговых рёбрах.
- **`submit_feature_graph`**:
  - добавлен **`graph_path`** (чтение Feature Graph JSON напрямую с диска);
  - добавлен **`rollback_on_error=True`** (автозакрытие чернового документа при ошибке компиляции).
- **IR-компилятор (`pycompiler` & `feature-graph.schema.json`)**:
  - новые типы узлов: `cosmetic_thread`, `hole_wizard`, `shell`, `draft`, `thread`, `sketch_3d`, `surface_loft`, `thicken`, `helix`, `combine` (**26 типов узлов**);
  - геометрический селектор **`edge_filter`** в узлах `fillet` и `chamfer` (`resolve_edges_by_filter`);
  - автоматическая батч-отправка эскизов с `≥ 8` примитивами через `add_sketch_entities`;
  - резолвер цилиндрических граней (`resolve_cylinder_face_by_anchor`) для `circular_pattern.axis.face`.
- **`set_part_material`**:
  - автоматический fallback по ГОСТ-алиасам (`Д16Т → 2024-T3`, `Сталь 45 → AISI 1045`, `12Х18Н10Т → AISI 321` и т. д.) и EN↔RU переключению названий (`Alloy ↔ Сплав`, `Steel ↔ Сталь`).
- **Сборка без Visual Studio**:
  - добавлен скрипт [`execution/solidworks/build.ps1`](execution/solidworks/build.ps1) для быстрой сборки `SolidworksExecution.exe` через Roslyn `csc.exe` за ~2 секунды;
  - в `SolidworksExecution.csproj` добавлены недостающие ссылки `System.Drawing`, `System.Xml`, `Microsoft.CSharp`.

---

### Исправленные баги
1. **`arc_center` на округлённых координатах (6 знаков):** добавлен автоматический fallback на `Create3PointArc` с сохранением точных концевых точек — контуры с дугами больше не разваливаются из-за микропогрешности радиуса.
2. **Русская локаль SolidWorks (`ru-RU`):**
   - исправлены запятые вместо точек в `mass_properties` и `bbox`;
   - исправлена ошибка `MATERIAL_NOT_FOUND` при английских/ГОСТ названиях материалов;
   - обеспечена языконезависимая работа с плоскостями (`Front/Top/Right ↔ Спереди/Сверху/Справа`) в `screenshot(section_plane=...)`, эскизах и массивах.
3. **`HoleWizard5` на резьбовых отверстиях (`swWzdTap`):** передача `-1` для `Value1..Value12` с настройкой параметров через `IWizardHoleFeatureData2` убрала паразитную огромную зенковку.
4. **`revolve_cut`:** переведён на `FeatureRevolveCut2` с fallback на `FeatureRevolve2(..., Merge=true)`.
5. **`combine_bodies` COM-маршалинг:** переведён на выделение тел по `Mark=1`/`Mark=2` с `InsertCombineFeature(opCode, null, null)` + fallback `DispatchWrapper[]`.
6. **`screenshot`:** очистка выделения (`ClearSelection2`) и временное скрытие триады/плоскостей убрали визуальный шум на рендерах.

---

### Верификация
- **Контракты и офлайн-тесты:**
  - `test_schema_contract.py` — **60/60 tools + 13 resources in sync**
  - `test_ir_schema_contract.py` — **24 vocabulary sets / 125 tokens in sync**
  - `test_execution_client_http.py` — **PASSED**
  - `test_compiler.py` — **58/58 PASSED**
- **Живые проверки в SolidWorks 2025 (33.5.0):**
  - Производственная плита `РДТУ.2500.3100.03` с 26 резьбами `M12-6H` (Hole Wizard + Cosmetic Threads);
  - Центробежная крыльчатка `Impeller` (12 3D-винтовых лопаток, двухступенчатая обрезка вращением, шпоночный паз `6×3`, `R1`, проверка здоровья `healthy=true` и живой разрез `Section View`);
  - Поверхностная крыльчатка через `graph_path` (`surface_loft` + `sketch_3d` + `thicken` + `body_pattern` + `combine` + `fillet(edge_filter)`);
  - 3D-пружина (`helix_curve` + `sweep`);
  - Тонкостенное выдавливание + мгновенное редактирование `replace_sketch_geometry` (~0,9 с).
