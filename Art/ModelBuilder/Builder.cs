using System.Collections.Immutable;
using Keen.VRage.ContentPipeline.Project.Features.AssetProcessing;
using Keen.VRage.ContentPipeline.Models;
using Keen.VRage.ContentPipeline.ModelsBase;
using Keen.VRage.Core.EngineComponents.Utils;
using Keen.VRage.Core.Model;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Library.Memory;
using Keen.VRage.Library.Reflection;
using Keen.VRage.Library.Utils;
using Keen.VRage.Physics;
using Keen.VRage.Physics.Colliders;
using Keen.VRage.Physics.Havok;

static class Builder
{
    // the game's own block materials, by the names used in Blender
    static readonly Dictionary<string, string> Whole = new()
    {
        ["PaintedMetalColorable"] = "be89c5c3-25ce-42e9-93f9-72ba32c3d8a7", ["PaintedMetalDarker"] = "cb933a73-bce4-4224-a7d8-c5083935dac8", ["BrushedMetal"] = "0c3be477-8bff-4e2c-8a0e-d7d842905ae9",
        ["EmissiveGreen"] = "78f2cbaa-112e-4068-99e7-c146d4da58f2", ["EmissiveWhite"] = "8ffced10-c911-4a5a-921f-075ee31ca2cc",
        ["PaintedMetalYellow"] = "d74fe97a-dbf1-4b0f-8e1b-90f6fa3b1b27",
    };
    static readonly Dictionary<string, string> Broken = new()
    {
        ["PaintedMetalColorable"] = "d8847d2a-cbb3-4982-9036-ee7785cce3c1", ["PaintedMetalDarker"] = "ea15e749-58ce-4ca8-95e2-307af0bd273d", ["BrushedMetal"] = "d2d76bf2-2c7c-4798-8eec-c515c07b84cc",
        ["EmissiveGreen"] = "bcefad69-a79d-498b-97c8-5f2c024cfc52", ["EmissiveWhite"] = "bcefad69-a79d-498b-97c8-5f2c024cfc52",
        ["PaintedMetalYellow"] = "d74fe97a-dbf1-4b0f-8e1b-90f6fa3b1b27",   // the game has no dented yellow paint
    };

    public static int Run(string fbx, string output, string block)
    {
        var physics = VRageHavok.Create((s, m) => { if (s >= Keen.VRage.Library.Diagnostics.LogSeverity.Warning) Console.WriteLine($"  physics {s}: {m}"); });
        // the engine part keeps its services in its own execution context; work inside that one
        var inner = ((Keen.VRage.DCS.Components.Component)physics).Entity.Get<SelfContainedEngineComponent>();
        ExecutionContext.Restore((ExecutionContext)typeof(SelfContainedEngineComponent).GetField("_context", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).GetValue(inner));
        if (!BumpAllocator.Instance.Initialized) BumpAllocator.Instance.Initialize();
        var loader = new ModelProcessorLoader(physics);
        Directory.CreateDirectory(output);
        int bad = 0;
        foreach (var (kind, name, materials) in new[] { ("NonFractured", block, Whole), ("Fractured", block + "_Fractured", Whole), ("Deformed", block + "_Deformed", Broken) })
        {
            var lods = new List<ModelData>();
            for (int i = 0; File.Exists(Path.Combine(fbx, kind, name + (i > 0 ? $"_LOD{i}" : "") + ".fbx")); i++)
            {
                var problems = new List<ProcessingProblem>();
                if (!loader.LoadModel(Path.Combine(fbx, kind, name + (i > 0 ? $"_LOD{i}" : "") + ".fbx")).IsSuccess(problems, out ModelData m)) { Report(name, problems); return 1; }
                Report(name, problems);
                lods.Add(m);
            }
            // a plain box that fills the cell, for collisions and for working out cells and mount points
            byte[] box;
            var cell = new BoxColliderArgs(new OrientedBoundingBox(Vector3.Zero, new Vector3(0.125f), Quaternion.Identity));
            cell.ConvexParameters.BuildMassProperties = true;
            using (var b = physics.Colliders.AllocateBox(cell))
            {
                IPhysicsCollider one = b;
                physics.Colliders.SetScaledMassProperties(one);   // the game refuses a block model without them
                if (!one.TryGetMassProperties(out var mass)) { Console.WriteLine($"  {name}: the collider has no mass properties"); return 1; }
                Console.WriteLine($"  {name}: collider mass {mass.Mass}, volume {mass.Volume}");
                using Buffer<byte> bytes = default;
                physics.Colliders.SerializeColliders(new ReadOnlySpan<IPhysicsCollider>(in one), bytes);
                box = bytes.Data.ToArray();
            }
            var settings = new ModelAssetData { MaterialAssignments = new(), MaterialStateOverrides = new(), GeometryAssets = new() };
            var shapes = settings.CollisionShapesAsset; shapes.GeneratePreciseCollider = true; settings.CollisionShapesAsset = shapes;
            var found = new List<ProcessingProblem>();
            if (!ModelAssetProcessorUtils.ProcessModelData(lods.ToArray(), new ModelPhysicsData(physics, box, null, null, 0, ImmutableArray<PhysicsColliderData>.Empty), settings).IsSuccess(found, out ProcessedModelData data)) { Report(name, found); return 1; }
            Report(name, found);
            var used = data.LODs.SelectMany(l => l.Mesh.Parts).Select(p => p.Material.ToString()).Distinct().ToList();
            foreach (var u in used.Where(u => !materials.ContainsKey(u))) { Console.WriteLine($"  {name}: unknown material '{u}'"); bad++; }
            var model = data.Model;
            model.MaterialAssignments = used.Where(materials.ContainsKey).ToDictionary(u => new MeshMaterialId(u), u => Guid.Parse(materials[u]));
            data = data with { Model = model };
            if (!ModelAssetProcessorUtils.Serialize(output, name + ".model", data).IsSuccess(found, out _)) { Report(name, found); return 1; }
            Console.WriteLine($"{name}.vrm: {new FileInfo(Path.Combine(output, name + ".vrm")).Length:n0} bytes, {lods.Count} levels of detail, box {model.BoundingBox.Min} to {model.BoundingBox.Max}");
        }
        return bad;
    }

    static void Report(string name, List<ProcessingProblem> problems) { foreach (var p in problems) Console.WriteLine($"  {name}: {p}"); problems.Clear(); }
}
