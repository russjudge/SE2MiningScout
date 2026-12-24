using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Components;
using Keen.VRage.Library.Mathematics;
using SE2Core;

namespace SE2MiningScout.Game;

/// <summary>
/// One scout ship in flight: flies it through <see cref="ShipControl"/>, watches its fuel and damage, and scans
/// asteroids for ore when its mission asks.
/// Server scene thread only. Nothing in here is shared with the other scouts except the survey board.
/// </summary>
internal sealed class ScoutShip : IDrone
{
    private readonly Session _server;
    private readonly ScoutMission _mission;
    private readonly ShipProbe _probe;
    private readonly ShipControl _control;
    private double _nextSlowCheck, _nextScanTry, _nextLog;
    private ScoutParts _parts;
    private double _detectorDownSince;
    private Vector3D _position;
    private readonly Vector3 _middle;   // the point of the ship that is flown, grid local: see ShipControl.Middle
    private double _speed;
    private ScoutPhase _phase;
    private DateTime _phaseSince;

    /// <summary>Different for every flight, so answers to an earlier one are recognised.</summary>
    public int Flight { get; } = Flights.Next();
    public int Number => _mission.Number;
    public string Name { get; private set; }
    public Entity Entity { get; }
    public CubeGridComponent Grid { get; }
    public bool Flying => _mission.Flying;
    public ScoutTrack Track => _mission.Track;
    /// <summary>The ship with everything attached to it.</summary>
    public IReadOnlyCollection<Entity> Grids => _probe.Own;

    private ScoutShip(Session server, Entity entity, CubeGridComponent grid, string name, int number, SurveyBoard board, ShipProbe probe, Vector3 middle)
    {
        _middle = middle;
        _server = server;
        Entity = entity;
        Grid = grid;
        Name = name;
        _probe = probe;
        _mission = new ScoutMission(number, board);
        _control = new ShipControl(entity, grid, () => Tag);
    }

    private string Tag => $"Scout {Number} \"{Name}\"";

    /// <summary>Sends a ship out, or says why that can't be done.</summary>
    /// <param name="resume">The flight it was on when the world was saved, to pick up instead of starting a new one.</param>
    public static ScoutShip? Launch(Session server, Entity entity, CubeGridComponent grid, string name, int number, SurveyBoard board,
                                    IReadOnlyCollection<IDrone> others, double now, out string? why, ScoutSave? resume = null)
    {
        var parts = ScoutParts.Read(grid);
        Vector3 middle = ShipControl.Middle(entity);
        why = !ShipControl.TryRead(entity, middle, out var ship) ? "couldn't read the ship's physics" : parts.Problem ?? ShipControl.MissingThrust(ship);
        if (why != null)
            return null;
        var probe = new ShipProbe(server, entity, grid, middle);
        try
        {
            probe.Refresh(others);
            why = probe.AttachedToStation ? "it is attached to a station - undock it first"
                : others.Any(o => o.Grids.Any(probe.Own.Contains)) ? "it is attached to a scout that is flying" : null;
            if (why != null)
            {
                probe.Dispose();
                return null;
            }
            var scout = new ScoutShip(server, entity, grid, name, number, board, probe, middle) { _parts = parts, _detectorDownSince = now, _nextSlowCheck = now + 1 + number % 10 * 0.1 };   // not all in the same tick
            try { scout.Begin(ship, now, resume); }
            catch
            {
                scout.End("it couldn't start");   // lets go of the ship again
                throw;
            }
            return scout;
        }
        catch
        {
            probe.Dispose();
            throw;
        }
    }

    private void Begin(in ShipState ship, double now, ScoutSave? resume)
    {
        _control.Setup();
        _control.BaselineDamage();
        _control.ReadFuel();
        if (resume != null)
        {
            _mission.Resume(resume, ship, Name, _probe.ShipRadius, now);
            Remember(ship);
            Log.Write($"{Tag} picked up where it was when the world was saved: {resume.Phase}{(resume.Target != null ? $" (asteroid {resume.Target})" : "")}, " +
                      $"{resume.Surveyed.Count} asteroid(s) surveyed so far, home at {Asteroids.Fmt(resume.Home.ToD())}, {Vector3D.Distance(ship.Position, resume.Home.ToD()):0} m away. " +
                      $"Fuel {_control.FuelPercent:0}%. Around it: {_probe.Summary}.");
            return;
        }
        _mission.Start(ship, Name, _probe.ShipRadius, now);
        Remember(ship);
        Log.Write($"{Tag} started at {Asteroids.Fmt(ship.Position)}: mass {ship.Mass:0} kg, " +
                  $"thrust +({ship.ThrustPositive.X:0},{ship.ThrustPositive.Y:0},{ship.ThrustPositive.Z:0}) " +
                  $"-({ship.ThrustNegative.X:0},{ship.ThrustNegative.Y:0},{ship.ThrustNegative.Z:0}) N, " +
                  $"fuel {_control.FuelPercent:0}%, {_control.Blocks} blocks. Around it: {_probe.Summary}.");
    }

    public void ReturnHome(string reason, double now) => _mission.ReturnHome(reason, now);

    /// <summary>Its flight, for the missions file, with which ship it is.</summary>
    public ScoutSave Save()
    {
        var s = _mission.Save();
        s.Ship = new ShipRef { Name = Name, Origin = V3.Of(_position), Speed = _speed };
        return s;
    }

    /// <summary>One tick of flying. Afterwards <see cref="Flying"/> tells whether it is still out.</summary>
    public void Tick(double now, ScoutSettings settings, IReadOnlyCollection<IDrone> flying)
    {
        if (!ShipControl.TryRead(Entity, _middle, out var ship))
        {
            End("ship lost");
            return;
        }
        Remember(ship);

        if (now >= _nextSlowCheck)
        {
            _nextSlowCheck = now + 1;
            Name = Grid.DisplayName.ToString();   // the player may have renamed it; the tab finds its scout by name
            _parts = ScoutParts.Read(Grid);
            if (_parts.Core != PartState.Ready)
            {
                // Nothing flies the ship without its brain: let go of the stick, the dampeners stop it.
                Log.Write($"{Tag}: the Scout Core is {_parts.Core}, ending the flight.");
                End(_parts.Core == PartState.Missing ? "the Scout Core is gone - holding position" : $"{_parts.Problem} - holding position");
                return;
            }
            CheckDetector(now);
            _control.ReadFuel();
            _control.ReadDamage();
            _probe.Refresh(flying.Where(s => s != this && s.Flying));
            _control.SetSpeedLimiter(off: true);
        }

        var cmd = _mission.Tick(ship, now, settings, _control.FuelPercent, _control.Damage,
            new Surroundings(_probe.ShipRadius, _probe.Others, _probe, flying.Where(s => s != this && s.Flying).Select(s => s.Track).ToList()));

        if (_mission.ScanRequest is AsteroidInfo target && now >= _nextScanTry)
        {
            _nextScanTry = now + 1;   // not loaded on the server yet: try again (the mission times out after 30 s)
            if (OreScan.TryStart(_server, target, Flight))
                _mission.ScanStarted();
        }

        if (!_mission.Flying)
        {
            End(null);
            return;
        }
        _control.Write(cmd);
        if (now >= _nextLog)
        {
            _nextLog = now + 5;
            Log.Write($"{Tag} [{_mission.Phase}] {_mission.Headline} - {_mission.Detail} | turn err {cmd.AlignmentDeg:0} deg, move ({cmd.Move.X:0.00},{cmd.Move.Y:0.00},{cmd.Move.Z:0.00}), fuel {_control.FuelPercent:0}% | {_mission.NavDebug}");
        }
    }

    public void ScanFinished(ScanResult r, double now) => _mission.ScanFinished(r.Key, r.Finds?.Count ?? 0, r.Error, now);

    public void MarkersHandled(MarkerResult m) => _mission.MarkersHandled(m.Added, m.Already);

    /// <summary>The flight is over: release the stick so the last input doesn't stick, and let go of the ship.</summary>
    /// <param name="reason">Why, if the mission didn't end by itself.</param>
    /// <param name="worldGone">The ship's world is no longer loaded: let go of everything in it without touching it.</param>
    public void End(string? reason, bool worldGone = false)
    {
        if (reason != null && _mission.Flying)
            _mission.Stop(reason);
        Log.Write($"{Tag} finished: {_mission.Headline} - {_mission.Detail}");
        if (worldGone)
        {
            DropProbe();
            return;
        }
        _control.Release(_probe);
    }

    /// <summary>Frees the shapes the physics engine keeps for the look-ahead. They outlive the world, and the game reports a
    /// crash as it quits if any are left. Nothing else is touched: a save on the way out still needs the mission.</summary>
    public void DropProbe() => _control.Release("the probe", _probe.Dispose);

    private void Remember(in ShipState ship)
    {
        // For the tab, which knows this ship by its name and where its grid is: the grid's own position and speed.
        ShipControl.Origin(Entity, out _position, out _speed);
    }

    public ScoutStatus Status()
    {
        if (_mission.Phase != _phase)
        {
            _phase = _mission.Phase;
            _phaseSince = DateTime.UtcNow;
        }
        return new ScoutStatus(Number, Name, _position, _speed, _phase, _phaseSince, _mission.Headline, _mission.Detail, _mission.Surveyed,
            _mission.Share, _mission.Markers, _mission.AlreadyMarked, _control.FuelPercent);
    }

    // ------------------------------------------------------------------ ore detector

    /// <summary>No Ore Detector, no survey: go home. Power can dip for a moment under full thrust, so being
    /// without it only counts after a few seconds.</summary>
    private void CheckDetector(double now)
    {
        if (_parts.Detector == PartState.Ready)
        {
            _detectorDownSince = now;
            return;
        }
        if (_mission.Phase == ScoutPhase.Returning || (_parts.Detector == PartState.Off && now - _detectorDownSince < 5))
            return;
        Log.Write($"{Tag}: the Ore Detector is {_parts.Detector}: returning.");
        _mission.ReturnHome("the Ore Detector stopped working", now);
    }
}
