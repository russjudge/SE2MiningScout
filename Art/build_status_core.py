"""Builds the Mining Scout Status Core block (one 25 cm cell) in Blender, with the Scout Core's tools.

Run inside Blender:
    ns = {"__name__": "status_core", "ART": r"<this folder>"}
    exec(compile(open(path).read(), path, "exec"), ns); ns["build"]()
Makes its own scene, "Status Core", and replaces only that scene when run again; nothing else in the file is touched.

Same shell as the Scout Core and the Mining Core so the three read as a family; told apart by the front: a square-cornered
screen with lines of glowing text and a scroll bar, a radio sign above it, and one green and one yellow light for the
scouts and the miners it hears from.
"""
import os

exec(compile(open(os.path.join(ART, "build_scout_core.py"), encoding="utf-8").read(), os.path.join(ART, "build_scout_core.py"), "exec"), globals())

SCENE = "Status Core"
NAME = "StatusCore25"
YELLOW = "PaintedMetalYellow"
MATERIALS[YELLOW] = ((0.86, 0.58, 0.04), 0.3, 0.5, 0, 0.4)

# the screen, seen from the front: x across, z up
X0, X1, Z0, Z1 = -0.088, 0.088, -0.082, 0.052
LIP = 0.006  # the metal lip inside the screen's edge
# lines of text: (centre z, length, height); the first is the heading
LINES = [(0.034, 0.118, 0.008), (0.014, 0.140, 0.0055), (-0.004, 0.098, 0.0055), (-0.022, 0.128, 0.0055), (-0.040, 0.084, 0.0055), (-0.058, 0.110, 0.0055)]
LEFT = -0.072
SIGN = (0.0, 0.068)  # centre of the radio sign above the screen
LIGHTS = ((-0.055, GREEN), (0.055, YELLOW))
STRIP = (-0.070, 0.070, 0.060, 0.097)  # the recess the sign and lights sit in: x0, x1, z0, z1
STRIP_FLOOR = -H + 0.004


def arc(p, centre, r0, r1, a0, a1, y, mat, segments):
    """Part of a ring, flat on the front: degrees a0 to a1 (0 = right, 90 = up)."""
    cx, cz = centre
    for k in range(segments):
        a = math.radians(a0 + (a1 - a0) * k / segments)
        b = math.radians(a0 + (a1 - a0) * (k + 1) / segments)
        p.flat([(cx + r * math.cos(t), cz + r * math.sin(t)) for r, t in ((r0, a), (r1, a), (r1, b), (r0, b))], y, mat)


def bar(p, x0, x1, z0, z1, y, mat):
    p.flat([(x0, z0), (x1, z0), (x1, z1), (x0, z1)], y, mat)


def shell(scene, detail):
    p = Part()
    p.box((-H, -H, -H), (H, H, H), PAINT, bevel=0.011, segments=2 if detail else 1)
    body = scratch(scene, "shell", p.mesh("shell", True))
    cutters = [cutter_box(scene, (X0, -H - 0.01, Z0), (X1, FLOOR, Z1)),
               cutter_box(scene, (STRIP[0], -H - 0.01, STRIP[2]), (STRIP[1], STRIP_FLOOR, STRIP[3]))]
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
    y = FLOOR - 0.0012  # the text floats just off the glass
    face = STRIP_FLOOR - 0.0012  # things drawn in the recess above the screen, inside the cell
    # metal lip round the screen
    front = -H + 0.0025
    p.box((X0, front, Z1 - LIP), (X1, FLOOR, Z1), METAL)
    p.box((X0, front, Z0), (X1, FLOOR, Z0 + LIP), METAL)
    p.box((X0, front, Z0 + LIP), (X0 + LIP, FLOOR, Z1 - LIP), METAL)
    p.box((X1 - LIP, front, Z0 + LIP), (X1, FLOOR, Z1 - LIP), METAL)
    # the lines of text, and a scroll bar
    lines = LINES if detail else [LINES[0], LINES[1], LINES[3], LINES[5]]
    for z, length, height in lines:
        h = height if detail else height + 0.002
        bar(p, LEFT, LEFT + length, z - h / 2, z + h / 2, y, WHITE)
    if detail:
        bar(p, 0.0735, 0.0765, -0.070, 0.040, y + 0.0004, DARK)
        bar(p, 0.0725, 0.0775, 0.006, 0.032, y, WHITE)
    # radio sign above the screen: a dot and two arcs
    if detail:
        p.lathe([(0.0042, STRIP_FLOOR), (0.0032, face - 0.0006), (0, face - 0.0012)], WHITE, 10, SIGN)
        arc(p, SIGN, 0.0115, 0.0145, 35, 145, face, WHITE, 8)
        arc(p, SIGN, 0.0205, 0.0235, 35, 145, face, WHITE, 10)
    else:
        arc(p, SIGN, 0.010, 0.016, 35, 145, face, WHITE, 4)
    # one light for the scouts, one for the miners
    for x, mat in LIGHTS:
        p.box((x - 0.011, -H + 0.0006, 0.081), (x + 0.011, STRIP_FLOOR, 0.089), mat, bevel=0.0012 if detail else 0)
    if detail:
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
    # plates with a light bar in the top and bottom panels
    for s in (-1, 1):
        a, b = sorted((s * floor, s * (H - 0.0022)))
        p.box((-0.066, -0.008, a), (0.066, 0.09, b), PAINT, bevel=0.003 if detail else 0)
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
    """Seen from several metres away: a box, a dark screen with three glowing lines, and the two lights."""
    p = Part()
    p.box((-H, -H, -H), (H, H, H), PAINT, bevel=0.011)
    bar(p, X0, X1, Z0, Z1, -H - 0.0006, DARK)
    for z, length in ((0.030, 0.118), (0.0, 0.140), (-0.030, 0.098)):
        bar(p, LEFT, LEFT + length, z - 0.006, z + 0.006, -H - 0.0012, WHITE)
    for x, mat in LIGHTS:
        bar(p, x - 0.011, x + 0.011, 0.081, 0.089, -H - 0.0012, mat)
    return p.mesh("far", False)
