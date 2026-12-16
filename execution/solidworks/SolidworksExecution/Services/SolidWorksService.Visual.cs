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

        private void ApplyTurntableOrientation(IModelDoc2 modelDoc, string view, double yawDeg, double pitchDeg)
        {
            var mv = modelDoc.ActiveView as IModelView;
            var mathUtil = _solidWorks.IGetMathUtility() as IMathUtility;
            if (mv == null || mathUtil == null) return;

            double baseAz = 45.0, baseEl = 35.26438968;
            switch (view)
            {
                case "front":      baseAz = 0.0;    baseEl = 0.0; break;
                case "back":       baseAz = 180.0;  baseEl = 0.0; break;
                case "right":      baseAz = 90.0;   baseEl = 0.0; break;
                case "left":       baseAz = -90.0;  baseEl = 0.0; break;
                case "top":        baseAz = 0.0;    baseEl = 89.99; break;
                case "bottom":     baseAz = 0.0;    baseEl = -89.99; break;
                case "isometric":  baseAz = 45.0;   baseEl = 35.26438968; break;
                case "iso_left":   baseAz = -45.0;  baseEl = 35.26438968; break;
                case "iso_back":   baseAz = 225.0;  baseEl = 35.26438968; break;
                case "bottom_iso": baseAz = 45.0;   baseEl = -35.26438968; break;
                case "trimetric":  baseAz = 35.0;   baseEl = 25.0; break;
                case "dimetric":   baseAz = 45.0;   baseEl = 20.0; break;
                default:
                    mv.RotateAboutCenter(pitchDeg * Math.PI / 180.0, yawDeg * Math.PI / 180.0);
                    return;
            }

            double az = (baseAz + yawDeg) * Math.PI / 180.0;
            double el = Math.Max(-89.99, Math.Min(89.99, baseEl + pitchDeg)) * Math.PI / 180.0;

            double cEl = Math.Cos(el), sEl = Math.Sin(el);
            double cAz = Math.Cos(az), sAz = Math.Sin(az);

            // World-Y-up right-handed camera basis:
            // camDir points from origin toward viewer (+Z_screen)
            double cx = cEl * sAz, cy = sEl, cz = cEl * cAz;
            // right = normalize(cross(worldUp=(0,1,0), camDir)) = (cos(az), 0, -sin(az))
            double rx = cAz, ry = 0.0, rz = -sAz;
            // up = cross(camDir, right)
            double ux = cy * rz - cz * ry;
            double uy = cz * rx - cx * rz;
            double uz = cx * ry - cy * rx;

            // SolidWorks IMathTransform row-vector layout: columns are screen axes (right, up, camDir)
            double[] arr = new double[]
            {
                rx, ux, cx,
                ry, uy, cy,
                rz, uz, cz,
                0.0, 0.0, 0.0,
                1.0,
                0.0, 0.0, 0.0
            };
            var xform = mathUtil.CreateTransform(arr) as MathTransform;
            if (xform != null)
                mv.Orientation3 = xform;
        }

        // =========================================================================
        // Tool: screenshot (with optional Section View, turntable orbit, clean UI)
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
                double zoomPadding = p?.Value<double?>("zoom_padding") ?? 0.86;
                string sectionPlane = p?.Value<string>("section_plane") ?? "";
                double sectionOffset = p?.Value<double?>("section_offset") ?? 0.0;
                bool sectionFlip = p?.Value<bool?>("section_flip") ?? false;
                bool hideOrigins = p?.Value<bool?>("hide_origins") ?? true;
                double yawDeg = p?.Value<double?>("yaw_deg") ?? 0.0;
                double pitchDeg = p?.Value<double?>("pitch_deg") ?? 0.0;

                if (width < 100) width = 100;
                if (height < 100) height = 100;
                if (zoomPadding < 0.2 || zoomPadding > 1.5) zoomPadding = 0.86;

                var modelDoc = _solidWorks.IActiveDoc2 as IModelDoc2;
                if (modelDoc == null)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "NO_ACTIVE_DOCUMENT", "No active document found in SolidWorks.");
                EnsureInteractiveUi(modelDoc);

                // Switch view orientation (swStandardViews_e inlined ints: 1=Front..9=Dimetric; -2=turntable preset)
                int viewId = -1;
                switch (view)
                {
                    case "front":      viewId = 1; break;
                    case "back":       viewId = 2; break;
                    case "left":       viewId = 3; break;
                    case "right":      viewId = 4; break;
                    case "top":        viewId = 5; break;
                    case "bottom":     viewId = 6; break;
                    case "isometric":  viewId = 7; break;
                    case "trimetric":  viewId = 8; break;
                    case "dimetric":   viewId = 9; break;
                    case "iso_left":
                    case "iso_back":
                    case "bottom_iso": viewId = -2; break;
                    case "current":    viewId = -1; break;
                    default:
                        return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                            "INVALID_PARAMETER", $"Unsupported view '{view}'. Supported: isometric, iso_left, iso_back, bottom_iso, front, back, top, bottom, left, right, trimetric, dimetric, current.");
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
                            svd.GraphicsOnlySection = false; // allows RemoveSectionView() to reliably deactivate in SW 2025
                            svd.Redraw = true;
                            sectionApplied = mvm.CreateSectionView(svd as SectionViewData);
                        }
                    }

                    if (viewId == -2 || Math.Abs(yawDeg) > 1e-6 || Math.Abs(pitchDeg) > 1e-6)
                    {
                        if (viewId > 0) modelDoc.ShowNamedView2("", viewId);
                        ApplyTurntableOrientation(modelDoc, view, yawDeg, pitchDeg);
                    }
                    else if (viewId > 0)
                    {
                        modelDoc.ShowNamedView2("", viewId);
                    }

                    // Optional display mode switch (empirically verified on SW 2025: 1=Wireframe, 2=HLR, 3=HLV, 4=Shaded, 7=ShadedWithEdges)
                    var activeMv = modelDoc.ActiveView as IModelView;
                    switch (displayMode)
                    {
                        case "keep":         break;
                        case "shaded_edges":
                            modelDoc.ViewDisplayShaded();
                            if (activeMv != null) activeMv.DisplayMode = 7; // Crisp B-Rep Shaded With Edges (no triangles)
                            break;
                        case "shaded":       modelDoc.ViewDisplayShaded(); break;
                        case "hlr":          modelDoc.ViewDisplayHiddenremoved(); break;
                        case "hlv":          modelDoc.ViewDisplayHiddengreyed(); break;
                        case "wireframe":    modelDoc.ViewDisplayWireframe(); break;
                        default:
                            return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                                "INVALID_PARAMETER", $"Unsupported display_mode '{displayMode}'. Supported: keep, shaded_edges, shaded, hlr, hlv, wireframe.");
                    }

                    if (zoomFit)
                    {
                        bool zoomedSheet = false;
                        var drwForZoom = modelDoc as IDrawingDoc;
                        if (drwForZoom != null)
                        {
                            try
                            {
                                var shZoom = drwForZoom.GetCurrentSheet() as ISheet;
                                var shProps = shZoom?.GetProperties2() as double[];
                                if (shProps != null && shProps.Length >= 7 && shProps[5] > 0.05 && shProps[6] > 0.05)
                                {
                                    double sw = shProps[5], sh = shProps[6];
                                    double margin = Math.Max(0.004, (1.0 - Math.Min(zoomPadding, 0.99)) * 0.04);
                                    modelDoc.ViewZoomTo2(-margin, -margin, 0.0, sw + margin, sh + margin, 0.0);
                                    zoomedSheet = true;
                                }
                            }
                            catch { }
                        }
                        if (!zoomedSheet)
                        {
                            modelDoc.ViewZoomtofit2();
                            if (activeMv != null && Math.Abs(zoomPadding - 1.0) > 1e-4)
                                activeMv.ZoomByFactor(zoomPadding);
                        }
                    }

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
                    bool saved = false;
                    // For drawings, SaveAs3(".png") exports the full centered sheet without SaveBMP's aspect-ratio right-clipping!
                    if (wantPng && (modelDoc is IDrawingDoc))
                    {
                        try
                        {
                            int saErr = 0, saWarn = 0;
                            saved = modelDoc.Extension.SaveAs3(filePath, 0,
                                (int)swSaveAsOptions_e.swSaveAsOptions_Silent, null, null, ref saErr, ref saWarn)
                                && File.Exists(filePath);
                        }
                        catch { saved = false; }
                    }
                    if (!saved)
                    {
                        string bmpPath = wantPng
                            ? Path.Combine(Path.GetTempPath(), $"sw_tmp_{Guid.NewGuid():N}.bmp")
                            : filePath;

                        saved = modelDoc.SaveBMP(bmpPath, width, height);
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

                var resultGeo = new Dictionary<string, object>
                {
                    ["file_path"] = filePath,
                    ["view"] = view,
                    ["display_mode"] = displayMode,
                    ["section_plane"] = sectionApplied ? sectionPlane : "",
                    ["width"] = width,
                    ["height"] = height,
                    ["bytes"] = fi.Length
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
                        ActiveDocument = modelDoc.GetTitle(),
                        DocumentType = "PART",
                        ActiveSketch = (modelDoc.SketchManager.ActiveSketch as IFeature)?.Name,
                        Features = new List<string> { filePath, $"view={view}", $"section={(sectionApplied ? sectionPlane : "none")}", $"size={width}x{height}", $"bytes={fi.Length}" },
                        Dimensions = new List<string>()
                    },
                    ResultGeometry = resultGeo,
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
        // Tool: capture_orthographic_sheet (2x2 Front + Top + Section + Iso PNG)
        // =========================================================================
        public ExecutionResponse CaptureOrthographicSheet(ToolRequest request)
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
                string filePath = p?.Value<string>("output_path") ?? "";
                if (string.IsNullOrWhiteSpace(filePath))
                    filePath = p?.Value<string>("file_path") ?? "";
                string sectionPlane = p?.Value<string>("section_plane") ?? "right";
                double sectionOffset = p?.Value<double?>("section_offset") ?? 0.0;
                bool sectionFlip = p?.Value<bool?>("section_flip") ?? false;
                string orthoMode = (p?.Value<string>("ortho_display_mode") ?? "hlv").Trim().ToLowerInvariant();
                int panelW = p?.Value<int?>("panel_width") ?? 800;
                int panelH = p?.Value<int?>("panel_height") ?? 600;
                if (panelW < 200) panelW = 200;
                if (panelH < 150) panelH = 150;

                var modelDoc = _solidWorks.IActiveDoc2 as IModelDoc2;
                if (modelDoc == null)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "NO_ACTIVE_DOCUMENT", "No active document found in SolidWorks.");
                EnsureInteractiveUi(modelDoc);

                if (string.IsNullOrWhiteSpace(filePath))
                {
                    string dir = Path.Combine(Path.GetTempPath(), "solidpilot_screenshots");
                    Directory.CreateDirectory(dir);
                    filePath = Path.Combine(dir, $"sw_sheet_{DateTime.Now:yyyyMMdd_HHmmss_fff}.png");
                }
                else
                {
                    string parent = Path.GetDirectoryName(filePath);
                    if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                }

                // Determine section camera view matching section plane
                int secViewId = 4; // right
                string secLower = sectionPlane.Trim().ToLowerInvariant();
                if (secLower.StartsWith("front") || secLower == "спереди") secViewId = 1;
                else if (secLower.StartsWith("top") || secLower == "сверху") secViewId = 5;

                var mvm = modelDoc.ModelViewManager;
                var mv = modelDoc.ActiveView as IModelView;
                int prevDisp = mv != null ? mv.DisplayMode : 7;
                bool prevOrigins = false, prevPlanes = false, prevAxes = false, prevSketches = false;
                bool toggledDisplay = false;
                var tmpFiles = new List<string>();

                // Capture helper for one panel
                Func<int, string, bool, string> snapPanel = (viewId, modeStr, doSection) =>
                {
                    bool secOn = false;
                    try
                    {
                        if (doSection && !string.IsNullOrWhiteSpace(sectionPlane))
                        {
                            var pf = FindPlaneFeature(modelDoc, sectionPlane);
                            if (pf != null)
                            {
                                var svd = mvm.CreateSectionViewData() as ISectionViewData;
                                if (svd != null)
                                {
                                    svd.FirstPlane = pf;
                                    svd.FirstOffset = sectionOffset;
                                    svd.FirstReverseDirection = sectionFlip;
                                    svd.ShowSectionCap = true;
                                    svd.GraphicsOnlySection = false;
                                    svd.Redraw = true;
                                    secOn = mvm.CreateSectionView(svd as SectionViewData);
                                }
                            }
                        }
                        modelDoc.ShowNamedView2("", viewId);
                        var curMv = modelDoc.ActiveView as IModelView;
                        if (modeStr == "hlr") modelDoc.ViewDisplayHiddenremoved();
                        else if (modeStr == "hlv") modelDoc.ViewDisplayHiddengreyed();
                        else if (modeStr == "shaded") modelDoc.ViewDisplayShaded();
                        else if (modeStr == "shaded_edges")
                        {
                            modelDoc.ViewDisplayShaded();
                            if (curMv != null) curMv.DisplayMode = 7;
                        }
                        modelDoc.ViewZoomtofit2();
                        if (curMv != null) curMv.ZoomByFactor(0.82);
                        modelDoc.ClearSelection2(true);
                        modelDoc.GraphicsRedraw2();
                        string bmp = Path.Combine(Path.GetTempPath(), $"sw_p_{Guid.NewGuid():N}.bmp");
                        tmpFiles.Add(bmp);
                        modelDoc.SaveBMP(bmp, panelW, panelH);
                        return bmp;
                    }
                    finally
                    {
                        if (secOn)
                        {
                            try { mvm.RemoveSectionView(); } catch { }
                            try { modelDoc.GraphicsRedraw2(); } catch { }
                        }
                    }
                };

                try
                {
                    try
                    {
                        prevOrigins  = modelDoc.GetUserPreferenceToggle(6);
                        prevPlanes   = modelDoc.GetUserPreferenceToggle(5);
                        prevAxes     = modelDoc.GetUserPreferenceToggle(4);
                        prevSketches = modelDoc.GetUserPreferenceToggle(196);
                        modelDoc.SetUserPreferenceToggle(6, false);
                        modelDoc.SetUserPreferenceToggle(5, false);
                        modelDoc.SetUserPreferenceToggle(4, false);
                        modelDoc.SetUserPreferenceToggle(196, false);
                        toggledDisplay = true;
                    }
                    catch { }

                    string bmpFront = snapPanel(1, orthoMode, false);
                    string bmpTop   = snapPanel(5, orthoMode, false);
                    string bmpSec   = snapPanel(secViewId, "shaded_edges", true);
                    string bmpIso   = snapPanel(7, "shaded_edges", false);

                    // Compute BBox text for title footer (works for both Parts and Assemblies)
                    string footer = modelDoc.GetTitle();
                    if (modelDoc is IPartDoc partDoc)
                    {
                        double[] b = ComputeTightSolidBBox(partDoc) ?? (partDoc.GetPartBox(true) as double[]);
                        if (b != null && b.Length >= 6)
                        {
                            footer += string.Format(CultureInfo.InvariantCulture,
                                "  |  BBox: {0:F2} x {1:F2} x {2:F2} mm  |  Section: {3}",
                                (b[3] - b[0]) * 1000.0, (b[4] - b[1]) * 1000.0, (b[5] - b[2]) * 1000.0, sectionPlane);
                        }
                    }
                    else if (modelDoc is IAssemblyDoc asmDoc)
                    {
                        try
                        {
                            double[] b = asmDoc.GetBox(0) as double[];
                            if (b != null && b.Length >= 6)
                            {
                                footer += string.Format(CultureInfo.InvariantCulture,
                                    "  |  Assy BBox: {0:F2} x {1:F2} x {2:F2} mm  |  Section: {3}",
                                    (b[3] - b[0]) * 1000.0, (b[4] - b[1]) * 1000.0, (b[5] - b[2]) * 1000.0, sectionPlane);
                            }
                        }
                        catch { }
                    }

                    int headerH = 28;
                    int footerH = 34;
                    int totalW = panelW * 2;
                    int totalH = (panelH + headerH) * 2 + footerH;

                    using (var canvas = new Bitmap(totalW, totalH))
                    using (var g = Graphics.FromImage(canvas))
                    using (var bgBrush = new SolidBrush(Color.White))
                    using (var hdrBrush = new SolidBrush(Color.FromArgb(240, 243, 248)))
                    using (var txtBrush = new SolidBrush(Color.FromArgb(30, 35, 45)))
                    using (var borderPen = new Pen(Color.FromArgb(180, 190, 205), 1))
                    using (var font = new Font("Segoe UI", 11, FontStyle.Bold))
                    using (var footFont = new Font("Segoe UI", 11, FontStyle.Regular))
                    {
                        g.FillRectangle(bgBrush, 0, 0, totalW, totalH);
                        var panels = new[]
                        {
                            Tuple.Create(bmpFront, $"FRONT ({orthoMode.ToUpperInvariant()})", 0, 0),
                            Tuple.Create(bmpTop,   $"TOP ({orthoMode.ToUpperInvariant()})",   panelW, 0),
                            Tuple.Create(bmpSec,   $"SECTION ({sectionPlane.ToUpperInvariant()})", 0, panelH + headerH),
                            Tuple.Create(bmpIso,   "ISOMETRIC (SHADED)", panelW, panelH + headerH),
                        };

                        foreach (var pnl in panels)
                        {
                            int ox = pnl.Item3, oy = pnl.Item4;
                            g.FillRectangle(hdrBrush, ox, oy, panelW, headerH);
                            g.DrawString(pnl.Item2, font, txtBrush, ox + 10, oy + 5);
                            if (File.Exists(pnl.Item1))
                            {
                                using (var img = new Bitmap(pnl.Item1))
                                    g.DrawImage(img, ox, oy + headerH, panelW, panelH);
                            }
                            g.DrawRectangle(borderPen, ox, oy, panelW - 1, panelH + headerH - 1);
                        }

                        g.FillRectangle(hdrBrush, 0, totalH - footerH, totalW, footerH);
                        g.DrawLine(borderPen, 0, totalH - footerH, totalW, totalH - footerH);
                        g.DrawString(footer, footFont, txtBrush, 12, totalH - footerH + 7);

                        canvas.Save(filePath, ImageFormat.Png);
                    }
                }
                finally
                {
                    if (mv != null) { try { mv.DisplayMode = prevDisp; } catch { } }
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
                    foreach (var f in tmpFiles) { try { if (File.Exists(f)) File.Delete(f); } catch { } }
                    try { modelDoc.GraphicsRedraw2(); } catch { }
                }

                var fi = new FileInfo(filePath);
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
                        ActiveSketch = null,
                        Features = new List<string> { filePath, $"sheet={panelW * 2}x{(panelH + 28) * 2 + 34}", $"section={sectionPlane}", $"bytes={fi.Length}" },
                        Dimensions = new List<string>()
                    },
                    ResultGeometry = new Dictionary<string, object>
                    {
                        ["file_path"] = filePath,
                        ["section_plane"] = sectionPlane,
                        ["ortho_display_mode"] = orthoMode,
                        ["width"] = panelW * 2,
                        ["height"] = (panelH + 28) * 2 + 34,
                        ["bytes"] = fi.Length
                    },
                    Error = null
                };
            }
            catch (COMException ex)
            {
                return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(), "COM_ERROR", ex.Message);
            }
            catch (Exception ex)
            {
                return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(), "ORTHO_SHEET_ERROR", ex.Message);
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

            // Assembly health diagnostics: component constrained status + mate errors!
            JObject asmHealth = null;
            if (modelDoc is IAssemblyDoc asmDoc)
            {
                var fixedList = new JArray();
                var fullyList = new JArray();
                var underList = new JArray();
                var overList = new JArray();
                var mateErrors = new JArray();
                int totalMates = 0;

                try
                {
                    object[] comps = asmDoc.GetComponents(true) as object[];
                    if (comps != null)
                    {
                        foreach (var c in comps)
                        {
                            var comp = c as IComponent2;
                            if (comp == null || comp.IsSuppressed()) continue;
                            if (comp.IsFixed())
                            {
                                fixedList.Add(comp.Name2);
                                continue;
                            }
                            int cst = comp.GetConstrainedStatus();
                            // swConstrainedStatus_e (verified from SolidWorks.Interop.swconst.dll):
                            // 1=Unknown, 2=UnderConstrained, 3=FullyConstrained, 4=OverConstrained, 5=NoSolution, 6=InvalidSolution, 7=AutosolveOff
                            if (cst == (int)swConstrainedStatus_e.swFullyConstrained)
                                fullyList.Add(comp.Name2);
                            else if (cst == (int)swConstrainedStatus_e.swOverConstrained
                                  || cst == (int)swConstrainedStatus_e.swNoSolution
                                  || cst == (int)swConstrainedStatus_e.swInvalidSolution)
                                overList.Add(comp.Name2);
                            else
                                underList.Add(comp.Name2);
                        }
                    }

                    var feat = modelDoc.FirstFeature() as IFeature;
                    int guard = 0;
                    while (feat != null && guard++ < 5000)
                    {
                        if ((feat.GetTypeName2() ?? "") == "MateGroup")
                        {
                            var sub = feat.GetFirstSubFeature() as IFeature;
                            int sg = 0;
                            while (sub != null && sg++ < 2000)
                            {
                                if (sub.GetSpecificFeature2() is IMate2)
                                {
                                    totalMates++;
                                    bool mw = false;
                                    int mec = sub.GetErrorCode2(out mw);
                                    if (mec != 0)
                                    {
                                        mateErrors.Add(new JObject
                                        {
                                            ["mate"] = sub.Name,
                                            ["code"] = mec,
                                            ["warning"] = mw
                                        });
                                    }
                                }
                                sub = sub.GetNextSubFeature() as IFeature;
                            }
                        }
                        feat = feat.GetNextFeature() as IFeature;
                    }
                }
                catch { }

                asmHealth = new JObject
                {
                    ["total_mates"] = totalMates,
                    ["mate_error_count"] = mateErrors.Count,
                    ["mate_errors"] = mateErrors,
                    ["fixed_count"] = fixedList.Count,
                    ["fully_defined_count"] = fullyList.Count,
                    ["under_defined_count"] = underList.Count,
                    ["over_defined_count"] = overList.Count,
                    ["fixed"] = fixedList,
                    ["fully_defined"] = fullyList,
                    ["under_defined"] = underList,
                    ["over_defined"] = overList
                };
            }

            bool healthy = errors.Count == 0 && bodyFaults.Count == 0
                && (asmHealth == null || (asmHealth.Value<int>("mate_error_count") == 0 && asmHealth.Value<int>("over_defined_count") == 0));
            var res = new JObject
            {
                ["healthy"] = healthy,
                ["document_type"] = (modelDoc is IAssemblyDoc) ? "ASSEMBLY" : ((modelDoc is IDrawingDoc) ? "DRAWING" : "PART"),
                ["solid_bodies"] = solidCount,
                ["surface_bodies"] = surfaceCount,
                ["error_count"] = errors.Count,
                ["warning_count"] = warnings.Count,
                ["body_fault_count"] = bodyFaults.Count,
                ["errors"] = errors,
                ["warnings"] = warnings,
                ["body_faults"] = bodyFaults
            };
            if (asmHealth != null) res["assembly"] = asmHealth;
            return res;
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
                EnsureInteractiveUi(modelDoc);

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

        // =========================================================================
        // Tool: set_appearance (realistic finish/color on part, body, or faces)
        // =========================================================================
        private static readonly Dictionary<string, double[]> AppearancePresets =
            new Dictionary<string, double[]>(StringComparer.OrdinalIgnoreCase)
            {
                // [R, G, B, Ambient, Diffuse, Specular, Shininess, Transparency, Emission]
                ["black_oxide"]     = new[] { 0.21, 0.22, 0.25, 0.50, 0.78, 0.62, 0.52, 0.0, 0.0 },
                ["dark_steel"]      = new[] { 0.29, 0.31, 0.35, 0.52, 0.80, 0.65, 0.58, 0.0, 0.0 },
                ["gunmetal"]        = new[] { 0.28, 0.30, 0.34, 0.50, 0.78, 0.62, 0.55, 0.0, 0.0 },
                ["machined_steel"]  = new[] { 0.68, 0.71, 0.75, 0.55, 0.80, 0.78, 0.68, 0.0, 0.0 },
                ["chrome"]          = new[] { 0.86, 0.88, 0.91, 0.60, 0.85, 0.92, 0.85, 0.0, 0.0 },
                ["aluminum"]        = new[] { 0.78, 0.80, 0.83, 0.55, 0.82, 0.72, 0.60, 0.0, 0.0 },
                ["brass"]           = new[] { 0.82, 0.68, 0.32, 0.52, 0.80, 0.75, 0.65, 0.0, 0.0 },
                ["white_engraving"] = new[] { 0.94, 0.95, 0.96, 0.85, 0.95, 0.15, 0.10, 0.0, 0.08 },
                ["anodized_red"]    = new[] { 0.72, 0.12, 0.14, 0.48, 0.78, 0.62, 0.55, 0.0, 0.0 },
                ["anodized_blue"]   = new[] { 0.12, 0.34, 0.68, 0.48, 0.78, 0.62, 0.55, 0.0, 0.0 },
            };

        public ExecutionResponse SetAppearance(ToolRequest request)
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
                string preset = (p?.Value<string>("preset") ?? "").Trim();
                string hex = (p?.Value<string>("hex") ?? "").Trim();
                string scope = (p?.Value<string>("scope") ?? "part").Trim().ToLowerInvariant();
                int bodyIndex = p?.Value<int?>("body_index") ?? 0;

                double[] mat = new double[] { 0.5, 0.5, 0.5, 0.5, 0.8, 0.5, 0.4, 0.0, 0.0 };
                if (!string.IsNullOrEmpty(preset))
                {
                    if (!AppearancePresets.TryGetValue(preset, out double[] pm))
                        return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                            "INVALID_PARAMETER", $"Unknown appearance preset '{preset}'. Supported: {string.Join(", ", AppearancePresets.Keys)}.");
                    Array.Copy(pm, mat, 9);
                }
                if (!string.IsNullOrEmpty(hex))
                {
                    string h = hex.StartsWith("#") ? hex.Substring(1) : hex;
                    if (h.Length == 6)
                    {
                        mat[0] = Convert.ToInt32(h.Substring(0, 2), 16) / 255.0;
                        mat[1] = Convert.ToInt32(h.Substring(2, 2), 16) / 255.0;
                        mat[2] = Convert.ToInt32(h.Substring(4, 2), 16) / 255.0;
                    }
                }
                var rgbTok = p?["rgb"] as JArray;
                if (rgbTok != null && rgbTok.Count >= 3)
                {
                    for (int i = 0; i < 3; i++)
                    {
                        double v = rgbTok[i].Value<double>();
                        mat[i] = v > 1.0 ? v / 255.0 : Math.Max(0.0, Math.Min(1.0, v));
                    }
                }
                if (p?["ambient"] != null) mat[3] = p.Value<double>("ambient");
                if (p?["diffuse"] != null) mat[4] = p.Value<double>("diffuse");
                if (p?["specular"] != null) mat[5] = p.Value<double>("specular");
                if (p?["shininess"] != null) mat[6] = p.Value<double>("shininess");
                if (p?["transparency"] != null) mat[7] = p.Value<double>("transparency");
                if (p?["emission"] != null) mat[8] = p.Value<double>("emission");

                var modelDoc = _solidWorks.IActiveDoc2 as IModelDoc2;
                if (modelDoc == null)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "NO_ACTIVE_DOCUMENT", "No active document found in SolidWorks.");
                EnsureInteractiveUi(modelDoc);

                int appliedCount = 0;
                if (scope == "part")
                {
                    modelDoc.MaterialPropertyValues = mat;
                    appliedCount = 1;
                }
                else if (scope == "body")
                {
                    var partDoc = modelDoc as IPartDoc;
                    if (partDoc == null)
                        return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                            "WRONG_DOCUMENT_TYPE", "scope='body' requires a PART document.");
                    var bodies = partDoc.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[];
                    if (bodies == null || bodyIndex < 0 || bodyIndex >= bodies.Length)
                        return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                            "BODY_NOT_FOUND", $"body_index {bodyIndex} out of range.");
                    var body = bodies[bodyIndex] as IBody2;
                    if (body != null)
                    {
                        body.MaterialPropertyValues2 = mat;
                        appliedCount = 1;
                    }
                }
                else if (scope == "faces")
                {
                    var partDoc = modelDoc as IPartDoc;
                    if (partDoc == null)
                        return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                            "WRONG_DOCUMENT_TYPE", "scope='faces' requires a PART document.");

                    var allFaces = new List<IFace2>();
                    var bodies = partDoc.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[];
                    if (bodies != null)
                    {
                        foreach (var b in bodies)
                        {
                            var body = b as IBody2;
                            var fs = body?.GetFaces() as object[];
                            if (fs == null) continue;
                            foreach (var f in fs) { var fa = f as IFace2; if (fa != null) allFaces.Add(fa); }
                        }
                    }

                    var targetIndices = new HashSet<int>();
                    string fiStr = p?.Value<string>("face_indices");
                    if (!string.IsNullOrWhiteSpace(fiStr))
                    {
                        foreach (var tok in JArray.Parse(fiStr)) targetIndices.Add(tok.Value<int>());
                    }
                    else if (p?["face_indices"] is JArray fiArr)
                    {
                        foreach (var tok in fiArr) targetIndices.Add(tok.Value<int>());
                    }

                    string featName = p?.Value<string>("feature_name") ?? "";
                    if (!string.IsNullOrWhiteSpace(featName))
                    {
                        var feat = FindFeatureByName(modelDoc, featName, null);
                        if (feat != null)
                        {
                            var ffaces = feat.GetFaces() as object[];
                            if (ffaces != null)
                            {
                                foreach (var ff in ffaces)
                                {
                                    var face = ff as IFace2;
                                    if (face != null)
                                    {
                                        face.MaterialPropertyValues = mat;
                                        appliedCount++;
                                    }
                                }
                            }
                        }
                    }

                    foreach (int fi in targetIndices)
                    {
                        if (fi >= 0 && fi < allFaces.Count)
                        {
                            allFaces[fi].MaterialPropertyValues = mat;
                            appliedCount++;
                        }
                    }

                    // Optional geometric face_filter {y_min, y_max, x_min, x_max, z_min, z_max, normal}
                    var ffObj = p?["face_filter"] as JObject;
                    if (ffObj == null && !string.IsNullOrWhiteSpace(p?.Value<string>("face_filter")))
                        ffObj = JObject.Parse(p.Value<string>("face_filter"));
                    if (ffObj != null)
                    {
                        double? xMin = ffObj.Value<double?>("x_min"), xMax = ffObj.Value<double?>("x_max");
                        double? yMin = ffObj.Value<double?>("y_min"), yMax = ffObj.Value<double?>("y_max");
                        double? zMin = ffObj.Value<double?>("z_min"), zMax = ffObj.Value<double?>("z_max");
                        var normArr = ffObj["normal"] as JArray;
                        double[] reqNorm = (normArr != null && normArr.Count >= 3)
                            ? new[] { normArr[0].Value<double>(), normArr[1].Value<double>(), normArr[2].Value<double>() }
                            : null;
                        for (int i = 0; i < allFaces.Count; i++)
                        {
                            var face = allFaces[i];
                            var box = face.GetBox() as double[];
                            if (box == null || box.Length < 6) continue;
                            double mx = 0.5 * (box[0] + box[3]), my = 0.5 * (box[1] + box[4]), mz = 0.5 * (box[2] + box[5]);
                            if (xMin.HasValue && mx < xMin.Value) continue;
                            if (xMax.HasValue && mx > xMax.Value) continue;
                            if (yMin.HasValue && my < yMin.Value) continue;
                            if (yMax.HasValue && my > yMax.Value) continue;
                            if (zMin.HasValue && mz < zMin.Value) continue;
                            if (zMax.HasValue && mz > zMax.Value) continue;
                            if (reqNorm != null)
                            {
                                var surf = face.IGetSurface();
                                if (surf == null || !surf.IsPlane()) continue;
                                var n = face.Normal as double[];
                                if (n == null || n.Length < 3) continue;
                                double dot = n[0] * reqNorm[0] + n[1] * reqNorm[1] + n[2] * reqNorm[2];
                                if (dot < 0.95) continue;
                            }
                            face.MaterialPropertyValues = mat;
                            appliedCount++;
                        }
                    }
                }
                else
                {
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "INVALID_PARAMETER", $"Unsupported scope '{scope}'. Use 'part', 'body', or 'faces'.");
                }

                modelDoc.GraphicsRedraw2();

                var resp = new ExecutionResponse
                {
                    OperationId = request.OperationId,
                    Status = "COMPLETED",
                    Verified = true,
                    StateVersion = _guard.GetCurrentStateVersion() + 1,
                    CadState = new CadState
                    {
                        StateVersion = _guard.GetCurrentStateVersion() + 1,
                        ActiveDocument = modelDoc.GetTitle(),
                        DocumentType = (modelDoc is IAssemblyDoc) ? "ASSEMBLY" : "PART",
                        ActiveSketch = (modelDoc.SketchManager.ActiveSketch as IFeature)?.Name,
                        Features = new List<string> { $"appearance:{(string.IsNullOrEmpty(preset) ? "custom" : preset)}({scope}={appliedCount})" },
                        Dimensions = new List<string>()
                    },
                    ResultGeometry = new Dictionary<string, object>
                    {
                        ["scope"] = scope,
                        ["preset"] = preset,
                        ["applied_count"] = appliedCount,
                        ["rgb"] = new[] { Math.Round(mat[0], 3), Math.Round(mat[1], 3), Math.Round(mat[2], 3) }
                    },
                    Error = null
                };
                _guard.RegisterCompleted(request.OperationId, resp);
                return resp;
            }
            catch (COMException ex)
            {
                return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(), "COM_ERROR", ex.Message);
            }
            catch (Exception ex)
            {
                return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(), "APPEARANCE_ERROR", ex.Message);
            }
        }
    }
}
