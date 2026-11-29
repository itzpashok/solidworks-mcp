using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Xml;
using Newtonsoft.Json.Linq;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SolidworksExecution.Infrastructure;
using SolidworksExecution.Models;

namespace SolidworksExecution.Services
{
    // SolidWorksService partial: viewport screenshot capture (SaveBMP -> PNG), material search, and GOST/EN/RU material alias resolution.
    public partial class SolidWorksService
    {
        // Built-in GOST & EN/RU material alias map -> prioritized candidate names in SolidWorks Materials database.
        private static readonly Dictionary<string, string[]> MaterialAliases =
            new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
            {
                ["Д16"]       = new[] { "2024-T3", "2024 Сплав", "2024 Alloy", "2024-T4" },
                ["Д16Т"]      = new[] { "2024-T3", "2024-T4", "2024 Сплав", "2024 Alloy" },
                ["Д16 Т"]     = new[] { "2024-T3", "2024-T4", "2024 Сплав", "2024 Alloy" },
                ["D16"]       = new[] { "2024-T3", "2024 Сплав", "2024 Alloy" },
                ["D16T"]      = new[] { "2024-T3", "2024-T4", "2024 Сплав", "2024 Alloy" },
                ["АМг6"]      = new[] { "5052-H32", "5052-O", "5083", "5086" },
                ["АМг5"]      = new[] { "5083", "5052-H32", "5052-O" },
                ["АМг3"]      = new[] { "5052-H32", "5052-O" },
                ["АМц"]       = new[] { "3003 Сплав", "3003 Alloy", "3003-H14" },
                ["АД31"]      = new[] { "6063-T5", "6063-T6", "6061 Сплав", "6061 Alloy" },
                ["АД33"]      = new[] { "6061-T6 (SS)", "6061 Сплав", "6061 Alloy" },
                ["В95"]       = new[] { "7075-T6 (SN)", "7075 Сплав", "7075 Alloy" },
                ["Сталь 45"]  = new[] { "AISI 1045 Сталь, холоднотянутая", "AISI 1045 Steel, cold drawn", "1045" },
                ["Ст45"]      = new[] { "AISI 1045 Сталь, холоднотянутая", "AISI 1045 Steel, cold drawn" },
                ["Сталь 20"]  = new[] { "AISI 1020", "AISI 1020 Сталь, холоднокатаная", "AISI 1020 Cold Rolled Steel" },
                ["Ст20"]      = new[] { "AISI 1020", "AISI 1020 Сталь, холоднокатаная" },
                ["Сталь 3"]   = new[] { "Простая углеродистая сталь", "Plain Carbon Steel", "ASTM A36 Сталь", "ASTM A36 Steel" },
                ["Ст3"]       = new[] { "Простая углеродистая сталь", "Plain Carbon Steel", "ASTM A36 Сталь", "ASTM A36 Steel" },
                ["12Х18Н10Т"] = new[] { "AISI 321 Отожженная нержавеющая сталь (SS)", "AISI 321 Annealed Stainless Steel (SS)", "AISI 304" },
                ["08Х18Н10"]  = new[] { "AISI 304", "AISI 316 Нержавеющая листовая сталь (SS)" },
                ["30ХГСА"]    = new[] { "AISI 4130 Сталь, нормализованная при 870C", "AISI 4130 Steel, normalized at 870C", "AISI 4130" },
                ["40Х"]       = new[] { "AISI 5140", "AISI 4140" },
                ["ВТ6"]       = new[] { "Ti-6Al-4V (SS)", "Ti-6Al-4V, Отожженный (SS)", "Ti-6Al-4V, Annealed (SS)" },
                ["Л63"]       = new[] { "Латунь", "Brass" },
                ["БрАЖ9-4"]   = new[] { "Алюминиевая бронза", "Aluminum Bronze" },
                ["Полиацеталь"] = new[] { "Ацетальный сополимер", "Acetal Copolymer", "POM" },
                ["Капролон"]  = new[] { "Нейлон 6/10", "Nylon 6/10", "Nylon 101" },
            };

        private static List<string> BuildMaterialCandidates(string materialName)
        {
            var cands = new List<string>();
            if (string.IsNullOrWhiteSpace(materialName)) return cands;
            string trimmed = materialName.Trim();
            cands.Add(trimmed);

            string[] mapped;
            if (MaterialAliases.TryGetValue(trimmed, out mapped))
                cands.AddRange(mapped);

            // Automatic EN <-> RU suffix swaps ("Alloy" <-> "Сплав", "Steel" <-> "Сталь")
            if (trimmed.IndexOf("Alloy", StringComparison.OrdinalIgnoreCase) >= 0)
                cands.Add(trimmed.Replace("Alloy", "Сплав").Replace("alloy", "Сплав"));
            if (trimmed.IndexOf("Сплав", StringComparison.OrdinalIgnoreCase) >= 0)
                cands.Add(trimmed.Replace("Сплав", "Alloy").Replace("сплав", "Alloy"));
            if (trimmed.IndexOf("Steel", StringComparison.OrdinalIgnoreCase) >= 0)
                cands.Add(trimmed.Replace("Steel", "Сталь").Replace("steel", "Сталь"));
            if (trimmed.IndexOf("Сталь", StringComparison.OrdinalIgnoreCase) >= 0)
                cands.Add(trimmed.Replace("Сталь", "Steel").Replace("сталь", "Steel"));

            return cands.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static List<Dictionary<string, object>> ScanInstalledMaterials(string query, int limit)
        {
            var results = new List<Dictionary<string, object>>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // Expand GOST alias tokens so searching "Д16" also surfaces "2024-T3" / "2024 Сплав"
            var searchTerms = new List<string>();
            if (!string.IsNullOrWhiteSpace(query))
            {
                string q = query.Trim();
                searchTerms.Add(q);
                string[] aliasHits;
                if (MaterialAliases.TryGetValue(q, out aliasHits))
                    searchTerms.AddRange(aliasHits);
            }

            string swLangRoot = @"C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS\lang";
            if (!Directory.Exists(swLangRoot)) return results;

            // Prefer Russian first if installed, then English (matches active SW UI locale best)
            var langDirs = new[] { "russian", "english" }
                .Select(l => Path.Combine(swLangRoot, l, "sldmaterials"))
                .Where(Directory.Exists)
                .ToList();

            foreach (var dir in langDirs)
            {
                foreach (var file in Directory.GetFiles(dir, "*.sldmat"))
                {
                    string libName = Path.GetFileNameWithoutExtension(file);
                    if (libName.Equals("solidworks materials", StringComparison.OrdinalIgnoreCase))
                        libName = "SolidWorks Materials";

                    try
                    {
                        var doc = new XmlDocument();
                        doc.Load(file);
                        var nodes = doc.SelectNodes("//material");
                        if (nodes == null) continue;
                        foreach (XmlNode m in nodes)
                        {
                            string name = m.Attributes?["name"]?.Value;
                            if (string.IsNullOrEmpty(name)) continue;

                            bool matches = searchTerms.Count == 0 ||
                                searchTerms.Any(t => name.IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0);
                            if (!matches) continue;

                            string key = libName + "|" + name;
                            if (!seen.Add(key)) continue;

                            double density = 0.0;
                            var dNode = m.SelectSingleNode("physicalproperties/DENS");
                            if (dNode?.Attributes?["value"]?.Value != null)
                            {
                                double.TryParse(dNode.Attributes["value"].Value,
                                    NumberStyles.Float, CultureInfo.InvariantCulture, out density);
                            }

                            results.Add(new Dictionary<string, object>
                            {
                                ["name"] = name,
                                ["library"] = libName,
                                ["density_kg_m3"] = Math.Round(density, 2)
                            });

                            if (results.Count >= limit) return results;
                        }
                    }
                    catch { /* skip unreadable XML */ }
                }
            }
            return results;
        }

        // =========================================================================
        // Tool: search_materials
        // =========================================================================
        public ExecutionResponse SearchMaterials(ToolRequest request)
        {
            if (_guard.IsDuplicate(request.OperationId))
                return _guard.GetDuplicate(request.OperationId);

            if (!_guard.IsStateVersionValid(request.StateVersion))
                return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                    "INVALID_STATE_VERSION", "Incoming state_version does not match current state.");

            try
            {
                var p = request.Params as JObject;
                string query = p?.Value<string>("query") ?? "";
                int limit = p?.Value<int?>("limit") ?? 25;
                if (limit <= 0) limit = 25;
                if (limit > 100) limit = 100;

                var matches = ScanInstalledMaterials(query, limit);
                var payload = new JObject
                {
                    ["query"] = query,
                    ["count"] = matches.Count,
                    ["materials"] = JArray.FromObject(matches)
                };

                // Read-only — does NOT bump state_version
                return new ExecutionResponse
                {
                    OperationId = request.OperationId,
                    Status = "COMPLETED",
                    Verified = true,
                    StateVersion = _guard.GetCurrentStateVersion(),
                    CadState = new CadState
                    {
                        StateVersion = _guard.GetCurrentStateVersion(),
                        ActiveDocument = "",
                        DocumentType = "PART",
                        ActiveSketch = null,
                        Features = new List<string> { payload.ToString(Newtonsoft.Json.Formatting.None) },
                        Dimensions = new List<string>()
                    },
                    ResultGeometry = new Dictionary<string, object>
                    {
                        ["query"] = query,
                        ["count"] = matches.Count,
                        ["materials"] = matches
                    },
                    Error = null
                };
            }
            catch (Exception ex)
            {
                return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                    "MATERIAL_SEARCH_ERROR", ex.Message);
            }
        }

        private static IFeature FindPlaneFeature(IModelDoc2 modelDoc, string planeName)
        {
            if (string.IsNullOrWhiteSpace(planeName)) return null;
            string n = planeName.Trim().ToLowerInvariant();
            int ordinal = -1;
            if (n == "front" || n == "front plane" || n == "спереди") ordinal = 0;
            else if (n == "top" || n == "top plane" || n == "сверху") ordinal = 1;
            else if (n == "right" || n == "right plane" || n == "справа") ordinal = 2;

            var features = modelDoc.FeatureManager.GetFeatures(true) as object[];
            if (features == null) return null;

            int seen = 0;
            IFeature byName = null;
            foreach (var obj in features)
            {
                var feat = obj as IFeature;
                if (feat == null) continue;
                if (feat.GetTypeName2() == "RefPlane")
                {
                    if (ordinal >= 0 && seen == ordinal) return feat;
                    if (string.Equals(feat.Name, planeName.Trim(), StringComparison.OrdinalIgnoreCase))
                        byName = feat;
                    seen++;
                }
            }
            return byName;
        }

        // =========================================================================
        // Tool: screenshot (with optional Section View, custom rotation, clean UI)
        // =========================================================================
        public ExecutionResponse TakeScreenshot(ToolRequest request)
        {
            if (_guard.IsDuplicate(request.OperationId))
                return _guard.GetDuplicate(request.OperationId);

            if (!_guard.IsStateVersionValid(request.StateVersion))
                return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                    "INVALID_STATE_VERSION", "Incoming state_version does not match current state.");

            if (!EnsureConnected())
                return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                    "COM_ATTACH_FAILED", "SolidWorks process not found or COM not registered.");

            try
            {
                var p = request.Params as JObject;
                string view = (p?.Value<string>("view") ?? "isometric").ToLowerInvariant();
                string displayMode = (p?.Value<string>("display_mode") ?? "keep").ToLowerInvariant();
                string filePath = p?.Value<string>("file_path") ?? "";
                if (string.IsNullOrWhiteSpace(filePath))
                    filePath = p?.Value<string>("output_path") ?? "";
                int width = p?.Value<int?>("width") ?? 1280;
                int height = p?.Value<int?>("height") ?? 900;
                bool zoomFit = p?.Value<bool?>("zoom_fit") ?? true;
                string sectionPlane = p?.Value<string>("section_plane") ?? "";
                double sectionOffset = p?.Value<double?>("section_offset") ?? 0.0;
                bool sectionFlip = p?.Value<bool?>("section_flip") ?? false;
                bool hideOrigins = p?.Value<bool?>("hide_origins") ?? true;
                double yawDeg = p?.Value<double?>("yaw_deg") ?? 0.0;
                double pitchDeg = p?.Value<double?>("pitch_deg") ?? 0.0;

                if (width < 100) width = 100;
                if (height < 100) height = 100;

                var modelDoc = _solidWorks.IActiveDoc2 as IModelDoc2;
                if (modelDoc == null)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "NO_ACTIVE_DOCUMENT", "No active document found in SolidWorks.");

                // Switch view orientation (swStandardViews_e inlined ints: 1=Front..9=Dimetric)
                int viewId = -1;
                switch (view)
                {
                    case "front":     viewId = 1; break;
                    case "back":      viewId = 2; break;
                    case "left":      viewId = 3; break;
                    case "right":     viewId = 4; break;
                    case "top":       viewId = 5; break;
                    case "bottom":    viewId = 6; break;
                    case "isometric": viewId = 7; break;
                    case "trimetric": viewId = 8; break;
                    case "dimetric":  viewId = 9; break;
                    case "current":   viewId = -1; break;
                    default:
                        return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                            "INVALID_PARAMETER", $"Unsupported view '{view}'. Supported: isometric, front, back, top, bottom, left, right, trimetric, dimetric, current.");
                }

                // Temporarily hide origins / planes / axes / sketches for clean render
                bool prevOrigins = false, prevPlanes = false, prevAxes = false, prevSketches = false;
                bool toggledDisplay = false;
                bool sectionApplied = false;
                var mvm = modelDoc.ModelViewManager;

                try
                {
                    if (hideOrigins)
                    {
                        try
                        {
                            prevOrigins  = modelDoc.GetUserPreferenceToggle(6);   // swDisplayOrigins
                            prevPlanes   = modelDoc.GetUserPreferenceToggle(5);   // swDisplayPlanes
                            prevAxes     = modelDoc.GetUserPreferenceToggle(4);   // swDisplayAxes
                            prevSketches = modelDoc.GetUserPreferenceToggle(196); // swDisplaySketches
                            modelDoc.SetUserPreferenceToggle(6, false);
                            modelDoc.SetUserPreferenceToggle(5, false);
                            modelDoc.SetUserPreferenceToggle(4, false);
                            modelDoc.SetUserPreferenceToggle(196, false);
                            toggledDisplay = true;
                        }
                        catch { }
                    }

                    // Optional live Section View (e.g. compare Section A-A directly with drawing!)
                    if (!string.IsNullOrWhiteSpace(sectionPlane))
                    {
                        var planeFeat = FindPlaneFeature(modelDoc, sectionPlane);
                        if (planeFeat == null)
                            return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                                "PLANE_NOT_FOUND", $"section_plane '{sectionPlane}' not found. Use 'front', 'top', 'right', or a RefPlane name.");

                        var svd = mvm.CreateSectionViewData() as ISectionViewData;
                        if (svd != null)
                        {
                            svd.FirstPlane = planeFeat;
                            svd.FirstOffset = sectionOffset;
                            svd.FirstReverseDirection = sectionFlip;
                            svd.ShowSectionCap = true;
                            svd.GraphicsOnlySection = true;
                            svd.Redraw = true;
                            sectionApplied = mvm.CreateSectionView(svd as SectionViewData);
                        }
                    }

                    if (viewId > 0)
                        modelDoc.ShowNamedView2("", viewId);

                    if (Math.Abs(yawDeg) > 1e-6 || Math.Abs(pitchDeg) > 1e-6)
                    {
                        var mv = modelDoc.ActiveView as IModelView;
                        if (mv != null)
                            mv.RotateAboutCenter(pitchDeg * Math.PI / 180.0, yawDeg * Math.PI / 180.0);
                    }

                    // Optional display mode switch
                    switch (displayMode)
                    {
                        case "keep":         break;
                        case "shaded_edges": modelDoc.ViewDisplayFaceted(); break;
                        case "shaded":       modelDoc.ViewDisplayShaded(); break;
                        case "hlr":          modelDoc.ViewDisplayHiddenremoved(); break;
                        case "hlv":          modelDoc.ViewDisplayHiddengreyed(); break;
                        case "wireframe":    modelDoc.ViewDisplayWireframe(); break;
                        default:
                            return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                                "INVALID_PARAMETER", $"Unsupported display_mode '{displayMode}'. Supported: keep, shaded_edges, shaded, hlr, hlv, wireframe.");
                    }

                    if (zoomFit)
                        modelDoc.ViewZoomtofit2();

                    modelDoc.ClearSelection2(true);
                    modelDoc.GraphicsRedraw2();

                    if (string.IsNullOrWhiteSpace(filePath))
                    {
                        string dir = Path.Combine(Path.GetTempPath(), "solidpilot_screenshots");
                        Directory.CreateDirectory(dir);
                        string tag = string.IsNullOrWhiteSpace(sectionPlane) ? view : $"{view}_sec_{sectionPlane}";
                        filePath = Path.Combine(dir, $"sw_{tag}_{DateTime.Now:yyyyMMdd_HHmmss_fff}.png");
                    }
                    else
                    {
                        string parent = Path.GetDirectoryName(filePath);
                        if (!string.IsNullOrEmpty(parent))
                            Directory.CreateDirectory(parent);
                    }

                    bool wantPng = filePath.EndsWith(".png", StringComparison.OrdinalIgnoreCase);
                    string bmpPath = wantPng
                        ? Path.Combine(Path.GetTempPath(), $"sw_tmp_{Guid.NewGuid():N}.bmp")
                        : filePath;

                    bool saved = modelDoc.SaveBMP(bmpPath, width, height);
                    if (!saved || !File.Exists(bmpPath))
                        return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                            "SCREENSHOT_FAILED", $"SaveBMP failed for '{bmpPath}'. Ensure the SolidWorks window is visible and not minimized.");

                    if (wantPng)
                    {
                        try
                        {
                            using (var bmp = new Bitmap(bmpPath))
                            {
                                bmp.Save(filePath, ImageFormat.Png);
                            }
                        }
                        finally
                        {
                            try { File.Delete(bmpPath); } catch { }
                        }
                    }
                }
                finally
                {
                    if (sectionApplied)
                    {
                        try { mvm.RemoveSectionView(); } catch { }
                    }
                    if (toggledDisplay)
                    {
                        try
                        {
                            modelDoc.SetUserPreferenceToggle(6, prevOrigins);
                            modelDoc.SetUserPreferenceToggle(5, prevPlanes);
                            modelDoc.SetUserPreferenceToggle(4, prevAxes);
                            modelDoc.SetUserPreferenceToggle(196, prevSketches);
                        }
                        catch { }
                    }
                    try { modelDoc.GraphicsRedraw2(); } catch { }
                }

                var fi = new FileInfo(filePath);

                // Read-only — does NOT bump state_version
                return new ExecutionResponse
                {
                    OperationId = request.OperationId,
                    Status = "COMPLETED",
                    Verified = true,
                    StateVersion = _guard.GetCurrentStateVersion(),
                    CadState = new CadState
                    {
                        StateVersion = _guard.GetCurrentStateVersion(),
                        ActiveDocument = modelDoc.GetTitle(),
                        DocumentType = "PART",
                        ActiveSketch = (modelDoc.SketchManager.ActiveSketch as IFeature)?.Name,
                        Features = new List<string> { filePath, $"view={view}", $"section={(sectionApplied ? sectionPlane : "none")}", $"size={width}x{height}", $"bytes={fi.Length}" },
                        Dimensions = new List<string>()
                    },
                    ResultGeometry = new Dictionary<string, object>
                    {
                        ["file_path"] = filePath,
                        ["view"] = view,
                        ["display_mode"] = displayMode,
                        ["section_plane"] = sectionApplied ? sectionPlane : "",
                        ["width"] = width,
                        ["height"] = height,
                        ["bytes"] = fi.Length
                    },
                    Error = null
                };
            }
            catch (COMException ex)
            {
                return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                    "COM_ERROR", $"COM error during screenshot: {ex.Message}");
            }
            catch (Exception ex)
            {
                return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                    "SCREENSHOT_ERROR", $"Error during screenshot: {ex.Message}");
            }
        }

        // =========================================================================
        // Tool: check_model_health (feature tree errors/warnings + IBody2.Check3)
        // =========================================================================
        private JObject ComputeModelHealth(IModelDoc2 modelDoc)
        {
            var errors = new JArray();
            var warnings = new JArray();
            var bodyFaults = new JArray();
            int solidCount = 0;
            int surfaceCount = 0;

            var features = modelDoc.FeatureManager.GetFeatures(false) as object[];
            if (features != null)
            {
                foreach (var obj in features)
                {
                    var feat = obj as IFeature;
                    if (feat == null) continue;
                    try
                    {
                        bool isWarn = false;
                        int errCode = feat.GetErrorCode2(out isWarn);
                        if (errCode != 0)
                        {
                            var item = new JObject
                            {
                                ["feature"] = feat.Name,
                                ["type"] = feat.GetTypeName2(),
                                ["code"] = errCode,
                                ["warning"] = isWarn
                            };
                            if (isWarn) warnings.Add(item);
                            else errors.Add(item);
                        }
                    }
                    catch { }
                }
            }

            if (modelDoc is IPartDoc partDoc)
            {
                var solids = partDoc.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[];
                if (solids != null)
                {
                    solidCount = solids.Length;
                    for (int i = 0; i < solids.Length; i++)
                    {
                        var body = solids[i] as IBody2;
                        if (body == null) continue;
                        try
                        {
                            var fault = body.Check3 as IFaultEntity;
                            int fc = fault != null ? fault.Count : 0;
                            if (fc > 0)
                            {
                                var codes = new JArray();
                                for (int j = 0; j < Math.Min(fc, 10); j++)
                                    codes.Add(fault.ErrorCode[j]);
                                bodyFaults.Add(new JObject
                                {
                                    ["body_index"] = i,
                                    ["body_name"] = body.Name ?? "",
                                    ["body_type"] = "solid",
                                    ["fault_count"] = fc,
                                    ["codes"] = codes
                                });
                            }
                        }
                        catch { }
                    }
                }
                var surfs = partDoc.GetBodies2((int)swBodyType_e.swSheetBody, true) as object[];
                if (surfs != null) surfaceCount = surfs.Length;
            }

            bool healthy = errors.Count == 0 && bodyFaults.Count == 0;
            return new JObject
            {
                ["healthy"] = healthy,
                ["solid_bodies"] = solidCount,
                ["surface_bodies"] = surfaceCount,
                ["error_count"] = errors.Count,
                ["warning_count"] = warnings.Count,
                ["body_fault_count"] = bodyFaults.Count,
                ["errors"] = errors,
                ["warnings"] = warnings,
                ["body_faults"] = bodyFaults
            };
        }

        public ExecutionResponse CheckModelHealth(ToolRequest request)
        {
            if (_guard.IsDuplicate(request.OperationId))
                return _guard.GetDuplicate(request.OperationId);

            if (!_guard.IsStateVersionValid(request.StateVersion))
                return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                    "INVALID_STATE_VERSION", "Incoming state_version does not match current state.");

            if (!EnsureConnected())
                return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                    "COM_ATTACH_FAILED", "SolidWorks process not found or COM not registered.");

            try
            {
                var modelDoc = _solidWorks.IActiveDoc2 as IModelDoc2;
                if (modelDoc == null)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "NO_ACTIVE_DOCUMENT", "No active document found in SolidWorks.");

                var health = ComputeModelHealth(modelDoc);

                return new ExecutionResponse
                {
                    OperationId = request.OperationId,
                    Status = "COMPLETED",
                    Verified = true,
                    StateVersion = _guard.GetCurrentStateVersion(),
                    CadState = new CadState
                    {
                        StateVersion = _guard.GetCurrentStateVersion(),
                        ActiveDocument = modelDoc.GetTitle(),
                        DocumentType = "PART",
                        ActiveSketch = (modelDoc.SketchManager.ActiveSketch as IFeature)?.Name,
                        Features = new List<string> { health.ToString(Newtonsoft.Json.Formatting.None) },
                        Dimensions = new List<string>()
                    },
                    ResultGeometry = health.ToObject<Dictionary<string, object>>(),
                    Error = null
                };
            }
            catch (COMException ex)
            {
                return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(), "COM_ERROR", ex.Message);
            }
            catch (Exception ex)
            {
                return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(), "HEALTH_CHECK_ERROR", ex.Message);
            }
        }
    }
}
