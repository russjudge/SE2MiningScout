using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.MechanicalBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.Game2.Simulation.WorldObjects.CubeGrids.ResourceDistribution.Conveyors;
using Keen.Game2.Simulation.WorldObjects.Items;
using Keen.Game2.Simulation.WorldObjects.Tools.Voxels;
using Keen.Game2.Simulation.WorldObjects.Tools.Voxels.TerrainBrushes;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.Components;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.DCS.Components;
using Keen.VRage.Library.Mathematics;
using SE2Core;
using AlignStatus = Keen.Game2.Simulation.WorldObjects.CubeBlocks.MechanicalBlocks.MechanicalBlockCounterpartAlignmentComponent.Status;

namespace SE2MiningScout.Game;

/// <summary>
/// A mining drone's working parts: its drills, its connector and its cargo space. Finds them on the ship, and
/// does to them what the mission asks - drills on and off, let go of the dock and take hold of it, move the ore
/// to the dock - through the same calls the game's own controls make. Server scene thread only.
/// </summary>
internal sealed class MinerGear
{
    private const double RetrySeconds = 0.25;   // drills and connectors that refused are asked again this often

    private readonly Entity _ship;
    private readonly CubeGridComponent _grid;
    private readonly Func<string> _tag;
    private readonly List<(DrillComponent Drill, CubeBlockComponent Block)> _drills = new();
    private readonly List<DrillComponent> _everyDrill = new();   // those that are off, unpowered or unfinished too
    private readonly List<(ConnectorComponent Connector, MechanicalBlockCounterpartAlignmentComponent? Align, PartState State)> _connectors = new();
    private readonly List<InventoryComponent> _holds = new();
    private readonly List<InventoryComponent> _drillHolds = new();
    private readonly List<HullBox> _hull = new();
    private readonly Dictionary<Guid, string> _blockNames = new();
    private PartState _drillState;
    private bool _drillsUnfed, _noPower;
    private DrillAction _asked;
    private double _nextDrillTry, _nextDockTry;
    private bool _shapeLogged, _unloadLogged;

    public MinerGear(Entity ship, CubeGridComponent grid, Func<string> tag)
    {
        _ship = ship;
        _grid = grid;
        _tag = tag;
    }

    public MinerParts Parts { get; private set; }
    public int Drills => _drills.Count;
    public bool HasConnector => _connectors.Count > 0;
    /// <summary>The connector it docks with: the one that held the dock when it started.</summary>
    public ConnectorComponent? HomeConnector { get; set; }

    /// <summary>What is missing, in the player's words, or null when the ship can mine.</summary>
    public string? Problem => Parts.Problem
        ?? (_noPower ? "This ship has no power - charge its batteries, or give it a reactor or solar panels" : null)
        ?? (_drills.Count > 0 ? null : _drillState switch
        {
            PartState.Missing => "This ship needs a ship drill",
            PartState.Unfinished => "The drill isn't finished or is too damaged - weld it up",
            _ => _drillsUnfed ? "The drills get no power" : "The drills are switched off",
        });

    public string Describe() =>
        $"{_drills.Count} drill(s), {(_connectors.Count == 0 ? "no connector" : $"{_connectors.Count} connector(s)")}, {_holds.Count} ore inventory(ies)";

    /// <summary>Once a second: the blocks may have changed.</summary>
    /// <param name="hull">Also measure the hull (only needed for <see cref="Rig"/>).</param>
    public void Read(bool hull = false)
    {
        _drills.Clear();
        _everyDrill.Clear();
        _connectors.Clear();
        _holds.Clear();
        _drillHolds.Clear();
        _hull.Clear();
        PartState core = PartState.Missing, detector = PartState.Missing, drills = PartState.Missing;
        int wantPower = 0, getPower = 0;
        bool unfed = false, shipOn = _grid.GridIsTurnedOn;
        _grid.VisitAllBlocksWithComponent<CubeBlockComponent>(b =>
        {
            if (b.Definition == null || b.IsDestroyed)
                return;
            if (b.Definition.Guid == CoreBlocks.MiningCoreId)
                core = ScoutParts.Best(core, b);
            else if (ScoutParts.IsOreDetector(b))
                detector = ScoutParts.Best(detector, b);
            if (hull)
                AddToHull(b);
            // A block that uses power, is switched on and gets none: with not one that does, the ship has no power.
            var powered = b as PowerableBlockComponent;
            bool wants = shipOn && powered is { Functional: true, Enabled: true };
            if (wants)
            {
                wantPower++;
                if (powered!.Supplied)
                    getPower++;
            }

            DrillComponent? drill = null;
            ConnectorComponent? connector = null;
            MechanicalBlockCounterpartAlignmentComponent? align = null;
            InventoryComponent? hold = null;
            foreach (var c in b.Entity.Components)
            {
                switch (c)
                {
                    case DrillComponent d: drill = d; break;
                    case ConnectorComponent k: connector = k; break;
                    case MechanicalBlockCounterpartAlignmentComponent a: align = a; break;
                    case InventoryComponent inv when TakesOre(inv): hold = inv; break;
                }
            }
            var state = ScoutParts.State(b);
            if (drill != null)
            {
                _everyDrill.Add(drill);
                if (state > drills)
                    drills = state;
                unfed |= wants && !powered!.Supplied;
                if (state == PartState.Ready)
                    _drills.Add((drill, b));
            }
            if (connector != null)
                _connectors.Add((connector, align, state));
            if (hold != null)
            {
                _holds.Add(hold);
                if (drill != null)
                    _drillHolds.Add(hold);
            }
        }, false);
        Parts = new MinerParts(core, detector);
        _drillState = drills;
        _drillsUnfed = unfed;
        _noPower = wantPower > 0 && getPower == 0;
        if (HomeConnector != null && !_connectors.Any(c => c.Connector == HomeConnector))
            HomeConnector = null;   // gone
    }

    /// <summary>
    /// The room a block takes up, for <see cref="Rig"/>: the cells it really fills. Its bounding box won't do -
    /// a small ship drill is 1.5 m across in a box of 2 m, and that half metre decides whether a ship fits its hole.
    /// </summary>
    private void AddToHull(CubeBlockComponent b)
    {
        Guid id = b.Definition.Guid;
        if (!_blockNames.TryGetValue(id, out string? name))
        {
            try { name = b.Definition.UIData.Name.EvaluateText(); }
            catch { name = null; }
            _blockNames[id] = name = string.IsNullOrWhiteSpace(name) ? "block" : name;
        }
        int before = _hull.Count;
        try
        {
            foreach (BoundingBoxI cells in b.GetTransformedOccupiedCellGroups())
            {
                BoundingBox part = CubeGridCoords.GridToLocal(cells);
                _hull.Add(new HullBox(part.Min, part.Max, name));
            }
        }
        catch
        {
            _hull.RemoveRange(before, _hull.Count - before);
        }
        if (_hull.Count > before)
            return;
        BoundingBox box = CubeGridCoords.GridToLocal(b.AABB);
        _hull.Add(new HullBox(box.Min, box.Max, name));
    }

    private static bool TakesOre(InventoryComponent inv)
    {
        var def = inv.Definition;
        return def != null && !def.ExcludeFromCapacityStats && def.WhitelistedItems.Count == 0 &&
               InventoryComponent.IsItemCompatibleWithInventory(ItemTypes.Ore, def.WhitelistedTypes);
    }

    // ------------------------------------------------------------------ drills

    /// <summary>Where the drills are and how wide a hole they cut, measured on the ship as it is now.</summary>
    /// <param name="middle">The point the ship's position is given for, grid local (<see cref="ShipControl.Middle"/>):
    /// the rig is measured from there.</param>
    public DrillRig Rig(Vector3 middle)
    {
        WorldTransform ship = _ship.Data.GetWorldTransform();
        var heads = new List<DrillHead>();
        foreach (var (drill, block) in _drills)
        {
            var mine = Shape(drill, true);
            var dig = Shape(drill, false);
            if (mine.Shape is not SphereShapeDefinition mineBall || dig.Shape is not SphereShapeDefinition digBall)
            {
                if (!_shapeLogged)
                    Log.Write($"{_tag()}: a drill that doesn't cut a ball ({mine.Shape?.GetType().Name}, {dig.Shape?.GetType().Name}) is left out.");
                _shapeLogged = true;
                continue;
            }
            WorldTransform at = block.Entity.Data.GetWorldTransform();
            Vector3 brush = (Vector3)WorldTransform.TransformInv(mine.At.Position, ship) - middle;
            Vector3 axis = brush + middle - (Vector3)WorldTransform.TransformInv(at.Position, ship);
            // The head sits well in front of the block's own origin. If a drill's doesn't, go by the way the block faces.
            float[] parts = { Math.Abs(axis.X), Math.Abs(axis.Y), Math.Abs(axis.Z) };
            Array.Sort(parts);
            if (parts[2] < 0.3f || parts[2] < 2 * parts[1])
                axis = (Vector3)WorldTransform.TransformDirectionInv(WorldTransform.TransformDirection(new Vector3D(0, 0, -1), at), ship);
            // Digging is counted from where mining is, so a dig ball that sits elsewhere counts as that much smaller.
            double apart = Vector3D.Distance(mine.At.Position, dig.At.Position);
            heads.Add(new DrillHead(brush, axis, mineBall.Radius, digBall.Radius - apart));
        }
        var rig = DrillRig.From(heads, _hull.Select(h => new HullBox(h.Min - middle, h.Max - middle, h.Block)).ToList());
        return heads.Count == 0 && _drills.Count > 0
            ? rig with { Problem = "This ship's drills don't cut a ball-shaped hole, and that is the only kind this plugin can plan for" }
            : rig;
    }

    private static (ShapeDefinition? Shape, WorldTransform At) Shape(DrillComponent drill, bool mining)
    {
        var shape = ((ShapeDefinition Shape, WorldTransform WT))Hooks.DrillShape!.Invoke(drill, new object[] { mining })!;
        return (shape.Shape, shape.WT);
    }

    /// <summary>Every tick: what the drills should be doing. They are only switched when that isn't what they do.</summary>
    public void SetDrills(DrillAction want, double now)
    {
        if (want == _asked && now < _nextDrillTry)
            return;
        _asked = want;
        _nextDrillTry = now + RetrySeconds;
        if (want == DrillAction.None)
        {
            // A drill that is off or has no power keeps the action it had, and takes it up again when it comes back.
            foreach (var drill in _everyDrill)
                Set(drill, want);
            return;
        }
        foreach (var (drill, _) in _drills)
            Set(drill, want);
    }

    private static void Set(DrillComponent drill, DrillAction want)
    {
        var doing = drill.CurrentAction;
        switch (want)
        {
            case DrillAction.Mine:
                if (doing != DrillComponent.ToolAction.Primary)
                    drill.TrySetPrimaryAction(true);
                break;
            case DrillAction.Dig:
                if (doing != DrillComponent.ToolAction.Secondary)
                    drill.TrySetSecondaryAction(true);
                break;
            default:
                if (doing == DrillComponent.ToolAction.Primary)
                    drill.TrySetPrimaryAction(false);
                else if (doing == DrillComponent.ToolAction.Secondary)
                    drill.TrySetSecondaryAction(false);
                break;
        }
    }

    /// <summary>The drills have rock in front of them that they are working on.</summary>
    public bool DrillsBusy => _drills.Any(d => d.Drill.IsDrillingVoxels);

    /// <summary>Switches off every drill of a ship nobody is flying (it was saved with them running).</summary>
    /// <returns>Whether any was running.</returns>
    public static bool StopDrills(CubeGridComponent grid)
    {
        bool any = false;
        grid.VisitAllBlocksWithComponent<CubeBlockComponent>(b =>
        {
            foreach (var c in b.Entity.Components)
                if (c is DrillComponent d && d.CurrentAction != DrillComponent.ToolAction.None)
                {
                    any = true;
                    Set(d, DrillAction.None);
                }
        }, false);
        return any;
    }

    // ------------------------------------------------------------------ cargo

    /// <summary>How full the ore space is, percent, and the ore aboard, kg. A full drill counts as a full ship:
    /// what it mines from then on is lost.</summary>
    public (double Percent, double OreKg) Cargo()
    {
        double mass = 0, max = 0, ore = 0, fullest = 0;
        foreach (var hold in _holds)
        {
            var (holdMax, holdNow) = hold.Mass;
            mass += (double)holdNow;
            max += (double)holdMax;
            foreach (var item in hold.Items)
                if ((item.Definition.Type & ItemTypes.Ore) != 0)
                    ore += (double)item.Amount * (double)item.Definition.MassPerUnit;
        }
        foreach (var hold in _drillHolds)
        {
            var (holdMax, holdNow) = hold.Mass;
            if ((double)holdMax > 0)
                fullest = Math.Max(fullest, (double)holdNow / (double)holdMax);
        }
        return (max > 0 ? 100 * Math.Max(mass / max, fullest) : 100, ore);
    }

    /// <summary>Moves ore from the ship to inventories on the other side of the connector, through the conveyors.</summary>
    /// <param name="ours">Whether a grid is this ship's, or another drone's: no ore goes there.</param>
    /// <returns>Why nothing could be moved, or null.</returns>
    public string? Unload(Func<Entity, bool> ours)
    {
        bool ore = false, linked = false, moved = false;
        var kinds = new List<ItemDefinition>();
        foreach (var hold in _holds)
        {
            kinds.Clear();
            foreach (var item in hold.Items)
                if ((item.Definition.Type & ItemTypes.Ore) != 0 && !kinds.Contains(item.Definition))
                    kinds.Add(item.Definition);
            if (kinds.Count == 0)
                continue;
            ore = true;
            var conveyors = hold.ConveyorSystem;
            if (conveyors == null || !conveyors.IsInventoryRegistered(hold))
                continue;   // a hold with no conveyor port
            foreach (var kind in kinds)
            {
                foreach (var target in ConveyorSystemComponent.IterateReachableInventories(hold, kind))
                {
                    if (ReferenceEquals(target, hold) || GridOf(target) is not Entity grid || ours(grid))
                        continue;
                    linked = true;
                    moved |= (double)hold.TransferByDef(target, kind, null, null, allowPartial: true) > 0;
                    if (!hold.HasItem(kind))
                        break;
                }
            }
        }
        string? problem = !ore || moved ? null
            : linked ? "Everything on the dock that takes ore is full. It goes out again when its ore has been taken off"
            : "No conveyor leads from its ore to the dock's cargo (connector - conveyors - containers on both sides). Empty it by hand, or connect them";
        if (problem != null && !_unloadLogged)
            Log.Write($"{_tag()}: can't unload: {problem}");
        _unloadLogged = problem != null;
        return problem;
    }

    private static Entity? GridOf(InventoryComponent inventory)
    {
        foreach (var c in inventory.Entity.Components)
            if (c is CubeBlockComponent block)
                return block.Grid?.Entity;
        return null;
    }

    // ------------------------------------------------------------------ dock

    /// <summary>The connector that holds on to a dock, if one does.</summary>
    public ConnectorComponent? Holding
    {
        get
        {
            foreach (var c in _connectors)
                if (c.Connector.IsConnected)
                    return c.Connector;
            return null;
        }
    }

    /// <summary>Where on the ship a connector is, grid local: the same after a save, so it is found again by it.</summary>
    public Vector3D LocalOf(ConnectorComponent connector) =>
        WorldTransform.TransformInv(connector.Entity.Data.GetWorldTransform().Position, _ship.Data.GetWorldTransform());

    /// <summary>The ship's connector at that place (grid local), or null if there is none there now.</summary>
    public ConnectorComponent? ConnectorAt(Vector3D local)
    {
        ConnectorComponent? best = null;
        double bestDist = 0.3;
        foreach (var c in _connectors)
        {
            double d = Vector3D.Distance(LocalOf(c.Connector), local);
            if (d < bestDist)
                (bestDist, best) = (d, c.Connector);
        }
        return best;
    }

    public void Undock(double now)
    {
        if (now < _nextDockTry)
            return;
        _nextDockTry = now + RetrySeconds;
        foreach (var c in _connectors)
            if (c.Connector.IsConnected)
                c.Connector.RequestDisconnect();
    }

    /// <summary>The dock is right in front of the connector: let the two pull each other on, and lock.</summary>
    public void TryDock(double now)
    {
        if (now < _nextDockTry)
            return;
        _nextDockTry = now + RetrySeconds;
        foreach (var (connector, align, state) in _connectors)
        {
            if (state != PartState.Ready || connector.IsConnected || (HomeConnector != null && connector != HomeConnector))
                continue;
            if (align != null && (align.CurrentStatus & AlignStatus.Aligning) == 0)
                align.RequestStartAligning();   // does nothing until the other connector is in reach
            connector.RequestConnect();         // nor does this, until the two are in line
        }
    }

    /// <summary>Stops pulling at a dock it isn't going to take hold of after all.</summary>
    public void StopDocking()
    {
        foreach (var (connector, align, _) in _connectors)
            if (align != null && !connector.IsConnected && (align.CurrentStatus & AlignStatus.Aligning) != 0)
                align.RequestStopAligning();
    }
}
