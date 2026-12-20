"""Builds the Mining Core block (one 25 cm cell) in Blender, with the Scout Core's tools.

Run inside Blender:
    ns = {"__name__": "mining_core", "ART": r"<this folder>"}
    exec(compile(open(path).read(), path, "exec"), ns); ns["build"]()
Makes its own scene, "Mining Core", and replaces only that scene when run again; nothing else in the file is touched.

Same shell as the Scout Core so the two read as a family; told apart by the front: a six-sided yellow frame round a
glowing white ore crystal, where the Scout Core has a round green scope.
"""
import os

exec(compile(open(os.path.join(ART, "build_scout_core.py"), encoding="utf-8").read(), os.path.join(ART, "build_scout_core.py"), "exec"), globals())

SCENE = "Mining Core"
NAME = "MiningCore25"
YELLOW = "PaintedMetalYellow"
MATERIALS[YELLOW] = ((0.86, 0.58, 0.04), 0.3, 0.5, 0, 0.4)

HEX = 0.096  # corner radius of the six-sided window; its corners point left and right

# the crystal, drawn in lines on the glass: (x, z) seen from the front
TABLE = [(-0.030, 0.040), (0.030, 0.040)]
GIRDLE = [(-0.056, 0.014), (0.056, 0.014)]
TIP = (0.0, -0.058)
INNER = [(-0.020, 0.014), (0.020, 0.014)]


def bar(p, a, b, width, y, mat):
    a, b = Vector(a), Vector(b)
    d = (b - a).normalized()
    s = Vector((-d.y, d.x)) * (width / 2)
    p.flat([tuple(a - s), tuple(b - s), tuple(b + s), tuple(a + s)], y, mat)


def shell(scene, detail):
    p = Part()
    p.box((-H, -H, -H), (H, H, H), PAINT, bevel=0.011, segments=2 if detail else 1)
    body = scratch(scene, "shell", p.mesh("shell", True))
    cutters = [cutter_round(scene, HEX, -H - 0.01, FLOOR, 6)]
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
    y = FLOOR - 0.0012  # the lines float just off the glass
    # six-sided frame
    profile = [(HEX + 0.0005, FLOOR), (HEX + 0.0005, -0.1215), (HEX - 0.0015, -0.1238), (HEX - 0.0085, -0.1238), (HEX - 0.0115, -0.1215), (HEX - 0.013, FLOOR)]
    p.lathe(profile if detail else [profile[1], profile[4], profile[5]], YELLOW, 6)
    # the crystal
    w = 0.0030 if detail else 0.006
    outline = [TABLE[0], TABLE[1], GIRDLE[1], TIP, GIRDLE[0]]
    for a, b in zip(outline, outline[1:] + outline[:1]):
        bar(p, a, b, w, y, WHITE)
    if detail:
        bar(p, GIRDLE[0], GIRDLE[1], 0.0016, y, WHITE)
        for t, g in zip(TABLE, INNER):
            bar(p, t, g, 0.0014, y, WHITE)
            bar(p, g, TIP, 0.0014, y, WHITE)
        # glints beside it, and a stud at each corner of the frame
        for (bx, bz), r in (((-0.052, 0.050), 0.0042), ((0.060, -0.022), 0.0034), ((-0.040, -0.040), 0.0028)):
            p.lathe([(r, y), (r * 0.75, y - 0.0016), (0, y - 0.0024)], WHITE, 8, (bx, bz))
        for k in range(6):
            a = math.pi * k / 3
            c = ((HEX - 0.0055) * math.cos(a), (HEX - 0.0055) * math.sin(a))
            p.lathe([(0.0034, -0.1238), (0.0034, -0.1247), (0, -0.1249)], METAL, 6, c)
        for b in BOLTS:
            p.lathe([(0.0068, -H + 0.004), (0.0068, -H + 0.0016), (0.0054, -H + 0.0004), (0, -H + 0.0004)], METAL, 6, b)
    # heat-sink fins in the left and right panels
    floor, top = H - 0.0085, H - 0.0012
    count = 8 if detail else 4
    for s in (-1, 1):
        a, b = sorted((s * floor, s * top))
        for k in range(count):
            z = -0.063 + 0.126 * k / (count - 1)
            fw = 0.0032 if detail else 0.005
            p.box((a, -0.038, z - fw), (b, 0.092, z + fw), METAL)
    # yellow plates with a light bar in the top and bottom panels
    for s in (-1, 1):
        a, b = sorted((s * floor, s * (H - 0.0022)))
        p.box((-0.066, -0.008, a), (0.066, 0.09, b), YELLOW, bevel=0.003 if detail else 0)
        a, b = sorted((s * floor, s * (H - 0.0045)))
        p.box((-0.045, -0.034, a), (0.045, -0.024, b), WHITE)
    if detail:
        # small lights in the belt groove, one per side
        g0, g1 = H - 0.0065, H - 0.0035
        for s in (-1, 1):
            a, b = sorted((s * g0, s * g1))
            p.box((a, -0.0735, -0.022), (b, -0.0685, 0.022), WHITE)
            p.box((-0.022, -0.0735, a), (0.022, -0.0685, b), WHITE)
        # connector on the back
        p.lathe([(0.045, H - 0.0065), (0.045, H - 0.002), (0.042, H - 0.0008), (0.03, H - 0.0008), (0.028, H - 0.004), (0, H - 0.004)], METAL, 24)
        for bx in (-0.06, 0.06):
            for bz in (-0.06, 0.06):
                p.lathe([(0.006, H - 0.0065), (0.006, H - 0.0025), (0, H - 0.0018)], METAL, 6, (bx, bz))
    return p.mesh("fittings")


def far_model():
    """Seen from several metres away: a box, a dark six-sided window and the crystal as one glowing shape."""
    p = Part()
    p.box((-H, -H, -H), (H, H, H), PAINT, bevel=0.011)
    p.flat([(HEX * math.cos(math.pi * k / 3), HEX * math.sin(math.pi * k / 3)) for k in range(6)], -H - 0.0006, DARK)
    p.ring(HEX - 0.012, HEX, -H - 0.0012, YELLOW, 6)
    p.flat([TABLE[0], TABLE[1], GIRDLE[1], TIP, GIRDLE[0]], -H - 0.0012, WHITE)
    return p.mesh("far", False)
