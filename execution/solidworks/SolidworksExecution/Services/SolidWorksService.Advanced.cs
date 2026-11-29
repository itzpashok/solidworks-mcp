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
    // SolidWorksService partial: advanced solid features (shell_feature, draft_feature, thread_feature)
    // plus smart edge-collection helpers (face outer loop, feature-created edges).
    public partial class SolidWorksService
    {
        // Collect all edges on the OUTER loop of solid face `faceIndex`.
        private List<IEdge> CollectFaceOuterLoopEdges(IModelDoc2 modelDoc, int faceIndex)
        {
            var outEdges = new List<IEdge>();
            var allFaces = CollectSolidFaces(modelDoc);
            if (faceIndex < 0 || faceIndex >= allFaces.Count) return outEdges;

            var face = allFaces[faceIndex];
            object[] loops = face.GetLoops() as object[];
            if (loops != null)
            {
                foreach (var lo in loops)
                {
                    var loop = lo as ILoop2;
                    if (loop == null || !loop.IsOuter()) continue;
                    object[] es = loop.GetEdges() as object[];
                    if (es == null) continue;
                    foreach (var e in es)
                    {
                        var ed = e as IEdge;
                        if (ed != null) outEdges.Add(ed);
                    }
                }
            }
            if (outEdges.Count == 0)
            {
                object[] es = face.GetEdges() as object[];
                if (es != null)
                    foreach (var e in es)
                        if (e is IEdge ed) outEdges.Add(ed);
            }
            return outEdges;
        }

        // Collect edges belonging to faces created by `featureName`, optionally filtered by
        // edgeType ("circle" | "line" | "") and optionally restricted to edges shared with `onFaceIndex`.
        private List<IEdge> CollectFeatureEdges(IModelDoc2 modelDoc, string featureName, string edgeTypeFilter = "", int onFaceIndex = -1)
        {
            var result = new List<IEdge>();
            var feat = FindFeatureByName(modelDoc, featureName, null);
            if (feat == null) return result;

            HashSet<string> allowedFaceKeys = null;
            if (onFaceIndex >= 0)
            {
                var allFaces = CollectSolidFaces(modelDoc);
                if (onFaceIndex < allFaces.Count)
                {
                    allowedFaceKeys = new HashSet<string>();
                    object[] fes = allFaces[onFaceIndex].GetEdges() as object[];
                    if (fes != null)
                        foreach (var e in fes)
                            if (e is IEdge ed)
                                allowedFaceKeys.Add(BuildEdgeJson(ed, -1).ToString(Newtonsoft.Json.Formatting.None));
                }
            }

            var seenKeys = new HashSet<string>();
            object[] featFaces = feat.GetFaces() as object[];
            if (featFaces == null) return result;

            string filter = (edgeTypeFilter ?? "").Trim().ToLowerInvariant();
            foreach (var fo in featFaces)
            {
                var f = fo as IFace2;
                if (f == null) continue;
                object[] es = f.GetEdges() as object[];
                if (es == null) continue;
                foreach (var eo in es)
                {
                    var ed = eo as IEdge;
                    if (ed == null) continue;

                    if (filter == "circle" || filter == "line")
                    {
                        var curve = ed.IGetCurve();
                        if (curve == null) continue;
                        if (filter == "circle" && !curve.IsCircle()) continue;
                        if (filter == "line" && !curve.IsLine()) continue;
                    }

                    string key = BuildEdgeJson(ed, -1).ToString(Newtonsoft.Json.Formatting.None);
                    if (allowedFaceKeys != null && !allowedFaceKeys.Contains(key)) continue;
                    if (!seenKeys.Add(key)) continue;
                    result.Add(ed);
                }
            }
            return result;
        }

        // =========================================================================
        // Tool: shell_feature
        // =========================================================================
        public ExecutionResponse ShellFeature(ToolRequest request)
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
                double? thickness = p?.Value<double?>("thickness");
                if (thickness == null || thickness.Value <= 0)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "MISSING_PARAMETER", "thickness (> 0 meters) is required.");

                bool outward = p?.Value<bool?>("outward") ?? false;

                var faceIndices = new List<int>();
                var rawFaces = p?["face_indices"];
                if (rawFaces != null)
                {
                    JArray arr = rawFaces as JArray;
                    if (arr == null && rawFaces.Type == JTokenType.String)
                    {
                        string s = rawFaces.Value<string>();
                        if (!string.IsNullOrWhiteSpace(s) && s.Trim() != "[]")
                            arr = JArray.Parse(s);
                    }
                    if (arr != null)
                        foreach (var tok in arr) faceIndices.Add(tok.Value<int>());
                }

                var modelDoc = _solidWorks.IActiveDoc2 as IModelDoc2;
                if (modelDoc == null)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "NO_ACTIVE_DOCUMENT", "No active document found in SolidWorks.");

                if (modelDoc.SketchManager.ActiveSketch != null)
                    modelDoc.SketchManager.InsertSketch(true);

                string lastBefore = LastFeatureName(modelDoc);
                modelDoc.ClearSelection2(true);

                if (faceIndices.Count > 0)
                {
                    var allFaces = CollectSolidFaces(modelDoc);
                    var selData = (modelDoc.SelectionManager as ISelectionMgr)?.CreateSelectData();
                    if (selData != null) selData.Mark = 1;
                    for (int i = 0; i < faceIndices.Count; i++)
                    {
                        int fi = faceIndices[i];
                        if (fi < 0 || fi >= allFaces.Count)
                            return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                                "FACE_NOT_FOUND", $"Face index {fi} out of range (part has {allFaces.Count} faces).");
                        var ent = allFaces[fi] as IEntity;
                        if (ent == null || !ent.Select4(i > 0, selData))
                            return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                                "FACE_SELECT_FAILED", $"Failed to select face index {fi}.");
                    }
                }

                modelDoc.InsertFeatureShell(thickness.Value, outward);
                modelDoc.EditRebuild3();

                string lastAfter = LastFeatureName(modelDoc);
                if (lastAfter == lastBefore)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "SHELL_FAILED",
                        $"InsertFeatureShell created no feature (thickness={thickness.Value} m, outward={outward}, removed_faces={faceIndices.Count}). Check thickness is smaller than the minimum feature radius/wall.");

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
                        Features = new List<string> { lastAfter },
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
                return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(), "SHELL_ERROR", ex.Message);
            }
        }

        // =========================================================================
        // Tool: draft_feature
        // =========================================================================
        public ExecutionResponse DraftFeature(ToolRequest request)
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
                double? angleDeg = p?.Value<double?>("angle");
                if (angleDeg == null || angleDeg.Value <= 0 || angleDeg.Value >= 90)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "MISSING_PARAMETER", "angle (DEGREES, 0 < angle < 90) is required.");

                int neutralFaceIndex = p?.Value<int?>("neutral_face_index") ?? -1;
                string neutralPlane = p?.Value<string>("neutral_plane") ?? "";
                bool flip = p?.Value<bool?>("flip") ?? false;
                bool stepDraft = p?.Value<bool?>("step_draft") ?? false;

                var faceIndices = new List<int>();
                var rawFaces = p?["face_indices"];
                if (rawFaces != null)
                {
                    JArray arr = rawFaces as JArray;
                    if (arr == null && rawFaces.Type == JTokenType.String)
                    {
                        string s = rawFaces.Value<string>();
                        if (!string.IsNullOrWhiteSpace(s)) arr = JArray.Parse(s);
                    }
                    if (arr != null)
                        foreach (var tok in arr) faceIndices.Add(tok.Value<int>());
                }
                if (faceIndices.Count == 0)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "MISSING_PARAMETER", "face_indices (non-empty JSON array of face indices to draft) is required.");

                if (neutralFaceIndex < 0 && string.IsNullOrWhiteSpace(neutralPlane))
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "MISSING_PARAMETER", "Provide neutral_face_index (>= 0) or neutral_plane (e.g. 'Top Plane').");

                var modelDoc = _solidWorks.IActiveDoc2 as IModelDoc2;
                if (modelDoc == null)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "NO_ACTIVE_DOCUMENT", "No active document found in SolidWorks.");

                if (modelDoc.SketchManager.ActiveSketch != null)
                    modelDoc.SketchManager.InsertSketch(true);

                var allFaces = CollectSolidFaces(modelDoc);
                var selMgr = modelDoc.SelectionManager as ISelectionMgr;
                modelDoc.ClearSelection2(true);

                // Mark 1: Neutral plane or face
                if (neutralFaceIndex >= 0)
                {
                    if (neutralFaceIndex >= allFaces.Count)
                        return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                            "FACE_NOT_FOUND", $"neutral_face_index {neutralFaceIndex} out of range (part has {allFaces.Count} faces).");
                    var nData = selMgr?.CreateSelectData();
                    if (nData != null) nData.Mark = 1;
                    var nEnt = allFaces[neutralFaceIndex] as IEntity;
                    if (nEnt == null || !nEnt.Select4(false, nData))
                        return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                            "FACE_SELECT_FAILED", $"Failed to select neutral face {neutralFaceIndex}.");
                }
                else
                {
                    if (!SelectPlaneFlexible(modelDoc, neutralPlane, false, 1))
                        return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                            "PLANE_NOT_FOUND", $"Neutral plane '{neutralPlane}' not found.");
                }

                // Mark 2: Faces to draft
                var fData = selMgr?.CreateSelectData();
                if (fData != null) fData.Mark = 2;
                foreach (int fi in faceIndices)
                {
                    if (fi < 0 || fi >= allFaces.Count)
                        return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                            "FACE_NOT_FOUND", $"Face index {fi} out of range (part has {allFaces.Count} faces).");
                    var ent = allFaces[fi] as IEntity;
                    if (ent == null || !ent.Select4(true, fData))
                        return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                            "FACE_SELECT_FAILED", $"Failed to select draft face {fi}.");
                }

                double angleRad = angleDeg.Value * Math.PI / 180.0;
                var feat = modelDoc.FeatureManager.InsertMultiFaceDraft(
                    angleRad, flip, false, 0, stepDraft, false) as IFeature;
                modelDoc.EditRebuild3();

                if (feat == null)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "DRAFT_FAILED",
                        $"InsertMultiFaceDraft returned null (angle={angleDeg.Value} deg, flip={flip}, faces={faceIndices.Count}). Ensure the draft faces are adjacent/perpendicular to the neutral plane/face.");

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
                return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(), "DRAFT_ERROR", ex.Message);
            }
        }

        // =========================================================================
        // Tool: thread_feature (Physical 3D helical thread via swFmSweepThread = 87)
        // =========================================================================
        public ExecutionResponse ThreadFeature(ToolRequest request)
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
                int? edgeIndex = p?.Value<int?>("edge_index");
                if (edgeIndex == null || edgeIndex.Value < 0)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "MISSING_PARAMETER", "edge_index (>= 0, circular starting edge from analyze_model(edges)) is required.");

                string threadType = p?.Value<string>("thread_type") ?? "Metric Die";
                string size = p?.Value<string>("size") ?? "";
                if (string.IsNullOrWhiteSpace(size))
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "MISSING_PARAMETER", "size is required (e.g. 'M12x1.75', 'M10x1.5').");

                string endCondStr = (p?.Value<string>("end_condition") ?? "blind").ToLowerInvariant();
                int endCondCode = endCondStr == "revolutions" ? 1 : 0; // swThreadEndCondition_Blind=0, Revolutions=1
                double depth = p?.Value<double?>("depth") ?? 0.015;
                double revolutions = p?.Value<double?>("revolutions") ?? 5.0;
                string methodStr = (p?.Value<string>("method") ?? "cut").ToLowerInvariant();
                int methodCode = methodStr == "extrude" ? 1 : 0; // swThreadMethod_Cut=0, Extrude=1
                bool rightHanded = p?.Value<bool?>("right_handed") ?? true;
                double offset = p?.Value<double?>("offset") ?? 0.0;
                bool reverseOffset = p?.Value<bool?>("reverse_offset") ?? false;
                bool reverse = p?.Value<bool?>("reverse") ?? false;
                bool trimStart = p?.Value<bool?>("trim_start") ?? true;
                bool trimEnd = p?.Value<bool?>("trim_end") ?? true;

                var modelDoc = _solidWorks.IActiveDoc2 as IModelDoc2;
                if (modelDoc == null)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "NO_ACTIVE_DOCUMENT", "No active document found in SolidWorks.");

                if (modelDoc.SketchManager.ActiveSketch != null)
                    modelDoc.SketchManager.InsertSketch(true);

                var allEdges = CollectSolidEdges(modelDoc);
                if (edgeIndex.Value >= allEdges.Count)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "EDGE_NOT_FOUND", $"edge_index {edgeIndex.Value} out of range (part has {allEdges.Count} edges).");

                var targetEdge = allEdges[edgeIndex.Value];
                modelDoc.ClearSelection2(true);
                (targetEdge as IEntity)?.Select4(false, null);

                // swFeatureNameID_e.swFmSweepThread = 87
                var threadData = modelDoc.FeatureManager.CreateDefinition(87) as IThreadFeatureData;
                if (threadData == null)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "THREAD_INIT_FAILED", "CreateDefinition(swFmSweepThread) returned null.");

                threadData.InitializeThreadData();
                threadData.Edge = targetEdge as Edge;
                threadData.Type = threadType;
                threadData.Size = size;
                threadData.ThreadMethod = methodCode;
                threadData.RightHanded = rightHanded;
                threadData.ReverseDirection = reverse;
                threadData.EndCondition = endCondCode;
                if (endCondCode == 1)
                    threadData.Revolutions = revolutions;
                else
                    threadData.BlindDepth = depth;
                if (offset > 0)
                {
                    threadData.Offset = true;
                    threadData.OffsetDistance = offset;
                    threadData.ReverseOffset = reverseOffset;
                }
                threadData.TrimStartFace = trimStart;
                threadData.TrimEndFace = trimEnd;

                var feat = modelDoc.FeatureManager.CreateFeature(threadData) as IFeature;
                modelDoc.EditRebuild3();

                if (feat == null)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "THREAD_FAILED",
                        $"CreateFeature(Thread) returned null for type='{threadType}', size='{size}', method='{methodStr}', edge={edgeIndex.Value}. Check thread profile exists and diameter matches the edge.");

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
                return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(), "THREAD_ERROR", ex.Message);
            }
        }

        // Helper: select one or more solid bodies with the given selection mark (used by body_pattern).
        // Priority: explicit body_indices -> match body.Name == seedFeatureName -> bodies[0] (newest body in SW).
        private bool SelectSolidBodiesForPattern(IModelDoc2 modelDoc, string bodyIndicesJson, int mark, out string err, string seedFeatureName = "")
        {
            err = null;
            var partDoc = modelDoc as IPartDoc;
            if (partDoc == null) { err = "Active document is not a part."; return false; }

            var bodies = partDoc.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[];
            if (bodies == null || bodies.Length == 0) { err = "No solid bodies found in part."; return false; }

            var indices = new List<int>();
            if (!string.IsNullOrWhiteSpace(bodyIndicesJson) && bodyIndicesJson.Trim() != "[]")
            {
                try
                {
                    var arr = JArray.Parse(bodyIndicesJson);
                    foreach (var t in arr) indices.Add(t.Value<int>());
                }
                catch (Exception ex) { err = $"Invalid body_indices JSON: {ex.Message}"; return false; }
            }
            else if (!string.IsNullOrWhiteSpace(seedFeatureName))
            {
                for (int i = 0; i < bodies.Length; i++)
                {
                    var b = bodies[i] as IBody2;
                    if (b != null && string.Equals(b.Name, seedFeatureName, StringComparison.OrdinalIgnoreCase))
                    {
                        indices.Add(i);
                        break;
                    }
                }
                if (indices.Count == 0)
                    indices.Add(0); // fallback: newest body
            }
            else
            {
                // SolidWorks GetBodies2 returns the newest created solid body at index 0
                indices.Add(0);
            }

            var selMgr = modelDoc.SelectionManager as ISelectionMgr;
            var selData = selMgr?.CreateSelectData();
            if (selData != null) selData.Mark = mark;

            for (int i = 0; i < indices.Count; i++)
            {
                int bi = indices[i];
                if (bi < 0) bi = bodies.Length + bi;
                if (bi < 0 || bi >= bodies.Length)
                {
                    err = $"body_index {indices[i]} out of range (part has {bodies.Length} solid bodies).";
                    return false;
                }
                var body = bodies[bi] as IBody2;
                if (body == null || !body.Select2(i > 0, selData as SelectData))
                {
                    err = $"Failed to select solid body {bi}.";
                    return false;
                }
            }
            return true;
        }

        // =========================================================================
        // Tool: thicken_surface (Boss/Cut Thicken on a swSheetBody surface)
        // =========================================================================
        public ExecutionResponse ThickenSurface(ToolRequest request)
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
                double? thickness = p?.Value<double?>("thickness");
                if (thickness == null || thickness.Value <= 0)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "MISSING_PARAMETER", "thickness (> 0 meters) is required.");

                string operation = (p?.Value<string>("operation") ?? "boss").ToLowerInvariant();
                string sideStr = (p?.Value<string>("side") ?? "both").ToLowerInvariant();
                int sideCode = sideStr == "side1" ? 0 : (sideStr == "side2" ? 1 : 2); // 2 = both sides
                bool splitBoth = p?.Value<bool?>("split_both") ?? true;
                bool merge = p?.Value<bool?>("merge") ?? true;
                bool fillVolume = p?.Value<bool?>("fill_volume") ?? false;
                int surfaceIndex = p?.Value<int?>("surface_body_index") ?? -1;
                string surfaceName = p?.Value<string>("surface_body_name") ?? "";

                var modelDoc = _solidWorks.IActiveDoc2 as IModelDoc2;
                var partDoc = modelDoc as IPartDoc;
                if (partDoc == null)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "NO_ACTIVE_DOCUMENT", "No active part document found in SolidWorks.");

                if (modelDoc.SketchManager.ActiveSketch != null)
                    modelDoc.SketchManager.InsertSketch(true);

                var surfs = partDoc.GetBodies2((int)swBodyType_e.swSheetBody, true) as object[];
                if (surfs == null || surfs.Length == 0)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "NO_SURFACE_BODY", "No surface (sheet) bodies found. Create a surface_loft first.");

                IBody2 targetBody = null;
                if (!string.IsNullOrWhiteSpace(surfaceName))
                {
                    foreach (var s in surfs)
                    {
                        var sb = s as IBody2;
                        if (sb != null && string.Equals(sb.Name, surfaceName, StringComparison.OrdinalIgnoreCase))
                        { targetBody = sb; break; }
                    }
                    if (targetBody == null)
                        return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                            "SURFACE_NOT_FOUND", $"Surface body '{surfaceName}' not found.");
                }
                else
                {
                    int idx = surfaceIndex < 0 ? surfs.Length + surfaceIndex : surfaceIndex;
                    if (idx < 0 || idx >= surfs.Length)
                        return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                            "SURFACE_NOT_FOUND", $"surface_body_index {surfaceIndex} out of range (part has {surfs.Length} surface bodies).");
                    targetBody = surfs[idx] as IBody2;
                }

                modelDoc.ClearSelection2(true);
                var selData = (modelDoc.SelectionManager as ISelectionMgr)?.CreateSelectData();
                if (selData != null) selData.Mark = 1;
                bool sel = targetBody != null && targetBody.Select2(false, selData as SelectData);
                if (!sel && targetBody != null)
                    sel = modelDoc.Extension.SelectByID2(targetBody.Name, "SURFACEBODY", 0, 0, 0, false, 1, null, 0);
                if (!sel)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "SURFACE_SELECT_FAILED", "Failed to select surface body for thickening.");

                // In SW BothSides (2), thickness is applied on EACH side; split_both=true makes `thickness` the TOTAL wall thickness.
                double apiThick = (sideCode == 2 && splitBoth) ? (thickness.Value / 2.0) : thickness.Value;

                IFeature feat = operation == "cut"
                    ? modelDoc.FeatureManager.FeatureCutThicken(apiThick, sideCode, 0, fillVolume, true, true) as IFeature
                    : modelDoc.FeatureManager.FeatureBossThicken(apiThick, sideCode, 0, fillVolume, merge, true, true) as IFeature;
                modelDoc.EditRebuild3();

                if (feat == null)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "THICKEN_FAILED", $"Thicken ({operation}) returned null for thickness={thickness.Value}m, side={sideStr}, merge={merge}.");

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
                return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(), "THICKEN_ERROR", ex.Message);
            }
        }

        // =========================================================================
        // Tool: helix_curve (3D Helix / Spiral curve from a circular sketch)
        // =========================================================================
        public ExecutionResponse HelixCurve(ToolRequest request)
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
                string sketchName = p?.Value<string>("sketch_name") ?? "";
                string definedBy = (p?.Value<string>("defined_by") ?? "pitch_rev").ToLowerInvariant();
                int defCode = definedBy == "height_rev" ? 1
                    : definedBy == "height_pitch" ? 2
                    : definedBy == "spiral" ? 3
                    : 0; // pitch_rev = 0
                double pitch = p?.Value<double?>("pitch") ?? 0.01;
                double revolutions = p?.Value<double?>("revolutions") ?? 5.0;
                double height = p?.Value<double?>("height") ?? 0.05;
                double startAngleDeg = p?.Value<double?>("start_angle_deg") ?? 0.0;
                bool clockwise = p?.Value<bool?>("clockwise") ?? true;
                bool reverse = p?.Value<bool?>("reverse") ?? false;
                double taperAngleDeg = p?.Value<double?>("taper_angle_deg") ?? 0.0;
                bool taperOutward = p?.Value<bool?>("taper_outward") ?? false;

                var modelDoc = _solidWorks.IActiveDoc2 as IModelDoc2;
                if (modelDoc == null)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "NO_ACTIVE_DOCUMENT", "No active document found in SolidWorks.");

                string activeSk = (modelDoc.SketchManager.ActiveSketch as IFeature)?.Name;
                if (modelDoc.SketchManager.ActiveSketch != null)
                    modelDoc.SketchManager.InsertSketch(true);

                string skToUse = !string.IsNullOrWhiteSpace(sketchName) ? sketchName : activeSk;
                if (string.IsNullOrWhiteSpace(skToUse))
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "MISSING_PARAMETER", "Provide sketch_name (a sketch containing a single circle) or leave that sketch active.");

                string lastBefore = LastFeatureName(modelDoc);
                modelDoc.ClearSelection2(true);
                if (!modelDoc.Extension.SelectByID2(skToUse, "SKETCH", 0, 0, 0, false, 0, null, 0))
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "SKETCH_NOT_FOUND", $"Sketch '{skToUse}' not found.");

                bool tapered = Math.Abs(taperAngleDeg) > 1e-6;
                modelDoc.InsertHelix(
                    reverse, clockwise, tapered, taperOutward,
                    defCode, height, pitch, revolutions,
                    taperAngleDeg * Math.PI / 180.0,
                    startAngleDeg * Math.PI / 180.0);
                modelDoc.EditRebuild3();

                string lastAfter = LastFeatureName(modelDoc);
                if (lastAfter == lastBefore)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "HELIX_FAILED", $"InsertHelix created no feature from sketch '{skToUse}'. Ensure the sketch contains a single circle and valid pitch/height/revolutions.");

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
                        Features = new List<string> { lastAfter },
                        Dimensions = new List<string>()
                    },
                    ResultGeometry = new Dictionary<string, object>
                    {
                        ["feature_name"] = lastAfter,
                        ["defined_by"] = definedBy,
                        ["pitch"] = pitch,
                        ["revolutions"] = revolutions,
                        ["height"] = height
                    },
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
                return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(), "HELIX_ERROR", ex.Message);
            }
        }

        // =========================================================================
        // Tool: combine_bodies (Boolean add / subtract / common on solid bodies)
        // =========================================================================
        public ExecutionResponse CombineBodies(ToolRequest request)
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
                string opStr = (p?.Value<string>("operation") ?? "add").ToLowerInvariant();
                int opCode = opStr == "subtract" ? 15902 : (opStr == "common" ? 15901 : 15903); // SWBODYADD=15903, CUT=15902, INTERSECT=15901
                int mainBodyIndex = p?.Value<int?>("main_body_index") ?? 0;

                var bodyIndices = new List<int>();
                var rawBodies = p?["body_indices"];
                if (rawBodies != null)
                {
                    JArray arr = rawBodies as JArray;
                    if (arr == null && rawBodies.Type == JTokenType.String)
                    {
                        string s = rawBodies.Value<string>();
                        if (!string.IsNullOrWhiteSpace(s) && s.Trim() != "[]") arr = JArray.Parse(s);
                    }
                    if (arr != null)
                        foreach (var tok in arr) bodyIndices.Add(tok.Value<int>());
                }

                var modelDoc = _solidWorks.IActiveDoc2 as IModelDoc2;
                var partDoc = modelDoc as IPartDoc;
                if (partDoc == null)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "NO_ACTIVE_DOCUMENT", "No active part document found in SolidWorks.");

                if (modelDoc.SketchManager.ActiveSketch != null)
                    modelDoc.SketchManager.InsertSketch(true);

                var bodies = partDoc.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[];
                if (bodies == null || bodies.Length < 2)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "INSUFFICIENT_BODIES", $"combine_bodies requires at least 2 solid bodies (found {bodies?.Length ?? 0}).");

                modelDoc.ClearSelection2(true);
                var selMgr = modelDoc.SelectionManager as ISelectionMgr;
                IFeature feat = null;

                if (opCode == 15902) // subtract
                {
                    int mi = mainBodyIndex < 0 ? bodies.Length + mainBodyIndex : mainBodyIndex;
                    if (mi < 0 || mi >= bodies.Length)
                        return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                            "BODY_NOT_FOUND", $"main_body_index {mainBodyIndex} out of range (part has {bodies.Length} bodies).");
                    var mainBody = bodies[mi] as IBody2;
                    var tools = new List<IBody2>();
                    if (bodyIndices.Count == 0)
                    {
                        for (int i = 0; i < bodies.Length; i++)
                            if (i != mi && bodies[i] is IBody2 tb) tools.Add(tb);
                    }
                    else
                    {
                        foreach (int biRaw in bodyIndices)
                        {
                            int bi = biRaw < 0 ? bodies.Length + biRaw : biRaw;
                            if (bi < 0 || bi >= bodies.Length || bi == mi) continue;
                            if (bodies[bi] is IBody2 tb) tools.Add(tb);
                        }
                    }
                    if (tools.Count == 0)
                        return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                            "MISSING_PARAMETER", "No tool bodies selected to subtract.");

                    // SolidWorks COM API: MainBody = Mark 1, ToolBodies = Mark 2, then InsertCombineFeature(opCode, null, null)
                    var sdMain = selMgr?.CreateSelectData();
                    if (sdMain != null) sdMain.Mark = 1;
                    mainBody?.Select2(false, sdMain as SelectData);

                    var sdTool = selMgr?.CreateSelectData();
                    if (sdTool != null) sdTool.Mark = 2;
                    foreach (var tb in tools)
                        tb.Select2(true, sdTool as SelectData);

                    feat = modelDoc.FeatureManager.InsertCombineFeature(opCode, null, null) as IFeature;
                    if (feat == null)
                    {
                        var wrappers = new DispatchWrapper[tools.Count];
                        for (int i = 0; i < tools.Count; i++) wrappers[i] = new DispatchWrapper(tools[i]);
                        feat = modelDoc.FeatureManager.InsertCombineFeature(opCode, mainBody as Body2, wrappers) as IFeature;
                    }
                }
                else // add (15903) or common (15901)
                {
                    var targets = new List<IBody2>();
                    if (bodyIndices.Count == 0)
                    {
                        foreach (var b in bodies)
                            if (b is IBody2 tb) targets.Add(tb);
                    }
                    else
                    {
                        foreach (int biRaw in bodyIndices)
                        {
                            int bi = biRaw < 0 ? bodies.Length + biRaw : biRaw;
                            if (bi < 0 || bi >= bodies.Length)
                                return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                                    "BODY_NOT_FOUND", $"body_index {biRaw} out of range (part has {bodies.Length} bodies).");
                            if (bodies[bi] is IBody2 tb) targets.Add(tb);
                        }
                    }
                    if (targets.Count < 2)
                        return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                            "INSUFFICIENT_BODIES", "Need at least 2 bodies for add/common.");

                    // SolidWorks COM API: select all target bodies with Mark = 2, then InsertCombineFeature(opCode, null, null)
                    var sd = selMgr?.CreateSelectData();
                    if (sd != null) sd.Mark = 2;
                    for (int i = 0; i < targets.Count; i++)
                        targets[i].Select2(i > 0, sd as SelectData);

                    feat = modelDoc.FeatureManager.InsertCombineFeature(opCode, null, null) as IFeature;
                    if (feat == null)
                    {
                        var wrappers = new DispatchWrapper[targets.Count];
                        for (int i = 0; i < targets.Count; i++) wrappers[i] = new DispatchWrapper(targets[i]);
                        feat = modelDoc.FeatureManager.InsertCombineFeature(opCode, null, wrappers) as IFeature;
                    }
                }

                modelDoc.EditRebuild3();

                if (feat == null)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "COMBINE_FAILED", $"InsertCombineFeature({opStr}) returned null. Ensure bodies intersect/overlap cleanly.");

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
                return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(), "COMBINE_ERROR", ex.Message);
            }
        }
    }
}
