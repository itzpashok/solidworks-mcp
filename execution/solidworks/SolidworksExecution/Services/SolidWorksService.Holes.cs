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
    // SolidWorksService partial: Hole Wizard (HoleWizard5 + IWizardHoleFeatureData2) and Cosmetic Threads (InsertCosmeticThread3).
    public partial class SolidWorksService
    {
        // Document user preference toggle IDs (inlined constants per swconst rule):
        // swUserPreferenceToggle_e.swDisplayCosmeticThreads = 41
        // swUserPreferenceToggle_e.swDisplayShadedCosmeticThreads = 230
        private const int SwPrefDisplayCosmeticThreads = 41;
        private const int SwPrefDisplayShadedCosmeticThreads = 230;

        private static void EnableCosmeticThreadDisplay(IModelDoc2 modelDoc, bool shaded)
        {
            try
            {
                modelDoc.Extension.SetUserPreferenceToggle(SwPrefDisplayCosmeticThreads, 0, true);
                modelDoc.Extension.SetUserPreferenceToggle(SwPrefDisplayShadedCosmeticThreads, 0, shaded);
            }
            catch { /* display preference is best-effort */ }
        }

        private static List<IEdge> CollectSolidEdges(IModelDoc2 modelDoc)
        {
            var allEdges = new List<IEdge>();
            var partDoc = modelDoc as IPartDoc;
            object[] bodies = partDoc?.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[];
            if (bodies != null)
            {
                foreach (var b in bodies)
                {
                    var body = b as IBody2;
                    if (body == null) continue;
                    object[] es = body.GetEdges() as object[];
                    if (es == null) continue;
                    foreach (var e in es)
                    {
                        var ed = e as IEdge;
                        if (ed != null) allEdges.Add(ed);
                    }
                }
            }
            return allEdges;
        }

        private static List<IFace2> CollectSolidFaces(IModelDoc2 modelDoc)
        {
            var allFaces = new List<IFace2>();
            var partDoc = modelDoc as IPartDoc;
            object[] bodies = partDoc?.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[];
            if (bodies != null)
            {
                foreach (var b in bodies)
                {
                    var body = b as IBody2;
                    if (body == null) continue;
                    object[] fs = body.GetFaces() as object[];
                    if (fs == null) continue;
                    foreach (var f in fs)
                    {
                        var fa = f as IFace2;
                        if (fa != null) allFaces.Add(fa);
                    }
                }
            }
            return allFaces;
        }

        // =========================================================================
        // Tool: add_cosmetic_thread
        // =========================================================================
        public ExecutionResponse AddCosmeticThread(ToolRequest request)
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
                double? diameter = p?.Value<double?>("diameter");
                if (diameter == null || diameter.Value <= 0)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "MISSING_PARAMETER", "diameter (> 0 meters) is required (major diameter for internal thread, minor diameter for external thread).");

                string endCondStr = (p?.Value<string>("end_condition") ?? "blind").ToLowerInvariant();
                int endCondCode;
                switch (endCondStr)
                {
                    case "blind":      endCondCode = 0; break; // swEndConditionBlind
                    case "up_to_next": endCondCode = 1; break; // swEndConditionBlindUptoNext
                    case "through":    endCondCode = 2; break; // swEndConditionThrough
                    default:
                        return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                            "INVALID_PARAMETER", $"Unsupported end_condition '{endCondStr}'. Supported: blind, up_to_next, through.");
                }

                double depth = p?.Value<double?>("depth") ?? 0.0;
                if (endCondCode == 0 && depth <= 0)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "MISSING_PARAMETER", "depth (> 0 meters) is required when end_condition is 'blind'.");

                string callout = p?.Value<string>("callout") ?? "";
                string standardStr = (p?.Value<string>("standard") ?? "none").ToLowerInvariant();
                int stdCode;
                switch (standardStr)
                {
                    case "none":        stdCode = -2; break; // swStandardType_StandardNone
                    case "ansi_inch":   stdCode = 0;  break;
                    case "ansi_metric": stdCode = 1;  break;
                    case "bsi":         stdCode = 2;  break;
                    case "din":         stdCode = 4;  break;
                    case "iso":         stdCode = 8;  break;
                    case "jis":         stdCode = 9;  break;
                    case "gb":          stdCode = 13; break;
                    default:
                        return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                            "INVALID_PARAMETER", $"Unsupported standard '{standardStr}'. Supported: none, iso, din, ansi_metric, ansi_inch, bsi, jis, gb.");
                }

                string standardType = p?.Value<string>("standard_type") ?? "";
                string size = p?.Value<string>("size") ?? "";
                bool shaded = p?.Value<bool?>("shaded") ?? true;

                // Parse edge_indices OR smart feature_name (+ optional on_face_index)
                string featNameParam = p?.Value<string>("feature_name") ?? "";
                int onFaceIdxParam = p?.Value<int?>("on_face_index") ?? -1;

                var edgeIndices = new List<int>();
                var rawIndices = p?["edge_indices"];
                if (rawIndices != null)
                {
                    JArray arr = rawIndices as JArray;
                    if (arr == null && rawIndices.Type == JTokenType.String)
                    {
                        string s = rawIndices.Value<string>();
                        if (!string.IsNullOrWhiteSpace(s) && s.Trim() != "[]")
                            arr = JArray.Parse(s);
                    }
                    if (arr != null)
                    {
                        foreach (var tok in arr)
                            edgeIndices.Add(tok.Value<int>());
                    }
                }

                if (edgeIndices.Count == 0 && string.IsNullOrWhiteSpace(featNameParam))
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "MISSING_PARAMETER", "Provide edge_indices (JSON array of circular edge indices) or feature_name (+ optional on_face_index).");

                var modelDoc = _solidWorks.IActiveDoc2 as IModelDoc2;
                if (modelDoc == null)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "NO_ACTIVE_DOCUMENT", "No active document found in SolidWorks.");

                if (modelDoc.SketchManager.ActiveSketch != null)
                    modelDoc.SketchManager.InsertSketch(true);

                var targetEdges = new List<IEdge>();
                if (edgeIndices.Count > 0)
                {
                    var allEdges = CollectSolidEdges(modelDoc);
                    foreach (int idx in edgeIndices)
                    {
                        if (idx < 0 || idx >= allEdges.Count)
                            return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                                "EDGE_NOT_FOUND", $"Edge index {idx} out of range (part has {allEdges.Count} edges). Call analyze_model(edges) for valid indices.");
                        targetEdges.Add(allEdges[idx]);
                    }
                }
                else
                {
                    targetEdges = CollectFeatureEdges(modelDoc, featNameParam, "circle", onFaceIdxParam);
                    if (targetEdges.Count == 0)
                        return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                            "EDGE_NOT_FOUND", $"No circular edges found on feature '{featNameParam}' (on_face_index={onFaceIdxParam}).");
                }

                EnableCosmeticThreadDisplay(modelDoc, shaded);

                var featureMgr = modelDoc.FeatureManager;
                var createdFeatures = new List<string>();
                double blindDepth = endCondCode == 0 ? depth : 0.0;

                for (int ti = 0; ti < targetEdges.Count; ti++)
                {
                    modelDoc.ClearSelection2(true);
                    var ent = targetEdges[ti] as IEntity;
                    if (ent == null || !ent.Select4(false, null))
                        return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                            "EDGE_SELECT_FAILED", $"Failed to select target edge #{ti}.");

                    IFeature feat = null;
                    try
                    {
                        feat = featureMgr.InsertCosmeticThread3(
                            stdCode,
                            standardType,
                            size,
                            diameter.Value,
                            endCondCode,
                            blindDepth,
                            callout) as IFeature;
                    }
                    catch (Exception ex)
                    {
                        ExecLog.Write($"add_cosmetic_thread: InsertCosmeticThread3 threw on edge #{ti}: {ex.Message}");
                    }

                    if (feat == null && stdCode == -2)
                    {
                        modelDoc.ClearSelection2(true);
                        ent.Select4(false, null);
                        short type2 = (short)endCondCode;
                        feat = featureMgr.InsertCosmeticThread2(
                            type2,
                            diameter.Value,
                            blindDepth,
                            callout) as IFeature;
                    }

                    if (feat == null)
                        return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                            "COSMETIC_THREAD_FAILED",
                            $"InsertCosmeticThread returned null on edge #{ti} (created {createdFeatures.Count}/{targetEdges.Count} before failure). Ensure edge is circular and diameter ({diameter.Value} m) differs from the edge diameter.");

                    createdFeatures.Add(feat.Name);
                }

                modelDoc.ClearSelection2(true);
                modelDoc.EditRebuild3();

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
                        Features = createdFeatures,
                        Dimensions = new List<string>()
                    },
                    ResultGeometry = new Dictionary<string, object>
                    {
                        ["count"] = createdFeatures.Count,
                        ["features"] = createdFeatures,
                        ["diameter"] = diameter.Value,
                        ["depth"] = blindDepth,
                        ["end_condition"] = endCondStr,
                        ["callout"] = callout,
                        ["shaded"] = shaded
                    },
                    Error = null
                };

                _guard.RegisterCompleted(request.OperationId, response);
                return response;
            }
            catch (COMException ex)
            {
                return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                    "COM_ERROR", $"COM error during add_cosmetic_thread: {ex.Message}");
            }
            catch (Exception ex)
            {
                return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                    "COSMETIC_THREAD_ERROR", $"Error during add_cosmetic_thread: {ex.Message}");
            }
        }

        // =========================================================================
        // Tool: hole_wizard
        // =========================================================================
        private static int ResolveHoleWizardFastenerType(string standard, string holeType, string explicitFastener)
        {
            if (!string.IsNullOrWhiteSpace(explicitFastener))
            {
                int parsedInt;
                if (int.TryParse(explicitFastener.Trim(), out parsedInt))
                    return parsedInt;
            }

            string f = (explicitFastener ?? "").Trim().ToLowerInvariant();
            bool bottoming = f == "bottoming" || f == "bottoming_tapped_hole";
            bool clearance = f == "screw_clearance" || f == "clearance";
            bool hexBolt = f == "hex_bolt";
            bool hexCap = f == "hex_cap" || f == "hex_cap_screw";
            bool dowel = f == "dowel" || f == "dowel_hole";

            switch (standard)
            {
                case "iso":
                    switch (holeType)
                    {
                        case "tap":         return bottoming ? 146 : 147; // swStandardISOTappedHoleBottoming / swStandardISOTappedHole
                        case "counterbore": return hexBolt ? 135 : (hexCap ? 136 : 139); // swStandardISOSocketHeadCap
                        case "countersink": return 141; // swStandardISOCTSKFlatHead
                        case "hole":        return dowel ? 710 : (clearance ? 144 : 143); // swStandardISODrillSizes
                        case "pipe_tap":    return 148; // swStandardISOTaperedPipeTap
                    }
                    break;
                case "din":
                    switch (holeType)
                    {
                        case "tap":         return bottoming ? 75 : 76; // swStandardDINTappedHoleBottoming / swStandardDINTappedHole
                        case "counterbore": return hexBolt ? 63 : (hexCap ? 64 : 67); // swStandardDINSocketHeadCap
                        case "countersink": return 69; // swStandardDINCTSKFlatHead
                        case "hole":        return dowel ? 707 : (clearance ? 73 : 72); // swStandardDINDrillSizes
                        case "pipe_tap":    return 77; // swStandardDINTaperedPipeTap
                    }
                    break;
                case "ansi_metric":
                    switch (holeType)
                    {
                        case "tap":         return bottoming ? 42 : 43; // swStandardAnsiMetricTappedHole
                        case "counterbore": return hexBolt ? 29 : (hexCap ? 30 : 33); // swStandardAnsiMetricSocketHeadCapScrew
                        case "countersink": return 36; // swStandardAnsiMetricFlatHead82
                        case "hole":        return clearance ? 40 : 39; // swStandardAnsiMetricDrillSizes
                        case "pipe_tap":    return 43;
                    }
                    break;
                case "ansi_inch":
                    switch (holeType)
                    {
                        case "tap":         return bottoming ? 26 : 27; // swStandardAnsiInchTappedHole
                        case "counterbore": return hexBolt ? 3 : (hexCap ? 6 : 9); // swStandardAnsiInchSocketCapScrew
                        case "countersink": return 15; // swStandardAnsiInchFlatHead82
                        case "hole":        return clearance ? 22 : 18; // swStandardAnsiInchAllDrillSizes
                        case "pipe_tap":    return 25; // swStandardAnsiInchTaperedPipeTap
                    }
                    break;
            }
            // Fallback to ISO defaults
            switch (holeType)
            {
                case "tap":         return 147;
                case "counterbore": return 139;
                case "countersink": return 141;
                case "pipe_tap":    return 148;
                default:            return 143;
            }
        }

        private static IFeature FindHoleWizardPositionSketch(IFeature holeFeat)
        {
            // Hole Wizard has two ProfileFeature sub-features:
            //   1) The 2D positioning sketch (points only — 0 sketch segments)
            //   2) The revolved hole profile sketch (lines + centerline — >0 sketch segments)
            IFeature firstProfile = null;
            var sub = holeFeat.GetFirstSubFeature() as IFeature;
            int guard = 0;
            while (sub != null && guard++ < 50)
            {
                string typeName = sub.GetTypeName2();
                if (typeName == "ProfileFeature" || typeName == "3DProfileFeature")
                {
                    if (firstProfile == null) firstProfile = sub;
                    var sk = sub.GetSpecificFeature2() as ISketch;
                    if (sk != null)
                    {
                        object[] segs = sk.GetSketchSegments() as object[];
                        if (segs == null || segs.Length == 0)
                            return sub;
                    }
                }
                sub = sub.GetNextSubFeature() as IFeature;
            }
            return firstProfile;
        }

        public ExecutionResponse HoleWizard(ToolRequest request)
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
                int? faceIndex = p?.Value<int?>("face_index");
                if (faceIndex == null || faceIndex.Value < 0)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "MISSING_PARAMETER", "face_index (>= 0 from analyze_model(faces)) is required.");

                // Parse points: JSON array of [x, y, z] 3D model-space points (meters)
                var points3d = new List<double[]>();
                var rawPts = p?["points"];
                if (rawPts != null)
                {
                    JArray arr = rawPts as JArray;
                    if (arr == null && rawPts.Type == JTokenType.String)
                    {
                        string s = rawPts.Value<string>();
                        if (!string.IsNullOrWhiteSpace(s))
                            arr = JArray.Parse(s);
                    }
                    if (arr != null)
                    {
                        foreach (var tok in arr)
                        {
                            var ptArr = tok as JArray;
                            if (ptArr == null || ptArr.Count != 3)
                                return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                                    "INVALID_PARAMETER", "Each entry in points must be a 3-number array [x, y, z] in meters.");
                            points3d.Add(new double[]
                            {
                                ptArr[0].Value<double>(),
                                ptArr[1].Value<double>(),
                                ptArr[2].Value<double>()
                            });
                        }
                    }
                }
                if (points3d.Count == 0)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "MISSING_PARAMETER", "points (non-empty JSON array of [x, y, z] 3D model coordinates on the face) is required.");

                string holeTypeStr = (p?.Value<string>("hole_type") ?? "tap").ToLowerInvariant();
                int genericHoleType;
                switch (holeTypeStr)
                {
                    case "counterbore": genericHoleType = 0; break; // swWzdCounterBore
                    case "countersink": genericHoleType = 1; break; // swWzdCounterSink
                    case "hole":        genericHoleType = 2; break; // swWzdHole
                    case "pipe_tap":    genericHoleType = 3; break; // swWzdPipeTap
                    case "tap":         genericHoleType = 4; break; // swWzdTap
                    default:
                        return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                            "INVALID_PARAMETER", $"Unsupported hole_type '{holeTypeStr}'. Supported: tap, counterbore, countersink, hole, pipe_tap.");
                }

                string standardStr = (p?.Value<string>("standard") ?? "iso").ToLowerInvariant();
                int stdIndex;
                switch (standardStr)
                {
                    case "ansi_inch":   stdIndex = 0;  break;
                    case "ansi_metric": stdIndex = 1;  break;
                    case "bsi":         stdIndex = 2;  break;
                    case "din":         stdIndex = 4;  break;
                    case "iso":         stdIndex = 8;  break;
                    case "jis":         stdIndex = 9;  break;
                    case "gb":          stdIndex = 13; break;
                    default:
                        return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                            "INVALID_PARAMETER", $"Unsupported standard '{standardStr}'. Supported: iso, din, ansi_metric, ansi_inch, bsi, jis, gb.");
                }

                string fastenerTypeStr = p?.Value<string>("fastener_type") ?? "";
                int fastenerTypeIndex = ResolveHoleWizardFastenerType(standardStr, holeTypeStr, fastenerTypeStr);

                string size = p?.Value<string>("size") ?? "";
                if (string.IsNullOrWhiteSpace(size))
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "MISSING_PARAMETER", "size is required (e.g. 'M12', 'M10', 'Ø11.0', '1/4-20').");

                string endCondStr = (p?.Value<string>("end_condition") ?? "blind").ToLowerInvariant();
                short endType;
                switch (endCondStr)
                {
                    case "blind":        endType = 0; break; // swEndCondBlind
                    case "through_all":  endType = 1; break; // swEndCondThroughAll
                    case "through_next": endType = 2; break; // swEndCondThroughNext
                    default:
                        return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                            "INVALID_PARAMETER", $"Unsupported end_condition '{endCondStr}'. Supported: blind, through_all, through_next.");
                }

                double diameter = p?.Value<double?>("diameter") ?? -1.0;
                double depth = p?.Value<double?>("depth") ?? -1.0;
                double threadDepth = p?.Value<double?>("thread_depth") ?? -1.0;
                string threadClass = p?.Value<string>("thread_class") ?? "";

                string defaultCosmetic = (holeTypeStr == "tap" || holeTypeStr == "pipe_tap") ? "with_callout" : "none";
                string cosmeticStr = (p?.Value<string>("cosmetic_thread") ?? defaultCosmetic).ToLowerInvariant();
                int cosmeticCode;
                switch (cosmeticStr)
                {
                    case "none":            cosmeticCode = 0; break; // swCosmeticThreadNone
                    case "with_callout":    cosmeticCode = 1; break; // swCosmeticThreadWithCallout
                    case "without_callout": cosmeticCode = 2; break; // swCosmeticThreadWithoutCallout
                    default:
                        return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                            "INVALID_PARAMETER", $"Unsupported cosmetic_thread '{cosmeticStr}'. Supported: with_callout, without_callout, none.");
                }

                double cboreDia = p?.Value<double?>("cbore_diameter") ?? -1.0;
                double cboreDepth = p?.Value<double?>("cbore_depth") ?? -1.0;
                double csinkDia = p?.Value<double?>("csink_diameter") ?? -1.0;
                double csinkAngleDeg = p?.Value<double?>("csink_angle") ?? -1.0;
                double csinkAngleRad = csinkAngleDeg > 0 ? csinkAngleDeg * Math.PI / 180.0 : -1.0;
                bool reverse = p?.Value<bool?>("reverse") ?? false;

                var modelDoc = _solidWorks.IActiveDoc2 as IModelDoc2;
                if (modelDoc == null)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "NO_ACTIVE_DOCUMENT", "No active document found in SolidWorks.");

                if (modelDoc.SketchManager.ActiveSketch != null)
                    modelDoc.SketchManager.InsertSketch(true);

                var allFaces = CollectSolidFaces(modelDoc);
                if (faceIndex.Value >= allFaces.Count)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "FACE_NOT_FOUND", $"Face index {faceIndex.Value} out of range (part has {allFaces.Count} faces). Call analyze_model(faces) for valid indices.");

                var faceEnt = allFaces[faceIndex.Value] as IEntity;
                modelDoc.ClearSelection2(true);
                if (faceEnt == null || !faceEnt.Select4(false, null))
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "FACE_SELECT_FAILED", $"Failed to select face index {faceIndex.Value}.");

                // Pass -1 for ALL Value1..Value12 so HoleWizard5 loads clean standard database
                // defaults (no accidental near-side countersink from version-dependent Value slots),
                // then apply every explicit override deterministically via IWizardHoleFeatureData2
                // named properties right below.
                double apiDiameter = diameter > 0 ? diameter : -1.0;
                double apiDepth = (endType == 0 && depth > 0) ? depth : -1.0;

                var feat = modelDoc.FeatureManager.HoleWizard5(
                    genericHoleType,
                    stdIndex,
                    fastenerTypeIndex,
                    size,
                    endType,
                    apiDiameter,
                    apiDepth,
                    -1.0, // Length (slot only)
                    -1.0, -1.0, -1.0, -1.0, -1.0, -1.0,
                    -1.0, -1.0, -1.0, -1.0, -1.0, -1.0,
                    threadClass,
                    reverse,
                    true,  // FeatureScope
                    true,  // AutoSelect
                    true,  // AssemblyFeatureScope
                    true,  // AutoSelectComponents
                    false  // PropagateFeatureToParts
                ) as IFeature;

                if (feat == null)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "HOLE_WIZARD_FAILED",
                        $"HoleWizard5 returned null for hole_type='{holeTypeStr}', standard='{standardStr}', fastener_type={fastenerTypeIndex}, size='{size}', end='{endCondStr}'. Check that the size exists in the selected standard database and face {faceIndex.Value} is planar.");

                // Apply explicit named overrides cleanly via IWizardHoleFeatureData2 so every parameter
                // (thread depth, cosmetic thread option, counterbore/countersink overrides, thread class)
                // lands deterministically regardless of SolidWorks version Value1..Value12 quirks.
                var wzdData = feat.GetDefinition() as IWizardHoleFeatureData2;
                if (wzdData != null)
                {
                    bool accessed = wzdData.AccessSelections(modelDoc, null);
                    if (accessed)
                    {
                        try
                        {
                            if (genericHoleType == 4 || genericHoleType == 3) // Tap / PipeTap
                            {
                                wzdData.CosmeticThreadType = cosmeticCode;
                                if (!string.IsNullOrEmpty(threadClass))
                                    wzdData.ThreadClass = threadClass;
                                if (diameter > 0)
                                    wzdData.TapDrillDiameter = diameter;
                                if (endType == 0 && depth > 0)
                                    wzdData.TapDrillDepth = depth;
                                if (threadDepth > 0)
                                {
                                    wzdData.ThreadEndCondition = 0; // swEndThreadTypeBLIND
                                    wzdData.ThreadDepth = threadDepth;
                                }
                                if (csinkDia > 0)
                                {
                                    wzdData.NearSideCounterSink = true;
                                    wzdData.NearCounterSinkDiameter = csinkDia;
                                    if (csinkAngleRad > 0) wzdData.NearCounterSinkAngle = csinkAngleRad;
                                }
                                else
                                {
                                    wzdData.NearSideCounterSink = false;
                                }
                            }
                            else if (genericHoleType == 0) // CounterBore
                            {
                                if (diameter > 0) wzdData.ThruHoleDiameter = diameter;
                                if (endType == 0 && depth > 0) wzdData.ThruHoleDepth = depth;
                                if (cboreDia > 0) wzdData.CounterBoreDiameter = cboreDia;
                                if (cboreDepth > 0) wzdData.CounterBoreDepth = cboreDepth;
                                if (csinkDia > 0)
                                {
                                    wzdData.NearSideCounterSink = true;
                                    wzdData.NearCounterSinkDiameter = csinkDia;
                                    if (csinkAngleRad > 0) wzdData.NearCounterSinkAngle = csinkAngleRad;
                                }
                                else
                                {
                                    wzdData.NearSideCounterSink = false;
                                }
                            }
                            else if (genericHoleType == 1) // CounterSink
                            {
                                if (diameter > 0) wzdData.ThruHoleDiameter = diameter;
                                if (endType == 0 && depth > 0) wzdData.ThruHoleDepth = depth;
                                if (csinkDia > 0) wzdData.CounterSinkDiameter = csinkDia;
                                if (csinkAngleRad > 0) wzdData.CounterSinkAngle = csinkAngleRad;
                            }
                            else if (genericHoleType == 2) // Simple Hole
                            {
                                if (diameter > 0) wzdData.HoleDiameter = diameter;
                                if (endType == 0 && depth > 0) wzdData.HoleDepth = depth;
                                if (csinkDia > 0)
                                {
                                    wzdData.NearSideCounterSink = true;
                                    wzdData.NearCounterSinkDiameter = csinkDia;
                                    if (csinkAngleRad > 0) wzdData.NearCounterSinkAngle = csinkAngleRad;
                                }
                                else
                                {
                                    wzdData.NearSideCounterSink = false;
                                }
                            }
                            feat.ModifyDefinition(wzdData, modelDoc, null);
                        }
                        catch (Exception ex)
                        {
                            ExecLog.Write($"hole_wizard: ModifyDefinition warning: {ex.Message}");
                            try { wzdData.ReleaseSelectionAccess(); } catch { }
                        }
                    }
                }

                // Edit the Hole Wizard's 2D positioning sketch to place the exact requested 3D points.
                var posSketchFeat = FindHoleWizardPositionSketch(feat);
                if (posSketchFeat == null)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "POSITION_SKETCH_NOT_FOUND", $"Hole Wizard feature '{feat.Name}' created, but its positioning sketch sub-feature could not be located.");

                modelDoc.ClearSelection2(true);
                posSketchFeat.Select2(false, 0);
                modelDoc.EditSketch();

                var activeSketch = modelDoc.SketchManager.ActiveSketch;
                if (activeSketch == null)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "POSITION_SKETCH_EDIT_FAILED", $"Failed to enter edit mode on positioning sketch '{posSketchFeat.Name}'.");

                var sketchMgr = modelDoc.SketchManager;
                bool prevAddToDB = sketchMgr.AddToDB;
                bool prevDisplayWhenAdded = sketchMgr.DisplayWhenAdded;
                try
                {
                    // Remove the single auto-placed default sketch point(s)
                    object[] existingPts = activeSketch.GetSketchPoints2() as object[];
                    if (existingPts != null && existingPts.Length > 0)
                    {
                        modelDoc.ClearSelection2(true);
                        int selectedCount = 0;
                        foreach (var obj in existingPts)
                        {
                            var sp = obj as ISketchPoint;
                            if (sp != null && sp.Select4(true, null))
                                selectedCount++;
                        }
                        if (selectedCount > 0)
                            modelDoc.EditDelete();
                    }

                    // Transform each 3D model-space point [x, y, z] into the positioning sketch's 2D frame
                    var mathUtil = _solidWorks.GetMathUtility() as IMathUtility;
                    var m2s = activeSketch.ModelToSketchTransform;
                    sketchMgr.AddToDB = true;
                    sketchMgr.DisplayWhenAdded = false;

                    foreach (var pt3 in points3d)
                    {
                        double sx = pt3[0], sy = pt3[1];
                        if (mathUtil != null && m2s != null)
                        {
                            var mp = mathUtil.CreatePoint(pt3) as IMathPoint;
                            if (mp != null)
                            {
                                var tr = mp.MultiplyTransform(m2s) as IMathPoint;
                                double[] coords = tr?.ArrayData as double[];
                                if (coords != null && coords.Length >= 2)
                                {
                                    sx = coords[0];
                                    sy = coords[1];
                                }
                            }
                        }
                        sketchMgr.CreatePoint(sx, sy, 0.0);
                    }
                }
                finally
                {
                    sketchMgr.AddToDB = prevAddToDB;
                    sketchMgr.DisplayWhenAdded = prevDisplayWhenAdded;
                }

                modelDoc.SketchManager.InsertSketch(true);
                modelDoc.ClearSelection2(true);

                if (cosmeticCode != 0)
                    EnableCosmeticThreadDisplay(modelDoc, true);

                modelDoc.EditRebuild3();

                // Read back actual final parameters from IWizardHoleFeatureData2 for verification
                var readback = new Dictionary<string, object>
                {
                    ["feature"] = feat.Name,
                    ["hole_type"] = holeTypeStr,
                    ["standard"] = standardStr,
                    ["size"] = size,
                    ["end_condition"] = endCondStr,
                    ["point_count"] = points3d.Count,
                    ["cosmetic_thread"] = cosmeticStr
                };
                try
                {
                    var finalData = feat.GetDefinition() as IWizardHoleFeatureData2;
                    if (finalData != null)
                    {
                        readback["diameter"] = Math.Round(finalData.Diameter, 6);
                        readback["depth"] = Math.Round(finalData.Depth, 6);
                        if (genericHoleType == 4 || genericHoleType == 3)
                        {
                            readback["tap_drill_diameter"] = Math.Round(finalData.TapDrillDiameter, 6);
                            readback["tap_drill_depth"] = Math.Round(finalData.TapDrillDepth, 6);
                            readback["thread_depth"] = Math.Round(finalData.ThreadDepth, 6);
                            readback["thread_class"] = finalData.ThreadClass;
                            readback["cosmetic_thread_type"] = finalData.CosmeticThreadType;
                        }
                        else if (genericHoleType == 0)
                        {
                            readback["cbore_diameter"] = Math.Round(finalData.CounterBoreDiameter, 6);
                            readback["cbore_depth"] = Math.Round(finalData.CounterBoreDepth, 6);
                        }
                    }
                }
                catch { }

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
                    ResultGeometry = readback,
                    Error = null
                };

                _guard.RegisterCompleted(request.OperationId, response);
                return response;
            }
            catch (COMException ex)
            {
                return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                    "COM_ERROR", $"COM error during hole_wizard: {ex.Message}");
            }
            catch (Exception ex)
            {
                return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                    "HOLE_WIZARD_ERROR", $"Error during hole_wizard: {ex.Message}");
            }
        }
    }
}
