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
    // SolidWorksService partial: precision metrology & drawing-verification tools
    // (measure_geometry with IMeasure + RayIntersections wall thickness, and inspect_dimensions_summary).
    public partial class SolidWorksService
    {
        private static double R4(double v) => Math.Round(v, 4);
        private static double R3(double v) => Math.Round(v, 3);

        private bool SelectEntityForMeasure(
            IModelDoc2 modelDoc, string entityType, int index, string name, bool append, out string err)
        {
            err = null;
            string et = (entityType ?? "face").Trim().ToLowerInvariant();
            if (et == "face")
            {
                var faces = CollectSolidFaces(modelDoc);
                if (index < 0 || index >= faces.Count)
                {
                    err = $"face index {index} out of range (part has {faces.Count} solid faces).";
                    return false;
                }
                var ent = faces[index] as IEntity;
                if (ent == null || !ent.Select4(append, null))
                {
                    err = $"Failed to select face index {index}.";
                    return false;
                }
                return true;
            }
            if (et == "edge")
            {
                var edges = CollectSolidEdges(modelDoc);
                if (index < 0 || index >= edges.Count)
                {
                    err = $"edge index {index} out of range (part has {edges.Count} solid edges).";
                    return false;
                }
                var ent = edges[index] as IEntity;
                if (ent == null || !ent.Select4(append, null))
                {
                    err = $"Failed to select edge index {index}.";
                    return false;
                }
                return true;
            }
            if (et == "plane")
            {
                if (string.IsNullOrWhiteSpace(name))
                {
                    err = "entity_name is required when entity_type='plane'.";
                    return false;
                }
                if (!SelectPlaneFlexible(modelDoc, name, append, 0))
                {
                    err = $"Plane '{name}' not found.";
                    return false;
                }
                return true;
            }
            if (et == "axis")
            {
                if (string.IsNullOrWhiteSpace(name))
                {
                    err = "entity_name is required when entity_type='axis'.";
                    return false;
                }
                if (!modelDoc.Extension.SelectByID2(name, "AXIS", 0, 0, 0, append, 0, null, 0))
                {
                    err = $"Axis '{name}' not found.";
                    return false;
                }
                return true;
            }
            err = $"Unsupported entity_type '{entityType}'. Supported: face, edge, plane, axis.";
            return false;
        }

        // =========================================================================
        // Tool: measure_geometry (IMeasure entity ruler + RayIntersections wall thickness)
        // =========================================================================
        public ExecutionResponse MeasureGeometry(ToolRequest request)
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
                string mode = (p?.Value<string>("mode") ?? "entities").Trim().ToLowerInvariant();

                var modelDoc = _solidWorks.IActiveDoc2 as IModelDoc2;
                if (modelDoc == null)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "NO_ACTIVE_DOCUMENT", "No active document found in SolidWorks.");

                JObject resultObj;

                if (mode == "wall_thickness")
                {
                    double[] origin = ParseVec3(p?.Value<string>("origin"));
                    double[] dir = ParseVec3(p?.Value<string>("direction"));
                    if (origin == null || dir == null)
                        return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                            "MISSING_PARAMETER", "mode='wall_thickness' requires origin='[x,y,z]' and direction='[dx,dy,dz]' (meters).");

                    double dLen = Math.Sqrt(dir[0] * dir[0] + dir[1] * dir[1] + dir[2] * dir[2]);
                    if (dLen < 1e-9)
                        return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                            "INVALID_PARAMETER", "direction vector must be non-zero.");
                    double ux = dir[0] / dLen, uy = dir[1] / dLen, uz = dir[2] / dLen;

                    var partDoc = modelDoc as IPartDoc;
                    if (partDoc == null)
                        return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                            "WRONG_DOCUMENT_TYPE", "mode='wall_thickness' requires an active part document.");

                    object[] bodies = partDoc.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[];
                    if (bodies == null || bodies.Length == 0)
                        return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                            "NO_SOLID_BODY", "Part contains no solid bodies.");

                    // Start ray well behind origin (-1.0 m along direction) so it captures full through-thickness even if origin lies inside the wall!
                    bool bothDirections = p?.Value<bool?>("both_directions") ?? true;
                    double backOff = bothDirections ? 1.0 : 0.0;
                    double[] basePt = new[] { origin[0] - ux * backOff, origin[1] - uy * backOff, origin[2] - uz * backOff };
                    double[] vec = new[] { ux, uy, uz };

                    var hits = new List<Tuple<double, int, double[], double[]>>();
                    bool rayComOk = false;
                    try
                    {
                        // COM VARIANT array of IDispatch requires DispatchWrapper[] in C#
                        var bodyWrappers = new DispatchWrapper[bodies.Length];
                        for (int bi = 0; bi < bodies.Length; bi++)
                            bodyWrappers[bi] = new DispatchWrapper(bodies[bi]);

                        // swRayPtsOptsNORMALS (1) | swRayPtsOptsTOPOLS (2) | swRayPtsOptsENTRY_EXIT (4) = 7
                        int numHits = modelDoc.RayIntersections(bodyWrappers, basePt, vec, 7, 1e-6, 0.0);
                        double[] rawPts = modelDoc.GetRayIntersectionsPoints() as double[];

                        // Layout per hit when NORMALS|TOPOLS|ENTRY_EXIT: 9 doubles per hit:
                        // [bodyIdx, rayIdx, hitTypeFlags, x, y, z, nx, ny, nz]
                        if (rawPts != null && rawPts.Length >= 9)
                        {
                            int stride = 9;
                            for (int i = 0; i + stride <= rawPts.Length; i += stride)
                            {
                                int hitType = (int)Math.Round(rawPts[i + 2]);
                                double hx = rawPts[i + 3], hy = rawPts[i + 4], hz = rawPts[i + 5];
                                double nx = rawPts[i + 6], ny = rawPts[i + 7], nz = rawPts[i + 8];
                                double t = (hx - origin[0]) * ux + (hy - origin[1]) * uy + (hz - origin[2]) * uz;
                                hits.Add(Tuple.Create(t, hitType, new[] { hx, hy, hz }, new[] { nx, ny, nz }));
                            }
                        }
                        rayComOk = true;
                    }
                    catch { rayComOk = false; }

                    // Fallback: analytic Möller-Trumbore ray-triangle intersection across all solid faces (crash-proof!)
                    if (!rayComOk)
                    {
                        foreach (var b in bodies)
                        {
                            var body = b as IBody2;
                            if (body == null) continue;
                            object[] bFaces = body.GetFaces() as object[];
                            if (bFaces == null) continue;
                            foreach (var fo in bFaces)
                            {
                                var f = fo as IFace2;
                                if (f == null) continue;
                                var tris = f.GetTessTriangles(true) as float[];
                                if (tris == null || tris.Length < 9) continue;
                                for (int i = 0; i + 8 < tris.Length; i += 9)
                                {
                                    double v0x = tris[i],     v0y = tris[i + 1], v0z = tris[i + 2];
                                    double v1x = tris[i + 3], v1y = tris[i + 4], v1z = tris[i + 5];
                                    double v2x = tris[i + 6], v2y = tris[i + 7], v2z = tris[i + 8];
                                    double e1x = v1x - v0x, e1y = v1y - v0y, e1z = v1z - v0z;
                                    double e2x = v2x - v0x, e2y = v2y - v0y, e2z = v2z - v0z;
                                    double px = uy * e2z - uz * e2y;
                                    double py = uz * e2x - ux * e2z;
                                    double pz = ux * e2y - uy * e2x;
                                    double det = e1x * px + e1y * py + e1z * pz;
                                    if (Math.Abs(det) < 1e-12) continue;
                                    double invDet = 1.0 / det;
                                    double tx = origin[0] - v0x, ty = origin[1] - v0y, tz = origin[2] - v0z;
                                    double u = (tx * px + ty * py + tz * pz) * invDet;
                                    if (u < -1e-6 || u > 1.0 + 1e-6) continue;
                                    double qx = ty * e1z - tz * e1y;
                                    double qy = tz * e1x - tx * e1z;
                                    double qz = tx * e1y - ty * e1x;
                                    double v = (ux * qx + uy * qy + uz * qz) * invDet;
                                    if (v < -1e-6 || u + v > 1.0 + 1e-6) continue;
                                    double t = (e2x * qx + e2y * qy + e2z * qz) * invDet;
                                    if (!bothDirections && t < 0) continue;
                                    double hx = origin[0] + t * ux, hy = origin[1] + t * uy, hz = origin[2] + t * uz;
                                    hits.Add(Tuple.Create(t, 0, new[] { hx, hy, hz }, new[] { 0.0, 0.0, 0.0 }));
                                }
                            }
                        }
                    }

                    // Sort hits along ray and deduplicate coinciding hits (< 1e-5 m)
                    hits.Sort((a, b) => a.Item1.CompareTo(b.Item1));
                    var dedup = new List<Tuple<double, int, double[], double[]>>();
                    foreach (var h in hits)
                    {
                        if (dedup.Count == 0 || Math.Abs(h.Item1 - dedup[dedup.Count - 1].Item1) > 1e-5)
                            dedup.Add(h);
                    }

                    // Pair consecutive hits into solid segments (entry -> exit)
                    var segments = new JArray();
                    double minThickMm = double.MaxValue, maxThickMm = 0.0;
                    for (int i = 0; i + 1 < dedup.Count; i += 2)
                    {
                        var hIn = dedup[i];
                        var hOut = dedup[i + 1];
                        double thickM = hOut.Item1 - hIn.Item1;
                        if (thickM < 1e-6) continue;
                        double thickMm = thickM * 1000.0;
                        if (thickMm < minThickMm) minThickMm = thickMm;
                        if (thickMm > maxThickMm) maxThickMm = thickMm;
                        segments.Add(new JObject
                        {
                            ["thickness_m"] = R6(thickM),
                            ["thickness_mm"] = R3(thickMm),
                            ["t_in_mm"] = R3(hIn.Item1 * 1000.0),
                            ["t_out_mm"] = R3(hOut.Item1 * 1000.0),
                            ["entry"] = new JArray { R6(hIn.Item3[0]), R6(hIn.Item3[1]), R6(hIn.Item3[2]) },
                            ["exit"] = new JArray { R6(hOut.Item3[0]), R6(hOut.Item3[1]), R6(hOut.Item3[2]) }
                        });
                    }

                    resultObj = new JObject
                    {
                        ["mode"] = "wall_thickness",
                        ["origin"] = new JArray { R6(origin[0]), R6(origin[1]), R6(origin[2]) },
                        ["direction"] = new JArray { R6(ux), R6(uy), R6(uz) },
                        ["hit_count"] = dedup.Count,
                        ["segment_count"] = segments.Count,
                        ["segments"] = segments
                    };
                    if (segments.Count > 0)
                    {
                        resultObj["min_thickness_mm"] = R3(minThickMm);
                        resultObj["max_thickness_mm"] = R3(maxThickMm);
                    }
                }
                else if (mode == "entities")
                {
                    string e1Type = p?.Value<string>("entity1_type") ?? "face";
                    int e1Idx = p?.Value<int?>("entity1_index") ?? -1;
                    string e1Name = p?.Value<string>("entity1_name") ?? "";
                    string e2Type = p?.Value<string>("entity2_type") ?? "";
                    int e2Idx = p?.Value<int?>("entity2_index") ?? -1;
                    string e2Name = p?.Value<string>("entity2_name") ?? "";

                    modelDoc.ClearSelection2(true);
                    string err;
                    if (!SelectEntityForMeasure(modelDoc, e1Type, e1Idx, e1Name, false, out err))
                        return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(), "ENTITY1_SELECT_FAILED", err);

                    bool hasSecond = !string.IsNullOrWhiteSpace(e2Type) && (e2Idx >= 0 || !string.IsNullOrWhiteSpace(e2Name));
                    if (hasSecond)
                    {
                        if (!SelectEntityForMeasure(modelDoc, e2Type, e2Idx, e2Name, true, out err))
                            return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(), "ENTITY2_SELECT_FAILED", err);
                    }

                    var meas = modelDoc.Extension.CreateMeasure() as IMeasure;
                    if (meas == null)
                        return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                            "MEASURE_INIT_FAILED", "Extension.CreateMeasure() returned null.");

                    meas.ArcOption = 0; // Center-to-center for arcs/cylinders where applicable
                    bool ok = meas.Calculate(null);
                    modelDoc.ClearSelection2(true);

                    if (!ok)
                        return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                            "MEASURE_FAILED", "IMeasure.Calculate returned false for the selected entities.");

                    resultObj = new JObject
                    {
                        ["mode"] = "entities",
                        ["entity1"] = $"{e1Type}:{(e1Idx >= 0 ? e1Idx.ToString() : e1Name)}"
                    };
                    if (hasSecond)
                        resultObj["entity2"] = $"{e2Type}:{(e2Idx >= 0 ? e2Idx.ToString() : e2Name)}";

                    // Populate valid non-negative / meaningful IMeasure outputs (SW returns -1 when N/A)
                    if (meas.Distance >= 0)
                    {
                        resultObj["distance_m"] = R6(meas.Distance);
                        resultObj["distance_mm"] = R3(meas.Distance * 1000.0);
                    }
                    if (meas.NormalDistance >= 0)
                    {
                        resultObj["normal_distance_m"] = R6(meas.NormalDistance);
                        resultObj["normal_distance_mm"] = R3(meas.NormalDistance * 1000.0);
                    }
                    if (meas.CenterDistance >= 0)
                    {
                        resultObj["center_distance_m"] = R6(meas.CenterDistance);
                        resultObj["center_distance_mm"] = R3(meas.CenterDistance * 1000.0);
                    }
                    if (hasSecond)
                    {
                        resultObj["delta_mm"] = new JArray { R3(meas.DeltaX * 1000.0), R3(meas.DeltaY * 1000.0), R3(meas.DeltaZ * 1000.0) };
                        resultObj["is_parallel"] = meas.IsParallel;
                        resultObj["is_perpendicular"] = meas.IsPerpendicular;
                        resultObj["is_intersect"] = meas.IsIntersect;
                    }
                    if (meas.Angle >= 0)
                        resultObj["angle_deg"] = R4(meas.Angle * 180.0 / Math.PI);
                    if (meas.Diameter > 0)
                    {
                        resultObj["diameter_m"] = R6(meas.Diameter);
                        resultObj["diameter_mm"] = R3(meas.Diameter * 1000.0);
                    }
                    if (meas.Radius > 0)
                    {
                        resultObj["radius_m"] = R6(meas.Radius);
                        resultObj["radius_mm"] = R3(meas.Radius * 1000.0);
                    }
                    if (meas.Length > 0)
                    {
                        resultObj["length_m"] = R6(meas.Length);
                        resultObj["length_mm"] = R3(meas.Length * 1000.0);
                    }
                    if (meas.Area > 0)
                    {
                        resultObj["area_m2"] = R6(meas.Area);
                        resultObj["area_mm2"] = R3(meas.Area * 1e6);
                    }
                    if (meas.Perimeter > 0)
                    {
                        resultObj["perimeter_mm"] = R3(meas.Perimeter * 1000.0);
                    }
                }
                else
                {
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "INVALID_PARAMETER", $"Unsupported mode '{mode}'. Supported: entities, wall_thickness.");
                }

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
                        ActiveSketch = null,
                        Features = new List<string> { resultObj.ToString(Newtonsoft.Json.Formatting.None) },
                        Dimensions = new List<string>()
                    },
                    ResultGeometry = resultObj.ToObject<Dictionary<string, object>>(),
                    Error = null
                };
            }
            catch (COMException ex)
            {
                return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(), "COM_ERROR", ex.Message);
            }
            catch (Exception ex)
            {
                return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(), "MEASURE_ERROR", ex.Message);
            }
        }

        // =========================================================================
        // Tool: inspect_dimensions_summary ("Model Passport" for drawing comparison)
        // =========================================================================
        public ExecutionResponse InspectDimensionsSummary(ToolRequest request)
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
                double mergeTolMm = p?.Value<double?>("merge_tol_mm") ?? 0.05;
                if (mergeTolMm <= 0) mergeTolMm = 0.05;

                JArray expectedChecks = p?["expected_checks"] as JArray;
                if (expectedChecks == null && p?["expected_checks"]?.Type == JTokenType.String)
                {
                    string s = p.Value<string>("expected_checks");
                    if (!string.IsNullOrWhiteSpace(s) && s.Trim() != "[]")
                        expectedChecks = JArray.Parse(s);
                }

                var modelDoc = _solidWorks.IActiveDoc2 as IModelDoc2;
                var partDoc = modelDoc as IPartDoc;
                if (partDoc == null)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "WRONG_DOCUMENT_TYPE", "inspect_dimensions_summary requires an active part document.");

                // 1. Tight BBox
                double[] tight = ComputeTightSolidBBox(partDoc) ?? (partDoc.GetPartBox(true) as double[]);
                var bboxMm = new JObject();
                double wxMm = 0, wyMm = 0, wzMm = 0;
                if (tight != null && tight.Length >= 6)
                {
                    wxMm = (tight[3] - tight[0]) * 1000.0;
                    wyMm = (tight[4] - tight[1]) * 1000.0;
                    wzMm = (tight[5] - tight[2]) * 1000.0;
                    bboxMm["min_mm"] = new JArray { R3(tight[0] * 1000.0), R3(tight[1] * 1000.0), R3(tight[2] * 1000.0) };
                    bboxMm["max_mm"] = new JArray { R3(tight[3] * 1000.0), R3(tight[4] * 1000.0), R3(tight[5] * 1000.0) };
                    bboxMm["size_mm"] = new JArray { R3(wxMm), R3(wyMm), R3(wzMm) };
                }

                // 2. Walk every solid face and classify cylinders, planes, tori/fillets, cones/chamfers
                var allFaces = CollectSolidFaces(modelDoc);
                var cylinders = new List<JObject>();
                var xLevels = new SortedDictionary<double, List<int>>();
                var yLevels = new SortedDictionary<double, List<int>>();
                var zLevels = new SortedDictionary<double, List<int>>();
                var tiltedPlanes = new JArray();
                var filletRadii = new Dictionary<double, List<int>>();
                var cones = new JArray();
                int freeformCount = 0;

                Action<SortedDictionary<double, List<int>>, double, int> addLevel = (dict, valMm, fIdx) =>
                {
                    foreach (var k in dict.Keys)
                    {
                        if (Math.Abs(k - valMm) <= mergeTolMm)
                        {
                            dict[k].Add(fIdx);
                            return;
                        }
                    }
                    dict[R3(valMm)] = new List<int> { fIdx };
                };

                for (int fi = 0; fi < allFaces.Count; fi++)
                {
                    var face = allFaces[fi];
                    var surf = face.IGetSurface();
                    if (surf == null) continue;

                    if (surf.IsPlane())
                    {
                        var pp = surf.PlaneParams as double[];
                        if (pp != null && pp.Length >= 6)
                        {
                            double nx = pp[0], ny = pp[1], nz = pp[2];
                            double rx = pp[3], ry = pp[4], rz = pp[5];
                            if (Math.Abs(nx) > 0.999) addLevel(xLevels, rx * 1000.0, fi);
                            else if (Math.Abs(ny) > 0.999) addLevel(yLevels, ry * 1000.0, fi);
                            else if (Math.Abs(nz) > 0.999) addLevel(zLevels, rz * 1000.0, fi);
                            else
                            {
                                tiltedPlanes.Add(new JObject
                                {
                                    ["face_index"] = fi,
                                    ["normal"] = new JArray { R4(nx), R4(ny), R4(nz) },
                                    ["area_mm2"] = R3(face.GetArea() * 1e6)
                                });
                            }
                        }
                    }
                    else if (surf.IsCylinder())
                    {
                        var cp = surf.CylinderParams as double[];
                        if (cp != null && cp.Length >= 7)
                        {
                            double ox = cp[0], oy = cp[1], oz = cp[2];
                            double ax = cp[3], ay = cp[4], az = cp[5];
                            double r = cp[6];
                            double aLen = Math.Sqrt(ax * ax + ay * ay + az * az);
                            if (aLen > 1e-9) { ax /= aLen; ay /= aLen; az /= aLen; }
                            // Canonicalize axis sign so collinear cylinders group cleanly
                            if (ax < -1e-6 || (Math.Abs(ax) <= 1e-6 && ay < -1e-6) || (Math.Abs(ax) <= 1e-6 && Math.Abs(ay) <= 1e-6 && az < -1e-6))
                            { ax = -ax; ay = -ay; az = -az; }

                            // Determine boss vs hole: evaluate face outward normal at a point on the face and dot with radial vector (pt - axis_proj)
                            string kind = "cylinder";
                            double minSpan = double.MaxValue, maxSpan = double.MinValue;
                            try
                            {
                                var box = face.GetBox() as double[];
                                if (box != null && box.Length >= 6)
                                {
                                    double[] xs = { box[0], box[3] }, ys = { box[1], box[4] }, zs = { box[2], box[5] };
                                    foreach (double cx in xs) foreach (double cy in ys) foreach (double cz in zs)
                                    {
                                        double proj = cx * ax + cy * ay + cz * az;
                                        if (proj < minSpan) minSpan = proj;
                                        if (proj > maxSpan) maxSpan = proj;
                                    }
                                }
                                double[] uv = face.GetUVBounds() as double[];
                                if (uv != null && uv.Length >= 4)
                                {
                                    double um = 0.5 * (uv[0] + uv[1]), vm = 0.5 * (uv[2] + uv[3]);
                                    var eval = surf.Evaluate(um, vm, 0, 0) as double[];
                                    if (eval != null && eval.Length >= 6)
                                    {
                                        double px = eval[0], py = eval[1], pz = eval[2];
                                        double snx = eval[3], sny = eval[4], snz = eval[5];
                                        // FaceInSurfaceSense: true => face normal is OPPOSITE to surface normal in SW!
                                        bool flipSense = face.FaceInSurfaceSense();
                                        double fnx = flipSense ? -snx : snx;
                                        double fny = flipSense ? -sny : sny;
                                        double fnz = flipSense ? -snz : snz;
                                        // Radial vector from axis to point on cylinder
                                        double dx = px - ox, dy = py - oy, dz = pz - oz;
                                        double along = dx * ax + dy * ay + dz * az;
                                        double rvx = dx - along * ax, rvy = dy - along * ay, rvz = dz - along * az;
                                        double dot = rvx * fnx + rvy * fny + rvz * fnz;
                                        kind = dot >= 0 ? "boss" : "hole";
                                    }
                                }
                            }
                            catch { }

                            // Merge into existing cylinder entry if same axis, origin-to-axis distance, radius, and kind
                            double diamMm = r * 2000.0;
                            bool merged = false;
                            foreach (var existing in cylinders)
                            {
                                if (existing.Value<string>("kind") != kind) continue;
                                if (Math.Abs(existing.Value<double>("diameter_mm") - diamMm) > mergeTolMm * 2.0) continue;
                                var ea = existing["axis"] as JArray;
                                double dotA = Math.Abs(ea[0].Value<double>() * ax + ea[1].Value<double>() * ay + ea[2].Value<double>() * az);
                                if (dotA < 0.999) continue;
                                var eo = existing["origin_mm"] as JArray;
                                double ddx = ox * 1000.0 - eo[0].Value<double>();
                                double ddy = oy * 1000.0 - eo[1].Value<double>();
                                double ddz = oz * 1000.0 - eo[2].Value<double>();
                                double dAlong = ddx * ax + ddy * ay + ddz * az;
                                double perp = Math.Sqrt(Math.Max(0, ddx * ddx + ddy * ddy + ddz * ddz - dAlong * dAlong));
                                if (perp > mergeTolMm * 2.0) continue;

                                (existing["face_indices"] as JArray).Add(fi);
                                if (minSpan < double.MaxValue)
                                {
                                    var sp = existing["span_mm"] as JArray;
                                    double s0 = Math.Min(sp[0].Value<double>(), R3(minSpan * 1000.0));
                                    double s1 = Math.Max(sp[1].Value<double>(), R3(maxSpan * 1000.0));
                                    existing["span_mm"] = new JArray { R3(s0), R3(s1) };
                                    existing["length_mm"] = R3(s1 - s0);
                                }
                                merged = true;
                                break;
                            }

                            if (!merged)
                            {
                                // Project origin onto plane perpendicular to axis for clean deterministic display
                                double oAlong = ox * ax + oy * ay + oz * az;
                                double pox = (ox - oAlong * ax) * 1000.0;
                                double poy = (oy - oAlong * ay) * 1000.0;
                                double poz = (oz - oAlong * az) * 1000.0;
                                var cObj = new JObject
                                {
                                    ["kind"] = kind,
                                    ["diameter_mm"] = R3(diamMm),
                                    ["radius_mm"] = R3(r * 1000.0),
                                    ["axis"] = new JArray { R4(ax), R4(ay), R4(az) },
                                    ["origin_mm"] = new JArray { R3(pox), R3(poy), R3(poz) },
                                    ["face_indices"] = new JArray { fi }
                                };
                                if (minSpan < double.MaxValue)
                                {
                                    cObj["span_mm"] = new JArray { R3(minSpan * 1000.0), R3(maxSpan * 1000.0) };
                                    cObj["length_mm"] = R3((maxSpan - minSpan) * 1000.0);
                                }
                                cylinders.Add(cObj);
                            }
                        }
                    }
                    else if (surf.IsTorus())
                    {
                        var tp = surf.TorusParams as double[];
                        // TorusParams: [cx, cy, cz, ax, ay, az, majorR, minorR]
                        if (tp != null && tp.Length >= 8)
                        {
                            double minorMm = R3(tp[7] * 1000.0);
                            double matchKey = -1;
                            foreach (var k in filletRadii.Keys)
                                if (Math.Abs(k - minorMm) <= mergeTolMm) { matchKey = k; break; }
                            if (matchKey >= 0) filletRadii[matchKey].Add(fi);
                            else filletRadii[minorMm] = new List<int> { fi };
                        }
                    }
                    else if (surf.IsCone())
                    {
                        var kp = surf.ConeParams as double[];
                        // ConeParams: [ox, oy, oz, ax, ay, az, r, halfAngleRad]
                        if (kp != null && kp.Length >= 8)
                        {
                            cones.Add(new JObject
                            {
                                ["face_index"] = fi,
                                ["half_angle_deg"] = R3(kp[7] * 180.0 / Math.PI),
                                ["axis"] = new JArray { R4(kp[3]), R4(kp[4]), R4(kp[5]) }
                            });
                        }
                    }
                    else
                    {
                        freeformCount++;
                    }
                }

                // Sort cylinders largest diameter first
                cylinders.Sort((a, b) => b.Value<double>("diameter_mm").CompareTo(a.Value<double>("diameter_mm")));

                var filletsArr = new JArray();
                foreach (var kv in filletRadii.OrderBy(k => k.Key))
                {
                    filletsArr.Add(new JObject
                    {
                        ["radius_mm"] = kv.Key,
                        ["face_count"] = kv.Value.Count,
                        ["face_indices"] = new JArray(kv.Value)
                    });
                }

                var summary = new JObject
                {
                    ["total_faces"] = allFaces.Count,
                    ["freeform_faces"] = freeformCount,
                    ["bbox"] = bboxMm,
                    ["cylinders"] = new JArray(cylinders),
                    ["x_levels_mm"] = new JArray(xLevels.Keys),
                    ["y_levels_mm"] = new JArray(yLevels.Keys),
                    ["z_levels_mm"] = new JArray(zLevels.Keys),
                    ["tilted_plane_count"] = tiltedPlanes.Count,
                    ["fillet_tori"] = filletsArr,
                    ["cone_count"] = cones.Count
                };
                if (cones.Count > 0 && cones.Count <= 20) summary["cones"] = cones;

                // Mass properties & material for complete part passport
                double? massKg = null;
                double? volumeCm3 = null;
                double? areaCm2 = null;
                JArray comMm = null;
                string matName = "";
                try
                {
                    var mp = modelDoc.Extension.CreateMassProperty() as IMassProperty;
                    if (mp != null)
                    {
                        mp.UseSystemUnits = true;
                        massKg = Math.Round(mp.Mass, 5);
                        volumeCm3 = Math.Round(mp.Volume * 1e6, 3);
                        areaCm2 = Math.Round(mp.SurfaceArea * 1e4, 2);
                        var com = mp.CenterOfMass as double[];
                        if (com != null && com.Length >= 3)
                            comMm = new JArray { R3(com[0] * 1000.0), R3(com[1] * 1000.0), R3(com[2] * 1000.0) };
                    }
                    string dbOut;
                    matName = partDoc.GetMaterialPropertyName2("", out dbOut) ?? "";
                }
                catch { }
                summary["mass_kg"] = massKg.HasValue ? (JToken)massKg.Value : JValue.CreateNull();
                summary["volume_cm3"] = volumeCm3.HasValue ? (JToken)volumeCm3.Value : JValue.CreateNull();
                summary["surface_area_cm2"] = areaCm2.HasValue ? (JToken)areaCm2.Value : JValue.CreateNull();
                if (comMm != null) summary["center_of_mass_mm"] = comMm;
                if (!string.IsNullOrEmpty(matName)) summary["material_name"] = matName;

                // 3. Optional automated drawing-check verification table!
                if (expectedChecks != null && expectedChecks.Count > 0)
                {
                    var checksOut = new JArray();
                    bool allPassed = true;
                    foreach (var tok in expectedChecks)
                    {
                        var chk = tok as JObject;
                        if (chk == null) continue;
                        string label = chk.Value<string>("label") ?? "check";
                        string kind = (chk.Value<string>("kind") ?? "").Trim().ToLowerInvariant();
                        string axisStr = (chk.Value<string>("axis") ?? "").Trim().ToLowerInvariant();
                        if (kind == "bbox" && (axisStr == "x" || axisStr == "y" || axisStr == "z"))
                            kind = "bbox_" + axisStr;
                        double expectedVal = kind == "mass_kg"
                            ? (chk.Value<double?>("expected_kg") ?? chk.Value<double?>("expected") ?? chk.Value<double?>("expected_mm") ?? 0.0)
                            : (chk.Value<double?>("expected_mm") ?? chk.Value<double?>("expected") ?? 0.0);
                        double tolVal = kind == "mass_kg"
                            ? (chk.Value<double?>("tol_kg") ?? chk.Value<double?>("tol") ?? chk.Value<double?>("tol_mm") ?? 0.05)
                            : (chk.Value<double?>("tol_mm") ?? chk.Value<double?>("tol") ?? 0.1);
                        double expectedMm = expectedVal;
                        double tolMm = tolVal;

                        double? actualMm = null;
                        if (kind == "bbox_x") actualMm = wxMm;
                        else if (kind == "bbox_y") actualMm = wyMm;
                        else if (kind == "bbox_z") actualMm = wzMm;
                        else if (kind == "mass_kg") actualMm = massKg;
                        else if (kind == "diameter" || kind == "hole_diameter" || kind == "boss_diameter")
                        {
                            double bestDiff = double.MaxValue;
                            foreach (var c in cylinders)
                            {
                                string ck = c.Value<string>("kind");
                                if (kind == "hole_diameter" && ck != "hole") continue;
                                if (kind == "boss_diameter" && ck != "boss") continue;
                                double d = c.Value<double>("diameter_mm");
                                double diff = Math.Abs(d - expectedMm);
                                if (diff < bestDiff) { bestDiff = diff; actualMm = d; }
                            }
                        }
                        else if (kind == "x_level" || kind == "y_level" || kind == "z_level")
                        {
                            var levels = kind == "x_level" ? xLevels.Keys : (kind == "y_level" ? yLevels.Keys : zLevels.Keys);
                            double bestDiff = double.MaxValue;
                            foreach (double lv in levels)
                            {
                                double diff = Math.Abs(lv - expectedMm);
                                if (diff < bestDiff) { bestDiff = diff; actualMm = lv; }
                            }
                        }
                        else if (kind == "fillet_r")
                        {
                            double bestDiff = double.MaxValue;
                            foreach (double r in filletRadii.Keys)
                            {
                                double diff = Math.Abs(r - expectedMm);
                                if (diff < bestDiff) { bestDiff = diff; actualMm = r; }
                            }
                            // Also check cylinder-based fillet radii (planar edge fillets on boxes/cylinders are cylinders!)
                            foreach (var c in cylinders)
                            {
                                double r = c.Value<double>("radius_mm");
                                double diff = Math.Abs(r - expectedMm);
                                if (diff < bestDiff) { bestDiff = diff; actualMm = r; }
                            }
                        }

                        bool pass = actualMm.HasValue && Math.Abs(actualMm.Value - expectedMm) <= tolMm;
                        if (!pass) allPassed = false;
                        checksOut.Add(new JObject
                        {
                            ["label"] = label,
                            ["kind"] = kind,
                            ["expected_mm"] = R3(expectedMm),
                            ["actual_mm"] = actualMm.HasValue ? (JToken)R3(actualMm.Value) : JValue.CreateNull(),
                            ["delta_mm"] = actualMm.HasValue ? (JToken)R3(actualMm.Value - expectedMm) : JValue.CreateNull(),
                            ["tol_mm"] = tolMm,
                            ["pass"] = pass
                        });
                    }
                    summary["checks"] = checksOut;
                    summary["all_passed"] = allPassed;
                }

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
                        ActiveSketch = null,
                        Features = new List<string> { summary.ToString(Newtonsoft.Json.Formatting.None) },
                        Dimensions = new List<string>()
                    },
                    ResultGeometry = summary.ToObject<Dictionary<string, object>>(),
                    Error = null
                };
            }
            catch (COMException ex)
            {
                return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(), "COM_ERROR", ex.Message);
            }
            catch (Exception ex)
            {
                return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(), "INSPECT_SUMMARY_ERROR", ex.Message);
            }
        }
    }
}
