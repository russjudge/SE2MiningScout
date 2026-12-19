using Keen.VRage.Library.Mathematics;

namespace SE2MiningScout;

/// <summary>Everything the autopilot needs to know about the ship this tick. World frame unless noted.</summary>
internal struct ShipState
{
    public Vector3D Position;
    public Quaternion Orientation;      // grid local -> world
    public Vector3 Velocity;            // m/s, world
    public double Mass;                 // kg
    public Vector3 ThrustPositive;      // N available to push toward local +X/+Y/+Z (right/up/back)
    public Vector3 ThrustNegative;      // N available to push toward local -X/-Y/-Z (left/down/FORWARD)
}

/// <summary>Stick inputs for one tick, in the grid's local frame - exactly what a pilot produces.</summary>
internal struct FlightCommand
{
    /// <summary>-1..1 per axis: +X right, +Y up, +Z backward (forward is -Z).</summary>
    public Vector3 Move;
    /// <summary>Target angular velocity, rad/s, grid local (the gyros chase it).</summary>
    public Vector3 Turn;
    public double Distance;
    public double Speed;
    public double AlignmentDeg;
}

/// <summary>
/// A plain "point the nose at it, then go" autopilot. Translation is a velocity controller on all three
/// axes (so it also brakes and corrects drift); speed is capped so the ship can always stop in time.
/// It knows nothing about obstacles: <see cref="Navigator"/> decides where to go and how fast is safe.
/// No game types beyond maths: the Game\ side reads the ship into <see cref="ShipState"/> and writes the
/// result as control input.
/// </summary>
internal static class FlightController
{
    /// <summary>Flip to -1 if a test shows the ship turning AWAY from its target.</summary>
    public const float TurnSign = 1f;
    public const float MaxTurnRate = 0.7f;    // rad/s
    public const float TurnGain = 1.6f;       // rad/s per rad of error
    public const float VelocityTau = 0.6f;    // s to close a velocity error at full thrust
    public const double BrakeSafety = 0.55;   // use this fraction of braking thrust when planning the stop

    private static readonly Vector3 Forward = new(0, 0, -1);

    /// <param name="target">Where to go.</param>
    /// <param name="aim">Where to point the nose (usually the same as <paramref name="target"/>).</param>
    /// <param name="speedLimit">Never fly faster than this; 0 = brake to a stop.</param>
    /// <param name="arriveSpeed">Speed to have left on reaching the target (0 = arrive at rest).</param>
    public static FlightCommand Fly(in ShipState ship, Vector3D target, Vector3D aim, double speedLimit, double stopDistance, double arriveSpeed)
    {
        var cmd = new FlightCommand();
        Quaternion toLocal = Quaternion.Inverse(ship.Orientation);
        Vector3D to = target - ship.Position;
        double dist = to.Length();
        cmd.Distance = dist;
        cmd.Speed = ship.Velocity.Length();

        // --- Turn: rotate the forward axis toward the aim direction.
        float alignment = 0;
        Vector3D toAim = aim - ship.Position;
        double aimDist = toAim.Length();
        if (aimDist > 25)
        {
            Vector3 aimLocal = Vector3.Normalize(Vector3.Transform((Vector3)(toAim / aimDist), toLocal));
            float cos = Math.Clamp(Vector3.Dot(Forward, aimLocal), -1f, 1f);
            alignment = MathF.Acos(cos);
            Vector3 axis = Vector3.Cross(Forward, aimLocal);
            float axisLen = axis.Length();
            if (axisLen < 1e-4f)
                axis = alignment > 1f ? new Vector3(0, 1, 0) : Vector3.Zero; // dead behind: yaw round
            else
                axis /= axisLen;
            cmd.Turn = axis * MathF.Min(MaxTurnRate, alignment * TurnGain) * TurnSign;
        }
        cmd.AlignmentDeg = alignment * 180 / Math.PI;

        // --- Speed we may have now and still be down to arriveSpeed at the target.
        double mass = Math.Max(1, ship.Mass);
        double vMax = speedLimit;
        if (dist > 1e-3)
            vMax = Math.Min(vMax, Math.Sqrt(arriveSpeed * arriveSpeed + 2 * BrakeAccel(ship, to / dist) * Math.Max(0, dist - stopDistance)));
        if (alignment > 0.6f)
            vMax = Math.Min(vMax, 4); // mostly turn first, creep meanwhile
        else if (alignment > 0.25f)
            vMax = Math.Min(vMax, Math.Max(4, speedLimit * 0.3));

        cmd.Move = Push(ship, dist > 1e-3 ? (Vector3)(to / dist * vMax) : Vector3.Zero, toLocal, mass);
        return cmd;
    }

    /// <summary>Brakes to a stop along the line it is moving on, without swinging to either side.</summary>
    public static FlightCommand Brake(in ShipState ship, Vector3D aim)
    {
        var cmd = Fly(ship, ship.Position, aim, 0, 0, 0);
        // Every axis at full power on its own would stop the sideways part first and bend the path; scale them
        // together so the push is exactly against the movement.
        Vector3 v = Vector3.Transform(ship.Velocity, Quaternion.Inverse(ship.Orientation));
        double mass = Math.Max(1, ship.Mass), share = 1 / VelocityTau;
        foreach (var (part, thrust) in stackalloc[] { (v.X, v.X > 0 ? ship.ThrustNegative.X : ship.ThrustPositive.X),
                                                      (v.Y, v.Y > 0 ? ship.ThrustNegative.Y : ship.ThrustPositive.Y),
                                                      (v.Z, v.Z > 0 ? ship.ThrustNegative.Z : ship.ThrustPositive.Z) })
            if (Math.Abs(part) > 0.05f)
                share = Math.Min(share, Math.Abs(thrust) / mass / Math.Abs(part));
        float Axis(float part, float pos, float neg)
        {
            double accel = Math.Abs(part > 0 ? neg : pos) / mass;
            return accel > 0 ? (float)Math.Clamp(-part * share / accel, -1, 1) : 0;
        }
        cmd.Move = new Vector3(Axis(v.X, ship.ThrustPositive.X, ship.ThrustNegative.X),
                               Axis(v.Y, ship.ThrustPositive.Y, ship.ThrustNegative.Y),
                               Axis(v.Z, ship.ThrustPositive.Z, ship.ThrustNegative.Z));
        return cmd;
    }

    private static Vector3 Push(in ShipState ship, Vector3 desired, Quaternion toLocal, double mass)
    {
        Vector3 errLocal = Vector3.Transform(desired - ship.Velocity, toLocal);
        return new Vector3(
            Axis(errLocal.X, ship.ThrustPositive.X, ship.ThrustNegative.X, mass),
            Axis(errLocal.Y, ship.ThrustPositive.Y, ship.ThrustNegative.Y, mass),
            Axis(errLocal.Z, ship.ThrustPositive.Z, ship.ThrustNegative.Z, mass));
    }

    /// <summary>Deceleration to count on when flying nose first.</summary>
    public static double NoseFirstBrakeAccel(in ShipState ship) =>
        Math.Max(0.2, Math.Min(ship.ThrustPositive.Z / Math.Max(1, ship.Mass), 50) * BrakeSafety);

    /// <summary>
    /// Deceleration (m/s²) to count on when moving along the unit vector <paramref name="travel"/>: what the
    /// thrusters facing that way can really give, less a safety margin.
    /// </summary>
    public static double BrakeAccel(in ShipState ship, Vector3D travel)
    {
        Vector3 local = Vector3.Transform((Vector3)travel, Quaternion.Inverse(ship.Orientation));
        double mass = Math.Max(1, ship.Mass);
        double accel = Math.Min(Along(local.X, ship.ThrustPositive.X, ship.ThrustNegative.X),
                       Math.Min(Along(local.Y, ship.ThrustPositive.Y, ship.ThrustNegative.Y),
                                Along(local.Z, ship.ThrustPositive.Z, ship.ThrustNegative.Z)));
        return Math.Max(0.2, Math.Min(accel / mass, 50) * BrakeSafety);

        // Moving toward + is braked by thrust toward -, and the other way round.
        static double Along(float part, float thrustPos, float thrustNeg) =>
            Math.Abs(part) < 0.05f ? double.MaxValue : Math.Abs(part > 0 ? thrustNeg : thrustPos) / Math.Abs(part);
    }

    /// <summary>Hold still: no thrust input, no turn. Dampeners do the braking.</summary>
    public static FlightCommand Hold(in ShipState ship) => new() { Speed = ship.Velocity.Length() };

    private static float Axis(float velocityError, float thrustPos, float thrustNeg, double mass)
    {
        float cap = Math.Abs(velocityError >= 0 ? thrustPos : thrustNeg);
        if (cap <= 0 || Math.Abs(velocityError) < 0.05f)
            return 0;
        double accel = cap / mass;
        return (float)Math.Clamp(velocityError / (accel * VelocityTau), -1, 1);
    }
}
