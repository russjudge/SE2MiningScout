"""Writes the definition files of the plugin's blocks (Scout Core, Mining Core, Mining Scout Status Core) into
Content/<block>, shaped like the stock Control Panel 25's. Usage: make_definitions.py <Content folder> <ScoutCore|MiningCore|StatusCore>
Run again after changing a name, the recipe or the construction stages. The GUIDs are part of saved games: never change them."""
import json, os, sys

# folder: (file prefix, GUID stem, name, description, order in the build menu, lit parts)
BLOCKS = {
    "ScoutCore": ("ScoutCore25", "5c0d7a10-3e52-4b6f-9a41-6d1f0c25", "Scout Core", 10, ["EmissiveGreen", "EmissiveWhite"],
                  "The brain of a mining scout. With an Ore Detector on the same ship it flies the ship to every asteroid in range and marks the ore it finds. Set it up in the terminal: Control, then select the Scout Core."),
    "MiningCore": ("MiningCore25", "5c0d7a10-3e52-4b6f-9a41-6d1f0c26", "Mining Core", 11, ["PaintedMetalYellow", "EmissiveWhite"],
                   "The brain of a mining drone. With drills on the same ship it flies the ship to the ore you choose, mines until the cargo is nearly full, brings the ore home and goes out again. Set it up in the terminal: Control, then select the Mining Core."),
    "StatusCore": ("StatusCore25", "5c0d7a10-3e52-4b6f-9a41-6d1f0c27", "Mining Scout Status Core", 12, ["EmissiveWhite", "EmissiveGreen", "PaintedMetalYellow"],
                   "Shows what your mining scouts and mining drones are doing on a screen you choose - an LCD panel or a cockpit screen - instead of on your HUD. It hears a drone by radio: this grid and the drone each need a working antenna in range, unless the drone is this same ship. Set it up in the terminal: Control, then select the Mining Scout Status Core."),
}
FOLDER = sys.argv[2] if len(sys.argv) > 2 else "ScoutCore"
PREFIX, STEM, NAME, ORDER, LIT, DESCRIPTION = BLOCKS[FOLDER]
OUT = os.path.join(sys.argv[1], FOLDER)
ours = lambda n: STEM + "e%03x" % n
G = {  # ours
    "binding": ours(0x001), "server": ours(0x002), "client": ours(0x003), "serverComp": ours(0x004),
    "clientComp": ours(0x005), "block": ours(0x006), "modelDef": ours(0x007), "recipe": ours(0x008),
    "kind": ours(0x009), "group": ours(0x00a),
    "model": ours(0x010), "fractured": ours(0x011), "deformed": ours(0x012), "icon": ours(0x013),
}
key = lambda n: STEM + "f%03x" % n  # list entry keys
V23 = {"Game2": "2.3.0.1331", "System.Runtime": "1.0.0.0", "VRage": "2.3.0.1331"}
V40 = {"Game2": "4.0.0.2306", "System.Runtime": "1.0.0.0", "VRage": "4.0.0.2306"}
BLOCKS = "Game2:Keen.Game2.Simulation.WorldObjects.CubeBlocks."

# component keys of the stock "functional block" templates
OWNER, CHILD, MODEL, BREAKABLE, FUNCTIONAL = ("b7bf405c-71aa-46a1-a5ec-4c690f2ab7e3", "e58b8f69-45da-40d4-82b0-f1a82564a53a",
    "d358358e-30b3-484a-b8b8-2e5568c7298b", "bc5652a0-1296-4040-adc3-a2b9c35d5afc", "91e12dcf-837b-4bec-8269-cf48c52a1e1f")
CLIENT3, EFFECTS, CLIENT7, DECALS, CLIENT_REMOVED = ("a1687822-b4c2-4bcb-961e-3e44fae3221d", "4c7a5e12-ff2f-4dc1-be4b-2a103a951fcd",
    "82387aa9-8ce8-40da-a2be-2f5230bb007a", "d674eb57-25e9-4e0e-8f51-b68dcf21599f", "0d739550-839b-414f-859c-6586bb6bcf48")
SERVER_KEYS = [OWNER, CHILD, MODEL, FUNCTIONAL]
CLIENT_KEYS = [OWNER, CHILD, CLIENT3, MODEL, FUNCTIONAL, EFFECTS, CLIENT7, DECALS]
BREAKABLE_TAGS = ["IBlockPhysicsColliderProvider", "PhysicsColliderProvider", "IMountPointModifier", "IIntegrityModifier", "BreakableBlockComponent"]
DECAL_TYPE = "Game2:Keen.Game2.Client.WorldObjects.CubeBlocks.Effects.BlockDecalReceiverComponent"


def write(name, type_, guid, value, bundles=V23):
    bundles = {k: v for k, v in bundles.items() if k != "Game2" or type_.startswith("Game2") or name in ("Client", "Server", "ClientComposition", "ServerComposition")}
    body = {"$Bundles": bundles, "$Type": type_, "$Value": {"Guid": guid, **value}}
    with open(os.path.join(OUT, "%s%s.def" % (PREFIX, "_" + name if name else "")), "w", encoding="utf-8", newline="\n") as f:
        json.dump(body, f, indent=2)


def delta(keys, changed, removed):
    return {"$DeltaEncoded": True, "Keys": keys, "Changed": changed, "Removed": removed}


def update(i, v): return {"Kind": "Update", "Index": i, "Value": v}
def insert(i, v): return {"Kind": "Insert", "Index": i, "Value": v}
def xyz(x, y, z): return {"X": x, "Y": y, "Z": z}


def dummy(name, type_, position, scale, section):
    return {"Name": name, "Transform": {"Transform": {"Position": position, "Orientation": {"X": 0, "Y": 0, "Z": 0, "W": 1}}, "EulerHint": xyz(0, 0, 0)},
            "Scale": scale, "Type": type_, "SupportingFracture": None, "HighlightSection": {"Id": section} if section else None}


def part(n, name, show, material=None):
    return {"Key": key(n), "Value": {"MeshPart": name, "ShowPart": show, "SetMaterial": material, "ResetToSkinMaterial": False, "ApplyOnlyWhenDamaged": False}}


write("", "VRage:Keen.VRage.Multiplayer.Data.PrefabBindingDefinitionObjectBuilder", G["binding"],
      {"ServerComposite": G["serverComp"], "ClientPrefab": G["client"]})

PREFAB = "VRage:Keen.VRage.Core.Game.Definitions.PrefabDefinitionObjectBuilder"
write("Server", PREFAB, G["server"], {"_entity": {"Definition": G["serverComp"], "ObjectBuilders": delta(SERVER_KEYS, [update(3, {
    "$Type": BLOCKS + "FunctionalBlockObjectBuilder", "Color": None, "BuildProgress": 1, "HealthIntegrity": 1, "Generated": False,
    "EphemeralFirstItem": False, "DisplayName": {"RawText": ""}})], [BREAKABLE])}})
write("Client", PREFAB, G["client"], {"_entity": {"Definition": G["clientComp"], "ObjectBuilders": delta(CLIENT_KEYS,
      [insert(7, {"$Type": DECAL_TYPE + "ObjectBuilder"})], [BREAKABLE, CLIENT_REMOVED])}})

COMPOSITE = "VRage:Keen.VRage.DCS.Definitions.EntityCompositeDefinitionObjectBuilder"
tag = lambda k, v: {"$Key": k, "$Value": v}
write("ServerComposition", COMPOSITE, G["serverComp"], {
    "TagSlots": {"$DeltaEncoded": True, "RemovedKeys": BREAKABLE_TAGS, "ModifiedKeys": [tag(k, FUNCTIONAL) for k in
                 ("GridBlockComponent", "MaxHealthComponent", "IBoundsProvider")]},  # no NO_TERMINAL_FUNCTIONAL (the Control Panel has it): with it the terminal leaves the block out of its Control page
    "Components": delta(SERVER_KEYS, [update(2, {"Definition": G["modelDef"]}), update(3, {"Definition": G["block"]})], [BREAKABLE])})
write("ClientComposition", COMPOSITE, G["clientComp"], {
    "TagSlots": {"$DeltaEncoded": True, "RemovedKeys": BREAKABLE_TAGS, "ModifiedKeys": [tag("BlockDecalReceiverComponent", DECALS)]},
    "Components": delta(CLIENT_KEYS, [update(3, {"Definition": G["modelDef"]}), update(4, {"Definition": G["block"]}),
                                      update(5, {"Definition": "ea688c5e-3d20-4a08-a688-0d726a3554e4"}),  # the Control Panel's sparks and sounds
                                      insert(7, {"Definition": None, "Type": DECAL_TYPE})], [BREAKABLE, CLIENT_REMOVED])})

write("FunctionalBlockDefinition", BLOCKS + "FunctionalBlockDefinitionObjectBuilder", G["block"], {
    "UIData": {"Name": NAME, "Icon": "{G}" + G["icon"]},
    "MountPointGeneratorSettings": {"Directions": "Forward, Left, Right, Up, Down"},  # everywhere but the scope, which faces Backward (+Z)
    "Density": "3dca2cf9-e9b5-4df4-99ed-f7d12f2fce7b", "Recipe": G["recipe"], "RecipeEfficiency": "30e09afc-4437-49fe-aff5-54553d05d3c4",
    "BlockKind": G["kind"], "PCU": 5})

PARTS = ["PaintedMetalColorable", "PaintedMetalDarker", "BrushedMetal"] + LIT
SCAFFOLD, RAW = "4050183d-1340-4643-b8b9-124981f2121d", "03a61f23-40d5-48bf-9fed-f9df6540fdf3"
stage = lambda n, ratio, model, parts: {"Key": key(n), "Value": {"BuildRatioLowerBound": ratio, "Model": model, "PartChanges": {"_data": parts}}}
write("BlockModelDefinition", BLOCKS + "Models.BlockModelComponentDefinitionObjectBuilder", G["modelDef"], {
    "Model": "{G}" + G["model"],
    "Dummies": delta([key(0x01), key(0x02)], [
        insert(0, dummy("Terminal", "b15d441f-88d0-4722-a377-7adfd75579e7", xyz(0, 0, 0), xyz(0.26, 0.26, 0.26), "TerminalFront")),
        insert(1, dummy("ParticleEffects", "e9f28118-a0cf-4c6c-b6ad-2e0719e6cf5a", xyz(0, 0, 0.1), xyz(0.1, 0.1, 0.1), None))], []),
    "FractureModel": "{G}" + G["fractured"], "DamagedModel": "{G}" + G["deformed"],
    "BuildProgressModels": [
        stage(0x10, 0, "{G}" + G["fractured"], [part(0x20 + i, p, False) for i, p in enumerate(PARTS)] + [part(0x28, "Scaffold-BrushedMetal", None, SCAFFOLD)]),
        stage(0x11, 0.3, None, [part(0x30, "Scaffold-BrushedMetal", False)] + [part(0x31 + i, p, True, RAW) for i, p in enumerate(PARTS[:3])]),
        stage(0x12, 1, "{G}" + G["model"], [])]}, V40)

item = lambda n, g, a: {"Key": key(n), "Value": {"Item": g, "Amount": a}}
write("CubeBlockRecipeDefinition", BLOCKS + "CubeBlockRecipeDefinitionObjectBuilder", G["recipe"], {
    "CriticalItems": [item(0x40, "824e331b-a798-479e-9276-5d35dc02df35", 2)]})  # construction components

MENU = "Game2:Keen.Game2.Simulation.StreamedUI.Categories."
write("BlockKindDefinition", MENU + "BlockKindDefinitionObjectBuilder", G["kind"], {
    "Name": NAME, "Description": DESCRIPTION,
    "OrderingPriority": 0, "BlockGroups": [{"Key": key(0x50), "Value": G["group"]}]})
write("BlockGroupDefinition", MENU + "BlockGroupDefinitionObjectBuilder", G["group"], {
    "Name": NAME, "Order": ORDER, "Subcategories": [{"Key": key(0x51), "Value": "2b1fbba1-2cf7-46b4-b1fa-4270eee6be44"}], "BlockKinds": []})  # Automation > Controllers
print(len([f for f in os.listdir(OUT) if f.endswith(".def")]), "definition files")
