using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Newtonsoft.Json.Linq;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SolidworksExecution.Infrastructure;
using SolidworksExecution.Models;

namespace SolidworksExecution.Services
{
    // SolidWorksService partial: advanced surfacing & direct-editing tools
    // (boundary_feature, surface_edit [knit/offset/fill/trim], direct_edit_face [move_face/delete_face]).
    public partial class SolidWorksService
    {
        private static List<string> ParseStringList(JToken tok)
        {
            var res = new List<string>();
            if (tok == null) return res;
            JArray arr = tok as JArray;
            if (arr == null && tok.Type == JTokenType.String)
            {
                string s = tok.Value<string>();
                if (!string.IsNullOrWhiteSpace(s) && s.Trim() != "[]")
                {
                    if (s.TrimStart().StartsWith("[")) arr = JArray.Parse(s);
                    else res.Add(s.Trim());
                }
            }
            if (arr != null)
                foreach (var t in arr)
                {
                    string v = t.Value<string>();
                    if (!string.IsNullOrWhiteSpace(v)) res.Add(v.Trim());
                }
            return res;
        }

        private static List<int> ParseIntList(JToken tok)
        {
            var res = new List<int>();
            if (tok == null) return res;
            JArray arr = tok as JArray;
            if (arr == null && tok.Type == JTokenType.String)
            {
                string s = tok.Value<string>();
                if (!string.IsNullOrWhiteSpace(s) && s.Trim() != "[]")
                    arr = JArray.Parse(s);
            }
            if (arr != null)
                foreach (var t in arr) res.Add(t.Value<int>());
            return res;
        }

        // =========================================================================
        // Tool: boundary_feature (Boundary Boss / Cut / Surface via InsertNetBlend2)
        // =========================================================================
        public ExecutionResponse BoundaryFeature(ToolRequest request)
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
                string op = (p?.Value<string>("operation") ?? "boss").Trim().ToLowerInvariant();
                var dir1 = ParseStringList(p?["direction1_sketches"]);
                var dir2 = ParseStringList(p?["direction2_sketches"]);
                bool merge = p?.Value<bool?>("merge") ?? true;
                double thinThickness = p?.Value<double?>("thin_thickness") ?? 0.0;
                bool reverseThin = p?.Value<bool?>("reverse_thin") ?? false;

                if (dir1.Count < 2)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "MISSING_PARAMETER", "direction1_sketches requires at least 2 sketch/curve names.");

                var modelDoc = _solidWorks.IActiveDoc2 as IModelDoc2;
                if (modelDoc == null)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "NO_ACTIVE_DOCUMENT", "No active document found in SolidWorks.");

                if (modelDoc.SketchManager.ActiveSketch != null)
                    modelDoc.SketchManager.InsertSketch(true);

                // Select Direction 1 profiles (Mark = 1) and optional Direction 2 guide curves (Mark = 2).
                // Uses SolidWorks' crash-free InsertProtrusionBlend2 / InsertCutBlend / InsertLoftRefSurface2
                // instead of InsertNetBlend2 (which causes RPC_E_SERVERFAULT / access violation in SW 2025 COM).
                modelDoc.ClearSelection2(true);
                bool first = true;
                foreach (var nm in dir1)
                {
                    bool sel = modelDoc.Extension.SelectByID2(nm, "SKETCH", 0, 0, 0, !first, 1, null, 0)
                            || modelDoc.Extension.SelectByID2(nm, "REFERENCECURVES", 0, 0, 0, !first, 1, null, 0);
                    if (!sel)
                    {
                        var f = FindFeatureByName(modelDoc, nm, null);
                        sel = f != null && f.Select2(!first, 1);
                    }
                    if (!sel)
                        return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                            "CURVE_NOT_FOUND", $"Direction 1 sketch/curve '{nm}' not found.");
                    first = false;
                }
                foreach (var nm in dir2)
                {
                    bool sel = modelDoc.Extension.SelectByID2(nm, "SKETCH", 0, 0, 0, true, 2, null, 0)
                            || modelDoc.Extension.SelectByID2(nm, "REFERENCECURVES", 0, 0, 0, true, 2, null, 0);
                    if (!sel)
                    {
                        var f = FindFeatureByName(modelDoc, nm, null);
                        sel = f != null && f.Select2(true, 2);
                    }
                    if (!sel)
                        return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                            "CURVE_NOT_FOUND", $"Direction 2 guide sketch/curve '{nm}' not found.");
                }

                var fm = modelDoc.FeatureManager;
                bool thin = thinThickness > 0;
                short thinType = (short)(reverseThin ? 1 : 0);
                short startTan = 0; // 0=None (safe default across open/closed sketches)
                short endTan = 0;
                IFeature feat = null;

                if (op == "surface")
                {
                    string lastBefore = LastFeatureName(modelDoc);
                    modelDoc.InsertLoftRefSurface2(false, false, false, 0.1, startTan, endTan);
                    modelDoc.EditRebuild3();
                    string lastAfter = LastFeatureName(modelDoc);
                    feat = (lastAfter != lastBefore) ? FindFeatureByName(modelDoc, lastAfter, null) : null;
                }
                else if (op == "cut")
                {
                    feat = fm.InsertCutBlend(
                        false, false, false, 0.1,
                        startTan, endTan,
                        thin, thin ? thinThickness : 0.0, 0.0, thin ? thinType : (short)0,
                        true, true) as IFeature;
                }
                else
                {
                    feat = fm.InsertProtrusionBlend2(
                        false, false, false, 0.1,
                        startTan, endTan,
                        0.0, 0.0, false, false,
                        thin, thin ? thinThickness : 0.0, 0.0, thin ? thinType : (short)0,
                        merge, true, true, 0) as IFeature;
                }

                modelDoc.EditRebuild3();

                if (feat == null)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "BOUNDARY_FAILED", $"Boundary/blend ({op}) returned null for dir1=[{string.Join(",", dir1)}], dir2=[{string.Join(",", dir2)}].");

                var response = new ExecutionResponse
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
                    ResultGeometry = BuildBodySummary(modelDoc),
                    Error = null
                };
                _guard.RegisterCompleted(request.OperationId, response);
                return response;
            }
            catch (COMException ex)
            {
                return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(), "COM_ERROR", ex.Message);
            }
            catch (Exception ex)
            {
                return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(), "BOUNDARY_ERROR", ex.Message);
            }
        }

        // =========================================================================
        // Tool: surface_edit (knit / offset / fill surface operations)
        // =========================================================================
        public ExecutionResponse SurfaceEdit(ToolRequest request)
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
                string op = (p?.Value<string>("operation") ?? "").Trim().ToLowerInvariant();
                var faceIndices = ParseIntList(p?["face_indices"]);
                var edgeIndices = ParseIntList(p?["edge_indices"]);
                var surfIndices = ParseIntList(p?["surface_body_indices"]);
                double distance = p?.Value<double?>("distance") ?? 0.0;
                bool reverse = p?.Value<bool?>("reverse") ?? false;
                bool tryFormSolid = p?.Value<bool?>("try_form_solid") ?? true;
                bool mergeEntities = p?.Value<bool?>("merge_entities") ?? true;
                double tolerance = p?.Value<double?>("tolerance") ?? 0.0001;
                string sketchName = p?.Value<string>("sketch_name") ?? "";

                var modelDoc = _solidWorks.IActiveDoc2 as IModelDoc2;
                var partDoc = modelDoc as IPartDoc;
                if (partDoc == null)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "NO_ACTIVE_DOCUMENT", "No active part document found in SolidWorks.");

                if (modelDoc.SketchManager.ActiveSketch != null)
                    modelDoc.SketchManager.InsertSketch(true);

                string featName = null;
                modelDoc.ClearSelection2(true);

                if (op == "knit")
                {
                    object[] surfs = partDoc.GetBodies2((int)swBodyType_e.swSheetBody, true) as object[];
                    if (surfs == null || surfs.Length == 0)
                        return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                            "NO_SURFACE_BODY", "No surface (sheet) bodies found to knit.");

                    var targets = new List<int>();
                    if (surfIndices.Count > 0) targets.AddRange(surfIndices);
                    else for (int i = 0; i < surfs.Length; i++) targets.Add(i);

                    var selMgr = modelDoc.SelectionManager as ISelectionMgr;
                    var selData = selMgr?.CreateSelectData();
                    if (selData != null) selData.Mark = 1;
                    bool first = true;
                    foreach (int si in targets)
                    {
                        int idx = si < 0 ? surfs.Length + si : si;
                        if (idx < 0 || idx >= surfs.Length)
                            return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                                "SURFACE_NOT_FOUND", $"surface_body_index {si} out of range (part has {surfs.Length} surfaces).");
                        var sb = surfs[idx] as IBody2;
                        if (sb == null) continue;
                        // Official SW API: SelectByID2(name, "SURFACEBODY", ..., mark=1) consumes & knits sheet bodies!
                        bool selBody = !string.IsNullOrEmpty(sb.Name) &&
                            modelDoc.Extension.SelectByID2(sb.Name, "SURFACEBODY", 0, 0, 0, !first, 1, null, 0);
                        if (selBody)
                        {
                            first = false;
                        }
                        else
                        {
                            object[] sFaces = sb.GetFaces() as object[];
                            if (sFaces != null)
                            {
                                foreach (var fo in sFaces)
                                {
                                    var ent = fo as IEntity;
                                    if (ent != null && ent.Select4(!first, selData))
                                        first = false;
                                }
                            }
                        }
                    }

                    int selCnt = selMgr != null ? selMgr.GetSelectedObjectCount2(-1) : 0;
                    var feat = modelDoc.FeatureManager.InsertSewRefSurface(true, tryFormSolid, mergeEntities, tolerance, tolerance) as IFeature;
                    modelDoc.EditRebuild3();
                    if (feat == null)
                        return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                            "KNIT_FAILED", $"InsertSewRefSurface returned null (selected={selCnt}). Ensure surfaces are adjacent within tolerance.");
                    featName = feat.Name;
                }
                else if (op == "offset")
                {
                    if (faceIndices.Count == 0)
                        return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                            "MISSING_PARAMETER", "operation='offset' requires face_indices (at least one face index from analyze_model(faces)).");
                    var allFaces = CollectSolidFaces(modelDoc);
                    bool first = true;
                    foreach (int fi in faceIndices)
                    {
                        if (fi < 0 || fi >= allFaces.Count)
                            return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                                "FACE_NOT_FOUND", $"face_index {fi} out of range (part has {allFaces.Count} faces).");
                        (allFaces[fi] as IEntity)?.Select4(!first, null);
                        first = false;
                    }
                    string lastBefore = LastFeatureName(modelDoc);
                    modelDoc.InsertOffsetSurface(distance, reverse);
                    modelDoc.EditRebuild3();
                    string lastAfter = LastFeatureName(modelDoc);
                    if (lastAfter == lastBefore)
                        return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                            "OFFSET_SURFACE_FAILED", $"InsertOffsetSurface created no feature (distance={distance}m).");
                    featName = lastAfter;
                }
                else if (op == "fill")
                {
                    bool selectedAny = false;
                    if (!string.IsNullOrWhiteSpace(sketchName))
                    {
                        selectedAny = modelDoc.Extension.SelectByID2(sketchName, "SKETCH", 0, 0, 0, false, 1, null, 0);
                        if (!selectedAny)
                            return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                                "SKETCH_NOT_FOUND", $"Sketch '{sketchName}' not found.");
                    }
                    else if (edgeIndices.Count > 0)
                    {
                        var allEdges = CollectSolidEdges(modelDoc);
                        var selData = (modelDoc.SelectionManager as ISelectionMgr)?.CreateSelectData();
                        if (selData != null) selData.Mark = 1;
                        bool first = true;
                        foreach (int ei in edgeIndices)
                        {
                            if (ei < 0 || ei >= allEdges.Count)
                                return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                                    "EDGE_NOT_FOUND", $"edge_index {ei} out of range (part has {allEdges.Count} edges).");
                            (allEdges[ei] as IEntity)?.Select4(!first, selData);
                            first = false;
                            selectedAny = true;
                        }
                    }
                    if (!selectedAny)
                        return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                            "MISSING_PARAMETER", "operation='fill' requires sketch_name (closed sketch) or edge_indices (closed edge loop).");

                    // Options bitmask: 1=FixUpBoundary, 2=MergeResult, 4=TryToFormSolid
                    int opts = (mergeEntities ? 2 : 0) | (tryFormSolid ? 4 : 0);
                    var feat = modelDoc.FeatureManager.InsertFillSurface2(2, opts, null, null, null, null) as IFeature;
                    modelDoc.EditRebuild3();
                    if (feat == null)
                        return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                            "FILL_SURFACE_FAILED", "InsertFillSurface2 returned null. Ensure boundary is a closed loop.");
                    featName = feat.Name;
                }
                else
                {
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "INVALID_PARAMETER", $"Unsupported operation '{op}'. Supported: knit, offset, fill.");
                }

                var summary = BuildBodySummary(modelDoc);
                var surfsNow = partDoc.GetBodies2((int)swBodyType_e.swSheetBody, true) as object[];
                summary["surface_bodies"] = surfsNow != null ? surfsNow.Length : 0;

                var response = new ExecutionResponse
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
                    ResultGeometry = summary,
                    Error = null
                };
                _guard.RegisterCompleted(request.OperationId, response);
                return response;
            }
            catch (COMException ex)
            {
                return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(), "COM_ERROR", ex.Message);
            }
            catch (Exception ex)
            {
                return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(), "SURFACE_EDIT_ERROR", ex.Message);
            }
        }

        // =========================================================================
        // Tool: direct_edit_face (Move Face: offset/translate/rotate & Delete Face)
        // =========================================================================
        public ExecutionResponse DirectEditFace(ToolRequest request)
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
                string op = (p?.Value<string>("operation") ?? "").Trim().ToLowerInvariant();
                var faceIndices = ParseIntList(p?["face_indices"]);
                if (faceIndices.Count == 0)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "MISSING_PARAMETER", "face_indices (non-empty JSON array of face indices from analyze_model(faces)) is required.");

                double distance = p?.Value<double?>("distance") ?? 0.0;
                double angleDeg = p?.Value<double?>("angle_deg") ?? 0.0;
                bool reverse = p?.Value<bool?>("reverse") ?? false;
                double[] translation = ParseVec3(p?.Value<string>("translation"));
                double[] rotationAxis = ParseVec3(p?.Value<string>("rotation_axis"));
                double[] rotationOrigin = ParseVec3(p?.Value<string>("rotation_origin")) ?? new[] { 0.0, 0.0, 0.0 };

                var modelDoc = _solidWorks.IActiveDoc2 as IModelDoc2;
                if (modelDoc == null)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "NO_ACTIVE_DOCUMENT", "No active document found in SolidWorks.");

                if (modelDoc.SketchManager.ActiveSketch != null)
                    modelDoc.SketchManager.InsertSketch(true);

                var allFaces = CollectSolidFaces(modelDoc);
                var selMgr = modelDoc.SelectionManager as ISelectionMgr;
                var selData = selMgr?.CreateSelectData();
                if (selData != null) selData.Mark = 1;

                modelDoc.ClearSelection2(true);
                bool first = true;
                foreach (int fi in faceIndices)
                {
                    if (fi < 0 || fi >= allFaces.Count)
                        return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                            "FACE_NOT_FOUND", $"face_index {fi} out of range (part has {allFaces.Count} faces).");
                    var ent = allFaces[fi] as IEntity;
                    if (ent == null || !ent.Select4(!first, selData))
                        return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                            "FACE_SELECT_FAILED", $"Failed to select face index {fi}.");
                    first = false;
                }

                string featName = null;
                if (op == "offset" || op == "translate" || op == "rotate")
                {
                    int moveType = op == "offset" ? 0 : (op == "translate" ? 1 : 2);
                    object transParams = null;
                    object rotParams = null;
                    if (op == "translate")
                    {
                        if (translation == null)
                            return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                                "MISSING_PARAMETER", "operation='translate' requires translation='[dx,dy,dz]' (meters).");
                        transParams = new double[] { translation[0], translation[1], translation[2] };
                    }
                    else if (op == "rotate")
                    {
                        if (rotationAxis == null)
                            return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                                "MISSING_PARAMETER", "operation='rotate' requires rotation_axis='[ax,ay,az]' and angle_deg.");
                        double rad = angleDeg * Math.PI / 180.0;
                        // RotationParams: [ox, oy, oz, rx, ry, rz] (origin + angle*axis)
                        double aLen = Math.Sqrt(rotationAxis[0] * rotationAxis[0] + rotationAxis[1] * rotationAxis[1] + rotationAxis[2] * rotationAxis[2]);
                        if (aLen < 1e-9) aLen = 1.0;
                        rotParams = new double[]
                        {
                            rotationOrigin[0], rotationOrigin[1], rotationOrigin[2],
                            rad * rotationAxis[0] / aLen, rad * rotationAxis[1] / aLen, rad * rotationAxis[2] / aLen
                        };
                    }

                    // swEndConditions_e.swEndCondBlind = 0
                    var feat = modelDoc.FeatureManager.InsertMoveFace3(
                        moveType, reverse, angleDeg * Math.PI / 180.0, distance, transParams, rotParams, 0, 0.0) as IFeature;
                    modelDoc.EditRebuild3();
                    if (feat == null)
                        return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                            "MOVE_FACE_FAILED", $"InsertMoveFace3 ({op}) returned null for faces=[{string.Join(",", faceIndices)}].");
                    featName = feat.Name;
                }
                else if (op == "delete_only" || op == "delete_patch" || op == "delete_fill" || op == "delete_fill_tangent")
                {
                    int delOpt = op == "delete_only" ? 0 : (op == "delete_patch" ? 1 : (op == "delete_fill" ? 2 : 3));
                    string lastBefore = LastFeatureName(modelDoc);
                    bool ok = modelDoc.Extension.InsertDeleteFace(delOpt);
                    modelDoc.EditRebuild3();
                    string lastAfter = LastFeatureName(modelDoc);
                    if (!ok || lastAfter == lastBefore)
                        return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                            "DELETE_FACE_FAILED", $"InsertDeleteFace ({op}) failed for faces=[{string.Join(",", faceIndices)}]. Try 'delete_patch' for holes/fillets or 'delete_fill' for open patches.");
                    featName = lastAfter;
                }
                else
                {
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "INVALID_PARAMETER", $"Unsupported operation '{op}'. Supported: offset, translate, rotate, delete_only, delete_patch, delete_fill, delete_fill_tangent.");
                }

                var response = new ExecutionResponse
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
                    ResultGeometry = BuildBodySummary(modelDoc),
                    Error = null
                };
                _guard.RegisterCompleted(request.OperationId, response);
                return response;
            }
            catch (COMException ex)
            {
                return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(), "COM_ERROR", ex.Message);
            }
            catch (Exception ex)
            {
                return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(), "DIRECT_EDIT_ERROR", ex.Message);
            }
        }
    }
}
