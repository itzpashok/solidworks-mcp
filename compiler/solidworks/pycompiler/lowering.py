"""Lowering — IR node -> ordered calls to the EXISTING low-level execution tools.

Pure functions: given a node (and, where a reference is semantic, the values the resolver
produced from live geometry), return an ordered list of Op(tool, params). The params use the
execution layer's own key names (same as tool-schemas.json / the adapter), since they are POSTed
straight to /api/tool/execute. No new execution tool is introduced — a single IR node becomes
many tool calls, which is the whole point of the IR (one model call -> many ops).

Conventions reused from the low-level tools:
  - lengths in meters; box/rectangle centred on the sketch origin.
  - through-all cut relies on the universal flipped-direction auto-retry (ADR-033), so the
    compiler does not compute 'reverse'.
  - path profiles (line/arc) carry EXACT frozen coordinates; no constraints are added — segments
    sharing identical endpoints already close the contour (add_sketch_entity guidance).

Runtime-value placeholder: an offset-datum sketch first creates a reference plane whose NAME only
exists in that op's RESPONSE (and is localized, e.g. 'Düzlem1' — always use the
returned name, never a guessed one). Such a param carries the FROM_PREV_FEATURE sentinel and the
compiler substitutes it with the previous response's cadState.features[0] before executing.
"""
import json
import math
from collections import namedtuple

Op = namedtuple("Op", ["tool", "params", "note"])

# Sentinel (JSON-safe string, impossible as a real plane name) — see module docstring.
FROM_PREV_FEATURE = "__FROM_PREV_FEATURE__"

# Node-scoped runtime-name sentinel: node_feature('n6') -> "__NODE_FEATURE__:n6". The compiler
# replaces it with the CREATED feature name it recorded when node n6 executed (e.g. the cut the
# circular pattern seeds on — 'Cut-Extrude1' / localized). Same principle as FROM_PREV_FEATURE,
# but reaching back to ANY earlier node instead of the immediately preceding response.
_NODE_FEATURE_PREFIX = "__NODE_FEATURE__:"


def node_feature(node_id):
    return _NODE_FEATURE_PREFIX + node_id


def parse_node_feature(value):
    """Return the node id if value is a node-feature sentinel, else None."""
    if isinstance(value, str) and value.startswith(_NODE_FEATURE_PREFIX):
        return value[len(_NODE_FEATURE_PREFIX):]
    return None


_PLANE = {"top": "Top Plane", "front": "Front Plane", "right": "Right Plane"}


def _datum(node):
    ref = node.get("ref") or {}
    return ref.get("datum", "top")


def _offset(node):
    ref = node.get("ref") or {}
    return float(ref.get("offset") or 0.0)


def _rectangle_op(width, height, note, construction=False):
    w = float(width) / 2.0
    h = float(height) / 2.0
    params = {"entity_type": "rectangle", "x1": -w, "y1": -h, "x2": w, "y2": h}
    if construction:
        params["construction"] = True
    return Op("add_sketch_entity", params, note)


def lower_box(node):
    """box -> create_sketch(plane) + centred rectangle + boss extrude."""
    plane = _PLANE[_datum(node)]
    return [
        Op("create_sketch", {"plane": plane, "on_face": False}, "box: sketch on " + plane),
        _rectangle_op(node["width"], node["depth"], "box: centred rectangle"),
        Op("extrude_feature", {"feature_type": "boss", "depth": float(node["height"])}, "box: boss extrude"),
    ]


def lower_sketch(node, face_index=None):
    """sketch -> support op(s) + create_sketch + one entity per profile primitive (leaves the
    sketch active). Support preference for offset != 0 (decided with the user, 2026-07-05):
      1. face_index given (the resolver found an EXISTING face on that plane) -> sketch ON the
         face — matches original authoring, no scaffolding plane;
      2. else create a reference plane; its runtime name flows via FROM_PREV_FEATURE
         (localization-independent — 'Düzlem1'/'Plane1').
    Either way, coordinate correctness does NOT depend on the support: when the node carries the
    ORIGINAL sketch's `frame`, the compiler transforms every 2D coordinate into the frame
    create_sketch MEASURES on the rebuild."""
    offset = _offset(node)
    ops = []
    if face_index is not None:
        ops.append(Op("create_sketch", {"on_face": True, "face_index": int(face_index)},
                      "sketch on the existing face #%d at %s %+g m"
                      % (int(face_index), _datum(node), offset)))
    elif offset != 0.0:
        plane = _PLANE[_datum(node)]
        ops.append(Op("add_reference_geometry",
                      {"type": "plane", "ref_plane_name": plane, "offset": offset},
                      "sketch: offset plane %s %+g m" % (plane, offset)))
        ops.append(Op("create_sketch", {"plane": FROM_PREV_FEATURE, "on_face": False},
                      "sketch on the created offset plane"))
    else:
        plane = _PLANE[_datum(node)]
        ops.append(Op("create_sketch", {"plane": plane, "on_face": False}, "sketch on " + plane))
    prims = node.get("profile", [])
    if len(prims) >= 8:
        segs = [_profile_op(prim).params for prim in prims]
        ops.append(Op("add_sketch_entities", {"segments": segs},
                      "sketch batch: %d entities" % len(segs)))
    else:
        for prim in prims:
            ops.append(_profile_op(prim))
    for txt in (node.get("texts") or []):
        tparams = {
            "text": str(txt["text"]),
            "x": float(txt.get("x", 0.0)),
            "y": float(txt.get("y", 0.0)),
            "height": float(txt.get("height", 0.005)),
            "font": str(txt.get("font", "Arial")),
            "bold": bool(txt.get("bold", True)),
            "italic": bool(txt.get("italic", False)),
            "alignment": str(txt.get("alignment", "center")),
            "flip_vertical": bool(txt.get("flip_vertical", False)),
            "flip_horizontal": bool(txt.get("flip_horizontal", False)),
            "width_factor": float(txt.get("width_factor", 1.0)),
            "spacing": float(txt.get("spacing", 1.0)),
        }
        ops.append(Op("add_sketch_text", tparams, "sketch text '%s'" % tparams["text"]))
    return ops


def _profile_op(prim):
    kind = prim.get("kind")
    construction = prim.get("construction") is True
    if kind == "rectangle":
        return _rectangle_op(prim["width"], prim["height"], "rectangle", construction)
    if kind == "circle":
        params = {"entity_type": "circle",
                  "cx": float(prim.get("cx") or 0.0), "cy": float(prim.get("cy") or 0.0),
                  "radius": float(prim["diameter"]) / 2.0}
        if construction:
            params["construction"] = True
        return Op("add_sketch_entity", params, "circle")
    if kind == "line":
        params = {"entity_type": "line",
                  "x1": float(prim["x1"]), "y1": float(prim["y1"]),
                  "x2": float(prim["x2"]), "y2": float(prim["y2"])}
        if construction:
            params["construction"] = True
        return Op("add_sketch_entity", params, "construction line" if construction else "line")
    if kind == "arc":
        # arc_center: exact centre + endpoints + sweep sense — radius-exact and stable for
        # shallow arcs (created with AddToDB, ADR on arc_center); mirrors analyze's 'dir'.
        params = {"entity_type": "arc_center",
                  "cx": float(prim["cx"]), "cy": float(prim["cy"]),
                  "x1": float(prim["x1"]), "y1": float(prim["y1"]),
                  "x2": float(prim["x2"]), "y2": float(prim["y2"]),
                  "direction": int(prim["dir"])}
        if construction:
            params["construction"] = True
        return Op("add_sketch_entity", params, "construction arc" if construction else "arc")
    if kind == "ellipse":
        # Centre + major-axis point + minor-axis point — the reader's exact shape, verbatim.
        params = {"entity_type": "ellipse",
                  "cx": float(prim["cx"]), "cy": float(prim["cy"]),
                  "x1": float(prim["x1"]), "y1": float(prim["y1"]),
                  "x2": float(prim["x2"]), "y2": float(prim["y2"])}
        if construction:
            params["construction"] = True
        return Op("add_sketch_entity", params, "construction ellipse" if construction else "ellipse")
    if kind == "spline":
        # Flat through-points as a REAL JSON array. UNLIKE edge_indices/profiles/features_json
        # (JSON-string params parsed C#-side), the C# spline case reads `points` as a JArray —
        # the MCP adapter pre-parses its string param before POSTing, and the IR door posts
        # straight to /api/tool/execute, so it must send the parsed form (live-caught 2026-07-16).
        params = {"entity_type": "spline",
                  "points": [float(v) for v in prim["points"]]}
        if construction:
            params["construction"] = True
        return Op("add_sketch_entity", params, "construction spline" if construction else "spline")
    raise ValueError("unsupported profile kind %r (ir_schema should have rejected it)" % kind)


def _thin_and_merge_extra(node):
    extra = {}
    if node.get("merge") is False:
        extra["merge"] = False
    if node.get("thin_thickness") is not None and float(node["thin_thickness"]) > 0:
        extra["thin_thickness"] = float(node["thin_thickness"])
        if node.get("thin_thickness2") is not None:
            extra["thin_thickness2"] = float(node["thin_thickness2"])
        if node.get("thin_type"):
            extra["thin_type"] = str(node["thin_type"])
    return extra


def lower_extrude(node, up_to_face_index=None):
    """extrude -> extrude_feature on the active sketch (with optional merge/thin_feature)."""
    op = node["operation"]
    end = node.get("end")
    extra = _thin_and_merge_extra(node)
    if node.get("reversed") is True:
        extra["reverse"] = True
    if node.get("direction_vec") is not None:
        extra["direction_vec"] = [float(c) for c in node["direction_vec"]]
    if end == "up_to_surface":
        if up_to_face_index is None:
            raise ValueError("up_to_surface lowering requires a resolved face index")
        params = {"feature_type": op, "up_to_face_index": int(up_to_face_index)}
        params.update(extra)
        return [Op("extrude_feature", params,
                   "extrude %s (up to surface, face #%d)" % (op, up_to_face_index))]
    if end == "mid_plane":
        params = {"feature_type": op, "depth": float(node["depth"]), "mid_plane": True}
        params.update(extra)
        return [Op("extrude_feature", params, "extrude %s (mid-plane, total %g)" % (op, node["depth"]))]
    is_through = (end == "through_all" or node.get("through") is True
                  or node.get("depth") in ("through_all", "through"))
    if is_through:
        params = {"feature_type": op, "through": True}
        params.update(extra)
        return [Op("extrude_feature", params, "extrude %s (through-all)" % op)]
    params = {"feature_type": op, "depth": float(node["depth"])}
    params.update(extra)
    return [Op("extrude_feature", params, "extrude %s (blind)" % op)]


def lower_rib(node):
    """rib -> create_rib on the active sketch (single-line open profile, classic mid-plane rib).
    Non-default flags are emitted only when set — deterministic minimal params."""
    params = {"thickness": float(node["thickness"])}
    if node.get("two_sided") is False:
        params["two_sided"] = False
    if node.get("reverse_thickness_dir") is True:
        # Single-sided ribs only (two_sided=false): thicken the opposite side of the sketch
        # normal. Passthrough added v0.7.0 for tool-surface completeness.
        params["reverse_thickness_dir"] = True
    if node.get("reverse_material_dir") is True:
        params["reverse_material_dir"] = True
    if node.get("is_norm_to_sketch") is True:
        params["is_norm_to_sketch"] = True
    return [Op("create_rib", params, "rib t=%g" % float(node["thickness"]))]


def lower_sweep(node):
    """sweep -> ONE extrude_feature(sweep | sweep_cut)."""
    ft = "sweep_cut" if node.get("operation") == "cut" else "sweep"
    params = {"feature_type": ft, "path_sketch": node_feature(node["path"])}
    params.update(_thin_and_merge_extra(node))
    return [Op("extrude_feature", params,
               "%s along path node %s" % (ft, node["path"]))]


def lower_linear_pattern(node):
    """linear_pattern -> ONE create_pattern(linear), with optional D2 grid and pattern_bodies support."""
    pat_bodies = node.get("pattern_bodies") is True
    params = {"pattern_type": "linear",
              "direction": node["direction"].upper(),
              "spacing": float(node["spacing"]),
              "count": int(node["count"])}
    if pat_bodies:
        params["pattern_bodies"] = True
        if node.get("body_indices") is not None:
            params["body_indices"] = json.dumps([int(i) for i in node["body_indices"]])
        if node.get("feature"):
            params["feature_name"] = node_feature(node["feature"])
    else:
        params["feature_name"] = node_feature(node["feature"])
    if node.get("flip") is True:
        params["flip"] = True
    c2 = int(node.get("count2") or 1)
    if c2 > 1:
        params["count2"] = c2
        if node.get("direction2"):
            params["direction2"] = str(node["direction2"]).upper()
        if node.get("spacing2") is not None:
            params["spacing2"] = float(node["spacing2"])
        if node.get("flip2") is True:
            params["flip2"] = True
    return [Op("create_pattern", params,
               "linear pattern %dx @ %g m along %s"
               % (int(node["count"]), float(node["spacing"]), node["direction"].upper()))]


def lower_material(material):
    """graph-level material -> ONE set_part_material AFTER the last node (material is document
    state, not a tree feature; part graphs only — validation enforces it)."""
    params = {"material_name": material["name"]}
    if material.get("library"):
        params["library"] = material["library"]
    return [Op("set_part_material", params, "material '%s'" % material["name"])]


def lower_revolve(node):
    """revolve -> extrude_feature(revolve | revolve_cut) on the active sketch."""
    axis = node["axis"]
    angle_rad = float(node.get("angle") or (2.0 * math.pi))
    ft = "revolve_cut" if node.get("operation") == "cut" else "revolve"
    params = {"feature_type": ft,
              "angle": round(math.degrees(angle_rad), 6),
              "axis_x1": float(axis["x1"]), "axis_y1": float(axis["y1"]),
              "axis_x2": float(axis["x2"]), "axis_y2": float(axis["y2"])}
    if node.get("reversed") is True:
        params["reverse"] = True
    params.update(_thin_and_merge_extra(node))
    return [Op("extrude_feature", params,
               "%s %.6g rad about (%g,%g)-(%g,%g)"
               % (ft, angle_rad, axis["x1"], axis["y1"], axis["x2"], axis["y2"]))]


def lower_circular_pattern(node, axis_face_index=None):
    """circular_pattern -> cylindrical face axis (axis_face_index) OR datum-plane intersection axis + create_pattern(circular)."""
    pat_bodies = node.get("pattern_bodies") is True
    pat_params = {"pattern_type": "circular",
                  "count": int(node["count"]),
                  "angle": float(node["angle_deg"]),
                  "equal_spacing": node.get("equal_spacing", True) is not False}
    if pat_bodies:
        pat_params["pattern_bodies"] = True
        if node.get("body_indices") is not None:
            pat_params["body_indices"] = json.dumps([int(i) for i in node["body_indices"]])
        if node.get("feature"):
            pat_params["feature_name"] = node_feature(node["feature"])
    else:
        pat_params["feature_name"] = node_feature(node["feature"])
    if node.get("flip") is True:
        pat_params["flip"] = True
    if axis_face_index is not None:
        pat_params["axis_face_index"] = int(axis_face_index)
        return [Op("create_pattern", pat_params,
                   "circular pattern %dx @ %g deg around face #%d"
                   % (int(node["count"]), float(node["angle_deg"]), int(axis_face_index)))]
    d1, d2 = node["axis"]["datums"]
    pat_params["axis_name"] = FROM_PREV_FEATURE
    return [
        Op("add_reference_geometry",
           {"type": "axis",
            "entity1_name": _PLANE[d1], "entity1_type": "PLANE",
            "entity2_name": _PLANE[d2], "entity2_type": "PLANE"},
           "pattern axis: %s ∩ %s" % (_PLANE[d1], _PLANE[d2])),
        Op("create_pattern", pat_params,
           "circular pattern %dx @ %g deg"
           % (int(node["count"]), float(node["angle_deg"]))),
    ]


def lower_loft(node, profile_names, guide_names=None):
    """loft / surface_loft -> ONE extrude_feature(loft | loft_cut | surface_loft)."""
    if node.get("type") == "surface_loft":
        ft = "surface_loft"
    else:
        ft = "loft_cut" if node.get("operation") == "cut" else "loft"
    params = {"feature_type": ft, "profiles": json.dumps(profile_names)}
    if guide_names:
        params["guide_curves"] = json.dumps(guide_names)
    if node.get("closed") is True:
        params["closed"] = True
    if node.get("start_tangency") is not None:
        params["start_tangency"] = int(node["start_tangency"])
    if node.get("end_tangency") is not None:
        params["end_tangency"] = int(node["end_tangency"])
    params.update(_thin_and_merge_extra(node))
    return [Op("extrude_feature", params,
               "%s over %d profiles %s" % (ft, len(profile_names), profile_names))]


def lower_sheet_metal(node):
    """sheet_metal (base flange) -> sheet_metal_feature(base_flange) on the active sketch (the
    profile sketch must immediately precede, like extrude). bend_radius omitted => the tool's
    default (= thickness); k_factor omitted => the tool default 0.5."""
    params = {"feature_type": "base_flange", "thickness": float(node["thickness"])}
    if node.get("bend_radius") is not None:
        params["bend_radius"] = float(node["bend_radius"])
    if node.get("k_factor") is not None:
        params["k_factor"] = float(node["k_factor"])
    if node.get("reverse_thickness") is True:
        # Thickness DIRECTION: reproduce the ORIGINAL base flange's own flag (the reader reports
        # it) — a wrong side puts every later bend-sketch plane off the sheet.
        params["reverse_thickness"] = True
    if node.get("symmetric_thickness") is True:
        # Material both ways off the sketch plane (±t/2). Reproduce the ORIGINAL's own flag: the
        # thickness-direction flags also define the intrinsic sheet orientation that downstream
        # bend directions are measured against (the 4-1 Bend1 mirror-fold lesson).
        params["symmetric_thickness"] = True
    return [Op("sheet_metal_feature", params,
               "base flange t=%g" % float(node["thickness"]))]


def lower_sketched_bend(node):
    """sketched_bend -> sheet_metal_feature(sketched_bend) on the active bend-line sketch.
    Angle: IR carries RADIANS (recipe SI, C4); the tool boundary takes DEGREES. radius OMITTED
    in the node => use_default_radius=true (the sheet's default — matches a recipe sketched_bend
    block with no radius). The fixed anchor's 3D point passes STRAIGHT THROUGH as fixed_x/y/z:
    the coordinate IS the side selector (SolidWorks derives which half stays put from the pick
    point), so unlike edge/face anchors there is NO index-resolution step."""
    angle_rad = float(node.get("angle") or (math.pi / 2.0))
    near = node["fixed"]["near"]
    params = {"feature_type": "sketched_bend",
              "angle": round(math.degrees(angle_rad), 6),
              "fixed_x": float(near[0]), "fixed_y": float(near[1]), "fixed_z": float(near[2])}
    if node.get("radius") is not None:
        params["bend_radius"] = float(node["radius"])
    else:
        params["use_default_radius"] = True
    if node.get("position") not in (None, "centerline"):
        params["bend_position"] = node["position"]
    if node.get("flip") is True:
        params["flip"] = True
    return [Op("sheet_metal_feature", params,
               "sketched bend %.6g rad, fixed near (%g,%g,%g)"
               % (angle_rad, near[0], near[1], near[2]))]


def lower_edge_flange(node, edge_index):
    """edge_flange — TWO MODES (v0.7.0):

    SIMPLE LENGTH mode (`length` given, no frame/profile — the FORWARD mode): ONE
    sheet_metal_feature(edge_flange) call with the anchor-resolved edge_index (v0.7.0 C#
    extension — the coordinate pick misses real edges, KNOWN-LIMITATIONS #6) — a
    full-edge-width flange of that length. Position/radius stay the tool defaults
    (material_inside / sheet default); validation already rejected overrides.

    CUSTOM PROFILE mode (frame+profile given — the reverse-replay mode) ->
    SolidWorks' documented three-phase flow:
    (1) sheet_metal_feature(edge_flange_sketch): select the attach edge BY INDEX (the compiler
        resolves the node's edge anchor via resolve_edges_by_anchor — the coordinate pick misses
        real edges, KNOWN-LIMITATIONS #6, proven live on 4-1's slanted EF2 edge), generate the
        edge-linked profile sketch (an arbitrary user sketch is NOT accepted by the flange API),
        CLEAR its default content, leave it active. The op echoes the generated sketch's MEASURED
        frame and the compiler transforms every following 2D coordinate into it (node `frame` =
        the ORIGINAL profile sketch's frame — REQUIRED: the generated frame is unpredictable).
    (2) one add_sketch_entity per `profile` primitive (original coordinates, frame-transformed).
    (3) sheet_metal_feature(edge_flange_finish): exit + InsertSheetMetalEdgeFlange2 from the
        edited sketch + the same edge (same index — the sketch-gen op adds no solid geometry, so
        edge enumeration is stable between the two). radius/position replay the ORIGINAL's
        read-back values (IR-ADR-014); radius OMITTED => the sheet default; position OMITTED =>
        material_inside (the tool default). Angle: IR RADIANS -> tool-boundary DEGREES (C4)."""
    angle_deg = math.degrees(float(node.get("angle") or (math.pi / 2.0)))
    if node.get("length") is not None:
        return [Op("sheet_metal_feature",
                   {"feature_type": "edge_flange", "edge_index": int(edge_index),
                    "flange_length": float(node["length"]), "angle": angle_deg},
                   "edge flange (simple): length %g on edge #%d"
                   % (float(node["length"]), int(edge_index)))]
    gen = {"feature_type": "edge_flange_sketch", "edge_index": int(edge_index),
           "angle": angle_deg}
    if node.get("flip") is True:
        gen["flip"] = True
    ops = [Op("sheet_metal_feature", gen,
              "edge flange: generate+clear the profile sketch on edge #%d" % int(edge_index))]
    for prim in node.get("profile", []):
        ops.append(_profile_op(prim))
    fin = {"feature_type": "edge_flange_finish", "edge_index": int(edge_index),
           "angle": angle_deg}
    if node.get("radius") is not None:
        fin["bend_radius"] = float(node["radius"])
    else:
        fin["use_default_radius"] = True
    if node.get("position") not in (None, "material_inside"):
        fin["bend_position"] = node["position"]
    ops.append(Op("sheet_metal_feature", fin, "edge flange: create from the edited profile"))
    return ops


def lower_mirror(node, feature_names):
    """mirror -> ONE create_pattern(mirror) over the referenced nodes' RUNTIME feature names
    (resolved by the compiler from node_features — localization/numbering-proof, same principle
    as circular_pattern's seed / loft's profiles). Serialized as a JSON-array STRING (ADR-022)."""
    d = node["plane"]["datum"]
    return [Op("create_pattern",
               {"pattern_type": "mirror",
                "features_json": json.dumps(feature_names),
                "plane": _PLANE[d]},
               "mirror %s about %s" % (feature_names, _PLANE[d]))]


def lower_component(node):
    """component -> ONE insert_component with the FULL transform (13 numbers, the reader's
    layout) as a JSON-array STRING (ADR-022). The transform is the placement input for a fixed
    component and the best deterministic initial placement for a floating one (mates then
    constrain it — starting at the original's final position keeps the solve trivial and the
    stop-check comparable). `fixed` is always sent explicitly (deterministic state, C7 spirit)."""
    src = node["source"]
    params = {"file_path": src["path"],
              "transform_json": json.dumps([float(v) for v in node["transform"]]),
              "fixed": node.get("fixed") is True}
    if node.get("config"):
        params["config"] = node["config"]
    name = src["path"].replace("\\", "/").rsplit("/", 1)[-1]
    return [Op("insert_component", params,
               "component %s%s" % (name, " (fixed)" if node.get("fixed") is True else ""))]


def lower_mate(node, sides):
    """mate -> ONE add_mate. sides = [(runtime_component_name, 'face'|'edge', index), ...2] —
    the resolver already turned each side's COMPONENT-LOCAL anchor into an entity index
    (index-first selection, KNOWN-LIMITATIONS #6). Values: distance passes SI meters through;
    angle converts IR RADIANS -> tool-boundary DEGREES (C4). alignment/flip verbatim (C7)."""
    (an, ak, ai), (bn, bk, bi) = sides
    params = {"mate_type": node["mate_type"],
              "a_component": an, "a_kind": ak, "a_index": int(ai),
              "b_component": bn, "b_kind": bk, "b_index": int(bi)}
    if node.get("alignment"):
        params["alignment"] = node["alignment"]
    if node.get("flip") is True:
        params["flip"] = True
    if node["mate_type"] == "distance":
        params["value"] = float(node["value"])
    elif node["mate_type"] == "angle":
        params["value"] = round(math.degrees(float(node["value"])), 6)
    return [Op("add_mate", params,
               "%s mate %s[%s#%d] ~ %s[%s#%d]"
               % (node["mate_type"], an, ak, int(ai), bn, bk, int(bi)))]


def lower_hole(node, face_index, center2d):
    """hole -> create_sketch(on_face, face_index) + circle at the resolved centre + through cut."""
    r = float(node["diameter"]) / 2.0
    cx, cy = center2d
    return [
        Op("create_sketch", {"on_face": True, "face_index": int(face_index)},
           "hole: sketch on top face #%d" % face_index),
        Op("add_sketch_entity", {"entity_type": "circle", "cx": cx, "cy": cy, "radius": r},
           "hole: circle at centre"),
        Op("extrude_feature", {"feature_type": "cut", "through": True}, "hole: through-all cut"),
    ]


def lower_fillet(node, edge_indices):
    """fillet -> ONE add_edge_feature over the resolver-matched edge indices.
    edge_indices is serialized as a JSON-array STRING — the tool's contract (ADR-022 idiom)."""
    idx = sorted(int(i) for i in edge_indices)
    params = {"feature_type": "fillet",
              "radius_or_distance": float(node["radius"]),
              "edge_indices": "[%s]" % ",".join(str(i) for i in idx)}
    if node.get("tangent_propagate") is not None:
        params["tangent_propagate"] = bool(node["tangent_propagate"])
    return [Op("add_edge_feature", params,
               "fillet r=%g on edges %s" % (float(node["radius"]), idx))]


def lower_chamfer(node, edge_indices):
    """chamfer -> ONE add_edge_feature(chamfer) over the resolver-matched edge indices (same hybrid
    edge anchors as fillet, IR-ADR-008). Two modes:
      - distance_angle: setback D1 + angle. IR carries the angle in RADIANS (recipe SI, C4); the
        tool boundary takes DEGREES, so lowering converts (mirrors lower_revolve).
      - distance_distance: D1 + D2 (both meters). Directional — 'flip' swaps which face gets which
        setback (the tool's FlipDirection option, auto-recoverable like rib's reverse)."""
    idx = sorted(int(i) for i in edge_indices)
    ctype = node.get("chamfer_type", "distance_angle")
    params = {"feature_type": "chamfer",
              "chamfer_type": ctype,
              "radius_or_distance": float(node["distance"]),
              "edge_indices": "[%s]" % ",".join(str(i) for i in idx)}
    if node.get("flip") is True:
        params["chamfer_flip"] = True
    if node.get("tangent_propagate") is not None:
        params["tangent_propagate"] = bool(node["tangent_propagate"])
    if ctype == "distance_distance":
        params["distance2"] = float(node["distance2"])
        note = "chamfer %g×%g on edges %s" % (float(node["distance"]), float(node["distance2"]), idx)
    else:
        angle_rad = float(node.get("angle") or (math.pi / 4.0))
        params["angle"] = round(math.degrees(angle_rad), 6)
        note = "chamfer d=%g @ %.6g rad on edges %s" % (float(node["distance"]), angle_rad, idx)
    return [Op("add_edge_feature", params, note)]


def lower_cosmetic_thread(node, edge_indices):
    """cosmetic_thread -> ONE add_cosmetic_thread over resolver-matched circular edge indices."""
    idx = sorted(int(i) for i in edge_indices)
    ec = node.get("end_condition", "blind")
    params = {
        "edge_indices": "[%s]" % ",".join(str(i) for i in idx),
        "diameter": float(node["diameter"]),
        "end_condition": ec,
        "depth": float(node["depth"]) if node.get("depth") is not None else 0.0,
        "callout": str(node.get("callout") or ""),
        "standard": str(node.get("standard") or "none"),
        "standard_type": str(node.get("standard_type") or ""),
        "size": str(node.get("size") or ""),
        "shaded": bool(node.get("shaded", True)),
    }
    return [Op("add_cosmetic_thread", params,
               "cosmetic_thread d=%g (%s) on edges %s" % (float(node["diameter"]), ec, idx))]


def lower_hole_wizard(node, face_index):
    """hole_wizard -> ONE hole_wizard call on the anchor-resolved planar face at 3D points."""
    ht = node.get("hole_type", "tap")
    default_ct = "with_callout" if ht in ("tap", "pipe_tap") else "none"
    params = {
        "face_index": int(face_index),
        "points": json.dumps([[float(c) for c in pt] for pt in node["points"]]),
        "hole_type": ht,
        "standard": str(node.get("standard") or "iso"),
        "fastener_type": str(node.get("fastener_type") or ""),
        "size": str(node["size"]),
        "end_condition": str(node.get("end_condition") or "blind"),
        "depth": float(node["depth"]) if node.get("depth") is not None else -1.0,
        "diameter": float(node["diameter"]) if node.get("diameter") is not None else -1.0,
        "thread_depth": float(node["thread_depth"]) if node.get("thread_depth") is not None else -1.0,
        "thread_class": str(node.get("thread_class") or ""),
        "cosmetic_thread": str(node.get("cosmetic_thread") or default_ct),
        "cbore_diameter": float(node["cbore_diameter"]) if node.get("cbore_diameter") is not None else -1.0,
        "cbore_depth": float(node["cbore_depth"]) if node.get("cbore_depth") is not None else -1.0,
        "csink_diameter": float(node["csink_diameter"]) if node.get("csink_diameter") is not None else -1.0,
        "csink_angle": round(math.degrees(float(node["csink_angle"])), 6) if node.get("csink_angle") is not None else -1.0,
        "reverse": bool(node.get("reverse", False)),
    }
    return [Op("hole_wizard", params,
               "hole_wizard %s %s (%d pts) on face #%d"
               % (ht, node["size"], len(node["points"]), int(face_index)))]


def lower_shell(node, face_indices):
    """shell -> ONE shell_feature call."""
    idx = sorted(int(i) for i in face_indices)
    params = {
        "thickness": float(node["thickness"]),
        "face_indices": "[%s]" % ",".join(str(i) for i in idx),
        "outward": bool(node.get("outward", False)),
    }
    return [Op("shell_feature", params,
               "shell t=%g removing faces %s" % (float(node["thickness"]), idx))]


def lower_draft(node, face_indices, neutral_face_index=None):
    """draft -> ONE draft_feature call (converts IR radians -> degrees)."""
    idx = sorted(int(i) for i in face_indices)
    angle_deg = round(math.degrees(float(node["angle"])), 6)
    params = {
        "angle": angle_deg,
        "face_indices": "[%s]" % ",".join(str(i) for i in idx),
        "flip": bool(node.get("flip", False)),
        "step_draft": bool(node.get("step_draft", False)),
    }
    if neutral_face_index is not None:
        params["neutral_face_index"] = int(neutral_face_index)
    else:
        params["neutral_plane"] = _PLANE[node["neutral"]["datum"]]
    return [Op("draft_feature", params,
               "draft %g deg on faces %s" % (angle_deg, idx))]


def lower_thread(node, edge_index):
    """thread -> ONE thread_feature call."""
    params = {
        "edge_index": int(edge_index),
        "size": str(node["size"]),
        "thread_type": str(node.get("thread_type") or "Metric Die"),
        "end_condition": str(node.get("end_condition") or "blind"),
        "depth": float(node.get("depth") or 0.015),
        "revolutions": float(node.get("revolutions") or 5.0),
        "method": str(node.get("method") or "cut"),
        "right_handed": bool(node.get("right_handed", True)),
        "offset": float(node.get("offset") or 0.0),
        "reverse_offset": bool(node.get("reverse_offset", False)),
        "reverse": bool(node.get("reverse", False)),
        "trim_start": bool(node.get("trim_start", True)),
        "trim_end": bool(node.get("trim_end", True)),
    }
    return [Op("thread_feature", params,
               "thread %s (%s) on edge #%d" % (node["size"], params["thread_type"], int(edge_index)))]


def lower_sketch_3d(node):
    """sketch_3d -> ONE create_3d_sketch call."""
    return [Op("create_3d_sketch",
               {"segments": node["segments"], "close": bool(node.get("close", True))},
               "3D sketch (%d segments)" % len(node["segments"]))]


def lower_thicken(node):
    """thicken -> ONE thicken_surface call."""
    params = {
        "thickness": float(node["thickness"]),
        "operation": str(node.get("operation") or "boss"),
        "side": str(node.get("side") or "both"),
        "split_both": bool(node.get("split_both", True)),
        "merge": bool(node.get("merge", True)),
        "fill_volume": bool(node.get("fill_volume", False)),
        "surface_body_index": int(node.get("surface_body_index", -1)),
        "surface_body_name": str(node.get("surface_body_name") or ""),
    }
    return [Op("thicken_surface", params,
               "thicken t=%g (%s, merge=%s)" % (params["thickness"], params["side"], params["merge"]))]


def lower_helix(node, sketch_name=None):
    """helix -> ONE helix_curve call."""
    params = {
        "sketch_name": sketch_name or "",
        "defined_by": str(node.get("defined_by") or "pitch_rev"),
        "pitch": float(node.get("pitch") or 0.01),
        "revolutions": float(node.get("revolutions") or 5.0),
        "height": float(node.get("height") or 0.05),
        "start_angle_deg": float(node.get("start_angle_deg") or 0.0),
        "clockwise": bool(node.get("clockwise", True)),
        "reverse": bool(node.get("reverse", False)),
        "taper_angle_deg": float(node.get("taper_angle_deg") or 0.0),
        "taper_outward": bool(node.get("taper_outward", False)),
    }
    return [Op("helix_curve", params,
               "helix (%s, pitch=%g, rev=%g)" % (params["defined_by"], params["pitch"], params["revolutions"]))]


def lower_combine(node):
    """combine -> ONE combine_bodies call."""
    params = {
        "operation": str(node.get("operation") or "add"),
        "main_body_index": int(node.get("main_body_index", 0)),
        "body_indices": json.dumps([int(i) for i in node["body_indices"]]) if node.get("body_indices") is not None else "",
    }
    return [Op("combine_bodies", params, "combine bodies (%s)" % params["operation"])]


def lower_boundary(node, dir1_names, dir2_names=None):
    """boundary -> ONE boundary_feature call."""
    params = {
        "operation": str(node.get("operation") or "boss"),
        "direction1_sketches": json.dumps(list(dir1_names)),
        "direction2_sketches": json.dumps(list(dir2_names or [])),
        "merge": bool(node.get("merge", True)),
        "thin_thickness": float(node.get("thin_thickness") or 0.0),
        "reverse_thin": bool(node.get("reverse_thin", False)),
    }
    return [Op("boundary_feature", params, "boundary %s (%d profiles)" % (params["operation"], len(dir1_names)))]


def lower_surface_edit(node, face_indices=None, edge_indices=None, sketch_name=None):
    """surface_edit -> ONE surface_edit call."""
    params = {
        "operation": str(node["operation"]),
        "face_indices": json.dumps([int(i) for i in (face_indices or [])]),
        "edge_indices": json.dumps([int(i) for i in (edge_indices or [])]),
        "surface_body_indices": json.dumps([int(i) for i in (node.get("surface_body_indices") or [])]),
        "distance": float(node.get("distance") or 0.0),
        "reverse": bool(node.get("reverse", False)),
        "try_form_solid": bool(node.get("try_form_solid", True)),
        "merge_entities": bool(node.get("merge_entities", True)),
        "tolerance": float(node.get("tolerance") or 0.0001),
        "sketch_name": sketch_name or "",
    }
    return [Op("surface_edit", params, "surface_edit (%s)" % params["operation"])]


def lower_direct_edit_face(node, face_indices):
    """direct_edit_face -> ONE direct_edit_face call."""
    idx = sorted(int(i) for i in face_indices)
    params = {
        "operation": str(node["operation"]),
        "face_indices": json.dumps(idx),
        "distance": float(node.get("distance") or 0.0),
        "angle_deg": float(node.get("angle_deg") or 0.0),
        "reverse": bool(node.get("reverse", False)),
        "translation": json.dumps(node["translation"]) if node.get("translation") is not None else "",
        "rotation_axis": json.dumps(node["rotation_axis"]) if node.get("rotation_axis") is not None else "",
        "rotation_origin": json.dumps(node.get("rotation_origin") or [0, 0, 0]),
    }
    return [Op("direct_edit_face", params, "direct_edit_face (%s) on faces %s" % (params["operation"], idx))]
