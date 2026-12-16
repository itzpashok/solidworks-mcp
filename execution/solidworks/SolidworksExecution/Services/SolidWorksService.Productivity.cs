using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using Newtonsoft.Json.Linq;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SolidworksExecution.Infrastructure;
using SolidworksExecution.Models;

namespace SolidworksExecution.Services
{
    // SolidWorksService partial (v1.3.0): performance mode, document units, custom properties,
    // assembly BOM extraction, body transforms/scaling, cylindrical wrap, 3D XYZ curves, and
    // assembly component lifecycle/kinematic control.
    public partial class SolidWorksService
    {
        // =========================================================================
        // 1. Tool: set_performance_mode (freeze graphics + feature tree + CommandInProgress)
        // =========================================================================
        public ExecutionResponse SetPerformanceMode(ToolRequest request)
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
                bool enabled = p?.Value<bool?>("enabled") ?? true;
                bool freezeGraphics = p?.Value<bool?>("freeze_graphics") ?? true;
                bool freezeTree = p?.Value<bool?>("freeze_tree") ?? true;
                bool cmdInProgress = p?.Value<bool?>("command_in_progress") ?? true;
                bool redraw = p?.Value<bool?>("redraw") ?? true;
                bool rebuild = p?.Value<bool?>("rebuild") ?? false;

                var modelDoc = _solidWorks.IActiveDoc2 as IModelDoc2;
                if (enabled)
                {
                    if (cmdInProgress)
                    {
                        try { _solidWorks.CommandInProgress = true; } catch { }
                    }
                    if (modelDoc != null)
                    {
                        if (freezeTree)
                        {
                            try { modelDoc.FeatureManager.EnableFeatureTree = false; } catch { }
                        }
                        if (freezeGraphics)
                        {
                            try
                            {
                                var mv = modelDoc.ActiveView as IModelView;
                                if (mv != null) mv.EnableGraphicsUpdate = false;
                            }
                            catch { }
                        }
                    }
                    _performanceModeActive = true;
                }
                else
                {
                    if (modelDoc != null)
                    {
                        try { modelDoc.FeatureManager.EnableFeatureTree = true; } catch { }
                        try
                        {
                            var mv = modelDoc.ActiveView as IModelView;
                            if (mv != null) mv.EnableGraphicsUpdate = true;
                        }
                        catch { }
                    }
                    try { _solidWorks.CommandInProgress = false; } catch { }
                    _performanceModeActive = false;

                    if (modelDoc != null)
                    {
                        if (rebuild) { try { modelDoc.EditRebuild3(); } catch { } }
                        if (redraw) { try { modelDoc.GraphicsRedraw2(); } catch { } }
                    }
                }

                // Read-only to state_version (non-structural UI performance toggle)
                return new ExecutionResponse
                {
                    OperationId = request.OperationId,
                    Status = "COMPLETED",
                    Verified = true,
                    StateVersion = _guard.GetCurrentStateVersion(),
                    CadState = new CadState
                    {
                        StateVersion = _guard.GetCurrentStateVersion(),
                        ActiveDocument = modelDoc != null ? modelDoc.GetTitle() : "",
                        DocumentType = (modelDoc is IAssemblyDoc) ? "ASSEMBLY" : ((modelDoc is IDrawingDoc) ? "DRAWING" : "PART"),
                        ActiveSketch = (modelDoc?.SketchManager?.ActiveSketch as IFeature)?.Name,
                        Features = new List<string> { $"performance_mode={(enabled ? "ON" : "OFF")}" },
                        Dimensions = new List<string>()
                    },
                    ResultGeometry = new Dictionary<string, object>
                    {
                        ["enabled"] = enabled,
                        ["freeze_graphics"] = freezeGraphics,
                        ["freeze_tree"] = freezeTree,
                        ["command_in_progress"] = cmdInProgress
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
                return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(), "PERFORMANCE_MODE_ERROR", ex.Message);
            }
        }

        // =========================================================================
        // 2. Tool: manage_document_units (read/set MMGS, IPS, MKS, CGS & precision)
        // =========================================================================
        private static string UnitSystemName(int code)
        {
            switch (code)
            {
                case 1: return "cgs";
                case 2: return "mks";
                case 3: return "ips";
                case 4: return "mmgs";
                case 5: return "custom";
                default: return "unknown_" + code;
            }
        }

        public ExecutionResponse ManageDocumentUnits(ToolRequest request)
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
                string action = (p?.Value<string>("action") ?? "get").Trim().ToLowerInvariant();
                string unitSys = (p?.Value<string>("unit_system") ?? "").Trim().ToLowerInvariant();
                int? decimals = p?.Value<int?>("decimal_places");

                var modelDoc = _solidWorks.IActiveDoc2 as IModelDoc2;
                if (modelDoc == null)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "NO_ACTIVE_DOCUMENT", "No active document found in SolidWorks.");

                const int swUnitSystem = (int)swUserPreferenceIntegerValue_e.swUnitSystem;
                const int swUnitsLinearDecimalPlaces = (int)swUserPreferenceIntegerValue_e.swUnitsLinearDecimalPlaces;
                const int swUnitsAngularDecimalPlaces = (int)swUserPreferenceIntegerValue_e.swUnitsAngularDecimalPlaces;

                bool mutated = false;
                if (action == "set")
                {
                    if (!string.IsNullOrEmpty(unitSys))
                    {
                        int sysCode = -1;
                        if (unitSys == "cgs") sysCode = 1;
                        else if (unitSys == "mks") sysCode = 2;
                        else if (unitSys == "ips") sysCode = 3;
                        else if (unitSys == "mmgs" || unitSys == "mm") sysCode = 4;
                        else
                            return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                                "INVALID_PARAMETER", $"Unsupported unit_system '{unitSys}'. Use: mmgs, ips, mks, cgs.");
                        modelDoc.SetUserPreferenceIntegerValue(swUnitSystem, sysCode);
                        mutated = true;
                    }
                    if (decimals.HasValue)
                    {
                        int dp = Math.Max(0, Math.Min(8, decimals.Value));
                        modelDoc.SetUserPreferenceIntegerValue(swUnitsLinearDecimalPlaces, dp);
                        mutated = true;
                    }
                    if (mutated) modelDoc.EditRebuild3();
                }
                else if (action != "get")
                {
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "INVALID_PARAMETER", $"Unsupported action '{action}'. Use 'get' or 'set'.");
                }

                int curSys = modelDoc.GetUserPreferenceIntegerValue(swUnitSystem);
                int curLinDec = modelDoc.GetUserPreferenceIntegerValue(swUnitsLinearDecimalPlaces);
                int curAngDec = modelDoc.GetUserPreferenceIntegerValue(swUnitsAngularDecimalPlaces);

                int nextSv = mutated ? _guard.GetCurrentStateVersion() + 1 : _guard.GetCurrentStateVersion();
                var geo = new Dictionary<string, object>
                {
                    ["unit_system"] = UnitSystemName(curSys),
                    ["unit_system_code"] = curSys,
                    ["linear_decimal_places"] = curLinDec,
                    ["angular_decimal_places"] = curAngDec,
                    ["api_internal_units"] = "SI (meters, radians, kg)"
                };

                var resp = new ExecutionResponse
                {
                    OperationId = request.OperationId,
                    Status = "COMPLETED",
                    Verified = true,
                    StateVersion = nextSv,
                    CadState = new CadState
                    {
                        StateVersion = nextSv,
                        ActiveDocument = modelDoc.GetTitle(),
                        DocumentType = (modelDoc is IAssemblyDoc) ? "ASSEMBLY" : ((modelDoc is IDrawingDoc) ? "DRAWING" : "PART"),
                        ActiveSketch = null,
                        Features = new List<string> { $"units={UnitSystemName(curSys)} (dec={curLinDec})" },
                        Dimensions = new List<string>()
                    },
                    ResultGeometry = geo,
                    Error = null
                };
                if (mutated) _guard.RegisterCompleted(request.OperationId, resp);
                return resp;
            }
            catch (COMException ex)
            {
                return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(), "COM_ERROR", ex.Message);
            }
            catch (Exception ex)
            {
                return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(), "UNITS_ERROR", ex.Message);
            }
        }

        // =========================================================================
        // 3. Tool: custom_properties (list / get / set / batch_set / delete)
        // =========================================================================
        private static int PropTypeCode(string t)
        {
            switch ((t ?? "text").Trim().ToLowerInvariant())
            {
                case "number":
                case "double": return (int)swCustomInfoType_e.swCustomInfoDouble;
                case "int":
                case "integer": return (int)swCustomInfoType_e.swCustomInfoNumber;
                case "date":   return (int)swCustomInfoType_e.swCustomInfoDate;
                case "yesno":
                case "bool":   return (int)swCustomInfoType_e.swCustomInfoYesOrNo;
                default:       return (int)swCustomInfoType_e.swCustomInfoText;
            }
        }

        public ExecutionResponse CustomProperties(ToolRequest request)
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
                string action = (p?.Value<string>("action") ?? "list").Trim().ToLowerInvariant();
                string config = p?.Value<string>("config") ?? "";
                string name = p?.Value<string>("name") ?? "";
                string value = p?.Value<string>("value") ?? "";
                string propType = p?.Value<string>("prop_type") ?? "text";

                var modelDoc = _solidWorks.IActiveDoc2 as IModelDoc2;
                if (modelDoc == null)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "NO_ACTIVE_DOCUMENT", "No active document found in SolidWorks.");

                var cpm = modelDoc.Extension.CustomPropertyManager[config] as ICustomPropertyManager;
                if (cpm == null)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "CUSTOM_PROP_UNAVAILABLE", $"CustomPropertyManager unavailable for config '{config}'.");

                bool mutated = false;
                var resultDict = new Dictionary<string, object>
                {
                    ["action"] = action,
                    ["config"] = config
                };

                if (action == "list")
                {
                    var props = new List<Dictionary<string, object>>();
                    var names = cpm.GetNames() as object[];
                    if (names != null)
                    {
                        foreach (var nObj in names)
                        {
                            string pn = nObj?.ToString();
                            if (string.IsNullOrEmpty(pn)) continue;
                            string rawVal = "", resVal = "";
                            bool wasRes = false;
                            cpm.Get5(pn, false, out rawVal, out resVal, out wasRes);
                            props.Add(new Dictionary<string, object>
                            {
                                ["name"] = pn,
                                ["value"] = rawVal ?? "",
                                ["evaluated"] = resVal ?? ""
                            });
                        }
                    }
                    resultDict["count"] = props.Count;
                    resultDict["properties"] = props;
                }
                else if (action == "get")
                {
                    if (string.IsNullOrEmpty(name))
                        return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                            "MISSING_PARAMETER", "name is required for action='get'.");
                    string rawVal = "", resVal = "";
                    bool wasRes = false;
                    int ret = cpm.Get5(name, false, out rawVal, out resVal, out wasRes);
                    resultDict["name"] = name;
                    resultDict["found"] = (ret != (int)swCustomInfoGetResult_e.swCustomInfoGetResult_NotPresent);
                    resultDict["value"] = rawVal ?? "";
                    resultDict["evaluated"] = resVal ?? "";
                }
                else if (action == "set")
                {
                    if (string.IsNullOrEmpty(name))
                        return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                            "MISSING_PARAMETER", "name is required for action='set'.");
                    int ret = cpm.Add3(name, PropTypeCode(propType), value,
                        (int)swCustomPropertyAddOption_e.swCustomPropertyDeleteAndAdd);
                    mutated = true;
                    string rawVal = "", resVal = "";
                    bool wasRes = false;
                    cpm.Get5(name, false, out rawVal, out resVal, out wasRes);
                    resultDict["name"] = name;
                    resultDict["value"] = rawVal ?? value;
                    resultDict["evaluated"] = resVal ?? "";
                    resultDict["add_result"] = ret;
                }
                else if (action == "batch_set")
                {
                    string propsJson = p?.Value<string>("properties_json") ?? "";
                    JObject map = p?["properties"] as JObject;
                    if (map == null && !string.IsNullOrWhiteSpace(propsJson))
                        map = JObject.Parse(propsJson);
                    if (map == null || !map.HasValues)
                        return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                            "MISSING_PARAMETER", "properties_json (JSON object {name: value}) is required for batch_set.");
                    var setNames = new List<string>();
                    foreach (var kv in map)
                    {
                        cpm.Add3(kv.Key, PropTypeCode(propType), kv.Value?.ToString() ?? "",
                            (int)swCustomPropertyAddOption_e.swCustomPropertyDeleteAndAdd);
                        setNames.Add(kv.Key);
                    }
                    mutated = true;
                    resultDict["count"] = setNames.Count;
                    resultDict["names"] = setNames;
                }
                else if (action == "delete")
                {
                    if (string.IsNullOrEmpty(name))
                        return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                            "MISSING_PARAMETER", "name is required for action='delete'.");
                    int ret = cpm.Delete2(name);
                    mutated = true;
                    resultDict["name"] = name;
                    resultDict["delete_result"] = ret;
                }
                else
                {
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "INVALID_PARAMETER", $"Unsupported action '{action}'. Use: list, get, set, batch_set, delete.");
                }

                int nextSv = mutated ? _guard.GetCurrentStateVersion() + 1 : _guard.GetCurrentStateVersion();
                var resp = new ExecutionResponse
                {
                    OperationId = request.OperationId,
                    Status = "COMPLETED",
                    Verified = true,
                    StateVersion = nextSv,
                    CadState = new CadState
                    {
                        StateVersion = nextSv,
                        ActiveDocument = modelDoc.GetTitle(),
                        DocumentType = (modelDoc is IAssemblyDoc) ? "ASSEMBLY" : ((modelDoc is IDrawingDoc) ? "DRAWING" : "PART"),
                        ActiveSketch = null,
                        Features = new List<string> { JObject.FromObject(resultDict).ToString(Newtonsoft.Json.Formatting.None) },
                        Dimensions = new List<string>()
                    },
                    ResultGeometry = resultDict,
                    Error = null
                };
                if (mutated) _guard.RegisterCompleted(request.OperationId, resp);
                return resp;
            }
            catch (COMException ex)
            {
                return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(), "COM_ERROR", ex.Message);
            }
            catch (Exception ex)
            {
                return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(), "CUSTOM_PROP_ERROR", ex.Message);
            }
        }

        // =========================================================================
        // 4. Tool: get_bom (structured Bill of Materials for active assembly)
        // =========================================================================
        public ExecutionResponse GetBom(ToolRequest request)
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
                bool includeSuppressed = p?.Value<bool?>("include_suppressed") ?? false;
                bool includeCustomProps = p?.Value<bool?>("include_custom_properties") ?? true;

                var modelDoc = _solidWorks.IActiveDoc2 as IModelDoc2;
                var asm = modelDoc as IAssemblyDoc;
                if (asm == null)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "WRONG_DOCUMENT_TYPE", "get_bom requires an active ASSEMBLY document.");

                var groups = new Dictionary<string, JObject>(StringComparer.OrdinalIgnoreCase);
                var order = new List<string>();
                int totalInstances = 0;

                foreach (var comp in ComponentsInTreeOrder(modelDoc, asm))
                {
                    if (comp == null) continue;
                    bool sup = comp.IsSuppressed();
                    if (sup && !includeSuppressed) continue;
                    totalInstances++;

                    string path = "";
                    try { path = comp.GetPathName() ?? ""; } catch { }
                    string cfg = "";
                    try { cfg = comp.ReferencedConfiguration ?? ""; } catch { }
                    string baseName = !string.IsNullOrEmpty(path)
                        ? System.IO.Path.GetFileNameWithoutExtension(path)
                        : comp.Name2;
                    string key = (string.IsNullOrEmpty(path) ? baseName : path) + "|" + cfg;

                    if (!groups.TryGetValue(key, out JObject row))
                    {
                        double unitMassKg = 0.0;
                        string matName = "";
                        var cProps = new JObject();
                        try
                        {
                            var cDoc = comp.GetModelDoc2() as IModelDoc2;
                            if (cDoc != null)
                            {
                                var mp = cDoc.Extension.CreateMassProperty() as IMassProperty;
                                if (mp != null)
                                {
                                    mp.UseSystemUnits = true;
                                    unitMassKg = Math.Round(mp.Mass, 5);
                                }
                                if (cDoc is IPartDoc cPart)
                                {
                                    string dbOut;
                                    matName = cPart.GetMaterialPropertyName2(cfg, out dbOut) ?? "";
                                }
                                if (includeCustomProps)
                                {
                                    var cpm = cDoc.Extension.CustomPropertyManager[""] as ICustomPropertyManager;
                                    var nms = cpm?.GetNames() as object[];
                                    if (nms != null)
                                    {
                                        foreach (var nmObj in nms)
                                        {
                                            string nm = nmObj?.ToString();
                                            if (string.IsNullOrEmpty(nm)) continue;
                                            string rv = "", ev = ""; bool wr = false;
                                            cpm.Get5(nm, false, out rv, out ev, out wr);
                                            cProps[nm] = string.IsNullOrEmpty(ev) ? (rv ?? "") : ev;
                                        }
                                    }
                                }
                            }
                        }
                        catch { }

                        row = new JObject
                        {
                            ["item"] = order.Count + 1,
                            ["part_name"] = baseName,
                            ["config"] = cfg,
                            ["qty"] = 1,
                            ["unit_mass_kg"] = unitMassKg,
                            ["total_mass_kg"] = unitMassKg,
                            ["material"] = matName,
                            ["path"] = path,
                            ["instances"] = new JArray { comp.Name2 }
                        };
                        if (cProps.HasValues) row["custom_properties"] = cProps;
                        groups[key] = row;
                        order.Add(key);
                    }
                    else
                    {
                        int q = row.Value<int>("qty") + 1;
                        row["qty"] = q;
                        row["total_mass_kg"] = Math.Round(row.Value<double>("unit_mass_kg") * q, 5);
                        ((JArray)row["instances"]).Add(comp.Name2);
                    }
                }

                var itemsArr = new JArray();
                double sumMass = 0.0;
                foreach (var k in order)
                {
                    itemsArr.Add(groups[k]);
                    sumMass += groups[k].Value<double>("total_mass_kg");
                }

                var bomPayload = new JObject
                {
                    ["assembly"] = modelDoc.GetTitle(),
                    ["unique_parts"] = itemsArr.Count,
                    ["total_instances"] = totalInstances,
                    ["total_mass_kg"] = Math.Round(sumMass, 4),
                    ["items"] = itemsArr
                };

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
                        DocumentType = "ASSEMBLY",
                        ActiveSketch = null,
                        Features = new List<string> { bomPayload.ToString(Newtonsoft.Json.Formatting.None) },
                        Dimensions = new List<string>()
                    },
                    ResultGeometry = bomPayload.ToObject<Dictionary<string, object>>(),
                    Error = null
                };
            }
            catch (COMException ex)
            {
                return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(), "COM_ERROR", ex.Message);
            }
            catch (Exception ex)
            {
                return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(), "BOM_ERROR", ex.Message);
            }
        }

        // =========================================================================
        // 5. Tool: transform_body (Move / Rotate / Copy / Scale solid bodies)
        // =========================================================================
        public ExecutionResponse TransformBody(ToolRequest request)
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
                string operation = (p?.Value<string>("operation") ?? "move_copy").Trim().ToLowerInvariant();
                string bodyIndicesStr = p?.Value<string>("body_indices") ?? "[0]";
                var idxArr = JArray.Parse(string.IsNullOrWhiteSpace(bodyIndicesStr) ? "[0]" : bodyIndicesStr);

                var modelDoc = _solidWorks.IActiveDoc2 as IModelDoc2;
                var partDoc = modelDoc as IPartDoc;
                if (partDoc == null)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "WRONG_DOCUMENT_TYPE", "transform_body requires an active PART document.");

                if (modelDoc.SketchManager.ActiveSketch != null)
                    modelDoc.SketchManager.InsertSketch(true);

                var solids = partDoc.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[];
                if (solids == null || solids.Length == 0)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "NO_SOLID_BODIES", "Part contains no solid bodies.");

                modelDoc.ClearSelection2(true);
                var selMgr = modelDoc.SelectionManager as ISelectionMgr;
                var sd = selMgr?.CreateSelectData();
                if (sd != null) sd.Mark = 1;

                int selected = 0;
                foreach (var tok in idxArr)
                {
                    int bi = tok.Value<int>();
                    if (bi < 0 || bi >= solids.Length)
                        return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                            "BODY_NOT_FOUND", $"body_index {bi} out of range (part has {solids.Length} solid bodies).");
                    var body = solids[bi] as IBody2;
                    if (body != null && body.Select2(selected > 0, sd))
                        selected++;
                }
                if (selected == 0)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "SELECTION_FAILED", "Failed to select target solid body(s).");

                IFeature feat = null;
                if (operation == "scale")
                {
                    double sx = p?.Value<double?>("scale_x") ?? 1.0;
                    double sy = p?.Value<double?>("scale_y") ?? sx;
                    double sz = p?.Value<double?>("scale_z") ?? sx;
                    bool uniform = Math.Abs(sx - sy) < 1e-9 && Math.Abs(sx - sz) < 1e-9;
                    string about = (p?.Value<string>("about") ?? "centroid").Trim().ToLowerInvariant();
                    // swScaleType_e: 0=Centroid, 1=Origin, 2=CoordinateSystem
                    short scaleType = (short)(about == "origin" ? 1 : 0);
                    feat = modelDoc.FeatureManager.InsertScale(scaleType, uniform, sx, sy, sz) as IFeature;
                }
                else if (operation == "move_copy" || operation == "move" || operation == "rotate" || operation == "copy")
                {
                    double dx = p?.Value<double?>("dx") ?? 0.0;
                    double dy = p?.Value<double?>("dy") ?? 0.0;
                    double dz = p?.Value<double?>("dz") ?? 0.0;
                    double ox = p?.Value<double?>("origin_x") ?? 0.0;
                    double oy = p?.Value<double?>("origin_y") ?? 0.0;
                    double oz = p?.Value<double?>("origin_z") ?? 0.0;
                    double rx = (p?.Value<double?>("rx_deg") ?? 0.0) * Math.PI / 180.0;
                    double ry = (p?.Value<double?>("ry_deg") ?? 0.0) * Math.PI / 180.0;
                    double rz = (p?.Value<double?>("rz_deg") ?? 0.0) * Math.PI / 180.0;
                    bool doCopy = (operation == "copy") || (p?.Value<bool?>("copy") ?? false);
                    int numCopies = p?.Value<int?>("copy_count") ?? 1;
                    if (numCopies < 1) numCopies = 1;

                    feat = modelDoc.FeatureManager.InsertMoveCopyBody2(
                        dx, dy, dz, 0.0,
                        ox, oy, oz,
                        rx, ry, rz,
                        doCopy, numCopies) as IFeature;
                }
                else
                {
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "INVALID_PARAMETER", $"Unsupported operation '{operation}'. Use: move_copy, move, rotate, copy, scale.");
                }

                modelDoc.ClearSelection2(true);
                if (feat == null)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "TRANSFORM_BODY_FAILED", $"transform_body '{operation}' returned null.");

                int newBodyCount = (partDoc.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[])?.Length ?? 0;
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
                        DocumentType = "PART",
                        ActiveSketch = null,
                        Features = new List<string> { feat.Name },
                        Dimensions = new List<string>()
                    },
                    ResultGeometry = new Dictionary<string, object>
                    {
                        ["feature"] = feat.Name,
                        ["operation"] = operation,
                        ["solid_bodies"] = newBodyCount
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
                return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(), "TRANSFORM_BODY_ERROR", ex.Message);
            }
        }

        // =========================================================================
        // 6. Tool: wrap_feature (emboss / deboss / scribe 2D sketch onto curved face)
        // =========================================================================
        public ExecutionResponse WrapFeature(ToolRequest request)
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
                string wrapType = (p?.Value<string>("wrap_type") ?? "deboss").Trim().ToLowerInvariant();
                int faceIndex = p?.Value<int?>("face_index") ?? -1;
                double thickness = p?.Value<double?>("thickness") ?? 0.0005;
                bool reverse = p?.Value<bool?>("reverse") ?? false;
                string sketchName = p?.Value<string>("sketch_name") ?? "";

                if (faceIndex < 0)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "MISSING_PARAMETER", "face_index (>= 0 from analyze_model(faces)) is required for wrap_feature.");

                var modelDoc = _solidWorks.IActiveDoc2 as IModelDoc2;
                if (modelDoc == null)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "NO_ACTIVE_DOCUMENT", "No active document found in SolidWorks.");

                if (string.IsNullOrEmpty(sketchName))
                    sketchName = (modelDoc.SketchManager.ActiveSketch as IFeature)?.Name ?? "";
                if (modelDoc.SketchManager.ActiveSketch != null)
                    modelDoc.SketchManager.InsertSketch(true);
                if (string.IsNullOrEmpty(sketchName))
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "SKETCH_NOT_FOUND", "Provide sketch_name or leave the profile/text sketch active before calling wrap_feature.");

                // swWrapType_e: 0=Emboss, 1=Deboss, 2=Scribe
                int wrapCode = wrapType == "emboss" ? 0 : (wrapType == "scribe" ? 2 : 1);

                modelDoc.ClearSelection2(true);
                bool skSel = modelDoc.Extension.SelectByID2(sketchName, "SKETCH", 0, 0, 0, false, 4, null, 0);
                if (!skSel)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "SKETCH_NOT_FOUND", $"Sketch '{sketchName}' not found.");

                if (!SelectFaceByIndexAppend(modelDoc, faceIndex, 1))
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "FACE_NOT_FOUND", $"face_index {faceIndex} could not be selected.");

                var feat = modelDoc.FeatureManager.InsertWrapFeature2(
                    wrapCode, thickness, reverse,
                    0 /* swWrapMethod_e: 0=Analytical, 1=SplineSurface */,
                    5 /* MeshFactor 1..10 */) as IFeature;

                if (feat == null)
                {
                    // Retry with SplineSurface wrap method (1) for non-analytical curved faces
                    modelDoc.ClearSelection2(true);
                    modelDoc.Extension.SelectByID2(sketchName, "SKETCH", 0, 0, 0, false, 4, null, 0);
                    SelectFaceByIndexAppend(modelDoc, faceIndex, 1);
                    feat = modelDoc.FeatureManager.InsertWrapFeature2(
                        wrapCode, thickness, reverse, 1, 5) as IFeature;
                }

                modelDoc.ClearSelection2(true);
                if (feat == null)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "WRAP_FAILED", $"InsertWrapFeature2 ({wrapType}) returned null. Ensure sketch lies on a plane tangent/parallel to the cylindrical/curved face.");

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
                        DocumentType = "PART",
                        ActiveSketch = null,
                        Features = new List<string> { feat.Name },
                        Dimensions = new List<string>()
                    },
                    ResultGeometry = new Dictionary<string, object>
                    {
                        ["feature"] = feat.Name,
                        ["wrap_type"] = wrapType,
                        ["thickness"] = thickness,
                        ["face_index"] = faceIndex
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
                return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(), "WRAP_ERROR", ex.Message);
            }
        }

        // =========================================================================
        // 7. Tool: curve_through_xyz (exact 3D spline curve through XYZ coordinates)
        // =========================================================================
        public ExecutionResponse CurveThroughXyz(ToolRequest request)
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
                JArray pts = p?["points"] as JArray;
                if (pts == null && p?["points"]?.Type == JTokenType.String)
                    pts = JArray.Parse(p.Value<string>("points"));
                if (pts == null || pts.Count < 2 || (!(pts[0] is JArray) && (pts.Count < 6 || pts.Count % 3 != 0)))
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "INVALID_PARAMETER", "points must be a JSON array of >= 2 3D points: flat [x1,y1,z1,x2,y2,z2,...] or nested [[x1,y1,z1],...] in meters.");

                var coords = new List<double[]>();
                if (pts[0] is JArray)
                {
                    foreach (JArray pt in pts)
                    {
                        if (pt.Count < 3) continue;
                        coords.Add(new[] { pt[0].Value<double>(), pt[1].Value<double>(), pt[2].Value<double>() });
                    }
                }
                else
                {
                    for (int i = 0; i + 2 < pts.Count; i += 3)
                        coords.Add(new[] { pts[i].Value<double>(), pts[i + 1].Value<double>(), pts[i + 2].Value<double>() });
                }

                if (coords.Count < 2)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "INVALID_PARAMETER", "curve_through_xyz requires at least 2 distinct 3D points.");

                var modelDoc = _solidWorks.IActiveDoc2 as IModelDoc2;
                if (modelDoc == null)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "NO_ACTIVE_DOCUMENT", "No active document found in SolidWorks.");

                if (modelDoc.SketchManager.ActiveSketch != null)
                    modelDoc.SketchManager.InsertSketch(true);

                string beforeLast = LastFeatureName(modelDoc);
                modelDoc.InsertCurveFileBegin();
                foreach (var c in coords)
                    modelDoc.InsertCurveFilePoint(c[0], c[1], c[2]);
                bool ok = modelDoc.InsertCurveFileEnd();
                if (!ok)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "CURVE_FAILED", "InsertCurveFileEnd returned false. Ensure points are distinct and non-degenerate.");

                string afterLast = LastFeatureName(modelDoc);
                string featName = (afterLast != beforeLast && !string.IsNullOrEmpty(afterLast)) ? afterLast : "Curve";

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
                        DocumentType = "PART",
                        ActiveSketch = null,
                        Features = new List<string> { featName },
                        Dimensions = new List<string>()
                    },
                    ResultGeometry = new Dictionary<string, object>
                    {
                        ["feature"] = featName,
                        ["point_count"] = coords.Count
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
                return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(), "CURVE_ERROR", ex.Message);
            }
        }

        // =========================================================================
        // 8. Tool: assembly_component_control (fix/float/suppress/hide/config/move/delete)
        // =========================================================================
        public ExecutionResponse AssemblyComponentControl(ToolRequest request)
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
                string compName = p?.Value<string>("component") ?? "";
                string action = (p?.Value<string>("action") ?? "").Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(compName) || string.IsNullOrEmpty(action))
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "MISSING_PARAMETER", "component and action are required.");

                var modelDoc = _solidWorks.IActiveDoc2 as IModelDoc2;
                var asm = modelDoc as IAssemblyDoc;
                if (asm == null)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "WRONG_DOCUMENT_TYPE", "assembly_component_control requires an active ASSEMBLY document.");

                var comp = FindComponentByName(asm, compName);
                if (comp == null)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "COMPONENT_NOT_FOUND", $"Component '{compName}' not found.");

                modelDoc.ClearSelection2(true);
                comp.Select4(false, null, false);

                if (action == "fix")
                {
                    asm.FixComponent();
                }
                else if (action == "float")
                {
                    asm.UnfixComponent();
                }
                else if (action == "suppress")
                {
                    comp.SetSuppression2((int)swComponentSuppressionState_e.swComponentSuppressed);
                }
                else if (action == "unsuppress")
                {
                    comp.SetSuppression2((int)swComponentSuppressionState_e.swComponentFullyResolved);
                }
                else if (action == "hide")
                {
                    comp.Visible = (int)swComponentVisibilityState_e.swComponentHidden;
                }
                else if (action == "show")
                {
                    comp.Visible = (int)swComponentVisibilityState_e.swComponentVisible;
                }
                else if (action == "delete")
                {
                    modelDoc.Extension.DeleteSelection2((int)swDeleteSelectionOptions_e.swDelete_Absorbed);
                }
                else if (action == "set_config")
                {
                    string cfg = p?.Value<string>("config") ?? "";
                    if (string.IsNullOrEmpty(cfg))
                        return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                            "MISSING_PARAMETER", "config is required for action='set_config'.");
                    comp.ReferencedConfiguration = cfg;
                }
                else if (action == "move_transform")
                {
                    var mathUtil = _solidWorks.IGetMathUtility() as IMathUtility;
                    double[] arr = null;
                    string tfStr = p?.Value<string>("transform_json") ?? "";
                    if (!string.IsNullOrWhiteSpace(tfStr) && tfStr != "[]")
                    {
                        var ja = JArray.Parse(tfStr);
                        if (ja.Count >= 13)
                        {
                            arr = new double[16];
                            for (int i = 0; i < 13; i++) arr[i] = ja[i].Value<double>();
                        }
                    }
                    else
                    {
                        // Relative translation delta (dx, dy, dz) applied on top of current transform
                        var cur = comp.Transform2?.ArrayData as double[];
                        if (cur != null && cur.Length >= 13)
                        {
                            arr = new double[16];
                            Array.Copy(cur, arr, Math.Min(cur.Length, 16));
                            arr[9]  += p?.Value<double?>("dx") ?? 0.0;
                            arr[10] += p?.Value<double?>("dy") ?? 0.0;
                            arr[11] += p?.Value<double?>("dz") ?? 0.0;
                        }
                    }
                    if (arr != null && mathUtil != null)
                    {
                        var xf = mathUtil.CreateTransform(arr) as MathTransform;
                        if (xf != null) comp.Transform2 = xf;
                    }
                }
                else
                {
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "INVALID_PARAMETER", $"Unsupported action '{action}'. Use: fix, float, suppress, unsuppress, hide, show, delete, set_config, move_transform.");
                }

                modelDoc.ClearSelection2(true);
                modelDoc.EditRebuild3();
                modelDoc.GraphicsRedraw2();

                var geo = new Dictionary<string, object>
                {
                    ["component"] = compName,
                    ["action"] = action
                };
                if (action != "delete")
                {
                    var updated = FindComponentByName(asm, compName);
                    if (updated != null)
                    {
                        geo["fixed"] = updated.IsFixed();
                        geo["suppressed"] = updated.IsSuppressed();
                        geo["config"] = updated.ReferencedConfiguration ?? "";
                        var t = TransformJson(updated);
                        if (t != null) geo["transform"] = t.ToObject<List<double>>();
                    }
                }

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
                        DocumentType = "ASSEMBLY",
                        ActiveSketch = null,
                        Features = new List<string> { $"{compName}:{action}" },
                        Dimensions = new List<string>()
                    },
                    ResultGeometry = geo,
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
                return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(), "COMPONENT_CONTROL_ERROR", ex.Message);
            }
        }
    }
}
