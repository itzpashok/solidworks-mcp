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
    // SolidWorksService partial: parametrics & assembly verification
    // (manage_equations, manage_configurations, check_interference).
    public partial class SolidWorksService
    {
        private static string FormatEquationString(string name, string expression)
        {
            string trimmedName = (name ?? "").Trim();
            string trimmedExpr = (expression ?? "").Trim();
            // If caller passed a full equation like `"D_outer" = 150mm`, keep it verbatim
            if (trimmedExpr.Contains("=") && string.IsNullOrWhiteSpace(trimmedName))
                return trimmedExpr;
            if (!trimmedName.StartsWith("\"") && !trimmedName.EndsWith("\""))
                trimmedName = "\"" + trimmedName + "\"";
            return $"{trimmedName} = {trimmedExpr}";
        }

        private static string ExtractEquationLhs(string eqStr)
        {
            if (string.IsNullOrWhiteSpace(eqStr)) return "";
            int idx = eqStr.IndexOf('=');
            string lhs = idx >= 0 ? eqStr.Substring(0, idx) : eqStr;
            return lhs.Trim().Trim('"').Trim();
        }

        private static JArray ReadAllEquations(IEquationMgr eqMgr)
        {
            var list = new JArray();
            if (eqMgr == null) return list;
            int count = eqMgr.GetCount();
            for (int i = 0; i < count; i++)
            {
                string eq = "";
                double val = 0.0;
                bool isGlobal = false;
                try { eq = eqMgr.Equation[i] ?? ""; } catch { }
                try { val = eqMgr.Value[i]; } catch { }
                try { isGlobal = eqMgr.GlobalVariable[i]; } catch { }
                list.Add(new JObject
                {
                    ["index"] = i,
                    ["name"] = ExtractEquationLhs(eq),
                    ["equation"] = eq,
                    ["value"] = Math.Round(val, 6),
                    ["is_global_variable"] = isGlobal
                });
            }
            return list;
        }

        // =========================================================================
        // Tool: manage_equations (list / set / delete / batch_set global variables)
        // =========================================================================
        public ExecutionResponse ManageEquations(ToolRequest request)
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
                string name = p?.Value<string>("name") ?? "";
                string expression = p?.Value<string>("expression") ?? "";
                int delIndex = p?.Value<int?>("index") ?? -1;
                bool rebuild = p?.Value<bool?>("rebuild") ?? true;

                var modelDoc = _solidWorks.IActiveDoc2 as IModelDoc2;
                if (modelDoc == null)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "NO_ACTIVE_DOCUMENT", "No active document found in SolidWorks.");

                var eqMgr = modelDoc.GetEquationMgr();
                if (eqMgr == null)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "EQUATION_MGR_UNAVAILABLE", "GetEquationMgr() returned null on active document.");

                bool mutated = false;

                if (action == "list")
                {
                    // read-only
                }
                else if (action == "set" || action == "batch_set")
                {
                    var items = new List<Tuple<string, string>>();
                    if (action == "set")
                    {
                        if (string.IsNullOrWhiteSpace(name) && string.IsNullOrWhiteSpace(expression))
                            return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                                "MISSING_PARAMETER", "action='set' requires name and expression (e.g. name='D_outer', expression='150mm').");
                        items.Add(Tuple.Create(name, expression));
                    }
                    else
                    {
                        JArray arr = p?["equations"] as JArray;
                        if (arr == null && p?["equations"]?.Type == JTokenType.String)
                            arr = JArray.Parse(p.Value<string>("equations"));
                        if (arr == null || arr.Count == 0)
                            return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                                "MISSING_PARAMETER", "action='batch_set' requires non-empty equations JSON array [{name, expression}].");
                        foreach (var tok in arr)
                        {
                            var jo = tok as JObject;
                            if (jo == null) continue;
                            items.Add(Tuple.Create(jo.Value<string>("name") ?? "", jo.Value<string>("expression") ?? ""));
                        }
                    }

                    foreach (var item in items)
                    {
                        string eqStr = FormatEquationString(item.Item1, item.Item2);
                        string targetLhs = ExtractEquationLhs(eqStr);
                        int existingIdx = -1;
                        int cnt = eqMgr.GetCount();
                        for (int i = 0; i < cnt; i++)
                        {
                            if (string.Equals(ExtractEquationLhs(eqMgr.Equation[i]), targetLhs, StringComparison.OrdinalIgnoreCase))
                            {
                                existingIdx = i;
                                break;
                            }
                        }

                        if (existingIdx >= 0)
                        {
                            eqMgr.Equation[existingIdx] = eqStr;
                            eqMgr.EvaluateAll();
                            // If localized SW rejected 'mm' unit suffix (status < 0 or unchanged), retry stripped
                            string stripped = System.Text.RegularExpressions.Regex.Replace(
                                eqStr, @"(?<=\d)\s*mm\b", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                            if (stripped != eqStr && eqMgr.Equation[existingIdx] != eqStr)
                                eqMgr.Equation[existingIdx] = stripped;
                        }
                        else
                        {
                            // Try verbatim first, then localize/strip 'mm' suffix for non-English SW locales (e.g. Russian SW)
                            int added = eqMgr.Add2(-1, eqStr, true);
                            if (added < 0)
                            {
                                string stripped = System.Text.RegularExpressions.Regex.Replace(
                                    eqStr, @"(?<=\d)\s*mm\b", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                                if (stripped != eqStr)
                                    added = eqMgr.Add2(-1, stripped, true);
                            }
                            if (added < 0)
                            {
                                string ruUnits = System.Text.RegularExpressions.Regex.Replace(
                                    eqStr, @"(?<=\d)\s*mm\b", "мм", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                                if (ruUnits != eqStr)
                                    added = eqMgr.Add2(-1, ruUnits, true);
                            }
                            if (added < 0)
                                return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                                    "EQUATION_ADD_FAILED", $"EquationMgr.Add2 failed for '{eqStr}' (status={eqMgr.Status}).");
                        }
                        mutated = true;
                    }

                    eqMgr.EvaluateAll();
                    if (rebuild)
                        modelDoc.ForceRebuild3(false);
                }
                else if (action == "delete")
                {
                    int targetIdx = delIndex;
                    if (targetIdx < 0 && !string.IsNullOrWhiteSpace(name))
                    {
                        string normName = name.Trim().Trim('"').Trim();
                        int cnt = eqMgr.GetCount();
                        for (int i = 0; i < cnt; i++)
                        {
                            if (string.Equals(ExtractEquationLhs(eqMgr.Equation[i]), normName, StringComparison.OrdinalIgnoreCase))
                            {
                                targetIdx = i;
                                break;
                            }
                        }
                    }
                    if (targetIdx < 0 || targetIdx >= eqMgr.GetCount())
                        return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                            "EQUATION_NOT_FOUND", $"Equation '{name}' / index {delIndex} not found (count={eqMgr.GetCount()}).");

                    eqMgr.Delete(targetIdx);
                    eqMgr.EvaluateAll();
                    if (rebuild)
                        modelDoc.ForceRebuild3(false);
                    mutated = true;
                }
                else
                {
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "INVALID_PARAMETER", $"Unsupported action '{action}'. Supported: list, set, batch_set, delete.");
                }

                var eqList = ReadAllEquations(eqMgr);
                var payload = new JObject
                {
                    ["action"] = action,
                    ["count"] = eqList.Count,
                    ["status"] = eqMgr.Status,
                    ["equations"] = eqList
                };

                int nextSv = mutated ? _guard.GetCurrentStateVersion() + 1 : _guard.GetCurrentStateVersion();
                var response = new ExecutionResponse
                {
                    OperationId = request.OperationId,
                    Status = "COMPLETED",
                    Verified = true,
                    StateVersion = nextSv,
                    CadState = new CadState
                    {
                        StateVersion = nextSv,
                        ActiveDocument = modelDoc.GetTitle(),
                        DocumentType = modelDoc.GetType() == (int)swDocumentTypes_e.swDocASSEMBLY ? "ASSEMBLY" : "PART",
                        ActiveSketch = null,
                        Features = new List<string> { payload.ToString(Newtonsoft.Json.Formatting.None) },
                        Dimensions = new List<string>()
                    },
                    ResultGeometry = payload.ToObject<Dictionary<string, object>>(),
                    Error = null
                };
                if (mutated)
                    _guard.RegisterCompleted(request.OperationId, response);
                return response;
            }
            catch (COMException ex)
            {
                return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(), "COM_ERROR", ex.Message);
            }
            catch (Exception ex)
            {
                return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(), "EQUATION_ERROR", ex.Message);
            }
        }

        // =========================================================================
        // Tool: manage_configurations (list / add / activate / delete)
        // =========================================================================
        public ExecutionResponse ManageConfigurations(ToolRequest request)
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
                string name = p?.Value<string>("name") ?? "";
                string comment = p?.Value<string>("comment") ?? "";
                string description = p?.Value<string>("description") ?? "";
                string parentName = p?.Value<string>("parent_name") ?? "";

                var modelDoc = _solidWorks.IActiveDoc2 as IModelDoc2;
                if (modelDoc == null)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "NO_ACTIVE_DOCUMENT", "No active document found in SolidWorks.");

                bool mutated = false;

                if (action == "list")
                {
                    // read-only
                }
                else if (action == "add")
                {
                    if (string.IsNullOrWhiteSpace(name))
                        return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                            "MISSING_PARAMETER", "action='add' requires configuration name.");

                    var cfgMgr = modelDoc.ConfigurationManager;
                    var created = cfgMgr.AddConfiguration2(name, comment, "", 0, parentName, description, true);
                    if (created == null)
                        return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                            "CONFIG_ADD_FAILED", $"AddConfiguration2 returned null for '{name}'. Name may already exist.");
                    mutated = true;
                }
                else if (action == "activate")
                {
                    if (string.IsNullOrWhiteSpace(name))
                        return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                            "MISSING_PARAMETER", "action='activate' requires configuration name.");
                    if (!modelDoc.ShowConfiguration2(name))
                        return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                            "CONFIG_ACTIVATE_FAILED", $"ShowConfiguration2('{name}') returned false.");
                    modelDoc.ForceRebuild3(false);
                    mutated = true;
                }
                else if (action == "delete")
                {
                    if (string.IsNullOrWhiteSpace(name))
                        return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                            "MISSING_PARAMETER", "action='delete' requires configuration name.");
                    if (!modelDoc.DeleteConfiguration2(name))
                        return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                            "CONFIG_DELETE_FAILED", $"DeleteConfiguration2('{name}') returned false. You cannot delete the currently active configuration.");
                    mutated = true;
                }
                else
                {
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "INVALID_PARAMETER", $"Unsupported action '{action}'. Supported: list, add, activate, delete.");
                }

                string[] names = modelDoc.GetConfigurationNames() as string[] ?? new string[0];
                string activeCfg = (modelDoc.ConfigurationManager?.ActiveConfiguration)?.Name ?? "";
                var payload = new JObject
                {
                    ["action"] = action,
                    ["active"] = activeCfg,
                    ["count"] = names.Length,
                    ["configurations"] = new JArray(names)
                };

                int nextSv = mutated ? _guard.GetCurrentStateVersion() + 1 : _guard.GetCurrentStateVersion();
                var response = new ExecutionResponse
                {
                    OperationId = request.OperationId,
                    Status = "COMPLETED",
                    Verified = true,
                    StateVersion = nextSv,
                    CadState = new CadState
                    {
                        StateVersion = nextSv,
                        ActiveDocument = modelDoc.GetTitle(),
                        DocumentType = modelDoc.GetType() == (int)swDocumentTypes_e.swDocASSEMBLY ? "ASSEMBLY" : "PART",
                        ActiveSketch = null,
                        Features = new List<string> { payload.ToString(Newtonsoft.Json.Formatting.None) },
                        Dimensions = new List<string>()
                    },
                    ResultGeometry = payload.ToObject<Dictionary<string, object>>(),
                    Error = null
                };
                if (mutated)
                    _guard.RegisterCompleted(request.OperationId, response);
                return response;
            }
            catch (COMException ex)
            {
                return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(), "COM_ERROR", ex.Message);
            }
            catch (Exception ex)
            {
                return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(), "CONFIG_ERROR", ex.Message);
            }
        }

        // =========================================================================
        // Tool: check_interference (Assembly collision & overlap detector)
        // =========================================================================
        public ExecutionResponse CheckInterference(ToolRequest request)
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
                bool treatCoincidence = p?.Value<bool?>("treat_coincidence") ?? false;
                bool includeMultibody = p?.Value<bool?>("include_multibody") ?? true;
                bool treatSubassemblies = p?.Value<bool?>("treat_subassemblies_as_components") ?? false;
                bool ignoreHidden = p?.Value<bool?>("ignore_hidden") ?? true;

                var modelDoc = _solidWorks.IActiveDoc2 as IModelDoc2;
                var assyDoc = modelDoc as IAssemblyDoc;
                if (assyDoc == null)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "WRONG_DOCUMENT_TYPE", "check_interference requires an active Assembly (.SLDASM) document.");

                var mgr = assyDoc.InterferenceDetectionManager;
                if (mgr == null)
                    return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                        "INTERFERENCE_MGR_UNAVAILABLE", "AssemblyDoc.InterferenceDetectionManager returned null.");

                var list = new JArray();
                double totalVolM3 = 0.0;

                try
                {
                    mgr.TreatCoincidenceAsInterference = treatCoincidence;
                    mgr.IncludeMultibodyPartInterferences = includeMultibody;
                    mgr.TreatSubAssembliesAsComponents = treatSubassemblies;
                    mgr.IgnoreHiddenBodies = ignoreHidden;
                    mgr.MakeInterferingPartsTransparent = false;

                    object[] raw = mgr.GetInterferences() as object[];
                    if (raw != null)
                    {
                        for (int i = 0; i < raw.Length; i++)
                        {
                            var inter = raw[i] as IInterference;
                            if (inter == null) continue;
                            double volM3 = inter.Volume;
                            totalVolM3 += volM3;

                            var compNames = new JArray();
                            object[] comps = inter.Components as object[];
                            if (comps != null)
                            {
                                foreach (var co in comps)
                                {
                                    var comp = co as IComponent2;
                                    if (comp != null) compNames.Add(comp.Name2 ?? "");
                                }
                            }
                            list.Add(new JObject
                            {
                                ["index"] = i,
                                ["volume_m3"] = Math.Round(volM3, 9),
                                ["volume_mm3"] = Math.Round(volM3 * 1e9, 3),
                                ["components"] = compNames,
                                ["is_fastener"] = inter.IsFastener,
                                ["is_possible"] = inter.IsPossibleInterference
                            });
                        }
                    }
                }
                finally
                {
                    try { mgr.Done(); } catch { }
                    try { modelDoc.GraphicsRedraw2(); } catch { }
                }

                var payload = new JObject
                {
                    ["clear"] = list.Count == 0,
                    ["interference_count"] = list.Count,
                    ["total_volume_mm3"] = Math.Round(totalVolM3 * 1e9, 3),
                    ["interferences"] = list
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
                        DocumentType = "ASSEMBLY",
                        ActiveSketch = null,
                        Features = new List<string> { payload.ToString(Newtonsoft.Json.Formatting.None) },
                        Dimensions = new List<string>()
                    },
                    ResultGeometry = payload.ToObject<Dictionary<string, object>>(),
                    Error = null
                };
            }
            catch (COMException ex)
            {
                return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(), "COM_ERROR", ex.Message);
            }
            catch (Exception ex)
            {
                return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(), "INTERFERENCE_ERROR", ex.Message);
            }
        }
    }
}
