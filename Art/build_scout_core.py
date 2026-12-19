"""Builds the Scout Core block (one 25 cm cell) in Blender.

Run inside Blender: exec(compile(open(path).read(), path, "exec"), {"__name__": "scout_core"}) and call build().
Makes its own scene, "Scout Core", and replaces only that scene when run again; nothing else in the file is touched.

Axes: Blender's front view (-Y) becomes the block's front (+Z in the game, like the Timer block); Blender +Z is up.
Materials carry the names of the game's own block materials, so the game's textures are used as they are.
"""
import math
import bmesh
import bpy
from mathutils import Matrix, Vector

SCENE = "Scout Core"
H = 0.125  # half a cell

# name: (preview colour, metallic, roughness, emission strength, texture repeats per metre as on stock blocks)
MATERIALS = {
    "PaintedMetalColorable": ((0.42, 0.43, 0.45), 0.35, 0.45, 0, 0.4),
    "PaintedMetalDarker": ((0.022, 0.024, 0.028), 0.4, 0.5, 0, 0.4),
    "BrushedMetal": ((0.55, 0.56, 0.58), 1.0, 0.32, 0, 0.8),
    "EmissiveGreen": ((0.05, 1.0, 0.25), 0.0, 0.5, 5.0, 5.0),
    "EmissiveWhite": ((1.0, 1.0, 1.0), 0.0, 0.5, 8.0, 5.0),
}
PAINT, DARK, METAL, GREEN, WHITE = MATERIALS


def material(name):
    m = bpy.data.materials.get(name)
    if m and m.get("scout_core"):
        return m
    if m:  # a material of the user's with the same name: use it as it is
        return m
    colour, metallic, rough, glow, _ = MATERIALS[name]
    m = bpy.data.materials.new(name)
    m["scout_core"] = True
    m.use_nodes = True
    b = next(n for n in m.node_tree.nodes if n.type == "BSDF_PRINCIPLED")
    b.inputs["Base Color"].default_value = (*colour, 1)
    b.inputs["Metallic"].default_value = metallic
    b.inputs["Roughness"].default_value = rough
    if glow:
        b.inputs["Emission Color"].default_value = (*colour, 1)
        b.inputs["Emission Strength"].default_value = glow
    m.diffuse_color = (*colour, 1)
    return m


class Part:
    """A mesh being put together. Every face remembers its material by name."""

    def __init__(self):
        self.bm = bmesh.new()
        self.slots = []

    def slot(self, name):
        if name not in self.slots:
            self.slots.append(name)
        return self.slots.index(name)

    def _finish(self, faces, mat):
        i = self.slot(mat)
        for f in faces:
            f.material_index = i

    def box(self, lo, hi, mat, bevel=0.0, segments=1):
        made = bmesh.ops.create_cube(self.bm, size=1)
        verts = made["verts"]
        lo, hi = Vector(lo), Vector(hi)
        for v in verts:
            v.co = Vector((lo[k] + (v.co[k] + 0.5) * (hi[k] - lo[k]) for k in range(3)))
        faces = {f for v in verts for f in v.link_faces}
        if bevel:
            edges = {e for v in verts for e in v.link_edges}
            res = bmesh.ops.bevel(self.bm, geom=list(edges), offset=bevel, segments=segments, profile=0.5, affect="EDGES")
            faces = {f for f in faces if f.is_valid} | set(res["faces"])
        self._finish(faces, mat)

    def lathe(self, profile, mat, segments, centre=(0, 0), start=0.0, cap=False):
        """Spin (radius, depth) points round the front axis. Depth is measured along Y."""
        rings = []
        for r, y in profile:
            if r == 0:
                rings.append([self.bm.verts.new((centre[0], y, centre[1]))])
            else:
                rings.append([self.bm.verts.new((centre[0] + r * math.cos(start + 2 * math.pi * k / segments), y,
                                                 centre[1] + r * math.sin(start + 2 * math.pi * k / segments))) for k in range(segments)])
        faces = []
        for a, b in zip(rings, rings[1:]):
            for k in range(segments):
                n = (k + 1) % segments
                loop = [a[k % len(a)], a[n % len(a)], b[n % len(b)], b[k % len(b)]]
                unique = [v for i, v in enumerate(loop) if v not in loop[:i]]
                if len(unique) > 2:
                    faces.append(self.bm.faces.new(unique))
        if cap:
            faces += [self.bm.faces.new(r) for r in (rings[0], rings[-1]) if len(r) > 2]
        self._finish(faces, mat)
        return faces

    def flat(self, points, y, mat):
        """A flat face on the scope, seen from the front (-Y)."""
        f = self.bm.faces.new([self.bm.verts.new((x, y, z)) for x, z in points])
        f.normal_update()
        if f.normal.y > 0:
            f.normal_flip()
        self._finish([f], mat)

    def ring(self, r0, r1, y, mat, segments):
        for k in range(segments):
            a, b = 2 * math.pi * k / segments, 2 * math.pi * (k + 1) / segments
            self.flat([(r * math.cos(t), r * math.sin(t)) for r, t in ((r0, a), (r1, a), (r1, b), (r0, b))], y, mat)

    def ray(self, degrees, r0, r1, width, y, mat):
        t = math.radians(degrees)
        d, s = Vector((math.cos(t), math.sin(t))), Vector((-math.sin(t), math.cos(t))) * (width / 2)
        self.flat([tuple(d * r0 - s), tuple(d * r1 - s), tuple(d * r1 + s), tuple(d * r0 + s)], y, mat)

    def mesh(self, name, recalc=False):
        if recalc:
            bmesh.ops.recalc_face_normals(self.bm, faces=self.bm.faces)
        me = bpy.data.meshes.new(name)
        self.bm.to_mesh(me)
        self.bm.free()
        for s in self.slots:
            me.materials.append(material(s))
        return me


def scratch(scene, name, me):
    ob = bpy.data.objects.new(name, me)
    scene.collection.objects.link(ob)
    return ob


def cut(scene, body, cutters):
    """Body minus every cutter; the cut faces take the cutter's material."""
    for c in cutters:
        m = body.modifiers.new("cut", "BOOLEAN")
        m.operation, m.object, m.solver, m.material_mode = "DIFFERENCE", c, "EXACT", "TRANSFER"
    bpy.context.view_layer.update()
    me = bpy.data.meshes.new_from_object(body.evaluated_get(bpy.context.evaluated_depsgraph_get()))
    for ob in [body, *cutters]:
        old = ob.data
        bpy.data.objects.remove(ob)
        bpy.data.meshes.remove(old)
    return me


def cutter_box(scene, lo, hi):
    p = Part()
    p.box(lo, hi, DARK)
    return scratch(scene, "cutter", p.mesh("cutter", True))


def cutter_round(scene, r, y0, y1, segments, centre=(0, 0)):
    p = Part()
    p.lathe([(r, y0), (r, y1)], DARK, segments, centre, cap=True)
    return scratch(scene, "cutter", p.mesh("cutter", True))


def cutter_belt(scene, y0, y1, depth):
    """A square ring that cuts a groove right round the block."""
    p = Part()
    o, i = H + 0.01, H - depth
    loops = [[p.bm.verts.new((sx * s, y, sz * s)) for sx, sz in ((-1, -1), (1, -1), (1, 1), (-1, 1))] for s, y in ((o, y0), (o, y1), (i, y1), (i, y0))]
    faces = [p.bm.faces.new((loops[a][k], loops[a][(k + 1) % 4], loops[(a + 1) % 4][(k + 1) % 4], loops[(a + 1) % 4][k])) for a in range(4) for k in range(4)]
    p._finish(faces, DARK)
    return scratch(scene, "cutter", p.mesh("cutter", True))


FLOOR = -0.107  # depth of the scope's dark glass
BOLTS = [(sx * 0.1, sz * 0.1) for sx in (-1, 1) for sz in (-1, 1)]


def shell(scene, detail):
    p = Part()
    p.box((-H, -H, -H), (H, H, H), PAINT, bevel=0.011, segments=2 if detail else 1)
    body = scratch(scene, "shell", p.mesh("shell", True))
    cutters = [cutter_round(scene, 0.094, -H - 0.01, FLOOR, 40 if detail else 16)]
    for s in (-1, 1):  # recessed panels: left, right, top, bottom
        inner, outer = sorted((s * (H - 0.008), s * (H + 0.01)))
        cutters.append(cutter_box(scene, (inner, -0.046, -0.078), (outer, 0.1, 0.078)))
        cutters.append(cutter_box(scene, (-0.078, -0.046, inner), (0.078, 0.1, outer)))
    if detail:
        cutters.append(cutter_belt(scene, -0.076, -0.066, 0.006))
        cutters.append(cutter_box(scene, (-0.075, H - 0.006, -0.075), (0.075, H + 0.01, 0.075)))
        cutters += [cutter_round(scene, 0.0095, -H - 0.01, -H + 0.004, 10, b) for b in BOLTS]
    return cut(scene, body, cutters)


def fittings(detail):
    p = Part()
    n = 40 if detail else 16
    y = FLOOR - 0.0012  # the display's lines float just off the glass
    # bezel
    profile = [(0.0945, FLOOR), (0.0945, -0.1215), (0.0925, -0.1238), (0.0875, -0.1238), (0.0845, -0.1215), (0.083, FLOOR)]
    p.lathe(profile if detail else [profile[1], profile[4], profile[5]], METAL, n)
    # scope: range rings, cross hair, sweep, blips, hub
    p.ring(0.0735, 0.0768, y, GREEN, n)
    p.ring(0.0485, 0.0510, y, GREEN, 32 if detail else 12)
    if detail:
        p.ring(0.0245, 0.0265, y, GREEN, 24)
        for a in (0, 90, 180, 270):
            p.ray(a, 0.0265, 0.0735, 0.0011, y, GREEN)
        for k, a in enumerate((58, 51, 44.5, 38.5, 33, 28)):  # the sweep, fading behind its leading edge
            p.ray(a, 0.0265, 0.0735, (0.0036, 0.0027, 0.0020, 0.0014, 0.0009, 0.0006)[k], y - 0.0004, GREEN)
        for (bx, bz), r in (((-0.036, 0.047), 0.0048), ((0.055, -0.029), 0.0040), ((-0.022, -0.033), 0.0034)):
            p.lathe([(r, y), (r * 0.75, y - 0.0016), (0, y - 0.0024)], WHITE, 10, (bx, bz))
        p.lathe([(0.0125, FLOOR), (0.0125, FLOOR - 0.003), (0.009, FLOOR - 0.006), (0, FLOOR - 0.0072)], METAL, 16)
        for b in BOLTS:
            p.lathe([(0.0068, -H + 0.004), (0.0068, -H + 0.0016), (0.0054, -H + 0.0004), (0, -H + 0.0004)], METAL, 6, b)
    else:
        p.ray(50, 0.01, 0.0735, 0.006, y - 0.0004, GREEN)
    # heat-sink fins in the left and right panels
    floor, top = H - 0.0085, H - 0.0012
    count = 8 if detail else 4
    for s in (-1, 1):
        a, b = sorted((s * floor, s * top))
        for k in range(count):
            z = -0.063 + 0.126 * k / (count - 1)
            w = 0.0032 if detail else 0.005
            p.box((a, -0.038, z - w), (b, 0.092, z + w), METAL)
    # plates with a light bar in the top and bottom panels
    for s in (-1, 1):
        a, b = sorted((s * floor, s * (H - 0.0022)))
        p.box((-0.066, -0.008, a), (0.066, 0.09, b), PAINT, bevel=0.003 if detail else 0)
        a, b = sorted((s * floor, s * (H - 0.0045)))
        p.box((-0.045, -0.034, a), (0.045, -0.024, b), GREEN)
    if detail:
        # small lights in the belt groove, one per side
        g0, g1 = H - 0.0065, H - 0.0035
        for s in (-1, 1):
            a, b = sorted((s * g0, s * g1))
            p.box((a, -0.0735, -0.022), (b, -0.0685, 0.022), GREEN)
            p.box((-0.022, -0.0735, a), (0.022, -0.0685, b), GREEN)
        # connector on the back
        p.lathe([(0.045, H - 0.0065), (0.045, H - 0.002), (0.042, H - 0.0008), (0.03, H - 0.0008), (0.028, H - 0.004), (0, H - 0.004)], METAL, 24)
        for bx in (-0.06, 0.06):
            for bz in (-0.06, 0.06):
                p.lathe([(0.006, H - 0.0065), (0.006, H - 0.0025), (0, H - 0.0018)], METAL, 6, (bx, bz))
    return p.mesh("fittings")


def far_model():
    """Seen from several metres away: a box, a dark disc and one glowing ring."""
    p = Part()
    p.box((-H, -H, -H), (H, H, H), PAINT, bevel=0.011)
    r = 0.094
    p.flat([(r * math.cos(math.pi * k / 4), r * math.sin(math.pi * k / 4)) for k in range(8)], -H - 0.0006, DARK)
    p.ring(0.05, 0.077, -H - 0.0012, GREEN, 8)
    return p.mesh("far", False)


def scaffold():
    """The frame shown while the block is being built."""
    p = Part()
    a, w = 0.112, 0.006
    for s in (-1, 1):
        for t in (-1, 1):
            u, v = s * a, t * a
            p.box((u - w, -a - w, v - w), (u + w, a + w, v + w), METAL)
            p.box((-a + w, u - w, v - w), (a - w, u + w, v + w), METAL)
            p.box((u - w, v - w, -a + w), (u + w, v + w, a - w), METAL)
    for s in (-1, 1):  # one diagonal brace per side
        for flip in (-1, 1):
            b = bmesh.ops.create_cube(p.bm, size=1)["verts"]
            turn = Matrix.Rotation(math.radians(45 * flip), 4, "X") if flip > 0 else Matrix.Rotation(math.radians(45), 4, "Y")
            at = Vector((s * a, 0, 0)) if flip > 0 else Vector((0, s * a, 0))
            size = Matrix.Diagonal((0.006, 0.3, 0.006, 1)) if flip > 0 else Matrix.Diagonal((0.3, 0.006, 0.006, 1))
            for v in b:
                v.co = at + (turn @ size @ v.co)
            p._finish({f for v in b for f in v.link_faces}, METAL)
    return p.mesh("scaffold")


def join(name, meshes):
    """Several meshes as one, with one material slot per material."""
    out, slots = bmesh.new(), []
    for me in meshes:
        remap = []
        for m in me.materials:
            if m.name not in slots:
                slots.append(m.name)
            remap.append(slots.index(m.name))
        first = len(out.faces)
        out.from_mesh(me)
        out.faces.ensure_lookup_table()
        for f in out.faces[first:]:
            f.material_index = remap[f.material_index] if remap else 0
        bpy.data.meshes.remove(me)
    bmesh.ops.dissolve_degenerate(out, dist=1e-6, edges=out.edges)
    bmesh.ops.triangulate(out, faces=out.faces, quad_method="BEAUTY", ngon_method="BEAUTY")
    # flat box mapping at the stock blocks' texture scale
    uv = out.loops.layers.uv.new("UVMap")
    for f in out.faces:
        f.smooth = True
        s = MATERIALS[slots[f.material_index]][4]
        n = [abs(c) for c in f.normal]
        k = n.index(max(n))
        for l in f.loops:
            c = l.vert.co
            l[uv].uv = (0.5 + s * (c.y if k == 0 else c.x), 0.5 + s * (c.y if k == 2 else c.z))
    me = bpy.data.meshes.new(name)
    out.to_mesh(me)
    out.free()
    for s in slots:
        me.materials.append(material(s))
    me.set_sharp_from_angle(angle=math.radians(35))
    return me


def place(scene, collection, name, me, tags=None):
    ob = bpy.data.objects.new(name, me)
    collection.objects.link(ob)
    m = ob.modifiers.new("Flat faces stay flat", "WEIGHTED_NORMAL")
    m.mode, m.keep_sharp, m.weight = "FACE_AREA", True, 100
    for k, v in (tags or {}).items():
        ob[k] = v
    return ob


def stage(scene):
    """Camera and lights for the icon and previews."""
    col = bpy.data.collections.new("Studio")
    scene.collection.children.link(col)
    cam = bpy.data.objects.new("Scout Camera", bpy.data.cameras.new("Scout Camera"))
    cam.data.lens = 85
    cam.location = Vector((0.62, -0.93, 0.56)) * 1.02
    cam.rotation_euler = (Vector((0, 0, 0)) - cam.location).to_track_quat("-Z", "Y").to_euler()
    col.objects.link(cam)
    scene.camera = cam
    for name, at, power, size, colour in (("Key", (-0.5, -1.1, 0.9), 14, 0.5, (1, 0.97, 0.93)), ("Side", (1.2, -0.2, 0.5), 9, 0.6, (0.9, 0.95, 1)), ("Top", (0.1, 0.4, 1.3), 9, 0.6, (1, 1, 1))):
        li = bpy.data.lights.new("Scout " + name, "AREA")
        li.energy, li.size, li.color = power, size, colour
        ob = bpy.data.objects.new("Scout " + name, li)
        ob.location = at
        ob.rotation_euler = (-Vector(at)).to_track_quat("-Z", "Y").to_euler()
        col.objects.link(ob)
    world = bpy.data.worlds.get("Scout World") or bpy.data.worlds.new("Scout World")
    world.use_nodes = True
    for n in world.node_tree.nodes:
        if n.type == "BACKGROUND":
            n.inputs[0].default_value, n.inputs[1].default_value = (0.5, 0.55, 0.62, 1), 0.55
    scene.world = world
    scene.render.film_transparent = True
    scene.view_settings.view_transform = "AgX"


def build():
    old = bpy.data.scenes.get(SCENE)
    scene = bpy.data.scenes.new(SCENE)
    if old:
        for ob in list(old.collection.all_objects):
            bpy.data.objects.remove(ob)
        for c in list(old.collection.children_recursive):
            bpy.data.collections.remove(c)
        bpy.data.scenes.remove(old)
        scene.name = SCENE
    if bpy.context.window:
        bpy.context.window.scene = scene
    scene.unit_settings.system, scene.unit_settings.scale_length = "METRIC", 1.0
    made = {}
    for name, meshes in (("ScoutCore25", [shell(scene, True), fittings(True)]), ("ScoutCore25_LOD1", [shell(scene, False), fittings(False)]), ("ScoutCore25_LOD2", [far_model()]), ("ScoutCore25_Scaffold", [scaffold()])):
        col = bpy.data.collections.new(name)
        scene.collection.children.link(col)
        me = join(name, meshes)
        place(scene, col, name, me, {"GROUP": "Scaffold"} if name.endswith("Scaffold") else {"SECTION": "TerminalFront"})
        made[name] = len(me.polygons)
        if name != "ScoutCore25":
            col.hide_render = True
            for layer in scene.view_layers[0].layer_collection.children:
                if layer.collection == col:
                    layer.hide_viewport = True
    stage(scene)
    return made


def deformed(source, name):
    """The damaged look: the same block with a dented surface that stays inside its cell."""
    from mathutils import noise
    bm = bmesh.new()
    bm.from_mesh(source.data)
    for _ in range(3):  # big flat faces need points in the middle before they can bend
        long_edges = [e for e in bm.edges if e.calc_length() > 0.055]
        if not long_edges:
            break
        bmesh.ops.subdivide_edges(bm, edges=long_edges, cuts=1)
        bmesh.ops.triangulate(bm, faces=bm.faces)
    lim = H + 0.0005
    for v in bm.verts:
        c = v.co.copy()
        push = noise.noise_vector(c * 14.0 + Vector((3.1, 7.7, 1.3))) * 0.011 - c.normalized() * 0.004
        v.co = Vector((max(-lim, min(lim, c[k] + push[k])) for k in range(3)))
    me = bpy.data.meshes.new(name)
    bm.to_mesh(me)
    bm.free()
    for m in source.data.materials:
        me.materials.append(m)
    for p in me.polygons:
        p.use_smooth = True
    me.set_sharp_from_angle(angle=math.radians(30))
    return me


def export(folder):
    """One FBX per model and level of detail, in the layout Keen's own tools use."""
    import os
    scene = bpy.data.scenes[SCENE]
    bpy.context.window.scene = scene
    layer = scene.view_layers[0]
    hidden = {c.name: c.hide_viewport for c in layer.layer_collection.children}
    for c in layer.layer_collection.children:
        c.hide_viewport = False
    tmp = bpy.data.collections.new("Export")
    scene.collection.children.link(tmp)
    ob = scene.objects
    full, near, far, frame = ob["ScoutCore25"], ob["ScoutCore25_LOD1"], ob["ScoutCore25_LOD2"], ob["ScoutCore25_Scaffold"]
    bent = [place(scene, tmp, o.name + "_bent", deformed(o, o.name + "_bent"), {"SECTION": "TerminalFront"}) for o in (full, near)]
    sets = {"NonFractured": ("ScoutCore25", [[full], [near], [far]]), "Fractured": ("ScoutCore25_Fractured", [[full, frame], [near, frame], [far, frame]]), "Deformed": ("ScoutCore25_Deformed", [[bent[0]], [bent[1]], [far]])}
    files = []
    for kind, (name, lods) in sets.items():
        os.makedirs(os.path.join(folder, kind), exist_ok=True)
        for i, objects in enumerate(lods):
            for o in layer.objects:
                o.select_set(o in objects)
            layer.objects.active = objects[0]
            path = os.path.join(folder, kind, name + (f"_LOD{i}" if i else "") + ".fbx")
            bpy.ops.export_scene.fbx(filepath=path, check_existing=False, use_selection=True, object_types={"MESH"}, use_custom_props=True, apply_scale_options="FBX_SCALE_ALL", use_mesh_modifiers=True, mesh_smooth_type="OFF", add_leaf_bones=False, bake_anim=False)
            files.append(path)
    for o in bent:
        me = o.data
        bpy.data.objects.remove(o)
        bpy.data.meshes.remove(me)
    bpy.data.collections.remove(tmp)
    for c in layer.layer_collection.children:
        c.hide_viewport = hidden.get(c.name, False)
    return files


def icon(path, size=200):
    """The build-menu picture: transparent background, the same angle as the stock blocks."""
    scene = bpy.data.scenes[SCENE]
    r = scene.render
    r.engine, r.film_transparent = "BLENDER_EEVEE", True
    r.resolution_x = r.resolution_y = size
    r.resolution_percentage = 100
    r.image_settings.file_format, r.image_settings.color_mode = "PNG", "RGBA"
    r.filepath = path
    scene.view_settings.view_transform = "Standard"
    bpy.ops.render.render(write_still=True, scene=scene.name)
