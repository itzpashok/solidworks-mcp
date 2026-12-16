# Changelog

Все значимые изменения модернизированного форка **`itzpashok/solidworks-mcp`** (на базе `eyfel/mcp-server-solidworks`, коммит `506ef87`).

---

## [1.4.0] — 2026-12-17

Крупный релиз **полноценного чертёжного движка ЕСКД / ГОСТ** (**79 → 80 MCP-инструментов**): автоматическое создание чертежей А4–А0 с форматами ГОСТ, сохранение масштаба листа, строгие обозначения видов/разрезов ГОСТ 2.305 (`А-А`, `Б-Б (1:1)`), прецизионные 2-точечные размеры с допусками по 3D-координатам модели, локализованные русские виды, осевые линии в видах, обрезка местных видов (`crop_view` с линией обрыва), нативная шероховатость ГОСТ 2.309 (`ISFSymbol`) и точный экспорт полного листа чертежа без обрезки рамки.

### Новый MCP-инструмент (+1 инструмент: 79 → 80)
- **`add_drawing_annotation`** (`Services/SolidWorksService.Drawing.cs`, `Controllers/ToolController.cs`, `adapters/claude/server.py`, `tool-schemas.json`) — универсальный инструмент оформления и компоновки чертежей ЕСКД/ГОСТ:
  - `kind="note"` — текстовые заметки, технические требования, таблицы параметров резьбы и выноски со стрелкой по 2D-координатам листа (`leader_x`/`leader_y`) или 3D-координатам модели (`model_leader_pt`);
  - `kind="surface_finish"` — нативный знак шероховатости ГОСТ 2.309 (`InsertSurfaceFinishSymbol3` + `GOSTNotation=true` + корректная 1-индексация `ISFSymbol.SetText(2, roughness)` для вывода `Ra 3,2`/`Ra 6,3` прямо на полке);
  - `kind="sketch_line"` — построение вспомогательных осевых линий, сплошных отрезков и осевых окружностей внутри эскиза вида в истинном масштабе модели 1:1 (`sk.ModelToSketchTransform`) по 3D-точкам модели (`model_p1`/`model_p2`) или координатам листа — для простановки живых размеров со стрелками между осями;
  - `kind="crop_view"` — обрезка местного вида/разреза (`IView.Crop2`) по прямоугольнику модели/листа с настраиваемой волнистой/ломаной линией обрыва ЕСКД (`jagged`, `intensity`) и точным переносом центра обрезанного окна в `(target_cx, target_cy)` с возвратом `crop_sheet_box`;
  - `kind="view_info"` — чтение контуров (`outline`), позиций и масштабов всех видов и листа (read-only);
  - `kind="move_view"` — перемещение вида с отрывом проекционной связи (`RemoveAlignment`) и умным переключением масштаба (`UseSheetScale = 1` при совпадении с масштабом листа);
  - `kind="delete_dimensions"` / `kind="align_dimensions"` / `kind="fill_title_block"` — массовая очистка/выравнивание размеров и заполнение свойств основной надписи.

### Апгрейд существующих чертёжных инструментов и скриншотов
- **`create_drawing` (`SolidWorksService.Drawing.cs`):**
  - Параметры `paper_size` (`A4`/`A3`/`A2`/`A1`/`A0`), `standard` (`gost`/`iso`/`ansi`), `scale`, `first_angle`.
  - Автопоиск шаблонов ГОСТ (`gost-part drw.drwdot` + `a3 - gost_sh1_land.slddrt` и др.) и настройка через `SetupSheet5` + `ISheet.SetScale`.
  - Строгое оформление подписей по ГОСТ 2.305-2008: отключение префиксов `"СЕЧЕНИЕ "` / `"МАСШТАБ "` (`swDetailingSectionViewLabels_*` → чистые `А-А`, `Б-Б (1:1)`), удаление хвостовых нулей допусков (`swDimRemoveTrailingZeroes`).
- **`add_drawing_view` и `add_section_view` (`SolidWorksService.Drawing.cs`):**
  - Автоматический фоллбэк на русские системные имена видов (`*Спереди`, `*Сверху`, `*Снизу`, `*Слева`, `*Справа`, `*Изометрия`) в русской локализации SolidWorks.
  - Защита масштаба листа от авто-сброса SolidWorks при вставке первого вида (`GetProperties2()` + `SetScale`), автоматическая привязка `UseSheetScale = 1` при совпадении масштаба вида с листом (в основной надписи стабильно отображается `2:1`).
- **`add_drawing_dimension` (`SolidWorksService.Drawing.cs`):**
  - Поддержка 1- и 2-объектных размеров (`px/py`, `px2/py2`), автопроекция точных 3D-точек модели (`view_name` + `model_p1`/`model_p2` через `IView.ModelToViewTransform`).
  - Приоритеты выбора `prefer_vertex1/2` и `prefer_sketch1/2` (детерминированный выбор вершин, фасок и построенных осевых линий поверх плотной штриховки).
  - Полная параметризация ЕСКД/ISO: `dim_type` (`smart`/`horizontal`/`vertical`/`diameter`/`radius`/`angle`), `text_x`/`text_y`, допуски (`symmetric`/`bilateral`/`min`/`max` в `mm`/`deg`/`arcmin`), `decimals`/`tol_decimals`, `as_diameter`, `prefix`/`suffix`/`callout_above`/`callout_below`/`override_text`.
- **`screenshot` (`SolidWorksService.Visual.cs`):**
  - Для чертежей `.SLDDRW` реализовано точное кадрирование всего листа через `ViewZoomTo2` по размерам активного листа и прямой экспорт `SaveAs3(".png")` без обрезки правой рамки и основной надписи.

### Верификация
- Офлайн-контракты: `test_schema_contract.py` (**80/80 tools** + **13 resources + 1 template**), `test_ir_schema_contract.py` (**24 sets / 131 tokens**), `test_execution_client_http.py`, `test_compiler.py` (**59/59 passed**).
- Живая сквозная проверка в **SolidWorks 2025 SP5 (33.5.0 RU)** на заводском чертеже детали **«Крышка» `298 2`** (А3 ГОСТ, единый масштаб `2:1`):
  - 3D-модель: 22/22 метрологических проверок пройдены с `Δ = 0,000 мм`, масса `0,174 кг` (табл. `0,175 кг`), 0 ошибок/предупреждений;
  - Чертёж А3 ГОСТ: **36/36 живых размеров со стрелками** (`Δ = 0,000 мм / 0,000°`, включая `20 ±0,12`, `R14,87 ±0,15`, `54° ±45'`, `34° ±45'`, `15 ±0,05`, `1 ±0,05` по осевым линиям), 3 обрезанных местных вида `Б-Б`, `В-В`, `Д` в масштабе `2:1` с линией обрыва, нативные знаки `Ra 3,2 (√)` и `Ra 6,3`, основная надпись `Масштаб 2:1`, экспорт `.SLDDRW` + векторный `.PDF` + полный `.PNG` за **48,9 с**.

---

## [1.3.0] — 2026-12-17

Крупный инженерный релиз **стабильности COM-слоя, ускорения пакетных операций, точности размеров/массы и 8 новых CAD/сборочных инструментов** (расширение с **71 до 79 MCP-инструментов**), основанный на лучших практиках SolidWorks 2025/2026 API.

### Стабильность COM и защита от вылетов / зависаний
- **Win32 `IOleMessageFilter` (`Infrastructure/StaExecutor.cs`):** на выделенном `SolidWorksStaThread` регистрируется нативный COM-фильтр `CoRegisterMessageFilter` — при временной занятости SolidWorks (`SERVERCALL_RETRYLATER` / `RPC_E_CALL_REJECTED`) вызов автоматически и мягко повторяется каждые 150 мс до 45 с без падения и без блокировки очереди сообщений Windows.
- **Автоповтор временных COM-сбоев (`Controllers/ToolController.cs`):** добавлена 4-кратная ретрай-обёртка на транзиентные коды занятости SolidWorks (`0x80010001`, `0x80010005`, `0x8001010A`, `0x800AC472`).
- **Кэшируемое STA-подключение (`Services/SolidWorksService.cs`):** кэширование активной COM-ссылки `_sharedSw` с мгновенной проверкой живучести `IsSwAlive()` и автосбросом при перезапуске процесса — повторный `ensure_ready` выполняется за **3–4 мс** (вместо повторного ROT-поиска).
- **Автоочистка зомби-процессов `SLDWORKS` (`EnsureReady`):** если в памяти зависли безоконные процессы SolidWorks (`MainWindowHandle == 0 && MainWindowTitle == ""`), сервер безопасно очищает их перед чистым запуском вместо ложной блокировки.
- **Гарантированное восстановление UI (`EnsureInteractiveUi`):** автоматический возврат `EnableGraphicsUpdate = true`, `EnableFeatureTree = true` и `CommandInProgress = false` перед скриншотами, ортокартами, сохранением и закрытием документов.

### Ускорение работы (3–6× на сложных деталях и графах)
- **Новый инструмент `set_performance_mode` (`Services/SolidWorksService.Productivity.cs`):** пакетное замораживание перерисовки вьюпорта (`IModelView.EnableGraphicsUpdate = false`) и дерева построения (`FeatureManager.EnableFeatureTree = false`) с гарантированным восстановлением и перерисовкой.
- **Автоматический performance-mode в `submit_feature_graph` (`adapters/claude/server.py`):** многошаговые графы (`>= 4` узлов) автоматически исполняются под `set_performance_mode(enabled=True)` в блоке `try/finally`.
- **`SketchManager.DisplayWhenAdded = false` (`Services/SolidWorksService.Sketch.cs`):** отключена поштучная перерисовка каждого сегмента в `add_sketch_entities` и `replace_sketch_geometry` (совместно с `AddToDB = true`).
- **Быстрая предфильтрация `analyze_model("faces", planar_only=True, axis=...)` (`Services/SolidWorksService.Analyze.cs`, `pycompiler/resolver.py`):** проверка `IsPlane()` и `Normal` выполняется ДО тяжёлых `GetArea()` / `GetUVBounds()` / `Evaluate()` (с сохранением стабильной нумерации индексов граней) — ускорение в **5–6×** на деталях с 1500+ гранями гравировки (`01_Vise_Base.SLDPRT`: **5,8 с** вместо 30–40 с).
- **Исправлен баг фильтра `axis` без `near` (`Analyze.cs`):** ранее `axis` в `analyze_model("faces")` и `analyze_model("edges")` игнорировался, если не был передан `near`.

### Точность размеров, устойчивость операций и диагностика
- **Точный `direction_vec` для граней и плоскостей (`Services/SolidWorksService.Features.cs`):** инспекция `ISketch.GetReferenceEntity(ref refType)` отличает эскиз на грани (`swSelFACES`) от эскиза на опорной плоскости (`RefPlane`) и безошибочно выбирает направление выреза/вытягивания (проверено на живых моделях: погрешность объёма **0,0002 см³**).
- **Отказоустойчивые скругления и фаски `add_edge_feature(..., skip_failed=True)` (`Features.cs`):** если пакетный `FeatureFillet3` / `InsertFeatureChamfer` падает из-за одного проблемного ребра, включается поочерёдный обход рёбер с отчётом `applied_count`, `skipped_count`, `skipped_indices` и `features`.
- **Диагностика сборок в `check_model_health` (`Services/SolidWorksService.Visual.cs`):** поддержка `.SLDASM` с точным чтением `swConstrainedStatus_e` (`fixed`, `fully_defined`, `under_defined`, `over_defined`) и проверкой всех сопряжений `MateGroup` (`total_mates`, `mate_errors`).
- **Масса и проверка массы в `inspect_dimensions_summary` (`Services/SolidWorksService.Metrology.cs`):** добавлены поля `mass_kg`, `volume_cm3`, `surface_area_cm2`, `center_of_mass_mm`, `material_name`, а также поддержка проверок `kind="mass_kg"` (`expected_kg`/`tol_kg`) и `kind="bbox"` с `axis`.
- **Механические сопряжения в `add_mate` (`Services/SolidWorksService.Assembly.cs`):** добавлены типы **`gear`** (`swMateGEAR = 10`), **`width`** (`swMateWIDTH = 11`) и **`screw`** (`swMateSCREW = 17`) с параметрами передаточного отношения `gear_ratio_num` / `gear_ratio_den`.

### Новые MCP-инструменты (+8 инструментов: 71 → 79)
1. **`set_performance_mode`** — управление режимом пакетного ускорения (заморозка графики и дерева FeatureManager).
2. **`manage_document_units`** — чтение и настройка системы единиц активного документа (`MMGS`, `IPS`, `MKS`, `CGS`) и количества знаков после запятой.
3. **`custom_properties`** — чтение, запись, пакетная запись (`batch_set`) и удаление свойств файла / конфигураций (для штампов ЕСКД/ГОСТ/ISO и спецификаций, с живым вычислением выражений вроде `"SW-Mass"`).
4. **`get_bom`** — извлечение структурированной спецификации (BOM) из активной сборки `.SLDASM` с группировкой по детали+конфигурации, количеством, материалом, массой штуки/позиции, общей массой сборки и пользовательскими свойствами.
5. **`transform_body`** — перемещение, поворот, копирование и масштабирование твёрдых тел в многотельных деталях (`InsertMoveCopyBody2` / `InsertScale`).
6. **`wrap_feature`** — перенос (`emboss` / `deboss` / `scribe`) 2D-эскиза или текста на цилиндрическую, коническую или криволинейную грань (`InsertWrapFeature2` с автофоллбэком `SplineSurface`).
7. **`curve_through_xyz`** — построение точной 3D-кривой (сплайна) через массив XYZ-координат (`InsertCurveFileBegin/Point/End`) для 3D-траекторий и направляющих лофта/свипа.
8. **`assembly_component_control`** — управление компонентами сборки (`fix`, `float`, `suppress`, `unsuppress`, `hide`, `show`, `delete`, `set_config`, `move_transform` для кинематических проверок).

### Верификация
- Офлайн-контракты: `test_schema_contract.py` (**79/79 tools** + **13 resources + 1 template**), `test_ir_schema_contract.py` (**24 sets / 131 tokens**), `test_execution_client_http.py`, `test_compiler.py` (**59/59 passed**).
- Полный живой прогон в **SolidWorks 2025 SP5 (33.5.0 RU)** (`31 с`, 0 вылетов, 0 ошибок):
  - `ensure_ready` (кэш **3,9 мс**), `manage_document_units` (MMGS/3 знака), `set_performance_mode` (12-фичевая деталь за **4,13 с**);
  - `direction_vec` на грани и опорной плоскости: объём `165,6440` vs `165,6438 см³` (`err = 0,0002 см³`);
  - `add_edge_feature(skip_failed=True)`, `custom_properties` (`"SW-Mass"` → `0.81`), `curve_through_xyz` (`Кривая1`), `inspect_dimensions_summary` (`all_passed=True`, `mass_kg=0,82378`), `transform_body` (`copy+move` + `scale`), `wrap_feature` (`Перенос1` на цилиндре за **0,59 с**);
  - `01_Vise_Base.SLDPRT` (1500+ граней гравировки): `analyze_model(faces, planar_only=True, axis=[0,0,1])` за **5,815 с**;
  - `CV155125_Vise.SLDASM`: `check_model_health` за **0,48 с** (`healthy=True`, `27/27` сопряжений, `0` ошибок, `1` fixed, `10` fully defined, `1` under-defined, `0` over-defined), `get_bom` за **0,17 с** (`7` уникальных позиций, `12` экземпляров, точная масса `6,8499 кг`), `assembly_component_control` (`hide`/`show`/`move_transform`) + `check_interference` = `0` коллизий.

---

## [1.2.0] — 2026-11-30

Релиз реалистичной визуализации, 3D-гравировки, кинематических сопряжений сборок и детерминированного геометрического управления: расширение с **69 до 71 MCP-инструмента**, 10 встроенных пресетов покрытий, настоящая 3D-гравировка текста, симметричные и граничные сопряжения сборок, фильтрация рёбер по выпуклости и исправленная turntable-камера.

### Новые MCP-инструменты (+2 инструмента: 69 → 71)
- **`set_appearance`** (`SolidWorksService.Visual.cs`) — управление внешним видом и покрытием на уровне всей детали (`scope='part'`), отдельного тела (`scope='body'`) или выбранных граней (`scope='faces'` по `face_indices`, `feature_name` или геометрическому `face_filter` с `x/y/z` и `normal`):
  - 10 встроенных пресетов: `black_oxide`, `dark_steel`, `gunmetal`, `machined_steel`, `chrome`, `aluminum`, `brass`, `white_engraving`, `anodized_red`, `anodized_blue`, плюс произвольные `hex_color` / `rgb` / `shininess` / `transparency`.
  - Поддержка графового поля `"appearance"` в Feature Graph IR (включая привязку к имени фичи по `node_id` для автоматической контрастной раскраски гравировок и шкал).
- **`add_sketch_text`** (`SolidWorksService.Sketch.cs`) — вставка 2D-текста (`InsertSketchText` + `ITextFormat`: шрифт, высота `height`, `bold`, `italic`, `alignment`, `flip_horizontal`/`flip_vertical`, `width_factor`, `spacing`) в активный эскиз для 3D-гравировки и маркировки деталей. Поддерживается также декларативно в IR через поле `"texts"` у узла `sketch`.

### Улучшения существующих инструментов, кинематики и рендеринга
- **`add_mate` (`SolidWorksService.Assembly.cs`)** — полноценная кинематика сборок:
  - новый тип сопряжения **`symmetric`** (`swMateSYMMETRIC = 8`) с указанием плоскости симметрии (`plane='Right Plane'`);
  - **граничное расстояние (`min_value` / `max_value`)** в `mate_type='distance'` (`AddMate5` Limit Distance) для задания реального рабочего хода узлов без коллизий;
  - флаг **`lock_rotation=True`** на `concentric`-сопряжениях для полной фиксации крепежа (болты/винты без `(-)` в дереве).
- **`analyze_assembly("mass")`** — расчёт полной массы сборки (`mass_kg`), объёма (`volume_cm3`), площади поверхности, центра масс (`center_of_mass_mm`) и габаритного бокса сборки (`bbox_mm`).
- **`extrude_feature(direction_vec)` и IR `extrude`** — явный мировой вектор направления `[dx, dy, dz]`, вычисляющий сторону вытягивания/выреза по истинной 3D-нормали эскиза (`s2m.ArrayData[6..8]`), что исключает ошибки инверсии на гранях.
- **`analyze_model("edges")` и `edge_filter`** — добавлены фильтры **`convexity`** (`convex` / `concave` / `smooth` по двугранному углу смежных граней), **`min_length`**, **`max_length`** и проброс **`axis`** в `pycompiler/resolver.py` для пакетных фасок и скруглений.
- **Камера и кадрирование (`Visual.cs`)**:
  - в `screenshot` экранное вращение `RotateAboutCenter` (переворачивавшее модель при `yaw_deg`) заменено на точную мировую **turntable-ориентацию (`IModelView.Orientation3`)** с вертикальной осью `+Y` + добавлены пресеты ракурсов **`iso_left`**, **`iso_back`**, **`bottom_iso`**;
  - добавлен отступ **`zoom_padding`** (по умолчанию `0.86` в `screenshot` и `0.82` в `capture_orthographic_sheet`), устраняющий обрезание ортовидов по краям кадра;
  - `capture_orthographic_sheet` теперь выводит габаритный бокс в подвале и для сборок `.SLDASM`.
- **Таймаут адаптера (`adapters/claude/config.py`)**: `HTTP_TIMEOUT` по умолчанию увеличен с `30 с` до `120 с` для стабильного анализа многогранных деталей с 3D-гравировкой текста.

### Верификация
- Офлайн-контракты: `test_schema_contract.py` (**71/71 tools**), `test_ir_schema_contract.py` (**24 sets / 131 tokens**), `test_execution_client_http.py`, `test_compiler.py` (**59/59 passed**).
- Сквозная проверка в **SolidWorks 2025 (33.5.0 RU)** на полной 12-компонентной кинематической сборке 5-осевых тисков **ZPP CNC CV155125** (`01_Vise_Base` .. `07_SHCS_M6_Cap` + `CV155125_Vise.SLDASM`): 7/7 здоровых деталей, 3D-гравировка и шкалы, чёрное оксидирование, **27/27 решённых сопряжений** (включая `Симметричный1` и `Граничное расстояние1` `20..44 мм`), **`check_interference` = `0` коллизий (`0.0 мм³`)**, масса `6.85 кг` (паспорт `7 кг`).

---

## [1.1.0] — 2026-11-29

Крупный релиз метрологии, автоматической сверки 3D-модели с чертежом, параметризации, анализа сборок и прямого редактирования: расширение с **60 до 69 MCP-инструментов** и с **26 до 29 типов узлов Feature Graph IR**.

### Новые MCP-инструменты (+9 инструментов: 60 → 69)

#### Метрология и автоматическая сверка с чертежом (`SolidWorksService.Metrology.cs`, `Visual.cs`)
- **`measure_geometry`** — «умная рулетка» SolidWorks (read-only):
  - `mode='entities'`: точные измерения через `IModelDocExtension.CreateMeasure()` между 1–2 гранями/рёбрами/плоскостями/осями (`distance_mm`, `normal_distance_mm`, `center_distance_mm`, `delta_mm`, `angle_deg`, `diameter_mm`, `radius_mm`, `length_mm`, `area_mm2`, `is_parallel`, `is_perpendicular`, `is_intersect`);
  - `mode='wall_thickness'`: лучевой замер толщины стенок в произвольной точке и направлении (`IModelDoc2.RayIntersections` с `DispatchWrapper[]` + отказоустойчивый Möller–Trumbore fallback) — возвращает каждый сегмент «вход → выход» и `min/max_thickness_mm`.
- **`inspect_dimensions_summary`** — «паспорт готовой 3D-детали» для мгновенной сверки с чертежом (read-only):
  - точный аналитический `bbox` в мм;
  - классификация всех цилиндров на `boss` (наружный вал/бобышка) vs `hole` (отверстие) с `diameter_mm`, `axis`, `origin_mm`, `span_mm`, `length_mm`;
  - группировка плоских ступенек/уровней по `x_levels_mm`, `y_levels_mm`, `z_levels_mm`;
  - радиусы тороидальных скруглений (`fillet_tori`) и конусы/фаски (`cones`);
  - опциональный параметр **`expected_checks`** (`[{label, kind, expected_mm, tol_mm}]`) — автоматическая таблица верификации **PASS/FAIL** с `actual_mm` и `delta_mm`.
- **`capture_orthographic_sheet`** — генерация единой 2×2 верификационной карточки PNG за один вызов (`FRONT (HLV/HLR)` + `TOP (HLV/HLR)` + `SECTION` + `ISOMETRIC (SHADED)` + подписи видов и строка точного `BBox` в мм).

#### Параметризация и проверка сборок (`SolidWorksService.Parametrics.cs`)
- **`manage_equations`** — управление глобальными переменными и уравнениями (`list`, `set`, `batch_set`, `delete`) через `IEquationMgr` с автоадаптацией суффикса `mm` для русской локализации SolidWorks.
- **`manage_configurations`** — управление конфигурациями (`list`, `add`, `activate`, `delete`) в деталях и сборках.
- **`check_interference`** — проверка пересечений в активной сборке `.SLDASM` через `IAssemblyDoc.InterferenceDetectionManager` с точным объёмом коллизий `volume_mm3`, списком конфликтующих компонентов и гарантированным выходом `mgr.Done()`.

#### Поверхностное и прямое редактирование (`SolidWorksService.Surfacing.cs`)
- **`boundary_feature`** — многопрофильное плавное построение `boss` / `cut` / `surface` с направляющими (`direction1_sketches`, `direction2_sketches`, `thin_thickness`, `merge`) через стабильные COM-методы `InsertProtrusionBlend2` / `InsertCutBlend` / `InsertLoftRefSurface2`.
- **`surface_edit`** — редактирование поверхностей:
  - `operation='knit'` (`InsertSewRefSurface` с выбором `SURFACEBODY` и `UseGapFilters=true` — сшивка поверхностей в единое листовое или твёрдое тело);
  - `operation='offset'` (`InsertOffsetSurface` — смещение/копирование граней);
  - `operation='fill'` (`InsertFillSurface2` — заполнение замкнутого контура эскиза или рёбер).
- **`direct_edit_face`** — прямое редактирование граней на нативных и импортированных `STEP/IGES` телах:
  - Move Face (`offset`, `translate`, `rotate` через `InsertMoveFace3`);
  - Delete Face (`delete_only`, `delete_patch`, `delete_fill`, `delete_fill_tangent` через `Extension.InsertDeleteFace`).

### Улучшения и исправления багов
- **Аналитический `bbox` без погрешности хорд (`ComputeTightSolidBBox`):** переведён с тесселяции `GetTessTriangles` (дававшей погрешность `-0,22 мм` на цилиндрах `Ø150`) на точный `IBody2.GetExtremePoint` по `±X/±Y/±Z` — точность `0,000 мм` и в ~100 раз быстрее.
- **Фикс `screenshot(display_mode='shaded_edges')`:** заменён `ViewDisplayFaceted()` (режим фасетной сетки `12`, рисовавший треугольники на гранях) на нативный `IModelView.DisplayMode = 7` (`swSHADED_EDGES`) — чистые B-Rep кромки без артефактов сетки.
- **Фикс автосброса `Section View` в `screenshot`:** `svd.GraphicsOnlySection = false` гарантирует, что `RemoveSectionView()` в `finally` полностью выключает разрез после снимка и модель не остаётся разрезанной во вьюпорте.
- **`replace_sketch_geometry(preserve_centerlines=True)`:** позволяет править контур эскизов под `Revolve` / `RevCut` на месте без удаления вспомогательных осевых линий и без потери ссылки на ось вращения.
- **IR-компилятор (`pycompiler` & `feature-graph.schema.json`):** добавлены 3 новых типа узлов — `boundary`, `surface_edit`, `direct_edit_face` (**29 типов узлов**).

### Верификация
- Офлайн-контракты: `test_schema_contract.py` (**69/69 tools**), `test_ir_schema_contract.py` (**24 sets / 131 tokens**), `test_execution_client_http.py`, `test_compiler.py` (**59/59 passed**).
- Живые тесты в **SolidWorks 2025 (33.5.0 RU)**: все 5 сквозных наборов прошли на 100% (`inspect_dimensions_summary` 10/10 проверок на `Sculptural_Impeller_14B.SLDPRT` с `Δ=0,000 мм`, `measure_geometry` entities + wall_thickness `9,000 мм`, `capture_orthographic_sheet`, `replace_sketch_geometry(preserve_centerlines=True)`, `manage_equations`, `manage_configurations`, `boundary_feature`, `direct_edit_face(offset + delete_patch)`, `surface_edit(offset + fill + knit 2→1)`, `check_interference` `32000,0 мм³` и `0`).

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
