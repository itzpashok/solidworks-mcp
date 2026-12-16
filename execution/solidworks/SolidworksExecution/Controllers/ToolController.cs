using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Web.Http;
using SolidworksExecution.Infrastructure;
using SolidworksExecution.Models;
using SolidworksExecution.Services;

namespace SolidworksExecution.Controllers
{
    [RoutePrefix("api/tool")]
    public class ToolController : ApiController
    {
        private readonly SolidWorksService _service;
        private readonly IOperationGuard _guard;

        public ToolController() : this(OperationGuard.Instance) { }

        public ToolController(IOperationGuard guard)
        {
            _guard = guard;
            _service = new SolidWorksService(guard);
        }

        // Read-only resync endpoint: returns the current authoritative state_version
        // WITHOUT a state_version check or increment. The adapter calls this to recover
        // from a desync (e.g. the execution server was restarted after a rebuild).
        [HttpGet]
        [Route("state")]
        public HttpResponseMessage GetState()
        {
            return Request.CreateResponse(HttpStatusCode.OK, new
            {
                stateVersion = _guard.GetCurrentStateVersion()
            });
        }

        // Health endpoint (P0.6). `~/` escapes the api/tool prefix → GET /health. Reports the server is
        // up, the current state_version, and whether SolidWorks COM is currently attachable (probed on the
        // STA thread — COM_ATTACH is lazy/per-request, so this is a fresh attach attempt) plus the active
        // document. Never 500s: a COM probe failure is reported as comAttached=false, not an error status.
        [HttpGet]
        [Route("~/health")]
        public HttpResponseMessage Health()
        {
            var info = new Dictionary<string, object>
            {
                ["status"] = "UP",
                ["stateVersion"] = _guard.GetCurrentStateVersion(),
                ["serverTimeUtc"] = DateTime.UtcNow.ToString("o"),
            };
            try
            {
                var com = StaExecutor.Instance.Run(() => _service.GetHealthInfo());
                foreach (var kv in com) info[kv.Key] = kv.Value;
            }
            catch (Exception ex)
            {
                info["comAttached"] = false;
                info["comError"] = ex.Message;
            }
            object attached;
            info.TryGetValue("comAttached", out attached);
            ExecLog.Write($"<- health UP comAttached={attached}");
            return Request.CreateResponse(HttpStatusCode.OK, info);
        }

        // Lifecycle bootstrap (ensure_ready). `~/` escapes the api/tool prefix → POST /ensure_ready.
        // POST because it is side-effecting: it launches SolidWorks via COM if it isn't running.
        // Distinct from /health (a read-only probe) — this one makes the environment ready. Does NOT
        // open/create a document. Runs on the STA thread (touches COM) and never 500s (a launch
        // failure is reported as comAttached=false). Not part of the state_version/idempotency
        // envelope — it's a lifecycle call, not a CAD operation.
        [HttpPost]
        [Route("~/ensure_ready")]
        public HttpResponseMessage EnsureReady()
        {
            var info = new Dictionary<string, object>
            {
                ["status"] = "UP",
                ["stateVersion"] = _guard.GetCurrentStateVersion(),
                ["serverTimeUtc"] = DateTime.UtcNow.ToString("o"),
            };
            try
            {
                var com = StaExecutor.Instance.Run(() => _service.EnsureReady());
                foreach (var kv in com) info[kv.Key] = kv.Value;
            }
            catch (Exception ex)
            {
                info["comAttached"] = false;
                info["ensureError"] = ex.Message;
            }
            object attached, launched;
            info.TryGetValue("comAttached", out attached);
            info.TryGetValue("swLaunched", out launched);
            ExecLog.Write($"<- ensure_ready UP comAttached={attached} swLaunched={launched}");
            return Request.CreateResponse(HttpStatusCode.OK, info);
        }

        private static bool IsTransientComBusy(Exception ex)
        {
            var cur = ex;
            while (cur != null)
            {
                if (cur is System.Runtime.InteropServices.COMException ce)
                {
                    int hr = ce.ErrorCode;
                    if (hr == unchecked((int)0x80010001) || // RPC_E_CALL_REJECTED
                        hr == unchecked((int)0x80010005) || // RPC_E_CANTCALLOUT_INASYNCCALL
                        hr == unchecked((int)0x8001010A) || // RPC_E_SERVERCALL_RETRYLATER
                        (hr & 0xFFFF) == 0xC472)            // VBA_E_IGNORE
                        return true;
                }
                cur = cur.InnerException;
            }
            return false;
        }

        [HttpPost]
        [Route("execute")]
        public HttpResponseMessage Execute([FromBody] ToolRequest request)
        {
            if (request == null || string.IsNullOrEmpty(request.OperationId) || string.IsNullOrEmpty(request.Tool))
                return Request.CreateResponse(HttpStatusCode.BadRequest,
                    new { error = "operation_id and tool are required." });

            ExecLog.Write($"-> {request.Tool} op={request.OperationId} sv={request.StateVersion}");

            ExecutionResponse response = null;

            try
            {
                // All COM-touching work runs on the single dedicated STA thread (P0.1) with automatic
                // transient COM busy retry (RPC_E_CALL_REJECTED / SERVERCALL_RETRYLATER).
                for (int attempt = 0; attempt < 4; attempt++)
                {
                    try
                    {
                        response = StaExecutor.Instance.Run(() => Dispatch(request));
                        break;
                    }
                    catch (System.Exception ex) when (attempt < 3 && IsTransientComBusy(ex))
                    {
                        ExecLog.Write($"!! {request.Tool} transient COM busy (attempt {attempt + 1}), retrying in 250ms: {ex.Message}");
                        System.Threading.Thread.Sleep(250 * (attempt + 1));
                    }
                }
            }
            catch (System.Exception ex)
            {
                ExecLog.Write($"<- {request.Tool} UNHANDLED {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");
                return Request.CreateResponse(HttpStatusCode.InternalServerError,
                    new { error = ex.Message });
            }

            if (response == null)
            {
                ExecLog.Write($"<- {request.Tool} UNKNOWN_TOOL");
                return Request.CreateResponse(HttpStatusCode.BadRequest,
                    new { error = $"Unknown tool: {request.Tool}" });
            }

            if (response.Status == "FAILED")
                ExecLog.Write($"<- {request.Tool} FAILED {response.Error?.Code}: {response.Error?.Message}");
            else
                ExecLog.Write($"<- {request.Tool} {response.Status} sv={response.StateVersion}");

            return Request.CreateResponse(HttpStatusCode.OK, response);
        }

        // Routes a tool request to its service method. Runs on the STA thread (see Execute).
        // Returns null for an unknown tool so the caller can emit the BadRequest response.
        private ExecutionResponse Dispatch(ToolRequest request)
        {
            switch (request.Tool)
            {
                case "open_new_part":          return _service.OpenNewPart(request);
                case "open_document":          return _service.OpenDocument(request);
                case "create_sketch":          return _service.CreateSketch(request);
                case "add_sketch_entity":      return _service.AddSketchEntity(request);
                case "add_sketch_entities":    return _service.AddSketchEntities(request);
                case "add_dimension":          return _service.AddDimension(request);
                case "add_sketch_constraint":  return _service.AddSketchConstraint(request);
                case "add_edge_feature":       return _service.AddEdgeFeature(request);
                case "create_rib":             return _service.CreateRib(request);
                case "create_drawing":         return _service.CreateDrawing(request);
                case "add_drawing_view":       return _service.AddDrawingView(request);
                case "add_flat_pattern_view":  return _service.AddFlatPatternView(request);
                case "add_drawing_dimension":  return _service.AddDrawingDimension(request);
                case "add_drawing_annotation": return _service.AddDrawingAnnotation(request);
                case "auto_dimension_drawing": return _service.AutoDimensionDrawing(request);
                case "auto_center_marks":      return _service.AutoCenterMarks(request);
                case "add_hole_callout":       return _service.AddHoleCallout(request);
                case "add_section_view":       return _service.AddSectionView(request);
                case "save_document":          return _service.SaveDocument(request);
                case "export_document":        return _service.ExportDocument(request);
                case "batch_export":           return _service.BatchExport(request);
                case "extrude_feature":        return _service.ExtrudeFeature(request);
                case "verify_state":           return _service.VerifyState(request);
                case "close_document":         return _service.CloseDocument(request);
                case "analyze_model":          return _service.AnalyzeModel(request);
                case "analyze_slddrw_test":    return _service.AnalyzeDrawing(request);
                case "get_selection":          return _service.GetSelection(request);
                case "edit_sketch":            return _service.EditSketch(request);
                case "add_reference_geometry": return _service.AddReferenceGeometry(request);
                case "create_pattern":         return _service.CreatePattern(request);
                case "set_part_material":      return _service.SetPartMaterial(request);
                case "sheet_metal_feature":    return _service.SheetMetalFeature(request);
                case "modify_dimension":       return _service.ModifyDimension(request);
                case "edit_feature":           return _service.EditFeature(request);
                case "activate_document":      return _service.ActivateDocument(request);
                case "analyze_assembly":       return _service.AnalyzeAssembly(request);
                case "open_new_assembly":      return _service.OpenNewAssembly(request);
                case "insert_component":       return _service.InsertComponent(request);
                case "add_mate":               return _service.AddMateTool(request);
                case "save_body_as_part":      return _service.SaveBodyAsPart(request);
                case "add_cosmetic_thread":    return _service.AddCosmeticThread(request);
                case "hole_wizard":            return _service.HoleWizard(request);
                case "screenshot":             return _service.TakeScreenshot(request);
                case "search_materials":       return _service.SearchMaterials(request);
                case "shell_feature":          return _service.ShellFeature(request);
                case "draft_feature":          return _service.DraftFeature(request);
                case "thread_feature":         return _service.ThreadFeature(request);
                case "check_model_health":     return _service.CheckModelHealth(request);
                case "replace_sketch_geometry": return _service.ReplaceSketchGeometry(request);
                case "create_3d_sketch":       return _service.Create3DSketch(request);
                case "thicken_surface":        return _service.ThickenSurface(request);
                case "helix_curve":            return _service.HelixCurve(request);
                case "combine_bodies":         return _service.CombineBodies(request);
                case "measure_geometry":       return _service.MeasureGeometry(request);
                case "inspect_dimensions_summary": return _service.InspectDimensionsSummary(request);
                case "capture_orthographic_sheet": return _service.CaptureOrthographicSheet(request);
                case "manage_equations":       return _service.ManageEquations(request);
                case "manage_configurations":  return _service.ManageConfigurations(request);
                case "check_interference":     return _service.CheckInterference(request);
                case "boundary_feature":       return _service.BoundaryFeature(request);
                case "surface_edit":           return _service.SurfaceEdit(request);
                case "direct_edit_face":       return _service.DirectEditFace(request);
                case "set_appearance":         return _service.SetAppearance(request);
                case "add_sketch_text":        return _service.AddSketchText(request);
                case "set_performance_mode":   return _service.SetPerformanceMode(request);
                case "manage_document_units":  return _service.ManageDocumentUnits(request);
                case "custom_properties":      return _service.CustomProperties(request);
                case "get_bom":                return _service.GetBom(request);
                case "transform_body":         return _service.TransformBody(request);
                case "wrap_feature":           return _service.WrapFeature(request);
                case "curve_through_xyz":      return _service.CurveThroughXyz(request);
                case "assembly_component_control": return _service.AssemblyComponentControl(request);
                default:                       return null;
            }
        }
    }
}
