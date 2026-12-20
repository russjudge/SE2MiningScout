using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.ResourceDistribution.Resources;
using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.Game2.Simulation.WorldObjects.CubeGrids.Physicss;
using Keen.Game2.Simulation.WorldObjects.Movement;
using Keen.Game2.Simulation.WorldObjects.Shared.Movement;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.DCS.Components;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Physics.Data;
using SE2Core;

namespace SE2MiningScout.Game;

/// <summary>A scout or a miner that is out, as the others need to know it.</summary>
internal interface IDrone
{
    /// <summary>Scouts count from 1, miners from <see cref="Drones.FirstMiner"/>. Lower numbers go first.</summary>
    int Number { get; }
    Entity Entity { get; }
    bool Flying { get; }
    ScoutTrack Track { get; }
    /// <summary>The ship with everything attached to it.</summary>
    IReadOnlyCollection<Entity> Grids { get; }
}

/// <summary>Different for every flight of any drone, so answers to an earlier one are recognised.</summary>
internal static class Flights
{
    private static int _last;
    public static int Next() => Interlocked.Increment(ref _last);
}

/// <summary>
/// The hands on one ship: reads its state, flies it by writing the same control input a pilot would (thrusters +
/// gyros, so fuel is really burnt), and watches its fuel and damage. Server scene thread only.
/// </summary>
internal sealed class ShipControl
{
    private static readonly Guid HydrogenResource = new("a0e12811-7f81-4735-aef4-b74ef0c2d395");

    private readonly Entity _entity;
    private readonly CubeGridComponent _grid;
    private readonly Func<string> _tag;
    private readonly Dictionary<CubeBlockComponent, float> _integrity = new();
    private bool _speedLogged, _speedFailed;

    public ShipControl(Entity entity, CubeGridComponent grid, Func<string> tag)
    {
        _entity = entity;
        _grid = grid;
        _tag = tag;
    }

    /// <summary>Hydrogen left, or battery charge on a ship without tanks; NaN if it has neither.</summary>
    public double FuelPercent { get; private set; } = double.NaN;
    /// <summary>What was damaged since <see cref="BaselineDamage"/>, once something was.</summary>
    public string? Damage { get; private set; }
    public int Blocks { get; private set; }

    /// <summary>
    /// The middle of the ship's own grid, grid local: the point the autopilot flies and measures from. Not the
    /// grid's origin - that is wherever its first block once stood, and can lie tens of metres outside the ship.
    /// </summary>
    public static Vector3 Middle(Entity e) =>
        e.Data.TryGet<BoundingBoxData>(out var bb) ? (bb.BoundingBox.Min + bb.BoundingBox.Max) * 0.5f : Vector3.Zero;

    /// <param name="middle">See <see cref="Middle"/>. Taken once at the start and kept: what the mission remembers
    /// (its dock, its drills) is measured from it.</param>
    public static bool TryRead(Entity e, Vector3 middle, out ShipState ship)
    {
        ship = default;
        var data = e.Data;
        if (!data.TryGet<RigidBodyData>(out var body) || !data.TryGet<RigidBodyMassProperties>(out var mass))
            return false;
        WorldTransform wt = data.GetWorldTransform();
        ship.Position = WorldTransform.Transform((Vector3D)middle, wt);
        ship.Orientation = wt.Orientation;
        // The body's speed is that of its centre of mass; the middle of the hull swings round that while the ship turns.
        ship.Velocity = body.GetLinearVelocityAtPoint(in mass, in wt, in ship.Position);
        ship.Mass = mass.InvMass > 0 ? 1.0 / mass.InvMass : 1e9;
        if (data.TryGet<MaxThrustData>(out var thrust))
        {
            ship.ThrustPositive = Abs(thrust.Regular.Positive);
            ship.ThrustNegative = Abs(thrust.Regular.Negative);
        }
        return true;
    }

    /// <summary>
    /// Where the grid's own origin is and how fast that point moves. The terminal tab knows a ship by its name
    /// and this place (it is all the client has), so the status carries these and not the hull's middle: on a ship
    /// whose origin is far from its hull the two are tens of metres apart, and the origin swings when it turns.
    /// </summary>
    public static void Origin(Entity e, out Vector3D position, out double speed)
    {
        var data = e.Data;
        WorldTransform wt = data.GetWorldTransform();
        position = wt.Position;
        speed = data.TryGet<RigidBodyData>(out var body) && data.TryGet<RigidBodyMassProperties>(out var mass)
            ? body.GetLinearVelocityAtPoint(in mass, in wt, in position).Length() : 0;
    }

    private static Vector3 Abs(Vector3 v) => new(Math.Abs(v.X), Math.Abs(v.Y), Math.Abs(v.Z));

    /// <summary>It can only avoid things if it can push (and so brake) in every direction.</summary>
    public static string? MissingThrust(in ShipState ship)
    {
        Vector3 p = ship.ThrustPositive, n = ship.ThrustNegative;
        if (p.Length() + n.Length() <= 0)
            return "this ship has no working thrusters";
        var missing = new List<string>();
        if (n.Z <= 0) missing.Add("forward");
        if (p.Z <= 0) missing.Add("backward (brakes)");
        if (n.X <= 0) missing.Add("left");
        if (p.X <= 0) missing.Add("right");
        if (p.Y <= 0) missing.Add("up");
        if (n.Y <= 0) missing.Add("down");
        return missing.Count == 0 ? null : $"no working thruster pushes the ship {string.Join(", ", missing)} - it needs all six to avoid collisions";
    }

    public void Write(FlightCommand cmd)
    {
        Vector3 m = cmd.Move, t = cmd.Turn;
        var inputs = new MovementInputs
        {
            Right = Math.Max(0, m.X), Left = Math.Max(0, -m.X),
            Up = Math.Max(0, m.Y), Down = Math.Max(0, -m.Y),
            Backward = Math.Max(0, m.Z), Forward = Math.Max(0, -m.Z),
            Pitch = t.X, Yaw = t.Y,
            RollRight = Math.Max(0, t.Z), RollLeft = Math.Max(0, -t.Z),
        };
        Quaternion? noRotation = null;
        _entity.Data.UpdateControlData(in inputs, in noRotation, true);
    }

    /// <summary>Takes the ship over: dampeners on, physics awake, speed limiter lifted.</summary>
    public void Setup()
    {
        var data = _entity.Data;
        if (!data.TryGet<DampeningData>(out _))
            data.Set<DampeningData>(default);  // inertia dampeners on: axes with no input brake
        data.TryRemove<RelativeDampeningData>();
        PhysicsOf(_entity)?.SetAlwaysActive(true);
        SetSpeedLimiter(off: true);
    }

    /// <summary>
    /// A ship with a cockpit keeps itself to 20 m/s unless the pilot holds the boost key. While the drone flies,
    /// its cruise speed setting is what counts, so it holds that key. Once a second, as a pilot leaving the
    /// cockpit lets go of it.
    /// </summary>
    public void SetSpeedLimiter(bool off)
    {
        if (_speedFailed)
            return;
        try
        {
            if (_entity.TryGet<GridSpeedLimitComponent>() is not { } limiter)
                return;
            if (!_speedLogged)
            {
                _speedLogged = true;
                Log.Write($"{_tag()}: speed limiter {(limiter.SpeedLimitEnabled ? $"at {limiter.SpeedLimit:0} m/s, lifted during the flight" : "off")}.");
            }
            if (limiter.BoostEnabled != off)
                limiter.BoostEnabled = off;
        }
        catch (Exception ex)
        {
            _speedFailed = true;
            Log.Write($"{_tag()}: the speed limiter can't be set, so it may fly slower than its cruise speed: {ex.Message}");
        }
    }

    /// <summary>The flight is over: release the stick so the last input doesn't stick, and let go of the ship.</summary>
    public void Release(ShipProbe probe)
    {
        Release("the stick", () => Write(default));
        Release("the speed limiter", () => SetSpeedLimiter(off: false));
        Release("the physics", () => PhysicsOf(_entity)?.SetAlwaysActive(false));
        Release("the probe", probe.Dispose);
    }

    /// <summary>Each on its own: one that fails must not keep the others from happening.</summary>
    public void Release(string what, Action action)
    {
        try { action(); }
        catch (Exception ex) { Log.Write($"{_tag()}: couldn't release {what}: {ex.Message}"); }
    }

    /// <summary>
    /// The game saves a ship's stick input and boost with it, so a ship that was out when the world was saved
    /// comes back still pushing, with nobody flying it. Drones don't survive a save: let go of it.
    /// </summary>
    /// <returns>Whether there was anything to let go of.</returns>
    public static bool ReleaseLeftover(Entity entity)
    {
        bool held = false;
        var data = entity.Data;
        if (data.TryGet<ControlData>(out var stick) && (stick.Movement.Length() > 0 || stick.Rotation.Length() > 0))
        {
            held = true;
            Quaternion? noRotation = null;
            data.UpdateControlData(default(MovementInputs), in noRotation, true);
        }
        if (entity.TryGet<GridSpeedLimitComponent>() is { BoostEnabled: true } limiter)
        {
            held = true;
            limiter.BoostEnabled = false;
        }
        return held;
    }

    private static GridPhysicsComponent? PhysicsOf(Entity e)
    {
        foreach (var c in e.Components)
            if (c is GridPhysicsComponent p)
                return p;
        return null;
    }

    public void ReadFuel()
    {
        double h2 = 0, h2Max = 0, el = 0, elMax = 0;
        _grid.VisitAllBlocksWithComponent<CubeBlockComponent>(b =>
        {
            foreach (var c in b.Entity.Components)
            {
                if (c is not ResourceContainerComponent rc)
                    continue;
                double cur = (double)rc.CurrentChargeValue, max = (double)rc.MaxChargeValue;
                if (max <= 0)
                    continue;
                if (rc.ResourceType?.Guid == HydrogenResource)
                {
                    h2 += cur;
                    h2Max += max;
                }
                else
                {
                    el += cur;
                    elMax += max;
                }
            }
        }, false);
        // Hydrogen is the thrusters' fuel when the ship has tanks; otherwise go by the batteries.
        FuelPercent = h2Max > 0 ? 100 * h2 / h2Max : elMax > 0 ? 100 * el / elMax : double.NaN;
    }

    public void BaselineDamage()
    {
        _integrity.Clear();
        _grid.VisitAllBlocksWithComponent<CubeBlockComponent>(b => _integrity[b] = b.HealthIntegrity, false);
        Blocks = _integrity.Count;
    }

    public void ReadDamage()
    {
        if (Damage != null)
            return; // latched: once damaged, the mission is already heading home
        int count = 0;
        string? hit = null;
        _grid.VisitAllBlocksWithComponent<CubeBlockComponent>(b =>
        {
            count++;
            if (hit != null)
                return;
            if (b.IsDestroyed)
                hit = "a block was destroyed";
            else if (_integrity.TryGetValue(b, out float before) && b.HealthIntegrity < before - Math.Max(0.001f, before * 0.002f))
                hit = "a block was damaged";
        }, false);
        if (hit == null && count < Blocks)
            hit = $"{Blocks - count} block(s) lost";
        if (hit != null)
        {
            Damage = hit;
            Log.Write($"{_tag()}: damage detected: {hit}.");
        }
    }
}
